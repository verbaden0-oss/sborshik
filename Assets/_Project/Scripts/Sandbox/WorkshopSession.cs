using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;
using VoxelTear.Gameplay;
using Station = VoxelTear.Sandbox.ProceduralSandboxGenerator.Station;

namespace VoxelTear.Sandbox
{
    /// <summary>Одна сессия на игровую камеру. Не меняет мир при открытии тестовых сцен.</summary>
    [RequireComponent(typeof(Camera))]
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(-100)]
    public sealed partial class WorkshopSession : MonoBehaviour
    {
        public enum ScreenState
        {
            Preparing, Menu, Playing, Paused, Stations, Reset, Settings, Error,
            SignPlaying, SignPaused, SignRecovery, SignRestart, SignPreview, SignResult, SignCheckpoint,
            AuthoredMenu, AuthoredPlaying, AuthoredPaused
        }
        [SerializeField] InputActionAsset controls;
        public ProceduralSandboxGenerator Range { get; private set; }
        public ScreenState State { get; private set; }
        static readonly string[] Names = { "Весь полигон", "Стенд материалов", "Коттедж", "Башня и сарай", "Арочный мост" };

        static readonly Color Ink = new Color32(24, 35, 43, 247);
        static readonly Color Paper = new Color32(242, 234, 219, 255);
        static readonly Color Mint = new Color32(56, 197, 173, 255);
        static readonly Color Honey = new Color32(243, 180, 82, 255);
        Camera m_Camera;
        SimulationSystemGroup m_Group;
        ScreenState m_AfterLoad, m_Return;
        bool m_Frozen, m_PreviousAudioPause, m_PreviousSimulation;
        float m_PreviousSpeed, m_Timeout;
        int m_LoadFrame;
        GUIStyle m_Label;
        int m_Focus;
        ScreenState m_LastState;
        float m_ResultInputAfter;
        bool m_SettingsNotSaved;
        WorkshopSettings m_SettingsAtOpen;
        WorkshopAudio m_Audio;
        FpsPlayerController Player => Range.Controller;

        void Start()
        {
            m_Camera = GetComponent<Camera>();
            if (controls == null || !SystemInfo.supportsComputeShaders)
            {
                State = ScreenState.Error;
                Debug.LogError(controls == null ? "Workshop: отсутствует InputActions_Player." :
                    "Workshop: видеокарта не поддерживает вычислительные шейдеры.");
                return;
            }
            Range = ProceduralSandboxGenerator.StartRange(m_Camera, controls);
            m_Group = Player.Simulation.GetExistingSystemManaged<SimulationSystemGroup>();
            m_Audio = gameObject.AddComponent<WorkshopAudio>();
            if (!LoadLocalData()) return;
            LoadAuthoredCatalog();
            Prepare(ScreenState.Menu);
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
            var args = System.Environment.GetCommandLineArgs();
            if (CheckpointProbeStage != null) gameObject.AddComponent<CheckpointSmoke>();
            else if (ProfileProbePath != null) gameObject.AddComponent<ProfilePersistenceSmoke>();
            else if (System.Array.IndexOf(args, "-signSmoke") >= 0) gameObject.AddComponent<SignWorkshopSmoke>();
            else if (System.Array.IndexOf(args, "-workshopSmoke") >= 0) gameObject.AddComponent<WorkshopSmoke>();
            else if (System.Array.IndexOf(args, "-authoredSmoke") >= 0) gameObject.AddComponent<AuthoredWorkshopSmoke>();
            else if (System.Array.IndexOf(args, "-seamSmoke") >= 0) gameObject.AddComponent<WorkshopSeamSmoke>();
            else if (System.Array.IndexOf(args, "-scannerSmoke") >= 0) gameObject.AddComponent<WorkshopScannerSmoke>();
#if WORKSHOP_BOUNDARY_QA
            else if (System.Array.IndexOf(args, "-workshopBoundaryProbe") >= 0) gameObject.AddComponent<WorkshopBoundaryProbe>();
#endif
#endif
        }

        void Prepare(ScreenState next)
        {
            Player.SetControls(false);
            Freeze(false);
            m_Timeout = Time.realtimeSinceStartup + 30f;
            m_LoadFrame = Time.frameCount;
            m_AfterLoad = next;
            State = ScreenState.Preparing;
        }

        void Update()
        {
            if (State == ScreenState.Preparing)
            {
                if (Authored?.Failure != null)
                {
                    m_RoomIssue = Authored.Failure;
                    LeaveAuthoredWorkshop();
                    return;
                }
                if (Time.frameCount > m_LoadFrame && Range.Ready && (Sign == null || Sign.Ready) &&
                    (Authored == null || Authored.Ready))
                {
                    if (m_AfterLoad == ScreenState.SignPlaying || m_AfterLoad == ScreenState.SignPaused)
                    {
                        FinishSignPreparing();
                    }
                    else if (m_AfterLoad == ScreenState.AuthoredPlaying) ResumeAuthored();
                    else if (m_AfterLoad == ScreenState.Menu || m_AfterLoad == ScreenState.AuthoredMenu)
                    {
                        Freeze(true);
                        State = m_AfterLoad;
                        if (State == ScreenState.Menu) RefreshCheckpoint();
                        Player.enabled = false;
                        Vector3 eye = new Vector3(15f, 10.5f, -15.5f);
                        transform.SetPositionAndRotation(eye, Quaternion.LookRotation(new Vector3(-6.5f, 2.5f, 0) - eye));
                    }
                    else Play();
                }
                else if (Time.realtimeSinceStartup > m_Timeout)
                {
                    if (Authored != null)
                    {
                        m_RoomIssue = "Не удалось подготовить импортированные объекты комнаты.";
                        LeaveAuthoredWorkshop();
                        return;
                    }
                    State = ScreenState.Error;
                    Debug.LogError("Workshop: полигон не подготовлен за 30 секунд.");
                }
                return;
            }
            if (State == ScreenState.Playing)
            {
                if (Keyboard.current?.escapeKey.wasPressedThisFrame == true) Pause();
                else if (Player.Captured && Keyboard.current?.fKey.wasPressedThisFrame == true)
                {
                    var em = Player.Simulation.EntityManager;
                    if (em.GetComponentData<HeldObject>(Player.Player).Target == Entity.Null
                        && Range.RestoreSample(em.GetComponentData<ToolState>(Player.Player).Focus.Entity))
                        Prepare(ScreenState.Playing);
                }
                return;
            }

            if (State == ScreenState.AuthoredPlaying) { UpdateAuthored(); return; }

            if (State == ScreenState.SignPlaying)
            {
                UpdateSignPlaying();
                return;
            }

            var key = Keyboard.current;
            if (key?.escapeKey.wasPressedThisFrame == true)
            {
                switch (State)
                {
                    case ScreenState.Paused: Play(); break;
                    case ScreenState.SignPaused: ResumeSign(); break;
                    case ScreenState.AuthoredPaused: ResumeAuthored(); break;
                    case ScreenState.AuthoredMenu: State = ScreenState.Menu; break;
                    case ScreenState.SignRecovery:
                    case ScreenState.SignCheckpoint:
                    case ScreenState.SignRestart: State = ScreenState.SignPaused; break;
                    case ScreenState.SignPreview: CancelSignPreview(); break;
                    case ScreenState.SignResult:
                        if (m_PendingSign == null) LeaveSign();
                        break;
                    case ScreenState.Settings: CloseSettings(!m_SettingsNotSaved); break;
                    case ScreenState.Stations:
                    case ScreenState.Reset: State = ScreenState.Paused; break;
                }
                return;
            }
            if (m_LastState != State)
            {
                m_Focus = 0;
                m_LastState = State;
            }

            // Проект использует только New Input System. IMGUI рисует, но не читает события устройств.
            int rows = RowCount;
            var mouse = Mouse.current;
            bool clicked = mouse?.leftButton.wasPressedThisFrame == true;
            bool drag = mouse?.leftButton.isPressed == true;
            bool accept = key?.enterKey.wasPressedThisFrame == true || key?.spaceKey.wasPressedThisFrame == true;
            if (mouse != null)
            {
                Vector2 p = MousePoint(mouse.position.ReadValue());
                if (clicked || mouse.delta.ReadValue().sqrMagnitude > 0f)
                    for (int i = 0; i < rows; i++)
                        if (RowRect(i).Contains(p)) { m_Focus = i; break; }
                if (drag && State == ScreenState.Settings && m_Focus < 3 && RowRect(m_Focus).Contains(p))
                    SetOption(m_Focus, Mathf.Clamp01((p.x - 32f) / 380f));
                if (clicked && RowRect(m_Focus).Contains(p)) accept = true;
            }
            if (key != null)
            {
                if (key.downArrowKey.wasPressedThisFrame || key.tabKey.wasPressedThisFrame) m_Focus = (m_Focus + 1) % rows;
                if (key.upArrowKey.wasPressedThisFrame) m_Focus = (m_Focus + rows - 1) % rows;
                if (State == ScreenState.Settings && m_Focus < 3)
                {
                    int d = (key.rightArrowKey.wasPressedThisFrame ? 1 : 0) - (key.leftArrowKey.wasPressedThisFrame ? 1 : 0);
                    if (d != 0) SetOption(m_Focus, Mathf.Clamp01(Option(m_Focus) + 0.05f * d));
                }
            }
            if (accept && (State != ScreenState.SignResult || Time.unscaledTime >= m_ResultInputAfter)) Activate(m_Focus);
        }

        int RowCount => State switch
        {
            ScreenState.Menu => AuthoredEntryRow + 1,
            ScreenState.AuthoredMenu => AuthoredMenuRows, ScreenState.AuthoredPaused => 4,
            ScreenState.Paused => 6, ScreenState.SignPaused => m_Checkpoints == null ? 6 : 7, ScreenState.Stations => 5,
            ScreenState.Reset => 6, ScreenState.Settings => m_SettingsNotSaved ? 7 : 6,
            ScreenState.SignRecovery => 4, ScreenState.SignRestart or ScreenState.SignPreview or ScreenState.SignCheckpoint => 2,
            ScreenState.SignResult => m_PendingSign == null ? 3 : 4, _ => 1
        };

        static float Scale => Mathf.Clamp(Mathf.Min(Screen.width / 960f, Screen.height / 600f), 0.25f, 1.8f);

        static Vector2 MousePoint(Vector2 position)
        {
            float scale = Scale;
            return new Vector2((position.x - Screen.width * 0.07f) / scale,
                (Screen.height * 0.5f - position.y) / scale + 255f);
        }

        Rect RowRect(int i)
        {
            float y = State switch
            {
                ScreenState.Menu => 226 + i * 42,
                ScreenState.AuthoredMenu => 154 + i * Mathf.Min(50, 295 / AuthoredMenuRows),
                ScreenState.AuthoredPaused => 199 + i * 56,
                ScreenState.Paused => 140 + i * 54,
                ScreenState.SignPaused => m_Checkpoints == null ? 140 + i * 54 : 123 + i * 47,
                ScreenState.SignCheckpoint => 265 + i * 54,
                ScreenState.SignRecovery or ScreenState.SignPreview or ScreenState.SignResult or ScreenState.SignRestart
                    => 210 + i * 54,
                ScreenState.Settings => 101 + i * 51,
                ScreenState.Error => 394,
                _ => 152 + i * 51
            };
            return new Rect(32, y, 380, State == ScreenState.Menu ? 39 :
                State == ScreenState.AuthoredMenu ? Mathf.Min(43, 286 / AuthoredMenuRows) : State == ScreenState.Settings ? 51 : 43);
        }

        void Activate(int i)
        {
            switch (State)
            {
                case ScreenState.Menu:
                    ActivateWorkshopMenu(i);
                    break;
                case ScreenState.AuthoredMenu:
                case ScreenState.AuthoredPaused:
                    ActivateAuthored(i);
                    break;
                case ScreenState.Paused:
                    if (i == 0) Play();
                    else if (i == 1) State = ScreenState.Stations;
                    else if (i == 2) State = ScreenState.Reset;
                    else if (i == 3) OpenSettings();
                    else if (i == 4) Restart(Station.All, true);
                    else Quit();
                    break;
                case ScreenState.SignPaused:
                case ScreenState.SignRecovery:
                case ScreenState.SignRestart:
                case ScreenState.SignCheckpoint:
                case ScreenState.SignPreview:
                case ScreenState.SignResult:
                    ActivateSign(i);
                    break;
                case ScreenState.Stations:
                    if (i == 4) State = ScreenState.Paused;
                    else { Player.Recenter(WorkshopContent.StationStart((Station)(i + 1))); Play(); }
                    break;
                case ScreenState.Reset:
                    if (i == 5) State = ScreenState.Paused;
                    else Restart((Station)i);
                    break;
                case ScreenState.Settings:
                    if (i == 3) Player.InvertY = !Player.InvertY;
                    else if (i == 4) ApplySettings(WorkshopSettings.Default);
                    else if (i == 5) CloseSettings();
                    else if (i == 6) CloseSettings(false);
                    break;
                case ScreenState.Error: Quit(); break;
            }
        }

        float Option(int i) => i switch
        {
            0 => Mathf.InverseLerp(0.03f, 0.4f, Player.LookSensitivity),
            1 => Mathf.InverseLerp(55f, 100f, m_Camera.fieldOfView),
            _ => m_Audio.Volume
        };

        void SetOption(int i, float value)
        {
            if (i == 0) Player.LookSensitivity = Mathf.Lerp(0.03f, 0.4f, value);
            else if (i == 1) m_Camera.fieldOfView = Mathf.Lerp(55, 100, value);
            else m_Audio.Volume = value;
        }

        public void Play()
        {
            if (State != ScreenState.Menu && State != ScreenState.Paused &&
                State != ScreenState.Stations && !(State == ScreenState.Preparing && Range.Ready)) return;
            if (State == ScreenState.Menu)
            {
                Player.enabled = true;
                Player.Recenter(ProceduralSandboxGenerator.StartPosition);
            }
            Freeze(false);
            State = ScreenState.Playing;
            Player.SetControls(true);
        }

        public void Pause()
        {
            if (State != ScreenState.Playing && State != ScreenState.SignPlaying) return;
            Player.SetControls(false);
            Freeze(true);
            State = State == ScreenState.SignPlaying ? ScreenState.SignPaused : ScreenState.Paused;
        }

        public void Restart(Station station, bool toMenu = false)
        {
            if (State != ScreenState.Paused && State != ScreenState.Reset) return;
            Prepare(toMenu ? ScreenState.Menu : ScreenState.Playing);
            Range.Rebuild(station);
            if (station != Station.All) Player.Recenter(WorkshopContent.StationStart(station));
        }

        void Freeze(bool freeze)
        {
            if (m_Frozen == freeze) return;
            m_Frozen = freeze;
            if (freeze)
            {
                m_PreviousSpeed = Time.timeScale;
                m_PreviousAudioPause = AudioListener.pause;
                m_PreviousSimulation = m_Group.Enabled;
                Time.timeScale = 0;
                AudioListener.pause = true;
                m_Group.Enabled = false;
            }
            else
            {
                Time.timeScale = m_PreviousSpeed;
                AudioListener.pause = m_PreviousAudioPause;
                if (m_Group != null && m_Group.World != null && m_Group.World.IsCreated)
                    m_Group.Enabled = m_PreviousSimulation;
            }
        }

        void OnApplicationFocus(bool focused)
        {
            if (!focused && !Application.isBatchMode)
            {
                if (State == ScreenState.AuthoredPlaying) PauseAuthored();
                else Pause();
            }
        }

        void OnDestroy()
        {
            Sign?.Dispose();
            Authored?.Dispose();
            RestoreRoomMood();
            Freeze(false);
        }

        void OpenSettings()
        {
            m_Return = State;
            m_SettingsAtOpen = ActiveSettings;
            m_SettingsNotSaved = false;
            State = ScreenState.Settings;
        }

        void CloseSettings(bool persist = true)
        {
            bool changed = m_SettingsNotSaved || !m_SettingsAtOpen.Equals(ActiveSettings);
            if (persist && changed && !SaveLocalSettings() && m_Profile != null)
            {
                m_SettingsNotSaved = true;
                return;
            }
            m_SettingsNotSaved = false;
            State = m_Return;
        }

        void OnGUI()
        {
            if (State == ScreenState.Playing || Event.current.type != EventType.Repaint) return;
            m_Label ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, wordWrap = true };
            var previous = GUI.matrix;
            float scale = Scale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1));
            float w = Screen.width / scale, h = Screen.height / scale;
            if (State == ScreenState.AuthoredPlaying)
            {
                DrawAuthoredHud();
                GUI.matrix = previous;
                return;
            }
            if (State == ScreenState.SignPlaying)
            {
                DrawSignHud(w, h, scale);
                GUI.matrix = previous;
                return;
            }
            Fill(new Rect(0, 0, w, h), new Color(0.01f, 0.05f, 0.08f, State == ScreenState.Menu ? 0.13f : 0.37f));
            GUI.BeginGroup(new Rect(w * 0.07f, 0.5f * (h - 510), 444, 510));
            Fill(new Rect(0, 0, 444, 510), Ink);
            Fill(new Rect(0, 0, 444, 5), Mint);
            Text(27, "МАСТЕРСКАЯ    /    01", 15, Mint);
            string title = State switch
            {
                ScreenState.Menu => "Свободный полигон", ScreenState.Paused => "Пауза",
                ScreenState.AuthoredMenu => "Лаборатории моделей", ScreenState.AuthoredPaused => Authored.Level.title,
                ScreenState.Reset => "Что восстановить?", ScreenState.Stations => "Куда перейти?",
                ScreenState.Settings => "Настройки", ScreenState.Error => "Не удалось запустить",
                ScreenState.SignPaused => "Пауза · Вывеска",
                ScreenState.SignCheckpoint => "Снимок заказа",
                ScreenState.SignRecovery => "Возврат деталей",
                ScreenState.SignRestart => "Начать заново?",
                ScreenState.SignPreview => "Пробный оттиск",
                ScreenState.SignResult => "Оттиск готов",
                _ => Sign == null ? "Готовим полигон…" : "Готовим заказ…"
            };
            Text(66, title, 30, Paper);
            switch (State)
            {
                case ScreenState.Menu:
                    Text(98, "Свободная игра или восстановление вывески.", 16, Paper);
                    if (m_CheckpointNotice != null)
                        SignText(new Rect(32, 139, 380, 24), m_CheckpointNotice, 13, Mint);
                    if (m_ProfileNotice != null)
                        SignText(new Rect(32, 165, 380, 26), m_ProfileNotice, 13, Honey);
                    if (m_SettingsNotice != null)
                        SignText(new Rect(32, 193, 380, 26), m_SettingsNotice, 13, Honey);
                    break;
                case ScreenState.AuthoredMenu:
                    SignText(new Rect(32,112,380,35), m_RoomIssue ?? "Две физические комнаты из импортированных модулей.", 14, Paper);
                    break;
                case ScreenState.AuthoredPaused:
                    Text(119, "Изменения учебной комнаты не записываются в профиль. Можно начать заново или сменить набор.", 15, Paper);
                    break;
                case ScreenState.SignCheckpoint:
                    Text(113, "Повреждения форм и места на столе останутся. Свободные детали вернутся на полку.", 16, Paper);
                    Text(163, "Начнёте у рамы. Положение, движение и сколы стен не сохраняются.", 16, Paper);
                    if (m_CheckpointNotice != null) Text(212, m_CheckpointNotice, 14, Honey);
                    break;
                case ScreenState.Paused:
                case ScreenState.SignPaused:
                    if (m_SettingsNotice != null)
                        SignText(new Rect(32, 107, 380, 29), m_SettingsNotice, 13, Honey);
                    break;
                case ScreenState.SignRecovery:
                    Text(132, m_SignNotice ?? "Возврат не чинит сколы. Утрату можно заменить.", 16, Paper);
                    break;
                case ScreenState.SignRestart:
                    Text(132, "Текущая попытка будет сброшена. Лучший оттиск не изменится.", 16, Paper);
                    break;
                case ScreenState.SignPreview:
                    Text(132, "Штриховка показывает восстановленные места. До подтверждения можно вернуться к столу.", 16, Paper);
                    break;
                case ScreenState.SignResult:
                    Text(132, m_ProfileNotice ?? "Сравните текущий и лучший оттиски.", 16, Paper);
                    break;
                case ScreenState.Stations:
                    Text(107, "Ваши изменения останутся на месте.", 14, Honey);
                    break;
                case ScreenState.Reset:
                    Text(107, "Изменения выбранного стенда будут потеряны.", 14, Honey);
                    break;
                case ScreenState.Preparing:
                    Text(136, "Проверяем геометрию, освещение и опоры", 16, Honey);
                    break;
                case ScreenState.Error:
                    Text(136, "Проверьте поддержку DirectX 11 и файлы игры.", 16, Honey);
                    break;
            }
            if (State != ScreenState.Preparing)
            {
                for (int i = 0; i < RowCount; i++)
                {
                    var r = RowRect(i);
                    bool selected = i == m_Focus;
                    if (State == ScreenState.Settings && i < 3)
                    {
                        var color = selected ? Mint : Paper;
                        Text((int)r.y - 4, i == 0 ? $"Чувствительность   {Player.LookSensitivity:0.000}" :
                            i == 1 ? $"Поле зрения   {m_Camera.fieldOfView:0}°" : $"Громкость   {m_Audio.Volume:P0}", 16, color);
                        Fill(new Rect(r.x, r.y + 42, r.width, 5), new Color32(65, 82, 91, 255));
                        float length = r.width * Option(i);
                        Fill(new Rect(r.x, r.y + 42, length, 5), color);
                        Fill(new Rect(r.x + length - 3, r.y + 37, 6, 15), color);
                    }
                    else
                    {
                        Fill(r, selected ? Mint : new Color32(48, 65, 74, 255));
                        m_Label.fontSize = 17;
                        m_Label.fontStyle = FontStyle.Bold;
                        m_Label.normal.textColor = selected ? Ink : Paper;
                        GUI.Label(new Rect(r.x + 14, r.y, r.width - 22, r.height), Caption(i), m_Label);
                    }
                }
                if (State == ScreenState.Settings && m_SettingsNotice != null)
                    Text(457, m_SettingsNotice, 13, Honey);
                else
                    Text(State == ScreenState.Menu ? 475 : 458, State == ScreenState.Settings ? "Стрелки   /   Enter    ·    Esc   сохранить" :
                        "Стрелки   /   Enter    ·    Мышь", 13, new Color32(170, 190, 192, 255));
            }
            GUI.EndGroup();
            if (State == ScreenState.SignPreview || State == ScreenState.SignResult)
                DrawSignPrints(w, h);
            GUI.matrix = previous;
        }

        static readonly string[] StartChoices = { "В мастерскую", "Заказ «Вывеска»", "Настройки", "Выйти из игры" };
        static readonly string[] PauseChoices =
            { "Продолжить", "Перейти к стенду", "Восстановить постройки…", "Настройки", "В меню  /  сбросить весь полигон", "Выйти из игры" };

        string Caption(int i) => State switch
        {
            ScreenState.Menu => MenuCaption(i),
            ScreenState.AuthoredMenu or ScreenState.AuthoredPaused => AuthoredCaption(i),
            ScreenState.Paused => PauseChoices[i],
            ScreenState.Settings => i == 3 ? "Инверсия по Y:    " + (Player.InvertY ? "Да" : "Нет") :
                i == 4 ? "Вернуть настройки по умолчанию" : i == 6 ? "Применить без записи" :
                m_SettingsNotSaved ? "Повторить сохранение" : "Сохранить и вернуться",
            ScreenState.Stations => i == 4 ? "Назад" : Names[i + 1],
            ScreenState.Reset => i == 5 ? "Назад" : Names[i],
            ScreenState.SignPaused or ScreenState.SignRecovery or ScreenState.SignRestart or ScreenState.SignCheckpoint or
                ScreenState.SignPreview or ScreenState.SignResult => SignCaption(i),
            _ => "Выйти из игры"
        };

        static void Fill(Rect rect, Color color)
        {
            var previous = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = previous;
        }

        void Text(int y, string text, int size, Color color)
        {
            m_Label.fontSize = size;
            m_Label.fontStyle = size >= 20 ? FontStyle.Bold : FontStyle.Normal;
            m_Label.normal.textColor = color;
            GUI.Label(new Rect(32, y, 385, 45), text, m_Label);
        }

        static void Quit()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }
    }
}

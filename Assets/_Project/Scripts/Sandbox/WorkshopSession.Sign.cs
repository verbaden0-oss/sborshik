using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using VoxelTear.Gameplay;

namespace VoxelTear.Sandbox
{
    public sealed partial class WorkshopSession
    {
        public SignWorkshop Sign { get; private set; }
        public SignPrint PreviewSign { get; private set; }
        public SignPrint CurrentSign { get; private set; }
        public SignPrint BestSign { get; private set; }
        int m_SignAttempts;
        string m_SignNotice;
        float m_SignNoticeUntil;

        public bool BeginSign()
        {
            if (State != ScreenState.Menu || Sign != null) return false;
            return NewSign();
        }

        bool NewSign(SignCheckpoint checkpoint = null)
        {
            m_StagedCheckpoint = null;
            m_CheckpointRevision = checkpoint?.Revision ?? m_Checkpoints?.Load().Value?.Revision ?? System.Guid.Empty;
            if (checkpoint != null) m_SignAttempts = Mathf.Max(m_SignAttempts, checkpoint.AttemptId);
            Prepare(ScreenState.SignPlaying);
            Sign?.Dispose();
            PreviewSign = CurrentSign = null;
            m_SignNotice = null;
            Player.enabled = true;
            Player.SetHome(SignWorkshop.StartPosition);
            Player.Recenter(SignWorkshop.StartPosition, true);
            try
            {
                if (checkpoint == null) m_SignAttempts = m_SignAttempts == int.MaxValue ? 1 : m_SignAttempts + 1;
                Sign = new SignWorkshop(Player, m_SignAttempts, checkpoint);
                return true;
            }
            catch (System.Exception ex)
            {
                Sign = null;
                Player.SetHome(ProceduralSandboxGenerator.StartPosition);
                Player.Recenter(ProceduralSandboxGenerator.StartPosition, true);
                Prepare(ScreenState.Menu);
                Debug.LogException(ex);
                return false;
            }
        }

        void FinishSignPreparing()
        {
            if (m_AfterLoad == ScreenState.SignPaused)
            {
                Freeze(true);
                State = ScreenState.SignPaused;
            }
            else ResumeSign();
        }

        void ResumeSign()
        {
            m_StagedCheckpoint = null;
            Freeze(false);
            State = ScreenState.SignPlaying;
            Player.SetControls(true);
        }

        public bool OpenSignPreview()
        {
            if (State != ScreenState.SignPlaying || !Sign.AtTable || !Sign.Ready) return false;
            var print = Sign.Snapshot();
            if (!print.Complete) return false;
            PreviewSign = print;
            Player.SetControls(false);
            Freeze(true);
            State = ScreenState.SignPreview;
            return true;
        }

        public bool CancelSignPreview()
        {
            if (State != ScreenState.SignPreview) return false;
            PreviewSign = null;
            ResumeSign();
            return true;
        }

        public bool ConfirmSign()
        {
            if (State != ScreenState.SignPreview || PreviewSign == null || !PreviewSign.Complete ||
                PreviewSign.AttemptKey != Sign.AttemptKey || CurrentSign != null) return false;
            CurrentSign = PreviewSign;
            PreviewSign = null;
            RecordSignInProfile(CurrentSign);
            State = ScreenState.SignResult;
            m_ResultInputAfter = Time.unscaledTime + .45f;
            return true;
        }

        public bool RetrySign()
        {
            if ((State != ScreenState.SignResult && State != ScreenState.SignRestart) || m_PendingSign != null) return false;
            return NewSign();
        }

        public bool LeaveSign(bool workshop = false)
        {
            if (Sign == null || m_PendingSign != null) return false;
            Prepare(workshop ? ScreenState.Playing : ScreenState.Menu);
            Sign.Dispose();
            Sign = null;
            m_StagedCheckpoint = null;
            PreviewSign = CurrentSign = null;
            m_SignNotice = null;
            Player.SetHome(ProceduralSandboxGenerator.StartPosition);
            Player.Recenter(ProceduralSandboxGenerator.StartPosition, true);
            return true;
        }

        void UpdateSignPlaying()
        {
            Sign.Tick();
            var key = Keyboard.current;
            if (key == null) return;
            if (key.escapeKey.wasPressedThisFrame) { Pause(); return; }
            if (!Player.ControlsActive || !Player.Captured || !Application.isFocused) return;
            if (key.rKey.wasPressedThisFrame) { Sign.ReturnPlayer(); return; }
            if (key.gKey.wasPressedThisFrame)
            {
                Pause();
                m_SignNotice = null;
                State = ScreenState.SignRecovery;
                return;
            }
            var em = Player.Simulation.EntityManager;
            if (key.tKey.wasPressedThisFrame)
            {
                var focus = em.GetComponentData<ToolState>(Player.Player).Focus.Entity;
                if (Sign.TryUnseat(focus)) Notice("Форма снята со стола.");
                else if (Sign.TryReleaseTray()) Notice("Секции отделены. Короткий проход отмечен кирпичом.");
                else Notice("Для разбора подойдите к свободному лотку и отпустите его.");
            }
            if (key.fKey.wasPressedThisFrame)
            {
                var held = em.GetComponentData<HeldObject>(Player.Player).Target;
                if (held != Entity.Null)
                {
                    if (Sign.TryPlace(held)) Notice("Форма совмещена.");
                    else Notice("Поднесите форму к её метке на столе и поверните лицом к метке.");
                }
                else if (!OpenSignPreview()) Notice("Для пробы нужны все три секции на столе.");
            }
        }

        void Notice(string text)
        {
            m_SignNotice = text;
            m_SignNoticeUntil = Time.unscaledTime + 3.5f;
        }

        void ActivateSign(int i)
        {
            switch (State)
            {
                case ScreenState.SignPaused:
                    if (i == 0) ResumeSign();
                    else if (i == 1) { m_SignNotice = null; State = ScreenState.SignRecovery; }
                    else if (i == 2) State = ScreenState.SignRestart;
                    else if (i == 3) OpenSettings();
                    else if (i == 4 && m_Checkpoints != null) OpenCheckpointConfirmation();
                    else if (i == (m_Checkpoints == null ? 4 : 5)) LeaveSign();
                    else Quit();
                    break;
                case ScreenState.SignCheckpoint:
                    if (i == 0) SaveSignCheckpoint();
                    else { m_StagedCheckpoint = null; State = ScreenState.SignPaused; }
                    break;
                case ScreenState.SignRecovery:
                    if (i == 3) { State = ScreenState.SignPaused; break; }
                    bool replacement = Sign.CanReplace(i);
                    if (replacement ? Sign.Replace(i) : Sign.Recall(i))
                    {
                        Notice(replacement ? "Штрихованная замена на полке справа от рамы." : "Форма возвращена к раме без ремонта.");
                        if (!Sign.Ready) Prepare(ScreenState.SignPlaying);
                        else ResumeSign();
                    }
                    else m_SignNotice = Sign.Seated(i) ? "Секция уже на столе. Снять её можно клавишей T." :
                        "Не удалось вернуть секцию. Освободите место у полки или отстегните лоток.";
                    break;
                case ScreenState.SignRestart:
                    if (i == 0) RetrySign(); else State = ScreenState.SignPaused;
                    break;
                case ScreenState.SignPreview:
                    if (i == 0) ConfirmSign(); else CancelSignPreview();
                    break;
                case ScreenState.SignResult:
                    if (m_PendingSign != null)
                    {
                        if (i == 0)
                        {
                            TrySaveSign();
                            m_ResultInputAfter = Time.unscaledTime + .45f;
                            break;
                        }
                        DiscardPendingSign();
                        i--;
                    }
                    if (i == 0) RetrySign(); else LeaveSign(i == 1);
                    break;
            }
        }

        static readonly string[] SignPause =
        {
            "Продолжить", "Вернуть или заменить секцию", "Начать заново…", "Настройки",
            "В меню  /  прервать попытку", "Выйти из игры"
        };

        string SignCaption(int i)
        {
            switch (State)
            {
                case ScreenState.SignPaused:
                    if (m_Checkpoints == null || i < 4) return SignPause[i];
                    return i == 4 ? "Сохранить заказ и выйти…" :
                        i == 5 ? "В меню без нового снимка" : "Выйти из игры без снимка";
                case ScreenState.SignCheckpoint: return i == 0 ? "Сохранить и вернуться в меню" : "Назад";
                case ScreenState.SignRecovery:
                    if (i == 3) return "Назад";
                    string action = Sign.Seated(i) ? "уже на столе" : Sign.CanReplace(i) ? "сделать замену" :
                        Sign.Tray != Entity.Null ? "вернуть лоток" : "вернуть на полку";
                    return $"Секция {i + 1}    ·    {action}";
                case ScreenState.SignRestart: return i == 0 ? "Сбросить попытку" : "Назад";
                case ScreenState.SignPreview: return i == 0 ? "Подтвердить оттиск" : "Вернуться к столу";
                case ScreenState.SignResult:
                    if (m_PendingSign != null)
                        return i == 0 ? "Повторить сохранение" : i == 1 ? "Повторить без записи" :
                            i == 2 ? "В мастерскую без записи" : "В меню без записи";
                    return i == 0 ? "Попробовать ещё раз" : i == 1 ? "В свободную мастерскую" : "В главное меню";
                default: return "";
            }
        }

        void DrawSignHud(float w, float h, float scale)
        {
            const float width = 422;
            int seated = Sign.SeatedCount;
            Fill(new Rect(23, 21, width, 108), Ink);
            Fill(new Rect(23, 21, width, 3), Honey);
            SignText(new Rect(38, 30, width - 30, 20), $"ЗАКАЗ 01   /   ВЫВЕСКА          {seated} ИЗ 3", 14, Honey);
            string task = !Sign.Unlocked
                ? "Снимите три светлых крепления молотком."
                : seated == 3 ? "Три секции на месте. Подойдите к столу: F — сделать пробу."
                : Sign.Tray != Entity.Null
                ? "Лоток: сломайте стопор широкой створки. Или T у лотка — три секции для короткой галереи."
                : "Перенесите секции через галерею. Подведите к пронумерованному пазу и нажмите F, удерживая форму.";
            SignText(new Rect(38, 52, width - 30, 49), task, 16, Paper);
            SignText(new Rect(38, 102, width - 30, 18), "R  К раме    ·    G  Возврат    ·    Esc  Пауза", 12, Mint);
            if (m_SignNotice != null && Time.unscaledTime < m_SignNoticeUntil)
            {
                Fill(new Rect(w * 0.5f - 252, h - 92, 504, 38), Ink);
                SignText(new Rect(w * 0.5f - 240, h - 92, 480, 38), m_SignNotice, 15, Paper);
            }

            DrawMarker(Sign.StoragePoint + new Unity.Mathematics.float3(0, 0.85f, 0), "РАМА   /   ОРИГИНАЛЫ", scale);
            DrawMarker(Sign.WidePoint + new Unity.Mathematics.float3(0, 0.85f, 0), "А   /   ШИРОКАЯ СТВОРКА", scale);
            DrawMarker(Sign.ShortPoint + new Unity.Mathematics.float3(0, 0.65f, 0), "Б   /   КОРОТКАЯ ГАЛЕРЕЯ", scale);
            if (Sign.AtTable)
            {
                for (int i = 0; i < 3; i++)
                    DrawMarker(Sign.DockPoint(i) + new Unity.Mathematics.float3(0, 0.5f, 0), Sign.Seated(i) ? $"  {i + 1} ✓" : $"  {i + 1}", scale, 26);
            }
            else DrawMarker(Sign.TablePoint + new Unity.Mathematics.float3(0, 0.83f, 0), "ПЕЧАТНЫЙ СТОЛ", scale);
        }

        void DrawMarker(Vector3 point, string title, float scale, float width = 181)
        {
            var p = m_Camera.WorldToScreenPoint(point);
            if (p.z < 0.6f || p.z > 14f || p.x < 0 || p.x > Screen.width || p.y < 0 || p.y > Screen.height) return;
            var rect = new Rect(p.x / scale - width * 0.5f, (Screen.height - p.y) / scale, width, 24);
            Fill(rect, Ink);
            SignText(new Rect(rect.x + 7, rect.y, rect.width - 7, rect.height), title, 11, Honey);
        }

        void DrawSignPrints(float w, float h)
        {
            float x = w * 0.07f + 462f;
            float width = Mathf.Min(428, w - x - 24);
            GUI.BeginGroup(new Rect(x, (h - 510) * 0.5f, width, 510));
            Fill(new Rect(0, 0, width, 510), Ink);
            Fill(new Rect(0, 0, width, 5), Honey);
            DrawPrint(State == ScreenState.SignPreview ? PreviewSign : CurrentSign, "ТЕКУЩИЙ   /   ПРОБА", 24, width);
            DrawPrint(BestSign, BestIsPersistent ? "ЛУЧШИЙ   /   В ПРОФИЛЕ" : "ЛУЧШИЙ   /   В ЭТОМ ЗАПУСКЕ", 254, width);
            GUI.EndGroup();
        }

        void DrawPrint(SignPrint print, string title, int top, float width)
        {
            SignText(new Rect(19, top, width - 38, 26), title, 14, Honey);
            var page = new Rect(19, top + 34, width - 38, 135);
            Fill(page, Paper);
            if (print == null)
            {
                SignText(new Rect(page.x + 20, page.y, page.width - 40, page.height), "Подтверждённых оттисков пока нет", 16, Ink);
                return;
            }
            const int cells = SignPattern.Count * SignPattern.Width + SignPattern.Count - 1;
            float u = Mathf.Min((page.width - 34) / cells, 11);
            float x0 = page.center.x - u * cells * 0.5f, y0 = page.center.y - SignPattern.Height * u * 0.5f;
            for (int section = 0; section < SignPattern.Count; section++)
            for (int row = 0; row < SignPattern.Height; row++)
            for (int col = 0; col < SignPattern.Width; col++)
            {
                if (!SignPattern.IsMarked(section, col, row)) continue;
                float x = x0 + (section * (SignPattern.Width + 1) + col) * u, y = y0 + (SignPattern.Height - row - 1) * u;
                if (print.Authentic(section, col, row)) Fill(new Rect(x, y, u, u), Ink);
                else
                {
                    Fill(new Rect(x, y, u, u), new Color32(239, 205, 166, 255));
                    for (int n = 0; n < 4; n++)
                        Fill(new Rect(x + (3 - n) * u * .25f, y + n * u * .25f, u * .25f, 1.5f),
                            new Color32(141, 77, 48, 255));
                }
            }
            float percent = (print.Original * 1000 / print.Total) / 10f;
            string quality = print.WithoutLoss ? "Без потерь" : print.Excellent ? "Отличная работа" :
                print.Original == 0 ? "Реконструкция" : "Со следами восстановления";
            SignText(new Rect(page.x, top + 179, page.width, 27), $"{quality}  ·  {percent:0.#}%  ({print.Original}/{print.Total})", 15,
                print.WithoutLoss ? Mint : Paper);
        }

        void SignText(Rect rect, string text, int size, Color color)
        {
            m_Label.fontSize = size;
            m_Label.fontStyle = size <= 12 ? FontStyle.Normal : FontStyle.Bold;
            m_Label.normal.textColor = color;
            GUI.Label(rect, text, m_Label);
        }
    }
}

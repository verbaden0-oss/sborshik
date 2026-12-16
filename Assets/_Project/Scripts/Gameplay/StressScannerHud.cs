using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.Gameplay
{
    /// <summary>HUD не создаёт Canvas/объект на каждый заряд. Данные считываются из ECS один раз за кадр.</summary>
    [RequireComponent(typeof(FpsPlayerController))]
    public sealed class StressScannerHud : MonoBehaviour
    {
        static readonly string[] Tools = { "КУВАЛДА", "ДРОБОВИК", "ЗАРЯДЫ", "СКАНЕР" };
        static readonly string[] Materials =
            { "Воздух", "Стекло", "Древесина", "Твёрдая древесина", "Кирпич", "Бетон", "Арматура", "Основание" };
        static readonly Color Dark = new Color(0.035f, 0.06f, 0.09f, 0.93f);
        static readonly Color Accent = new Color(0.98f, 0.74f, 0.23f);
        static readonly Color Cyan = new Color(0.42f, 0.93f, 0.89f);
        const string Keyword = "_STRESS_DEBUG_ON";
        FpsPlayerController m_Player;
        Camera m_Camera;
        GUIStyle m_Text;
        bool m_Scanner;

        void Awake()
        {
            m_Player = GetComponent<FpsPlayerController>();
            m_Camera = GetComponent<Camera>();
        }

        void Update()
        {
            bool enabledNow = m_Player.Tool == DemolitionTool.Scanner;
            if (enabledNow == m_Scanner) return;
            if (enabledNow) Shader.EnableKeyword(Keyword);
            else Shader.DisableKeyword(Keyword);
            m_Scanner = enabledNow;
        }

        void OnDisable()
        {
            if (m_Scanner) Shader.DisableKeyword(Keyword);
            m_Scanner = false;
        }

        void OnGUI()
        {
            if (Event.current.type != EventType.Repaint || m_Player == null || !m_Player.ControlsActive || m_Player.Simulation == null ||
                !m_Player.Simulation.IsCreated) return;
            var em = m_Player.Simulation.EntityManager;
            var e = m_Player.Player;
            if (!em.HasComponent<ToolState>(e)) return;
            var tool = em.GetComponentData<ToolState>(e);
            var held = em.GetComponentData<HeldObject>(e);
            var charges = em.GetBuffer<PlacedCharge>(e, true);
            m_Text ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, wordWrap = false };
            var previous = GUI.matrix;
            float scale = math.clamp(math.min(Screen.width / 1100f, Screen.height / 670f), 0.55f, 1.5f);
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1));
            float w = Screen.width / scale, h = Screen.height / scale;
            float x = w * 0.5f, y = h * 0.5f;
            var color = m_Scanner ? Cyan : Accent;

            for (int i = 0; i < charges.Length; i++)
            {
                var p = m_Camera.WorldToScreenPoint(charges[i].WorldPosition);
                if (p.z <= 0f) continue;
                float cx = p.x / scale, cy = h - p.y / scale;
                Box(cx - 10, cy - 10, 20, 20, Accent);
                Label(cx - 4, cy - 11, 16, (i + 1).ToString(), Dark, 14);
            }
            Box(22, 22, 234, 40, Dark);
            Box(22, 22, 4, 40, color);
            Label(36, 31, 220, "ПОЛИГОН  /  " + Tools[(int)m_Player.Tool - 1], color, 14);
            if (m_Scanner && tool.Focus.Entity != Entity.Null)
            {
                Box(22, 65, 234, 113, Dark);
                byte id = tool.Focus.Material;
                string material = id < Materials.Length ? Materials[id] : "Материал " + id;
                Label(36, 72, 215, material + "   " + tool.Focus.Distance.ToString("0.0") + " м", Color.white, 16);
                Label(36, 97, 215, math.isfinite(tool.Hardness) && math.isfinite(tool.Mass)
                    ? $"Порог {tool.Hardness:0} Дж  •  {tool.Mass:0.#} кг" : "Неподвижное основание", Color.white, 13);
                Label(36, 122, 215, tool.Calculating ? "Расчёт нагрузки…" : tool.StressKnown
                    ? $"Нагрузка: {tool.Stress:P0}" : "Нет расчёта нагрузки", color, 13);
                if (tool.StressKnown)
                {
                    Box(36, 153, 205, 6, Color.gray);
                    Box(36, 153, 205 * math.saturate(tool.Stress), 6, Color.Lerp(Cyan, Color.red, math.saturate(tool.Stress)));
                }
            }
            Box(x - 10, y - 1, 6, 2, Color.white);
            Box(x + 4, y - 1, 6, 2, Color.white);
            Box(x - 1, y - 10, 2, 6, Color.white);
            Box(x - 1, y + 4, 2, 6, Color.white);
            if (tool.SwingAt > 0) Box(x - 3, y - 3, 6, 6, Accent);
            if (!m_Scanner && tool.Focus.Entity != Entity.Null && held.Target == Entity.Null)
            {
                byte id = tool.Focus.Material;
                string action = m_Player.Tool switch
                {
                    DemolitionTool.Hammer => tool.Focus.Distance <= 2.6f ? "ЛКМ   Сколоть" : "Подойдите ближе",
                    DemolitionTool.Charge => tool.Focus.Distance <= 25f ? "ЛКМ   Установить" : "Подойдите ближе",
                    _ => tool.Focus.Distance <= 25f ? "ЛКМ   Применить" : "Подойдите ближе"
                };
                if (id == VoxelMaterialIds.BedrockAnchor) action = "Прочное основание";
                else if (tool.Portable && tool.Focus.Distance <= 4.5f) action = "E   Взять";
                string name = id < Materials.Length ? Materials[id] : "Материал " + id;
                Box(x - 130, y + 51, 260, 34, Dark);
                Label(x - 119, y + 57, 250, name + "   ·   " + action, Color.white, 13);
            }
            if (held.Target == Entity.Null && em.HasComponent<SandboxOwner>(tool.Focus.Entity)
                && em.GetComponentData<SandboxOwner>(tool.Focus.Entity).SampleId != 0)
            {
                Box(x - 130, y + 86, 260, 27, Dark);
                Label(x - 119, y + 88, 248, "F    Восстановить образец", Cyan, 13);
            }
            if (held.Overweight) Label(x + 18, y + 6, 230, "Тяжелее 150 кг", Accent, 15);
            if (held.Target != Entity.Null)
            {
                Box(x - 155, y + 51, 310, 34, Dark);
                Label(x - 141, y + 57, 290, "Q   Поворот    ·    ЛКМ   Бросить", Cyan, 15);
            }
            for (int i = 0; i < 4; i++)
            {
                float left = x - 290 + i * 146;
                bool active = i + 1 == (int)m_Player.Tool;
                Box(left, h - 76, 142, 38, active ? color : Dark);
                Label(left + 10, h - 68, 130, (i + 1) + "   " + Tools[i] + (i == 2 ? "   " + charges.Length : ""),
                    active ? Dark : Color.white, 13);
            }
            Box(x - 290, h - 35, 580, 25, Dark);
            Label(x - 279, h - 34, 566, "WASD  ходьба    Shift  бег    Space  прыжок    E  захват    ПКМ  подрыв    R  на старт    Esc  меню", Color.white, 12);

            GUI.matrix = previous;
        }

        void Label(float x, float y, float width, string label, Color color, int size)
        {
            m_Text.normal.textColor = color;
            m_Text.fontSize = size;
            m_Text.fontStyle = size >= 14 ? FontStyle.Bold : FontStyle.Normal;
            GUI.Label(new Rect(x, y, width, 22), label, m_Text);
        }

        static void Box(float x, float y, float w, float h, Color color)
        {
            var previous = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);
            GUI.color = previous;
        }
    }
}

using System;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;

namespace VoxelTear.Sandbox
{
    public sealed partial class WorkshopSession
    {
        WorkshopRoomCatalog m_RoomCatalog;
        string m_RoomIssue;
        Light m_RoomLight;
        Color m_OriginalRoomTint;
        float m_OriginalRoomIntensity;
        bool m_RoomMood;
        internal AuthoredWorkshopRun Authored { get; private set; }

        void LoadAuthoredCatalog()
        {
            try { m_RoomCatalog = WorkshopRoomCatalog.Load(); }
            catch (System.IO.InvalidDataException ex) { m_RoomIssue = ex.Message; }
        }

        int AuthoredMenuRows => (m_RoomCatalog?.Levels.Count ?? 0) + 1;
        int AuthoredEntryRow => PendingCheckpoint == null ? 4 : 5;

        internal bool OpenAuthoredWorkshop(string levelId)
        {
            if (State != ScreenState.Menu && State != ScreenState.AuthoredMenu) return false;
            var level = m_RoomCatalog?.Find(levelId);
            if (level == null) return false;
            return StartAuthored(level);
        }

        bool StartAuthored(WorkshopRoomLevel level)
        {
            if (Sign != null || m_RoomCatalog == null) return false;
            Prepare(ScreenState.AuthoredPlaying);
            Authored?.Dispose();
            Authored = null;
            m_RoomIssue = null;
            try
            {
                Authored = new AuthoredWorkshopRun(Player.Simulation, m_RoomCatalog, level);
                Player.enabled = true;
                Player.SetHome(Authored.Return, level.returnYaw);
                Player.Recenter(Authored.Start, true, level.entryYaw);
                ApplyRoomMood(level);
                return true;
            }
            catch (Exception ex)
            {
                m_RoomIssue = ex.Message;
                LeaveAuthoredWorkshop();
                return false;
            }
        }

        internal bool LeaveAuthoredWorkshop(bool toSelector = true)
        {
            if (Authored == null && State != ScreenState.Preparing) return false;
            Prepare(toSelector ? ScreenState.AuthoredMenu : ScreenState.Menu);
            Authored?.Dispose();
            Authored = null;
            RestoreRoomMood();
            Player.SetHome(ProceduralSandboxGenerator.StartPosition);
            Player.Recenter(ProceduralSandboxGenerator.StartPosition, true);
            return true;
        }

#if WORKSHOP_BOUNDARY_QA
        internal void SetBoundarySimulation(bool run)
        {
            if (State != ScreenState.Menu) throw new InvalidOperationException("Boundary measurement requires free Workshop menu.");
            Freeze(!run);
        }
#endif

        void ResumeAuthored()
        {
            Freeze(false);
            State = ScreenState.AuthoredPlaying;
            Player.SetControls(true);
        }

        void UpdateAuthored()
        {
            if (Keyboard.current?.escapeKey.wasPressedThisFrame == true) { PauseAuthored(); return; }
            var em = Player.Simulation.EntityManager;
            float3 at = em.GetComponentData<LocalTransform>(Player.Player).Position - WorkshopRoomCatalog.Origin;
            if (math.any(at < (float3)Authored.Level.min) || math.any(at > (float3)Authored.Level.max))
                Player.Recenter(Authored.Return, yaw: Authored.Level.returnYaw);
        }

        void PauseAuthored()
        {
            if (State != ScreenState.AuthoredPlaying) return;
            Player.SetControls(false);
            Freeze(true);
            State = ScreenState.AuthoredPaused;
        }

        void ActivateAuthored(int i)
        {
            if (State == ScreenState.AuthoredMenu)
            {
                if (m_RoomCatalog == null || i >= m_RoomCatalog.Levels.Count) State = ScreenState.Menu;
                else OpenAuthoredWorkshop(m_RoomCatalog.Levels[i].id);
            }
            else if (State == ScreenState.AuthoredPaused)
            {
                if (i == 0) ResumeAuthored();
                else if (i == 1) StartAuthored(Authored.Level);
                else LeaveAuthoredWorkshop(i == 2);
            }
        }

        string AuthoredCaption(int i)
        {
            if (State == ScreenState.AuthoredMenu)
                return m_RoomCatalog != null && i < m_RoomCatalog.Levels.Count ? m_RoomCatalog.Levels[i].title : "Назад";
            return i == 0 ? "Продолжить" : i == 1 ? "Восстановить комнату" : i == 2 ? "Другая лаборатория" : "В главное меню";
        }

        void DrawAuthoredHud()
        {
            var level = Authored.Level;
            Fill(new Rect(24,22,424,118),Ink);
            Fill(new Rect(24,22,424,3), Authored.Completed ? Mint : Honey);
            SignText(new Rect(39,31,394,23), "ЛАБОРАТОРИЯ    /    " + level.title.ToUpperInvariant(), 14, Mint);
            string progress = Authored.Completed ? "Опыт завершён. Можно продолжать." :
                $"Образец: снято {Mathf.Min(Authored.Removed,level.goalCells)} из {level.goalCells}";
            SignText(new Rect(39,56,394,25), progress, 16, Authored.Completed ? Mint : Paper);
            SignText(new Rect(39,83,394,31), Authored.Completed ? "Esc — восстановить комнату или выбрать другую." : level.brief, 13, Paper);
            SignText(new Rect(39,115,394,18), "R  Безопасная точка     ·     Esc  Меню комнаты", 12, Honey);
        }

        void ApplyRoomMood(WorkshopRoomLevel level)
        {
            if (!m_RoomMood)
            {
                foreach (var root in gameObject.scene.GetRootGameObjects())
                foreach (var light in root.GetComponentsInChildren<Light>())
                    if (m_RoomLight == null && light.enabled && light.type == LightType.Directional)
                        m_RoomLight = light;
                if (m_RoomLight != null)
                {
                    m_OriginalRoomTint = m_RoomLight.color;
                    m_OriginalRoomIntensity = m_RoomLight.intensity;
                }
                m_RoomMood = true;
            }
            if (m_RoomLight != null)
            {
                m_RoomLight.color = level.lightTint;
                m_RoomLight.intensity = level.lightIntensity;
            }
            m_Audio.ZoneGain = level.soundGain;
        }

        void RestoreRoomMood()
        {
            if (!m_RoomMood) return;
            if (m_RoomLight != null)
            {
                m_RoomLight.color = m_OriginalRoomTint;
                m_RoomLight.intensity = m_OriginalRoomIntensity;
            }
            if (m_Audio != null) m_Audio.ZoneGain = 1f;
            m_RoomMood = false;
        }
    }
}

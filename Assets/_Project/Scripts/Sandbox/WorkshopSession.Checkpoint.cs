using System;
using UnityEngine;

namespace VoxelTear.Sandbox
{
    public sealed partial class WorkshopSession
    {
        WorkshopCheckpointStore m_Checkpoints;
        SignCheckpoint m_StagedCheckpoint;
        Guid m_CheckpointRevision;
        string m_CheckpointNotice;
        internal SignCheckpoint PendingCheckpoint { get; private set; }

#if UNITY_EDITOR
        internal void UseIsolatedProfileForTests(string path)
        {
            if (State != ScreenState.Menu) throw new InvalidOperationException("Prepare the live Workshop menu first.");
            SetPersistenceDirectory(path);
            BestSign = m_SavedBest = m_Profile.LoadBest().Value;
            var settings = m_Profile.LoadSettings().Value;
            if (settings.Valid) ApplySettings(settings);
            RefreshCheckpoint();
        }
#endif

        void SetPersistenceDirectory(string path)
        {
            m_Profile = new WorkshopProfileStore(path);
#if WORKSHOP_CHECKPOINT_INTERRUPT_QA
            if (CheckpointProbeStage == "interrupt" && ProfileProbePath == path)
            {
                m_Checkpoints = new WorkshopCheckpointStore(path, CheckpointInterruptProbe.Hook(path, m_CheckpointProbeNonce));
                return;
            }
#endif
            m_Checkpoints = new WorkshopCheckpointStore(path);
        }

        void RefreshCheckpoint()
        {
            if (m_Checkpoints == null) return;
            var loaded = m_Checkpoints.Resumable();
            PendingCheckpoint = loaded.Value;
            m_CheckpointNotice = loaded.Status switch
            {
                StoreStatus.Backup => "Доступна предыдущая копия снимка заказа.",
                StoreStatus.Future => "Снимок от другой версии. Файл не изменён.",
                StoreStatus.Corrupt => "Снимок повреждён. Можно начать новый заказ.",
                StoreStatus.Unavailable => "Нельзя надёжно проверить сохранённую попытку.",
                StoreStatus.Loaded when loaded.Value != null => "Есть сохранённая попытка «Вывески».",
                _ => null
            };
        }

        internal bool ContinueSignCheckpoint()
        {
            if (State != ScreenState.Menu || Sign != null || m_Checkpoints == null) return false;
            RefreshCheckpoint();
            if (PendingCheckpoint == null) return false;
            return NewSign(PendingCheckpoint);
        }

        void OpenCheckpointConfirmation()
        {
            m_StagedCheckpoint = null;
            m_CheckpointNotice = m_Checkpoints.Load().Value is { Terminal: false } old && old.AttemptKey != Sign.AttemptKey
                ? "Предыдущий снимок заказа будет заменён." : null;
            State = ScreenState.SignCheckpoint;
        }

        internal bool SaveSignCheckpoint()
        {
            if (m_Checkpoints == null || Sign == null || (State != ScreenState.SignPaused && State != ScreenState.SignCheckpoint))
                return false;
            m_StagedCheckpoint ??= Sign.CreateCheckpoint();
            if (m_StagedCheckpoint == null)
            {
                m_CheckpointNotice = "Снимок недоступен. Завершите обработку и уберите установленные заряды.";
                return false;
            }
            var outcome = m_Checkpoints.Save(m_StagedCheckpoint, m_CheckpointRevision);
            if (!outcome.Committed)
            {
                m_CheckpointNotice = outcome.Status == WriteStatus.Protected
                    ? "Снимок защищён или изменился. Старый файл оставлен."
                    : "Не удалось записать снимок. Можно повторить.";
                return false;
            }
            m_StagedCheckpoint = null;
            return LeaveSign();
        }

        string MenuCaption(int row)
        {
            if (row == AuthoredEntryRow) return "Лаборатории моделей";
            if (PendingCheckpoint == null) return StartChoices[row];
            return row == 1 ? "Новый заказ «Вывеска»" : row == 2 ? "Продолжить «Вывеску»" :
                StartChoices[row >= 3 ? row - 1 : row];
        }

        void ActivateWorkshopMenu(int row)
        {
            if (row == AuthoredEntryRow) { State = ScreenState.AuthoredMenu; return; }
            if (PendingCheckpoint != null && row == 2) { ContinueSignCheckpoint(); return; }
            if (PendingCheckpoint != null && row >= 3) row--;
            if (row == 0) Play();
            else if (row == 1) BeginSign();
            else if (row == 2) OpenSettings();
            else Quit();
        }
    }
}

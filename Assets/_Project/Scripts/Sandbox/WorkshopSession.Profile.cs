using System;
using System.IO;
using UnityEngine;

namespace VoxelTear.Sandbox
{
    public sealed partial class WorkshopSession
    {
        WorkshopProfileStore m_Profile;
        SignPrint m_PendingSign, m_SavedBest;
        string m_ProfileNotice, m_SettingsNotice;
        internal string ProfileProbePath { get; private set; }
        internal bool ProfileProbeWrites { get; private set; }
        internal string CheckpointProbeStage { get; private set; }
#if WORKSHOP_CHECKPOINT_INTERRUPT_QA
        string m_CheckpointProbeNonce;
#endif
        internal bool BestIsPersistent => BestSign != null && BestSign.AttemptKey == m_SavedBest?.AttemptKey;
        internal WorkshopSettings ActiveSettings => new WorkshopSettings(Player.LookSensitivity, m_Camera.fieldOfView,
            Player.InvertY, m_Audio.Volume);

        bool LoadLocalData()
        {
            var options = WorkshopSettings.Default;
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
            var args = Environment.GetCommandLineArgs();
            int profileProbe = Array.IndexOf(args, "-profileSmoke");
            int checkpointProbe = Array.IndexOf(args, "-checkpointSmoke");
            int probe = checkpointProbe >= 0 ? checkpointProbe : profileProbe;
            bool diagnostic = probe >= 0 || Array.IndexOf(args, "-signSmoke") >= 0 || Array.IndexOf(args, "-workshopSmoke") >= 0 ||
                Array.IndexOf(args, "-authoredSmoke") >= 0 || Array.IndexOf(args, "-seamSmoke") >= 0 ||
                Array.IndexOf(args, "-scannerSmoke") >= 0;
#if WORKSHOP_BOUNDARY_QA
            diagnostic |= Array.IndexOf(args, "-workshopBoundaryProbe") >= 0;
#endif
            if (probe >= 0 && ((profileProbe >= 0 && checkpointProbe >= 0) || !ConfigureProfileProbe(args, probe, checkpointProbe >= 0)))
            {
                Debug.LogError("Workshop: неверный или небезопасный каталог автономной проверки профиля.");
                State = ScreenState.Error;
                Application.Quit(1);
                return false;
            }

            // No diagnostic, including the older modes, reads or writes the player's live profile.
            if (!diagnostic || ProfileProbePath != null)
            {
                string root = ProfileProbePath ?? Path.Combine(Application.persistentDataPath, "Workshop");
                SetPersistenceDirectory(root);
                var prints = m_Profile.LoadBest();
                BestSign = m_SavedBest = prints.Value;
                m_ProfileNotice = ProfileReadMessage(prints.Status);
                var settings = m_Profile.LoadSettings();
                m_SettingsNotice = SettingsReadMessage(settings.Status);
                if (settings.Value.Valid) options = settings.Value;
                else if (!diagnostic && settings.Status == StoreStatus.Missing && ReadLegacyOptions(out var migrated))
                {
                    var migration = m_Profile.MigrateSettingsIfMissing(migrated);
                    options = migration.Value.Valid ? migration.Value : migrated;
                    if (!migration.Committed)
                        m_SettingsNotice = "Прежние настройки пока не перенесены.";
                }
            }
#endif
            ApplySettings(options);
            return true;
        }

        static string ProfileReadMessage(StoreStatus status) => status switch
        {
            StoreStatus.Backup => "Оттиск загружен из резервной копии.",
            StoreStatus.Future => "Профиль новее этой игры. Исходный файл защищён.",
            StoreStatus.Corrupt => "Профиль повреждён. Можно играть без записи.",
            StoreStatus.Unavailable => "Профиль недоступен. Можно играть временно.",
            _ => null
        };

        static string SettingsReadMessage(StoreStatus status) => status switch
        {
            StoreStatus.Backup => "Настройки загружены из резервной копии.",
            StoreStatus.Future => "Настройки новее игры. Файл защищён.",
            StoreStatus.Corrupt or StoreStatus.Unavailable => "Сохранённые настройки недоступны.",
            _ => null
        };

        static bool ReadLegacyOptions(out WorkshopSettings migrated)
        {
            const string look = "workshop.look", fov = "workshop.fov", inverse = "workshop.invert", volume = "workshop.volume";
            var defaults = WorkshopSettings.Default;
            migrated = new WorkshopSettings(
                LegacyNumber(PlayerPrefs.GetFloat(look, defaults.Sensitivity), defaults.Sensitivity, .03f, .4f),
                LegacyNumber(PlayerPrefs.GetFloat(fov, defaults.Fov), defaults.Fov, 55, 100),
                PlayerPrefs.GetInt(inverse, 0) != 0,
                LegacyNumber(PlayerPrefs.GetFloat(volume, defaults.Volume), defaults.Volume, 0, 1));
            return PlayerPrefs.HasKey(look) || PlayerPrefs.HasKey(fov) || PlayerPrefs.HasKey(inverse) || PlayerPrefs.HasKey(volume);
        }

        static float LegacyNumber(float value, float fallback, float low, float high) =>
            float.IsNaN(value) || float.IsInfinity(value) ? fallback : Mathf.Clamp(value, low, high);

        bool ConfigureProfileProbe(string[] args, int probe, bool checkpoint)
        {
            int token = Array.IndexOf(args, "-profileToken");
            if (probe + 1 >= args.Length || token < 0 || token + 1 >= args.Length ||
                !Guid.TryParseExact(args[token + 1], "N", out Guid key) || key == Guid.Empty) return false;
            string stage = args[probe + 1];
            bool checkpointMode = checkpoint && (stage == "peek" || stage == "stale" || stage == "incompatible");
#if WORKSHOP_CHECKPOINT_INTERRUPT_QA
            checkpointMode |= checkpoint && (stage == "resave" || stage == "interrupt");
#endif
            if (stage != "write" && stage != "read" && !checkpointMode) return false;
            ProfileProbeWrites = stage == "write";
            CheckpointProbeStage = checkpoint ? stage : null;
            try
            {
                // A distinct nonce and a project-local output only. Never use the live directory for QA.
                var logs = new DirectoryInfo(Path.Combine(Directory.GetCurrentDirectory(), "Logs"));
                if (!logs.Exists || (logs.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                var probeFolder = new DirectoryInfo(Path.Combine(logs.FullName, "ProfileQA-" + key.ToString("N")));
                if (File.Exists(probeFolder.FullName) ||
                    (probeFolder.Exists && (probeFolder.Attributes & FileAttributes.ReparsePoint) != 0) ||
                    (!ProfileProbeWrites && !probeFolder.Exists) || (!checkpoint && ProfileProbeWrites && probeFolder.Exists)) return false;
                foreach (string file in new[] { WorkshopProfileStore.ProfileFileName, WorkshopProfileStore.SettingsFileName, WorkshopCheckpointStore.FileName })
                foreach (string suffix in new[] { "", ".bak", ".lock" })
                {
                    string path = Path.Combine(probeFolder.FullName, file + suffix);
                    if (Directory.Exists(path) || (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
                        return false;
                }
                if (probeFolder.FullName.StartsWith(Path.GetFullPath(Application.persistentDataPath) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase)) return false;
                ProfileProbePath = probeFolder.FullName;
#if WORKSHOP_CHECKPOINT_INTERRUPT_QA
                m_CheckpointProbeNonce = key.ToString("N");
#endif
                return true;
            }
            catch (Exception e) when (WorkshopAtomicFile<WorkshopSettings>.ExpectedIo(e)) { return false; }
        }

        internal void ApplySettings(WorkshopSettings settings)
        {
            if (!settings.Valid) return;
            Player.LookSensitivity = settings.Sensitivity;
            Player.InvertY = settings.InvertY;
            m_Camera.fieldOfView = settings.Fov;
            m_Audio.Volume = settings.Volume;
        }

        internal bool SaveLocalSettings()
        {
            if (m_Profile == null)
            {
                m_SettingsNotice = "Настройки действуют только в этом запуске.";
                return false;
            }
            var result = m_Profile.SaveSettings(ActiveSettings);
            m_SettingsNotice = result.Committed ? null :
                result.Status == WriteStatus.Protected ? "Файл настроек защищён; изменения временные." :
                "Настройки применены, но не записаны.";
            return result.Committed;
        }

        void RecordSignInProfile(SignPrint confirmed)
        {
            if (WorkshopProfileStore.Better(confirmed, BestSign)) BestSign = confirmed;
            if (m_Profile == null)
            {
                m_ProfileNotice = "Оттиск доступен только до выхода из игры.";
                return;
            }
            m_PendingSign = confirmed;
            TrySaveSign();
        }

        bool TrySaveSign()
        {
            if (m_Profile == null || m_PendingSign == null) return false;
            var outcome = m_Profile.RecordBest(m_PendingSign);
            if (outcome.Value != null)
            {
                m_SavedBest = outcome.Value;
                if (WorkshopProfileStore.Better(m_SavedBest, BestSign)) BestSign = m_SavedBest;
            }
            if (!outcome.Committed)
            {
                m_ProfileNotice = outcome.Status == WriteStatus.Protected
                    ? "Файл профиля защищён. Этот оттиск пока не записан."
                    : "Не удалось записать оттиск. Повторите или выйдите без записи.";
                return false;
            }
            m_PendingSign = null;
            // The durable receipt wins even if the optional tombstone cannot be written.
            m_Checkpoints?.Consume(CurrentSign.AttemptKey);
            // The canonical file owns the tie rule, including a competing process's result.
            BestSign = m_SavedBest;
            m_ProfileNotice = outcome.Status == WriteStatus.Saved ? "Новый лучший оттиск сохранён." :
                "Попытка записана. Лучший оттиск не изменился.";
            return true;
        }

        void DiscardPendingSign()
        {
            if (m_PendingSign == null) return;
            m_PendingSign = null;
            BestSign = m_SavedBest;
            m_ProfileNotice = "Попытка не записана. Сохранённый оттиск не изменился.";
        }
    }
}

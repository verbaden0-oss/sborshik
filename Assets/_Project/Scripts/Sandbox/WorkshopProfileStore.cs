using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace VoxelTear.Sandbox
{
    internal readonly struct WorkshopSettings : IEquatable<WorkshopSettings>
    {
        public readonly float Sensitivity, Fov, Volume;
        public readonly bool InvertY;
        public static WorkshopSettings Default => new WorkshopSettings(.105f, 72, false, .6f);
        public WorkshopSettings(float sensitivity, float fov, bool invertY, float volume)
        { Sensitivity = sensitivity; Fov = fov; InvertY = invertY; Volume = volume; }
        public bool Valid => Sensitivity >= .03f && Sensitivity <= .40f && Fov >= 55 && Fov <= 100 && Volume >= 0 && Volume <= 1;
        public bool Equals(WorkshopSettings other) => Sensitivity == other.Sensitivity && Fov == other.Fov &&
            InvertY == other.InvertY && Volume == other.Volume;
    }

    /// <summary>
    /// Per-order best print and completed-attempt receipts. No mid-order checkpoint or scene entities.
    /// Settings live in their own versioned file; one damaged record cannot discard another record.
    /// </summary>
    internal sealed class WorkshopProfileStore
    {
        public const string ProfileFileName = "signboard.vtp";
        public const string SettingsFileName = "settings.vts";
        // A geometry revision can make an in-progress checkpoint incompatible without invalidating the print rules.
        const string Level = "level=" + WorkshopContent.SignLevelId + ":1";
        const string Controls = "controls=ru-RU keyboard.mouse.v1";
        const int MaxReceipts = 8192;
        static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
        readonly WorkshopAtomicFile<Record> m_Print;
        readonly WorkshopAtomicFile<WorkshopSettings> m_Settings;

        sealed class Record
        {
            public readonly SignPrint Best;
            public readonly Guid[] Receipts;
            public Record(SignPrint best, Guid[] receipts) { Best = best; Receipts = receipts; }
        }

        internal WorkshopProfileStore(string directory, Action<SaveStage> interrupt = null)
        {
            m_Print = new WorkshopAtomicFile<Record>(Path.Combine(directory, ProfileFileName),
                "VT-WORKSHOP-SIGN", EncodePrint, DecodePrint, interrupt);
            m_Settings = new WorkshopAtomicFile<WorkshopSettings>(Path.Combine(directory, SettingsFileName),
                "VT-WORKSHOP-SETTINGS", EncodeSettings, DecodeSettings, interrupt);
        }

        public StoreLoad<SignPrint> LoadBest()
        {
            var data = m_Print.Load();
            return new StoreLoad<SignPrint>(data.Status, data.Value?.Best, data.Value?.Receipts.Length ?? 0);
        }

        internal AttemptReceipt CheckAttempt(Guid key)
        {
            var profile = m_Print.Load();
            if ((profile.Value != null && Array.IndexOf(profile.Value.Receipts, key) >= 0) ||
                m_Print.BackupMatches(saved => Array.IndexOf(saved.Receipts, key) >= 0))
                return AttemptReceipt.Recorded;
            return profile.Status == StoreStatus.Missing || profile.Status == StoreStatus.Loaded
                ? AttemptReceipt.Missing : AttemptReceipt.Uncertain;
        }

        public StoreWrite<SignPrint> RecordBest(SignPrint candidate)
        {
            if (!ValidPrint(candidate)) return new StoreWrite<SignPrint>(WriteStatus.Invalid, LoadBest().Value);
            var write = m_Print.Apply(previous =>
            {
                var saved = previous.Value;
                if (saved != null && Array.IndexOf(saved.Receipts, candidate.AttemptKey) >= 0)
                    return new SaveChange<Record>(WriteStatus.Unchanged, saved);
                int count = saved?.Receipts.Length ?? 0;
                if (count >= MaxReceipts) return new SaveChange<Record>(WriteStatus.Failed, saved);
                bool improvement = saved == null || Better(candidate, saved.Best);
                var receipts = new Guid[count + 1];
                if (count != 0) Array.Copy(saved.Receipts, receipts, count);
                receipts[count] = candidate.AttemptKey;
                return new SaveChange<Record>(improvement ? WriteStatus.Saved : WriteStatus.Unchanged,
                    new Record(improvement ? candidate : saved.Best, receipts), write: true);
            });
            return new StoreWrite<SignPrint>(write.Status, write.Value?.Best);
        }

        public StoreLoad<WorkshopSettings> LoadSettings() => m_Settings.Load();

        public StoreWrite<WorkshopSettings> MigrateSettingsIfMissing(WorkshopSettings legacy)
        {
            if (!legacy.Valid) return new StoreWrite<WorkshopSettings>(WriteStatus.Invalid, LoadSettings().Value);
            return m_Settings.Apply(previous => previous.Status == StoreStatus.Missing
                ? new SaveChange<WorkshopSettings>(WriteStatus.Saved, legacy, write: true)
                : new SaveChange<WorkshopSettings>(WriteStatus.Unchanged, previous.Value));
        }

        public StoreWrite<WorkshopSettings> SaveSettings(WorkshopSettings value)
        {
            if (!value.Valid) return new StoreWrite<WorkshopSettings>(WriteStatus.Invalid, LoadSettings().Value);
            return m_Settings.Apply(previous => previous.Value.Valid && previous.Value.Equals(value)
                ? new SaveChange<WorkshopSettings>(WriteStatus.Unchanged, previous.Value)
                : new SaveChange<WorkshopSettings>(WriteStatus.Saved, value, write: true));
        }

        public static bool Better(SignPrint a, SignPrint b) => a != null &&
            (b == null || a.Original * (long)b.Total > b.Original * (long)a.Total);

        static bool ValidPrint(SignPrint print) => print != null && print.AttemptId > 0 && print.AttemptKey != Guid.Empty &&
            ValidMasks(print.SeatedMask, print.ReplacementMask, print.Cells(0), print.Cells(1), print.Cells(2));

        static bool ValidMasks(byte seats, byte replacements, ulong first, ulong second, ulong third) =>
            seats == 7 && replacements <= 7 && ValidSlot(first, 0, replacements) &&
            ValidSlot(second, 1, replacements) && ValidSlot(third, 2, replacements);

        static bool ValidSlot(ulong cells, int slot, byte replacements) =>
            (cells & ~SignPattern.Mask(slot)) == 0 && (cells == 0) == ((replacements & (1 << slot)) != 0);

        static string EncodePrint(Record saved)
        {
            var p = saved.Best;
            var text = new StringBuilder(216 + saved.Receipts.Length * 33);
            text.Append(Level).Append('\n');
            text.AppendFormat(Culture, "best={0:N} {1} {2:x2} {3:x2} {4:x16} {5:x16} {6:x16}\n",
                p.AttemptKey, p.AttemptId, p.SeatedMask, p.ReplacementMask, p.Cells(0), p.Cells(1), p.Cells(2));
            text.Append("receipts=").Append(saved.Receipts.Length.ToString(Culture)).Append('\n');
            foreach (Guid key in saved.Receipts) text.Append(key.ToString("N")).Append('\n');
            return text.ToString();
        }

        static StoreLoad<Record> DecodePrint(string[] lines)
        {
            var corrupt = new StoreLoad<Record>(StoreStatus.Corrupt, null);
            if (lines.Length < 2) return corrupt;
            if (lines[1] != Level)
                return lines[1].StartsWith("level=", StringComparison.Ordinal)
                    ? new StoreLoad<Record>(StoreStatus.Future, null) : corrupt;
            if (lines.Length < 6 || lines[lines.Length - 1] != "") return corrupt;
            if (!lines[2].StartsWith("best=", StringComparison.Ordinal) ||
                !lines[3].StartsWith("receipts=", StringComparison.Ordinal) ||
                !int.TryParse(lines[3].Substring(9), NumberStyles.None, Culture, out int count) ||
                count <= 0 || count > MaxReceipts || lines.Length != 5 + count) return corrupt;

            string[] data = lines[2].Substring(5).Split(' ');
            if (data.Length != 7 || !ParseKey(data[0], out var bestKey) ||
                !int.TryParse(data[1], NumberStyles.None, Culture, out int attempt) || attempt <= 0 ||
                !ParseByte(data[2], out byte seats) || !ParseByte(data[3], out byte replaced) ||
                !ParseMask(data[4], out ulong a) || !ParseMask(data[5], out ulong b) || !ParseMask(data[6], out ulong c) ||
                !ValidMasks(seats, replaced, a, b, c)) return corrupt;
            var keys = new Guid[count];
            var unique = new HashSet<Guid>();
            for (int i = 0; i < count; i++)
                if (!ParseKey(lines[i + 4], out keys[i]) || !unique.Add(keys[i])) return corrupt;
            if (!unique.Contains(bestKey)) return corrupt;

            return new StoreLoad<Record>(StoreStatus.Loaded,
                new Record(new SignPrint(attempt, seats, replaced, a, b, c, bestKey), keys));
        }

        static bool ParseKey(string s, out Guid key) => Guid.TryParseExact(s, "N", out key) && key != Guid.Empty;
        static bool ParseByte(string s, out byte value) =>
            byte.TryParse(s, NumberStyles.AllowHexSpecifier, Culture, out value) && s.Length == 2;
        static bool ParseMask(string s, out ulong value) =>
            ulong.TryParse(s, NumberStyles.AllowHexSpecifier, Culture, out value) && s.Length == 16;

        static string EncodeSettings(WorkshopSettings v) => Controls + "\n" +
            string.Format(Culture, "view={0:R} {1:R} {2} {3:R}\n", v.Sensitivity, v.Fov, v.InvertY ? 1 : 0, v.Volume);

        static StoreLoad<WorkshopSettings> DecodeSettings(string[] lines)
        {
            var corrupt = new StoreLoad<WorkshopSettings>(StoreStatus.Corrupt, default);
            if (lines.Length < 2) return corrupt;
            if (lines[1] != Controls) return lines[1].StartsWith("controls=", StringComparison.Ordinal)
                ? new StoreLoad<WorkshopSettings>(StoreStatus.Future, default) : corrupt;
            if (lines.Length != 4 || lines[3] != "") return corrupt;
            if (!lines[2].StartsWith("view=", StringComparison.Ordinal)) return corrupt;
            string[] view = lines[2].Substring(5).Split(' ');
            if (view.Length != 4 || !ParseFloat(view[0], out float sensitivity) || !ParseFloat(view[1], out float fov) ||
                (view[2] != "0" && view[2] != "1") || !ParseFloat(view[3], out float volume)) return corrupt;
            var result = new WorkshopSettings(sensitivity, fov, view[2] == "1", volume);
            return result.Valid ? new StoreLoad<WorkshopSettings>(StoreStatus.Loaded, result) : corrupt;
        }

        static bool ParseFloat(string s, out float number) => float.TryParse(s, NumberStyles.Float, Culture, out number);
    }
}

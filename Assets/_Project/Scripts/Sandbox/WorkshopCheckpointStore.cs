using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace VoxelTear.Sandbox
{
    internal enum AttemptReceipt { Missing, Recorded, Uncertain }

    /// <summary>Single explicit checkpoint, separate from settings and gallery results.</summary>
    internal sealed class WorkshopCheckpointStore
    {
        public const string FileName = "signboard.vtc";
        const string Magic = "VT-WORKSHOP-CHECKPOINT";
        static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
        readonly WorkshopAtomicFile<SignCheckpoint> m_File;
        readonly WorkshopProfileStore m_Profile;

        internal WorkshopCheckpointStore(string directory, Action<SaveStage> interrupt = null)
        {
            m_File = new WorkshopAtomicFile<SignCheckpoint>(Path.Combine(directory, FileName), Magic, Encode, Decode, interrupt);
            m_Profile = new WorkshopProfileStore(directory);
        }

        public StoreLoad<SignCheckpoint> Load() => m_File.Load();

        public StoreLoad<SignCheckpoint> Resumable()
        {
            var current = Load();
            if (current.Status != StoreStatus.Loaded && current.Status != StoreStatus.Backup)
                return new StoreLoad<SignCheckpoint>(current.Status, null);
            if (current.Value == null || current.Value.Terminal) return new StoreLoad<SignCheckpoint>(StoreStatus.Missing, null);
            return m_Profile.CheckAttempt(current.Value.AttemptKey) switch
            {
                AttemptReceipt.Recorded => new StoreLoad<SignCheckpoint>(StoreStatus.Missing, null),
                AttemptReceipt.Uncertain => new StoreLoad<SignCheckpoint>(StoreStatus.Unavailable, null),
                _ => current
            };
        }

        public StoreWrite<SignCheckpoint> Save(SignCheckpoint snapshot, Guid expectedRevision)
        {
            if (snapshot == null || !snapshot.Valid || snapshot.Terminal)
                return new StoreWrite<SignCheckpoint>(WriteStatus.Invalid, null);

            return m_File.Apply(previous =>
            {
                var current = previous.Value;
                if (m_Profile.CheckAttempt(snapshot.AttemptKey) != AttemptReceipt.Missing)
                    return new SaveChange<SignCheckpoint>(WriteStatus.Protected, current);
                if (current?.Revision == snapshot.Revision)
                    return new SaveChange<SignCheckpoint>(Encode(current) == Encode(snapshot)
                        ? WriteStatus.Unchanged : WriteStatus.Invalid, current);
                if ((current?.Revision ?? Guid.Empty) != expectedRevision ||
                    (current?.Terminal == true && current.AttemptKey == snapshot.AttemptKey))
                    return new SaveChange<SignCheckpoint>(WriteStatus.Protected, current);
                return new SaveChange<SignCheckpoint>(WriteStatus.Saved, snapshot, write: true);
            });
        }

        public StoreWrite<SignCheckpoint> Consume(Guid attemptKey)
        {
            if (attemptKey == Guid.Empty) return new StoreWrite<SignCheckpoint>(WriteStatus.Invalid, null);
            var existing = Load();
            if (existing.Status == StoreStatus.Missing)
                return new StoreWrite<SignCheckpoint>(WriteStatus.Unchanged, null);
            var committed = m_File.Apply(previous =>
            {
                var current = previous.Value;
                if (current == null || current.Terminal || current.AttemptKey != attemptKey)
                    return new SaveChange<SignCheckpoint>(WriteStatus.Unchanged, current);
                return new SaveChange<SignCheckpoint>(WriteStatus.Saved, current.AsTerminal(), write: true);
            });
            var tombstone = committed.Value;
            if (!committed.Committed || tombstone?.Terminal != true || tombstone.AttemptKey != attemptKey ||
                m_File.BackupMatches(saved => saved.Revision == tombstone.Revision && saved.Terminal)) return committed;
            // Once both copies are terminal, a torn main cannot restore an explicitly closed attempt.
            // If we die between the two writes, a recorded result still blocks any old active backup.
            var mirrored = m_File.Apply(previous =>
            {
                var current = previous.Value;
                if (current?.Revision != tombstone.Revision)
                    return new SaveChange<SignCheckpoint>(WriteStatus.Unchanged, current);
                return new SaveChange<SignCheckpoint>(WriteStatus.Saved, tombstone, write: true);
            });
            return mirrored;
        }

        static string Encode(SignCheckpoint c)
        {
            byte flags = (byte)((c.Separated ? 1 : 0) | (c.Unlocked ? 2 : 0) | (c.GateOpen ? 4 : 0) | (c.Terminal ? 8 : 0));
            var text = new StringBuilder(7700).Append(SignCheckpoint.Level).Append('\n');
            text.AppendFormat(Culture, "head={0:N} {1:N} {2} {3:x2} {4:x2} {5:x2}\n",
                c.Revision, c.AttemptKey, c.AttemptId, flags, c.SeatedMask, c.ReplacementMask);
            text.Append("parts=7\n");
            for (int i = 0; i < SignCheckpoint.PartCount; i++) text.Append(c.SerializePart((SignCheckpointPart)i)).Append('\n');
            return text.ToString();
        }

        static StoreLoad<SignCheckpoint> Decode(string[] lines)
        {
            var corrupt = new StoreLoad<SignCheckpoint>(StoreStatus.Corrupt, null);
            if (lines.Length < 2) return corrupt;
            if (lines[1] != SignCheckpoint.Level)
                return lines[1].StartsWith("level=", StringComparison.Ordinal)
                    ? new StoreLoad<SignCheckpoint>(StoreStatus.Future, null) : corrupt;
            if (lines.Length != 5 + SignCheckpoint.PartCount || lines[lines.Length - 1] != "" || lines[3] != "parts=7" ||
                !lines[2].StartsWith("head=", StringComparison.Ordinal)) return corrupt;
            var h = lines[2].Substring(5).Split(' ');
            if (h.Length != 6 || !Guid.TryParseExact(h[0], "N", out var revision) ||
                !Guid.TryParseExact(h[1], "N", out var attempt) ||
                !int.TryParse(h[2], NumberStyles.None, Culture, out int id) ||
                !ParseByte(h[3], out byte flags) || flags > 15 || !ParseByte(h[4], out byte seats) ||
                !ParseByte(h[5], out byte replacements)) return corrupt;
            var parts = new byte[SignCheckpoint.PartCount][];
            for (int i = 0; i < parts.Length; i++)
            {
                string line = lines[4 + i];
                if (line == "-") continue;
                var d = SignCheckpoint.Dimensions((SignCheckpointPart)i);
                int bytes = 2 * d.x * d.y * d.z;
                if (line.Length != 4 * ((bytes + 2) / 3)) return corrupt;
                try { parts[i] = Convert.FromBase64String(line); }
                catch (FormatException) { return corrupt; }
                if (parts[i].Length != bytes || Convert.ToBase64String(parts[i]) != line) return corrupt;
            }

            var result = new SignCheckpoint(revision, attempt, id, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0,
                seats, replacements, parts, terminal: (flags & 8) != 0);
            return result.Valid ? new StoreLoad<SignCheckpoint>(StoreStatus.Loaded, result) : corrupt;
        }

        static bool ParseByte(string s, out byte b) =>
            byte.TryParse(s, NumberStyles.AllowHexSpecifier, Culture, out b) && s.Length == 2;
    }
}

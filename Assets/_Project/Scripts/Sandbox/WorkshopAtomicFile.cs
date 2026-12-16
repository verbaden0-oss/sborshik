using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace VoxelTear.Sandbox
{
    internal enum StoreStatus { Missing, Loaded, Backup, Future, Corrupt, Unavailable }
    internal enum WriteStatus { Saved, Unchanged, Protected, Failed, Invalid }
    internal enum SaveStage { TempCreated, TempFlushed, TempValidated, BeforeCommit }

    internal readonly struct StoreLoad<T>
    {
        public readonly StoreStatus Status;
        public readonly T Value;
        public readonly int ReceiptCount;
        internal StoreLoad(StoreStatus status, T value, int receipts = 0)
        { Status = status; Value = value; ReceiptCount = receipts; }
    }

    internal readonly struct StoreWrite<T>
    {
        public readonly WriteStatus Status;
        public readonly T Value;
        public bool Committed => Status == WriteStatus.Saved || Status == WriteStatus.Unchanged;
        internal StoreWrite(WriteStatus status, T value) { Status = status; Value = value; }
    }

    internal readonly struct SaveChange<T>
    {
        public readonly WriteStatus Status;
        public readonly bool Write;
        public readonly T Value;
        internal SaveChange(WriteStatus status, T value, bool write = false)
        { Status = status; Value = value; Write = write; }
    }

    /// <summary>
    /// Same-directory transactional file. Never opens the canonical file for writing, never applies
    /// a leftover temporary file, and never promotes an unreadable version over a valid copy.
    /// </summary>
    internal sealed class WorkshopAtomicFile<T>
    {
        const int Limit = 512 * 1024;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        readonly string m_Path, m_Magic, m_Header;
        readonly Func<T, string> m_Encode;
        readonly Func<string[], StoreLoad<T>> m_Decode;
        readonly Action<SaveStage> m_Interrupt;

        internal WorkshopAtomicFile(string path, string magic, Func<T, string> encode,
            Func<string[], StoreLoad<T>> decode, Action<SaveStage> interrupt)
        {
            m_Path = path;
            m_Magic = magic + " ";
            m_Header = m_Magic + "1";
            m_Encode = encode;
            m_Decode = decode;
            m_Interrupt = interrupt;
        }

        public StoreLoad<T> Load() => Inspect(out _, out _);

        internal bool BackupMatches(Func<T, bool> predicate)
        {
            var backup = Read(m_Path + ".bak");
            return backup.Status == StoreStatus.Loaded && predicate(backup.Value);
        }

        public StoreWrite<T> Apply(Func<StoreLoad<T>, SaveChange<T>> change)
        {
            T previous = default;
            string temporary = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(m_Path));
                // One writer per record, including across two running copies of the player's process.
                using var lease = new FileStream(m_Path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var selected = Inspect(out var primary, out var backup);
                previous = selected.Value;
                if (selected.Status == StoreStatus.Future || selected.Status == StoreStatus.Corrupt)
                    return new StoreWrite<T>(WriteStatus.Protected, previous);
                if (selected.Status == StoreStatus.Unavailable)
                    return new StoreWrite<T>(WriteStatus.Failed, previous);

                var next = change(selected);
                if (!next.Write) return new StoreWrite<T>(next.Status, next.Value);
                string body = m_Header + "\n" + m_Encode(next.Value);
                string fingerprint = Hash(body);
                byte[] bytes = Utf8.GetBytes(body + "sha256=" + fingerprint + "\n");
                if (bytes.Length > Limit) return new StoreWrite<T>(WriteStatus.Failed, previous);

                string scratch = m_Path + ".tmp-" + Guid.NewGuid().ToString("N");
                using (var stream = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                           4096, FileOptions.WriteThrough))
                {
                    temporary = scratch;
                    m_Interrupt?.Invoke(SaveStage.TempCreated);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                    m_Interrupt?.Invoke(SaveStage.TempFlushed);
                }
                var verified = Read(temporary);
                if (verified.Status != StoreStatus.Loaded || verified.Stamp != fingerprint)
                    return new StoreWrite<T>(WriteStatus.Failed, previous);

                m_Interrupt?.Invoke(SaveStage.TempValidated);
                m_Interrupt?.Invoke(SaveStage.BeforeCommit);

                // Non-cooperating editors could replace a file while the lease is held.
                if (!verified.SameBytes(Read(temporary)) || !primary.SameBytes(Read(m_Path)) ||
                    !backup.SameBytes(Read(m_Path + ".bak")))
                    return new StoreWrite<T>(WriteStatus.Failed, previous);
                if (primary.Status == StoreStatus.Missing)
                    File.Move(temporary, m_Path); // First commit fails if the destination appeared in the meantime.
                else
                {
                    string oldCopy = primary.Status == StoreStatus.Loaded
                        ? m_Path + ".bak"
                        : m_Path + ".damaged-" + Guid.NewGuid().ToString("N");
                    // Replacing corrupt main archives its bytes separately, preserving the last good backup.
                    File.Replace(temporary, m_Path, oldCopy);
                }
                var committed = Read(m_Path);
                return committed.Status == StoreStatus.Loaded && committed.Stamp == fingerprint
                    ? new StoreWrite<T>(next.Status, committed.Value)
                    : new StoreWrite<T>(WriteStatus.Failed, previous);
            }
            catch (Exception e) when (ExpectedIo(e))
            {
                return new StoreWrite<T>(WriteStatus.Failed, previous);
            }
            finally
            {
                if (temporary != null)
                    try { File.Delete(temporary); }
                    catch (Exception e) when (ExpectedIo(e)) { } // Never part of a subsequent read.
            }
        }

        StoreLoad<T> Inspect(out Physical primary, out Physical backup)
        {
            primary = Read(m_Path);
            backup = Read(m_Path + ".bak");
            var safe = primary.Status == StoreStatus.Loaded ? primary : backup.Status == StoreStatus.Loaded ? backup : default;
            if (primary.Status == StoreStatus.Future || backup.Status == StoreStatus.Future)
                return new StoreLoad<T>(StoreStatus.Future, safe.Value);
            if (primary.Status == StoreStatus.Unavailable || backup.Status == StoreStatus.Unavailable)
                return new StoreLoad<T>(StoreStatus.Unavailable, safe.Value);
            if (primary.Status == StoreStatus.Loaded) return new StoreLoad<T>(StoreStatus.Loaded, primary.Value);
            if (backup.Status == StoreStatus.Loaded) return new StoreLoad<T>(StoreStatus.Backup, backup.Value);
            return new StoreLoad<T>(primary.Status == StoreStatus.Missing && backup.Status == StoreStatus.Missing
                ? StoreStatus.Missing : StoreStatus.Corrupt, default);
        }

        readonly struct Physical
        {
            public readonly StoreStatus Status;
            public readonly T Value;
            public readonly string Stamp;
            public Physical(StoreStatus status, T value = default, string stamp = null)
            { Status = status; Value = value; Stamp = stamp; }
            public bool SameBytes(Physical other) => Status == other.Status && Stamp == other.Stamp;
        }

        Physical Read(string path)
        {
            try
            {
                using var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long length = read.Length;
                var prefix = new byte[(int)Math.Min(128, length)];
                if (!Fill(read, prefix)) return new Physical(StoreStatus.Unavailable);
                int eol = Array.IndexOf(prefix, (byte)'\n');
                string header = Encoding.ASCII.GetString(prefix, 0, eol < 0 ? prefix.Length : eol).TrimEnd('\r');
                // Future version takes precedence even if the later payload is incomplete, oversized or unreadable.
                if (header.StartsWith(m_Magic, StringComparison.Ordinal) && header != m_Header &&
                    DecimalVersion(header, m_Magic.Length))
                    return new Physical(StoreStatus.Future);
                if (length > Limit) return new Physical(StoreStatus.Unavailable);
                read.Position = 0;
                var bytes = new byte[(int)length];
                if (!Fill(read, bytes) || read.ReadByte() != -1) return new Physical(StoreStatus.Unavailable);
                string stamp = Hash(bytes);
                string text;
                try { text = Utf8.GetString(bytes); }
                catch (DecoderFallbackException) { return new Physical(StoreStatus.Corrupt, stamp: stamp); }
                if (header != m_Header || eol < 0) return new Physical(StoreStatus.Corrupt, stamp: stamp);

                // Use the canonical last line, not just "contains a checksum somewhere."
                const int footer = 7 + 64 + 1;
                int split = text.Length - footer;
                if (split <= m_Header.Length || text[split - 1] != '\n' || !text.EndsWith("\n", StringComparison.Ordinal) ||
                    string.CompareOrdinal(text, split, "sha256=", 0, 7) != 0)
                    return new Physical(StoreStatus.Corrupt, stamp: stamp);
                string body = text.Substring(0, split);
                string actual = Hash(body);
                if (string.CompareOrdinal(text, split + 7, actual, 0, 64) != 0)
                    return new Physical(StoreStatus.Corrupt, stamp: stamp);
                var parsed = m_Decode(body.Split('\n'));
                return new Physical(parsed.Status, parsed.Value, parsed.Status == StoreStatus.Loaded ? actual : stamp);
            }
            catch (FileNotFoundException) { return new Physical(StoreStatus.Missing); }
            catch (DirectoryNotFoundException) { return new Physical(StoreStatus.Missing); }
            catch (Exception e) when (ExpectedIo(e)) { return new Physical(StoreStatus.Unavailable); }
        }

        static bool DecimalVersion(string header, int start)
        {
            if (start >= header.Length) return false;
            for (int i = start; i < header.Length; i++)
                if (header[i] < '0' || header[i] > '9') return false;
            return true;
        }

        static bool Fill(Stream stream, byte[] bytes)
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                int count = stream.Read(bytes, offset, bytes.Length - offset);
                if (count == 0) return false;
                offset += count;
            }
            return true;
        }

        internal static CultureInfo Invariant => CultureInfo.InvariantCulture;
        internal static bool ExpectedIo(Exception e) => e is IOException || e is UnauthorizedAccessException ||
            e is NotSupportedException || e is System.Security.SecurityException;
        static string Hash(string text) => Hash(Utf8.GetBytes(text));
        static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
    }
}

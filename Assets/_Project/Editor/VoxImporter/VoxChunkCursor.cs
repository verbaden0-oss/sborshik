using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VoxelTear.VoxImport.Editor
{
    // All lengths are checked against the current container/chunk before a read or allocation.
    sealed class VoxChunkCursor : IDisposable
    {
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        const int MaxStringBytes = 8192;
        const int MaxMetadataBytes = 8 * 1024 * 1024;

        readonly BinaryReader m_Reader;
        int m_MetadataBytes;
        string m_Context = "file header";

        public Stream Stream { get; }
        public long End { get; set; }
        public long Position => Stream.Position;

        public VoxChunkCursor(Stream stream)
        {
            if (stream == null || !stream.CanRead || !stream.CanSeek)
                throw new ArgumentException("A readable, seekable VOX stream is required.", nameof(stream));
            Stream = stream;
            End = stream.Length;
            m_Reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        }

        public void Dispose() => m_Reader.Dispose();
        public InvalidDataException Error(string message) =>
            new InvalidDataException($"VOX {m_Context} at byte {Position}: {message}");

        void Need(long size)
        {
            if (size < 0 || size > End - Position)
                throw Error("declared data overruns its container");
        }

        public int ReadInt()
        {
            Need(4);
            return m_Reader.ReadInt32();
        }

        public byte ReadByte()
        {
            Need(1);
            return m_Reader.ReadByte();
        }

        public string ReadId()
        {
            Need(4);
            uint word = m_Reader.ReadUInt32();
            return new string(new[]
            {
                (char)(word & 255), (char)((word >> 8) & 255),
                (char)((word >> 16) & 255), (char)(word >> 24)
            });
        }

        public Header ReadChunk(long containerEnd)
        {
            End = containerEnd;
            m_Context = "chunk header";
            Need(12);
            string id = ReadId();
            m_Context = id;
            int bytes = ReadInt();
            int children = ReadInt();
            if (bytes < 0 || children < 0)
                throw Error("negative chunk size");
            Need((long)bytes + children);
            End = Position + bytes;
            return new Header(id, bytes, children, End + children);
        }

        public readonly struct Header
        {
            public readonly string Id;
            public readonly int ContentBytes;
            public readonly int ChildBytes;
            public readonly long Next;

            public Header(string id, int bytes, int children, long next)
            {
                Id = id;
                ContentBytes = bytes;
                ChildBytes = children;
                Next = next;
            }
        }

        public int ReadCount(int minimum, int maximum, int minimumBytesPerItem)
        {
            int count = ReadInt();
            if (count < minimum || count > maximum)
                throw Error($"count {count} is outside [{minimum}, {maximum}]");
            Need((long)count * minimumBytesPerItem);
            return count;
        }

        byte[] ReadBytes(int count)
        {
            Need(count);
            byte[] bytes = m_Reader.ReadBytes(count);
            if (bytes.Length != count)
                throw Error("unexpected end of stream");
            return bytes;
        }

        string ReadString()
        {
            int size = ReadInt();
            if (size < 0 || size > MaxStringBytes || size > MaxMetadataBytes - m_MetadataBytes)
                throw Error("metadata string budget exceeded");
            m_MetadataBytes += size;
            try { return Utf8.GetString(ReadBytes(size)); }
            catch (DecoderFallbackException) { throw Error("invalid UTF-8 in metadata"); }
        }

        public Dictionary<string, string> ReadDictionary()
        {
            int count = ReadCount(0, 256, 8);
            var result = new Dictionary<string, string>(count, StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                string key = ReadString();
                string value = ReadString();
                if (result.ContainsKey(key))
                    throw Error($"duplicate metadata key '{key}'");
                result.Add(key, value);
            }
            return result;
        }

        public byte[] ReadDisplayOrder() => ReadBytes(256);

        public void RequireEnd()
        {
            if (Position != End)
                throw Error("unexpected trailing bytes in a known chunk");
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Text;
using VoxelTear.VoxImport;
using VoxelTear.VoxImport.Editor;

namespace VoxelTear.Tests.VoxImport
{
    static class VoxTestFile
    {
        public static VoxAssetData Read(int version, params byte[][] chunks)
        {
            using var stream = new MemoryStream(File(version, chunks), false);
            return VoxReader.Read(stream);
        }

        public static byte[] File(int version, params byte[][] chunks) => Bytes(w =>
        {
            w.Write(Encoding.ASCII.GetBytes("VOX "));
            w.Write(version);
            w.Write(Chunk("MAIN", _ => { }, chunks));
        });

        public static byte[] Chunk(string id, Action<BinaryWriter> contents, params byte[][] children)
        {
            byte[] data = Bytes(contents);
            return Bytes(w =>
            {
                w.Write(Encoding.ASCII.GetBytes(id));
                w.Write(data.Length);
                w.Write(children.Sum(c => c.Length));
                w.Write(data);
                foreach (var child in children)
                    w.Write(child);
            });
        }

        public static byte[] Size(int x, int y, int z) => Chunk("SIZE", w => { w.Write(x); w.Write(y); w.Write(z); });
        public static byte[] Cells(params byte[] xyzi) => Chunk("XYZI", w => { w.Write(xyzi.Length / 4); w.Write(xyzi); });

        public static byte[] Palette(byte r, byte g, byte b, byte a = 255) => Chunk("RGBA", w =>
        {
            w.Write(new[] { r, g, b, a });
            for (int i = 2; i <= 256; i++)
                w.Write((uint)i);
        });

        public static byte[] Material() => Chunk("MATL", w =>
        {
            w.Write(1);
            Dict(w, ("_rough", "0.5"), ("_type", "_glass"), ("_extra", "original"));
        });

        public static byte[] Transform(int id, int child, string position = "0 0 0", string rotation = "4", string name = "",
            int layer = -1, bool hidden = false) => Chunk("nTRN", w =>
        {
            w.Write(id);
            Dict(w, ("_name", name), ("_hidden", hidden ? "1" : "0"));
            w.Write(child);
            w.Write(-1);
            w.Write(layer);
            w.Write(1);
            Dict(w, ("_t", position), ("_r", rotation));
        });

        public static byte[] Group(int id, params int[] children) => Chunk("nGRP", w =>
        {
            w.Write(id);
            Dict(w);
            w.Write(children.Length);
            foreach (int child in children)
                w.Write(child);
        });

        public static byte[] Shape(int id, int model = 0) => Chunk("nSHP", w =>
        {
            w.Write(id);
            Dict(w);
            w.Write(1);
            w.Write(model);
            Dict(w);
        });

        public static byte[] Layer(int id, string name, bool hidden = false) => Chunk("LAYR", w =>
        {
            w.Write(id);
            Dict(w, ("_name", name), ("_hidden", hidden ? "1" : "0"));
            w.Write(-1);
        });

        public static void Dict(BinaryWriter writer, params (string key, string value)[] entries)
        {
            writer.Write(entries.Length);
            foreach (var (key, value) in entries)
            {
                Write(key);
                Write(value);
            }
            void Write(string text)
            {
                byte[] data = Encoding.UTF8.GetBytes(text);
                writer.Write(data.Length);
                writer.Write(data);
            }
        }

        static byte[] Bytes(Action<BinaryWriter> write)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            write(writer);
            writer.Flush();
            return stream.ToArray();
        }
    }
}

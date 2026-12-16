using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;

namespace VoxelTear.VoxImport.Editor
{
    /// <summary>
    /// Reads MagicaVoxel VOX 150 and 200 (the extension chunks also occur in files marked 150).
    /// References: ephtracy/voxel-model, format and extension specifications.
    /// </summary>
    public static class VoxReader
    {
        public const int MaxVoxels = 8 * 1024 * 1024;
        const int MaxFileBytes = 128 * 1024 * 1024;
        const int MaxModels = 4096;
        const int MaxNodes = 16384;

        public static VoxAssetData Read(string fileName)
        {
            using var stream = File.OpenRead(fileName);
            return Read(stream);
        }

        public static VoxAssetData Read(Stream stream)
        {
            using var reader = new VoxChunkCursor(stream);
            if (reader.End - reader.Position > MaxFileBytes)
                throw reader.Error("file exceeds the 128 MiB import limit");
            if (reader.ReadId() != "VOX ")
                throw reader.Error("missing VOX signature");

            int version = reader.ReadInt();
            if (version != 150 && version != 200)
                throw reader.Error($"unsupported version {version}; expected 150 or 200");

            var main = reader.ReadChunk(reader.End);
            if (main.Id != "MAIN" || main.ContentBytes != 0 || main.Next != stream.Length)
                throw reader.Error("expected one MAIN container covering the file");

            var models = new List<VoxModel>();
            var nodes = new SortedDictionary<int, VoxSceneNode>();
            var layers = new SortedDictionary<int, VoxSceneLayer>();
            var modelReferences = new HashSet<int>();
            var materials = CreateMaterials();
            var materialSeen = new bool[256];
            Color32[] palette = null;
            byte[] indexMap = null;
            Vector3Int? pendingSize = null;
            int storedVoxels = 0, chunkCount = 0;
            int? pack = null;
            bool animated = false;

            while (reader.Position < main.Next)
            {
                if (++chunkCount > 65536)
                    throw reader.Error("too many chunks");

                var chunk = reader.ReadChunk(main.Next);
                switch (chunk.Id)
                {
                    case "PACK":
                        if (pack.HasValue)
                            throw reader.Error("duplicate PACK");
                        pack = reader.ReadCount(1, MaxModels, 0);
                        break;
                    case "SIZE":
                        if (pendingSize.HasValue || models.Count >= MaxModels)
                            throw reader.Error("SIZE without matching XYZI or model limit exceeded");
                        pendingSize = ReadSize(reader);
                        break;
                    case "XYZI":
                        if (!pendingSize.HasValue)
                            throw reader.Error("XYZI without preceding SIZE");
                        models.Add(ReadModel(reader, pendingSize.Value, ref storedVoxels));
                        pendingSize = null;
                        break;
                    case "RGBA":
                        if (palette != null || chunk.ContentBytes != 1024)
                            throw reader.Error("duplicate RGBA or invalid palette size");
                        palette = new Color32[256];
                        for (int i = 1; i <= 256; i++)
                        {
                            var rgba = new Color32(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte());
                            if (i < 256)
                                palette[i] = rgba;
                        }
                        break;
                    case "IMAP" when chunk.ContentBytes == 256:
                        if (indexMap != null)
                            throw reader.Error("duplicate IMAP");
                        indexMap = reader.ReadDisplayOrder();
                        break;
                    case "MATL":
                        int id = reader.ReadInt();
                        if (id == 256)
                            id = 0; // Some exporters write the unused palette entry as material 256.
                        if ((uint)id >= materials.Length || materialSeen[id])
                            throw reader.Error($"invalid or duplicate MATL index {id}");
                        materialSeen[id] = true;
                        materials[id] = ReadMaterial(reader);
                        break;
                    case "nTRN":
                    case "nGRP":
                    case "nSHP":
                        var node = ReadNode(reader, chunk.Id, modelReferences, ref animated);
                        if (nodes.Count >= MaxNodes || nodes.ContainsKey(node.Id))
                            throw reader.Error($"duplicate node {node.Id} or node limit exceeded");
                        nodes.Add(node.Id, node);
                        break;
                    case "LAYR":
                        int layerId = ReadNonNegative(reader);
                        var layer = reader.ReadDictionary();
                        if (layers.Count >= MaxModels || layers.ContainsKey(layerId) || reader.ReadInt() != -1)
                            throw reader.Error($"invalid or duplicate layer {layerId}");
                        layers.Add(layerId, new VoxSceneLayer { Id = layerId, Name = Text(layer, "_name"), Hidden = Hidden(layer) });
                        break;
                    default:
                        // Optional tool metadata and unknown chunks need not be understood.
                        reader.Stream.Position = chunk.Next;
                        continue;
                }

                reader.RequireEnd();
                if (chunk.ChildBytes != 0)
                    throw reader.Error("known leaf chunk unexpectedly has children");
            }

            if (pendingSize.HasValue || models.Count == 0 || (pack.HasValue && pack.Value != models.Count))
                throw reader.Error("incomplete model data or PACK count mismatch");
            foreach (int model in modelReferences)
                if (model >= models.Count)
                    throw reader.Error($"shape references missing model {model}");

            return new VoxAssetData
            {
                Version = version,
                Models = models.ToArray(),
                Palette = palette ?? CreateDefaultPalette(),
                Materials = materials,
                DisplayPaletteOrder = indexMap ?? Array.Empty<byte>(),
                Nodes = nodes.Values.ToArray(),
                Layers = layers.Values.ToArray(),
                Instances = VoxSceneResolver.Resolve(models, nodes, layers),
                HasAnimation = animated || (nodes.Count == 0 && models.Count > 1),
            };
        }

        static Vector3Int ReadSize(VoxChunkCursor reader)
        {
            int x = reader.ReadInt(), y = reader.ReadInt(), z = reader.ReadInt();
            if (x < 1 || x > 256 || y < 1 || y > 256 || z < 1 || z > 256)
                throw reader.Error("model axes must each be between 1 and 256");
            return new Vector3Int(x, z, y); // swap axes once, including all model-local cells
        }

        static VoxModel ReadModel(VoxChunkCursor reader, Vector3Int size, ref int stored)
        {
            int count = reader.ReadCount(0, Math.Min(size.x * size.y * size.z, MaxVoxels - stored), 4);
            stored += count;
            var cells = new VoxCell[count];
            var min = size;
            var max = Vector3Int.zero;
            for (int i = 0; i < count; i++)
            {
                int x = reader.ReadByte(), z = reader.ReadByte(), y = reader.ReadByte();
                byte index = reader.ReadByte();
                if (x >= size.x || y >= size.y || z >= size.z || index == 0)
                    throw reader.Error("voxel outside SIZE or using reserved palette index 0");
                cells[i] = new VoxCell(x, y, z, index);
                min = Vector3Int.Min(min, new Vector3Int(x, y, z));
                max = Vector3Int.Max(max, new Vector3Int(x + 1, y + 1, z + 1));
            }

            Array.Sort(cells);
            for (int i = 1; i < count; i++)
                if (cells[i].CompareTo(cells[i - 1]) == 0)
                    throw reader.Error("duplicate voxel coordinates in XYZI");

            return new VoxModel
            {
                Size = size, Cells = cells, OccupiedMin = count == 0 ? Vector3Int.zero : min, OccupiedMaxExclusive = max
            };
        }

        static VoxSceneNode ReadNode(VoxChunkCursor reader, string kind, HashSet<int> modelRefs, ref bool animated)
        {
            var node = new VoxSceneNode { Id = ReadNonNegative(reader), Children = Array.Empty<int>() };
            var attrs = reader.ReadDictionary();
            node.Name = Text(attrs, "_name");
            node.Hidden = Hidden(attrs);

            if (kind == "nGRP")
            {
                node.Kind = VoxNodeKind.Group;
                node.Children = new int[reader.ReadCount(0, MaxNodes, 4)];
                for (int i = 0; i < node.Children.Length; i++)
                    node.Children[i] = ReadNonNegative(reader);
            }
            else if (kind == "nTRN")
            {
                node.Kind = VoxNodeKind.Transform;
                node.Children = new[] { ReadNonNegative(reader) };
                if (reader.ReadInt() != -1)
                    throw reader.Error("invalid nTRN reserved field");
                node.LayerId = reader.ReadInt(); // -1 means no layer.
                int count = reader.ReadCount(1, MaxNodes, 4);
                int earliest = -1;
                for (int i = 0; i < count; i++)
                {
                    var frame = reader.ReadDictionary();
                    int index = FrameIndex(reader, frame, i);
                    var translation = ParseTranslation(reader, Text(frame, "_t"));
                    byte rotation = ParseRotation(reader, Text(frame, "_r"));
                    if (earliest < 0 || index < earliest)
                    {
                        earliest = index;
                        node.SourceTranslation = translation;
                        node.SourceRotation = rotation;
                    }
                }
                string baseTranslation = Text(attrs, "_frm_t");
                string baseRotation = Text(attrs, "_frm_r");
                if (baseTranslation.Length != 0)
                    node.SourceTranslation = ParseTranslation(reader, baseTranslation);
                if (baseRotation.Length != 0)
                    node.SourceRotation = ParseRotation(reader, baseRotation);
                animated |= count > 1;
            }
            else
            {
                node.Kind = VoxNodeKind.Shape;
                int count = reader.ReadCount(1, MaxModels, 8);
                int earliest = -1;
                for (int i = 0; i < count; i++)
                {
                    int model = ReadNonNegative(reader);
                    modelRefs.Add(model);
                    int frame = FrameIndex(reader, reader.ReadDictionary(), i);
                    if (earliest < 0 || frame < earliest)
                    {
                        node.ModelIndex = model;
                        earliest = frame;
                    }
                }
                animated |= count > 1;
            }

            return node;
        }

        static int ReadNonNegative(VoxChunkCursor reader)
        {
            int value = reader.ReadInt();
            if (value < 0)
                throw reader.Error("expected a nonnegative ID");
            return value;
        }

        static int FrameIndex(VoxChunkCursor reader, Dictionary<string, string> attrs, int fallback)
        {
            if (!attrs.TryGetValue("_f", out string text))
                return fallback;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) && index >= 0)
                return index;
            throw reader.Error("invalid _f frame index");
        }

        static string Text(Dictionary<string, string> dict, string key) =>
            dict.TryGetValue(key, out string result) ? result : "";

        static bool Hidden(Dictionary<string, string> dict) => Text(dict, "_hidden") == "1";

        static Vector3Int ParseTranslation(VoxChunkCursor reader, string value)
        {
            if (value.Length == 0)
                return Vector3Int.zero;
            string[] parts = value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && ParseAxis(parts[0], out int x) && ParseAxis(parts[1], out int y) &&
                ParseAxis(parts[2], out int z))
                return new Vector3Int(x, y, z);
            throw reader.Error("invalid _t translation");
        }

        static bool ParseAxis(string text, out int axis) =>
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out axis) &&
            axis >= -VoxSceneResolver.MaxTranslation && axis <= VoxSceneResolver.MaxTranslation;

        static byte ParseRotation(VoxChunkCursor reader, string value)
        {
            if (value.Length == 0)
                return 4;
            if (byte.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte code) &&
                VoxSceneResolver.ValidRotation(code))
                return code;
            throw reader.Error("invalid _r packed rotation");
        }

        static VoxSourceMaterial[] CreateMaterials()
        {
            var materials = new VoxSourceMaterial[256];
            for (int i = 0; i < materials.Length; i++)
                materials[i] = new VoxSourceMaterial
                {
                    Roughness = -1, Metallic = -1, Emissive = -1, Properties = Array.Empty<VoxProperty>()
                };
            return materials;
        }

        static VoxSourceMaterial ReadMaterial(VoxChunkCursor reader)
        {
            var props = reader.ReadDictionary();
            VoxMaterialKind kind = Text(props, "_type") switch
            {
                "" or "_diffuse" => VoxMaterialKind.Diffuse,
                "_metal" => VoxMaterialKind.Metal,
                "_glass" => VoxMaterialKind.Glass,
                "_emit" => VoxMaterialKind.Emit,
                _ => VoxMaterialKind.Other,
            };

            return new VoxSourceMaterial
            {
                Kind = kind,
                Roughness = Surface(props, "_rough"),
                Metallic = Surface(props, "_metal", kind == VoxMaterialKind.Metal ? "_weight" : null),
                Emissive = Surface(props, "_emit", kind == VoxMaterialKind.Emit ? "_flux" : null),
                Properties = props.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => new VoxProperty { Key = p.Key, Value = p.Value }).ToArray()
            };
        }

        static short Surface(Dictionary<string, string> props, string key, string alternate = null)
        {
            if ((!props.TryGetValue(key, out string text) && (alternate == null || !props.TryGetValue(alternate, out text))) ||
                !float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                float.IsNaN(value) || float.IsInfinity(value))
                return -1;
            return (short)Mathf.RoundToInt(Mathf.Clamp01(value) * 255f);
        }

        static Color32[] CreateDefaultPalette()
        {
            // MagicaVoxel default: RGB cube excluding black, then red/green/blue and gray ramps.
            var colors = new Color32[256];
            int next = 1;
            for (int r = 255; r >= 0; r -= 51)
            for (int g = 255; g >= 0; g -= 51)
            for (int b = 255; b >= 0; b -= 51)
                if ((r | g | b) != 0)
                    colors[next++] = new Color32((byte)r, (byte)g, (byte)b, 255);

            byte[] ramp = { 238, 221, 187, 170, 136, 119, 85, 68, 34, 17 };
            for (int channel = 0; channel < 4; channel++)
                foreach (byte value in ramp)
                    colors[next++] = new Color32(channel == 0 || channel == 3 ? value : (byte)0,
                                                 channel == 1 || channel == 3 ? value : (byte)0,
                                                 channel == 2 || channel == 3 ? value : (byte)0, 255);
            return colors;
        }
    }
}

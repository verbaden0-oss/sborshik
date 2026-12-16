using System;
using System.Collections.Generic;
using System.IO;
using Unity.Mathematics;
using UnityEngine;
using VoxelTear.Core;

namespace VoxelTear.VoxImport.Editor
{
    static class VoxSceneResolver
    {
        public const int MaxTranslation = 1_000_000;
        const int MaxDepth = 128;
        const int MaxInstances = 4096;
        const int MaxExpandedNodes = 65536;

        static readonly int3x3 Basis = new int3x3(1, 0, 0, 0, 0, 1, 0, 1, 0); // (x, z, y)

        static InvalidDataException Error(string message) => new InvalidDataException($"VOX scene: {message}");

        public static bool ValidRotation(byte code)
        {
            int c0 = code & 3, c1 = (code >> 2) & 3;
            return code < 128 && c0 < 3 && c1 < 3 && c0 != c1;
        }

        static int3x3 DecodeRotation(byte code)
        {
            var row0 = int3.zero;
            var row1 = int3.zero;
            var row2 = int3.zero;
            int c0 = code & 3, c1 = (code >> 2) & 3;
            row0[c0] = (code & 16) == 0 ? 1 : -1;
            row1[c1] = (code & 32) == 0 ? 1 : -1;
            row2[3 - c0 - c1] = (code & 64) == 0 ? 1 : -1;
            return new int3x3(row0.x, row0.y, row0.z, row1.x, row1.y, row1.z, row2.x, row2.y, row2.z);
        }

        static Vector3Int Vector(int3 x) => new Vector3Int(x.x, x.y, x.z);
        static int3 Integer(Vector3Int x) => new int3(x.x, x.y, x.z);

        public static VoxInstance[] Resolve(List<VoxModel> models,
            SortedDictionary<int, VoxSceneNode> nodes, SortedDictionary<int, VoxSceneLayer> layers)
        {
            if (nodes.Count == 0)
            {
                // Node-less legacy PACK contains animation frames, not separately positioned parts.
                var model = models[0];
                if (model.Cells.Length == 0)
                    return Array.Empty<VoxInstance>();
                return new[]
                {
                    new VoxInstance
                    {
                        SourceNodeId = -1, ModelIndex = 0, Name = "", Rotation = Quaternion.identity,
                        GridOrigin = new Vector3Int(-(model.Size.x / 2), 0, -(model.Size.z / 2))
                    }
                };
            }

            var incoming = new HashSet<int>();
            foreach (var node in nodes.Values)
                foreach (int child in node.Children)
                {
                    if (!nodes.ContainsKey(child))
                        throw Error($"node {node.Id} references missing node {child}");
                    incoming.Add(child);
                }

            var colors = new Dictionary<int, bool>();
            foreach (var node in nodes.Values)
                Validate(node, 0);

            var instances = new List<VoxInstance>();
            int visits = 0, expandedVoxels = 0;
            foreach (var root in nodes.Values)
                if (!incoming.Contains(root.Id))
                    Flatten(root, int3x3.identity, int3.zero, new Tags(), "", 0);
            return instances.ToArray();

            void Validate(VoxSceneNode node, int depth)
            {
                if (depth >= MaxDepth)
                    throw Error("hierarchy is too deep");
                if (colors.TryGetValue(node.Id, out bool complete))
                {
                    if (!complete)
                        throw Error($"cycle through node {node.Id}");
                    return;
                }
                colors[node.Id] = false;
                foreach (int child in node.Children)
                    Validate(nodes[child], depth + 1);
                colors[node.Id] = true;
            }

            void Flatten(VoxSceneNode node, int3x3 r, int3 t, Tags tags, string name, int depth)
            {
                if (depth >= MaxDepth || ++visits > MaxExpandedNodes)
                    throw Error("hierarchy expansion limit exceeded");
                if (node.Hidden)
                    return;
                if (layers.TryGetValue(node.LayerId, out var layer))
                {
                    if (layer.Hidden)
                        return;
                    tags.Apply(layer.Name);
                }
                tags.Apply(node.Name);
                if (!string.IsNullOrWhiteSpace(node.Name))
                    name = node.Name;

                if (node.Kind == VoxNodeKind.Transform)
                {
                    t += math.mul(r, Integer(node.SourceTranslation));
                    if (math.any(math.abs(t) > MaxTranslation))
                        throw Error($"composed translation of node {node.Id} exceeds the import limit");
                    r = math.mul(r, DecodeRotation(node.SourceRotation));
                }

                if (node.Kind != VoxNodeKind.Shape)
                {
                    foreach (int child in node.Children)
                        Flatten(nodes[child], r, t, tags, name, depth + 1);
                    return;
                }

                VoxModel model = models[node.ModelIndex];
                if (model.Cells.Length == 0)
                    return;
                if (instances.Count >= MaxInstances || (expandedVoxels += model.Cells.Length) > VoxReader.MaxVoxels)
                    throw Error("visible instance/voxel budget exceeded");

                int3x3 u = math.mul(Basis, math.mul(r, Basis)); // S R S^-1, with S^-1 = S
                float3 x = u.c0, y = u.c1, z = u.c2;
                bool mirrored = math.dot(math.cross(x, y), z) < 0f;
                if (mirrored)
                    x = -x; // Keep quaternion proper; the remaining reflection is applied to model X.
                quaternion q = new quaternion(new float3x3(x, y, z));
                var origin = new Vector3Int(-(model.Size.x / 2), -(model.Size.y / 2), -(model.Size.z / 2));
                if (mirrored)
                    origin.x = -origin.x - model.Size.x;
                instances.Add(new VoxInstance
                {
                    SourceNodeId = node.Id, ModelIndex = node.ModelIndex, Name = name,
                    Translation = Vector(math.mul(Basis, t)),
                    Rotation = new Quaternion(q.value.x, q.value.y, q.value.z, q.value.w),
                    GridOrigin = origin, MirrorX = mirrored, MaterialPreset = tags.Material, Anchor = tags.Anchor,
                });
            }
        }

        struct Tags
        {
            public byte Material;
            public VoxAnchorMode Anchor;

            public void Apply(string name)
            {
                byte localMaterial = 0;
                VoxAnchorMode localAnchor = VoxAnchorMode.Automatic;
                for (int i = 0; i < name.Length;)
                {
                    int open = name.IndexOf('[', i);
                    if (open < 0)
                        break;
                    int close = name.IndexOf(']', open + 1);
                    if (close < 0)
                        break;
                    i = close + 1;
                    string tag = name.Substring(open + 1, close - open - 1).Trim().ToLowerInvariant();
                    if (tag == "anchor" || tag == "dynamic")
                    {
                        var mode = tag == "anchor" ? VoxAnchorMode.Anchored : VoxAnchorMode.Dynamic;
                        if (localAnchor != VoxAnchorMode.Automatic && localAnchor != mode)
                            throw Error($"conflicting anchor tags in '{name}'");
                        localAnchor = mode;
                    }
                    else if (tag.StartsWith("mat=", StringComparison.Ordinal))
                    {
                        byte material = tag.Substring(4).Trim() switch
                        {
                            "glass" => VoxelMaterialIds.Glass,
                            "wood" or "softwood" => VoxelMaterialIds.SoftWood,
                            "hardwood" => VoxelMaterialIds.HardWood,
                            "brick" => VoxelMaterialIds.Brick,
                            "concrete" => VoxelMaterialIds.Concrete,
                            "steel" or "rebar" => VoxelMaterialIds.SteelRebar,
                            "bedrock" => VoxelMaterialIds.BedrockAnchor,
                            _ => throw Error($"unknown material tag [{tag}] in '{name}'"),
                        };
                        if (localMaterial != 0 && localMaterial != material)
                            throw Error($"conflicting material tags in '{name}'");
                        localMaterial = material;
                    }
                }

                if (localMaterial != 0)
                    Material = localMaterial;
                if (localAnchor != VoxAnchorMode.Automatic)
                    Anchor = localAnchor;
            }
        }
    }
}

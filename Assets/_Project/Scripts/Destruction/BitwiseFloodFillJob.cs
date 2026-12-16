using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.Destruction
{
    public struct ExtractedIsland
    {
        public int Start, Count;
        public int3 Min, Max;
        public float Mass;
        public float3 CenterGrid; // в единицах вокселя, включая смещение до центра ячейки
    }

    /// <summary>
    /// Tier 1: замыкание битовых масок по шести граням. Память выделяется на непустые брики,
    /// не на воксели охватывающего параллелепипеда. Воксели неподвижного основания не копируются.
    /// </summary>
    [BurstCompile]
    public struct BitwiseFloodFillJob : IJob
    {
        public VoxelArena Arena;
        public VoxelVolumeHeader Header;
        public BlobAssetReference<VoxelMaterialTableBlob> Palette;
        public NativeList<ExtractedIsland> Islands;
        public NativeList<int3> Voxels;

        struct Node
        {
            public int Handle;
            public int3 Brick;
            public BrickOccupancy64 Left, Mask;
            public bool Queued;
        }

        public unsafe void Execute()
        {
            Islands.Clear();
            Voxels.Clear();
            if (Header.ActiveVoxelCount == 0) return;
            using var storage = new NativeList<Node>(Allocator.Temp);
            var nodes = storage;
            using var lookup = new NativeHashMap<int3, int>(64, Allocator.Temp);
            using var queue = new NativeQueue<int>(Allocator.Temp);
            using var touched = new NativeList<int>(Allocator.Temp);
            int3 dims = Header.BrickDims;
            bool anchored = Header.HasFlag(VoxelVolumeFlags.IsAnchored);
            for (int slot = 0; slot < Header.MacroCapacity; slot++)
            {
                uint handle = Arena.GetMacroSlot(Header.ArenaMacroOffset + slot);
                if (handle == VoxelArena.EmptyHandle) continue;
                int3 b = new int3(slot % dims.x, (slot / dims.x) % dims.y, slot / (dims.x * dims.y));
                var node = new Node { Handle = (int)handle, Brick = b, Left = Arena.Occupancy((int)handle) };
                if (anchored)
                {
                    for (int z = 0; z < 8; z++)
                    {
                        ulong solid = node.Left.Words[z];
                        ulong roots = b.y == 0 ? solid & VoxelBitMath.ColumnBottomMask : 0UL;
                        ulong other = solid & ~roots;
                        while (other != 0)
                        {
                            int bit = math.tzcnt(other);
                            other &= other - 1;
                            byte id = Arena.Materials(node.Handle).Get(bit + z * 64);
                            if (Palette.Value.Materials[id].IsAnchor) roots |= 1UL << bit;
                        }
                        node.Mask.Words[z] = roots;
                    }
                    if (!node.Mask.IsEmpty())
                    {
                        queue.Enqueue(nodes.Length);
                        touched.Add(nodes.Length);
                        node.Queued = true;
                    }
                }
                lookup.Add(b, nodes.Length);
                nodes.Add(node);
            }

            // Все якоря одновременно — даже если опоры между собой не связаны.
            if (anchored) Flood(nodes, lookup, queue, touched, true);
            for (int i = 0; i < nodes.Length; i++)
            {
                while (!nodes[i].Left.IsEmpty())
                {
                    Node n = nodes[i];
                    int z = 0;
                    while (n.Left.Words[z] == 0UL) z++;
                    n.Mask.Words[z] = 1UL << math.tzcnt(n.Left.Words[z]);
                    n.Queued = true;
                    nodes[i] = n;
                    queue.Enqueue(i);
                    touched.Add(i);
                    Flood(nodes, lookup, queue, touched, false);
                }
            }
        }

        unsafe void Flood(NativeList<Node> nodes, NativeHashMap<int3, int> lookup, NativeQueue<int> queue,
                          NativeList<int> touched, bool stable)
        {
            while (queue.TryDequeue(out int index))
            {
                Node node = nodes[index];
                node.Queued = false;
                node.Mask = Close(node.Mask, node.Left);
                nodes[index] = node;
                for (int face = 0; face < 6; face++)
                {
                    var b = node.Brick + VoxelBitMath.FaceNormal((BrickFace)face);
                    if (!lookup.TryGetValue(b, out int ni)) continue;
                    Node next = nodes[ni];
                    var old = next.Mask;
                    bool changed = false;
                    for (int z = 0; z < 8; z++)
                    {
                        ulong w = node.Mask.Words[z];
                        ulong crossing;
                        switch ((BrickFace)face)
                        {
                            case BrickFace.NegX: crossing = w << 56; break;
                            case BrickFace.PosX: crossing = w >> 56; break;
                            case BrickFace.NegY: crossing = (w & VoxelBitMath.ColumnBottomMask) << 7; break;
                            case BrickFace.PosY: crossing = (w & VoxelBitMath.ColumnTopMask) >> 7; break;
                            case BrickFace.NegZ: crossing = z == 7 ? node.Mask.Words[0] : 0UL; break;
                            default: crossing = z == 0 ? node.Mask.Words[7] : 0UL; break;
                        }
                        ulong added = crossing & next.Left.Words[z] & ~old.Words[z];
                        next.Mask.Words[z] |= added;
                        changed |= added != 0;
                    }
                    if (!changed) continue;
                    if (old.IsEmpty()) touched.Add(ni);
                    if (!next.Queued) queue.Enqueue(ni);
                    next.Queued = true;
                    nodes[ni] = next;
                }
            }

            var island = new ExtractedIsland { Start = Voxels.Length, Min = Header.VoxelDims, Max = -1 };
            double3 sum = 0;
            double mass = 0;
            for (int i = 0; i < touched.Length; i++)
            {
                int index = touched[i];
                Node node = nodes[index];
                for (int z = 0; z < 8; z++)
                {
                    ulong w = node.Mask.Words[z];
                    node.Left.Words[z] &= ~w;
                    if (stable) continue;
                    while (w != 0)
                    {
                        int bit = math.tzcnt(w);
                        w &= w - 1;
                        int3 v = (node.Brick << 3) + new int3(bit >> 3, bit & 7, z);
                        byte id = Arena.Materials(node.Handle).Get(bit + z * 64);
                        float m = math.max(1e-6f, Palette.Value.Materials[id].VoxelMass(Header.VoxelSize));
                        sum += ((double3)v + 0.5) * m;
                        mass += m;
                        island.Min = math.min(island.Min, v);
                        island.Max = math.max(island.Max, v);
                        Voxels.Add(v);
                    }
                }
                node.Mask = default;
                nodes[index] = node;
            }
            touched.Clear();
            if (stable) return;
            island.Mass = (float)mass;
            island.CenterGrid = (float3)(sum / mass);
            island.Count = Voxels.Length - island.Start;
            Islands.Add(island);
        }

        static unsafe BrickOccupancy64 Close(BrickOccupancy64 mask, BrickOccupancy64 solid)
        {
            bool changed;
            do
            {
                changed = false;
                for (int z = 0; z < 8; z++)
                {
                    ulong before = mask.Words[z];
                    ulong seed = before;
                    if (z > 0) seed |= mask.Words[z - 1];
                    if (z < 7) seed |= mask.Words[z + 1];
                    ulong w = VoxelBitMath.ExpandColumnY(seed, solid.Words[z]);
                    w = VoxelBitMath.ExpandRowX(w, solid.Words[z]);
                    mask.Words[z] = w;
                    changed |= w != before;
                }
            } while (changed);
            return mask;
        }
    }
}

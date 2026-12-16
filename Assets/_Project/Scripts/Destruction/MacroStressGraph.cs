using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.Destruction
{
    internal struct MacroStressNode
    {
        public int3 Brick;
        public int MacroSlot;
        public int BrickHandle;
        public float Mass;
        public bool Anchored;
    }

    internal struct MacroStressSeam
    {
        public int A;
        public int B;
        public BrickFace Face;
        public ulong ContactMask;
        public ulong BreakableA;
        public ulong BreakableB;
        public float ContactArea; // м²: только совпавшие пары на общей грани
        public float Stiffness;
        public float CompressionLimit;
        public float TensionLimit;
        public float ShearLimit;
        public float Friction;

        public int ContactCount => math.countbits(ContactMask);
    }

    /// <summary>
    /// Двухсеточная модель M5: по узлу на непустой брик, по ребру на реальный контакт граней.
    /// Строит независимый снимок; читатель арены не должен пересекаться с аллокацией/карвингом (R5).
    /// </summary>
    internal static class MacroStressGraph
    {
        const float ReferenceVoxelSize = 0.1f; // пределы материалов заданы на грань 0.01 м²

        public static bool CanCut(in VoxelMaterialDef material) =>
            !material.IsUnbreakable && material.Hardness > 0f && math.isfinite(material.Hardness);

        public static unsafe void Build(in VoxelArena arena, in VoxelVolumeHeader header,
                                        BlobAssetReference<VoxelMaterialTableBlob> palette,
                                        NativeList<MacroStressNode> nodes, NativeList<MacroStressSeam> seams)
        {
            nodes.Clear();
            seams.Clear();
            float size = header.VoxelSize;
            if (!palette.IsCreated || !(size > 0f) || !math.isfinite(size))
                return;

            int3 dims = header.BrickDims;
            int offset = header.ArenaMacroOffset;
            double areaScale = size / (double)ReferenceVoxelSize;
            areaScale *= areaScale;
            double area = (double)size * size;
            double volume = area * size;
            bool floorAnchored = header.HasFlag(VoxelVolumeFlags.IsAnchored);
            ref var materials = ref palette.Value.Materials;
            using var occupiedNodes = new NativeHashMap<int, int>(math.clamp(header.MacroCapacity, 1, 256), Allocator.Temp);

            for (int z = 0; z < dims.z; z++)
            for (int y = 0; y < dims.y; y++)
            for (int x = 0; x < dims.x; x++)
            {
                var brick = new int3(x, y, z);
                int slot = VoxelBitMath.MacroIndex(offset, dims, brick);
                uint handle = arena.GetMacroSlot(slot);
                if (handle == VoxelArena.EmptyHandle)
                    continue;

                var occupancy = arena.Occupancy((int)handle);
                if (occupancy.IsEmpty())
                    continue;

                bool anchored = floorAnchored && y == 0 && VoxelBitMath.ExtractFace(occupancy, BrickFace.NegY) != 0UL;
                ref var brickMaterials = ref arena.Materials((int)handle);
                double densitySum = 0;
                for (int slice = 0; slice < VoxelBitMath.WordsPerBrick; slice++)
                {
                    ulong word = occupancy.Words[slice];
                    while (word != 0UL)
                    {
                        int bit = math.tzcnt(word) + (slice << 6);
                        word &= word - 1UL;
                        ref var material = ref materials[brickMaterials.Get(bit)];
                        if (material.Density > 0f && math.isfinite(material.Density))
                            densitySum += material.Density;
                        anchored |= material.IsAnchor;
                    }
                }

                occupiedNodes.Add(slot, nodes.Length);
                nodes.Add(new MacroStressNode
                {
                    Brick = brick, MacroSlot = slot, BrickHandle = (int)handle,
                    Mass = FiniteMeasure(densitySum * volume), Anchored = anchored,
                });
            }

            for (int i = 0; i < nodes.Length; i++)
            {
                var a = nodes[i];
                for (int axis = 0; axis < 3; axis++)
                {
                    var face = (BrickFace)(2 * axis + 1);
                    int3 adjacent = a.Brick + VoxelBitMath.FaceNormal(face);
                    if (!VoxelBitMath.InBounds(adjacent, dims) ||
                        !occupiedNodes.TryGetValue(VoxelBitMath.MacroIndex(offset, dims, adjacent), out int j))
                        continue;

                    var b = nodes[j];
                    var opposite = VoxelBitMath.Opposite(face);
                    ulong contact = VoxelBitMath.ExtractFace(arena.Occupancy(a.BrickHandle), face) &
                                    VoxelBitMath.ExtractFace(arena.Occupancy(b.BrickHandle), opposite);
                    if (contact == 0UL)
                        continue;
                    var seam = new MacroStressSeam
                    {
                        A = i, B = j, Face = face, ContactMask = contact,
                        ContactArea = FiniteMeasure(area * math.countbits(contact)),
                    };
                    double compressionSum = 0, tensionSum = 0, shearSum = 0, frictionSum = 0, stiffnessSum = 0;
                    ref var matA = ref arena.Materials(a.BrickHandle);
                    ref var matB = ref arena.Materials(b.BrickHandle);
                    while (contact != 0UL)
                    {
                        int bit = math.tzcnt(contact);
                        contact &= contact - 1UL;
                        ref var left = ref materials[matA.Get(VoxelBitMath.BitIndex(FaceCell(face, bit)))];
                        ref var right = ref materials[matB.Get(VoxelBitMath.BitIndex(FaceCell(opposite, bit)))];
                        if (CanCut(left)) seam.BreakableA |= 1UL << bit;
                        if (CanCut(right)) seam.BreakableB |= 1UL << bit;

                        // Каждая пара граней передаёт нагрузку по более слабому материалу.
                        // Пары на одном шве параллельны: вклад неповреждённой арматуры суммируется.
                        float compression = PairLimit(left.CompressiveLimit, right.CompressiveLimit, left.IsUnbreakable, right.IsUnbreakable);
                        compressionSum += compression;
                        tensionSum += PairLimit(left.TensileLimit, right.TensileLimit, left.IsUnbreakable, right.IsUnbreakable);
                        shearSum += PairLimit(left.ShearLimit, right.ShearLimit, left.IsUnbreakable, right.IsUnbreakable);
                        frictionSum += math.min(Friction(left.FrictionCoeff), Friction(right.FrictionCoeff));

                        // В палитре пока нет модуля Юнга. Жёсткость каждой пары оцениваем по
                        // пределу сжатия, делённому на расстояние между центрами бриков.
                        stiffnessSum += math.isfinite(compression) ? math.max(1f, compression) : 100000f;
                    }
                    seam.CompressionLimit = ScaledLimit(compressionSum, areaScale);
                    seam.TensionLimit = ScaledLimit(tensionSum, areaScale);
                    seam.ShearLimit = ScaledLimit(shearSum, areaScale);
                    seam.Friction = FiniteMeasure(frictionSum / seam.ContactCount);
                    seam.Stiffness = FiniteMeasure(stiffnessSum * areaScale / ((double)size * VoxelBitMath.BrickSize));
                    seams.Add(seam);
                }
            }
        }

        // A large finite palette/metric value is not an unbreakable limit.
        static float FiniteMeasure(double value) => (float)math.min(value, (double)float.MaxValue);
        static float ScaledLimit(double limit, double scale) =>
            double.IsPositiveInfinity(limit) ? float.PositiveInfinity : FiniteMeasure(limit * scale);

        static float Friction(float value) => math.isfinite(value) ? math.max(0f, value) : 0f;

        static float PairLimit(float a, float b, bool unbreakableA, bool unbreakableB) =>
            math.min(unbreakableA ? float.PositiveInfinity : a >= 0f ? a : 0f,
                     unbreakableB ? float.PositiveInfinity : b >= 0f ? b : 0f);

        /// <summary>Локальная ячейка по биту граничного среза (см. VoxelBitMath.ExtractFace).</summary>
        public static int3 FaceCell(BrickFace face, int bit)
        {
            int u = bit & 7;
            int v = bit >> 3;
            int plane = ((int)face & 1) == 0 ? 0 : VoxelBitMath.BrickMask;
            switch ((int)face >> 1)
            {
                case 0: return new int3(plane, u, v);
                case 1: return new int3(u, plane, v);
                default: return new int3(v, u, plane);
            }
        }
    }
}

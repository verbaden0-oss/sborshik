using System;
using System.Diagnostics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace VoxelTear.Core
{
    /// <summary>Свободный интервал в MacroBrickIndices.</summary>
    public struct MacroRange
    {
        public int Offset;
        public int Length;

        public int End => Offset + Length;
    }

    /// <summary>Внутреннее состояние арены. Живёт в неуправляемой памяти, на него указывает VoxelArena.</summary>
    internal struct VoxelArenaData
    {
        public UnsafeList<uint> MacroBrickIndices;       // слабы макро-сеток всех OVV (EmptyHandle = воздух)
        public UnsafeList<MacroRange> FreeMacroRanges;   // отсортированы по Offset, соседние слиты
        public UnsafeList<BrickOccupancy64> Occupancy;   // по brickHandle
        public UnsafeList<BrickMaterials512> Materials;  // по brickHandle
        public UnsafeList<uint> BrickDamageIndex;        // по brickHandle -> damageHandle или EmptyHandle
        public UnsafeList<BrickDamage512> Damages;       // по damageHandle
        public UnsafeList<int> FreeBrickHandles;         // стек свободных brickHandle (LIFO: тёплый кэш)
        public UnsafeList<int> FreeDamageHandles;
        public int LiveBrickCount;
        public int LiveDamageCount;
    }

    /// <summary>
    /// Глобальная неуправляемая арена вокселей всех OVV (Docs/01, §2).
    ///
    /// Это лёгкий дескриптор (указатель): его копии в компонентах и джобах видят одни и те же пулы.
    ///
    /// Потокобезопасность (риск R5): арена не защищена ECS safety system.
    ///  - Аллокации (AllocateMacro/AllocateBrick, SetVoxel в пустой брик, Reallocate/Release) могут
    ///    переаллоцировать пулы и инвалидировать указатели/ref — выполнять только на главном потоке
    ///    или в одном single-threaded джобе, когда никакие другие джобы арену не читают.
    ///  - Параллельные джобы могут читать арену и писать в РАЗНЫЕ брики уже выделенных handle'ов.
    ///  - Все джобы, работающие с ареной, сцепляются через один общий JobHandle (см. VoxelArenaSingleton).
    /// </summary>
    public unsafe struct VoxelArena : IDisposable
    {
        public const uint EmptyHandle = 0xFFFFFFFFu;

        [NativeDisableUnsafePtrRestriction]
        VoxelArenaData* m_Data;
        AllocatorManager.AllocatorHandle m_Allocator;

        // ================================================================ Жизненный цикл

        public static VoxelArena Create(int initialMacroCapacity, int initialBrickCapacity,
                                        AllocatorManager.AllocatorHandle allocator)
        {
            initialMacroCapacity = math.max(initialMacroCapacity, 64);
            initialBrickCapacity = math.max(initialBrickCapacity, 64);

            var arena = new VoxelArena { m_Allocator = allocator };
            arena.m_Data = AllocatorManager.Allocate<VoxelArenaData>(allocator);
            *arena.m_Data = new VoxelArenaData
            {
                MacroBrickIndices = new UnsafeList<uint>(initialMacroCapacity, allocator),
                FreeMacroRanges   = new UnsafeList<MacroRange>(16, allocator),
                Occupancy         = new UnsafeList<BrickOccupancy64>(initialBrickCapacity, allocator),
                Materials         = new UnsafeList<BrickMaterials512>(initialBrickCapacity, allocator),
                BrickDamageIndex  = new UnsafeList<uint>(initialBrickCapacity, allocator),
                Damages           = new UnsafeList<BrickDamage512>(64, allocator),
                FreeBrickHandles  = new UnsafeList<int>(256, allocator),
                FreeDamageHandles = new UnsafeList<int>(64, allocator),
            };
            return arena;
        }

        public bool IsCreated => m_Data != null;

        public void Dispose()
        {
            if (m_Data == null)
                return;

            ref var d = ref *m_Data;
            d.MacroBrickIndices.Dispose();
            d.FreeMacroRanges.Dispose();
            d.Occupancy.Dispose();
            d.Materials.Dispose();
            d.BrickDamageIndex.Dispose();
            d.Damages.Dispose();
            d.FreeBrickHandles.Dispose();
            d.FreeDamageHandles.Dispose();

            AllocatorManager.Free(m_Allocator, m_Data);
            m_Data = null;
        }

        // ================================================================ Статистика

        public int LiveBrickCount       => m_Data->LiveBrickCount;
        public int LiveDamageCount      => m_Data->LiveDamageCount;
        /// <summary>Длина пула бриков (живые + свободные слоты) = нужный размер GPU-пула.</summary>
        public int BrickPoolLength      => m_Data->Occupancy.Length;
        public int FreeBrickHandleCount => m_Data->FreeBrickHandles.Length;
        /// <summary>Длина MacroBrickIndices (включая свободные дыры) = нужный размер GPU-макро-сетки.</summary>
        public int MacroLength          => m_Data->MacroBrickIndices.Length;
        public int FreeMacroRangeCount  => m_Data->FreeMacroRanges.Length;
        public MacroRange GetFreeMacroRange(int i) => m_Data->FreeMacroRanges[i];

        // ================================================================ Прямой доступ (для джобов и GPU-загрузки)

        public uint* MacroPtr                  => m_Data->MacroBrickIndices.Ptr;
        public BrickOccupancy64* OccupancyPtr  => m_Data->Occupancy.Ptr;
        public BrickMaterials512* MaterialsPtr => m_Data->Materials.Ptr;

        public uint GetMacroSlot(int macroIndex)
        {
            CheckIndex(macroIndex, m_Data->MacroBrickIndices.Length);
            return m_Data->MacroBrickIndices[macroIndex];
        }

        public ref BrickOccupancy64 Occupancy(int brickHandle)
        {
            CheckIndex(brickHandle, m_Data->Occupancy.Length);
            return ref m_Data->Occupancy.ElementAt(brickHandle);
        }

        public ref BrickMaterials512 Materials(int brickHandle)
        {
            CheckIndex(brickHandle, m_Data->Materials.Length);
            return ref m_Data->Materials.ElementAt(brickHandle);
        }

        // ================================================================ Макро-сетки (First-Fit Free List)

        /// <summary>Выделяет непрерывный слаб длиной length, заполненный EmptyHandle. Возвращает offset.</summary>
        public int AllocateMacro(int length)
        {
            CheckPositive(length);
            ref var d = ref *m_Data;

            for (int i = 0; i < d.FreeMacroRanges.Length; i++)
            {
                MacroRange r = d.FreeMacroRanges[i];
                if (r.Length < length)
                    continue;

                if (r.Length == length)
                    RemoveRangeAt(ref d.FreeMacroRanges, i);
                else
                    d.FreeMacroRanges[i] = new MacroRange { Offset = r.Offset + length, Length = r.Length - length };

                FillMacro(r.Offset, length, EmptyHandle);
                return r.Offset;
            }

            int start = d.MacroBrickIndices.Length;
            for (int i = 0; i < length; i++)
                d.MacroBrickIndices.Add(EmptyHandle);
            return start;
        }

        /// <summary>
        /// Возвращает слаб в free list (со слиянием соседних интервалов и обрезкой хвоста).
        /// Брики внутри слаба НЕ освобождаются — для этого есть ReleaseVolume.
        /// </summary>
        public void FreeMacro(int offset, int length)
        {
            CheckPositive(length);
            ref var d = ref *m_Data;
            CheckRange(offset, length, d.MacroBrickIndices.Length);

            FillMacro(offset, length, EmptyHandle);

            ref var ranges = ref d.FreeMacroRanges;
            int i = 0;
            while (i < ranges.Length && ranges[i].Offset < offset)
                i++;

            CheckNoOverlap(ref ranges, i, offset, length);
            InsertRangeAt(ref ranges, i, new MacroRange { Offset = offset, Length = length });

            // Слияние со следующим интервалом
            if (i + 1 < ranges.Length && ranges[i].End == ranges[i + 1].Offset)
            {
                ranges.ElementAt(i).Length += ranges[i + 1].Length;
                RemoveRangeAt(ref ranges, i + 1);
            }

            // Слияние с предыдущим интервалом
            if (i > 0 && ranges[i - 1].End == ranges[i].Offset)
            {
                ranges.ElementAt(i - 1).Length += ranges[i].Length;
                RemoveRangeAt(ref ranges, i);
            }

            // Свободный хвост в конце списка просто отрезаем
            int last = ranges.Length - 1;
            if (last >= 0 && ranges[last].End == d.MacroBrickIndices.Length)
            {
                d.MacroBrickIndices.Resize(ranges[last].Offset);
                RemoveRangeAt(ref ranges, last);
            }
        }

        // ================================================================ Брики

        /// <summary>Выделяет обнулённый брик (переиспользует свободный handle, если есть).</summary>
        public int AllocateBrick()
        {
            ref var d = ref *m_Data;
            int h;

            int freeCount = d.FreeBrickHandles.Length;
            if (freeCount > 0)
            {
                h = d.FreeBrickHandles[freeCount - 1];
                d.FreeBrickHandles.Resize(freeCount - 1);
            }
            else
            {
                h = d.Occupancy.Length;
                d.Occupancy.Add(default);
                d.Materials.Add(default);
                d.BrickDamageIndex.Add(EmptyHandle);
            }

            d.Occupancy.ElementAt(h).Clear();
            d.Materials.ElementAt(h).Clear();
            d.BrickDamageIndex[h] = EmptyHandle;
            d.LiveBrickCount++;
            return h;
        }

        /// <summary>Возвращает брик (и его ленивый буфер урона) в пулы за O(1).</summary>
        public void FreeBrick(int brickHandle)
        {
            ref var d = ref *m_Data;
            CheckIndex(brickHandle, d.Occupancy.Length);

            uint dmg = d.BrickDamageIndex[brickHandle];
            if (dmg != EmptyHandle)
            {
                d.FreeDamageHandles.Add((int)dmg);
                d.BrickDamageIndex[brickHandle] = EmptyHandle;
                d.LiveDamageCount--;
            }

            d.FreeBrickHandles.Add(brickHandle);
            d.LiveBrickCount--;
        }

        // ================================================================ Ленивый урон

        public bool HasDamage(int brickHandle) => m_Data->BrickDamageIndex[brickHandle] != EmptyHandle;

        /// <summary>Буфер урона брика; выделяется (обнулённым) при первом обращении.</summary>
        public ref BrickDamage512 GetOrCreateDamage(int brickHandle)
        {
            ref var d = ref *m_Data;
            CheckIndex(brickHandle, d.Occupancy.Length);

            uint dmg = d.BrickDamageIndex[brickHandle];
            if (dmg == EmptyHandle)
            {
                int dh;
                int freeCount = d.FreeDamageHandles.Length;
                if (freeCount > 0)
                {
                    dh = d.FreeDamageHandles[freeCount - 1];
                    d.FreeDamageHandles.Resize(freeCount - 1);
                }
                else
                {
                    dh = d.Damages.Length;
                    d.Damages.Add(default);
                }

                d.Damages.ElementAt(dh).Clear();
                d.BrickDamageIndex[brickHandle] = (uint)dh;
                d.LiveDamageCount++;
                dmg = (uint)dh;
            }

            return ref d.Damages.ElementAt((int)dmg);
        }

        // ================================================================ Воксели OVV

        /// <summary>Handle брика по координате брика или EmptyHandle (в т.ч. вне границ).</summary>
        public uint GetBrickHandle(int macroOffset, int3 brickDims, int3 brick)
        {
            if (!VoxelBitMath.InBounds(brick, brickDims))
                return EmptyHandle;
            return m_Data->MacroBrickIndices[VoxelBitMath.MacroIndex(macroOffset, brickDims, brick)];
        }

        public bool IsSolid(int macroOffset, int3 brickDims, int3 voxel)
        {
            uint h = GetBrickHandle(macroOffset, brickDims, VoxelBitMath.BrickCoord(voxel));
            return h != EmptyHandle && m_Data->Occupancy.ElementAt((int)h).GetBit(VoxelBitMath.LocalCoord(voxel));
        }

        /// <summary>ID материала вокселя (0 = воздух, в т.ч. вне границ).</summary>
        public byte GetMaterial(int macroOffset, int3 brickDims, int3 voxel)
        {
            uint h = GetBrickHandle(macroOffset, brickDims, VoxelBitMath.BrickCoord(voxel));
            if (h == EmptyHandle)
                return 0;
            return m_Data->Materials.ElementAt((int)h).Get(VoxelBitMath.BitIndex(VoxelBitMath.LocalCoord(voxel)));
        }

        /// <summary>
        /// Точный AABB твёрдых вокселей объёма в координатах сетки: [min, max] включительно.
        /// Возвращает false для пустого объёма. Стоимость: O(число слотов) + O(1) на непустой брик.
        /// </summary>
        public bool TryComputeTightVoxelBounds(int macroOffset, int3 brickDims, out int3 min, out int3 max)
        {
            min = new int3(int.MaxValue);
            max = new int3(int.MinValue);
            bool any = false;
            ref var d = ref *m_Data;

            for (int bz = 0; bz < brickDims.z; bz++)
            for (int by = 0; by < brickDims.y; by++)
            for (int bx = 0; bx < brickDims.x; bx++)
            {
                var brick = new int3(bx, by, bz);
                uint h = d.MacroBrickIndices[VoxelBitMath.MacroIndex(macroOffset, brickDims, brick)];
                if (h == EmptyHandle)
                    continue;
                if (!VoxelBitMath.TryGetLocalBounds(d.Occupancy[(int)h], out int3 lmin, out int3 lmax))
                    continue;

                int3 origin = brick << VoxelBitMath.BrickShift;
                min = math.min(min, origin + lmin);
                max = math.max(max, origin + lmax);
                any = true;
            }
            return any;
        }

        /// <summary>Число твёрдых вокселей объёма (popcount по всем брикам).</summary>
        public int CountSolidVoxels(int macroOffset, int3 brickDims)
        {
            int count = 0;
            int length = brickDims.x * brickDims.y * brickDims.z;
            ref var d = ref *m_Data;
            for (int i = 0; i < length; i++)
            {
                uint h = d.MacroBrickIndices[macroOffset + i];
                if (h != EmptyHandle)
                    count += d.Occupancy.ElementAt((int)h).PopCount();
            }
            return count;
        }

        /// <summary>
        /// Записывает материал вокселя (0 = воздух). Пустой брик выделяется по требованию,
        /// опустевший брик освобождается. Возвращает изменение числа твёрдых вокселей (-1, 0, +1).
        /// </summary>
        public int SetVoxel(int macroOffset, int3 brickDims, int3 voxel, byte material) =>
            SetVoxel(macroOffset, brickDims, voxel, material, out _);

        /// <summary>Отдельно сообщает о смене материала: число ячеек при этом может не измениться.</summary>
        public int SetVoxel(int macroOffset, int3 brickDims, int3 voxel, byte material, out bool changed)
        {
            int3 brick = VoxelBitMath.BrickCoord(voxel);
            CheckBrickInBounds(brick, brickDims);

            ref var d = ref *m_Data;
            int macroIndex = VoxelBitMath.MacroIndex(macroOffset, brickDims, brick);
            uint h = d.MacroBrickIndices[macroIndex];
            int3 local = VoxelBitMath.LocalCoord(voxel);
            int bit = VoxelBitMath.BitIndex(local);

            bool wasSolid = h != EmptyHandle && d.Occupancy.ElementAt((int)h).GetBit(local);
            changed = wasSolid != (material != 0) ||
                (wasSolid && d.Materials.ElementAt((int)h).Get(bit) != material);
            if (!changed) return 0;

            // Урон принадлежит конкретному материалу ячейки, не месту в брике.
            if (h != EmptyHandle && HasDamage((int)h))
                d.Damages.ElementAt((int)d.BrickDamageIndex[(int)h]).Set(bit, 0);

            if (material == 0)
            {
                ref var occ = ref d.Occupancy.ElementAt((int)h);
                occ.SetBit(local, false);
                d.Materials.ElementAt((int)h).Set(bit, 0);

                if (occ.IsEmpty())
                {
                    FreeBrick((int)h);
                    d.MacroBrickIndices[macroIndex] = EmptyHandle;
                }
                return -1;
            }

            if (h == EmptyHandle)
            {
                h = (uint)AllocateBrick(); // может переаллоцировать пулы — ref берём только после
                d.MacroBrickIndices[macroIndex] = h;
            }

            ref var occupancy = ref d.Occupancy.ElementAt((int)h);
            occupancy.SetBit(local, true);
            d.Materials.ElementAt((int)h).Set(bit, material);
            return wasSolid ? 0 : 1;
        }

        // ================================================================ Объёмы OVV целиком

        /// <summary>Выделяет пустую макро-сетку под объём brickDims. Возвращает offset.</summary>
        public int AllocateVolume(int3 brickDims)
        {
            CheckPositive(brickDims.x); CheckPositive(brickDims.y); CheckPositive(brickDims.z);
            return AllocateMacro(brickDims.x * brickDims.y * brickDims.z);
        }

        /// <summary>Освобождает все брики объёма и его макро-сетку.</summary>
        public void ReleaseVolume(int macroOffset, int3 brickDims)
        {
            int length = brickDims.x * brickDims.y * brickDims.z;
            ref var d = ref *m_Data;
            for (int i = 0; i < length; i++)
            {
                uint h = d.MacroBrickIndices[macroOffset + i];
                if (h != EmptyHandle)
                    FreeBrick((int)h);
            }
            FreeMacro(macroOffset, length);
        }

        /// <summary>
        /// Переносит макро-сетку объёма в новый слаб размера newDims. Брик (b) старой сетки
        /// попадает в (b + brickShift) новой; брики, оказавшиеся вне новых границ, освобождаются.
        /// Возвращает новый offset (старый слаб освобождён).
        /// </summary>
        public int ReallocateVolume(int oldOffset, int3 oldDims, int3 newDims, int3 brickShift)
        {
            // Сначала выделяем новый слаб, чтобы он не пересёкся со старым.
            int newOffset = AllocateVolume(newDims);
            ref var d = ref *m_Data;

            for (int z = 0; z < oldDims.z; z++)
            for (int y = 0; y < oldDims.y; y++)
            for (int x = 0; x < oldDims.x; x++)
            {
                int3 oldBrick = new int3(x, y, z);
                int oldIndex = VoxelBitMath.MacroIndex(oldOffset, oldDims, oldBrick);
                uint h = d.MacroBrickIndices[oldIndex];
                if (h == EmptyHandle)
                    continue;

                int3 newBrick = oldBrick + brickShift;
                if (VoxelBitMath.InBounds(newBrick, newDims))
                    d.MacroBrickIndices[VoxelBitMath.MacroIndex(newOffset, newDims, newBrick)] = h;
                else
                    FreeBrick((int)h);

                d.MacroBrickIndices[oldIndex] = EmptyHandle;
            }

            FreeMacro(oldOffset, oldDims.x * oldDims.y * oldDims.z);
            return newOffset;
        }

        // ================================================================ Внутреннее

        void FillMacro(int offset, int length, uint value)
        {
            uint* p = m_Data->MacroBrickIndices.Ptr + offset;
            for (int i = 0; i < length; i++)
                p[i] = value;
        }

        static void InsertRangeAt(ref UnsafeList<MacroRange> list, int index, MacroRange value)
        {
            list.Add(value);
            for (int k = list.Length - 1; k > index; k--)
                list[k] = list[k - 1];
            list[index] = value;
        }

        static void RemoveRangeAt(ref UnsafeList<MacroRange> list, int index)
        {
            for (int k = index; k < list.Length - 1; k++)
                list[k] = list[k + 1];
            list.Resize(list.Length - 1);
        }

        // ================================================================ Проверки (только с ENABLE_UNITY_COLLECTIONS_CHECKS)

        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        static void CheckIndex(int index, int length)
        {
            if ((uint)index >= (uint)length)
                throw new IndexOutOfRangeException("VoxelArena: index out of range");
        }

        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        static void CheckPositive(int value)
        {
            if (value <= 0)
                throw new ArgumentException("VoxelArena: length must be positive");
        }

        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        static void CheckRange(int offset, int length, int total)
        {
            if (offset < 0 || offset + length > total)
                throw new ArgumentException("VoxelArena: macro range out of bounds");
        }

        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        static void CheckBrickInBounds(int3 brick, int3 brickDims)
        {
            if (!VoxelBitMath.InBounds(brick, brickDims))
                throw new ArgumentException("VoxelArena: voxel outside volume");
        }

        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        static void CheckNoOverlap(ref UnsafeList<MacroRange> ranges, int insertIndex, int offset, int length)
        {
            if (insertIndex > 0 && ranges[insertIndex - 1].End > offset)
                throw new InvalidOperationException("VoxelArena: double free of macro range");
            if (insertIndex < ranges.Length && offset + length > ranges[insertIndex].Offset)
                throw new InvalidOperationException("VoxelArena: double free of macro range");
        }
    }
}

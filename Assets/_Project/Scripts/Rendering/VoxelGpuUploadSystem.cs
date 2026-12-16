using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.Rendering
{
    /// <summary>
    /// Собирает объёмы с включённым VoxelGpuDirty, копирует их слоты макро-сетки и непустые брики
    /// в staging-буферы (Burst) и раскладывает в глобальные GPU-пулы через ScatterDirtyBricks.compute.
    ///
    /// Карвинг передаёт только изменённые слоты. После роста пула или полной записи — весь объём.
    /// </summary>
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [WorldSystemFilter(WorldSystemFilterFlags.Default)]
    public partial class VoxelGpuUploadSystem : SystemBase
    {
        VoxelGpuPoolManager m_Pools;
        BlobAssetReference<VoxelMaterialTableBlob> m_Palette;
        EntityQuery m_DirtyQuery;
        EntityQuery m_AllVolumesQuery, m_StressQuery;
        NativeHashMap<int, float> m_PreviousHeat, m_CurrentHeat;
        bool m_WarnedMissingSettings;

        public VoxelGpuPoolManager Pools => m_Pools;

        protected override void OnCreate()
        {
            m_DirtyQuery = GetEntityQuery(ComponentType.ReadOnly<VoxelVolumeHeader>(), ComponentType.ReadOnly<VoxelGpuDirty>());
            m_AllVolumesQuery = GetEntityQuery(ComponentType.ReadOnly<VoxelVolumeHeader>());
            m_StressQuery = GetEntityQuery(ComponentType.ReadOnly<VoxelVolumeHeader>(), ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<VoxelStressState>(), ComponentType.ReadOnly<VoxelBrickStress>());
            m_PreviousHeat = new NativeHashMap<int, float>(64, Allocator.Persistent);
            m_CurrentHeat = new NativeHashMap<int, float>(64, Allocator.Persistent);
            RequireForUpdate<VoxelArenaSingleton>();
        }

        protected override void OnDestroy()
        {
            m_Pools?.Dispose();
            m_Pools = null;
            if (m_PreviousHeat.IsCreated) m_PreviousHeat.Dispose();
            if (m_CurrentHeat.IsCreated) m_CurrentHeat.Dispose();
        }

        protected override void OnUpdate()
        {
            if (!EnsurePools())
                return;

            // Арена не отслеживается safety system: все джобы, которые могли её трогать, должны завершиться.
            EntityManager.CompleteAllTrackedJobs();
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;

            if (SystemAPI.TryGetSingleton(out VoxelMaterialTable table) && table.Table.IsCreated &&
                (!m_Pools.PaletteUploaded || m_Palette != table.Table))
            {
                UploadPalette(table);
                m_Palette = table.Table;
            }

            bool poolsRecreated = m_Pools.EnsureCapacity(arena.MacroLength, arena.BrickPoolLength);
            PublishStress(arena, table.Table, poolsRecreated);
            var query = poolsRecreated ? m_AllVolumesQuery : m_DirtyQuery;
            if (query.IsEmpty)
            {
                m_Pools.ResetFrameCounters();
                return;
            }

            using var entities = query.ToEntityArray(Allocator.TempJob);
            using var headers = query.ToComponentDataArray<VoxelVolumeHeader>(Allocator.TempJob);
            using var volumes = new NativeList<int2>(headers.Length, Allocator.TempJob);
            for (int i = 0; i < headers.Length; i++)
            {
                if (!poolsRecreated && EntityManager.HasBuffer<VoxelChangedBrick>(entities[i]))
                {
                    var changes = EntityManager.GetBuffer<VoxelChangedBrick>(entities[i], true);
                    if (!changes.IsEmpty)
                    {
                        for (int j = 0; j < changes.Length; j++)
                            volumes.Add(new int2(changes[j].MacroSlot, 1));
                        continue;
                    }
                }
                volumes.Add(new int2(headers[i].ArenaMacroOffset, headers[i].MacroCapacity));
            }

            var macroUpdates = new NativeList<uint2>(1024, Allocator.TempJob);
            var brickHeaders = new NativeList<BrickUploadHeader>(256, Allocator.TempJob);
            var stagingOcc = new NativeList<ulong>(256 * VoxelGpuPoolManager.OccupancyWordsPerBrick, Allocator.TempJob);
            var stagingMat = new NativeList<uint>(256 * VoxelGpuPoolManager.MaterialWordsPerBrick, Allocator.TempJob);

            new GatherVolumesJob
            {
                Arena = arena,
                Volumes = volumes.AsArray(),
                MacroUpdates = macroUpdates,
                BrickHeaders = brickHeaders,
                StagingOccupancy = stagingOcc,
                StagingMaterials = stagingMat,
            }.Run();

            using var damage = new NativeArray<uint>(brickHeaders.Length * VoxelGpuPoolManager.DamageWordsPerBrick,
                Allocator.TempJob, NativeArrayOptions.ClearMemory);
            new PackDamageJob { Arena = arena, Bricks = brickHeaders.AsArray(), Packed = damage }.Run();
            m_Pools.Upload(macroUpdates.AsArray(), brickHeaders.AsArray(), stagingOcc.AsArray(), stagingMat.AsArray(), damage);

            macroUpdates.Dispose();
            brickHeaders.Dispose();
            stagingOcc.Dispose();
            stagingMat.Dispose();

            for (int i = 0; i < entities.Length; i++)
            {
                if (EntityManager.HasBuffer<VoxelChangedBrick>(entities[i]))
                    EntityManager.GetBuffer<VoxelChangedBrick>(entities[i]).Clear();
                EntityManager.SetComponentEnabled<VoxelGpuDirty>(entities[i], false);
            }
        }

        // A separate display channel. The previous GPU map has no authority to validate a new occupant:
        // build the live map first, then clear only handles with no current reading.
        void PublishStress(in VoxelArena arena, BlobAssetReference<VoxelMaterialTableBlob> palette, bool recreated)
        {
            m_CurrentHeat.Clear();
            if (recreated) m_PreviousHeat.Clear(); // new GPU storage is prefilled with NoHeat
            var em = EntityManager;
            using var entities = m_StressQuery.ToEntityArray(Allocator.Temp);
            using var updates = new NativeList<uint2>(64, Allocator.Temp);
            foreach (var e in entities)
            {
                var h = em.GetComponentData<VoxelVolumeHeader>(e);
                if (!VoxelStressInputs.CanStress(h) || !em.HasComponent<VoxelStressDirty>(e) ||
                    em.IsComponentEnabled<VoxelStressDirty>(e) ||
                    VoxelStressReadout.VolumeStatus(h, em.GetComponentData<LocalTransform>(e), palette,
                        em.GetComponentData<VoxelStressState>(e), false) != VoxelStressStatus.Current)
                    continue;
                var stress = em.GetBuffer<VoxelBrickStress>(e, true);
                for (int i = 0; i < stress.Length; i++)
                {
                    var b = stress[i];
                    if (!VoxelStressReadout.HasReading(b) ||
                        (uint)(b.MacroSlot - h.ArenaMacroOffset) >= (uint)h.MacroCapacity ||
                        (uint)b.MacroSlot >= (uint)arena.MacroLength) continue;
                    uint handle = arena.GetMacroSlot(b.MacroSlot);
                    if (handle >= (uint)arena.BrickPoolLength || arena.Occupancy((int)handle).IsEmpty() ||
                        !m_CurrentHeat.TryAdd((int)handle, b.Ratio)) continue;
                    if (!m_PreviousHeat.TryGetValue((int)handle, out float was) || was != b.Ratio)
                        updates.Add(new uint2(handle, math.asuint(b.Ratio)));
                }
            }
            foreach (var previous in m_PreviousHeat)
                if (!m_CurrentHeat.ContainsKey(previous.Key))
                    updates.Add(new uint2((uint)previous.Key, math.asuint(VoxelStressReadout.NoHeat)));
            m_Pools.UploadStress(updates.AsArray());
            (m_PreviousHeat, m_CurrentHeat) = (m_CurrentHeat, m_PreviousHeat);
        }

        // Визуальный скол: по 4 бита на ячейку, урон в арене остаётся 8-битным.
        [BurstCompile]
        internal struct PackDamageJob : IJob
        {
            public VoxelArena Arena;
            [ReadOnly] public NativeArray<BrickUploadHeader> Bricks;
            public NativeArray<uint> Packed;

            public void Execute()
            {
                for (int i = 0; i < Bricks.Length; i++)
                {
                    int handle = (int)Bricks[i].DstBrickIndex;
                    if (!Arena.HasDamage(handle)) continue;
                    ref var source = ref Arena.GetOrCreateDamage(handle);
                    for (int word = 0; word < VoxelGpuPoolManager.DamageWordsPerBrick; word++)
                    {
                        uint value = 0;
                        for (int j = 0; j < 8; j++)
                            value |= (uint)(source.Get(word * 8 + j) >> 4) << (j * 4);
                        Packed[i * VoxelGpuPoolManager.DamageWordsPerBrick + word] = value;
                    }
                }
            }
        }

        bool EnsurePools()
        {
            if (m_Pools != null)
                return true;

            var settings = VoxelRenderSettings.Load();
            if (settings == null || settings.ScatterCompute == null)
            {
                if (!m_WarnedMissingSettings)
                {
                    Debug.LogWarning("[VoxelTear] Resources/VoxelRenderSettings (with ScatterCompute) not found: voxel GPU upload disabled. Run VoxelTear/Bootstrap Project.");
                    m_WarnedMissingSettings = true;
                }
                return false;
            }

            if (!SystemInfo.supportsComputeShaders)
            {
                if (!m_WarnedMissingSettings)
                {
                    Debug.LogError("[VoxelTear] Compute shaders are not supported on this device: voxel rendering disabled.");
                    m_WarnedMissingSettings = true;
                }
                return false;
            }

            m_Pools = new VoxelGpuPoolManager(settings.ScatterCompute, settings.InitialMacroSlots, settings.InitialBricks);
            return true;
        }

        void UploadPalette(VoxelMaterialTable table)
        {
            ref var mats = ref table.Table.Value.Materials;
            using var entries = new NativeArray<GpuMaterialEntry>(mats.Length, Allocator.Temp);
            var e = entries;
            for (int i = 0; i < mats.Length; i++)
                e[i] = GpuMaterialEntry.From(mats[i]);
            m_Pools.UploadPalette(entries);
        }

        /// <summary>Копирует слоты макро-сетки и непустые брики выбранных объёмов в staging-списки.</summary>
        [BurstCompile]
        public struct GatherVolumesJob : IJob
        {
            public VoxelArena Arena;
            [ReadOnly] public NativeArray<int2> Volumes; // x = macroOffset, y = число слотов
            public NativeList<uint2> MacroUpdates;
            public NativeList<BrickUploadHeader> BrickHeaders;
            public NativeList<ulong> StagingOccupancy;
            public NativeList<uint> StagingMaterials;

            public unsafe void Execute()
            {
                uint* macro = Arena.MacroPtr;
                BrickOccupancy64* occ = Arena.OccupancyPtr;
                BrickMaterials512* mats = Arena.MaterialsPtr;

                for (int v = 0; v < Volumes.Length; v++)
                {
                    int offset = Volumes[v].x;
                    int length = Volumes[v].y;
                    for (int i = 0; i < length; i++)
                    {
                        int slot = offset + i;
                        uint handle = macro[slot];
                        MacroUpdates.Add(new uint2((uint)slot, handle));

                        if (handle == VoxelArena.EmptyHandle)
                            continue;

                        BrickHeaders.Add(new BrickUploadHeader { DstBrickIndex = handle });
                        StagingOccupancy.AddRange(occ + handle, VoxelGpuPoolManager.OccupancyWordsPerBrick);
                        StagingMaterials.AddRange(mats + handle, VoxelGpuPoolManager.MaterialWordsPerBrick);
                    }
                }
            }
        }
    }
}

using System;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.ECS
{
    /// <summary>
    /// Создание OVV-сущностей на главном потоке (спавн, полигон, импорт).
    /// Рендер-компоненты добавляет VoxelTear.Rendering (VoxelRenderResources.AddRenderComponents).
    /// </summary>
    public static class VoxelVolumeFactory
    {
        public const float DefaultVoxelSize = 0.1f;

        public static VoxelArena GetArena(EntityManager em)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelArenaSingleton>());
            if (query.IsEmpty)
                throw new InvalidOperationException("VoxelArenaSingleton not found: VoxelArenaLifecycleSystem is not running in this World.");
            return query.GetSingleton<VoxelArenaSingleton>().Arena;
        }

        /// <summary>
        /// Создаёт пустой OVV. gridOriginOffset — положение вокселя (0,0,0) относительно пивота сущности
        /// (для центрированного объекта: -voxelDims * voxelSize / 2).
        /// </summary>
        public static Entity CreateVolume(EntityManager em, int3 voxelDims, float voxelSize, VoxelVolumeFlags flags,
                                          float3 position, quaternion rotation, float3 gridOriginOffset)
        {
            if (math.any(voxelDims <= 0))
                throw new ArgumentException("voxelDims must be positive");

            int3 brickDims = (voxelDims + VoxelBitMath.BrickMask) >> VoxelBitMath.BrickShift;
            if (math.any(brickDims > OvvGridMetaShaderProp.MaxBrickDim))
                throw new ArgumentException($"Volume too large: {brickDims} bricks (max {OvvGridMetaShaderProp.MaxBrickDim} per axis)");

            // Арена не под защитой safety system: перед изменением на главном потоке дожидаемся джобов.
            em.CompleteAllTrackedJobs();
            var arena = GetArena(em);
            int offset = arena.AllocateVolume(brickDims);
            if (offset + brickDims.x * brickDims.y * brickDims.z > OvvGridMetaShaderProp.MaxMacroOffset)
                throw new InvalidOperationException("Macro grid exceeds float-exact range of _OvvGridMeta");

            var header = new VoxelVolumeHeader
            {
                ArenaMacroOffset = offset,
                MacroCapacity = brickDims.x * brickDims.y * brickDims.z,
                BrickDims = brickDims,
                VoxelDims = voxelDims,
                VoxelSize = voxelSize,
                ActiveVoxelCount = 0,
                Flags = flags,
            };

            var e = em.CreateEntity();
            em.AddComponentData(e, header);
            em.AddComponentData(e, new VoxelVolumeCleanup { MacroOffset = offset, BrickDims = brickDims });
            em.AddComponentData(e, new VoxelLocalBounds
            {
                MinLocal = gridOriginOffset,
                MaxLocal = gridOriginOffset,
                GridOriginOffset = gridOriginOffset,
            });

            em.AddComponentData(e, LocalTransform.FromPositionRotation(position, rotation));
            em.AddComponentData(e, new PostTransformMatrix { Value = float4x4.Scale(1e-4f) });
            em.AddComponentData(e, new LocalToWorld { Value = float4x4.identity });

            em.AddComponentData(e, OvvGridMetaShaderProp.Pack(header));
            em.AddComponentData(e, new OvvTightBoundsMinShaderProp { Value = new float4(gridOriginOffset, 0f) });
            em.AddComponentData(e, new OvvTightBoundsSizeShaderProp { Value = float4.zero });
            em.AddComponentData(e, new OvvGridOriginShaderProp { Value = new float4(gridOriginOffset, 0f) });

            em.AddBuffer<VoxelChangedBrick>(e);
            em.AddBuffer<VoxelBrickStress>(e);
            em.AddComponent<VoxelStressState>(e);
            em.AddComponent<VoxelStressDirty>(e);
            em.AddComponent<VoxelSplitImpulse>(e);
            em.AddComponent<VoxelGpuDirty>(e);
            em.AddComponent<VoxelIntegrityDirty>(e);
            em.AddComponent<VoxelColliderDirty>(e);
            em.SetComponentEnabled<VoxelGpuDirty>(e, true);
            em.SetComponentEnabled<VoxelIntegrityDirty>(e, false);
            em.SetComponentEnabled<VoxelColliderDirty>(e, true);

            return e;
        }

        /// <summary>Центрированный OVV: пивот в геометрическом центре сетки.</summary>
        public static Entity CreateCenteredVolume(EntityManager em, int3 voxelDims, float voxelSize, VoxelVolumeFlags flags,
                                                  float3 position, quaternion rotation)
        {
            float3 origin = -(float3)voxelDims * voxelSize * 0.5f;
            return CreateVolume(em, voxelDims, voxelSize, flags, position, rotation, origin);
        }

        /// <summary>Изменение физической опоры с ревизией, даже если флаг потом вернут обратно.</summary>
        public static bool SetAnchored(EntityManager em, Entity entity, bool anchored)
        {
            if (!em.HasComponent<VoxelVolumeHeader>(entity)) return false;
            var header = em.GetComponentData<VoxelVolumeHeader>(entity);
            if (header.HasFlag(VoxelVolumeFlags.IsAnchored) == anchored) return false;
            header.Flags = anchored ? header.Flags | VoxelVolumeFlags.IsAnchored :
                header.Flags & ~VoxelVolumeFlags.IsAnchored;
            header.AdvanceAnchorRevision();
            em.SetComponentData(entity, header);
            em.SetComponentEnabled<VoxelColliderDirty>(entity, true);
            em.SetComponentEnabled<VoxelStressDirty>(entity, true);
            return true;
        }

        /// <summary>Начинает пакетную запись вокселей в объём (см. VoxelVolumeWriter).</summary>
        public static VoxelVolumeWriter BeginWrite(EntityManager em, Entity volume)
        {
            em.CompleteAllTrackedJobs();
            return new VoxelVolumeWriter(em, volume, GetArena(em), em.GetComponentData<VoxelVolumeHeader>(volume));
        }
    }

    /// <summary>
    /// Пакетная запись вокселей с главного потока. End() сохраняет счётчик вокселей и взводит dirty-флаги.
    /// <code>
    /// var w = VoxelVolumeFactory.BeginWrite(em, e);
    /// w.Set(new int3(1, 2, 3), VoxelMaterialIds.Concrete);
    /// w.End();
    /// </code>
    /// </summary>
    public struct VoxelVolumeWriter
    {
        readonly EntityManager m_Em;
        readonly Entity m_Entity;
        VoxelArena m_Arena;
        VoxelVolumeHeader m_Header;
        int m_Delta;
        bool m_Changed;

        internal VoxelVolumeWriter(EntityManager em, Entity entity, VoxelArena arena, VoxelVolumeHeader header)
        {
            m_Em = em;
            m_Entity = entity;
            m_Arena = arena;
            m_Header = header;
            m_Delta = 0;
            m_Changed = false;
        }

        public int3 VoxelDims => m_Header.VoxelDims;

        public bool InBounds(int3 voxel) => VoxelBitMath.InBounds(voxel, m_Header.VoxelDims);

        /// <summary>Записывает материал (0 = воздух); координаты вне VoxelDims игнорируются.</summary>
        public void Set(int3 voxel, byte material)
        {
            if (!InBounds(voxel))
                return;
            m_Delta += m_Arena.SetVoxel(m_Header.ArenaMacroOffset, m_Header.BrickDims, voxel, material, out bool changed);
            m_Changed |= changed;
        }

        public byte Get(int3 voxel) =>
            InBounds(voxel) ? m_Arena.GetMaterial(m_Header.ArenaMacroOffset, m_Header.BrickDims, voxel) : (byte)0;

        /// <summary>Заполняет параллелепипед [min, max) материалом.</summary>
        public void FillBox(int3 min, int3 max, byte material)
        {
            min = math.max(min, 0);
            max = math.min(max, m_Header.VoxelDims);
            for (int z = min.z; z < max.z; z++)
            for (int y = min.y; y < max.y; y++)
            for (int x = min.x; x < max.x; x++)
                Set(new int3(x, y, z), material);
        }

        public void End()
        {
            m_Header.ActiveVoxelCount += m_Delta;
            if (m_Changed) m_Header.AdvanceShapeRevision();
            m_Delta = 0;
            m_Changed = false;
            // The upload may also contain wear written directly during checkpoint restore.
            m_Em.SetComponentData(m_Entity, m_Header);
            m_Em.GetBuffer<VoxelChangedBrick>(m_Entity).Clear(); // пакетная запись обновляет весь OVV
            m_Em.SetComponentEnabled<VoxelGpuDirty>(m_Entity, true);
            m_Em.SetComponentEnabled<VoxelColliderDirty>(m_Entity, true);
            m_Em.SetComponentEnabled<VoxelStressDirty>(m_Entity, true);
        }
    }
}

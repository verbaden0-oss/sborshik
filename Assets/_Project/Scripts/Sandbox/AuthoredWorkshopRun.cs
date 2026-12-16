using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.ECS.Components;
using VoxelTear.Rendering;
using VoxelTear.VoxImport;

namespace VoxelTear.Sandbox
{
    /// <summary>One room instance; definitions can be reused, never the loading owners or live voxel cells.</summary>
    public sealed class AuthoredWorkshopRun : IDisposable
    {
        sealed class ObjectRun
        {
            public Entity Owner, Volume;
            public int InitialCells;
            public string Id;
        }

        readonly World m_World;
        readonly Dictionary<string, ObjectRun> m_Objects = new(StringComparer.Ordinal);
        readonly Dictionary<VoxPrefabAsset, BlobAssetReference<VoxBakedVolumeBlob>> m_Baked = new();
        bool m_Bound, m_Disposed;
        EntityManager EM => m_World.EntityManager;
        public WorkshopRoomLevel Level { get; }
        public string Failure { get; private set; }
        public float3 Start => WorkshopRoomCatalog.Origin + (float3)Level.entry;
        public float3 Return => WorkshopRoomCatalog.Origin + (float3)Level.returnPoint;

        internal AuthoredWorkshopRun(World world, WorkshopRoomCatalog catalog, WorkshopRoomLevel level)
        {
            m_World = world;
            Level = level;
            try
            {
                var em = EM;
                foreach (var p in level.objects)
                {
                    var m = catalog.Modules[p.module];
                    if (!m_Baked.TryGetValue(m.SourceAsset, out var blob))
                    {
                        blob = VoxBakeData.Create(m.SourceAsset.Data, Allocator.Persistent);
                        m_Baked.Add(m.SourceAsset, blob);
                    }

                    var owner = em.CreateEntity();
                    m_Objects.Add(p.id, new ObjectRun { Id = p.id, Owner = owner });
                    var position = WorkshopRoomCatalog.Origin + (float3)p.position;
                    em.AddComponentData(owner, LocalTransform.FromPositionRotationScale(position,
                        quaternion.RotateY(math.radians(p.yaw)),p.scale));
                    em.AddComponentData(owner, new VoxBakedPrefab
                    {
                        Blob = blob, VoxelSize = m.unit, DefaultAnchor = m.DefaultAnchor, AllowSplitting = m.split,
                        CanonicalMaterial = (byte)m.material, NoCollider = m.Marker, PreciseCollider = true, StaticTerrain = m.Terrain,
                        Label = new FixedString128Bytes(level.id + "/" + p.id)
                    });
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool BindSpawned()
        {
            if (m_Disposed || !m_World.IsCreated || Failure != null) return false;
            if (m_Bound) return true;
            var em = EM;
            foreach (var o in m_Objects.Values)
                if (!em.HasBuffer<VoxSpawnedVolume>(o.Owner)) return false;

            foreach (var o in m_Objects.Values)
            {
                var parts = em.GetBuffer<VoxSpawnedVolume>(o.Owner, true);
                if (parts.Length != 1 || !em.HasComponent<VoxelVolumeHeader>(parts[0].Volume))
                {
                    Failure = Level.id + "/" + o.Id + ": импорт не создал ровно один физический модуль.";
                    return false;
                }
                o.Volume = parts[0].Volume;
                o.InitialCells = em.GetComponentData<VoxelVolumeHeader>(o.Volume).ActiveVoxelCount;
                em.AddComponentData(o.Volume, new WorkshopVolumeIdentity { Id = new FixedString64Bytes(Level.id + "." + o.Id) });
            }

            m_Bound = true;
            return true;
        }

        public bool Ready
        {
            get
            {
                if (!BindSpawned()) return false;
                var em = EM;
                foreach (var o in m_Objects.Values)
                    if (!em.HasComponent<VoxelVolumeHeader>(o.Volume) ||
                        em.IsComponentEnabled<VoxelColliderDirty>(o.Volume) || em.IsComponentEnabled<VoxelGpuDirty>(o.Volume))
                        return false;
                return true;
            }
        }

        public Entity Owner(string objectId) => !m_Disposed && m_Objects.TryGetValue(objectId,out var o) ? o.Owner : Entity.Null;
        public Entity Volume(string objectId) => !m_Disposed && m_Objects.TryGetValue(objectId,out var o) ? o.Volume : Entity.Null;
        public int Removed
        {
            get
            {
                if (!m_Bound || m_Disposed) return 0;
                var goal = m_Objects[Level.goalId];
                var em = EM;
                int active = em.HasComponent<VoxelVolumeHeader>(goal.Volume)
                    ? em.GetComponentData<VoxelVolumeHeader>(goal.Volume).ActiveVoxelCount : 0;
                return math.max(0, goal.InitialCells - active);
            }
        }
        public bool Completed => Removed >= Level.goalCells;

        public void Dispose()
        {
            if (m_Disposed) return;
            m_Disposed = true;
            if (m_World != null && m_World.IsCreated)
            {
                var em = EM;
                em.CompleteAllTrackedJobs();
                using var owners = new NativeHashSet<Entity>(m_Objects.Count + 1, Allocator.Temp);
                foreach (var o in m_Objects.Values) owners.Add(o.Owner);
                // Same inherited ownership used by the importer and the splitter. A loose shard is still ours.
                using var q = em.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<VoxelSourceOwner>(), ComponentType.ReadOnly<VoxelVolumeHeader>() },
                    Options = EntityQueryOptions.IncludeDisabledEntities
                });
                using var candidates = q.ToEntityArray(Allocator.Temp);
                foreach (var e in candidates)
                    if (owners.Contains(em.GetComponentData<VoxelSourceOwner>(e).Owner)) em.DestroyEntity(e);
                foreach (var o in m_Objects.Values)
                    if (em.Exists(o.Owner) && em.HasComponent<VoxBakedPrefab>(o.Owner)) em.DestroyEntity(o.Owner);
                m_World.GetExistingSystemManaged<MicroDebrisGpuSystem>()?.ClearEffects();
            }
            foreach (var blob in m_Baked.Values) if (blob.IsCreated) blob.Dispose();
            m_Baked.Clear();
            m_Objects.Clear();
        }
    }
}

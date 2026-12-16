using System;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.Physics
{
    /// <summary>Спящие обломки вытесняются первыми; при полном активном пуле приоритет у новых тел.</summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(VoxelColliderBuildSystem))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    public partial struct DebrisTierManagerSystem : ISystem
    {
        public const int TierALimit = 256, TierBLimit = 512;
        public const float RestTime = 0.8f;

        struct Candidate : IComparable<Candidate>
        {
            public Entity Entity;
            public double Created;
            public bool Resting;
            public int CompareTo(Candidate other)
            {
                if (Resting != other.Resting) return Resting ? -1 : 1;
                int age = Created.CompareTo(other.Created);
                return age != 0 ? age : Entity.Index.CompareTo(other.Entity.Index);
            }
        }

        EntityQuery m_Bodies;
        public void OnCreate(ref SystemState state)
        {
            m_Bodies = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<DebrisBody, VoxelVolumeHeader, LocalTransform>().Build(ref state);
            state.RequireForUpdate(m_Bodies);
            state.RequireForUpdate<VoxelArenaSingleton>();
            state.RequireForUpdate<VoxelMaterialTable>();
        }

        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            using var bodies = m_Bodies.ToEntityArray(Allocator.Temp);
            using var large = new NativeList<Candidate>(Allocator.Temp);
            using var small = new NativeList<Candidate>(Allocator.Temp);
            foreach (var e in bodies)
            {
                var h = em.GetComponentData<VoxelVolumeHeader>(e);
                if (h.ActiveVoxelCount == 0)
                {
                    em.DestroyEntity(e);
                    continue;
                }
                var body = em.GetComponentData<DebrisBody>(e);
                bool moving = em.HasComponent<PhysicsVelocity>(e);
                if (moving)
                {
                    var v = em.GetComponentData<PhysicsVelocity>(e);
                    bool slow = math.lengthsq(v.Linear) < 0.0025f && math.lengthsq(v.Angular) < 0.01f;
                    body.QuietTime = slow ? body.QuietTime + SystemAPI.Time.DeltaTime : 0f;
                    em.SetComponentData(e, body);
                }
                var item = new Candidate { Entity = e, Created = body.Created, Resting = !moving || body.QuietTime >= RestTime };
                if (h.HasFlag(VoxelVolumeFlags.IsDebrisTierB))
                {
                    if (moving && item.Resting) Freeze(em, e);
                    small.Add(item);
                }
                else if (moving && h.HasFlag(VoxelVolumeFlags.IsDebrisTierA)) large.Add(item);
            }

            if (large.Length > TierALimit)
            {
                large.AsArray().Sort();
                for (int i = 0; i < large.Length - TierALimit; i++)
                {
                    var e = large[i].Entity;
                    var h = em.GetComponentData<VoxelVolumeHeader>(e);
                    if (!h.HasFlag(VoxelVolumeFlags.IsAnchored)) h.AdvanceAnchorRevision();
                    h.Flags = (h.Flags & ~VoxelVolumeFlags.AllowSplitting) | VoxelVolumeFlags.IsAnchored;
                    em.SetComponentData(e, h);
                    Freeze(em, e);
                }
            }

            if (small.Length <= TierBLimit) return;
            small.AsArray().Sort();
            em.CompleteAllTrackedJobs();
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;
            var palette = SystemAPI.GetSingleton<VoxelMaterialTable>().Table;
            var stream = SystemAPI.GetSingletonEntity<MicroDebrisSpawn>();
            for (int i = 0; i < small.Length - TierBLimit; i++)
            {
                var e = small[i].Entity;
                var h = em.GetComponentData<VoxelVolumeHeader>(e);
                var t = em.GetComponentData<LocalTransform>(e);
                var origin = em.GetComponentData<VoxelLocalBounds>(e).GridOriginOffset;
                var v = em.HasComponent<PhysicsVelocity>(e) ? em.GetComponentData<PhysicsVelocity>(e).Linear : float3.zero;
                var spawns = em.GetBuffer<MicroDebrisSpawn>(stream);
                for (int z = 0; z < h.VoxelDims.z; z++)
                for (int y = 0; y < h.VoxelDims.y; y++)
                for (int x = 0; x < h.VoxelDims.x; x++)
                {
                    int3 p = new int3(x, y, z);
                    byte id = arena.GetMaterial(h.ArenaMacroOffset, h.BrickDims, p);
                    if (id == 0 || spawns.Length >= MicroDebrisSpawn.MaxCount) continue;
                    var c = palette.Value.Materials[id].Albedo;
                    spawns.Add(new MicroDebrisSpawn
                    {
                        Position = t.TransformPoint(origin + ((float3)p + 0.5f) * h.VoxelSize),
                        Size = h.VoxelSize * t.Scale, Velocity = v, BirthTime = (float)SystemAPI.Time.ElapsedTime,
                        Lifetime = 4f, Spin = new float2(1, 2),
                        Color = c.r | ((uint)c.g << 8) | ((uint)c.b << 16) | ((uint)c.a << 24)
                    });
                }
                em.DestroyEntity(e);
            }
        }

        static void Freeze(EntityManager em, Entity e)
        {
            em.RemoveComponent<PhysicsVelocity>(e);
            em.RemoveComponent<PhysicsMass>(e);
            em.RemoveComponent<PhysicsDamping>(e);
        }
    }
}

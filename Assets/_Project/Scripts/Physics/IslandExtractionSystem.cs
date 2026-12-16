using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Extensions;
using Unity.Rendering;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;
using VoxelTear.Rendering;

namespace VoxelTear.Physics
{
    public struct DebrisBody : IComponentData
    {
        public double Created;
        public float QuietTime;
        public float3 InitialAngularWorld;
        public bool InitializeVelocity;
    }

    /// <summary>Tier 1: перенос материала и повреждений в компактный OVV без скачка мировой позы.</summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(MacroStressSystem))]
    [UpdateBefore(typeof(VoxelBoundsSyncSystem))]
    public partial struct IslandExtractionSystem : ISystem
    {
        EntityQuery m_Dirty;
        int m_Cursor;

        public void OnCreate(ref SystemState state)
        {
            m_Dirty = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<VoxelVolumeHeader, VoxelLocalBounds, LocalTransform, VoxelIntegrityDirty, VoxelSplitImpulse>()
                .Build(ref state);
            state.RequireForUpdate<VoxelArenaSingleton>();
            state.RequireForUpdate<VoxelMaterialTable>();
        }

        public void OnUpdate(ref SystemState state)
        {
            if (m_Dirty.IsEmpty) return;
            var em = state.EntityManager;
            em.CompleteAllTrackedJobs();
            using var entities = m_Dirty.ToEntityArray(Allocator.Temp);
            using var islands = new NativeList<ExtractedIsland>(Allocator.TempJob);
            using var voxels = new NativeList<int3>(Allocator.TempJob);
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;
            var palette = SystemAPI.GetSingleton<VoxelMaterialTable>().Table;
            var stream = SystemAPI.GetSingletonEntity<MicroDebrisSpawn>();
            double now = SystemAPI.Time.ElapsedTime;
            long budget = FrameBudgetScheduler.Begin(em, now);
            int start = m_Cursor % entities.Length;
            for (int i = 0; i < entities.Length; i++)
            {
                if (i > 0 && FrameBudgetScheduler.Exhausted(budget)) break;
                int index = (start + i) % entities.Length;
                m_Cursor = index + 1;
                var parent = entities[index];
                var h = em.GetComponentData<VoxelVolumeHeader>(parent);
                var impulse = em.GetComponentData<VoxelSplitImpulse>(parent);
                em.SetComponentEnabled<VoxelIntegrityDirty>(parent, false);
                em.SetComponentData(parent, default(VoxelSplitImpulse));
                if (!h.HasFlag(VoxelVolumeFlags.AllowSplitting) || h.HasFlag(VoxelVolumeFlags.IsStaticTerrain)
                    || h.ActiveVoxelCount == 0) continue;

                new BitwiseFloodFillJob
                {
                    Arena = arena, Header = h, Palette = palette, Islands = islands, Voxels = voxels
                }.Run();
                int keep = -1;
                if (!h.HasFlag(VoxelVolumeFlags.IsAnchored))
                    for (int j = 0; j < islands.Length; j++)
                        if (keep == -1 || islands[j].Count > islands[keep].Count) keep = j;

                if (islands.Length <= (keep < 0 ? 0 : 1)) continue;
                var t = em.GetComponentData<LocalTransform>(parent);
                var origin = em.GetComponentData<VoxelLocalBounds>(parent).GridOriginOffset;
                float3 velocity = 0, angular = 0, com = t.Position;
                if (em.HasComponent<PhysicsVelocity>(parent) && em.HasComponent<PhysicsMass>(parent))
                {
                    var v = em.GetComponentData<PhysicsVelocity>(parent);
                    var mass = em.GetComponentData<PhysicsMass>(parent);
                    velocity = v.Linear;
                    angular = v.GetAngularVelocityWorldSpace(mass, t.Rotation);
                    com = t.TransformPoint(mass.CenterOfMass);
                }
                bool render = em.HasComponent<MaterialMeshInfo>(parent);
                for (int j = 0; j < islands.Length; j++)
                {
                    if (j == keep) continue;
                    var part = islands[j];
                    float3 center = t.TransformPoint(origin + part.CenterGrid * h.VoxelSize);
                    float3 r = center - impulse.Center;
                    float3 inherited = velocity + math.cross(angular, center - com);
                    float3 kick = math.normalizesafe(r, math.up()) * math.min(20f,
                        impulse.Strength / (math.max(0.1f, part.Mass) * (1f + math.lengthsq(r))));
                    var child = Entity.Null;
                    VoxelVolumeHeader dst = default;
                    if (part.Count > 3)
                    {
                        var flags = part.Count > 12
                            ? VoxelVolumeFlags.IsDebrisTierA | VoxelVolumeFlags.AllowSplitting
                            : VoxelVolumeFlags.IsDebrisTierB;
                        if (h.HasFlag(VoxelVolumeFlags.NoCollider)) flags |= VoxelVolumeFlags.NoCollider;
                        child = VoxelVolumeFactory.CreateVolume(em, part.Max - part.Min + 1, h.VoxelSize, flags,
                            center, t.Rotation, ((float3)part.Min - part.CenterGrid) * h.VoxelSize);
                        em.SetComponentData(child, LocalTransform.FromPositionRotationScale(center, t.Rotation, t.Scale));
                        dst = em.GetComponentData<VoxelVolumeHeader>(child);
                        if (em.HasComponent<SandboxOwner>(parent))
                            em.AddComponentData(child, em.GetComponentData<SandboxOwner>(parent));
                        if (em.HasComponent<VoxelSourceOwner>(parent))
                            em.AddComponentData(child, em.GetComponentData<VoxelSourceOwner>(parent));
                        em.AddComponentData(child, new DebrisBody
                        {
                            Created = now, InitialAngularWorld = angular, InitializeVelocity = true
                        });
                        if ((flags & VoxelVolumeFlags.NoCollider) == 0)
                            em.AddComponentData(child, new PhysicsVelocity { Linear = inherited + kick });
                    }

                    var particles = em.GetBuffer<MicroDebrisSpawn>(stream);
                    for (int k = 0; k < part.Count; k++)
                    {
                        int3 src = voxels[part.Start + k];
                        byte id = arena.GetMaterial(h.ArenaMacroOffset, h.BrickDims, src);
                        if (child != Entity.Null)
                        {
                            int3 dest = src - part.Min;
                            dst.ActiveVoxelCount += arena.SetVoxel(dst.ArenaMacroOffset, dst.BrickDims, dest, id);
                            TransferDamage(arena, h, dst, src, dest);
                        }
                        else if (particles.Length < MicroDebrisSpawn.MaxCount)
                        {
                            var c = palette.Value.Materials[id].Albedo;
                            float3 world = t.TransformPoint(origin + ((float3)src + 0.5f) * h.VoxelSize);
                            particles.Add(new MicroDebrisSpawn
                            {
                                Position = world, Size = h.VoxelSize * t.Scale, Velocity = inherited + kick,
                                Color = c.r | ((uint)c.g << 8) | ((uint)c.b << 16) | ((uint)c.a << 24),
                                BirthTime = (float)now, Lifetime = 5f + k * 0.6f, Spin = new float2(4, -2)
                            });
                        }
                        h.ActiveVoxelCount += arena.SetVoxel(h.ArenaMacroOffset, h.BrickDims, src, VoxelMaterialIds.Air);
                    }
                    if (child != Entity.Null)
                    {
                        // A child gets its own graph and no stress/displacement from the parent.
                        dst.AdvanceShapeRevision();
                        em.SetComponentData(child, dst);
                        if (render) VoxelRenderResources.AddRenderComponents(em, child);
                    }
                }
                h.AdvanceShapeRevision();
                em.SetComponentData(parent, h);
                em.GetBuffer<VoxelChangedBrick>(parent).Clear();
                em.SetComponentEnabled<VoxelGpuDirty>(parent, true);
                em.SetComponentEnabled<VoxelColliderDirty>(parent, true);
                em.SetComponentEnabled<VoxelStressDirty>(parent, true);
            }
        }

        static void TransferDamage(VoxelArena arena, in VoxelVolumeHeader from, in VoxelVolumeHeader to, int3 src, int3 dst)
        {
            int h = (int)arena.GetBrickHandle(from.ArenaMacroOffset, from.BrickDims, src >> 3);
            if (!arena.HasDamage(h)) return;
            byte value = arena.GetOrCreateDamage(h).Get(VoxelBitMath.BitIndex(src & 7));
            if (value == 0) return;
            int target = (int)arena.GetBrickHandle(to.ArenaMacroOffset, to.BrickDims, dst >> 3);
            arena.GetOrCreateDamage(target).Set(VoxelBitMath.BitIndex(dst & 7), value);
        }
    }
}

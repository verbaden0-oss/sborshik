using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.Physics;
using VoxelTear.ECS.Components;

namespace VoxelTear.Gameplay
{
    /// <summary>Ввод превращается только в команды; арена меняется одним писателем в VoxelDamageSystem.</summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(VoxelDamageSystem))]
    public partial struct WeaponSystems : ISystem
    {
        public const int ScatterCount = 12;
        public const int MaxCharges = 8;
        NativeArray<float3> m_Directions;
        NativeArray<VoxelRayHit> m_Hits;

        public void OnCreate(ref SystemState state)
        {
            m_Directions = new NativeArray<float3>(ScatterCount + 1, Allocator.Persistent);
            m_Hits = new NativeArray<VoxelRayHit>(ScatterCount + 1, Allocator.Persistent);
            state.RequireForUpdate<PlayerIntent>();
            state.RequireForUpdate<VoxelArenaSingleton>();
            state.RequireForUpdate<VoxelMaterialTable>();
        }

        public void OnDestroy(ref SystemState state)
        {
            if (m_Directions.IsCreated) m_Directions.Dispose();
            if (m_Hits.IsCreated) m_Hits.Dispose();
        }

        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            em.CompleteAllTrackedJobs();
            var input = SystemAPI.GetSingleton<PlayerIntent>();
            var tool = SystemAPI.GetSingleton<ToolState>();
            var held = SystemAPI.GetSingleton<HeldObject>();
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;
            var table = SystemAPI.GetSingleton<VoxelMaterialTable>().Table;
            var commands = SystemAPI.GetSingletonBuffer<VoxelDamageCommand>();
            var charges = SystemAPI.GetSingletonBuffer<PlacedCharge>();
            double now = SystemAPI.Time.ElapsedTime;
            bool fire = input.Fire && !input.Grab && held.Target == Entity.Null && now >= tool.Cooldown;
            bool scatter = fire && input.Tool == DemolitionTool.Scatter;
            int rayCount = scatter ? ScatterCount + 1 : 1;
            m_Directions[0] = input.Forward;
            m_Hits[0] = new VoxelRayHit { Distance = 45f };
            for (int i = 1; i < rayCount; i++)
            {
                float angle = i * 2.399963f + tool.Sequence * 0.63f;
                float radius = math.sqrt((i - 0.5f) / ScatterCount) * math.tan(math.radians(7f));
                math.sincos(angle, out float s, out float c);
                m_Directions[i] = math.normalize(input.Forward + radius * (c * input.Right + s * input.Up));
                m_Hits[i] = new VoxelRayHit { Distance = 25f };
            }
            new AimJob { Arena = arena, Eye = input.Eye, Directions = m_Directions, Hits = m_Hits, Count = rayCount }.Run();
            var hit = m_Hits[0];
            tool.Focus = hit;
            tool.Hardness = tool.Mass = tool.Stress = 0;
            tool.StressKnown = tool.Calculating = tool.Portable = false;
            if (hit.Entity != Entity.Null)
            {
                var e = hit.Entity;
                var h = em.GetComponentData<VoxelVolumeHeader>(e);
                tool.Hardness = table.Value.Materials[hit.Material].Hardness;
                if (em.HasComponent<PhysicsMass>(e))
                {
                    float inverse = em.GetComponentData<PhysicsMass>(e).InverseMass;
                    tool.Mass = inverse > 0 ? math.rcp(inverse) : float.PositiveInfinity;
                    tool.Portable = inverse >= 1f / PhysGrabberSystem.MassLimit;
                }
                else if (em.HasComponent<VoxelColliderOwnership>(e))
                    tool.Mass = em.GetComponentData<VoxelColliderOwnership>(e).Mass;
                tool.Calculating = h.HasFlag(VoxelVolumeFlags.IsAnchored) && !h.HasFlag(VoxelVolumeFlags.IsStaticTerrain)
                    && em.IsComponentEnabled<VoxelStressDirty>(e);
                var stress = em.GetBuffer<VoxelBrickStress>(e, true);
                int slot = VoxelBitMath.MacroIndex(h.ArenaMacroOffset, h.BrickDims, hit.Cell >> 3);
                for (int i = 0; i < stress.Length; i++)
                    if (stress[i].MacroSlot == slot) { tool.Stress = stress[i].Ratio; tool.StressKnown = true; break; }
            }

            if (input.Tool != DemolitionTool.Hammer || input.Grab) tool.SwingAt = 0;
            if (fire)
            {
                tool.Sequence++;
                switch (input.Tool)
                {
                    case DemolitionTool.Hammer:
                        tool.SwingAt = now + 0.18;
                        tool.Cooldown = now + 0.52;
                        break;
                    case DemolitionTool.Scatter:
                        for (int i = 1; i < rayCount; i++)
                            if (m_Hits[i].Entity != Entity.Null)
                                commands.Add(Brush(m_Hits[i], 0.22f, 240f, 1.1f, tool.Sequence * 13u + (uint)i));
                        tool.Cooldown = now + 0.6;
                        break;
                    case DemolitionTool.Charge:
                        if (hit.Entity != Entity.Null && hit.Distance <= 25f && charges.Length < MaxCharges)
                        {
                            var pose = em.GetComponentData<LocalTransform>(hit.Entity);
                            charges.Add(new PlacedCharge
                            {
                                Parent = hit.Entity, LocalOffset = pose.InverseTransformPoint(hit.Center),
                                WorldPosition = hit.Center
                            });
                            tool.Cooldown = now + 0.22;
                        }
                        break;
                }
            }
            if (tool.SwingAt > 0 && now >= tool.SwingAt)
            {
                if (hit.Entity != Entity.Null && hit.Distance <= 2.6f)
                    commands.Add(Brush(hit, 0.45f, 650f, 1.4f, tool.Sequence));
                tool.SwingAt = 0;
            }
            int sequence = 0;
            for (int i = 0; i < charges.Length; i++)
            {
                var charge = charges[i];
                if (em.HasComponent<LocalTransform>(charge.Parent))
                    charge.WorldPosition = em.GetComponentData<LocalTransform>(charge.Parent).TransformPoint(charge.LocalOffset);
                if (input.Detonate && charge.TriggerAt == 0)
                    charge.TriggerAt = math.max(1e-6, now + 0.12 * sequence++);
                if (charge.TriggerAt != 0 && now >= charge.TriggerAt)
                {
                    commands.Add(VoxelDamageCommand.Sphere(Entity.Null, charge.WorldPosition, 2.6f, 4500, 2f, ++tool.Sequence));
                    charges.RemoveAt(i--);
                }
                else charges[i] = charge;
            }
            SystemAPI.SetSingleton(tool);
        }

        static VoxelDamageCommand Brush(VoxelRayHit hit, float radius, float energy, float impulse, uint seed)
        {
            var cmd = VoxelDamageCommand.Sphere(hit.Entity, hit.Center, radius, energy, impulse, seed);
            cmd.Direction = -hit.Normal;
            return cmd;
        }

        [BurstCompile]
        partial struct AimJob : IJobEntity
        {
            public VoxelArena Arena;
            public float3 Eye;
            public int Count;
            [ReadOnly] public NativeArray<float3> Directions;
            public NativeArray<VoxelRayHit> Hits;

            void Execute(Entity entity, in VoxelVolumeHeader h, in VoxelLocalBounds bounds, in LocalTransform t)
            {
                for (int i = 0; i < Count; i++)
                {
                    var hit = Hits[i];
                    if (VoxelRaycast.Trace(Arena, entity, h, t, bounds.GridOriginOffset, Eye, Directions[i], ref hit))
                        Hits[i] = hit;
                }
            }
        }
    }
}

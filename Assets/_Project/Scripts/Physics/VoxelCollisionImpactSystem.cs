using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Systems;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS.Components;

namespace VoxelTear.Physics
{
    [InternalBufferCapacity(0)]
    internal struct VoxelImpactVelocity : IBufferElementData
    {
        public Entity Mover;
        public float3 Linear;
    }

    [InternalBufferCapacity(0)]
    internal struct VoxelImpactRecovery : IBufferElementData
    {
        public Entity Mover;
        public Entity Target;
        public int3 TargetVoxel;
        public float3 Before;
        public float Weight;
    }

    /// <summary>Снимок скорости всех динамических OVV до решения контактов, включая переносимые предметы.</summary>
    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup))]
    [UpdateBefore(typeof(PhysicsSystemGroup))]
    partial struct VoxelImpactVelocitySystem : ISystem
    {
        Entity m_Stream;

        public void OnCreate(ref SystemState state)
        {
            m_Stream = state.EntityManager.CreateSingletonBuffer<VoxelImpactVelocity>("VoxelImpact");
            state.EntityManager.AddBuffer<VoxelImpactRecovery>(m_Stream);
        }

        public void OnUpdate(ref SystemState state)
        {
            var before = state.EntityManager.GetBuffer<VoxelImpactVelocity>(m_Stream);
            before.Clear();
            foreach (var (volume, velocity, mass, entity) in
                     SystemAPI.Query<RefRO<VoxelVolumeHeader>, RefRO<PhysicsVelocity>, RefRO<PhysicsMass>>()
                         .WithAll<PhysicsCollider>().WithEntityAccess())
            {
                if (volume.ValueRO.ActiveVoxelCount <= 0 || !(mass.ValueRO.InverseMass > 0) ||
                    volume.ValueRO.HasFlag(VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.IsStaticTerrain | VoxelVolumeFlags.NoCollider))
                    continue;
                float3 linear = velocity.ValueRO.Linear;
                if (math.all(math.isfinite(linear)))
                    before.Add(new VoxelImpactVelocity { Mover = entity, Linear = linear });
            }
        }
    }

    /// <summary>Контакты Unity Physics → локальный урон по ближайшим вокселям.</summary>
    [UpdateInGroup(typeof(AfterPhysicsSystemGroup))]
    public partial struct VoxelCollisionImpactSystem : ISystem
    {
        internal const float MinimumImpactEnergy = 35f;
        const int MaxContacts = 128;
        const int MaxPendingRecovery = 128;

        EntityQuery m_Stream;
        EntityQuery m_Commands;

        struct Contact
        {
            public Entity A, B;
            public float3 Point, Normal;
            public float Energy, InverseMassA, InverseMassB;
        }

        struct Surface
        {
            public int3 Voxel;
            public float3 Center;
            public float CellSize;
            public float Hardness;
            public bool Breakable;
        }

        public void OnCreate(ref SystemState state)
        {
            m_Stream = new EntityQueryBuilder(Allocator.Temp).WithAll<VoxelImpactVelocity, VoxelImpactRecovery>().Build(ref state);
            m_Commands = new EntityQueryBuilder(Allocator.Temp).WithAllRW<VoxelDamageCommand>().Build(ref state);
            state.RequireForUpdate(m_Stream);
            state.RequireForUpdate(m_Commands);
            state.RequireForUpdate<VoxelArenaSingleton>();
            state.RequireForUpdate<VoxelMaterialTable>();
            state.RequireForUpdate<PhysicsWorldSingleton>();
            state.RequireForUpdate<SimulationSingleton>();
        }

        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var stream = m_Stream.GetSingletonEntity();
            var before = em.GetBuffer<VoxelImpactVelocity>(stream, true);
            if (before.IsEmpty) return;

            using var velocities = new NativeHashMap<Entity, float3>(before.Length, Allocator.TempJob);
            for (int i = 0; i < before.Length; i++)
                velocities.TryAdd(before[i].Mover, before[i].Linear);

            using var contacts = new NativeList<Contact>(MaxContacts, Allocator.TempJob);
            state.Dependency = new GatherImpactsJob
            {
                PhysicsWorld = SystemAPI.GetSingleton<PhysicsWorldSingleton>().PhysicsWorld,
                Velocities = velocities, Contacts = contacts, Volumes = SystemAPI.GetComponentLookup<VoxelVolumeHeader>(true),
            }.Schedule(SystemAPI.GetSingleton<SimulationSingleton>(), state.Dependency);
            state.Dependency.Complete();
            if (contacts.IsEmpty) return;

            em.CompleteAllTrackedJobs(); // таблица вокселей лежит вне safety system
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;
            var palette = SystemAPI.GetSingleton<VoxelMaterialTable>().Table;
            var commands = em.GetBuffer<VoxelDamageCommand>(m_Commands.GetSingletonEntity());
            var recovery = em.GetBuffer<VoxelImpactRecovery>(stream);
            for (int i = 0; i < contacts.Length; i++)
            {
                var c = contacts[i];
                var a = FindSurface(em, arena, palette, c.A, c.Point, c.Normal);
                var b = FindSurface(em, arena, palette, c.B, c.Point, -c.Normal);
                float2 split = SplitEnergy(c.Energy, a.Hardness, b.Hardness);
                if (a.Breakable && split.x > 0f)
                {
                    QueueDamage(commands, c.A, a, split.x);
                    if (velocities.TryGetValue(c.B, out float3 v))
                        QueueRecovery(recovery, c.B, c.A, a, v, c.Normal, c.InverseMassB, split.x);
                }
                if (b.Breakable && split.y > 0f)
                {
                    QueueDamage(commands, c.B, b, split.y);
                    if (velocities.TryGetValue(c.A, out float3 v))
                        QueueRecovery(recovery, c.A, c.B, b, v, -c.Normal, c.InverseMassA, split.y);
                }
            }
        }

        [BurstCompile]
        struct GatherImpactsJob : ICollisionEventsJob
        {
            [ReadOnly] public PhysicsWorld PhysicsWorld;
            [ReadOnly] public NativeHashMap<Entity, float3> Velocities;
            [ReadOnly] public ComponentLookup<VoxelVolumeHeader> Volumes;
            public NativeList<Contact> Contacts;

            public void Execute(CollisionEvent hit)
            {
                bool movingA = Velocities.TryGetValue(hit.EntityA, out float3 a);
                bool movingB = Velocities.TryGetValue(hit.EntityB, out float3 b);
                if ((!movingA && !movingB) || !Volumes.HasComponent(hit.EntityA) || !Volumes.HasComponent(hit.EntityB)) return;
                // Нормаль идёт от B к A. Не превращать вес покоящегося предмета и скольжение в новый удар.
                if (math.dot(b - a, hit.Normal) <= 0.35f) return;
                float inverseA = InverseMass(hit.BodyIndexA);
                float inverseB = InverseMass(hit.BodyIndexB);
                if (!(inverseA + inverseB > 0f)) return;

                var details = hit.CalculateDetails(ref PhysicsWorld);
                float energy = ImpactEnergy(details.EstimatedImpulse, inverseA, inverseB);
                if (energy >= MinimumImpactEnergy && details.EstimatedContactPointPositions.Length > 0)
                {
                    float3 point = details.AverageContactPointPosition;
                    if (math.all(math.isfinite(point)))
                        AddStrongest(new Contact
                        {
                            A = hit.EntityA, B = hit.EntityB, Point = point, Normal = hit.Normal, Energy = energy,
                            InverseMassA = inverseA, InverseMassB = inverseB,
                        });
                }
                details.EstimatedContactPointPositions.Dispose();
            }

            float InverseMass(int index) => (uint)index < (uint)PhysicsWorld.NumDynamicBodies
                ? PhysicsWorld.MotionVelocities[index].InverseMass : 0f;

            void AddStrongest(in Contact contact)
            {
                int weakest = 0;
                for (int i = 0; i < Contacts.Length; i++)
                {
                    var old = Contacts[i];
                    if ((old.A == contact.A && old.B == contact.B) || (old.A == contact.B && old.B == contact.A))
                    {
                        if (contact.Energy > old.Energy) Contacts[i] = contact;
                        return;
                    }
                    if (old.Energy < Contacts[weakest].Energy) weakest = i;
                }
                if (Contacts.Length < MaxContacts) Contacts.AddNoResize(contact);
                else if (contact.Energy > Contacts[weakest].Energy) Contacts[weakest] = contact;
            }
        }

        internal static float ImpactEnergy(float impulse, float inverseA, float inverseB)
        {
            float energy = 0.5f * impulse * impulse * (inverseA + inverseB);
            return impulse > 0f && math.isfinite(energy) ? math.max(0f, energy) : 0f;
        }

        internal static float2 SplitEnergy(float energy, float hardnessA, float hardnessB)
        {
            if (!(energy > 0f)) return float2.zero;
            if (float.IsPositiveInfinity(hardnessA))
                return float.IsPositiveInfinity(hardnessB) ? float2.zero : new float2(0f, energy);
            if (float.IsPositiveInfinity(hardnessB))
                return new float2(energy, 0f);
            float weightA = hardnessB / (hardnessA + hardnessB);
            return new float2(weightA, 1f - weightA) * energy;
        }

        static Surface FindSurface(EntityManager em, in VoxelArena arena, BlobAssetReference<VoxelMaterialTableBlob> palette,
                                   Entity entity, float3 point, float3 inward)
        {
            var miss = new Surface { Hardness = float.PositiveInfinity };
            if (!em.HasComponent<VoxelVolumeHeader>(entity) || !em.HasComponent<VoxelLocalBounds>(entity) ||
                !em.HasComponent<LocalTransform>(entity))
                return miss;
            var h = em.GetComponentData<VoxelVolumeHeader>(entity);
            var t = em.GetComponentData<LocalTransform>(entity);
            var bounds = em.GetComponentData<VoxelLocalBounds>(entity);
            float cellSize = h.VoxelSize * t.Scale;
            if (!(cellSize > 0f) || !math.isfinite(cellSize)) return miss;
            float3 grid = (t.InverseTransformPoint(point + inward * (0.15f * cellSize)) - bounds.GridOriginOffset) / h.VoxelSize;
            if (!math.all(math.isfinite(grid)) || math.any(grid < -2f) || math.any(grid > (float3)h.VoxelDims + 2f))
                return miss;
            int3 guess = (int3)math.floor(grid);
            float best = float.MaxValue;
            var candidate = miss;
            for (int z = -1; z <= 1; z++)
            for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            {
                int3 p = guess + new int3(x, y, z);
                if (!VoxelBitMath.InBounds(p, h.VoxelDims)) continue;
                byte id = arena.GetMaterial(h.ArenaMacroOffset, h.BrickDims, p);
                if (id == VoxelMaterialIds.Air) continue;
                float3 localCenter = (float3)p + 0.5f;
                float d = math.distancesq(localCenter, grid);
                if (d >= best) continue;

                var mat = palette.Value.Materials[id];
                bool valid = !mat.IsUnbreakable && mat.Hardness > 0f && math.isfinite(mat.Hardness);
                candidate = new Surface
                {
                    Voxel = p, Center = t.TransformPoint(bounds.GridOriginOffset + localCenter * h.VoxelSize), CellSize = cellSize,
                    Hardness = valid ? mat.Hardness : float.PositiveInfinity, Breakable = valid,
                };
                best = d;
            }
            return candidate;
        }

        static void QueueDamage(DynamicBuffer<VoxelDamageCommand> commands, Entity target, in Surface surface, float energy)
        {
            float radius = surface.CellSize * math.clamp(1.3f + 0.25f * math.sqrt(energy / surface.Hardness), 1.3f, 3.5f);
            uint seed = math.hash(new uint4((uint3)surface.Voxel, (uint)target.Index));
            commands.Add(VoxelDamageCommand.Sphere(target, surface.Center, radius, energy, 0.7f, seed));
        }

        static void QueueRecovery(DynamicBuffer<VoxelImpactRecovery> recovery, Entity mover, Entity target,
                                  in Surface surface, float3 before, float3 intoTarget, float inverseMass, float energyToTarget)
        {
            if (!(inverseMass > 0f) || energyToTarget < surface.Hardness ||
                math.dot(before, intoTarget) <= 0.15f)
                return;

            float kineticEnergy = 0.5f * math.lengthsq(before) / inverseMass;
            if (!(kineticEnergy > surface.Hardness)) return;
            float weight = math.clamp(1f - surface.Hardness / kineticEnergy, 0f, 0.85f);
            for (int i = 0; i < recovery.Length; i++)
                if (recovery[i].Mover == mover && recovery[i].Target == target && math.all(recovery[i].TargetVoxel == surface.Voxel))
                    return;

            if (recovery.Length < MaxPendingRecovery)
                recovery.Add(new VoxelImpactRecovery { Mover = mover, Target = target, TargetVoxel = surface.Voxel, Before = before, Weight = weight });
        }
    }

    /// <summary>Частично убирает отскок, но только если карвинг действительно удалил опорную ячейку.</summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(VoxelDamageSystem))]
    [UpdateBefore(typeof(MacroStressSystem))]
    partial struct VoxelImpactFollowThroughSystem : ISystem
    {
        EntityQuery m_Stream;

        public void OnCreate(ref SystemState state)
        {
            m_Stream = new EntityQueryBuilder(Allocator.Temp).WithAllRW<VoxelImpactRecovery>().Build(ref state);
            state.RequireForUpdate(m_Stream);
            state.RequireForUpdate<VoxelArenaSingleton>();
        }

        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var stream = m_Stream.GetSingletonEntity();
            if (em.GetBuffer<VoxelImpactRecovery>(stream, true).IsEmpty) return;

            em.CompleteAllTrackedJobs();
            var recovery = em.GetBuffer<VoxelImpactRecovery>(stream);
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;
            using var restored = new NativeHashSet<Entity>(recovery.Length, Allocator.Temp);
            for (int i = 0; i < recovery.Length; i++)
            {
                var candidate = recovery[i];
                if (!em.HasComponent<PhysicsVelocity>(candidate.Mover) ||
                    !em.HasComponent<VoxelVolumeHeader>(candidate.Target)) continue;
                var h = em.GetComponentData<VoxelVolumeHeader>(candidate.Target);
                if (arena.IsSolid(h.ArenaMacroOffset, h.BrickDims, candidate.TargetVoxel)) continue;
                if (!restored.Add(candidate.Mover)) continue;

                var velocity = em.GetComponentData<PhysicsVelocity>(candidate.Mover);
                velocity.Linear = Restore(velocity.Linear, candidate.Before, candidate.Weight);
                em.SetComponentData(candidate.Mover, velocity);
            }
            recovery.Clear();
        }

        internal static float3 Restore(float3 after, float3 before, float factor) =>
            math.dot(after, before) < math.lengthsq(before)
                ? math.lerp(after, before, math.clamp(factor, 0f, 0.85f)) : after;
    }
}

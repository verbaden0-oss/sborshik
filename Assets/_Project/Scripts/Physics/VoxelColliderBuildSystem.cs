using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Extensions;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;

namespace VoxelTear.Physics
{
    /// <summary>
    /// Владение blob'ом коллайдера OVV. Cleanup-компонент: переживает DestroyEntity, чтобы
    /// VoxelColliderBuildSystem отложенно освободила blob уничтоженной сущности.
    /// </summary>
    public struct VoxelColliderOwnership : ICleanupComponentData
    {
        public BlobAssetReference<Collider> Collider;
        public int BoxCount;
        public float Mass;
        public bool UsedPhysicsLod;
    }

    /// <summary>
    /// По флагу VoxelColliderDirty собирает коллайдер OVV из вокселей (Docs/04):
    /// Box-Greedy (+ Physics LOD 2x2x2 для крупных объёмов) -> BoxCollider/CompoundCollider,
    /// для динамических тел — PhysicsMass с точным центром масс и тензором инерции.
    ///
    /// Старые blob'ы освобождаются не сразу, а через DisposeDelayFrames кадров (на них могут
    /// ссылаться данные физического мира прошлого шага). При уничтожении World освобождается всё.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(VoxelBoundsSyncSystem))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    public partial struct VoxelColliderBuildSystem : ISystem
    {
        public const int PhysicsLodVoxelThreshold = 1024;
        public const int DisposeDelayFrames = 2;
        public const float DefaultFriction = 0.6f;
        public const float DefaultRestitution = 0.05f;

        struct PendingDispose
        {
            public BlobAssetReference<Collider> Collider;
            public int DisposeAtFrame;
        }

        EntityQuery m_DirtyQuery;
        EntityQuery m_OrphanQuery;
        EntityQuery m_OwnedQuery;
        NativeList<PendingDispose> m_Pending;
        int m_Frame;

        public void OnCreate(ref SystemState state)
        {
            m_DirtyQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<VoxelVolumeHeader, VoxelLocalBounds, VoxelColliderDirty, LocalTransform>()
                .Build(ref state);
            m_OrphanQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<VoxelColliderOwnership>()
                .WithNone<VoxelVolumeHeader, PhysicsCollider>()
                .Build(ref state);
            m_OwnedQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<VoxelColliderOwnership>()
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IncludePrefab)
                .Build(ref state);

            m_Pending = new NativeList<PendingDispose>(64, Allocator.Persistent);
            state.RequireForUpdate<VoxelArenaSingleton>();
            state.RequireForUpdate<VoxelMaterialTable>();
        }

        public void OnDestroy(ref SystemState state)
        {
            for (int i = 0; i < m_Pending.Length; i++)
                if (m_Pending[i].Collider.IsCreated)
                    m_Pending[i].Collider.Dispose();
            m_Pending.Dispose();

            // World уничтожается: освобождаем коллайдеры всех ещё живых OVV
            if (!m_OwnedQuery.IsEmptyIgnoreFilter)
            {
                using var owned = m_OwnedQuery.ToComponentDataArray<VoxelColliderOwnership>(Allocator.Temp);
                for (int i = 0; i < owned.Length; i++)
                    if (owned[i].Collider.IsCreated)
                        owned[i].Collider.Dispose();
            }
        }

        public void OnUpdate(ref SystemState state)
        {
            m_Frame++;
            FlushPendingDisposals();

            var em = state.EntityManager;

            // Коллайдеры уничтоженных OVV
            if (!m_OrphanQuery.IsEmpty)
            {
                using var orphans = m_OrphanQuery.ToEntityArray(Allocator.Temp);
                using var owned = m_OrphanQuery.ToComponentDataArray<VoxelColliderOwnership>(Allocator.Temp);
                for (int i = 0; i < owned.Length; i++)
                    Defer(owned[i].Collider);
                em.RemoveComponent<VoxelColliderOwnership>(orphans);
            }

            if (m_DirtyQuery.IsEmpty)
                return;

            em.CompleteAllTrackedJobs(); // арена не под safety system (R5)
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;
            var palette = SystemAPI.GetSingleton<VoxelMaterialTable>().Table;

            using var entities = m_DirtyQuery.ToEntityArray(Allocator.TempJob);
            using var headers = m_DirtyQuery.ToComponentDataArray<VoxelVolumeHeader>(Allocator.TempJob);
            using var bounds = m_DirtyQuery.ToComponentDataArray<VoxelLocalBounds>(Allocator.TempJob);
            var colliders = new NativeArray<BlobAssetReference<Collider>>(entities.Length, Allocator.TempJob);
            var masses = new NativeArray<VoxelMassResult>(entities.Length, Allocator.TempJob);
            var boxCounts = new NativeArray<int>(entities.Length, Allocator.TempJob);
            var usedLod = new NativeArray<bool>(entities.Length, Allocator.TempJob);

            new BuildCollidersJob
            {
                Arena = arena,
                Palette = palette,
                Headers = headers,
                Bounds = bounds,
                LodThreshold = PhysicsLodVoxelThreshold,
                Colliders = colliders,
                Masses = masses,
                BoxCounts = boxCounts,
                UsedLod = usedLod,
            }.Schedule(entities.Length, 1).Complete();

            for (int i = 0; i < entities.Length; i++)
                ApplyToEntity(em, entities[i], headers[i], colliders[i], masses[i], boxCounts[i], usedLod[i]);

            colliders.Dispose();
            masses.Dispose();
            boxCounts.Dispose();
            usedLod.Dispose();
        }

        void ApplyToEntity(EntityManager em, Entity e, in VoxelVolumeHeader header,
                           BlobAssetReference<Collider> collider, in VoxelMassResult mass, int boxCount, bool usedLod)
        {
            em.SetComponentEnabled<VoxelColliderDirty>(e, false);
            if (header.HasFlag(VoxelVolumeFlags.NoCollider))
                return;

            if (em.HasComponent<VoxelColliderOwnership>(e))
                Defer(em.GetComponentData<VoxelColliderOwnership>(e).Collider);

            if (!collider.IsCreated)
            {
                // Пустой объём: физическое тело убираем полностью
                em.RemoveComponent<PhysicsCollider>(e);
                em.RemoveComponent<PhysicsVelocity>(e);
                em.RemoveComponent<PhysicsMass>(e);
                if (em.HasComponent<VoxelColliderOwnership>(e))
                    em.SetComponentData(e, new VoxelColliderOwnership());
                return;
            }

            var ownership = new VoxelColliderOwnership { Collider = collider, BoxCount = boxCount, Mass = mass.Mass, UsedPhysicsLod = usedLod };
            if (em.HasComponent<VoxelColliderOwnership>(e)) em.SetComponentData(e, ownership);
            else em.AddComponentData(e, ownership);

            var physicsCollider = new PhysicsCollider { Value = collider };
            if (em.HasComponent<PhysicsCollider>(e)) em.SetComponentData(e, physicsCollider);
            else em.AddComponentData(e, physicsCollider);

            if (!em.HasComponent<PhysicsWorldIndex>(e))
                em.AddSharedComponent(e, new PhysicsWorldIndex(0));

            bool isStatic = header.HasFlag(VoxelVolumeFlags.IsAnchored) || header.HasFlag(VoxelVolumeFlags.IsStaticTerrain)
                            || mass.HasInfiniteMass || mass.Mass <= 0f;
            if (isStatic)
            {
                // Статическое тело Unity Physics = PhysicsCollider без PhysicsVelocity
                em.RemoveComponent<PhysicsVelocity>(e);
                em.RemoveComponent<PhysicsMass>(e);
                return;
            }

            var physicsMass = CreatePhysicsMass(mass, collider);
            var t = em.GetComponentData<LocalTransform>(e);
            var velocity = em.HasComponent<PhysicsVelocity>(e) ? em.GetComponentData<PhysicsVelocity>(e) : default;
            if (em.HasComponent<PhysicsMass>(e))
            {
                // После карвинга могут измениться как центр масс, так и главные оси инерции.
                var old = em.GetComponentData<PhysicsMass>(e);
                float3 omega = velocity.GetAngularVelocityWorldSpace(old, t.Rotation);
                velocity.Linear += math.cross(omega, math.rotate(t.Rotation, physicsMass.CenterOfMass - old.CenterOfMass) * t.Scale);
                velocity.SetAngularVelocityWorldSpace(physicsMass, t.Rotation, omega);
                em.SetComponentData(e, physicsMass);
            }
            else em.AddComponentData(e, physicsMass);

            if (em.HasComponent<DebrisBody>(e))
            {
                var body = em.GetComponentData<DebrisBody>(e);
                if (body.InitializeVelocity)
                {
                    velocity.SetAngularVelocityWorldSpace(physicsMass, t.Rotation, body.InitialAngularWorld);
                    body.InitializeVelocity = false;
                    em.SetComponentData(e, body);
                }
            }
            if (em.HasComponent<PhysicsVelocity>(e)) em.SetComponentData(e, velocity);
            else em.AddComponentData(e, velocity);
            if (!em.HasComponent<PhysicsDamping>(e))
                em.AddComponentData(e, new PhysicsDamping { Linear = 0.01f, Angular = 0.05f });
        }

        /// <summary>
        /// PhysicsMass по точным массовым характеристикам. InertiaTensor в Unity.Physics задаётся НА ЕДИНИЦУ
        /// МАССЫ (CreateDynamic умножает на массу) — поэтому делим главные моменты на M (Docs/04, исправление).
        /// Центр масс задаётся смещением MassDistribution, пивот сущности не переносится.
        /// </summary>
        public static PhysicsMass CreatePhysicsMass(in VoxelMassResult mass, BlobAssetReference<Collider> collider)
        {
            float3 unitInertia = math.max(mass.PrincipalMoments / mass.Mass, 1e-6f);
            var props = new MassProperties
            {
                MassDistribution = new MassDistribution
                {
                    Transform = new RigidTransform(mass.PrincipalAxes, mass.CenterOfMass),
                    InertiaTensor = unitInertia,
                },
                Volume = collider.Value.MassProperties.Volume,
                AngularExpansionFactor = collider.Value.MassProperties.AngularExpansionFactor,
            };
            return PhysicsMass.CreateDynamic(props, mass.Mass);
        }

        void Defer(BlobAssetReference<Collider> collider)
        {
            if (collider.IsCreated)
                m_Pending.Add(new PendingDispose { Collider = collider, DisposeAtFrame = m_Frame + DisposeDelayFrames });
        }

        void FlushPendingDisposals()
        {
            for (int i = m_Pending.Length - 1; i >= 0; i--)
            {
                if (m_Pending[i].DisposeAtFrame > m_Frame)
                    continue;
                m_Pending[i].Collider.Dispose();
                m_Pending.RemoveAtSwapBack(i);
            }
        }

        // ------------------------------------------------------------------ Burst-джоб сборки

        [BurstCompile]
        struct BuildCollidersJob : IJobParallelFor
        {
            public VoxelArena Arena;
            public BlobAssetReference<VoxelMaterialTableBlob> Palette;
            [ReadOnly] public NativeArray<VoxelVolumeHeader> Headers;
            [ReadOnly] public NativeArray<VoxelLocalBounds> Bounds;
            public int LodThreshold;

            public NativeArray<BlobAssetReference<Collider>> Colliders;
            public NativeArray<VoxelMassResult> Masses;
            public NativeArray<int> BoxCounts;
            public NativeArray<bool> UsedLod;

            public void Execute(int i)
            {
                var header = Headers[i];
                if (header.HasFlag(VoxelVolumeFlags.NoCollider))
                {
                    Colliders[i] = default;
                    Masses[i] = default;
                    BoxCounts[i] = 0;
                    UsedLod[i] = false;
                    return;
                }

                float3 gridOrigin = Bounds[i].GridOriginOffset;

                Masses[i] = VoxelMassPropertiesCalculator.Compute(Arena, header.ArenaMacroOffset, header.BrickDims,
                    header.VoxelSize, gridOrigin, ref Palette.Value.Materials);

                bool impacts = !header.HasFlag(VoxelVolumeFlags.IsAnchored) && !header.HasFlag(VoxelVolumeFlags.IsStaticTerrain);
                if (header.HasFlag(VoxelVolumeFlags.IsDebrisTierB) && header.ActiveVoxelCount > 0 &&
                    Arena.TryComputeTightVoxelBounds(header.ArenaMacroOffset, header.BrickDims, out int3 min, out int3 max))
                {
                    var simple = new NativeList<VoxelBox>(1, Allocator.Temp);
                    simple.Add(new VoxelBox { Min = min, Size = max - min + 1 });
                    BoxCounts[i] = 1;
                    UsedLod[i] = false;
                    Colliders[i] = CreateCollider(simple, header.VoxelSize, gridOrigin, impacts);
                    return;
                }

                int3 dims = header.VoxelDims;
                var dense = new NativeArray<byte>(dims.x * dims.y * dims.z, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                VoxelBoxGreedy.BuildDense(Arena, header.ArenaMacroOffset, header.BrickDims, dims, dense);

                float cellSize = header.VoxelSize;
                bool lod = header.ActiveVoxelCount > LodThreshold && !header.HasFlag(VoxelVolumeFlags.PreciseCollider);
                var grid = dense;
                int3 gridDims = dims;
                if (lod)
                {
                    gridDims = VoxelBoxGreedy.CoarsenedDims(dims);
                    grid = new NativeArray<byte>(gridDims.x * gridDims.y * gridDims.z, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                    VoxelBoxGreedy.Coarsen(dense, dims, grid);
                    cellSize *= 2f;
                }

                var boxes = new NativeList<VoxelBox>(64, Allocator.Temp);
                VoxelBoxGreedy.Merge(grid, gridDims, boxes);

                BoxCounts[i] = boxes.Length;
                UsedLod[i] = lod;
                Colliders[i] = CreateCollider(boxes, cellSize, gridOrigin, impacts);
            }

            static BlobAssetReference<Collider> CreateCollider(NativeList<VoxelBox> boxes, float cellSize, float3 gridOrigin, bool impacts)
            {
                if (boxes.Length == 0)
                    return default;

                var filter = CollisionFilter.Default;
                var material = Material.Default;
                material.Friction = DefaultFriction;
                material.Restitution = DefaultRestitution;
                if (impacts) material.CollisionResponse = CollisionResponsePolicy.CollideRaiseCollisionEvents;
                float bevel = math.min(0.01f, cellSize * 0.1f);

                if (boxes.Length == 1)
                    return BoxCollider.Create(ToGeometry(boxes[0], cellSize, gridOrigin, bevel), filter, material);

                var children = new NativeArray<CompoundCollider.ColliderBlobInstance>(boxes.Length, Allocator.Temp);
                for (int b = 0; b < boxes.Length; b++)
                {
                    children[b] = new CompoundCollider.ColliderBlobInstance
                    {
                        Collider = BoxCollider.Create(ToGeometry(boxes[b], cellSize, gridOrigin, bevel), filter, material),
                        CompoundFromChild = RigidTransform.identity,
                    };
                }

                var compound = CompoundCollider.Create(children);

                // CompoundCollider копирует данные детей — их blob'ы больше не нужны
                for (int b = 0; b < children.Length; b++)
                    children[b].Collider.Dispose();
                return compound;
            }

            static BoxGeometry ToGeometry(VoxelBox box, float cellSize, float3 gridOrigin, float bevel)
            {
                float3 size = (float3)box.Size * cellSize;
                return new BoxGeometry
                {
                    Center = gridOrigin + ((float3)box.Min * cellSize) + size * 0.5f,
                    Orientation = quaternion.identity,
                    Size = size,
                    BevelRadius = bevel,
                };
            }
        }
    }
}

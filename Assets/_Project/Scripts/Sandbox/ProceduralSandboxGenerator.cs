using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Gameplay;
using VoxelTear.Rendering;
using static VoxelTear.Core.VoxelMaterialIds;

namespace VoxelTear.Sandbox
{
    /// <summary>
    /// Только Workshop создаёт полигон. Сцена с SubScene остаётся отдельным тестовым миром.
    /// </summary>
    public sealed class ProceduralSandboxGenerator : MonoBehaviour
    {
        public int Spawned { get; private set; }
        public float SpawnMilliseconds { get; private set; }
        public Entity House { get; private set; }
        public Entity Tower { get; private set; }
        public Entity Arch { get; private set; }
        public FpsPlayerController Controller { get; private set; }
        static int s_NextId;
        int m_Id;
        World m_World;
        readonly System.Collections.Generic.List<Entity> m_NewVolumes = new System.Collections.Generic.List<Entity>(14);

        public enum Station : byte { All, Samples, House, Tower, Bridge }
        public Entity Sample { get; private set; }
        public Entity Floor { get; private set; }
        public static float3 StartPosition => WorkshopContent.Free.Starts[0].Position;

        public static ProceduralSandboxGenerator StartRange(Camera camera, InputActionAsset controls)
        {
            if (camera == null) throw new System.ArgumentNullException(nameof(camera));
            if (camera.TryGetComponent<ProceduralSandboxGenerator>(out var current)) return current;
            var range = camera.gameObject.AddComponent<ProceduralSandboxGenerator>();
            range.m_World = World.DefaultGameObjectInjectionWorld;
            range.m_Id = ++s_NextId;
            range.Build(Station.All);
            range.Controller = camera.gameObject.AddComponent<FpsPlayerController>();
            range.Controller.Initialize(StartPosition, controls);
            camera.gameObject.AddComponent<StressScannerHud>();
            return range;
        }

        public bool Ready
        {
            get
            {
                if (m_World == null || !m_World.IsCreated) return false;
                var em = m_World.EntityManager;
                foreach (var volume in m_NewVolumes)
                    if (!Built(em, volume)) return false;
                return m_NewVolumes.Count != 0;
            }
        }

        static bool Built(EntityManager em, Entity e) => em.HasComponent<VoxelVolumeHeader>(e)
            && !em.IsComponentEnabled<VoxelColliderDirty>(e)
            && (!SystemInfo.supportsComputeShaders || !em.IsComponentEnabled<VoxelGpuDirty>(e));

        public void Rebuild(Station station)
        {
            Controller.Recenter(StartPosition, station == Station.All);
            Clear(station);
            Build(station);
        }

        public bool RestoreSample(Entity focus)
        {
            var em = m_World.EntityManager;
            if (!em.HasComponent<SandboxOwner>(focus)) return false;
            var owner = em.GetComponentData<SandboxOwner>(focus);
            if (owner.Id != m_Id || owner.SampleId == 0 || owner.SampleId > 5) return false;
            int variant = owner.SampleId - 1;
            Controller.Recenter(WorkshopContent.SampleStart(variant));
            Clear(Station.Samples, owner.SampleId);
            m_NewVolumes.Clear();
            Spawned = 0;
            SpawnPanel(variant);
            return true;
        }

        void SpawnPanel(int variant)
        {
            foreach (var spec in WorkshopContent.Free.Volumes)
                if (spec.Recipe == WorkshopRecipe.Panel && spec.Variant == variant) { Spawn(spec); return; }
        }

        void Build(Station target)
        {
            var start = Time.realtimeSinceStartupAsDouble;
            m_NewVolumes.Clear();
            Spawned = 0;
            foreach (var spec in WorkshopContent.Free.Volumes)
                if (target == Station.All || spec.Station == target) Spawn(spec);
            SpawnMilliseconds = (float)(1000 * (Time.realtimeSinceStartupAsDouble - start));
        }

        void Spawn(WorkshopVolumeSpec spec)
        {
            var em = m_World.EntityManager;
            var entity = WorkshopVolumeBuilder.Spawn(em, spec);
            em.AddComponentData(entity, new SandboxOwner
            {
                Id = m_Id, Station = (byte)spec.Station,
                SampleId = spec.Recipe == WorkshopRecipe.Panel ? (byte)(spec.Variant + 1) : (byte)0
            });
            switch (spec.Recipe)
            {
                case WorkshopRecipe.RangeGround: Floor = entity; break;
                case WorkshopRecipe.Cottage: House = entity; break;
                case WorkshopRecipe.Tower: Tower = entity; break;
                case WorkshopRecipe.Bridge: Arch = entity; break;
                case WorkshopRecipe.Panel when spec.Variant == 2: Sample = entity; break;
            }
            VoxelRenderResources.AddRenderComponents(em, entity);
            m_NewVolumes.Add(entity);
            Spawned++;
        }

        internal static void Populate(EntityManager em, Entity e, WorkshopRecipe recipe, int variant)
        {
            var h = em.GetComponentData<VoxelVolumeHeader>(e);
            using var count = new NativeReference<int>(Allocator.TempJob);
            new Generate { Arena = VoxelVolumeFactory.GetArena(em), Header = h, Type = recipe, Variant = variant, Count = count }.Run();
            h.ActiveVoxelCount = count.Value;
            if (h.ActiveVoxelCount > 0) h.AdvanceShapeRevision();
            em.SetComponentData(e, h);
        }

        void OnDestroy() => Clear(Station.All);

        void Clear(Station station, byte sampleId = 0)
        {
            if (m_World == null || !m_World.IsCreated) return;
            var em = m_World.EntityManager;
            if (station != Station.All && Controller != null && em.HasBuffer<PlacedCharge>(Controller.Player))
            {
                var charges = em.GetBuffer<PlacedCharge>(Controller.Player);
                for (int i = charges.Length - 1; i >= 0; i--)
                {
                    var parent = charges[i].Parent;
                    if (!em.HasComponent<SandboxOwner>(parent)) continue;
                    var source = em.GetComponentData<SandboxOwner>(parent);
                    if (source.Id == m_Id && source.Station == (byte)station &&
                        (sampleId == 0 || source.SampleId == sampleId)) charges.RemoveAt(i);
                }
            }
            using var q = em.CreateEntityQuery(ComponentType.ReadOnly<SandboxOwner>());
            using var entities = q.ToEntityArray(Allocator.Temp);
            foreach (var e in entities)
            {
                var owner = em.GetComponentData<SandboxOwner>(e);
                if (owner.Id == m_Id && (station == Station.All || owner.Station == (byte)station)
                    && (sampleId == 0 || owner.SampleId == sampleId))
                    em.DestroyEntity(e);
            }
            if (station == Station.All) m_World.GetExistingSystemManaged<MicroDebrisGpuSystem>()?.ClearEffects();
        }

        [BurstCompile]
        struct Generate : IJob
        {
            public VoxelArena Arena;
            public VoxelVolumeHeader Header;
            public NativeReference<int> Count;
            public WorkshopRecipe Type;
            public int Variant;
            int m_Count;

            public void Execute()
            {
                switch (Type)
                {
                    case WorkshopRecipe.RangeGround:
                        Box(0, 0, 0, 400, 1, 400, BedrockAnchor);
                        for (int z = 0; z < 400; z += 20)
                        for (int x = 0; x < 400; x += 20)
                            Box(x, 1, z, x + 20, 2, z + 20, x == 180 || z == 180 ? Brick : Concrete);
                        break;
                    case WorkshopRecipe.Cottage: Cottage(); break;
                    case WorkshopRecipe.Tower:
                        for (int z = 0; z <= 44; z += 44)
                        for (int x = 0; x <= 44; x += 44)
                            Box(x, 0, z, x + 6, 114, z + 6, Concrete);
                        Box(0, 114, 0, 50, 120, 50, Concrete);
                        break;
                    case WorkshopRecipe.Shed:
                        for (int x = 0; x < 50; x += 47)
                            Box(x, 0, 0, x + 3, 32, 50, HardWood);
                        Box(0, 0, 47, 50, 32, 50, SoftWood);
                        Box(0, 0, 0, 50, 32, 3, SoftWood);
                        Box(13, 0, 0, 37, 24, 3, Air);
                        Box(0, 32, 0, 50, 35, 50, SoftWood);
                        break;
                    case WorkshopRecipe.Bridge:
                        for (int x = 0; x < 140; x++)
                        {
                            float u = (x + 0.5f - 70f) / 54f;
                            int arch = (int)math.round(39f * math.sqrt(math.max(0, 1f - u * u)));
                            Box(x, arch, 0, x + 1, 45, 40, Brick);
                        }
                        Box(0, 45, 0, 140, 50, 3, Brick);
                        Box(0, 45, 37, 140, 50, 40, Brick);
                        Box(68, 39, 0, 72, 45, 40, Concrete);
                        break;
                    case WorkshopRecipe.Panel:
                        byte material = Variant == 0 ? Glass : Variant == 1 ? SoftWood : Variant == 2 ? Brick : Concrete;
                        Box(0, 0, 0, 30, 30, 4, material);
                        if (Variant == 4)
                        {
                            // Внешний металлический лист и армированная подложка.
                            Box(0, 0, 0, 30, 30, 1, SteelRebar);
                            for (int i = 3; i < 30; i += 6)
                            {
                                Box(i, 0, 1, i + 1, 30, 2, SteelRebar);
                                Box(0, i, 1, 30, i + 1, 2, SteelRebar);
                            }
                        }
                        break;
                    case WorkshopRecipe.Crate:
                        Box(0, 0, 0, 6, 6, 6, SoftWood);
                        Box(1, 1, 1, 5, 5, 5, Air);
                        for (int i = 0; i <= 5; i += 5)
                            Box(i, 0, 0, i + 1, 6, 6, HardWood);
                        break;
                }
                Count.Value = m_Count;
            }

            void Cottage()
            {
                Box(0, 0, 0, 120, 1, 100, BedrockAnchor);
                Box(0, 1, 0, 120, 3, 100, Concrete);
                for (int x = 0; x < 120; x += 117)
                    Box(x, 3, 0, x + 3, 57, 100, Brick);
                for (int z = 0; z < 100; z += 97)
                {
                    Box(0, 3, z, 120, 57, z + 3, Brick);
                    for (int y = 9; y <= 36; y += 27)
                    for (int x = 9; x <= 81; x += 72)
                    {
                        Box(x, y, z, x + 30, y + 15, z + 3, Air);
                        Box(x, y, z + 1, x + 30, y + 15, z + 2, Glass);
                        Box(x + 14, y, z + 1, x + 16, y + 15, z + 2, HardWood);
                    }
                }
                Box(45, 3, 0, 56, 25, 3, Air);
                Box(3, 29, 3, 117, 31, 97, SoftWood);
                Box(91, 29, 24, 109, 31, 57, Air);
                for (int i = 0; i < 14; i++)
                    Box(92, 3, 25 + 2 * i, 108, 5 + i * 2, 27 + 2 * i, HardWood);
                Box(61, 3, 15, 63, 29, 65, SoftWood);
                Box(61, 3, 32, 63, 24, 44, Air);
                for (int x = 0; x <= 115; x += 57)
                for (int z = 0; z <= 95; z += 95)
                {
                    Box(x, 3, z, x + 5, 57, z + 5, Concrete);
                    Box(x + 2, 3, z, x + 3, 57, z + 5, SteelRebar);
                    Box(x, 3, z + 2, x + 5, 57, z + 3, SteelRebar);
                }
                for (int z = 0; z < 100; z++)
                {
                    int y = 56 + math.min(z, 99 - z) / 4;
                    Box(0, y, z, 120, y + 2, z + 1, SoftWood);
                    for (int x = 0; x < 120; x += 15)
                        Box(x, y - 1, z, x + 2, y + 2, z + 1, HardWood);
                    Box(0, 56, z, 3, y + 1, z + 1, Brick);
                    Box(117, 56, z, 120, y + 1, z + 1, Brick);
                }
            }

            void Box(int ax, int ay, int az, int bx, int by, int bz, byte id)
            {
                // The authored grid is the allocation boundary, including for malformed editor fixtures.
                for (int z = math.max(az, 0); z < math.min(bz, Header.VoxelDims.z); z++)
                for (int x = math.max(ax, 0); x < math.min(bx, Header.VoxelDims.x); x++)
                for (int y = math.max(ay, 0); y < math.min(by, Header.VoxelDims.y); y++)
                    m_Count += Arena.SetVoxel(Header.ArenaMacroOffset, Header.BrickDims, new int3(x, y, z), id);
            }
        }
    }
}

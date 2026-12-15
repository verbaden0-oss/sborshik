using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Rendering;
using Random = Unity.Mathematics.Random;

namespace VoxelTear.Sandbox
{
    /// <summary>
    /// Стенд проверки M2 (Docs/00, этап M2): N вращающихся OVV со сквозными отверстиями над воксельным полом.
    /// Что смотреть: свет через отверстия на полу, отсутствие артефактов при заходе камеры внутрь OBB,
    /// число draw call'ов в Frame Debugger (ожидается 1–2 на проход), время кадра в HUD.
    /// </summary>
    public class VoxelRenderBenchmark : MonoBehaviour
    {
        [Header("Объекты")]
        [Min(1)] public int VolumeCount = 100;
        public Vector3Int VolumeVoxelDims = new Vector3Int(24, 24, 24);
        [Min(1f)] public float Spacing = 4f;
        public float HeightAboveFloor = 2.5f;
        public float SpinDegreesPerSecond = 20f;
        public uint Seed = 1;

        [Header("Пол")]
        public bool SpawnFloor = true;
        [Min(1f)] public float FloorPadding = 6f;

        [Header("HUD")]
        public bool ShowHud = true;

        readonly List<Entity> m_Spawned = new List<Entity>();
        float m_SmoothedFrameMs;
        float m_SpawnMs;

        public int SpawnedCount => m_Spawned.Count;

        void Start()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated)
            {
                Debug.LogError("[VoxelTear] Default World not found: benchmark disabled.");
                enabled = false;
                return;
            }

            float t0 = Time.realtimeSinceStartup;
            Spawn(world.EntityManager);
            m_SpawnMs = (Time.realtimeSinceStartup - t0) * 1000f;
            Debug.Log($"[VoxelTear] Render benchmark: spawned {m_Spawned.Count} OVV in {m_SpawnMs:F0} ms");
        }

        void OnDestroy()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated)
                return;
            var em = world.EntityManager;
            foreach (var e in m_Spawned)
                if (em.Exists(e))
                    em.DestroyEntity(e); // брики вернёт VoxelVolumeCleanupSystem
            m_Spawned.Clear();
        }

        void Spawn(EntityManager em)
        {
            var rng = new Random(Seed == 0 ? 1u : Seed);
            int perRow = (int)math.ceil(math.sqrt(VolumeCount));
            float extent = (perRow - 1) * Spacing;
            float3 gridStart = new float3(-extent * 0.5f, HeightAboveFloor, -extent * 0.5f);
            int3 dims = new int3(VolumeVoxelDims.x, VolumeVoxelDims.y, VolumeVoxelDims.z);
            float voxel = VoxelVolumeFactory.DefaultVoxelSize;

            if (SpawnFloor)
            {
                float side = extent + 2f * FloorPadding + Spacing;
                int sideVoxels = (int)math.ceil(side / voxel);
                var floorDims = new int3(sideVoxels, 2, sideVoxels);
                var floor = VoxelVolumeFactory.CreateCenteredVolume(em, floorDims, voxel,
                    VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.IsStaticTerrain,
                    new float3(0f, -floorDims.y * voxel * 0.5f, 0f), quaternion.identity);
                var fw = VoxelVolumeFactory.BeginWrite(em, floor);
                for (int z = 0; z < floorDims.z; z++)
                for (int x = 0; x < floorDims.x; x++)
                {
                    // Шахматка 1x1 м из двух материалов — хорошо видно тени и AO
                    byte mat = ((x / 10 + z / 10) & 1) == 0 ? VoxelMaterialIds.Concrete : VoxelMaterialIds.Brick;
                    fw.Set(new int3(x, 0, z), VoxelMaterialIds.BedrockAnchor);
                    fw.Set(new int3(x, 1, z), mat);
                }
                fw.End();
                VoxelRenderResources.AddRenderComponents(em, floor);
                m_Spawned.Add(floor);
            }

            for (int i = 0; i < VolumeCount; i++)
            {
                int row = i / perRow, col = i % perRow;
                float3 pos = gridStart + new float3(col * Spacing, rng.NextFloat(0f, 1.5f), row * Spacing);
                quaternion rot = quaternion.Euler(rng.NextFloat3(new float3(math.PI * 2f)));

                // Только рендер: стенд M2 проверяет трассировку, физика (M3) этим объектам не нужна
                var e = VoxelVolumeFactory.CreateCenteredVolume(em, dims, voxel, VoxelVolumeFlags.NoCollider, pos, rot);
                var w = VoxelVolumeFactory.BeginWrite(em, e);
                var kind = (VoxelShapes.Kind)(i % 4);
                byte material = (byte)rng.NextInt(VoxelMaterialIds.Glass, VoxelMaterialIds.BedrockAnchor); // 1..6
                VoxelShapes.Build(ref w, kind, material, ref rng);
                w.End();

                VoxelRenderResources.AddRenderComponents(em, e);
                em.AddComponentData(e, new VoxelSpin
                {
                    Axis = rng.NextFloat3Direction(),
                    RadiansPerSecond = math.radians(SpinDegreesPerSecond) * rng.NextFloat(0.5f, 1.5f),
                });
                m_Spawned.Add(e);
            }
        }

        void Update()
        {
            float ms = Time.unscaledDeltaTime * 1000f;
            m_SmoothedFrameMs = m_SmoothedFrameMs <= 0f ? ms : math.lerp(m_SmoothedFrameMs, ms, 0.05f);
        }

        void OnGUI()
        {
            if (!ShowHud)
                return;

            var world = World.DefaultGameObjectInjectionWorld;
            var upload = world != null && world.IsCreated ? world.GetExistingSystemManaged<VoxelGpuUploadSystem>() : null;
            var pools = upload?.Pools;

            string text =
                $"VoxelTear M2 benchmark\n" +
                $"Frame: {m_SmoothedFrameMs:F2} ms ({1000f / math.max(m_SmoothedFrameMs, 0.001f):F0} FPS)\n" +
                $"OVV: {m_Spawned.Count}, spawn {m_SpawnMs:F0} ms\n" +
                (pools != null
                    ? $"GPU pools: {pools.MacroCapacity} slots / {pools.BrickCapacity} bricks ({pools.PoolBytes / (1024f * 1024f):F1} MB)\n" +
                      $"Uploaded bricks: {pools.TotalUploadedBricks} total, {pools.UploadedBricksLastFrame} last frame"
                    : "GPU pools: not created (see Console)");

            GUI.Box(new Rect(10, 10, 360, 100), GUIContent.none);
            GUI.Label(new Rect(18, 14, 350, 95), text);
        }
    }
}

using System.Collections;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VoxelTear.ECS.Components;
using VoxelTear.Rendering;
using VoxelTear.Sandbox;

namespace VoxelTear.Tests.PlayMode
{
    /// <summary>M2: стенд рендера поднимается, объёмы загружаются в GPU-пулы, кадры идут без ошибок.</summary>
    public class M2RenderBenchmarkPlayModeTests
    {
        const string SceneName = "M2_RenderBenchmark";
        const int FramesToRun = 120;

        [UnityTest]
        public IEnumerator Benchmark_SpawnsUploadsAndRendersWithoutErrors()
        {
            SceneManager.LoadScene(SceneName, LoadSceneMode.Single);
            yield return null;
            yield return null;

            var bench = Object.FindFirstObjectByType<VoxelRenderBenchmark>();
            Assert.IsNotNull(bench, "В сцене нет VoxelRenderBenchmark");
            int expected = bench.VolumeCount + (bench.SpawnFloor ? 1 : 0);
            Assert.AreEqual(expected, bench.SpawnedCount);

            for (int i = 0; i < FramesToRun; i++)
                yield return null;

            var world = World.DefaultGameObjectInjectionWorld;
            var upload = world.GetExistingSystemManaged<VoxelGpuUploadSystem>();
            Assert.IsNotNull(upload, "VoxelGpuUploadSystem не создана");

            if (!SystemInfo.supportsComputeShaders)
                Assert.Ignore("Compute shaders не поддерживаются (например, -nographics): GPU-часть не проверяется");

            Assert.IsNotNull(upload.Pools, "GPU-пулы не созданы (нет Resources/VoxelRenderSettings?)");
            Assert.IsTrue(upload.Pools.PaletteUploaded, "Палитра не загружена");
            Assert.Greater(upload.Pools.TotalUploadedBricks, 0);

            // Все объёмы загружены: ни у кого не остался включённым VoxelGpuDirty
            using var dirty = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<VoxelVolumeHeader>(), ComponentType.ReadOnly<VoxelGpuDirty>());
            Assert.AreEqual(0, dirty.CalculateEntityCount(), "Остались незагруженные объёмы");

            // Вращение не перезагружает воксели (геометрия неизменна)
            Assert.AreEqual(0, upload.Pools.UploadedBricksLastFrame);

            LogAssert.NoUnexpectedReceived();
        }
    }
}

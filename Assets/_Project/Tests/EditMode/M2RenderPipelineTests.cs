using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;
using VoxelTear.Rendering;
using Random = Unity.Mathematics.Random;

namespace VoxelTear.Tests.EditMode
{
    /// <summary>M2 (CPU-сторона): границы, сбор бриков для GPU, фабрика OVV, синхронизация, очистка, прокси-куб.</summary>
    public class M2RenderPipelineTests
    {
        World m_World;
        EntityManager m_Em;

        [SetUp]
        public void SetUp()
        {
            m_World = new World("M2 Test World");
            m_World.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            m_Em = m_World.EntityManager;
        }

        [TearDown]
        public void TearDown() => m_World.Dispose();

        // ------------------------------------------------------------ Границы

        [Test]
        public void BrickLocalBounds_MatchBruteForce()
        {
            var rng = new Random(31337);
            for (int n = 0; n < 2000; n++)
            {
                var b = new BrickOccupancy64();
                int count = rng.NextInt(0, 6);
                for (int k = 0; k < count; k++)
                    b.SetBit(rng.NextInt3(int3.zero, new int3(8)), true);

                bool any = VoxelBitMath.TryGetLocalBounds(b, out int3 min, out int3 max);
                int3 eMin = new int3(8), eMax = new int3(-1);
                for (int z = 0; z < 8; z++)
                for (int y = 0; y < 8; y++)
                for (int x = 0; x < 8; x++)
                    if (b.GetBit(x, y, z))
                    {
                        eMin = math.min(eMin, new int3(x, y, z));
                        eMax = math.max(eMax, new int3(x, y, z));
                    }

                Assert.AreEqual(eMax.x >= 0, any, $"brick {n}");
                if (any)
                {
                    Assert.AreEqual(eMin, min, $"brick {n} min");
                    Assert.AreEqual(eMax, max, $"brick {n} max");
                }
            }
        }

        [Test]
        public void VolumeTightBounds_SpanBricks()
        {
            var arena = VoxelVolumeFactory.GetArena(m_Em);
            var dims = new int3(3, 2, 2);
            int offset = arena.AllocateVolume(dims);
            arena.SetVoxel(offset, dims, new int3(3, 5, 1), VoxelMaterialIds.Brick);
            arena.SetVoxel(offset, dims, new int3(20, 9, 14), VoxelMaterialIds.Brick);

            Assert.IsTrue(arena.TryComputeTightVoxelBounds(offset, dims, out int3 min, out int3 max));
            Assert.AreEqual(new int3(3, 5, 1), min);
            Assert.AreEqual(new int3(20, 9, 14), max);
            Assert.AreEqual(2, arena.CountSolidVoxels(offset, dims));
        }

        // ------------------------------------------------------------ Сбор для GPU

        [Test]
        public unsafe void GatherJob_CopiesSlotsAndBricksExactly()
        {
            var arena = VoxelVolumeFactory.GetArena(m_Em);
            var dims = new int3(2, 2, 2);
            int offset = arena.AllocateVolume(dims);
            var rng = new Random(5);
            for (int i = 0; i < 300; i++)
                arena.SetVoxel(offset, dims, rng.NextInt3(int3.zero, new int3(16, 8, 16)), (byte)rng.NextInt(1, 7));

            var volumes = new NativeArray<int2>(1, Allocator.TempJob);
            volumes[0] = new int2(offset, 8);
            var macro = new NativeList<uint2>(Allocator.TempJob);
            var headers = new NativeList<BrickUploadHeader>(Allocator.TempJob);
            var occ = new NativeList<ulong>(Allocator.TempJob);
            var mats = new NativeList<uint>(Allocator.TempJob);
            try
            {
                new VoxelGpuUploadSystem.GatherVolumesJob
                {
                    Arena = arena, Volumes = volumes, MacroUpdates = macro,
                    BrickHeaders = headers, StagingOccupancy = occ, StagingMaterials = mats,
                }.Run();

                Assert.AreEqual(8, macro.Length, "Все слоты объёма");
                Assert.AreEqual(arena.LiveBrickCount, headers.Length, "Только непустые брики");
                Assert.AreEqual(headers.Length * 8, occ.Length);
                Assert.AreEqual(headers.Length * 128, mats.Length);

                for (int i = 0; i < 8; i++)
                {
                    Assert.AreEqual((uint)(offset + i), macro[i].x);
                    Assert.AreEqual(arena.GetMacroSlot(offset + i), macro[i].y);
                }

                for (int b = 0; b < headers.Length; b++)
                {
                    int h = (int)headers[b].DstBrickIndex;
                    var src = arena.Occupancy(h);
                    for (int w = 0; w < 8; w++)
                        Assert.AreEqual(src.Words[w], occ[b * 8 + w], $"brick {h} word {w}");
                    var srcMat = arena.Materials(h);
                    for (int w = 0; w < 128; w++)
                        Assert.AreEqual(srcMat.PackedMat[w], mats[b * 128 + w], $"brick {h} mat word {w}");
                }
            }
            finally
            {
                volumes.Dispose(); macro.Dispose(); headers.Dispose(); occ.Dispose(); mats.Dispose();
            }
        }

        // ------------------------------------------------------------ Фабрика + синхронизация границ

        [Test]
        public void FactoryAndBoundsSync_FitProxyToVoxels()
        {
            var e = VoxelVolumeFactory.CreateCenteredVolume(m_Em, new int3(16, 16, 16), 0.1f,
                VoxelVolumeFlags.AllowSplitting, new float3(1, 2, 3), quaternion.identity);

            Assert.IsTrue(m_Em.IsComponentEnabled<VoxelGpuDirty>(e));
            Assert.IsFalse(m_Em.IsComponentEnabled<VoxelIntegrityDirty>(e));

            var w = VoxelVolumeFactory.BeginWrite(m_Em, e);
            w.FillBox(new int3(4, 2, 6), new int3(10, 12, 8), VoxelMaterialIds.Concrete); // 6 x 10 x 2
            w.End();
            Assert.AreEqual(6 * 10 * 2, m_Em.GetComponentData<VoxelVolumeHeader>(e).ActiveVoxelCount);

            var sync = m_World.GetOrCreateSystem<VoxelBoundsSyncSystem>();
            sync.Update(m_World.Unmanaged);
            m_Em.CompleteAllTrackedJobs();

            var bounds = m_Em.GetComponentData<VoxelLocalBounds>(e);
            float3 origin = new float3(-0.8f);
            AssertNear(origin + new float3(0.4f, 0.2f, 0.6f), bounds.MinLocal);
            AssertNear(origin + new float3(1.0f, 1.2f, 0.8f), bounds.MaxLocal);

            // Прокси-куб [-0.5, 0.5]^3 после PostTransformMatrix должен совпасть с tight AABB
            float4x4 post = m_Em.GetComponentData<PostTransformMatrix>(e).Value;
            AssertNear(bounds.MinLocal, math.transform(post, new float3(-0.5f)));
            AssertNear(bounds.MaxLocal, math.transform(post, new float3(0.5f)));

            var meta = m_Em.GetComponentData<OvvGridMetaShaderProp>(e).Value;
            Assert.AreEqual(new int3(2, 2, 2), OvvGridMetaShaderProp.UnpackBrickDims(meta));
            Assert.AreEqual(0f, m_Em.GetComponentData<OvvTightBoundsMinShaderProp>(e).Value.w, "Непустой объём");
        }

        [Test]
        public void BoundsSync_EmptyVolumeIsFlagged()
        {
            var e = VoxelVolumeFactory.CreateCenteredVolume(m_Em, new int3(8), 0.1f, VoxelVolumeFlags.None, float3.zero, quaternion.identity);
            var sync = m_World.GetOrCreateSystem<VoxelBoundsSyncSystem>();
            sync.Update(m_World.Unmanaged);
            m_Em.CompleteAllTrackedJobs();
            Assert.AreEqual(1f, m_Em.GetComponentData<OvvTightBoundsMinShaderProp>(e).Value.w);
        }

        [Test]
        public void CleanupSystem_ReturnsBricksOfDestroyedVolume()
        {
            var arena = VoxelVolumeFactory.GetArena(m_Em);
            var e = VoxelVolumeFactory.CreateCenteredVolume(m_Em, new int3(24), 0.1f, VoxelVolumeFlags.None, float3.zero, quaternion.identity);
            var w = VoxelVolumeFactory.BeginWrite(m_Em, e);
            w.FillBox(int3.zero, new int3(24), VoxelMaterialIds.Brick);
            w.End();
            Assert.AreEqual(27, arena.LiveBrickCount);

            m_Em.DestroyEntity(e);
            Assert.IsTrue(m_Em.Exists(e), "Cleanup-компонент удерживает сущность до освобождения");

            m_World.GetOrCreateSystem<VoxelVolumeCleanupSystem>().Update(m_World.Unmanaged);
            Assert.AreEqual(0, arena.LiveBrickCount);
            Assert.AreEqual(0, arena.MacroLength);
            Assert.IsFalse(m_Em.Exists(e));
        }

        // ------------------------------------------------------------ Рендер-ресурсы

        [Test]
        public void ProxyCube_IsUnitCube()
        {
            var mesh = VoxelRenderResources.CubeMesh;
            Assert.AreEqual(8, mesh.vertexCount);
            Assert.AreEqual(36, mesh.triangles.Length);
            Assert.AreEqual(Vector3.zero, mesh.bounds.center);
            Assert.AreEqual(Vector3.one, mesh.bounds.size);
        }

        [Test]
        public void GpuMaterialEntry_PacksPalette()
        {
            var defs = VoxelMaterialPalette.CreateDefaultDefinitions();
            var brick = GpuMaterialEntry.From(defs[VoxelMaterialIds.Brick]);
            Assert.AreEqual(160u, brick.AlbedoRGBA & 255u);
            Assert.AreEqual(72u, (brick.AlbedoRGBA >> 8) & 255u);
            Assert.AreEqual(255u, brick.AlbedoRGBA >> 24);
            Assert.AreEqual(230u, brick.SurfaceBits & 255u);

            var bedrock = GpuMaterialEntry.From(defs[VoxelMaterialIds.BedrockAnchor]);
            Assert.AreEqual((uint)(VoxelMaterialFlags.Unbreakable | VoxelMaterialFlags.Anchor), bedrock.SurfaceBits >> 24);
        }

        static void AssertNear(float3 expected, float3 actual, float tolerance = 1e-4f)
        {
            Assert.That(math.all(math.abs(expected - actual) <= tolerance), $"expected {expected}, got {actual}");
        }
    }
}

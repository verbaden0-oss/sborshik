using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS.Components;

namespace VoxelTear.Tests.EditMode
{
    public class M5MacroStressTests
    {
        VoxelArena m_Arena;
        BlobAssetReference<VoxelMaterialTableBlob> m_Palette;

        [SetUp]
        public void SetUp()
        {
            m_Arena = VoxelArena.Create(64, 64, Allocator.Persistent);
            m_Palette = VoxelMaterialPalette.CreateDefaultBlob(Allocator.Persistent);
        }

        [TearDown]
        public void TearDown()
        {
            m_Palette.Dispose();
            m_Arena.Dispose();
        }

        VoxelVolumeHeader Volume(int3 dims, bool anchored)
        {
            int3 bricks = (dims + 7) >> 3;
            return new VoxelVolumeHeader
            {
                ArenaMacroOffset = m_Arena.AllocateVolume(bricks),
                BrickDims = bricks,
                VoxelDims = dims,
                MacroCapacity = bricks.x * bricks.y * bricks.z,
                VoxelSize = 0.1f,
                Flags = anchored ? VoxelVolumeFlags.IsAnchored : VoxelVolumeFlags.None,
            };
        }

        void Set(in VoxelVolumeHeader h, int3 p, byte id) =>
            m_Arena.SetVoxel(h.ArenaMacroOffset, h.BrickDims, p, id);

        void Fill(in VoxelVolumeHeader h, int3 start, int3 end, byte id)
        {
            for (int z = start.z; z < end.z; z++)
            for (int y = start.y; y < end.y; y++)
            for (int x = start.x; x < end.x; x++)
                Set(h, new int3(x, y, z), id);
        }

        void Build(in VoxelVolumeHeader h, NativeList<MacroStressNode> nodes, NativeList<MacroStressSeam> seams) =>
            MacroStressGraph.Build(m_Arena, h, m_Palette, nodes, seams);

        static void Solve(NativeList<MacroStressNode> nodes, NativeList<MacroStressSeam> seams,
                          NativeArray<float3> displacement, NativeArray<MacroStressNodeResult> nodeResults,
                          NativeArray<MacroStressSeamResult> seamResults, int iterations = MacroStressSolverJob.DefaultIterations)
        {
            new MacroStressSolverJob
            {
                Nodes = nodes.AsArray(), Seams = seams.AsArray(), Gravity = new float3(0f, -10f, 0f),
                Iterations = iterations, Displacements = displacement,
                NodeResults = nodeResults, SeamResults = seamResults,
            }.Run();
        }

        [Test]
        public void Graph_UsesAlignedFaceCellsAndEachMaterialsLiveCapacity()
        {
            var h = Volume(new int3(16, 8, 8), false);
            Set(h, new int3(7, 1, 0), VoxelMaterialIds.Concrete);
            Set(h, new int3(8, 1, 0), VoxelMaterialIds.Concrete);
            Set(h, new int3(7, 3, 5), VoxelMaterialIds.SteelRebar);
            Set(h, new int3(8, 3, 5), VoxelMaterialIds.SteelRebar);
            Set(h, new int3(7, 2, 2), VoxelMaterialIds.BedrockAnchor); // не напротив (8,2,3)
            Set(h, new int3(8, 2, 3), VoxelMaterialIds.Concrete);

            using var nodes = new NativeList<MacroStressNode>(Allocator.TempJob);
            using var seams = new NativeList<MacroStressSeam>(Allocator.TempJob);
            Build(h, nodes, seams);
            Assert.AreEqual(2, nodes.Length);
            Assert.AreEqual(1, seams.Length);
            Assert.IsTrue(nodes[0].Anchored, "Явный материал-якорь не зависит от слоя y=0.");
            Assert.IsFalse(nodes[1].Anchored);
            var seam = seams[0];
            Assert.AreEqual(BrickFace.PosX, seam.Face);
            Assert.AreEqual((1UL << 1) | (1UL << 43), seam.ContactMask);
            Assert.AreEqual(2, seam.ContactCount);
            Assert.That(seam.CompressionLimit, Is.EqualTo(117000f).Within(0.01f));
            Assert.That(seam.TensionLimit, Is.EqualTo(86100f).Within(0.01f));
            Assert.That(seam.ShearLimit, Is.EqualTo(54400f).Within(0.01f));
            Assert.That(seam.Friction, Is.EqualTo(0.475f).Within(1e-5f));
            Assert.That(nodes[1].Mass, Is.EqualTo(12.65f).Within(1e-4f));
        }

        [Test]
        public void Solver_TwoSupportsShareTheSuspendedWeight()
        {
            var h = Volume(new int3(24, 24, 8), true);
            byte mat = VoxelMaterialIds.Concrete;
            Fill(h, new int3(0, 0, 0), new int3(8, 16, 8), mat);
            Fill(h, new int3(16, 0, 0), new int3(24, 16, 8), mat);
            Fill(h, new int3(0, 16, 0), new int3(24, 24, 8), mat);
            using var nodes = new NativeList<MacroStressNode>(Allocator.TempJob);
            using var seams = new NativeList<MacroStressSeam>(Allocator.TempJob);
            Build(h, nodes, seams);
            Assert.AreEqual(7, nodes.Length);
            Assert.AreEqual(6, seams.Length);

            using var u = new NativeArray<float3>(nodes.Length, Allocator.TempJob);
            using var n = new NativeArray<MacroStressNodeResult>(nodes.Length, Allocator.TempJob);
            using var s = new NativeArray<MacroStressSeamResult>(seams.Length, Allocator.TempJob);
            Solve(nodes, seams, u, n, s, 128);

            float suspendedWeight = 0f;
            for (int i = 0; i < nodes.Length; i++)
            {
                Assert.IsTrue(n[i].Supported);
                if (!nodes[i].Anchored) suspendedWeight += 10f * nodes[i].Mass;
            }
            int roots = 0;
            for (int i = 0; i < seams.Length; i++)
            {
                var seam = seams[i];
                if (!nodes[seam.A].Anchored) continue;
                Assert.AreEqual(BrickFace.PosY, seam.Face);
                Assert.That(s[i].NormalForce, Is.EqualTo(-suspendedWeight / 2f).Within(4f));
                roots++;
            }
            Assert.AreEqual(2, roots);
        }

        [Test]
        public void Solver_AnchorLossClearsWarmStartAndReportsUnsupported()
        {
            var h = Volume(new int3(1, 16, 1), true);
            Fill(h, int3.zero, h.VoxelDims, VoxelMaterialIds.Concrete);
            using var nodes = new NativeList<MacroStressNode>(Allocator.TempJob);
            using var seams = new NativeList<MacroStressSeam>(Allocator.TempJob);
            Build(h, nodes, seams);
            Assert.AreEqual(2, nodes.Length);
            Assert.AreEqual(1, seams.Length);
            Assert.IsTrue(nodes[0].Anchored);
            using var u = new NativeArray<float3>(2, Allocator.TempJob);
            using var n = new NativeArray<MacroStressNodeResult>(2, Allocator.TempJob);
            using var s = new NativeArray<MacroStressSeamResult>(1, Allocator.TempJob);

            Solve(nodes, seams, u, n, s);
            Assert.IsTrue(n[1].Supported);
            Assert.Less(u[1].y, 0f);
            Assert.Greater(n[1].PeakRatio, 0f);

            Set(h, int3.zero, VoxelMaterialIds.Air);
            Build(h, nodes, seams);
            Assert.AreEqual(2, nodes.Length);
            Assert.AreEqual(1, seams.Length);
            Solve(nodes, seams, u, n, s);
            for (int i = 0; i < 2; i++)
            {
                Assert.IsFalse(n[i].Supported);
                Assert.AreEqual(float3.zero, u[i]);
                Assert.AreEqual(0f, n[i].PeakRatio);
            }
            Assert.IsFalse(s[0].Overloaded);
        }

        [Test]
        public void Solver_SameNarrowSeamFailsInGlassAndHoldsInRebar()
        {
            var h = Volume(new int3(8, 16, 8), true);
            Fill(h, int3.zero, new int3(1, 8, 1), VoxelMaterialIds.Concrete);
            Fill(h, new int3(0, 8, 0), h.VoxelDims, VoxelMaterialIds.Concrete);
            Set(h, new int3(0, 7, 0), VoxelMaterialIds.Glass);
            Set(h, new int3(0, 8, 0), VoxelMaterialIds.Glass);

            using var nodes = new NativeList<MacroStressNode>(Allocator.TempJob);
            using var seams = new NativeList<MacroStressSeam>(Allocator.TempJob);
            using var u = new NativeArray<float3>(2, Allocator.TempJob);
            using var n = new NativeArray<MacroStressNodeResult>(2, Allocator.TempJob);
            using var s = new NativeArray<MacroStressSeamResult>(1, Allocator.TempJob);
            Build(h, nodes, seams);
            Assert.AreEqual(1, seams[0].ContactCount);
            Solve(nodes, seams, u, n, s, 32);
            Assert.IsTrue(s[0].Overloaded);
            Assert.Less(s[0].NormalForce, -1200f);

            Set(h, new int3(0, 7, 0), VoxelMaterialIds.SteelRebar);
            Set(h, new int3(0, 8, 0), VoxelMaterialIds.SteelRebar);
            Build(h, nodes, seams);
            Assert.AreEqual(1, seams[0].ContactCount);
            Solve(nodes, seams, u, n, s, 32);
            Assert.IsTrue(n[1].Supported);
            Assert.Less(s[0].Ratio, MacroStressSolverJob.WarningRatio);
        }

        [Test]
        public void Solver_CompressionAddsFrictionOnlyToShearCapacity()
        {
            var seam = new MacroStressSeam
            {
                Face = BrickFace.PosY, Stiffness = 2f, CompressionLimit = 100f,
                TensionLimit = 5f, ShearLimit = 4f, Friction = 0.4f,
            };
            var compression = MacroStressSolverJob.Evaluate(seam, new float3(4f, -5f, 0f));
            Assert.AreEqual(-10f, compression.NormalForce);
            Assert.AreEqual(8f, compression.ShearForce);
            Assert.AreEqual(1f, compression.Ratio);

            var tension = MacroStressSolverJob.Evaluate(seam, new float3(4f, 5f, 0f));
            Assert.AreEqual(10f, tension.NormalForce);
            Assert.AreEqual(2f, tension.Ratio);
        }
    }
}

using System;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;
using VoxelTear.Physics;

namespace VoxelTear.Tests.EditMode
{
    public class F01F02MacroStressRegressionTests
    {
        [TestCase(0, BrickFace.PosX)]
        [TestCase(1, BrickFace.PosY)]
        [TestCase(2, BrickFace.PosZ)]
        public void ASharedFaceCountsOnlyAlignedLivePairsOnce(int axis, BrickFace expectedFace)
        {
            using var fixture = new GraphFixture();
            int3 dims = new int3(8);
            dims[axis] = 13; // The second brick is partial in this axis.
            var h = fixture.Volume(dims);
            fixture.Set(h, FaceCell(axis, 7, 2, 5), VoxelMaterialIds.Concrete);
            fixture.Set(h, FaceCell(axis, 8, 2, 5), VoxelMaterialIds.Glass);
            fixture.Set(h, FaceCell(axis, 7, 7, 7), VoxelMaterialIds.BedrockAnchor);
            fixture.Set(h, FaceCell(axis, 8, 7, 7), VoxelMaterialIds.SteelRebar);
            fixture.Set(h, FaceCell(axis, 7, 2, 3), VoxelMaterialIds.HardWood);
            fixture.Set(h, FaceCell(axis, 8, 3, 3), VoxelMaterialIds.SoftWood); // Only an edge.

            fixture.Build(h);
            Assert.AreEqual(2, fixture.Nodes.Length);
            Assert.AreEqual(1, fixture.Seams.Length, "The opposite traversal must not duplicate the seam.");
            var a = fixture.Nodes[0];
            var b = fixture.Nodes[1];
            Near(13.249f, a.Mass);
            Near(10.950f, b.Mass);
            Assert.IsTrue(a.Anchored, "The bedrock anchor is not inferred from a floor flag.");
            Assert.IsFalse(b.Anchored);
            var seam = fixture.Seams[0];
            const ulong glass = 1UL << 42;
            const ulong bedrock = 1UL << 63;
            Assert.AreEqual(0, seam.A);
            Assert.AreEqual(1, seam.B);
            Assert.AreEqual(expectedFace, seam.Face);
            Assert.AreEqual(glass | bedrock, seam.ContactMask);
            Assert.AreEqual(2, seam.ContactCount);
            Assert.AreEqual(glass, seam.BreakableA);
            Assert.AreEqual(glass | bedrock, seam.BreakableB);
            Near(0.020f, seam.ContactArea);
            Near(96200f, seam.CompressionLimit, 0.02f);
            Near(85150f, seam.TensionLimit, 0.02f);
            Near(52100f, seam.ShearLimit, 0.02f);
            Near(0.275f, seam.Friction);

            h.VoxelSize = 0.2f;
            fixture.Build(h);
            Near(8f * a.Mass, fixture.Nodes[0].Mass);
            Near(8f * b.Mass, fixture.Nodes[1].Mass);
            Near(0.080f, fixture.Seams[0].ContactArea);
            Near(4f * seam.CompressionLimit, fixture.Seams[0].CompressionLimit, 0.04f);
            Near(4f * seam.TensionLimit, fixture.Seams[0].TensionLimit, 0.04f);
            Near(4f * seam.ShearLimit, fixture.Seams[0].ShearLimit, 0.04f);
            Near(2f * seam.Stiffness, fixture.Seams[0].Stiffness, 0.04f);
            Near(seam.Friction, fixture.Seams[0].Friction);

            h.VoxelSize = 0.1f;
            fixture.Set(h, FaceCell(axis, 8, 2, 5), VoxelMaterialIds.Air);
            fixture.Build(h);
            Assert.AreEqual(2, fixture.Nodes.Length);
            Assert.AreEqual(1, fixture.Seams.Length);
            Assert.AreEqual(a.BrickHandle, fixture.Nodes[0].BrickHandle);
            Assert.AreEqual(b.BrickHandle, fixture.Nodes[1].BrickHandle);
            Assert.AreEqual(bedrock, fixture.Seams[0].ContactMask);
            Assert.AreEqual(0UL, fixture.Seams[0].BreakableA);
            Assert.AreEqual(bedrock, fixture.Seams[0].BreakableB);
            Near(0.010f, fixture.Seams[0].ContactArea);
            Near(95000f, fixture.Seams[0].CompressionLimit, 0.02f);
            Near(8.450f, fixture.Nodes[1].Mass);
        }

        [TestCase(1, 1, 2, 1)] // Edge within aligned macro-neighbors.
        [TestCase(1, 1, 2, 2)] // Corner within aligned macro-neighbors.
        [TestCase(7, 1, 8, 1)] // Macro-neighbors meet only at an edge.
        [TestCase(7, 7, 8, 8)] // Macro-neighbors meet only at a corner.
        public void EdgeOrCornerNeverCarriesLoadFromAnAnchor(int ay, int az, int by, int bz)
        {
            using var fixture = new GraphFixture();
            var h = fixture.Volume(new int3(9, 9, 9));
            fixture.Set(h, new int3(7, ay, az), VoxelMaterialIds.BedrockAnchor);
            fixture.Set(h, new int3(8, by, bz), VoxelMaterialIds.Concrete);
            fixture.Build(h);
            Assert.AreEqual(2, fixture.Nodes.Length);
            Assert.AreEqual(0, fixture.Seams.Length);
            using var sol = new Solution(2, 0);
            sol.Seed(1, new float3(0.1f, -0.2f, 0.3f));
            sol.Solve(fixture, 16);
            Assert.IsTrue(sol.Nodes[0].Supported);
            Assert.IsFalse(sol.Nodes[1].Supported);
            Assert.AreEqual(float3.zero, sol.Displacement[1]);
            Assert.AreEqual(0f, sol.Nodes[1].PeakRatio);
        }

        [TestCase(false, false, true)]
        [TestCase(false, true, true)]
        [TestCase(true, true, true)]
        [TestCase(false, false, false)]
        public void VoxelBridgeReactionsMatchAnIndependentLinearEquilibrium(
            bool strongLeft, bool asymmetric, bool twoSupports)
        {
            using var fixture = new GraphFixture();
            var h = Bridge(fixture, strongLeft, asymmetric, twoSupports);
            fixture.Build(h);
            Assert.AreEqual(3, fixture.Nodes.Length);
            Assert.AreEqual(2, fixture.Seams.Length);
            Assert.IsTrue(fixture.Nodes[0].Anchored);
            Assert.AreEqual(twoSupports, fixture.Nodes[2].Anchored);

            using var sol = new Solution(3, 2);
            sol.Solve(fixture, 80);
            Assert.IsTrue(sol.Nodes[0].Supported && sol.Nodes[1].Supported && sol.Nodes[2].Supported);
            Near(0f, sol.Seams[0].NormalForce);
            Near(0f, sol.Seams[1].NormalForce);

            // Independent equilibrium: side springs face X; the load is entirely in shear.
            // A one-sided bridge also supports the now-floating right end voxel (24 N).
            float weight = asymmetric ? 231f : 161f;
            float leftK = asymmetric && strongLeft ? 95000f : 4500f;
            float rightK = asymmetric && !strongLeft ? 95000f : 4500f;
            float leftReaction = twoSupports ? weight * leftK / (leftK + rightK) : weight + 24f;
            float rightReaction = twoSupports ? weight - leftReaction : 24f;
            Near(leftReaction, sol.Seams[0].ShearForce, 0.001f);
            Near(rightReaction, sol.Seams[1].ShearForce, 0.001f);
            Near(-leftReaction * 0.8f / leftK, sol.Displacement[1].y, 0.00001f);
            if (twoSupports)
                Near(weight, sol.Seams[0].ShearForce + sol.Seams[1].ShearForce, 0.001f);
            else
                Assert.Less(sol.Displacement[2].y, sol.Displacement[1].y);
        }

        [Test]
        public void WarmStartSettlesLikeColdAndEverythingClearsWhenTheLastSupportGoes()
        {
            using var fixture = new GraphFixture();
            var h = Bridge(fixture, false, true, true);
            fixture.Build(h);
            using var warm = new Solution(3, 2);
            using var cold = new Solution(3, 2);
            warm.Solve(fixture, 64);
            var atRest = warm.Displacement[1];
            float settledForce = warm.Seams[1].ShearForce;

            warm.Solve(fixture, 1);
            cold.Solve(fixture, 1);
            VectorNear(atRest, warm.Displacement[1]);
            Near(settledForce, warm.Seams[1].ShearForce, 0.001f);
            Assert.Greater(math.abs(cold.Seams[1].ShearForce - settledForce), 1f,
                "A single cold pass must be distinguishable from a preserved solution.");
            cold.Seed(1, new float3(float.NaN, float.PositiveInfinity, float.NegativeInfinity));
            cold.Solve(fixture, 64);
            VectorNear(atRest, cold.Displacement[1]);
            Near(warm.Seams[0].ShearForce, cold.Seams[0].ShearForce, 0.001f);
            Near(warm.Seams[1].ShearForce, cold.Seams[1].ShearForce, 0.001f);
            Assert.IsTrue(math.isfinite(cold.Nodes[1].PeakRatio));

            // Material changes, not destruction of the seam: the two anchor voxels remain solid.
            fixture.Set(h, new int3(7, 9, 0), VoxelMaterialIds.Concrete);
            fixture.Set(h, new int3(16, 9, 0), VoxelMaterialIds.Concrete);
            fixture.Build(h);
            Assert.AreEqual(2, fixture.Seams.Length);
            warm.Solve(fixture, 1);
            for (int i = 0; i < warm.Nodes.Length; i++)
            {
                Assert.IsFalse(warm.Nodes[i].Supported);
                Assert.AreEqual(float3.zero, warm.Displacement[i]);
                Assert.AreEqual(0f, warm.Nodes[i].PeakRatio);
            }
            for (int i = 0; i < warm.Seams.Length; i++)
            {
                Assert.AreEqual(0f, warm.Seams[i].NormalForce);
                Assert.AreEqual(0f, warm.Seams[i].ShearForce);
                Assert.AreEqual(0f, warm.Seams[i].Ratio);
            }
        }

        static VoxelVolumeHeader Bridge(GraphFixture fixture, bool strongLeft, bool asymmetric, bool twoSupports)
        {
            var h = fixture.Volume(new int3(24, 10, 1));
            fixture.Set(h, new int3(7, 9, 0), VoxelMaterialIds.BedrockAnchor);
            for (int x = 8; x <= 15; x++)
                fixture.Set(h, new int3(x, 9, 0), VoxelMaterialIds.Concrete);
            fixture.Set(h, new int3(8, 9, 0),
                asymmetric && strongLeft ? VoxelMaterialIds.SteelRebar : VoxelMaterialIds.HardWood);
            fixture.Set(h, new int3(15, 9, 0),
                asymmetric && !strongLeft ? VoxelMaterialIds.SteelRebar : VoxelMaterialIds.HardWood);
            fixture.Set(h, new int3(16, 9, 0),
                twoSupports ? VoxelMaterialIds.BedrockAnchor : VoxelMaterialIds.Concrete);
            return h;
        }

        // Deliberately does not use production FaceCell or ExtractFace to generate an oracle.
        static int3 FaceCell(int axis, int plane, int u, int v) =>
            axis == 0 ? new int3(plane, u, v) : axis == 1 ? new int3(u, plane, v) : new int3(v, u, plane);

        [Test]
        public void ReplacingASeamMaterialInvalidatesWarmHistoryEvenWithTheSameCountAndHandle()
        {
            using var runtime = new StressWorld();
            using var reference = new StressWorld();
            var e = runtime.Column();
            runtime.Settle(e);
            var cold = reference.Column(VoxelMaterialIds.Glass);
            reference.Tick();
            Assert.AreEqual(2, reference.History(cold).Length);

            var before = runtime.Header(e);
            uint top = runtime.Brick(e, 1);
            var history = runtime.History(e);
            var staleFirst = history[0];
            staleFirst.Age = 15;
            history[0] = staleFirst;
            var staleTop = history[1];
            staleTop.Displacement = new float3(1e7f, -1e7f, 1e7f); // finite, so the job's NaN guard is insufficient.
            history[1] = staleTop;

            var writer = VoxelVolumeFactory.BeginWrite(runtime.Em, e);
            writer.Set(new int3(0, 8, 0), VoxelMaterialIds.Glass);
            writer.End();
            var after = runtime.Header(e);
            Assert.AreEqual(before.ArenaMacroOffset, after.ArenaMacroOffset);
            Assert.AreEqual(before.ActiveVoxelCount, after.ActiveVoxelCount);
            Assert.AreEqual(top, runtime.Brick(e, 1));
            Assert.AreNotEqual(before.ShapeRevision, after.ShapeRevision);
            // Simulate a collider consumer having already cleared its flag. The stress key is independent.
            runtime.Em.SetComponentEnabled<VoxelColliderDirty>(e, false);
            runtime.Tick();

            Assert.AreEqual(2, runtime.History(e).Length);
            AssertSameResponse(reference.History(cold)[1], runtime.History(e)[1]);
            Near((7f * 2.4f + 2.5f) * 9.81f / 1200f, runtime.History(e)[1].Ratio);
            Assert.AreEqual(reference.History(cold)[0].Age, runtime.History(e)[0].Age);
            Assert.IsTrue(runtime.QueuesEmpty, "Do not cut an innocent live seam using old stress.");
        }

        [Test]
        public void IdenticalWritesAndTranslationDoNotChangeTheRestingLoad()
        {
            using var runtime = new StressWorld();
            var e = runtime.Column();
            runtime.Settle(e);
            var before = runtime.Header(e);
            var upper = runtime.History(e)[1];
            Assert.Greater(upper.Ratio, 0f);

            var writer = VoxelVolumeFactory.BeginWrite(runtime.Em, e);
            writer.Set(new int3(0, 8, 0), VoxelMaterialIds.Concrete);
            writer.End();
            Assert.AreEqual(before.ShapeRevision, runtime.Header(e).ShapeRevision);
            runtime.Em.SetComponentEnabled<VoxelColliderDirty>(e, false);
            runtime.Settle(e);
            Near(upper.Ratio, runtime.History(e)[1].Ratio);
            VectorNear(upper.Displacement, runtime.History(e)[1].Displacement);

            var first = runtime.History(e)[0];
            var frozen = runtime.History(e)[1];
            var t = runtime.Em.GetComponentData<LocalTransform>(e);
            t.Position += new float3(47, 11, -36);
            runtime.Em.SetComponentData(e, t);
            for (int i = 0; i < 6; i++)
                runtime.Tick();

            Assert.AreEqual(before.ShapeRevision, runtime.Header(e).ShapeRevision);
            Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelStressDirty>(e));
            Assert.AreEqual(first.Age, runtime.History(e)[0].Age);
            AssertSameResponse(frozen, runtime.History(e)[1]);
            Assert.AreEqual(upper.MacroSlot, runtime.History(e)[1].MacroSlot);
            Assert.IsTrue(runtime.QueuesEmpty);
        }

        [Test]
        public void RotationAndScaleWakeColdHistoryEvenWithoutExplicitDirty()
        {
            using var runtime = new StressWorld();
            var e = runtime.Column();
            runtime.Settle(e);
            var before = runtime.Header(e);
            var upright = runtime.History(e)[1];
            const float weight = 8f * 2.4f * 9.81f;
            Near(weight / 22000f, upright.Ratio);
            Assert.Less(upright.Displacement.y, 0f);
            Near(0f, upright.Displacement.x);

            var t = runtime.Em.GetComponentData<LocalTransform>(e);
            t.Rotation = quaternion.RotateZ(math.PI / 2f);
            runtime.Em.SetComponentData(e, t);
            Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelColliderDirty>(e));
            Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelStressDirty>(e));
            runtime.Settle(e);
            var turned = runtime.History(e)[1];
            Near(weight / 2400f, turned.Ratio);
            Assert.Less(turned.Displacement.x, 0f);
            Near(0f, turned.Displacement.y);
            Assert.AreEqual(before.ShapeRevision, runtime.Header(e).ShapeRevision);

            t.Scale = 2f;
            runtime.Em.SetComponentData(e, t);
            runtime.Settle(e);
            var scaled = runtime.History(e)[1];
            Near(2f * turned.Ratio, scaled.Ratio); // mass x8, area x4
            VectorNear(4f * turned.Displacement, scaled.Displacement); // stiffness also x2
            Assert.AreEqual(upright.MacroSlot, scaled.MacroSlot);
            Assert.IsTrue(runtime.QueuesEmpty);
        }

        [Test]
        public void WearAndRealIslandExtractionLeaveOnlyCurrentParentHistory()
        {
            using var runtime = new StressWorld();
            var parent = runtime.Column(flags: VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.AllowSplitting);
            var independent = runtime.Column();
            runtime.Settle(parent, independent);
            var original = runtime.Header(parent);
            var independentHeader = runtime.Header(independent);
            var independentStress = runtime.History(independent)[1];
            uint anchorBrick = runtime.Brick(parent, 0);
            uint independentBrick = runtime.Brick(independent, 1);
            Assert.Greater(runtime.History(parent)[1].Ratio, 0f);
            Assert.IsTrue(runtime.QueuesEmpty);

            var seamCell = new int3(0, 7, 0);
            runtime.Strike(parent, seamCell, 5f);
            Assert.AreEqual(original.ActiveVoxelCount, runtime.Header(parent).ActiveVoxelCount);
            Assert.AreEqual(original.ShapeRevision, runtime.Header(parent).ShapeRevision,
                "Surface wear changes neither the topology nor the material definition.");
            Assert.IsTrue(runtime.Arena.HasDamage((int)anchorBrick));
            Assert.Greater(runtime.Arena.GetOrCreateDamage((int)anchorBrick).Get(VoxelBitMath.BitIndex(seamCell)), 0);

            runtime.Strike(parent, seamCell, 10000f);
            var damaged = runtime.Header(parent);
            Assert.AreEqual(15, damaged.ActiveVoxelCount);
            Assert.AreNotEqual(original.ShapeRevision, damaged.ShapeRevision);
            runtime.Tick();
            Assert.AreEqual(2, runtime.History(parent).Length);
            Assert.AreEqual(0f, runtime.History(parent)[1].Ratio);
            Assert.AreEqual(float3.zero, runtime.History(parent)[1].Displacement);
            Assert.IsTrue(runtime.Em.IsComponentEnabled<VoxelIntegrityDirty>(parent));
            Assert.IsTrue(runtime.QueuesEmpty, "Already open air cannot be cut again.");

            runtime.Extract();
            using var children = runtime.Em.CreateEntityQuery(ComponentType.ReadOnly<DebrisBody>(),
                ComponentType.ReadOnly<VoxelVolumeHeader>());
            var child = children.GetSingletonEntity();
            Assert.AreNotEqual(parent, child);
            Assert.AreNotEqual(independent, child);
            var kept = runtime.Header(parent);
            var removed = runtime.Header(child);
            Assert.AreEqual(7, kept.ActiveVoxelCount);
            Assert.AreEqual(8, removed.ActiveVoxelCount);
            Assert.AreNotEqual(damaged.ShapeRevision, kept.ShapeRevision);
            Assert.IsFalse(removed.HasFlag(VoxelVolumeFlags.IsAnchored));
            Assert.AreEqual(original.ArenaMacroOffset, kept.ArenaMacroOffset);
            Assert.AreNotEqual(kept.ArenaMacroOffset, removed.ArenaMacroOffset);
            Assert.AreEqual(anchorBrick, runtime.Brick(parent, 0));

            runtime.Settle(parent, child);
            Assert.AreEqual(1, runtime.History(parent).Length);
            Assert.AreEqual(kept.ArenaMacroOffset, runtime.History(parent)[0].MacroSlot);
            Assert.AreEqual(0f, runtime.History(parent)[0].Ratio);
            Assert.AreEqual(float3.zero, runtime.History(parent)[0].Displacement);
            Assert.AreEqual(0, runtime.History(child).Length);
            Assert.AreEqual(independentHeader.ShapeRevision, runtime.Header(independent).ShapeRevision);
            Assert.AreEqual(independentHeader.ArenaMacroOffset, runtime.Header(independent).ArenaMacroOffset);
            Assert.AreEqual(independentBrick, runtime.Brick(independent, 1));
            AssertSameResponse(independentStress, runtime.History(independent)[1]);
            Assert.AreEqual(4, runtime.Arena.LiveBrickCount, "Exactly 1 + 1 + 2 occupied bricks remain.");
        }

        [Test]
        public void ReusedEntityIndexMacroSlotsAndBrickHandlesStartCold()
        {
            using var runtime = new StressWorld();
            using var reference = new StressWorld();
            var e = runtime.Column(VoxelMaterialIds.Glass);
            runtime.Settle(e);
            var original = runtime.Header(e);
            var originalResult = runtime.History(e)[1];
            Assert.Greater(originalResult.Ratio, 0.1f);
            uint baseHandle = runtime.Brick(e, 0);
            uint topHandle = runtime.Brick(e, 1);

            runtime.Remove(e);
            Assert.IsFalse(runtime.Em.Exists(e));
            Assert.AreEqual(0, runtime.Arena.LiveBrickCount);

            // In the arena free list the last handle freed is reused first.
            var next = runtime.Column(VoxelMaterialIds.SteelRebar, allocateTopFirst: true);
            Assert.AreEqual(e.Index, next.Index, "Exercise reuse, not merely allocation of another identity.");
            Assert.AreNotEqual(e.Version, next.Version);
            Assert.AreEqual(original.ArenaMacroOffset, runtime.Header(next).ArenaMacroOffset);
            Assert.AreEqual(baseHandle, runtime.Brick(next, 0));
            Assert.AreEqual(topHandle, runtime.Brick(next, 1));
            Assert.AreEqual(0, runtime.History(next).Length);

            var expected = reference.Column(VoxelMaterialIds.SteelRebar);
            reference.Tick();
            runtime.Tick();
            Assert.AreEqual(2, runtime.History(next).Length);
            AssertSameResponse(reference.History(expected)[1], runtime.History(next)[1]);
            Assert.AreNotEqual(originalResult.Ratio, runtime.History(next)[1].Ratio);
            Assert.IsTrue(runtime.QueuesEmpty);
        }


        [Test]
        public void FiniteExtremeWeightsAndWarmSeedsCannotMakeAnOverloadNonFinite()
        {
            using var fixture = new GraphFixture();
            var h = fixture.Volume(new int3(1, 9, 1));
            fixture.Set(h, new int3(0, 7, 0), VoxelMaterialIds.BedrockAnchor);
            fixture.Set(h, new int3(0, 8, 0), VoxelMaterialIds.Glass);
            fixture.Build(h);
            Assert.AreEqual(1, fixture.Seams.Length);

            using var cold = new Solution(2, 1);
            using var warm = new Solution(2, 1);
            cold.Solve(fixture, 64);
            Near(-25f, cold.Seams[0].NormalForce);
            var seed = new float3(float.MaxValue, -float.MaxValue, float.MaxValue);
            var transient = MacroStressSolverJob.Evaluate(fixture.Seams[0], seed);
            AssertFiniteOverload(transient); // Squaring the ordinary force vector in float would overflow.
            warm.Seed(1, seed);
            warm.Solve(fixture, 96);
            VectorNear(cold.Displacement[1], warm.Displacement[1]);
            Near(cold.Seams[0].NormalForce, warm.Seams[0].NormalForce);
            Near(cold.Seams[0].Ratio, warm.Seams[0].Ratio);

            // Deliberately outside authoring limits; these legal numeric inputs exercise saturation.
            h.VoxelSize = 1e20f;
            fixture.Build(h);
            Assert.AreEqual(1, fixture.Seams.Length);
            Assert.IsTrue(math.isfinite(fixture.Nodes[1].Mass));
            Assert.Greater(fixture.Nodes[1].Mass, 1e30f);
            Assert.IsTrue(math.isfinite(fixture.Seams[0].CompressionLimit),
                "A finite glass capacity must not be mistaken for an unbreakable limit.");
            Assert.Greater(fixture.Seams[0].CompressionLimit, 1e30f);
            warm.Seed(1, seed);
            warm.Solve(fixture, 96);
            Assert.IsTrue(warm.Nodes[1].Supported);
            Assert.IsTrue(math.all(math.isfinite(warm.Displacement[1])));
            Assert.IsTrue(math.isfinite(warm.Nodes[1].PeakRatio));
            AssertFiniteOverload(warm.Seams[0]);
        }

        static void AssertFiniteOverload(in MacroStressSeamResult result)
        {
            Assert.IsTrue(math.isfinite(result.NormalForce));
            Assert.IsTrue(math.isfinite(result.ShearForce));
            Assert.IsTrue(math.isfinite(result.Ratio));
            Assert.Less(result.NormalForce, 0f);
            Assert.IsTrue(result.Overloaded);
        }

        [Test]
        public void StillDirtyColliderDoesNotRestartAnUnchangedStressSolve()
        {
            using var runtime = new StressWorld();
            var e = runtime.Column();
            runtime.Em.SetComponentEnabled<VoxelColliderDirty>(e, true);
            runtime.Tick();
            var before = runtime.Header(e);
            int firstAge = runtime.History(e)[0].Age;
            Assert.AreEqual(1, firstAge);
            Assert.IsTrue(runtime.Em.IsComponentEnabled<VoxelStressDirty>(e));

            runtime.Tick(); // The collider consumer has not run at all.
            Assert.Greater(runtime.History(e)[0].Age, firstAge);
            Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelStressDirty>(e));
            Assert.IsTrue(runtime.Em.IsComponentEnabled<VoxelColliderDirty>(e));
            Assert.AreEqual(before.ShapeRevision, runtime.Header(e).ShapeRevision);
            Near(8f * 2.4f * 9.81f / 22000f, runtime.History(e)[1].Ratio);
        }

        [Test]
        public void ImmutablePaletteReplacementWakesCooledVolumesWithoutAWrite()
        {
            var definitions = VoxelMaterialPalette.CreateDefaultDefinitions();
            float ordinaryDensity = definitions[VoxelMaterialIds.Concrete].Density;
            definitions[VoxelMaterialIds.Concrete].Density *= 2f;
            using var doubled = VoxelMaterialPalette.CreateBlob(definitions, Allocator.Persistent);
            using var runtime = new StressWorld();
            var e = runtime.Column();
            runtime.Settle(e);
            var before = runtime.Header(e);
            var baseline = runtime.History(e)[1];
            using var paletteQuery = runtime.Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelMaterialTable>());
            var holder = paletteQuery.GetSingletonEntity();
            var original = runtime.Em.GetComponentData<VoxelMaterialTable>(holder);
            Assert.AreNotEqual(original.Table, doubled);

            runtime.Em.SetComponentData(holder, new VoxelMaterialTable { Table = doubled });
            Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelStressDirty>(e));
            runtime.Settle(e);
            Near(2f * baseline.Ratio, runtime.History(e)[1].Ratio);
            VectorNear(2f * baseline.Displacement, runtime.History(e)[1].Displacement);
            Assert.AreEqual(before.ShapeRevision, runtime.Header(e).ShapeRevision);
            Assert.AreEqual(ordinaryDensity, original.Table.Value.Materials[VoxelMaterialIds.Concrete].Density);
            Assert.AreEqual(2f * ordinaryDensity, doubled.Value.Materials[VoxelMaterialIds.Concrete].Density);

            runtime.Em.SetComponentData(holder, original);
            runtime.Settle(e);
            AssertSameResponse(baseline, runtime.History(e)[1]);
            Assert.IsTrue(runtime.QueuesEmpty);
        }

        static void AssertSameResponse(in VoxelBrickStress expected, in VoxelBrickStress actual)
        {
            Assert.IsTrue(math.isfinite(actual.Ratio) && math.all(math.isfinite(actual.Displacement)));
            Assert.AreEqual(expected.Ratio, actual.Ratio);
            Assert.AreEqual(expected.Displacement, actual.Displacement);
        }

        static void Near(float expected, float actual, float tolerance = 0.0001f)
        {
            Assert.IsTrue(math.isfinite(actual));
            Assert.That(actual, Is.EqualTo(expected).Within(tolerance));
        }

        static void VectorNear(float3 expected, float3 actual)
        {
            Near(expected.x, actual.x, 0.000001f);
            Near(expected.y, actual.y, 0.000001f);
            Near(expected.z, actual.z, 0.000001f);
        }

        sealed class GraphFixture : IDisposable
        {
            VoxelArena Arena = VoxelArena.Create(32, 32, Allocator.Persistent);
            BlobAssetReference<VoxelMaterialTableBlob> Palette = VoxelMaterialPalette.CreateDefaultBlob(Allocator.Persistent);
            public NativeList<MacroStressNode> Nodes = new NativeList<MacroStressNode>(Allocator.TempJob);
            public NativeList<MacroStressSeam> Seams = new NativeList<MacroStressSeam>(Allocator.TempJob);

            public VoxelVolumeHeader Volume(int3 dims)
            {
                int3 bricks = (dims + 7) >> 3;
                return new VoxelVolumeHeader
                {
                    ArenaMacroOffset = Arena.AllocateVolume(bricks),
                    BrickDims = bricks,
                    VoxelDims = dims,
                    MacroCapacity = bricks.x * bricks.y * bricks.z,
                    VoxelSize = 0.1f,
                };
            }

            public void Set(in VoxelVolumeHeader h, int3 cell, byte material) =>
                Arena.SetVoxel(h.ArenaMacroOffset, h.BrickDims, cell, material);

            public void Build(in VoxelVolumeHeader h) => MacroStressGraph.Build(Arena, h, Palette, Nodes, Seams);

            public void Dispose()
            {
                Seams.Dispose();
                Nodes.Dispose();
                Palette.Dispose();
                Arena.Dispose();
            }
        }

        sealed class Solution : IDisposable
        {
            public NativeArray<float3> Displacement;
            public NativeArray<MacroStressNodeResult> Nodes;
            public NativeArray<MacroStressSeamResult> Seams;

            public Solution(int nodes, int seams)
            {
                Displacement = new NativeArray<float3>(nodes, Allocator.TempJob);
                Nodes = new NativeArray<MacroStressNodeResult>(nodes, Allocator.TempJob);
                Seams = new NativeArray<MacroStressSeamResult>(seams, Allocator.TempJob);
            }

            public void Seed(int index, float3 value) => Displacement[index] = value;

            public void Solve(GraphFixture graph, int iterations) => new MacroStressSolverJob
            {
                Nodes = graph.Nodes.AsArray(),
                Seams = graph.Seams.AsArray(),
                Gravity = new float3(0, -10, 0),
                Iterations = iterations,
                Relaxation = 0.9f,
                Displacements = Displacement,
                NodeResults = Nodes,
                SeamResults = Seams,
            }.Run();

            public void Dispose()
            {
                Seams.Dispose();
                Nodes.Dispose();
                Displacement.Dispose();
            }
        }

        sealed class StressWorld : IDisposable
        {
            readonly World World = new World("F01/F02 isolated stress");
            readonly SystemHandle Damage;
            readonly SystemHandle Stress;
            readonly SystemHandle Island;
            readonly SystemHandle Cleanup;
            readonly Entity Stream;

            public StressWorld()
            {
                World.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
                Damage = World.GetOrCreateSystem<VoxelDamageSystem>();
                Stress = World.GetOrCreateSystem<MacroStressSystem>();
                Island = World.GetOrCreateSystem<IslandExtractionSystem>();
                Cleanup = World.GetOrCreateSystem<VoxelVolumeCleanupSystem>();
                using var query = Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelDamageCommand>());
                Stream = query.GetSingletonEntity();
            }

            public EntityManager Em => World.EntityManager;
            public VoxelArena Arena => VoxelVolumeFactory.GetArena(Em);
            public DynamicBuffer<VoxelDamageCommand> Commands => Em.GetBuffer<VoxelDamageCommand>(Stream);
            public bool QueuesEmpty => Commands.IsEmpty && Em.GetBuffer<VoxelSeamCut>(Stream, true).IsEmpty;
            public VoxelVolumeHeader Header(Entity entity) => Em.GetComponentData<VoxelVolumeHeader>(entity);
            public DynamicBuffer<VoxelBrickStress> History(Entity entity) => Em.GetBuffer<VoxelBrickStress>(entity);

            public Entity Column(byte seamMaterial = VoxelMaterialIds.Concrete, bool allocateTopFirst = false,
                                 VoxelVolumeFlags flags = VoxelVolumeFlags.IsAnchored)
            {
                var dims = new int3(1, 16, 1);
                var entity = VoxelVolumeFactory.CreateVolume(Em, dims, 0.1f, flags,
                    float3.zero, quaternion.identity, float3.zero);
                var writer = VoxelVolumeFactory.BeginWrite(Em, entity);
                if (allocateTopFirst)
                    writer.Set(new int3(0, 8, 0), seamMaterial);
                writer.FillBox(int3.zero, dims, VoxelMaterialIds.Concrete);
                writer.Set(new int3(0, 8, 0), seamMaterial);
                writer.End();
                Em.SetComponentEnabled<VoxelColliderDirty>(entity, false);
                Em.SetComponentEnabled<VoxelGpuDirty>(entity, false);
                return entity;
            }

            public uint Brick(Entity entity, int y)
            {
                var h = Header(entity);
                return Arena.GetBrickHandle(h.ArenaMacroOffset, h.BrickDims, new int3(0, y, 0));
            }

            public void Strike(Entity entity, int3 cell, float magnitude)
            {
                var center = ((float3)cell + 0.5f) * Header(entity).VoxelSize;
                Commands.Add(VoxelDamageCommand.Obb(entity, center, new float3(0.028f), quaternion.identity, magnitude));
                Damage.Update(World.Unmanaged);
            }

            public void Tick() => Stress.Update(World.Unmanaged);
            public void Extract() => Island.Update(World.Unmanaged);

            public void Remove(Entity entity)
            {
                Em.DestroyEntity(entity);
                Cleanup.Update(World.Unmanaged);
            }

            public void Settle(params Entity[] entities)
            {
                const int cap = 40; // Allow multiple budget slices, but a resting fixture must eventually go cold.
                for (int tick = 0; tick < cap; tick++)
                {
                    Tick();
                    bool dirty = false;
                    for (int i = 0; i < entities.Length; i++)
                        dirty |= Em.IsComponentEnabled<VoxelStressDirty>(entities[i]);
                    if (!dirty)
                        return;
                }
                Assert.Fail("Stress did not settle within " + cap + " updates.");
            }

            public void Dispose() => World.Dispose();
        }
    }
}

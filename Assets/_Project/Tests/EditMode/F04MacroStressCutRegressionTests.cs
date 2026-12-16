using System;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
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
    public class F04MacroStressCutRegressionTests
    {
        static readonly int3 Below = new int3(0, 7, 0);
        static readonly int3 Above = new int3(0, 8, 0);

        [Test]
        public void OneSupportLossTriggersOneRealSeamThenExtractionAndRest()
        {
            using var runtime = new Fixture();
            var bridge = runtime.RaisedTwoSupportBridge();
            // Spatially overlap another supported volume to prove Entity targeting, not a lucky spatial miss.
            var neighbor = runtime.StableColumn();
            for (int i = 0; i < 24; i++) runtime.Frame();

            var intact = runtime.Header(bridge);
            var neighborInitial = runtime.Header(neighbor);
            var neighborHistory = runtime.History(neighbor)[1];
            Assert.AreEqual(28, intact.ActiveVoxelCount);
            Assert.That(runtime.Peak(bridge), Is.EqualTo(.7382f).Within(.03f));
            Assert.IsTrue(runtime.Pending.IsEmpty);
            Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelStressDirty>(bridge));

            var right = new int3(16, 8, 0);
            var left = new int3(7, 8, 0);
            runtime.Tool(bridge, right);
            runtime.Consume();
            Assert.AreEqual(27, runtime.Header(bridge).ActiveVoxelCount);
            Assert.AreEqual(VoxelMaterialIds.Air, runtime.Material(bridge, right));
            Assert.AreEqual(VoxelMaterialIds.Glass, runtime.Material(bridge, left));
            runtime.AssertExactRemoval(1);

            var plan = runtime.AwaitOnlyCut(bridge);
            Assert.AreEqual(1, plan.CellCount);
            Assert.AreEqual(new int3(0, 1, 0), plan.BrickA);
            Assert.AreEqual(BrickFace.PosX, plan.Face);
            Assert.AreEqual(1UL, plan.ContactMask);
            Assert.AreEqual(1UL, plan.CutA, "The weaker glass is on the support side of this contact.");
            Assert.AreEqual(0UL, plan.CutB);
            Assert.AreEqual(runtime.Header(bridge).ShapeRevision, plan.Inputs.ShapeRevision);

            var armed = runtime.Header(bridge);
            runtime.Consume();
            Assert.AreEqual(26, runtime.Header(bridge).ActiveVoxelCount);
            Assert.AreNotEqual(armed.ShapeRevision, runtime.Header(bridge).ShapeRevision);
            Assert.IsTrue(runtime.Pending.IsEmpty);
            Assert.AreEqual(VoxelMaterialIds.Air, runtime.Material(bridge, left));
            Assert.AreEqual(VoxelMaterialIds.SoftWood, runtime.Material(bridge, new int3(8, 8, 0)));
            Assert.IsTrue(runtime.Em.IsComponentEnabled<VoxelIntegrityDirty>(bridge));
            runtime.AssertExactRemoval(1);
            runtime.Split();

            Assert.AreEqual(16, runtime.Header(bridge).ActiveVoxelCount);
            var child = runtime.SingleDebris();
            Assert.AreEqual(10, runtime.Header(child).ActiveVoxelCount);
            Assert.AreNotEqual(bridge, child);
            Assert.IsFalse(runtime.Header(child).HasFlag(VoxelVolumeFlags.IsAnchored));

            var quietShape = runtime.Header(bridge).ShapeRevision;
            var childShape = runtime.Header(child).ShapeRevision;
            for (int i = 0; i < 32; i++)
            {
                runtime.Frame();
                Assert.IsTrue(runtime.Pending.IsEmpty);
                Assert.IsTrue(runtime.Ordinary.IsEmpty);
                Assert.IsTrue(runtime.Cues.IsEmpty);
                Assert.IsTrue(runtime.Particles.IsEmpty);
                Assert.AreEqual(16, runtime.Header(bridge).ActiveVoxelCount);
                Assert.AreEqual(10, runtime.Header(child).ActiveVoxelCount);
            }

            Assert.AreEqual(quietShape, runtime.Header(bridge).ShapeRevision);
            Assert.AreEqual(childShape, runtime.Header(child).ShapeRevision);
            Assert.AreEqual(child, runtime.SingleDebris());
            Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelStressDirty>(bridge));
            Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelIntegrityDirty>(bridge));
            Assert.AreEqual(0f, runtime.Peak(bridge));
            Assert.AreEqual(0, runtime.History(child).Length);
            Assert.AreEqual(neighborInitial.ShapeRevision, runtime.Header(neighbor).ShapeRevision);
            Assert.AreEqual(neighborInitial.ActiveVoxelCount, runtime.Header(neighbor).ActiveVoxelCount);
            Assert.AreEqual(neighborHistory.Ratio, runtime.History(neighbor)[1].Ratio);
            Assert.AreEqual(neighborHistory.Displacement, runtime.History(neighbor)[1].Displacement);
            Assert.AreEqual(0, runtime.Wear(neighbor, Above));
        }

        [TestCase("material")]
        [TestCase("additional-support")]
        public void StaleCutDoesNotChangeAReinforcedVolume(string change)
        {
            using var runtime = new Fixture();
            var e = runtime.WeakPillar();
            var pending = runtime.AwaitOnlyCut(e);
            var existing = runtime.Header(e);
            uint hA = runtime.Brick(e, int3.zero);
            uint hB = runtime.Brick(e, new int3(0, 1, 0));

            var write = VoxelVolumeFactory.BeginWrite(runtime.Em, e);
            if (change == "material")
            {
                write.Set(Below, VoxelMaterialIds.SteelRebar);
                write.Set(Above, VoxelMaterialIds.SteelRebar);
            }
            else
            {
                // The old pair remains intact. A newly-supported second column changes the load path.
                write.FillBox(new int3(7, 0, 0), new int3(8, 8, 1), VoxelMaterialIds.Concrete);
            }
            write.End();
            var edited = runtime.Header(e);
            Assert.AreNotEqual(pending.Inputs.ShapeRevision, edited.ShapeRevision);
            Assert.AreEqual(hA, runtime.Brick(e, int3.zero));
            Assert.AreEqual(hB, runtime.Brick(e, new int3(0, 1, 0)));
            Assert.AreEqual(existing.ActiveVoxelCount + (change == "material" ? 0 : 8), edited.ActiveVoxelCount);
            byte a = runtime.Material(e, Below);
            byte b = runtime.Material(e, Above);

            runtime.Consume();
            runtime.AssertNoAppliedCut(e, edited);
            Assert.AreEqual(a, runtime.Material(e, Below));
            Assert.AreEqual(b, runtime.Material(e, Above));
            Assert.AreEqual(0, runtime.Wear(e, Above));
            for (int i = 0; i < 24; i++) runtime.Frame();
            Assert.AreEqual(edited.ActiveVoxelCount, runtime.Header(e).ActiveVoxelCount);
            Assert.AreEqual(edited.ShapeRevision, runtime.Header(e).ShapeRevision);
            Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelStressDirty>(e));
            Assert.Less(runtime.Peak(e), 1f);
            Assert.IsTrue(runtime.Pending.IsEmpty);
        }

        [Test]
        public void OrdinaryDamageInTheSameConsumeStepInvalidatesAnOtherwiseLivePair()
        {
            using var runtime = new Fixture();
            var e = runtime.WeakPillar();
            var stale = runtime.AwaitOnlyCut(e);
            var h = runtime.Header(e);
            Assert.AreEqual(h.ShapeRevision, stale.Inputs.ShapeRevision);

            // This hit arrives after the stress plan was queued, but removes the only floor support first.
            runtime.Tool(e, int3.zero);
            runtime.Consume();
            Assert.IsTrue(runtime.Pending.IsEmpty);
            Assert.IsTrue(runtime.Ordinary.IsEmpty);
            Assert.AreEqual(h.ActiveVoxelCount - 1, runtime.Header(e).ActiveVoxelCount);
            Assert.AreNotEqual(h.ShapeRevision, runtime.Header(e).ShapeRevision);
            Assert.AreEqual(VoxelMaterialIds.Air, runtime.Material(e, int3.zero));
            Assert.AreEqual(VoxelMaterialIds.Glass, runtime.Material(e, Below));
            Assert.AreEqual(VoxelMaterialIds.Glass, runtime.Material(e, Above));
            Assert.AreEqual(0, runtime.Wear(e, Above));
            runtime.AssertExactRemoval(1);

            runtime.Solve();
            Assert.IsTrue(runtime.Pending.IsEmpty);
            Assert.AreEqual(0f, runtime.Peak(e));
            Assert.IsTrue(runtime.Em.IsComponentEnabled<VoxelIntegrityDirty>(e));
        }

        [Test]
        public void RestoringAnAnchorPolicyDoesNotResurrectAnEarlierPlan()
        {
            using var runtime = new Fixture();
            var e = runtime.WeakPillar();
            var pending = runtime.AwaitOnlyCut(e);
            var initial = runtime.Header(e);
            VoxelVolumeFactory.SetAnchored(runtime.Em, e, false);
            Assert.IsFalse(runtime.Header(e).HasFlag(VoxelVolumeFlags.IsAnchored));
            VoxelVolumeFactory.SetAnchored(runtime.Em, e, true);
            var restored = runtime.Header(e);
            Assert.AreEqual(initial.Flags, restored.Flags);
            Assert.AreEqual(initial.ShapeRevision, restored.ShapeRevision);
            Assert.AreNotEqual(initial.AnchorRevision, restored.AnchorRevision);
            Assert.AreNotEqual(pending.Inputs.AnchorRevision, restored.AnchorRevision);

            runtime.Consume();
            runtime.AssertNoAppliedCut(e, restored);
            Assert.AreEqual(VoxelMaterialIds.Glass, runtime.Material(e, Above));
            var fresh = runtime.AwaitOnlyCut(e);
            Assert.AreEqual(restored.AnchorRevision, fresh.Inputs.AnchorRevision);
            runtime.Consume();
            Assert.AreEqual(restored.ActiveVoxelCount - 1, runtime.Header(e).ActiveVoxelCount);
            Assert.AreEqual(VoxelMaterialIds.Air, runtime.Material(e, Above));
            runtime.AssertExactRemoval(1);
        }

        [TestCase("tilt")]
        [TestCase("scale")]
        public void GravityOrMetricChangeRejectsThePendingPlanEvenAtTheSameWorldCell(string change)
        {
            using var runtime = new Fixture();
            var e = runtime.WeakPillar();
            runtime.AwaitOnlyCut(e);
            var before = runtime.Header(e);
            var t = runtime.Em.GetComponentData<LocalTransform>(e);
            float3 local = ((float3)Above + .5f) * before.VoxelSize;
            var pivot = t.TransformPoint(local);
            if (change == "tilt") t.Rotation = quaternion.RotateZ(math.PI * .5f);
            else t.Scale = 2f;
            t.Position = pivot - math.rotate(t.Rotation, local * t.Scale);
            runtime.Em.SetComponentData(e, t);
            Assert.That(math.distance(pivot, runtime.Center(e, Above)), Is.LessThan(.00001f));

            runtime.Consume();
            runtime.AssertNoAppliedCut(e, before);
            Assert.AreEqual(VoxelMaterialIds.Glass, runtime.Material(e, Above));
            Assert.AreEqual(0, runtime.Wear(e, Above));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MotionThatPreservesLoadStillCutsTheExactLocalCellAndUsesCurrentWorldFx(bool yaw)
        {
            using var runtime = new Fixture();
            var e = runtime.WeakPillar();
            var plan = runtime.AwaitOnlyCut(e);
            var initial = runtime.Header(e);
            var originalCenter = runtime.Center(e, Above);
            var t = runtime.Em.GetComponentData<LocalTransform>(e);
            t.Position += new float3(0f, initial.VoxelSize, 0f);
            if (yaw) t.Rotation = quaternion.RotateY(math.PI * .5f);
            runtime.Em.SetComponentData(e, t);
            var now = runtime.Center(e, Above);
            Assert.That(math.distance(now, originalCenter), Is.GreaterThan(.05f));

            runtime.Consume();
            Assert.AreEqual(initial.ActiveVoxelCount - 1, runtime.Header(e).ActiveVoxelCount);
            Assert.AreEqual(VoxelMaterialIds.Air, runtime.Material(e, Above));
            Assert.AreEqual(VoxelMaterialIds.Glass, runtime.Material(e, Below));
            Assert.AreEqual(VoxelMaterialIds.Concrete, runtime.Material(e, new int3(0, 9, 0)));
            runtime.AssertExactRemoval(1);
            Assert.That(math.distance(now, runtime.Cues[0].Position), Is.LessThan(.00002f));
            Assert.That(math.distance(now, runtime.Particles[0].Position), Is.LessThan(.00002f));
            Assert.IsTrue(runtime.Pending.IsEmpty);

            var after = runtime.Header(e);
            runtime.Pending.Add(plan); // Replay must not cut anything else or emit a second effect.
            runtime.Consume();
            runtime.AssertNoAppliedCut(e, after);
        }

        [Test]
        public void NewEntityVersionCannotConsumeALiveLookingPlanForTheOldIndex()
        {
            using var runtime = new Fixture();
            var original = runtime.WeakPillar();
            var plan = runtime.AwaitOnlyCut(original);
            var h = runtime.Header(original);
            uint low = runtime.Brick(original, int3.zero);
            uint high = runtime.Brick(original, new int3(0, 1, 0));
            runtime.Remove(original);
            Assert.IsFalse(runtime.Em.Exists(original));
            Assert.AreEqual(0, runtime.Arena.LiveBrickCount);

            // Allocate the top first so LIFO brick reuse returns both handles to the same macro slots.
            var replacement = runtime.WeakPillar(true);
            var next = runtime.Header(replacement);
            Assert.AreEqual(original.Index, replacement.Index);
            Assert.AreNotEqual(original.Version, replacement.Version);
            Assert.AreEqual(h.ShapeRevision, next.ShapeRevision);
            Assert.AreEqual(h.AnchorRevision, next.AnchorRevision);
            Assert.AreEqual(h.ArenaMacroOffset, next.ArenaMacroOffset);
            Assert.AreEqual(low, runtime.Brick(replacement, int3.zero));
            Assert.AreEqual(high, runtime.Brick(replacement, new int3(0, 1, 0)));
            Assert.AreEqual(original, plan.Target);

            runtime.Consume();
            runtime.AssertNoAppliedCut(replacement, next);
            Assert.AreEqual(VoxelMaterialIds.Glass, runtime.Material(replacement, Above));
            Assert.AreEqual(replacement, runtime.AwaitOnlyCut(replacement).Target);
            runtime.Consume();
            Assert.AreEqual(next.ActiveVoxelCount - 1, runtime.Header(replacement).ActiveVoxelCount);
            runtime.AssertExactRemoval(1);
        }

        [TestCase("overlap")]
        [TestCase("phantom-pair")]
        [TestCase("wrong-face")]
        public void MalformedPlanRejectsTheEntireBatchEvenIfOneRequestedCellWasValid(string defect)
        {
            using var runtime = new Fixture();
            var e = runtime.WeakPillar();
            var plan = runtime.AwaitOnlyCut(e);
            var original = runtime.Header(e);
            Assert.AreEqual(0UL, plan.CutA);
            Assert.AreEqual(1UL, plan.CutB);
            if (defect == "overlap") plan.CutA = plan.CutB;
            if (defect == "phantom-pair")
            {
                plan.ContactMask |= 1UL << 63;
                plan.CutB |= 1UL << 63;
                // A real non-contact concrete cell exists at this position on the upper brick.
                Assert.AreEqual(VoxelMaterialIds.Concrete, runtime.Material(e, new int3(7, 8, 7)));
            }
            if (defect == "wrong-face") plan.Face = BrickFace.NegY;
            var buffer = runtime.Pending;
            buffer[0] = plan;
            runtime.Consume();
            runtime.AssertNoAppliedCut(e, original);
            Assert.AreEqual(VoxelMaterialIds.Glass, runtime.Material(e, Above));
            Assert.AreEqual(VoxelMaterialIds.Glass, runtime.Material(e, Below));
            Assert.AreEqual(0, runtime.Wear(e, Above));
        }

        [Test]
        public void ChangingTheMaterialTableRejectsOldFailureWithoutEditingTheVoxels()
        {
            var definitions = VoxelMaterialPalette.CreateDefaultDefinitions();
            definitions[VoxelMaterialIds.Glass].CompressiveLimit = 95000f;
            using var stronger = VoxelMaterialPalette.CreateBlob(definitions, Allocator.Persistent);
            using var runtime = new Fixture();
            var e = runtime.WeakPillar();
            runtime.AwaitOnlyCut(e);
            var original = runtime.Header(e);
            using var query = runtime.Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelMaterialTable>());
            var owner = query.GetSingletonEntity();
            var baseTable = runtime.Em.GetComponentData<VoxelMaterialTable>(owner);
            runtime.Em.SetComponentData(owner, new VoxelMaterialTable { Table = stronger });

            runtime.Consume();
            runtime.AssertNoAppliedCut(e, original);
            Assert.AreEqual(VoxelMaterialIds.Glass, runtime.Material(e, Above));
            for (int i = 0; i < 24; i++) runtime.Frame();
            Assert.IsTrue(runtime.Pending.IsEmpty);
            Assert.Less(runtime.Peak(e), 1f);
            Assert.AreEqual(original.ActiveVoxelCount, runtime.Header(e).ActiveVoxelCount);

            runtime.Em.SetComponentData(owner, baseTable);
            var fresh = runtime.AwaitOnlyCut(e);
            Assert.AreEqual(baseTable.Table, fresh.Inputs.Palette);
            runtime.Consume();
            Assert.AreEqual(original.ActiveVoxelCount - 1, runtime.Header(e).ActiveVoxelCount);
            runtime.AssertExactRemoval(1);
        }

        [Test]
        public void SixDenseSeamsRespectTheGlobalPendingCellCapAndEveryTargetEventuallyDrains()
        {
            const int limit = 256, perSeam = 64;
            using var runtime = new Fixture();
            var targets = new Entity[6];
            var initial = new Dictionary<Entity, VoxelVolumeHeader>();
            for (int i = 0; i < targets.Length; i++)
            {
                targets[i] = runtime.DenseShearSeam(new float3(3 * i, 0f, 0f));
                initial.Add(targets[i], runtime.Header(targets[i]));
            }

            // Delay the one real consumer. Even over many solver slices, the queue must not exceed
            // its global cap or emit a second plan for a volume that already owns a pending seam.
            for (int tick = 0; tick < 80 && runtime.Pending.Length < 4; tick++)
            {
                runtime.Solve();
                Assert.That(runtime.PendingCells(), Is.LessThanOrEqualTo(limit));
                runtime.AssertFullShearPlans();
            }
            Assert.AreEqual(limit, runtime.PendingCells(), "The fixture must actually hit, not just remain below, the cap.");
            for (int tick = 0; tick < 12; tick++)
            {
                runtime.Solve();
                Assert.AreEqual(limit, runtime.PendingCells());
                runtime.AssertFullShearPlans();
            }
            foreach (var entity in targets)
                Assert.AreEqual(initial[entity].ActiveVoxelCount, runtime.Header(entity).ActiveVoxelCount);

            var first = runtime.PlannedTargets();
            Assert.AreEqual(4, first.Count);
            runtime.Consume();
            runtime.AssertExactRemoval(4 * perSeam);
            Assert.IsTrue(runtime.Pending.IsEmpty);
            foreach (var entity in targets)
            {
                bool cut = first.Contains(entity);
                Assert.AreEqual(initial[entity].ActiveVoxelCount - (cut ? perSeam : 0), runtime.Header(entity).ActiveVoxelCount);
                Assert.AreEqual(cut ? VoxelMaterialIds.Air : VoxelMaterialIds.Glass, runtime.Material(entity, new int3(8, 8, 0)));
                Assert.AreEqual(VoxelMaterialIds.BedrockAnchor, runtime.Material(entity, new int3(7, 8, 0)));
            }

            for (int tick = 0; tick < 80 && runtime.Pending.Length < 2; tick++)
            {
                runtime.Solve();
                Assert.That(runtime.PendingCells(), Is.LessThanOrEqualTo(limit));
                runtime.AssertFullShearPlans();
            }
            Assert.AreEqual(2 * perSeam, runtime.PendingCells());
            foreach (var entity in runtime.PlannedTargets())
                Assert.IsFalse(first.Contains(entity));

            runtime.Consume();
            runtime.AssertExactRemoval(2 * perSeam);
            foreach (var entity in targets)
                Assert.AreEqual(initial[entity].ActiveVoxelCount - perSeam, runtime.Header(entity).ActiveVoxelCount);
            Assert.IsTrue(runtime.Pending.IsEmpty);

            for (int tick = 0; tick < 40; tick++)
            {
                runtime.Frame();
                Assert.IsTrue(runtime.Pending.IsEmpty);
            }
            using var q = runtime.Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelVolumeHeader>(),
                ComponentType.ReadOnly<DebrisBody>());
            using var children = q.ToEntityArray(Allocator.Temp);
            Assert.AreEqual(6, children.Length);
            foreach (var child in children)
                Assert.AreEqual(448, runtime.Header(child).ActiveVoxelCount);
            foreach (var entity in targets)
            {
                Assert.AreEqual(512, runtime.Header(entity).ActiveVoxelCount);
                Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelStressDirty>(entity));
                Assert.IsFalse(runtime.Em.IsComponentEnabled<VoxelIntegrityDirty>(entity));
            }
            Assert.IsTrue(runtime.Cues.IsEmpty);
            Assert.IsTrue(runtime.Particles.IsEmpty);
        }

        sealed class Fixture : IDisposable
        {
            readonly World World = new World("F04 isolated structural game loop");
            readonly SystemHandle Damage, Stress, Island, Cleanup;
            readonly Entity Stream;

            public Fixture()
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
            public DynamicBuffer<VoxelDamageCommand> Ordinary => Em.GetBuffer<VoxelDamageCommand>(Stream);
            public DynamicBuffer<VoxelSeamCut> Pending => Em.GetBuffer<VoxelSeamCut>(Stream);
            public DynamicBuffer<VoxelSurfaceCue> Cues => Em.GetBuffer<VoxelSurfaceCue>(Stream);
            public DynamicBuffer<MicroDebrisSpawn> Particles => Em.GetBuffer<MicroDebrisSpawn>(Stream);
            public VoxelVolumeHeader Header(Entity e) => Em.GetComponentData<VoxelVolumeHeader>(e);
            public DynamicBuffer<VoxelBrickStress> History(Entity e) => Em.GetBuffer<VoxelBrickStress>(e);

            Entity Create(int3 dims, float3 position = default) => VoxelVolumeFactory.CreateVolume(Em, dims, .1f,
                VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.AllowSplitting, position, quaternion.identity, float3.zero);

            public Entity WeakPillar(bool topFirst = false)
            {
                var entity = Create(new int3(8, 16, 8));
                var write = VoxelVolumeFactory.BeginWrite(Em, entity);
                if (topFirst) write.Set(Above, VoxelMaterialIds.Glass);
                write.FillBox(int3.zero, new int3(1, 8, 1), VoxelMaterialIds.Concrete);
                write.FillBox(Above, new int3(8, 16, 8), VoxelMaterialIds.Concrete);
                write.Set(Below, VoxelMaterialIds.Glass);
                write.Set(Above, VoxelMaterialIds.Glass);
                write.End();
                return entity;
            }

            public Entity StableColumn()
            {
                var dims = new int3(1, 16, 1);
                var entity = Create(dims);
                var write = VoxelVolumeFactory.BeginWrite(Em, entity);
                write.FillBox(int3.zero, dims, VoxelMaterialIds.Concrete);
                write.End();
                return entity;
            }

            public Entity RaisedTwoSupportBridge()
            {
                var entity = Create(new int3(24, 10, 1));
                var write = VoxelVolumeFactory.BeginWrite(Em, entity);
                write.FillBox(new int3(7, 0, 0), new int3(8, 8, 1), VoxelMaterialIds.Concrete);
                write.FillBox(new int3(16, 0, 0), new int3(17, 8, 1), VoxelMaterialIds.Concrete);
                write.Set(new int3(7, 8, 0), VoxelMaterialIds.Glass);
                write.Set(new int3(16, 8, 0), VoxelMaterialIds.Glass);
                write.FillBox(new int3(8, 8, 0), new int3(16, 9, 1), VoxelMaterialIds.SoftWood);
                write.Set(new int3(10, 9, 0), VoxelMaterialIds.SteelRebar);
                write.Set(new int3(11, 9, 0), VoxelMaterialIds.Concrete);
                write.End();
                return entity;
            }

            public Entity DenseShearSeam(float3 position)
            {
                var entity = Create(new int3(16, 16, 8), position);
                var write = VoxelVolumeFactory.BeginWrite(Em, entity);
                // Both are above floor level. Only the Bedrock material fixes the left brick.
                write.FillBox(new int3(0, 8, 0), new int3(8, 16, 8), VoxelMaterialIds.BedrockAnchor);
                write.FillBox(new int3(8, 8, 0), new int3(16, 16, 8), VoxelMaterialIds.Concrete);
                write.FillBox(new int3(8, 8, 0), new int3(9, 16, 8), VoxelMaterialIds.Glass);
                write.End();
                return entity;
            }

            public uint Brick(Entity e, int3 coord)
            {
                var h = Header(e);
                return Arena.GetBrickHandle(h.ArenaMacroOffset, h.BrickDims, coord);
            }

            public byte Material(Entity e, int3 cell)
            {
                var h = Header(e);
                return Arena.GetMaterial(h.ArenaMacroOffset, h.BrickDims, cell);
            }

            public byte Wear(Entity e, int3 cell)
            {
                uint id = Brick(e, cell >> 3);
                var arena = Arena;
                return id != VoxelArena.EmptyHandle && arena.HasDamage((int)id)
                    ? arena.GetOrCreateDamage((int)id).Get(VoxelBitMath.BitIndex(cell & 7)) : (byte)0;
            }

            public float Peak(Entity e)
            {
                float max = 0;
                var history = History(e);
                for (int i = 0; i < history.Length; i++)
                    max = math.max(max, history[i].Ratio);
                return max;
            }

            public float3 Center(Entity e, int3 cell)
            {
                var t = Em.GetComponentData<LocalTransform>(e);
                var origin = Em.GetComponentData<VoxelLocalBounds>(e).GridOriginOffset;
                return t.TransformPoint(origin + ((float3)cell + .5f) * Header(e).VoxelSize);
            }

            public void Tool(Entity e, int3 cell)
            {
                // The existing ordinary gameplay damage path, aimed at the center of one voxel.
                Ordinary.Add(VoxelDamageCommand.Obb(e, Center(e, cell), new float3(.027f), quaternion.identity, 10000f));
            }

            public void Consume() => Damage.Update(World.Unmanaged);

            public void Solve()
            {
                // Distinct synthetic simulation updates in an isolated World with no automatic clock.
                // Do not alter or bypass either the 2.5ms work scheduler inside the update or the structural cap.
                Em.SetComponentData(Stream, default(FrameBudgetScheduler));
                Stress.Update(World.Unmanaged);
            }

            public void Split() => Island.Update(World.Unmanaged);

            public void Frame()
            {
                Consume();
                Solve();
                Split();
            }

            public void Remove(Entity e)
            {
                Em.DestroyEntity(e);
                Cleanup.Update(World.Unmanaged);
            }

            public VoxelSeamCut AwaitOnlyCut(Entity target)
            {
                for (int tick = 0; tick < 64 && Pending.IsEmpty; tick++) Solve();
                Assert.AreEqual(1, Pending.Length);
                Assert.AreEqual(target, Pending[0].Target);
                return Pending[0];
            }

            public Entity SingleDebris()
            {
                using var q = Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelVolumeHeader>(),
                    ComponentType.ReadOnly<DebrisBody>());
                return q.GetSingletonEntity();
            }

            public int PendingCells()
            {
                int cells = 0;
                foreach (var plan in Pending) cells += plan.CellCount;
                return cells;
            }

            public HashSet<Entity> PlannedTargets()
            {
                var targets = new HashSet<Entity>();
                foreach (var plan in Pending)
                    Assert.IsTrue(targets.Add(plan.Target), "Only one outstanding seam may own a target.");
                return targets;
            }

            public void AssertFullShearPlans()
            {
                PlannedTargets();
                foreach (var plan in Pending)
                {
                    Assert.AreEqual(64, plan.CellCount);
                    Assert.AreEqual(BrickFace.PosX, plan.Face);
                    Assert.AreEqual(ulong.MaxValue, plan.ContactMask);
                    Assert.AreEqual(0UL, plan.CutA);
                    Assert.AreEqual(ulong.MaxValue, plan.CutB);
                }
            }

            public void AssertNoAppliedCut(Entity e, in VoxelVolumeHeader expected)
            {
                var h = Header(e);
                Assert.AreEqual(expected.ActiveVoxelCount, h.ActiveVoxelCount);
                Assert.AreEqual(expected.ShapeRevision, h.ShapeRevision);
                Assert.IsTrue(Pending.IsEmpty);
                Assert.IsTrue(Ordinary.IsEmpty);
                Assert.IsTrue(Cues.IsEmpty);
                Assert.IsTrue(Particles.IsEmpty);
            }

            public void AssertExactRemoval(int cells)
            {
                int reported = 0;
                foreach (var cue in Cues) reported += cue.Removed;
                Assert.AreEqual(cells, reported);
                Assert.AreEqual(cells, Particles.Length);
            }

            public void Dispose() => World.Dispose();
        }
    }
}

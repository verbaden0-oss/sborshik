using System;
using System.Globalization;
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
using VoxelTear.Gameplay;

namespace VoxelTear.Tests.EditMode
{
    public class F05StressScannerRegressionTests
    {
        static readonly int3 Low = new int3(0, 3, 0);
        static readonly int3 Mid = new int3(0, 12, 0);
        static readonly int3 High = new int3(0, 20, 0);

        [Test]
        public void RealAimUsesTheExactBrickAndDoesNotCarryThePreviousFocusToASiblingOrAMiss()
        {
            using var world = new Fixture();
            var e = world.Column();
            var sibling = world.Column(material: VoxelMaterialIds.SoftWood, at: new float3(.7f, 0, 0));
            world.Settle(e, sibling);

            // Top and middle are in different macro slots of the same OVV. The middle
            // supports sixteen cells; the top supports eight. A volume peak is not the answer to both aims.
            const float concrete = 8f * 2.4f * 9.81f / 22000f;
            const float wood = 8f * .6f * 9.81f / 2800f;
            var high = world.Aim(e, High);
            float topLoad = world.Expect(high, VoxelStressStatus.Current);
            Near(concrete, topLoad);
            StringAssert.Contains("< 1%", StressScannerHud.FormatLoad(VoxelStressStatus.Current, topLoad));
            Near(2f * concrete, world.Expect(world.Aim(e, Mid), VoxelStressStatus.Current));
            Assert.AreNotEqual(world.Slot(e, High), world.Slot(e, Mid));

            var other = world.Aim(sibling, High);
            Assert.AreEqual(VoxelMaterialIds.SoftWood, other.Material);
            Assert.AreNotEqual(world.Slot(e, High), world.Slot(sibling, High));
            Near(wood, world.Expect(other, VoxelStressStatus.Current));
            // Mode changes still use the same gameplay DDA focus, not a stored HUD value.
            world.Aim(sibling, High, DemolitionTool.Hammer);
            Near(concrete, world.Expect(world.Aim(e, High), VoxelStressStatus.Current));

            var miss = world.Miss();
            Assert.AreEqual(Entity.Null, miss.Entity);
            world.Expect(miss, VoxelStressStatus.None);
        }

        [Test]
        public void ValidSupportWithZeroLoadIsDifferentFromWaitingAndASolvedFloatingSibling()
        {
            using var world = new Fixture();
            var e = world.Make(new int3(1, 24, 1));
            var ground = int3.zero;
            var upper = new int3(0, 17, 0);
            var write = VoxelVolumeFactory.BeginWrite(world.Em, e);
            write.Set(ground, VoxelMaterialIds.Concrete);
            write.Set(upper, VoxelMaterialIds.Concrete);
            write.End();

            var anchoredHit = world.Aim(e, ground);
            var unsupportedHit = world.Aim(e, upper);
            world.Expect(anchoredHit, VoxelStressStatus.Awaiting);
            world.Expect(unsupportedHit, VoxelStressStatus.Awaiting);
            StringAssert.Contains("\u0440\u0430\u0441\u0447",
                StressScannerHud.FormatLoad(VoxelStressStatus.Awaiting, .79f).ToLowerInvariant());

            world.Settle(e);
            Assert.AreEqual(2, world.History(e).Length);
            Assert.IsTrue(world.History(e)[0].Supported);
            Assert.IsFalse(world.History(e)[1].Supported);
            float trueZero = world.Expect(world.Aim(e, ground), VoxelStressStatus.Current);
            Assert.AreEqual(0f, trueZero);
            var zeroText = StressScannerHud.FormatLoad(VoxelStressStatus.Current, trueZero);
            StringAssert.Contains("0", zeroText);
            Assert.IsTrue(HasPercent(zeroText));
            world.Expect(world.Aim(e, upper), VoxelStressStatus.Unsupported);
            world.Expect(e, new int3(0, 1, 0), VoxelStressStatus.None); // Air in a live anchored macro brick.
            world.Expect(e, new int3(0, 24, 0), VoxelStressStatus.None);
            world.Expect(e, new int3(-1, 0, 0), VoxelStressStatus.None);
        }

        [TestCase(VoxelVolumeFlags.None)]
        [TestCase(VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.IsStaticTerrain)]
        [TestCase(VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.NoCollider)]
        public void LooseTerrainAndVisualOnlyVoxelsNeverAdvertiseANumericLoad(VoxelVolumeFlags flags)
        {
            using var world = new Fixture();
            var e = world.Column(height: 16, flags: flags);
            world.Expect(world.Aim(e, Low), VoxelStressStatus.Unsupported);
            world.Settle(e);
            world.Expect(world.Aim(e, Mid), VoxelStressStatus.Unsupported);
            Assert.AreEqual(0, world.History(e).Length);
        }

        [TestCase("same-count-material")]
        [TestCase("ordinary-carving")]
        [TestCase("anchor-aba")]
        public void TheLiveStampRejectsOldRowsEvenWhenTheSchedulingFlagWasCleared(string change)
        {
            using var world = new Fixture();
            var e = world.Column(extraCell: true);
            world.Settle(e);
            float original = world.Expect(world.Aim(e, High), VoxelStressStatus.Current);
            var h = world.Header(e);
            var hit = new int3(1, 20, 0);
            var oldSlot = world.Handle(e, High);
            var history = world.History(e);
            var oldDisplayed = history[history.Length - 1];

            if (change == "same-count-material")
            {
                var write = VoxelVolumeFactory.BeginWrite(world.Em, e);
                write.Set(hit, VoxelMaterialIds.SteelRebar);
                write.End();
                Assert.AreEqual(h.ActiveVoxelCount, world.Header(e).ActiveVoxelCount);
            }
            else if (change == "ordinary-carving")
            {
                world.Carve(e, hit);
                Assert.AreEqual(h.ActiveVoxelCount - 1, world.Header(e).ActiveVoxelCount);
                world.Expect(e, hit, VoxelStressStatus.None);
            }
            else
            {
                VoxelVolumeFactory.SetAnchored(world.Em, e, false);
                world.Expect(world.Aim(e, High), VoxelStressStatus.Unsupported);
                VoxelVolumeFactory.SetAnchored(world.Em, e, true);
                Assert.AreEqual(h.Flags, world.Header(e).Flags);
                Assert.AreEqual(h.ShapeRevision, world.Header(e).ShapeRevision);
                Assert.AreNotEqual(h.AnchorRevision, world.Header(e).AnchorRevision);
            }

            if (change != "anchor-aba")
                Assert.AreNotEqual(h.ShapeRevision, world.Header(e).ShapeRevision);
            Assert.AreEqual(oldSlot, world.Handle(e, High));
            history = world.History(e);
            Assert.AreEqual(oldDisplayed.MacroSlot, history[history.Length - 1].MacroSlot);
            Assert.AreEqual(oldDisplayed.Ratio, history[history.Length - 1].Ratio);
            // A dirty bit is scheduling, not proof that a recorded ratio still belongs to today's inputs.
            world.Em.SetComponentEnabled<VoxelStressDirty>(e, false);
            world.Expect(world.Aim(e, High), VoxelStressStatus.Awaiting);

            world.Settle(e);
            float current = world.Expect(world.Aim(e, High), VoxelStressStatus.Current);
            if (change == "anchor-aba") Near(original, current);
            else if (change == "ordinary-carving") Assert.Less(current, original);
            else Assert.Greater(current, original);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LoadOnlyTiltOrScaleChangesTheCurrentResultWithoutDirtyingGeometry(bool scale)
        {
            using var world = new Fixture();
            var e = world.Column();
            var sibling = world.Column(at: new float3(4f, 0f, 0f));
            world.Settle(e, sibling);
            float old = world.Expect(world.Aim(e, High), VoxelStressStatus.Current);
            float unchanged = world.Expect(world.Aim(sibling, High), VoxelStressStatus.Current);
            var before = world.Header(e);
            uint low = world.Handle(e, Low), middle = world.Handle(e, Mid), high = world.Handle(e, High);
            int bricks = world.Arena.LiveBrickCount;
            int damage = world.Arena.LiveDamageCount;
            world.MarkGeometryPresented(e);
            world.MarkGeometryPresented(sibling);

            var t = world.Em.GetComponentData<LocalTransform>(e);
            if (scale) t.Scale = 2f;
            else t.Rotation = quaternion.RotateZ(math.PI / 2f);
            world.Em.SetComponentData(e, t);
            Assert.IsFalse(world.Em.IsComponentEnabled<VoxelStressDirty>(e),
                "The reader must validate the live pose before the watcher has run.");
            world.Expect(world.Aim(e, High), VoxelStressStatus.Awaiting);
            Near(unchanged, world.Expect(world.Aim(sibling, High), VoxelStressStatus.Current));

            world.Settle(e, sibling);
            float expected = scale ? 2f * old : 8f * 2.4f * 9.81f / 2400f;
            Near(expected, world.Expect(world.Aim(e, High), VoxelStressStatus.Current));
            Near(unchanged, world.Expect(world.Aim(sibling, High), VoxelStressStatus.Current));
            world.AssertGeometryUnchanged(e, before);
            world.AssertGeometryClean(sibling);
            Assert.AreEqual(low, world.Handle(e, Low));
            Assert.AreEqual(middle, world.Handle(e, Mid));
            Assert.AreEqual(high, world.Handle(e, High));
            Assert.AreEqual(bricks, world.Arena.LiveBrickCount);
            Assert.AreEqual(damage, world.Arena.LiveDamageCount);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TranslationAndYawWithoutALoadChangeKeepTheSameLiveAnswer(bool yaw)
        {
            using var world = new Fixture();
            var e = world.Column();
            world.Settle(e);
            var baseline = world.Expect(world.Aim(e, High), VoxelStressStatus.Current);
            var before = world.Header(e);
            world.MarkGeometryPresented(e);
            var t = world.Em.GetComponentData<LocalTransform>(e);
            t.Position = new float3(.5f, .3f, -.4f);
            if (yaw) t.Rotation = quaternion.RotateY(math.PI / 2f);
            world.Em.SetComponentData(e, t);

            Near(baseline, world.Expect(world.Aim(e, High), VoxelStressStatus.Current));
            world.Settle(e);
            Near(baseline, world.Expect(world.Aim(e, High), VoxelStressStatus.Current));
            world.AssertGeometryUnchanged(e, before);
        }

        [Test]
        public void LoadChangeBeforeTheDisabledUpdateIsNotLostWhenTheSolverResumes()
        {
            using var world = new Fixture();
            var e = world.Column();
            world.Settle(e);
            float old = world.Expect(world.Aim(e, High), VoxelStressStatus.Current);
            var header = world.Header(e);
            world.MarkGeometryPresented(e);

            uint beforeStop = world.LastSolverVersion;
            world.EnableSolver(false);
            var t = world.Em.GetComponentData<LocalTransform>(e);
            t.Rotation = quaternion.RotateZ(math.PI * .5f);
            world.Em.SetComponentData(e, t);
            Assert.IsFalse(world.Em.IsComponentEnabled<VoxelStressDirty>(e));
            world.Expect(world.Aim(e, High), VoxelStressStatus.Awaiting);

            // Unity advances LastSystemVersion through the first disabled update's stop callback.
            // This is the exact skipped-change boundary, not a pose change during a later idle frame.
            world.TickSolver();
            Assert.AreNotEqual(beforeStop, world.LastSolverVersion);
            Assert.IsFalse(world.Em.IsComponentEnabled<VoxelStressDirty>(e));
            world.Expect(world.Aim(e, High), VoxelStressStatus.Awaiting);

            world.EnableSolver(true);
            world.Settle(e);
            float fresh = world.Expect(world.Aim(e, High), VoxelStressStatus.Current);
            Near(8f * 2.4f * 9.81f / 2400f, fresh);
            Assert.Greater(fresh, old);
            world.AssertGeometryUnchanged(e, header);
        }

        [Test]
        public void PaletteReplacementAndRestoreNeverDisplayThePreviousNumericLoad()
        {
            var defs = VoxelMaterialPalette.CreateDefaultDefinitions();
            defs[VoxelMaterialIds.Concrete].Density *= 2f;
            using var heavier = VoxelMaterialPalette.CreateBlob(defs, Allocator.Persistent);
            using var world = new Fixture();
            var e = world.Column();
            world.Settle(e);
            var before = world.Header(e);
            float load = world.Expect(world.Aim(e, High), VoxelStressStatus.Current);
            var original = world.Palette;
            world.MarkGeometryPresented(e);
            world.ExpectWithPalette(e, High, default, VoxelStressStatus.Awaiting);

            world.SetPalette(heavier);
            Assert.IsFalse(world.Em.IsComponentEnabled<VoxelStressDirty>(e));
            world.Expect(world.Aim(e, High), VoxelStressStatus.Awaiting);
            world.Settle(e);

            Near(2f * load, world.Expect(world.Aim(e, High), VoxelStressStatus.Current));
            world.AssertGeometryUnchanged(e, before);
            world.SetPalette(original);
            world.Expect(world.Aim(e, High), VoxelStressStatus.Awaiting);
            world.Settle(e);
            Near(load, world.Expect(world.Aim(e, High), VoxelStressStatus.Current));
            world.AssertGeometryUnchanged(e, before);
        }

        [Test]
        public void OldFocusIsInvalidEvenWhenAnotherEntityReusesTheSameIndexSlotsAndHandles()
        {
            using var world = new Fixture();
            var e = world.Column(height: 16);
            world.Settle(e);
            var oldFocus = world.Aim(e, Mid);
            float older = world.Expect(oldFocus, VoxelStressStatus.Current);
            var h = world.Header(e);
            uint handleA = world.Handle(e, Low), handleB = world.Handle(e, Mid);

            world.Remove(e);
            Assert.IsFalse(world.Em.Exists(e));
            world.Expect(oldFocus, VoxelStressStatus.None);
            Assert.AreEqual(0, world.Arena.LiveBrickCount);

            var next = world.Column(height: 16, material: VoxelMaterialIds.SoftWood, topFirst: true);
            Assert.AreEqual(e.Index, next.Index);
            Assert.AreNotEqual(e.Version, next.Version);
            Assert.AreEqual(h.ArenaMacroOffset, world.Header(next).ArenaMacroOffset);
            Assert.AreEqual(h.ShapeRevision, world.Header(next).ShapeRevision);
            Assert.AreEqual(handleA, world.Handle(next, Low));
            Assert.AreEqual(handleB, world.Handle(next, Mid));
            world.Expect(oldFocus, VoxelStressStatus.None);
            world.Expect(world.Aim(next, Mid), VoxelStressStatus.Awaiting);

            world.Settle(next);
            float current = world.Expect(world.Aim(next, Mid), VoxelStressStatus.Current);
            Near(8f * .6f * 9.81f / 2800f, current);
            Assert.AreNotEqual(older, current);
            world.Expect(oldFocus, VoxelStressStatus.None);
        }

        [Test]
        public void EmptyThenRefillOfTheSameLiveEntityDoesNotResurrectOldArenaHeat()
        {
            using var world = new Fixture();
            var e = world.Column(height: 16);
            world.Settle(e);
            var old = world.Aim(e, Mid);
            var before = world.Header(e);
            var oldRatio = world.Expect(old, VoxelStressStatus.Current);
            uint baseHandle = world.Handle(e, Low), topHandle = world.Handle(e, Mid);

            world.Empty(e);
            Assert.IsTrue(world.Em.Exists(e));
            Assert.AreEqual(0, world.Header(e).ActiveVoxelCount);
            Assert.AreEqual(0, world.Arena.LiveBrickCount);
            Assert.Greater(world.History(e).Length, 0, "Old rows still exist before the solver samples the empty shape.");
            world.Expect(old, VoxelStressStatus.None);
            world.Expect(world.Miss(), VoxelStressStatus.None);

            world.FillColumn(e, VoxelMaterialIds.SoftWood, topFirst: true);
            Assert.AreNotEqual(before.ShapeRevision, world.Header(e).ShapeRevision);
            Assert.AreEqual(before.ArenaMacroOffset, world.Header(e).ArenaMacroOffset);
            Assert.AreEqual(baseHandle, world.Handle(e, Low));
            Assert.AreEqual(topHandle, world.Handle(e, Mid));
            world.Expect(world.Aim(e, Mid), VoxelStressStatus.Awaiting);
            world.Settle(e);
            float newRatio = world.Expect(world.Aim(e, Mid), VoxelStressStatus.Current);
            Assert.AreNotEqual(oldRatio, newRatio);

            world.Empty(e);
            world.Settle(e);
            Assert.AreEqual(0, world.History(e).Length);
            Assert.AreEqual(0, world.Arena.LiveBrickCount);
            world.Expect(old, VoxelStressStatus.None);
        }

        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        [TestCase(-1f)]
        public void ACorruptNumericRowCannotBeOfferedAsAKnownZeroOrPercentage(float bad)
        {
            using var world = new Fixture();
            var e = world.Column();
            world.Settle(e);
            var hit = world.Aim(e, High);
            Assert.Greater(world.Expect(hit, VoxelStressStatus.Current), 0f);
            var buffer = world.History(e);
            int last = buffer.Length - 1;
            var row = buffer[last];
            Assert.AreEqual(world.Slot(e, High), row.MacroSlot);
            Assert.IsTrue(row.Supported);
            row.Ratio = bad;
            buffer[last] = row;

            var status = VoxelStressReadout.Read(world.Em, world.Arena, world.Palette, e, High, out float ratio);
            Assert.AreNotEqual(VoxelStressStatus.Current, status);
            Assert.AreEqual(0f, ratio);
            Assert.IsFalse(HasPercent(StressScannerHud.FormatLoad(status, ratio)));
        }

        static bool HasPercent(string label)
        {
            if (string.IsNullOrEmpty(label)) return false;
            string symbol = CultureInfo.CurrentCulture.NumberFormat.PercentSymbol;
            return label.Contains("%") || (!string.IsNullOrEmpty(symbol) && label.Contains(symbol));
        }

        static void Near(float expected, float actual)
        {
            Assert.IsTrue(math.isfinite(actual));
            Assert.That(actual, Is.EqualTo(expected).Within(.00005f));
        }

        sealed class Fixture : IDisposable
        {
            readonly World World = new World("F05 isolated game scanner");
            readonly SystemHandle Damage, Stress, Weapon, Cleanup;
            readonly Entity Player, Stream, PaletteEntity;

            public Fixture()
            {
                World.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
                Damage = World.GetOrCreateSystem<VoxelDamageSystem>();
                Stress = World.GetOrCreateSystem<MacroStressSystem>();
                Weapon = World.GetOrCreateSystem<WeaponSystems>();
                Cleanup = World.GetOrCreateSystem<VoxelVolumeCleanupSystem>();
                Player = Em.CreateEntity(typeof(PlayerIntent), typeof(ToolState), typeof(HeldObject));
                Em.AddBuffer<PlacedCharge>(Player);
                using var commands = Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelDamageCommand>());
                Stream = commands.GetSingletonEntity();
                using var palette = Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelMaterialTable>());
                PaletteEntity = palette.GetSingletonEntity();
            }

            public EntityManager Em => World.EntityManager;
            public VoxelArena Arena => VoxelVolumeFactory.GetArena(Em);
            public BlobAssetReference<VoxelMaterialTableBlob> Palette => Em.GetComponentData<VoxelMaterialTable>(PaletteEntity).Table;
            public VoxelVolumeHeader Header(Entity e) => Em.GetComponentData<VoxelVolumeHeader>(e);
            public DynamicBuffer<VoxelBrickStress> History(Entity e) => Em.GetBuffer<VoxelBrickStress>(e);

            public void SetPalette(BlobAssetReference<VoxelMaterialTableBlob> palette) =>
                Em.SetComponentData(PaletteEntity, new VoxelMaterialTable { Table = palette });

            public Entity Make(int3 dims, VoxelVolumeFlags flags = VoxelVolumeFlags.IsAnchored, float3 at = default) =>
                VoxelVolumeFactory.CreateVolume(Em, dims, .1f, flags, at, quaternion.identity, float3.zero);

            public Entity Column(int height = 24, byte material = VoxelMaterialIds.Concrete, float3 at = default,
                                 bool topFirst = false, bool extraCell = false,
                                 VoxelVolumeFlags flags = VoxelVolumeFlags.IsAnchored)
            {
                var e = Make(new int3(extraCell ? 2 : 1, height, 1), flags, at);
                FillColumn(e, material, topFirst, extraCell);
                return e;
            }

            public void FillColumn(Entity e, byte material, bool topFirst, bool extraCell = false)
            {
                var h = Header(e);
                var write = VoxelVolumeFactory.BeginWrite(Em, e);
                if (topFirst) write.Set(new int3(0, h.VoxelDims.y - 1, 0), material);
                write.FillBox(int3.zero, new int3(1, h.VoxelDims.y, 1), material);
                if (extraCell) write.Set(new int3(1, 20, 0), material);
                write.End();
            }

            public void Empty(Entity e)
            {
                var write = VoxelVolumeFactory.BeginWrite(Em, e);
                write.FillBox(int3.zero, write.VoxelDims, VoxelMaterialIds.Air);
                write.End();
            }

            public void Remove(Entity e)
            {
                Em.DestroyEntity(e);
                Cleanup.Update(World.Unmanaged);
            }

            public int Slot(Entity e, int3 cell)
            {
                var h = Header(e);
                return VoxelBitMath.MacroIndex(h.ArenaMacroOffset, h.BrickDims, cell >> 3);
            }

            public uint Handle(Entity e, int3 cell) => Arena.GetMacroSlot(Slot(e, cell));

            float3 Center(Entity e, int3 cell)
            {
                var t = Em.GetComponentData<LocalTransform>(e);
                var origin = Em.GetComponentData<VoxelLocalBounds>(e).GridOriginOffset;
                return t.TransformPoint(origin + ((float3)cell + .5f) * Header(e).VoxelSize);
            }

            public VoxelRayHit Aim(Entity e, int3 cell, DemolitionTool mode = DemolitionTool.Scanner)
            {
                var rotation = Em.GetComponentData<LocalTransform>(e).Rotation;
                var direction = math.rotate(rotation, new float3(0f, 0f, 1f));
                var result = Trace(Center(e, cell) - 2f * direction, direction, mode);
                Assert.AreEqual(e, result.Entity, "Use the actual gameplay ray, not a manufactured focus.");
                Assert.AreEqual(cell, result.Cell);
                return result;
            }

            public VoxelRayHit Miss() => Trace(new float3(-21, 57, -1), new float3(0, 0, 1), DemolitionTool.Scanner);

            VoxelRayHit Trace(float3 eye, float3 direction, DemolitionTool mode)
            {
                Em.SetComponentData(Player, new PlayerIntent
                {
                    Tool = mode, Eye = eye, Forward = direction,
                    Right = math.normalizesafe(math.cross(new float3(0f, 1f, 0f), direction), new float3(1f, 0f, 0f)),
                    Up = math.up(),
                });
                Weapon.Update(World.Unmanaged);
                return Em.GetComponentData<ToolState>(Player).Focus;
            }

            public float Expect(VoxelRayHit hit, VoxelStressStatus status) => Expect(hit.Entity, hit.Cell, status);

            public float Expect(Entity e, int3 cell, VoxelStressStatus status) => ExpectWithPalette(e, cell, Palette, status);

            public float ExpectWithPalette(Entity e, int3 cell, BlobAssetReference<VoxelMaterialTableBlob> palette,
                                           VoxelStressStatus status)
            {
                var discovered = VoxelStressReadout.Read(Em, Arena, palette, e, cell, out float ratio);
                Assert.AreEqual(status, discovered);
                var display = StressScannerHud.FormatLoad(discovered, ratio);
                if (status != VoxelStressStatus.Current)
                {
                    Assert.AreEqual(0f, ratio, "No stale numeric payload belongs to a non-current result.");
                    Assert.IsFalse(HasPercent(display), "The HUD must not display 0% or an old bar while no numeric result is ready.");
                }
                else
                {
                    Assert.IsTrue(math.isfinite(ratio));
                    Assert.IsTrue(HasPercent(display));
                }
                return ratio;
            }

            public void MarkGeometryPresented(Entity e)
            {
                // Isolate one subsequent update, without a graphics device. The renderer normally
                // clears geometry's flags after the initial uploads/builds.
                Em.GetBuffer<VoxelChangedBrick>(e).Clear();
                Em.SetComponentEnabled<VoxelGpuDirty>(e, false);
                Em.SetComponentEnabled<VoxelColliderDirty>(e, false);
            }

            public void AssertGeometryClean(Entity e)
            {
                Assert.IsFalse(Em.IsComponentEnabled<VoxelGpuDirty>(e));
                Assert.IsFalse(Em.IsComponentEnabled<VoxelColliderDirty>(e));
                Assert.IsTrue(Em.GetBuffer<VoxelChangedBrick>(e).IsEmpty);
            }

            public void AssertGeometryUnchanged(Entity e, in VoxelVolumeHeader before)
            {
                var after = Header(e);
                Assert.AreEqual(before.ShapeRevision, after.ShapeRevision);
                Assert.AreEqual(before.AnchorRevision, after.AnchorRevision);
                Assert.AreEqual(before.ActiveVoxelCount, after.ActiveVoxelCount);
                Assert.AreEqual(before.ArenaMacroOffset, after.ArenaMacroOffset);
                Assert.AreEqual(before.BrickDims, after.BrickDims);
                Assert.AreEqual(before.VoxelSize, after.VoxelSize);
                Assert.AreEqual(before.Flags, after.Flags);
                AssertGeometryClean(e);
            }

            public void Carve(Entity e, int3 cell)
            {
                Em.GetBuffer<VoxelDamageCommand>(Stream)
                    .Add(VoxelDamageCommand.Obb(e, Center(e, cell), new float3(.027f), quaternion.identity, 10000f));
                Damage.Update(World.Unmanaged);
            }

            public uint LastSolverVersion => World.Unmanaged.ResolveSystemStateRef(Stress).LastSystemVersion;

            public void EnableSolver(bool enabled) => World.Unmanaged.ResolveSystemStateRef(Stress).Enabled = enabled;

            public void TickSolver()
            {
                Em.SetComponentData(Stream, default(FrameBudgetScheduler));
                Stress.Update(World.Unmanaged);
            }

            public void Settle(params Entity[] volumes)
            {
                for (int update = 0; update < 64; update++)
                {
                    TickSolver();
                    bool warm = false;
                    foreach (var volume in volumes)
                        warm |= Em.IsComponentEnabled<VoxelStressDirty>(volume);
                    if (!warm)
                    {
                        Assert.IsTrue(Em.GetBuffer<VoxelSeamCut>(Stream).IsEmpty);
                        Assert.IsTrue(Em.GetBuffer<VoxelDamageCommand>(Stream).IsEmpty);
                        return;
                    }
                }
                Assert.Fail("The small fixture did not settle within the 64-update bound.");
            }

            public void Dispose() => World.Dispose();
        }
    }
}

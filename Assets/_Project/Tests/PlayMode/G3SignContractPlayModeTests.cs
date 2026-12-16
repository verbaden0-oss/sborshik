using System.Collections;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Gameplay;
using VoxelTear.Sandbox;
using Screen = VoxelTear.Sandbox.WorkshopSession.ScreenState;

namespace VoxelTear.Tests.PlayMode
{
    public sealed class G3SignContractPlayModeTests
    {
        const int Slots = 3;
        WorkshopSession m_Session;
        int m_WorkshopVolumes;
        FpsPlayerController Player => m_Session.Range.Controller;
        SignWorkshop Sign => m_Session.Sign;
        EntityManager Em => Player.Simulation.EntityManager;

        [UnityTearDown]
        public IEnumerator LeaveWorkshop()
        {
            var scene = SceneManager.GetActiveScene();
            if (scene.name != "Workshop") yield break;
            // Avoid starting the asynchronous DOTS SubScene loader during test-run shutdown.
            SceneManager.SetActiveScene(SceneManager.CreateScene("AfterG3Sign"));
            yield return SceneManager.UnloadSceneAsync(scene);
            yield return null;
            Assert.AreEqual(1f, Time.timeScale);
        }

        [Test]
        public void PrintRejectsUnseatedReplacementAndOutOfPatternBits()
        {
            var full = new SignPrint(731, 0xff, 0, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);
            AssertPrint(full, ExpectedTotal());
            Assert.IsTrue(full.WithoutLoss);
            Assert.IsFalse(full.Authentic(-1, 0, 0));
            Assert.IsFalse(full.Authentic(Slots, 0, 0));
            Assert.IsFalse(full.Authentic(0, SignPattern.Width, 0));
            Assert.IsFalse(full.Authentic(0, 0, SignPattern.Height));
            // Passing every cell as claimed cannot give credit for a missing or replacement slot.
            var incomplete = new SignPrint(732, 0b101, 0b110, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);
            Assert.IsFalse(incomplete.Complete);
            Assert.IsFalse(incomplete.Excellent);
            Assert.IsFalse(incomplete.IsReplacement(1));
            Assert.IsTrue(incomplete.IsReplacement(2));
            Assert.AreEqual(MarkCount(0), incomplete.Original);
            var allReplacement = new SignPrint(733, 0b111, 0b111, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);
            AssertPrint(allReplacement, 0);
            Assert.IsFalse(allReplacement.WithoutLoss);
            Assert.IsFalse(allReplacement.Excellent);
        }

        [Test]
        public void PrintClassifiesBothSidesOfNinetyFivePercent()
        {
            int total = ExpectedTotal();
            int losses = total / 20;
            ulong first = SignPattern.Mask(0);
            for (int i = 0; i < losses; i++) first &= first - 1;
            var above = new SignPrint(801, 0b111, 0, first, ulong.MaxValue, ulong.MaxValue);
            var below = new SignPrint(802, 0b111, 0, first & (first - 1), ulong.MaxValue, ulong.MaxValue);
            AssertPrint(above, total - losses);
            Assert.IsTrue(above.Excellent);
            Assert.IsFalse(above.WithoutLoss);
            AssertPrint(below, total - losses - 1);
            Assert.IsFalse(below.Excellent);
        }

        [UnityTest]
        public IEnumerator LosingOneDockedTraySectionStillAllowsRecoveryWithoutReset()
        {
            yield return OpenOrder();
            yield return ClearCover();
            CarveEntire(Sign.WideGate);
            yield return WaitUntil(() => Sign.GateOpen, "wide gate");
            var tray = Sign.Tray;
            var attempt = Sign.AttemptId;
            Assert.IsTrue(Place(tray, Sign.TrayDockPoint, quaternion.identity));
            yield return WaitUntil(() => Sign.Ready, "press settled");
            Assert.IsTrue(m_Session.OpenSignPreview());
            Assert.IsTrue(m_Session.CancelSignPreview());
            // Remove the relief, not the tray backing or the other originals.
            const int lost = 1;
            var center = (float3)Sign.SectionOrigin(lost) +
                new float3(SignPattern.Width * 0.5f, SignPattern.Height * 0.5f, 0.5f);
            Carve(tray, center, new float3(SignPattern.Width * 0.5f + 0.25f,
                SignPattern.Height * 0.5f + 0.25f, 0.25f), 100000f);
            yield return WaitUntil(() => Sign.SeatedCount == 0 && Sign.Ready, "invalidate the carrier's entire docking");
            Assert.IsTrue(HasCells(tray));
            Assert.IsFalse(m_Session.OpenSignPreview());
            Assert.IsFalse(m_Session.ConfirmSign());

            ReleaseSections();
            yield return WaitUntil(() => Sign.Ready, "loose original sections");
            Assert.IsTrue(Sign.CanReplace(lost));
            Assert.IsTrue(Sign.Replace(lost));
            yield return WaitUntil(() => Sign.Ready, "replacement body");
            PlaceSections();
            yield return WaitUntil(() => Sign.Ready, "recovered print ready");
            Assert.IsTrue(m_Session.OpenSignPreview());
            AssertPrint(m_Session.PreviewSign, ExpectedTotal() - MarkCount(lost));
            Assert.AreEqual(attempt, m_Session.PreviewSign.AttemptId);
            Assert.IsTrue(m_Session.ConfirmSign());
            LogAssert.NoUnexpectedReceived();
        }

        [UnityTest]
        public IEnumerator WideRouteRequiresClearanceAndAlignment_PreviewIsReversibleAndConfirmCommitsOnce()
        {
            yield return OpenOrder();
            var attempt = Sign.AttemptId;
            var previouslyBest = m_Session.BestSign;
            Assert.IsFalse(m_Session.ConfirmSign(), "Confirm is not a shortcut past the press");
            Assert.IsFalse(m_Session.OpenSignPreview(), "An empty press must not produce a preview");

            yield return ClearCover();
            var tray = Sign.Tray;
            Assert.IsFalse(Sign.GateOpen);
            Assert.IsFalse(Place(tray, Sign.TrayDockPoint, quaternion.identity), "Wide path is still blocked");
            AssertEmptyPress();

            CarveEntire(Sign.WideGate);
            yield return WaitUntil(() => Sign.GateOpen, "wide gate");
            Assert.IsFalse(Place(tray, Sign.TrayDockPoint + new float3(1.1f, 0, 0), quaternion.identity),
                "The press must not pull a misplaced tray from a distance");
            Assert.IsFalse(Place(tray, Sign.TrayDockPoint, quaternion.RotateY(math.PI)),
                "The backwards tray is not aligned");
            Assert.IsFalse(Place(tray, Sign.TrayDockPoint, quaternion.RotateZ(math.PI)),
                "The upside-down tray is not aligned");
            AssertEmptyPress();

            Assert.IsTrue(Place(tray, Sign.TrayDockPoint, quaternion.identity));
            for (int slot = 0; slot < Slots; slot++)
            {
                Assert.IsTrue(Sign.Seated(slot));
                Assert.IsFalse(Sign.IsReplacement(slot));
            }
            Assert.IsFalse(Sign.TryPlace(tray), "The same tray cannot be accepted a second time");
            yield return WaitUntil(() => Sign.Ready, "combined press ready");
            Assert.IsTrue(m_Session.OpenSignPreview());
            Assert.AreEqual(Screen.SignPreview, m_Session.State);
            AssertPrint(m_Session.PreviewSign, ExpectedTotal());
            Assert.AreEqual(attempt, m_Session.PreviewSign.AttemptId);
            Assert.That(IsComplete(m_Session.CurrentSign), Is.False);
            AssertSameBest(previouslyBest, m_Session.BestSign);
            Assert.IsTrue(m_Session.CancelSignPreview());
            Assert.AreEqual(Screen.SignPlaying, m_Session.State);
            Assert.IsFalse(m_Session.ConfirmSign(), "Cancel must drop the commit capability");
            AssertSameBest(previouslyBest, m_Session.BestSign);
            Assert.IsTrue(m_Session.OpenSignPreview(), "Cancel must not consume the assembled print");
            AssertPrint(m_Session.PreviewSign, ExpectedTotal());

            Assert.IsTrue(m_Session.ConfirmSign());
            Assert.AreEqual(Screen.SignResult, m_Session.State);
            Assert.IsFalse(m_Session.ConfirmSign(), "Replayed confirmation cannot commit again");
            AssertPrint(m_Session.CurrentSign, ExpectedTotal());
            Assert.AreEqual(attempt, m_Session.CurrentSign.AttemptId);
            if (!IsComplete(previouslyBest) || previouslyBest.Original < previouslyBest.Total)
                Assert.AreEqual(attempt, m_Session.BestSign.AttemptId);
            else AssertSameBest(previouslyBest, m_Session.BestSign);
            LogAssert.NoUnexpectedReceived();
        }

        [UnityTest]
        public IEnumerator SplitAndDoubleRecallPreserveTheOriginalCellAndDamage_NotTheCurrentEntityIndex()
        {
            yield return OpenOrder();
            yield return ClearCover();
            const int slot = 1;
            var missing = Marked(slot, 0);
            var scratched = Marked(slot, 1);
            var tray = Sign.Tray;
            Assert.AreEqual(tray, Sign.SectionEntity(slot));
            Assert.IsFalse(Sign.Replace(slot), "An extant original cannot be duplicated by replacement");
            var trayOrigin = Sign.SectionOrigin(slot);
            CarveCell(tray, trayOrigin + missing, 100000f);
            CarveCell(tray, trayOrigin + scratched, 1f);
            yield return WaitUntil(() => !Solid(tray, trayOrigin + missing), "authentic cell removed");
            byte damage = DamageAt(tray, trayOrigin + scratched);
            Assert.Greater(damage, 0);

            ReleaseSections();
            yield return WaitUntil(() => Sign.Ready, "detached colliders and meshes");
            var part = Sign.SectionEntity(slot);
            Assert.AreNotEqual(tray, part);
            Assert.AreEqual(Slots, new System.Collections.Generic.HashSet<Entity>
                { Sign.SectionEntity(0), part, Sign.SectionEntity(2) }.Count);
            Assert.IsFalse(Solid(part, Sign.SectionOrigin(slot) + missing));
            Assert.AreEqual(damage, DamageAt(part, Sign.SectionOrigin(slot) + scratched));
            Assert.IsFalse(HasOriginalCell(tray, trayOrigin + scratched), "No duplicate voxel is left in the carrier");
            Assert.IsFalse(Sign.TryReleaseTray(), "The consumed release operation is one-shot");

            var pose = Em.GetComponentData<LocalTransform>(part);
            pose.Position = new float3(120f, -15f, 120f);
            Em.SetComponentData(part, pose);
            Em.SetComponentData(part, new PhysicsVelocity { Linear = new float3(2, -3, 4), Angular = new float3(1, 2, 3) });
            Hold(part);
            int volumeCount = CountVolumes();
            Assert.IsTrue(Sign.Recall(slot));
            Sign.Recall(slot); // May report a no-op or success, but must never clone or repair.
            Assert.AreEqual(part, Sign.SectionEntity(slot));
            Assert.AreEqual(volumeCount, CountVolumes());
            Assert.AreEqual(Entity.Null, Em.GetComponentData<HeldObject>(Player.Player).Target);
            Assert.That(Em.GetComponentData<LocalTransform>(part).Position.y, Is.GreaterThan(-1f));
            var speed = Em.GetComponentData<PhysicsVelocity>(part);
            Assert.AreEqual(float3.zero, speed.Linear);
            Assert.AreEqual(float3.zero, speed.Angular);
            Assert.IsFalse(Solid(part, Sign.SectionOrigin(slot) + missing));
            Assert.AreEqual(damage, DamageAt(part, Sign.SectionOrigin(slot) + scratched));

            Assert.IsFalse(Place(part, Sign.DockPoint(0), quaternion.identity), "An original belongs only in its own slot");
            AssertEmptyPress();
            PlaceSections();
            yield return WaitUntil(() => Sign.Ready, "press ready after seating sections");
            Assert.IsTrue(m_Session.OpenSignPreview());
            var ink = m_Session.PreviewSign;
            AssertPrint(ink, ExpectedTotal() - 1);
            Assert.IsFalse(ink.Authentic(slot, missing.x, missing.y));
            Assert.IsTrue(ink.Authentic(slot, scratched.x, scratched.y));
            Assert.GreaterOrEqual(100 * ink.Original, 95 * ink.Total, "Separate route still allows the target quality");
            Assert.IsTrue(m_Session.ConfirmSign());
            LogAssert.NoUnexpectedReceived();
        }

        [UnityTest]
        public IEnumerator RetryCleansOldEntities_ReplacementIsExplicitAndWorseOrTiedCannotOverwriteBest()
        {
            yield return OpenOrder();
            yield return ClearCover();
            ReleaseSections();
            yield return WaitUntil(() => Sign.Ready, "first attempt ready");
            PlaceSections();
            yield return WaitUntil(() => Sign.Ready, "press ready after seating sections");
            Assert.IsTrue(m_Session.OpenSignPreview());
            Assert.IsTrue(m_Session.ConfirmSign());
            var best = m_Session.BestSign;
            AssertPrint(best, ExpectedTotal());
            var old0 = Sign.SectionEntity(0);
            var old1 = Sign.SectionEntity(1);
            var old2 = Sign.SectionEntity(2);
            Assert.IsTrue(m_Session.RetrySign());
            yield return WaitUntil(() => m_Session.State == Screen.SignPlaying, "retry ready");
            Assert.AreNotEqual(best.AttemptId, Sign.AttemptId);
            Assert.IsFalse(Em.HasComponent<VoxelVolumeHeader>(old0));
            Assert.IsFalse(Em.HasComponent<VoxelVolumeHeader>(old1));
            Assert.IsFalse(Em.HasComponent<VoxelVolumeHeader>(old2));
            AssertEmptyPress();
            Assert.AreEqual(best.AttemptId, m_Session.BestSign.AttemptId);

            yield return ClearCover();
            ReleaseSections();
            yield return WaitUntil(() => Sign.Ready, "second attempt ready");
            const int lost = 2;
            var doomed = Sign.SectionEntity(lost);
            CarveEntire(doomed);
            yield return WaitUntil(() => !HasCells(doomed), "lost original");
            Assert.IsFalse(Sign.Recall(lost), "Recall must not manufacture destroyed originals");
            for (int i = 0; i < lost; i++)
                Assert.IsTrue(Place(Sign.SectionEntity(i), Sign.DockPoint(i), quaternion.identity));
            yield return WaitUntil(() => Sign.Ready, "incomplete press ready");
            Assert.IsFalse(m_Session.OpenSignPreview(), "The missing slot cannot be inferred or skipped");
            Assert.IsFalse(m_Session.ConfirmSign());
            Assert.IsTrue(Sign.Replace(lost));
            yield return WaitUntil(() => Sign.Ready, "replacement ready");
            Assert.IsFalse(Sign.Seated(lost), "Making a physical replacement does not seat it");
            Assert.IsFalse(m_Session.OpenSignPreview());
            Assert.IsTrue(Place(Sign.SectionEntity(lost), Sign.DockPoint(lost), quaternion.identity));
            Assert.IsFalse(Sign.Replace(lost), "One replacement cannot fill a slot twice");
            Assert.IsTrue(Sign.IsReplacement(lost));
            yield return WaitUntil(() => Sign.Ready, "press ready after seating replacement");
            Assert.IsTrue(m_Session.OpenSignPreview());
            var reconstructed = m_Session.PreviewSign;
            AssertPrint(reconstructed, ExpectedTotal() - MarkCount(lost));
            for (int y = 0; y < SignPattern.Height; y++)
            for (int x = 0; x < SignPattern.Width; x++)
                Assert.IsFalse(reconstructed.Authentic(lost, x, y));
            Assert.IsTrue(m_Session.ConfirmSign());
            Assert.AreEqual(reconstructed.AttemptId, m_Session.CurrentSign.AttemptId);
            Assert.AreEqual(best.AttemptId, m_Session.BestSign.AttemptId, "A reconstruction must not erase the better original");
            AssertPrint(m_Session.BestSign, ExpectedTotal());

            Assert.IsTrue(m_Session.RetrySign());
            yield return WaitUntil(() => m_Session.State == Screen.SignPlaying, "tie attempt ready");
            yield return ClearCover();
            ReleaseSections();
            yield return WaitUntil(() => Sign.Ready, "third attempt ready");
            PlaceSections();
            yield return WaitUntil(() => Sign.Ready, "press ready after seating sections");
            Assert.IsTrue(m_Session.OpenSignPreview());
            Assert.IsTrue(m_Session.ConfirmSign());
            AssertPrint(m_Session.CurrentSign, ExpectedTotal());
            Assert.AreNotEqual(best.AttemptId, m_Session.CurrentSign.AttemptId);
            Assert.AreEqual(best.AttemptId, m_Session.BestSign.AttemptId, "Equal results keep the previous best");
            Assert.IsTrue(m_Session.LeaveSign());
            yield return WaitUntil(() => m_Session.State == Screen.Menu, "returned to menu");
            yield return null;
            Assert.AreEqual(best.AttemptId, m_Session.BestSign.AttemptId);
            Assert.AreEqual(m_WorkshopVolumes, CountVolumes(), "Order exit must remove all its physical objects");
            LogAssert.NoUnexpectedReceived();
        }

        IEnumerator OpenOrder()
        {
            SceneManager.LoadScene("Workshop", LoadSceneMode.Single);
            yield return null;
            m_Session = UnityEngine.Object.FindFirstObjectByType<WorkshopSession>();
            Assert.IsNotNull(m_Session);
            yield return WaitUntil(() => m_Session.State == Screen.Menu, "workshop menu");
            m_WorkshopVolumes = CountVolumes();
            Assert.IsTrue(m_Session.BeginSign());
            yield return WaitUntil(() => m_Session.State == Screen.SignPlaying, "order workcell");
            Assert.IsTrue(Sign.Ready);
            using var player = Em.CreateEntityQuery(ComponentType.ReadOnly<PlayerIntent>());
            Assert.AreEqual(1, player.CalculateEntityCount());
            for (int slot = 0; slot < Slots; slot++)
                Assert.Greater(MarkCount(slot), 1, "Every authored section must contain original print cells");
        }

        static IEnumerator WaitUntil(System.Func<bool> predicate, string reason)
        {
            var end = Time.realtimeSinceStartupAsDouble + 35;
            while (!predicate() && Time.realtimeSinceStartupAsDouble < end)
                yield return null;
            Assert.IsTrue(predicate(), reason);
        }

        IEnumerator ClearCover()
        {
            CarveEntire(Sign.Cover);
            yield return WaitUntil(() => Sign.Unlocked && Sign.Ready && Em.HasComponent<PhysicsVelocity>(Sign.Tray),
                "cover cleared and tray movable");
        }

        void ReleaseSections()
        {
            var tray = Em.GetComponentData<LocalTransform>(Sign.Tray).Position;
            Player.Recenter(tray + new float3(0, 0, -1.15f));
            Assert.IsTrue(Sign.TryReleaseTray(), "Release the clear tray through the player command");
        }

        void AssertEmptyPress()
        {
            for (int slot = 0; slot < Slots; slot++)
                Assert.IsFalse(Sign.Seated(slot));
        }

        void PlaceSections()
        {
            for (int slot = 0; slot < Slots; slot++)
                Assert.IsTrue(Place(Sign.SectionEntity(slot), Sign.DockPoint(slot), quaternion.identity), "slot " + slot);
        }

        // Inject only pose and held-object input. Actual snapping, restrictions, scoring and transitions run unchanged.
        bool Place(Entity e, float3 dock, quaternion rotation)
        {
            Assert.IsTrue(Em.HasComponent<VoxelVolumeHeader>(e));
            Player.Recenter(dock + new float3(0, 0, -1.15f));
            Hold(e);
            var pose = Em.GetComponentData<LocalTransform>(e);
            pose.Position = dock;
            pose.Rotation = rotation;
            Em.SetComponentData(e, pose);
            if (Em.HasComponent<PhysicsVelocity>(e)) Em.SetComponentData(e, default(PhysicsVelocity));
            return Sign.TryPlace(e);
        }

        void Hold(Entity e) => Em.SetComponentData(Player.Player, new HeldObject { Target = e });

        int CountVolumes()
        {
            using var query = Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelVolumeHeader>());
            return query.CalculateEntityCount();
        }

        bool HasCells(Entity e) => Em.HasComponent<VoxelVolumeHeader>(e) &&
            Em.GetComponentData<VoxelVolumeHeader>(e).ActiveVoxelCount > 0;

        bool Solid(Entity e, int3 cell)
        {
            var h = Em.GetComponentData<VoxelVolumeHeader>(e);
            return VoxelVolumeFactory.GetArena(Em).IsSolid(h.ArenaMacroOffset, h.BrickDims, cell);
        }

        bool HasOriginalCell(Entity e, int3 cell) =>
            Em.HasComponent<VoxelVolumeHeader>(e) && Solid(e, cell);

        byte DamageAt(Entity e, int3 cell)
        {
            var h = Em.GetComponentData<VoxelVolumeHeader>(e);
            var arena = VoxelVolumeFactory.GetArena(Em);
            uint brick = arena.GetBrickHandle(h.ArenaMacroOffset, h.BrickDims, cell >> 3);
            return brick == VoxelArena.EmptyHandle || !arena.HasDamage((int)brick) ? (byte)0 :
                arena.GetOrCreateDamage((int)brick).Get(VoxelBitMath.BitIndex(cell & 7));
        }

        void CarveEntire(Entity e)
        {
            var h = Em.GetComponentData<VoxelVolumeHeader>(e);
            Carve(e, (float3)h.VoxelDims * 0.5f, (float3)h.VoxelDims * 0.5f + 0.25f, 100000f);
        }

        void CarveCell(Entity e, int3 cell, float energy) =>
            Carve(e, (float3)cell + 0.5f, new float3(0.25f), energy);

        void Carve(Entity e, float3 gridCenter, float3 gridHalf, float energy)
        {
            var h = Em.GetComponentData<VoxelVolumeHeader>(e);
            var pose = Em.GetComponentData<LocalTransform>(e);
            var origin = Em.GetComponentData<VoxelLocalBounds>(e).GridOriginOffset;
            using var stream = Em.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            stream.GetSingletonBuffer<VoxelDamageCommand>().Add(VoxelDamageCommand.Obb(e,
                pose.TransformPoint(origin + h.VoxelSize * gridCenter), h.VoxelSize * pose.Scale * gridHalf,
                pose.Rotation, energy, 0f));
        }

        static int3 Marked(int slot, int index)
        {
            for (int y = 0; y < SignPattern.Height; y++)
            for (int x = 0; x < SignPattern.Width; x++)
                if (SignPattern.IsMarked(slot, x, y) && index-- == 0) return new int3(x, y, 0);
            throw new System.InvalidOperationException("A section has too few original cells");
        }

        static int MarkCount(int slot)
        {
            int count = 0;
            for (int y = 0; y < SignPattern.Height; y++)
            for (int x = 0; x < SignPattern.Width; x++)
                if (SignPattern.IsMarked(slot, x, y)) count++;
            return count;
        }

        static int ExpectedTotal() => MarkCount(0) + MarkCount(1) + MarkCount(2);
        static bool IsComplete(SignPrint print) => print?.Complete == true;

        static void AssertSameBest(SignPrint expected, SignPrint actual)
        {
            Assert.AreEqual(expected?.AttemptId, actual?.AttemptId);
            Assert.AreEqual(expected?.Original, actual?.Original);
        }

        static void AssertPrint(SignPrint print, int original)
        {
            Assert.IsTrue(IsComplete(print));
            Assert.AreEqual(ExpectedTotal(), print.Total);
            Assert.AreEqual(original, print.Original);
            int counted = 0;
            for (int slot = 0; slot < Slots; slot++)
            for (int y = 0; y < SignPattern.Height; y++)
            for (int x = 0; x < SignPattern.Width; x++)
                if (print.Authentic(slot, x, y))
                {
                    Assert.IsTrue(SignPattern.IsMarked(slot, x, y));
                    counted++;
                }
            Assert.AreEqual(original, counted, "One weighted vote per unique original cell");
        }
    }
}

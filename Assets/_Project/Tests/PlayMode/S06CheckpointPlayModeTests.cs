#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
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
    public sealed class S06CheckpointPlayModeTests
    {
        const string Prefix = "VoxelTear-S06-play-";
        static readonly WorkshopSettings Options = new WorkshopSettings(.187f, 81, true, .44f);
        string m_Directory;
        WorkshopSession m_Session;
        FpsPlayerController Player => m_Session.Range.Controller;
        SignWorkshop Sign => m_Session.Sign;
        EntityManager Em => Player.Simulation.EntityManager;
        string CheckpointPath => Path.Combine(m_Directory, WorkshopCheckpointStore.FileName);
        string ProfilePath => Path.Combine(m_Directory, WorkshopProfileStore.ProfileFileName);
        string SettingsPath => Path.Combine(m_Directory, WorkshopProfileStore.SettingsFileName);
        WorkshopProfileStore Profile => new WorkshopProfileStore(m_Directory);
        WorkshopCheckpointStore Checkpoints => new WorkshopCheckpointStore(m_Directory);

        [SetUp]
        public void CreateIsolatedDirectory()
        {
            m_Directory = Path.Combine(Path.GetFullPath(Path.GetTempPath()), Prefix + Guid.NewGuid().ToString("N") + "-\u041f\u0440\u043e\u0431\u0430");
            Assert.IsFalse(Directory.Exists(m_Directory));
            Directory.CreateDirectory(m_Directory);
        }

        [UnityTearDown]
        public IEnumerator LeaveWorkshopAndDeleteOnlyTestFiles()
        {
            yield return TearDownWorkshop();
            if (m_Directory == null) yield break;
            var directory = new DirectoryInfo(m_Directory);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Assert.AreEqual(temp, directory.Parent.FullName);
            StringAssert.StartsWith(Prefix, directory.Name);
            if (!directory.Exists) yield break;
            Assert.That(directory.Attributes & FileAttributes.ReparsePoint, Is.EqualTo((FileAttributes)0));
            foreach (var file in directory.EnumerateFileSystemInfos())
            {
                Assert.That(file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint), Is.EqualTo((FileAttributes)0));
                file.Delete();
            }
            directory.Delete();
        }

        [UnityTest]
        public IEnumerator FreshSceneResumesOneDamagedOrderAndDoesNotAccidentallyRecreditIt()
        {
            var best = SeedBest();
            var savedBest = File.ReadAllBytes(ProfilePath);
            var savedOptions = File.ReadAllBytes(SettingsPath);
            yield return OpenMenu();
            int baselineCount = CountVolumes();
            yield return StartOrder();

            int3 missing = default, scratched = default;
            byte wear = 0;
            yield return SplitDamagedTray((lost, worn, damage) => { missing = lost; scratched = worn; wear = damage; });

            // A destroyed original needs an actual replacement and earns no original credit.
            Entity destroyed = Sign.SectionEntity(2);
            CarveEntire(destroyed);
            yield return WaitUntil(() => !Em.HasComponent<VoxelVolumeHeader>(destroyed) ||
                Em.GetComponentData<VoxelVolumeHeader>(destroyed).ActiveVoxelCount == 0, "third original destroyed");
            Assert.IsTrue(Sign.CanReplace(2));
            Assert.IsTrue(Sign.Replace(2));
            yield return WaitUntil(() => Sign.Ready, "new replacement is ready");
            Seat(0);
            yield return WaitUntil(() => Sign.Ready, "partially occupied press settles");
            var transferPose = Sign.DockPoint(1) + new float3(.6f, .25f, 2.2f);
            Em.SetComponentData(Sign.SectionEntity(1), LocalTransform.FromPosition(transferPose));
            var oldParts = new[] { Sign.SectionEntity(0), Sign.SectionEntity(1), Sign.SectionEntity(2) };
            int countAfterTransfer = CountVolumes();
            Guid attempt = Sign.AttemptKey;
            int attemptId = Sign.AttemptId;
            Assert.AreNotEqual(best.AttemptKey, attempt);
            Assert.IsFalse(m_Session.OpenSignPreview(), "Incomplete press");

            m_Session.Pause();
            Assert.AreEqual(Screen.SignPaused, m_Session.State);
            var activeCharges = Em.GetBuffer<PlacedCharge>(Player.Player);
            activeCharges.Add(new PlacedCharge { Parent = oldParts[1], TriggerAt = double.PositiveInfinity });
            Assert.IsFalse(m_Session.SaveSignCheckpoint(), "No save at an unsafe point with a live charge");
            Assert.IsFalse(File.Exists(CheckpointPath));
            Em.GetBuffer<PlacedCharge>(Player.Player).Clear();
            Assert.IsTrue(m_Session.SaveSignCheckpoint(), "Save after damage, transfer, and physical docking");
            var checkpoint = Checkpoints.Resumable().Value;
            Assert.IsNotNull(checkpoint);
            Assert.AreEqual(attempt, checkpoint.AttemptKey);
            CollectionAssert.AreEqual(savedBest, File.ReadAllBytes(ProfilePath));
            CollectionAssert.AreEqual(savedOptions, File.ReadAllBytes(SettingsPath));
            Assert.AreEqual(AttemptReceipt.Missing, Profile.CheckAttempt(attempt));
            byte[] checkpointBytes = File.ReadAllBytes(CheckpointPath);

            yield return TearDownWorkshop();
            yield return OpenMenu();
            Assert.AreEqual(baselineCount, CountVolumes(), "Fresh workshop must not instantiate order twice");
            Assert.IsTrue(m_Session.ContinueSignCheckpoint());
            Assert.IsFalse(m_Session.ContinueSignCheckpoint(), "Cannot enqueue another scene for the same snapshot");
            yield return WaitUntil(() => m_Session.State == Screen.SignPlaying && Sign.Ready, "checkpoint world restored");
            Assert.AreEqual(attempt, Sign.AttemptKey);
            Assert.AreEqual(attemptId, Sign.AttemptId);
            Assert.IsTrue(Sign.Unlocked);
            Assert.IsTrue(Sign.GateOpen);
            Assert.AreEqual(Entity.Null, Sign.Tray, "The consumed tray must not reappear on restore");
            Assert.AreEqual(Entity.Null, Sign.Cover);
            Assert.AreEqual(Entity.Null, Sign.WideGate);
            Assert.AreEqual(countAfterTransfer, CountVolumes(), "No extra duplicate parts or gate bodies");
            foreach (var stale in oldParts)
                Assert.IsFalse(Em.HasComponent<VoxelVolumeHeader>(stale), "A discarded ECS handle is not a stable part ID");
            var middle = Sign.SectionEntity(1);
            Assert.AreEqual(3, new HashSet<Entity> { Sign.SectionEntity(0), middle, Sign.SectionEntity(2) }.Count);
            for (int i = 0; i < SignPattern.Count; ++i)
                Assert.IsTrue(Em.HasComponent<VoxelVolumeHeader>(Sign.SectionEntity(i)));
            Assert.IsTrue(Sign.Seated(0));
            Assert.IsFalse(Sign.Seated(1));
            Assert.IsFalse(Sign.Seated(2));
            Assert.IsTrue(Sign.IsReplacement(2));
            Assert.IsFalse(Sign.CanReplace(1), "A scarred original must still be the unique original");
            Assert.IsFalse(Sign.CanReplace(2), "A surviving replacement cannot be cloned");
            Assert.IsFalse(Solid(middle, missing));
            Assert.IsTrue(Solid(middle, scratched));
            Assert.AreEqual(wear, WearAt(middle, scratched));
            Assert.That(math.distance(Em.GetComponentData<LocalTransform>(middle).Position, transferPose), Is.GreaterThan(.5f),
                "Loose parts return to safe positions, not their in-flight pose");
            Assert.AreEqual(Entity.Null, Em.GetComponentData<HeldObject>(Player.Player).Target);
            Assert.AreEqual(0, Em.GetBuffer<PlacedCharge>(Player.Player).Length);
            Assert.IsNull(m_Session.CurrentSign);
            Assert.IsNull(m_Session.PreviewSign);
            Assert.IsFalse(m_Session.OpenSignPreview());
            Assert.IsFalse(m_Session.ConfirmSign());
            Assert.IsTrue(m_Session.ActiveSettings.Equals(Options));
            Assert.AreEqual(best.AttemptKey, m_Session.BestSign.AttemptKey);
            CollectionAssert.AreEqual(savedBest, File.ReadAllBytes(ProfilePath));
            CollectionAssert.AreEqual(savedOptions, File.ReadAllBytes(SettingsPath));

            Seat(1);
            Seat(2);
            yield return WaitUntil(() => Sign.Ready, "restored press can finish");
            Assert.IsTrue(m_Session.OpenSignPreview());
            Assert.AreEqual(attempt, m_Session.PreviewSign.AttemptKey);
            Assert.AreEqual(SignPattern.Total - 1 - math.countbits(SignPattern.Mask(2)), m_Session.PreviewSign.Original);
            Assert.IsFalse(m_Session.PreviewSign.Authentic(1, missing.x, missing.y));
            Assert.IsTrue(m_Session.PreviewSign.Authentic(1, scratched.x, scratched.y));
            Assert.IsTrue(m_Session.PreviewSign.IsReplacement(2));
            Assert.IsTrue(m_Session.CancelSignPreview());
            Assert.IsFalse(m_Session.ConfirmSign());
            CollectionAssert.AreEqual(checkpointBytes, File.ReadAllBytes(CheckpointPath));
            CollectionAssert.AreEqual(savedBest, File.ReadAllBytes(ProfilePath));

            Assert.IsTrue(m_Session.OpenSignPreview());
            Assert.IsTrue(m_Session.ConfirmSign());
            Assert.IsFalse(m_Session.ConfirmSign());
            Assert.AreEqual(best.AttemptKey, Profile.LoadBest().Value.AttemptKey, "Worse print leaves older best intact");
            Assert.AreEqual(2, Profile.LoadBest().ReceiptCount);
            Assert.AreEqual(AttemptReceipt.Recorded, Profile.CheckAttempt(attempt));
            Assert.IsNull(Checkpoints.Resumable().Value);

            // Simulate a crash after profile commit before checkpoint consumption by replaying the old bytes.
            File.WriteAllBytes(CheckpointPath, checkpointBytes);
            Assert.IsNull(Checkpoints.Resumable().Value);
            Assert.IsTrue(m_Session.LeaveSign());
            yield return WaitUntil(() => m_Session.State == Screen.Menu, "back to menu");
            Assert.AreEqual(baselineCount, CountVolumes());
            Assert.IsFalse(m_Session.ContinueSignCheckpoint());
            Assert.AreEqual(2, Profile.LoadBest().ReceiptCount);
            CollectionAssert.AreEqual(savedOptions, File.ReadAllBytes(SettingsPath));
            LogAssert.NoUnexpectedReceived();
        }

        [UnityTest]
        public IEnumerator IncompatibleCheckpointIsProtectedButFreshOrderUsesProfileAndSettings()
        {
            var best = SeedBest();
            byte[] prints = File.ReadAllBytes(ProfilePath);
            byte[] options = File.ReadAllBytes(SettingsPath);
            byte[] future = Encoding.UTF8.GetBytes("VT-WORKSHOP-CHECKPOINT 999\nfuture map");
            File.WriteAllBytes(CheckpointPath, future);
            yield return OpenMenu();
            Assert.IsFalse(m_Session.ContinueSignCheckpoint());
            yield return StartOrder();
            Assert.AreNotEqual(best.AttemptKey, Sign.AttemptKey);
            Assert.IsFalse(Sign.Unlocked);
            Assert.IsFalse(Sign.GateOpen);
            Assert.AreEqual(0, Sign.SeatedCount);
            Assert.IsTrue(m_Session.ActiveSettings.Equals(Options));
            Assert.AreEqual(best.AttemptKey, m_Session.BestSign.AttemptKey);
            m_Session.Pause();
            Assert.IsFalse(m_Session.SaveSignCheckpoint());
            Assert.IsTrue(m_Session.LeaveSign());
            yield return WaitUntil(() => m_Session.State == Screen.Menu, "unable to save but still playable");
            CollectionAssert.AreEqual(future, File.ReadAllBytes(CheckpointPath));
            CollectionAssert.AreEqual(prints, File.ReadAllBytes(ProfilePath));
            CollectionAssert.AreEqual(options, File.ReadAllBytes(SettingsPath));
        }

        SignPrint SeedBest()
        {
            var best = new SignPrint(23, 7, 0, SignPattern.Mask(0), SignPattern.Mask(1), SignPattern.Mask(2), Guid.NewGuid());
            Assert.IsTrue(Profile.RecordBest(best).Committed);
            Assert.IsTrue(Profile.SaveSettings(Options).Committed);
            return best;
        }

        IEnumerator OpenMenu()
        {
            SceneManager.LoadScene("Workshop", LoadSceneMode.Single);
            yield return null;
            m_Session = UnityEngine.Object.FindFirstObjectByType<WorkshopSession>();
            Assert.IsNotNull(m_Session);
            yield return WaitUntil(() => m_Session.State == Screen.Menu, "workshop menu");
            m_Session.UseIsolatedProfileForTests(m_Directory);
        }

        IEnumerator TearDownWorkshop()
        {
            var scene = SceneManager.GetActiveScene();
            if (scene.name == "Workshop")
            {
                SceneManager.SetActiveScene(SceneManager.CreateScene("AfterS06Checkpoint"));
                yield return SceneManager.UnloadSceneAsync(scene);
                yield return null;
            }
            Assert.AreEqual(1f, Time.timeScale);
        }

        IEnumerator StartOrder()
        {
            Assert.IsTrue(m_Session.BeginSign());
            yield return WaitUntil(() => m_Session.State == Screen.SignPlaying && Sign.Ready, "new order");
        }

        IEnumerator SplitDamagedTray(Action<int3, int3, byte> expected)
        {
            CarveEntire(Sign.Cover);
            CarveEntire(Sign.WideGate);
            yield return WaitUntil(() => Sign.Unlocked && Sign.GateOpen && Sign.Ready &&
                Em.HasComponent<PhysicsVelocity>(Sign.Tray), "latches opened and tray mobile");
            Entity tray = Sign.Tray;
            int3 missing = new int3(0, 0, 0), scratched = new int3(1, 0, 0);
            Assert.IsTrue(SignPattern.IsMarked(1, missing.x, missing.y));
            Assert.IsTrue(SignPattern.IsMarked(1, scratched.x, scratched.y));
            int3 at = Sign.SectionOrigin(1);
            Carve(tray, (float3)(at + missing) + .5f, new float3(.25f), 100000f);
            Carve(tray, (float3)(at + scratched) + .5f, new float3(.25f), 1f);
            yield return WaitUntil(() => !Solid(tray, at + missing) && Sign.Ready, "original cell removed with neighboring wear");
            byte wear = WearAt(tray, at + scratched);
            Assert.Greater(wear, 0);
            Player.Recenter(Em.GetComponentData<LocalTransform>(tray).Position + new float3(0, 0, -1.15f));
            Assert.IsTrue(Sign.TryReleaseTray());
            yield return WaitUntil(() => Sign.Ready, "split sections");
            Assert.IsFalse(Em.HasComponent<VoxelVolumeHeader>(tray), "Consumed tray must not duplicate originals");
            var middle = Sign.SectionEntity(1);
            Assert.IsFalse(Solid(middle, missing));
            Assert.AreEqual(wear, WearAt(middle, scratched));
            expected(missing, scratched, wear);
        }

        void Seat(int slot)
        {
            Entity e = Sign.SectionEntity(slot);
            var point = Sign.DockPoint(slot);
            Player.Recenter(point + new float3(0, 0, -1.15f));
            Em.SetComponentData(Player.Player, new HeldObject { Target = e });
            Em.SetComponentData(e, LocalTransform.FromPosition(point));
            if (Em.HasComponent<PhysicsVelocity>(e))
                Em.SetComponentData(e, default(PhysicsVelocity));
            Assert.IsTrue(Sign.TryPlace(e), "seat slot " + slot);
        }

        int CountVolumes()
        {
            using var query = Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelVolumeHeader>());
            return query.CalculateEntityCount();
        }

        bool Solid(Entity entity, int3 cell)
        {
            var h = Em.GetComponentData<VoxelVolumeHeader>(entity);
            return VoxelVolumeFactory.GetArena(Em).IsSolid(h.ArenaMacroOffset, h.BrickDims, cell);
        }

        byte WearAt(Entity entity, int3 cell)
        {
            var h = Em.GetComponentData<VoxelVolumeHeader>(entity);
            var arena = VoxelVolumeFactory.GetArena(Em);
            uint brick = arena.GetBrickHandle(h.ArenaMacroOffset, h.BrickDims, cell >> 3);
            return brick == VoxelArena.EmptyHandle || !arena.HasDamage((int)brick) ? (byte)0 :
                arena.GetOrCreateDamage((int)brick).Get(VoxelBitMath.BitIndex(cell & 7));
        }

        void CarveEntire(Entity e)
        {
            var h = Em.GetComponentData<VoxelVolumeHeader>(e);
            Carve(e, (float3)h.VoxelDims * .5f, (float3)h.VoxelDims * .5f + .25f, 100000f);
        }

        // Inject the damage request and interaction intent, not the resulting state.
        void Carve(Entity entity, float3 gridCenter, float3 gridHalf, float energy)
        {
            var h = Em.GetComponentData<VoxelVolumeHeader>(entity);
            var pose = Em.GetComponentData<LocalTransform>(entity);
            var origin = Em.GetComponentData<VoxelLocalBounds>(entity).GridOriginOffset;
            using var stream = Em.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            stream.GetSingletonBuffer<VoxelDamageCommand>().Add(VoxelDamageCommand.Obb(entity,
                pose.TransformPoint(origin + h.VoxelSize * gridCenter), h.VoxelSize * pose.Scale * gridHalf,
                pose.Rotation, energy, 0f));
        }

        static IEnumerator WaitUntil(Func<bool> predicate, string reason)
        {
            var end = Time.realtimeSinceStartupAsDouble + 35;
            while (!predicate() && Time.realtimeSinceStartupAsDouble < end) yield return null;
            Assert.IsTrue(predicate(), reason);
        }
    }
}
#endif

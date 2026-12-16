using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.Sandbox;

namespace VoxelTear.Tests.EditMode
{
    public sealed class S06CheckpointStoreTests
    {
        const string Prefix = "VoxelTear-S06-store-";
        const string CurrentHeader = "VT-WORKSHOP-CHECKPOINT 1";
        const string Level = "level=workshop.signboard:1";
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        string m_Directory;
        string Primary => Path.Combine(m_Directory, WorkshopCheckpointStore.FileName);
        string Backup => Primary + ".bak";
        string ProfilePath => Path.Combine(m_Directory, WorkshopProfileStore.ProfileFileName);
        string SettingsPath => Path.Combine(m_Directory, WorkshopProfileStore.SettingsFileName);
        WorkshopCheckpointStore Fresh() => new WorkshopCheckpointStore(m_Directory);
        WorkshopProfileStore Profile => new WorkshopProfileStore(m_Directory);

        [SetUp]
        public void CreateIsolatedDirectory()
        {
            m_Directory = Path.Combine(Path.GetFullPath(Path.GetTempPath()), Prefix + Guid.NewGuid().ToString("N") + "-\u041f\u0440\u043e\u0431\u0430");
            Assert.IsFalse(Directory.Exists(m_Directory), "Use a new nonce, never the live player profile");
            Directory.CreateDirectory(m_Directory);
        }

        [TearDown]
        public void DeleteOnlyIsolatedFiles()
        {
            if (m_Directory == null) return;
            var directory = new DirectoryInfo(m_Directory);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Assert.AreEqual(temp, directory.Parent.FullName);
            StringAssert.StartsWith(Prefix, directory.Name);
            if (!directory.Exists) return;
            Assert.That(directory.Attributes & FileAttributes.ReparsePoint, Is.EqualTo((FileAttributes)0));
            foreach (var file in directory.EnumerateFileSystemInfos())
            {
                Assert.That(file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint), Is.EqualTo((FileAttributes)0));
                file.Delete();
            }
            directory.Delete();
        }

        [Test]
        public void StaleRevisionAndInterruptedWriterCannotDestroyCurrentCheckpointOrItsBackup()
        {
            var first = Snapshot(wear: 7);
            Saved(Fresh().Save(first, Guid.Empty));
            var head = Snapshot(first.AttemptKey, wear: 29);
            Saved(Fresh().Save(head, first.Revision));
            var primary = File.ReadAllBytes(Primary);
            var backup = File.ReadAllBytes(Backup);
            var third = Snapshot(first.AttemptKey, wear: 61);
            Assert.IsFalse(Fresh().Save(third, first.Revision).Committed, "Old callers cannot replace a newer snapshot");

            bool interrupted = false;
            var failing = new WorkshopCheckpointStore(m_Directory, stage =>
            {
                if (stage != SaveStage.BeforeCommit) return;
                interrupted = true;
                throw new IOException("Simulated interrupted checkpoint write");
            });
            Assert.IsFalse(failing.Save(third, head.Revision).Committed);
            Assert.IsTrue(interrupted);
            SameFiles(primary, backup);
            SameSnapshot(head, Fresh().Resumable().Value);

            Saved(Fresh().Save(third, head.Revision));
            SameSnapshot(third, Fresh().Resumable().Value);
            CollectionAssert.AreEqual(primary, File.ReadAllBytes(Backup));
        }

        [Test]
        public void ActualWriterLeaseContentionLeavesBothCopiesUntouchedAndRetryWorks()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                Assert.Ignore("Uses Win32 file sharing denial");
            var first = Snapshot(wear: 7);
            Saved(Fresh().Save(first, Guid.Empty));
            var second = Snapshot(first.AttemptKey, wear: 23);
            Saved(Fresh().Save(second, first.Revision));
            var primary = File.ReadAllBytes(Primary);
            var backup = File.ReadAllBytes(Backup);
            var pending = Snapshot(first.AttemptKey, wear: 45);
            using (new FileStream(Primary + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.IsFalse(Fresh().Save(pending, second.Revision).Committed);
            SameFiles(primary, backup);
            Saved(Fresh().Save(pending, second.Revision));
            SameSnapshot(pending, Fresh().Resumable().Value);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DamagedCheckpointRecoversOnlyCompatibleBackupOrFailsClosed(bool bothCorrupt)
        {
            SeedBestAndSettings(out var bestBytes, out var settingsBytes);
            var first = Snapshot(wear: 8);
            Saved(Fresh().Save(first, Guid.Empty));
            var head = Snapshot(first.AttemptKey, wear: 36);
            Saved(Fresh().Save(head, first.Revision));
            var prior = File.ReadAllBytes(Primary);
            byte[] torn = new byte[prior.Length / 2];
            Array.Copy(prior, torn, torn.Length);
            File.WriteAllBytes(Primary, torn);
            if (bothCorrupt) File.WriteAllBytes(Backup, new byte[] { 255, 12, 123 });
            var backup = File.ReadAllBytes(Backup);

            var resumable = Fresh().Resumable();
            if (bothCorrupt)
            {
                Assert.AreEqual(StoreStatus.Corrupt, resumable.Status);
                Assert.IsNull(resumable.Value, "No geometry is inferred from a torn record");
            }
            else
            {
                Assert.AreEqual(StoreStatus.Backup, resumable.Status);
                SameSnapshot(first, resumable.Value);
            }
            SameFiles(torn, backup);
            AssertOtherFiles(bestBytes, settingsBytes);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FutureCheckpointOrMapNeverOverwritesOlderCompatibleData(bool newerMapInBackup)
        {
            SeedBestAndSettings(out var bestBytes, out var settingsBytes);
            var first = Snapshot(wear: 8);
            Saved(Fresh().Save(first, Guid.Empty));
            var head = Snapshot(first.AttemptKey, wear: 36);
            Saved(Fresh().Save(head, first.Revision));
            if (newerMapInBackup)
            {
                var body = BodyOf(Backup);
                Assert.That(body, Does.Contain(Level + "\n"), "Otherwise the test is not injecting a new map version");
                WriteEnvelope(Backup, body.Replace(Level + "\n", "level=workshop.signboard:99\n"));
            }
            else
            {
                StringAssert.StartsWith(CurrentHeader + "\n", File.ReadAllText(Primary, Utf8));
                File.WriteAllText(Primary, CurrentHeader.Replace(" 1", " 99") + "\nfuture payload", Utf8);
            }
            var primary = File.ReadAllBytes(Primary);
            var backup = File.ReadAllBytes(Backup);
            Assert.AreEqual(StoreStatus.Future, Fresh().Load().Status);
            Assert.IsNull(Fresh().Resumable().Value, "Don't resume stale geometry from a newer map/session");
            Assert.IsFalse(Fresh().Save(Snapshot(first.AttemptKey, wear: 93), head.Revision).Committed);
            Assert.IsFalse(Fresh().Consume(first.AttemptKey).Committed, "Disposal must not erase a newer map");
            SameFiles(primary, backup);
            AssertOtherFiles(bestBytes, settingsBytes);
        }

        [Test]
        public void AbandonLeavesNoCreditAndCannotReviveFromTheRotatedBackup()
        {
            SeedBestAndSettings(out var bestBytes, out var settingsBytes);
            var first = Snapshot(wear: 4);
            Saved(Fresh().Save(first, Guid.Empty));
            var head = Snapshot(first.AttemptKey, wear: 28);
            Saved(Fresh().Save(head, first.Revision));
            Assert.IsTrue(Fresh().Consume(first.AttemptKey).Committed);
            Assert.IsNull(Fresh().Resumable().Value);
            Assert.AreEqual(AttemptReceipt.Missing, Profile.CheckAttempt(first.AttemptKey));
            AssertOtherFiles(bestBytes, settingsBytes);

            // A failed write or damaged primary after a normal abandon must not revive the finished snapshot.
            File.WriteAllText(Primary, "torn terminal marker\n", Utf8);
            Assert.IsNull(Fresh().Resumable().Value);
            Assert.AreEqual(AttemptReceipt.Missing, Profile.CheckAttempt(first.AttemptKey));
            AssertOtherFiles(bestBytes, settingsBytes);
        }

        [Test]
        public void NonWinningReceiptAndUncertainReceiptBothBlockAnOldCheckpoint()
        {
            SeedBestAndSettings(out _, out var settingsBytes);
            var checkpoint = Snapshot(wear: 21);
            Saved(Fresh().Save(checkpoint, Guid.Empty));
            Assert.AreEqual(AttemptReceipt.Missing, Profile.CheckAttempt(checkpoint.AttemptKey));
            SameSnapshot(checkpoint, Fresh().Resumable().Value);
            var checkpointBytes = File.ReadAllBytes(Primary);
            var previousBest = Profile.LoadBest().Value;
            var worse = new SignPrint(checkpoint.AttemptId, 7, 0, SignPattern.Mask(0) & (SignPattern.Mask(0) - 1),
                SignPattern.Mask(1), SignPattern.Mask(2), checkpoint.AttemptKey);
            Assert.AreEqual(WriteStatus.Unchanged, Profile.RecordBest(worse).Status);
            Assert.AreEqual(previousBest.AttemptKey, Profile.LoadBest().Value.AttemptKey);
            Assert.AreEqual(2, Profile.LoadBest().ReceiptCount);
            Assert.AreEqual(AttemptReceipt.Recorded, Profile.CheckAttempt(checkpoint.AttemptKey));
            Assert.IsNull(Fresh().Resumable().Value, "Not the best is still finished");
            CollectionAssert.AreEqual(checkpointBytes, File.ReadAllBytes(Primary));

            // Simulate interruption after result commit but before checkpoint consumption, then damage the
            // newer profile copy. Its older backup lacks the receipt and therefore cannot prove absence.
            File.WriteAllText(ProfilePath, "damaged newest receipt list", Utf8);
            Assert.AreEqual(StoreStatus.Backup, Profile.LoadBest().Status);
            Assert.AreEqual(AttemptReceipt.Uncertain, Profile.CheckAttempt(checkpoint.AttemptKey));
            Assert.IsNull(Fresh().Resumable().Value);
            CollectionAssert.AreEqual(checkpointBytes, File.ReadAllBytes(Primary));
            CollectionAssert.AreEqual(settingsBytes, File.ReadAllBytes(SettingsPath));
        }


        [TestCase("air-wear")]
        [TestCase("unapproved-material")]
        [TestCase("missing-seated-part")]
        [TestCase("nonempty-terminal")]
        [TestCase("split-as-tray")]
        public void RehashedImpossibleWorldIsNotRestored(string corruption)
        {
            var first = Snapshot(wear: 6);
            Saved(Fresh().Save(first, Guid.Empty));
            var second = Snapshot(first.AttemptKey, wear: 54);
            Saved(Fresh().Save(second, first.Revision));
            var previous = File.ReadAllBytes(Backup);
            var lines = BodyOf(Primary).Split('\n');
            Assert.AreEqual("parts=7", lines[3]);
            var head = lines[2].Split(' ');
            Assert.AreEqual(6, head.Length);
            const int middle = 4 + (int)SignCheckpointPart.Section2;
            var section = Convert.FromBase64String(lines[middle]);
            switch (corruption)
            {
                case "air-wear":
                    Assert.AreEqual(0, section[0]);
                    section[1] = 37;
                    lines[middle] = Convert.ToBase64String(section);
                    break;
                case "unapproved-material":
                    Assert.AreEqual(VoxelMaterialIds.HardWood, section[2]);
                    section[2] = VoxelMaterialIds.Brick;
                    lines[middle] = Convert.ToBase64String(section);
                    break;
                case "missing-seated-part":
                    head[4] = "02";
                    lines[middle] = "-";
                    break;
                case "nonempty-terminal":
                    head[3] = "08";
                    head[4] = "00";
                    break;
                case "split-as-tray":
                    head[3] = "06";
                    head[4] = "07";
                    break;
            }
            lines[2] = string.Join(" ", head);
            WriteEnvelope(Primary, string.Join("\n", lines));
            var corrupted = File.ReadAllBytes(Primary);
            var load = Fresh().Resumable();
            Assert.AreEqual(StoreStatus.Backup, load.Status, "A valid checksum is not proof of lawful game geometry");
            SameSnapshot(first, load.Value);
            SameFiles(corrupted, previous);
        }

        static SignCheckpoint Snapshot(Guid attempt = default, byte wear = 11)
        {
            var volumes = new byte[7][];
            for (int slot = 0; slot < SignPattern.Count; slot++)
            {
                var role = (SignCheckpointPart)(slot + 1);
                var d = SignCheckpoint.Dimensions(role);
                var bytes = volumes[slot + 1] = new byte[2 * d.x * d.y * d.z];
                for (int y = 0; y < d.y; y++)
                for (int x = 0; x < d.x; x++)
                {
                    int i = 2 * (x + d.x * y);
                    bytes[i + 2 * d.x * d.y] = VoxelMaterialIds.SoftWood;
                    if (SignPattern.IsMarked(slot, x, y))
                        bytes[i] = VoxelMaterialIds.HardWood;
                }
                if (slot == 1)
                {
                    bytes[0] = 0; // lost original at (0,0,0)
                    bytes[3] = wear; // nonlethal damage at original (1,0,0)
                }
            }
            var p = new SignCheckpoint(Guid.NewGuid(), attempt == Guid.Empty ? Guid.NewGuid() : attempt,
                17, true, true, true, 1, 0, volumes);
            Assert.IsTrue(p.Valid, "The independently constructed fixture represents a feasible order");
            return p;
        }

        void SeedBestAndSettings(out byte[] bestBytes, out byte[] settingsBytes)
        {
            var best = new SignPrint(5, 7, 0, SignPattern.Mask(0), SignPattern.Mask(1),
                SignPattern.Mask(2), Guid.NewGuid());
            Saved(Profile.RecordBest(best));
            Saved(Profile.SaveSettings(new WorkshopSettings(.22f, 81, true, .47f)));
            bestBytes = File.ReadAllBytes(ProfilePath);
            settingsBytes = File.ReadAllBytes(SettingsPath);
        }

        void AssertOtherFiles(byte[] best, byte[] settings)
        {
            CollectionAssert.AreEqual(best, File.ReadAllBytes(ProfilePath));
            CollectionAssert.AreEqual(settings, File.ReadAllBytes(SettingsPath));
            Assert.AreEqual(1, Profile.LoadBest().ReceiptCount);
        }

        void SameFiles(byte[] primary, byte[] backup)
        {
            CollectionAssert.AreEqual(primary, File.ReadAllBytes(Primary));
            CollectionAssert.AreEqual(backup, File.ReadAllBytes(Backup));
        }

        static void SameSnapshot(SignCheckpoint expected, SignCheckpoint actual)
        {
            Assert.IsNotNull(actual);
            Assert.IsTrue(actual.Valid);
            Assert.IsFalse(actual.Terminal);
            Assert.AreEqual(expected.AttemptKey, actual.AttemptKey);
            Assert.AreEqual(expected.AttemptId, actual.AttemptId);
            Assert.AreEqual(expected.Revision, actual.Revision);
            Assert.AreEqual(expected.Separated, actual.Separated);
            Assert.AreEqual(expected.Unlocked, actual.Unlocked);
            Assert.AreEqual(expected.GateOpen, actual.GateOpen);
            Assert.AreEqual(expected.SeatedMask, actual.SeatedMask);
            Assert.AreEqual(expected.ReplacementMask, actual.ReplacementMask);
            for (int slot = 0; slot < SignPattern.Count; slot++)
            {
                var role = (SignCheckpointPart)(slot + 1);
                Assert.IsTrue(actual.Has(role));
                var d = SignCheckpoint.Dimensions(role);
                for (int z = 0; z < d.z; z++)
                for (int y = 0; y < d.y; y++)
                for (int x = 0; x < d.x; x++)
                {
                    var p = new int3(x, y, z);
                    Assert.AreEqual(expected.Material(role, p), actual.Material(role, p));
                    Assert.AreEqual(expected.Wear(role, p), actual.Wear(role, p));
                }
            }
            Assert.IsFalse(actual.Has(SignCheckpointPart.Tray));
            Assert.IsFalse(actual.Has(SignCheckpointPart.Cover));
            Assert.IsFalse(actual.Has(SignCheckpointPart.GateLatch));
            Assert.IsFalse(actual.Has(SignCheckpointPart.GateBody));
        }

        static void Saved<T>(StoreWrite<T> outcome)
        {
            Assert.AreEqual(WriteStatus.Saved, outcome.Status);
            Assert.IsTrue(outcome.Committed);
        }

        static string BodyOf(string path)
        {
            var text = File.ReadAllText(path, Utf8);
            int footer = text.LastIndexOf("sha256=", StringComparison.Ordinal);
            Assert.Greater(footer, 0);
            return text.Substring(0, footer);
        }

        static void WriteEnvelope(string path, string body)
        {
            using var sha = SHA256.Create();
            string digest = BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(body))).Replace("-", "").ToLowerInvariant();
            File.WriteAllText(path, body + "sha256=" + digest + "\n", Utf8);
        }
    }
}

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using VoxelTear.Sandbox;

namespace VoxelTear.Tests.EditMode
{
    public sealed class S01S05ProfileStoreTests
    {
        const string Prefix = "VoxelTear-S01S05-";
        const string CurrentSignHeader = "VT-WORKSHOP-SIGN 1";
        const string CurrentSettingsHeader = "VT-WORKSHOP-SETTINGS 1";
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        string m_TempParent, m_Directory;
        string Primary => Path.Combine(m_Directory, WorkshopProfileStore.ProfileFileName);
        string Backup => Primary + ".bak";
        string Settings => Path.Combine(m_Directory, WorkshopProfileStore.SettingsFileName);
        WorkshopProfileStore Fresh() => new WorkshopProfileStore(m_Directory);

        [SetUp]
        public void CreateIsolatedProfileDirectory()
        {
            m_TempParent = Path.Combine(Path.GetFullPath(Path.GetTempPath()), Prefix + Guid.NewGuid().ToString("N"));
            m_Directory = Path.Combine(m_TempParent, "Проверка профиля");
            Directory.CreateDirectory(m_Directory);
        }

        [TearDown]
        public void RemoveIsolatedProfileDirectory()
        {
            if (string.IsNullOrEmpty(m_TempParent)) return;
            var path = Path.GetFullPath(m_TempParent);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Assert.AreEqual(temp, Directory.GetParent(path).FullName);
            StringAssert.StartsWith(Prefix, Path.GetFileName(path));
            if (Directory.Exists(path))
            {
                Assert.That(File.GetAttributes(path) & FileAttributes.ReparsePoint, Is.EqualTo((FileAttributes)0));
                Directory.Delete(path, true);
            }
        }

        [Test]
        public void CanonicalVersionOneFixturesCanBeReadAndDisplayReplacementCells()
        {
            // Construct bytes without the production writer. This is also a positive control for malformed fixtures.
            var expected = new SignPrint(57, 0b111, 0b010, SignPattern.Mask(0), 0, SignPattern.Mask(2),
                Guid.ParseExact("02714c5e20fe49d6a3ceccb0fa00a001", "N"));
            WriteText(Primary, ValidEnvelope(CurrentSignHeader, expected, expected.AttemptKey));
            WriteText(Settings, Envelope(CurrentSettingsHeader + "\ncontrols=ru-RU keyboard.mouse.v1\nview=0.215 85 1 0.5\n"));
            var profile = Fresh().LoadBest();
            Assert.AreEqual(StoreStatus.Loaded, profile.Status);
            Assert.AreEqual(1, profile.ReceiptCount);
            SamePaper(expected, profile.Value);
            Assert.IsTrue(profile.Value.IsReplacement(1));
            Assert.IsFalse(profile.Value.WithoutLoss);
            var settings = Fresh().LoadSettings();
            Assert.AreEqual(StoreStatus.Loaded, settings.Status);
            SameSettings(new WorkshopSettings(0.215f, 85f, true, 0.5f), settings.Value);
        }

        [Test]
        public void ACanonicalRecordForAnotherLevelVersionCannotBeDowngraded()
        {
            var print = Print();
            var body = CanonicalBody(CurrentSignHeader, print.AttemptKey, 1, 0,
                print.Cells(0), print.Cells(1), print.Cells(2), print.AttemptKey)
                .Replace("level=workshop.signboard:1\n", "level=workshop.signboard:42\n");
            WriteText(Primary, Envelope(body));
            var original = File.ReadAllBytes(Primary);
            Assert.AreEqual(StoreStatus.Future, Fresh().LoadBest().Status);
            Assert.AreEqual(WriteStatus.Protected, Fresh().RecordBest(Print()).Status);
            AssertFile(original, Primary);
        }

        [Test]
        public void ValidatedScratchCannotOverwriteACanonicalFileChangedDuringCommit()
        {
            SeedTwoCopies(Print(losses: 2));
            byte[] previousBackup = File.ReadAllBytes(Backup);
            var competing = Utf8.GetBytes("VT-WORKSHOP-SIGN 42\nnewer client writes here");
            bool reached = false;
            var store = new WorkshopProfileStore(m_Directory, stage =>
            {
                if (stage != SaveStage.BeforeCommit) return;
                reached = true;
                // Simulate a non-cooperating process changing the target after the staged file is verified.
                File.WriteAllBytes(Primary, competing);
            });
            var result = store.RecordBest(Print());
            Assert.IsTrue(reached);
            Assert.AreEqual(WriteStatus.Failed, result.Status);
            Assert.IsFalse(result.Committed);
            AssertFile(competing, Primary);
            AssertFile(previousBackup, Backup);
            Assert.AreEqual(StoreStatus.Future, Fresh().LoadBest().Status);
        }

        [Test]
        public void FirstLaunchReadsMissing_AbandonedStagingIsNotAReceipt_AndFreshReaderRestoresPaper()
        {
            var print = Print(losses: 2);
            Assert.AreEqual(StoreStatus.Missing, Fresh().LoadBest().Status);
            Assert.AreEqual(StoreStatus.Missing, Fresh().LoadSettings().Status);
            var staged = Primary + ".tmp-" + Guid.NewGuid().ToString("N");
            WriteText(staged, ValidEnvelope("VT-WORKSHOP-SIGN 1", print, print.AttemptKey));

            Assert.AreEqual(StoreStatus.Missing, Fresh().LoadBest().Status);
            Assert.IsFalse(File.Exists(Primary), "Reading an uncommitted temporary file must not create a profile");
            Saved(Fresh().RecordBest(print));
            var snapshot = Fresh().LoadBest();
            Assert.AreEqual(StoreStatus.Loaded, snapshot.Status);
            Assert.AreEqual(1, snapshot.ReceiptCount);
            SamePaper(print, snapshot.Value);
            Assert.IsTrue(File.ReadAllText(Primary, Utf8).StartsWith(CurrentSignHeader + "\n", StringComparison.Ordinal));
        }

        [TestCase((int)SaveStage.TempCreated)]
        [TestCase((int)SaveStage.TempFlushed)]
        [TestCase((int)SaveStage.TempValidated)]
        [TestCase((int)SaveStage.BeforeCommit)]
        public void WriteInterruptionPreservesBothGoodCopies_AndTheSameReceiptCanRetry(int phase)
        {
            var previous = Print(losses: 2);
            SeedTwoCopies(previous);
            var a = File.ReadAllBytes(Primary);
            var b = File.ReadAllBytes(Backup);
            var next = Print();
            bool hit = false;
            var interrupted = new WorkshopProfileStore(m_Directory, stage =>
            {
                if ((int)stage != phase) return;
                hit = true;
                throw new IOException("Тест прерывания записи профиля");
            });
            var refused = interrupted.RecordBest(next);

            Assert.IsTrue(hit, "The requested write checkpoint was not reached");
            Assert.AreEqual(WriteStatus.Failed, refused.Status);
            Assert.IsFalse(refused.Committed);
            SamePaper(previous, refused.Value);
            AssertFile(a, Primary);
            AssertFile(b, Backup);
            var after = Fresh().LoadBest();
            SamePaper(previous, after.Value);
            Assert.AreEqual(2, after.ReceiptCount, "A failed save cannot consume the receipt");

            Saved(Fresh().RecordBest(next));
            var committed = Fresh().LoadBest();
            SamePaper(next, committed.Value);
            Assert.AreEqual(3, committed.ReceiptCount);
            AssertFile(a, Backup);
            var bytes = File.ReadAllBytes(Primary);
            Unchanged(Fresh().RecordBest(next));
            AssertFile(bytes, Primary);
            Assert.AreEqual(3, Fresh().LoadBest().ReceiptCount);
        }

        [Test]
        public void WindowsFilesystemDenialAtReplaceDoesNotDamageProfileOrBackup()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                Assert.Ignore("Exercise Win32 sharing restrictions.");
            var previous = Print(losses: 2);
            SeedTwoCopies(previous);
            var a = File.ReadAllBytes(Primary);
            var b = File.ReadAllBytes(Backup);
            var next = Print();

            // Read sharing permits verification but denies write/delete sharing of the live target.
            using (File.Open(Primary, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var refused = Fresh().RecordBest(next);
                Assert.AreEqual(WriteStatus.Failed, refused.Status);
                Assert.IsFalse(refused.Committed);
            }
            AssertFile(a, Primary);
            AssertFile(b, Backup);
            Assert.AreEqual(2, Fresh().LoadBest().ReceiptCount);
            Saved(Fresh().RecordBest(next));
            SamePaper(next, Fresh().LoadBest().Value);
        }

        [Test]
        public void NonDirectoryCannotBecomeAProfileRootOrReplaceUnrelatedBytes()
        {
            var path = Path.Combine(m_TempParent, "файл вместо каталога");
            var sentinel = Utf8.GetBytes("содержимое, не принадлежащее профилю");
            File.WriteAllBytes(path, sentinel);
            var store = new WorkshopProfileStore(path);
            var denied = store.RecordBest(Print());
            Assert.IsFalse(denied.Committed);
            AssertFile(sentinel, path);
        }

        [Test]
        public void ScratchDamagedAfterValidationIsNotAllowedToRotateTheBackup()
        {
            var previous = Print(losses: 2);
            SeedTwoCopies(previous);
            var primary = File.ReadAllBytes(Primary);
            var backup = File.ReadAllBytes(Backup);
            var newBest = Print();
            bool altered = false;
            var store = new WorkshopProfileStore(m_Directory, stage =>
            {
                if (stage != SaveStage.BeforeCommit) return;
                var scratch = Directory.GetFiles(m_Directory, WorkshopProfileStore.ProfileFileName + ".tmp-*");
                Assert.AreEqual(1, scratch.Length);
                WriteText(scratch[0], "temp damaged after the initial check");
                altered = true;
            });

            var result = store.RecordBest(newBest);
            Assert.IsTrue(altered);
            Assert.AreEqual(WriteStatus.Failed, result.Status);
            Assert.IsFalse(result.Committed);
            AssertFile(primary, Primary);
            AssertFile(backup, Backup);
            SamePaper(previous, Fresh().LoadBest().Value);
            Saved(Fresh().RecordBest(newBest));
            SamePaper(newBest, Fresh().LoadBest().Value);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ANewLevelOrControlsVersionWithADifferentShapeProtectsTheBackup(bool profile)
        {
            if (profile)
            {
                var previous = Print(losses: 2);
                SeedTwoCopies(previous);
                var primary = File.ReadAllBytes(Primary);
                var b = Utf8.GetBytes(Envelope(CurrentSignHeader + "\nlevel=workshop.signboard:2\nopaque format\n"));
                File.WriteAllBytes(Backup, b);

                Assert.AreEqual(StoreStatus.Future, Fresh().LoadBest().Status);
                var result = Fresh().RecordBest(Print());
                Assert.AreEqual(WriteStatus.Protected, result.Status);
                Assert.IsFalse(result.Committed);
                AssertFile(primary, Primary);
                AssertFile(b, Backup);
            }
            else
            {
                var known = new WorkshopSettings(0.21f, 75f, false, 0.42f);
                Saved(Fresh().SaveSettings(known));
                var primary = File.ReadAllBytes(Settings);
                // No v1 view row. A future controls schema is not required to retain it.
                var b = Utf8.GetBytes(Envelope(CurrentSettingsHeader + "\ncontrols=ru-RU keyboard.mouse.v2\n"));
                File.WriteAllBytes(Settings + ".bak", b);

                Assert.AreEqual(StoreStatus.Future, Fresh().LoadSettings().Status);
                var result = Fresh().SaveSettings(new WorkshopSettings(0.22f, 76f, true, 0.5f));
                Assert.AreEqual(WriteStatus.Protected, result.Status);
                Assert.IsFalse(result.Committed);
                AssertFile(primary, Settings);
                AssertFile(b, Settings + ".bak");
            }
        }

        [TestCase("truncated")]
        [TestCase("truncated-header")]
        [TestCase("invalid UTF-8")]
        [TestCase("checksum")]
        [TestCase("missing")]
        public void InvalidMainRecoversPreviousGoodPaperWithoutPromotingAnOrphan_DurableRepairKeepsBackup(string damage)
        {
            var older = Print(losses: 5);
            var newer = Print(losses: 3);
            Saved(Fresh().RecordBest(older));
            Saved(Fresh().RecordBest(newer));
            var good = File.ReadAllBytes(Backup);
            var current = File.ReadAllBytes(Primary);
            switch (damage)
            {
                case "truncated":
                    var cut = new byte[current.Length / 2];
                    Array.Copy(current, cut, cut.Length);
                    File.WriteAllBytes(Primary, cut);
                    break;
                case "truncated-header": WriteText(Primary, "VT-WORKSHOP-SIGN "); break;
                case "invalid UTF-8": File.WriteAllBytes(Primary, new byte[] { 0xff, 0xf7, 0xc0, 0x80 }); break;
                case "checksum":
                    int digest = Array.LastIndexOf(current, (byte)'=') + 1;
                    current[digest] = current[digest] == (byte)'0' ? (byte)'1' : (byte)'0';
                    File.WriteAllBytes(Primary, current);
                    break;
                case "missing": File.Delete(Primary); break;
            }
            var broken = File.Exists(Primary) ? File.ReadAllBytes(Primary) : null;
            var interrupted = Print();
            WriteText(Primary + ".tmp-" + Guid.NewGuid().ToString("N"),
                ValidEnvelope(CurrentSignHeader, interrupted, interrupted.AttemptKey));
            var recovered = Fresh().LoadBest();
            Assert.AreEqual(StoreStatus.Backup, recovered.Status);
            SamePaper(older, recovered.Value);
            Assert.AreEqual(1, recovered.ReceiptCount);
            if (broken == null) Assert.IsFalse(File.Exists(Primary)); else AssertFile(broken, Primary);
            AssertFile(good, Backup);

            var repaired = Print(losses: 1);
            Saved(Fresh().RecordBest(repaired));
            SamePaper(repaired, Fresh().LoadBest().Value);
            AssertFile(good, Backup);
            WriteText(Primary, "still not a valid profile");
            var twiceRecovered = Fresh().LoadBest();
            Assert.AreEqual(StoreStatus.Backup, twiceRecovered.Status);
            SamePaper(older, twiceRecovered.Value);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void FutureVersionInEitherCopyIsProtectedEvenIfTheOtherCopyIsUsable(bool mainIsFuture)
        {
            SeedTwoCopies(Print(losses: 2));
            WriteText(mainIsFuture ? Primary : Backup, "VT-WORKSHOP-SIGN 99\nданные нового формата");
            var a = File.ReadAllBytes(Primary);
            var b = File.ReadAllBytes(Backup);

            var loaded = Fresh().LoadBest();
            Assert.AreEqual(StoreStatus.Future, loaded.Status);
            var readOnly = Fresh().RecordBest(Print());
            Assert.AreEqual(WriteStatus.Protected, readOnly.Status);
            Assert.IsFalse(readOnly.Committed);
            AssertFile(a, Primary);
            AssertFile(b, Backup);

            // Protected profile does not prevent writing a separately supported settings file.
            Saved(Fresh().SaveSettings(new WorkshopSettings(0.22f, 81f, true, 0.45f)));
            Assert.AreEqual(StoreStatus.Loaded, Fresh().LoadSettings().Status);
            AssertFile(a, Primary);
            AssertFile(b, Backup);
        }

        [TestCase("outside-grid")]
        [TestCase("decorative-hole")]
        [TestCase("replacement-marked-original")]
        [TestCase("missing-receipt")]
        [TestCase("duplicate-receipt")]
        [TestCase("excessive-count")]
        public void CorrectChecksumDoesNotAuthorizeImpossiblePrintsOrAReceiptMismatch(string invalid)
        {
            var good = Print(losses: 2);
            var backupPrint = SeedTwoCopies(good);
            var backupCopy = File.ReadAllBytes(Backup);
            var candidate = Print();
            var mask = SignPattern.Mask(0);
            byte replacement = 0;
            Guid receipt = candidate.AttemptKey;
            switch (invalid)
            {
                case "outside-grid": mask |= 1ul << (SignPattern.Width * SignPattern.Height); break;
                case "decorative-hole": mask |= FindHole(0); break;
                case "replacement-marked-original": replacement = 1; break;
                case "missing-receipt": receipt = Guid.NewGuid(); break;
            }
            var body = CanonicalBody(CurrentSignHeader, candidate.AttemptKey, candidate.AttemptId,
                replacement, mask, SignPattern.Mask(1), SignPattern.Mask(2), receipt);
            if (invalid == "duplicate-receipt") body = body.Replace("receipts=1\n", "receipts=2\n") + receipt.ToString("N") + "\n";
            if (invalid == "excessive-count") body = body.Replace("receipts=1\n", "receipts=2147483647\n");
            var text = Envelope(body);
            WriteText(Primary, text);
            var load = Fresh().LoadBest();
            Assert.AreEqual(StoreStatus.Backup, load.Status, "A checksummed but invalid record must not replace the valid paper");
            SamePaper(backupPrint, load.Value);
            AssertFile(backupCopy, Backup);
            AssertFile(Utf8.GetBytes(text), Primary);
        }

        [Test]
        public void FreshStoresKeepEveryReceiptOnce_AndAConflictingReplayCannotUpgradeATieOrWorseResult()
        {
            var first = Print(losses: 1, slot: 0); // All three attempts share the same display number.
            Saved(Fresh().RecordBest(first));
            var baseline = Fresh().LoadBest();
            Assert.AreEqual(1, baseline.ReceiptCount);
            SamePaper(first, baseline.Value);
            var unchanged = File.ReadAllBytes(Primary);
            Unchanged(Fresh().RecordBest(Print(key: first.AttemptKey)));
            AssertFile(unchanged, Primary);

            var tied = Print(losses: 1, slot: 1); // Equal count but DIFFERENT missing source cell.
            Assert.AreEqual(first.Original, tied.Original);
            Unchanged(Fresh().RecordBest(tied));
            Assert.AreEqual(2, Fresh().LoadBest().ReceiptCount);
            SamePaper(first, Fresh().LoadBest().Value);
            var worse = Print(losses: 6);
            Unchanged(Fresh().RecordBest(worse));
            Assert.AreEqual(3, Fresh().LoadBest().ReceiptCount);
            var result = File.ReadAllBytes(Primary);
            var goodBackup = File.ReadAllBytes(Backup);
            Unchanged(Fresh().RecordBest(Print(key: tied.AttemptKey)));
            Unchanged(Fresh().RecordBest(Print(key: worse.AttemptKey)));
            AssertFile(result, Primary);
            AssertFile(goodBackup, Backup);
            Assert.AreEqual(3, Fresh().LoadBest().ReceiptCount);
            SamePaper(first, Fresh().LoadBest().Value);

            var properUpgrade = Print();
            Saved(Fresh().RecordBest(properUpgrade));
            Assert.AreEqual(4, Fresh().LoadBest().ReceiptCount);
            SamePaper(properUpgrade, Fresh().LoadBest().Value);
            var incomplete = new SignPrint(1, 0b101, 0, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, Guid.NewGuid());
            Assert.AreEqual(WriteStatus.Invalid, Fresh().RecordBest(incomplete).Status);
            Assert.AreEqual(4, Fresh().LoadBest().ReceiptCount);
        }

        [Test]
        public void SettingsSurviveFreshOpenAndStaySeparateFromProgress_BothDirections()
        {
            var best = Print(losses: 2);
            SeedTwoCopies(best);
            var a = File.ReadAllBytes(Primary);
            var b = File.ReadAllBytes(Backup);
            var requested = new WorkshopSettings(0.295f, 83f, true, 0.41f);
            Saved(Fresh().SaveSettings(requested));
            var expected = Fresh().LoadSettings();
            Assert.AreEqual(StoreStatus.Loaded, expected.Status);
            SameSettings(requested, expected.Value);
            Assert.IsTrue(File.ReadAllText(Settings, Utf8).StartsWith(CurrentSettingsHeader + "\n", StringComparison.Ordinal));
            AssertFile(a, Primary);
            AssertFile(b, Backup);
            File.Delete(Settings); // An isolated test analogue of settings reset.
            Assert.AreEqual(StoreStatus.Missing, Fresh().LoadSettings().Status);
            SamePaper(best, Fresh().LoadBest().Value);
            AssertFile(a, Primary);
            AssertFile(b, Backup);

            Saved(Fresh().SaveSettings(requested));
            var settingsBytes = File.ReadAllBytes(Settings);
            Saved(Fresh().RecordBest(Print()));
            AssertFile(settingsBytes, Settings);
            WriteText(Primary, "Профиль повреждён");
            WriteText(Backup, "Резервная копия повреждена");
            Assert.AreEqual(StoreStatus.Corrupt, Fresh().LoadBest().Status);
            SameSettings(requested, Fresh().LoadSettings().Value);
            AssertFile(settingsBytes, Settings);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AStaleMigrationCannotOverwriteCurrentOrRecoveredSettings(bool useBackup)
        {
            var stale = Fresh();
            Assert.AreEqual(StoreStatus.Missing, stale.LoadSettings().Status);
            var legacy = new WorkshopSettings(0.16f, 76f, true, 0.47f);
            var chosenLater = new WorkshopSettings(0.22f, 85f, false, 0.68f);
            Saved(Fresh().MigrateSettingsIfMissing(legacy));
            SameSettings(legacy, Fresh().LoadSettings().Value);
            Saved(Fresh().SaveSettings(chosenLater));
            if (useBackup) WriteText(Settings, "corrupt settings, valid migrated backup");
            var main = File.ReadAllBytes(Settings);
            var backup = File.ReadAllBytes(Settings + ".bak");

            // This client saw Missing before another instance migrated and saved newer preferences.
            var result = stale.MigrateSettingsIfMissing(new WorkshopSettings(0.31f, 92f, true, 0.83f));
            Unchanged(result);
            var wanted = useBackup ? legacy : chosenLater;
            SameSettings(wanted, result.Value);
            var reopened = Fresh().LoadSettings();
            Assert.AreEqual(useBackup ? StoreStatus.Backup : StoreStatus.Loaded, reopened.Status);
            SameSettings(wanted, reopened.Value);
            AssertFile(main, Settings);
            AssertFile(backup, Settings + ".bak");
            Assert.AreEqual(StoreStatus.Missing, Fresh().LoadBest().Status);
        }

        [Test]
        public void FutureSettingsStayUntouchedWhileProgressCanStillSave()
        {
            var future = Utf8.GetBytes("VT-WORKSHOP-SETTINGS 999\nновые настройки");
            File.WriteAllBytes(Settings, future);
            Assert.AreEqual(StoreStatus.Future, Fresh().LoadSettings().Status);
            var denied = Fresh().SaveSettings(new WorkshopSettings(0.11f, 68f, false, 0.55f));
            Assert.AreEqual(WriteStatus.Protected, denied.Status);
            Assert.IsFalse(denied.Committed);
            AssertFile(future, Settings);
            var print = Print();
            Saved(Fresh().RecordBest(print));
            SamePaper(print, Fresh().LoadBest().Value);
            AssertFile(future, Settings);
        }

        SignPrint SeedTwoCopies(SignPrint current)
        {
            var previous = Print(losses: 8);
            Saved(Fresh().RecordBest(previous));
            Saved(Fresh().RecordBest(current));
            Assert.IsTrue(File.Exists(Backup), "A previous working copy must have been retained");
            return previous;
        }

        static SignPrint Print(int losses = 0, int slot = 0, Guid? key = null)
        {
            var masks = new[] { SignPattern.Mask(0), SignPattern.Mask(1), SignPattern.Mask(2) };
            for (int i = 0; i < losses; i++) masks[slot] &= masks[slot] - 1;
            return new SignPrint(1, 0b111, 0, masks[0], masks[1], masks[2], key ?? Guid.NewGuid());
        }

        static ulong FindHole(int slot)
        {
            for (int y = 0; y < SignPattern.Height; y++)
            for (int x = 0; x < SignPattern.Width; x++)
                if (!SignPattern.IsMarked(slot, x, y)) return SignPattern.Bit(x, y);
            throw new InvalidOperationException("The test requires a non-original grid coordinate");
        }

        static string ValidEnvelope(string header, SignPrint print, Guid receipt) => Envelope(
            CanonicalBody(header, print.AttemptKey, print.AttemptId, print.ReplacementMask, print.Cells(0), print.Cells(1), print.Cells(2), receipt));

        static string CanonicalBody(string header, Guid best, int attempt, byte replacement, ulong a, ulong b, ulong c, Guid receipt) =>
            FormattableString.Invariant($"{header}\nlevel=workshop.signboard:1\nbest={best:N} {attempt} 07 {replacement:x2} {a:x16} {b:x16} {c:x16}\nreceipts=1\n{receipt:N}\n");

        static string Envelope(string body)
        {
            using var sha = SHA256.Create();
            var hash = BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(body))).Replace("-", "").ToLowerInvariant();
            return body + "sha256=" + hash + "\n";
        }

        static void Saved<T>(StoreWrite<T> outcome)
        {
            Assert.AreEqual(WriteStatus.Saved, outcome.Status);
            Assert.IsTrue(outcome.Committed);
        }

        static void Unchanged<T>(StoreWrite<T> outcome)
        {
            Assert.AreEqual(WriteStatus.Unchanged, outcome.Status);
            Assert.IsTrue(outcome.Committed);
        }

        static void SamePaper(SignPrint expected, SignPrint actual)
        {
            Assert.IsNotNull(actual);
            Assert.AreEqual(expected.AttemptKey, actual.AttemptKey);
            Assert.AreEqual(expected.AttemptId, actual.AttemptId);
            Assert.AreEqual(expected.Original, actual.Original);
            Assert.AreEqual(expected.Total, actual.Total);
            Assert.AreEqual(expected.Complete, actual.Complete);
            for (int slot = 0; slot < SignPattern.Count; slot++)
            {
                Assert.AreEqual(expected.IsReplacement(slot), actual.IsReplacement(slot));
                for (int y = 0; y < SignPattern.Height; y++)
                for (int x = 0; x < SignPattern.Width; x++)
                    Assert.AreEqual(expected.Authentic(slot, x, y), actual.Authentic(slot, x, y), $"slot {slot}, cell ({x}, {y})");
            }
        }

        static void SameSettings(WorkshopSettings expected, WorkshopSettings actual)
        {
            Assert.That(actual.Sensitivity, Is.EqualTo(expected.Sensitivity).Within(1e-5f));
            Assert.That(actual.Fov, Is.EqualTo(expected.Fov).Within(1e-5f));
            Assert.That(actual.Volume, Is.EqualTo(expected.Volume).Within(1e-5f));
            Assert.AreEqual(expected.InvertY, actual.InvertY);
        }

        static void WriteText(string path, string text) => File.WriteAllText(path, text, Utf8);
        static void AssertFile(byte[] bytes, string path) => CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
    }
}

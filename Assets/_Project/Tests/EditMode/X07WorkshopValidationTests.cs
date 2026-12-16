using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using VoxelTear.ECS.Components;
using VoxelTear.Editor;
using VoxelTear.Sandbox;
using Object = UnityEngine.Object;

namespace VoxelTear.Tests.EditMode
{
    public sealed class X07WorkshopValidationTests
    {
        const string Prefix = "__X07Validation_";
        string m_Folder, m_Clone;

        [SetUp]
        public void CloneWorkshopToAnIsolatedAssetFolder()
        {
            string name = Prefix + Guid.NewGuid().ToString("N");
            string folder = "Assets/" + name;
            Assert.IsFalse(AssetDatabase.IsValidFolder(folder));
            Assert.IsFalse(Directory.Exists(Path.Combine(Application.dataPath, name)));
            var guid = AssetDatabase.CreateFolder("Assets", name);
            Assert.AreEqual(folder, AssetDatabase.GUIDToAssetPath(guid));
            m_Folder = folder;
            m_Clone = folder + "/ValidationFixture.unity";
            Assert.IsTrue(AssetDatabase.CopyAsset(ProjectBootstrap.WorkshopScenePath, m_Clone));
        }

        [TearDown]
        public void RemoveOnlyTheFixtureFolder()
        {
            if (m_Folder == null) return;
            var folder = Path.GetFileName(m_Folder);
            Assert.AreEqual("Assets/" + folder, m_Folder);
            StringAssert.StartsWith(Prefix, folder);
            Assert.IsTrue(Guid.TryParseExact(folder.Substring(Prefix.Length), "N", out _));
            var full = new DirectoryInfo(Path.GetFullPath(Path.Combine(Application.dataPath, folder)));
            Assert.AreEqual(Path.GetFullPath(Application.dataPath), full.Parent.FullName);
            if (!full.Exists) return;
            Assert.That(full.Attributes & FileAttributes.ReparsePoint, Is.EqualTo((FileAttributes)0));
            // Each fixture has only flat files written by this test, never linked assets or other folders.
            foreach (var file in full.EnumerateFileSystemInfos())
                Assert.That(file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint), Is.EqualTo((FileAttributes)0));
            Assert.IsTrue(AssetDatabase.DeleteAsset(m_Folder));
            m_Folder = m_Clone = null;
        }

        [Test]
        public void PublishedSceneAndItsUnmodifiedClonePassWithoutEditingEitherAsset()
        {
            var actual = File.ReadAllBytes(ProjectBootstrap.WorkshopScenePath);
            var clone = File.ReadAllBytes(m_Clone);
            var originalActive = SceneManager.GetActiveScene();

            Assert.DoesNotThrow(() => WorkshopValidation.CheckScene(ProjectBootstrap.WorkshopScenePath));
            Assert.DoesNotThrow(() => WorkshopValidation.CheckWorkshop(m_Clone));

            Assert.AreEqual(originalActive, SceneManager.GetActiveScene());
            CollectionAssert.AreEqual(actual, File.ReadAllBytes(ProjectBootstrap.WorkshopScenePath));
            CollectionAssert.AreEqual(clone, File.ReadAllBytes(m_Clone));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void WorkshopEntryCannotBeMissingOrOnlyDisabled(bool disabled)
        {
            EditFixture(session =>
            {
                if (disabled) session.enabled = false;
                else Object.DestroyImmediate(session);
            });
            Reject("Entry");
        }

        [Test]
        public void TwoIndividuallyValidActiveEntriesDoNotPass()
        {
            EditFixture(session =>
            {
                var copy = Object.Instantiate(session.gameObject);
                Assert.AreEqual(session.gameObject.scene, copy.scene, "Never edit a loaded project scene");
                copy.name = "SecondEntry";
                var listener = copy.GetComponent<AudioListener>();
                if (listener != null) Object.DestroyImmediate(listener);
            });
            Reject("Entry");
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void InputMustBeAssignedAndExposeThePlayerContract(int wrongAsset)
        {
            Object wrong = null;
            if (wrongAsset != 0)
            {
                var noPlayerMap = m_Folder + "/NoPlayerMap.inputactions";
                string maps = wrongAsset == 1 ? "[]" :
                    "[{\"name\":\"Player\",\"id\":\"3094bacf-e11a-4504-ac52-6f294ab6534d\",\"actions\":[],\"bindings\":[]}]";
                File.WriteAllText(noPlayerMap, "{\"name\":\"IncompleteControls\",\"maps\":" + maps + ",\"controlSchemes\":[]}");
                AssetDatabase.ImportAsset(noPlayerMap,
                    ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                wrong = AssetDatabase.LoadMainAssetAtPath(noPlayerMap);
                Assert.IsNotNull(wrong, "Negative case must be a real imported input asset");
                Assert.AreEqual("InputActionAsset", wrong.GetType().Name);
            }
            EditFixture(session =>
            {
                using var serialized = new SerializedObject(session);
                var controls = serialized.FindProperty("controls");
                Assert.IsNotNull(controls);
                controls.objectReferenceValue = wrong;
                Assert.IsTrue(serialized.ApplyModifiedPropertiesWithoutUndo());
                Assert.AreEqual(wrong, controls.objectReferenceValue);
            });
            Reject("Input", "Main Camera");
        }

        [TestCase(1f, 2f, 1f)]
        [TestCase(-1f, 1f, 1f)]
        [TestCase(2f, 2f, 2f)]
        public void CameraScaleMustNotDistortTheProceduralWorld(float x, float y, float z)
        {
            EditFixture(session => session.transform.localScale = new Vector3(x, y, z));
            Reject("Transform", "Main Camera");
        }

        [Test]
        public void PhysXColliderInFixtureIsRejectedByPrebuild()
        {
            EditFixture(session =>
            {
                var collider = new GameObject("Rogue Collider").AddComponent<BoxCollider>();
                Assert.AreEqual(session.gameObject.scene, collider.gameObject.scene);
            });
            Reject("Collider", "Rogue Collider");
        }

        [Test]
        public void HiddenSubSceneCannotSilentlyJoinProceduralBuild()
        {
            EditFixture(session =>
            {
                var type = Type.GetType("Unity.Scenes.SubScene, Unity.Scenes", throwOnError: false);
                Assert.IsNotNull(type);
                var other = new GameObject("Rogue SubScene");
                Assert.AreEqual(session.gameObject.scene, other.scene);
                // Nothing can be loaded or baked from this test, even if the folder is left open on failure.
                other.SetActive(false);
                other.AddComponent(type);
            });
            Reject("SubScene", "Rogue SubScene");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CameraNeedsPerspectiveAndEnoughReachForBothWorkcells(bool orthographic)
        {
            EditFixture(session =>
            {
                var camera = session.GetComponent<Camera>();
                if (orthographic) camera.orthographic = true;
                else camera.farClipPlane = 20;
            });
            Reject("Camera", "Main Camera");
        }

        void EditFixture(Action<WorkshopSession> edit)
        {
            Assert.IsTrue(m_Clone.StartsWith(m_Folder + "/", StringComparison.Ordinal));
            Assert.AreNotEqual(ProjectBootstrap.WorkshopScenePath, m_Clone);
            var before = SceneManager.GetActiveScene();
            var instance = EditorSceneManager.OpenScene(m_Clone, OpenSceneMode.Additive);
            try
            {
                Assert.AreEqual(m_Clone, instance.path);
                Assert.IsTrue(SceneManager.SetActiveScene(instance), "New fixture objects belong only to the clone");
                var session = instance.GetRootGameObjects()
                    .SelectMany(root => root.GetComponentsInChildren<WorkshopSession>(true)).Single();
                edit(session);
                Assert.IsTrue(EditorSceneManager.SaveScene(instance));
            }
            finally
            {
                if (before.IsValid() && before.isLoaded) SceneManager.SetActiveScene(before);
                if (instance.IsValid()) Assert.IsTrue(EditorSceneManager.CloseScene(instance, true));
            }
        }

        void Reject(string rule, string objectName = null)
        {
            var originalActive = SceneManager.GetActiveScene();
            var bytes = File.ReadAllBytes(m_Clone);
            var failure = Assert.Throws<BuildFailedException>(() => WorkshopValidation.CheckWorkshop(m_Clone));
            StringAssert.Contains("[X07." + rule + "]", failure.Message);
            StringAssert.Contains(m_Clone, failure.Message);
            if (objectName != null) StringAssert.Contains(objectName, failure.Message);
            Assert.AreEqual(originalActive, SceneManager.GetActiveScene());
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(m_Clone));
        }
    }

    public sealed class X07WorkshopContentTests
    {
        const string Context = "X07 test fixture";
        static WorkshopLayout Free => WorkshopContent.Free;
        static WorkshopLayout Sign => WorkshopContent.Sign;

        [Test]
        public void IndependentValidCatalogAcceptsARotatedCrateAndKeepsItsInputSnapshot()
        {
            var edited = Free.Volumes.ToArray();
            int i = Array.FindIndex(edited, x => x.Id == "range.house.crate.1");
            Assert.GreaterOrEqual(i, 0);
            var original = edited[i];
            var rotated = original;
            rotated.Rotation = quaternion.RotateY(.35f);
            edited[i] = rotated;
            var clone = Copy(Free, volumes: edited);
            edited[i] = default; // A caller may keep and overwrite its source array.

            Assert.AreEqual(rotated.Id, clone.Volumes[i].Id);
            Assert.AreEqual(rotated.Rotation, clone.Volumes[i].Rotation);
            Assert.AreEqual(original.Rotation, Free.Volumes[i].Rotation);
            Assert.DoesNotThrow(() => WorkshopValidation.CheckContent(clone, Sign, Context));
        }

        [Test]
        public void TwoIdenticalVolumeIDsFailEvenWhenBuildableGeometryIsDifferent()
        {
            const string first = "range.house.crate.1";
            var fixtures = ReplaceVolume(Free, "range.house.crate.2", volume =>
            {
                volume.Id = first;
                return volume;
            });
            Reject(fixtures, "Id", first);
        }

        [TestCase(" ")]
        [TestCase("range.qa crate")]
        public void MalformedStableSourceIDIsRejected(string brokenId)
        {
            var fixtures = ReplaceVolume(Free, "range.house.crate.1", volume =>
            {
                volume.Id = brokenId;
                return volume;
            });
            Reject(fixtures, "Id");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GoalMustReferenceAKnownObjectOfAnEligibleRole(bool floor)
        {
            var goals = Sign.Goals.ToArray();
            goals[0].TargetId = floor ? WorkshopContent.SignFloorId : "sign.missing-object";
            Reject(Copy(Sign, goals: goals), "Reference", goals[0].Id);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SpawnFloorReferenceMustResolveToAFloorNotJustAnyID(bool sample)
        {
            var starts = Free.Starts.ToArray();
            starts[0].FloorId = sample ? "range.sample.brick" : "range.missing-floor";
            Reject(Copy(Free, starts: starts), "Reference", starts[0].Id);
        }

        [Test]
        public void DdaTraversalBudgetRejectsALongThinShapeEvenWhenAxesStillFitThePackedMetadata()
        {
            var fixtures = ReplaceVolume(Sign, WorkshopContent.SignGateId, volume =>
            {
                // 200 + 3 + 1 macro steps: serialized coordinates fit; the shader's DDA cannot cover it.
                volume.Cells = new int3(1600, 18, 3);
                return volume;
            });
            Reject(fixtures, "Bounds", WorkshopContent.SignGateId);
        }

        [TestCase(0f)]
        [TestCase(float.NaN)]
        public void UnitMustBeFiniteAndPositive(float unit)
        {
            var fixtures = ReplaceVolume(Sign, "sign.shelf", volume =>
            {
                volume.Unit = unit;
                return volume;
            });
            Reject(fixtures, "Bounds", "sign.shelf");
        }

        [Test]
        public void PartBudgetRejectsManySmallIndividuallyValidObjects()
        {
            var volumes = Sign.Volumes.ToList();
            var small = volumes.Single(v => v.Id == "sign.shelf");
            for (int i = 0; i < 49; ++i)
            {
                small.Id = "sign.qa.extra." + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
                volumes.Add(small);
            }
            Reject(Copy(Sign, volumes: volumes), "Budget");
        }

        [TestCase(320, 320, 24, true)]
        [TestCase(760, 760, 1, false)]
        public void DenseAndPaddedMacroBudgetsFailIndependently(int x, int y, int z, bool dense)
        {
            var fixtures = ReplaceVolume(Sign, "sign.shelf", volume =>
            {
                volume.Cells = new int3(x, y, z);
                return volume;
            });
            var all = Free.Volumes.Concat(fixtures.Volumes);
            long logical = all.Sum(v => (long)v.Cells.x * v.Cells.y * v.Cells.z);
            long slots = all.Sum(v => ((v.Cells.x + 7L) / 8) * ((v.Cells.y + 7L) / 8) * ((v.Cells.z + 7L) / 8));
            Assert.AreEqual(dense, logical > 4_000_000, "Only the dense fixture exceeds the logical cell budget");
            Assert.AreEqual(!dense, slots > 12_288, "Only the thin fixture exceeds the padded brick-slot budget");
            Reject(fixtures, "Budget");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FloorNeedsCollisionAndTheVisualCoverMustNotHaveIt(bool cover)
        {
            string id = cover ? WorkshopContent.SignCoverId : WorkshopContent.SignFloorId;
            var fixtures = ReplaceVolume(Sign, id, volume =>
            {
                if (cover) volume.Flags &= ~VoxelVolumeFlags.NoCollider;
                else volume.Flags |= VoxelVolumeFlags.NoCollider;
                return volume;
            });
            Reject(fixtures, "Collider", id);
        }

        [Test]
        public void StaticTerrainCannotAlsoAdvertiseRuntimeSplitting()
        {
            var fixtures = ReplaceVolume(Sign, WorkshopContent.SignPressId, volume =>
            {
                volume.Flags |= VoxelVolumeFlags.AllowSplitting;
                return volume;
            });
            Reject(fixtures, "Tag", WorkshopContent.SignPressId);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RealCapsuleSpawnMustBeClearAndHaveAnActualSupportingFloor(bool blocked)
        {
            var starts = Free.Starts.ToArray();
            // The blocked point has valid floor below but intersects the actual brick panel.
            // The unsupported point is outside the physical floor, even with a valid FloorId.
            starts[0].Position = blocked ? new float3(0f, 1.05f, -9.8f) : new float3(22f, 1.05f, -12.05f);
            Reject(Copy(Free, starts: starts), "Spawn", starts[0].Id);
        }

        [Test]
        public void AValidTargetIDDoesNotProveItIsTheFirstVisibleTarget()
        {
            var starts = Free.Starts.ToArray();
            Assert.AreEqual("range.sample.brick", starts[0].FirstTargetId);
            starts[0].FirstTargetId = "range.sample.wood";
            Reject(Copy(Free, starts: starts), "Target", starts[0].Id);
        }

        static WorkshopLayout ReplaceVolume(WorkshopLayout source, string id,
            Func<WorkshopVolumeSpec, WorkshopVolumeSpec> edit)
        {
            var values = source.Volumes.ToArray();
            int i = Array.FindIndex(values, x => x.Id == id);
            Assert.GreaterOrEqual(i, 0, "Fixture starts from a real, declared object");
            values[i] = edit(values[i]);
            return Copy(source, volumes: values);
        }

        static WorkshopLayout Copy(WorkshopLayout source, System.Collections.Generic.IEnumerable<WorkshopVolumeSpec> volumes = null,
            System.Collections.Generic.IEnumerable<WorkshopSpawnSpec> starts = null,
            System.Collections.Generic.IEnumerable<WorkshopGoalSpec> goals = null) =>
            new WorkshopLayout(source.Id, source.Version, volumes ?? source.Volumes, starts ?? source.Starts, goals ?? source.Goals);

        static void Reject(WorkshopLayout layout, string rule, string id = null)
        {
            var failure = Assert.Throws<BuildFailedException>(() =>
            {
                if (layout.Id == Sign.Id) WorkshopValidation.CheckContent(Free, layout, Context);
                else WorkshopValidation.CheckContent(layout, Sign, Context);
            });
            StringAssert.Contains("[X07." + rule + "]", failure.Message);
            StringAssert.Contains(Context, failure.Message);
            StringAssert.Contains(layout.Id, failure.Message);
            if (id != null) StringAssert.Contains(id, failure.Message);
        }
    }
}

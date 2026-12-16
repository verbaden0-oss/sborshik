using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.Editor;
using VoxelTear.Sandbox;

namespace VoxelTear.Tests.EditMode
{
    public sealed class X01X06X08WorkshopDataTests
    {
        const string Root = "Assets/_Project/Resources/AuthoredWorkshop";
        const string ProposedId = "lab.qa.third";
        static readonly string[] SharedSources = { "floor", "wall", "frame", "window", "heavy", "crate", "marker", "pad" };

        [Serializable]
        sealed class ModuleDocument
        {
            public int schema;
            public WorkshopRoomModule[] modules;
        }

        [Test]
        public void ShippedRoomCatalogUsesDistinctDataAndReusesImportModules()
        {
            var c = WorkshopRoomCatalog.Load();
            var variants = new[] { c.Find("lab.glass"), c.Find("lab.brick") };
            foreach (var level in variants) Assert.IsNotNull(level);
            Assert.Less(variants[0].order, variants[1].order);
            var sources = new HashSet<string>(c.Modules.Values.Select(x => x.source));
            foreach (string kitModule in SharedSources) Assert.IsTrue(sources.Contains(kitModule));
            var targets = variants.Select(x => x.objects.Single(p => p.id == x.goalId).module).ToArray();
            Assert.AreEqual((int)VoxelMaterialIds.Glass, c.Modules[targets[0]].material);
            Assert.AreEqual((int)VoxelMaterialIds.Brick, c.Modules[targets[1]].material);
            var floors = variants.Select(x => x.objects.Single(p => p.id == x.floorId).module).ToArray();
            Assert.AreEqual(floors[0], floors[1], "Both authored variants use the same floor module");
        }

        [Test]
        public void ArbitraryThirdRoomCanBeComposedFromDataWithANewImportedAsymmetricModule()
        {
            var stockWood = VoxelMaterialPalette.CreateDefaultDefinitions()[VoxelMaterialIds.SoftWood].Albedo;
            var temp = ImportFixture("Indigo", stockWood);
            var modules = ReadModules();
            var glass = ReadLevel("Glass");
            var brick = ReadLevel("Brick");

            var clone = ReadLevel("Glass");
            clone.id = ProposedId;
            clone.order = 3;
            clone.title = "Independent QA third room";
            var prop = clone.objects.Single(p => p.id == "room.crate");
            prop.module = "kit.qa.asym";
            prop.position = new Vector3(2.6f, .005f, 2.15f);
            prop.yaw = 31.5f;
            prop.scale = 1.25f;
            var newModule = new WorkshopRoomModule
            {
                id = prop.module, source = "qaasym", role = "carry", anchor = "loose",
                material = VoxelMaterialIds.SoftWood, unit = .1f, split = false
            };
            modules.modules = modules.modules.Concat(new[] { newModule }).ToArray();
            int newAssetResolutions = 0;
            var catalog = WorkshopRoomCatalog.Parse(JsonUtility.ToJson(modules),
                new[] { JsonUtility.ToJson(clone), JsonUtility.ToJson(brick), JsonUtility.ToJson(glass) },
                key =>
                {
                    if (key != newModule.source) return ResolveStock(key);
                    newAssetResolutions++;
                    return temp;
                });

            CollectionAssert.AreEqual(new[] { glass.id, brick.id, ProposedId }, catalog.Levels.Select(x => x.id).ToArray());
            Assert.AreEqual(1, newAssetResolutions);
            var preserved = catalog.Find(ProposedId).objects.Single(x => x.id == prop.id);
            Assert.AreEqual(prop.module, preserved.module);
            Assert.AreEqual(prop.position, preserved.position);
            Assert.AreEqual(prop.yaw, preserved.yaw);
            Assert.AreEqual(prop.scale, preserved.scale);
            Assert.AreEqual(new int3(3, 4, 2), catalog.Modules[prop.module].SourceSize, "Actual importer swaps source Z and Y exactly once");
            Assert.AreEqual("kit.crate", catalog.Find(glass.id).objects.Single(x => x.id == prop.id).module);
            Assert.DoesNotThrow(() => WorkshopValidation.CheckAuthoredRooms(catalog));
        }

        [TestCase("id")]
        [TestCase("order")]
        public void DistinctRoomsCannotCollideOnStableKeyOrMenuOrder(string duplicate)
        {
            var a = ReadLevel("Glass");
            var b = ReadLevel("Brick");
            if (duplicate == "id") b.id = a.id;
            else b.order = a.order;
            Reject("Id", b.id, ReadModules(), new[] { a, b });
        }

        [TestCase("duplicate")]
        [TestCase("noncanonical")]
        public void AuthoredObjectIdentifiersAreValidatedIndependentOfModuleIdentity(string kind)
        {
            var level = ReadLevel("Glass");
            level.objects[1].id = kind == "duplicate" ? level.objects[0].id : "Not Stable";
            Reject("Id", level.id, ReadModules(), new[] { level });
        }

        [Test]
        public void ModuleIdentifiersAreUniqueEvenWhenTheirImportedSourcesDiffer()
        {
            var spec = ReadModules();
            Assert.AreNotEqual(spec.modules[0].source, spec.modules[1].source);
            spec.modules[1].id = spec.modules[0].id;
            Reject("Id", spec.modules[0].id, spec, new[] { ReadLevel("Glass") });
        }

        [TestCase("unknown-module")]
        [TestCase("unknown-floor")]
        [TestCase("wrong-floor-role")]
        [TestCase("unknown-goal")]
        [TestCase("wrong-goal-role")]
        [TestCase("unattainable-goal")]
        public void EveryLinkResolvesToTheCorrectExistingSemanticObject(string invalid)
        {
            var level = ReadLevel("Glass");
            string bad = "ref.missing";
            switch (invalid)
            {
                case "unknown-module": level.objects[1].module = bad; bad = level.objects[1].id; break;
                case "unknown-floor": level.floorId = bad; break;
                case "wrong-floor-role": bad = level.floorId = level.goalId; break;
                case "unknown-goal": level.goalId = bad; break;
                case "wrong-goal-role": bad = level.goalId = level.floorId; break;
                case "unattainable-goal": level.goalCells = 99999; bad = level.goalId; break;
            }
            Reject("Reference", level.id + "/" + bad, ReadModules(), new[] { level });
        }

        [Test]
        public void ChangingAnAssetKeyCannotReadPathsOrSkipMissingImports()
        {
            var spec = ReadModules();
            bool unsafeKeyRequested = false;
            var bad = spec.modules[0];
            string originalSource = bad.source;
            bad.source = "../not-a-module";
            Reject("Asset", bad.id, spec, new[] { ReadLevel("Glass") }, key =>
            {
                if (key == bad.source) unsafeKeyRequested = true;
                return ResolveStock(key);
            });
            Assert.IsFalse(unsafeKeyRequested, "Reject a path-like key before asking the asset resolver");

            bad.source = originalSource;
            Reject("Asset", bad.id, spec, new[] { ReadLevel("Glass") }, key =>
                key == originalSource ? null : ResolveStock(key));
        }

        [TestCase("entry")]
        [TestCase("return")]
        [TestCase("volume-extents")]
        [TestCase("scale")]
        public void BoundsCheckIncludesOccupiedGeometryNotOnlyObjectOrigin(string invalid)
        {
            var level = ReadLevel("Glass");
            switch (invalid)
            {
                case "entry": level.entry.x = level.max.x + .01f; break;
                case "return": level.returnPoint.z = level.min.z - .01f; break;
                case "volume-extents": level.objects[0].position.x = level.max.x; break;
                case "scale": level.objects[1].scale = 0; break;
            }
            Reject("Bounds", level.id, ReadModules(), new[] { level });
        }

        [TestCase("parts")]
        [TestCase("cells")]
        [TestCase("slots")]
        public void EachRoomBudgetCanIndependentlyBlockOtherwiseValidModuleData(string budget)
        {
            var level = ReadLevel("Glass");
            switch (budget)
            {
                case "parts": level.maxParts = 1; break;
                case "cells": level.maxCells = 1; break;
                case "slots": level.maxMacroSlots = 1; break;
            }
            Reject("Budget", level.id, ReadModules(), new[] { level });
        }


        [Test]
        public void ShippedRoomCanBakeAtItsExactImportedPartCellAndSlotCaps()
        {
            var level = ExactImportedCaps();
            var modules = ReadModules();
            var catalog = WorkshopRoomCatalog.Parse(JsonUtility.ToJson(modules),
                new[] { JsonUtility.ToJson(level) }, ResolveStock);
            var accepted = catalog.Find(level.id);
            Assert.IsNotNull(accepted);
            Assert.AreEqual(level.maxParts, accepted.maxParts);
            Assert.AreEqual(level.maxCells, accepted.maxCells);
            Assert.AreEqual(level.maxMacroSlots, accepted.maxMacroSlots);
            Assert.DoesNotThrow(() => WorkshopValidation.CheckAuthoredRooms(catalog));
        }

        [TestCase("parts")]
        [TestCase("cells")]
        [TestCase("slots")]
        public void ACapOneBelowTheRealImportedRoomCostFailsIndependently(string budget)
        {
            var level = ExactImportedCaps();
            string subject = level.id;
            switch (budget)
            {
                case "parts": level.maxParts--; break;
                case "cells": level.maxCells--; subject += "/" + level.objects.Last().id; break;
                case "slots": level.maxMacroSlots--; subject += "/" + level.objects.Last().id; break;
            }
            Reject("Budget", subject, ReadModules(), new[] { level });
        }

        static WorkshopRoomLevel ExactImportedCaps()
        {
            var level = ReadLevel("Glass");
            var stock = WorkshopRoomCatalog.Load();
            var extents = level.objects.Select(p => stock.Modules[p.module].SourceSize).ToArray();
            // Author caps charge the declared imported grid (including air/padding), not occupied cells.
            level.maxParts = extents.Length;
            level.maxCells = checked((int)extents.Sum(d => (long)d.x * d.y * d.z));
            level.maxMacroSlots = checked((int)extents.Sum(d => (long)Bricks(d.x) * Bricks(d.y) * Bricks(d.z)));
            return level;

            static int Bricks(int axis) => 1 + (axis - 1) / 8;
        }

        [Test]
        public void EmptyButWellFormedVoxImportsYetCannotBecomeARoomModule()
        {
            var modules = ReadModules();
            var level = ReadLevel("Glass");
            var crate = modules.modules.Single(m => m.id == "kit.crate");
            crate.source = "qaempty";
            var color = VoxelMaterialPalette.CreateDefaultDefinitions()[crate.material].Albedo;
            var filled = ImportFixture("Indigo", color);
            var empty = ImportFixture("Empty", color, empty: true);

            var imported = AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(empty))
                .Single(asset => asset.GetType().FullName == "VoxelTear.VoxImport.VoxPrefabAsset");
            using var serialized = new SerializedObject(imported);
            var models = serialized.FindProperty("m_Data.Models");
            Assert.IsNotNull(models);
            Assert.AreEqual(1, models.arraySize, "SIZE and a zero-count XYZI form a valid model");
            var model = models.GetArrayElementAtIndex(0);
            Assert.AreEqual(new Vector3Int(3, 4, 2), model.FindPropertyRelative("Size").vector3IntValue);
            Assert.AreEqual(0, model.FindPropertyRelative("Cells").arraySize);
            Assert.AreEqual(0, serialized.FindProperty("m_Data.Instances").arraySize);

            // Same module and placement with the nonempty twin are accepted. Only the source payload changes.
            var control = WorkshopRoomCatalog.Parse(JsonUtility.ToJson(modules),
                new[] { JsonUtility.ToJson(level) }, key => key == crate.source ? filled : ResolveStock(key));
            Assert.IsNotNull(control.Find(level.id));
            bool resolvedEmpty = false;
            Reject("Asset", crate.id, modules, new[] { level }, key =>
            {
                if (key != crate.source) return ResolveStock(key);
                resolvedEmpty = true;
                return empty;
            });
            Assert.IsTrue(resolvedEmpty, "The level gate must reject the actual imported empty asset before baking/spawning");
        }

        [TestCase("schema")]
        [TestCase("action")]
        [TestCase("goal")]
        public void RoomRulesCannotSilentlyFallbackToAnUnrelatedMode(string invalid)
        {
            var level = ReadLevel("Glass");
            switch (invalid)
            {
                case "schema": level.schema = 99; break;
                case "action": level.actionPreset = "workshop.future"; break;
                case "goal": level.goalKind = "already-finished"; break;
            }
            Reject("Rule", level.id, ReadModules(), new[] { level });
        }

        [Test]
        public void IncompleteJsonNeverReturnsAPartiallyMaterializedCatalog()
        {
            var failure = Assert.Throws<InvalidDataException>(() =>
                WorkshopRoomCatalog.Parse(ReadText("Modules.json"),
                    new[] { ReadText("Levels/Glass.json"), "{\"schema\":" }, ResolveStock));
            StringAssert.Contains("[X01.Json]", failure.Message);
            StringAssert.Contains("Levels", failure.Message);
        }

        static WorkshopRoomLevel ReadLevel(string name) => JsonUtility.FromJson<WorkshopRoomLevel>(ReadText("Levels/" + name + ".json"));
        static ModuleDocument ReadModules() => JsonUtility.FromJson<ModuleDocument>(ReadText("Modules.json"));
        static string ReadText(string file) => File.ReadAllText(Root + "/" + file, Encoding.UTF8);

        static GameObject ResolveStock(string key) => SharedSources.Contains(key) ?
            AssetDatabase.LoadAssetAtPath<GameObject>(Root + "/Modules/" + key + ".vox") : null;

        static void Reject(string rule, string name, ModuleDocument modules, WorkshopRoomLevel[] levels,
            Func<string,GameObject> resolver = null)
        {
            var error = Assert.Throws<InvalidDataException>(() =>
                WorkshopRoomCatalog.Parse(JsonUtility.ToJson(modules), levels.Select(x => JsonUtility.ToJson(x)),
                    resolver ?? ResolveStock));
            StringAssert.Contains("[X01." + rule + "]", error.Message);
            StringAssert.Contains(name, error.Message);
        }

        const string AssetPrefix = "__X01X06X08Fixture_";
        string m_Folder;

        void EnsureAssetFolder()
        {
            if (m_Folder != null) return;
            string name = AssetPrefix + Guid.NewGuid().ToString("N");
            string candidate = "Assets/" + name;
            Assert.IsFalse(AssetDatabase.IsValidFolder(candidate));
            Assert.IsFalse(Directory.Exists(Path.Combine(Application.dataPath, name)));
            string used = AssetDatabase.CreateFolder("Assets", name);
            Assert.AreEqual(candidate, AssetDatabase.GUIDToAssetPath(used));
            m_Folder = candidate;
        }

        GameObject ImportFixture(string basename, Color32 tint, bool empty = false)
        {
            EnsureAssetFolder();
            Assert.IsTrue(basename == "Indigo" || basename == "Jade" || basename == "Empty");
            string path = m_Folder + "/" + basename + ".vox";
            Assert.IsFalse(File.Exists(path));
            File.WriteAllBytes(path, AsymmetricBlock(tint, empty));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Assert.IsNotNull(prefab, "Must use the project's actual .vox importer");
            Assert.AreEqual(path, AssetDatabase.GetAssetPath(prefab));
            return prefab;
        }

        [TearDown]
        public void RemoveOnlyScopedAssets()
        {
            if (m_Folder == null) return;
            string name = Path.GetFileName(m_Folder);
            Assert.AreEqual("Assets/" + name, m_Folder);
            StringAssert.StartsWith(AssetPrefix, name);
            Assert.IsTrue(Guid.TryParseExact(name.Substring(AssetPrefix.Length), "N", out _));
            var folder = new DirectoryInfo(Path.GetFullPath(Path.Combine(Application.dataPath, name)));
            Assert.AreEqual(Path.GetFullPath(Application.dataPath), folder.Parent.FullName);
            if (!folder.Exists) return;
            Assert.That(folder.Attributes & FileAttributes.ReparsePoint, Is.EqualTo((FileAttributes)0));
            foreach (var node in folder.EnumerateFileSystemInfos())
                Assert.That(node.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint),
                    Is.EqualTo((FileAttributes)0));
            Assert.IsTrue(AssetDatabase.DeleteAsset(m_Folder));
            m_Folder = null;
        }

        static byte[] AsymmetricBlock(Color32 tint, bool empty)
        {
            // Independent VOX v150 fixture: source dimensions X=3,Y=2,Z=4.
            // In Unity this is X=3,Y=4,Z=2; only the five spelled-out cells may exist.
            using var chunks = new MemoryStream();
            using (var a = new BinaryWriter(chunks, Encoding.ASCII, leaveOpen: true))
            {
                Header(a, "SIZE", 12);
                a.Write(3); a.Write(2); a.Write(4);
                byte[] cells = empty ? Array.Empty<byte>() :
                    new byte[] { 0,0,0,1, 1,0,0,1, 2,0,0,1, 2,0,1,1, 2,1,1,1 };
                Header(a, "XYZI", 4 + cells.Length);
                a.Write(cells.Length / 4);
                a.Write(cells);
                Header(a, "RGBA", 256 * 4);
                for (int i = 0; i < 256; i++)
                {
                    a.Write(tint.r); a.Write(tint.g); a.Write(tint.b); a.Write(tint.a);
                }
            }
            using var data = new MemoryStream();
            using (var w = new BinaryWriter(data, Encoding.ASCII, leaveOpen: true))
            {
                w.Write(Encoding.ASCII.GetBytes("VOX "));
                w.Write(150);
                w.Write(Encoding.ASCII.GetBytes("MAIN"));
                w.Write(0);
                w.Write((int)chunks.Length);
                w.Write(chunks.ToArray());
            }
            return data.ToArray();

            static void Header(BinaryWriter w, string id, int length)
            {
                w.Write(Encoding.ASCII.GetBytes(id));
                w.Write(length);
                w.Write(0);
            }
        }
    }
}

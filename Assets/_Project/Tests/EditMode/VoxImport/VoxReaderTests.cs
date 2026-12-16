using System;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.VoxImport;
using VoxelTear.VoxImport.Editor;
using static VoxelTear.Tests.VoxImport.VoxTestFile;

namespace VoxelTear.Tests.VoxImport
{
    public sealed class VoxReaderTests
    {
        [Test]
        public void LegacyUsesOfficialDefaultPalette_AndLeavesStreamOpen()
        {
            using var stream = new MemoryStream(VoxTestFile.File(150, Size(2, 3, 4), Cells(1, 2, 3, 255)), false);
            VoxAssetData doc = VoxReader.Read(stream);
            Assert.IsTrue(stream.CanRead);
            Assert.AreEqual(new Vector3Int(2, 4, 3), doc.Models[0].Size);
            Assert.AreEqual(new Vector3Int(1, 3, 2), doc.Models[0].Cells[0].Position);
            Assert.AreEqual(255, doc.Models[0].Cells[0].PaletteIndex);
            Assert.AreEqual(new Color32(255, 255, 255, 255), doc.Palette[1]);
            Assert.AreEqual(new Color32(255, 255, 204, 255), doc.Palette[2]);
            Assert.AreEqual(new Color32(17, 17, 17, 255), doc.Palette[255]);
            Assert.AreEqual(0, doc.Palette[0].a);
            Assert.AreEqual(1, doc.Instances.Length);
        }

        [Test]
        public void PaletteAndMaterialsUseTheStoredIndex_UnknownChunksDoNotDisruptSiblings()
        {
            VoxAssetData doc = Read(200, Chunk("UNKN", w => w.Write(1), Chunk("UN2_", w => w.Write(2))),
                Size(4, 3, 2), Cells(3, 1, 0, 1, 0, 0, 0, 2), Material(), Palette(10, 20, 30, 91));
            Assert.AreEqual(new Color32(10, 20, 30, 91), doc.Palette[1]);
            Assert.AreEqual(VoxMaterialKind.Glass, doc.Materials[1].Kind);
            Assert.AreEqual(128, doc.Materials[1].Roughness);
            Assert.AreEqual("_extra", doc.Materials[1].Properties[0].Key);
            Assert.AreEqual("original", doc.Materials[1].Properties[0].Value);
            Assert.AreEqual(2, doc.Models[0].Cells[0].PaletteIndex, "Canonical cell order is not file order");
            Assert.AreEqual(1, doc.Models[0].Cells[1].PaletteIndex);
        }

        [Test]
        public void NestedScene_ComposesTranslationAndRotation_UseNearestTagsAndVisibility()
        {
            var doc = Read(200,
                Size(3, 4, 2), Cells(0, 3, 1, 1),
                Size(1, 2, 3), Cells(0, 0, 2, 2),
                Group(11, 12, 14, 16), Shape(15, 1), Shape(17, 1),
                Transform(16, 17, layer: 9), Layer(9, "hidden", true),
                Transform(10, 11, "5 9 11", "17", "[mat=concrete][anchor]"),
                Transform(12, 13, "2 3 4", name: "beam [mat=steel][dynamic]", layer: 2), Shape(13),
                Transform(14, 15, name: "second", layer: 2), Layer(2, "layer [mat=wood]"));
            Assert.AreEqual(8, doc.Nodes.Length);
            Assert.AreEqual(2, doc.Instances.Length);
            VoxInstance part = doc.Instances[0];
            Assert.AreEqual(13, part.SourceNodeId);
            Assert.AreEqual(0, part.ModelIndex);
            Assert.AreEqual(new Vector3Int(2, 15, 11), part.Translation);
            Assert.AreEqual(new Vector3Int(-1, -1, -2), part.GridOrigin);
            Assert.Less(Vector3.Distance(Vector3.forward, part.Rotation * Vector3.right), 1e-5f);
            Assert.AreEqual(VoxelMaterialIds.SteelRebar, part.MaterialPreset);
            Assert.AreEqual(VoxAnchorMode.Dynamic, part.Anchor);
            Assert.AreEqual(1, doc.Instances[1].ModelIndex);
            Assert.AreEqual(VoxelMaterialIds.SoftWood, doc.Instances[1].MaterialPreset);
            Assert.AreEqual(VoxAnchorMode.Anchored, doc.Instances[1].Anchor);
        }

        [Test]
        public void OddWidthReflection_KeepsWorldCellCenter()
        {
            var doc = Read(200, Size(3, 1, 1), Cells(0, 0, 0, 1), Transform(0, 1, rotation: "20"), Shape(1));
            var part = doc.Instances[0];
            Assert.IsTrue(part.MirrorX);
            Assert.AreEqual(-2, part.GridOrigin.x);
            Assert.Less(Quaternion.Angle(part.Rotation, Quaternion.identity), 0.001f);
            // Original cell center at -0.5 about the pivot is now +0.5, even for odd size.
            Assert.AreEqual(0.5f, part.GridOrigin.x + 3 - 1 + 0.5f);
        }

        [Test]
        public void StaticPoseSelectsEarliestFrame_PackWithoutGraphUsesFirstModel()
        {
            var pack = Chunk("PACK", w => w.Write(2));
            var legacy = Read(150, pack, Size(1, 1, 1), Cells(0, 0, 0, 1), Size(2, 1, 1), Cells(1, 0, 0, 2));
            Assert.IsTrue(legacy.HasAnimation);
            Assert.AreEqual(2, legacy.Models.Length);
            Assert.AreEqual(1, legacy.Instances.Length);
            Assert.AreEqual(0, legacy.Instances[0].ModelIndex);
            var transform = Chunk("nTRN", w =>
            {
                w.Write(0); Dict(w); w.Write(1); w.Write(-1); w.Write(-1); w.Write(2);
                Dict(w, ("_f", "9"), ("_t", "100 0 0"));
                Dict(w, ("_f", "0"), ("_t", "7 0 0"));
            });
            var staticPose = Read(200, Size(1, 1, 1), Cells(0, 0, 0, 1), transform, Shape(1));
            Assert.IsTrue(staticPose.HasAnimation);
            Assert.AreEqual(7, staticPose.Instances[0].Translation.x);
        }

        [Test]
        public void MalformedInputsDoNotYieldPartialScenes()
        {
            byte[] valid = VoxTestFile.File(200, Size(1, 1, 1), Cells(0, 0, 0, 1));
            using var cut = new MemoryStream(valid, 0, valid.Length - 1, false);
            Assert.Throws<InvalidDataException>(() => VoxReader.Read(cut));
            Assert.Throws<InvalidDataException>(() => Read(151, Size(1, 1, 1), Cells(0, 0, 0, 1)));
            Assert.Throws<InvalidDataException>(() => Read(200, Size(1, 1, 1), Cells(1, 0, 0, 1)));
            Assert.Throws<InvalidDataException>(() => Read(200, Size(2, 2, 2), Cells(1, 0, 0, 1, 1, 0, 0, 2)));
            Assert.Throws<InvalidDataException>(() => Read(200, Size(1, 1, 1), Cells(0, 0, 0, 0)));
            Assert.Throws<InvalidDataException>(() => Read(200, Size(1, 1, 1), Chunk("XYZI", w => w.Write(int.MaxValue))));
            Assert.Throws<InvalidDataException>(() => Read(200, Size(1, 1, 1), Cells(0, 0, 0, 1), Transform(0, 1)));
            Assert.Throws<InvalidDataException>(() => Read(200, Size(1, 1, 1), Cells(0, 0, 0, 1), Group(0, 1), Group(1, 0)));
            Assert.Throws<InvalidDataException>(() => Read(200, Size(1, 1, 1), Cells(0, 0, 0, 1), Transform(0, 1, rotation: "0"), Shape(1)));
        }

        [Test]
        public void ScriptedImport_ReimportPreservesSubassetIdentity_AndUpdatesData()
        {
            const string parent = "Assets/_Project/Tests/EditMode/VoxImport";
            string folder = "_Fixture_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder(parent, folder);
            string path = parent + "/" + folder + "/sample.vox";
            try
            {
                Write(23);
                var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                Assert.IsNotNull(root);
                var first = root.GetComponent<VoxAuthoring>().Asset;
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(first, out string guid, out long id));
                Assert.AreEqual(23, first.Data.Palette[1].r);

                Write(72);
                var updated = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<VoxAuthoring>().Asset;
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(updated, out string newGuid, out long newId));
                Assert.AreEqual(guid, newGuid);
                Assert.AreEqual(id, newId);
                Assert.AreEqual(72, updated.Data.Palette[1].r);
                Assert.AreEqual(1, updated.Data.Instances.Length);
            }
            finally
            {
                AssetDatabase.DeleteAsset(parent + "/" + folder);
            }

            void Write(byte red)
            {
                System.IO.File.WriteAllBytes(path, VoxTestFile.File(200, Size(1, 1, 1), Cells(0, 0, 0, 1), Palette(red, 20, 16)));
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            }
        }
    }
}

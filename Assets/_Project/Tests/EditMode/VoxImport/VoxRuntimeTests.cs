using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;
using VoxelTear.VoxImport;
using static VoxelTear.Tests.VoxImport.VoxTestFile;

namespace VoxelTear.Tests.VoxImport
{
    public sealed class VoxRuntimeTests
    {
        [Test]
        public void PaletteRegistrationPreservesColor_AndDoesNotAliasDifferentPhysics()
        {
            var defaults = VoxelMaterialPalette.CreateDefaultDefinitions();
            var reserved = VoxPalettePlan.GetInitiallyReserved(defaults);
            var color = new Color32(13, 23, 33, 91);
            var glass = Recipe(color, VoxelMaterialIds.Glass);
            var steel = Recipe(color, VoxelMaterialIds.SteelRebar);

            Assert.IsTrue(VoxPalettePlan.TryCreate(defaults, reserved, new[] { glass, steel, glass }, out var plan, out var error), error);
            Assert.AreEqual(8, plan.MaterialIds[0]);
            Assert.AreEqual(9, plan.MaterialIds[1]);
            Assert.AreEqual(plan.MaterialIds[0], plan.MaterialIds[2]);
            var added = plan.Definitions[8];
            Assert.AreEqual(color, added.Albedo);
            Assert.AreEqual(defaults[VoxelMaterialIds.Glass].Hardness, added.Hardness);
            Assert.AreEqual(VoxelFractureMode.BrittleShatter, added.FractureMode);
            Assert.AreEqual(defaults[VoxelMaterialIds.SteelRebar].Density, plan.Definitions[9].Density);
            Assert.IsFalse(reserved[8]);
            Assert.AreNotEqual(color, defaults[8].Albedo);

            Assert.IsTrue(VoxPalettePlan.TryCreate(plan.Definitions, plan.Reserved, new[] { steel }, out var next, out error), error);
            Assert.IsFalse(next.Changed);
            Assert.AreEqual(9, next.MaterialIds[0]);
        }

        [Test]
        public void PaletteOverflowIsAtomicAndDiagnostic()
        {
            var current = VoxelMaterialPalette.CreateDefaultDefinitions();
            var occupied = new bool[current.Length];
            for (int i = 0; i < occupied.Length - 1; i++)
                occupied[i] = true;
            var pending = new[] { Recipe(new Color32(1, 2, 3, 4), VoxelMaterialIds.Glass),
                                  Recipe(new Color32(2, 3, 4, 5), VoxelMaterialIds.SteelRebar) };
            Assert.IsFalse(VoxPalettePlan.TryCreate(current, occupied, pending, out var rejected, out var diagnostic));
            Assert.IsNull(rejected);
            StringAssert.Contains("palette is full", diagnostic);
            Assert.IsFalse(occupied[255]);
            Assert.AreEqual(current[VoxelMaterialIds.Concrete].Albedo, current[255].Albedo);
        }

        [Test]
        public void BakeSpawnsOnce_WithCorrectPoseMaterialAndCleanup()
        {
            var imported = Read(200, Size(3, 1, 1), Cells(0, 0, 0, 1), Palette(12, 45, 77, 140),
                Transform(0, 1, "2 3 4", "20", "timber [mat=wood][dynamic]"), Shape(1));
            using var baked = VoxBakeData.Create(imported, Allocator.Persistent);
            using var world = new World("VOX spawn test");
            world.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            var importer = world.GetOrCreateSystemManaged<VoxRuntimeSpawnSystem>();
            var em = world.EntityManager;
            using var materialQuery = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelMaterialTable>());
            var original = materialQuery.GetSingleton<VoxelMaterialTable>().Table;
            Entity owner = em.CreateEntity(typeof(LocalTransform), typeof(VoxBakedPrefab));
            em.SetComponentData(owner, LocalTransform.FromPositionRotationScale(new float3(1, 2, 3), quaternion.identity, 2f));
            em.SetComponentData(owner, new VoxBakedPrefab
            {
                Blob = baked, VoxelSize = 0.1f, AllowSplitting = true, DefaultAnchor = VoxAnchorMode.Anchored,
            });
            importer.Update();

            Assert.AreEqual(1, em.GetBuffer<VoxSpawnedVolume>(owner).Length, "One child per visible instance");
            Entity voxel = em.GetBuffer<VoxSpawnedVolume>(owner)[0].Volume;
            var header = em.GetComponentData<VoxelVolumeHeader>(voxel);
            Assert.AreEqual(1, header.ActiveVoxelCount);
            Assert.AreEqual(0.2f, header.VoxelSize, 1e-5f);
            Assert.IsFalse(header.HasFlag(VoxelVolumeFlags.IsAnchored), "The explicit dynamic tag wins");
            Assert.IsTrue(header.HasFlag(VoxelVolumeFlags.AllowSplitting));
            Assert.IsTrue(em.IsComponentEnabled<VoxelGpuDirty>(voxel));
            Assert.IsTrue(em.IsComponentEnabled<VoxelColliderDirty>(voxel));
            var t = em.GetComponentData<LocalTransform>(voxel);
            Assert.Less(math.distance(new float3(1.4f, 2.8f, 3.6f), t.Position), 1e-5f);

            var arena = VoxelVolumeFactory.GetArena(em);
            Assert.AreEqual(0, arena.GetMaterial(header.ArenaMacroOffset, header.BrickDims, int3.zero));
            byte id = arena.GetMaterial(header.ArenaMacroOffset, header.BrickDims, new int3(2, 0, 0));
            Assert.GreaterOrEqual(id, VoxelMaterialIds.BaseCount);
            var updated = materialQuery.GetSingleton<VoxelMaterialTable>().Table;
            Assert.AreNotEqual(original, updated);
            var def = updated.Value.Materials[id];
            Assert.AreEqual(new Color32(12, 45, 77, 140), def.Albedo);
            Assert.AreEqual(original.Value.Materials[VoxelMaterialIds.SoftWood].Hardness, def.Hardness);

            importer.Update();
            Assert.AreEqual(voxel, em.GetBuffer<VoxSpawnedVolume>(owner)[0].Volume);
            em.DestroyEntity(owner);
            importer.Update();
            Assert.IsFalse(em.HasComponent<VoxelVolumeHeader>(voxel));
            Assert.IsFalse(em.Exists(owner));
        }

        [Test]
        public void AuthoringDoesNotSilentlyFlattenShearedOrMirroredParents()
        {
            Assert.IsFalse(VoxRuntimeSpawnSystem.TryRigidPose(float4x4.Scale(new float3(1, 2, 1)), out _, out _, out _));
            Assert.IsFalse(VoxRuntimeSpawnSystem.TryRigidPose(float4x4.Scale(new float3(-1, 1, 1)), out _, out _, out _));
            Assert.IsTrue(VoxRuntimeSpawnSystem.TryRigidPose(float4x4.Scale(2f), out _, out _, out float scale));
            Assert.AreEqual(2f, scale);
        }

        [TestCase("[anchor]", 5f, true)]
        [TestCase("", 0f, true)]
        [TestCase("[dynamic]", 0f, false)]
        [TestCase("", 5f, false)]
        public void PaddedModel_RebasesOnlyAnchoredVolumesAndPreservesWorldCells(string tag, float elevation, bool anchored)
        {
            // Source Z becomes local Y. The mirrored part has nine empty rows below its solids.
            var imported = Read(200, Size(3, 1, 12), Cells(0, 0, 9, 1, 0, 0, 10, 1),
                Transform(0, 1, "0 0 -3", "20", tag), Shape(1));
            using var baked = VoxBakeData.Create(imported, Allocator.Persistent);
            using var world = new World("VOX padded origin");
            world.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            var importer = world.GetOrCreateSystemManaged<VoxRuntimeSpawnSystem>();
            var em = world.EntityManager;
            var owner = em.CreateEntity(typeof(LocalTransform), typeof(VoxBakedPrefab));
            var rotation = quaternion.RotateY(math.radians(90f));
            var position = new float3(1f, elevation, 2f);
            em.SetComponentData(owner, LocalTransform.FromPositionRotationScale(position, rotation, 2f));
            em.SetComponentData(owner, new VoxBakedPrefab { Blob = baked, VoxelSize = 0.1f, AllowSplitting = true });
            importer.Update();

            var volume = em.GetBuffer<VoxSpawnedVolume>(owner)[0].Volume;
            var h = em.GetComponentData<VoxelVolumeHeader>(volume);
            Assert.AreEqual(anchored, h.HasFlag(VoxelVolumeFlags.IsAnchored));
            Assert.AreEqual(anchored ? 3 : 12, h.VoxelDims.y);
            Assert.AreEqual(2, h.ActiveVoxelCount);
            Assert.AreEqual(owner, em.GetComponentData<VoxelSourceOwner>(volume).Owner);
            var arena = VoxelVolumeFactory.GetArena(em);
            var pose = em.GetComponentData<LocalTransform>(volume);
            var origin = em.GetComponentData<VoxelLocalBounds>(volume).GridOriginOffset;
            for (int i = 0; i < 2; i++)
            {
                var cell = new int3(2, (anchored ? 0 : 9) + i, 0);
                Assert.IsTrue(arena.IsSolid(h.ArenaMacroOffset, h.BrickDims, cell));
                var actual = pose.TransformPoint(origin + ((float3)cell + 0.5f) * h.VoxelSize);
                var expected = position + math.rotate(rotation, new float3(0.1f, 0.1f + i * 0.2f, 0.1f));
                Assert.Less(math.distance(expected, actual), 1e-5f);
            }
        }

        static VoxMaterialRecipe Recipe(Color32 color, byte preset) => new VoxMaterialRecipe
        {
            Color = color, PhysicalPreset = preset, Roughness = -1, Metallic = -1, Emissive = -1,
        };
    }
}

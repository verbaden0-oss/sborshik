using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;

namespace VoxelTear.Tests.EditMode
{
    /// <summary>M1.4–M1.5: палитра материалов, ECS-синглтоны и упаковка shader-свойств.</summary>
    public class VoxelPaletteAndLifecycleTests
    {
        [Test]
        public void Palette_BlobHas256EntriesWithCalibratedValues()
        {
            var blob = VoxelMaterialPalette.CreateDefaultBlob(Allocator.Persistent);
            try
            {
                ref var mats = ref blob.Value.Materials;
                Assert.AreEqual(VoxelMaterialPalette.Count, mats.Length);

                Assert.AreEqual(0f, mats[VoxelMaterialIds.Air].Density);
                Assert.AreEqual(VoxelFractureMode.BrittleShatter, mats[VoxelMaterialIds.Glass].FractureMode);
                Assert.AreEqual(650f, mats[VoxelMaterialIds.Brick].TensileLimit);
                Assert.AreEqual(0.65f, mats[VoxelMaterialIds.Brick].FrictionCoeff, 1e-6f);
                Assert.AreEqual(420f, mats[VoxelMaterialIds.Concrete].Hardness);
                Assert.AreEqual(85000f, mats[VoxelMaterialIds.SteelRebar].TensileLimit);

                var bedrock = mats[VoxelMaterialIds.BedrockAnchor];
                Assert.IsTrue(bedrock.IsUnbreakable);
                Assert.IsTrue(bedrock.IsAnchor);
                Assert.IsTrue(float.IsPositiveInfinity(bedrock.Hardness));
            }
            finally
            {
                blob.Dispose();
            }
        }

        [Test]
        public void Palette_VoxelMass()
        {
            var defs = VoxelMaterialPalette.CreateDefaultDefinitions();
            // Бетон 2400 кг/м^3, воксель 0.1 м -> 2.4 кг
            Assert.AreEqual(2.4f, defs[VoxelMaterialIds.Concrete].VoxelMass(0.1f), 1e-4f);
        }

        [Test]
        public void Palette_RejectsWrongSize()
        {
            Assert.Throws<System.ArgumentException>(() =>
                VoxelMaterialPalette.CreateBlob(new VoxelMaterialDef[10], Allocator.Temp));
        }

        [Test]
        public void LifecycleSystem_CreatesSingletonsAndDisposesWithWorld()
        {
            var world = new World("M1 Lifecycle Test");
            try
            {
                world.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
                var em = world.EntityManager;

                using var arenaQuery = em.CreateEntityQuery(typeof(VoxelArenaSingleton));
                using var paletteQuery = em.CreateEntityQuery(typeof(VoxelMaterialTable));

                var arena = arenaQuery.GetSingleton<VoxelArenaSingleton>().Arena;
                Assert.IsTrue(arena.IsCreated);

                // Арена из синглтона рабочая и разделяет состояние с владельцем
                var dims = new int3(1, 1, 1);
                int offset = arena.AllocateVolume(dims);
                arena.SetVoxel(offset, dims, new int3(4, 4, 4), VoxelMaterialIds.Concrete);
                Assert.AreEqual(1, arenaQuery.GetSingleton<VoxelArenaSingleton>().Arena.LiveBrickCount);

                var table = paletteQuery.GetSingleton<VoxelMaterialTable>().Table;
                Assert.IsTrue(table.IsCreated);
                Assert.AreEqual(VoxelMaterialPalette.Count, table.Value.Materials.Length);
            }
            finally
            {
                world.Dispose(); // OnDestroy освобождает арену и палитру; утечки ловит Leak Detection
            }
        }

        [Test]
        public void OvvGridMeta_PacksAndUnpacks()
        {
            var header = new VoxelVolumeHeader
            {
                ArenaMacroOffset = 123456,
                BrickDims = new int3(15, 9, 1023),
                VoxelSize = 0.1f,
                Flags = VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.AllowSplitting,
            };

            var prop = OvvGridMetaShaderProp.Pack(header);
            Assert.AreEqual(123456, OvvGridMetaShaderProp.UnpackMacroOffset(prop.Value));
            Assert.AreEqual(header.BrickDims, OvvGridMetaShaderProp.UnpackBrickDims(prop.Value));
            Assert.AreEqual(0.1f, prop.Value.z);
            Assert.AreEqual(header.Flags, OvvGridMetaShaderProp.UnpackFlags(prop.Value));

            // Граница точности float: смещение 2^24 - 1 должно пережить упаковку
            header.ArenaMacroOffset = OvvGridMetaShaderProp.MaxMacroOffset - 1;
            Assert.AreEqual(header.ArenaMacroOffset, OvvGridMetaShaderProp.UnpackMacroOffset(OvvGridMetaShaderProp.Pack(header).Value));
        }
    }
}

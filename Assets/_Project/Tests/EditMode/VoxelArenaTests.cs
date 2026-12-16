using System;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using VoxelTear.Core;
using Random = Unity.Mathematics.Random;

namespace VoxelTear.Tests.EditMode
{
    /// <summary>M1.3: арена бриков, макро-аллокатор, ленивый урон.</summary>
    public class VoxelArenaTests
    {
        VoxelArena m_Arena;

        [SetUp]
        public void SetUp() => m_Arena = VoxelArena.Create(256, 256, Allocator.Persistent);

        [TearDown]
        public void TearDown() => m_Arena.Dispose();

        [Test]
        public void RandomWriteRead_100k_MatchesReference()
        {
            var brickDims = new int3(8, 8, 8);      // 64^3 вокселя
            int3 voxelDims = brickDims * 8;
            int offset = m_Arena.AllocateVolume(brickDims);

            var reference = new byte[voxelDims.x * voxelDims.y * voxelDims.z];
            var rng = new Random(2024);
            int solidCount = 0;

            for (int n = 0; n < 100_000; n++)
            {
                var v = rng.NextInt3(int3.zero, voxelDims);
                byte mat = (byte)rng.NextInt(0, 8); // 0 = стирание (~1/8 операций)
                solidCount += m_Arena.SetVoxel(offset, brickDims, v, mat);
                reference[Flat(v, voxelDims)] = mat;
            }

            int expectedSolid = 0;
            var expectedBricks = new HashSet<int3>();
            for (int z = 0; z < voxelDims.z; z++)
            for (int y = 0; y < voxelDims.y; y++)
            for (int x = 0; x < voxelDims.x; x++)
            {
                var v = new int3(x, y, z);
                byte mat = reference[Flat(v, voxelDims)];
                Assert.AreEqual(mat, m_Arena.GetMaterial(offset, brickDims, v), $"material at {v}");
                Assert.AreEqual(mat != 0, m_Arena.IsSolid(offset, brickDims, v), $"occupancy at {v}");
                if (mat != 0)
                {
                    expectedSolid++;
                    expectedBricks.Add(v >> 3);
                }
            }

            Assert.AreEqual(expectedSolid, solidCount, "Сумма дельт SetVoxel != числу твёрдых вокселей");
            Assert.AreEqual(expectedBricks.Count, m_Arena.LiveBrickCount, "Живые брики != непустым брикам эталона");
        }

        [Test]
        public void FreeAndReallocate_500Bricks_ReusesHandles()
        {
            var first = new List<int>();
            for (int i = 0; i < 500; i++)
                first.Add(m_Arena.AllocateBrick());
            Assert.AreEqual(500, m_Arena.LiveBrickCount);
            Assert.AreEqual(500, m_Arena.BrickPoolLength);

            foreach (int h in first)
                m_Arena.FreeBrick(h);
            Assert.AreEqual(0, m_Arena.LiveBrickCount);
            Assert.AreEqual(500, m_Arena.FreeBrickHandleCount);

            var second = new HashSet<int>();
            for (int i = 0; i < 500; i++)
            {
                int h = m_Arena.AllocateBrick();
                Assert.IsTrue(m_Arena.Occupancy(h).IsEmpty(), "Переиспользованный брик должен быть обнулён");
                second.Add(h);
            }

            Assert.AreEqual(500, m_Arena.BrickPoolLength, "Пул не должен расти при переиспользовании");
            Assert.AreEqual(0, m_Arena.FreeBrickHandleCount);
            CollectionAssert.AreEquivalent(first, second);
        }

        [Test]
        public void ClearingLastVoxel_ReleasesBrickAndMacroSlot()
        {
            var dims = new int3(2, 2, 2);
            int offset = m_Arena.AllocateVolume(dims);
            var v = new int3(9, 3, 12); // брик (1, 0, 1)

            Assert.AreEqual(1, m_Arena.SetVoxel(offset, dims, v, VoxelMaterialIds.Concrete));
            Assert.AreEqual(0, m_Arena.SetVoxel(offset, dims, v, VoxelMaterialIds.Brick), "Перезапись материала не меняет счётчик");
            Assert.AreEqual(VoxelMaterialIds.Brick, m_Arena.GetMaterial(offset, dims, v));
            Assert.AreEqual(1, m_Arena.LiveBrickCount);
            Assert.AreNotEqual(VoxelArena.EmptyHandle, m_Arena.GetBrickHandle(offset, dims, new int3(1, 0, 1)));

            Assert.AreEqual(-1, m_Arena.SetVoxel(offset, dims, v, VoxelMaterialIds.Air));
            Assert.AreEqual(0, m_Arena.SetVoxel(offset, dims, v, VoxelMaterialIds.Air), "Повторное стирание — no-op");
            Assert.AreEqual(0, m_Arena.LiveBrickCount);
            Assert.AreEqual(VoxelArena.EmptyHandle, m_Arena.GetBrickHandle(offset, dims, new int3(1, 0, 1)));
        }

        [Test]
        public void OutOfBoundsReads_ReturnAir()
        {
            var dims = new int3(1, 1, 1);
            int offset = m_Arena.AllocateVolume(dims);
            Assert.IsFalse(m_Arena.IsSolid(offset, dims, new int3(-1, 0, 0)));
            Assert.IsFalse(m_Arena.IsSolid(offset, dims, new int3(8, 0, 0)));
            Assert.AreEqual(0, m_Arena.GetMaterial(offset, dims, new int3(0, 0, 100)));
        }

        [Test]
        public void MacroAllocator_FirstFitCoalescesAndTrims()
        {
            int a = m_Arena.AllocateMacro(10);
            int b = m_Arena.AllocateMacro(20);
            int c = m_Arena.AllocateMacro(30);
            Assert.AreEqual(0, a);
            Assert.AreEqual(10, b);
            Assert.AreEqual(30, c);
            Assert.AreEqual(60, m_Arena.MacroLength);

            m_Arena.FreeMacro(b, 20);
            AssertRanges((10, 20));

            int d = m_Arena.AllocateMacro(5); // first-fit в дыру b
            Assert.AreEqual(10, d);
            AssertRanges((15, 15));

            m_Arena.FreeMacro(a, 10);
            AssertRanges((0, 10), (15, 15));

            m_Arena.FreeMacro(d, 5); // склеивает всё в [0, 30)
            AssertRanges((0, 30));

            m_Arena.FreeMacro(c, 30); // [0, 60) = хвост -> список обрезается
            AssertRanges();
            Assert.AreEqual(0, m_Arena.MacroLength);
        }

        [Test]
        public void MacroAllocator_NewSlabIsEmpty()
        {
            int a = m_Arena.AllocateMacro(8);
            int h = m_Arena.AllocateBrick();
            // Запишем мусор через объём и освободим, затем выделим снова.
            var dims = new int3(2, 2, 2);
            m_Arena.SetVoxel(a, dims, new int3(0, 0, 0), VoxelMaterialIds.Glass);
            m_Arena.FreeBrick(h);
            m_Arena.ReleaseVolume(a, dims);

            int again = m_Arena.AllocateMacro(8);
            for (int i = 0; i < 8; i++)
                Assert.AreEqual(VoxelArena.EmptyHandle, m_Arena.GetMacroSlot(again + i));
        }

        [Test]
        public void MacroAllocator_DoubleFreeThrows()
        {
            m_Arena.AllocateMacro(10);
            int b = m_Arena.AllocateMacro(10);
            m_Arena.AllocateMacro(10);
            m_Arena.FreeMacro(b, 10);
            Assert.Throws<InvalidOperationException>(() => m_Arena.FreeMacro(b, 10));
        }

        [Test]
        public void ReleaseVolume_FreesAllBricks()
        {
            var dims = new int3(4, 4, 4);
            int offset = m_Arena.AllocateVolume(dims);
            for (int z = 0; z < 32; z += 3)
            for (int x = 0; x < 32; x += 5)
                m_Arena.SetVoxel(offset, dims, new int3(x, 7, z), VoxelMaterialIds.Concrete);
            Assert.Greater(m_Arena.LiveBrickCount, 0);

            m_Arena.ReleaseVolume(offset, dims);
            Assert.AreEqual(0, m_Arena.LiveBrickCount);
            Assert.AreEqual(0, m_Arena.MacroLength);
        }

        [Test]
        public void ReallocateVolume_GrowsWithShiftAndShrinkFreesOutside()
        {
            var oldDims = new int3(2, 2, 2);
            int offset = m_Arena.AllocateVolume(oldDims);
            var a = new int3(1, 2, 3);   // брик (0,0,0)
            var b = new int3(12, 9, 15); // брик (1,1,1)
            m_Arena.SetVoxel(offset, oldDims, a, VoxelMaterialIds.Brick);
            m_Arena.SetVoxel(offset, oldDims, b, VoxelMaterialIds.Glass);

            // Рост: +1 брик по X слева
            var grownDims = new int3(3, 2, 2);
            var shift = new int3(1, 0, 0);
            int grown = m_Arena.ReallocateVolume(offset, oldDims, grownDims, shift);
            Assert.AreEqual(VoxelMaterialIds.Brick, m_Arena.GetMaterial(grown, grownDims, a + shift * 8));
            Assert.AreEqual(VoxelMaterialIds.Glass, m_Arena.GetMaterial(grown, grownDims, b + shift * 8));
            Assert.IsFalse(m_Arena.IsSolid(grown, grownDims, a));
            Assert.AreEqual(2, m_Arena.LiveBrickCount);

            // Сжатие до одного брика (1,0,0) — брик с b оказывается снаружи и освобождается
            var shrunkDims = new int3(1, 1, 1);
            int shrunk = m_Arena.ReallocateVolume(grown, grownDims, shrunkDims, new int3(-1, 0, 0));
            Assert.AreEqual(VoxelMaterialIds.Brick, m_Arena.GetMaterial(shrunk, shrunkDims, a));
            Assert.AreEqual(1, m_Arena.LiveBrickCount);
        }

        [Test]
        public void Damage_ResetOnlyWhenCellChangesMaterial()
        {
            var dims = new int3(1);
            int offset = m_Arena.AllocateVolume(dims);
            var a = new int3(1, 2, 3);
            var b = new int3(1, 3, 3);
            m_Arena.SetVoxel(offset, dims, a, VoxelMaterialIds.Brick);
            m_Arena.SetVoxel(offset, dims, b, VoxelMaterialIds.Brick);
            int h = (int)m_Arena.GetBrickHandle(offset, dims, int3.zero);
            ref var damage = ref m_Arena.GetOrCreateDamage(h);
            damage.Set(VoxelBitMath.BitIndex(a), 91);
            damage.Set(VoxelBitMath.BitIndex(b), 57);
            m_Arena.SetVoxel(offset, dims, a, VoxelMaterialIds.Brick);
            Assert.AreEqual(91, damage.Get(VoxelBitMath.BitIndex(a)));
            m_Arena.SetVoxel(offset, dims, a, VoxelMaterialIds.Glass);
            Assert.AreEqual(0, damage.Get(VoxelBitMath.BitIndex(a)));
            damage.Set(VoxelBitMath.BitIndex(a), 12);
            m_Arena.SetVoxel(offset, dims, a, VoxelMaterialIds.Air);
            Assert.AreEqual(0, damage.Get(VoxelBitMath.BitIndex(a)));
            Assert.AreEqual(57, damage.Get(VoxelBitMath.BitIndex(b)));
        }

        [Test]
        public void Damage_IsLazyAndFreedWithBrick()
        {
            int h = m_Arena.AllocateBrick();
            Assert.IsFalse(m_Arena.HasDamage(h));
            Assert.AreEqual(0, m_Arena.LiveDamageCount);

            m_Arena.GetOrCreateDamage(h).SetDamage(1, 2, 3, 77);
            Assert.IsTrue(m_Arena.HasDamage(h));
            Assert.AreEqual(77, m_Arena.GetOrCreateDamage(h).GetDamage(1, 2, 3));
            Assert.AreEqual(1, m_Arena.LiveDamageCount);

            m_Arena.FreeBrick(h);
            Assert.AreEqual(0, m_Arena.LiveDamageCount);

            int h2 = m_Arena.AllocateBrick();
            Assert.IsFalse(m_Arena.HasDamage(h2));
            Assert.AreEqual(0, m_Arena.GetOrCreateDamage(h2).GetDamage(1, 2, 3), "Переиспользованный буфер урона должен быть обнулён");
        }

        [Test]
        public void HandleCopies_ShareState()
        {
            var copy = m_Arena; // как в компоненте-синглтоне
            int h = copy.AllocateBrick();
            Assert.AreEqual(1, m_Arena.LiveBrickCount);
            Assert.AreEqual(1, m_Arena.BrickPoolLength);
            m_Arena.FreeBrick(h);
            Assert.AreEqual(0, copy.LiveBrickCount);
        }

        // ------------------------------------------------------------ Хелперы

        static int Flat(int3 v, int3 dims) => v.x + dims.x * (v.y + dims.y * v.z);

        void AssertRanges(params (int offset, int length)[] expected)
        {
            Assert.AreEqual(expected.Length, m_Arena.FreeMacroRangeCount, "Число свободных интервалов");
            for (int i = 0; i < expected.Length; i++)
            {
                var r = m_Arena.GetFreeMacroRange(i);
                Assert.AreEqual(expected[i].offset, r.Offset, $"range {i} offset");
                Assert.AreEqual(expected[i].length, r.Length, $"range {i} length");
            }
        }
    }
}

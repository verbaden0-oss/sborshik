using NUnit.Framework;
using Unity.Mathematics;
using VoxelTear.Core;
using Random = Unity.Mathematics.Random;

namespace VoxelTear.Tests.EditMode
{
    /// <summary>M1.1–M1.2: раскладка битов, граничные срезы, замыкание колонок (проверка против перебора).</summary>
    public class VoxelBitMathTests
    {
        const int RandomBricks = 1000;

        static ulong NextULong(ref Random rng) => ((ulong)rng.NextUInt() << 32) | rng.NextUInt();

        static unsafe BrickOccupancy64 RandomBrick(ref Random rng, float density)
        {
            var b = new BrickOccupancy64();
            for (int z = 0; z < 8; z++)
            for (int x = 0; x < 8; x++)
            for (int y = 0; y < 8; y++)
                b.SetBit(x, y, z, rng.NextFloat() < density);
            return b;
        }

        [Test]
        public void BitIndex_RoundTripsAllCoordinates()
        {
            var seen = new bool[512];
            for (int z = 0; z < 8; z++)
            for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
            {
                int i = VoxelBitMath.BitIndex(x, y, z);
                Assert.IsFalse(seen[i], $"Дубликат индекса {i}");
                seen[i] = true;
                Assert.AreEqual(new int3(x, y, z), VoxelBitMath.FromBitIndex(i));
            }
        }

        [Test]
        public unsafe void Occupancy_BitLayoutMatchesBitIndex()
        {
            var b = new BrickOccupancy64();
            b.SetBit(3, 5, 6, true);
            int i = VoxelBitMath.BitIndex(3, 5, 6);
            Assert.AreEqual(1UL << (i & 63), b.Words[i >> 6]);
            Assert.AreEqual(1, b.PopCount());
            Assert.IsTrue(b.GetBit(3, 5, 6));

            b.SetBit(3, 5, 6, false);
            Assert.IsTrue(b.IsEmpty());
        }

        [Test]
        public void Materials_PackAndUnpackAllVoxels()
        {
            var m = new BrickMaterials512();
            for (int i = 0; i < 512; i++)
                m.Set(i, (byte)((i * 37 + 11) & 0xFF));
            for (int i = 0; i < 512; i++)
                Assert.AreEqual((byte)((i * 37 + 11) & 0xFF), m.Get(i), $"voxel {i}");

            m.SetMaterial(7, 7, 7, 200);
            Assert.AreEqual(200, m.GetMaterial(7, 7, 7));
            Assert.AreEqual((byte)((510 * 37 + 11) & 0xFF), m.Get(510), "Соседний байт не должен меняться");
        }

        [Test]
        public void ExtractFace_MatchesBruteForce_AllFaces()
        {
            var rng = new Random(12345);
            for (int n = 0; n < RandomBricks; n++)
            {
                var b = RandomBrick(ref rng, rng.NextFloat(0.05f, 0.95f));
                for (int f = 0; f < 6; f++)
                {
                    var face = (BrickFace)f;
                    Assert.AreEqual(ReferenceFace(b, face), VoxelBitMath.ExtractFace(b, face), $"brick {n}, face {face}");
                }
            }
        }

        [Test]
        public void ContactArea_MatchesBruteForce_AllAxes()
        {
            var rng = new Random(777);
            for (int n = 0; n < 200; n++)
            {
                var a = RandomBrick(ref rng, 0.6f);
                var b = RandomBrick(ref rng, 0.6f);
                for (int f = 0; f < 6; f++)
                {
                    var face = (BrickFace)f;
                    Assert.AreEqual(ReferenceContact(a, b, face), VoxelBitMath.ContactArea(a, b, face), $"pair {n}, face {face}");
                }
            }
        }

        [Test]
        public void ContactArea_FullBricksIs64()
        {
            var a = new BrickOccupancy64();
            a.Fill();
            for (int f = 0; f < 6; f++)
                Assert.AreEqual(64, VoxelBitMath.ContactArea(a, a, (BrickFace)f));
        }

        [Test]
        public void ExpandColumnY_MatchesBruteForce()
        {
            var rng = new Random(4242);
            for (int n = 0; n < 5000; n++)
            {
                ulong solid = NextULong(ref rng);
                ulong seed = NextULong(ref rng) & NextULong(ref rng) & NextULong(ref rng); // редкие семена
                Assert.AreEqual(ReferenceExpandY(seed, solid), VoxelBitMath.ExpandColumnY(seed, solid), $"case {n}");
            }
        }

        [Test]
        public void ExpandRowX_MatchesBruteForce()
        {
            var rng = new Random(9001);
            for (int n = 0; n < 5000; n++)
            {
                ulong solid = NextULong(ref rng);
                ulong seed = NextULong(ref rng) & NextULong(ref rng) & NextULong(ref rng);
                Assert.AreEqual(ReferenceExpandX(seed, solid), VoxelBitMath.ExpandRowX(seed, solid), $"case {n}");
            }
        }

        [Test]
        public void FaceHelpers_OppositeAndNormal()
        {
            Assert.AreEqual(BrickFace.PosX, VoxelBitMath.Opposite(BrickFace.NegX));
            Assert.AreEqual(BrickFace.NegZ, VoxelBitMath.Opposite(BrickFace.PosZ));
            Assert.AreEqual(new int3(0, 1, 0), VoxelBitMath.FaceNormal(BrickFace.PosY));
            Assert.AreEqual(new int3(-1, 0, 0), VoxelBitMath.FaceNormal(BrickFace.NegX));
        }

        // ------------------------------------------------------------ Эталоны

        /// <summary>Координаты вокселя грани по (u, v), см. раскладку в VoxelBitMath.</summary>
        static int3 FaceVoxel(BrickFace face, int u, int v)
        {
            switch (face)
            {
                case BrickFace.NegX: return new int3(0, u, v);
                case BrickFace.PosX: return new int3(7, u, v);
                case BrickFace.NegY: return new int3(u, 0, v);
                case BrickFace.PosY: return new int3(u, 7, v);
                case BrickFace.NegZ: return new int3(v, u, 0);
                default:             return new int3(v, u, 7);
            }
        }

        static ulong ReferenceFace(BrickOccupancy64 b, BrickFace face)
        {
            ulong slice = 0UL;
            for (int v = 0; v < 8; v++)
            for (int u = 0; u < 8; u++)
                if (b.GetBit(FaceVoxel(face, u, v)))
                    slice |= 1UL << (u + (v << 3));
            return slice;
        }

        static int ReferenceContact(BrickOccupancy64 a, BrickOccupancy64 b, BrickFace faceOfA)
        {
            var opposite = VoxelBitMath.Opposite(faceOfA);
            int count = 0;
            for (int v = 0; v < 8; v++)
            for (int u = 0; u < 8; u++)
                if (a.GetBit(FaceVoxel(faceOfA, u, v)) && b.GetBit(FaceVoxel(opposite, u, v)))
                    count++;
            return count;
        }

        static bool Bit(ulong w, int x, int y) => ((w >> (y + (x << 3))) & 1UL) != 0;

        static ulong ReferenceExpandY(ulong seed, ulong solid)
        {
            ulong result = 0UL;
            for (int x = 0; x < 8; x++)
            {
                int y = 0;
                while (y < 8)
                {
                    if (!Bit(solid, x, y)) { y++; continue; }
                    int start = y;
                    bool seeded = false;
                    while (y < 8 && Bit(solid, x, y)) { seeded |= Bit(seed, x, y); y++; }
                    if (seeded)
                        for (int k = start; k < y; k++)
                            result |= 1UL << (k + (x << 3));
                }
            }
            return result;
        }

        static ulong ReferenceExpandX(ulong seed, ulong solid)
        {
            ulong result = 0UL;
            for (int y = 0; y < 8; y++)
            {
                int x = 0;
                while (x < 8)
                {
                    if (!Bit(solid, x, y)) { x++; continue; }
                    int start = x;
                    bool seeded = false;
                    while (x < 8 && Bit(solid, x, y)) { seeded |= Bit(seed, x, y); x++; }
                    if (seeded)
                        for (int k = start; k < x; k++)
                            result |= 1UL << (y + (k << 3));
                }
            }
            return result;
        }
    }
}

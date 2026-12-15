using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;
using VoxelTear.Physics;
using Random = Unity.Mathematics.Random;

namespace VoxelTear.Tests.EditMode
{
    /// <summary>M3: Box-Greedy, Physics LOD, масса/инерция, сборка коллайдеров и безопасная утилизация.</summary>
    public class M3PhysicsTests
    {
        World m_World;
        EntityManager m_Em;

        [SetUp]
        public void SetUp()
        {
            m_World = new World("M3 Test World");
            m_World.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            m_Em = m_World.EntityManager;
        }

        [TearDown]
        public void TearDown() => m_World.Dispose();

        // ------------------------------------------------------------ Box-Greedy

        [Test]
        public void Greedy_SolidWall32x32x4_IsOneBox()
        {
            var dims = new int3(32, 32, 4);
            var grid = new NativeArray<byte>(dims.x * dims.y * dims.z, Allocator.Temp);
            for (int i = 0; i < grid.Length; i++) grid[i] = 1;
            var boxes = new NativeList<VoxelBox>(Allocator.Temp);

            VoxelBoxGreedy.Merge(grid, dims, boxes);

            Assert.AreEqual(1, boxes.Length);
            Assert.AreEqual(dims, boxes[0].Size);
        }

        [Test]
        public void Greedy_ExactCoverWithoutOverlap_Fuzz()
        {
            var rng = new Random(2718);
            for (int n = 0; n < 150; n++)
            {
                var dims = rng.NextInt3(new int3(1), new int3(14));
                float density = rng.NextFloat(0.05f, 0.95f);
                int total = dims.x * dims.y * dims.z;
                var src = new NativeArray<byte>(total, Allocator.Temp);
                for (int i = 0; i < total; i++) src[i] = (byte)(rng.NextFloat() < density ? 1 : 0);
                var work = new NativeArray<byte>(src, Allocator.Temp);
                var cover = new NativeArray<byte>(total, Allocator.Temp);
                var boxes = new NativeList<VoxelBox>(Allocator.Temp);

                VoxelBoxGreedy.Merge(work, dims, boxes);

                for (int b = 0; b < boxes.Length; b++)
                {
                    var box = boxes[b];
                    for (int z = box.Min.z; z < box.Min.z + box.Size.z; z++)
                    for (int x = box.Min.x; x < box.Min.x + box.Size.x; x++)
                    for (int y = box.Min.y; y < box.Min.y + box.Size.y; y++)
                    {
                        int i = VoxelBoxGreedy.Index(x, y, z, dims);
                        Assert.AreEqual(1, src[i], $"grid {n}: бокс покрывает воздух");
                        Assert.AreEqual(0, cover[i], $"grid {n}: боксы пересекаются");
                        cover[i] = 1;
                    }
                }
                for (int i = 0; i < total; i++)
                    Assert.AreEqual(src[i], cover[i], $"grid {n}: непокрытый воксель {i}");
            }
        }

        [Test]
        public void Greedy_BuildDenseFromArena_MatchesVoxels()
        {
            var arena = VoxelVolumeFactory.GetArena(m_Em);
            var dims = new int3(13, 9, 11); // не кратно 8
            int3 brickDims = (dims + 7) >> 3;
            int offset = arena.AllocateVolume(brickDims);
            var rng = new Random(99);
            for (int i = 0; i < 400; i++)
                arena.SetVoxel(offset, brickDims, rng.NextInt3(int3.zero, dims), VoxelMaterialIds.Brick);

            var dense = new NativeArray<byte>(dims.x * dims.y * dims.z, Allocator.Temp);
            VoxelBoxGreedy.BuildDense(arena, offset, brickDims, dims, dense);

            for (int z = 0; z < dims.z; z++)
            for (int y = 0; y < dims.y; y++)
            for (int x = 0; x < dims.x; x++)
                Assert.AreEqual(arena.IsSolid(offset, brickDims, new int3(x, y, z)) ? 1 : 0,
                                dense[VoxelBoxGreedy.Index(x, y, z, dims)], $"voxel {x},{y},{z}");
        }

        [Test]
        public void PhysicsLod_CoarsenIsSupersetAndReducesBoxes()
        {
            var dims = new int3(64, 48, 4);
            var rng = new Random(8);
            int total = dims.x * dims.y * dims.z;
            var fine = new NativeArray<byte>(total, Allocator.Temp);
            for (int i = 0; i < total; i++) fine[i] = (byte)(rng.NextFloat() < 0.08f ? 0 : 1);

            int3 cdims = VoxelBoxGreedy.CoarsenedDims(dims);
            var coarse = new NativeArray<byte>(cdims.x * cdims.y * cdims.z, Allocator.Temp);
            VoxelBoxGreedy.Coarsen(fine, dims, coarse);

            for (int z = 0; z < dims.z; z++)
            for (int x = 0; x < dims.x; x++)
            for (int y = 0; y < dims.y; y++)
                if (fine[VoxelBoxGreedy.Index(x, y, z, dims)] != 0)
                    Assert.AreEqual(1, coarse[VoxelBoxGreedy.Index(x >> 1, y >> 1, z >> 1, cdims)]);

            var fineBoxes = new NativeList<VoxelBox>(Allocator.Temp);
            var coarseBoxes = new NativeList<VoxelBox>(Allocator.Temp);
            VoxelBoxGreedy.Merge(new NativeArray<byte>(fine, Allocator.Temp), dims, fineBoxes);
            VoxelBoxGreedy.Merge(coarse, cdims, coarseBoxes);
            Assert.Less(coarseBoxes.Length * 6, fineBoxes.Length, "LOD должен сокращать число боксов в разы");
        }

        // ------------------------------------------------------------ Масса и инерция

        [Test]
        public void Mass_SingleVoxel()
        {
            var arena = VoxelVolumeFactory.GetArena(m_Em);
            var palette = VoxelMaterialPalette.CreateDefaultBlob(Allocator.Persistent);
            var dims = new int3(1);
            int offset = arena.AllocateVolume(dims);
            arena.SetVoxel(offset, dims, new int3(2, 3, 4), VoxelMaterialIds.Concrete);

            var r = VoxelMassPropertiesCalculator.Compute(arena, offset, dims, 0.1f, float3.zero, ref palette.Value.Materials);

            Assert.AreEqual(1, r.VoxelCount);
            Assert.AreEqual(2.4f, r.Mass, 1e-4f);
            AssertNear(new float3(0.25f, 0.35f, 0.45f), r.CenterOfMass);
            float expected = 2.4f * 0.01f / 6f; // m s² / 6
            AssertNear(new float3(expected), r.PrincipalMoments, 1e-6f);
            palette.Dispose();
        }

        [Test]
        public void Mass_LShape_CenterOfMassAndTensorMatchBruteForce()
        {
            var arena = VoxelVolumeFactory.GetArena(m_Em);
            var palette = VoxelMaterialPalette.CreateDefaultBlob(Allocator.Persistent);
            var brickDims = new int3(2, 2, 1);
            int offset = arena.AllocateVolume(brickDims);
            float s = 0.1f;
            float3 origin = new float3(-0.3f, 0.1f, 0.2f);

            // L: горизонтальная полка 12x2x3 + вертикальная стойка 2x10x3, смешанные материалы
            double mass = 0; double3 first = 0;
            var voxels = new System.Collections.Generic.List<(float3 p, double m)>();
            for (int z = 0; z < 3; z++)
            for (int y = 0; y < 12; y++)
            for (int x = 0; x < 12; x++)
            {
                bool solid = y < 2 || x < 2;
                if (!solid) continue;
                byte mat = x < 2 ? VoxelMaterialIds.SteelRebar : VoxelMaterialIds.SoftWood;
                arena.SetVoxel(offset, brickDims, new int3(x, y, z), mat);
                double m = palette.Value.Materials[mat].Density * s * s * s;
                float3 p = origin + (new float3(x, y, z) + 0.5f) * s;
                voxels.Add((p, m));
                mass += m; first += m * (double3)p;
            }
            double3 c = first / mass;

            var r = VoxelMassPropertiesCalculator.Compute(arena, offset, brickDims, s, origin, ref palette.Value.Materials);
            Assert.AreEqual((float)mass, r.Mass, 1e-3f);
            AssertNear((float3)c, r.CenterOfMass, 1e-5f);

            // Прямой тензор относительно ЦМ
            double3x3 I = double3x3.zero;
            foreach (var (p, m) in voxels)
            {
                double3 d = (double3)p - c;
                double rr = math.dot(d, d) + s * s / 6.0;
                I += m * (rr * double3x3.identity - new double3x3(d.x * d, d.y * d, d.z * d));
            }
            for (int col = 0; col < 3; col++)
                AssertNear((float3)I[col], r.InertiaAboutCoM[col], 1e-4f);

            // Главные оси восстанавливают тензор: R diag Rᵀ = I
            float3x3 R = new float3x3(r.PrincipalAxes);
            float3x3 rebuilt = math.mul(R, math.mul(float3x3.Scale(r.PrincipalMoments), math.transpose(R)));
            for (int col = 0; col < 3; col++)
                AssertNear(r.InertiaAboutCoM[col], rebuilt[col], 1e-4f);

            palette.Dispose();
        }

        [Test]
        public void Jacobi_DiagonalizesRandomSymmetric()
        {
            var rng = new Random(4);
            for (int n = 0; n < 500; n++)
            {
                float a = rng.NextFloat(-5, 5), b = rng.NextFloat(-5, 5), c = rng.NextFloat(-5, 5);
                float d = rng.NextFloat(-5, 5), e = rng.NextFloat(-5, 5), f = rng.NextFloat(-5, 5);
                var m = new float3x3(a, d, e, d, b, f, e, f, c);

                VoxelMassPropertiesCalculator.DiagonalizeSymmetric(m, out float3 eig, out float3x3 rot);

                Assert.Greater(math.determinant(rot), 0.999f, "Правая тройка");
                float3x3 rebuilt = math.mul(rot, math.mul(float3x3.Scale(eig), math.transpose(rot)));
                for (int col = 0; col < 3; col++)
                    AssertNear(m[col], rebuilt[col], 1e-3f);
            }
        }

        // ------------------------------------------------------------ Система сборки

        Entity CreateFilledVolume(int3 voxelDims, VoxelVolumeFlags flags, System.Func<int3, bool> shape, byte material)
        {
            var e = VoxelVolumeFactory.CreateCenteredVolume(m_Em, voxelDims, 0.1f, flags, float3.zero, quaternion.identity);
            var w = VoxelVolumeFactory.BeginWrite(m_Em, e);
            for (int z = 0; z < voxelDims.z; z++)
            for (int y = 0; y < voxelDims.y; y++)
            for (int x = 0; x < voxelDims.x; x++)
                if (shape(new int3(x, y, z)))
                    w.Set(new int3(x, y, z), material);
            w.End();
            return e;
        }

        [Test]
        public void ColliderSystem_DynamicLShape_GetsCompoundAndTrueMass()
        {
            var e = CreateFilledVolume(new int3(12, 12, 3), VoxelVolumeFlags.AllowSplitting,
                v => v.y < 2 || v.x < 2, VoxelMaterialIds.Concrete);
            var system = m_World.GetOrCreateSystem<VoxelColliderBuildSystem>();
            system.Update(m_World.Unmanaged);

            Assert.IsFalse(m_Em.IsComponentEnabled<VoxelColliderDirty>(e));
            var collider = m_Em.GetComponentData<PhysicsCollider>(e);
            Assert.IsTrue(collider.IsValid);
            Assert.AreEqual(ColliderType.Compound, collider.Value.Value.Type);
            Assert.Greater(m_Em.GetComponentData<VoxelColliderOwnership>(e).BoxCount, 1);

            int voxels = m_Em.GetComponentData<VoxelVolumeHeader>(e).ActiveVoxelCount;
            float mass = voxels * 2.4f;
            var pm = m_Em.GetComponentData<PhysicsMass>(e);
            Assert.AreEqual(1f / mass, pm.InverseMass, 1e-6f);
            Assert.IsTrue(m_Em.HasComponent<PhysicsVelocity>(e));

            // ЦМ L-формы смещён к углу: x и y меньше центра сетки (центр = 0 в центрированном объёме)
            Assert.Less(pm.CenterOfMass.x, -0.1f);
            Assert.Less(pm.CenterOfMass.y, -0.1f);
        }

        [Test]
        public void ColliderSystem_AnchoredVolumeIsStatic()
        {
            var e = CreateFilledVolume(new int3(8, 2, 8), VoxelVolumeFlags.IsAnchored, _ => true, VoxelMaterialIds.Concrete);
            m_World.GetOrCreateSystem<VoxelColliderBuildSystem>().Update(m_World.Unmanaged);

            Assert.IsTrue(m_Em.HasComponent<PhysicsCollider>(e));
            Assert.AreEqual(ColliderType.Box, m_Em.GetComponentData<PhysicsCollider>(e).Value.Value.Type);
            Assert.IsFalse(m_Em.HasComponent<PhysicsVelocity>(e), "Статическое тело — без PhysicsVelocity");
        }

        [Test]
        public void ColliderSystem_LargeVolumeUsesPhysicsLod()
        {
            var e = CreateFilledVolume(new int3(32, 32, 4), VoxelVolumeFlags.AllowSplitting,
                v => ((v.x * 7 + v.y * 13 + v.z * 3) % 11) != 0, VoxelMaterialIds.Brick); // ~9% дыр
            m_World.GetOrCreateSystem<VoxelColliderBuildSystem>().Update(m_World.Unmanaged);
            Assert.IsTrue(m_Em.GetComponentData<VoxelColliderOwnership>(e).UsedPhysicsLod);
        }

        [Test]
        public void ColliderSystem_100Rebuilds_NoErrorsAndBoundedQueue()
        {
            var e = CreateFilledVolume(new int3(16, 16, 16), VoxelVolumeFlags.AllowSplitting,
                v => math.lengthsq(v - 8) < 49, VoxelMaterialIds.HardWood);
            var system = m_World.GetOrCreateSystem<VoxelColliderBuildSystem>();
            var rng = new Random(77);

            for (int i = 0; i < 100; i++)
            {
                var w = VoxelVolumeFactory.BeginWrite(m_Em, e);
                w.Set(rng.NextInt3(int3.zero, new int3(16)), (byte)(i % 2 == 0 ? VoxelMaterialIds.Air : VoxelMaterialIds.HardWood));
                w.End();
                system.Update(m_World.Unmanaged);
                Assert.IsTrue(m_Em.GetComponentData<PhysicsCollider>(e).IsValid, $"rebuild {i}");
            }
            // Старые blob'ы освобождаются с задержкой и не копятся: World.Dispose в TearDown освободит остаток,
            // утечки ловит Leak Detection.
        }

        [Test]
        public void ColliderSystem_DestroyedVolume_ReleasesColliderAndBricks()
        {
            var arena = VoxelVolumeFactory.GetArena(m_Em);
            var e = CreateFilledVolume(new int3(8), VoxelVolumeFlags.AllowSplitting, _ => true, VoxelMaterialIds.Brick);
            var build = m_World.GetOrCreateSystem<VoxelColliderBuildSystem>();
            var cleanup = m_World.GetOrCreateSystem<VoxelVolumeCleanupSystem>();
            build.Update(m_World.Unmanaged);

            m_Em.DestroyEntity(e);
            build.Update(m_World.Unmanaged);   // снимает VoxelColliderOwnership, blob — в отложенную очередь
            cleanup.Update(m_World.Unmanaged); // возвращает брики, снимает последний cleanup-компонент

            Assert.IsFalse(m_Em.Exists(e));
            Assert.AreEqual(0, arena.LiveBrickCount);

            for (int i = 0; i < VoxelColliderBuildSystem.DisposeDelayFrames + 1; i++)
                build.Update(m_World.Unmanaged); // отложенный Dispose без исключений
        }

        static void AssertNear(float3 expected, float3 actual, float tolerance = 1e-4f)
        {
            Assert.That(math.all(math.abs(expected - actual) <= tolerance), $"expected {expected}, got {actual}");
        }
    }
}

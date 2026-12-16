using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;
using VoxelTear.Gameplay;

namespace VoxelTear.Tests.EditMode
{
    public class M7RaycastTests
    {
        [Test]
        public void RotatedScaledGrid_UsesActualCellsThroughHoleAndKeepsNearest()
        {
            using var world = new World("M7 aim");
            world.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            var em = world.EntityManager;
            var arena = VoxelVolumeFactory.GetArena(em);
            float3 origin = new float3(-1, -0.15f, 0.2f);
            var e = VoxelVolumeFactory.CreateVolume(em, new int3(21, 3, 3), 0.1f, VoxelVolumeFlags.None,
                new float3(6, 4, -9), quaternion.Euler(0.35f, 0.62f, -0.3f), origin);
            var w = VoxelVolumeFactory.BeginWrite(em, e);
            w.Set(new int3(0, 2, 1), VoxelMaterialIds.Brick);
            w.Set(new int3(16, 1, 1), VoxelMaterialIds.Glass);
            w.End();
            var h = em.GetComponentData<VoxelVolumeHeader>(e);
            var t = em.GetComponentData<LocalTransform>(e);
            t.Scale = 2;
            float3 eye = t.TransformPoint(origin + new float3(-0.5f, 0.15f, 0.15f));
            float3 direction = t.TransformDirection(new float3(1, 0, 0));
            var hit = new VoxelRayHit { Distance = 10f };
            Assert.IsTrue(VoxelRaycast.Trace(arena, e, h, t, origin, eye, direction, ref hit));
            Assert.AreEqual(new int3(16, 1, 1), hit.Cell);
            Assert.AreEqual(4.2f, hit.Distance, 1e-4f);
            Assert.AreEqual(VoxelMaterialIds.Glass, hit.Material);
            Assert.Less(math.dot(hit.Normal, direction), -0.999f);
            hit.Distance = 2f;
            Assert.IsFalse(VoxelRaycast.Trace(arena, e, h, t, origin, eye, direction, ref hit));
            Assert.AreEqual(2f, hit.Distance);
        }

        [Test]
        public void NegativeAxisAndParallelMiss_DoNotManufactureHits()
        {
            using var world = new World("M7 axis");
            world.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            var em = world.EntityManager;
            var arena = VoxelVolumeFactory.GetArena(em);
            var e = VoxelVolumeFactory.CreateCenteredVolume(em, new int3(5), 0.1f, VoxelVolumeFlags.None,
                float3.zero, quaternion.identity);
            var w = VoxelVolumeFactory.BeginWrite(em, e);
            w.Set(new int3(2), VoxelMaterialIds.Brick);
            w.End();
            var h = em.GetComponentData<VoxelVolumeHeader>(e);
            var t = em.GetComponentData<LocalTransform>(e);
            var hit = new VoxelRayHit { Distance = 5f };
            var origin = new float3(-0.25f);
            Assert.IsFalse(VoxelRaycast.Trace(arena, e, h, t, origin, new float3(1, 0, 1), -math.forward(), ref hit));
            Assert.IsTrue(VoxelRaycast.Trace(arena, e, h, t, origin, math.forward(), -math.forward(), ref hit));
            Assert.AreEqual(0.95f, hit.Distance, 1e-5f);
            Assert.AreEqual(math.forward(), hit.Normal);
        }
    }
}

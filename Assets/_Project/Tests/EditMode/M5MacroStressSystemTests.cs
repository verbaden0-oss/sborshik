using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;

namespace VoxelTear.Tests.EditMode
{
    public class M5MacroStressSystemTests
    {
        [Test]
        public void AnchoredVolume_ReportsHeatAndCutsOnlyFailedContact()
        {
            using var world = new World("M5 runtime stress");
            world.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            var damage = world.GetOrCreateSystem<VoxelDamageSystem>();
            var stress = world.GetOrCreateSystem<MacroStressSystem>();
            var em = world.EntityManager;
            var e = VoxelVolumeFactory.CreateVolume(em, new int3(8, 16, 8), 0.1f,
                VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.AllowSplitting, float3.zero, quaternion.identity, float3.zero);
            var w = VoxelVolumeFactory.BeginWrite(em, e);
            w.FillBox(int3.zero, new int3(1, 8, 1), VoxelMaterialIds.Concrete);
            w.FillBox(new int3(0, 8, 0), new int3(8, 16, 8), VoxelMaterialIds.Concrete);
            var cellBelow = new int3(0, 7, 0);
            var cellAbove = new int3(0, 8, 0);
            w.Set(cellBelow, VoxelMaterialIds.Glass);
            w.Set(cellAbove, VoxelMaterialIds.Glass);
            w.End();
            em.SetComponentEnabled<VoxelGpuDirty>(e, false);
            em.SetComponentEnabled<VoxelColliderDirty>(e, false);

            using var commandQuery = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelSeamCut>());
            var stream = commandQuery.GetSingletonEntity();
            for (int tick = 0; tick < 5 && em.GetBuffer<VoxelSeamCut>(stream).IsEmpty; tick++)
                stress.Update(world.Unmanaged);

            var before = em.GetComponentData<VoxelVolumeHeader>(e);
            var history = em.GetBuffer<VoxelBrickStress>(e);
            Assert.AreEqual(2, history.Length);
            Assert.Greater(history[1].Ratio, 1f);
            Assert.IsTrue(history[0].Supported && history[1].Supported);
            Assert.IsFalse(em.IsComponentEnabled<VoxelGpuDirty>(e), "Load-only data must not dirty geometry.");
            Assert.IsTrue(em.GetBuffer<VoxelChangedBrick>(e).IsEmpty);
            var queued = em.GetBuffer<VoxelSeamCut>(stream);
            Assert.AreEqual(1, queued.Length);
            Assert.AreEqual(e, queued[0].Target);
            Assert.AreEqual(BrickFace.PosY, queued[0].Face);
            Assert.AreEqual(1UL, queued[0].ContactMask);
            Assert.AreEqual(0UL, queued[0].CutA, "Preserve the anchored side of the equal-strength contact.");
            Assert.AreEqual(1UL, queued[0].CutB);

            damage.Update(world.Unmanaged);
            Assert.IsTrue(em.GetBuffer<VoxelSeamCut>(stream).IsEmpty);
            var after = em.GetComponentData<VoxelVolumeHeader>(e);
            var arena = VoxelVolumeFactory.GetArena(em);
            Assert.AreEqual(before.ActiveVoxelCount - 1, after.ActiveVoxelCount);
            Assert.AreEqual(VoxelMaterialIds.Glass, arena.GetMaterial(after.ArenaMacroOffset, after.BrickDims, cellBelow));
            Assert.AreEqual(VoxelMaterialIds.Air, arena.GetMaterial(after.ArenaMacroOffset, after.BrickDims, cellAbove));
            Assert.IsTrue(em.IsComponentEnabled<VoxelIntegrityDirty>(e));
        }
    }
}

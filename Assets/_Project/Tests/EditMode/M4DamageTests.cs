using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;

namespace VoxelTear.Tests.EditMode
{
    public class M4DamageTests
    {
        World m_World;
        EntityManager m_Em;
        SystemHandle m_System;
        Entity m_Stream;
        VoxelArena m_Arena;

        [SetUp]
        public void SetUp()
        {
            m_World = new World("M4 damage");
            m_World.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            m_Em = m_World.EntityManager;
            m_Arena = VoxelVolumeFactory.GetArena(m_Em);
            m_System = m_World.GetOrCreateSystem<VoxelDamageSystem>();
            using var q = m_Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelDamageCommand>());
            m_Stream = q.GetSingletonEntity();
        }

        [TearDown]
        public void TearDown() => m_World.Dispose();

        Entity Block(int3 dims, byte material, float3 pos = default)
        {
            var e = VoxelVolumeFactory.CreateCenteredVolume(m_Em, dims, 0.1f, VoxelVolumeFlags.AllowSplitting,
                pos, quaternion.identity);
            var w = VoxelVolumeFactory.BeginWrite(m_Em, e);
            w.FillBox(int3.zero, dims, material);
            w.End();
            Clean(e);
            return e;
        }

        void Clean(Entity e)
        {
            m_Em.SetComponentEnabled<VoxelGpuDirty>(e, false);
            m_Em.SetComponentEnabled<VoxelColliderDirty>(e, false);
            m_Em.GetBuffer<VoxelChangedBrick>(e).Clear();
        }

        VoxelVolumeHeader Header(Entity e) => m_Em.GetComponentData<VoxelVolumeHeader>(e);
        byte Read(Entity e, int3 v)
        {
            var h = Header(e);
            return m_Arena.GetMaterial(h.ArenaMacroOffset, h.BrickDims, v);
        }

        void Apply(params VoxelDamageCommand[] commands)
        {
            foreach (var c in commands) m_Em.GetBuffer<VoxelDamageCommand>(m_Stream).Add(c);
            m_System.Update(m_World.Unmanaged);
            Assert.IsTrue(m_Em.GetBuffer<VoxelDamageCommand>(m_Stream).IsEmpty);
        }

        [Test]
        public void PartialDamage_OnlyDirtiesAppearance_ThenBreaksAndFreesLastBrick()
        {
            var e = Block(new int3(1), VoxelMaterialIds.SteelRebar);
            var c = VoxelDamageCommand.Sphere(e, float3.zero, 0.04f, 1200);
            Apply(c);
            Assert.AreEqual(1, Header(e).ActiveVoxelCount);
            Assert.AreEqual(1, m_Arena.LiveDamageCount);
            Assert.IsTrue(m_Em.IsComponentEnabled<VoxelGpuDirty>(e));
            Assert.IsFalse(m_Em.IsComponentEnabled<VoxelColliderDirty>(e));
            Assert.IsFalse(m_Em.IsComponentEnabled<VoxelIntegrityDirty>(e));
            Assert.IsTrue(m_Em.GetBuffer<MicroDebrisSpawn>(m_Stream).IsEmpty);
            Clean(e);
            Apply(c, c);
            Assert.AreEqual(0, Header(e).ActiveVoxelCount);
            Assert.AreEqual(0, m_Arena.LiveBrickCount);
            Assert.AreEqual(0, m_Arena.LiveDamageCount);
            Assert.IsTrue(m_Em.IsComponentEnabled<VoxelGpuDirty>(e));
            Assert.IsTrue(m_Em.IsComponentEnabled<VoxelColliderDirty>(e));
            Assert.IsTrue(m_Em.IsComponentEnabled<VoxelIntegrityDirty>(e));
            Assert.AreEqual(1, m_Em.GetBuffer<MicroDebrisSpawn>(m_Stream).Length);
            var changes = m_Em.GetBuffer<VoxelChangedBrick>(e);
            Assert.AreEqual(1, changes.Length);
            Assert.AreEqual(VoxelArena.EmptyHandle, m_Arena.GetMacroSlot(changes[0].MacroSlot));
            Apply();
            Assert.IsTrue(m_Em.GetBuffer<MicroDebrisSpawn>(m_Stream).IsEmpty);
            Assert.IsTrue(m_Em.IsComponentEnabled<VoxelIntegrityDirty>(e));
        }

        [Test]
        public void RepeatedSmallHits_QuantizeToOne_WithoutStallingAt254()
        {
            var e = Block(new int3(1), VoxelMaterialIds.SteelRebar);
            var c = VoxelDamageCommand.Sphere(e, float3.zero, 0.03f, 1f);
            for (int i = 0; i < 254; i++) m_Em.GetBuffer<VoxelDamageCommand>(m_Stream).Add(c);
            Apply();
            Assert.AreEqual(1, Header(e).ActiveVoxelCount);
            Assert.AreEqual(1, m_Em.GetBuffer<VoxelChangedBrick>(e).Length);
            Apply(c);
            Assert.AreEqual(0, Header(e).ActiveVoxelCount);
        }

        [Test]
        public void WorldBrush_SelectsNearbyTargetsOnly_KeepsRebarAndBedrock()
        {
            var a = Block(new int3(1), VoxelMaterialIds.Concrete);
            var b = Block(new int3(1), VoxelMaterialIds.SteelRebar);
            var c = Block(new int3(1), VoxelMaterialIds.BedrockAnchor);
            var d = Block(new int3(1), VoxelMaterialIds.Brick, new float3(3, 0, 0));
            Apply(VoxelDamageCommand.Sphere(Entity.Null, float3.zero, 0.2f, 800));
            Assert.AreEqual(0, Header(a).ActiveVoxelCount);
            Assert.AreEqual(1, Header(b).ActiveVoxelCount);
            Assert.IsTrue(m_Em.IsComponentEnabled<VoxelGpuDirty>(b));
            Assert.IsFalse(m_Em.IsComponentEnabled<VoxelGpuDirty>(c));
            Assert.IsFalse(m_Em.IsComponentEnabled<VoxelGpuDirty>(d));
        }

        [Test]
        public void InvalidMissAndStaleTarget_LeaveVolumeIntact()
        {
            var dead = Block(new int3(1), VoxelMaterialIds.SoftWood);
            var e = Block(new int3(1), VoxelMaterialIds.SoftWood);
            m_Em.DestroyEntity(dead);
            Apply(VoxelDamageCommand.Sphere(dead, float3.zero, 1f, 999),
                  VoxelDamageCommand.Sphere(e, float3.zero, 0f, 999),
                  VoxelDamageCommand.Sphere(e, float3.zero, 1f, float.NaN),
                  VoxelDamageCommand.Sphere(e, new float3(9), 1f, 999),
                  VoxelDamageCommand.Cone(e, float3.zero, float3.zero, 1f, 1f, 900));
            Assert.IsFalse(m_Em.IsComponentEnabled<VoxelGpuDirty>(e));
            Assert.AreEqual(1, Header(e).ActiveVoxelCount);
        }

        [Test]
        public void OrientedBox_HandlesGridOriginRotationScaleAndPendingFullUpload()
        {
            var e = VoxelVolumeFactory.CreateVolume(m_Em, new int3(5, 1, 1), 0.1f, VoxelVolumeFlags.None,
                new float3(2, 3, 4), quaternion.RotateY(math.PI * 0.5f), new float3(-0.25f, 0.1f, 0.3f));
            var t = m_Em.GetComponentData<LocalTransform>(e);
            t.Scale = 2f;
            m_Em.SetComponentData(e, t);
            var w = VoxelVolumeFactory.BeginWrite(m_Em, e);
            w.FillBox(int3.zero, w.VoxelDims, VoxelMaterialIds.Brick);
            w.End();
            var center = t.TransformPoint(new float3(0, 0.15f, 0.35f));
            Apply(VoxelDamageCommand.Obb(e, center, new float3(0.31f, 0.04f, 0.04f), t.Rotation, 3000));
            Assert.AreEqual(2, Header(e).ActiveVoxelCount);
            Assert.AreEqual(VoxelMaterialIds.Brick, Read(e, int3.zero));
            Assert.AreEqual(VoxelMaterialIds.Air, Read(e, new int3(3, 0, 0)));
            Assert.IsTrue(m_Em.GetBuffer<VoxelChangedBrick>(e).IsEmpty);
        }

        [Test]
        public void FiniteCone_CutsForwardOnly_CrossesBrickBoundary()
        {
            var e = Block(new int3(17, 3, 1), VoxelMaterialIds.Brick);
            Apply(VoxelDamageCommand.Cone(e, new float3(-0.15f, 0, 0), new float3(3, 0, 0), 0.5f, 0.08f, 4000));
            Assert.AreEqual(VoxelMaterialIds.Brick, Read(e, new int3(6, 1, 0)));
            Assert.AreEqual(VoxelMaterialIds.Brick, Read(e, new int3(12, 1, 0)));
            Assert.AreEqual(VoxelMaterialIds.Brick, Read(e, new int3(8, 0, 0)));
            Assert.AreEqual(17 * 3 - 5, Header(e).ActiveVoxelCount);
            Assert.AreEqual(2, m_Em.GetBuffer<VoxelChangedBrick>(e).Length);
        }

        [Test]
        public void WoodAndGlass_ExtendOutsideRadius_WithDistinctDeterministicPatterns()
        {
            var wood = Block(new int3(21, 13, 1), VoxelMaterialIds.SoftWood);
            Apply(VoxelDamageCommand.Sphere(wood, float3.zero, 0.3f, 800));
            Assert.AreEqual(VoxelMaterialIds.Air, Read(wood, new int3(16, 6, 0)));
            Assert.AreEqual(VoxelMaterialIds.SoftWood, Read(wood, new int3(10, 12, 0)));

            var a = Block(new int3(21, 21, 1), VoxelMaterialIds.Glass);
            var b = Block(new int3(21, 21, 1), VoxelMaterialIds.Glass);
            Apply(VoxelDamageCommand.Sphere(a, float3.zero, 0.5f, 80, seed: 45),
                  VoxelDamageCommand.Sphere(b, float3.zero, 0.5f, 80, seed: 45));
            int outside = 0;
            for (int y = 0; y < 21; y++)
            for (int x = 0; x < 21; x++)
            {
                var v = new int3(x, y, 0);
                Assert.AreEqual(Read(a, v), Read(b, v));
                if (Read(a, v) == 0 && math.length(new float2(x - 10, y - 10)) > 5f) outside++;
            }
            Assert.Greater(outside, 0);
            Assert.AreEqual(VoxelMaterialIds.Air, Read(a, new int3(10, 10, 0)));
            Assert.AreEqual(VoxelMaterialIds.Glass, Read(a, int3.zero));
        }
    }
}

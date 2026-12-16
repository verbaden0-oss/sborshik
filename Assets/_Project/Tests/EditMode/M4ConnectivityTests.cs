using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;

namespace VoxelTear.Tests.EditMode
{
    public class M4ConnectivityTests
    {
        World m_World;
        EntityManager m_Em;
        VoxelArena m_Arena;

        [SetUp]
        public void SetUp()
        {
            m_World = new World("M4 connectivity");
            m_World.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            m_Em = m_World.EntityManager;
            m_Arena = VoxelVolumeFactory.GetArena(m_Em);
        }

        [TearDown]
        public void TearDown() => m_World.Dispose();

        [Test]
        public void TierZero_SmallHoleIsConnected_BrokenBridgeAndRemovedSupportAreNot()
        {
            var dims = new int3(17, 9, 1);
            var e = VoxelVolumeFactory.CreateCenteredVolume(m_Em, dims, 0.1f, VoxelVolumeFlags.AllowSplitting,
                float3.zero, quaternion.identity);
            var w = VoxelVolumeFactory.BeginWrite(m_Em, e);
            w.FillBox(int3.zero, dims, VoxelMaterialIds.Brick);
            w.End();
            var system = m_World.GetOrCreateSystem<VoxelDamageSystem>();
            using var q = m_Em.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            q.GetSingletonBuffer<VoxelDamageCommand>().Add(VoxelDamageCommand.Sphere(e, float3.zero, 0.04f, 900));
            system.Update(m_World.Unmanaged);
            Assert.IsFalse(m_Em.IsComponentEnabled<VoxelIntegrityDirty>(e));
            Assert.AreEqual(152, m_Em.GetComponentData<VoxelVolumeHeader>(e).ActiveVoxelCount);
            q.GetSingletonBuffer<VoxelDamageCommand>().Add(VoxelDamageCommand.Obb(e, float3.zero,
                new float3(0.04f, 0.55f, 0.1f), quaternion.identity, 2000));
            system.Update(m_World.Unmanaged);
            Assert.IsTrue(m_Em.IsComponentEnabled<VoxelIntegrityDirty>(e));

            var h = m_Em.GetComponentData<VoxelVolumeHeader>(e);
            h.Flags |= VoxelVolumeFlags.IsAnchored;
            using var removed = new NativeArray<int3>(new[] { new int3(8, 0, 0) }, Allocator.Temp);
            Assert.IsFalse(CavityBorderReconnectionJob.Connected(m_Arena, h, removed));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BitwiseComponents_MatchReferenceBfsAcrossEveryBrickFace(bool anchored)
        {
            var dims = new int3(19, 13, 17);
            var flags = VoxelVolumeFlags.AllowSplitting | (anchored ? VoxelVolumeFlags.IsAnchored : 0);
            var e = VoxelVolumeFactory.CreateCenteredVolume(m_Em, dims, 0.1f, flags, float3.zero, quaternion.identity);
            using var q = m_Em.CreateEntityQuery(ComponentType.ReadOnly<VoxelMaterialTable>());
            var palette = q.GetSingleton<VoxelMaterialTable>().Table;
            using var islands = new NativeList<ExtractedIsland>(Allocator.TempJob);
            using var voxels = new NativeList<int3>(Allocator.TempJob);
            var random = new Random(427);
            for (int pass = 0; pass < 6; pass++)
            {
                var filled = new HashSet<int3>();
                var w = VoxelVolumeFactory.BeginWrite(m_Em, e);
                var anchor = new int3(17, 9, 15);
                for (int x = 0; x < dims.x; x++)
                for (int y = 0; y < dims.y; y++)
                for (int z = 0; z < dims.z; z++)
                {
                    var v = new int3(x, y, z);
                    bool special = v.Equals(anchor);
                    bool solid = special || random.NextFloat() < (0.12f + 0.11f * pass);
                    if (solid) filled.Add(v);
                    w.Set(v, special ? VoxelMaterialIds.BedrockAnchor : solid ? VoxelMaterialIds.Brick : VoxelMaterialIds.Air);
                }
                w.End();
                new BitwiseFloodFillJob
                {
                    Header = m_Em.GetComponentData<VoxelVolumeHeader>(e), Arena = m_Arena,
                    Palette = palette, Islands = islands, Voxels = voxels
                }.Run();

                var labels = new Dictionary<int3, int>();
                for (int i = 0; i < islands.Length; i++)
                {
                    var island = islands[i];
                    Assert.Greater(island.Mass, 0f);
                    for (int k = 0; k < island.Count; k++)
                        labels.Add(voxels[island.Start + k], i);
                }
                int detached = 0, count = 0;
                var queue = new Queue<int3>();
                var component = new List<int3>();
                foreach (var start in new List<int3>(filled))
                {
                    if (!filled.Remove(start)) continue;
                    component.Clear();
                    queue.Enqueue(start);
                    bool stable = false;
                    while (queue.Count != 0)
                    {
                        int3 pos = queue.Dequeue();
                        component.Add(pos);
                        stable |= anchored && (pos.y == 0 || pos.Equals(anchor));
                        for (int f = 0; f < 6; f++)
                        {
                            var n = pos + VoxelBitMath.FaceNormal((BrickFace)f);
                            if (filled.Remove(n)) queue.Enqueue(n);
                        }
                    }
                    if (stable) continue;
                    count++;
                    detached += component.Count;
                    int label = labels[start];
                    foreach (var v in component) Assert.AreEqual(label, labels[v]);
                }
                Assert.AreEqual(count, islands.Length);
                Assert.AreEqual(detached, voxels.Length);
            }
        }
    }
}

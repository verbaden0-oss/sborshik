using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Physics;
using VoxelTear.Rendering;

namespace VoxelTear.Tests.PlayMode
{
    public class M4DestructionPlayModeTests
    {
        readonly List<Entity> m_Created = new List<Entity>();

        [UnityTearDown]
        public IEnumerator Cleanup()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (world != null && world.IsCreated)
                foreach (var e in m_Created)
                    if (world.EntityManager.Exists(e))
                        world.EntityManager.DestroyEntity(e);
            m_Created.Clear();
            yield return null;
        }

        [UnityTest]
        public IEnumerator SeverBothSupports_DetachesRoof_RebuildsBodiesAndEmitsDebris()
        {
            SceneManager.LoadScene("DemolitionSandbox", LoadSceneMode.Single);
            yield return null;
            var world = World.DefaultGameObjectInjectionWorld;
            var em = world.EntityManager;
            float3 origin = new float3(30, 2, 0);
            var arch = VoxelVolumeFactory.CreateVolume(em, new int3(19, 9, 1), 0.1f,
                VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.AllowSplitting, origin, quaternion.identity, float3.zero);
            m_Created.Add(arch);
            var w = VoxelVolumeFactory.BeginWrite(em, arch);
            w.FillBox(int3.zero, new int3(1, 8, 1), VoxelMaterialIds.Concrete);
            w.FillBox(new int3(18, 0, 0), new int3(19, 8, 1), VoxelMaterialIds.Concrete);
            w.FillBox(new int3(0, 8, 0), new int3(19, 9, 1), VoxelMaterialIds.Brick);
            w.End();
            VoxelRenderResources.AddRenderComponents(em, arch);
            yield return null;
            yield return null;
            Assert.IsTrue(em.HasComponent<PhysicsCollider>(arch));
            var gpu = world.GetExistingSystemManaged<MicroDebrisGpuSystem>();
            long emitted = gpu.TotalSpawned;
            using var q = em.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            var commands = q.GetSingletonBuffer<VoxelDamageCommand>();
            commands.Add(VoxelDamageCommand.Sphere(arch, origin + new float3(0.05f, 0.45f, 0.05f), 0.035f, 2000f, 0));
            commands.Add(VoxelDamageCommand.Sphere(arch, origin + new float3(1.85f, 0.45f, 0.05f), 0.035f, 2000f, 0));
            yield return null;
            yield return null;
            Assert.AreEqual(8, em.GetComponentData<VoxelVolumeHeader>(arch).ActiveVoxelCount);
            Assert.IsFalse(em.IsComponentEnabled<VoxelColliderDirty>(arch));
            Entity roof = Entity.Null;
            using var pieces = em.CreateEntityQuery(ComponentType.ReadOnly<DebrisBody>(), ComponentType.ReadOnly<VoxelVolumeHeader>());
            using (var spawned = pieces.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < spawned.Length; i++)
                {
                    var e = spawned[i];
                    var pose = em.GetComponentData<LocalTransform>(e);
                    if (math.abs(pose.Position.x - 30.95f) > 0.01f) continue;
                    m_Created.Add(e);
                    roof = e;
                }
            }
            Assert.AreNotEqual(Entity.Null, roof);
            Assert.AreEqual(25, em.GetComponentData<VoxelVolumeHeader>(roof).ActiveVoxelCount);
            Assert.IsTrue(em.HasComponent<PhysicsMass>(roof) && em.HasComponent<PhysicsVelocity>(roof));
            Assert.Less(math.length(em.GetComponentData<PhysicsMass>(roof).CenterOfMass), 0.001f);
            if (SystemInfo.supportsComputeShaders && SystemInfo.supportsInstancing)
            {
                Assert.GreaterOrEqual(gpu.TotalSpawned - emitted, 2);
                Assert.IsFalse(em.IsComponentEnabled<VoxelGpuDirty>(arch));
                Assert.IsFalse(em.IsComponentEnabled<VoxelGpuDirty>(roof));
            }
            float y = em.GetComponentData<LocalTransform>(roof).Position.y;
            yield return new WaitForSeconds(0.12f);
            Assert.Less(em.GetComponentData<LocalTransform>(roof).Position.y, y);
            LogAssert.NoUnexpectedReceived();
        }
    }
}

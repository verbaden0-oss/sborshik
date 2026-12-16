using System.Collections;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;

namespace VoxelTear.Tests.PlayMode
{
    public class M5CollisionImpactPlayModeTests
    {
        Entity m_Glass;
        Entity m_Debris;

        [UnityTearDown]
        public IEnumerator Cleanup()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (world != null && world.IsCreated)
            {
                var em = world.EntityManager;
                if (em.Exists(m_Glass)) em.DestroyEntity(m_Glass);
                if (em.Exists(m_Debris)) em.DestroyEntity(m_Debris);
            }
            m_Glass = m_Debris = Entity.Null;
            yield return null;
        }

        [UnityTest]
        public IEnumerator FallingConcreteBreaksGlassWithoutAnExplicitDamageCommand() =>
            CheckFall(VoxelVolumeFlags.AllowSplitting | VoxelVolumeFlags.IsDebrisTierA);

        [UnityTest]
        public IEnumerator OrdinaryDynamicVolumeAlsoBreaksGlass() =>
            CheckFall(VoxelVolumeFlags.AllowSplitting);

        IEnumerator CheckFall(VoxelVolumeFlags flags)
        {
            SceneManager.LoadScene("DemolitionSandbox", LoadSceneMode.Single);
            yield return null;

            var em = World.DefaultGameObjectInjectionWorld.EntityManager;
            var center = new float3(45f, 1.5f, 0f);
            var glassDims = new int3(16, 1, 16);
            m_Glass = MakeBlock(em, glassDims, center,
                VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.IsStaticTerrain, VoxelMaterialIds.Glass);
            m_Debris = MakeBlock(em, new int3(4), center + new float3(0f, 1.5f, 0f),
                flags, VoxelMaterialIds.Concrete);

            int initialCount = glassDims.x * glassDims.z;
            bool carved = false;
            float timeout = Time.realtimeSinceStartup + 8f;
            while (Time.realtimeSinceStartup < timeout)
            {
                yield return null;
                if (em.GetComponentData<VoxelVolumeHeader>(m_Glass).ActiveVoxelCount < initialCount)
                {
                    carved = true;
                    break;
                }
            }
            Assert.IsTrue(carved, "Стекло не изменилось после столкновения двух OVV.");
            Assert.IsTrue(em.HasComponent<PhysicsVelocity>(m_Debris));
            Assert.Less(em.GetComponentData<PhysicsVelocity>(m_Debris).Linear.y, 0f,
                "После подтверждённого пролома обломок продолжает движение вниз.");
            Assert.Less(em.GetComponentData<LocalTransform>(m_Debris).Position.y, center.y + 0.45f);
        }

        static Entity MakeBlock(EntityManager em, int3 dims, float3 center, VoxelVolumeFlags flags, byte material)
        {
            var e = VoxelVolumeFactory.CreateCenteredVolume(em, dims, 0.1f, flags, center, quaternion.identity);
            var writer = VoxelVolumeFactory.BeginWrite(em, e);
            writer.FillBox(int3.zero, dims, material);
            writer.End();
            return e;
        }
    }
}

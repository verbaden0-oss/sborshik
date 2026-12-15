using System.Collections;
using System.Collections.Generic;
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
using VoxelTear.Physics;

namespace VoxelTear.Tests.PlayMode
{
    /// <summary>
    /// M3: L- и Т-образные OVV падают на воксельный пол и опрокидываются вокруг истинного центра масс.
    /// </summary>
    public class M3PhysicsPlayModeTests
    {
        const float SimulatedSeconds = 4f;

        readonly List<Entity> m_Created = new List<Entity>();

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            // Пустая сцена: в World остаются только наши сущности (без стенда M2)
            SceneManager.LoadScene("DemolitionSandbox", LoadSceneMode.Single);
            yield return null;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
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
        public IEnumerator LAndTShapes_FallAndTipOverOntoFloor()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            Assert.IsNotNull(world);
            var em = world.EntityManager;

            // Статический пол 8 x 0.2 x 8 м, верх на y = 0
            var floor = VoxelVolumeFactory.CreateCenteredVolume(em, new int3(80, 2, 80), 0.1f,
                VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.IsStaticTerrain, new float3(0, -0.1f, 0), quaternion.identity);
            Fill(em, floor, _ => true, VoxelMaterialIds.Concrete);
            m_Created.Add(floor);

            // L: тяжёлая стальная стойка слева + лёгкая деревянная полка вправо — ЦМ далеко от геометрического
            // центра сетки; тело должно упасть и устойчиво лечь на полку.
            var lShape = VoxelVolumeFactory.CreateCenteredVolume(em, new int3(16, 16, 4), 0.1f,
                VoxelVolumeFlags.AllowSplitting, new float3(-1.5f, 1.2f, 0), quaternion.identity);
            Fill(em, lShape, v => v.x < 3 || v.y < 2, VoxelMaterialIds.SoftWood, v => v.x < 3 ? VoxelMaterialIds.SteelRebar : VoxelMaterialIds.SoftWood);
            m_Created.Add(lShape);

            // T: перекладина сверху на ножке 0.2 м. Опрокидывание начинается, когда ЦМ (~1.2 м над опорой)
            // выходит за край ножки: atan(0.1 / 1.2) ≈ 4.8°. Начальный наклон 10° — тело обязано упасть набок.
            var tShape = VoxelVolumeFactory.CreateCenteredVolume(em, new int3(16, 16, 4), 0.1f,
                VoxelVolumeFlags.AllowSplitting, new float3(1.5f, 1.0f, 0), quaternion.Euler(0, 0, math.radians(10f)));
            Fill(em, tShape, v => v.y >= 13 || (v.x >= 7 && v.x < 9), VoxelMaterialIds.Concrete);
            m_Created.Add(tShape);

            float3 lStart = em.GetComponentData<LocalTransform>(lShape).Position;
            float3 tStart = em.GetComponentData<LocalTransform>(tShape).Position;

            float elapsed = 0f;
            while (elapsed < SimulatedSeconds)
            {
                elapsed += Time.deltaTime;
                yield return null;
            }

            Assert.IsTrue(em.HasComponent<PhysicsCollider>(floor) && !em.HasComponent<PhysicsVelocity>(floor), "Пол — статическое тело");
            Assert.IsTrue(em.HasComponent<PhysicsVelocity>(lShape), "L — динамическое тело");

            var lMass = em.GetComponentData<PhysicsMass>(lShape);
            Assert.Less(lMass.CenterOfMass.x, -0.3f, "ЦМ L смещён к стальной стойке");

            AssertFellAndRests(em, lShape, lStart, "L");
            AssertFellAndRests(em, tShape, tStart, "T");

            // Т-образное тело с узкой ножкой должно опрокинуться (повернуться > 30°)
            var tRot = em.GetComponentData<LocalTransform>(tShape).Rotation;
            float tiltDeg = math.degrees(math.acos(math.clamp(math.mul(tRot, math.up()).y, -1f, 1f)));
            Assert.Greater(tiltDeg, 30f, "Т-образное тело должно упасть набок");

            LogAssert.NoUnexpectedReceived();
        }

        static void AssertFellAndRests(EntityManager em, Entity e, float3 start, string label)
        {
            var t = em.GetComponentData<LocalTransform>(e);
            Assert.IsTrue(math.all(math.isfinite(t.Position)) && math.all(math.isfinite(t.Rotation.value)), $"{label}: NaN в позе");
            Assert.Less(t.Position.y, start.y - 0.2f, $"{label}: тело не упало");
            Assert.Greater(t.Position.y, -0.5f, $"{label}: тело провалилось сквозь пол");

            var v = em.GetComponentData<PhysicsVelocity>(e);
            Assert.Less(math.length(v.Linear), 0.5f, $"{label}: тело не успокоилось (v = {v.Linear})");
        }

        static void Fill(EntityManager em, Entity e, System.Func<int3, bool> shape, byte material,
                         System.Func<int3, byte> materialOf = null)
        {
            var w = VoxelVolumeFactory.BeginWrite(em, e);
            int3 d = w.VoxelDims;
            for (int z = 0; z < d.z; z++)
            for (int y = 0; y < d.y; y++)
            for (int x = 0; x < d.x; x++)
            {
                var v = new int3(x, y, z);
                if (shape(v))
                    w.Set(v, materialOf != null ? materialOf(v) : material);
            }
            w.End();
        }
    }
}

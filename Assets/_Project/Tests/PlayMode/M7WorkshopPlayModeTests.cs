using System.Collections;
using NUnit.Framework;
using Unity.Entities;
using Unity.Collections;
using VoxelTear.Destruction;
using VoxelTear.Physics;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VoxelTear.Core;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Gameplay;
using VoxelTear.Sandbox;
using Station = VoxelTear.Sandbox.ProceduralSandboxGenerator.Station;
using ScreenState = VoxelTear.Sandbox.WorkshopSession.ScreenState;

namespace VoxelTear.Tests.PlayMode
{
    public class M7WorkshopPlayModeTests
    {
        [UnityTearDown]
        public IEnumerator Leave()
        {
            if (SceneManager.GetActiveScene().name != "Workshop") yield break;
            yield return LeaveWorkshop();
            Assert.AreEqual(1f, Time.timeScale);
        }

        static IEnumerator LeaveWorkshop()
        {
            // Не начинать асинхронное чтение SubScene тестового мира в последний кадр перед выходом.
            var game = SceneManager.GetActiveScene();
            var empty = SceneManager.CreateScene("AfterWorkshop");
            SceneManager.SetActiveScene(empty);
            yield return SceneManager.UnloadSceneAsync(game);
            yield return null;
        }

        static IEnumerator WaitFor(WorkshopSession session, ScreenState state)
        {
            double end = Time.realtimeSinceStartupAsDouble + 35.0;
            while (session.State == ScreenState.Preparing && Time.realtimeSinceStartupAsDouble < end)
                yield return null;
            Assert.AreEqual(state, session.State);
        }

        [UnityTest]
        public IEnumerator ThirtyPanelRestartsReclaimEveryOwnedHandle()
        {
            SceneManager.LoadScene(0, LoadSceneMode.Single);
            yield return null;
            var session = Object.FindFirstObjectByType<WorkshopSession>();
            yield return WaitFor(session, ScreenState.Menu);
            var range = session.Range;
            var player = range.Controller;
            var em = player.Simulation.EntityManager;
            using var owners = em.CreateEntityQuery(ComponentType.ReadOnly<SandboxOwner>());
            using var players = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerIntent>());
            var arena = VoxelVolumeFactory.GetArena(em);
            using var commands = em.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            Assert.IsFalse(em.GetComponentData<VoxelColliderOwnership>(range.House).UsedPhysicsLod);
            Assert.IsFalse(em.GetComponentData<VoxelColliderOwnership>(range.Sample).UsedPhysicsLod);
            int live = arena.LiveBrickCount;
            int damage = arena.LiveDamageCount;
            session.Play();
            for (int cycle = 0; cycle < 30; cycle++)
            {
                // Новый реальный буфер повреждения на каждой попытке. Не проверять пустой сброс.
                var original = range.Sample;
                commands.GetSingletonBuffer<VoxelDamageCommand>().Add(VoxelDamageCommand.Sphere(
                    original, new float3(0.05f, 1.55f, -9.95f), 0.04f, 50f, 0));
                yield return null;
                Assert.Greater(arena.LiveDamageCount, damage);
                session.Pause();
                session.Restart(Station.Samples);
                yield return WaitFor(session, ScreenState.Playing);
                yield return null;
                Assert.AreNotEqual(original, range.Sample);
                Assert.AreEqual(14, owners.CalculateEntityCount(), $"cycle {cycle}");
                Assert.AreEqual(1, players.CalculateEntityCount());
                Assert.AreEqual(live, arena.LiveBrickCount, $"cycle {cycle}: retained bricks");
                if (damage != arena.LiveDamageCount)
                    Assert.Fail($"cycle {cycle}: damage {damage} -> {arena.LiveDamageCount}; {DescribeDamage(em, owners, arena)}");
                Assert.IsFalse(em.IsComponentEnabled<VoxelColliderDirty>(range.Sample));
            }
            LogAssert.NoUnexpectedReceived();
        }

        // В -batchmode системный backbuffer чёрный. Просим тот же URP вывести игровую камеру
        // в собственный буфер, читаем реальные пиксели GPU. Это не захват меню IMGUI/рабочего стола.
        static Color32[] Capture(Camera camera, string stage)
        {
            const int width = 960, height = 540;
            var previous = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32);
            var image = new Texture2D(width, height, TextureFormat.RGBA32, false);
            try
            {
                var request = new UnityEngine.Rendering.RenderPipeline.StandardRequest { destination = rt };
                UnityEngine.Rendering.RenderPipeline.SubmitRenderRequest(camera, request);
                RenderTexture.active = rt;
                image.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                image.Apply(false);
#if UNITY_EDITOR
                System.IO.Directory.CreateDirectory("Logs");
                System.IO.File.WriteAllBytes("Logs/Workshop-Camera-" + stage + ".png", image.EncodeToPNG());
#endif
                var pixels = image.GetPixels32();
                int visible = 0;
                foreach (var pixel in pixels)
                    if (pixel.r + pixel.b + pixel.g > 30) visible++;
                Assert.Greater(visible, pixels.Length / 6, "Пустой кадр камеры: " + stage);
                return pixels;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
                Object.Destroy(image);
            }
        }

        static void AssertContactVisible(Color32[] before, Color32[] after)
        {
            int changed = 0, warm = 0;
            for (int y = 235; y < 305; y++)
            for (int x = 445; x < 515; x++)
            {
                int i = y * 960 + x;
                var a = before[i];
                var b = after[i];
                if (a.r > a.g + 10 && a.r > a.b + 10) warm++;
                if (math.abs(a.r - b.r) + math.abs(a.g - b.g) + math.abs(a.b - b.b) > 25) changed++;
            }
            Assert.Greater(warm, 1200, "В центре кадра нет красно-коричневого образца");
            Assert.Greater(changed, 250, "Пиксели в точке скола не изменились");
        }

        static string DescribeDamage(EntityManager em, EntityQuery owners, VoxelArena arena)
        {
            using var entities = owners.ToEntityArray(Allocator.Temp);
            string result = "";
            foreach (var e in entities)
            {
                int n = 0;
                var h = em.GetComponentData<VoxelVolumeHeader>(e);
                for (int j = 0; j < h.MacroCapacity; j++)
                {
                    uint handle = arena.GetMacroSlot(h.ArenaMacroOffset + j);
                    if (handle != VoxelArena.EmptyHandle && arena.HasDamage((int)handle)) n++;
                }
                if (n != 0)
                    result += $"at {em.GetComponentData<LocalTransform>(e).Position}, {h.VoxelDims}: {n}; ";
            }
            return result;
        }

        [UnityTest]
        public IEnumerator Workshop_StartHitPauseResetLeaveAndReenter()
        {
            Assert.AreEqual("Assets/_Project/Scenes/Workshop.unity", SceneUtility.GetScenePathByBuildIndex(0));
            SceneManager.LoadScene(0, LoadSceneMode.Single);
            yield return null;
            var session = Object.FindFirstObjectByType<WorkshopSession>();
            Assert.IsNotNull(session);
            yield return WaitFor(session, ScreenState.Menu);
            var range = session.Range;
            var player = range.Controller;
            var em = player.Simulation.EntityManager;
            using var owners = em.CreateEntityQuery(ComponentType.ReadOnly<SandboxOwner>());
            using var players = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerIntent>());
            Assert.AreEqual(14, range.Spawned);
            Assert.AreEqual(14, owners.CalculateEntityCount());
            Assert.AreEqual(1, players.CalculateEntityCount());
            Assert.IsTrue(em.HasComponent<PhysicsCollider>(range.Floor));
            Assert.IsTrue(em.HasComponent<PhysicsCollider>(range.Sample));
            Assert.IsFalse(em.IsComponentEnabled<VoxelGpuDirty>(range.Sample));
            Assert.IsFalse(player.ControlsActive);
            Capture(player.GetComponent<Camera>(), "Overview");
            session.Play();
            Assert.IsTrue(player.ControlsActive);
            yield return new WaitForSeconds(0.5f);
            var p = em.GetComponentData<LocalTransform>(player.Player).Position;
            Assert.That(p.y, Is.InRange(0.75f, 1.1f), "Капсула не стоит на полу");
            var focus = em.GetComponentData<ToolState>(player.Player).Focus;
            Assert.AreEqual(range.Sample, focus.Entity);
            Assert.AreEqual(VoxelMaterialIds.Brick, focus.Material);
            Assert.Less(focus.Distance, 2.6f, "Стартовая панель вне досягаемости");
            var beforeImage = Capture(player.GetComponent<Camera>(), "Ready");
            var audio = session.GetComponent<WorkshopAudio>();
            Assert.IsNotNull(audio);
            audio.Volume = 0.5f;
            var original = em.GetComponentData<VoxelVolumeHeader>(range.Sample);
            Assert.AreEqual(3600, original.ActiveVoxelCount);
            // Подменяем только границу устройства ввода: обработку инструмента, луч и все системы
            // изменения геометрии выполняет настоящий игровой World.
            player.enabled = false;
            var input = em.GetComponentData<PlayerIntent>(player.Player);
            input.Fire = true;
            em.SetComponentData(player.Player, input);
            yield return null;
            input.Fire = false;
            em.SetComponentData(player.Player, input);
            player.enabled = true;
            yield return new WaitForSeconds(0.4f);
            var actual = em.GetComponentData<VoxelVolumeHeader>(range.Sample);
            Assert.Less(actual.ActiveVoxelCount, original.ActiveVoxelCount);
            AssertContactVisible(beforeImage, Capture(player.GetComponent<Camera>(), "After"));
            Assert.Greater(audio.Played, 0);
            Assert.AreEqual(VoxelMaterialIds.Brick, audio.LastMaterial);
            Assert.AreEqual(0, VoxelVolumeFactory.GetArena(em).GetMaterial(actual.ArenaMacroOffset, actual.BrickDims, focus.Cell));
            Assert.IsFalse(em.IsComponentEnabled<VoxelColliderDirty>(range.Sample));
            Assert.IsFalse(em.IsComponentEnabled<VoxelGpuDirty>(range.Sample));

            session.Pause();
            Assert.IsFalse(player.ControlsActive);
            Assert.AreEqual(0, Time.timeScale);
            var paused = em.GetComponentData<LocalTransform>(player.Player);
            yield return new WaitForSecondsRealtime(0.1f);
            Assert.AreEqual(paused.Position, em.GetComponentData<LocalTransform>(player.Player).Position);
            var old = range.Sample;
            var house = range.House;
            Assert.IsFalse(range.RestoreSample(house), "Строение не должно приниматься за образец");
            Assert.IsTrue(range.RestoreSample(old));
            Assert.AreEqual(1, range.Spawned);
            Assert.AreNotEqual(old, range.Sample);
            Assert.AreEqual(house, range.House);
            Assert.AreEqual(3600, em.GetComponentData<VoxelVolumeHeader>(range.Sample).ActiveVoxelCount);
            old = range.Sample;
            session.Restart(Station.Samples);
            yield return WaitFor(session, ScreenState.Playing);
            Assert.AreNotEqual(old, range.Sample);
            Assert.IsFalse(em.HasComponent<VoxelVolumeHeader>(old));
            Assert.AreEqual(house, range.House);
            Assert.AreEqual(3600, em.GetComponentData<VoxelVolumeHeader>(range.Sample).ActiveVoxelCount);
            session.Pause();
            session.Restart(Station.House);
            Assert.AreEqual(ScreenState.Preparing, session.State);
            Assert.IsFalse(player.ControlsActive);
            yield return WaitFor(session, ScreenState.Playing);
            Assert.AreNotEqual(house, range.House);
            Assert.IsTrue(em.HasComponent<PhysicsCollider>(range.House));
            Assert.IsFalse(em.IsComponentEnabled<VoxelGpuDirty>(range.House));
            house = range.House;
            session.Pause();
            session.Restart(Station.All, true);
            yield return WaitFor(session, ScreenState.Menu);
            Assert.AreNotEqual(house, range.House);
            Assert.AreEqual(14, owners.CalculateEntityCount());
            Assert.AreEqual(1, players.CalculateEntityCount());
            yield return LeaveWorkshop();
            Assert.AreEqual(0, owners.CalculateEntityCount());
            Assert.AreEqual(0, players.CalculateEntityCount());
            Assert.AreEqual(1f, Time.timeScale);
            SceneManager.LoadScene(0, LoadSceneMode.Single);
            yield return null;
            yield return WaitFor(Object.FindFirstObjectByType<WorkshopSession>(), ScreenState.Menu);
            Assert.AreEqual(14, owners.CalculateEntityCount());
            Assert.AreEqual(1, players.CalculateEntityCount());
            LogAssert.NoUnexpectedReceived();
        }
    }
}

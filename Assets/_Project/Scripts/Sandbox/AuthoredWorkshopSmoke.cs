using System;
using System.Collections;
using System.IO;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.Rendering;
using VoxelTear.Core;
using VoxelTear.ECS.Components;
using VoxelTear.Gameplay;
using VoxelTear.VoxImport;
using ScreenState = VoxelTear.Sandbox.WorkshopSession.ScreenState;

namespace VoxelTear.Sandbox
{
    /// <summary>Explicit -authoredSmoke: packaged assets, synthetic menu input, the live hammer and room lifecycle. No profile.</summary>
    internal sealed class AuthoredWorkshopSmoke : MonoBehaviour
    {
        WorkshopSession m_Game;
        FpsPlayerController Player => m_Game.Range.Controller;
        EntityManager EM => Player.Simulation.EntityManager;
        double m_End;
        bool m_Error;

        void Awake()
        {
            Application.runInBackground = true;
            m_End = Time.realtimeSinceStartupAsDouble + 120;
            Application.logMessageReceived += Observe;
        }

        void OnDestroy() => Application.logMessageReceived -= Observe;

        void Observe(string message, string trace, LogType type)
        {
            if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) m_Error = true;
        }

        void Update()
        {
            if (!m_Error && Time.realtimeSinceStartupAsDouble < m_End) return;
            Debug.LogError("[AuthoredSmoke] FAILED in " + m_Game?.State);
            enabled = false;
            Application.Quit(1);
        }

        IEnumerator Start()
        {
            m_Game = GetComponent<WorkshopSession>();
            yield return Wait(() => m_Game.State == ScreenState.Menu, "Workshop menu");
            using var volumes = EM.CreateEntityQuery(ComponentType.ReadOnly<VoxelVolumeHeader>());
            using var owners = EM.CreateEntityQuery(ComponentType.ReadOnly<VoxBakedPrefab>());
            using var cleanup = EM.CreateEntityQuery(ComponentType.ReadOnly<VoxSpawnedVolume>());
            using var paletteQuery = EM.CreateEntityQuery(ComponentType.ReadOnly<VoxelMaterialTable>());
            var palette = paletteQuery.GetSingleton<VoxelMaterialTable>().Table;
            int baseline = volumes.CalculateEntityCount();
            Check(baseline == 14 && owners.IsEmpty && cleanup.IsEmpty, "independent Workshop baseline");

            yield return Click(411);
            Check(m_Game.State == ScreenState.AuthoredMenu, "laboratory menu button");
            yield return Click(175);
            yield return Wait(() => m_Game.State == ScreenState.AuthoredPlaying, "Glass launch");
            var glass = m_Game.Authored;
            CheckRoom(glass, "lab.glass", 9, VoxelMaterialIds.Glass);
            Check(volumes.CalculateEntityCount() == baseline + 9 && owners.CalculateEntityCount() == 9, "Glass has one volume per placement");
            Entity firstTarget = glass.Volume(glass.Level.goalId);
            int intact = ActiveCells(firstTarget);
            yield return Wait(() => Focus.Entity == firstTarget &&
                EM.GetComponentData<LocalTransform>(Player.Player).Position.y < .92f, "Glass ground and target");
            var camera = GetComponent<Camera>();
            Vector3 eye = camera.transform.position;
            Quaternion facing = camera.transform.rotation;
            Capture("Glass-ready", eye, facing);
            Player.enabled = false;
            var intent = EM.GetComponentData<PlayerIntent>(Player.Player);
            intent.Tool = DemolitionTool.Hammer;
            intent.Fire = true;
            EM.SetComponentData(Player.Player, intent);
            yield return null;
            intent.Fire = false;
            EM.SetComponentData(Player.Player, intent);
            Player.enabled = true;
            yield return Wait(() => glass.Completed && !EM.IsComponentEnabled<VoxelGpuDirty>(firstTarget) &&
                !EM.IsComponentEnabled<VoxelColliderDirty>(firstTarget), "actual hammer completed room");
            int carved = ActiveCells(firstTarget);
            Capture("Glass-after", eye, facing);
            yield return Leave();
            Check(owners.IsEmpty && cleanup.IsEmpty && volumes.CalculateEntityCount() == baseline &&
                !EM.HasComponent<VoxelVolumeHeader>(firstTarget), "Glass unload removed import owners and payload");

            yield return Click(225);
            yield return Wait(() => m_Game.State == ScreenState.AuthoredPlaying, "Brick launch");
            var brick = m_Game.Authored;
            CheckRoom(brick, "lab.brick", 10, VoxelMaterialIds.Brick);
            Check(volumes.CalculateEntityCount() == baseline + 10 && owners.CalculateEntityCount() == 10,
                "Brick has one volume per placement");
            yield return Wait(() => Focus.Entity == brick.Volume(brick.Level.goalId), "Brick first target");
            Capture("Brick-ready", camera.transform.position, camera.transform.rotation);
            yield return Leave();
            Check(owners.IsEmpty && cleanup.IsEmpty && volumes.CalculateEntityCount() == baseline, "Brick unload is clean");

            yield return Click(175);
            yield return Wait(() => m_Game.State == ScreenState.AuthoredPlaying, "Glass reload");
            var again = m_Game.Authored;
            CheckRoom(again, "lab.glass", 9, VoxelMaterialIds.Glass);
            var next = again.Volume(again.Level.goalId);
            Check(next != firstTarget && ActiveCells(next) == intact && again.Removed == 0 &&
                volumes.CalculateEntityCount() == baseline + 9 && owners.CalculateEntityCount() == 9 &&
                palette == paletteQuery.GetSingleton<VoxelMaterialTable>().Table, "Glass restored from identical source, no stale palette");
            Capture("Glass-restored", eye, facing);
            yield return Leave();
            Check(owners.IsEmpty && cleanup.IsEmpty && volumes.CalculateEntityCount() == baseline, "final unload is clean");
            Debug.Log($"[AuthoredSmoke] PASS; {SystemInfo.graphicsDeviceName}; A/B/A=9/10/9 real VOX volumes; " +
                $"Glass {intact}->{carved}->{intact}; {baseline} free range volumes retained, palette unchanged.");
            if (!m_Error) Application.Quit(0);
        }

        VoxelRayHit Focus => EM.GetComponentData<ToolState>(Player.Player).Focus;

        int ActiveCells(Entity e) => EM.GetComponentData<VoxelVolumeHeader>(e).ActiveVoxelCount;

        void CheckRoom(AuthoredWorkshopRun room, string id, int count, byte material)
        {
            Check(room.Level.id == id && room.Level.objects.Length == count && room.Ready && !room.Completed, id + " data/ready");
            foreach (var o in room.Level.objects)
            {
                Entity e = room.Volume(o.id), owner = room.Owner(o.id);
                Check(EM.GetBuffer<VoxSpawnedVolume>(owner, true).Length == 1 &&
                    EM.GetComponentData<VoxelSourceOwner>(e).Owner == owner &&
                    EM.GetComponentData<WorkshopVolumeIdentity>(e).Id.ToString() == id + "." + o.id, id + "/" + o.id + " importer");
            }
            Check(EM.GetComponentData<PhysicsCollider>(room.Volume(room.Level.floorId)).IsValid, id + " physical floor");
            var eGoal = room.Volume(room.Level.goalId);
            var h = EM.GetComponentData<VoxelVolumeHeader>(eGoal);
            var arena = VoxelTear.ECS.VoxelVolumeFactory.GetArena(EM);
            // Both original source models contain the bottom center cell.
            Check(arena.GetMaterial(h.ArenaMacroOffset, h.BrickDims, new int3(h.VoxelDims.x / 2, 0, h.VoxelDims.z / 2)) == material,
                id + " canonical material");
        }

        IEnumerator Leave()
        {
            var key = InputSystem.AddDevice<Keyboard>();
            InputSystem.QueueStateEvent(key,new KeyboardState(Key.Escape));
            yield return null;
            InputSystem.QueueStateEvent(key,new KeyboardState());
            yield return null;
            InputSystem.RemoveDevice(key);
            Check(m_Game.State == ScreenState.AuthoredPaused, "Escape opens room pause");
            yield return Click(330);
            yield return Wait(() => m_Game.State == ScreenState.AuthoredMenu, "return to room selector");
            yield return null;
        }

        static IEnumerator Click(float guiY)
        {
            float scale = Mathf.Clamp(Mathf.Min(Screen.width / 960f, Screen.height / 600f), .25f, 1.8f);
            var p = new Vector2(Screen.width * .07f + 190f * scale, Screen.height * .5f - (guiY - 255f) * scale);
            var mouse = InputSystem.AddDevice<Mouse>();
            InputSystem.QueueStateEvent(mouse, new MouseState { position = p }.WithButton(MouseButton.Left));
            yield return null;
            InputSystem.QueueStateEvent(mouse, new MouseState { position = p });
            yield return null;
            InputSystem.RemoveDevice(mouse);
        }

        void Capture(string stage, Vector3 eye, Quaternion facing)
        {
            var camera = GetComponent<Camera>();
            const int w = 960, h = 540;
            var old = RenderTexture.active;
            var pose = (camera.transform.position, camera.transform.rotation);
            var rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32);
            var image = new Texture2D(w, h, TextureFormat.RGBA32, false);
            try
            {
                camera.transform.SetPositionAndRotation(eye, facing);
                RenderPipeline.SubmitRenderRequest(camera, new RenderPipeline.StandardRequest { destination = rt });
                RenderTexture.active = rt;
                image.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                image.Apply(false);
                int lit = 0;
                foreach (var pixel in image.GetPixels32()) if (pixel.r + pixel.g + pixel.b > 50) lit++;
                Check(lit > w * h / 8, "camera renders " + stage);
                var args = Environment.GetCommandLineArgs();
                int log = Array.IndexOf(args, "-logFile");
                if (log >= 0 && log + 1 < args.Length)
                    File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[log + 1])),
                        "Authored-Camera-" + stage + ".png"), image.EncodeToPNG());
            }
            finally
            {
                camera.transform.SetPositionAndRotation(pose.Item1, pose.Item2);
                RenderTexture.active = old;
                RenderTexture.ReleaseTemporary(rt);
                Destroy(image);
            }
        }

        static IEnumerator Wait(Func<bool> condition, string step)
        {
            double until = Time.realtimeSinceStartupAsDouble + 15;
            while (!condition() && Time.realtimeSinceStartupAsDouble < until) yield return null;
            Check(condition(), step);
        }

        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("[AuthoredSmoke] " + step);
        }
    }
}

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
using VoxelTear.Destruction;
using VoxelTear.ECS.Components;
using VoxelTear.Gameplay;
using ScreenState = VoxelTear.Sandbox.WorkshopSession.ScreenState;

namespace VoxelTear.Sandbox
{
    /// <summary>
    /// Автономный контроль сборки по явному -signSmoke. Проверяет вход через кнопку New Input System,
    /// перенос динамических тел, итог и освобождение площадки. Не записывает профиль.
    /// </summary>
    internal sealed class SignWorkshopSmoke : MonoBehaviour
    {
        WorkshopSession m_Session;
        FpsPlayerController m_Player;
        double m_Deadline;
        bool m_Error;
        EntityManager EM => m_Player.Simulation.EntityManager;
        SignWorkshop Work => m_Session.Sign;

        void Awake()
        {
            Application.runInBackground = true;
            m_Deadline = Time.realtimeSinceStartupAsDouble + 160;
            Application.logMessageReceived += Log;
        }

        void OnDestroy() => Application.logMessageReceived -= Log;
        void Log(string message, string trace, LogType type)
        {
            if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) m_Error = true;
        }

        void Update()
        {
            if (!m_Error && Time.realtimeSinceStartupAsDouble < m_Deadline) return;
            Debug.LogError("[SignSmoke] Failed in " + m_Session?.State);
            Application.Quit(1);
            enabled = false;
        }

        IEnumerator Start()
        {
            m_Session = GetComponent<WorkshopSession>();
            yield return Wait(() => m_Session.State == ScreenState.Menu, "initial menu");
            m_Player = m_Session.Range.Controller;
            using var tracked = EM.CreateEntityQuery(ComponentType.ReadOnly<VoxelVolumeHeader>());
            int baseline = tracked.CalculateEntityCount();

            float scale = Mathf.Clamp(Mathf.Min(Screen.width / 960f, Screen.height / 600f), 0.25f, 1.8f);
            var menuPoint = new Vector2(Screen.width * 0.07f + 190f * scale, Screen.height * 0.5f - 49f * scale);
            var mouse = InputSystem.AddDevice<Mouse>();
            InputSystem.QueueStateEvent(mouse, new MouseState { position = menuPoint }.WithButton(MouseButton.Left));
            yield return null;
            InputSystem.QueueStateEvent(mouse, new MouseState { position = menuPoint });
            yield return null;
            InputSystem.RemoveDevice(mouse);
            yield return Wait(() => m_Session.State == ScreenState.SignPlaying, "order menu entry");
            View("Rack", m_Player.transform.position, m_Player.transform.rotation);

            yield return Unlock();
            Erase(Work.WideGate);
            yield return Wait(() => Work.GateOpen, "opened wide gate");
            var tray = Work.Tray;
            var rack = Work.StoragePoint;
            var dock = Work.TrayDockPoint;
            var original = Work.AttemptId;
            m_Player.Recenter(dock + new float3(0, -0.28f, -2.35f));
            yield return Carry(tray, rack + math.up() * .25f, rack + new float3(-6.05f, .22f, 0),
                new float3(rack.x - 6.05f, dock.y + .21f, dock.z),
                dock + math.up() * .21f);
            Check(Work.TryPlace(tray), "seat tray after actual wide transport");
            m_Player.enabled = true;
            yield return Wait(() => Work.Ready, "tray dock rebuild");
            View("Press", dock + new float3(1.9f, .65f, -2.3f),
                Quaternion.LookRotation((Vector3)(dock - (dock + new float3(1.9f, .65f, -2.3f)))));
            Check(m_Session.OpenSignPreview() && m_Session.PreviewSign.WithoutLoss, "wide perfect preview");
            Check(m_Session.CancelSignPreview() && m_Session.CurrentSign == null && !m_Session.ConfirmSign(), "cancel");
            Check(m_Session.OpenSignPreview() && m_Session.ConfirmSign() && !m_Session.ConfirmSign(), "confirm exactly once");
            Check(m_Session.BestSign.AttemptId == original, "best");
            Debug.Log($"[SignSmoke] Wide route: {m_Session.CurrentSign.Original}/{m_Session.CurrentSign.Total}, tray mass {m_TrayMass:F1} kg");

            Check(m_Session.RetrySign(), "retry");
            yield return Wait(() => m_Session.State == ScreenState.SignPlaying, "new narrow attempt");
            yield return Unlock();
            Check(Work.TryReleaseTray(), "unclip");
            yield return Wait(() => Work.Ready, "sections ready");
            rack = Work.StoragePoint;
            dock = Work.TrayDockPoint;
            m_Player.Recenter(dock + new float3(0, -.28f, -2.35f));
            for (int slot = 0; slot < SignPattern.Count; slot++)
            {
                Entity e = Work.SectionEntity(slot);
                float3 p = Work.DockPoint(slot);
                yield return Carry(e, new float3(rack.x, 1.50f, rack.z),
                    new float3(rack.x, 1.50f, p.z + .82f), p + math.up() * .25f);
                Check(Work.TryPlace(e), "seat after actual narrow transport " + slot);
                m_Player.enabled = true;
                yield return Wait(() => Work.Ready, "individual dock rebuild");
            }
            Check(!Work.GateOpen, "wide gate stayed closed");
            Check(m_Session.OpenSignPreview() && m_Session.PreviewSign.Excellent && m_Session.ConfirmSign(), "narrow print");
            Check(m_Session.BestSign.AttemptId == original, "tie preserves previous best");
            Debug.Log($"[SignSmoke] Narrow route: {m_Session.CurrentSign.Original}/{m_Session.CurrentSign.Total}");
            Check(m_Session.LeaveSign(), "leave after result");
            yield return Wait(() => m_Session.State == ScreenState.Menu, "returned after narrow");
            Check(tracked.CalculateEntityCount() == baseline, "scene owns no stray volumes");

            for (int cycle = 0; cycle < 10; cycle++)
            {
                Check(m_Session.BeginSign() && !m_Session.BeginSign(), "re-enter exactly once");
                yield return Wait(() => m_Session.State == ScreenState.SignPlaying, "re-enter ready");
                Check(Work.Snapshot().Original == 0 && !Work.Snapshot().Complete && m_Session.CurrentSign == null, "fresh press");
                Check(m_Session.LeaveSign(), "exit mid-order");
                yield return Wait(() => m_Session.State == ScreenState.Menu, "returned");
                Check(tracked.CalculateEntityCount() == baseline && m_Session.BestSign.AttemptId == original, "isolated attempts");
            }
            Debug.Log("[SignSmoke] PASS: " + SystemInfo.graphicsDeviceName + " | physical wide + narrow, cancel/confirm, 10 mid-order exits.");
            Application.Quit(0);
        }

        float m_TrayMass;

        IEnumerator Unlock()
        {
            Erase(Work.Cover);
            yield return Wait(() => Work.Unlocked && EM.HasComponent<PhysicsMass>(Work.Tray), "unlocked tray collision");
            var mass = EM.GetComponentData<PhysicsMass>(Work.Tray).InverseMass;
            Check(mass >= 1f / PhysGrabberSystem.MassLimit, "tray can be carried");
            m_TrayMass = 1f / mass;
        }

        IEnumerator Carry(Entity body, params float3[] path)
        {
            m_Player.enabled = false;
            Check(EM.HasComponent<PhysicsVelocity>(body), "carry a dynamic form");
            var p = EM.GetComponentData<LocalTransform>(body).Position;
            EM.SetComponentData(m_Player.Player, new HeldObject { Target = body });
            foreach (var target in path)
            {
                double until = Time.realtimeSinceStartupAsDouble + 10;
                while (math.distance(p, target) > .22f && Time.realtimeSinceStartupAsDouble < until)
                {
                    float3 drag = p + math.clamp(math.distance(p, target), 0f, .36f) * math.normalizesafe(target - p);
                    EM.SetComponentData(m_Player.Player, new PlayerIntent
                    {
                        Eye = drag - 2.4f * math.forward(), Forward = math.forward(), Up = math.up(), Right = math.right(),
                        Grab = true, Tool = DemolitionTool.Scanner
                    });
                    yield return null;
                    Check(EM.GetComponentData<HeldObject>(m_Player.Player).Target == body, "held body survived transit");
                    p = EM.GetComponentData<LocalTransform>(body).Position;
                }
                Check(math.distance(p, target) <= .22f, $"collider route reached {target}, actual {p}");
            }
        }

        void Erase(Entity e)
        {
            var t = EM.GetComponentData<LocalTransform>(e);
            var h = EM.GetComponentData<VoxelVolumeHeader>(e);
            float3 half = (float3)h.VoxelDims * h.VoxelSize * .5f;
            using var commands = EM.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            commands.GetSingletonBuffer<VoxelDamageCommand>().Add(
                VoxelDamageCommand.Obb(e, t.Position, half + .005f, t.Rotation, 50000, 0));
        }

        static IEnumerator Wait(Func<bool> done, string step)
        {
            double until = Time.realtimeSinceStartupAsDouble + 12;
            while (!done() && Time.realtimeSinceStartupAsDouble < until) yield return null;
            Check(done(), step);
        }

        void View(string stage, Vector3 eye, Quaternion orientation)
        {
            const int width = 960, height = 540;
            var camera = GetComponent<Camera>();
            var t = camera.transform;
            var old = RenderTexture.active;
            var oldPos = t.position;
            var oldRot = t.rotation;
            var rt = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32);
            var image = new Texture2D(width, height, TextureFormat.RGBA32, false);
            try
            {
                t.SetPositionAndRotation(eye, orientation);
                RenderPipeline.SubmitRenderRequest(camera, new RenderPipeline.StandardRequest { destination = rt });
                RenderTexture.active = rt;
                image.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                image.Apply(false);
                int visible = 0;
                foreach (var pixel in image.GetPixels32()) if (pixel.r + pixel.g + pixel.b > 50) visible++;
                Check(visible > width * height / 8, "rendered geometry pixels at " + stage);
                var args = Environment.GetCommandLineArgs();
                int setting = Array.IndexOf(args, "-logFile");
                if (setting >= 0 && setting + 1 < args.Length)
                {
                    string folder = Path.GetDirectoryName(Path.GetFullPath(args[setting + 1]));
                    File.WriteAllBytes(Path.Combine(folder, "Sign-Camera-" + stage + ".png"), image.EncodeToPNG());
                }
            }
            finally
            {
                t.SetPositionAndRotation(oldPos, oldRot);
                RenderTexture.active = old;
                RenderTexture.ReleaseTemporary(rt);
                Destroy(image);
            }
        }

        static void Check(bool predicate, string step)
        {
            if (!predicate) throw new InvalidOperationException("[SignSmoke] " + step);
        }
    }
}

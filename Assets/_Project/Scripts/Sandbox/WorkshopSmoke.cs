using System;
using System.Collections;
using System.IO;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.ECS.Components;
using VoxelTear.Gameplay;
using VoxelTear.Rendering;
using ScreenState = VoxelTear.Sandbox.WorkshopSession.ScreenState;

namespace VoxelTear.Sandbox
{
    /// <summary>
    /// Автономная проверка с оптическими контрольными кадрами. Только по явному -workshopSmoke.
    /// Не меняет профиль. Интервал между кадрами не является измерением времени на GPU.
    /// </summary>
    internal sealed class WorkshopSmoke : MonoBehaviour
    {
        WorkshopSession m_Session;
        double m_Deadline;
        bool m_Failed;

        void Awake()
        {
            Application.runInBackground = true;
            m_Deadline = Time.realtimeSinceStartupAsDouble + 120;
            Application.logMessageReceived += CheckLog;
        }

        void OnDestroy() => Application.logMessageReceived -= CheckLog;

        void CheckLog(string message, string trace, LogType type)
        {
            if (type == LogType.Error || type == LogType.Assert || type == LogType.Exception) m_Failed = true;
        }

        void Update()
        {
            if (!m_Failed && Time.realtimeSinceStartupAsDouble < m_Deadline) return;
            Debug.LogError("[WorkshopSmoke] Failed or timed out in " + m_Session?.State);
            Application.Quit(1);
        }

        IEnumerator Start()
        {
            m_Session = GetComponent<WorkshopSession>();
            while (m_Session.State == ScreenState.Preparing) yield return null;
            var range = m_Session.Range;
            var player = range.Controller;
            var em = player.Simulation.EntityManager;
            Check(m_Session.State == ScreenState.Menu && range.Ready && range.Spawned == 14, "startup");
            yield return null;
            Capture("Menu");
            yield return null;
            yield return null;
            // Испытываем саму кнопку входа, а не прямой вызов Play().
            var mouse = InputSystem.AddDevice<Mouse>();
            float scale = Mathf.Clamp(Mathf.Min(Screen.width / 960f, Screen.height / 600f), 0.25f, 1.8f);
            var point = new Vector2(Screen.width * 0.07f + 185 * scale, Screen.height * 0.5f);
            InputSystem.QueueStateEvent(mouse, new MouseState { position = point }.WithButton(MouseButton.Left));
            yield return null;
            InputSystem.QueueStateEvent(mouse, new MouseState { position = point });
            yield return null;
            InputSystem.RemoveDevice(mouse);
            Check(m_Session.State == ScreenState.Playing, "menu click");
            yield return new WaitForSeconds(0.8f);
            var focus = em.GetComponentData<ToolState>(player.Player).Focus;
            Check(focus.Entity == range.Sample && focus.Material == VoxelMaterialIds.Brick && focus.Distance < 2.6f, "focus");
            var header = em.GetComponentData<VoxelVolumeHeader>(range.Sample);
            var pos = em.GetComponentData<LocalTransform>(player.Player).Position;
            Check(math.all(math.isfinite(pos)) && pos.y > 0.75f && pos.y < 1.1f, "floor");
            Capture("Ready");
            var frames = new float[120];
            for (int i = 0; i < frames.Length; i++)
            {
                yield return null;
                frames[i] = Time.unscaledDeltaTime * 1000f;
            }
            Array.Sort(frames);
            Debug.Log($"[WorkshopSmoke] {SystemInfo.graphicsDeviceName}, {Screen.width}x{Screen.height}, 120 idle frames: median={frames[59]:F2} ms p95={frames[113]:F2} ms p99={frames[118]:F2} ms");
            player.enabled = false;
            var input = em.GetComponentData<PlayerIntent>(player.Player);
            input.Fire = true;
            em.SetComponentData(player.Player, input);
            yield return null;
            input.Fire = false;
            em.SetComponentData(player.Player, input);
            player.enabled = true;
            yield return new WaitForSeconds(0.46f);
            var after = em.GetComponentData<VoxelVolumeHeader>(range.Sample);
            Check(after.ActiveVoxelCount < header.ActiveVoxelCount, "no geometry change");
            Check(!em.IsComponentEnabled<VoxelGpuDirty>(range.Sample) && !em.IsComponentEnabled<VoxelColliderDirty>(range.Sample), "rebuild");
            var gpu = player.Simulation.GetExistingSystemManaged<VoxelGpuUploadSystem>();
            Check(gpu.Pools.PaletteUploaded && gpu.Pools.TotalUploadedBricks > 0, "upload");
            Capture("After");
            yield return null;
            m_Session.Pause();
            Check(Time.timeScale == 0 && !player.ControlsActive, "pause");
            yield return null;
            m_Session.Restart(ProceduralSandboxGenerator.Station.All);
            while (m_Session.State == ScreenState.Preparing) yield return null;
            Check(m_Session.State == ScreenState.Playing && em.GetComponentData<VoxelVolumeHeader>(range.Sample).ActiveVoxelCount == header.ActiveVoxelCount, "reset");
            yield return new WaitForSeconds(0.3f);
            if (!m_Failed)
            {
                Debug.Log($"[WorkshopSmoke] PASS. {range.Spawned} volumes; sample {header.ActiveVoxelCount} -> {after.ActiveVoxelCount} -> {header.ActiveVoxelCount}; {gpu.Pools.TotalUploadedBricks} brick uploads");
                Application.Quit(0);
            }
        }

        static void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException("[WorkshopSmoke] " + reason);
        }

        static void Capture(string stage)
        {
            if (Application.isBatchMode) return; // В этом режиме Unity не выводит изображение.
            var path = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Workshop-" + stage + ".png");
            ScreenCapture.CaptureScreenshot(path);
        }
    }
}

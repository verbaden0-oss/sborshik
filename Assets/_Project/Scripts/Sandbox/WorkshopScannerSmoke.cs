using System;
using System.Collections;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.Rendering;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Gameplay;
using VoxelTear.Rendering;
using ScreenState = VoxelTear.Sandbox.WorkshopSession.ScreenState;

namespace VoxelTear.Sandbox
{
    // Opt-in standalone diagnostic. No saved profiles; all probe bodies are transient.
    internal sealed class WorkshopScannerSmoke : MonoBehaviour
    {
        const string Keyword = "_STRESS_DEBUG_ON";
        const byte TestMaterial = 140; // unused stock slot, a copy of Concrete
        static readonly float3 Origin = new float3(3f, .30f, -13f);
        static readonly int3 Middle = new int3(0, 12, 0), Zero = new int3(8, 0, 0), Floating = new int3(16, 16, 0);
        WorkshopSession m_Session;
        StressScannerHud m_Hud;
        SystemHandle m_Solver;
        string m_Stage;
        bool m_Error;
        double m_End;
        FpsPlayerController Player => m_Session.Range.Controller;
        World Simulation => Player.Simulation;
        EntityManager EM => Simulation.EntityManager;
        VoxelGpuPoolManager Pools => Simulation.GetExistingSystemManaged<VoxelGpuUploadSystem>().Pools;
        VoxelRayHit Focus => EM.GetComponentData<ToolState>(Player.Player).Focus;

        void Awake()
        {
            Application.runInBackground = true;
            m_End = Time.realtimeSinceStartupAsDouble + 110;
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
            Debug.LogError("[ScannerSmoke] FAILED: " + m_Stage);
            enabled = false;
            Application.Quit(1);
        }

        IEnumerator Start()
        {
            m_Session = GetComponent<WorkshopSession>();
            m_Hud = GetComponent<StressScannerHud>();
            yield return Wait(() => m_Session.State == ScreenState.Menu, "menu");
            yield return PlayFromMenu();
            yield return Wait(() => m_Session.State == ScreenState.Playing, "free workshop");
            Check(m_Hud && SystemInfo.supportsAsyncGPUReadback, "HUD and GPU readback available");

            var em = EM;
            var world = Simulation;
            m_Solver = world.GetExistingSystem<MacroStressSystem>();
            RunSolver(false); // A deterministic one-stage backlog, without touching an old result.
            var body = MakeFixture(VoxelVolumeFlags.IsAnchored);
            Player.Recenter(new float3(Origin.x + .05f, .88f, Origin.z - 2.55f));
            Player.SelectTool(DemolitionTool.Scanner);
            yield return Wait(() => Focus.Entity == body && (Focus.Cell.y >> 3) == 1 &&
                Shader.IsKeywordEnabled(Keyword) && Pools != null &&
                !em.IsComponentEnabled<VoxelGpuDirty>(body) && !em.IsComponentEnabled<VoxelColliderDirty>(body),
                "real tool ray hit the middle structural brick");
            var handle = Handle(body, Middle);
            var zeroHandle = Handle(body, Zero);
            var floatingHandle = Handle(body, Floating);
            var stock = Header(body);
            var collider = em.GetComponentData<PhysicsCollider>(body).Value;
            Check(collider.IsCreated && stock.ActiveVoxelCount == 26, "physical fixture, exact shape");
            CheckFocus(VoxelStressStatus.Awaiting, out _);
            yield return Heat(handle, VoxelStressReadout.NoHeat, "cold pending");

            RunSolver(true);
            yield return Wait(() => m_Hud.ReadFocus(Focus, out _) == VoxelStressStatus.Current, "current CPU result");
            CheckFocus(VoxelStressStatus.Current, out float upright);
            const float load = 16 * .001f * 2400 * 9.81f;
            Check(math.abs(upright - load / 22000) < .0001f, "upright matches the independent two-brick compression load");
            yield return Heat(handle, upright, "upright CPU equals GPU");
            using var tableQuery = em.CreateEntityQuery(ComponentType.ReadWrite<VoxelMaterialTable>());
            var oldTable = tableQuery.GetSingleton<VoxelMaterialTable>();
            Check(CellStatus(body, Zero, oldTable.Table, out float zero) == VoxelStressStatus.Current && zero == 0f,
                "true supported zero");
            Check(CellStatus(body, Floating, oldTable.Table, out _) == VoxelStressStatus.Unsupported, "air gap is unsupported");
            yield return Heat(zeroHandle, 0f, "GPU distinguishes true zero");
            yield return Heat(floatingHandle, VoxelStressReadout.NoHeat, "unsupported is not GPU zero");

            // Same camera, real scanner shader, identical world between mode captures.
            Color32 heatPixel = CenterPixel();
            Player.SelectTool(DemolitionTool.Hammer);
            yield return Wait(() => !Shader.IsKeywordEnabled(Keyword), "leave scanner");
            Color32 plainPixel = CenterPixel();
            int heatGreen = heatPixel.g - math.max((int)heatPixel.r, (int)heatPixel.b);
            int plainGreen = plainPixel.g - math.max((int)plainPixel.r, (int)plainPixel.b);
            Check(heatGreen > plainGreen + 25, "scanner mode alone changes the target pixel to the heat colour");
            Debug.Log(FormattableString.Invariant($"[ScannerSmoke] ready: GPU/HUD pending, {upright:F6}, true zero and no support checked; mode pixel green excess {plainGreen}->{heatGreen}."));
            Player.SelectTool(DemolitionTool.Scanner);
            yield return Wait(() => Shader.IsKeywordEnabled(Keyword), "re-enter scanner");

            RunSolver(false);
            long geometry = Pools.TotalUploadedBricks, heatBase = Pools.TotalUploadedStressEntries;
            var pose = em.GetComponentData<LocalTransform>(body);
            pose.Rotation = quaternion.RotateX(math.PI / 6);
            em.SetComponentData(body, pose); // No dirty bit or geometry/collider replacement.
            Check(!em.IsComponentEnabled<VoxelStressDirty>(body), "pose changed before the watcher");
            CheckFocus(VoxelStressStatus.Awaiting, out _);
            yield return Heat(handle, VoxelStressReadout.NoHeat, "published upright colour cleared while tilt waits");
            RunSolver(true);
            yield return Wait(() => CellStatus(body, Middle, oldTable.Table, out _) == VoxelStressStatus.Current,
                "tilted solver has a matching stamp");
            yield return Wait(() => Focus.Entity == body && (Focus.Cell.y >> 3) == 1 &&
                m_Hud.ReadFocus(Focus, out _) == VoxelStressStatus.Current, "real aim reads tilted load");
            CheckFocus(VoxelStressStatus.Current, out float tilted);
            float shear = load * .5f / (2400f + .6f * load * math.cos(math.PI / 6));
            Check(math.abs(tilted - shear) < .0002f && tilted > upright * 3, "tilt adds measured shear");
            yield return Heat(handle, tilted, "tilt CPU equals GPU");
            Check(Header(body).ShapeRevision == stock.ShapeRevision && Header(body).AnchorRevision == stock.AnchorRevision &&
                em.GetComponentData<PhysicsCollider>(body).Value == collider && Handle(body, Middle) == handle &&
                !em.IsComponentEnabled<VoxelGpuDirty>(body) && !em.IsComponentEnabled<VoxelColliderDirty>(body) &&
                Pools.TotalUploadedBricks == geometry && Pools.TotalUploadedStressEntries > heatBase,
                "tilt uses only the heat channel, with unchanged geometry and collider");

            var defs = new VoxelMaterialDef[VoxelMaterialPalette.Count];
            for (int i = 0; i < defs.Length; i++) defs[i] = oldTable.Table.Value.Materials[i];
            defs[TestMaterial].Density *= 2;
            using var nextTable = VoxelMaterialPalette.CreateBlob(defs, Allocator.Persistent);
            float recolculated;
            RunSolver(false);
            tableQuery.SetSingleton(new VoxelMaterialTable { Table = nextTable });
            try
            {
                CheckFocus(VoxelStressStatus.Awaiting, out _);
                yield return Heat(handle, VoxelStressReadout.NoHeat, "old palette value cleared");
                RunSolver(true);
                yield return Wait(() => m_Hud.ReadFocus(Focus, out _) == VoxelStressStatus.Current, "new palette calculated");
                CheckFocus(VoxelStressStatus.Current, out recolculated);
                Check(recolculated > tilted * 1.8f && Pools.TotalUploadedBricks == geometry, "new density updates only heat");
                yield return Heat(handle, recolculated, "new palette CPU equals GPU");
            }
            finally
            {
                tableQuery.SetSingleton(oldTable);
                RunSolver(true);
            }
            yield return Wait(() => m_Hud.ReadFocus(Focus, out float restored) == VoxelStressStatus.Current &&
                math.abs(restored - tilted) < .000001f, "restored palette recomputed");

            // Destroy while a real nonzero heat value is visible, and wait for release (not just replacement).
            var former = Focus;
            em.DestroyEntity(body);
            yield return Wait(() => !em.Exists(body), "cleanup returned old handles");
            Check(m_Hud.ReadFocus(former, out _) == VoxelStressStatus.None, "destroyed focus has no stale value");
            yield return Heat(handle, VoxelStressReadout.NoHeat, "freed GPU handle explicitly cleared");
            var replacement = MakeFixture(VoxelVolumeFlags.NoCollider);
            yield return Wait(() => Focus.Entity == replacement && !em.IsComponentEnabled<VoxelGpuDirty>(replacement), "new owner visible");
            var reused = new[] { Handle(replacement, new int3(0,0,0)), Handle(replacement, Middle),
                Handle(replacement,new int3(0,16,0)), Handle(replacement,Zero), Handle(replacement,Floating) };
            Check(Array.IndexOf(reused, handle) >= 0, "same numeric handle has another owner");
            CheckFocus(VoxelStressStatus.Unsupported, out _);
            yield return Heat(handle, VoxelStressReadout.NoHeat, "reused handle has no inherited heat");

            // Even if the last tool remains selected, a menu/pause state should not tint the game.
            Player.SetControls(false);
            yield return Wait(() => !Shader.IsKeywordEnabled(Keyword), "no overlay with controls inactive");
            Debug.Log(FormattableString.Invariant($"[ScannerSmoke] PASS; {SystemInfo.graphicsDeviceName}; HUD Awaiting/Unsupported/Current zero and positive; CPU/GPU upright={upright:F6}, tilt={tilted:F6}, palette={recolculated:F6}; heat-only tilt; GPU NoHeat on free/reuse={handle}; mode pixels plain={plainPixel.r},{plainPixel.g},{plainPixel.b} scanner={heatPixel.r},{heatPixel.g},{heatPixel.b}."));
            if (!m_Error) Application.Quit(0);
        }

        void RunSolver(bool run) => Simulation.Unmanaged.ResolveSystemStateRef(m_Solver).Enabled = run;

        Entity MakeFixture(VoxelVolumeFlags flags)
        {
            var em = EM;
            var e = VoxelVolumeFactory.CreateVolume(em, new int3(17,24,1), .1f, flags, Origin, quaternion.identity, float3.zero);
            var w = VoxelVolumeFactory.BeginWrite(em,e);
            w.FillBox(int3.zero, new int3(1,24,1), TestMaterial);
            w.Set(Zero, TestMaterial);
            w.Set(Floating, TestMaterial);
            w.End();
            VoxelRenderResources.AddRenderComponents(em, e);
            return e;
        }

        VoxelVolumeHeader Header(Entity e) => EM.GetComponentData<VoxelVolumeHeader>(e);
        uint Handle(Entity e, int3 cell)
        {
            var h = Header(e);
            return VoxelVolumeFactory.GetArena(EM).GetBrickHandle(h.ArenaMacroOffset,h.BrickDims,cell >> 3);
        }

        VoxelStressStatus CellStatus(Entity e, int3 cell, BlobAssetReference<VoxelMaterialTableBlob> table, out float ratio) =>
            VoxelStressReadout.Read(EM,VoxelVolumeFactory.GetArena(EM),table,e,cell,out ratio);

        void CheckFocus(VoxelStressStatus expected, out float ratio)
        {
            var status = m_Hud.ReadFocus(Focus,out ratio);
            string label = StressScannerHud.FormatLoad(status,ratio);
            Check(status == expected && label.Contains("%") == (status == VoxelStressStatus.Current) &&
                (status != VoxelStressStatus.Awaiting || label.StartsWith("Расчёт",StringComparison.Ordinal)),
                "focused HUD: expected " + expected + ", received " + status + " — " + label);
        }

        IEnumerator Heat(uint handle, float expected, string step)
        {
            // Let Presentation publish or clear the value before asking the graphics device.
            yield return null;
            var request = Pools.ReadStressForDiagnostics(handle);
            yield return Wait(() => request.done, "GPU readback: " + step);
            Check(!request.hasError, "readback failed: " + step);
            float actual = request.GetData<float>()[0];
            Check(math.abs(actual - expected) < .000001f,
                FormattableString.Invariant($"GPU readback {step}: {actual:F7}, expected {expected:F7}"));
        }

        Color32 CenterPixel()
        {
            var cam = GetComponent<Camera>();
            var previous = RenderTexture.active;
            var pose = (cam.transform.position, cam.transform.rotation);
            const int width = 480, height = 270;
            var rt = RenderTexture.GetTemporary(width,height,24,RenderTextureFormat.ARGB32);
            var image = new Texture2D(1,1,TextureFormat.RGBA32,false);
            try
            {
                cam.transform.SetPositionAndRotation(new Vector3(Origin.x + .05f, Origin.y + 1.25f, Origin.z - 2.55f),
                    Quaternion.identity);
                RenderPipeline.SubmitRenderRequest(cam, new RenderPipeline.StandardRequest { destination = rt });
                RenderTexture.active = rt;
                image.ReadPixels(new Rect(width/2,height/2,1,1),0,0,false);
                image.Apply(false);
                return image.GetPixels32()[0];
            }
            finally
            {
                cam.transform.SetPositionAndRotation(pose.Item1, pose.Item2);
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
                Destroy(image);
            }
        }

        static IEnumerator PlayFromMenu()
        {
            float scale = Mathf.Clamp(Mathf.Min(Screen.width/960f,Screen.height/600f),.25f,1.8f);
            var p = new Vector2(Screen.width*.07f+190f*scale,Screen.height*.5f);
            var mouse = InputSystem.AddDevice<Mouse>();
            InputSystem.QueueStateEvent(mouse,new MouseState { position = p }.WithButton(MouseButton.Left));
            yield return null;
            InputSystem.QueueStateEvent(mouse,new MouseState { position = p });
            yield return null;
            InputSystem.RemoveDevice(mouse);
        }

        IEnumerator Wait(Func<bool> condition,string step)
        {
            m_Stage = step;
            double until = Time.realtimeSinceStartupAsDouble + 14;
            while (!condition() && Time.realtimeSinceStartupAsDouble < until) yield return null;
            if (condition()) yield break;
            var lastFocus = m_Session?.Range?.Controller?.Simulation?.IsCreated == true &&
                EM.HasComponent<ToolState>(Player.Player) ? Focus : default;
            Check(false, step + $"; last focus {lastFocus.Entity} at {lastFocus.Cell}");
        }

        static void Check(bool ok,string step)
        {
            if (!ok) throw new InvalidOperationException("[ScannerSmoke] " + step);
        }
    }
}

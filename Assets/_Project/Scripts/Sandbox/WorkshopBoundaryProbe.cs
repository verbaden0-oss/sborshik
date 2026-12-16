#if WORKSHOP_BOUNDARY_QA
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Profiling;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Physics;
using VoxelTear.Rendering;
using VoxelTear.VoxImport;
using Debug = UnityEngine.Debug;
using ScreenState = VoxelTear.Sandbox.WorkshopSession.ScreenState;

namespace VoxelTear.Sandbox
{
    /// <summary>
    /// G4 Q08 / P-F bounded resource probe. Unattended batch + GPU upload, never a rendered-frame benchmark.
    /// A dedicated define enables it; the standard Player cannot execute these stress fixtures.
    /// </summary>
    internal sealed class WorkshopBoundaryProbe : MonoBehaviour
    {
        const int Cycles = 30;
        const string Header = "kind\tcycle\tstep\telapsed_ms\tvolumes\tvoxels\tlive_bricks\tlive_damage\tmacro_used\tmacro_extent\tbrick_extent\tcolliders\tcollider_parts\tdynamic\timport_owners\tgpu_macro_capacity\tgpu_brick_capacity\tgpu_pool_bytes\tgpu_uploaded_bricks\tmanaged_bytes\tallocated_bytes";
        static readonly string[] Stage = { "glass", "brick", "reload" };
        WorkshopSession m_Game;
        World World => m_Game.Range.Controller.Simulation;
        EntityManager EM => World.EntityManager;
        bool m_Error;
        double m_End;

        struct Sample
        {
            public int Volumes, LiveBricks, LiveDamage, MacroExtent, BrickExtent, Colliders, Parts, Dynamic, Owners;
            public long Cells, MacroUsed;
            public int GpuMacro, GpuBrick;
            public long PoolBytes, Uploaded, Managed, Allocated;
            public int OwnershipBuffers, OwnedColliders;

            public bool SameLive(Sample o) =>
                Volumes == o.Volumes && Cells == o.Cells && LiveBricks == o.LiveBricks && LiveDamage == o.LiveDamage &&
                MacroUsed == o.MacroUsed && Colliders == o.Colliders && Parts == o.Parts && Dynamic == o.Dynamic &&
                Owners == o.Owners && OwnershipBuffers == o.OwnershipBuffers && OwnedColliders == o.OwnedColliders;
        }

        void Awake()
        {
            Application.runInBackground = true;
            m_End = Time.realtimeSinceStartupAsDouble + 150;
            Application.logMessageReceived += Observe;
        }

        void OnDestroy() => Application.logMessageReceived -= Observe;

        void Observe(string msg, string trace, LogType type)
        {
            if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) m_Error = true;
        }

        void Update()
        {
            if (!m_Error && Time.realtimeSinceStartupAsDouble < m_End) return;
            Debug.LogError("[BoundaryQA] Failed in " + m_Game?.State);
            enabled = false;
            Application.Quit(1);
        }

        IEnumerator Start()
        {
            m_Game = GetComponent<WorkshopSession>();
            yield return Wait(() => m_Game.State == ScreenState.Menu, "menu");
            var target = ResolveOutput();
            Debug.Log($"[BoundaryQA] META v=1 Unity={Application.unityVersion}; CPU={SystemInfo.processorType}; " +
                $"GPU={SystemInfo.graphicsDeviceName}; API={SystemInfo.graphicsDeviceVersion}; buffer={Screen.width}x{Screen.height}; " +
                "batch diagnostic; transition milliseconds, not rendered-frame timing.");
            Sample baseline;
            var watch = new Stopwatch();
            int glassCells = 0;
            using (var query = EM.CreateEntityQuery(ComponentType.ReadOnly<VoxelMaterialTable>()))
            using (var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var output = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                output.WriteLine(Header);
                m_Game.SetBoundarySimulation(true);
                yield return new WaitForSecondsRealtime(.50f);
                m_Game.SetBoundarySimulation(false);
                var palette = query.GetSingleton<VoxelMaterialTable>().Table;
                baseline = Read();
                Check(baseline.Volumes == 14 && baseline.Owners == 0, "yard baseline");
                Write(output, "baseline", 0, "idle", 0, baseline);

                for (int i = 1; i <= Cycles; i++)
                {
                    for (int j = 0; j < Stage.Length; j++)
                    {
                        string id = j == 1 ? "lab.brick" : "lab.glass";
                        int expected = j == 1 ? 10 : 9;
                        watch.Restart();
                        Check(m_Game.OpenAuthoredWorkshop(id), "open " + id);
                        yield return Wait(() => m_Game.State == ScreenState.AuthoredPlaying && m_Game.Authored.Ready, id + " ready");
                        double readyMs = watch.Elapsed.TotalMilliseconds;
                        var room = m_Game.Authored;
                        Entity sample = room.Volume(room.Level.goalId);
                        int cells = EM.GetComponentData<VoxelVolumeHeader>(sample).ActiveVoxelCount;
                        if (i == 1 && j == 0) glassCells = cells;
                        var current = Read();
                        Check(current.Volumes == baseline.Volumes + expected && current.Owners == expected &&
                            current.OwnershipBuffers == expected && room.Removed == 0 && (j == 1 || cells == glassCells) &&
                            query.GetSingleton<VoxelMaterialTable>().Table == palette, "repeat initial room placement and palette");
                        Write(output, "cycle", i, Stage[j], readyMs, current);

                        if (j == 0)
                        {
                            Chip(sample);
                            yield return Wait(() => room.Removed > 0 && !EM.IsComponentEnabled<VoxelGpuDirty>(sample) &&
                                !EM.IsComponentEnabled<VoxelColliderDirty>(sample), "one real chip before reload");
                        }
                        watch.Restart();
                        Check(m_Game.LeaveAuthoredWorkshop(false), "leave " + id);
                        yield return Wait(() => m_Game.State == ScreenState.Menu && m_Game.Authored == null, "clear room");
                        yield return DrainFromMenu();
                        var idle = Read();
                        Check(idle.SameLive(baseline) && query.GetSingleton<VoxelMaterialTable>().Table == palette,
                            "live allocations or palette did not return after " + Stage[j] + " " + i +
                            $" (body={idle.Volumes}/{baseline.Volumes}, damage={idle.LiveDamage}/{baseline.LiveDamage}, parts={idle.Parts}/{baseline.Parts})");
                        if (j == 2) Write(output, "cycle", i, "idle", watch.Elapsed.TotalMilliseconds, idle);
                    }
                    output.Flush();
                }

                yield return RunShape(output, baseline, true);
                yield return RunShape(output, baseline, false);
                Check(query.GetSingleton<VoxelMaterialTable>().Table == palette, "shape loads preserve the yard palette");
                output.Flush();
            }
            if (!m_Error)
            {
                Debug.Log("[BoundaryQA] PASS cycles=30; A/B/A, 30 new chips removed on reset; " +
                    "sparse=240x112x48/128 occupied, many=96 dynamic+static floor; live state returned.");
                Application.Quit(0);
            }
        }

        IEnumerator DrainFromMenu()
        {
            m_Game.SetBoundarySimulation(true);
            // Native collider replacements have a deliberate two-frame release delay.
            for (int f = 0; f < VoxelColliderBuildSystem.DisposeDelayFrames + 2; f++) yield return null;
            m_Game.SetBoundarySimulation(false);
        }

        IEnumerator RunShape(StreamWriter output, Sample baseline, bool sparse)
        {
            var watch = Stopwatch.StartNew();
            string stage = sparse ? "sparse" : "many";
            m_Game.SetBoundarySimulation(true);
            var fixture = new List<Entity>();
            try
            {
                if (sparse)
                {
                    var e = Add(new int3(240,112,48), new float3(117,0,-2.4f),
                        VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.IsStaticTerrain | VoxelVolumeFlags.PreciseCollider, fixture);
                    var writer = VoxelVolumeFactory.BeginWrite(EM,e);
                    for (int z = 0; z < 8; z++)
                    for (int x = 0; x < 16; x++)
                        writer.Set(new int3(15*x+4,14*z+4,4+8*((x+3*z)%6)),VoxelMaterialIds.Brick);
                    writer.End();
                }
                else
                {
                    var e = Add(new int3(64,2,48),new float3(126,-.2f,-2.4f),
                        VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.IsStaticTerrain,fixture);
                    FillSolid(e,new int3(64,2,48),VoxelMaterialIds.BedrockAnchor);
                    for (int z = 0; z < 8; z++)
                    for (int x = 0; x < 12; x++)
                    {
                        // This is a many-live-body test, not a collision-damage benchmark.
                        // Start just clear of the floor so the actual settling step does not chip the blocks.
                        e = Add(new int3(4),new float3(126.28f+.49f*x,.012f,-2.02f+.49f*z),VoxelVolumeFlags.None,fixture);
                        FillSolid(e,new int3(4),VoxelMaterialIds.SoftWood);
                    }
                }
                yield return Wait(() => ShapeReady(fixture), stage + " physics and GPU payload");
                double elapsed = watch.Elapsed.TotalMilliseconds;
                if (!sparse)
                {
                    yield return new WaitForSecondsRealtime(.50f);
                    foreach (var e in fixture)
                        if (EM.HasComponent<PhysicsVelocity>(e))
                        {
                            var t = EM.GetComponentData<LocalTransform>(e);
                            var m = EM.GetComponentData<PhysicsMass>(e);
                            // This fixture uses the grid origin as pivot. Judge the actual center of mass,
                            // not the bottom-left pivot at the support surface.
                            float y = t.TransformPoint(m.CenterOfMass).y;
                            Check(y > .08f && y < .34f, "small body physically settles on diagnostic floor, CoM y=" +
                                y.ToString("F3",CultureInfo.InvariantCulture));
                        }
                }
                var sample = Read();
                int n = sparse ? 1 : 97;
                Write(output,"shape",0,stage + "-ready",elapsed,sample);
                output.Flush();
                Check(sample.Volumes == baseline.Volumes + n && sample.Colliders == baseline.Colliders + n &&
                    sample.Dynamic == baseline.Dynamic + (sparse ? 0 : 96) &&
                    sample.Cells == baseline.Cells + (sparse ? 128 : 12288) && sample.Owners == 0,
                    stage + " real shape count/geometry: delta volumes=" + (sample.Volumes-baseline.Volumes) +
                    ", colliders=" + (sample.Colliders-baseline.Colliders) +
                    ", dynamic=" + (sample.Dynamic-baseline.Dynamic) + ", cells=" + (sample.Cells-baseline.Cells));
            }
            finally
            {
                watch.Restart();
                EM.CompleteAllTrackedJobs();
                foreach (var e in fixture) if (EM.HasComponent<VoxelVolumeHeader>(e)) EM.DestroyEntity(e);
            }
            yield return DrainFromMenu();
            var clear = Read();
            Check(clear.SameLive(baseline), stage + " released all live resources");
            Write(output,"shape",0,stage + "-cleared",watch.Elapsed.TotalMilliseconds,clear);
            output.Flush();
        }

        Entity Add(int3 dims, float3 p, VoxelVolumeFlags flags, List<Entity> fixture)
        {
            var e = VoxelVolumeFactory.CreateVolume(EM,dims,.1f,flags,p,quaternion.identity,float3.zero);
            fixture.Add(e);
            VoxelRenderResources.AddRenderComponents(EM,e);
            return e;
        }

        void FillSolid(Entity e, int3 dims, byte material)
        {
            var writer = VoxelVolumeFactory.BeginWrite(EM,e);
            for (int z = 0; z < dims.z; z++)
            for (int y = 0; y < dims.y; y++)
            for (int x = 0; x < dims.x; x++) writer.Set(new int3(x,y,z),material);
            writer.End();
        }

        bool ShapeReady(List<Entity> fixture)
        {
            foreach (var e in fixture)
                if (EM.IsComponentEnabled<VoxelGpuDirty>(e) || EM.IsComponentEnabled<VoxelColliderDirty>(e) ||
                    !EM.HasComponent<PhysicsCollider>(e) || !EM.GetComponentData<PhysicsCollider>(e).IsValid) return false;
            return fixture.Count != 0;
        }

        void Chip(Entity e)
        {
            var h = EM.GetComponentData<VoxelVolumeHeader>(e);
            var bounds = EM.GetComponentData<VoxelLocalBounds>(e);
            var t = EM.GetComponentData<LocalTransform>(e);
            var c = new float3(h.VoxelDims.x / 2 + .5f, h.VoxelDims.y / 2 + .5f, .5f);
            float3 center = t.TransformPoint(bounds.GridOriginOffset + h.VoxelSize * c);
            using var commands = EM.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            commands.GetSingletonBuffer<VoxelDamageCommand>().Add(
                VoxelDamageCommand.Obb(e,center,new float3(h.VoxelSize*.42f),t.Rotation,50000,0));
        }

        Sample Read()
        {
            var em = EM;
            em.CompleteAllTrackedJobs();
            var arena = VoxelVolumeFactory.GetArena(em);
            var pool = World.GetExistingSystemManaged<VoxelGpuUploadSystem>().Pools;
            var s = new Sample
            {
                LiveBricks = arena.LiveBrickCount, LiveDamage = arena.LiveDamageCount, MacroExtent = arena.MacroLength,
                BrickExtent = arena.BrickPoolLength, GpuMacro = pool.MacroCapacity, GpuBrick = pool.BrickCapacity,
                PoolBytes = pool.PoolBytes, Uploaded = pool.TotalUploadedBricks, Managed = Profiler.GetMonoUsedSizeLong(),
                Allocated = Profiler.GetTotalAllocatedMemoryLong()
            };

            using var q = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelVolumeHeader>());
            using var entities = q.ToEntityArray(Allocator.Temp);
            s.Volumes = entities.Length;
            foreach (var e in entities)
            {
                var h = em.GetComponentData<VoxelVolumeHeader>(e);
                s.Cells += h.ActiveVoxelCount;
                s.MacroUsed += h.MacroCapacity;
                if (em.HasComponent<PhysicsVelocity>(e)) s.Dynamic++;
                if (em.HasComponent<PhysicsCollider>(e) && em.GetComponentData<PhysicsCollider>(e).IsValid) s.Colliders++;
                if (em.HasComponent<VoxelColliderOwnership>(e)) s.Parts += em.GetComponentData<VoxelColliderOwnership>(e).BoxCount;
            }
            s.Owners = Count<VoxBakedPrefab>(em);
            s.OwnershipBuffers = Count<VoxSpawnedVolume>(em);
            s.OwnedColliders = Count<VoxelColliderOwnership>(em);
            return s;
        }

        static int Count<T>(EntityManager em) where T : unmanaged
        {
            using var q = em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<T>() }, Options = EntityQueryOptions.IncludeDisabledEntities
            });
            return q.CalculateEntityCount();
        }

        static void Write(StreamWriter output, string kind, int cycle, string step, double ms, Sample s)
        {
            output.WriteLine(FormattableString.Invariant(
                $"{kind}\t{cycle}\t{step}\t{ms:F3}\t{s.Volumes}\t{s.Cells}\t{s.LiveBricks}\t{s.LiveDamage}\t{s.MacroUsed}\t{s.MacroExtent}\t{s.BrickExtent}\t{s.Colliders}\t{s.Parts}\t{s.Dynamic}\t{s.Owners}\t{s.GpuMacro}\t{s.GpuBrick}\t{s.PoolBytes}\t{s.Uploaded}\t{s.Managed}\t{s.Allocated}"));
        }

        static string ResolveOutput()
        {
            var args = Environment.GetCommandLineArgs();
            int log = Array.IndexOf(args,"-logFile");
            Check(log >= 0 && log + 1 < args.Length, "required project Logs/Boundary-<guid>/Player.log");
            var f = new FileInfo(Path.GetFullPath(args[log+1]));
            var logs = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(),"Logs"));
            var d = f.Directory;
            const string prefix = "Boundary-";
            Check(f.Name == "Player.log" && d != null && d.Exists && d.Parent?.FullName == logs && d.Name.StartsWith(prefix,StringComparison.Ordinal) &&
                Guid.TryParseExact(d.Name.Substring(prefix.Length),"N",out var key) && key != Guid.Empty &&
                ((d.Attributes | d.Parent.Attributes) & FileAttributes.ReparsePoint) == 0,
                "dedicated ordinary Logs directory and nonce");
            return Path.Combine(d.FullName,"BoundaryQA.tsv");
        }

        static IEnumerator Wait(Func<bool> condition, string step)
        {
            double until = Time.realtimeSinceStartupAsDouble + 15;
            while (!condition() && Time.realtimeSinceStartupAsDouble < until) yield return null;
            Check(condition(),step);
        }

        static void Check(bool ok,string step)
        {
            if (!ok) throw new InvalidOperationException("[BoundaryQA] " + step);
        }
    }
}
#endif

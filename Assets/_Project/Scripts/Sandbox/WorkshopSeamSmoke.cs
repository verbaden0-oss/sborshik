using System;
using System.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Physics;
using VoxelTear.Rendering;
using ScreenState = VoxelTear.Sandbox.WorkshopSession.ScreenState;

namespace VoxelTear.Sandbox
{
    /// <summary>Explicit -seamSmoke: real player builds test the runtime fracture chain with no profile.</summary>
    internal sealed class WorkshopSeamSmoke : MonoBehaviour
    {
        static readonly float3 Origin = new float3(51,0,-18);
        static readonly int3 Left = new int3(7,7,3), Right = new int3(16,7,3);
        WorkshopSession m_Session;
        World Simulation => m_Session.Range.Controller.Simulation;
        EntityManager EM => Simulation.EntityManager;
        double m_End;
        bool m_Error;

        void Awake()
        {
            Application.runInBackground = true;
            m_End = Time.realtimeSinceStartupAsDouble + 100;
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
            Debug.LogError("[SeamSmoke] FAILED in " + m_Session?.State);
            enabled = false;
            Application.Quit(1);
        }

        IEnumerator Start()
        {
            m_Session = GetComponent<WorkshopSession>();
            yield return Wait(() => m_Session.State == ScreenState.Menu, "main menu");
            yield return PlayFromMenu();
            yield return Wait(() => m_Session.State == ScreenState.Playing, "yard started");

            var em = EM;
            var owner = em.CreateEntity();
            var beam = MakeBeam(Origin);
            var neighbor = MakeBeam(Origin + new float3(4,0,0));
            em.AddComponentData(beam, new VoxelSourceOwner { Owner = owner });
            var floor = VoxelVolumeFactory.CreateVolume(em, new int3(28,2,12), .1f,
                VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.IsStaticTerrain | VoxelVolumeFlags.PreciseCollider,
                Origin + new float3(-.1f,.37f,-.1f),quaternion.identity,float3.zero);
            var writer = VoxelVolumeFactory.BeginWrite(em,floor);
            writer.FillBox(int3.zero,writer.VoxelDims,VoxelMaterialIds.BedrockAnchor);
            writer.End();
            VoxelRenderResources.AddRenderComponents(em,floor);

            using var cuts = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelSeamCut>());
            using var commands = em.CreateEntityQuery(ComponentType.ReadWrite<VoxelDamageCommand>());
            using var shards = em.CreateEntityQuery(ComponentType.ReadOnly<DebrisBody>(),ComponentType.ReadOnly<VoxelSourceOwner>(),
                ComponentType.ReadOnly<VoxelVolumeHeader>());
            yield return Wait(() => Ready(beam) && Ready(neighbor) && Ready(floor), "pristine geometry, colliders and calm solver");
            var neighborBefore = Header(neighbor);
            var initial = Header(beam);
            Check(initial.ActiveVoxelCount == 26 && neighborBefore.ActiveVoxelCount == 26 &&
                Peak(beam) > .6f && Peak(beam) < .9f && !FindPlan(cuts,beam,out _), "two supported contacts below failure");

            var t = em.GetComponentData<LocalTransform>(beam);
            var center = t.TransformPoint(((float3)Right + .5f) * initial.VoxelSize);
            commands.GetSingletonBuffer<VoxelDamageCommand>().Add(
                VoxelDamageCommand.Obb(beam,center,new float3(.035f),t.Rotation,5000,0));
            yield return Wait(() => FindPlan(cuts,beam,out _), "ordinary cut genuinely overloads remaining seam");
            Check(FindPlan(cuts,beam,out var stale) && stale.CellCount == 1 && stale.Face == BrickFace.PosX &&
                Header(beam).ActiveVoxelCount == 25 && Cell(beam,Right) == VoxelMaterialIds.Air &&
                Cell(beam,Left) == VoxelMaterialIds.Glass, "one real pending seam, other contact already removed");

            // Toggle the support twice before the next real consumer tick. Bit flags return to their
            // original values, but the old assessment must not be allowed to cut the still-live seam.
            Check(VoxelVolumeFactory.SetAnchored(em,beam,false) && VoxelVolumeFactory.SetAnchored(em,beam,true),
                "anchor epoch changed between producer and consumer");
            var now = Header(beam);
            Check(now.Flags == initial.Flags && now.AnchorRevision == stale.Inputs.AnchorRevision + 2,
                "same flags, new anchor identity");
            yield return Wait(() => !FindPlan(cuts,beam,out var p) || p.Inputs.AnchorRevision != stale.Inputs.AnchorRevision,
                "old seam consumed or rejected");
            Check(Cell(beam,Left) == VoxelMaterialIds.Glass && Header(beam).ActiveVoxelCount == 25,
                "stale plan caused no cut");
            yield return Wait(() => shards.CalculateEntityCount() == 1, "fresh seam, true disconnected island");
            var child = shards.GetSingletonEntity();
            yield return Wait(() => Ready(child) && EM.HasComponent<PhysicsVelocity>(child) &&
                EM.HasComponent<PhysicsMass>(child), "detached island has a live dynamic collider");
            Check(em.GetComponentData<VoxelSourceOwner>(child).Owner == owner && Header(beam).ActiveVoxelCount == 14 &&
                Header(child).ActiveVoxelCount == 10 && Cell(beam,Left) == VoxelMaterialIds.Air &&
                !Header(child).HasFlag(VoxelVolumeFlags.IsAnchored), "one detached body, exact cell accounting");

            var localCenter = em.GetComponentData<PhysicsMass>(child).CenterOfMass;
            float firstY = CenterY(child,localCenter);
            Check(firstY > .70f, "dynamic child starts above the catch floor");
            yield return Wait(() => CenterY(child,localCenter) < .70f && CenterY(child,localCenter) < firstY-.055f,
                "detached voxels actually fell");
            yield return Wait(() =>
            {
                float y = CenterY(child,localCenter);
                if (y <= .57f || y >= .70f) return false;
                // Tier B may become static after its normal sleep interval.
                if (!EM.HasComponent<PhysicsVelocity>(child)) return true;
                var v = EM.GetComponentData<PhysicsVelocity>(child);
                return math.lengthsq(v.Linear) < .003f && math.lengthsq(v.Angular) < .04f;
            }, "detached body settles on physical floor");
            var final = Header(beam);
            float settledY = CenterY(child,localCenter);
            yield return new WaitForSecondsRealtime(.55f);
            Check(!FindPlan(cuts,beam,out _) && !FindPlan(cuts,child,out _) && Ready(beam) && Ready(child) &&
                Header(beam).ShapeRevision == final.ShapeRevision && Header(child).ActiveVoxelCount == 10 &&
                Header(neighbor).ShapeRevision == neighborBefore.ShapeRevision && Header(neighbor).ActiveVoxelCount == 26 &&
                math.abs(CenterY(child,localCenter)-settledY) < .02f, "queue stays drained, intact neighbor stays intact");
            Debug.Log(FormattableString.Invariant($"[SeamSmoke] PASS; {SystemInfo.graphicsDeviceName}; stale anchor rejected; cells 26->25->14+10; 1 dynamic shard fell from y={firstY:F3} and settled at y={settledY:F3}; neighbor and quiet queue unchanged."));
            if (!m_Error) Application.Quit(0);
        }

        Entity MakeBeam(float3 origin)
        {
            var em = EM;
            var e = VoxelVolumeFactory.CreateVolume(em,new int3(24,8,8),.1f,
                VoxelVolumeFlags.IsAnchored | VoxelVolumeFlags.AllowSplitting,
                origin,quaternion.identity,float3.zero);
            var w = VoxelVolumeFactory.BeginWrite(em,e);
            w.FillBox(new int3(7,0,3),new int3(8,8,4),VoxelMaterialIds.Concrete);
            w.FillBox(new int3(16,0,3),new int3(17,8,4),VoxelMaterialIds.Concrete);
            w.FillBox(new int3(8,7,3),new int3(16,8,4),VoxelMaterialIds.SoftWood);
            w.Set(new int3(10,7,4),VoxelMaterialIds.SteelRebar);
            w.Set(new int3(13,7,4),VoxelMaterialIds.Concrete);
            w.Set(Left,VoxelMaterialIds.Glass);
            w.Set(Right,VoxelMaterialIds.Glass);
            w.End();
            VoxelRenderResources.AddRenderComponents(em,e);
            return e;
        }

        VoxelVolumeHeader Header(Entity e) => EM.GetComponentData<VoxelVolumeHeader>(e);

        byte Cell(Entity e,int3 cell)
        {
            var h = Header(e);
            return VoxelVolumeFactory.GetArena(EM).GetMaterial(h.ArenaMacroOffset,h.BrickDims,cell);
        }

        float CenterY(Entity e, float3 local) => EM.GetComponentData<LocalTransform>(e).TransformPoint(local).y;

        float Peak(Entity e)
        {
            var history = EM.GetBuffer<VoxelBrickStress>(e,true);
            float max = 0;
            foreach (var r in history) max = math.max(max,r.Ratio);
            return max;
        }

        bool Ready(Entity e) => EM.HasComponent<VoxelVolumeHeader>(e) && EM.HasComponent<PhysicsCollider>(e) &&
            EM.GetComponentData<PhysicsCollider>(e).IsValid && !EM.IsComponentEnabled<VoxelGpuDirty>(e) &&
            !EM.IsComponentEnabled<VoxelColliderDirty>(e) && !EM.IsComponentEnabled<VoxelStressDirty>(e) &&
            !EM.IsComponentEnabled<VoxelIntegrityDirty>(e);

        static bool FindPlan(EntityQuery cuts, Entity e, out VoxelSeamCut plan)
        {
            foreach (var p in cuts.GetSingletonBuffer<VoxelSeamCut>(true))
                if (p.Target == e) { plan = p; return true; }
            plan = default;
            return false;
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

        static IEnumerator Wait(Func<bool> condition,string step)
        {
            double until = Time.realtimeSinceStartupAsDouble + 15;
            while (!condition() && Time.realtimeSinceStartupAsDouble < until) yield return null;
            Check(condition(),step);
        }

        static void Check(bool ok,string step)
        {
            if (!ok) throw new InvalidOperationException("[SeamSmoke] " + step);
        }
    }
}

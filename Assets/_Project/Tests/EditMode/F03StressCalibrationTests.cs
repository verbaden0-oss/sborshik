using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;
using VoxelTear.Sandbox;

namespace VoxelTear.Tests.EditMode
{
    public sealed class F03StressCalibrationTests
    {
        const int Horizon = 512, LiveBudget = 16, Consecutive = 3;
        const double ResidualLimit = .01, ErrorLimit = .02;
        const float Gravity = -9.81f;
        static readonly int[] WitnessFrames = { 1, 2, 3, LiveBudget, 32, 128, Horizon };

        [Serializable] sealed class Evidence
        {
            public int format = 1;
            public string fixture, unity;
            public int3 dimensions;
            public float voxelSize, gravity;
            public int cells, anchors, supportedNodes, floatingVoxels, floatingIslands;
            public double supportedWeight, residualLimit, displacementErrorLimit;
            public int quietBudget, consecutive, horizon, restoredPrefixPasses;
            public F03StressReference.Metrics reference;
            public Node[] nodes;
            public Edge[] seams;
            public float3[] restoredSeed;
            public Series[] runs;
        }

        [Serializable] struct Node
        {
            public int3 brick;
            public float mass;
            public bool anchored, supported;
            public double referenceY;
        }

        [Serializable] struct Edge
        {
            public int a, b, face, pairs;
            public string mask, compression, tension, shear;
            public float area, stiffness, friction;
        }

        [Serializable] sealed class Series
        {
            public string seed;
            public int iterations, prefixPasses, firstQuiet, firstBalanced, firstOverload, engineStop;
            public Frame[] frames;
            public Witness[] witnesses;
        }

        [Serializable] struct Frame
        {
            public int update, passes;
            public float maxChange, quietThreshold;
            public bool quiet, balanced;
            public F03StressReference.Metrics metrics;
        }

        [Serializable] struct Witness
        {
            public int update;
            public float3[] displacement;
        }

        [TestCase("cantilever-short", 4)]
        [TestCase("cantilever-long", 40)]
        [TestCase("workshop-arch", 0)]
        public void MacroGraph_CalibratesEightAndTwelvePassesAgainstIndependentEquilibrium(string fixture, int freeBricks)
        {
            using var world = new World("F03 calibrated " + fixture);
            world.GetOrCreateSystem<VoxelArenaLifecycleSystem>();
            var em = world.EntityManager;
            var e = freeBricks > 0 ? MakeCantilever(em, freeBricks) : MakeArch(em);
            var h = em.GetComponentData<VoxelVolumeHeader>(e);
            using var paletteQuery = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelMaterialTable>());
            var palette = paletteQuery.GetSingleton<VoxelMaterialTable>().Table;
            var arena = VoxelVolumeFactory.GetArena(em);
            using var nodes = new NativeList<MacroStressNode>(64, Allocator.TempJob);
            using var seams = new NativeList<MacroStressSeam>(64, Allocator.TempJob);
            using var islands = new NativeList<ExtractedIsland>(Allocator.TempJob);
            using var voxels = new NativeList<int3>(Allocator.TempJob);
            new BitwiseFloodFillJob { Arena = arena, Header = h, Palette = palette, Islands = islands, Voxels = voxels }.Run();
            MacroStressGraph.Build(arena, h, palette, nodes, seams);
            var reference = new F03StressReference(nodes.AsArray().ToArray(),seams.AsArray().ToArray(),h.BrickDims,Gravity);
            var equilibrium = reference.Inspect(reference.Pose);
            Assert.That(equilibrium.residual, Is.LessThan(1e-10), "Independent double equilibrium must actually balance locally.");
            Assert.That(equilibrium.reactionError, Is.LessThan(1e-10), "Anchor reactions must add to supported free weight.");
            if (freeBricks > 0) CheckAnalyticCantilever(reference, freeBricks, h.VoxelSize);

            var cold8 = Measure("cold", 8, null, 0, nodes, seams, reference);
            var cold12 = Measure("cold", 12, null, 0, nodes, seams, reference);
            // This saved *numerical* state belongs to the same frozen graph, without any gameplay/save-system involvement.
            var restoredSeed = At(cold12, LiveBudget);
            int prefix = cold12.frames[LiveBudget - 1].passes;
            var restored8 = Measure("restored", 8, restoredSeed, prefix, nodes, seams, reference);
            var restored12 = Measure("restored", 12, restoredSeed, prefix, nodes, seams, reference);
            SamePasses(cold8, cold12);
            SamePasses(restored8, restored12);

            var report = new Evidence
            {
                fixture = fixture, unity = Application.unityVersion, dimensions = h.VoxelDims, voxelSize = h.VoxelSize,
                gravity = Gravity, cells = h.ActiveVoxelCount, anchors = reference.AnchorCount, supportedNodes = reference.SupportedCount,
                floatingVoxels = voxels.Length, floatingIslands = islands.Length, supportedWeight = reference.Load,
                residualLimit = ResidualLimit, displacementErrorLimit = ErrorLimit, quietBudget = LiveBudget,
                consecutive = Consecutive, horizon = Horizon, restoredPrefixPasses = prefix, reference = equilibrium,
                nodes = CaptureNodes(reference), seams = CaptureSeams(reference), restoredSeed = restoredSeed,
                runs = new[] { cold8, cold12, restored8, restored12 }
            };

            Debug.Log(FormattableString.Invariant(
                $"[F03.Ref] {fixture}; {h.VoxelDims.x}x{h.VoxelDims.y}x{h.VoxelDims.z}; cells={report.cells}; graph={nodes.Length}/{seams.Length}; anchors={report.anchors}; supported={report.supportedNodes}/{nodes.Length}; floating={report.floatingVoxels}; load={reference.Load:F3}; reactions={equilibrium.leftReaction:F3}/{equilibrium.rightReaction:F3}; residual={equilibrium.residual:E6}; ratio={equilibrium.peakRatio:F6}"));
            foreach (var s in report.runs)
            {
                var atCap = s.frames[LiveBudget-1].metrics;
                var last = s.frames[Horizon-1].metrics;
                Debug.Log(FormattableString.Invariant(
                    $"[F03.Run] {fixture}; {s.seed}; {s.iterations} passes; quiet={s.firstQuiet}; balanced={s.firstBalanced}; overload={s.firstOverload}; engineStop={s.engineStop}; frame16 residual={atCap.residual:F6}, error={atCap.error:F6}, ratio={atCap.peakRatio:F6}; final residual={last.residual:F6}, error={last.error:F6}, ratio={last.peakRatio:F6}"));
            }

            WriteEvidence(report);
            Assert.AreEqual(0, report.floatingVoxels, "These pristine fixtures are connected by real voxel faces.");
            Assert.AreEqual(nodes.Length, report.supportedNodes, "The reference must span the complete supported macro graph.");
            if (freeBricks == 0) CheckAuthoredArch(report);
        }

        static void CheckAuthoredArch(Evidence r)
        {
            // Independent scalar occupancy + matrix oracle for the currently authored plate and parabola-like arch recipe.
            // Changing the shipped shape is allowed, but record a new calibration before accepting different numbers.
            Assert.AreEqual(new int3(140,50,40), r.dimensions);
            Assert.AreEqual(123640, r.cells);
            Assert.AreEqual(371, r.nodes.Length);
            Assert.AreEqual(868, r.seams.Length);
            int pairs = 0;
            foreach (var s in r.seams) pairs += s.pairs;
            Assert.AreEqual(40854, pairs);
            Assert.AreEqual(25, r.anchors);
            Assert.That(r.supportedWeight, Is.EqualTo(2005948.80).Within(1));
            Assert.That(r.reference.leftReaction, Is.EqualTo(1002418.52).Within(1));
            Assert.That(r.reference.rightReaction, Is.EqualTo(1003530.28).Within(1));
            Assert.That(r.reference.peakRatio, Is.EqualTo(.4038823).Within(.0001));
            Assert.That(r.reference.maxDisplacement, Is.EqualTo(.3983132).Within(.0001));
        }

        static Entity MakeCantilever(EntityManager em, int freeBricks)
        {
            var dims = new int3(8*(freeBricks+1), 8, 8);
            var e = VoxelVolumeFactory.CreateVolume(em,dims,.1f,VoxelVolumeFlags.IsAnchored,
                float3.zero,quaternion.identity,float3.zero);
            var write = VoxelVolumeFactory.BeginWrite(em,e);
            write.FillBox(int3.zero,new int3(8),VoxelMaterialIds.BedrockAnchor);
            write.FillBox(new int3(8,2,2),new int3(dims.x,6,6),VoxelMaterialIds.Concrete);
            write.End();
            return e;
        }

        static Entity MakeArch(EntityManager em)
        {
            foreach (var spec in WorkshopContent.Free.Volumes)
                if (spec.Id == "range.bridge") return WorkshopVolumeBuilder.Spawn(em,spec);
            throw new InvalidOperationException("The F03 arch must use the shipping Workshop bridge recipe.");
        }

        static void CheckAnalyticCantilever(F03StressReference model, int n, float size)
        {
            Assert.AreEqual(1,model.AnchorCount);
            Assert.AreEqual(n+1,model.SupportedCount);
            Assert.AreEqual(n+1,model.Nodes.Length);
            Assert.AreEqual(n,model.Seams.Length);

            // Separate chain model: downstream self-weight flows through each horizontal shear spring.
            double unit = size, stiffness = (16*22000*(unit/.1)*(unit/.1))/(8*unit);
            double weight = 128*2400*unit*unit*unit*(-Gravity);
            double tipY = -weight*n*(n+1)/2/stiffness;
            Assert.That(model.Load,Is.EqualTo(weight*n).Within(.02));
            Assert.That(model.Pose[n].y,Is.EqualTo(tipY).Within(.00005));
            for (int j = 0; j < n; j++)
            {
                var s = model.Seams[j];
                Assert.AreEqual(j,s.A);
                Assert.AreEqual(j+1,s.B);
                Assert.AreEqual(BrickFace.PosX,s.Face);
                Assert.AreEqual(16,s.ContactCount);
                double expected = (n-j)*weight;
                double actual = (model.Pose[j].y-model.Pose[j+1].y)*s.Stiffness;
                Assert.That(actual,Is.EqualTo(expected).Within(.02));
            }
        }

        static Series Measure(string seed, int iterations, float3[] initial, int prefix,
                              NativeList<MacroStressNode> nodes, NativeList<MacroStressSeam> seams, F03StressReference reference)
        {
            using var u = new NativeArray<float3>(nodes.Length,Allocator.TempJob);
            using var nodeResults = new NativeArray<MacroStressNodeResult>(nodes.Length,Allocator.TempJob);
            using var seamResults = new NativeArray<MacroStressSeamResult>(seams.Length,Allocator.TempJob);
            if (initial != null) u.CopyFrom(initial);
            var previous = new float3[nodes.Length];
            var witnesses = new List<Witness>();
            var series = new Series { seed = seed, iterations = iterations, prefixPasses = prefix, frames = new Frame[Horizon] };
            int stable = 0;
            for (int update = 1; update <= Horizon; update++)
            {
                u.CopyTo(previous);
                new MacroStressSolverJob
                {
                    Nodes=nodes.AsArray(), Seams=seams.AsArray(), Gravity=new float3(0,Gravity,0),
                    Iterations=iterations, Displacements=u, NodeResults=nodeResults, SeamResults=seamResults,
                }.Run();

                float change = 0, max = 0;
                for (int i = 0; i < u.Length; i++)
                {
                    var at = u[i];
                    if (!math.all(math.isfinite(at)) || nodeResults[i].Supported != reference.Reachable[i])
                        Assert.Fail("F03 invalid displacement or support at update " + update + ", node " + i);
                    change = math.max(change,math.cmax(math.abs(at-previous[i])));
                    max = math.max(max,math.cmax(math.abs(at)));
                }
                var m = reference.Inspect(u);
                float peak = 0f;
                for (int i = 0; i < seamResults.Length; i++) peak = math.max(peak,seamResults[i].Ratio);
                if (!math.isfinite(peak) || !math.isfinite(m.residual) || !math.isfinite(m.error) ||
                    Math.Abs(peak-m.peakRatio) > 1e-5*Math.Max(1,m.peakRatio))
                    Assert.Fail("Production/scalar reference diagnostics disagreed at " + seed + "/" + iterations + "/" + update);

                // This is the same displacement criterion as the live solver, but no cut is executed here.
                float threshold = 1e-5f+5e-4f*max;
                bool quiet = change <= threshold;
                bool balanced = m.residual <= ResidualLimit && m.error <= ErrorLimit;
                stable = balanced ? stable+1 : 0;
                if (series.firstQuiet == 0 && quiet) series.firstQuiet = update;
                if (series.firstBalanced == 0 && stable >= Consecutive) series.firstBalanced = update-Consecutive+1;
                if (series.firstOverload == 0 && peak >= 1f) series.firstOverload = update;
                series.frames[update-1] = new Frame
                {
                    update=update, passes=prefix+iterations*update, maxChange=change, quietThreshold=threshold,
                    quiet=quiet, balanced=balanced, metrics=m,
                };
                if (Array.IndexOf(WitnessFrames,update) >= 0)
                    witnesses.Add(new Witness { update=update, displacement=u.ToArray() });
            }
            series.witnesses = witnesses.ToArray();
            series.engineStop = series.firstQuiet == 0 ? LiveBudget : Math.Min(LiveBudget,series.firstQuiet);
            return series;
        }

        static float3[] At(Series series, int update)
        {
            foreach (var sample in series.witnesses) if (sample.update == update) return sample.displacement;
            throw new ArgumentOutOfRangeException(nameof(update));
        }

        static void SamePasses(Series eight, Series twelve)
        {
            var u = At(eight,3); var v = At(twelve,2); // 24 passes, equivalent even sweep order.
            Assert.AreEqual(u.Length,v.Length);
            for (int i = 0; i < u.Length; i++)
                Assert.AreEqual(u[i],v[i],"Changing passes per update must not change the result at the same total passes on the same seed.");
        }

        static Node[] CaptureNodes(F03StressReference source)
        {
            var result = new Node[source.Nodes.Length];
            for (int i = 0; i < result.Length; i++)
            {
                var n = source.Nodes[i];
                result[i] = new Node { brick=n.Brick, mass=n.Mass, anchored=n.Anchored, supported=source.Reachable[i], referenceY=source.Pose[i].y };
            }
            return result;
        }

        static Edge[] CaptureSeams(F03StressReference source)
        {
            var result = new Edge[source.Seams.Length];
            for (int i = 0; i < result.Length; i++)
            {
                var s = source.Seams[i];
                result[i] = new Edge
                {
                    a=s.A, b=s.B, face=(int)s.Face, pairs=s.ContactCount, area=s.ContactArea,
                    mask=s.ContactMask.ToString("X16",CultureInfo.InvariantCulture), stiffness=s.Stiffness, friction=s.Friction,
                    compression=Limit(s.CompressionLimit), tension=Limit(s.TensionLimit), shear=Limit(s.ShearLimit),
                };
            }
            return result;
        }

        static string Limit(float value) => float.IsPositiveInfinity(value) ? "inf" : value.ToString("R",CultureInfo.InvariantCulture);

        static void WriteEvidence(Evidence report)
        {
            var args = Environment.GetCommandLineArgs();
            int arg = Array.IndexOf(args,"-f03EvidenceToken");
            if (arg < 0) return; // ordinary tests do not write evidence files
            if (arg+1 >= args.Length || !Guid.TryParseExact(args[arg+1],"N",out var key) || key == Guid.Empty)
                throw new InvalidOperationException("A distinct -f03EvidenceToken GUID is required.");
            var logs = new DirectoryInfo(Path.Combine(Path.GetDirectoryName(Application.dataPath),"Logs"));
            var dir = new DirectoryInfo(Path.Combine(logs.FullName,"F03-"+key.ToString("N")));
            if (!logs.Exists || !dir.Exists || ((logs.Attributes | dir.Attributes) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Create a regular project Logs/F03-<guid> evidence folder first.");
            using var f = new FileStream(Path.Combine(dir.FullName,report.fixture+".json"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
            using var w = new StreamWriter(f,new UTF8Encoding(false));
            w.WriteLine(JsonUtility.ToJson(report));
        }
    }
}

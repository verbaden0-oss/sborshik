using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using VoxelTear.Destruction;

namespace VoxelTear.Tests.EditMode
{
    // Independent double-precision equilibrium of the game's macro graph, not a beam or arch engineering model.
    // We use neither the production solver nor its face-indexed adjacency when forming or solving K u = f.
    internal sealed class F03StressReference
    {
        public readonly MacroStressNode[] Nodes;
        public readonly MacroStressSeam[] Seams;
        public readonly bool[] Reachable;
        public readonly double3[] Pose;
        public readonly double Load;
        public readonly int AnchorCount;
        public readonly int SupportedCount;

        readonly int3 m_BrickDims;
        readonly double m_Gravity;
        readonly double m_LoadNorm;
        readonly double m_ReferenceNorm;
        readonly double3[] m_Residual;
        readonly double3[] m_PoseScratch;

        [Serializable]
        public struct Metrics
        {
            public double residual, error, leftReaction, rightReaction, reactionError, peakRatio, maxDisplacement;
            public int peakSeam;
        }

        public F03StressReference(MacroStressNode[] nodes, MacroStressSeam[] seams, int3 brickDims, double gravity)
        {
            Nodes = nodes;
            Seams = seams;
            m_Gravity = gravity;
            m_BrickDims = brickDims;
            m_Residual = new double3[nodes.Length];
            m_PoseScratch = new double3[nodes.Length];
            Reachable = new bool[nodes.Length];
            var adjacency = new List<int>[nodes.Length];
            var queue = new Queue<int>();
            for (int i = 0; i < nodes.Length; i++)
            {
                adjacency[i] = new List<int>();
                if (nodes[i].Anchored)
                {
                    queue.Enqueue(i);
                    Reachable[i] = true;
                    AnchorCount++;
                }
            }
            foreach (var edge in seams)
            {
                if (edge.Stiffness <= 0f || !math.isfinite(edge.Stiffness))
                    throw new ArgumentException("F03 reference requires a finite positive spring on every fixture seam.");
                adjacency[edge.A].Add(edge.B);
                adjacency[edge.B].Add(edge.A);
            }
            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                foreach (int next in adjacency[current])
                    if (!Reachable[next])
                    {
                        Reachable[next] = true;
                        queue.Enqueue(next);
                    }
            }

            var index = new int[nodes.Length];
            int variables = 0;
            double loadSquared = 0;
            for (int i = 0; i < nodes.Length; i++)
            {
                if (Reachable[i]) SupportedCount++;
                index[i] = Reachable[i] && !nodes[i].Anchored ? variables++ : -1;
                if (index[i] < 0) continue;
                double force = BodyForce(i);
                Load -= force;
                loadSquared += force * force;
            }
            if (variables == 0 || loadSquared <= 0) throw new ArgumentException("F03 fixture has no grounded load.");
            m_LoadNorm = Math.Sqrt(loadSquared);

            double[,] a = new double[variables, variables];
            foreach (var edge in seams)
            {
                int rowA = index[edge.A], rowB = index[edge.B];
                double k = edge.Stiffness;
                if (rowA >= 0) a[rowA, rowA] += k;
                if (rowB >= 0) a[rowB, rowB] += k;
                if (rowA >= 0 && rowB >= 0)
                {
                    a[rowA, rowB] -= k;
                    a[rowB, rowA] -= k;
                }
            }
            var b = new double[variables];
            for (int i = 0; i < nodes.Length; i++)
                if (index[i] >= 0) b[index[i]] = BodyForce(i);
            double[] y = Cholesky(a, b);
            Pose = new double3[nodes.Length];
            double referenceSquared = 0;
            for (int i = 0; i < nodes.Length; i++)
                if (index[i] >= 0)
                {
                    double u = y[index[i]];
                    Pose[i] = new double3(0, u, 0);
                    referenceSquared += u * u;
                }
            m_ReferenceNorm = Math.Sqrt(referenceSquared);
            if (!(m_ReferenceNorm > 0)) throw new ArgumentException("F03 reference has no movement.");
        }

        double BodyForce(int i) => Nodes[i].Mass * m_Gravity;

        static double[] Cholesky(double[,] a, double[] b)
        {
            // Lower triangular factor overwrites the below-diagonal entries of the independent dense matrix.
            for (int i = 0; i < b.Length; i++)
            for (int j = 0; j <= i; j++)
            {
                double v = a[i, j];
                for (int k = 0; k < j; k++) v -= a[i, k] * a[j, k];
                if (i == j)
                {
                    if (!(v > 0) || !math.isfinite(v)) throw new InvalidOperationException("F03 grounded matrix is not positive definite.");
                    a[i, j] = Math.Sqrt(v);
                }
                else a[i, j] = v / a[j, j];
            }

            var x = (double[])b.Clone();
            for (int i = 0; i < x.Length; i++)
            {
                for (int j = 0; j < i; j++) x[i] -= a[i, j] * x[j];
                x[i] /= a[i, i];
            }
            for (int i = x.Length - 1; i >= 0; i--)
            {
                for (int j = i + 1; j < x.Length; j++) x[i] -= a[j, i] * x[j];
                x[i] /= a[i, i];
            }
            return x;
        }

        public Metrics Inspect(NativeArray<float3> actual)
        {
            for (int i = 0; i < actual.Length; i++) m_PoseScratch[i] = (double3)actual[i];
            return Inspect(m_PoseScratch);
        }

        public Metrics Inspect(double3[] actual)
        {
            var proof = new Metrics { peakSeam = -1 };
            for (int i = 0; i < Nodes.Length; i++)
                m_Residual[i] = Reachable[i] && !Nodes[i].Anchored ? new double3(0, BodyForce(i), 0) : double3.zero;

            for (int i = 0; i < Seams.Length; i++)
            {
                var edge = Seams[i];
                if (!Reachable[edge.A] || !Reachable[edge.B]) continue;
                double3 force = edge.Stiffness * (actual[edge.B] - actual[edge.A]);
                if (!Nodes[edge.A].Anchored) m_Residual[edge.A] += force;
                if (!Nodes[edge.B].Anchored) m_Residual[edge.B] -= force;

                if (Nodes[edge.A].Anchored && !Nodes[edge.B].Anchored)
                    AddReaction(ref proof, edge.A, -force.y);
                if (Nodes[edge.B].Anchored && !Nodes[edge.A].Anchored)
                    AddReaction(ref proof, edge.B, force.y);

                // Axis and sign read directly from the serialized seam; no call to the production Evaluate().
                int axis = (int)edge.Face >> 1;
                double normal = (((int)edge.Face & 1) == 0 ? -1 : 1) * force[axis];
                force[axis] = 0;
                double shear = Math.Sqrt(math.dot(force, force));
                double compression = Math.Max(0, -normal);
                double peak = Math.Max(
                    Demand(compression, edge.CompressionLimit),
                    Math.Max(Demand(Math.Max(0, normal), edge.TensionLimit),
                             Demand(shear, edge.ShearLimit + edge.Friction * compression)));
                if (peak > proof.peakRatio)
                {
                    proof.peakRatio = peak;
                    proof.peakSeam = i;
                }
            }
            double residual = 0, error = 0;
            for (int i = 0; i < Nodes.Length; i++)
            {
                residual += math.dot(m_Residual[i], m_Residual[i]);
                var delta = actual[i] - Pose[i];
                error += math.dot(delta, delta);
                proof.maxDisplacement = Math.Max(proof.maxDisplacement, math.cmax(math.abs(actual[i])));
            }
            proof.residual = Math.Sqrt(residual) / m_LoadNorm;
            proof.error = Math.Sqrt(error) / m_ReferenceNorm;
            proof.reactionError = Math.Abs(proof.leftReaction + proof.rightReaction - Load) / Load;
            return proof;
        }

        void AddReaction(ref Metrics proof, int node, double reaction)
        {
            if (Nodes[node].Brick.x * 2 < m_BrickDims.x) proof.leftReaction += reaction;
            else proof.rightReaction += reaction;
        }

        static double Demand(double load, double limit) => load <= 0 || double.IsPositiveInfinity(limit)
            ? 0 : limit > 0 ? load / limit : float.MaxValue;
    }
}

using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using VoxelTear.Core;

namespace VoxelTear.Destruction
{
    internal struct MacroStressNodeResult
    {
        public bool Supported;
        public float PeakRatio;
    }

    internal struct MacroStressSeamResult
    {
        public float NormalForce; // > 0: растяжение, < 0: сжатие
        public float ShearForce;
        public float Ratio;
        public bool Overloaded => Ratio >= 1f;
    }

    /// <summary>Поддерживаемая часть графа → Гаусс—Зейдель (SOR) → критерий Мора—Кулона.</summary>
    [BurstCompile]
    internal struct MacroStressSolverJob : IJob
    {
        public const int DefaultIterations = 12;
        public const float WarningRatio = 0.75f;

        [ReadOnly] public NativeArray<MacroStressNode> Nodes;
        [ReadOnly] public NativeArray<MacroStressSeam> Seams;
        public float3 Gravity; // в осях сетки OVV
        public int Iterations;
        public float Relaxation; // 0 = 1.25

        // Привязаны к порядку узлов/швов на входе. Смещения можно переиспользовать для тёплого старта.
        public NativeArray<float3> Displacements;
        public NativeArray<MacroStressNodeResult> NodeResults;
        public NativeArray<MacroStressSeamResult> SeamResults;

        public void Execute()
        {
            int count = Nodes.Length;
            if (count == 0)
                return;

            // Степень узла <= 6. Ноль — нет ребра, остальные значения — индекс шва + 1.
            using var linkStorage = new NativeArray<int>(6 * count, Allocator.Temp);
            var links = linkStorage;
            for (int e = 0; e < Seams.Length; e++)
            {
                var seam = Seams[e];
                if (!ValidStiffness(seam.Stiffness)) continue;
                links[6 * seam.A + (int)seam.Face] = e + 1;
                links[6 * seam.B + (int)VoxelBitMath.Opposite(seam.Face)] = e + 1;
            }

            // Без статической опоры система пружин вырождена. Такие компоненты передаём
            // Tier 1 как неподдерживаемые; релаксация их не деформирует.
            using var queueStorage = new NativeArray<int>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var queue = queueStorage;
            int tail = 0;
            for (int i = 0; i < count; i++)
            {
                bool anchored = Nodes[i].Anchored;
                NodeResults[i] = new MacroStressNodeResult { Supported = anchored };
                if (anchored)
                    queue[tail++] = i;
                if (anchored || !math.all(math.isfinite(Displacements[i])))
                    Displacements[i] = float3.zero;
            }
            for (int head = 0; head < tail; head++)
            {
                int i = queue[head];
                for (int dir = 0; dir < 6; dir++)
                {
                    int index = links[6 * i + dir] - 1;
                    if (index < 0) continue;
                    var seam = Seams[index];
                    int neighbor = seam.A == i ? seam.B : seam.A;
                    if (NodeResults[neighbor].Supported) continue;
                    NodeResults[neighbor] = new MacroStressNodeResult { Supported = true };
                    queue[tail++] = neighbor;
                }
            }
            for (int i = 0; i < count; i++)
                if (!NodeResults[i].Supported)
                    Displacements[i] = float3.zero;

            float omega = Relaxation > 0f && math.isfinite(Relaxation)
                ? math.clamp(Relaxation, 0.05f, 1.95f) : 1.25f;
            int passes = Iterations > 0 ? math.min(Iterations, 512) : DefaultIterations;
            float3 gravity = math.all(math.isfinite(Gravity)) ? Gravity : float3.zero;
            for (int pass = 0; pass < passes; pass++)
            {
                bool reverse = (pass & 1) != 0;
                for (int step = 0; step < count; step++)
                {
                    int i = reverse ? count - 1 - step : step;
                    var node = Nodes[i];
                    if (node.Anchored || !NodeResults[i].Supported) continue;
                    // Finite float warm seeds and material weights can overflow before the division.
                    // Keep only the intermediate sums in double; history and public results stay compact.
                    float mass = node.Mass > 0f && math.isfinite(node.Mass) ? node.Mass : 0f;
                    double3 weighted = (double3)gravity * mass;
                    double sum = 0;
                    for (int dir = 0; dir < 6; dir++)
                    {
                        int index = links[6 * i + dir] - 1;
                        if (index < 0) continue;
                        var seam = Seams[index];
                        int neighbor = seam.A == i ? seam.B : seam.A;
                        weighted += seam.Stiffness * (double3)Displacements[neighbor];
                        sum += seam.Stiffness;
                    }
                    if (sum > 0)
                    {
                        double3 before = Displacements[i];
                        double3 next = before + omega * (weighted / sum - before);
                        Displacements[i] = (float3)math.clamp(next, new double3(-float.MaxValue), new double3(float.MaxValue));
                    }
                }
            }

            for (int e = 0; e < Seams.Length; e++)
            {
                var seam = Seams[e];
                var a = NodeResults[seam.A];
                var b = NodeResults[seam.B];
                var result = a.Supported && b.Supported
                    ? EvaluateFinite(seam, (double3)Displacements[seam.B] - (double3)Displacements[seam.A]) : default;
                SeamResults[e] = result;
                a.PeakRatio = math.max(a.PeakRatio, result.Ratio);
                b.PeakRatio = math.max(b.PeakRatio, result.Ratio);
                NodeResults[seam.A] = a;
                NodeResults[seam.B] = b;
            }
        }

        public static MacroStressSeamResult Evaluate(in MacroStressSeam seam, float3 displacementDelta) =>
            EvaluateFinite(seam, (double3)displacementDelta);

        static MacroStressSeamResult EvaluateFinite(in MacroStressSeam seam, double3 displacementDelta)
        {
            if (!ValidStiffness(seam.Stiffness) || !math.all(math.isfinite(displacementDelta))) return default;
            double3 force = seam.Stiffness * displacementDelta;
            double3 normal = (double3)(float3)VoxelBitMath.FaceNormal(seam.Face);
            double normalForce = math.dot(force, normal);
            double shearForce = math.length(force - normalForce * normal);
            double compression = math.max(0, -normalForce);
            double friction = seam.Friction >= 0f && math.isfinite(seam.Friction) ? seam.Friction : 0;
            double maxShear = seam.ShearLimit + friction * compression;
            float ratio = math.max(Ratio(compression, seam.CompressionLimit),
                math.max(Ratio(math.max(0, normalForce), seam.TensionLimit), Ratio(shearForce, maxShear)));
            return new MacroStressSeamResult
            {
                NormalForce = (float)math.clamp(normalForce, -float.MaxValue, float.MaxValue),
                ShearForce = (float)math.min(shearForce, float.MaxValue),
                Ratio = ratio,
            };
        }

        static bool ValidStiffness(float value) => value > 0f && math.isfinite(value);

        static float Ratio(double load, double limit)
        {
            if (!(load > 0) || double.IsPositiveInfinity(limit))
                return 0f;
            return limit > 0 ? (float)math.min(load / limit, float.MaxValue) : float.MaxValue;
        }
    }
}

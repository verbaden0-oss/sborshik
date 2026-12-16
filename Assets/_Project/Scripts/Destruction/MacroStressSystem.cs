using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;

namespace VoxelTear.Destruction
{
    /// <summary>
    /// После карвинга пересчитывает нагрузки в закреплённых OVV. Сохраняет смещения между
    /// кадрами, передаёт нагрузку в GPU и отдаёт разрыв шва обычной системе урона.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(VoxelDamageSystem))]
    [UpdateBefore(typeof(VoxelBoundsSyncSystem))]
    public partial struct MacroStressSystem : ISystem
    {
        const int MaxWarmFrames = 16;
        const int MaxCutCellsPerFrame = 256;
        EntityQuery m_Dirty;
        EntityQuery m_Commands;
        int m_Next;

        public void OnCreate(ref SystemState state)
        {
            m_Dirty = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<VoxelVolumeHeader, VoxelStressDirty, VoxelBrickStress>()
                .WithAll<VoxelLocalBounds, LocalTransform, VoxelChangedBrick>()
                .Build(ref state);
            m_Commands = new EntityQueryBuilder(Allocator.Temp).WithAllRW<VoxelDamageCommand>().Build(ref state);
            state.RequireForUpdate<VoxelArenaSingleton>();
            state.RequireForUpdate<VoxelMaterialTable>();
            state.RequireForUpdate(m_Commands);
        }

        public void OnUpdate(ref SystemState state)
        {
            if (m_Dirty.IsEmpty) return;

            var em = state.EntityManager;
            long started = FrameBudgetScheduler.Begin(em, SystemAPI.Time.ElapsedTime);
            em.CompleteAllTrackedJobs(); // читатель общей незащищённой арены (R5)
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;
            var palette = SystemAPI.GetSingleton<VoxelMaterialTable>().Table;
            var commands = em.GetBuffer<VoxelDamageCommand>(m_Commands.GetSingletonEntity());
            using var entities = m_Dirty.ToEntityArray(Allocator.Temp);
            if (entities.Length == 0) return;
            using var nodes = new NativeList<MacroStressNode>(64, Allocator.TempJob);
            using var seams = new NativeList<MacroStressSeam>(64, Allocator.TempJob);

            int remainingCutCells = MaxCutCellsPerFrame;
            // Продолжаем с середины, чтобы один активный OVV не занимал начало очереди каждый кадр.
            int start = m_Next % entities.Length;
            int i = 0;
            for (; i < entities.Length; i++)
            {
                if (i > 0 && FrameBudgetScheduler.Exhausted(started)) break;
                var e = entities[(start + i) % entities.Length];
                bool again = Process(em, e, arena, palette, nodes, seams, commands, ref remainingCutCells);
                em.SetComponentEnabled<VoxelStressDirty>(e, again);
            }
            m_Next = (start + i) % entities.Length;
        }

        static bool Process(EntityManager em, Entity entity, in VoxelArena arena,
                            BlobAssetReference<VoxelMaterialTableBlob> palette,
                            NativeList<MacroStressNode> nodes, NativeList<MacroStressSeam> seams,
                            DynamicBuffer<VoxelDamageCommand> commands, ref int remainingCuts)
        {
            var header = em.GetComponentData<VoxelVolumeHeader>(entity);
            var history = em.GetBuffer<VoxelBrickStress>(entity);
            if (!header.HasFlag(VoxelVolumeFlags.IsAnchored) ||
                header.HasFlag(VoxelVolumeFlags.IsStaticTerrain) ||
                header.HasFlag(VoxelVolumeFlags.NoCollider) || header.ActiveVoxelCount == 0)
            {
                if (!history.IsEmpty)
                {
                    history.Clear();
                    em.GetBuffer<VoxelChangedBrick>(entity).Clear();
                    em.SetComponentEnabled<VoxelGpuDirty>(entity, true);
                }
                return false;
            }

            var transform = em.GetComponentData<LocalTransform>(entity);
            var metricHeader = header;
            metricHeader.VoxelSize *= transform.Scale;
            MacroStressGraph.Build(arena, metricHeader, palette, nodes, seams);
            if (nodes.IsEmpty) return false;

            bool geometryChanged = em.IsComponentEnabled<VoxelColliderDirty>(entity);
            int age = history.IsEmpty || geometryChanged ? 1 : math.min(history[0].Age + 1, MaxWarmFrames);
            using var previousStorage = new NativeArray<VoxelBrickStress>(nodes.Length, Allocator.Temp);
            using var displacementStorage = new NativeArray<float3>(nodes.Length, Allocator.TempJob);
            using var nodeResults = new NativeArray<MacroStressNodeResult>(nodes.Length, Allocator.TempJob);
            using var seamResults = new NativeArray<MacroStressSeamResult>(seams.Length, Allocator.TempJob);
            var previous = previousStorage;
            var displacement = displacementStorage;

            // Узлы и прежний буфер отсортированы по слоту макро-сетки.
            int old = 0;
            for (int i = 0; i < nodes.Length; i++)
            {
                int slot = nodes[i].MacroSlot;
                while (old < history.Length && history[old].MacroSlot < slot) old++;
                if (old == history.Length || history[old].MacroSlot != slot) continue;
                previous[i] = history[old];
                displacement[i] = history[old].Displacement;
            }

            new MacroStressSolverJob
            {
                Nodes = nodes.AsArray(), Seams = seams.AsArray(), Displacements = displacement,
                Gravity = math.mul(math.inverse(transform.Rotation), new float3(0f, -9.81f, 0f)),
                NodeResults = nodeResults, SeamResults = seamResults,
            }.Run();

            var changed = em.GetBuffer<VoxelChangedBrick>(entity);
            bool gpuWasDirty = em.IsComponentEnabled<VoxelGpuDirty>(entity);
            bool fullUpload = gpuWasDirty && changed.IsEmpty;
            bool dirty = false;
            bool unsupported = false;
            float maxChange = 0f, maxDisplacement = 0f;
            using var touched = new NativeHashSet<int>(math.max(16, changed.Length), Allocator.Temp);
            if (!gpuWasDirty) changed.Clear();
            for (int i = 0; i < changed.Length; i++) touched.Add(changed[i].MacroSlot);
            history.ResizeUninitialized(nodes.Length);
            for (int i = 0; i < nodes.Length; i++)
            {
                float ratio = nodeResults[i].PeakRatio;
                unsupported |= !nodeResults[i].Supported;
                maxChange = math.max(maxChange, math.cmax(math.abs(displacement[i] - previous[i].Displacement)));
                maxDisplacement = math.max(maxDisplacement, math.cmax(math.abs(displacement[i])));
                int slot = nodes[i].MacroSlot;
                if (HeatLevel(previous[i].Ratio) != HeatLevel(ratio))
                {
                    dirty = true;
                    if (!fullUpload && touched.Add(slot)) changed.Add(new VoxelChangedBrick { MacroSlot = slot });
                }
                history[i] = new VoxelBrickStress
                {
                    MacroSlot = slot, Ratio = ratio, Displacement = displacement[i],
                    Age = i == 0 ? (ushort)age : (ushort)0,
                };
            }
            if (dirty) em.SetComponentEnabled<VoxelGpuDirty>(entity, true);
            if (unsupported && header.HasFlag(VoxelVolumeFlags.AllowSplitting))
                em.SetComponentEnabled<VoxelIntegrityDirty>(entity, true);

            // Перед разломом проверяем стабилизацию. Высоким колоннам даём несколько кадров
            // (R3); тёплый старт даёт нагрузке дойти до опор без длинного джоба в одном кадре.
            if (age < MaxWarmFrames && maxChange > 1e-5f + 5e-4f * maxDisplacement)
                return true;

            int cut = -1;
            float maxRatio = 0f;
            for (int i = 0; i < seams.Length; i++)
            {
                var result = seamResults[i];
                var seam = seams[i];
                if (result.Overloaded && result.Ratio > maxRatio && (seam.BreakableA | seam.BreakableB) != 0UL)
                {
                    maxRatio = result.Ratio;
                    cut = i;
                }
            }
            if (cut < 0) return false;
            var overloaded = seams[cut];
            if (remainingCuts < overloaded.ContactCount) return true;
            float3 origin = em.GetComponentData<VoxelLocalBounds>(entity).GridOriginOffset;
            remainingCuts -= QueueSeamCut(entity, arena, palette, nodes, overloaded, seamResults[cut],
                commands, transform, origin, header.VoxelSize);
            return false;
        }

        // Квантуем только проверку изменения цвета: в буфере хранится исходный коэффициент.
        static int HeatLevel(float ratio) => (int)math.round(255f * math.saturate(ratio));

        static int QueueSeamCut(Entity entity, in VoxelArena arena, BlobAssetReference<VoxelMaterialTableBlob> palette,
                                NativeList<MacroStressNode> nodes, in MacroStressSeam seam, in MacroStressSeamResult result,
                                DynamicBuffer<VoxelDamageCommand> commands, in LocalTransform transform,
                                float3 origin, float voxelSize)
        {
            var a = nodes[seam.A];
            var b = nodes[seam.B];
            var opposite = VoxelBitMath.Opposite(seam.Face);
            ref var table = ref palette.Value.Materials;
            ref var left = ref arena.Materials(a.BrickHandle);
            ref var right = ref arena.Materials(b.BrickHandle);

            float compression = math.max(0f, -result.NormalForce);
            bool underCompression = result.NormalForce <= 0f;
            float normalRatio = Demand(math.abs(result.NormalForce), underCompression ? seam.CompressionLimit : seam.TensionLimit);
            bool shear = Demand(result.ShearForce, seam.ShearLimit + seam.Friction * compression) > normalRatio;

            int count = 0;
            ulong bits = seam.ContactMask;
            while (bits != 0UL)
            {
                int bit = math.tzcnt(bits);
                bits &= bits - 1UL;
                var localA = MacroStressGraph.FaceCell(seam.Face, bit);
                var localB = MacroStressGraph.FaceCell(opposite, bit);
                var matA = table[left.Get(VoxelBitMath.BitIndex(localA))];
                var matB = table[right.Get(VoxelBitMath.BitIndex(localB))];
                bool breakA = CanCut(matA), breakB = CanCut(matB);
                if (!breakA && !breakB) continue;

                float strengthA = FaceStrength(matA, shear, underCompression);
                float strengthB = FaceStrength(matB, shear, underCompression);
                uint seed = math.hash(new uint3((uint)a.MacroSlot, (uint)b.MacroSlot, (uint)bit));
                // Выбираем более слабую сторону каждого контакта. При равенстве сохраняем
                // якорь; иначе рваная кромка получается детерминированной для этого шва.
                bool cutA = breakA && (!breakB || strengthA < strengthB ||
                    (strengthA == strengthB && (a.Anchored != b.Anchored ? !a.Anchored : (seed & 1u) == 0)));
                int3 voxel = cutA ? (a.Brick << VoxelBitMath.BrickShift) + localA :
                                    (b.Brick << VoxelBitMath.BrickShift) + localB;
                var material = cutA ? matA : matB;
                float3 center = transform.TransformPoint(origin + ((float3)voxel + 0.5f) * voxelSize);
                // OBB меньше ячейки: разрезаем только выбранный воксель, без вторичного взрыва.
                float3 half = new float3(0.33f * voxelSize * transform.Scale);
                float energy = math.min(material.Hardness * 2f, float.MaxValue);
                commands.Add(VoxelDamageCommand.Obb(entity, center, half, transform.Rotation, energy, 0.45f, seed));
                count++;
            }
            return count;
        }

        static float Demand(float load, float limit) =>
            load > 0f ? (limit > 0f ? load / limit : float.MaxValue) : 0f;

        static float FaceStrength(in VoxelMaterialDef material, bool shear, bool compression) =>
            shear ? material.ShearLimit : compression ? material.CompressiveLimit : material.TensileLimit;

        static bool CanCut(in VoxelMaterialDef material) =>
            !material.IsUnbreakable && material.Hardness > 0f && math.isfinite(material.Hardness);
    }
}

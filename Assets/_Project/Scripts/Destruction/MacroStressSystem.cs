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
    /// кадрами. Сканер читает только завершённый снимок; разрыв шва идёт в систему урона.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(VoxelDamageSystem))]
    [UpdateBefore(typeof(VoxelBoundsSyncSystem))]
    public partial struct MacroStressSystem : ISystem, ISystemStartStop
    {
        const int MaxWarmFrames = 16;
        EntityQuery m_Dirty;
        EntityQuery m_Cuts;
        EntityQuery m_Watch;
        EntityTypeHandle m_EntityType;
        ComponentTypeHandle<VoxelVolumeHeader> m_HeaderType;
        ComponentTypeHandle<LocalTransform> m_PoseType;
        ComponentTypeHandle<VoxelStressState> m_InputType;
        BlobAssetReference<VoxelMaterialTableBlob> m_LastPalette;
        int m_Next;
        bool m_RescanInputs;

        public void OnCreate(ref SystemState state)
        {
            m_Dirty = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<VoxelVolumeHeader, VoxelStressDirty, VoxelBrickStress>()
                .WithAll<LocalTransform, VoxelStressState>()
                .Build(ref state);
            m_Watch = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<VoxelVolumeHeader, LocalTransform, VoxelStressState>()
                .WithPresent<VoxelStressDirty>().Build(ref state);
            m_EntityType = state.GetEntityTypeHandle();
            m_HeaderType = state.GetComponentTypeHandle<VoxelVolumeHeader>(true);
            m_PoseType = state.GetComponentTypeHandle<LocalTransform>(true);
            m_InputType = state.GetComponentTypeHandle<VoxelStressState>(true);
            m_Cuts = new EntityQueryBuilder(Allocator.Temp).WithAllRW<VoxelSeamCut>().Build(ref state);
            state.RequireForUpdate<VoxelArenaSingleton>();
            state.RequireForUpdate<VoxelMaterialTable>();
            state.RequireForUpdate(m_Cuts);
        }

        public void OnStartRunning(ref SystemState state) => m_RescanInputs = true;
        public void OnStopRunning(ref SystemState state) { }

        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var palette = SystemAPI.GetSingleton<VoxelMaterialTable>().Table;
            WatchInputs(ref state, em, palette);
            if (m_Dirty.IsEmpty) return;

            long started = FrameBudgetScheduler.Begin(em, SystemAPI.Time.ElapsedTime);
            em.CompleteAllTrackedJobs(); // читатель общей незащищённой арены (R5)
            var arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena;
            var cuts = em.GetBuffer<VoxelSeamCut>(m_Cuts.GetSingletonEntity());
            using var entities = m_Dirty.ToEntityArray(Allocator.Temp);
            if (entities.Length == 0) return;
            using var nodes = new NativeList<MacroStressNode>(64, Allocator.TempJob);
            using var seams = new NativeList<MacroStressSeam>(64, Allocator.TempJob);

            int remainingCutCells = VoxelSeamCut.MaxPendingCells;
            // Repeated producer steps before the consumer are still held to the same bounded queue.
            for (int k = 0; k < cuts.Length; k++) remainingCutCells -= cuts[k].CellCount;
            // Продолжаем с середины, чтобы один активный OVV не занимал начало очереди каждый кадр.
            int start = m_Next % entities.Length;
            int i = 0;
            for (; i < entities.Length; i++)
            {
                if (i > 0 && FrameBudgetScheduler.Exhausted(started)) break;
                var e = entities[(start + i) % entities.Length];
                bool again = Process(em, e, arena, palette, nodes, seams, cuts, ref remainingCutCells);
                em.SetComponentEnabled<VoxelStressDirty>(e, again);
            }
            m_Next = (start + i) % entities.Length;
        }

        void WatchInputs(ref SystemState state, EntityManager em, BlobAssetReference<VoxelMaterialTableBlob> palette)
        {
            // Shape/pose chunk changes are candidates, not proof that this object's load changed.
            // A new table invalidates each previously evaluated object, even when no chunks moved.
            // Entities can advance LastSystemVersion during OnStopRunning without executing this watch.
            // Recheck exact inputs once on resume so an edit at the stop boundary cannot be missed.
            bool fullScan = m_RescanInputs || m_LastPalette != palette;
            m_LastPalette = palette;
            m_RescanInputs = false;
            if (m_Watch.IsEmpty) return;
            m_Watch.CompleteDependency();
            using var chunks = m_Watch.ToArchetypeChunkArray(Allocator.Temp);
            m_EntityType.Update(ref state);
            m_HeaderType.Update(ref state);
            m_PoseType.Update(ref state);
            m_InputType.Update(ref state);
            uint since = state.LastSystemVersion;
            foreach (var chunk in chunks)
            {
                if (!fullScan && !chunk.DidChange(ref m_HeaderType, since) && !chunk.DidChange(ref m_PoseType, since))
                    continue;
                var entities = chunk.GetNativeArray(m_EntityType);
                var headers = chunk.GetNativeArray(ref m_HeaderType);
                var poses = chunk.GetNativeArray(ref m_PoseType);
                var inputs = chunk.GetNativeArray(ref m_InputType);
                for (int j = 0; j < chunk.Count; j++)
                {
                    var e = entities[j];
                    if (em.IsComponentEnabled<VoxelStressDirty>(e)) continue;
                    var before = inputs[j];
                    var header = headers[j];
                    bool stale = VoxelStressInputs.CanStress(header)
                        ? !VoxelStressInputs.Match(before, VoxelStressInputs.Capture(header, poses[j], palette))
                        : before.Evaluated;
                    if (stale) em.SetComponentEnabled<VoxelStressDirty>(e, true);
                }
            }
        }

        static bool Process(EntityManager em, Entity entity, in VoxelArena arena,
                            BlobAssetReference<VoxelMaterialTableBlob> palette,
                            NativeList<MacroStressNode> nodes, NativeList<MacroStressSeam> seams,
                            DynamicBuffer<VoxelSeamCut> cuts, ref int remainingCuts)
        {
            var header = em.GetComponentData<VoxelVolumeHeader>(entity);
            var history = em.GetBuffer<VoxelBrickStress>(entity);
            var beforeInputs = em.GetComponentData<VoxelStressState>(entity);
            if (!VoxelStressInputs.CanStress(header))
            {
                history.Clear();
                if (beforeInputs.Evaluated) em.SetComponentData(entity, default(VoxelStressState));
                return false;
            }

            var transform = em.GetComponentData<LocalTransform>(entity);
            var inputs = VoxelStressInputs.Capture(header, transform, palette);
            bool warm = VoxelStressInputs.Match(beforeInputs, inputs);
            em.SetComponentData(entity, inputs);
            var metricHeader = header;
            metricHeader.VoxelSize = inputs.CellSize;
            MacroStressGraph.Build(arena, metricHeader, palette, nodes, seams);
            if (nodes.IsEmpty)
            {
                history.Clear();
                return false;
            }

            // Collider builds can be deferred. Their dirty flag is not a geometry revision.
            int age = warm && !history.IsEmpty ? math.min(history[0].Age + 1, MaxWarmFrames) : 1;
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
                if (warm && math.all(math.isfinite(previous[i].Displacement)))
                    displacement[i] = previous[i].Displacement;
            }

            new MacroStressSolverJob
            {
                Nodes = nodes.AsArray(), Seams = seams.AsArray(), Displacements = displacement,
                Gravity = inputs.Gravity,
                NodeResults = nodeResults, SeamResults = seamResults,
            }.Run();

            bool unsupported = false;
            float maxChange = 0f, maxDisplacement = 0f;
            history.ResizeUninitialized(nodes.Length);
            for (int i = 0; i < nodes.Length; i++)
            {
                float ratio = nodeResults[i].PeakRatio;
                unsupported |= !nodeResults[i].Supported;
                float3 seed = warm && math.all(math.isfinite(previous[i].Displacement)) ?
                    previous[i].Displacement : float3.zero;
                maxChange = math.max(maxChange, math.cmax(math.abs(displacement[i] - seed)));
                maxDisplacement = math.max(maxDisplacement, math.cmax(math.abs(displacement[i])));
                history[i] = new VoxelBrickStress
                {
                    MacroSlot = nodes[i].MacroSlot, Ratio = ratio, Displacement = displacement[i],
                    Age = i == 0 ? (ushort)age : (ushort)0, Supported = nodeResults[i].Supported,
                };
            }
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
            // Do not stack multiple candidates (old or new) for one entity while its last plan is pending.
            for (int j = 0; j < cuts.Length; j++) if (cuts[j].Target == entity) return true;
            var plan = MakeSeamCut(entity, arena, palette, nodes, seams[cut], seamResults[cut], inputs);
            int count = plan.CellCount;
            if (count == 0) return false;
            if (remainingCuts < count) return true;
            cuts.Add(plan);
            remainingCuts -= count;
            return false;
        }

        static VoxelSeamCut MakeSeamCut(Entity entity, in VoxelArena arena, BlobAssetReference<VoxelMaterialTableBlob> palette,
                                       NativeList<MacroStressNode> nodes, in MacroStressSeam seam,
                                       in MacroStressSeamResult result, in VoxelStressState inputs)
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

            var plan = new VoxelSeamCut
            {
                Target = entity, Inputs = inputs, BrickA = a.Brick, Face = seam.Face,
                ContactMask = seam.ContactMask,
            };
            ulong materialHash = plan.OpenPairHash;
            ulong bits = seam.ContactMask;
            while (bits != 0UL)
            {
                int bit = math.tzcnt(bits);
                bits &= bits - 1UL;
                var localA = MacroStressGraph.FaceCell(seam.Face, bit);
                var localB = MacroStressGraph.FaceCell(opposite, bit);
                byte idA = left.Get(VoxelBitMath.BitIndex(localA));
                byte idB = right.Get(VoxelBitMath.BitIndex(localB));
                materialHash = VoxelSeamCut.AddPair(materialHash, idA, idB);
                var matA = table[idA];
                var matB = table[idB];
                bool breakA = MacroStressGraph.CanCut(matA), breakB = MacroStressGraph.CanCut(matB);
                if (!breakA && !breakB) continue;

                float strengthA = FaceStrength(matA, shear, underCompression);
                float strengthB = FaceStrength(matB, shear, underCompression);
                uint seed = plan.Seed(bit); // fracture choices do not depend on recycled arena slots
                // Выбираем более слабую сторону каждого контакта. При равенстве сохраняем
                // якорь; иначе рваная кромка получается детерминированной для этого шва.
                bool cutA = breakA && (!breakB || strengthA < strengthB ||
                    (strengthA == strengthB && (a.Anchored != b.Anchored ? !a.Anchored : (seed & 1u) == 0)));
                if (cutA) plan.CutA |= 1UL << bit;
                else plan.CutB |= 1UL << bit;
            }
            plan.MaterialPairs = plan.ClosePairHash(materialHash);
            return plan;
        }

        static float Demand(float load, float limit) =>
            load > 0f ? (limit > 0f ? load / limit : float.MaxValue) : 0f;

        static float FaceStrength(in VoxelMaterialDef material, bool shear, bool compression) =>
            shear ? material.ShearLimit : compression ? material.CompressiveLimit : material.TensileLimit;
    }
}

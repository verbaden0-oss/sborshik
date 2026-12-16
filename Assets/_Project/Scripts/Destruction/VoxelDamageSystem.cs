using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.ECS.Components;
using VoxelTear.ECS.Systems;

namespace VoxelTear.Destruction
{
    /// <summary>До одного подтверждённого события на объём за кадр, отдельно от визуального мусора.</summary>
    public struct VoxelSurfaceCue : IBufferElementData
    {
        public byte Material;
        public int Removed;
        public float3 Position;
    }

    /// <summary>Очередь принадлежит миру. Команды одной сущности обрабатываются строго в порядке поступления.</summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(VoxelBoundsSyncSystem))]
    public partial struct VoxelDamageSystem : ISystem
    {
        Entity m_Stream;

        public void OnCreate(ref SystemState state)
        {
            m_Stream = state.EntityManager.CreateSingletonBuffer<VoxelDamageCommand>("VoxelDamage");
            state.EntityManager.AddBuffer<VoxelSeamCut>(m_Stream);
            state.EntityManager.AddBuffer<MicroDebrisSpawn>(m_Stream);
            state.EntityManager.AddBuffer<VoxelSurfaceCue>(m_Stream);
            state.EntityManager.AddComponent<FrameBudgetScheduler>(m_Stream);
            state.RequireForUpdate<VoxelArenaSingleton>();
            state.RequireForUpdate<VoxelMaterialTable>();
        }

        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var commands = em.GetBuffer<VoxelDamageCommand>(m_Stream);
            var cuts = em.GetBuffer<VoxelSeamCut>(m_Stream);
            var debris = em.GetBuffer<MicroDebrisSpawn>(m_Stream);
            debris.Clear();
            em.GetBuffer<VoxelSurfaceCue>(m_Stream).Clear();
            if (commands.IsEmpty && cuts.IsEmpty)
                return;

            // R5: выделение Damage и возврат пустых бриков меняют общие UnsafeList.
            // Писатель один, только после завершения читателей. Без синхронизации арены в пустом кадре.
            em.CompleteAllTrackedJobs();
            // CompleteAllTrackedJobs сбрасывает safety handles ранее взятых буферов.
            commands = em.GetBuffer<VoxelDamageCommand>(m_Stream);
            cuts = em.GetBuffer<VoxelSeamCut>(m_Stream);
            debris = em.GetBuffer<MicroDebrisSpawn>(m_Stream);
            using var touched = new NativeHashSet<int>(64, Allocator.TempJob);
            using var removed = new NativeList<int3>(64, Allocator.TempJob);
            using var remaining = new NativeReference<int>(VoxelSeamCut.MaxPendingCells, Allocator.TempJob);
            new CarveJob
            {
                Commands = commands.AsNativeArray(),
                Cuts = cuts.AsNativeArray(), RemainingCutCells = remaining,
                Arena = SystemAPI.GetSingleton<VoxelArenaSingleton>().Arena,
                Palette = SystemAPI.GetSingleton<VoxelMaterialTable>().Table,
                Debris = debris,
                Cues = em.GetBuffer<VoxelSurfaceCue>(m_Stream),
                Touched = touched,
                Removed = removed,
                Time = (float)SystemAPI.Time.ElapsedTime,
            }.Run();
            commands.Clear();
            cuts.Clear();
        }

        [BurstCompile]
        [WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)]
        partial struct CarveJob : IJobEntity
        {
            [ReadOnly] public NativeArray<VoxelDamageCommand> Commands;
            [ReadOnly] public NativeArray<VoxelSeamCut> Cuts;
            public NativeReference<int> RemainingCutCells;
            public VoxelArena Arena;
            public BlobAssetReference<VoxelMaterialTableBlob> Palette;
            public NativeHashSet<int> Touched;
            public NativeList<int3> Removed;
            public DynamicBuffer<MicroDebrisSpawn> Debris;
            public DynamicBuffer<VoxelSurfaceCue> Cues;
            VoxelSurfaceCue m_Cue;
            public float Time;

            void Execute(Entity e, ref VoxelVolumeHeader h, in VoxelLocalBounds bounds, in LocalTransform transform,
                         EnabledRefRW<VoxelGpuDirty> gpu, EnabledRefRW<VoxelColliderDirty> collider,
                         EnabledRefRW<VoxelIntegrityDirty> integrity, EnabledRefRW<VoxelStressDirty> stress,
                         ref VoxelSplitImpulse impulse, ref DynamicBuffer<VoxelChangedBrick> changes)
            {
                Removed.Clear();
                Touched.Clear();
                m_Cue = default;
                bool changed = false, structural = false;
                int before = h.ActiveVoxelCount;
                bool fullUpload = gpu.ValueRO && changes.IsEmpty;
                for (int i = 0; i < Commands.Length && h.ActiveVoxelCount > 0; i++)
                {
                    var cmd = Commands[i];
                    if (cmd.TargetEntity != Entity.Null && cmd.TargetEntity != e) continue;
                    if (!VoxelFractureMasks.TryCreate(cmd, transform, h, bounds.GridOriginOffset, out var mask)) continue;

                    int3 minBrick = VoxelBitMath.BrickCoord(mask.Min);
                    int3 maxBrick = VoxelBitMath.BrickCoord(mask.Max);
                    for (int bz = minBrick.z; bz <= maxBrick.z; bz++)
                    for (int by = minBrick.y; by <= maxBrick.y; by++)
                    for (int bx = minBrick.x; bx <= maxBrick.x; bx++)
                    {
                        var b = new int3(bx, by, bz);
                        int slot = VoxelBitMath.MacroIndex(h.ArenaMacroOffset, h.BrickDims, b);
                        uint handle = Arena.GetMacroSlot(slot);
                        if (handle == VoxelArena.EmptyHandle) continue;
                        int count = h.ActiveVoxelCount;
                        if (!CarveBrick((int)handle, b, ref h, mask, cmd, transform, bounds.GridOriginOffset))
                            continue;

                        if (h.ActiveVoxelCount < count)
                        {
                            impulse.Center = cmd.WorldPosition;
                            impulse.Strength = math.sqrt(2f * math.min(cmd.Energy, 1e6f)) * math.min(10f, cmd.ImpulseScale);
                        }
                        TouchSlot(slot, gpu.ValueRO, fullUpload, ref changed, ref changes);
                    }
                }

                // Ordinary tools take priority, even when their revision has not yet been published.
                // They only remove solid cells here; wear without a topology change can coexist with a plan.
                if (h.ActiveVoxelCount == before && h.ActiveVoxelCount > 0)
                {
                    for (int i = 0; i < Cuts.Length; i++)
                    {
                        var cut = Cuts[i];
                        if (cut.Target != e || cut.CellCount > RemainingCutCells.Value ||
                            !ValidateCut(cut, h, transform, bounds.GridOriginOffset, out int3 neighbor)) continue;

                        ApplyCut(cut, neighbor, ref h, transform, bounds.GridOriginOffset, ref impulse,
                            gpu.ValueRO, fullUpload, ref changed, ref changes);
                        RemainingCutCells.Value -= cut.CellCount;
                        structural = true;
                        break; // at most one seam per target, even if the queue contains a duplicate
                    }
                }

                if (changed)
                {
                    gpu.ValueRW = true;
                    if (Cues.Length < 64)
                    {
                        m_Cue.Removed = before - h.ActiveVoxelCount;
                        Cues.Add(m_Cue);
                    }
                }
                if (h.ActiveVoxelCount != before)
                {
                    h.AdvanceShapeRevision();
                    stress.ValueRW = true;
                    collider.ValueRW = true;
                    // A broken support requires exact Tier 1 reachability, not just the local cavity shortcut.
                    if (structural || integrity.ValueRO || !h.HasFlag(VoxelVolumeFlags.AllowSplitting) ||
                        !CavityBorderReconnectionJob.Connected(Arena, h, Removed.AsArray()))
                        integrity.ValueRW = true;
                    else
                        impulse = default;
                }
            }

            void TouchSlot(int slot, bool wasDirty, bool fullUpload, ref bool changed, ref DynamicBuffer<VoxelChangedBrick> changes)
            {
                // An emptied brick still needs its macro slot updated on the GPU.
                if (!changed && !fullUpload)
                {
                    if (!wasDirty) changes.Clear();
                    for (int i = 0; i < changes.Length; i++) Touched.Add(changes[i].MacroSlot);
                }
                changed = true;
                if (!fullUpload && Touched.Add(slot)) changes.Add(new VoxelChangedBrick { MacroSlot = slot });
            }

            unsafe bool ValidateCut(in VoxelSeamCut cut, in VoxelVolumeHeader h, in LocalTransform transform,
                                    float3 origin, out int3 neighbor)
            {
                neighbor = default;
                ulong selected = cut.CutA | cut.CutB;
                if (selected == 0 || (selected & ~cut.ContactMask) != 0 || (cut.CutA & cut.CutB) != 0 ||
                    (cut.Face != BrickFace.PosX && cut.Face != BrickFace.PosY && cut.Face != BrickFace.PosZ) ||
                    !Palette.IsCreated || !VoxelStressInputs.CanStress(h) || !VoxelBitMath.InBounds(cut.BrickA, h.BrickDims) ||
                    !math.all(math.isfinite(origin)) || !math.all(math.isfinite(transform.Position))) return false;

                var current = VoxelStressInputs.Capture(h, transform, Palette);
                if (current.CellSize <= 0f || !VoxelStressInputs.Match(cut.Inputs, current)) return false;
                neighbor = cut.BrickA + VoxelBitMath.FaceNormal(cut.Face);
                if (!VoxelBitMath.InBounds(neighbor, h.BrickDims)) return false;

                uint a = Arena.GetBrickHandle(h.ArenaMacroOffset, h.BrickDims, cut.BrickA);
                uint b = Arena.GetBrickHandle(h.ArenaMacroOffset, h.BrickDims, neighbor);
                if (a == VoxelArena.EmptyHandle || b == VoxelArena.EmptyHandle) return false;
                var opposite = VoxelBitMath.Opposite(cut.Face);
                ulong contact = VoxelBitMath.ExtractFace(Arena.Occupancy((int)a), cut.Face) &
                    VoxelBitMath.ExtractFace(Arena.Occupancy((int)b), opposite);
                if (contact != cut.ContactMask) return false;

                // Inspect every original contact and every selected cell before mutating any geometry.
                ulong hash = cut.OpenPairHash;
                ref var palette = ref Palette.Value.Materials;
                ref var matA = ref Arena.Materials((int)a);
                ref var matB = ref Arena.Materials((int)b);
                while (contact != 0)
                {
                    int bit = math.tzcnt(contact);
                    ulong flag = 1UL << bit;
                    contact &= contact - 1;
                    int3 localA = MacroStressGraph.FaceCell(cut.Face, bit);
                    int3 localB = MacroStressGraph.FaceCell(opposite, bit);
                    byte idA = matA.Get(VoxelBitMath.BitIndex(localA)), idB = matB.Get(VoxelBitMath.BitIndex(localB));
                    if (idA == 0 || idB == 0) return false;
                    hash = VoxelSeamCut.AddPair(hash, idA, idB);
                    if ((selected & flag) == 0) continue;
                    bool onA = (cut.CutA & flag) != 0;
                    int3 grid = VoxelBitMath.BrickSize * (onA ? cut.BrickA : neighbor) + (onA ? localA : localB);
                    if (!VoxelBitMath.InBounds(grid, h.VoxelDims) || !MacroStressGraph.CanCut(palette[onA ? idA : idB]) ||
                        !math.all(math.isfinite(transform.TransformPoint(origin + ((float3)grid + .5f) * h.VoxelSize))))
                        return false;
                }
                return cut.ClosePairHash(hash) == cut.MaterialPairs;
            }

            void ApplyCut(in VoxelSeamCut cut, int3 neighbor, ref VoxelVolumeHeader h, in LocalTransform transform,
                          float3 origin, ref VoxelSplitImpulse impulse, bool wasDirty, bool fullUpload,
                          ref bool changed, ref DynamicBuffer<VoxelChangedBrick> changes)
            {
                ulong bits = cut.CutA | cut.CutB;
                var opposite = VoxelBitMath.Opposite(cut.Face);
                while (bits != 0)
                {
                    int bit = math.tzcnt(bits);
                    bool onA = ((cut.CutA >> bit) & 1) != 0;
                    bits &= bits - 1;
                    int3 brick = onA ? cut.BrickA : neighbor;
                    int3 grid = VoxelBitMath.BrickSize * brick + MacroStressGraph.FaceCell(onA ? cut.Face : opposite, bit);
                    byte id = Arena.GetMaterial(h.ArenaMacroOffset, h.BrickDims, grid);
                    var material = Palette.Value.Materials[id];
                    float3 point = transform.TransformPoint(origin + ((float3)grid + .5f) * h.VoxelSize);
                    var effect = new VoxelDamageCommand
                    {
                        WorldPosition = point, ImpulseScale = .45f, Seed = cut.Seed(bit),
                        Energy = math.min(material.Hardness * 2f, float.MaxValue),
                    };
                    if (m_Cue.Material == 0) m_Cue = new VoxelSurfaceCue { Material = id, Position = point };
                    RemoveCell(grid, ref h, transform, origin, effect, material);
                    impulse.Center = point;
                    impulse.Strength = math.sqrt(2f * math.min(effect.Energy, 1e6f)) * effect.ImpulseScale;
                    TouchSlot(VoxelBitMath.MacroIndex(h.ArenaMacroOffset, h.BrickDims, brick),
                        wasDirty, fullUpload, ref changed, ref changes);
                }
            }

            void RemoveCell(int3 voxel, ref VoxelVolumeHeader h, in LocalTransform transform, float3 origin,
                            in VoxelDamageCommand effect, in VoxelMaterialDef material)
            {
                h.ActiveVoxelCount += Arena.SetVoxel(h.ArenaMacroOffset, h.BrickDims, voxel, VoxelMaterialIds.Air);
                if (Removed.Length <= CavityBorderReconnectionJob.MaxVisited) Removed.Add(voxel);
                if (Debris.Length < MicroDebrisSpawn.MaxCount)
                    Emit(voxel, transform, origin, h.VoxelSize, effect, material);
            }

            unsafe bool CarveBrick(int handle, int3 brick, ref VoxelVolumeHeader h,
                                   in VoxelFractureMasks mask, in VoxelDamageCommand cmd,
                                   in LocalTransform transform, float3 origin)
            {
                int3 first = brick << VoxelBitMath.BrickShift;
                int3 min = math.max(first, mask.Min) - first;
                int3 max = math.min(first + VoxelBitMath.BrickMask, mask.Max) - first;
                ulong column = ((1UL << (max.y - min.y + 1)) - 1UL) << min.y;
                ulong xy = 0UL;
                for (int x = min.x; x <= max.x; x++) xy |= column << (8 * x);

                // Копия 64 байт. Последний SetVoxel может вернуть handle в свободный пул.
                var occupied = Arena.Occupancy(handle);
                bool changed = false;
                for (int z = min.z; z <= max.z; z++)
                {
                    ulong word = occupied.Words[z] & xy;
                    while (word != 0)
                    {
                        int bit = math.tzcnt(word);
                        word &= word - 1;
                        int index = bit + (z << 6);
                        int3 voxel = first + new int3(bit >> 3, bit & 7, z);
                        byte id = Arena.Materials(handle).Get(index);
                        ref var mat = ref Palette.Value.Materials[id];
                        float energy = mask.Energy(voxel, mat);
                        if (!(energy > 0f)) continue;
                        if (m_Cue.Material == 0)
                            m_Cue = new VoxelSurfaceCue { Material = id, Position = cmd.WorldPosition };

                        int previous = Arena.HasDamage(handle) ? Arena.GetOrCreateDamage(handle).Get(index) : 0;
                        // Единица — минимальный ненулевой скол; 255 всегда означает разрушение.
                        int units = energy >= mat.Hardness ? 255 :
                            math.clamp((int)math.floor(255f * (energy / mat.Hardness) + 0.5f), 1, 254);
                        if (previous + units < 255)
                        {
                            Arena.GetOrCreateDamage(handle).Set(index, (byte)(previous + units));
                        }
                        else RemoveCell(voxel, ref h, transform, origin, cmd, mat);
                        changed = true;
                    }
                }
                return changed;
            }

            void Emit(int3 voxel, in LocalTransform transform, float3 origin, float size,
                      in VoxelDamageCommand cmd, in VoxelMaterialDef mat)
            {
                var rng = new Random(math.hash(new uint4((uint3)voxel, cmd.Seed)) | 1u);
                float3 world = transform.TransformPoint(origin + ((float3)voxel + 0.5f) * size);
                float3 outward = math.normalizesafe(world - cmd.WorldPosition, math.up());
                float3 velocity = math.normalizesafe(outward + math.up() * 0.55f + rng.NextFloat3Direction() * 0.65f, math.up());
                var c = mat.Albedo;
                Debris.Add(new MicroDebrisSpawn
                {
                    Position = world, Size = size * transform.Scale,
                    Velocity = velocity * (rng.NextFloat(1.1f, 4.5f) * math.min(cmd.ImpulseScale, 10f)),
                    Color = c.r | ((uint)c.g << 8) | ((uint)c.b << 16) | ((uint)c.a << 24),
                    BirthTime = Time, Lifetime = rng.NextFloat(4f, 7f), Spin = rng.NextFloat2(-8f, 8f)
                });
            }
        }
    }
}

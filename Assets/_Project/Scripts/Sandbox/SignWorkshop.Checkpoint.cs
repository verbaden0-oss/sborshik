using System;
using Unity.Entities;
using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.Destruction;
using VoxelTear.ECS;
using VoxelTear.ECS.Components;
using VoxelTear.Gameplay;

namespace VoxelTear.Sandbox
{
    public sealed partial class SignWorkshop
    {
        /// <summary>The safe handoff excludes active tools/queues and never serializes an ECS identity.</summary>
        internal SignCheckpoint CreateCheckpoint()
        {
            if (!Ready || Held() != Entity.Null) return null;
            var em = EM;
            em.CompleteAllTrackedJobs();
            if (em.GetBuffer<PlacedCharge>(m_PlayerEntity).Length != 0) return null;
            using var queued = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelDamageCommand>());
            if (!queued.IsEmpty && !queued.GetSingletonBuffer<VoxelDamageCommand>(true).IsEmpty) return null;
            using var seams = em.CreateEntityQuery(ComponentType.ReadOnly<VoxelSeamCut>());
            if (!seams.IsEmpty && !seams.GetSingletonBuffer<VoxelSeamCut>(true).IsEmpty) return null;

            var parts = new byte[SignCheckpoint.PartCount][];
            var arena = VoxelVolumeFactory.GetArena(em);
            byte seated = 0;

            if (!Capture(SignCheckpointPart.Tray, Tray) || !Capture(SignCheckpointPart.Cover, Cover) ||
                !Capture(SignCheckpointPart.GateLatch, WideGate) || !Capture(SignCheckpointPart.GateBody, m_GateBody))
                return null;
            for (int slot = 0; slot < SignPattern.Count; slot++)
            {
                if (Seated(slot)) seated |= (byte)(1 << slot);
                if (!Capture(SignCheckpoint.Section(slot), m_Sections[slot])) return null;
            }

            var candidate = new SignCheckpoint(Guid.NewGuid(), AttemptKey, AttemptId, m_Separated, Unlocked, GateOpen,
                seated, m_Replacements, parts);
            return candidate.Valid ? candidate : null;

            bool Capture(SignCheckpointPart part, Entity entity)
            {
                if (!em.HasComponent<VoxelVolumeHeader>(entity)) return true;
                var header = em.GetComponentData<VoxelVolumeHeader>(entity);
                if (header.ActiveVoxelCount <= 0) return true;
                var dims = SignCheckpoint.Dimensions(part);
                if (math.any(header.VoxelDims != dims)) return false;
                var bytes = new byte[2 * dims.x * dims.y * dims.z];
                for (int z = 0; z < dims.z; z++)
                for (int y = 0; y < dims.y; y++)
                for (int x = 0; x < dims.x; x++)
                {
                    var cell = new int3(x, y, z);
                    byte mat = arena.GetMaterial(header.ArenaMacroOffset, header.BrickDims, cell);
                    if (mat == 0) continue;
                    int index = SignCheckpoint.Index(dims, cell);
                    bytes[index] = mat;
                    uint brick = CheckpointBrickHandle(arena, header, cell);
                    if (brick != VoxelArena.EmptyHandle && arena.HasDamage((int)brick))
                        bytes[index + 1] = arena.GetOrCreateDamage((int)brick).Get(CellBit(cell));
                }
                parts[(int)part] = bytes;
                return true;
            }
        }

        void Restore(SignCheckpoint checkpoint)
        {
            if (!checkpoint.Valid || checkpoint.Terminal) throw new ArgumentException("Недействительная контрольная точка.");
            BuildRoom();
            m_Separated = checkpoint.Separated;
            m_Seated = checkpoint.SeatedMask;
            m_Replacements = checkpoint.ReplacementMask;
            Unlocked = checkpoint.Unlocked;
            GateOpen = checkpoint.GateOpen;

            m_GateBody = SetVolume(checkpoint, SignCheckpointPart.GateBody, m_GateBody);
            WideGate = SetVolume(checkpoint, SignCheckpointPart.GateLatch, WideGate);
            if (checkpoint.Has(SignCheckpointPart.Cover))
                Cover = RestorePart(checkpoint, SignCheckpointPart.Cover,
                    WorkshopContent.CheckpointVolume(SignCheckpointPart.Cover).Position, Fixed | VoxelVolumeFlags.NoCollider, false);

            if (!m_Separated && checkpoint.Has(SignCheckpointPart.Tray))
                Tray = RestorePart(checkpoint, SignCheckpointPart.Tray, m_Seated == 7 ? TrayDockPoint : StoragePoint,
                    !Unlocked || m_Seated == 7 ? Fixed : Mobile, true);

            if (m_Separated)
                for (int slot = 0; slot < SignPattern.Count; slot++)
                {
                    var part = SignCheckpoint.Section(slot);
                    if (!checkpoint.Has(part)) continue;
                    bool seated = (m_Seated & (1 << slot)) != 0;
                    m_Sections[slot] = RestorePart(checkpoint, part, seated ? DockPoint(slot) : Shelf(slot),
                        seated ? Fixed : Mobile, true);
                }
        }

        float3 Shelf(int slot) => WorkshopContent.CheckpointVolume(SignCheckpoint.Section(slot)).Position;

        Entity RestorePart(SignCheckpoint checkpoint, SignCheckpointPart part, float3 position, VoxelVolumeFlags flags, bool portable)
        {
            int slot = (int)part - (int)SignCheckpointPart.Section1;
            bool replacement = (uint)slot < SignPattern.Count && (checkpoint.ReplacementMask & (1 << slot)) != 0;
            var spec = replacement ? WorkshopContent.Replacement(slot) : WorkshopContent.CheckpointVolume(part);
            spec.Position = position;
            spec.Flags = flags;
            var e = Add(spec, populate: false);
            if (portable) EM.AddComponent<UprightCarry>(e);
            return SetVolume(checkpoint, part, e);
        }

        Entity SetVolume(SignCheckpoint checkpoint, SignCheckpointPart part, Entity entity)
        {
            if (!checkpoint.Has(part))
            {
                Destroy(entity);
                return Entity.Null;
            }
            var em = EM;
            var writer = VoxelVolumeFactory.BeginWrite(em, entity);
            var arena = VoxelVolumeFactory.GetArena(em);
            var h = em.GetComponentData<VoxelVolumeHeader>(entity);
            var d = h.VoxelDims;
            for (int z = 0; z < d.z; z++)
            for (int y = 0; y < d.y; y++)
            for (int x = 0; x < d.x; x++)
            {
                var cell = new int3(x, y, z);
                writer.Set(cell, checkpoint.Material(part, cell));
                byte wear = checkpoint.Wear(part, cell);
                if (wear != 0)
                    arena.GetOrCreateDamage((int)CheckpointBrickHandle(arena, h, cell)).Set(CellBit(cell), wear);
            }
            writer.End();
            return entity;
        }

        static uint CheckpointBrickHandle(VoxelArena arena, VoxelVolumeHeader header, int3 cell) =>
            arena.GetMacroSlot(VoxelBitMath.MacroIndex(header.ArenaMacroOffset, header.BrickDims, cell >> 3));

        static int CellBit(int3 cell) => VoxelBitMath.BitIndex(cell.x & 7, cell.y & 7, cell.z & 7);
    }
}

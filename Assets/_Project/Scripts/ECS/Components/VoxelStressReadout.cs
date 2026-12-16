using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.Core;

namespace VoxelTear.ECS.Components
{
    public enum VoxelStressStatus : byte { None, Awaiting, Unsupported, Current }

    /// <summary>A live query for the HUD and heatmap, not a cache of yesterday's macro slot.</summary>
    public static class VoxelStressReadout
    {
        // A supported brick can legitimately be 0%. An absent, unready or ungrounded brick is not green.
        public const float NoHeat = -1f;

        public static VoxelStressStatus Read(EntityManager em, in VoxelArena arena,
            BlobAssetReference<VoxelMaterialTableBlob> palette, Entity entity, int3 cell, out float ratio)
        {
            ratio = 0f;
            if (!arena.IsCreated || !em.HasComponent<VoxelVolumeHeader>(entity)) return VoxelStressStatus.None;
            var h = em.GetComponentData<VoxelVolumeHeader>(entity);
            int3 brick = cell >> VoxelBitMath.BrickShift;
            if (h.ActiveVoxelCount <= 0 || !VoxelBitMath.InBounds(cell, h.VoxelDims) ||
                !VoxelBitMath.InBounds(brick, h.BrickDims))
                return VoxelStressStatus.None;
            int slot = VoxelBitMath.MacroIndex(h.ArenaMacroOffset, h.BrickDims, brick);
            if ((uint)slot >= (uint)arena.MacroLength) return VoxelStressStatus.None;
            uint handle = arena.GetMacroSlot(slot);
            if (handle >= (uint)arena.BrickPoolLength || !arena.Occupancy((int)handle).GetBit(VoxelBitMath.LocalCoord(cell)))
                return VoxelStressStatus.None;
            if (!VoxelStressInputs.CanStress(h) || !em.HasComponent<LocalTransform>(entity) ||
                !em.HasComponent<VoxelStressState>(entity) || !em.HasBuffer<VoxelBrickStress>(entity) ||
                !em.HasComponent<VoxelStressDirty>(entity))
                return VoxelStressStatus.Unsupported;

            var status = VolumeStatus(h, em.GetComponentData<LocalTransform>(entity), palette,
                em.GetComponentData<VoxelStressState>(entity), em.IsComponentEnabled<VoxelStressDirty>(entity));
            if (status != VoxelStressStatus.Current) return status;

            var bricks = em.GetBuffer<VoxelBrickStress>(entity, true);
            int low = 0, high = bricks.Length - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                var b = bricks[mid];
                if (b.MacroSlot < slot) low = mid + 1;
                else if (b.MacroSlot > slot) high = mid - 1;
                else if (HasReading(b)) { ratio = b.Ratio; return VoxelStressStatus.Current; }
                else return VoxelStressStatus.Unsupported;
            }
            return VoxelStressStatus.Unsupported;
        }

        public static VoxelStressStatus VolumeStatus(in VoxelVolumeHeader h, in LocalTransform pose,
            BlobAssetReference<VoxelMaterialTableBlob> palette, in VoxelStressState inputs, bool calculating)
        {
            if (!VoxelStressInputs.CanStress(h)) return VoxelStressStatus.Unsupported;
            if (!palette.IsCreated) return VoxelStressStatus.Awaiting;
            var now = VoxelStressInputs.Capture(h, pose, palette);
            if (!(now.CellSize > 0f) || !math.any(now.Gravity != 0f)) return VoxelStressStatus.Unsupported;
            return !calculating && VoxelStressInputs.Match(inputs, now)
                ? VoxelStressStatus.Current : VoxelStressStatus.Awaiting;
        }

        public static bool HasReading(in VoxelBrickStress b) => b.Supported && b.Ratio >= 0f && math.isfinite(b.Ratio);
    }

    public static class VoxelStressInputs
    {
        public static bool CanStress(in VoxelVolumeHeader h) =>
            h.ActiveVoxelCount > 0 && h.HasFlag(VoxelVolumeFlags.IsAnchored) &&
            !h.HasFlag(VoxelVolumeFlags.IsStaticTerrain | VoxelVolumeFlags.NoCollider);

        public static VoxelStressState Capture(in VoxelVolumeHeader h, in LocalTransform t,
                                              BlobAssetReference<VoxelMaterialTableBlob> palette)
        {
            float size = h.VoxelSize * t.Scale;
            var gravity = math.mul(math.inverse(t.Rotation), new float3(0f, -9.81f, 0f));
            return new VoxelStressState
            {
                ShapeRevision = h.ShapeRevision, AnchorRevision = h.AnchorRevision, MacroOffset = h.ArenaMacroOffset,
                BrickDims = h.BrickDims, VoxelDims = h.VoxelDims,
                CellSize = size > 0f && math.isfinite(size) ? size : 0f,
                Gravity = math.all(math.isfinite(gravity)) ? gravity : float3.zero,
                Palette = palette, Flags = h.Flags, Evaluated = true,
            };
        }

        public static bool Match(in VoxelStressState a, in VoxelStressState b) =>
            a.Evaluated && b.Evaluated && a.ShapeRevision == b.ShapeRevision && a.AnchorRevision == b.AnchorRevision &&
            a.MacroOffset == b.MacroOffset && math.all(a.BrickDims == b.BrickDims) && math.all(a.VoxelDims == b.VoxelDims) &&
            a.CellSize == b.CellSize && a.Palette == b.Palette && a.Flags == b.Flags &&
            math.cmax(math.abs(a.Gravity - b.Gravity)) <= 1e-5f;
    }
}

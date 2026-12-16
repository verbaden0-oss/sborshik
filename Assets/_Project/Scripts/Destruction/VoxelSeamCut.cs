using Unity.Entities;
using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.Destruction
{
    /// <summary>
    /// One candidate macro seam. Coordinates are local to the target's voxel grid; no entity index alone,
    /// world-space brush, or arena handle outlives the graph snapshot that proposed this cut.
    /// </summary>
    [InternalBufferCapacity(0)]
    public struct VoxelSeamCut : IBufferElementData
    {
        public const int MaxCellsPerSeam = 64;
        public const int MaxPendingCells = 256;
        public Entity Target;
        public VoxelStressState Inputs;
        public int3 BrickA;
        public BrickFace Face;
        public ulong ContactMask, CutA, CutB, MaterialPairs;
        public int CellCount => math.countbits(CutA | CutB);

        internal ulong OpenPairHash => 14695981039346656037UL ^ ((ulong)Seed(0) << 32) ^ ContactMask;
        internal ulong ClosePairHash(ulong hash) =>
            unchecked(((hash ^ CutA) * 1099511628211UL ^ CutB) * 1099511628211UL);
        internal static ulong AddPair(ulong hash, byte a, byte b) =>
            unchecked(((hash ^ a) * 1099511628211UL ^ b) * 1099511628211UL);

        internal uint Seed(int faceBit) => math.hash(new uint4((uint3)BrickA, ((uint)Face << 6) | (uint)faceBit));
    }

}

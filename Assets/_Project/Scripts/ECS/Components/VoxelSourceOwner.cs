using Unity.Entities;

namespace VoxelTear.ECS.Components
{
    /// <summary>Loading entity of an imported volume. Inherited by fragments, independent of transform parenting.</summary>
    public struct VoxelSourceOwner : IComponentData
    {
        public Entity Owner;
    }
}

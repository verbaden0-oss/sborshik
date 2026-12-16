using Unity.Entities;
using Unity.Mathematics;

namespace VoxelTear.Destruction
{
    public enum DamageBrushShape : byte { Sphere, Obb, RayCone }

    /// <summary>
    /// Одно воздействие в мировых координатах. Добавлять в буфер-синглтон мира до VoxelDamageSystem.
    /// TargetEntity == Entity.Null затрагивает все пересекающиеся OVV. Длины в метрах, энергия в Дж.
    /// </summary>
    [InternalBufferCapacity(0)]
    public struct VoxelDamageCommand : IBufferElementData
    {
        public Entity TargetEntity;
        public DamageBrushShape Shape;
        public float3 WorldPosition; // центр сферы/OBB или вершина конуса
        public float3 Direction;     // ось конуса, а для остальных кистей — направление воздействия
        public float Radius;         // для конуса — радиус основания
        public float Length;
        public float3 HalfExtents;
        public quaternion Rotation;
        public float Energy;
        public float ImpulseScale;
        public uint Seed;

        public static VoxelDamageCommand Sphere(Entity target, float3 center, float radius, float energy,
                                                 float impulseScale = 1f, uint seed = 0) =>
            new VoxelDamageCommand
            {
                TargetEntity = target, Shape = DamageBrushShape.Sphere, WorldPosition = center,
                Radius = radius, Energy = energy, ImpulseScale = impulseScale, Seed = seed
            };

        public static VoxelDamageCommand Obb(Entity target, float3 center, float3 halfExtents, quaternion rotation,
                                              float energy, float impulseScale = 1f, uint seed = 0) =>
            new VoxelDamageCommand
            {
                TargetEntity = target, Shape = DamageBrushShape.Obb, WorldPosition = center,
                HalfExtents = halfExtents, Rotation = rotation, Energy = energy, ImpulseScale = impulseScale, Seed = seed
            };

        public static VoxelDamageCommand Cone(Entity target, float3 tip, float3 direction, float length, float radius,
                                               float energy, float impulseScale = 1f, uint seed = 0) =>
            new VoxelDamageCommand
            {
                TargetEntity = target, Shape = DamageBrushShape.RayCone, WorldPosition = tip,
                Direction = direction, Length = length, Radius = radius, Energy = energy,
                ImpulseScale = impulseScale, Seed = seed
            };

        public bool IsValid
        {
            get
            {
                if (!math.all(math.isfinite(WorldPosition)) || !math.all(math.isfinite(Direction)) ||
                    !math.isfinite(Energy) || Energy <= 0f || !math.isfinite(ImpulseScale) || ImpulseScale < 0f)
                    return false;
                switch (Shape)
                {
                    case DamageBrushShape.Sphere:
                        return math.isfinite(Radius) && Radius > 0f;
                    case DamageBrushShape.Obb:
                        float norm = math.lengthsq(Rotation.value);
                        return math.all(math.isfinite(HalfExtents)) && math.all(HalfExtents > 0f)
                            && math.isfinite(norm) && norm > 1e-12f;
                    case DamageBrushShape.RayCone:
                        float lengthSq = math.lengthsq(Direction);
                        return math.isfinite(Radius) && Radius > 0f && math.isfinite(Length) && Length > 0f
                            && math.isfinite(lengthSq) && lengthSq > 1e-12f;
                    default:
                        return false;
                }
            }
        }
    }
}

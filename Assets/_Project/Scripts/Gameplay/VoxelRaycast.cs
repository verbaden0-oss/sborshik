using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.Gameplay
{
    public struct VoxelRayHit
    {
        public Entity Entity;
        public float Distance;
        public float3 Point, Center, Normal;
        public int3 Cell;
        public byte Material;
    }

    /// <summary>Точный DDA по вокселям OVV независимо от огрубления физических коллайдеров.</summary>
    public static class VoxelRaycast
    {
        public static bool Trace(in VoxelArena arena, Entity entity, in VoxelVolumeHeader h,
                                 in LocalTransform t, float3 gridOrigin, float3 eye, float3 direction,
                                 ref VoxelRayHit closest)
        {
            float size = h.VoxelSize * t.Scale;
            if (size <= 0f || h.ActiveVoxelCount == 0 || closest.Distance <= 0f ||
                math.lengthsq(direction) < 1e-12f) return false;
            direction = math.normalize(direction);
            float3 ro = (t.InverseTransformPoint(eye) - gridOrigin) / h.VoxelSize;
            float3 rd = t.InverseTransformDirection(direction) / size;
            float enter = 0, leave = closest.Distance;
            int axis = 0;
            for (int k = 0; k < 3; k++)
            {
                if (math.abs(rd[k]) < 1e-7f)
                {
                    if (ro[k] < 0 || ro[k] >= h.VoxelDims[k]) return false;
                    continue;
                }
                float a = -ro[k] / rd[k], b = (h.VoxelDims[k] - ro[k]) / rd[k];
                float near = math.min(a, b);
                if (near >= enter) { axis = k; enter = near; }
                leave = math.min(leave, math.max(a, b));
                if (leave <= enter) return false;
            }
            int3 step = math.select(new int3(-1), new int3(1), rd >= 0);
            int3 cell = math.clamp((int3)math.floor(ro + rd * (enter + size * 1e-4f)), 0, h.VoxelDims - 1);
            float3 stride = math.rcp(math.max(math.abs(rd), 1e-12f));
            float3 boundary = (float3)cell + math.select(0f, 1f, rd >= 0);
            float3 next = math.select((boundary - ro) * (float3)step * stride, new float3(float.MaxValue),
                                     math.abs(rd) < 1e-7f);
            for (int i = 0; i < math.csum(h.VoxelDims) + 1 && enter < leave; i++)
            {
                if (!VoxelBitMath.InBounds(cell, h.VoxelDims)) break;
                byte material = arena.GetMaterial(h.ArenaMacroOffset, h.BrickDims, cell);
                if (material != 0)
                {
                    float3 normal = 0;
                    normal[axis] = -step[axis];
                    closest = new VoxelRayHit
                    {
                        Entity = entity, Distance = enter, Cell = cell, Material = material,
                        Point = eye + direction * enter,
                        Center = t.TransformPoint(gridOrigin + ((float3)cell + 0.5f) * h.VoxelSize),
                        Normal = math.rotate(t.Rotation, normal)
                    };
                    return true;
                }
                axis = next.x <= next.y && next.x <= next.z ? 0 : next.y <= next.z ? 1 : 2;
                enter = next[axis];
                bool3 advance = next <= enter;
                cell += math.select(int3.zero, step, advance);
                next += math.select(float3.zero, stride, advance);
            }
            return false;
        }
    }
}

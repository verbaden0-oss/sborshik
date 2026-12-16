using Unity.Mathematics;
using Unity.Transforms;
using VoxelTear.Core;
using VoxelTear.ECS.Components;

namespace VoxelTear.Destruction
{
    /// <summary>Кисть в единицах вокселя. Масштаб и поворот вычисляются один раз на пару кисть × OVV.</summary>
    internal struct VoxelFractureMasks
    {
        public int3 Min, Max; // включительно
        public float3 Center;
        DamageBrushShape m_Shape;
        float m_Energy, m_Radius, m_Length;
        float3 m_Direction, m_Extents, m_SeedOffset;
        quaternion m_GridToBox;
        uint m_Seed;
        int m_Grain, m_Normal;

        public static bool TryCreate(in VoxelDamageCommand cmd, in LocalTransform t, in VoxelVolumeHeader h,
                                     float3 gridOrigin, out VoxelFractureMasks mask)
        {
            mask = default;
            float size = h.VoxelSize * t.Scale;
            if (!cmd.IsValid || !math.isfinite(size) || size <= 0f)
                return false;

            float3 center = (t.InverseTransformPoint(cmd.WorldPosition) - gridOrigin) / h.VoxelSize;
            float3 axis = math.normalizesafe(t.InverseTransformDirection(cmd.Direction));
            mask.Center = center;
            mask.m_Direction = axis;
            mask.m_Shape = cmd.Shape;
            mask.m_Energy = cmd.Energy;
            mask.m_Seed = cmd.Seed;
            mask.m_SeedOffset = (float3)(math.hashwide(new uint3(cmd.Seed, 31, 73)) & 1023u);
            int3 d = h.VoxelDims;
            mask.m_Grain = d.x >= math.max(d.y, d.z) ? 0 : d.y >= d.z ? 1 : 2;
            mask.m_Normal = d.z <= math.min(d.x, d.y) ? 2 : d.x <= d.y ? 0 : 1;
            // При точном попадании DDA передаёт нормаль конкретного стекла внутри составного OVV.
            if (math.lengthsq(axis) > 0.5f)
            {
                var a = math.abs(axis);
                mask.m_Normal = a.x >= math.max(a.y, a.z) ? 0 : a.y >= a.z ? 1 : 2;
            }

            float3 lo, hi;
            if (cmd.Shape == DamageBrushShape.Obb)
            {
                mask.m_Extents = cmd.HalfExtents / size;
                quaternion box = math.mul(math.inverse(t.Rotation), math.normalize(cmd.Rotation));
                mask.m_GridToBox = math.inverse(box);
                var basis = new float3x3(box);
                float3 extent = math.abs(basis.c0) * mask.m_Extents.x + math.abs(basis.c1) * mask.m_Extents.y
                              + math.abs(basis.c2) * mask.m_Extents.z;
                lo = center - extent;
                hi = center + extent;
            }
            else if (cmd.Shape == DamageBrushShape.RayCone)
            {
                mask.m_Radius = cmd.Radius / size;
                mask.m_Length = cmd.Length / size;
                float3 end = center + axis * mask.m_Length;
                float3 extent = mask.m_Radius * math.sqrt(math.max(0f, 1f - axis * axis));
                lo = math.min(center, end - extent);
                hi = math.max(center, end + extent);
            }
            else
            {
                mask.m_Radius = cmd.Radius / size;
                // 2.5R вдоль любой оси у дерева и 1.8R в плоскости стекла.
                lo = center - 2.5f * mask.m_Radius;
                hi = center + 2.5f * mask.m_Radius;
            }

            // До первого bounds sync tight AABB пуст. Логические границы всегда корректны.
            if (!math.all(math.isfinite(lo)) || !math.all(math.isfinite(hi)) ||
                math.any(hi < 0f) || math.any(lo >= d))
                return false;
            mask.Min = (int3)math.floor(math.max(0f, lo));
            mask.Max = math.min(d - 1, (int3)math.floor(math.min((float3)d, hi)));
            return true;
        }

        public float Energy(int3 voxel, in VoxelMaterialDef mat)
        {
            if (mat.IsUnbreakable || !math.isfinite(mat.Hardness) || mat.Hardness <= 0f)
                return 0f;
            float3 delta = (float3)voxel + 0.5f - Center;
            float multiplier = 1f;
            if (mat.FractureMode == VoxelFractureMode.Splinter)
            {
                int grain = (mat.Flags & VoxelMaterialFlags.GrainX) != 0 ? 0 :
                            (mat.Flags & VoxelMaterialFlags.GrainY) != 0 ? 1 :
                            (mat.Flags & VoxelMaterialFlags.GrainZ) != 0 ? 2 : m_Grain;
                int3 stripe = voxel;
                stripe[grain] = 0;
                multiplier = 0.8f + 0.4f * Unit(math.hash(new uint4((uint3)stripe, m_Seed)));
                if (m_Shape == DamageBrushShape.Sphere)
                    delta[grain] *= 0.4f;
            }

            // Для OBB и конечного конуса строго соблюдаем заданные границы.
            float falloff;
            if (m_Shape == DamageBrushShape.Obb)
            {
                float d = math.cmax(math.abs(math.mul(m_GridToBox, delta)) / m_Extents);
                falloff = 1f - d * d;
            }
            else if (m_Shape == DamageBrushShape.RayCone)
            {
                float depth = math.dot(delta, m_Direction);
                if (depth < 0f || depth >= m_Length) return 0f;
                float t = depth / m_Length;
                float r = math.max(m_Radius * t, 1e-5f);
                falloff = (1f - t * t) * (1f - math.lengthsq(delta - m_Direction * depth) / (r * r));
            }
            else
            {
                if (mat.FractureMode == VoxelFractureMode.BrittleShatter && m_Energy >= mat.Hardness)
                    return OnGlassCrack(delta) ? m_Energy : 0f;
                falloff = 1f - math.lengthsq(delta) / (m_Radius * m_Radius);
            }
            if (!(falloff > 0f)) return 0f;

            if (mat.FractureMode == VoxelFractureMode.Crumble)
            {
                // F1 3D Worley, привязка к решётке OVV: узор не «плывёт» при вращении тела.
                float f1 = noise.cellular((float3)voxel * 0.38f + m_SeedOffset).x;
                multiplier = 0.65f + 0.70f * math.saturate(f1);
            }
            return m_Energy * falloff * multiplier;
        }

        bool OnGlassCrack(float3 delta)
        {
            float depth = delta[m_Normal];
            float radiusSq = m_Radius * m_Radius - depth * depth;
            if (radiusSq <= 0f) return false;
            float2 p = m_Normal == 2 ? delta.xy : m_Normal == 0 ? delta.yz : delta.xz;
            float d2 = math.lengthsq(p);
            if (d2 <= 0.35f * 0.35f * radiusSq) return true;
            if (d2 > 1.8f * 1.8f * radiusSq) return false;

            int rays = 6 + (int)(math.hash(new uint2(m_Seed, 1)) % 5u);
            float step = 2f * math.PI / rays;
            float phase = Unit(math.hash(new uint2(m_Seed, 2))) * step;
            for (int i = 0; i < rays; i++)
            {
                float jitter = (Unit(math.hash(new uint2(m_Seed, (uint)i + 3u))) - 0.5f) * 0.45f;
                math.sincos(phase + (i + jitter) * step, out float s, out float c);
                // По одному ближайшему центру ячейки на шаг вдоль ведущей оси луча.
                float w = 0.5f * math.max(math.abs(s), math.abs(c));
                float cross = p.x * s - p.y * c;
                if (cross >= -w && cross < w && p.x * c + p.y * s >= 0f) return true;
            }
            return false;
        }

        static float Unit(uint hash) => (hash >> 8) * (1f / 16777216f);
    }
}

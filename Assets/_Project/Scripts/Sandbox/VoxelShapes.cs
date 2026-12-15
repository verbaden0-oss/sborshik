using Unity.Mathematics;
using VoxelTear.Core;
using VoxelTear.ECS;

namespace VoxelTear.Sandbox
{
    /// <summary>Процедурные тестовые формы (для стенда рендера и полигона).</summary>
    public static class VoxelShapes
    {
        public enum Kind { HollowBoxWithWindows, PerforatedSphereShell, Cross, Wall }

        public static void Build(ref VoxelVolumeWriter w, Kind kind, byte material, ref Random rng)
        {
            switch (kind)
            {
                case Kind.HollowBoxWithWindows:  HollowBoxWithWindows(ref w, material, ref rng); break;
                case Kind.PerforatedSphereShell: PerforatedSphereShell(ref w, material, ref rng); break;
                case Kind.Cross:                 Cross(ref w, material); break;
                default:                         WallWithHoles(ref w, material, ref rng); break;
            }
        }

        /// <summary>Полый куб со стенками в 2 вокселя и сквозными окнами на каждой грани.</summary>
        static void HollowBoxWithWindows(ref VoxelVolumeWriter w, byte material, ref Random rng)
        {
            int3 d = w.VoxelDims;
            w.FillBox(int3.zero, d, material);
            w.FillBox(new int3(2), d - 2, VoxelMaterialIds.Air);

            int windows = rng.NextInt(1, 4);
            for (int i = 0; i < windows; i++)
            {
                int size = rng.NextInt(3, math.max(4, d.x / 3));
                int u = rng.NextInt(3, math.max(4, d.x - size - 3));
                int v = rng.NextInt(3, math.max(4, d.y - size - 3));
                // Сквозное окно через две противоположные грани (свет проходит насквозь)
                w.FillBox(new int3(u, v, 0), new int3(u + size, v + size, d.z), VoxelMaterialIds.Air);
                w.FillBox(new int3(0, v, u), new int3(d.x, v + size, u + size), VoxelMaterialIds.Air);
            }
        }

        /// <summary>Сферическая оболочка с цилиндрическими сквозными отверстиями.</summary>
        static void PerforatedSphereShell(ref VoxelVolumeWriter w, byte material, ref Random rng)
        {
            int3 d = w.VoxelDims;
            float3 c = (float3)d * 0.5f;
            float rOuter = math.cmin((float3)d) * 0.5f - 0.5f;
            float rInner = rOuter - 2.5f;

            int holeCount = rng.NextInt(2, 5);
            var holeAxes = new float3[holeCount];
            for (int i = 0; i < holeCount; i++)
                holeAxes[i] = rng.NextFloat3Direction();
            float holeRadius = rOuter * 0.35f;

            for (int z = 0; z < d.z; z++)
            for (int y = 0; y < d.y; y++)
            for (int x = 0; x < d.x; x++)
            {
                float3 p = new float3(x, y, z) + 0.5f - c;
                float r = math.length(p);
                if (r > rOuter || r < rInner)
                    continue;

                bool inHole = false;
                for (int i = 0; i < holeCount && !inHole; i++)
                {
                    float along = math.dot(p, holeAxes[i]);
                    inHole = math.lengthsq(p - along * holeAxes[i]) < holeRadius * holeRadius;
                }
                if (!inHole)
                    w.Set(new int3(x, y, z), material);
            }
        }

        /// <summary>Объёмный крест из трёх брусьев (проверка самозатенения и AO в углах).</summary>
        static void Cross(ref VoxelVolumeWriter w, byte material)
        {
            int3 d = w.VoxelDims;
            int3 c = d / 2;
            int t = math.max(2, d.x / 6);
            w.FillBox(new int3(0, c.y - t, c.z - t), new int3(d.x, c.y + t, c.z + t), material);
            w.FillBox(new int3(c.x - t, 0, c.z - t), new int3(c.x + t, d.y, c.z + t), material);
            w.FillBox(new int3(c.x - t, c.y - t, 0), new int3(c.x + t, c.y + t, d.z), material);
        }

        /// <summary>Толстая стена с россыпью сквозных отверстий (как после дробовика).</summary>
        static void WallWithHoles(ref VoxelVolumeWriter w, byte material, ref Random rng)
        {
            int3 d = w.VoxelDims;
            int thickness = math.max(3, d.z / 5);
            int z0 = (d.z - thickness) / 2;
            w.FillBox(new int3(0, 0, z0), new int3(d.x, d.y, z0 + thickness), material);

            int holes = rng.NextInt(4, 12);
            for (int i = 0; i < holes; i++)
            {
                int2 center = rng.NextInt2(new int2(2), d.xy - 2);
                int radius = rng.NextInt(1, 4);
                for (int y = center.y - radius; y <= center.y + radius; y++)
                for (int x = center.x - radius; x <= center.x + radius; x++)
                {
                    if (math.lengthsq(new int2(x, y) - center) > radius * radius)
                        continue;
                    for (int z = z0; z < z0 + thickness; z++)
                        w.Set(new int3(x, y, z), VoxelMaterialIds.Air);
                }
            }
        }
    }
}

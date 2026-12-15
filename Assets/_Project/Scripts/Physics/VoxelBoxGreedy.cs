using Unity.Collections;
using Unity.Mathematics;
using VoxelTear.Core;

namespace VoxelTear.Physics
{
    /// <summary>Прямоугольный блок вокселей [Min, Min + Size) в координатах сетки.</summary>
    public struct VoxelBox
    {
        public int3 Min;
        public int3 Size;

        public int Volume => Size.x * Size.y * Size.z;
    }

    /// <summary>
    /// 3D Box-Greedy Merging (Docs/04, §1): разбиение твёрдых вокселей на минимальный (жадно) набор
    /// непересекающихся параллелепипедов. Работает по плотной байтовой сетке с раскладкой
    /// index = y + dims.y * (x + dims.x * z) — колонки Y непрерывны в памяти, как в бриках.
    /// Все методы Burst-совместимы.
    /// </summary>
    public static class VoxelBoxGreedy
    {
        public static int Index(int x, int y, int z, int3 dims) => y + dims.y * (x + dims.x * z);

        /// <summary>Распаковывает объём из арены в плотную сетку (1 = твёрдый). dense.Length == dims.x*y*z.</summary>
        public static unsafe void BuildDense(in VoxelArena arena, int macroOffset, int3 brickDims, int3 dims,
                                             NativeArray<byte> dense)
        {
            for (int i = 0; i < dense.Length; i++)
                dense[i] = 0;

            for (int bz = 0; bz < brickDims.z; bz++)
            for (int by = 0; by < brickDims.y; by++)
            for (int bx = 0; bx < brickDims.x; bx++)
            {
                var brick = new int3(bx, by, bz);
                uint h = arena.GetBrickHandle(macroOffset, brickDims, brick);
                if (h == VoxelArena.EmptyHandle)
                    continue;

                BrickOccupancy64 occ = arena.Occupancy((int)h);
                int3 origin = brick << VoxelBitMath.BrickShift;
                for (int z = 0; z < 8; z++)
                {
                    ulong word = occ.Words[z];
                    while (word != 0UL)
                    {
                        int bit = math.tzcnt(word);
                        word &= word - 1UL;
                        int3 v = origin + new int3(bit >> 3, bit & 7, z);
                        if (math.all(v < dims))
                            dense[Index(v.x, v.y, v.z, dims)] = 1;
                    }
                }
            }
        }

        /// <summary>Physics LOD 2x2x2: coarse[c] = OR восьми вокселей [2c, 2c + 2). Возвращает размеры грубой сетки.</summary>
        public static int3 CoarsenedDims(int3 dims) => (dims + 1) >> 1;

        public static void Coarsen(NativeArray<byte> fine, int3 dims, NativeArray<byte> coarse)
        {
            int3 cdims = CoarsenedDims(dims);
            for (int i = 0; i < coarse.Length; i++)
                coarse[i] = 0;

            for (int z = 0; z < dims.z; z++)
            for (int x = 0; x < dims.x; x++)
            for (int y = 0; y < dims.y; y++)
            {
                if (fine[Index(x, y, z, dims)] != 0)
                    coarse[Index(x >> 1, y >> 1, z >> 1, cdims)] = 1;
            }
        }

        /// <summary>
        /// Жадное слияние: Y (непрерывный отрезок) -> X (соседние колонки с тем же отрезком) -> Z (тот же прямоугольник).
        /// Сетка grid РАЗРУШАЕТСЯ (покрытые воксели обнуляются). Боксы не пересекаются и покрывают все твёрдые воксели.
        /// </summary>
        public static void Merge(NativeArray<byte> grid, int3 dims, NativeList<VoxelBox> boxes)
        {
            for (int z = 0; z < dims.z; z++)
            for (int x = 0; x < dims.x; x++)
            for (int y = 0; y < dims.y; y++)
            {
                if (grid[Index(x, y, z, dims)] == 0)
                    continue;

                // +Y: непрерывный отрезок колонки
                int y1 = y + 1;
                while (y1 < dims.y && grid[Index(x, y1, z, dims)] != 0)
                    y1++;

                // +X: соседние колонки, где весь отрезок [y, y1) твёрдый
                int x1 = x + 1;
                while (x1 < dims.x && SpanSolid(grid, dims, x1, y, y1, z))
                    x1++;

                // +Z: следующий срез, где весь прямоугольник [x, x1) x [y, y1) твёрдый
                int z1 = z + 1;
                while (z1 < dims.z && RectSolid(grid, dims, x, x1, y, y1, z1))
                    z1++;

                for (int cz = z; cz < z1; cz++)
                for (int cx = x; cx < x1; cx++)
                for (int cy = y; cy < y1; cy++)
                    grid[Index(cx, cy, cz, dims)] = 0;

                boxes.Add(new VoxelBox { Min = new int3(x, y, z), Size = new int3(x1 - x, y1 - y, z1 - z) });
            }
        }

        static bool SpanSolid(NativeArray<byte> grid, int3 dims, int x, int y0, int y1, int z)
        {
            int baseIndex = Index(x, 0, z, dims);
            for (int y = y0; y < y1; y++)
                if (grid[baseIndex + y] == 0)
                    return false;
            return true;
        }

        static bool RectSolid(NativeArray<byte> grid, int3 dims, int x0, int x1, int y0, int y1, int z)
        {
            for (int x = x0; x < x1; x++)
                if (!SpanSolid(grid, dims, x, y0, y1, z))
                    return false;
            return true;
        }
    }
}

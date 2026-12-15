using System.Runtime.CompilerServices;
using Unity.Mathematics;

namespace VoxelTear.Core
{
    /// <summary>Индексы 6 граней брика (совпадают с порядком нормалей ±X, ±Y, ±Z).</summary>
    public enum BrickFace : byte
    {
        NegX = 0,
        PosX = 1,
        NegY = 2,
        PosY = 3,
        NegZ = 4,
        PosZ = 5,
    }

    /// <summary>
    /// Побитовые хелперы брика 8x8x8.
    ///
    /// Раскладка (единая для CPU и GPU): bitIndex = y + (x &lt;&lt; 3) + (z &lt;&lt; 6).
    /// Words[z] — Z-срез 8x8, внутри слова bit = y + (x &lt;&lt; 3): каждый байт — вертикальная колонка Y.
    ///
    /// Раскладка граничного среза 8x8 (ulong, bit = u + (v &lt;&lt; 3)):
    ///   ±X: u = y, v = z      ±Y: u = x, v = z      ±Z: u = y, v = x
    /// Противоположные грани одной оси имеют одинаковую раскладку, поэтому площадь контакта
    /// соседних бриков = countbits(A.Face(Pos) &amp; B.Face(Neg)).
    /// </summary>
    public static class VoxelBitMath
    {
        public const int BrickSize      = 8;
        public const int BrickShift     = 3;
        public const int BrickMask      = 7;
        public const int VoxelsPerBrick = 512;
        public const int WordsPerBrick  = 8;

        /// <summary>Биты y = 0 во всех 8 колонках слова (грань -Y).</summary>
        public const ulong ColumnBottomMask = 0x0101010101010101UL;
        /// <summary>Биты y = 7 во всех 8 колонках слова (грань +Y).</summary>
        public const ulong ColumnTopMask    = 0x8080808080808080UL;
        /// <summary>Запрещает сдвигу +Y (&lt;&lt; 1) перетекать из y = 7 в y = 0 следующей колонки.</summary>
        public const ulong NoCarryUpMask    = 0xFEFEFEFEFEFEFEFEUL;
        /// <summary>Запрещает сдвигу -Y (&gt;&gt; 1) перетекать из y = 0 в y = 7 предыдущей колонки.</summary>
        public const ulong NoCarryDownMask  = 0x7F7F7F7F7F7F7F7FUL;

        /// <summary>Множитель, собирающий биты 0, 8, ..., 56 в старший байт (бит 8k -> бит 56 + k).</summary>
        const ulong GatherColumnBitsMagic = 0x0102040810204080UL;

        // ------------------------------------------------------------ Индексация

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BitIndex(int x, int y, int z) => y + (x << 3) + (z << 6);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BitIndex(int3 v) => v.y + (v.x << 3) + (v.z << 6);

        /// <summary>Бит внутри слова Words[z].</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int LocalBit(int x, int y) => y + (x << 3);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int3 FromBitIndex(int bitIndex) =>
            new int3((bitIndex >> 3) & 7, bitIndex & 7, (bitIndex >> 6) & 7);

        /// <summary>Координата брика для координаты вокселя (корректна и для отрицательных значений).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int3 BrickCoord(int3 voxel) => voxel >> BrickShift;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int3 LocalCoord(int3 voxel) => voxel & BrickMask;

        /// <summary>Индекс в макро-сетке OVV: offset + bx + dims.x * (by + dims.y * bz).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int MacroIndex(int macroOffset, int3 brickDims, int3 brick) =>
            macroOffset + brick.x + brickDims.x * (brick.y + brickDims.y * brick.z);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool InBounds(int3 p, int3 dims) => math.all(p >= 0) && math.all(p < dims);

        // ------------------------------------------------------- Колонки и слова

        /// <summary>Собирает биты y = 0 восьми колонок слова в байт (бит x = колонка x).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong GatherColumnBottoms(ulong word) =>
            ((word & ColumnBottomMask) * GatherColumnBitsMagic) >> 56;

        /// <summary>Собирает биты y = 7 восьми колонок слова в байт (бит x = колонка x).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong GatherColumnTops(ulong word) =>
            (((word >> 7) & ColumnBottomMask) * GatherColumnBitsMagic) >> 56;

        /// <summary>
        /// Замыкание связности по оси Y внутри всех 8 колонок Z-среза: visited растёт вверх/вниз
        /// по твёрдым битам solid до стабилизации (без перетекания между колонками X).
        /// </summary>
        public static ulong ExpandColumnY(ulong visited, ulong solid)
        {
            visited &= solid;
            ulong prev;
            do
            {
                prev = visited;
                ulong up   = (visited << 1) & NoCarryUpMask;
                ulong down = (visited >> 1) & NoCarryDownMask;
                visited |= (up | down) & solid;
            } while (visited != prev);
            return visited;
        }

        /// <summary>Замыкание связности по оси X внутри Z-среза (сдвиг на целую колонку = 8 бит).</summary>
        public static ulong ExpandRowX(ulong visited, ulong solid)
        {
            visited &= solid;
            ulong prev;
            do
            {
                prev = visited;
                visited |= ((visited << 8) | (visited >> 8)) & solid;
            } while (visited != prev);
            return visited;
        }

        // ----------------------------------------------------------- Грани брика

        /// <summary>Граничный 8x8 срез брика в раскладке, описанной в комментарии к классу.</summary>
        /// <remarks>Брик передаётся по значению (64 байта): индексирование fixed-буфера локальной копии не требует pinning.</remarks>
        public static unsafe ulong ExtractFace(BrickOccupancy64 brick, BrickFace face)
        {
            switch (face)
            {
                case BrickFace.NegZ: return brick.Words[0];
                case BrickFace.PosZ: return brick.Words[7];
            }

            ulong slice = 0UL;
            for (int z = 0; z < 8; z++)
            {
                ulong word = brick.Words[z];
                ulong row;
                switch (face)
                {
                    case BrickFace.NegX: row = word & 0xFFUL; break;
                    case BrickFace.PosX: row = word >> 56; break;
                    case BrickFace.NegY: row = GatherColumnBottoms(word); break;
                    default:             row = GatherColumnTops(word); break; // PosY
                }
                slice |= row << (z << 3);
            }
            return slice;
        }

        /// <summary>
        /// AABB твёрдых вокселей внутри брика (локальные координаты 0..7, включительно).
        /// Без перебора вокселей: OR по Z-срезам даёт маску колонок (x, y), OR байтов — маску высот y.
        /// </summary>
        public static unsafe bool TryGetLocalBounds(BrickOccupancy64 brick, out int3 min, out int3 max)
        {
            ulong orZ = 0UL;
            int zMin = 8, zMax = -1;
            for (int z = 0; z < 8; z++)
            {
                ulong w = brick.Words[z];
                if (w == 0UL)
                    continue;
                orZ |= w;
                zMin = math.min(zMin, z);
                zMax = z;
            }

            if (orZ == 0UL)
            {
                min = max = int3.zero;
                return false;
            }

            // Байт x не нулевой <=> в колонке x есть твёрдый воксель
            int xMin = math.tzcnt(orZ) >> 3;
            int xMax = 7 - (math.lzcnt(orZ) >> 3);

            // OR всех 8 байтов -> маска занятых высот y
            ulong yMask = orZ | (orZ >> 32);
            yMask |= yMask >> 16;
            yMask |= yMask >> 8;
            yMask &= 0xFFUL;
            int yMin = math.tzcnt(yMask);
            int yMax = 63 - math.lzcnt(yMask);

            min = new int3(xMin, yMin, zMin);
            max = new int3(xMax, yMax, zMax);
            return true;
        }

        /// <summary>Противоположная грань (NegX &lt;-&gt; PosX и т.д.).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static BrickFace Opposite(BrickFace face) => (BrickFace)((int)face ^ 1);

        /// <summary>Единичный вектор нормали грани.</summary>
        public static int3 FaceNormal(BrickFace face)
        {
            int axis = (int)face >> 1;
            int sign = ((int)face & 1) == 0 ? -1 : 1;
            int3 n = int3.zero;
            n[axis] = sign;
            return n;
        }

        /// <summary>Число соприкасающихся пар твёрдых вокселей на стыке брика a и его соседа b по грани faceOfA.</summary>
        public static int ContactArea(BrickOccupancy64 a, BrickOccupancy64 b, BrickFace faceOfA) =>
            math.countbits(ExtractFace(a, faceOfA) & ExtractFace(b, Opposite(faceOfA)));
    }
}

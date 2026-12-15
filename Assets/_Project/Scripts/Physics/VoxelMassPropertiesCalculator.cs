using Unity.Entities;
using Unity.Mathematics;
using VoxelTear.Core;

namespace VoxelTear.Physics
{
    /// <summary>Масса, центр масс и тензор инерции (относительно центра масс) объёма.</summary>
    public struct VoxelMassResult
    {
        public int VoxelCount;
        public float Mass;                 // кг
        public float3 CenterOfMass;        // локальное пространство OVV (м)
        public float3x3 InertiaAboutCoM;   // кг·м², полный (не на единицу массы)
        public float3 PrincipalMoments;    // кг·м², собственные значения InertiaAboutCoM
        public quaternion PrincipalAxes;   // поворот: столбцы матрицы = главные оси
        public bool HasInfiniteMass;       // в объёме есть бесконечно плотный/якорный материал
    }

    /// <summary>
    /// Точные массовые характеристики по вокселям (Docs/04, §2; теорема Штейнера).
    /// Каждый воксель — куб со стороной s: собственный момент m·s²/6 по любой оси через центр.
    /// </summary>
    public static class VoxelMassPropertiesCalculator
    {
        public static unsafe VoxelMassResult Compute(in VoxelArena arena, int macroOffset, int3 brickDims, float voxelSize,
                                                     float3 gridOrigin, ref BlobArray<VoxelMaterialDef> materials)
        {
            double s = voxelSize;
            double voxelVolume = s * s * s;

            // Суммы: Σm, Σm·p, Σm·p·pᵀ (p — центр вокселя в локальных метрах)
            double mass = 0;
            double3 first = double3.zero;
            double3 diag = double3.zero;      // Σ m·p_i²
            double3 offDiag = double3.zero;   // Σ m·(xy, xz, yz)
            int count = 0;
            bool infinite = false;

            for (int bz = 0; bz < brickDims.z; bz++)
            for (int by = 0; by < brickDims.y; by++)
            for (int bx = 0; bx < brickDims.x; bx++)
            {
                var brick = new int3(bx, by, bz);
                uint h = arena.GetBrickHandle(macroOffset, brickDims, brick);
                if (h == VoxelArena.EmptyHandle)
                    continue;

                BrickOccupancy64 occ = arena.Occupancy((int)h);
                BrickMaterials512 mats = arena.Materials((int)h);
                int3 origin = brick << VoxelBitMath.BrickShift;

                for (int z = 0; z < 8; z++)
                {
                    ulong word = occ.Words[z];
                    while (word != 0UL)
                    {
                        int bit = math.tzcnt(word);
                        word &= word - 1UL;
                        int x = bit >> 3, y = bit & 7;

                        float density = materials[mats.Get(y + (x << 3) + (z << 6))].Density;
                        if (!math.isfinite(density))
                        {
                            infinite = true;
                            continue;
                        }

                        double m = density * voxelVolume;
                        double3 p = (double3)(gridOrigin + ((float3)(origin + new int3(x, y, z)) + 0.5f) * voxelSize);
                        mass += m;
                        first += m * p;
                        diag += m * p * p;
                        offDiag += m * new double3(p.x * p.y, p.x * p.z, p.y * p.z);
                        count++;
                    }
                }
            }

            var result = new VoxelMassResult { VoxelCount = count, Mass = (float)mass, HasInfiniteMass = infinite };
            if (mass <= 0)
            {
                result.PrincipalAxes = quaternion.identity;
                return result;
            }

            double3 c = first / mass;

            // Тензор относительно начала координат, затем перенос в центр масс (Штейнер):
            // I_o = Σ m (|p|² E - p pᵀ) + Σ m s²/6 E;   I_c = I_o - M (|c|² E - c cᵀ)
            double own = mass * s * s / 6.0;
            double ixx = diag.y + diag.z + own - mass * (c.y * c.y + c.z * c.z);
            double iyy = diag.x + diag.z + own - mass * (c.x * c.x + c.z * c.z);
            double izz = diag.x + diag.y + own - mass * (c.x * c.x + c.y * c.y);
            double ixy = -(offDiag.x - mass * c.x * c.y);
            double ixz = -(offDiag.y - mass * c.x * c.z);
            double iyz = -(offDiag.z - mass * c.y * c.z);

            result.CenterOfMass = (float3)c;
            result.InertiaAboutCoM = new float3x3(
                (float)ixx, (float)ixy, (float)ixz,
                (float)ixy, (float)iyy, (float)iyz,
                (float)ixz, (float)iyz, (float)izz);

            DiagonalizeSymmetric(result.InertiaAboutCoM, out result.PrincipalMoments, out float3x3 axes);
            result.PrincipalAxes = math.normalize(new quaternion(axes));
            return result;
        }

        /// <summary>
        /// Циклический метод Якоби для симметричной 3x3: A = R · diag(eigenvalues) · Rᵀ.
        /// Столбцы R — собственные векторы; R приводится к правой тройке (det = +1).
        /// </summary>
        public static void DiagonalizeSymmetric(float3x3 matrix, out float3 eigenvalues, out float3x3 rotation)
        {
            double3x3 a = new double3x3(
                matrix.c0.x, matrix.c1.x, matrix.c2.x,
                matrix.c0.y, matrix.c1.y, matrix.c2.y,
                matrix.c0.z, matrix.c1.z, matrix.c2.z);
            double3x3 v = double3x3.identity;

            for (int sweep = 0; sweep < 16; sweep++)
            {
                double off = a.c1.x * a.c1.x + a.c2.x * a.c2.x + a.c2.y * a.c2.y;
                double scale = a.c0.x * a.c0.x + a.c1.y * a.c1.y + a.c2.z * a.c2.z;
                if (off <= 1e-24 * math.max(scale, 1e-300))
                    break;

                Rotate(ref a, ref v, 0, 1);
                Rotate(ref a, ref v, 0, 2);
                Rotate(ref a, ref v, 1, 2);
            }

            if (math.determinant(v) < 0)
                v.c2 = -v.c2;

            eigenvalues = new float3((float)a.c0.x, (float)a.c1.y, (float)a.c2.z);
            rotation = new float3x3((float3)v.c0, (float3)v.c1, (float3)v.c2);
        }

        // Вращение Якоби, обнуляющее a[p][q] (элементы матрицы адресуются [строка][столбец] = cСТОЛБЕЦ.СТРОКА)
        static void Rotate(ref double3x3 a, ref double3x3 v, int p, int q)
        {
            double apq = Get(a, p, q);
            if (math.abs(apq) < 1e-300)
                return;

            double app = Get(a, p, p);
            double aqq = Get(a, q, q);
            double theta = (aqq - app) / (2.0 * apq);
            double t = math.sign(theta) / (math.abs(theta) + math.sqrt(theta * theta + 1.0));
            if (theta == 0.0) t = 1.0;
            double cs = 1.0 / math.sqrt(t * t + 1.0);
            double sn = t * cs;

            // A' = Jᵀ A J,  V' = V J,  где J — поворот в плоскости (p, q)
            double3x3 j = double3x3.identity;
            Set(ref j, p, p, cs);
            Set(ref j, q, q, cs);
            Set(ref j, p, q, sn);
            Set(ref j, q, p, -sn);

            a = math.mul(math.transpose(j), math.mul(a, j));
            v = math.mul(v, j);

            Set(ref a, p, q, 0.0);
            Set(ref a, q, p, 0.0);
        }

        static double Get(double3x3 m, int row, int col) => m[col][row];

        static void Set(ref double3x3 m, int row, int col, double value)
        {
            double3 column = m[col];
            column[row] = value;
            m[col] = column;
        }
    }
}

// Двухуровневый Amanatides & Woo 3D DDA по глобальным пулам вокселей (Docs/02, §4).
// Не зависит от URP: только буферы, декодирование метаданных OVV, обход и Voxel Edge AO.
// Пространство обхода — сетка вокселей OVV: воксель (x,y,z) занимает [x, x+1) x [y, y+1) x [z, z+1).

#ifndef VOXELTEAR_DDA_TRAVERSAL_INCLUDED
#define VOXELTEAR_DDA_TRAVERSAL_INCLUDED

#define VT_EMPTY_HANDLE      0xFFFFFFFFu
#define VT_MAX_BRICK_STEPS   192   // диагональ сетки до 64 бриков по оси
#define VT_MAX_VOXEL_STEPS   24    // 8+8+8 — максимум вокселей одного брика на луче
#define VT_CELL_BIAS         1e-4  // сдвиг ВДОЛЬ луча при выборе ячейки на границе (вокселей по главной оси)

struct VT_GpuMaterial
{
    uint albedoRGBA;   // r | g << 8 | b << 16 | a << 24 (sRGB)
    uint surfaceBits;  // roughness | metallic << 8 | emissive << 16 | flags << 24
    uint fractureMode;
    uint pad;
};

StructuredBuffer<uint>           _GlobalMacroGridBuffer;
StructuredBuffer<uint2>          _GlobalBrickOccupancyBuffer;
StructuredBuffer<uint>           _GlobalBrickMaterialBuffer;
StructuredBuffer<float>          _GlobalBrickStressBuffer;
StructuredBuffer<VT_GpuMaterial> _GlobalPaletteBuffer;

// ------------------------------------------------------------------ Метаданные OVV

struct VT_Grid
{
    uint  macroOffset;
    int3  brickDims;
    float voxelSize;
    uint  flags;
};

// Формат _OvvGridMeta (точные целые во float, см. OvvGridMetaShaderProp):
//   x = macroOffset, y = dims.x + 1024 * dims.y, z = voxelSize, w = dims.z + 1024 * flags
VT_Grid VT_DecodeGridMeta(float4 meta)
{
    VT_Grid g;
    uint xy = (uint)(meta.y + 0.5);
    uint zf = (uint)(meta.w + 0.5);
    g.macroOffset = (uint)(meta.x + 0.5);
    g.brickDims   = int3(xy & 1023u, xy >> 10, zf & 1023u);
    g.voxelSize   = meta.z;
    g.flags       = zf >> 10;
    return g;
}

// ------------------------------------------------------------------ Доступ к вокселям

uint VT_GetBrickHandle(VT_Grid g, int3 brick)
{
    if (any(brick < 0) || any(brick >= g.brickDims))
        return VT_EMPTY_HANDLE;
    uint idx = g.macroOffset + (uint)brick.x + (uint)g.brickDims.x * ((uint)brick.y + (uint)g.brickDims.y * (uint)brick.z);
    return _GlobalMacroGridBuffer[idx];
}

// Раскладка как на CPU: слово z (uint2 = 64 бита), бит = y + (x << 3)
bool VT_IsSolidInBrick(uint handle, int3 local)
{
    uint2 slice = _GlobalBrickOccupancyBuffer[handle * 8u + (uint)local.z];
    uint bit = (uint)local.y + ((uint)local.x << 3);
    uint word = (bit < 32u) ? slice.x : slice.y;
    return ((word >> (bit & 31u)) & 1u) != 0u;
}

bool VT_IsSolid(VT_Grid g, int3 voxel)
{
    uint h = VT_GetBrickHandle(g, voxel >> 3);
    return h != VT_EMPTY_HANDLE && VT_IsSolidInBrick(h, voxel & 7);
}

uint VT_GetMaterialId(uint handle, int3 local)
{
    uint idx = (uint)local.y + ((uint)local.x << 3) + ((uint)local.z << 6);
    uint word = _GlobalBrickMaterialBuffer[handle * 128u + (idx >> 2)];
    return (word >> ((idx & 3u) << 3)) & 0xFFu;
}

float4 VT_UnpackRGBA8(uint c)
{
    return float4(c & 255u, (c >> 8) & 255u, (c >> 16) & 255u, c >> 24) / 255.0;
}

// ------------------------------------------------------------------ Хелперы DDA

int VT_MinAxis(float3 t)
{
    return (t.x < t.y) ? ((t.x < t.z) ? 0 : 2) : ((t.y < t.z) ? 1 : 2);
}

float3 VT_AxisMask(int axis)
{
    return float3(axis == 0, axis == 1, axis == 2);
}

int VT_MajorAxis(float3 d)
{
    float3 a = abs(d);
    return (a.x >= a.y && a.x >= a.z) ? 0 : ((a.y >= a.z) ? 1 : 2);
}

// Без нулевых компонент: 1/0 = inf даёт NaN при умножении на 0 в слэб-тесте.
float3 VT_SafeDir(float3 d)
{
    float3 s = float3(d.x >= 0.0 ? 1.0 : -1.0, d.y >= 0.0 ? 1.0 : -1.0, d.z >= 0.0 ? 1.0 : -1.0);
    return s * max(abs(d), 1e-8);
}

// Воксель, который луч занимает сразу после параметра t. Точка сдвигается вдоль самого луча
// (а не по осям независимо): иначе на стыке двух граней почти одновременного пересечения
// побочная ось уезжает в соседнюю ячейку и воксель пропускается (найдено фаззингом).
int3 VT_CellAfter(float3 ro, float3 rd, float t)
{
    float eps = VT_CELL_BIAS / max(max(abs(rd.x), abs(rd.y)), abs(rd.z));
    return int3(floor(ro + rd * (t + eps)));
}

// Слэб-тест луча с AABB. enterAxis — ось грани входа.
bool VT_IntersectAABB(float3 ro, float3 invRd, float3 bmin, float3 bmax,
                      out float tEnter, out float tExit, out int enterAxis)
{
    float3 t0 = (bmin - ro) * invRd;
    float3 t1 = (bmax - ro) * invRd;
    float3 tmin = min(t0, t1);
    float3 tmax = max(t0, t1);
    tEnter = max(max(tmin.x, tmin.y), tmin.z);
    tExit  = min(min(tmax.x, tmax.y), tmax.z);
    enterAxis = (tmin.x >= tmin.y && tmin.x >= tmin.z) ? 0 : ((tmin.y >= tmin.z) ? 1 : 2);
    return tExit > max(tEnter, 0.0);
}

// ------------------------------------------------------------------ Трассировка

struct VT_Hit
{
    float t;            // параметр луча в точке входа в воксель (в единицах rd)
    int3  voxel;        // координата вокселя в сетке
    int   axis;         // ось грани попадания
    int3  normal;       // нормаль грани в пространстве сетки (±1 по axis)
    uint  brickHandle;
    uint  materialId;
};

// ro, rd — луч в пространстве сетки (rd не обязан быть нормализован).
// boxMin/boxMax — tight AABB непустых вокселей (в вокселях). [tMin, tMax] — допустимый диапазон t.
bool VT_Trace(VT_Grid g, float3 ro, float3 rd, float3 boxMin, float3 boxMax, float tMin, float tMax, out VT_Hit hit)
{
    hit = (VT_Hit)0;

    rd = VT_SafeDir(rd);
    float3 invRd = 1.0 / rd;
    int3   stepDir = int3(rd.x >= 0.0 ? 1 : -1, rd.y >= 0.0 ? 1 : -1, rd.z >= 0.0 ? 1 : -1);
    float3 stepF = float3(stepDir);
    float3 stepPos = max(stepF, 0.0); // 1 для положительного направления, 0 для отрицательного

    boxMin = max(boxMin, 0.0);
    boxMax = min(boxMax, float3(g.brickDims * 8));

    float tEnter, tExit;
    int axis;
    if (!VT_IntersectAABB(ro, invRd, boxMin, boxMax, tEnter, tExit, axis))
        return false;

    float tCur = max(tEnter, tMin);
    tExit = min(tExit, tMax);
    if (tCur >= tExit)
        return false;
    if (tMin > tEnter)
        axis = VT_MajorAxis(rd); // старт внутри бокса (камера внутри здания): грань входа неизвестна

    // ---- Макро-уровень: брики 8^3
    int3 brick = clamp(VT_CellAfter(ro, rd, tCur) >> 3, 0, g.brickDims - 1);
    float3 tDeltaB = abs(8.0 * invRd);
    float3 tMaxB = ((float3(brick) + stepPos) * 8.0 - ro) * invRd;

    [loop]
    for (int i = 0; i < VT_MAX_BRICK_STEPS; i++)
    {
        uint h = VT_GetBrickHandle(g, brick);
        if (h != VT_EMPTY_HANDLE)
        {
            // ---- Микро-уровень: воксели внутри брика
            int3 base = brick * 8;
            int3 v = clamp(VT_CellAfter(ro, rd, tCur), base, base + 7);
            float3 tMaxV = (float3(v) + stepPos - ro) * invRd;
            float3 tDeltaV = abs(invRd);
            float tV = tCur;
            int vAxis = axis;

            [loop]
            for (int j = 0; j < VT_MAX_VOXEL_STEPS; j++)
            {
                int3 local = v - base;
                if (VT_IsSolidInBrick(h, local))
                {
                    hit.t = tV;
                    hit.voxel = v;
                    hit.axis = vAxis;
                    hit.normal = -stepDir * int3(VT_AxisMask(vAxis));
                    hit.brickHandle = h;
                    hit.materialId = VT_GetMaterialId(h, local);
                    return true;
                }

                int a = VT_MinAxis(tMaxV);
                float3 m = VT_AxisMask(a);
                tV = dot(tMaxV, m);
                if (tV >= tExit)
                    return false;

                v += int3(m) * stepDir;
                tMaxV += m * tDeltaV;
                vAxis = a;

                if (any(v < base) || any(v > base + 7))
                    break; // вышли из брика — продолжаем макро-шагом
            }
        }

        // Пустой брик пропускается целиком одним шагом
        int ab = VT_MinAxis(tMaxB);
        float3 mb = VT_AxisMask(ab);
        tCur = dot(tMaxB, mb);
        if (tCur >= tExit)
            return false;

        brick += int3(mb) * stepDir;
        tMaxB += mb * tDeltaB;
        axis = ab;

        if (any(brick < 0) || any(brick >= g.brickDims))
            return false;
    }

    return false;
}

// ------------------------------------------------------------------ Voxel Edge AO

// Кривая воксельного AO: 0..3 окклюдера в углу грани -> яркость
static const float VT_AO_CURVE[4] = { 1.0, 0.78, 0.58, 0.38 };

float VT_CornerOcclusion(bool side1, bool side2, bool corner)
{
    // Два боковых соседа закрывают угол полностью независимо от углового
    int count = (side1 && side2) ? 3 : (int)side1 + (int)side2 + (int)corner;
    return VT_AO_CURVE[count];
}

// Билинейно интерполированный AO по грани вокселя.
// hitGrid — точка попадания в пространстве сетки (для координат (u, v) на грани).
float VT_VoxelAO(VT_Grid g, VT_Hit hit, float3 hitGrid)
{
    int3 t1 = (hit.axis == 0) ? int3(0, 1, 0) : int3(1, 0, 0);
    int3 t2 = (hit.axis == 2) ? int3(0, 1, 0) : int3(0, 0, 1);
    int3 b = hit.voxel + hit.normal; // слой вокселей перед гранью

    bool sN1 = VT_IsSolid(g, b - t1);
    bool sP1 = VT_IsSolid(g, b + t1);
    bool sN2 = VT_IsSolid(g, b - t2);
    bool sP2 = VT_IsSolid(g, b + t2);
    bool cNN = VT_IsSolid(g, b - t1 - t2);
    bool cPN = VT_IsSolid(g, b + t1 - t2);
    bool cNP = VT_IsSolid(g, b - t1 + t2);
    bool cPP = VT_IsSolid(g, b + t1 + t2);

    float ao00 = VT_CornerOcclusion(sN1, sN2, cNN);
    float ao10 = VT_CornerOcclusion(sP1, sN2, cPN);
    float ao01 = VT_CornerOcclusion(sN1, sP2, cNP);
    float ao11 = VT_CornerOcclusion(sP1, sP2, cPP);

    float3 f = saturate(hitGrid - float3(hit.voxel));
    float2 uv = float2(dot(f, float3(t1)), dot(f, float3(t2)));
    return lerp(lerp(ao00, ao10, uv.x), lerp(ao01, ao11, uv.x), uv.y);
}

#endif // VOXELTEAR_DDA_TRAVERSAL_INCLUDED

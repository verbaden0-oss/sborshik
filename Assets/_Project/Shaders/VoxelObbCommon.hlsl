// Общая часть всех проходов VoxelObbRaymarch.shader: свойства OVV (SRP Batcher + DOTS Instancing),
// вершинный шейдер прокси-куба и трассировка луча из фрагмента в сетку вокселей.
// Подключать ПОСЛЕ Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl.

#ifndef VOXELTEAR_OBB_COMMON_INCLUDED
#define VOXELTEAR_OBB_COMMON_INCLUDED

#include "VoxelDDATraversal.hlsl"

// ------------------------------------------------------------------ Свойства

CBUFFER_START(UnityPerMaterial)
    float4 _OvvGridMeta;
    float4 _OvvTightBoundsMin;   // xyz = MinLocal (м), w = 1 если объём пуст
    float4 _OvvTightBoundsSize;  // xyz = MaxLocal - MinLocal (м)
    float4 _OvvGridOrigin;       // xyz = положение вокселя (0,0,0) в локальном пространстве OVV
    float  _AOStrength;
CBUFFER_END

#ifdef UNITY_DOTS_INSTANCING_ENABLED
    UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
        UNITY_DOTS_INSTANCED_PROP(float4, _OvvGridMeta)
        UNITY_DOTS_INSTANCED_PROP(float4, _OvvTightBoundsMin)
        UNITY_DOTS_INSTANCED_PROP(float4, _OvvTightBoundsSize)
        UNITY_DOTS_INSTANCED_PROP(float4, _OvvGridOrigin)
    UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)

    #define _OvvGridMeta        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _OvvGridMeta)
    #define _OvvTightBoundsMin  UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _OvvTightBoundsMin)
    #define _OvvTightBoundsSize UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _OvvTightBoundsSize)
    #define _OvvGridOrigin      UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _OvvGridOrigin)
#endif

// Камерные проходы пишут консервативную глубину: попадание всегда ближе задней грани прокси-куба,
// поэтому GPU сохраняет ранний тест глубины (риск R1). ShadowCaster пишет обычный SV_Depth:
// shadow bias может сдвинуть глубину дальше грани.
#if defined(UNITY_REVERSED_Z)
    #define VT_CONSERVATIVE_DEPTH SV_DepthGreaterEqual
#else
    #define VT_CONSERVATIVE_DEPTH SV_DepthLessEqual
#endif

// ------------------------------------------------------------------ Вершинный шейдер

struct VT_Attributes
{
    float4 positionOS : POSITION;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct VT_Varyings
{
    float4 positionCS : SV_POSITION;
    float3 positionWS : TEXCOORD0;
    UNITY_VERTEX_INPUT_INSTANCE_ID
    UNITY_VERTEX_OUTPUT_STEREO
};

VT_Varyings VT_ProxyVertex(VT_Attributes input)
{
    VT_Varyings output = (VT_Varyings)0;
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_TRANSFER_INSTANCE_ID(input, output);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

    output.positionWS = TransformObjectToWorld(input.positionOS.xyz);
    output.positionCS = TransformWorldToHClip(output.positionWS);
    return output;
}

// ------------------------------------------------------------------ Лучи

// Луч камеры через фрагмент на задней грани прокси-куба (перспектива и орто).
void VT_GetCameraRay(float3 positionWS, out float3 originWS, out float3 dirWS)
{
    if (unity_OrthoParams.w > 0.5)
    {
        dirWS = -normalize(UNITY_MATRIX_V[2].xyz); // вперёд камеры в мировых координатах
        float3 camPos = GetCameraPositionWS();
        originWS = positionWS - dirWS * dot(positionWS - camPos, dirWS); // точка на плоскости камеры
    }
    else
    {
        originWS = GetCameraPositionWS();
        dirWS = normalize(positionWS - originWS);
    }
}

struct VT_SurfaceHit
{
    float3 positionWS;
    float3 normalWS;
    float3 hitGrid;     // точка попадания в пространстве сетки
    VT_Hit voxel;
    VT_Grid grid;
};

// Трассирует мировой луч (dirWS нормализован, t — метры) в сетку текущего OVV.
// Пространства: мир -> куб (через матрицу инстанса, включая PostTransformMatrix) -> локальное OVV (м) -> сетка.
// Все переходы аффинные с согласованным масштабом направления, поэтому t сохраняется во всех пространствах.
bool VT_TraceWorldRay(float3 originWS, float3 dirWS, float tMin, out VT_SurfaceHit surf)
{
    surf = (VT_SurfaceHit)0;

    float4 boundsMin = _OvvTightBoundsMin;
    if (boundsMin.w > 0.5)
        return false; // пустой объём

    VT_Grid g = VT_DecodeGridMeta(_OvvGridMeta);
    float3 bmin = boundsMin.xyz;
    float3 bsize = _OvvTightBoundsSize.xyz;
    float3 gridOrigin = _OvvGridOrigin.xyz;
    float invVoxel = 1.0 / g.voxelSize;

    float3 roCube = TransformWorldToObject(originWS);
    float3 rdCube = TransformWorldToObjectDir(dirWS, false);

    float3 roGrid = (bmin + (roCube + 0.5) * bsize - gridOrigin) * invVoxel;
    float3 rdGrid = rdCube * bsize * invVoxel;
    float3 boxMinGrid = (bmin - gridOrigin) * invVoxel;
    float3 boxMaxGrid = (bmin + bsize - gridOrigin) * invVoxel;

    VT_Hit hit;
    if (!VT_Trace(g, roGrid, rdGrid, boxMinGrid, boxMaxGrid, tMin, 1e30, hit))
        return false;

    surf.voxel = hit;
    surf.grid = g;
    surf.positionWS = originWS + dirWS * hit.t;
    surf.hitGrid = roGrid + rdGrid * hit.t;
    // Нормаль грани в сетке = нормаль в кубе (оси совпадают); масштаб куба корректно учитывает
    // обратно-транспонированная матрица внутри TransformObjectToWorldNormal.
    surf.normalWS = TransformObjectToWorldNormal(float3(hit.normal));
    return true;
}

float VT_ComputeDeviceDepth(float3 positionWS)
{
    float4 clipPos = TransformWorldToHClip(positionWS);
    float depth = clipPos.z / clipPos.w;
#if !defined(UNITY_REVERSED_Z)
    depth = depth * 0.5 + 0.5; // OpenGL-подобные API: [-1, 1] -> [0, 1]
#endif
    return depth;
}

#endif // VOXELTEAR_OBB_COMMON_INCLUDED

// Гибридный рендер OVV: прокси-куб (Cull Front) + 2-уровневый 3D DDA по GPU-пулам вокселей (Docs/02).
// Все OVV используют один материал; Entities Graphics (BatchRendererGroup) сводит их в 1–2 draw call'а,
// параметры конкретного объёма приходят через DOTS Instancing (_OvvGridMeta, _OvvTightBounds*, _OvvGridOrigin).

Shader "VoxelTear/VoxelObbRaymarch"
{
    Properties
    {
        // Заполняются per-entity через [MaterialProperty]; значения материала — только запасные.
        [HideInInspector] _OvvGridMeta ("Grid Meta", Vector) = (0, 1025, 0.1, 1)
        [HideInInspector] _OvvTightBoundsMin ("Tight Bounds Min", Vector) = (0, 0, 0, 1)
        [HideInInspector] _OvvTightBoundsSize ("Tight Bounds Size", Vector) = (0, 0, 0, 0)
        [HideInInspector] _OvvGridOrigin ("Grid Origin", Vector) = (0, 0, 0, 0)
        _AOStrength ("Voxel AO Strength", Range(0, 1)) = 1
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry"
        }

        // ================================================================ Forward
        Pass
        {
            Name "UniversalForward"
            Tags { "LightMode" = "UniversalForward" }

            Cull Front
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VT_ProxyVertex
            #pragma fragment Frag

            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"

            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fog
            #pragma multi_compile_fragment _ _STRESS_DEBUG_ON

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "VoxelObbCommon.hlsl"

            StructuredBuffer<uint> _GlobalBrickDamageBuffer;

            half3 StressHeat(float s)
            {
                // зелёный -> жёлтый -> красный (s = доля от предела прочности шва)
                s = saturate(s);
                return (s < 0.5) ? lerp(half3(0.1, 0.85, 0.2), half3(1.0, 0.9, 0.1), s * 2.0)
                                 : lerp(half3(1.0, 0.9, 0.1), half3(1.0, 0.08, 0.05), s * 2.0 - 1.0);
            }

            // Декор в локальной сетке: рисунок не скользит при повороте или переносе детали.
            float TileNoise(float2 p)
            {
                float3 q = frac(float3(p.xyx) * float3(0.1031, 0.11369, 0.13787));
                q += dot(q, q.yzx + 19.19);
                return frac((q.x + q.y) * q.z);
            }

            half3 SurfaceDetail(VT_SurfaceHit h, half3 albedo)
            {
                uint id = h.voxel.materialId;
                float3 n = abs(float3(h.voxel.normal));
                float2 uv = n.y > 0.5 ? h.hitGrid.xz : (n.x > 0.5 ? h.hitGrid.zy : h.hitGrid.xy);
                float2 footprint = max(0.001, fwidth(uv));
                float visible = saturate(1.0 - 1.3 * max(footprint.x, footprint.y));

                if (id == 4u)
                {
                    float row = floor(uv.y * 0.5);
                    float2 tile = float2(uv.x * 0.25 + frac(row * 0.5), uv.y * 0.5);
                    float2 edge = (0.5 - abs(frac(tile) - 0.5)) * float2(4.0, 2.0);
                    float2 joint = 1.0 - smoothstep(0.035 - footprint, 0.035 + footprint, edge);
                    albedo *= 0.82 + 0.39 * TileNoise(floor(tile));
                    albedo = lerp(albedo, half3(0.31, 0.235, 0.175), max(joint.x, joint.y) * visible);
                }
                else if (id == 2u || id == 3u)
                {
                    float strip = uv.y * 0.5;
                    float phase = TileNoise(float2(floor(strip), 1.0)) * 6.283;
                    float grain = sin(uv.y * 14.0 + phase + sin(uv.x * 0.86 + phase));
                    float seam = 1.0 - smoothstep(0.008, 0.022 + 0.4 * footprint.y, 0.5 - abs(frac(strip) - 0.5));
                    albedo *= (0.93 + phase * 0.024) * (1.0 + visible * (grain * 0.055 - seam * 0.32));
                }
                else if (id == 5u)
                {
                    float2 p = uv / 10;
                    float seam = max(abs(frac(p.x) - 0.5), abs(frac(p.y) - 0.5));
                    albedo *= 0.95 + 0.09 * TileNoise(floor(p)) - visible * smoothstep(0.491, 0.499, seam) * 0.23;
                }
                else if (id == 1u)
                {
                    float streak = frac((uv.x - uv.y * 0.53) / 12);
                    albedo *= half3(0.58, 0.88, 1.0) * (0.83 + 0.17 * smoothstep(0.70, 0.74, streak));
                }
                return albedo;
            }

            half4 Frag(VT_Varyings input, out float outDepth : VT_CONSERVATIVE_DEPTH) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                float3 originWS, dirWS;
                VT_GetCameraRay(input.positionWS, originWS, dirWS);

                VT_SurfaceHit surf;
                if (!VT_TraceWorldRay(originWS, dirWS, 0.0, surf))
                {
                    clip(-1);
                    outDepth = 0;
                    return 0;
                }

                VT_GpuMaterial mat = _GlobalPaletteBuffer[surf.voxel.materialId];
                float4 albedoSrgb = VT_UnpackRGBA8(mat.albedoRGBA);
                half3 albedo = SurfaceDetail(surf, FastSRGBToLinear(albedoSrgb.rgb));
                uint3 cell = (uint3)surf.voxel.voxel & 7u;
                uint damageWord = _GlobalBrickDamageBuffer[surf.voxel.brickHandle * 64u + cell.x + 8u * cell.z];
                half damage = ((damageWord >> (cell.y * 4u)) & 15u) / 15.0;
                albedo *= (1.0 - 0.55 * damage);
                half roughness = (mat.surfaceBits & 255u) / 255.0;
                half metallic  = ((mat.surfaceBits >> 8) & 255u) / 255.0;
                half emissive  = ((mat.surfaceBits >> 16) & 255u) / 255.0;

                float ao = lerp(1.0, VT_VoxelAO(surf.grid, surf.voxel, surf.hitGrid), _AOStrength);

                float3 N = normalize(surf.normalWS);
                float3 V = -dirWS;
                Light mainLight = GetMainLight(TransformWorldToShadowCoord(surf.positionWS));
                float3 L = mainLight.direction;
                float3 H = normalize(L + V);

                half NdotL = saturate(dot(N, L));
                half atten = mainLight.shadowAttenuation * mainLight.distanceAttenuation;
                half3 diffuseColor = albedo * (1.0 - metallic);
                half3 specColor = lerp(half3(0.04, 0.04, 0.04), albedo, metallic);

                // Упрощённая модель: Lambert + нормализованный Blinn-Phong (доп. источники света — позже)
                half smoothness = 1.0 - roughness;
                half specPower = exp2(10.0 * smoothness + 1.0);
                half spec = pow(saturate(dot(N, H)), specPower) * (specPower + 8.0) / (8.0 * PI);

                half3 direct = (diffuseColor + specColor * spec) * mainLight.color * NdotL * atten;
                half3 ambient = SampleSH(N) * diffuseColor * ao;
                half3 color = direct * lerp(1.0, ao, 0.5) + ambient + albedo * emissive * 4.0;

            #if defined(_STRESS_DEBUG_ON)
                float stress = _GlobalBrickStressBuffer[surf.voxel.brickHandle];
                if (stress >= 0.0) color = lerp(color * 0.25, StressHeat(stress), 0.75);
            #endif

                float4 clipPos = TransformWorldToHClip(surf.positionWS);
                color = MixFog(color, ComputeFogFactor(clipPos.z));

                outDepth = VT_ComputeDeviceDepth(surf.positionWS);
                return half4(color, 1.0);
            }
            ENDHLSL
        }

        // ================================================================ ShadowCaster
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            Cull Front
            ZWrite On
            ZTest LEqual
            ColorMask 0

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ShadowVert
            #pragma fragment ShadowFrag

            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma multi_compile _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
            #include "VoxelObbCommon.hlsl"

            // Задаются URP при рендере карты теней (как в ShadowCasterPass.hlsl)
            float3 _LightDirection;
            float3 _LightPosition;

            // Отступ старта луча направленного света от задней грани (м); должен превышать габарит OVV.
            #define VT_SHADOW_RAY_BACKOFF 256.0

            VT_Varyings ShadowVert(VT_Attributes input)
            {
                VT_Varyings output = VT_ProxyVertex(input);
                // Shadow pancaking: геометрия ближе ближней плоскости света прижимается к ней
            #if UNITY_REVERSED_Z
                output.positionCS.z = min(output.positionCS.z, UNITY_NEAR_CLIP_VALUE * output.positionCS.w);
            #else
                output.positionCS.z = max(output.positionCS.z, UNITY_NEAR_CLIP_VALUE * output.positionCS.w);
            #endif
                return output;
            }

            float ShadowFrag(VT_Varyings input, out float outDepth : SV_Depth) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);

                float3 originWS, dirWS;
            #if defined(_CASTING_PUNCTUAL_LIGHT_SHADOW)
                originWS = _LightPosition;
                dirWS = normalize(input.positionWS - _LightPosition);
            #else
                dirWS = -_LightDirection; // _LightDirection указывает на источник
                originWS = input.positionWS - dirWS * VT_SHADOW_RAY_BACKOFF;
            #endif

                VT_SurfaceHit surf;
                if (!VT_TraceWorldRay(originWS, dirWS, 0.0, surf))
                {
                    clip(-1);
                    outDepth = 0;
                    return 0;
                }

            #if defined(_CASTING_PUNCTUAL_LIGHT_SHADOW)
                float3 lightDirectionWS = normalize(_LightPosition - surf.positionWS);
            #else
                float3 lightDirectionWS = _LightDirection;
            #endif
                float3 biased = ApplyShadowBias(surf.positionWS, surf.normalWS, lightDirectionWS);
                float4 clipPos = TransformWorldToHClip(biased);
            #if UNITY_REVERSED_Z
                clipPos.z = min(clipPos.z, UNITY_NEAR_CLIP_VALUE * clipPos.w);
            #else
                clipPos.z = max(clipPos.z, UNITY_NEAR_CLIP_VALUE * clipPos.w);
            #endif
                float depth = clipPos.z / clipPos.w;
            #if !defined(UNITY_REVERSED_Z)
                depth = depth * 0.5 + 0.5;
            #endif
                outDepth = depth;
                return 0;
            }
            ENDHLSL
        }

        // ================================================================ DepthOnly
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }

            Cull Front
            ZWrite On
            ZTest LEqual
            ColorMask R

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VT_ProxyVertex
            #pragma fragment DepthFrag

            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "VoxelObbCommon.hlsl"

            half DepthFrag(VT_Varyings input, out float outDepth : VT_CONSERVATIVE_DEPTH) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                float3 originWS, dirWS;
                VT_GetCameraRay(input.positionWS, originWS, dirWS);

                VT_SurfaceHit surf;
                if (!VT_TraceWorldRay(originWS, dirWS, 0.0, surf))
                {
                    clip(-1);
                    outDepth = 0;
                    return 0;
                }

                outDepth = VT_ComputeDeviceDepth(surf.positionWS);
                return outDepth;
            }
            ENDHLSL
        }

        // ================================================================ DepthNormals (SSAO и др.)
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }

            Cull Front
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VT_ProxyVertex
            #pragma fragment DepthNormalsFrag

            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "VoxelObbCommon.hlsl"

            half4 DepthNormalsFrag(VT_Varyings input, out float outDepth : VT_CONSERVATIVE_DEPTH) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                float3 originWS, dirWS;
                VT_GetCameraRay(input.positionWS, originWS, dirWS);

                VT_SurfaceHit surf;
                if (!VT_TraceWorldRay(originWS, dirWS, 0.0, surf))
                {
                    clip(-1);
                    outDepth = 0;
                    return 0;
                }

                outDepth = VT_ComputeDeviceDepth(surf.positionWS);
                float3 normalWS = normalize(surf.normalWS);
            #if defined(_GBUFFER_NORMALS_OCT)
                float2 octNormalWS = PackNormalOctQuadEncode(normalWS);
                float2 remappedOctNormalWS = saturate(octNormalWS * 0.5 + 0.5);
                return half4(PackFloat2To888(remappedOctNormalWS), 0.0);
            #else
                return half4(normalWS, 0.0);
            #endif
            }
            ENDHLSL
        }
    }

    FallBack Off
}

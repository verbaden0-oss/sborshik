Shader "VoxelTear/MicroDebrisInstanced"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" }
        Pass
        {
            Tags { "LightMode"="UniversalForward" }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            struct Particle
            {
                float3 origin; float size;
                float3 velocity; uint tint;
                float birth; float lifetime; float2 spin;
            };
            StructuredBuffer<Particle> _Particles;
            uint _First;
            float _SimTime;

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 world : TEXCOORD0;
                half3 color : TEXCOORD1;
            };

            Varyings Vert(float3 vertex : POSITION, uint id : SV_InstanceID)
            {
                Particle p = _Particles[(_First + id) & 65535u];
                float age = max(0.0, _SimTime - p.birth);
                float scale = p.size * saturate((p.lifetime - age) / 1.25);
                float3 center = p.origin + p.velocity * age;
                center.y -= 4.905 * age * age;

                // Аналитическая баллистика с одним отскоком от плоскости полигона y=0.
                float floorY = 0.5 * p.size;
                float impactSpeed = sqrt(max(0.0, p.velocity.y * p.velocity.y + 19.62 * (p.origin.y - floorY)));
                float impactTime = max(0.0, (p.velocity.y + impactSpeed) / 9.81);
                float after = max(0.0, age - impactTime);
                float bounce = impactSpeed * 0.26;
                float tumble = age;
                if (after > 0.0 && p.origin.y >= floorY)
                {
                    float slide = min(after, 2.0 * bounce / 9.81);
                    center.y = 0.5 * scale + max(0.0, bounce * after - 4.905 * after * after);
                    center.xz = p.origin.xz + p.velocity.xz * (impactTime + 0.4 * slide);
                    tumble = impactTime + slide;
                }

                float2 s, c;
                sincos(p.spin * tumble, s, c);
                vertex.xy = mul(float2x2(c.x, -s.x, s.x, c.x), vertex.xy);
                vertex.yz = mul(float2x2(c.y, -s.y, s.y, c.y), vertex.yz);
                Varyings o;
                o.world = center + vertex * scale;
                o.positionCS = TransformWorldToHClip(o.world);
                o.color = FastSRGBToLinear(float3(p.tint & 255u, (p.tint >> 8u) & 255u, (p.tint >> 16u) & 255u) / 255.0);
                return o;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                half3 normal = normalize(cross(ddy(input.world), ddx(input.world)));
                Light sun = GetMainLight();
                return half4(input.color * (SampleSH(normal) + saturate(dot(normal, sun.direction)) * sun.color), 1.0);
            }
            ENDHLSL
        }
    }
}

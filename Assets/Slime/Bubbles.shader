Shader "Instanced/Bubbles"
{
    Properties
    {
        _Color ("Color", Color) = (1, 1, 1, 1)
        _Size ("Size", Float) = 0.035
    }

    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent+1" "RenderType"="Transparent" }
        Pass
        {
            Cull Off
            ZWrite Off
            ZTest Always // ClipBehindOpaqueScene ignores the shell.
            Blend SrcAlpha OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "SlimeEffectDepth.hlsl"
            #include "SlimeFlight.hlsl"

            // Shared layout with Effects.Bubble and SlimeSurface.compute.
            struct Bubble
            {
                float3 Pos;
                float Radius;
                float3 Vel;
                float LifeTime;
            };
            StructuredBuffer<Bubble> _BubblesBuffer;
            float _Size;
            half4 _Color;

            struct Varyings
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                nointerpolation half emphasis : TEXCOORD1;
            };

            Varyings Vert(uint id : SV_VertexID, uint index : SV_InstanceID)
            {
                Varyings o = (Varyings)0;
                Bubble b = _BubblesBuffer[index];
                // Negative lifetime marks an empty slot on both simulation paths.
                UNITY_BRANCH
                if (b.LifeTime < 0 || b.Radius <= 0)
                {
                    o.pos = float4(2, 2, 2, 1);
                    return o;
                }

                // Stable per-slot variation keeps just a few large bubbles in focus.
                float large = smoothstep(.34, .54, b.Radius);
                float focus = large * smoothstep(.5, .95, frac((index + 1) * .618034));
                float size = _Size * min(b.Radius, .66);
                float3 center = b.Pos * .1;
                center += FlightOffset(center);
                center.y -= .2 * size;
                float2 corner = float2(id == 1 || id == 2 || id == 4, id == 2 || id == 4 || id == 5) * 2 - 1;
                float3 view = TransformWorldToView(center);
                view.xy += corner * (size * lerp(.5, 1.1, focus));
                o.pos = mul(UNITY_MATRIX_P, float4(view, 1));

                // Orient the glint and crescent once per vertex, following the scene light.
                float2 light = TransformWorldToViewDir(_MainLightPosition.xyz).xy;
                float lenSq = dot(light, light);
                light = lenSq > .0001 ? light * rsqrt(lenSq) : float2(0, 1);
                o.uv = float2(dot(corner, float2(light.y, -light.x)), dot(corner, light));
                o.emphasis = .12 + .12 * large + .65 * focus;
                return o;
            }

            half4 Frag(Varyings i) : SV_Target
            {
                // Invariant to light rotation, with less contrast at subpixel sizes.
                float aa = max(.015, .5 * length(ddx(i.uv)));
                ClipBehindOpaqueScene(i.pos);
                half r = length(i.uv);
                half edge = saturate((1 - r) / aa);
                half rim = smoothstep(.79 - aa, .91 + aa, r);
                half arc = smoothstep(.63, .84, dot(i.uv, float2(.92, .39)));
                half crescent = arc * (1 - smoothstep(.04, .12 + aa, abs(r - .84)));
                half glint = 1 - smoothstep(.09, .19 + aa, length(float2(i.uv.x * .62, i.uv.y - .49)));
                half shine = saturate(glint + crescent);
                half3 color = lerp(_Color.rgb * half3(.04, .21, .20), _Color.rgb, rim);
                color = lerp(color, 1.16h, shine);
                half alpha = saturate(.08 + .20 * r + .48 * rim + shine);
                return half4(color, _Color.a * i.emphasis * alpha * edge);
            }
            ENDHLSL
        }
    }
}

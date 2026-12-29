Shader "Hidden/Slime/Transmitted Shadow"
{
    SubShader
    {
        // Opaque depth is available here. Draw before the refractive shell so
        // its opaque colour copy stays clear of the dark rim of the projection.
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent-100" "RenderType"="Transparent" }
        Pass
        {
            // Only shade opaque receivers inside the back faces of each volume.
            Cull Front
            ZTest Greater
            ZWrite Off
            Blend One OneMinusSrcAlpha
            ColorMask RGB

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float2 _Slope;
                float4 _Centers[16], _Radii[16], _Transmission[16];
            CBUFFER_END

            struct Varyings
            {
                float4 cs : SV_POSITION;
                nointerpolation float4 center : TEXCOORD0;
                nointerpolation float4 axes : TEXCOORD1;
                nointerpolation half3 tint : TEXCOORD2;
                nointerpolation float3 radius : TEXCOORD3;
            };

            Varyings Vert(float3 corner : POSITION, uint id : SV_InstanceID)
            {
                Varyings o;
                o.center = _Centers[id];
                o.tint = _Transmission[id].rgb;
                float3 r = _Radii[id].xyz;
                float drop = (.5 - corner.y) * o.center.w;
                float2 stretch = _Slope * r.y;
                float2 side = 2 * corner.xz;
                float2 span = 1.2 * sqrt(r.xz * r.xz + stretch * stretch);
                // The near side also covers the soft contact at the blob's feet.
                float3 world = o.center.xyz;
                world.y -= drop;
                world.xz += side * max(span + side * _Slope * drop, r.xz);
                o.cs = TransformWorldToHClip(world);

                // Normalize the footprint first. In this space projecting the
                // ellipsoid stretches only the axis parallel to the light.
                float2 v = stretch / r.xz;
                float lenSq = dot(v,v);
                float2 along = lenSq > 1e-6 ? v * rsqrt(lenSq) : float2(1,0);
                o.axes.xy = along / r.xz * rsqrt(1 + lenSq);
                o.axes.zw = float2(-along.y, along.x) / r.xz;
                o.radius = r;
                return o;
            }

            half4 Frag(Varyings i) : SV_Target
            {
                float2 uv = GetNormalizedScreenSpaceUV(i.cs);
                float depth = SampleSceneDepth(uv);
                #if !UNITY_REVERSED_Z
                    depth = lerp(UNITY_NEAR_CLIP_VALUE, 1, depth);
                #endif
                float3 world = ComputeWorldSpacePosition(uv, depth, UNITY_MATRIX_I_VP);
                // Derivative orientation depends on the render target. Face the
                // visible surface towards the camera to reject deck undersides.
                float3 n = cross(ddx(world), ddy(world));
                float facing = dot(n, GetWorldSpaceViewDir(world)) < 0 ? -1 : 1;
                float up = facing * n.y * rsqrt(max(dot(n,n), 1e-20));
                float drop = i.center.y - world.y;
                clip(min(min(drop, i.center.w - drop), up - .45));
                float2 feet = (world.xz - i.center.xz) / i.radius.xz;
                float2 d = world.xz - i.center.xz - _Slope * drop;
                float2 p = float2(dot(d, i.axes.xy), dot(d, i.axes.zw));
                float air = max(0, drop - i.radius.y);
                float blur = saturate(air * .9);
                float fade = smoothstep(.45, .8, up) * smoothstep(0, .45 * i.radius.y, drop)
                           * (1 - smoothstep(.05, 4, air));
                float r2 = dot(p,p);
                float mask = 1 - smoothstep(.87 - .38*blur, 1.10 + .30*blur, r2);
                float contact = (1 - smoothstep(.35, 1, dot(feet,feet))) * (1 - smoothstep(.04, .28, air));
                clip(max(mask,contact) - .001);
                // A deck or roof between the light and the receiver already
                // casts a shadow. Do not project caustics through it.
                mask *= MainLightRealtimeShadow(TransformWorldToShadowCoord(world));

                // A cool penumbra, a broad pool of transmitted colour and a
                // narrowing fold of focused light towards the far end.
                float2 q = p - float2(.01, .06);
                float pool = exp2(-5 * dot(q, q * float2(.93, 1.34)));
                float fold = p.x - .665 + 1.52 * p.y * p.y + .19 * p.y;
                float arc = exp2(-400 * fold * fold - 12 * (p.y-.18) * (p.y-.18));
                float streak = p.y - .2 + .3 * p.x + .24 * p.x * p.x;
                float glint = exp2(-185 * streak * streak - 21 * (p.x-.4) * (p.x-.4));
                float light = .88 * pool + (.34 * arc + .21 * glint) * (1 - blur);
                half3 cool = half3(.052, .036, .15);
                half3 transmitted = i.tint * light * (1 - .6 * blur) * mask;
                half alpha = max(.56 * contact, (.86 - .13 * pool) * mask);
                return half4(cool * alpha + transmitted, alpha) * fade;
            }
            ENDHLSL
        }
    }
}

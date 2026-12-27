Shader "Hidden/Slime/Window Blur"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent-200" "RenderType"="Transparent" }
        Pass
        {
            ZWrite Off
            Cull Off
            Blend SrcAlpha OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"

            float _BackgroundBlur;
            struct Varyings
            {
                float4 cs : SV_POSITION;
                float2 local : TEXCOORD0;
            };
            Varyings Vert(float3 pos : POSITION)
            {
                Varyings o;
                o.cs = TransformObjectToHClip(pos);
                o.local = 2 * pos.xy;
                return o;
            }
            half4 Frag(Varyings i) : SV_Target
            {
                float amount = _BackgroundBlur * (1 - smoothstep(.4, .78, length(i.local)));
                clip(amount - .001);
                float2 uv = GetNormalizedScreenSpaceUV(i.cs);
                float2 stepUV = float2(_ScaledScreenParams.y / _ScaledScreenParams.x, 1) * (.026 * amount);
                // Two concentric rings. Sample only the small foreground window.
                static const float2 offsets[12] = {
                    float2(.4,0), float2(-.4,0), float2(0,.4), float2(0,-.4),
                    float2(.92,.38), float2(.38,.92), float2(-.38,.92), float2(-.92,.38),
                    float2(-.92,-.38), float2(-.38,-.92), float2(.38,-.92), float2(.92,-.38)
                };
                half3 sum = 0;
                [unroll] for (int j = 0; j < 12; j++)
                    sum += SampleSceneColor(uv + offsets[j] * stepUV);
                return half4(sum / 12, amount);
            }
            ENDHLSL
        }
    }
}

Shader "Slime/Reaction"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent+12" "RenderType"="Transparent" }
        Pass
        {
            ZWrite Off
            Cull Off
            Blend SrcAlpha OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma target 4.5
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Mote { float3 origin; float born; float3 drift; float life; float4 style; };
            StructuredBuffer<Mote> _Motes;
            float _ReactionTime;
            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                nointerpolation float4 props : TEXCOORD1;
            };

            Varyings Vert(uint id : SV_VertexID, uint index : SV_InstanceID)
            {
                Mote p = _Motes[index];
                float elapsed = max(0, _ReactionTime - p.born);
                float age = saturate(elapsed / p.life);
                float seed = p.style.z;
                uint type = (uint)p.style.x;
                bool steam = type == 0 || type == 3 || type == 5;
                float3 position = p.origin + p.drift * elapsed;
                float2 wave = float2(sin(seed + age * 6), cos(age * 5 + seed));
                position.xz += wave * elapsed * .085;
                if (type == 2 || type == 4) position.y -= .95 * elapsed * elapsed;
                float2 corner = float2(id == 1 || id == 2 || id == 4, id == 2 || id == 4 || id == 5) * 2 - 1;
                float angle = seed + age * (steam ? .94 : 3.5);
                float c = cos(angle), s = sin(angle);
                float2 rotated = mul(float2x2(c,-s,s,c), corner);
                float size = p.style.y * (steam ? .55 + 1.1 * age : .72 + .35 * sin(age * 3.14));
                float3 view = TransformWorldToView(position);
                view.xy += rotated * (.5 * size);
                Varyings o;
                o.positionCS = mul(UNITY_MATRIX_P, float4(view,1));
                o.uv = type == 1 ? rotated : corner;
                o.props = float4(p.style.x, age, seed, p.style.w);
                return o;
            }

            float Hash(float2 p)
            {
                float3 v = frac(p.xyx * float3(.1031,.1030,.0973));
                v += dot(v, v.yzx + 33.33);
                return frac((v.x + v.y) * v.z);
            }

            float Noise(float2 p)
            {
                float2 k = floor(p), f = frac(p);
                f = f * f * (3 - 2 * f);
                return lerp(lerp(Hash(k), Hash(k + float2(1,0)), f.x),
                            lerp(Hash(k + float2(0,1)), Hash(k+1), f.x), f.y);
            }

            half4 Frag(Varyings i) : SV_Target
            {
                uint type = (uint)i.props.x;
                float2 p = i.uv;
                float r = length(p);
                float age = i.props.y, seed = i.props.z;
                float fade = smoothstep(0,.12,age) * (1-smoothstep(.48,1,age)) * i.props.w;
                if (type == 1)
                {
                    // Transparent soap film, a thin edge and a small sky reflection.
                    float aa = max(.055, fwidth(r));
                    float rim = 1 - smoothstep(.04,.08 + aa, abs(r - .74));
                    float shine = 1 - smoothstep(.04,.21 + aa, length(p-float2(-.29,.39)));
                    float sheen = .14 * saturate(1-r*r) + .7 * rim + shine;
                    return half4(half3(.99,.86,.24) + shine + rim * .24, fade * saturate(sheen));
                }
                if (type == 2 || type == 4)
                {
                    float diamond = abs(p.x) + abs(p.y) * .73;
                    float glint = .5 + .5 * sin(age * 15 + seed);
                    float core = 1-smoothstep(.21,.57,diamond);
                    float3 color = type == 2 ? float3(1,.27,.04) : float3(1,.49,.06);
                    if (type == 2)
                    {
                        float beam = saturate(1 - abs(p.x)*8) * saturate(1 - abs(p.y)) +
                                     saturate(1 - abs(p.y)*8) * saturate(1 - abs(p.x));
                        core += beam * glint;
                    }
                    return half4(color + glint * core * float3(1.1,.84,.46),
                        fade * saturate(core + .55 * (1 - smoothstep(.12,.95,r))));
                }
                // Screen-facing wisps. Advect the two noise octaves independently.
                float2 q = p * 1.9 + seed;
                float noise = .66 * Noise(q + float2(.1,-.8) * age)
                            + .34 * Noise(q * 2.13 + float2(.55,.3) * age);
                float density = saturate(1 - r*r*1.35 + (noise - .55) * 1.45);
                float3 tint = type == 0 ? float3(.98,.36,.09) :
                              type == 3 ? float3(.08,.70,1) : float3(1,.96,.58);
                tint = lerp(tint, 1, age * .62 + noise * .18);
                return half4(tint, fade * .48 * density * (1-smoothstep(.68,1,r)));
            }
            ENDHLSL
        }
    }
}

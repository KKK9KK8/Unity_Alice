Shader "Slime/Corrodible Metal"
{
    Properties
    {
        [MainTexture] _BaseMap("Surface", 2D) = "white" {}
        [MainColor] _BaseColor("Tint", Color) = (0.62,0.71,0.78,1)
        _Metallic("Metallic", Range(0,1)) = 0.9
        [Enum(Steel,0,DarkSteel,1,Brass,2,Aluminium,3)] _Alloy("Exposed metal", Float) = 0
        _BrushWear("Brushed wear", Range(0,1)) = 0
        _Anisotropy("Brush anisotropy", Range(0,.9)) = 0
        [HideInInspector] _EtchMap("Local damage", 2D) = "black" {}
        [HideInInspector] _CameraDither("Camera dither", Float) = 0
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="AlphaTest" "RenderType"="TransparentCutout" }
        Cull Off

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

        TEXTURE2D(_BaseMap);
        SAMPLER(sampler_BaseMap);
        TEXTURE2D(_EtchMap);
        SAMPLER(sampler_EtchMap);
        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST, _BaseColor, _EtchCenter, _EtchU, _EtchV, _BrushOrigin;
            float4 _EtchRotation; // Part to world, xyzw. Zero keeps the static material path.
            float _BrushWear, _Anisotropy, _Alloy, _CameraDither;
            float _Metallic, _EtchActive, _EtchStyle, _IsSection;
        CBUFFER_END
        float4 _SlimeCameraReveal; // controlled body in world space, window radius

        struct Varyings
        {
            float4 cs : SV_POSITION;
            float3 ws : TEXCOORD0;
            float3 normal : TEXCOORD1;
            float2 uv : TEXCOORD2;
        };

        Varyings Vert(float3 pos : POSITION, float3 normal : NORMAL, float2 uv : TEXCOORD0)
        {
            Varyings o;
            o.ws = TransformObjectToWorld(pos);
            o.cs = TransformWorldToHClip(o.ws);
            // Interlocking trim and steel can share the same cut plane. Resolve
            // coplanar cuts consistently from either side, without moving the skin.
            float priority = _Alloy == 2 ? 2 : (_Alloy == 1 ? 1 : 0);
            float bias = _IsSection * priority * 0.000001 * saturate(o.cs.w);
            #if UNITY_REVERSED_Z
                o.cs.z += bias;
            #else
                o.cs.z -= bias;
            #endif
            o.normal = TransformObjectToWorldNormal(normal);
            o.uv = _IsSection > 0.5 ? uv : TRANSFORM_TEX(uv, _BaseMap);
            return o;
        }

        float Grain(float3 p)
        {
            p = frac(p * float3(0.1031, 0.1030, 0.0973));
            p += dot(p, p.yzx + 33.33);
            return frac((p.x + p.y) * p.z);
        }

        float Pits(float3 p, out float3 gradient)
        {
            float3 a = floor(p), t = frac(p), f = smoothstep(0, 1, t);
            float4 xy = float4(Grain(a), Grain(a + float3(1,0,0)), Grain(a + float3(0,1,0)), Grain(a + float3(1,1,0)));
            a.z += 1;
            float4 top = float4(Grain(a), Grain(a + float3(1,0,0)), Grain(a + float3(0,1,0)), Grain(a + float3(1,1,0)));
            float4 v = lerp(xy, top, f.z);
            float2 rows = lerp(v.xz, v.yw, f.x);
            float4 dz = top - xy;
            float2 slopes = lerp(dz.xz, dz.yw, f.x);
            gradient = 6 * t * (1 - t) * float3(lerp(v.y - v.x, v.w - v.z, f.y),
                rows.y - rows.x, lerp(slopes.x, slopes.y, f.y));
            return lerp(rows.x, rows.y, f.y);
        }

        float Pits(float3 p)
        {
            float3 unused;
            return Pits(p, unused);
        }

        // The same bilinear contour is traced by EtchedSection. Allow a tiny overlap
        // with the cut walls to cover roundoff in texture filtering and tessellation.
        float3 Etch(float3 ws)
        {
            float3 p = ws - _EtchCenter.xyz;
            float2 uv = float2(dot(p, _EtchU.xyz), dot(p, _EtchV.xyz)) + 0.5;
            float3 damage = SAMPLE_TEXTURE2D(_EtchMap, sampler_EtchMap, uv).rgb;
            float finish = damage.r > 0.001 ? 2 * damage.b / damage.r : _EtchStyle;
            if (_IsSection > 0.5) return float3(1, 0.5, finish);
            clip(0.506 - damage.g);
            return float3(damage.rg, finish);
        }

        // Project the fragment onto the plane through the slime. Only foreground
        // geometry can fade. Both faces and every overlapping layer share one grid.
        void RevealSlime(Varyings i)
        {
            UNITY_BRANCH if (_CameraDither > .5 && _SlimeCameraReveal.w > 0)
            {
                float3 target = TransformWorldToView(_SlimeCameraReveal.xyz);
                float3 surface = TransformWorldToView(i.ws);
                float ahead = surface.z - target.z;
                // The top of a wall beyond the player can be closer in view
                // depth at a downward pitch. Don't cut a crescent above its head.
                float3 toEye = GetCameraPositionWS() - _SlimeCameraReveal.xyz;
                float horizontal = length(toEye.xz);
                float side = dot(i.ws.xz - _SlimeCameraReveal.xz, toEye.xz) / max(.001, horizontal);
                ahead = min(ahead, lerp(side, ahead, smoothstep(1.2, 2.8, abs(toEye.y) / max(.001, horizontal))));
                float2 delta = surface.xy * (target.z / min(surface.z, -.001)) - target.xy;
                float radial = length(delta) / _SlimeCameraReveal.w;
                // The centre is completely clear. Only the transition on the
                // occluder has halftone dots, never a screen over the character.
                float amount = smoothstep(0, .08, ahead) * (1 - smoothstep(.65, 1, radial));
                // Rotate the halftone lattice so that its edge has more than
                // three coverage levels even on a low-resolution game view.
                float pitch = max(4, _ScaledScreenParams.y / 128);
                float2 lattice = float2(i.cs.x + i.cs.y, i.cs.y - i.cs.x) * (.70710678 / pitch);
                float2 dotUV = frac(lattice) - .5;
                clip(lerp(.5, -.035, amount) - dot(dotUV, dotUV));
            }
        }

        half4 DepthCutout(Varyings i) : SV_Target
        {
            RevealSlime(i);
            Etch(i.ws);
            return 0;
        }

        half4 ShadowCutout(Varyings i) : SV_Target
        {
            Etch(i.ws);
            return 0;
        }
        ENDHLSL

        Pass
        {
            Tags { "LightMode"="UniversalForwardOnly" }
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile_fragment _ _SHADOWS_SOFT

            // A part may contain several independently transformed renderers.
            // All surfaces and the generated cut walls share the part frame.
            float3 WorldToMetalDir(float3 v)
            {
                float3 q = _EtchRotation.xyz;
                return v + 2 * cross(q, cross(q, v) - _EtchRotation.w * v);
            }

            float3 MetalToWorldDir(float3 v)
            {
                float3 q = _EtchRotation.xyz;
                return v + 2 * cross(q, cross(q, v) + _EtchRotation.w * v);
            }

            #include "../Slime/BrushedMetal.hlsl"

            // Differentiate the folded steel in part space using the same noise samples.
            // This gives the cut walls and both sides of the skin a common grain field.
            float Damascus(float3 relativeWS, float3 dx, float3 dy, float wear, inout float3 n,
                           out float3 tangent, out float strength)
            {
                float3 u = SafeNormalize(_EtchU.xyz), v = SafeNormalize(_EtchV.xyz);
                float3x3 axes = float3x3(u, v, cross(u, v));
                // The etching axes already rotate with the metal. Keep gradient
                // and normal in world space for the lighting below.
                float3 p = mul(axes, relativeWS);
                const float3 scale = float3(4.8, 7.0, 5.4);
                const float3 bend = float3(1, 0.6, -1);
                const float3 bias = float3(20, 112, 146);
                float3 q = p * scale, dw, df, dd;
                float warp = Pits(q * 0.74, dw);
                float field = Pits(q + bend * warp, df) + 0.16 * Pits(q * 2.7, dd);
                float phase = 1.45 * (86 * field + dot(p, bias));
                float3 slope = df + 0.74 * dot(df, bend) * dw + (0.16 * 2.7) * dd;
                float3 grad = 1.45 * mul(86 * scale * slope + bias, axes);

                // Fade each harmonic before it folds back into the visible range.
                // Alternating heights keep the wider folds legible at a distance.
                float width = length(float2(dot(dx, grad), dot(dy, grad)));
                float4 resolved = 1 - smoothstep(1.0, 3.05, width * float4(1, 2, 4, 8));
                float s, c;
                sincos(phase, s, c);
                float ridge = 2 * c * c - 1;
                float vein = 2 * ridge * ridge - 1;
                float thread = 2 * vein * vein - 1;
                // Nested fine ridges survive close inspection. Keep the unresolved
                // steel grey at grazing angles instead of turning it black or white.
                float layer = 0.29 + dot(resolved, float4(0.06 * c, 0.21 * ridge,
                    0.13 * vein, 0.10 * thread));

                float3 along = cross(n, grad);
                float lengthSq = dot(along, along);
                tangent = lengthSq > 1e-8 ? normalize(along) :
                    SafeNormalize(cross(n, abs(n.y) > .9 ? float3(1,0,0) : float3(0,1,0)));
                strength = wear * resolved.x * saturate(lengthSq * 0.0004);
                float relief = 2 * s * c * (0.06 * resolved.y + 0.07 * ridge * resolved.z
                    + 0.09 * ridge * vein * resolved.w);
                n = normalize(n + strength * relief * cross(tangent, n));
                return saturate(layer);
            }

            half4 Frag(Varyings i, FRONT_FACE_TYPE face : FRONT_FACE_SEMANTIC) : SV_Target
            {
                RevealSlime(i);
                float3 damage = Etch(i.ws);
                float3 base = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv).rgb * _BaseColor.rgb;
                float3 relativeWS = i.ws - _EtchCenter.xyz;
                float3 dx = ddx(relativeWS), dy = ddy(relativeWS);
                float3 local = relativeWS;
                UNITY_BRANCH if (any(_EtchRotation)) local = WorldToMetalDir(relativeWS);
                float3 n = normalize(i.normal) * IS_FRONT_VFACE(face, 1, -1);
                float3 tangent = 0;
                float layer = 0, acid = 0, etched = 0;
                float3 alloy = base, intactColor = base;
                float metal = _Metallic;
                float wear = 0;
                float3 reaction = 0;
                float3 sheen = 1;
                float copper = 0;
                UNITY_BRANCH if (damage.r > 0)
                {
                    float fine = Grain(floor(local * 335));
                    if (damage.b >= 0.5 && damage.b < 1.5)
                        fine = lerp(fine, 0.5, smoothstep(0.001, 0.004, max(length(dx), length(dy))));
                    float grain = 0.54 * Pits(local * 27) + 0.28 * Pits(local * 81) + 0.18 * fine;
                    float stain = saturate(damage.r + (grain - 0.5) * 0.62);
                    float3 finish;
                    float gloss;
                    bool darkSteel = _Alloy == 1;
                    bool brass = _Alloy == 2;
                    bool aluminium = _Alloy == 3;
                    if (damage.b < 0.5)
                    {
                        wear = smoothstep(0.10, 0.63, stain);
                        float pits = smoothstep(.24, .56, grain);
                        if (brass)
                        {
                            // Tarnished gold, with small patches of blue-green patina.
                            float patina = smoothstep(.60, .76, grain);
                            finish = lerp(float3(.22,.076,.006), float3(.95,.54,.052), pits);
                            finish = lerp(finish, float3(.036,.27,.19), patina);
                            gloss = .63 - .52 * patina;
                        }
                        else if (aluminium)
                        {
                            finish = lerp(float3(.24,.29,.33), float3(.83,.86,.86), pits);
                            gloss = .22;
                        }
                        else
                        {
                            float3 scale = lerp(float3(.032,.006,.003), float3(.42,.068,.012), pits);
                            finish = lerp(scale, float3(.93,.33,.054), smoothstep(.53,.77,grain));
                            if (darkSteel) finish *= float3(.63,.74,.88);
                            gloss = .04;
                        }
                        reaction = float3(1,0.45,0.05);
                    }
                    else if (damage.b < 1.5)
                    {
                        wear = smoothstep(0.22, 0.65, stain);
                        layer = Damascus(relativeWS, dx, dy, wear, n, tangent, acid);
                        if (brass)
                            finish = lerp(float3(.32,.13,.006), float3(1,.73,.115), layer);
                        else if (aluminium)
                            finish = lerp(float3(.41,.46,.50), float3(.82,.87,.91), layer);
                        else if (darkSteel)
                            finish = lerp(float3(.012,.020,.040), float3(.25,.36,.52), layer);
                        else
                            finish = lerp(float3(.018,.028,.042), float3(.53,.64,.74), layer);
                        finish *= 0.68 + 0.56 * grain + 0.08 * fine;
                        gloss = 0.45 + 0.53 * layer;
                        etched = wear;
                        reaction = float3(0.56,0.94,0.26);
                    }
                    else
                    {
                        // A shallow displacement reaction leaves a visible
                        // deposit long before the steel is perforated.
                        wear = smoothstep(.006, .165, damage.r * (.48 + grain));
                        float deposit = smoothstep(0.22, 0.56, grain);
                        finish = lerp(float3(0.28,0.035,0.019), float3(0.73,0.14,0.067), deposit);
                        // Copper-rich trim keeps a yellow core under a thinner reddish deposit.
                        if (brass)
                            finish = lerp(float3(.99,.61,.079), float3(.76,.27,.024), .74 * deposit);
                        else if (aluminium)
                            finish = lerp(float3(.52,.58,.62), finish, .36 + .64 * deposit);
                        else if (darkSteel)
                            finish *= .79;
                        gloss = 1;
                        sheen = lerp(1, brass ? float3(1,.72,.18) : float3(1,.53,.37), wear);
                        copper = wear * (brass ? .52 : 1);
                        reaction = float3(0.05,0.82,1.0);
                    }
                    if (_IsSection > 0.5)
                    {
                        wear = 1;
                        float lip = pow(abs(i.uv.y * 2.0 - 1.0), 3);
                        finish *= 0.61 + 0.55 * lip;
                    }
                    if (etched > 0) alloy = finish;
                    base = lerp(base, finish, wear);
                    metal = lerp(metal, gloss, wear);
                }
                float3 v = GetWorldSpaceNormalizeViewDir(i.ws);
                Light sun = GetMainLight(TransformWorldToShadowCoord(i.ws));
                float3 direct = sun.color * sun.shadowAttenuation;
                float3 lit = base * (SampleSH(n) + 0.08 + saturate(dot(n, sun.direction)) * direct);
                lit *= lerp(1, 0.53 + 0.43 * saturate(n.y + 0.3), metal);
                float3 r = reflect(-v, n);
                float rim = pow(1 - saturate(dot(n, v)), 4);
                float highlight = pow(saturate(dot(r, sun.direction)), 64);
                float band = smoothstep(0.03, 0.22, r.y) * (1 - smoothstep(0.22, 0.58, r.y));
                lit += metal * (direct * highlight * sheen + (base + 0.13 * sheen) * (0.52 * band + 0.65 * rim));
                float bare = (_BrushWear + _Anisotropy > 0) ? 1 - wear : 0;
                UNITY_BRANCH if (bare + etched > 0)
                {
                    float3 grain = tangent;
                    float roughness = lerp(.53, .26, layer);
                    float aniso = .64 * acid;
                    float conductor = .45 + .53 * layer;
                    if (bare > 0)
                    {
                        float3 brushed;
                        float surfaceRoughness;
                        BrushArmor(local, i.ws, dx, dy, _BrushWear, n, intactColor, brushed, surfaceRoughness);
                        if (dot(brushed, grain) < 0) brushed = -brushed;
                        grain = SafeNormalize(lerp(brushed, grain, etched));
                        roughness = lerp(surfaceRoughness, roughness, etched);
                        aniso = lerp(_Anisotropy, aniso, etched);
                        conductor = lerp(_Metallic, conductor, etched);
                        alloy = lerp(intactColor, alloy, etched);
                    }
                    float3 brushedLit = BrushedLighting(i.ws, n, grain, v, sun.direction, direct,
                        alloy, conductor, roughness, aniso);
                    lit = lerp(lit, brushedLit, bare + etched);
                }
                if (copper > 0)
                {
                    // Broad reflected strips and a polished lip distinguish deposited
                    // copper from the matte, broken oxide layer even in indirect light.
                    float strip = dot(r, float3(0.53, 0.81, 0.25));
                    float shine = 1.0 - smoothstep(0.012,0.105,abs(strip - 0.43));
                    shine += 0.6 * (1.0 - smoothstep(0.002,0.04,abs(strip + 0.20)));
                    float lip = _IsSection * pow(abs(2.0 * saturate(i.uv.y) - 1.0), 12);
                    float wet = (1 - _IsSection) * smoothstep(0.08, 0.42, damage.g);
                    lit += copper * sheen * (0.83 * shine + 0.79 * lip + 0.35 * wet);
                }
                float fizz = _EtchActive * (1 - _IsSection) * smoothstep(0.31, 0.50, damage.g);
                lit += reaction * fizz * (0.74 + 0.22 * sin(_Time.y * 14));
                return half4(lit, 1);
            }
            ENDHLSL
        }

        Pass
        {
            Tags { "LightMode"="DepthOnly" }
            ColorMask R
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment DepthCutout
            ENDHLSL
        }

        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            ColorMask 0
            HLSLPROGRAM
            #pragma vertex ShadowVert
            #pragma fragment ShadowCutout
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            float3 _LightDirection, _LightPosition;
            Varyings ShadowVert(float3 pos : POSITION, float3 normal : NORMAL, float2 uv : TEXCOORD0)
            {
                Varyings o = Vert(pos, normal, uv);
                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                    float3 lightDir = normalize(_LightPosition - o.ws);
                #else
                    float3 lightDir = _LightDirection;
                #endif
                o.cs = ApplyShadowClamping(TransformWorldToHClip(ApplyShadowBias(o.ws, o.normal, lightDir)));
                return o;
            }
            ENDHLSL
        }
    }
}

#ifndef SLIME_BRUSHED_METAL_INCLUDED
#define SLIME_BRUSHED_METAL_INCLUDED

// Wear is anchored to the metal, including pieces in motion. Rows break up along
// their length so the brushed finish does not resemble a repeating set of rings.
float Filaments(float3 p, float y, float frequency, float footprint)
{
    float fade = 1 - smoothstep(.50, 1.48, footprint * frequency);
    float2 uv = float2(dot(p.xz, float2(13, 11)), y * frequency);
    float2 cell = floor(uv), f = smoothstep(0, 1, frac(uv));
    float a = lerp(Grain(float3(cell, 3)), Grain(float3(cell + float2(1,0), 3)), f.x);
    float b = lerp(Grain(float3(cell + float2(0,1), 3)), Grain(float3(cell + 1, 3)), f.x);
    return fade * (lerp(a, b, f.y) - .5);
}

// Short, tapered groups of parallel scrapes, with a dark groove and a polished lip.
// Filter both sides of the scratch at the same pixel footprint.
float2 Scuffs(float2 p, float pixel, float seed)
{
    float2 cell = floor(p);
    float2 q = frac(p) - .5;
    float cut = Grain(float3(cell, seed));
    float slope = Grain(float3(cell, seed + 1)) - .5;
    float d = q.y + q.x * slope + .3 * (cut - .5);
    float span = .14 + .31 * cut;
    float taper = (1 - smoothstep(.38, 1, abs(q.x) / span)) * smoothstep(.22, .78, cut);
    float w = max(.007, .72 * pixel);
    float2 dist = abs(d - float2(0, .013));
    float2 twin = abs(d + .038 - float2(0, .009));
    float2 pair = 1 - smoothstep(.12 * w, 1.3 * w, dist);
    pair += (1 - smoothstep(0, w, twin)) * smoothstep(.58, .84, cut) * .64;
    return pair * taper * saturate(.014 / w);
}

void BrushArmor(float3 p, float3 ws, float3 dx, float3 dy, float amount, inout float3 n,
                inout float3 albedo, out float3 grain, out float roughness)
{
    // Break up repeated meshes without swimming when a fragment is carried.
    float3 rendererOffset = TransformObjectToWorld(0) - _EtchCenter.xyz;
    float3 gap;
    UNITY_BRANCH if (any(_EtchRotation))
    {
        rendererOffset = WorldToMetalDir(rendererOffset);
        n = WorldToMetalDir(n);
        // A world AABB changes shape as a rotor turns. Use the two projected
        // half-extents in metal space. The unprojected axis has no border.
        float3 invSpan = abs(WorldToMetalDir(_EtchU.xyz)) + abs(WorldToMetalDir(_EtchV.xyz));
        gap = .5 / max(invSpan, 1e-6) - abs(p);
    }
    else
        gap = min(ws - unity_RendererBounds_Min.xyz, unity_RendererBounds_Max.xyz - ws);
    float3 offset = _BrushOrigin.xyz + 1.7 * rendererOffset;
    float tilt = .09 * sin(offset.x * 5 + offset.y * 13);
    float3 axis = float3(.09 * p.x + tilt, 1, -.08);
    float y = p.y + .045 * p.x * p.x + tilt * p.x - .08 * p.z + offset.y;
    p += offset;
    float pixel = max(length(dx), length(dy));
    // Screen derivatives are in world space. Project the rotated groove axis
    // against them to keep the anti-aliasing footprint tied to the metal.
    float3 axisWS = axis;
    UNITY_BRANCH if (any(_EtchRotation)) axisWS = MetalToWorldDir(axis);
    float footprint = length(float2(dot(dx, axisWS), dot(dy, axisWS)));
    float fibres = Filaments(p, y, 350, footprint) * .75 + Filaments(p, y, 790, footprint)
                 + Filaments(p, y, 1660, footprint) * .80;
    float blotch = Pits(p * 19);
    float fleck = Pits(p * 88);
    float2 uv = float2(p.x + .51 * p.z, p.y - .37 * p.z);
    float2 marks = Scuffs(uv * 8.5, pixel * 8.5, 11);
    float2 slant = float2(dot(uv, float2(.69, .72)), dot(uv, float2(-.72, .69)));
    marks += Scuffs(slant * 5.6 + 3.43, pixel * 5.6, 7);
    marks += Scuffs(float2(-slant.y, slant.x) * 13.3, pixel * 13.3, 17) * .66;
    marks *= amount * .77;

    // Worn borders on trim and flat panels. Reject the face's own normal axis.
    float3 lip = (1 - smoothstep(.0003, .004 + .006 * fleck, gap)) * (1 - n * n);
    float edge = saturate(max(lip.x, max(lip.y, lip.z)) * (blotch + .63 * fleck)) * amount;
    float patina = amount * (.38 * (blotch - .5) + .30 * (fleck - .5));
    float scrape = marks.y - marks.x;
    albedo *= max(.16, 1 + patina + .31 * fibres - .72 * marks.x);
    albedo = lerp(albedo, .84, saturate(.68 * marks.y + .50 * edge));
    roughness = clamp(.36 + .23 * patina + .095 * fibres + .07 * marks.x
                      - .14 * marks.y - .12 * edge, .19, .54);
    float3 t = cross(axis, n);
    grain = dot(t, t) > .001 ? normalize(t) : SafeNormalize(cross(float3(1,0,0), n));
    float3 across = cross(n, grain);
    n = normalize(n + across * (.084 * fibres + .065 * patina + .20 * scrape)
                  + grain * (.04 * amount * (fleck - .5) + .13 * scrape));
    grain = SafeNormalize(grain - n * dot(n, grain));
    UNITY_BRANCH if (any(_EtchRotation))
    {
        n = MetalToWorldDir(n);
        grain = MetalToWorldDir(grain);
    }
}

// Tangent follows the polished grooves. The larger roughness is across them.
// URP's prefiltered reflection is isotropic, so stretch its sampling frame too.
float3 BrushedLighting(float3 ws, float3 n, float3 grain, float3 v, float3 l,
                       float3 direct, float3 color, float metal, float roughness, float aniso)
{
    float3 across = cross(n, grain);
    float nv = max(.002, saturate(dot(n, v)));
    float nl = saturate(dot(n, l));
    float3 h = SafeNormalize(v + l);
    float alpha = roughness * roughness;
    float dv = DV_SmithJointGGXAniso(dot(grain,h), dot(across,h), saturate(dot(n,h)),
        dot(grain,v), dot(across,v), nv, dot(grain,l), dot(across,l), nl,
        max(.025, alpha * (1 - .84 * aniso)), alpha * (1 + 1.7 * aniso));
    float3 f0 = lerp(.04, color, metal);
    float3 spec = F_Schlick(f0, saturate(dot(v,h))) * dv * nl;
    float3 iblN;
    float iblRoughness;
    GetGGXAnisotropicModifiedNormalAndRoughness(grain, across, n, v, aniso * .72,
        roughness, iblN, iblRoughness);
    float3 ray = reflect(-v, iblN);
    float3 env = GlossyEnvironmentReflection(ray, ws, iblRoughness, 1);
    // The demo sky has no windows or tall props in its probe. Two broad sources
    // break up the horizon and make curvature readable even on the unlit side.
    float blur = roughness * roughness;
    float strip = 1 - smoothstep(.025, .06 + blur, abs(dot(ray, float3(.87,.21,.44)) + .22));
    float edge = 1 - smoothstep(.035, .11 + blur, abs(dot(ray, float3(-.62,.19,.76)) - .29));
    float horizon = smoothstep(-.20 - blur, .16 + blur, ray.y);
    env *= lerp(.28, 1.08, horizon);
    env += (.12 + .88 * horizon) * (strip * float3(1.34,1.49,1.65) + edge * float3(.93,.83,.70));
    float3 reflection = F_Schlick(f0, nv) * env / (1 + alpha);
    float3 diffuse = color * (1 - metal) * (SampleSH(n) + direct * nl);
    return reflection + diffuse + direct * spec / (1 + .46 * spec);
}

#endif

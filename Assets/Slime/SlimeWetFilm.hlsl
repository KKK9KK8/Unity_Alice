#ifndef SLIME_WET_FILM_INCLUDED
#define SLIME_WET_FILM_INCLUDED

// Shared by the raymarch hit and the Marching Cubes surface. Project a single
// soft window onto the reflection vector. The sun nudges it as the camera orbits.
half3 SlimeWetFilm(half3 normalWS, half3 viewWS, half coat)
{
#if defined(SHADERGRAPH_PREVIEW)
    half3 lightWS = half3(.3h, .85h, .43h);
#else
    half3 lightWS = _MainLightPosition.xyz;
#endif
    half nv = saturate(dot(normalWS, viewWS));
    half3 n = TransformWorldToViewDir(normalWS);
    half3 r = TransformWorldToViewDir(2 * nv * normalWS - viewWS);
    half3 sun = TransformWorldToViewDir(lightWS);
    half2 uv = half2(dot(r.xy, half2(.8h,-.6h)), r.z - .33h);
    uv -= half2(.13h * sun.x - .085h, .12h * sun.z);
    half2 q = abs(uv) - half2(.16h, .045h);
    half2 corner = max(q, 0);
    half box = 1 - smoothstep(.00025h, .0065h, dot(corner,corner));
    half2 spark = uv - half2(.34h, -.08h);
    half pin = saturate(1 - dot(spark,spark) * 205);
    // The real clear-coat reflection supplies the pin when both lights line up.
    half separate = 1 - smoothstep(.9h, .98h, dot(r,sun));
    half window = (box + pin * pin * .85h * separate) * saturate(dot(r.xy, half2(.6h,.8h)) * 4);

    // A thin, asymmetric grazing reflection. Leave the unlit flank clear.
    half lit = saturate(dot(normalWS,lightWS) * .72h + .38h);
    half edge = 1 - smoothstep(.06h, .41h, nv);
    half arc = 1 - smoothstep(.0h, .115h, abs(nv - .34h));
    half top = saturate(n.y * 1.7h - .42h);
    half rim = edge * (.05h + .31h * lit) + arc * (.22h * top + .07h * lit);
    half bounce = saturate(-n.y * 2.4h - .85h) * (1 - smoothstep(0, .16h, abs(nv - .54h)));
    return (half3(.55h,1,1) * rim + half3(.13h,.32h,.22h) * bounce
        + half3(.96h,1.14h,1.32h) * window * (1.0h + .22h * lit))
        * saturate(coat * 1.55h);
}

void SlimeWetFilm_float(float3 emission, float3 normalWS, float3 viewWS, float coat, out float3 result)
{
    result = emission + SlimeWetFilm(normalWS, viewWS, coat);
}
#endif

#ifndef SLIME_BODY_TINT_INCLUDED
#define SLIME_BODY_TINT_INCLUDED
#include "SlimeReactionLight.hlsl"

// CPU Marching Cubes has no owner attribute on its vertices. Use the same
// narrow transition as the GPU's shared blocks on this fallback renderer.
float4 _TintPlane, _SecondTint, _SecondThrough;
void SlimeBodyTint_float(float4 baseColor, float4 throughColor, float3 positionWS,
                         out float4 skin, out float4 transmission)
{
    float w = saturate(dot(float4(positionWS, 1), _TintPlane));
    float3 glow = ReactionLight(positionWS, w);
    skin = float4(lerp(baseColor.rgb, _SecondTint.rgb, w) + glow * 1.6, baseColor.a);
    transmission = float4(lerp(throughColor.rgb, _SecondThrough.rgb, w) + glow, throughColor.a);
}

#endif

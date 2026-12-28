#ifndef SLIME_REACTION_LIGHT_INCLUDED
#define SLIME_REACTION_LIGHT_INCLUDED

float4 _WetPoint, _WetLight, _WetPointB, _WetLightB;
float _Mixing;
float3 ReactionLight(float3 positionWS, float weight)
{
    float4 light = lerp(_WetLight, _WetLightB, weight);
    if (light.w == 0) return 0;
    float3 delta = positionWS - lerp(_WetPoint.xyz, _WetPointB.xyz, weight);
    return light.rgb * exp2(-6.0 * dot(delta, delta));
}

#endif

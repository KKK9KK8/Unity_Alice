#ifndef SLIME_FLIGHT_INCLUDED
#define SLIME_FLIGHT_INCLUDED
float3 _FlightCenter, _FlightOffset;

// The main body and previously shed droplets stay in their own locations.
float3 FlightOffset(float3 worldCenter)
{
    float3 d = worldCenter - _FlightCenter;
    return dot(d, d) < 1.44 ? _FlightOffset : 0;
}
#endif

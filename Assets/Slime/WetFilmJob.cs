using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Slime
{
    internal struct FilmSample
    {
        public float Grip;
        public int Released;
    }

    // Once per fixed step, in the final spatial order. No additional scene
    // queries: Contacts contains the closest remaining face for each particle.
    [BurstCompile]
    internal struct WetFilmJob : IJob
    {
        public const float RecallTime = .46f;
        public NativeArray<Particle> Particles;
        public NativeArray<float3> Velocity;
        [ReadOnly] public NativeArray<float3> Contacts;
        [WriteOnly] public NativeArray<FilmSample> Result;
        public MetalContact Surface;
        public float3 Center, Normal, Pull;
        public int Passenger, DropBudget;
        public float Radius, Dt, SpeedToWorld, Recall, Age;

        public void Execute()
        {
            FilmSample sample = default;
            float best = 0;
            int seed = -1;
            float3 release = default;
            float3 omega = Surface.AngularVelocity;
            float3 sweep = math.normalizesafe(Pull - Normal * math.dot(Pull, Normal), new float3(0,1,0));
            for (int i = 0; i < Particles.Length; i++)
            {
                var p = Particles[i];
                if (p.ID != Passenger || p.PeelTicks > 0) continue;
                float3 local = Surface.Oriented ? Surface.ToFrame(p.Position) : p.Position;
                float gap = math.min(5f, math.distance(local, Contacts[i]));
                float3 offset = p.Position - Surface.Center;
                float3 tangent = math.cross(omega, offset);
                float3 radial = math.cross(tangent, omega) * PBF_Utils.Scale;
                float3 wall = (Surface.SurfaceVelocity + tangent) * PBF_Utils.Scale;
                float3 slip = Velocity[i] * SpeedToWorld - wall;
                float3 arm = p.Position - Center;
                float3 along = arm - Normal * math.dot(arm, Normal);
                float edge = math.smoothstep(.4f, 1.07f, math.length(along) / Radius);

                // The inner layer wets over time. A dry, extended lip loses
                // contact before a saturated patch close to the rotation axis.
                float wet = p.Wetness;
                float peel = math.max(0, math.dot(slip, Normal));
                float stress = math.length(radial) / 22f + math.max(0, peel - .5f) * .72f +
                               math.max(0, math.length(slip) - 1.25f) * .24f;
                float capacity = 1.12f - .55f * edge - .16f * math.saturate(gap - .45f);
                float strain = math.saturate((stress - capacity * .7f) * 2.6f);
                if (Age < .18f) strain = 0;
                float bridge = 1f - math.smoothstep(.36f, 2.05f, gap);
                float target = bridge * (1f - strain);
                if (Recall > 0)
                {
                    // A pull starts at the lip nearest the player and advances
                    // across the footprint. The far edge can still resist.
                    float side = math.clamp(math.dot(along, sweep) / Radius, -1f, 1f);
                    float lift = math.smoothstep(.29f, .61f, Recall + side * .38f + .13f * edge);
                    target *= 1f - lift;
                    strain = math.max(strain, lift);
                    Velocity[i] += Pull * (lift * Dt * 18f / SpeedToWorld);
                }
                wet = math.lerp(wet, target, math.saturate(Dt * (target > wet ? 12f : 8f + 6f * strain)));
                p.Wetness = math.abs(wet - target) < .012f ? target : wet;
                if (Recall > 0 && strain > .94f && wet < .16f)
                {
                    // Keep the first released edge from re-wetting during the
                    // rest of the pull, including the clearance transition.
                    p.PeelTicks = (int)math.ceil(((1f - Recall) * RecallTime + .16f) / Dt);
                    p.Wetness = 0;
                }
                Particles[i] = p;
                if (gap < .55f) sample.Grip += wet;

                if (DropBudget <= 0 || strain < .32f || wet > .58f || edge < .28f || gap > 2.6f) continue;
                float score = strain * (edge + .35f) * (1f - wet) + .08f * stress;
                if (score <= best) continue;
                best = score;
                seed = i;
                // Preserve tangential momentum. A stretched ligament recoils
                // away from the surface and carries its immediate neighbours.
                float3 outward = math.normalizesafe(along + radial * .25f);
                release = wall + outward * 1.65f + Normal * 2.1f + slip * .35f;
            }
            if (seed >= 0)
            {
                float3 at = Particles[seed].Position;
                release *= math.min(1f, 5.85f / math.max(.01f, math.length(release)));
                for (int j = 0; j < Particles.Length && sample.Released < DropBudget; j++)
                {
                    // Visit the ruptured particle first even for a one-particle budget.
                    int i = j == 0 ? seed : j == seed ? 0 : j;
                    var p = Particles[i];
                    if (p.ID != Passenger || p.PeelTicks > 0 || math.distancesq(p.Position, at) > 1.04f * 1.04f) continue;
                    p.PeelTicks = 24;
                    p.Wetness = 0;
                    Particles[i] = p;
                    Velocity[i] = release / SpeedToWorld;
                    sample.Released++;
                }
            }
            Result[0] = sample;
        }
    }
}

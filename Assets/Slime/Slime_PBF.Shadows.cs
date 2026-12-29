using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Slime
{
    public partial class Slime_PBF
    {
        // Disjoint components share a fixed particle budget. Even at the lowest
        // threshold all eligible blobs fit in one draw without sorting or eviction.
        private const int ShadowCapacity = 16; // SlimeTransmission.shader
        internal const int MinShadowThreshold = (PBF_Utils.Num + ShadowCapacity - 1) / ShadowCapacity;
        [Tooltip("Minimum particles in one connected blob for a tinted ground shadow.")]
        [SerializeField, Range(MinShadowThreshold, PBF_Utils.Num)] private int shadowMinParticles = 256;

        private readonly Effects.Component[] _shadowCandidates = new Effects.Component[ShadowCapacity];
        private int _shadowCandidateCount;
        private readonly Vector4[] _shadowCenters = new Vector4[ShadowCapacity];
        private readonly Vector4[] _shadowRadii = new Vector4[ShadowCapacity];
        private readonly Vector4[] _shadowColors = new Vector4[ShadowCapacity];
        private static readonly int ShadowSlope = Shader.PropertyToID("_Slope");
        private static readonly int ShadowCenters = Shader.PropertyToID("_Centers");
        private static readonly int ShadowRadii = Shader.PropertyToID("_Radii");
        private static readonly int Transmission = Shader.PropertyToID("_Transmission");
        private Material _shadowMaterial;
        private Mesh _shadowCube;

        private void DrawTransmittedShadows(MaterialPropertyBlock motion)
        {
            if (_particlesRelocated || _shadowCandidateCount == 0) return;
            var sun = RenderSettings.sun;
            if (!sun || !sun.isActiveAndEnabled || sun.intensity <= 0f) return;
            float3 ray = sun.transform.forward;
            if (ray.y >= -.05f) return;
            float2 slope = ray.xz / math.max(.25f, -ray.y);
            int count = 0;
            Bounds bounds = default;
            Color primary = math.csum(_lastTint0) > 0f ? _corrosionTint.GetColor(ThroughTint) : mat.GetColor(ThroughTint);
            Color child = _twoTints ? _corrosionTint.GetColor(SecondThrough) : primary;
            float3 shift = motion == null ? float3.zero : (Vector3)motion.GetVector(GpuSlimeSurface.FlightOffset);

            for (int i = 0; i < _shadowCandidateCount; i++)
            {
                var c = _shadowCandidates[i];
                if (c.ParticleCount < shadowMinParticles) continue;
                float3 center = c.Center * PBF_Utils.Scale;
                if (c.Body == 1 && math.distancesq(center, _childPosition) < 1.44f) center += shift;
                // Replace the controller's adjustable padding with a fixed skin.
                float3 radius = (math.max(0f, .5f * (c.BoundsMax - c.BoundsMin) - ccaBoundsPadding) + .55f)
                                * PBF_Utils.Scale;
                float drop = math.min(center.y + .04f, radius.y + 4f);
                if (drop <= 0f) continue;
                Color tint = Color.Lerp(primary, child, c.ChildParticles / (float)c.ParticleCount).linear;
                _shadowCenters[count] = new Vector4(center.x, center.y, center.z, drop);
                _shadowRadii[count] = new Vector4(radius.x, radius.y, radius.z, 0f);
                _shadowColors[count] = tint;

                // The projector is a box sheared along the sunlight. Include its
                // entire path in the culling bounds, even if the caster is offscreen.
                float3 travel = new float3(slope.x, -1f, slope.y) * drop;
                float2 span = 2.4f * math.sqrt(radius.xz * radius.xz + slope * slope * radius.y * radius.y);
                var box = new Bounds(center + travel * .5f, math.abs(travel) + new float3(span.x, 0f, span.y));
                if (count == 0) bounds = box;
                else bounds.Encapsulate(box);
                count++;
            }
            if (count == 0) return;

            if (!_shadowMaterial)
            {
                _shadowCube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
                _shadowMaterial = new Material(Resources.Load<Shader>("SlimeTransmission")) { enableInstancing = true };
            }
            _shadowMaterial.SetVector(ShadowSlope, new Vector4(slope.x, slope.y, 0f, 0f));
            _shadowMaterial.SetVectorArray(ShadowCenters, _shadowCenters);
            _shadowMaterial.SetVectorArray(ShadowRadii, _shadowRadii);
            _shadowMaterial.SetVectorArray(Transmission, _shadowColors);
            var draw = new RenderParams(_shadowMaterial)
            {
                worldBounds = bounds, shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false, lightProbeUsage = LightProbeUsage.Off
            };
            Graphics.RenderMeshPrimitives(draw, _shadowCube, 0, count);
        }
    }
}

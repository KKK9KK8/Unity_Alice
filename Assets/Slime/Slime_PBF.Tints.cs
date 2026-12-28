using Unity.Mathematics;
using UnityEngine;

namespace Slime
{
    public partial class Slime_PBF
    {
        private static readonly int BaseTint = Shader.PropertyToID("_Color");
        private static readonly int ThroughTint = Shader.PropertyToID("_Color_1");
        private static readonly int ParticleStrength = Shader.PropertyToID("_ParticleTintStrength");
        private static readonly int SecondTint = Shader.PropertyToID("_SecondTint");
        private static readonly int SecondThrough = Shader.PropertyToID("_SecondThrough");
        private static readonly int TintPlane = Shader.PropertyToID("_TintPlane");
        private float3 _lastTint0, _lastTint1;
        private bool _twoTints;

        private void SetBodyColors(float3 weights, bool second)
        {
            bool active = math.csum(weights) > 0f;
            Color skin = active
                ? new Color(.94f, .29f, .10f) * weights.x + new Color(.88f, .69f, .13f) * weights.y +
                  new Color(.10f, .56f, .92f) * weights.z
                : mat.GetColor(BaseTint);
            Color light = active
                ? new Color(1f, .54f, .17f) * weights.x + new Color(1f, .93f, .34f) * weights.y +
                  new Color(.26f, .82f, 1f) * weights.z
                : mat.GetColor(ThroughTint);
            // A straight average of blue and yellow looks almost neutral.
            // Push the shared green band, strongest at equal concentrations.
            float green = 4f * weights.y * weights.z;
            skin += new Color(-.16f, .09f, -.16f, 0) * green;
            light += new Color(-.18f, .09f, -.16f, 0) * green;
            // Particle mode retains the original component palette when neutral.
            if (second) skin.a = active ? .9f : 0f;
            else _corrosionTint.SetFloat(ParticleStrength, active ? .9f : 0f);
            _corrosionTint.SetColor(second ? SecondTint : BaseTint, skin);
            _corrosionTint.SetColor(second ? SecondThrough : ThroughTint, light);
        }

        // These slots follow the particles through Tab switches and spatial sorts.
        internal void RefreshBodyTint(float3 weights0, float3 weights1, float3 center0, float3 center1, bool split)
        {
            bool two = split && math.any(weights0 != weights1);
            if (_twoTints != two || math.any(_lastTint0 != weights0) || (two && math.any(_lastTint1 != weights1)))
            {
                _twoTints = two;
                _lastTint0 = weights0;
                _lastTint1 = weights1;
                _corrosionTint ??= new MaterialPropertyBlock();
                _corrosionTint.Clear();
                if (math.csum(weights0) > 0f) SetBodyColors(weights0, false);
                if (two) SetBodyColors(weights1, true);
            }
            if (!two) return;
            // Fall back to a narrow transition only for mixed GPU blocks or
            // the legacy CPU mesh, whose vertices have no particle labels.
            float3 axis = math.normalizesafe(center1 - center0, new float3(1, 0, 0)) * 8f;
            float offset = .5f - math.dot((center0 + center1) * .5f, axis);
            _corrosionTint.SetVector(TintPlane, new Vector4(axis.x, axis.y, axis.z, offset));
        }
    }
}

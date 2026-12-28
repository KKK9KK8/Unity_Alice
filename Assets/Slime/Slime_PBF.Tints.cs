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
        private static readonly int Mixing = Shader.PropertyToID("_Mixing");
        private float3 _lastTint0, _lastTint1;
        private float3 _tintAxis = new(1,0,0);
        private bool _twoTints, _wasGlowing, _wasMixing;

        private void SetBodyColors(float3 weights, bool second)
        {
            float amount = math.csum(weights);
            bool active = amount > 0f;
            if (active) weights /= amount;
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
            if (active && amount < .9999f)
            {
                skin = Color.Lerp(mat.GetColor(BaseTint), skin, amount);
                light = Color.Lerp(mat.GetColor(ThroughTint), light, amount);
            }
            // Particle mode retains the original component palette when neutral.
            if (second) skin.a = .9f * amount;
            else _corrosionTint.SetFloat(ParticleStrength, .9f * amount);
            _corrosionTint.SetColor(second ? SecondTint : BaseTint, skin);
            _corrosionTint.SetColor(second ? SecondThrough : ThroughTint, light);
        }

        // These slots follow the particles through Tab switches and spatial sorts.
        internal void RefreshBodyTint(float3 weights0, float3 weights1, float3 center0, float3 center1, bool split)
        {
            // Only the visual state lags behind. Switches, dosing and reaction
            // eligibility continue to take effect in the same physics step.
            float t = 1f - math.exp(-8.5f * Time.deltaTime);
            float3 Fade(float3 current, float3 target) =>
                math.distancesq(current, target) < .000004f ? target : math.lerp(current, target, t);
            weights1 = Fade(_lastTint1, split ? weights1 : weights0);
            weights0 = Fade(_lastTint0, weights0);
            if (!split && !_twoTints) weights1 = weights0;
            bool glowing = _reactions != null && _reactions.Glow > 0;
            bool two = math.any(weights0 != weights1) || (split && glowing);
            bool mixing = !split && two;
            if (glowing || _wasGlowing || _wasMixing != mixing || _twoTints != two ||
                math.any(_lastTint0 != weights0) || (two && math.any(_lastTint1 != weights1)))
            {
                _wasGlowing = glowing;
                _wasMixing = mixing;
                _twoTints = two;
                _lastTint0 = weights0;
                _lastTint1 = weights1;
                _corrosionTint ??= new MaterialPropertyBlock();
                _corrosionTint.Clear();
                if (math.csum(weights0) > 0f) SetBodyColors(weights0, false);
                if (two) SetBodyColors(weights1, true);
                if (glowing) _reactions.ApplyLight(_corrosionTint);
                if (mixing) _corrosionTint.SetFloat(Mixing, 1f);
            }
            if (!two) return;
            // Fall back to a narrow transition only for mixed GPU blocks or
            // the legacy CPU mesh, whose vertices have no particle labels.
            if (split && math.distancesq(center0, center1) > .01f)
                _tintAxis = math.normalize(center1 - center0);
            float3 axis = _tintAxis * (mixing ? 1.4f : 8f);
            float3 center = split ? (center0 + center1) * .5f : (float3)trans.position;
            float offset = .5f - math.dot(center, axis);
            _corrosionTint.SetVector(TintPlane, new Vector4(axis.x, axis.y, axis.z, offset));
        }
    }
}

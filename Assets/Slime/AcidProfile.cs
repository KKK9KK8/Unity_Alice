using UnityEngine;

namespace Slime
{
    // Shared by the slime's targets, including detached fragments. Multipliers
    // change future exposure only. A value of 1 uses the target's authored seconds.
    [System.Serializable]
    public sealed class AcidProfile
    {
        [System.Serializable]
        public struct Rates
        {
            [Min(0)] public float steel, darkSteel, brass, aluminium;
            [Tooltip("Brass resists this acid completely up to this strength.")]
            [Range(0, .95f)] public float brassThreshold;

            public Rates(float steel, float darkSteel, float brass, float aluminium, float brassThreshold)
            {
                this.steel = steel;
                this.darkSteel = darkSteel;
                this.brass = brass;
                this.aluminium = aluminium;
                this.brassThreshold = brassThreshold;
            }
        }

        [Range(0, 2)] public float strength = 1f;
        public Rates oxidizing = new(1f, 1f, .55f, 1f, 0f);
        public Rates pureAcid = new(1f, .95f, .12f, 1.25f, .4f);
        public Rates copper = new(1.2f, 1.1f, .28f, .85f, .2f);

        public float Rate(CorrosionStyle style, MetalAlloy alloy)
        {
            Rates rates = style switch
            {
                CorrosionStyle.Acid => pureAcid,
                CorrosionStyle.Copper => copper,
                _ => oxidizing
            };
            float s = Mathf.Clamp(strength, 0f, 2f);
            if (alloy == MetalAlloy.Brass)
            {
                // Preserve the configured multiplier at standard strength.
                float threshold = Mathf.Clamp(rates.brassThreshold, 0f, .95f);
                s = Mathf.Max(0f, s - threshold) / (1f - threshold);
            }
            float multiplier = alloy switch
            {
                MetalAlloy.DarkSteel => rates.darkSteel,
                MetalAlloy.Brass => rates.brass,
                MetalAlloy.Aluminium => rates.aluminium,
                _ => rates.steel
            };
            return s * Mathf.Max(0f, multiplier);
        }
    }
}

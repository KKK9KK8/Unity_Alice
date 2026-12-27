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

        // One unit pays for the equivalent of one dm² of fully etched surface.
        // Only the player enables a shared inventory. Standalone metal fixtures
        // can still be exposed to a prescribed concentration in editor checks.
        public const float Bottle = 10f, Capacity = 3f * Bottle;
        [System.NonSerialized] private float[] _stock;
        [System.NonSerialized] private CorrosionStyle _selected;
        public float Stock(CorrosionStyle kind) => _stock == null ? float.PositiveInfinity : _stock[(int)kind];
        public float Remaining => Stock(_selected);
        public bool Active => Remaining > 0f && strength > 0f;

        internal void ClearStock()
        {
            _stock ??= new float[3];
            System.Array.Clear(_stock, 0, _stock.Length);
        }

        internal void Select(CorrosionStyle kind) => _selected = kind;

        internal void Refill(CorrosionStyle kind)
        {
            _stock ??= new float[3];
            _stock[(int)kind] = Mathf.Min(Capacity, Stock(kind) + Bottle);
            Select(kind);
        }

        internal float Spend(float damage, float area)
        {
            if (_stock == null) return damage;
            ref float left = ref _stock[(int)_selected];
            float cost = damage * area;
            if (left >= cost)
            {
                left -= cost;
                return damage;
            }
            float last = left / area;
            left = 0f;
            return last;
        }

        public float Rate(CorrosionStyle style, MetalAlloy alloy)
        {
            if (_stock != null && (style != _selected || !Active)) return 0f;
            // The blue vial supplies copper ions for ferrous substrates.
            if (_stock != null && style == CorrosionStyle.Copper &&
                alloy != MetalAlloy.Steel && alloy != MetalAlloy.DarkSteel) return 0f;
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

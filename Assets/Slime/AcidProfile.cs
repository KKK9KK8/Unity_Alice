using Unity.Mathematics;
using UnityEngine;

namespace Slime
{
    // One reservoir per deliberately separated body. Alloys only draw from
    // the reservoirs whose particles actually touch their remaining surfaces.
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
        // Unbound fixtures use a prescribed concentration in editor checks.
        public const float Bottle = 10f, Capacity = 3f * Bottle;
        [System.NonSerialized] private float3 _stock;
        [System.NonSerialized] private bool _limited, _mixed;
        [System.NonSerialized] private CorrosionStyle _selected;
        public float Stock(CorrosionStyle kind) => _limited ? _stock[(int)kind] : float.PositiveInfinity;
        internal float3 Contents => _stock;
        public float Remaining => _mixed ? math.csum(_stock) : Stock(_selected);
        public bool Active => Remaining > 0f && strength > 0f;
        public bool Mixed => _mixed && math.csum(_stock) > math.cmax(_stock);
        public CorrosionStyle Selected => _mixed ? Dominant(_stock) : _selected;
        public float3 Weights => !Active ? float3.zero : _mixed ? _stock / Remaining : Unit(_selected);

        internal static CorrosionStyle Dominant(float3 amount) =>
            amount.z > math.max(amount.x, amount.y) ? CorrosionStyle.Copper :
            amount.y > amount.x ? CorrosionStyle.Acid : CorrosionStyle.Oxidizing;

        private static float3 Unit(CorrosionStyle kind) => kind == CorrosionStyle.Acid ? new float3(0,1,0)
            : kind == CorrosionStyle.Copper ? new float3(0,0,1) : new float3(1,0,0);

        internal void ClearStock()
        {
            _limited = true;
            _mixed = false;
            _stock = float3.zero;
        }

        internal void Select(CorrosionStyle kind)
        {
            _selected = kind;
            _mixed = false;
        }

        internal void Cycle()
        {
            // The fourth position restores the mixture after using one
            // ingredient selectively. Skip empty or redundant positions.
            int from = _mixed ? 3 : (int)_selected;
            for (int i = 1; i <= 4; i++)
            {
                int next = (from + i) % 4;
                if (next == 3)
                {
                    if (math.csum(_stock) <= math.cmax(_stock)) continue;
                    _mixed = true;
                }
                else
                {
                    if (_stock[next] <= 0f) continue;
                    Select((CorrosionStyle)next);
                }
                break;
            }
        }

        internal void Refill(CorrosionStyle kind)
        {
            _limited = true;
            if (Stock(kind) < Capacity) _stock[(int)kind] = Mathf.Min(Capacity, Stock(kind) + Bottle);
            Select(kind);
        }

        internal void DivideInto(AcidProfile child, float share)
        {
            child.strength = strength;
            child.oxidizing = oxidizing;
            child.pureAcid = pureAcid;
            child.copper = copper;
            child._limited = true;
            child._selected = _selected;
            child._mixed = _mixed;
            child._stock = _stock * share;
            _stock -= child._stock;
        }

        internal void Recombine(AcidProfile child, float share)
        {
            // Capacity limits pickups only. Never discard a dose on merging.
            _stock += child._stock;
            strength = math.lerp(strength, child.strength, share);
            _mixed = true;
            child.ClearStock();
        }

        internal float3 Spend(float3 damage, float area)
        {
            if (!_limited) return damage;
            float3 cost = damage * area;
            float3 applied = math.select(damage, _stock / area, cost > _stock);
            _stock = math.max(0f, _stock - cost);
            return applied;
        }

        internal float3 Contributions(CorrosionStyle fallback, MetalAlloy alloy)
        {
            if (!_limited) return Unit(fallback) * Rate(fallback, alloy);
            if (!Active) return float3.zero;
            if (!_mixed) return Unit(_selected) * Rate(_selected, alloy);
            return Weights * new float3(Rate(CorrosionStyle.Oxidizing, alloy),
                Rate(CorrosionStyle.Acid, alloy), Rate(CorrosionStyle.Copper, alloy));
        }

        public float Rate(CorrosionStyle style, MetalAlloy alloy)
        {
            if (_limited && ((!_mixed && style != _selected) || Stock(style) <= 0f)) return 0f;
            // The blue vial supplies copper ions for ferrous substrates.
            if (_limited && style == CorrosionStyle.Copper &&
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

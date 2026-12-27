using Unity.Mathematics;
using UnityEngine;

namespace Slime
{
    public partial class Slime_PBF
    {
        public CorrodibleMetal AttachedMetal { get; private set; }
        private int _carrier = -1, _passenger = -1;
        private float3 _anchor, _normal, _lastMetalCenter;
        private float _dryTime, _bondRadiusSq, _grip;
        private CorrodibleMetal _releasedSurface;
        private float _unloadedTime;

        private void ReleasePartner()
        {
            AttachedMetal = null;
            _carrier = _passenger = -1;
            _dryTime = 0f;
            _releasedSurface = null;
        }

        // The metal list can be reordered by a fracture, and particle labels by
        // the fluid sort. Only the object and its local anchor survive a tick.
        private void PreparePassenger()
        {
            _carrier = _passenger = -1;
            if (!_splitSession || _splitRemaining > .32f) return;
            int index = PartnerIndex();
            if (index < 0 || _componentsBuffer[index].ParticleCount > PBF_Utils.Num / 2)
            {
                ReleasePartner();
                return;
            }
            _passenger = index;
            if (!AttachedMetal) return;
            _carrier = _metals.IndexOf(AttachedMetal);
            if (_carrier < 0 || !AttachedMetal.isActiveAndEnabled || AttachedMetal.IsCarried)
            {
                ReleasePartner();
                return;
            }
            var metal = _metalContacts[_carrier];
            var group = _componentsBuffer[index];
            float3 target = metal.Center + _anchor;
            float3 error = target - group.Center;
            float3 step = metal.Center - _lastMetalCenter;
            if (math.lengthsq(step) > 9f || math.lengthsq(error) > 36f)
            {
                ReleasePartner();
                return;
            }

            _lastMetalCenter = metal.Center;
            _partnerTarget = target.xz;
            metal.SurfaceVelocity = step / Time.fixedDeltaTime;
            _metalContacts[_carrier] = metal;
            var controller = _controllerBuffer[index];
            controller.Adhered = true;
            controller.FreeFall = false;
            controller.Center = target;
            controller.Concentration = concentration * .84f;
            controller.TailPull = .94f;
            controller.Velocity = (metal.SurfaceVelocity + math.clamp(error * 12f, -16f, 16f)) * StepScale;
            controller.ReturnDrive = math.lerp(.15f, .54f, _grip) / substeps;
            _controllerBuffer[index] = controller;
        }

        // Reuse hits against the actual remaining rectangles, not the original
        // bounds. A few dry ticks bridge a seam, a hole releases the passenger.
        private void CheckAdhesion()
        {
            if (_carrier >= 0)
            {
                var metal = _metalContacts[_carrier];
                int required = math.max(3, _componentsBuffer[_passenger].ParticleCount / 150);
                _grip = math.saturate(metal.PartnerHits / (float)(required * 3));
                _dryTime = metal.PartnerHits >= required ? 0f : _dryTime + Time.fixedDeltaTime;
                if (!AttachedMetal || AttachedMetal.Consumed || AttachedMetal.IsCarried ||
                    !AttachedMetal.isActiveAndEnabled) ReleasePartner();
                else if (_dryTime >= .14f)
                {
                    var released = AttachedMetal;
                    ReleasePartner();
                    _releasedSurface = released;
                    _unloadedTime = 0f;
                }
                return;
            }
            int best = -1, hits = math.max(4, _componentsBuffer[_passenger].ParticleCount / 100);
            for (int i = 0; i < _metals.Count; i++)
            {
                int count = _metalContacts[i].PartnerHits;
                // Scraping the last few cells of a hole is still the same
                // contact. Allow another latch after the surfaces part.
                if (_releasedSurface && _metals[i] == _releasedSurface)
                {
                    _unloadedTime = count == 0 ? _unloadedTime + Time.fixedDeltaTime : 0f;
                    if (_unloadedTime >= .25f) _releasedSurface = null;
                    continue;
                }
                if (count < hits) continue;
                var metal = _metals[i];
                if (!metal || metal.Consumed || !metal.isActiveAndEnabled || metal.IsCarried ||
                    !metal.SupportsPassenger) continue;
                best = i;
                hits = count;
            }
            if (best < 0) return;
            var surface = _metalContacts[best];
            float3 point = surface.PartnerPoint / hits;
            var blob = _componentsBuffer[_passenger];
            _normal = math.normalizesafe(surface.PartnerNormal, math.normalizesafe(blob.Center - point));
            if (math.lengthsq(_normal) < .9f) return;
            // Tuck into the contact patch without pinning any individual
            // particle. The pressure solve still determines the silhouette.
            float size = math.saturate((blob.ParticleCount / (float)PBF_Utils.Num - MinShare) / (.5f - MinShare));
            float gap = math.lerp(1.45f, 2.08f, size);
            float reach = math.lerp(5.4f, 6.7f, size);
            _bondRadiusSq = reach * reach;
            _anchor = point + _normal * gap - surface.Center;
            _lastMetalCenter = surface.Center;
            AttachedMetal = _metals[best];
            _grip = 1f;
            _releasedSurface = null;
            _dryTime = 0f;
        }

        private Vector3 ClearAttachedSurface(Vector3 destination)
        {
            // Leave clearance for the rigid steering sphere on hand-off.
            return destination + (Vector3)_normal * (_playerClearance * .65f);
        }
    }
}

using Unity.Mathematics;
using UnityEngine;

namespace Slime
{
    public partial class Slime_PBF
    {
        public CorrodibleMetal AttachedMetal { get; private set; }
        public float SpinLoad { get; private set; }
        public int FlingCount { get; private set; }
        public Vector3 LastFlingVelocity { get; private set; }
        private quaternion _lastRotation;
        private float3 _worldAnchor, _worldNormal;
        private float _overload, _flingAge;
        private bool _flung;
        private CorrodibleMetal _departed;
        private float _departureTime;
        private bool _handedOff;
        private int _leavingGroup = -1;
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
            _overload = SpinLoad = _flingAge = 0f;
            _flung = false;
            _departureTime = 0f;
            _leavingGroup = -1;
            _departed = null;
        }

        // Going directly from wet contact (2 cm) to free clearance (10 cm)
        // drives the inner skin through the rest of the blob in a single step.
        private void Disembark(int index, bool handedOff)
        {
            var surface = AttachedMetal;
            ReleasePartner();
            _departed = _releasedSurface = surface;
            _unloadedTime = 0f;
            _handedOff = handedOff;
            _departureTime = .55f;
            EaseClearance(index);
        }

        private void EaseClearance(int index)
        {
            _leavingGroup = index;
            if (index < 0) return;
            _worldAnchor = _componentsBuffer[index].Center;
            int m = _metals.IndexOf(_departed);
            if (m < 0) return;
            var c = _metalContacts[m];
            c.ReleaseInset = .8f * math.smoothstep(.15f, .55f, _departureTime);
            _metalContacts[m] = c;
        }

        // The metal list can be reordered by a fracture, and particle labels by
        // the fluid sort. Only the object and its local anchor survive a tick.
        private void PreparePassenger()
        {
            _carrier = _passenger = -1;
            _leavingGroup = -1;
            if (_departureTime > 0f)
            {
                _departureTime -= Time.fixedDeltaTime;
                if (_departureTime > 0f && _splitSession)
                    EaseClearance(_handedOff ? _controlledComponent : PartnerIndex());
                else _departed = null;
            }
            if (!_splitSession || _splitRemaining > .32f || _flung) return;
            int index = PartnerIndex();
            if (index < 0 || _componentsBuffer[index].ParticleCount > PBF_Utils.Num / 2)
            {
                // After a hand-off the large body is now the partner. It
                // cannot latch, but the small body is still peeling away.
                if (AttachedMetal) ReleasePartner();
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
            _worldNormal = math.rotate(metal.Rotation, _normal);
            _worldAnchor = metal.ToWorld(metal.Center + _anchor);
            float3 target = _worldAnchor;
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
            float3 omega = AngularVelocity(_lastRotation, metal.Rotation, Time.fixedDeltaTime);
            _lastRotation = metal.Rotation;
            metal.AngularVelocity = omega;
            float3 tangent = math.cross(omega, target - metal.Center);
            // Required centripetal acceleration grows with radius and the
            // square of angular speed. Thin remaining patches fail sooner.
            float demand = math.length(math.cross(omega, tangent)) * PBF_Utils.Scale;
            SpinLoad = demand / math.lerp(13f, 22f, _grip);
            _overload = SpinLoad >= 1f ? _overload + Time.fixedDeltaTime : 0f;
            if (_overload >= .05f || _dryTime >= .14f)
            {
                // Losing the last tooth also carries momentum. Otherwise the
                // parked group falls straight back into the spinning teeth.
                LaunchPassenger(index, group, metal.SurfaceVelocity + tangent, _overload >= .05f);
                return;
            }
            _metalContacts[_carrier] = metal;
            var controller = _controllerBuffer[index];
            controller.Adhered = true;
            controller.FreeFall = false;
            controller.Center = target;
            controller.Concentration = concentration * .84f;
            controller.TailPull = .94f;
            controller.Velocity = (metal.SurfaceVelocity + tangent + math.clamp(error * 12f, -16f, 16f)) * StepScale;
            controller.Spin = omega * StepScale;
            controller.ReturnDrive = math.lerp(.15f, .54f, _grip) / substeps;
            _controllerBuffer[index] = controller;
        }

        internal static float3 AngularVelocity(quaternion previous, quaternion current, float dt)
        {
            float4 q = math.mul(current, math.conjugate(previous)).value;
            // q and -q are the same pose. Take the short arc at the seam.
            if (q.w < 0f) q = -q;
            float sine = math.length(q.xyz);
            return sine < 1e-6f ? float3.zero : q.xyz * (2f * math.atan2(sine, q.w) / (sine * dt));
        }

        private void LaunchPassenger(int index, Effects.Component group, float3 surfaceSpeed, bool overspeed)
        {
            // Use the existing takeoff path to set the group mean once. Keep
            // its relative vertical motion, pressure and obstacle projection.
            float3 launch = surfaceSpeed * PBF_Utils.Scale + _worldNormal * 1.15f;
            launch *= math.min(1f, 5.85f / math.max(.01f, math.length(launch)));
            var controller = _controllerBuffer[index];
            controller.FreeFall = true;
            controller.Center = group.Center;
            controller.Velocity = launch * (PBF_Utils.InvScale * StepScale);
            controller.TakeoffDelta = controller.Velocity.y - group.VerticalMotion.y;
            controller.ReturnDrive = 1f;
            _controllerBuffer[index] = controller;
            Disembark(index, false);
            _flung = true;
            _trackFlight = true;
            LastFlingVelocity = launch;
            if (overspeed) FlingCount++;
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
                else if (_dryTime >= .14f && !metal.Oriented)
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
            float3 localCenter = surface.Oriented ? surface.ToFrame(blob.Center) : blob.Center;
            _normal = math.normalizesafe(surface.PartnerNormal, math.normalizesafe(localCenter - point));
            if (math.lengthsq(_normal) < .9f) return;
            // Tuck into the contact patch without pinning any individual
            // particle. The pressure solve still determines the silhouette.
            float size = math.saturate((blob.ParticleCount / (float)PBF_Utils.Num - MinShare) / (.5f - MinShare));
            float gap = math.lerp(1.45f, 2.08f, size);
            float reach = math.lerp(5.4f, 6.7f, size);
            _bondRadiusSq = reach * reach;
            _anchor = point + _normal * gap - surface.Center;
            _lastMetalCenter = surface.Center;
            _lastRotation = surface.Rotation;
            _worldAnchor = surface.ToWorld(surface.Center + _anchor);
            _worldNormal = math.rotate(surface.Rotation, _normal);
            AttachedMetal = _metals[best];
            _grip = 1f;
            _releasedSurface = null;
            _dryTime = 0f;
        }

        private Vector3 ClearAttachedSurface(Vector3 destination)
        {
            // Leave clearance for the rigid steering sphere on hand-off.
            return destination + (Vector3)_worldNormal * (_playerClearance * .65f);
        }
    }
}

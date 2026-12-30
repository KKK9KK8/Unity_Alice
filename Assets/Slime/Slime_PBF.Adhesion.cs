using Unity.Collections;
using Unity.Jobs;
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
        private float _flingAge, _filmAge, _nextDrop, _recallPeel;
        private int _dropAllowance;
        private NativeArray<FilmSample> _filmSample;
        public int ShedParticles { get; private set; }
        private bool _flung;
        private bool _coasting;
        private float2 _coastVelocity;
        private CorrodibleMetal _departed;
        private float _departureTime;
        private bool _handedOff;
        private int _leavingGroup = -1;
        private int _carrier = -1, _passenger = -1;
        private float3 _normal, _lastMetalCenter;
        private float _filmRadius, _filmDepth, _filmPlane;
        private float _dryTime, _bondRadiusSq, _grip;
        private const float DryGripAcceleration = 13f;
        private CorrodibleMetal _releasedSurface;
        private float _unloadedTime;

        private void ReleasePartner()
        {
            AttachedMetal = null;
            _carrier = _passenger = -1;
            _dryTime = 0f;
            _releasedSurface = null;
            _filmAge = SpinLoad = _flingAge = 0f;
            _flung = _coasting = false;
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
        // the fluid sort. Track the wet surface, not a fixed point on the part.
        private void PreparePassenger()
        {
            if (_recallPeel > 0f)
            {
                _recallPeel += Time.fixedDeltaTime / WetFilmJob.RecallTime;
                if (_recallPeel >= 1f || !AttachedMetal) BeginGather();
            }
            _carrier = _passenger = -1;
            _leavingGroup = -1;
            if (_departureTime > 0f)
            {
                _departureTime -= Time.fixedDeltaTime;
                if (_departureTime > 0f && _splitSession)
                    EaseClearance(_handedOff ? _controlledComponent : PartnerIndex());
                else _departed = null;
            }
            if (!_splitSession || _splitRemaining > .32f || (_flung && !_coasting)) return;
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
            _filmPlane = math.dot(metal.Center, _worldNormal) + _filmDepth;
            _worldAnchor = group.Center;
            float3 step = metal.Center - _lastMetalCenter;
            if (math.lengthsq(step) > 9f)
            {
                ReleasePartner();
                return;
            }

            _lastMetalCenter = metal.Center;
            _partnerTarget = group.Center.xz;
            metal.SurfaceVelocity = step / Time.fixedDeltaTime;
            float3 omega = AngularVelocity(_lastRotation, metal.Rotation, Time.fixedDeltaTime);
            _lastRotation = metal.Rotation;
            metal.AngularVelocity = omega;
            float3 tangent = math.cross(omega, group.Center - metal.Center);
            // Required centripetal acceleration grows with radius and the
            // square of angular speed. Thin remaining patches fail sooner.
            float demand = math.length(math.cross(omega, tangent)) * PBF_Utils.Scale;
            SpinLoad = demand / math.lerp(DryGripAcceleration, 22f, _grip);
            if (_dryTime >= .12f && _recallPeel <= 0)
            {
                // Losing the last tooth also carries momentum. Otherwise the
                // parked group falls straight back into the spinning teeth.
                LaunchPassenger(index, group, metal.SurfaceVelocity + tangent, SpinLoad >= .8f);
                return;
            }
            _metalContacts[_carrier] = metal;
            var controller = _controllerBuffer[index];
            controller.Adhered = true;
            controller.FreeFall = false;
            controller.Center = group.Center;
            controller.Radius = _filmRadius;
            controller.Velocity = (metal.SurfaceVelocity + tangent) * StepScale;
            controller.Spin = omega * StepScale;
            controller.ReturnDrive = math.lerp(.14f, .48f, _grip) / substeps;
            _controllerBuffer[index] = controller;
        }

        private void UpdateFilm()
        {
            if (_carrier < 0) return;
            _filmAge += Time.fixedDeltaTime;
            float3 pull = math.normalizesafe((float3)trans.position * PBF_Utils.InvScale - _worldAnchor);
            pull = math.normalizesafe(pull + _worldNormal * .85f, _worldNormal);
            new WetFilmJob
            {
                Particles = _particles, Velocity = _velocityBuffer, Contacts = _filmContacts,
                Surface = _metalContacts[_carrier], Center = _worldAnchor, Normal = _worldNormal,
                Radius = _filmRadius, Passenger = _passenger, Age = _filmAge, Dt = Time.fixedDeltaTime,
                SpeedToWorld = PBF_Utils.Scale / StepScale, Pull = pull, Recall = _recallPeel,
                DropBudget = _filmAge >= _nextDrop && _recallPeel == 0 && !Splitting
                    ? math.min(5, _dropAllowance - ShedParticles) : 0,
                Result = _filmSample
            }.Run();
            int released = _filmSample[0].Released;
            if (released == 0) return;
            ShedParticles += released;
            _nextDrop = _filmAge + .14f;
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
            float3 launch = surfaceSpeed * PBF_Utils.Scale + _worldNormal * 1.7f;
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
            // Enter on the first metal tick so Mono compiles this path before the first split.
            if (_passenger < 0) return;
            if (_carrier >= 0)
            {
                var metal = _metalContacts[_carrier];
                int required = math.max(4, _componentsBuffer[_passenger].ParticleCount / 16);
                // A broad but freshly touched surface cannot sustain full load.
                // The last bridges fail from local loss of wetting, not an RPM switch.
                float support = math.min(metal.PartnerHits, _filmSample[0].Grip);
                _grip = math.saturate(support / (required * 3f));
                _dryTime = support >= required || _filmAge < .15f ? 0f : _dryTime + Time.fixedDeltaTime;
                if (!AttachedMetal || AttachedMetal.Consumed || AttachedMetal.IsCarried ||
                    !AttachedMetal.isActiveAndEnabled) ReleasePartner();
                return;
            }
            int best = -1, hits = math.max(4, _componentsBuffer[_passenger].ParticleCount / 100);
            for (int i = 0; i < _metals.Count; i++)
            {
                int count = _metalContacts[i].PartnerHits;
                // A gap between fast gear teeth is not a new landing. Wait
                // for clearance, then require a dry patch to bear the load.
                if (_releasedSurface && _metals[i] == _releasedSurface)
                {
                    if (_coasting) continue;
                    var c = _metalContacts[i];
                    quaternion previous = _lastRotation;
                    _lastRotation = c.Rotation;
                    if (_unloadedTime < .25f)
                    {
                        _unloadedTime = count == 0 ? _unloadedTime + Time.fixedDeltaTime : 0f;
                        continue;
                    }
                    if (count < hits) continue;
                    float3 omega = AngularVelocity(previous, c.Rotation, Time.fixedDeltaTime);
                    float3 arm = c.PartnerPoint / count - c.Center;
                    if (c.Oriented) arm = math.rotate(c.Rotation, arm);
                    float demand = math.length(math.cross(omega, math.cross(omega, arm))) * PBF_Utils.Scale;
                    if (demand >= DryGripAcceleration) continue;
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
            // A new surface owns the contact. Stop the free-flight drive
            // before Control rebuilds the passenger controller for this step.
            _flung = _coasting = false;
            _flingAge = _departureTime = 0f;
            _departed = null;
            _leavingGroup = -1;
            float3 axes = math.abs(_normal);
            if (math.cmax(axes) > .8f)
                _normal = math.select(float3.zero, math.sign(_normal), axes > .8f);
            _filmDepth = math.dot(point - surface.Center, _normal);
            // Limit stray tails, leaving the interior free to spread.
            float size = math.saturate((blob.ParticleCount / (float)PBF_Utils.Num - MinShare) / (.5f - MinShare));
            _filmRadius = math.lerp(4.4f, 6.1f, size);
            float reach = _filmRadius + 1.3f;
            _bondRadiusSq = reach * reach;
            _lastMetalCenter = surface.Center;
            _lastRotation = surface.Rotation;
            _worldAnchor = blob.Center;
            _worldNormal = math.rotate(surface.Rotation, _normal);
            _filmPlane = math.dot(surface.Center, _worldNormal) + _filmDepth;
            AttachedMetal = _metals[best];
            _filmAge = _nextDrop = 0;
            // Cap shedding per split, even after a second landing. Keep the
            // main mass playable and within the normal reunion tolerance.
            _dropAllowance = blob.ParticleCount * 8 / 100;
            _grip = 1f;
            _releasedSurface = null;
            _dryTime = 0f;
        }

        private Vector3 ClearAttachedSurface(Vector3 destination)
        {
            // The film can bend around teeth. Allow room for the steering
            // sphere beyond the lip, even if the original hit was recessed.
            float clearance = _playerClearance + .07f -
                (math.dot((float3)destination, _worldNormal) - _filmPlane) * PBF_Utils.Scale;
            return destination + (Vector3)_worldNormal * math.clamp(clearance, _playerClearance, _playerClearance * 1.6f);
        }
    }
}

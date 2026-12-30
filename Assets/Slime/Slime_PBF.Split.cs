using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Slime
{
    public partial class Slime_PBF
    {
        private const int MinPlayable = PBF_Utils.Num / 6;
        internal const float MinShare = .20f, MaxShare = .75f;
        private const float CastDistance = 2.5f;
        private const float AirDrag = .55f;
        private float _splitRemaining;
        private bool _splitSession;
        private float2 _partnerTarget;
        private readonly Collider[] _landingHits = new Collider[12];
        public bool PartnerFlying => _flung;
        public bool InAirControl { get; private set; }

        // A few particles can graze the top of a tooth during a transfer.
        // Keep the same support threshold on both sides of the switch.
        internal static bool HasStandingSupport(in Effects.Component body, bool afterHandoff) =>
            body.ParticleCount > 0 && body.SupportCount * (afterHandoff ? 20 : 100) >= body.ParticleCount;

        // Measure once on transfer, after this step's collision response. In
        // particular, a late catch must inherit the descent, not launch speed.
        private Vector3 FlightVelocity(int group)
        {
            float3 sum = 0;
            int count = 0;
            for (int i = 0; i < _particles.Length; i++)
            {
                if (_particles[i].ID != group || _particles[i].PeelTicks > 0) continue;
                sum += _velocityBuffer[i];
                count++;
            }
            return sum * (PBF_Utils.Scale / (StepScale * math.max(1, count)));
        }

        internal static Vector3 SteerFlight(Vector3 velocity, Vector3 input, float dt)
        {
            // No input gives a coasting arc. Steer horizontally without
            // changing the height or applying another take-off impulse.
            float y = velocity.y;
            velocity.y = 0;
            velocity = Vector3.ClampMagnitude(velocity * Mathf.Exp(-AirDrag * dt) + input * (5f * dt), 5.85f);
            velocity.y = y;
            return velocity;
        }

        internal void MoveStaticBox(int index, Vector3 center)
        {
            if (!_colliderBuffer.IsCreated || (uint)index >= (uint)_staticBoxCount) return;
            var box = _colliderBuffer[index];
            box.Center = (float3)center * PBF_Utils.InvScale;
            _colliderBuffer[index] = box;
            _windowExtent = new float3(-1f);
        }

        // Each resting component can weigh on only one plate. Use its measured
        // contact and mass, so a remote speck or a jump over the pad won't count.
        internal float LoadOnPad(float x, float z, float radius)
        {
            if (!_componentsBuffer.IsCreated) return 0f;
            int weight = 0;
            for (int i = 0; i < _componentsBuffer.Length; i++)
            {
                var c = _componentsBuffer[i];
                if (c.SupportCount * 100 < c.ParticleCount || c.BoundsMin.y + ccaBoundsPadding > 1.1f) continue;
                float2 offset = c.Center.xz * PBF_Utils.Scale - new float2(x, z);
                if (math.lengthsq(offset) <= radius * radius) weight = math.max(weight, c.ParticleCount);
            }
            return weight / (float)PBF_Utils.Num;
        }

        internal bool StandingOnDeck(Bounds deck)
        {
            if (InAirControl || Gathering || ControlledParticleCount < MinPlayable) return false;
            var c = _componentsBuffer[_controlledComponent];
            if (c.Body != 1 || c.SupportCount * 50 < c.ParticleCount) return false;
            // A lip can briefly spread onto the deck while the player is
            // sliding down its side. Require both the body and its steering sphere.
            Vector3 player = _playerBody.position;
            if (math.abs(player.y - deck.max.y - _playerClearance) > .08f ||
                math.abs(player.x - deck.center.x) >= deck.extents.x ||
                math.abs(player.z - deck.center.z) >= deck.extents.z) return false;
            Vector3 center = c.Center * PBF_Utils.Scale;
            float feet = (c.BoundsMin.y + ccaBoundsPadding) * PBF_Utils.Scale;
            return math.abs(feet - deck.max.y) < .15f &&
                math.abs(center.x - deck.center.x) < deck.extents.x - .10f &&
                math.abs(center.z - deck.center.z) < deck.extents.z - .10f;
        }

        public bool Splitting => _splitRemaining > 0f;
        public int PlayableBlobCount
        {
            get
            {
                int count = 0;
                if (_componentsBuffer.IsCreated)
                    for (int i = 0; i < _componentsBuffer.Length; i++)
                        if (_componentsBuffer[i].ParticleCount >= MinPlayable) count++;
                return count;
            }
        }

        // Sort just the controlled body once per release. Particle count gives
        // the requested mass even when the visible surface is asymmetric.
        [BurstCompile]
        internal struct DivideJob : IJob
        {
            public NativeArray<Particle> Particles;
            public NativeArray<int2> Scratch;
            public float3 Direction, Origin;
            public int Source, Child, ChildCount;

            public void Execute()
            {
                int n = 0;
                for (int i = 0; i < Particles.Length; i++)
                {
                    var p = Particles[i];
                    if (p.ID != Source) continue;
                    float along = math.dot(p.Position - Origin, Direction);
                    Scratch[n++] = new int2((int)(along * 10000f), i);
                }
                Scratch.GetSubArray(0, n).Sort(new PBF_Utils.Int2Comparer());
                for (int k = math.max(0, n - ChildCount); k < n; k++)
                {
                    int i = Scratch[k].y;
                    var p = Particles[i];
                    p.ID = Child;
                    p.Body = 1;
                    Particles[i] = p;
                }
            }
        }

        internal static int SplitCount(int count, float fraction) =>
            math.clamp((int)math.round(count * math.clamp(fraction, MinShare, MaxShare)), MinPlayable, count - MinPlayable);

        internal bool AimSplit(Vector3 direction, float fraction, out Vector3 target, out float distance)
        {
            Vector3 start = _playerBody.position;
            distance = CastDistance;
            if (Physics.SphereCast(start + Vector3.up * .12f, .24f, direction, out var hit,
                    distance, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                distance = hit.distance - math.lerp(.025f, .10f, math.saturate((fraction - MinShare) / .30f));
            target = start + direction * distance;
            return distance >= 1.25f;
        }

        public bool TrySplit(Vector3 worldDirection, float fraction = .5f)
        {
            if (!isActiveAndEnabled || !math.isfinite(fraction) || Splitting || Gathering || _particlesRelocated || _childMass > 0 ||
                ControlledParticleCount < MinPlayable * 2 || PlayableBlobCount != 1 ||
                Time.fixedTime - _lastGrounded > GroundGrace) return false;
            var source = _componentsBuffer[_controlledComponent];
            if (source.SupportCount * 100 < source.ParticleCount) return false;
            int childCount = SplitCount(source.ParticleCount, fraction);
            worldDirection.y = 0;
            if (worldDirection.sqrMagnitude < .001f) return false;
            worldDirection.Normalize();
            if (!AimSplit(worldDirection, fraction, out var target, out float distance)) return false;

            FinishPrediction(); // The split reuses the cell sort scratch array.
            new DivideJob
            {
                Particles = _particles, Scratch = _hashes, Origin = source.Center,
                Direction = worldDirection, Source = _controlledComponent, Child = _controllerBuffer.Length,
                ChildCount = childCount
            }.Run();
            DivideChemistry(childCount, source.ParticleCount);
            ShedParticles = 0;
            _partnerTarget = ((float3)target).xz * PBF_Utils.InvScale;
            _splitSession = true;
            _splitRemaining = distance / math.min(4.1f, 2.4f / StepScale) + .22f;
            var child = _controllerBuffer[_controlledComponent];
            GuidePartner(ref child, source);
            _controllerBuffer.Add(child);
            return true;
        }

        private void GuidePartner(ref ParticleController controller, Effects.Component group)
        {
            if (_flung)
            {
                // Parking must not brake the projectile or recall it to the
                // gear. Establish a new parking spot on the first landing.
                _partnerTarget = group.Center.xz;
                _flingAge += Time.fixedDeltaTime;
                if (_flingAge < .17f || !HasStandingSupport(group, _coasting))
                {
                    controller.Center = group.Center;
                    controller.FreeFall = true;
                    controller.Concentration = concentration * .86f;
                    controller.TailPull = .9f;
                    // Carry the launch momentum rather than pulling toward a
                    // stationary controller in midair. Gravity owns vertical speed.
                    float2 speedXZ;
                    if (_coasting)
                    {
                        _coastVelocity *= math.exp(-AirDrag * Time.fixedDeltaTime);
                        speedXZ = _coastVelocity;
                    }
                    else speedXZ = ((float3)LastFlingVelocity).xz * math.exp(-.75f * _flingAge);
                    controller.Velocity.xz = speedXZ * (PBF_Utils.InvScale * StepScale);
                    controller.ReturnDrive = .16f / substeps;
                    return;
                }
                _flung = _coasting = false;
            }
            float2 delta = _partnerTarget - group.Center.xz;
            float distance = math.length(delta);
            // Let a real impact dislodge a parked partner. Do not pull it
            // across the map or back up onto a platform it fell from.
            if (!Splitting && distance > 8f)
            {
                _partnerTarget = group.Center.xz;
                delta = float2.zero;
            }
            controller.Center.xz = group.Center.xz + math.clamp(delta, -1.5f, 1.5f);
            controller.Center.y = group.BoundsMin.y + ccaBoundsPadding + 1.1f;
            controller.Concentration = concentration * .78f;
            controller.TailPull = .9f;
            float speed = Splitting ? 4.65f : 1.1f;
            controller.Velocity.xz = math.normalizesafe(delta) *
                (math.min(speed * PBF_Utils.InvScale, distance * 10f) * StepScale);
            controller.ReturnDrive = (Splitting ? .52f : .18f) / substeps;
        }

        private void EndSplit()
        {
            InAirControl = false;
            _recallPeel = 0;
            ReleasePartner();
            if (Splitting) _particlesRelocated = true;
            _splitSession = false;
            _splitRemaining = 0f;
        }

        private int PartnerIndex()
        {
            int best = -1;
            if (!_componentsBuffer.IsCreated || _controlledComponent < 0 || _particlesRelocated) return best;
            float bestScore = float.NegativeInfinity;
            int minimum = _splitSession && (_recallPeel > 0 || AttachedMetal || _flung)
                ? MinPlayable / 2 : MinPlayable;
            for (int i = 0; i < _componentsBuffer.Length; i++)
            {
                var c = _componentsBuffer[i];
                if (i == _controlledComponent || c.ParticleCount < minimum) continue;
                // After an impact, keep the partner at its station. A loose
                // fragment must not compete for the same steering target.
                float score = _splitSession ? -math.distancesq(c.Center.xz, _partnerTarget) : c.ParticleCount;
                if (score <= bestScore) continue;
                best = i;
                bestScore = score;
            }
            return best;
        }

        internal bool TryGetPartner(out Vector3 center)
        {
            int index = PartnerIndex();
            center = index < 0 ? Vector3.zero : (Vector3)(_componentsBuffer[index].Center * PBF_Utils.Scale);
            return index >= 0;
        }

        public bool TrySwitchBlob()
        {
            if (!isActiveAndEnabled || Splitting || Gathering || _particlesRelocated ||
                _controlledComponent < 0) return false;
            int next = PartnerIndex();
            if (next < 0) return false;
            var partner = _componentsBuffer[next];
            Vector3 destination = partner.Center * PBF_Utils.Scale;
            if (AttachedMetal) destination = ClearAttachedSurface(destination);
            bool catching = _flung;
            if (catching && _departed)
            {
                // Just after release the outer skin can clear a tooth before
                // the steering sphere. Move only the sphere out of that face.
                float gap = (math.dot(partner.Center, _worldNormal) - _filmPlane) * PBF_Utils.Scale;
                destination += (Vector3)_worldNormal * math.clamp(_playerClearance + .04f - gap, 0, .32f);
            }
            destination.y = math.max(destination.y,
                (partner.BoundsMin.y + ccaBoundsPadding - 1f) * PBF_Utils.Scale + _playerClearance);
            int hits = Physics.OverlapSphereNonAlloc(destination, _playerClearance * .95f, _landingHits,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            if (hits == _landingHits.Length) return false;
            for (int i = 0; i < hits; i++)
            {
                var other = _landingHits[i];
                if (other.attachedRigidbody == _playerBody || other.TryGetComponent<SlimeFlowPost>(out _)) continue;
                return false;
            }
            Vector3 inherited = catching ? FlightVelocity(next) : Vector3.zero;
            if (catching)
            {
                _flung = _coasting = false;
                _handedOff = true;
                _trackFlight = true;
            }
            else if (InAirControl)
            {
                // On returning control to the parked body keep the velocity
                // *after* steering. The old launch impulse is already spent.
                _coastVelocity = ((float3)FlightVelocity(_controlledComponent)).xz;
                _flung = _coasting = true;
                _handedOff = false;
                _trackFlight = true;
            }
            else if (AttachedMetal) Disembark(next, true);
            else ReleasePartner();
            InAirControl = catching;
            _partnerTarget = _componentsBuffer[_controlledComponent].Center.xz;
            _hasControl = true;
            _controlCenter = partner.Center;
            _controlledComponent = next;
            FollowControlledBody();
            _ticksSinceControlSwitch = 0;
            _lastGrounded = float.NegativeInfinity;
            _snapEye = true;
            _playerBody.linearVelocity = Vector3.zero;
            PlacePlayer(destination);
            if (catching) _velocity = _playerBody.linearVelocity = inherited;
            if (trans.TryGetComponent<ControllerTest>(out var camera)) camera.OnBlobChanged();
            return true;
        }
    }
}

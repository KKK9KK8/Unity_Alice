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
        private const float CastDistance = 2.5f;
        private float _splitRemaining;
        private bool _splitSession;
        private float2 _partnerTarget;
        private readonly Collider[] _landingHits = new Collider[12];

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

        // Use the solver's idle sort buffer once per key press. A median split
        // has equal mass even when the visible surface is asymmetric.
        [BurstCompile]
        internal struct DivideJob : IJob
        {
            public NativeArray<Particle> Particles;
            public NativeArray<int2> Scratch;
            public float3 Direction, Origin;
            public int Source, Child;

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
                for (int k = (n + 1) / 2; k < n; k++)
                {
                    int i = Scratch[k].y;
                    var p = Particles[i];
                    p.ID = Child;
                    Particles[i] = p;
                }
            }
        }

        public bool TrySplit(Vector3 worldDirection)
        {
            if (!isActiveAndEnabled || Splitting || Gathering || _particlesRelocated ||
                ControlledParticleCount < MinPlayable * 2 || PlayableBlobCount != 1 ||
                Time.fixedTime - _lastGrounded > GroundGrace) return false;
            var source = _componentsBuffer[_controlledComponent];
            if (source.SupportCount * 100 < source.ParticleCount) return false;
            worldDirection.y = 0;
            if (worldDirection.sqrMagnitude < .001f) return false;
            worldDirection.Normalize();
            Vector3 start = _playerBody.position;
            float distance = CastDistance;
            if (Physics.SphereCast(start + Vector3.up * .12f, .24f, worldDirection, out var hit,
                    distance, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                distance = hit.distance - .10f;
            if (distance < 1.25f) return false;

            new DivideJob
            {
                Particles = _particles, Scratch = _hashes, Origin = source.Center,
                Direction = worldDirection, Source = _controlledComponent, Child = _controllerBuffer.Length
            }.Run();
            _partnerTarget = ((float3)(start + worldDirection * distance)).xz * PBF_Utils.InvScale;
            _splitSession = true;
            _splitRemaining = distance / math.min(4.1f, 2.4f / StepScale) + .22f;
            var child = _controllerBuffer[_controlledComponent];
            GuidePartner(ref child, source);
            _controllerBuffer.Add(child);
            return true;
        }

        private void GuidePartner(ref ParticleController controller, Effects.Component group)
        {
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
            if (Splitting) _particlesRelocated = true;
            _splitSession = false;
            _splitRemaining = 0f;
        }

        private int PartnerIndex()
        {
            int best = -1;
            if (!_componentsBuffer.IsCreated || _controlledComponent < 0 || _particlesRelocated) return best;
            float bestScore = float.NegativeInfinity;
            for (int i = 0; i < _componentsBuffer.Length; i++)
            {
                var c = _componentsBuffer[i];
                if (i == _controlledComponent || c.ParticleCount < MinPlayable) continue;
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
            _partnerTarget = _componentsBuffer[_controlledComponent].Center.xz;
            _hasControl = true;
            _controlCenter = partner.Center;
            _controlledComponent = next;
            _ticksSinceControlSwitch = 0;
            _lastGrounded = float.NegativeInfinity;
            _snapEye = true;
            _playerBody.linearVelocity = Vector3.zero;
            PlacePlayer(destination);
            if (trans.TryGetComponent<ControllerTest>(out var camera)) camera.OnBlobChanged();
            return true;
        }
    }
}

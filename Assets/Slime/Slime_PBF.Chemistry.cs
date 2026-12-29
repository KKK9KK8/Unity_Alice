using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Slime
{
    public partial class Slime_PBF
    {
        private MetalCorrosionDemo _chemistry;
        private int _childMass, _parentMass, _joinedTicks;
        private float3 _parentPosition, _childPosition, _previousChildPosition;
        private float ChildShare => _childMass / (float)(_childMass + _parentMass);
        internal bool ShowsSecondSupply => _chemistry && _chemistry.OtherAcid != null;

        private void DivideChemistry(int child, int total)
        {
            _childMass = child;
            _parentMass = total - child;
            _joinedTicks = 0;
            _parentPosition = _childPosition = trans.position;
            _lastTint1 = _lastTint0;
            if (_chemistry) _chemistry.Divide(ChildShare);
        }

        [BurstCompile]
        private struct MergeLabelsJob : IJob
        {
            public NativeArray<Particle> Particles;
            public void Execute()
            {
                for (int i = 0; i < Particles.Length; i++)
                {
                    var p = Particles[i];
                    p.Body = 0;
                    Particles[i] = p;
                }
            }
        }

        private void JoinChemistry(bool rebuilding)
        {
            if (_childMass == 0) return;
            if (_chemistry) _chemistry.Combine(ChildShare);
            if (rebuilding) _lastTint1 = _lastTint0;
            if (!rebuilding) new MergeLabelsJob { Particles = _particles }.Run();
            _childMass = _parentMass = _joinedTicks = 0;
        }

        // Only freshly measured connectivity counts. P starts a recall;
        // it can take several seconds before the two bodies actually meet.
        private void CheckMixture()
        {
            if (_childMass == 0) return;
            _previousChildPosition = _childPosition;
            int biggestParent = 0, biggestChild = 0;
            bool joined = false;
            for (int i = 0; i < _componentsBuffer.Length; i++)
            {
                var c = _componentsBuffer[i];
                int child = c.ChildParticles, parent = c.ParticleCount - child;
                if (parent > biggestParent)
                {
                    biggestParent = parent;
                    _parentPosition = c.Center * PBF_Utils.Scale;
                }
                if (child > biggestChild)
                {
                    biggestChild = child;
                    _childPosition = c.Center * PBF_Utils.Scale;
                }
                // Don't let a few stray drops prevent a real reunion, or
                // a single exchanged drop drain an entire remote reservoir.
                joined |= 10 * parent >= 9 * _parentMass && 10 * child >= 9 * _childMass;
            }
            _joinedTicks = joined ? _joinedTicks + 1 : 0;
            if (_joinedTicks >= RequiredMergedPasses) JoinChemistry(false);
        }

        private void FollowControlledBody()
        {
            if (!_chemistry || _childMass == 0 || _controlledComponent < 0) return;
            var c = _componentsBuffer[_controlledComponent];
            if (c.ChildParticles * 2 != c.ParticleCount) _chemistry.SelectBody(c.Body);
        }

        // Test actual coverage after a cheap broad phase. Either blob can
        // collect a bottle, but a single vial is credited only once.
        internal int CoveringBody(Vector3 center)
        {
            if (!_particles.IsCreated || _controlledComponent < 0) return -1;
            float3 at = center;
            if (math.distancesq(at, trans.position) > 1.44f &&
                (_childMass == 0 || math.min(math.distancesq(at, _parentPosition),
                    math.distancesq(at, _childPosition)) > 1.44f)) return -1;
            at *= PBF_Utils.InvScale;
            int first = 0, second = 0;
            for (int i = 0; i < _particles.Length; i++)
            {
                var p = _particles[i];
                if (math.distancesq(p.Position, at) >= 2.5f * 2.5f) continue;
                if (p.Body == 1) second++;
                else if (_childMass > 0 || p.ID == _controlledComponent) first++;
            }
            if (math.max(first, second) < 6) return -1;
            return first >= second ? 0 : 1;
        }

        private void RefreshChemistryTint()
        {
            if (!_chemistry) return;
            var child = _chemistry.Child;
            RefreshBodyTint(_chemistry.Primary.Weights, child?.Weights ?? float3.zero,
                _parentPosition, _childPosition, child != null);
        }
    }
}

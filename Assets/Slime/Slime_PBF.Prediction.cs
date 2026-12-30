using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Slime
{
    public partial class Slime_PBF
    {
        // Spread the solver work across spare render frames. Only FixedUpdate can
        // publish a result. Live metal adhesion always runs on the fixed tick.
        private enum Prediction { None, Pressure, Substep, SecondPressure, TwoSubsteps }
        private bool _stableContacts;
        private Prediction _pending;
        private JobHandle _prediction;
        private int _fixedFrame, _predictedGroup;
        private float _predictedGravity, _predictedAirGravity;
        private float3 _predictedSettings, _predictedWindowCenter, _predictedWindowExtent;
        private NativeArray<Particle> _inputParticles, _predictedParticles;
        private NativeArray<byte> _predictedSupport;
        private NativeArray<float3> _inputVelocities, _predictedVelocities;
        private NativeList<ParticleController> _inputControllers;
        private NativeList<MyBoxCollider> _predictedBoxes, _predictedStatics;
        private NativeList<MetalContact> _predictedMetals;

        private void InitializePrediction(int count)
        {
            _predictedSupport = new NativeArray<byte>(count, Allocator.Persistent);
            _inputParticles = new NativeArray<Particle>(count, Allocator.Persistent);
            _inputVelocities = new NativeArray<float3>(count, Allocator.Persistent);
            _predictedParticles = new NativeArray<Particle>(count, Allocator.Persistent);
            _predictedVelocities = new NativeArray<float3>(count, Allocator.Persistent);
            _inputControllers = new NativeList<ParticleController>(16, Allocator.Persistent);
            _predictedBoxes = new NativeList<MyBoxCollider>(Allocator.Persistent);
            _predictedStatics = new NativeList<MyBoxCollider>(Allocator.Persistent);
            _predictedMetals = new NativeList<MetalContact>(Allocator.Persistent);
        }

        private void DisposePrediction()
        {
            FinishPrediction();
            if (_predictedSupport.IsCreated) _predictedSupport.Dispose();
            if (_inputParticles.IsCreated) _inputParticles.Dispose();
            if (_inputVelocities.IsCreated) _inputVelocities.Dispose();
            if (_predictedParticles.IsCreated) _predictedParticles.Dispose();
            if (_predictedVelocities.IsCreated) _predictedVelocities.Dispose();
            if (_inputControllers.IsCreated) _inputControllers.Dispose();
            if (_predictedBoxes.IsCreated) _predictedBoxes.Dispose();
            if (_predictedStatics.IsCreated) _predictedStatics.Dispose();
            if (_predictedMetals.IsCreated) _predictedMetals.Dispose();
        }

        // No carrier means no projected film samples are read or written.
        // The support flags, like particles, stay private until accepted.
        private bool CanPredictContacts => substeps > 1 && _carrier < 0 && _leavingGroup < 0;
        private float3 ContactSettings => new float3(StepScale, viscosityStrength, cohesion);

        private void PreparePrediction()
        {
            // Leave room for the GPU surface rebuild at the start of the tick.
            int elapsed = Time.frameCount - _fixedFrame;
            if (elapsed < 3) return;
            if (_pending == Prediction.None)
            {
                _inputParticles.CopyFrom(_particles);
                _inputVelocities.CopyFrom(_velocityBuffer);
                _inputControllers.CopyFrom(_controllerBuffer);
                _predictedGravity = gravity;
                _predictedAirGravity = AirGravity;
                _prediction = Predict(_inputParticles, _inputVelocities, _inputControllers,
                    _particlesTemp, 0, default);
                _pending = Prediction.Pressure;
            }
            else if (_pending == Prediction.Pressure && elapsed >= 4 && CanPredictContacts && _prediction.IsCompleted)
            {
                _prediction.Complete();
                RefreshStaticWindow();
                _predictedBoxes.CopyFrom(_colliderBuffer);
                _predictedStatics.CopyFrom(_nearbyStatics);
                _predictedMetals.CopyFrom(_metalContacts);
                // SyncMetalBoxes rebuilds inputs without last tick's contact counts.
                // Discard only the job outputs on the private copy before comparison.
                for (int i = 0; i < _predictedMetals.Length; ++i)
                    _predictedMetals.ElementAt(i).ClearContactResults();
                _predictedSettings = ContactSettings;
                _predictedWindowCenter = _windowCenter;
                _predictedWindowExtent = _windowExtent;
                _predictedGroup = _controlledComponent;
                _predictedParticles.CopyFrom(_particlesTemp);
                _prediction = ResolveContacts(0, default, predicting: true);
                _pending = Prediction.Substep;
            }
            else if (_pending == Prediction.Substep && elapsed >= 5 && _stableContacts &&
                     _prediction.IsCompleted && CanPredictContacts &&
                     gravity == _predictedGravity && AirGravity == _predictedAirGravity)
            {
                _prediction.Complete();
                _prediction = Predict(_predictedParticles, _predictedVelocities, _inputControllers,
                    _particlesTemp, 1, default);
                _pending = Prediction.SecondPressure;
            }
            else if (_pending == Prediction.SecondPressure && elapsed >= 6 && substeps == 2 &&
                     _prediction.IsCompleted && SameContactSettings())
            {
                _prediction.Complete();
                _predictedParticles.CopyFrom(_particlesTemp);
                _prediction = ResolveContacts(1, default, predicting: true);
                _pending = Prediction.TwoSubsteps;
            }
            else return;
            JobHandle.ScheduleBatchedJobs();
        }

        private void FinishPrediction()
        {
            if (_pending == Prediction.None) return;
            _prediction.Complete();
            _pending = Prediction.None;
        }

        // A byte comparison is conservative (even differing padding causes a
        // miss) and catches impulses, resets and edits without per-input hooks.
        private static unsafe bool SameInputs<T>(NativeArray<T> a, NativeArray<T> b) where T : unmanaged =>
            a.Length == b.Length && (a.Length == 0 || UnsafeUtility.MemCmp(a.GetUnsafeReadOnlyPtr(),
                b.GetUnsafeReadOnlyPtr(), a.Length * UnsafeUtility.SizeOf<T>()) == 0);

        private bool SameContactSettings() =>
            CanPredictContacts && _predictedGroup == _controlledComponent &&
            math.all(ContactSettings == _predictedSettings) &&
            math.all(_windowCenter == _predictedWindowCenter) && math.all(_windowExtent == _predictedWindowExtent);

        private Prediction ConsumePrediction()
        {
            var ready = _pending;
            if (ready == Prediction.None) return ready;
            FinishPrediction();
            if (gravity != _predictedGravity || AirGravity != _predictedAirGravity ||
                !SameInputs(_inputControllers.AsArray(), _controllerBuffer.AsArray()) ||
                !SameInputs(_inputVelocities, _velocityBuffer) || !SameInputs(_inputParticles, _particles))
                return Prediction.None;

            if (ready != Prediction.Pressure && SameContactSettings() &&
                (ready != Prediction.TwoSubsteps || substeps == 2) &&
                SameInputs(_predictedBoxes.AsArray(), _colliderBuffer.AsArray()) &&
                SameInputs(_predictedStatics.AsArray(), _nearbyStatics.AsArray()) &&
                SameInputs(_predictedMetals.AsArray(), _metalContacts.AsArray()))
            {
                _stableContacts = true;
                // A completed pressure pass leaves its grid and projected
                // positions ready for ResolveContacts on the fixed tick.
                if (ready == Prediction.SecondPressure)
                    _particles.CopyFrom(_particlesTemp);
                else
                {
                    _particles.CopyFrom(_predictedParticles);
                    _velocityBuffer.CopyFrom(_predictedVelocities);
                    if (ready == Prediction.TwoSubsteps) _support.CopyFrom(_predictedSupport);
                }
                return ready;
            }

            // The second pass overwrites the first pass's grid. On a miss, run
            // both steps from live data and keep the first grid next time until
            // we see stable inputs again (e.g. when a moving platform stops).
            if (ready != Prediction.Pressure) _stableContacts = false;
            if (ready == Prediction.SecondPressure || ready == Prediction.TwoSubsteps) return Prediction.None;

            _particles.CopyFrom(_particlesTemp);
            return Prediction.Pressure;
        }
    }
}

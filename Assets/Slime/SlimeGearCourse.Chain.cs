using UnityEngine;

namespace Slime
{
    public sealed partial class SlimeGearCourse
    {
        private static readonly Vector3 Hub = new(-15.25f, 2f, 9.82f);
        private static readonly Vector3 ChainDeck = new(-11.55f, .675f, 9.27f);
        // Horizontal displacement from the axle in metres, on the lower arc.
        private const float RampStart = -.23f;
        private const float CruiseRpm = 24f;
        private static readonly Vector3 ApproachView = new(-17.62f, 1.58f, 9.65f);
        private static readonly Vector3 LandingView = new(-13.40f, 1.64f, 9.25f);
        private Transform _secondRoot;
        private Rigidbody _secondMotor;
        private SlimeGearArt _secondArt;
        private bool _chain, _onSecond, _accelerating;
        private float _angle2, _secondAge, _travel;
        private Vector3 _chainFocus;
        internal bool ChainActive => RelayActive && _chain;
        public CorrodibleMetal SecondRotor { get; private set; }
        public float SecondRpm { get; private set; }
        public void EnterChainRelay() => BeginRelay(false, true);

        private void ResetSecondRotor()
        {
            if (!_secondRoot)
            {
                _secondRoot = new GameObject("Relay gear station").transform;
                _secondRoot.SetParent(transform, false);
                _secondRoot.position = new Vector3(Hub.x, 0f, Hub.z - 2.5f);
                SecondRotor = GetComponent<MetalCorrosionDemo>().CreateRotor(_secondRoot, "接力齿轮", Hub.y);
                _secondArt = new SlimeGearArt(_secondRoot, SecondRotor.transform, Hub.y);
                _secondMotor = SecondRotor.gameObject.AddComponent<Rigidbody>();
                _secondMotor.isKinematic = true;
                _secondMotor.useGravity = false;
                _slime.RegisterMetal(SecondRotor);
            }
            else
            {
                _secondRoot.gameObject.SetActive(true);
                _secondMotor.rotation = SecondRotor.transform.rotation = Quaternion.identity;
                SecondRotor.Restore();
            }
            _onSecond = _accelerating = false;
            _angle2 = _secondAge = SecondRpm = _travel = 0f;
            _chainFocus = ApproachView;
            _slowFling = _slime.FlingCount;
        }

        private void AdvanceChain()
        {
            if (_leg == Leg.Coasting)
            {
                if (_slime.AttachedMetal == SecondRotor)
                {
                    _onSecond = true;
                    _leg = Leg.SecondTurn;
                }
                else if (_slime.InAirControl) _leg = Leg.Steering;
                else if (!_slime.PartnerFlying || _slime.Gathering) _leg = Leg.Missed;
            }
            if (_leg != Leg.SecondTurn) return;
            _secondAge += Time.fixedDeltaTime;
            if (_lastFling != _slime.FlingCount)
            {
                _lastFling = _slime.FlingCount;
                _leg = _slime.InAirControl ? Leg.Steering : Leg.Airborne;
            }
            else if (_slime.AttachedMetal != SecondRotor || _slime.Gathering || _secondAge > 6f)
                _leg = Leg.Missed;
        }

        private void DriveSecondRotor()
        {
            float target = 0f;
            if (_leg == Leg.SecondTurn)
            {
                // The measured location of the patch controls the motor phase.
                // Its wet contacts still determine if and when the slime leaves.
                if (!_accelerating && _slime.TryGetPartner(out var at))
                {
                    var arm = at - Hub;
                    _accelerating = arm.y < -.85f && arm.x >= RampStart;
                }
                target = _accelerating ? 90f : _secondAge < .52f ? 12f : CruiseRpm;
            }
            SecondRpm = Mathf.MoveTowards(SecondRpm, target, 40f * Time.fixedDeltaTime);
            if (SecondRpm == 0f) return;
            _angle2 = Mathf.Repeat(_angle2 + SecondRpm * 6f * Time.fixedDeltaTime, 360f);
            _secondMotor.MoveRotation(Quaternion.AngleAxis(_angle2, Vector3.forward));
        }

        private void UpdateChainView()
        {
            bool riding = _slime.AttachedMetal == SecondRotor;
            _secondArt.SetState(SecondRpm, riding, riding ? _slime.SpinLoad : 0f);
            // Keep the passenger in view while the player waits on the first
            // pad. After a miss (or a manual switch at the finish), show the
            // actual controlled body again.
            float target = _onSecond ? 1f : 0f;
            if (_leg == Leg.Missed || _leg == Leg.Won)
                target = Mathf.InverseLerp(ApproachView.x, LandingView.x, _slime.trans.position.x);
            _travel = Mathf.MoveTowards(_travel, target, Time.deltaTime);
            _chainFocus = Vector3.Lerp(ApproachView, LandingView, Mathf.SmoothStep(0, 1, _travel));
        }

        private string HandoffCue() => _slime.trans.position.x < Hub.x - 2.5f ?
            "按住 D 向右    ·    准备切回" : "松开 D    ·    现在按 Tab 切回主团";

        private float ChainProgress(float first) => !_onSecond ? .45f * first :
            _leg == Leg.SecondTurn ? .5f + .4f * Mathf.Clamp01(SecondRpm / 46f) : 1f;
    }
}

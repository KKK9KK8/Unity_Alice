using UnityEngine;

namespace Slime
{
    [DefaultExecutionOrder(-90), DisallowMultipleComponent]
    public sealed partial class SlimeGearCourse : MonoBehaviour
    {
        internal static readonly Vector3 StartPoint = new(-20f, 0f, 7.8f);
        private const float Limit = 90f;
        private Slime_PBF _slime;
        private SlimeGmPanel _panel;
        private SlimeGearArt _art;
        private Rigidbody _motor;
        private float _angle, _target = 12f, _messageUntil;
        private int _lastFling, _shownRpm = 999, _shownTarget, _shownDamage;
        private string _readout;
        private GUIStyle _title, _text;
        public float Rpm { get; private set; } = 12f;
        public CorrodibleMetal Rotor { get; private set; }
        private bool Attached => _slime.AttachedMetal == Rotor;

        internal static bool InLane(Vector3 p) =>
            Mathf.Abs(p.x - StartPoint.x) < 5.4f && p.z > 5.5f && p.z < 14.8f;

        private bool InCourse(Vector3 p) => InLane(p) ||
            (_chain && p.x > -19f && p.x < -7.5f && p.z > 5.5f && p.z < 15f);

        internal void Initialize(Transform root, CorrodibleMetal rotor, Slime_PBF slime)
        {
            Rotor = rotor;
            _slime = slime;
            _art = new SlimeGearArt(root, rotor.transform);
            _motor = rotor.gameObject.AddComponent<Rigidbody>();
            _motor.isKinematic = true;
            _motor.useGravity = false;
            BuildDeck(root);
        }

        private void Start() => _panel = FindFirstObjectByType<SlimeGmPanel>();
        private void OnDestroy()
        {
            _art?.Dispose();
            _secondArt?.Dispose();
            _deckArt?.Dispose();
        }

        public void SetRpm(float rpm) => _target = Mathf.Clamp(rpm, -Limit, Limit);

        internal void ResetMotor()
        {
            ExitSkyRelay();
            _angle = _messageUntil = 0f;
            _lastFling = _slime.FlingCount;
            Rpm = _target = 12f;
            _motor.rotation = Quaternion.identity;
            Rotor.transform.rotation = Quaternion.identity;
        }

        public void EnterCourse()
        {
            _slime.ResetParticlesAt(StartPoint + new Vector3(.025f, 0, .225f));
            ResetMotor();
            Rotor.Restore();
            if (_panel) _panel.FoldForRelay();
            if (_slime.trans.TryGetComponent<ControllerTest>(out var driver)) driver.FaceCourse(gear:true);
        }

        private void FixedUpdate()
        {
            if (RelayActive && !AdvanceRelay()) return;
            if (_chain) DriveSecondRotor();
            if (Rotor.Consumed || (!Attached && !InLane(_slime.trans.position))) return;
            Rpm = Mathf.MoveTowards(Rpm, _target, 40f * Time.fixedDeltaTime);
            if (Rpm == 0f) return;
            _angle = Mathf.Repeat(_angle + Rpm * 6f * Time.fixedDeltaTime, 360f);
            _motor.MoveRotation(Quaternion.AngleAxis(_angle, Vector3.forward));
        }

        private void Update()
        {
            if (_chain) UpdateBulletTime();
            if (_panel && _panel.EditingText) return;
            if (Input.GetKeyDown(KeyCode.Alpha6)) EnterCourse();
            if (Input.GetKeyDown(KeyCode.Alpha7))
                EnterSkyRelay(Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift));
            if (Input.GetKeyDown(KeyCode.Alpha8)) EnterChainRelay();
            if (RelayActive)
            {
                if (!InCourse(_slime.trans.position)) ExitSkyRelay();
                else
                {
                    _art.SetState(Rpm, Attached, Attached ? _slime.SpinLoad : 0);
                    if (_chain) UpdateChainView();
                    _deckArt.SetState((!_chain || _onSecond) && (_slime.PartnerFlying || _slime.InAirControl), RelayWon);
                    return;
                }
            }
            if (!InLane(_slime.trans.position) && !Attached) return;
            if (Input.GetKey(KeyCode.Equals) || Input.GetKey(KeyCode.KeypadPlus)) SetRpm(_target + 42f * Time.deltaTime);
            if (Input.GetKey(KeyCode.Minus) || Input.GetKey(KeyCode.KeypadMinus)) SetRpm(_target - 42f * Time.deltaTime);
            if (Input.GetKeyDown(KeyCode.X)) SetRpm(_target == 0f ? -12f : -_target);
            if (Input.GetKeyDown(KeyCode.C)) SetRpm(0f);
            if (Input.GetKeyDown(KeyCode.Z)) SetRpm(12f);
            if (_lastFling != _slime.FlingCount)
            {
                _lastFling = _slime.FlingCount;
                _messageUntil = Time.unscaledTime + 2.6f;
            }
            _art.SetState(Rpm, Attached, Attached ? _slime.SpinLoad : 0);
        }

        private void OnGUI()
        {
            if (!InCourse(_slime.trans.position)) return;
            _title ??= new GUIStyle(GUI.skin.label) { fontSize = 16, fontStyle = FontStyle.Bold };
            _text ??= new GUIStyle(GUI.skin.label) { fontSize = 14 };
            if (RelayActive) { DrawRelay(); return; }
            int rpm = Mathf.RoundToInt(Rpm), target = Mathf.RoundToInt(_target);
            int damage = Mathf.RoundToInt(100 * Rotor.Progress);
            if (rpm != _shownRpm || target != _shownTarget || damage != _shownDamage)
            {
                _shownRpm = rpm;
                _shownTarget = target;
                _shownDamage = damage;
                _readout = $"{rpm} 转/分     目标 {target}     腐蚀 {damage}%";
            }
            Color old = GUI.color;
            Color mint = new(.39f, 1f, .81f);
            GUI.color = new Color(.035f, .075f, .12f, .94f);
            GUI.DrawTexture(new Rect(14,14,292,199), Texture2D.whiteTexture);
            GUI.color = mint;
            GUI.Label(new Rect(29,22,263,25), "06    齿轮试验台            6  重置", _title);
            GUI.color = Color.white;
            GUI.Label(new Rect(29,50,270,23), _readout, _text);
            float requested = GUI.HorizontalSlider(new Rect(29,79,260,20), _target, -Limit, Limit);
            if (requested != _target) SetRpm(Mathf.Round(requested));
            GUI.Label(new Rect(29,93,268,23), "−90            − / +  调速                +90", _text);
            if (GUI.Button(new Rect(29,121,82,26), "Z  低速")) SetRpm(12f);
            if (GUI.Button(new Rect(118,121,82,26), "C  停转")) SetRpm(0f);
            if (GUI.Button(new Rect(207,121,82,26), "X  反转")) SetRpm(_target == 0f ? -12f : -_target);
            bool thrown = Time.unscaledTime < _messageUntil;
            float load = thrown ? 1 : Attached ? Mathf.Clamp01(_slime.SpinLoad) : 0;
            GUI.color = new Color(.18f, .3f, .39f);
            GUI.DrawTexture(new Rect(29,159,260,6), Texture2D.whiteTexture);
            GUI.color = load >= .8f ? new Color(1f,.4f,.25f) : load >= .55f ? new Color(1f,.75f,.23f) : mint;
            if (load > 0f) GUI.DrawTexture(new Rect(29,159,260 * load,6),Texture2D.whiteTexture);
            string hint = Rotor.Consumed ? "齿轮已溶解，按 6 重置" :
                _slime.Gathering ? (Attached ? "正从轮缘剥离" : "正在召回分身和液滴") :
                _slime.PartnerFlying ? "Tab  空中接管     P  召回" :
                _slime.InAirControl ? "已接管    WASD  修正落点" :
                thrown ? "分身已甩出     P 召回" :
                Attached && load >= .8f ? "接近脱落    Z  降速" :
                Attached && _slime.ShedParticles > 0 ? "边缘已甩出液滴    P  召回" :
                Attached ? "已附着    试试调到 29 转/分" :
                _slime.PlayableBlobCount > 1 ? "按 P 合体后再试" : "Q 贴上轮缘调速    7  空中接力";
            GUI.Label(new Rect(29,174,266,25),hint,_text);
            GUI.color = old;
        }
    }
}

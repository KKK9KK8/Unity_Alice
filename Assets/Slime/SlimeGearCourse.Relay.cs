using UnityEngine;

namespace Slime
{
    public sealed partial class SlimeGearCourse
    {
        private enum Leg { Ready, Turning, Airborne, Steering, Coasting, SecondTurn, Landed, Missed, Won }
        private Leg _leg;
        private static readonly Vector3 DeckCenter = new(-16.35f, .675f, 9.60f);
        private static readonly Vector3 Stowed = DeckCenter + Vector3.down * 7f;
        private const float FarOffset = .69f;
        private const float StartRamp = 3.2f, FinalRamp = 4.4f;
        private bool _far;
        internal Vector3 RelayFocus => _chain ? _chainFocus : new(-18.85f + (_far ? .5f * FarOffset : 0f), 1.46f, 9.55f);
        private SlimeSkyDeck _deckArt;
        private ControllerTest _driver;
        private float _cycle, _standing, _landTime;
        private GUIStyle _cue;
        public bool RelayActive { get; private set; }
        public bool RelayWon => RelayActive && _leg == Leg.Won;
        internal BoxCollider Deck { get; private set; }
        internal int DeckIndex = -1;

        private void BuildDeck(Transform root)
        {
            var go = new GameObject("Air relay landing");
            go.transform.SetParent(root, false);
            go.transform.position = Stowed;
            Deck = go.AddComponent<BoxCollider>();
            Deck.size = new Vector3(1.9f, 1.35f, 1.75f);
            go.AddComponent<CameraOccluder>().Mode = CameraOcclusion.Dither;
        }

        private void DeployDeck(bool deploy)
        {
            // The collider needs to be in the solver's initial snapshot, but
            // the extra mesh and palette are only needed in this course.
            if (deploy) _deckArt ??= new SlimeSkyDeck(Deck.transform, Deck.size);
            _deckArt.SetVisible(deploy);
            RelayActive = deploy;
            Deck.transform.position = !deploy ? Stowed :
                _chain ? ChainDeck : DeckCenter + Vector3.right * (_far ? FarOffset : 0f);
            _slime.MoveStaticBox(DeckIndex, Deck.transform.position);
        }

        internal void ExitSkyRelay()
        {
            if (!RelayActive) return;
            StopBulletTime();
            DeployDeck(false);
            if (_chain) _secondRoot.gameObject.SetActive(false);
            _chain = _onSecond = false;
            SetRpm(12f);
        }

        public void EnterSkyRelay(bool far = false)
            => BeginRelay(far, false);

        private void BeginRelay(bool far, bool chain)
        {
            EnterCourse();
            _slime.trans.TryGetComponent(out _driver);
            _far = far;
            _chain = chain;
            if (_chain) ResetSecondRotor();
            DeployDeck(true);
            _leg = Leg.Ready;
            _cycle = _standing = _landTime = 0f;
            // Index the teeth before the split. Waiting at the start should
            // not change which tooth meets the arriving drop.
            _angle = 144f;
            _motor.rotation = Rotor.transform.rotation = Quaternion.AngleAxis(_angle, Vector3.forward);
            Rpm = _target = 0f;
        }

        private bool AdvanceRelay()
        {
            if (_leg == Leg.Ready)
            {
                if (!_slime.Splitting) return false;
                _leg = Leg.Turning;
                Rpm = _target = 12f;
            }
            if (_leg == Leg.Turning)
            {
                // Drive the motor only. Release still depends on the real
                // wet contacts and mass, with no scripted impulse or landing.
                float phase = _cycle + .5f * Time.fixedDeltaTime;
                SetRpm(phase >= FinalRamp ? 90f : phase >= StartRamp ? 29f : 12f);
                _cycle += Time.fixedDeltaTime;
                if (_slime.FlingCount != _lastFling)
                {
                    _lastFling = _slime.FlingCount;
                    _leg = Leg.Airborne;
                }
                else if (_slime.Gathering || Rotor.Consumed || _cycle > 6f || (_cycle > 1.2f && !Attached))
                    _leg = Leg.Missed;
            }
            if (_leg == Leg.Airborne)
            {
                if (_slime.InAirControl) _leg = Leg.Steering;
                else if (!_slime.PartnerFlying) _leg = Leg.Missed;
            }
            if (_leg == Leg.Steering && !_slime.InAirControl)
            {
                if (_chain && !_onSecond)
                    _leg = _slime.PartnerFlying ? Leg.Coasting : Leg.Missed;
                else
                    _leg = _slime.PartnerFlying ? Leg.Airborne : Leg.Landed;
            }
            if (_chain) AdvanceChain();
            if (_leg == Leg.Landed)
            {
                _landTime += Time.fixedDeltaTime;
                _standing = _slime.StandingOnDeck(Deck.bounds) ? _standing + Time.fixedDeltaTime : 0f;
                if (_standing >= .16f) _leg = Leg.Won;
                else if (_landTime >= .55f || _slime.Gathering) _leg = Leg.Missed;
            }
            if (_leg != Leg.Turning) SetRpm(0f);
            return true;
        }

        private void DrawRelay()
        {
            if (Event.current.type != EventType.Repaint) return;
            Color old = GUI.color;
            Color mint = new(.41f, 1f, .82f), gold = new(1f, .78f, .28f);
            Color accent = _leg == Leg.Missed ? new Color(1f,.53f,.35f) :
                _slime.PartnerFlying ? gold : mint;
            GUI.color = new Color(.035f, .075f, .12f, .94f);
            GUI.DrawTexture(new Rect(14,14,260,76), Texture2D.whiteTexture);
            GUI.color = accent;
            GUI.DrawTexture(new Rect(14,14,4,76),Texture2D.whiteTexture);
            GUI.Label(new Rect(32,23,232,25), _chain ? "08     双轮接力          8  重试" :
                _far ? "07    远台    Shift + 7  重试" : "07     空中接力          7  重试", _title);
            GUI.color = Color.white;
            GUI.Label(new Rect(32,52,234,24), _chain ? (_onSecond ? "第二轮    接管后飞上金色高台" : "第一轮    靠近右轮时切回主团") :
                _far ? "空中接管后按住 D 飞向远台" : "落上右侧高台    Shift + 7  远台", _text);
            if (_driver && _driver.ShowingSplitHint) { GUI.color = old; return; }
            // The solver may have just released the passenger later in the
            // same physics tick, before the course sees the new fling count.
            var shown = (_leg == Leg.Turning || _leg == Leg.SecondTurn) &&
                _slime.FlingCount != _lastFling ? Leg.Airborne : _leg;
            string cue = shown switch
            {
                Leg.Ready => "松开方向键，轻点 Q 分出小团",
                Leg.Turning when !Attached => "分身正在靠近齿轮",
                Leg.Turning when _chain => "甩出后按 Tab 接管    ·    按住 D",
                Leg.Turning when _cycle < StartRamp => "等齿轮加速，甩出后按 Tab",
                Leg.Turning => "准备接管    ·    等待甩出",
                Leg.Airborne when _chain => _onSecond ? "Tab    再次接管！" : "Tab  接管    +    按住 D",
                Leg.Steering when _chain && !_onSecond => HandoffCue(),
                Leg.Coasting => "保持主团控制    ·    等待黏附",
                Leg.SecondTurn => "已黏上第二轮    ·    甩出后按 Tab",
                Leg.Airborne => _far ? "Tab  接管    +    D  向右" : "Tab    现在接管！",
                Leg.Steering => _far ? "按住 D 向右    ·    落地松开" : "已接管    ·    WASD 微调落点",
                Leg.Landed => "稳住身体",
                Leg.Won => _slime.Gathering ? "接力完成    ·    正在合体" :
                    _slime.PlayableBlobCount > 1 ? "接力完成    ·    P 召回主团" : "接力完成    ·    已合体",
                Leg.Missed when _chain => "接力中断    ·    按 8 重试",
                Leg.Missed when _far => "尽早 Tab + D    ·    Shift + 7 重试",
                _ => "错过落点    ·    按 7 重试"
            };
            _cue ??= new GUIStyle(_title) { alignment = TextAnchor.MiddleCenter, fontSize = 17 };
            float x = Screen.width * .5f - 160f, y = Screen.height - 67f;
            if (_slowBlend > 0f) DrawBulletTime(x, y);
            GUI.color = new Color(.035f,.075f,.12f,.94f);
            GUI.DrawTexture(new Rect(x,y,320,44),Texture2D.whiteTexture);
            GUI.color = accent;
            GUI.Label(new Rect(x,y,320,42),cue,_cue);
            float progress = _leg == Leg.Turning ? Mathf.Clamp01(_cycle / 4.8f) : _leg == Leg.Ready ? 0f : 1f;
            if (_chain) progress = ChainProgress(progress);
            if (progress > 0f) GUI.DrawTexture(new Rect(x,y+41,320*progress,3),Texture2D.whiteTexture);
            GUI.color = old;
        }
    }
}

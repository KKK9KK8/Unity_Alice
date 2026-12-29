using UnityEngine;

namespace Slime
{
    public sealed partial class SlimeGearCourse
    {
        // Real seconds. The first jump needs two switches and a steering interval.
        private const float FirstWindow = 1.65f, SecondWindow = 1.05f;
        private const float SlowRate = 1f / 3f, EaseIn = .08f, EaseOut = .2f;
        private int _slowFling;
        private float _slowRemaining, _slowBlend, _normalRate;
        private bool _caught;
        private GUIStyle _slowLabel;

        private void UpdateBulletTime()
        {
            if (!_slime.isActiveAndEnabled || _slime.Gathering)
            {
                StopBulletTime();
                return;
            }

            // Observe the solver's release directly. The motor state can lag by
            // one tick, and neither a shed drop nor another Tab is a new throw.
            if (_slowFling != _slime.FlingCount)
            {
                _slowFling = _slime.FlingCount;
                if (_leg == Leg.Turning || _leg == Leg.SecondTurn ||
                    _leg == Leg.Airborne || _leg == Leg.Steering)
                {
                    _normalRate = _panel && _panel.isActiveAndEnabled ? 1f : Time.timeScale;
                    _slowRemaining = _onSecond ? SecondWindow : FirstWindow;
                    _caught = false;
                }
            }
            if (_slowRemaining <= 0f && _slowBlend <= 0f) return;
            if (Time.timeScale <= 0f) return;

            _caught |= _slime.InAirControl;
            bool done = _caught && (_onSecond || !_slime.InAirControl);
            bool flying = _slime.InAirControl || _slime.PartnerFlying;
            float dt = Time.unscaledDeltaTime;
            _slowRemaining = done || !flying || _leg == Leg.Missed ? 0f : Mathf.Max(0f, _slowRemaining - dt);
            bool slowing = _slowRemaining > 0f;
            _slowBlend = Mathf.MoveTowards(_slowBlend, slowing ? 1f : 0f, dt / (slowing ? EaseIn : EaseOut));
            ApplyBulletTime(Mathf.SmoothStep(0f, 1f, _slowBlend));
        }

        // The panel owns the clock in development builds. Standalone players
        // have no panel. Never rescale fixedDeltaTime or run extra PBF steps.
        private void ApplyBulletTime(float mix)
        {
            float rate = Mathf.Lerp(1f, SlowRate, mix);
            if (_slime) _slime.FlightSmoothing = mix;
            if (_panel) _panel.GameplayRate = rate;
            if (!_panel || !_panel.isActiveAndEnabled)
            {
                if (Time.timeScale > 0f) Time.timeScale = _normalRate * rate;
            }
            else if (mix == 0f) Time.timeScale = _panel.SimulationRate;
        }

        private void StopBulletTime()
        {
            if (_slowRemaining <= 0f && _slowBlend <= 0f) return;
            _slowRemaining = _slowBlend = 0f;
            ApplyBulletTime(0f);
        }

        private void OnDisable() => StopBulletTime();

        private void DrawBulletTime(float x, float y)
        {
            _slowLabel ??= new GUIStyle(_text) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
            float amount = _slowRemaining / (_onSecond ? SecondWindow : FirstWindow);
            GUI.color = new Color(.035f, .075f, .12f, .94f * _slowBlend);
            GUI.DrawTexture(new Rect(x + 36, y - 31, 248, 28), Texture2D.whiteTexture);
            GUI.color = new Color(1f, 1f, 1f, .2f * _slowBlend);
            GUI.DrawTexture(new Rect(x + 122, y - 19, 148, 4), Texture2D.whiteTexture);
            GUI.color = new Color(.52f, .88f, 1f, _slowBlend);
            GUI.Label(new Rect(x + 40, y - 32, 78, 28), "子弹时间", _slowLabel);
            if (amount > 0f) GUI.DrawTexture(new Rect(x + 122, y - 19, 148 * amount, 4), Texture2D.whiteTexture);
        }
    }
}

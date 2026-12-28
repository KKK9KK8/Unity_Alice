using UnityEngine;

namespace Slime
{
    [DefaultExecutionOrder(-90), DisallowMultipleComponent]
    public sealed class SlimeRideCourse : MonoBehaviour
    {
        internal const float Lane = -20f;
        internal static readonly Vector3 Home = new(0f, .66f, 2.5f);
        private Slime_PBF _slime;
        private SlimeGmPanel _panel;
        private SlimeRideArt _art;
        private Transform _root;
        private Rigidbody _motor;
        private float _elapsed, _approach, _boardingX;
        private bool _started;
        private GUIStyle _label;
        private string _readout;
        private int _percent = -1;
        public CorrodibleMetal Plate { get; private set; }

        internal static bool InLane(Vector3 p) => Mathf.Abs(p.x - Lane) < 3.15f && p.z > -1.8f && p.z < 5.5f;

        internal void Initialize(Transform root, CorrodibleMetal plate, Slime_PBF slime)
        {
            _root = root;
            _slime = slime;
            Plate = plate;
            _motor = plate.gameObject.AddComponent<Rigidbody>();
            _motor.isKinematic = true;
            _motor.useGravity = false;
            _art = new SlimeRideArt(root);
        }

        private void Start() => _panel = FindFirstObjectByType<SlimeGmPanel>();
        private void OnDestroy() => _art?.Dispose();

        internal void ResetMotor()
        {
            _started = false;
            _elapsed = _approach = _boardingX = 0f;
            _motor.position = _root.TransformPoint(Home);
            Plate.transform.localPosition = Home;
        }

        public void EnterCourse()
        {
            _slime.ResetParticlesAt(new Vector3(Lane + .025f, 0, .225f));
            ResetMotor();
            Plate.Restore();
            if (_panel) _panel.FoldForRelay();
            if (_slime.trans.TryGetComponent<ControllerTest>(out var driver)) driver.FaceCourse(relay:true);
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.Alpha5) && !(_panel && _panel.EditingText)) EnterCourse();
            _art.SetState(Plate.transform.localPosition, _slime.AttachedMetal == Plate, Plate.Progress, Plate.Consumed);
        }

        private void FixedUpdate()
        {
            if (Plate.Consumed) return;
            if (!_started)
            {
                if (_slime.AttachedMetal != Plate)
                {
                    if (!InLane(_slime.trans.position) || Plate.Perforated) return;
                    _approach += Time.fixedDeltaTime;
                    _boardingX = .24f * Mathf.Sin(1.65f * _approach);
                    _motor.MovePosition(_root.TransformPoint(Home + Vector3.right * _boardingX));
                    return;
                }
                _started = true;
            }
            _elapsed += Time.fixedDeltaTime;
            if (_elapsed < .4f)
            {
                float x = Mathf.SmoothStep(_boardingX, 0f, _elapsed / .4f);
                _motor.MovePosition(_root.TransformPoint(Home + Vector3.right * x));
                return;
            }
            // Each cycle slides both ways and returns to boarding height.
            const float period = 6.4f;
            float t = (_elapsed - .4f) / period;
            if (t >= 1f)
            {
                if (_slime.AttachedMetal != Plate)
                {
                    _motor.MovePosition(_root.TransformPoint(Home));
                    _elapsed = _boardingX = _approach = 0;
                    _started = false;
                    return;
                }
                _elapsed -= period;
                t -= 1f;
            }
            t *= 2f * Mathf.PI;
            float phase = t - .5f * Mathf.Sin(t);
            Vector3 offset = new(1.75f * Mathf.Sin(phase), .42f * (1f - Mathf.Cos(phase)), 0);
            _motor.MovePosition(_root.TransformPoint(Home + offset));
        }

        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint || !InLane(_slime.trans.position)) return;
            _label ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 15 };
            bool attached = _slime.AttachedMetal == Plate;
            int percent = Mathf.FloorToInt(100 * Plate.Progress);
            if (_percent != percent)
            {
                _percent = percent;
                _readout = $"移动钢板      已腐蚀 {percent}%       5  重置";
            }
            string tip = Plate.Consumed ? "钢板已溶解" :
                attached && _slime.Gathering ? "正在从钢板边缘剥离" :
                attached ? "已附着    Tab 接管    P 拉起并召回" :
                _slime.Gathering ? "正在召回分身" : _slime.Splitting ? "分裂中" :
                _slime.PlayableBlobCount > 1 ? "分身已分离，按 P 合体后重试" :
                "对准钢板轻点 Q，分出不超过一半的身体";
            float x = Screen.width * .5f - 174;
            Color old = GUI.color;
            GUI.color = new Color(.04f,.08f,.12f,.92f);
            GUI.DrawTexture(new Rect(x,14,348,62),Texture2D.whiteTexture);
            GUI.color = attached ? new Color(.42f,1f,.81f) : new Color(1f,.78f,.35f);
            GUI.Label(new Rect(x,19,348,23), _readout, _label);
            if (percent > 0) GUI.DrawTexture(new Rect(x,74,348*Plate.Progress,3),Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.Label(new Rect(x,43,348,23), tip, _label);
            GUI.color = old;
        }
    }
}

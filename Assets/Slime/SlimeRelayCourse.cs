using UnityEngine;

namespace Slime
{
    [DefaultExecutionOrder(150), DisallowMultipleComponent]
    public sealed class SlimeRelayCourse : MonoBehaviour
    {
        internal const float Lane = -14f;
        internal const float GateTravel = -1.85f;
        private Slime_PBF _slime;
        private SlimeGearCourse _gear;
        private SlimeGmPanel _panel;
        private SlimeRelayArt _art;
        private float _hold, _finish, _goalLoad;
        private GUIStyle _label;
        public bool LeftPressed { get; private set; }
        public bool RightPressed { get; private set; }
        public bool Unlocked { get; private set; }
        public bool Won { get; private set; }
        public float Opening { get; private set; }
        internal BoxCollider Door { get; private set; }
        internal int DoorIndex = -1;

        private void Awake()
        {
            _slime = GetComponent<Slime_PBF>();
            var root = new GameObject("Split relay").transform;
            root.SetParent(transform, false);
            root.position = new Vector3(Lane, 0, 0);
            _art = new SlimeRelayArt(root);
            BoxCollider Box(string label, Vector3 center, Vector3 size)
            {
                var obj = new GameObject(label);
                obj.transform.SetParent(root, false);
                obj.transform.localPosition = center;
                var box = obj.AddComponent<BoxCollider>();
                box.size = size;
                obj.AddComponent<CameraOccluder>().Mode = CameraOcclusion.Dither;
                return box;
            }
            for (int s = -1; s <= 1; s += 2)
                Box("Guide", new Vector3(2.35f*s, .905f, 4.35f), new Vector3(.4f, 1.81f, .48f));
            Door = Box("Shutter", new Vector3(0, .775f, 4.35f), new Vector3(4.3f, 1.55f, .2f));
        }

        private void Start()
        {
            _panel = FindFirstObjectByType<SlimeGmPanel>();
            _gear = GetComponent<SlimeGearCourse>();
        }
        private void OnDestroy() => _art?.Dispose();

        public void EnterCourse()
        {
            _slime.ResetParticlesAt(new Vector3(Lane + .025f, 0, .225f));
            if (_panel) _panel.FoldForRelay();
            if (_slime.trans.TryGetComponent<ControllerTest>(out var driver)) driver.FaceCourse(relay: true);
            _hold = _finish = _goalLoad = 0f;
            LeftPressed = RightPressed = Unlocked = Won = false;
            MoveDoor(0f);
            _art.SetState(false, false, 0, 0, false);
        }

        private void MoveDoor(float open)
        {
            Opening = open;
            Door.transform.localPosition = new Vector3(0, .775f + GateTravel * open, 4.35f);
            _slime.MoveStaticBox(DoorIndex, Door.transform.position);
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.Alpha4) && !(_panel && _panel.EditingText)) EnterCourse();
            _art.SetState(LeftPressed, RightPressed, Opening, _finish, Won);
        }

        private void FixedUpdate()
        {
            if (Won) return;
            if (_slime.minPos.x * PBF_Utils.Scale > Lane + 3f && (!Unlocked || Opening >= 1f))
            {
                _hold = _finish = _goalLoad = 0f;
                LeftPressed = RightPressed = false;
                return;
            }
            float dt = Time.fixedDeltaTime;
            LeftPressed = _slime.LoadOnPad(Lane - 1.25f, 2.45f, .72f) >= .32f;
            RightPressed = _slime.LoadOnPad(Lane + 1.25f, 2.45f, .72f) >= .32f;
            if (!Unlocked)
            {
                _hold = LeftPressed && RightPressed && !_slime.Splitting ? _hold + dt : 0f;
                if (_hold >= .24f) Unlocked = true;
            }
            if (!Unlocked) return;
            if (Opening < 1f) MoveDoor(Mathf.MoveTowards(Opening, 1f, dt / .62f));
            _goalLoad = _slime.LoadOnPad(Lane, 6.4f, 1.02f);
            bool full = Opening >= 1f && !_slime.Splitting && _goalLoad >= .90f;
            _finish = Mathf.MoveTowards(_finish, full ? 1f : 0f, dt / .55f);
            Won = _finish >= 1f;
        }

        internal static bool InLane(Vector3 p) => Mathf.Abs(p.x - Lane) < 3.4f && p.z > -1.8f && p.z < 9f;

        internal bool TryAimAcross(out Vector3 direction)
        {
            direction = LeftPressed ? Vector3.right : Vector3.left;
            return !Unlocked && LeftPressed != RightPressed && InLane(_slime.trans.position);
        }

        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint || !InLane(_slime.trans.position) || (_gear && _gear.RelayActive)) return;
            _label ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 15 };
            float x = (Screen.width - 340f) * .5f;
            Color old = GUI.color;
            Color mint = new(.42f, 1f, .81f);
            void Bar(float offset, float y, float width, float height, Color color)
            {
                GUI.color = color;
                GUI.DrawTexture(new Rect(x + offset, y, width, height), Texture2D.whiteTexture);
            }

            Bar(0, 14, 340, 63, new Color(.04f,.08f,.12f,.92f));
            Bar(0, 74, 168, 3, LeftPressed || Unlocked ? mint : new Color(.1f,.7f,.88f));
            Bar(172, 74, 168, 3, RightPressed || Unlocked ? mint : new Color(1f,.64f,.18f));
            if (_finish > 0) Bar(0, 74, 340 * _finish, 3, Color.white);
            GUI.color = mint;
            GUI.Label(new Rect(x, 20, 340, 22), Won ? "接力完成" :
                Unlocked ? "分身接力    03 / 03    合体" : LeftPressed || RightPressed ?
                "分身接力    02 / 03    双盘开闸" : "分身接力    01 / 03    就位", _label);
            string tip;
            if (Won) tip = "4  重新挑战       F3  返回出生点";
            else if (Unlocked && _goalLoad >= .90f) tip = "保持在金色圆盘上";
            else if (Unlocked && _slime.Gathering) tip = "合体中";
            else if (Unlocked && _goalLoad >= .32f) tip = "按 P 合体，让单团质量达到 90%";
            else if (Unlocked) tip = "穿过闸门，走上金色圆盘";
            else if (LeftPressed && RightPressed) tip = "双盘就位，等待开闸";
            else if (_slime.Splitting) tip = "分裂中";
            else if (_slime.PlayableBlobCount > 1) tip = _slime.ControlledParticleCount < .32f*PBF_Utils.Num ||
                _slime.ControlledParticleCount > .68f*PBF_Utils.Num ? "两侧至少各 32%，按 P 合体后再试" : "用 Tab 切换，让两团各站一个圆盘";
            else if (LeftPressed || RightPressed) tip = "松开方向键，按住 Q 到 50% 再放开";
            else tip = "用 WASD 站上青色或橙色圆盘";
            GUI.color = Color.white;
            GUI.Label(new Rect(x, 44, 340, 23), tip, _label);
            GUI.color = old;
        }
    }
}

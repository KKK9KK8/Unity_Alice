using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Slime
{
    [RequireComponent(typeof(Rigidbody))]
    public class ControllerTest : MonoBehaviour
    {
        [Range(1, 10)] public float speed = 4;
        [Range(1, 20)] public float jumpSpeed = 4;

        [Header("Third Person Camera")]
        [SerializeField, Range(0.5f, 10f)] private float sensitivity = 3f;
        [SerializeField, Range(0.8f, 6f)] private float distance = 2.5f;
        [SerializeField, Range(0f, 1f)] private float targetHeight = 0.18f;
        [SerializeField] private LayerMask obstructionMask = Physics.DefaultRaycastLayers;
        [Tooltip("Minimum radius of the soft visibility window at the controlled slime.")]
        [SerializeField, Range(.25f, 1.2f)] private float revealRadius = .84f;
        [SerializeField, Range(0f, 1f)] private float backgroundBlur = 1f;

        private static readonly int Reveal = Shader.PropertyToID("_SlimeCameraReveal");
        private static readonly int Blur = Shader.PropertyToID("_BackgroundBlur");
        private Vector4 _window;
        private Material _blur;
        private Mesh _quad;
        private UniversalAdditionalCameraData _cameraData;
        private float _blurWeight;
        private RaycastHit[] _hits = new RaycastHit[32];
        private Rigidbody _rb;
        private Camera _camera;
        private Slime_PBF _slime;
        private SlimeGearCourse _gear;
        private bool SkyRelay => _gear && _gear.RelayActive;
        private float _catchUntil;
        private SlimeGmPanel _panel;
        private float _yaw;
        private float _pitch = 24f;
        private float _armLength;
        private Vector3 _focus;
        private Vector3 _movement;
        private bool _jump;
        private bool _orbiting;
        private float _relayZoom;
        private bool _gearView;
        private string _notice;
        private float _noticeUntil;
        private GUIStyle _tag;
        private bool _charging;
        internal bool ShowingSplitHint => _charging || Time.unscaledTime < _noticeUntil;
        private float _chargeStart;
        private int _shownCharge = -1, _shownMass = -1;
        private string _chargeLabel, _massLabel;
        private bool _wasAttached;
        private Material _aimPaint;
        private Mesh _aimRing;
        private Vector3 _landing, _aimDirection;
        private bool _blocked, _showLanding;
        private float _nextAimCheck;

        // Allow time to release a tap and to stop at an even division.
        internal static float ChargeFraction(float seconds)
        {
            if (seconds < .70f)
                return Mathf.Lerp(Slime_PBF.MinShare, .5f, Mathf.InverseLerp(.12f, .70f, seconds));
            return Mathf.Lerp(.5f, Slime_PBF.MaxShare, Mathf.InverseLerp(.89f, 1.35f, seconds));
        }
        private float ChargedShare => ChargeFraction(Time.unscaledTime - _chargeStart);

        private void OnApplicationFocus(bool focused)
        {
            if (!focused) _charging = false;
        }

        private void OnEnable()
        {
            RenderPipelineManager.beginCameraRendering += BeginCamera;
            RenderPipelineManager.endCameraRendering += EndCamera;
        }

        private void OnDisable()
        {
            _charging = false;
            RenderPipelineManager.beginCameraRendering -= BeginCamera;
            RenderPipelineManager.endCameraRendering -= EndCamera;
            Shader.SetGlobalVector(Reveal, Vector4.zero);
        }

        // Other cameras (including the scene view) must see the original materials.
        private void BeginCamera(ScriptableRenderContext context, Camera cam)
        {
            if (cam == _camera) Shader.SetGlobalVector(Reveal, _window);
        }

        private void EndCamera(ScriptableRenderContext context, Camera cam)
        {
            if (cam == _camera) Shader.SetGlobalVector(Reveal, Vector4.zero);
        }

        private void OnDestroy()
        {
            if (_blur) Destroy(_blur);
            if (_aimPaint) Destroy(_aimPaint);
            if (_aimRing) Destroy(_aimRing);
        }

        private void UpdateWindow(bool obstructed, Quaternion rotation)
        {
            Vector3 p = transform.position;
            float radius = revealRadius;
            if (_slime && _slime.TryGetControlledBounds(out Bounds blob))
            {
                p = blob.center;
                p.y = Mathf.Lerp(p.y, transform.position.y, .25f);
                Vector3 e = blob.extents;
                radius = Mathf.Max(radius, Mathf.Min(1.6f, Mathf.Max(e.x, Mathf.Max(e.y, e.z)) * 1.6f));
            }
            // Make room instantly but smooth out the loss of a few surface droplets.
            radius = Mathf.Max(radius, _window.w - 2f * Time.unscaledDeltaTime);
            _window = new Vector4(p.x, p.y, p.z, radius);

            // URP's opaque copy contains the room but not the slime. Draw only over
            // the opening, before the body, with depth testing to preserve the dots.
            _blurWeight = Mathf.MoveTowards(_blurWeight, obstructed ? backgroundBlur : 0f,
                Time.unscaledDeltaTime * 10f);
            if (_blurWeight <= 0f || !_cameraData || !_cameraData.requiresColorTexture) return;
            if (!_blur)
            {
                _blur = new Material(Resources.Load<Shader>("SlimeWindowBlur"));
                _quad = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
            }
            _blur.SetFloat(Blur, _blurWeight);
            var rp = new RenderParams(_blur)
            {
                camera = _camera,
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
                lightProbeUsage = LightProbeUsage.Off
            };
            Graphics.RenderMesh(rp, _quad, 0, Matrix4x4.TRS(p, rotation, Vector3.one * (2f * radius)));
        }

        private void Start()
        {
            _rb = GetComponent<Rigidbody>();
            _slime = FindFirstObjectByType<Slime_PBF>();
            if (_slime) _slime.TryGetComponent(out _gear);
            _panel = FindFirstObjectByType<SlimeGmPanel>();
            _camera = Camera.main;
            if (!_camera) return;
            _camera.TryGetComponent(out _cameraData);

            _camera.nearClipPlane = Mathf.Min(_camera.nearClipPlane, 0.05f);
            _yaw = _camera.transform.eulerAngles.y;
            _armLength = distance;
            _focus = transform.position + Vector3.up * targetHeight;
        }

        internal void FaceCourse(bool reverse = false, bool relay = false, bool gear = false)
        {
            _yaw = reverse ? 180f : 0f;
            _gearView = gear;
            _pitch = gear ? 12f : relay ? 34f : 18f;
            _relayZoom = relay ? 1.8f : 0f;
            OnBlobChanged();
        }

        internal void OnBlobChanged()
        {
            _catchUntil = 0;
            _charging = false;
            _noticeUntil = 0f;
            _focus = transform.position + Vector3.up * targetHeight;
            _armLength = _gearView ? Mathf.Min(distance + 1.35f, 4.05f) : distance + _relayZoom;
            _movement = Vector3.zero;
            _jump = false;
        }

        private void Update()
        {
            bool overPanel = _panel && _panel.PointerOverWindow;
            if (Input.GetMouseButtonDown(1)) _orbiting = !overPanel;
            if (!Input.GetMouseButton(1)) _orbiting = false;
            if (_camera && _orbiting)
            {
                _yaw += Input.GetAxisRaw("Mouse X") * sensitivity;
                _pitch = Mathf.Clamp(_pitch - Input.GetAxisRaw("Mouse Y") * sensitivity, -8f, 80f);
            }

            if (_camera && !overPanel && Input.mouseScrollDelta.y != 0f)
                distance = Mathf.Clamp(distance - Input.mouseScrollDelta.y * 0.25f,
                    Mathf.Min(distance, 0.8f), Mathf.Max(distance, 6f));

            // Repeatable performance sweep through the normal camera collision and reveal logic.
            if (RuntimePerfProbe.OrbitPhase >= 0f)
            {
                _yaw = 360f * RuntimePerfProbe.OrbitPhase;
                distance = 2.5f - .85f * Mathf.Sin(_yaw * Mathf.Deg2Rad);
            }

            // A smoothed D axis would keep moving the parked body after
            // returning control with Tab, even when the key was released.
            var input = (_slime && _slime.InAirControl) || (_gear && _gear.ChainActive) ? RawAim() :
                new Vector3(Input.GetAxis("Horizontal"), 0f, Input.GetAxis("Vertical"));
            _movement = Quaternion.Euler(0f, _yaw, 0f) * Vector3.ClampMagnitude(input, 1f);
            if (!_slime || Time.timeScale <= 0 || (_panel && _panel.EditingText))
            {
                _charging = false;
                return;
            }
            if (Input.GetKeyDown(KeyCode.Space)) _jump = true;
            if (_jump || Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(KeyCode.F3) ||
                Input.GetKeyDown(KeyCode.P) || Input.GetKeyDown(KeyCode.R) || Input.GetKeyDown(KeyCode.Tab))
                _charging = false;
            if (Input.GetKeyDown(KeyCode.Q))
            {
                if (_slime.PlayableBlobCount > 1 || _slime.Splitting) Notify("已有分身，按 Tab 切换");
                else if (_slime.Gathering) Notify("先等身体合拢");
                else
                {
                    _charging = true;
                    _chargeStart = Time.unscaledTime;
                    _nextAimCheck = 0;
                    _noticeUntil = 0f;
                }
            }
            if (_charging && Input.GetKeyUp(KeyCode.Q))
            {
                _charging = false;
                if (SplitFromInput(RawAim(), ChargedShare))
                    _noticeUntil = 0f;
                else
                    Notify(_slime.PlayableBlobCount >= 2 ? "已有分身，按 Tab 切换" : "落地后朝空旷方向分裂");
            }
            else if (Input.GetKeyDown(KeyCode.Tab) || (SkyRelay && _slime.PartnerFlying && Time.time < _catchUntil))
            {
                SwitchFromInput();
            }
            else if (Input.GetKeyDown(KeyCode.P)) _slime.RequestGather();
            else if (Input.GetKeyDown(KeyCode.R) && !_slime.Splitting) _slime.RequestControlToNearest();
        }

        internal void SwitchFromInput()
        {
            // While the training motor is ramping, a slightly early press
            // should catch the released mass instead of forcing a dismount.
            if (SkyRelay && _slime.AttachedMetal)
            {
                _catchUntil = Time.time + .16f;
                return;
            }
            if (!_slime.TrySwitchBlob())
                Notify(_slime.Splitting ? "等分身停稳再切换" : _slime.PlayableBlobCount > 1 ?
                    "另一团附近没有足够的空间" : "当前没有可接管的另一团");
            else if (_gear && _gear.ChainActive && _slime.InAirControl)
            {
                // OnBlobChanged clears the previous body's input. Catch a
                // simultaneous Tab + direction on this very first step.
                _movement = Quaternion.Euler(0f, _yaw, 0f) * RawAim();
            }
        }

        private static Vector3 RawAim() =>
            new Vector3(Input.GetAxisRaw("Horizontal"), 0f, Input.GetAxisRaw("Vertical")).normalized;

        private Vector3 SplitDirection(Vector3 aim)
        {
            if (aim.sqrMagnitude < .01f)
            {
                if (_slime.TryGetComponent<SlimeRelayCourse>(out var relay) && relay.TryAimAcross(out var across))
                    return across;
                aim = Vector3.forward;
            }
            return Quaternion.Euler(0f, _yaw, 0f) * aim;
        }

        internal bool SplitFromInput(Vector3 aim, float fraction = .5f) =>
            _slime.TrySplit(SplitDirection(aim), fraction);

        private void PreviewSplit()
        {
            float share = ChargedShare;
            Vector3 direction = SplitDirection(RawAim());
            // No query for uncharged frames. The release always does a fresh cast.
            if (Time.unscaledTime >= _nextAimCheck || Vector3.Dot(direction, _aimDirection) < .98f)
            {
                _nextAimCheck = Time.unscaledTime + .065f;
                _aimDirection = direction;
                _blocked = !_slime.AimSplit(direction, share, out var target, out _);
                _showLanding = false;
                if (!_blocked && Physics.Raycast(target + Vector3.up * .15f, Vector3.down, out var ground, 1.5f,
                        Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                {
                    _landing = ground.point + Vector3.up * .045f;
                    _showLanding = true;
                }
            }
            if (!_showLanding) return;
            if (!_aimRing)
            {
                var shape = new SlimeRelayArt.Builder();
                for (int i = 0; i < 8; i++) shape.Arc(0, Vector3.zero, .91f, 1f, i * 45f + 4f, 37f);
                shape.Arc(0, Vector3.zero, 0, .09f);
                _aimRing = shape.Build("Split landing");
                _aimPaint = new Material(Resources.Load<Shader>("CorrodibleMetal"));
                _aimPaint.SetFloat("_Metallic", 0f);
            }
            _aimPaint.color = share <= .5f ? new Color(.17f, 1f, .78f) : new Color(1f, .63f, .12f);
            var rp = new RenderParams(_aimPaint) { camera = _camera, shadowCastingMode = ShadowCastingMode.Off };
            float radius = .57f * Mathf.Pow(share, 1f / 3f);
            Graphics.RenderMesh(rp, _aimRing, 0, Matrix4x4.TRS(_landing, Quaternion.identity, Vector3.one * radius));
        }

        private void Notify(string message)
        {
            _notice = message;
            _noticeUntil = Time.unscaledTime + 1.4f;
        }

        private void OnGUI()
        {
            if (!_camera || !_slime || Event.current.type != EventType.Repaint) return;
            if (_tag == null)
            {
                _tag = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 14 };
                // Resolve fallback glyphs once, before the first split or partner marker.
                _tag.CalcSize(new GUIContent("正在分裂合体 当前分身已附着 接管切换控制团住 ↓↑←→ Tab PQWASD 0123456789% · " +
                    "留下松开 空间不足改变方向可金属瞄准超过一半，无法"));
            }
            bool notice = Time.unscaledTime < _noticeUntil;
            if (SkyRelay && !_charging && !notice) return;
            bool partner = _slime.TryGetPartner(out Vector3 other);
            if (!notice && !partner && !_charging && !_slime.Gathering) return;
            Color old = GUI.color;
            void Tag(float x, float y, float w, string caption, Color tint)
            {
                var rect = new Rect(x - w * .5f, y - 14f, w, 28);
                GUI.color = new Color(.04f,.08f,.12f,.9f);
                GUI.DrawTexture(rect, Texture2D.whiteTexture);
                GUI.color = tint;
                GUI.Label(rect, caption, _tag);
            }
            float cx = Screen.width * .5f;
            if (_charging)
            {
                float fraction = ChargedShare;
                int percent = Mathf.RoundToInt(100f * fraction);
                if (_shownCharge != percent)
                {
                    _shownCharge = percent;
                    _chargeLabel = $"分身  {percent}%     ·     留下  {100 - percent}%     松开 Q";
                }
                Color sent = fraction <= .5f ? new Color(.34f,1f,.82f) : new Color(1f,.76f,.34f);
                float y = Screen.height - 72;
                Tag(cx, y, 284, _chargeLabel, Color.white);
                GUI.color = new Color(.18f,.34f,.48f);
                GUI.DrawTexture(new Rect(cx-142, y+14, 284, 8), Texture2D.whiteTexture);
                GUI.color = sent;
                GUI.DrawTexture(new Rect(cx-142, y+14, 284*fraction, 8), Texture2D.whiteTexture);
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(cx-1, y+12, 2, 12), Texture2D.whiteTexture);
                Tag(cx, y+36, 284, _blocked ? "空间不足      WASD 改变方向" :
                    fraction <= .5f ? "可附着金属      WASD 瞄准" : "超过一半，分身无法附着", sent);
                GUI.color = old;
                return;
            }
            if (partner && !_slime.Splitting && !_slime.Gathering)
            {
                var p = _camera.WorldToScreenPoint(other + Vector3.up * .6f);
                if (p.z < 0) p.x = Screen.width - p.x;
                float y = p.z < 0 ? Screen.height : Screen.height - p.y;
                string marker = _slime.PartnerFlying ? "Tab  接住" : y > Screen.height - 30 ? "↓  Tab" : y < 0 ? "↑  Tab" :
                    p.x < 0 ? "←  Tab" : p.x > Screen.width ? "Tab  →" : "Tab  换团";
                float x = Mathf.Clamp(p.x, 55f, Screen.width - 55f);
                Tag(x, Mathf.Clamp(y, 99, Screen.height - 78), 90, marker, new Color(1f,.81f,.45f));
            }
            int mass = Mathf.RoundToInt(_slime.ControlledParticleCount * (100f / PBF_Utils.Num));
            bool attached = _slime.AttachedMetal;
            if (_shownMass != mass || attached != _wasAttached)
            {
                _shownMass = mass;
                _wasAttached = attached;
                _massLabel = attached ? $"当前 {mass}%    分身已附着    Tab 接管    P 合体" :
                    $"当前 {mass}%      Tab 切换控制      P 合体";
            }
            string hint = notice ? _notice : _slime.Splitting ? "正在分裂" : _slime.Gathering ?
                "正在合体" : _massLabel;
            Tag(cx, Screen.height - 33, 330, hint, notice ? Color.white : new Color(.48f,1f,.85f));
            GUI.color = old;
        }

        private void FixedUpdate()
        {
            if (_slime && _slime.InAirControl)
            {
                _rb.linearVelocity = Slime_PBF.SteerFlight(_rb.linearVelocity, _movement, Time.fixedDeltaTime);
                _jump = false;
                return;
            }
            Vector3 velocity = _charging || (_slime && _slime.Splitting) ? Vector3.zero : _movement * speed;
            velocity.y = _jump && _slime && _slime.TryJump(jumpSpeed) ? jumpSpeed : _rb.linearVelocity.y;
            _rb.linearVelocity = velocity;
            _jump = false;
        }

        private void LateUpdate()
        {
            if (!_camera) return;
            if (_charging) PreviewSplit();

            // Snap on blob transfers so the camera doesn't travel through the level.
            if (_gearView && !SlimeGearCourse.InLane(transform.position)) _gearView = false;
            Vector3 target = transform.position + Vector3.up * (_gearView && !_slime.InAirControl ? 1.25f : targetHeight);
            float blend = 1f - Mathf.Exp(-16f * Time.unscaledDeltaTime);
            _focus = (target - _focus).sqrMagnitude > 4f ? target : Vector3.Lerp(_focus, target, blend);

            Quaternion rotation = Quaternion.Euler(_pitch, _yaw, 0f);
            if (SkyRelay)
            {
                // Keep both ends of the jump in frame across the handoff.
                _focus = _gear.RelayFocus;
                float framing = Mathf.Max(2.95f, 4.5f / _camera.aspect);
                float range = framing / Mathf.Tan(.5f * _camera.fieldOfView * Mathf.Deg2Rad);
                _camera.transform.SetPositionAndRotation(_focus + rotation * Vector3.back *
                    (range * Mathf.Clamp(distance / 2.5f, .75f, 1.5f)), rotation);
                UpdateWindow(false, rotation);
                return;
            }
            // Sweep from the actual body. The elevated, smoothed focus can already
            // be across a thin puzzle wall when the player turns or changes blobs.
            Vector3 origin = transform.position;
            if (_relayZoom > 0f && !SlimeRelayCourse.InLane(origin) && !SlimeRideCourse.InLane(origin)) _relayZoom = 0f;
            float reach = _gearView ? Mathf.Min(distance + 1.35f, 4.05f) : distance + _relayZoom;
            Vector3 arm = _focus + rotation * Vector3.back * reach - origin;
            float fraction = CameraClearance(origin, arm, out float firstDither);
            _armLength = Mathf.Min(fraction * reach, Mathf.Lerp(_armLength, reach, blend));
            Vector3 offset = arm * (_armLength / reach);
            _camera.transform.SetPositionAndRotation(origin + offset, rotation);
            UpdateWindow(firstDither < offset.magnitude, rotation);
        }

        private float CameraClearance(Vector3 origin, Vector3 arm, out float firstDither)
        {
            firstDither = float.PositiveInfinity;
            float length = arm.magnitude;
            if (length < .001f) return 0f;
            int count;
            // A perforated panel can occupy dozens of slots. PhysX does not sort
            // this result, so a full buffer could omit the actual blocking wall.
            while ((count = Physics.SphereCastNonAlloc(origin, .13f, arm / length, _hits, length,
                       obstructionMask, QueryTriggerInteraction.Ignore)) == _hits.Length)
                System.Array.Resize(ref _hits, _hits.Length * 2);

            float nearest = length;
            for (int i = 0; i < count; i++)
            {
                var hit = _hits[i];
                if (hit.distance >= nearest || hit.rigidbody == _rb) continue;
                if (hit.collider.TryGetComponent<CameraOccluder>(out var rule) && rule.AllowsCamera)
                {
                    if (hit.distance < firstDither && rule.UsesDither) firstDither = hit.distance;
                    continue;
                }
                nearest = hit.distance;
            }
            return nearest < length ? Mathf.Max(0f, nearest - .02f) / length : 1f;
        }
    }
}

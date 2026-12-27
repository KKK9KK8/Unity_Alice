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
        private SlimeGmPanel _panel;
        private float _yaw;
        private float _pitch = 24f;
        private float _armLength;
        private Vector3 _focus;
        private Vector3 _movement;
        private bool _jump;
        private bool _orbiting;
        private float _relayZoom;
        private string _notice;
        private float _noticeUntil;
        private GUIStyle _tag;

        private void OnEnable()
        {
            RenderPipelineManager.beginCameraRendering += BeginCamera;
            RenderPipelineManager.endCameraRendering += EndCamera;
        }

        private void OnDisable()
        {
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
            _panel = FindFirstObjectByType<SlimeGmPanel>();
            _camera = Camera.main;
            if (!_camera) return;
            _camera.TryGetComponent(out _cameraData);

            _camera.nearClipPlane = Mathf.Min(_camera.nearClipPlane, 0.05f);
            _yaw = _camera.transform.eulerAngles.y;
            _armLength = distance;
            _focus = transform.position + Vector3.up * targetHeight;
        }

        internal void FaceCourse(bool reverse = false, bool relay = false)
        {
            _yaw = reverse ? 180f : 0f;
            _pitch = relay ? 34f : 18f;
            _relayZoom = relay ? 1.8f : 0f;
            OnBlobChanged();
        }

        internal void OnBlobChanged()
        {
            _noticeUntil = 0f;
            _focus = transform.position + Vector3.up * targetHeight;
            _armLength = distance + _relayZoom;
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

            var input = new Vector3(Input.GetAxis("Horizontal"), 0f, Input.GetAxis("Vertical"));
            _movement = Quaternion.Euler(0f, _yaw, 0f) * Vector3.ClampMagnitude(input, 1f);
            if (!_slime || Time.timeScale <= 0 || (_panel && _panel.EditingText)) return;
            if (Input.GetKeyDown(KeyCode.Space)) _jump = true;
            if (Input.GetKeyDown(KeyCode.Q))
            {
                var aim = Vector3.ClampMagnitude(new Vector3(Input.GetAxisRaw("Horizontal"), 0f,
                    Input.GetAxisRaw("Vertical")), 1f);
                if (SplitFromInput(aim))
                    _noticeUntil = 0f;
                else
                    Notify(_slime.PlayableBlobCount >= 2 ? "已有分身，按 Tab 切换" : "落地后朝空旷方向分裂");
            }
            else if (Input.GetKeyDown(KeyCode.Tab))
            {
                if (!_slime.TrySwitchBlob())
                    Notify(_slime.Splitting ? "等分身停稳再切换" : _slime.PlayableBlobCount > 1 ?
                        "另一团附近没有足够的空间" : "当前没有可接管的另一团");
            }
            else if (Input.GetKeyDown(KeyCode.P)) _slime.RequestGather();
            else if (Input.GetKeyDown(KeyCode.R) && !_slime.Splitting) _slime.RequestControlToNearest();
        }

        internal bool SplitFromInput(Vector3 aim)
        {
            if (aim.sqrMagnitude < .01f)
            {
                if (_slime.TryGetComponent<SlimeRelayCourse>(out var relay) && relay.TryAimAcross(out var across))
                    return _slime.TrySplit(across);
                aim = Vector3.forward;
            }
            return _slime.TrySplit(Quaternion.Euler(0f, _yaw, 0f) * aim);
        }

        private void Notify(string message)
        {
            _notice = message;
            _noticeUntil = Time.unscaledTime + 1.4f;
        }

        private void OnGUI()
        {
            if (!_camera || !_slime || Event.current.type != EventType.Repaint) return;
            bool notice = Time.unscaledTime < _noticeUntil;
            bool partner = _slime.TryGetPartner(out Vector3 other);
            if (!notice && !partner) return;
            _tag ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 14 };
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
            if (partner && !_slime.Splitting && !_slime.Gathering)
            {
                var p = _camera.WorldToScreenPoint(other + Vector3.up * .6f);
                if (p.z < 0) p.x = Screen.width - p.x;
                float y = p.z < 0 ? Screen.height : Screen.height - p.y;
                string marker = y > Screen.height - 30 ? "↓  Tab" : y < 0 ? "↑  Tab" :
                    p.x < 0 ? "←  Tab" : p.x > Screen.width ? "Tab  →" : "Tab  换团";
                float x = Mathf.Clamp(p.x, 55f, Screen.width - 55f);
                Tag(x, Mathf.Clamp(y, 99, Screen.height - 78), 90, marker, new Color(1f,.81f,.45f));
            }
            string hint = notice ? _notice : _slime.Splitting ? "正在分裂" : _slime.Gathering ?
                "正在合体" : "Tab  切换控制      P  合体";
            Tag(cx, Screen.height - 33, 248, hint, notice ? Color.white : new Color(.48f,1f,.85f));
            GUI.color = old;
        }

        private void FixedUpdate()
        {
            Vector3 velocity = _slime && _slime.Splitting ? Vector3.zero : _movement * speed;
            velocity.y = _jump && _slime && _slime.TryJump(jumpSpeed) ? jumpSpeed : _rb.linearVelocity.y;
            _rb.linearVelocity = velocity;
            _jump = false;
        }

        private void LateUpdate()
        {
            if (!_camera) return;

            // Snap on blob transfers so the camera doesn't travel through the level.
            Vector3 target = transform.position + Vector3.up * targetHeight;
            float blend = 1f - Mathf.Exp(-16f * Time.unscaledDeltaTime);
            _focus = (target - _focus).sqrMagnitude > 4f ? target : Vector3.Lerp(_focus, target, blend);

            Quaternion rotation = Quaternion.Euler(_pitch, _yaw, 0f);
            // Sweep from the actual body. The elevated, smoothed focus can already
            // be across a thin puzzle wall when the player turns or changes blobs.
            Vector3 origin = transform.position;
            if (_relayZoom > 0f && !SlimeRelayCourse.InLane(origin)) _relayZoom = 0f;
            float reach = distance + _relayZoom;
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

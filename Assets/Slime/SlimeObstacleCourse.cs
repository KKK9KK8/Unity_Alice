using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

namespace Slime
{
    // Build before Slime_PBF.Start snapshots the static colliders.
    [DisallowMultipleComponent, RequireComponent(typeof(Slime_PBF))]
    public sealed class SlimeObstacleCourse : MonoBehaviour
    {
        [SerializeField] private MeshFilter ground;
        [SerializeField] private Vector3 diameters = new(1.18f, .80f, .52f);
        [SerializeField] private Vector3 gaps = new(.94f, .66f, .46f);
        private const float Spacing = 2.6f;
        public float PipeStart => 1.7f;
        public float PipeEnd => 3.05f;
        public float FenceZ => 5.55f;
        public float LaneX(int i) => -9.2f + Spacing * i;
        public float PipeWidth(int i) => Mathf.Clamp(diameters[i], .46f, 1.6f);
        public float Gap(int i) => Mathf.Clamp(gaps[i], .44f, 1.1f);

        private Slime_PBF _slime;
        private SlimeGmPanel _panel;
        private SlimeGearCourse _gear;
        private Material _body, _silver, _liner, _white;
        private readonly Material[] _paint = new Material[3];
        private readonly string[] _labels = new string[3];
        private readonly List<Object> _assets = new();
        private readonly Dictionary<Material, List<CombineInstance>> _shapes = new();
        private Mesh _cube;

        private void Awake()
        {
            if (!enabled || System.Array.Exists(System.Environment.GetCommandLineArgs(),
                    s => s.Equals("-perfprobe", System.StringComparison.OrdinalIgnoreCase)))
            {
                enabled = false;
                return;
            }
            _slime = GetComponent<Slime_PBF>();
            if (!TryGetComponent<SlimeRelayCourse>(out _)) gameObject.AddComponent<SlimeRelayCourse>();
            var shader = Resources.Load<Shader>("CorrodibleMetal");
            Material Finish(string hex, float metallic)
            {
                ColorUtility.TryParseHtmlString("#" + hex, out Color color);
                var material = new Material(shader) { name = "Course " + hex, color = color };
                material.SetFloat("_Metallic", metallic);
                _assets.Add(material);
                return material;
            }
            _cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            _body = Finish("344C62", .56f);
            _silver = Finish("C2D2DB", .78f);
            _liner = Finish("172B40", .3f);
            _white = Finish("FAF4DB", .12f);
            _paint[0] = Finish("09B5AB", .24f);
            _paint[1] = Finish("FFAE26", .24f);
            _paint[2] = Finish("FF5842", .24f);

            var root = Group(transform, "Obstacle course", Vector3.zero);
            if (ground)
            {
                // One seamless extra tile west of the existing play area.
                var floor = Group(root, "Floor", ground.transform.position -
                    Vector3.right * ground.GetComponent<Renderer>().bounds.size.x);
                floor.localScale = ground.transform.lossyScale;
                floor.gameObject.AddComponent<MeshFilter>().sharedMesh = ground.sharedMesh;
                floor.gameObject.AddComponent<MeshRenderer>().sharedMaterial = ground.GetComponent<Renderer>().sharedMaterial;
                floor.gameObject.AddComponent<MeshCollider>().sharedMesh = ground.sharedMesh;
            }
            for (int i = 0; i < 3; i++)
            {
                var lane = Group(root, $"Lane {i+1}", Vector3.right * LaneX(i));
                _labels[i] = $"{i+1}  道    管径 {PipeWidth(i):0.00}    栅距 {Gap(i):0.00}";
                BuildPipe(lane, i);
                BuildFence(lane, i);
                MarkLane(lane, i);
            }
        }

        private void OnDestroy()
        {
            foreach (var asset in _assets) if (asset) Destroy(asset);
        }

        private static Transform Group(Transform parent, string label, Vector3 local)
        {
            var t = new GameObject(label).transform;
            t.SetParent(parent, false);
            t.localPosition = local;
            return t;
        }

        // Pack decorative strips and bars by material. Only the structural boxes
        // participate in physics, so the number of markings doesn't affect PBF.
        private void Part(Material material, Vector3 center, Vector3 size, float yaw = 0f)
        {
            if (!_shapes.TryGetValue(material, out var batch)) _shapes.Add(material, batch = new());
            batch.Add(new CombineInstance { mesh = _cube, transform = Matrix4x4.TRS(center,
                Quaternion.Euler(0, yaw, 0), size) });
        }

        private void Solid(Transform owner, Material material, Vector3 center, Vector3 size)
        {
            var box = owner.gameObject.AddComponent<BoxCollider>();
            box.center = center;
            box.size = size;
            Part(material, center, size);
        }

        private void FinishParts(Transform root)
        {
            foreach (var pair in _shapes)
            {
                if (pair.Value.Count == 0) continue;
                var mesh = new Mesh { name = root.name + " trim" };
                mesh.CombineMeshes(pair.Value.ToArray());
                _assets.Add(mesh);
                var go = Group(root, pair.Key.name, Vector3.zero).gameObject;
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                go.AddComponent<MeshRenderer>().sharedMaterial = pair.Key;
                pair.Value.Clear();
            }
        }

        private void BuildPipe(Transform lane, int i)
        {
            var paint = _paint[i];
            float r = PipeWidth(i) * .5f;
            float length = PipeEnd - PipeStart;
            var tube = Group(lane, "Pipe", new(0, r - .05f, (PipeStart + PipeEnd) * .5f));
            var mesh = CoursePipe.Build(r, length);
            _assets.Add(mesh);
            tube.gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
            tube.gameObject.AddComponent<MeshRenderer>().sharedMaterials = new[] { _body, _silver, paint, _liner };
            tube.gameObject.AddComponent<MeshCollider>().sharedMesh = mesh;
            tube.gameObject.AddComponent<CameraOccluder>().Mode = CameraOcclusion.Dither;

            // Both ends need a full-height plate to stop the top of a compressed
            // blob from spilling over the pipe. Keep the side rails shared.
            float edge = r + .06f;
            float top = Mathf.Max(1.34f, 2 * r + .18f) - (r - .05f);
            float span = Spacing - .024f;
            float cheek = span * .5f - edge;
            float width = Spacing * .5f - r - .13f;
            float railX = Spacing * .5f - width * .5f - .015f;
            for (int end = -1; end <= 1; end += 2)
            {
                float z = end * (length * .5f - .098f);
                Solid(tube, _body, new(0,(top + edge) * .5f,z), new(span,top - edge,.11f));
                Part(_liner, new(0,top - .055f,z), new(span,.11f,.135f));
                Part(paint, new(0,top - .015f,z), new(span,.03f,.14f));
                for (int side = -1; side <= 1; side += 2)
                {
                    Solid(tube, _body, new(side*(edge + cheek * .5f),.055f,z), new(cheek,2*r+.01f,.11f));
                    Part(_liner, new(side * 1.209f,top * .5f - r * .5f,z + end*.053f), new(.10f,top+r-.1f,.024f));
                    Part(paint, new(side * 1.209f,top-.23f,z + end*.071f), new(.081f,.2f,.018f));
                    for (int j = 0; j < 3; j++)
                        Part(_silver, new(side * railX + (j - 1) * .095f, top-.235f, z + end*.06f), new(.047f,.09f,.018f));
                }
            }
            for (int side = -1; side <= 1; side += 2)
            {
                float x = side * railX;
                Solid(tube, _body, new(x, .05f - r * .5f, 0), new(width, r, length - .13f));
                Part(paint, new(x, .064f, 0), new(width, .028f, length - .13f));
                Part(_liner, new(x, .115f - r, 0), new(width, .12f, length - .064f));
            }
            FinishParts(tube);
        }

        internal void AppendPipes(NativeList<MyBoxCollider> boxes)
        {
            for (int i = 0; i < 3; i++)
            {
                float r = PipeWidth(i) * .5f;
                float outer = (r + .16f) * PBF_Utils.InvScale + 1f;
                boxes.Add(new MyBoxCollider
                {
                    Center = new Vector3(LaneX(i), r - .05f, (PipeStart + PipeEnd) * .5f) * PBF_Utils.InvScale,
                    // Keep the inlet flush with the backing plate. A proud lip
                    // otherwise leaves droplets balanced on top of the flange.
                    Extent = new Vector3(outer, outer, (PipeEnd - PipeStart) * .5f * PBF_Utils.InvScale + .57f),
                    // Leave one rendered particle radius at the inner wall. A full
                    // smoothing radius on both sides would halve a small bore.
                    Bore = r * PBF_Utils.InvScale - .55f
                });
            }
        }

        private void BuildFence(Transform lane, int i)
        {
            var fence = Group(lane, "Grille", Vector3.forward * FenceZ);
            var paint = _paint[i];
            float bar = .075f + i * .035f;
            const float height = 1.14f;
            Solid(fence, _body, new(0, height + .085f, 0), new(2.58f,.17f,.23f));
            Part(paint, new(0, height + .03f, 0), new(2.58f,.043f,.236f));
            for (int side = -1; side <= 1; side += 2)
            {
                for (int j = 0; j < 4; j++)
                {
                    float x = side * Mathf.Lerp((Gap(i) + bar) * .5f, 1.20f, j / 3f);
                    Solid(fence, _silver, new(x, height * .5f, 0), new(bar, height, .13f));
                    Part(_body, new(x,.07f,0), new(bar + .024f,.14f,.19f));
                    Part(paint, new(x,height-.1f,0), new(bar + .012f,.2f,.16f));
                    Part(paint, new(x,.18f,0), new(bar + .006f,.04f,.15f));
                }
            }
            // One, two or three bright ticks, visible from either side.
            for (int j = 0; j <= i; j++)
                Part(_white, new((j - i * .5f) * .09f, height + .106f, 0), new(.048f,.069f,.243f));
            FinishParts(fence);
            fence.gameObject.AddComponent<CameraOccluder>().Mode = CameraOcclusion.Dither;
        }

        private void MarkLane(Transform lane, int i)
        {
            Material paint = _paint[i];
            for (int side = -1; side <= 1; side += 2)
            {
                Part(paint, new(side * 1.24f,.002f,3f), new(.037f,.003f,8f));
                foreach (float z in new[] { .52f, .79f, 3.94f, 4.21f })
                    Part(paint, new(side * .113f, .003f, z), new(.29f,.004f,.063f), side * 32f);
            }
            for (int j = 0; j < 12; j++)
                Part((j & 1) == 0 ? paint : _white, new((j - 5.5f) * .19f,.003f,6.65f), new(.19f,.004f,.13f));
            FinishParts(Group(lane, "Paint", Vector3.zero));
        }

        public void EnterLane(int i) => EnterLane(i, false);

        public void EnterLane(int i, bool reverse)
        {
            if (i < 0 || i >= 3 || !isActiveAndEnabled) return;
            // The initial lattice centre is offset by (-.025, -.225) in XZ.
            float z = reverse ? PipeEnd + 1.45f + .225f : 0f;
            _slime.ResetParticlesAt(new Vector3(LaneX(i) + .025f, 0, z));
            if (_slime.trans.TryGetComponent<ControllerTest>(out var controller)) controller.FaceCourse(reverse);
        }

        private void Start()
        {
            _panel = FindFirstObjectByType<SlimeGmPanel>();
            _gear = GetComponent<SlimeGearCourse>();
        }

        private void Update()
        {
            if (_panel && _panel.EditingText) return;
            bool reverse = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (Input.GetKeyDown(KeyCode.Alpha1)) EnterLane(0, reverse);
            if (Input.GetKeyDown(KeyCode.Alpha2)) EnterLane(1, reverse);
            if (Input.GetKeyDown(KeyCode.Alpha3)) EnterLane(2, reverse);
        }

        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint || (_gear && _gear.RelayActive) || SlimeRelayCourse.InLane(_slime.trans.position)
                || SlimeRideCourse.InLane(_slime.trans.position) || SlimeGearCourse.InLane(_slime.trans.position)) return;
            int lane = Mathf.RoundToInt((_slime.trans.position.x - LaneX(0)) / Spacing);
            bool here = lane >= 0 && lane < 3;
            Color old = GUI.color;
            float x = Screen.width - 244, y = _slime.ShowsSecondSupply ? 204 : 154;
            GUI.color = new Color(.04f, .08f, .12f, .88f);
            GUI.DrawTexture(new Rect(x, y, 230, 212), Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.Label(new Rect(x+12, y+5, 210, 22), "试跑     1  宽      2  中      3  窄");
            GUI.Label(new Rect(x+12, y+27, 210, 22), "Shift + 1 / 2 / 3  反向    W  前进");
            GUI.color = here ? _paint[lane].color : new Color(.7f, .85f, .9f);
            GUI.Label(new Rect(x+12, y+49, 218, 22), here ? _labels[lane] : "数字键选道，依次穿管和过栅栏");
            GUI.color = new Color(.40f, 1f, .82f);
            GUI.Label(new Rect(x+12, y+72, 212, 22), "4   分身接力      双盘开闸");
            GUI.Label(new Rect(x+12, y+94, 212, 22), "5   移动钢板      分身附着");
            GUI.Label(new Rect(x+12, y+116, 212, 22), "6   旋转齿轮      调速甩脱");
            GUI.Label(new Rect(x+12, y+138, 212, 22), "7   空中接力      甩上高台");
            GUI.Label(new Rect(x+12, y+160, 212, 22), "8   双轮接力      空中换团");
            GUI.color = Color.white;
            GUI.Label(new Rect(x+12, y+182, 214, 22), "长按 Q 分裂   Tab 换团   P 合体");
            GUI.color = old;
        }
    }
}

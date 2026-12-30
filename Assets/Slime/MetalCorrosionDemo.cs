using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Slime
{
    // Keep these values in sync with the substrate selector in CorrodibleMetal.shader.
    public enum MetalAlloy { Steel, DarkSteel, Brass, Aluminium }

    // Build before Slime_PBF.Start takes its snapshot of the scene colliders.
    [RequireComponent(typeof(Slime_PBF))]
    public sealed class MetalCorrosionDemo : MonoBehaviour
    {
        public CorrosionStyle style;
        [UnityEngine.Serialization.FormerlySerializedAs("acid")]
        [SerializeField] private AcidProfile primary = new() { strength = .2f };
        private readonly AcidProfile _child = new();
        private bool _divided, _childControlled;
        internal AcidProfile Primary => primary;
        internal AcidProfile Child => _divided ? _child : null;
        public AcidProfile acid => _childControlled ? _child : primary;
        public AcidProfile OtherAcid => _childControlled ? primary : Child;
        [Range(0, 1)] public float armorWear = .82f;
        [Range(0, .9f)] public float armorAnisotropy = .68f;
        private CorrosionStyle _appliedStyle;
        private static readonly string[] Modes = { "氧化液 · 锈蚀", "纯酸 · 层纹", "铜离子 · 析铜" };
        private static readonly Color[] Accents =
        {
            new(1f, 0.43f, 0.24f), new(1f, 0.82f, 0.26f), new(0.25f, 0.85f, 1f)
        };
        public Vector3 canPosition = new(-0.14f, 0, 1.55f);
        public Vector3 framePosition = new(-0.65f, 0, 3.2f);
        public Vector3 armorPosition = new(-1.68f, 0, 1.3f);
        public Vector3 platePosition = new(0, 0, 7.4f);
        [Tooltip("Use Block for a puzzle wall. Change to Dither after unlocking it.")]
        public CameraOcclusion plateCamera = CameraOcclusion.Dither;
        private CameraOccluder _plateOccluder;
        private CameraOcclusion _appliedPlateCamera;
        [Min(0.1f)] public float canSeconds = 4.2f;
        [Min(0.1f)] public float frameSeconds = 1.6f;
        [Min(0.1f)] public float armorSeconds = 2.4f;
        [Min(0.1f)] public float plateSeconds = 2f;

        private Shader _shader;
        private Slime_PBF _slime;
        private SlimeRideCourse _ride;
        private SlimeGearCourse _gear;
        private Material _steel, _dark, _brass, _wood;
        private Material _armorSteel, _armorDark, _armorBrass;
        private float _appliedWear, _appliedAnisotropy;
        private Mesh _cube, _sphere, _cylinder, _band;
        private CorrodibleMetal[] _parts;
        private CorrodibleMetal _focus;
        private List<Material> _materials = new();
        private string _status, _tally;
        private string _strengthLabel, _rateLabel;
        private float _lastStrength = -1f, _lastSteel = -1f, _lastBrass = -1f;
        private int _lastCount = -1;
        private int _lastPercent = -1;
        private bool _wasReacting;
        private bool _wasCarried;
        private SlimeReagentArt _flasks;
        private readonly Transform[] _bottles = new Transform[9];
        private readonly float[] _refillAt = new float[9];
        private string _supplyLabel, _otherLabel, _parentMassLabel, _childMassLabel;
        private int _lastSupply = -1, _lastOther = -1;

        private void Awake()
        {
            _slime = GetComponent<Slime_PBF>();
            if (!enabled || RuntimePerfProbe.SkipGameplay)
            {
                enabled = false;
                return;
            }

            _cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            _sphere = Resources.GetBuiltinResource<Mesh>("Sphere.fbx");
            _cylinder = Resources.GetBuiltinResource<Mesh>("Cylinder.fbx");
            _shader = Resources.Load<Shader>("CorrodibleMetal");
            _steel = Finish("9FBAD2");
            _dark = Finish("283855", MetalAlloy.DarkSteel);
            _brass = Finish("E69B3C", MetalAlloy.Brass);
            _wood = Finish("784532", metallic: 0);

            var root = Group(transform, "Corrosion", Vector3.zero);
            BuildCan(root);
            BuildFrame(root);
            BuildArmor(root);
            BuildPlate(root);
            _parts = GetComponentsInChildren<CorrodibleMetal>();
            BuildMovingPlate();
            BuildGear();
            BindAcid();
            _flasks = new SlimeReagentArt(transform);
            PlaceBottles(0, Vector3.zero);
            PlaceBottles(3, new Vector3(SlimeRideCourse.Lane, 0f, .225f));
            PlaceBottles(6, SlimeGearCourse.StartPoint + Vector3.forward * .225f);
            SetStyle(style);
        }

        private void PlaceBottles(int i, Vector3 center)
        {
            _bottles[i] = _flasks.Create(center + Vector3.right * 2.45f, CorrosionStyle.Oxidizing);
            _bottles[i+1] = _flasks.Create(center + Vector3.right * 1.35f, CorrosionStyle.Acid);
            _bottles[i+2] = _flasks.Create(center - Vector3.right * 1.35f, CorrosionStyle.Copper);
        }

        public void ResetChemistry()
        {
            primary.ClearStock();
            _child.ClearStock();
            SetStyle(style);
            for (int i = 0; i < _bottles.Length; i++)
            {
                _refillAt[i] = 0f;
                _bottles[i].gameObject.SetActive(true);
            }
        }

        public void Drink(CorrosionStyle kind)
        {
            acid.Refill(kind);
            SetStyle(kind);
        }

        private void FixedUpdate()
        {
            Vector3 player = _slime.trans.position;
            for (int i = 0; i < _bottles.Length; i++)
            {
                var vial = _bottles[i];
                Vector3 center = vial.position + Vector3.up * .22f;
                float d2 = (player - center).sqrMagnitude;
                if (_refillAt[i] > 0f)
                {
                    if (Time.time >= _refillAt[i] && d2 > 1f && _slime.CoveringBody(center) < 0)
                    {
                        vial.gameObject.SetActive(true);
                        _refillAt[i] = 0f;
                    }
                    continue;
                }
                int owner = _slime.CoveringBody(center);
                if (owner < 0) continue;
                var kind = (CorrosionStyle)(i % 3);
                var reservoir = owner == 1 ? _child : primary;
                if (reservoir.Stock(kind) >= AcidProfile.Capacity) continue;
                reservoir.Refill(kind);
                if (reservoir == acid) style = _appliedStyle = kind;
                vial.gameObject.SetActive(false);
                _refillAt[i] = Time.time + 10f;
            }
        }

        private void BindAcid()
        {
            primary.ClearStock();
            primary.Select(style);
            if (_ride) _ride.Plate.acid = primary;
            if (_gear) _gear.Rotor.acid = primary;
            foreach (var part in _parts)
            {
                if (!part) continue;
                part.acid = primary;
                for (int i = 0; i < part.Fragments.Count; i++)
                    part.Fragments[i].acid = primary;
            }
        }

        public void SetStyle(CorrosionStyle value)
        {
            style = _appliedStyle = value;
            acid.Select(value);
        }

        internal void Divide(float share)
        {
            primary.DivideInto(_child, share);
            _divided = true;
            _childControlled = false;
            int sent = Mathf.RoundToInt(100f * share);
            _parentMassLabel = $"主团 {100 - sent}%";
            _childMassLabel = $"分身 {sent}%";
            _lastStrength = -1f;
        }

        internal void SelectBody(int body)
        {
            bool child = body == 1 && _divided;
            if (_childControlled == child) return;
            _childControlled = child;
            _lastStrength = -1f;
            style = _appliedStyle = acid.Selected;
        }

        internal void Combine(float share)
        {
            if (!_divided) return;
            primary.Recombine(_child, share);
            _divided = _childControlled = false;
            _lastStrength = -1f;
            style = _appliedStyle = primary.Selected;
        }

        private void OnDestroy()
        {
            _flasks?.Dispose();
            if (_band) Destroy(_band);
            foreach (var material in _materials) Destroy(material);
        }

        private static Transform Group(Transform parent, string label, Vector3 pos)
        {
            var t = new GameObject(label).transform;
            t.SetParent(parent, false);
            t.localPosition = pos;
            return t;
        }

        private static Transform Piece(Transform parent, string label, Vector3 pos, Vector3 size, float seconds)
        {
            var t = Group(parent, label, pos);
            t.gameObject.AddComponent<BoxCollider>().size = size;
            t.gameObject.AddComponent<CorrodibleMetal>().seconds = seconds;
            t.gameObject.AddComponent<CameraOccluder>().Mode = CameraOcclusion.Dither;
            return t;
        }

        // Built-in FBX bounds differ between shapes. Size is the desired full span on each axis.
        private void Shape(Transform parent, Mesh mesh, Material finish, Vector3 pos, Vector3 size, float roll = 0)
        {
            var t = Group(parent, mesh.name, pos);
            t.localRotation = Quaternion.Euler(0, 0, roll);
            Vector3 span = mesh.bounds.size;
            t.localScale = new Vector3(size.x / span.x, size.y / span.y, size.z / span.z);
            t.gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
            t.gameObject.AddComponent<MeshRenderer>().sharedMaterial = finish;
        }

        private void Timber(Transform parent, Vector3 pos, Vector3 size, float postClearance = 0f)
        {
            var t = Group(parent, "Timber", pos);
            t.gameObject.AddComponent<BoxCollider>().size = size;
            if (postClearance > 0f) t.gameObject.AddComponent<SlimeFlowPost>().clearance = postClearance;
            Shape(t, _cube, _wood, Vector3.zero, size);
            t.gameObject.AddComponent<CameraOccluder>().Mode = CameraOcclusion.Dither;
        }

        private Material Finish(string hex, MetalAlloy alloy = MetalAlloy.Steel, float metallic = .9f)
        {
            ColorUtility.TryParseHtmlString("#" + hex, out Color tint);
            var mat = new Material(_shader) { name = $"{alloy} {hex}", color = tint };
            mat.SetFloat("_Metallic", metallic);
            mat.SetFloat("_Alloy", (int)alloy);
            _materials.Add(mat);
            return mat;
        }

        private void BuildCan(Transform root)
        {
            // Printed paint is not the colour of the exposed aluminium.
            var red = Finish("D73025", MetalAlloy.Aluminium, .4f);
            var cream = Finish("FFF0BB", MetalAlloy.Aluminium, .3f);
            var silver = Finish("9FBAD2", MetalAlloy.Aluminium);
            var dark = Finish("283855", MetalAlloy.Aluminium);
            const float scale = 1.2f;
            var t = Piece(root, "易拉罐", canPosition + Vector3.up * (0.31f * scale),
                new(0.35f, 0.62f, 0.35f), canSeconds);
            t.localScale = Vector3.one * scale;
            t.GetComponent<CorrodibleMetal>().carryable = true;
            t.GetComponent<CorrodibleMetal>().shellThickness = 0.012f;
            Shape(t, _cylinder, red, Vector3.zero, new(0.35f, 0.54f, 0.35f));
            foreach (int s in new[] { -1, 1 })
            {
                Shape(t, _cylinder, silver, new(0, s * 0.274f, 0), new(0.33f, 0.024f, 0.33f));
                Shape(t, _cylinder, silver, new(0, s * 0.296f, 0), new(0.31f, 0.025f, 0.31f));
                Shape(t, _cylinder, cream, new(0, s * 0.218f, 0), new(0.352f, 0.014f, 0.352f));
            }
            Shape(t, _sphere, dark, new(0, 0.309f, -0.064f), new(0.077f, 0.007f, 0.10f));
            Shape(t, _sphere, silver, new(0, 0.313f, 0.021f), new(0.067f, 0.014f, 0.11f));
            Shape(t, _sphere, dark, new(0, 0.319f, 0.04f), new(0.038f, 0.006f, 0.047f));
            Shape(t, _sphere, cream, new(0, 0, -0.155f), new(0.21f, 0.28f, 0.062f), -22);
            Shape(t, _sphere, red, new(0, 0, -0.18f), new(0.092f, 0.17f, 0.018f), -22);
        }

        private void BuildFrame(Transform root)
        {
            var frame = Group(root, "Frame", framePosition);
            foreach (int s in new[] { -1, 1 })
                Timber(frame, new(s * 0.85f, 0.62f, 0), new(0.18f, 1.24f, 0.28f), postClearance: .05f);

            string[] names = { "框架 · 下梁", "框架 · 中梁", "框架 · 上梁" };
            for (int i = 0; i < names.Length; i++)
            {
                var t = Piece(frame, names[i], new(0, 0.16f + i * 0.43f, 0), new(1.52f, 0.22f, 0.16f), frameSeconds);
                t.GetComponent<CorrodibleMetal>().mount = MetalMount.BothEnds;
                Shape(t, _cube, _dark, Vector3.zero, new(1.52f, 0.19f, 0.10f));
                foreach (int s in new[] { -1, 1 })
                {
                    Shape(t, _cube, _steel, new(0, s * 0.093f, 0), new(1.52f, 0.034f, 0.16f));
                    Shape(t, _cube, _brass, new(s * 0.68f, 0, 0), new(0.15f, 0.22f, 0.17f));
                    Shape(t, _sphere, _dark, new(s * 0.68f, 0, -0.083f), new(0.064f, 0.032f, 0.032f));
                }
            }
        }

        private void BuildGear()
        {
            var root = Group(transform, "Rotation test", SlimeGearCourse.StartPoint);
            _gear = gameObject.AddComponent<SlimeGearCourse>();
            _gear.Initialize(root, CreateRotor(root, "传动齿轮", 1.65f), _slime);
        }

        internal CorrodibleMetal CreateRotor(Transform root, string label, float height)
        {
            var rotor = Piece(root, label, new Vector3(0,height,2.5f), new(3.2f,3.2f,.32f), 6.5f);
            var metal = rotor.GetComponent<CorrodibleMetal>();
            metal.acid = primary;
            metal.followMeshOutline = true;
            metal.AttachTo(new Rect(-.2f, -.2f, .4f, .4f));
            return metal;
        }

        private void BuildMovingPlate()
        {
            var root = Group(transform, "Moving metal", Vector3.right * SlimeRideCourse.Lane);
            var t = Piece(root, "吊运钢板", SlimeRideCourse.Home, new(1.64f, 1.24f, .16f), 4.6f);
            Shape(t, _cube, _armorSteel, Vector3.zero, new(1.64f, 1.24f, .14f));
            for (int s = -1; s <= 1; s += 2)
            {
                Shape(t, _cube, _dark, new(s*.764f, 0, 0), new(.108f, 1.24f, .16f));
                Shape(t, _cube, _brass, new(s*.675f, 0, -.074f), new(.028f, 1.24f, .012f));
                for (int i = -1; i <= 1; i++)
                    Shape(t, _sphere, _brass, new(s*.762f, i*.46f, -.08f), new(.05f, .05f, .022f));
            }
            var plate = t.GetComponent<CorrodibleMetal>();
            plate.AttachTo(new Rect(-.78f, .54f, 1.56f, .09f));
            _ride = gameObject.AddComponent<SlimeRideCourse>();
            _ride.Initialize(root, plate, _slime);
        }

        private void BuildPlate(Transform root)
        {
            var plate = Piece(root, "防护钢板", platePosition + Vector3.up * 0.78f,
                new(2.52f, 1.56f, 0.16f), plateSeconds);
            _plateOccluder = plate.GetComponent<CameraOccluder>();
            _plateOccluder.Mode = _appliedPlateCamera = plateCamera;
            Shape(plate, _cube, _dark, Vector3.zero, new(2.52f, 1.56f, 0.12f));
            foreach (int side in new[] { -1, 1 })
            {
                Shape(plate, _cube, _steel, new(0, side * 0.74f, 0), new(2.52f, 0.08f, 0.16f));
                Shape(plate, _cube, _steel, new(side * 1.19f, 0, 0), new(0.14f, 1.4f, 0.16f));
                for (int i = -2; i <= 2; i++)
                {
                    Shape(plate, _sphere, _dark, new(side * 1.19f, i * 0.30f, -0.08f), new(0.065f, 0.065f, 0.03f));
                    Shape(plate, _cube, _brass, new(side * 0.99f, i * 0.30f, 0), new(0.15f, 0.075f, 0.14f), 35 * side);
                }
            }
        }

        private void BuildArmor(Transform root)
        {
            var rack = Group(root, "Armor", armorPosition);
            Timber(rack, new(0, 0.54f, 0), new(0.14f, 1.08f, 0.14f), postClearance: .085f);
            Timber(rack, new(0, 0.68f, 0), new(0.88f, 0.095f, 0.12f));
            Timber(rack, new(0, 0.055f, 0), new(0.57f, 0.11f, 0.46f));

            // Keep metal finishes independent of the can labels, wooden rack and painted beams.
            Material Brushed(Material source)
            {
                var mat = new Material(source);
                _materials.Add(mat);
                return mat;
            }
            _armorSteel = Brushed(_steel);
            _armorDark = Brushed(_dark);
            _armorBrass = Brushed(_brass);
            ApplyBrushing();

            var chest = Piece(rack, "胸甲", new(0, 0.49f, 0), new(0.57f, 0.59f, 0.42f), armorSeconds);
            // The breastplate hangs at the centre of the crossbar, not from its lower trim.
            chest.GetComponent<CorrodibleMetal>().AttachTo(new Rect(-.10f, .14f, .20f, .10f));
            Shape(chest, _sphere, _armorSteel, Vector3.zero, new(0.57f, 0.59f, 0.42f));
            // Butt the steel waist against the upper edge of the solid brass rim.
            Shape(chest, _cylinder, _armorDark, new(0, -0.1625f, 0), new(0.47f, 0.115f, 0.37f));
            _band = BrassBand.Create();
            Vector3 waist = new(0, -.24f, 0);
            Shape(chest, _band, _armorBrass, waist, new(.49f, .04f, .39f));
            chest.GetComponent<CorrodibleMetal>().SetOpening(_band, new Bounds(waist, new(.274f, .04f, .218f)));
            Shape(chest, _cube, _armorBrass, new(0, 0.018f, -0.204f), new(0.14f, 0.14f, 0.03f), 45);
            Shape(chest, _cube, _armorDark, new(0, 0.018f, -0.221f), new(0.087f, 0.087f, 0.02f), 45);
            foreach (int s in new[] { -1, 1 })
            {
                var arm = Piece(rack, s < 0 ? "肩甲 · 左" : "肩甲 · 右", new(s * 0.415f, 0.66f, 0),
                    new(0.26f, 0.32f, 0.38f), armorSeconds);
                // The thinner axis here and on the helmet is X. Mount coordinates are Z/Y.
                arm.GetComponent<CorrodibleMetal>().AttachTo(new Rect(-.06f, -.03f, .12f, .10f));
                Shape(arm, _sphere, _armorDark, Vector3.zero, new(0.27f, 0.32f, 0.38f));
                Shape(arm, _sphere, _armorBrass, new(0, -0.038f, 0), new(0.28f, 0.13f, 0.39f), s * 16);
                Shape(arm, _sphere, _armorSteel, new(0, 0.023f, 0), new(0.28f, 0.28f, 0.395f));
            }

            var helm = Piece(rack, "头盔", new(0, 1.005f, 0), new(0.41f, 0.45f, 0.45f), armorSeconds);
            helm.GetComponent<CorrodibleMetal>().AttachTo(new Rect(-.07f, -.225f, .14f, .30f));
            Shape(helm, _sphere, _armorSteel, new(0, 0.032f, 0), new(0.415f, 0.387f, 0.43f));
            Shape(helm, _cylinder, _armorDark, new(0, -0.09f, 0), new(0.40f, 0.26f, 0.41f));
            Shape(helm, _cylinder, _armorBrass, new(0, 0.025f, 0), new(0.427f, 0.038f, 0.445f));
            Shape(helm, _cylinder, _armorSteel, new(0, -0.132f, 0), new(0.411f, 0.164f, 0.42f));
            Shape(helm, _cube, _armorBrass, new(0, -0.07f, -0.21f), new(0.043f, 0.2f, 0.027f));
            for (int i = -2; i <= 2; i++)
                if (i != 0) Shape(helm, _cube, _armorDark, new(i * 0.043f, -0.135f, -0.21f + i * i * 0.005f),
                    new(0.017f, 0.073f, 0.012f));
        }

        private void ApplyBrushing()
        {
            _appliedWear = armorWear;
            _appliedAnisotropy = armorAnisotropy;
            void Configure(Material material, float wear)
            {
                material.SetFloat("_BrushWear", armorWear * wear);
                material.SetFloat("_Anisotropy", armorAnisotropy);
                material.SetFloat("_Metallic", armorWear + armorAnisotropy > 0 ? .97f : .9f);
            }
            Configure(_armorSteel, 1);
            Configure(_armorDark, .9f);
            Configure(_armorBrass, .75f);
        }

        private static Color Accent(AcidProfile profile)
        {
            if (!profile.Active) return new Color(.42f, 1f, .81f);
            float3 w = profile.Weights;
            return w.x * Accents[0] + w.y * Accents[1] + w.z * Accents[2];
        }

        private static void SupplyLabel(AcidProfile profile, ref int last, ref string label)
        {
            int supply = Mathf.CeilToInt(profile.Remaining * 10f);
            int mode = !profile.Active ? 4 : profile.Mixed ? 3 : (int)profile.Selected;
            int key = supply * 5 + mode;
            if (last == key) return;
            last = key;
            string name = mode == 3 ? "混合液" : mode == 4 ? "中性" : Modes[mode];
            label = profile.Active ? $"{name}   {supply * .1f:0.0}" : "中性 · 不腐蚀";
        }

        private void UpdateAcidHud()
        {
            SupplyLabel(acid, ref _lastSupply, ref _supplyLabel);
            if (_divided) SupplyLabel(OtherAcid, ref _lastOther, ref _otherLabel);
            float strength = Mathf.Clamp(acid.strength, 0f, 2f);
            if (_lastStrength != strength)
            {
                _lastStrength = strength;
                int percent = Mathf.RoundToInt(100f * strength);
                _strengthLabel = _divided
                    ? $"{(_childControlled ? _childMassLabel : _parentMassLabel)}    强度 {percent}%"
                    : $"反应强度   {percent}%";
            }
            float steel = math.round(math.csum(acid.Contributions(style, MetalAlloy.Steel)) * 100f) * .01f;
            float brass = math.round(math.csum(acid.Contributions(style, MetalAlloy.Brass)) * 100f) * .01f;
            if (_lastSteel == steel && _lastBrass == brass) return;
            _lastSteel = steel;
            _lastBrass = brass;
            static string Speed(float rate) => rate == 0 ? "不腐蚀" : $"{rate:0.##}×";
            _rateLabel = $"钢  {Speed(steel)}       黄铜  {Speed(brass)}";
        }

        private void Update()
        {
            if (_plateOccluder && _appliedPlateCamera != plateCamera)
                _plateOccluder.Mode = _appliedPlateCamera = plateCamera;
            if (_appliedWear != armorWear || _appliedAnisotropy != armorAnisotropy) ApplyBrushing();
            if (Input.GetKeyDown(KeyCode.F4)) acid.Cycle();
            else if (style != _appliedStyle) SetStyle(style);
            style = _appliedStyle = acid.Selected;
            if (Input.GetKeyDown(KeyCode.F5))
                acid.strength = acid.strength < .4f ? .4f : acid.strength < 1f ? 1f : .2f;
            var previous = _focus;
            if (Input.GetKeyDown(KeyCode.F3))
            {
                _slime.ResetParticles();
                if (_ride) _ride.ResetMotor();
                if (_gear) _gear.ResetMotor();
                _slime.ResetMetals();
                ResetChemistry();
                _focus = null;
            }
            UpdateAcidHud();
            void Consider(CorrodibleMetal part)
            {
                if (part.IsCarried) _focus = part;
                else if (part.Reacting && (!_focus || !_focus.IsCarried))
                {
                    if (!_focus || !_focus.Reacting || part.Progress > _focus.Progress) _focus = part;
                }
            }
            int count = 0;
            foreach (var part in _parts)
            {
                if (!part) continue;
                if (part.Consumed && part.Fragments.Count == 0) count++;
                Consider(part);
                for (int i = 0; i < part.Fragments.Count; i++) Consider(part.Fragments[i]);
            }

            int percent = _focus ? Mathf.FloorToInt(100 * _focus.Progress) : 0;
            bool reacting = _focus && _focus.Reacting;
            bool carried = _focus && _focus.IsCarried;
            if (previous == _focus && _lastCount == count && _lastPercent == percent &&
                _wasReacting == reacting && _wasCarried == carried)
                return;
            if (_lastCount != count) _tally = $"已溶解  {count} / {_parts.Length}           F3  重置";
            _lastCount = count;
            _lastPercent = percent;
            _wasReacting = reacting;
            _wasCarried = carried;
            _status = count == _parts.Length ? "金属已全部溶解" : "贴住金属进行腐蚀";
            if (_focus && !_focus.Consumed)
            {
                string state = carried ? "裹挟中" : reacting ? "腐蚀中" : _focus.Perforated ? "已穿孔" : "已暂停";
                _status = $"{_focus.name}  {percent}%  {state}";
            }
        }

        private bool _hudReady;

        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint) return;
            if (!_hudReady)
            {
                // Avoid synchronous fallback font loads on a pickup or recombination.
                GUI.skin.label.CalcSize(new GUIContent(string.Join(" ", Modes) +
                    " 0123456789.%× 主团分身强度混合液 钢黄铜贴住金属进行腐蚀 裹挟中已穿孔暂停"));
                _hudReady = true;
            }
            bool course = (_gear && _gear.RelayActive) || SlimeRideCourse.InLane(_slime.trans.position) || SlimeGearCourse.InLane(_slime.trans.position)
                || SlimeRelayCourse.InLane(_slime.trans.position);
            float x = Screen.width - 244;
            Color previous = GUI.color;
            GUI.color = new Color(0.04f, 0.08f, 0.12f, 0.88f);
            GUI.DrawTexture(new Rect(x, 14, 230, course ? 85 : 132), Texture2D.whiteTexture);
            Color accent = Accent(acid);
            GUI.color = accent;
            GUI.Label(new Rect(x + 12, 19, 152, 22), _supplyLabel);
            GUI.color = Color.white;
            GUI.Label(new Rect(x + 162, 19, 64, 22), "F4  切换");
            GUI.Label(new Rect(x + 12, 41, 152, 22), _strengthLabel);
            GUI.Label(new Rect(x + 162, 41, 64, 22), "F5  强度");
            GUI.Label(new Rect(x + 12, 63, 214, 22), acid.Active ? _rateLabel : "吞食瓶子   蓝 铜   黄 酸   红 氧化");
            DrawStock(acid, x, 87);
            if (_divided)
            {
                float y = course ? 105 : 154;
                GUI.color = new Color(.04f,.08f,.12f,.9f);
                GUI.DrawTexture(new Rect(x,y,230,42),Texture2D.whiteTexture);
                GUI.color = Color.white;
                GUI.Label(new Rect(x+12,y+5,72,22), _childControlled ? _parentMassLabel : _childMassLabel);
                GUI.color = Accent(OtherAcid);
                GUI.Label(new Rect(x+88,y+5,138,22),_otherLabel);
                DrawStock(OtherAcid, x, y+30);
            }
            if (course) { GUI.color = previous; return; }
            GUI.color = Color.white;
            GUI.Label(new Rect(x + 12, 94, 210, 22), !acid.Active && !_focus ? "分身可贴附，药剂用完即停" : _status);
            GUI.Label(new Rect(x + 12, 116, 210, 22), _tally);
            GUI.color = accent;
            GUI.DrawTexture(new Rect(x, 142, 230 * (_focus ? _focus.Progress : 0), 4), Texture2D.whiteTexture);
            GUI.color = previous;
        }

        private static void DrawStock(AcidProfile profile, float x, float y)
        {
            for (int i = 0; i < 3; i++)
            {
                float left = x + 10 + 72 * i;
                GUI.color = Accents[i] * new Color(1,1,1,.23f);
                GUI.DrawTexture(new Rect(left,y,66,5),Texture2D.whiteTexture);
                GUI.color = Accents[i];
                float ratio = Mathf.Clamp01(profile.Stock((CorrosionStyle)i) / AcidProfile.Capacity);
                GUI.DrawTexture(new Rect(left,y,66*ratio,5),Texture2D.whiteTexture);
            }
        }
    }
}

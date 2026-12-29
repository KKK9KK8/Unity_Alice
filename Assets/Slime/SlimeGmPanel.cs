using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace Slime
{
    /// <summary>One field of a saved preset. Values are stored as text so the file stays readable.</summary>
    [Serializable]
    public class GmPresetEntry
    {
        public string type;
        public string field;
        public string value;
    }

    [Serializable]
    public class GmPreset
    {
        public string label;
        public string savedAt;
        public List<GmPresetEntry> values = new List<GmPresetEntry>();
    }

    /// <summary>
    /// Preset plumbing shared by the runtime panel and the editor menu. The panel writes presets
    /// while tuning in play mode; the menu replays one onto the scene components afterwards, because
    /// anything changed in play mode is reverted when play mode ends.
    /// </summary>
    public static class GmPresets
    {
        public const string SlimeType = "Slime_PBF";
        public const string ControllerType = "ControllerTest";

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Public fields the simulation writes itself (blockNum, bubblesNum, minPos...) must never be
        // treated as tunables; only these are public and meant to be changed by hand.
        private static readonly HashSet<string> PublicTunables = new HashSet<string>
        {
            "renderMode", "gridDebug", "componentDebug", "speed", "jumpSpeed",
        };

        /// <summary>Where presets live: next to the project in the editor, in the save folder in a build.</summary>
        public static string Folder
        {
            get
            {
#if UNITY_EDITOR
                return Path.Combine(Directory.GetParent(Application.dataPath).FullName, "GmPresets");
#else
                return Path.Combine(Application.persistentDataPath, "GmPresets");
#endif
            }
        }

        public static bool Supported(Type type) =>
            type == typeof(float) || type == typeof(int) || type == typeof(bool) || type.IsEnum;

        public static bool IsTunable(FieldInfo field)
        {
            if (field.IsStatic || field.IsInitOnly || field.IsLiteral) return false;
            bool serialized = field.IsDefined(typeof(SerializeField), false);
            if (!serialized && !(field.IsPublic && PublicTunables.Contains(field.Name))) return false;
            return Supported(field.FieldType);
        }

        public static IEnumerable<FieldInfo> TunableFields(Type type)
        {
            var fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Array.Sort(fields, (a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
            foreach (var field in fields)
                if (IsTunable(field))
                    yield return field;
        }

        public static string ToText(FieldInfo field, object target)
        {
            object value = field.GetValue(target);
            switch (value)
            {
                case float f: return f.ToString("R", Inv);
                case int i: return i.ToString(Inv);
                case bool b: return b ? "true" : "false";
                case Enum e: return e.ToString();
                default: return null;
            }
        }

        public static bool TryParse(FieldInfo field, string text, out object value)
        {
            value = null;
            if (string.IsNullOrEmpty(text)) return false;

            Type type = field.FieldType;
            if (type == typeof(float))
            {
                if (!float.TryParse(text, NumberStyles.Float, Inv, out float f) || float.IsNaN(f) || float.IsInfinity(f)) return false;
                value = f;
                return true;
            }
            if (type == typeof(int))
            {
                if (!int.TryParse(text, NumberStyles.Integer, Inv, out int i)) return false;
                value = i;
                return true;
            }
            if (type == typeof(bool))
            {
                if (!bool.TryParse(text, out bool b)) return false;
                value = b;
                return true;
            }
            if (type.IsEnum)
            {
                try
                {
                    value = Enum.Parse(type, text, true);
                    return true;
                }
                catch (ArgumentException)
                {
                    return false;
                }
            }
            return false;
        }

        /// <summary>Appends every tunable field of <paramref name="target"/> to the preset.</summary>
        public static void Capture(GmPreset preset, string typeName, object target)
        {
            if (target == null) return;

            foreach (var field in TunableFields(target.GetType()))
            {
                string text = ToText(field, target);
                if (text == null) continue;
                preset.values.Add(new GmPresetEntry { type = typeName, field = field.Name, value = text });
            }
        }

        /// <summary>Writes the preset onto a component. Returns how many fields were applied.</summary>
        public static int Apply(GmPreset preset, string typeName, object target)
        {
            if (preset?.values == null || target == null) return 0;

            int applied = 0;
            foreach (var entry in preset.values)
            {
                if (entry == null || entry.type != typeName) continue;

                var field = target.GetType().GetField(entry.field,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null || !IsTunable(field)) continue;
                if (!TryParse(field, entry.value, out object value)) continue;

                field.SetValue(target, value);
                applied++;
            }
            return applied;
        }

        public static string ToJson(GmPreset preset) => JsonUtility.ToJson(preset, true);

        public static GmPreset FromJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                return JsonUtility.FromJson<GmPreset>(json);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Slime GM] preset could not be read: " + e.Message);
                return null;
            }
        }

        public static string[] ListFiles()
        {
            try
            {
                return Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.json") : Array.Empty<string>();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Slime GM] preset folder could not be listed: " + e.Message);
                return Array.Empty<string>();
            }
        }
    }

    /// <summary>
    /// Stage edits until the pointer leaves the window. Presets capture the live values.
    /// Spawned automatically in the editor and in development builds; add it to a scene by hand if a
    /// release build needs it.
    /// </summary>
    public class SlimeGmPanel : MonoBehaviour
    {
        [Header("面板")]
        [SerializeField] private KeyCode toggleKey = KeyCode.F1;
        [SerializeField] private bool showOnStart = true;
        [SerializeField] private Rect windowRect = new Rect(12f, 12f, 460f, 660f);

        private sealed class Param
        {
            public string Group;
            public string Label;
            public string Tooltip;
            public object Target;
            public FieldInfo Field;
            public object PendingValue;
            public string DefaultText;
            // Text the user is typing; null means "show the current value".
            public string Edit;
        }

        private const string FeelGroup = "手感 · 流体";
        private const string ControlGroup = "控制权";
        private const string SurfaceGroup = "表面重建";
        private const string PerfGroup = "模拟开销";
        private const string DebugGroup = "外观与调试";
        private const string PlayerGroup = "玩家";
        private const string OtherGroup = "其他";

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly HashSet<string> WarnedFields = new HashSet<string>();

        private readonly List<Param> _params = new List<Param>();
        private readonly List<string> _groups = new List<string>();
        private readonly HashSet<string> _closed = new HashSet<string>();
        private readonly List<string> _presetFiles = new List<string>();

        private Slime_PBF _slime;
        private ControllerTest _controller;
        private bool _visible;
        internal void FoldForRelay() => _visible = false;
        internal bool PointerOverWindow => isActiveAndEnabled && _visible &&
            windowRect.Contains(new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y));
        private bool _wasOverWindow;
        private bool _clearFocus;
        internal bool EditingText => isActiveAndEnabled && _visible && GUIUtility.keyboardControl != 0;
        private bool HasEdits => _params.Exists(p => p.Edit != null);
        private bool _bound;
        private float _rebindTimer;
        private Vector2 _scroll;
        private string _presetName = "preset";
        private string _status = "";

        private float _frameAcc;
        private float _frameMax;
        private int _frameCount;
        private float _frameMsAvg;
        private float _frameMsMax;

        private float _scatterExtent = 6f;
        private float _scatterSpeed = 25f;
        private int _scatterSeed = 1;
        private float _impulseRadius = 3f;
        private float _impulseStrength = 30f;
        private bool _paused;
        private float _timeScale = 1f;
        // Keep the user's pause and speed independent of a temporary gameplay effect.
        internal float GameplayRate { get; set; } = 1f;
        internal float SimulationRate => _visible ? (_paused ? 0f : _timeScale) : 1f;

        private GUIStyle _windowStyle;
        private GUIStyle _headerStyle;
        private GUIStyle _rowStyle;
        private GUIStyle _valueStyle;
        private GUIStyle _hintStyle;
        private Texture2D _background;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (UnityEngine.Object.FindFirstObjectByType<SlimeGmPanel>() != null) return;

            // No DontSave: objects carrying that flag are invisible to FindFirstObjectByType, which
            // would let a second panel spawn on the next scene load. Runtime objects are never
            // written into the scene file anyway.
            var go = new GameObject("[Slime GM]");
            DontDestroyOnLoad(go);
            go.AddComponent<SlimeGmPanel>();
        }
#endif

        private void Awake()
        {
            _visible = showOnStart;
            _timeScale = Time.timeScale > 0f ? Time.timeScale : 1f;
        }

        private void Start()
        {
            Bind();
            RefreshPresetFiles();
        }

        private void Update()
        {
            if (Input.GetKeyDown(toggleKey))
            {
                _visible = !_visible;
                if (_visible && (!_bound || _slime == null)) Bind();
            }

            // The scene may not have been ready at Start, or the slime was destroyed with its scene.
            if (_visible && (!_bound || _slime == null))
            {
                _rebindTimer -= Time.unscaledDeltaTime;
                if (_rebindTimer <= 0f)
                {
                    _rebindTimer = 1f;
                    Bind();
                }
            }

            bool over = PointerOverWindow;
            if (_wasOverWindow && !over && Application.isFocused)
            {
                _clearFocus = true;
                if (_visible && _slime && HasEdits) ApplyEdits();
            }
            _wasOverWindow = over;

            Time.timeScale = SimulationRate * GameplayRate;
            TrackFrame();
        }

        private void OnDisable()
        {
            Time.timeScale = 1f;
        }

        private void OnDestroy()
        {
            Time.timeScale = 1f;
            if (_background != null) Destroy(_background);
        }

        private void TrackFrame()
        {
            float dt = Time.unscaledDeltaTime;
            _frameAcc += dt;
            _frameCount++;
            if (dt > _frameMax) _frameMax = dt;

            if (_frameAcc < 0.5f) return;
            _frameMsAvg = _frameAcc / _frameCount * 1000f;
            _frameMsMax = _frameMax * 1000f;
            _frameAcc = 0f;
            _frameMax = 0f;
            _frameCount = 0;
        }

        #region Binding

        private void Bind()
        {
            _slime = UnityEngine.Object.FindFirstObjectByType<Slime_PBF>();
            _controller = UnityEngine.Object.FindFirstObjectByType<ControllerTest>();
            _params.Clear();
            _groups.Clear();
            _bound = _slime != null;
            if (!_bound) return;

            AddParam(_slime, "gravity", FeelGroup, "重力",
                "默认 -5 对应空中使用场景重力。接触支撑面时保留软体的承重手感。");
            AddParam(_slime, "viscosityStrength", FeelGroup, "粘性",
                "邻居之间的速度混合强度。越大越稠、越不容易被扯散。");
            AddParam(_slime, "cohesion", FeelGroup, "邻粒牵引",
                "相邻粒子抵抗拉伸的强度。0 关闭，1 最强。高速冲击仍能让连接断开。");
            AddParam(_slime, "concentration", FeelGroup, "聚拢力",
                "受控团把粒子拉向中心的力度，同时决定跟随玩家速度的强度。");
            AddParam(_slime, "puddleConcentration", FeelGroup, "一滩保留比例",
                "非受控团保留的聚拢力比例。0 会摊成薄饼，一点就能保持厚度。");
            AddParam(_slime, "controllerRadiusScale", FeelGroup, "控制半径系数",
                "控制半径 = max(下限, 三个半轴之和 × 系数)。超过半径后逐渐减到尾部牵引强度。");
            AddParam(_slime, "tailPull", FeelGroup, "尾部牵引",
                "身体被拉长时，远端保留的牵引比例。0 恢复原来的半径截断。");
            AddParam(_slime, "autoReturn", FeelGroup, "小团自动归队",
                "实验功能，默认关闭。开启后分离的小团会沿地面寻找主团。");
            AddParam(_slime, "returnSpeed", FeelGroup, "归队速度",
                "小团沿途的目标速度，单位为世界单位每秒。");
            AddParam(_slime, "returnBudget", PerfGroup, "归队寻路预算",
                "所有小团共享的路径图每物理步最多展开多少格。");
            AddParam(_slime, "controllerRadiusMin", FeelGroup, "控制半径下限",
                "控制半径的下限（模拟单位，粒子静止间距约 0.76）。");

            AddParam(_slime, "controlSwitchRatio", ControlGroup, "切换比例",
                "挑战者要近这么多倍才会被考虑。1 = 立刻跟随最近的团。");
            AddParam(_slime, "controlSwitchMargin", ControlGroup, "切换余量",
                "挑战者至少要近这么多（模拟单位）。0 关闭这一项。");
            AddParam(_slime, "controlSwitchDwell", ControlGroup, "切换冷却 (tick)",
                "两次自动切换之间的最小固定帧数。50 tick 约等于一秒。");

            AddParam(_slime, "threshold", SurfaceGroup, "等值面阈值",
                "Marching Cubes 的密度阈值。越低表面越鼓，越高越瘦。");
            AddParam(_slime, "useAnisotropic", SurfaceGroup, "各向异性",
                "按协方差拉伸 splat，表面更平滑；关闭更快但更颗粒。");
            AddParam(_slime, "dropletRadius", SurfaceGroup, "液滴半径",
                "落单粒子周围画出的液滴半径（模拟单位）。");
            AddParam(_slime, "ccaBoundsPadding", SurfaceGroup, "包围盒余量",
                "放大组件包围盒，用来补回过去在密度场上测量的半径。");
            AddParam(_slime, "shadowMinParticles", SurfaceGroup, "透光投影粒子下限",
                $"每个连通团单独计算。小于下限的碎团和液滴不投影。范围 {Slime_PBF.MinShadowThreshold} 到 {PBF_Utils.Num}。");

            AddParam(_slime, "substeps", PerfGroup, "求解子步",
                "每个固定帧的求解子步数。越少越软、越省。");
            AddParam(_slime, "surfaceInterval", PerfGroup, "表面间隔",
                "每隔多少个固定帧重建一次表面。");
            AddParam(_slime, "ccaInterval", PerfGroup, "连通分析间隔",
                "每隔多少个固定帧跑一次连通组件分析。");
            AddParam(_slime, "maxFaces", PerfGroup, "最多几张脸",
                "关闭“只给受控团画脸”时的脸上限。");

            AddParam(_slime, "renderMode", DebugGroup, "渲染模式", "F2 切换 CPU Marching Cubes 和 GPU 光线步进。");
            AddParam(_slime, "bubbleSpeed", DebugGroup, "气泡速度", "气泡上升速度。");
            AddParam(_slime, "eyesOnlyOnControlled", DebugGroup, "只给受控团画脸",
                "关掉后每个团都可能有一张脸。");
            AddParam(_slime, "gridDebug", DebugGroup, "显示网格块", "Scene 视图里画出密度网格块。");
            AddParam(_slime, "componentDebug", DebugGroup, "显示组件框", "Scene 视图里画出组件包围盒。");
            AddParam(_slime, "componentDebugMax", DebugGroup, "组件框上限",
                "最多画多少个组件框。标签只给有脸的团。");
            AddParam(_slime, "logControlSwitch", DebugGroup, "记录控制权切换", "每次切换打一条日志。");

            AddParam(_controller, "speed", PlayerGroup, "移动速度", "玩家刚体的水平速度。");
            AddParam(_controller, "jumpSpeed", PlayerGroup, "跳跃速度", "按空格时加的竖直速度。");
            AddParam(_controller, "revealRadius", PlayerGroup, "遮挡窗口半径", "史莱姆周围可见区域的最小半径，身体拉长时自动扩大。");
            AddParam(_controller, "backgroundBlur", PlayerGroup, "遮挡背景虚化", "只模糊遮挡窗口里的远景。设为 0 时保留点阵边缘。");

            // Anything added to the components later still shows up, using its field name.
            AddUnlisted(_slime, OtherGroup);
            AddUnlisted(_controller, OtherGroup);

            foreach (var param in _params)
                if (!_groups.Contains(param.Group))
                    _groups.Add(param.Group);

            // Panel-only controls share the same edit buffer, but aren't scene preset fields.
            AddParam(this, nameof(_scatterExtent), "打散", "打散范围", "");
            AddParam(this, nameof(_scatterSpeed), "打散", "打散速度", "");
            AddParam(this, nameof(_impulseRadius), "冲击", "冲击半径", "");
            AddParam(this, nameof(_impulseStrength), "冲击", "冲击强度", "");
            AddParam(this, nameof(_timeScale), "时间", "时间倍率", "");
        }

        private void AddParam(object target, string fieldName, string group, string label, string tooltip)
        {
            if (target == null) return;

            var field = target.GetType().GetField(fieldName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field == null || !GmPresets.Supported(field.FieldType))
            {
                _status = "面板缺少字段 " + target.GetType().Name + "." + fieldName;
                return;
            }

            // A curated field that presets cannot capture would silently drop out of every saved
            // preset, so say so once instead of losing it later.
            if (!ReferenceEquals(target, this) && !GmPresets.IsTunable(field) && WarnedFields.Add(target.GetType().Name + "." + fieldName))
                Debug.LogWarning($"[Slime GM] {target.GetType().Name}.{fieldName} 不在预设范围内，保存预设时会被跳过。");

            _params.Add(new Param
            {
                Target = target,
                Field = field,
                Group = group,
                Label = label,
                Tooltip = tooltip,
                DefaultText = GmPresets.ToText(field, target),
            });
        }

        private void AddUnlisted(object target, string group)
        {
            if (target == null) return;

            foreach (var field in GmPresets.TunableFields(target.GetType()))
            {
                bool listed = false;
                for (int i = 0; i < _params.Count; i++)
                {
                    if (_params[i].Target == target && _params[i].Field.Name == field.Name)
                    {
                        listed = true;
                        break;
                    }
                }
                if (listed) continue;

                AddParam(target, field.Name, group, field.Name, field.GetCustomAttribute<TooltipAttribute>()?.tooltip);
            }
        }

        private void ResetGroup(string group)
        {
            foreach (var param in _params)
                if (param.Group == group) param.Edit = param.DefaultText;
            _status = group + " 已暂存默认值";
        }

        private static bool Valid(Param param)
        {
            if (!GmPresets.TryParse(param.Field, param.Edit, out param.PendingValue)) return false;
            if (param.PendingValue is int count)
            {
                switch (param.Field.Name)
                {
                    case "shadowMinParticles": return count >= Slime_PBF.MinShadowThreshold && count <= PBF_Utils.Num;
                    case "returnBudget": return count >= 128 && count <= 4096;
                    case "substeps":
                    case "maxFaces":
                    case "surfaceInterval":
                    case "ccaInterval": return count >= 1;
                    default: return count >= 0;
                }
            }
            if (param.PendingValue is float number)
            {
                switch (param.Field.Name)
                {
                    case "tailPull":
                    case "cohesion":
                    case "backgroundBlur": return number >= 0f && number <= 1f;
                    case "returnSpeed": return number >= .3f && number <= 3f;
                    case "revealRadius": return number >= .25f && number <= 1.2f;
                    case nameof(_timeScale):
                    case nameof(_impulseRadius):
                    case "distance":
                    case "controllerRadiusMin":
                    case "dropletRadius": return number > 0f;
                    case nameof(_scatterExtent): return number >= 0f;
                }
            }
            return true;
        }

        private void ApplyEdits()
        {
            // Parse the whole batch before touching either the solver or player.
            foreach (var param in _params)
            {
                if (param.Edit == null) continue;
                if (param.Target is UnityEngine.Object target && target && Valid(param)) continue;
                _status = param.Label + " 无效，本次修改均未生效";
                return;
            }

            int count = 0;
            foreach (var param in _params)
            {
                if (param.Edit == null) continue;
                param.Field.SetValue(param.Target, param.PendingValue);
                param.Edit = null;
                count++;
            }
            _status = "已应用 " + count + " 项修改";
        }

        #endregion

        #region Presets

        private void RefreshPresetFiles()
        {
            _presetFiles.Clear();
            _presetFiles.AddRange(GmPresets.ListFiles());
            _presetFiles.Sort(StringComparer.OrdinalIgnoreCase);
        }

        private string BuildPresetJson(string label)
        {
            var preset = new GmPreset
            {
                label = label,
                savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv),
            };
            GmPresets.Capture(preset, GmPresets.SlimeType, _slime);
            GmPresets.Capture(preset, GmPresets.ControllerType, _controller);
            return GmPresets.ToJson(preset);
        }

        private void SavePreset(string rawName)
        {
            string name = string.IsNullOrWhiteSpace(rawName) ? "preset" : rawName.Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');

            try
            {
                Directory.CreateDirectory(GmPresets.Folder);
                string path = Path.Combine(GmPresets.Folder, name + ".json");
                File.WriteAllText(path, BuildPresetJson(name), new UTF8Encoding(false));
                _status = "已保存 " + path;
            }
            catch (Exception e)
            {
                _status = "保存失败：" + e.Message;
            }
            RefreshPresetFiles();
        }

        private void LoadPreset(string path)
        {
            try
            {
                var preset = GmPresets.FromJson(File.ReadAllText(path));
                if (preset == null)
                {
                    _status = "预设读不出来：" + Path.GetFileName(path);
                    return;
                }

                int staged = 0;
                foreach (var entry in preset.values)
                {
                    if (entry == null) continue;
                    foreach (var p in _params)
                    {
                        if (p.Target.GetType().Name != entry.type || p.Field.Name != entry.field) continue;
                        p.Edit = entry.value ?? "";
                        staged++;
                        break;
                    }
                }
                _status = "已暂存 " + staged + " 项 · " + Path.GetFileName(path);
            }
            catch (Exception e)
            {
                _status = "读取失败：" + e.Message;
            }
        }

        private void DeletePreset(string path)
        {
            try
            {
                File.Delete(path);
                _status = "已删除 " + Path.GetFileName(path);
            }
            catch (Exception e)
            {
                _status = "删除失败：" + e.Message;
            }
            RefreshPresetFiles();
        }

        #endregion

        #region Drawing

        private void OnGUI()
        {
            if (!_visible) return;
            EnsureStyles();
            windowRect = GUILayout.Window(GetInstanceID(), windowRect, DrawWindow,
                "  Slime GM  ·  " + toggleKey + " 开关", _windowStyle);
            ClampWindow();
        }

        /// <summary>
        /// Keeps the window inside the game view. The default size is taller than a small game view,
        /// and a window dragged off screen cannot be dragged back without this.
        /// </summary>
        private void ClampWindow()
        {
            windowRect.width = Mathf.Min(windowRect.width, Mathf.Max(240f, Screen.width - 8f));
            windowRect.height = Mathf.Min(windowRect.height, Mathf.Max(200f, Screen.height - 8f));
            windowRect.x = Mathf.Clamp(windowRect.x, 0f, Mathf.Max(0f, Screen.width - windowRect.width));
            windowRect.y = Mathf.Clamp(windowRect.y, 0f, Mathf.Max(0f, Screen.height - windowRect.height));
        }

        private void EnsureStyles()
        {
            if (_windowStyle != null) return;

            _background = new Texture2D(1, 1) { hideFlags = HideFlags.DontSave };
            _background.SetPixel(0, 0, new Color(0.09f, 0.10f, 0.12f, 0.95f));
            _background.Apply();

            _windowStyle = new GUIStyle(GUI.skin.window);
            _windowStyle.normal.background = _background;
            _windowStyle.normal.textColor = new Color(0.92f, 0.95f, 1f);
            _windowStyle.fontSize = 13;
            _windowStyle.fontStyle = FontStyle.Bold;
            _windowStyle.padding = new RectOffset(10, 10, 24, 10);

            _headerStyle = new GUIStyle(GUI.skin.label);
            _headerStyle.fontStyle = FontStyle.Bold;
            _headerStyle.normal.textColor = new Color(0.55f, 0.85f, 1f);

            _rowStyle = new GUIStyle(GUI.skin.label);
            _rowStyle.normal.textColor = new Color(0.88f, 0.90f, 0.94f);
            _rowStyle.alignment = TextAnchor.MiddleLeft;

            _valueStyle = new GUIStyle(GUI.skin.textField);
            _valueStyle.alignment = TextAnchor.MiddleRight;

            _hintStyle = new GUIStyle(GUI.skin.label);
            _hintStyle.fontSize = 11;
            _hintStyle.wordWrap = true;
            _hintStyle.normal.textColor = new Color(0.68f, 0.73f, 0.80f);
        }

        private void DrawWindow(int id)
        {
            if (!_bound || _slime == null)
            {
                GUILayout.Label("场景里找不到 Slime_PBF。", _rowStyle);
                GUI.DragWindow(new Rect(0f, 0f, windowRect.width, 24f));
                return;
            }

            if (_clearFocus)
            {
                GUI.FocusControl(null);
                GUIUtility.keyboardControl = 0;
                _clearFocus = false;
            }
            GUILayout.BeginHorizontal();
            GUILayout.Label(HasEdits ? "有待应用修改 · 鼠标移出面板后统一生效" : "默认值取自启动时 · 输入后移出面板生效", _hintStyle);
            if (GUILayout.Button("撤销编辑", GUILayout.Width(76f)))
            {
                foreach (var p in _params) p.Edit = null;
                _status = "已撤销未生效的修改";
                _clearFocus = true;
            }
            GUILayout.EndHorizontal();
            _scroll = GUILayout.BeginScrollView(_scroll, false, false);
            DrawStats();
            DrawActions();
            DrawTime();
            DrawParams();
            DrawPresets();
            GUILayout.EndScrollView();

            if (!string.IsNullOrEmpty(_status))
                GUILayout.Label(_status, _hintStyle);

            GUI.DragWindow(new Rect(0f, 0f, windowRect.width, 24f));
        }

        private void Section(string title)
        {
            GUILayout.Space(6f);
            GUILayout.Label(title, _headerStyle);
        }

        private void InfoRow(string label, string value)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _rowStyle, GUILayout.Width(64f));
            GUILayout.Label(value, _rowStyle, GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();
        }

        private void DrawFields(string group)
        {
            foreach (var param in _params)
                if (param.Group == group) DrawParam(param);
        }

        private void DrawStats()
        {
            Section("状态");
            float fps = _frameMsAvg > 0.01f ? 1000f / _frameMsAvg : 0f;
            InfoRow("帧时间", string.Format(Inv, "{0:0.00} ms 均值 / {1:0.00} ms 峰值  ({2:0} fps)",
                _frameMsAvg, _frameMsMax, fps));
            InfoRow("粒子", string.Format(Inv, "{0}  团 {1}  受控团 {2}",
                _slime.ParticleCount, _slime.ComponentCount, _slime.ControlledParticleCount));
            InfoRow("CPU / 物理步", string.Format(Inv, "合计 {0:F2} ms   表面 {1:F2} ms",
                _slime.FixedCpuMs, _slime.SurfaceCpuMs));
            if (_slime.ActiveRenderMode == Slime_PBF.RenderMode.GpuSurface)
                InfoRow("GPU 表面", $"块 {_slime.blockNum} / {GpuSlimeSurface.Capacity}   计时仅含提交");
            else if (_slime.ActiveRenderMode == Slime_PBF.RenderMode.Surface)
                InfoRow("CPU MC", $"块 {_slime.blockNum} / {_slime.GridCapacity}  顶点 {_slime.MeshVertexCount}");
            else InfoRow("粒子", "已跳过表面重建");
            InfoRow("其他", string.Format(Inv, "气泡 {0}  脸 {1}  聚拢 {2}",
                _slime.bubblesNum, _slime.FaceCount, _slime.Gathering ? "开" : "关"));
        }

        private void DrawActions()
        {
            Section("动作");
            Vector3 center = _slime.trans != null ? _slime.trans.position : Vector3.zero;

            DrawFields("打散");
            GUI.enabled = !_params.Exists(p => p.Group == "打散" && p.Edit != null);
            if (GUILayout.Button("打散（以玩家为中心）"))
            {
                _slime.Scatter(center, _scatterExtent, _scatterSpeed, _scatterSeed++);
                _status = "已打散";
            }

            GUI.enabled = true;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("试斩")) TestImpact(center, .09f, 12f, .012f);
            if (GUILayout.Button("钝击")) TestImpact(center, .22f, 7f, .06f);
            GUILayout.EndHorizontal();
            DrawFields("冲击");
            GUI.enabled = !_params.Exists(p => p.Group == "冲击" && p.Edit != null);
            if (GUILayout.Button("冲击波（以玩家为中心）"))
                _slime.AddRadialImpulse(center, _impulseRadius, _impulseStrength);
            GUI.enabled = true;

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("聚拢 (P)")) _slime.RequestGather();
            if (GUILayout.Button("就近接管 (R)")) _slime.RequestControlToNearest();
            if (GUILayout.Button("重置粒子")) _slime.ResetParticles();
            GUILayout.EndHorizontal();
        }

        private void TestImpact(Vector3 center, float radius, float speed, float massRatio)
        {
            if (_slime.TryGetControlledBounds(out Bounds bounds)) center = bounds.center;
            var camera = Camera.main;
            Vector3 direction = camera ? camera.transform.right : Vector3.right;
            Vector3 result = _slime.ApplySweptImpact(center - direction * .7f, center + direction * .7f,
                radius, direction * speed, massRatio);
            _status = $"穿过身体的速度  {speed:0.#} → {result.magnitude:0.00} m/s";
        }

        private void DrawTime()
        {
            Section("时间");
            bool paused = GUILayout.Toggle(_paused, "暂停模拟", GUILayout.Width(120f));
            if (paused != _paused)
            {
                _paused = paused;
                _status = _paused ? "已暂停" : "已继续";
            }
            DrawFields("时间");
            GUILayout.Label(string.Format(Inv, "timeScale {0:0.##}  fixedDeltaTime {1:0.####}",
                Time.timeScale, Time.fixedDeltaTime), _hintStyle);
        }

        private void DrawParams()
        {
            Section("参数");
            foreach (string group in _groups)
            {
                bool closed = _closed.Contains(group);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button((closed ? "▶ " : "▼ ") + group, _headerStyle, GUILayout.ExpandWidth(true)))
                {
                    if (closed) _closed.Remove(group);
                    else _closed.Add(group);
                    closed = !closed;
                }
                if (GUILayout.Button("重置", GUILayout.Width(52f))) ResetGroup(group);
                GUILayout.EndHorizontal();
                if (closed) continue;

                DrawFields(group);
            }
        }

        private void DrawParam(Param param)
        {
            Type type = param.Field.FieldType;
            GUILayout.BeginHorizontal();
            GUILayout.Label(new GUIContent(param.Label, param.Tooltip), _rowStyle, GUILayout.Width(150f));

            string current = GmPresets.ToText(param.Field, param.Target);
            string shown = param.Edit ?? current;
            Color original = GUI.contentColor;
            if (param.Edit != null) GUI.contentColor = new Color(1f, 0.8f, 0.36f);
            if (type == typeof(float) || type == typeof(int))
            {
                GUILayout.Label("默认 " + param.DefaultText, _rowStyle, GUILayout.Width(116f));
                string edited = GUILayout.TextField(shown, _valueStyle, GUILayout.ExpandWidth(true));
                if (edited != shown)
                {
                    param.Edit = edited == current ? null : edited;
                    _status = "";
                }
            }
            else if (type == typeof(bool))
            {
                bool value = string.Equals(shown, "True", StringComparison.OrdinalIgnoreCase);
                bool next = GUILayout.Toggle(value, GUIContent.none, GUILayout.Width(24f));
                if (next != value) param.Edit = next.ToString() == current ? null : next.ToString();
                GUILayout.FlexibleSpace();
            }
            else if (type.IsEnum)
            {
                string[] names = Enum.GetNames(type);
                for (int i = 0; i < names.Length; i++)
                {
                    bool on = names[i] == shown;
                    string label = type == typeof(Slime_PBF.RenderMode)
                        ? (i == 0 ? "粒子" : i == 1 ? "CPU MC" : "GPU") : names[i];
                    if (GUILayout.Toggle(on, label, "Button", GUILayout.Width(76f)) && !on)
                        param.Edit = names[i] == current ? null : names[i];
                }
            }
            GUI.contentColor = original;
            GUILayout.EndHorizontal();
        }

        private void DrawPresets()
        {
            Section("预设");
            GUILayout.BeginHorizontal();
            GUILayout.Label("名称", _rowStyle, GUILayout.Width(44f));
            _presetName = GUILayout.TextField(_presetName, GUILayout.ExpandWidth(true));
            GUI.enabled = !HasEdits;
            if (GUILayout.Button("保存", GUILayout.Width(60f))) SavePreset(_presetName);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("复制当前参数为 JSON"))
            {
                GUIUtility.systemCopyBuffer = BuildPresetJson("clipboard");
                _status = "已复制到剪贴板";
            }
            GUI.enabled = true;
            if (GUILayout.Button("刷新列表", GUILayout.Width(80f))) RefreshPresetFiles();
            GUILayout.EndHorizontal();

            if (_presetFiles.Count == 0)
                GUILayout.Label("还没有预设。目录：" + GmPresets.Folder, _hintStyle);

            foreach (string file in _presetFiles)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(Path.GetFileNameWithoutExtension(file), _rowStyle, GUILayout.ExpandWidth(true));
                if (GUILayout.Button("载入", GUILayout.Width(52f))) LoadPreset(file);
                if (GUILayout.Button("删除", GUILayout.Width(52f))) DeletePreset(file);
                GUILayout.EndHorizontal();
            }

            GUILayout.Label("调好的数值在退出 Play 后会被还原：用菜单 Slime/GM/把预设应用到场景 落回场景。",
                _hintStyle);
        }

        #endregion
    }
}

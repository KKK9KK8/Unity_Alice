using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Builder = Slime.SlimeRelayArt.Builder;

namespace Slime
{
    // The hoist stays clear of the steel below the jaws. Nothing on the rig
    // contributes to contacts or closes a hole that has already been eaten.
    internal sealed class SlimeRideArt : System.IDisposable
    {
        private const int Ink = 0, Navy = 1, Blue = 2, Steel = 3, Ivory = 4,
            Cyan = 5, Orange = 6, Gold = 7, Mint = 8, Signal = 9, Meter = 10;
        private const int Steps = 16;
        private const float RailZ = 3.14f, TrolleyY = 2.77f, JawX = .56f;
        private readonly Transform _model, _trolley, _cables, _jaws;
        private readonly List<Object> _assets = new();
        private readonly Color32[] _colors = new Color32[64];
        private readonly Texture2D _palette;
        private Vector3 _center;
        private int _lamp = -1, _steps = -1;

        public SlimeRideArt(Transform root)
        {
            _model = new GameObject("Overhead conveyor").transform;
            _model.SetParent(root, false);
            _palette = new Texture2D(_colors.Length, 1, TextureFormat.RGBA32, false)
            {
                name = "Conveyor lights", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            _assets.Add(_palette);
            string[] swatches = { "#132336", "#263C53", "#44617D", "#96B3BF", "#F4F4DF",
                "#10D5EB", "#FF8621", "#FFCA35", "#68FFC6" };
            for (int i = 0; i < swatches.Length; i++)
            {
                ColorUtility.TryParseHtmlString(swatches[i], out var color);
                _colors[i] = color;
            }
            var shader = Resources.Load<Shader>("CorrodibleMetal");
            var b = new Builder();
            Material Paint(string label, float metallic, bool reveal)
            {
                var mat = new Material(shader) { name = label, color = Color.white };
                mat.SetTexture("_BaseMap", _palette);
                mat.SetFloat("_Metallic", metallic);
                mat.SetFloat(CameraOccluder.Dither, reveal ? 1f : 0f);
                _assets.Add(mat);
                return mat;
            }
            var housing = Paint("Hoist enamel", .42f, true);
            Transform Assemble(string label, Material surface)
            {
                var t = new GameObject(label).transform;
                t.SetParent(_model, false);
                var mesh = b.Build(label);
                _assets.Add(mesh);
                t.gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = t.gameObject.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = surface;
                if (surface != housing) renderer.shadowCastingMode = ShadowCastingMode.Off;
                return t;
            }

            LaunchMark(b);
            Assemble("Launch ring", Paint("Launch markings", .16f, false));
            Gantry(b);
            Assemble("Travel rail", housing);
            Trolley(b);
            _trolley = Assemble("Hoist carriage", housing);
            // Top pivot and unit-length cables. Only the Y scale changes when lifting.
            for (int s = -1; s <= 1; s += 2)
            {
                b.Box(Steel, new(s * JawX, -.5f, 0), new(.064f, 1f, .066f));
                b.Box(Ink, new(s * (JawX - .076f), -.5f, 0), new(.024f, 1f, .024f));
            }
            _cables = Assemble("Lift rods", housing);
            Clamps(b);
            _jaws = Assemble("Plate clamps", housing);
            SetState(new Vector3(0, .66f, 2.5f), false, 0f, false);
        }

        public void SetState(Vector3 plateLocalCenter, bool attached, float progress, bool consumed)
        {
            int lamp = consumed ? Blue : attached ? Mint : Gold;
            int steps = consumed ? Steps : Mathf.RoundToInt(Mathf.Clamp01(progress) * Steps);
            if (_lamp != lamp || _steps != steps)
            {
                _lamp = lamp;
                _steps = steps;
                _colors[Signal] = _colors[lamp];
                for (int i = 0; i < Steps; i++)
                    _colors[Meter + i] = _colors[i < steps ? Mint : Blue];
                _palette.SetPixels32(_colors);
                _palette.Apply(false);
            }
            if (_center == plateLocalCenter) return;
            _center = plateLocalCenter;
            _trolley.localPosition = new Vector3(_center.x, TrolleyY, _center.z);
            _jaws.localPosition = _center + Vector3.up * .62f;
            _cables.localPosition = new Vector3(_center.x, TrolleyY - .17f, _center.z);
            _cables.localScale = new Vector3(1f, Mathf.Max(.01f, TrolleyY - .17f - (_center.y + .76f)), 1f);
        }

        public void Dispose()
        {
            if (_model) Object.Destroy(_model.gameObject);
            foreach (var asset in _assets) Object.Destroy(asset);
            _assets.Clear();
        }

        private static void LaunchMark(Builder b)
        {
            var p = Vector3.up * .009f;
            b.Arc(Navy, p, .67f, .838f, skirt: .009f);
            b.Arc(Cyan, p + Vector3.up * .003f, .683f, .725f);
            for (int i = 0; i < 12; i++)
                b.Arc(i % 3 == 0 ? Signal : Steel, p + Vector3.up * .004f, .76f, .81f, i*30-11, 22);
            for (int s = -1; s <= 1; s += 2)
            {
                for (int i = 0; i < 3; i++)
                    b.Box(i == 2 ? Signal : Cyan, new(s*.129f, .007f, 1.03f+i*.24f),
                        new(.345f,.008f,.076f), s*34f);
                b.Box(Navy, new(s*2.89f, .003f, 1.4f), new(.087f,.005f,4.26f));
                b.Box(Cyan, new(s*2.89f, .007f, 1.4f), new(.031f,.002f,4.26f));
                b.Box(Navy, new(s*1.64f,.004f,2.54f), new(2.29f,.006f,.112f));
                for (int i = 0; i < 9; i++)
                    b.Box(i % 3 == 2 ? Gold : Ivory, new(s*(.62f + i*.25f),.009f,2.54f),
                        new(.12f,.003f,.092f), s*22f);
            }
        }

        private static void Gantry(Builder b)
        {
            b.Box(Navy, new(0,TrolleyY,RailZ), new(6.07f,.33f,.34f));
            b.Box(Ink, new(0,TrolleyY,RailZ-.175f), new(5.54f,.21f,.02f));
            for (int s = -1; s <= 1; s += 2)
            {
                b.Box(Steel, new(0,TrolleyY+s*.112f,RailZ-.19f), new(5.58f,.043f,.052f));
                float x = s*2.89f;
                b.Box(Ink, new(x,.105f,RailZ), new(.51f,.21f,.72f));
                b.Box(Blue, new(x,.24f,RailZ), new(.445f,.11f,.57f));
                b.Box(Navy, new(x,1.49f,RailZ), new(.33f,2.5f,.39f));
                b.Box(Orange, new(x,TrolleyY,RailZ), new(.394f,.44f,.448f));
                b.Box(Ink, new(x,3.007f,RailZ), new(.414f,.059f,.46f));
                b.Box(Signal, new(x,3.065f,RailZ), new(.296f,.073f,.29f));
                b.Box(Ink, new(x,1.445f,RailZ-.204f), new(.247f,2.08f,.026f));
                b.Box(Steel, new(x-s*.149f,1.45f,RailZ-.21f), new(.038f,2.2f,.04f));
                for (int i = 0; i < Steps; i++)
                    b.Box(Meter+i, new(x,.54f+i*.121f,RailZ-.223f), new(.163f,.077f,.022f));
                // The outer ends of the rail carry mirrored hazard stripes.
                for (int i = 0; i < 5; i++)
                    b.Box(Gold, new(s*(2.12f+i*.118f),TrolleyY,RailZ-.19f),
                        new(.059f,.19f,.025f), 0, -s*31f);
                for (int i = 0; i <= 8; i++)
                    b.Box(i % 2 == 0 ? Steel : Blue, new(s*(.11f+i*.219f),TrolleyY,RailZ-.19f),
                        new(.031f,i%2 == 0 ? .115f : .065f,.025f));
            }
        }

        // Carriage and jaws both use plate-local X and Z. The signal on the
        // carriage is echoed on the jaws, visible even in a close camera.
        private static void Trolley(Builder b)
        {
            b.Box(Navy, new(0,0,.36f), new(1.38f,.31f,.9f));
            b.Box(Orange, new(0,0,-.069f), new(1.51f,.33f,.24f));
            b.Box(Ink, new(0,0,-.194f), new(1.25f,.211f,.022f));
            b.Box(Signal, new(0,0,-.212f), new(.84f,.055f,.022f));
            for (int s = -1; s <= 1; s += 2)
            {
                b.Box(Ink, new(s*JawX,-.145f,0), new(.201f,.19f,.233f));
                b.Box(Steel, new(s*JawX,-.237f,0), new(.145f,.044f,.173f));
                var hub = new Vector3(s*JawX,0,-.211f);
                b.Arc(Steel, hub, .066f,.09f,upright:true);
                b.Arc(Signal, hub, 0,.05f,upright:true);
                b.Box(Blue, new(s*.68f,0,.58f), new(.14f,.46f,.51f));
            }
        }

        private static void Clamps(Builder b)
        {
            b.Box(Navy, new(0,.085f,0), new(1.34f,.111f,.18f));
            b.Box(Signal, new(0,.085f,-.099f), new(.767f,.043f,.022f));
            for (int s = -1; s <= 1; s += 2)
            {
                float x = s*JawX;
                b.Box(Ink, new(x,.105f,0), new(.26f,.181f,.258f));
                b.Box(Orange, new(x,.087f,0), new(.295f,.113f,.279f));
                for (int f = -1; f <= 1; f += 2)
                    b.Box(Orange, new(x,-.015f,f*.112f), new(.197f,.113f,.055f));
                b.Box(Ivory, new(x,.086f,-.145f), new(.127f,.044f,.014f));
            }
        }
    }
}

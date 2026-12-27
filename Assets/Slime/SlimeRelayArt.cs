using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Slime
{
    // Each independently moving assembly is one mesh. Shared palette entries link
    // the floor contacts, their wiring and the corresponding lock on the gate.
    internal sealed class SlimeRelayArt : System.IDisposable
    {
        private const int Ink = 0, Navy = 1, Blue = 2, Steel = 3, Ivory = 4, Cyan = 5,
            Amber = 6, Gold = 7, Mint = 8, Left = 9, Right = 10, Seal = 11, Meter = 12;
        private const int Steps = 48;
        private const float GateZ = 4.35f;
        private readonly Color32[] _inks = new Color32[64];
        private readonly Texture2D _palette;
        private readonly Transform _model, _door, _left, _right, _finish, _waveA, _waveB;
        private readonly List<Object> _assets = new();
        private int _lights = -1, _charge = -1;
        private float _waveTime, _lift;
        private bool _settled;

        public SlimeRelayArt(Transform root)
        {
            _model = new GameObject("Relay station").transform;
            _model.SetParent(root, false);
            _palette = new Texture2D(_inks.Length, 1, TextureFormat.RGBA32, false)
            {
                name = "Relay signals", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            _assets.Add(_palette);
            string[] paint = { "#132336", "#263C53", "#44617D", "#96B3BF", "#F4F4DF",
                "#10D5EB", "#FF8621", "#FFCA35", "#68FFC6" };
            for (int i = 0; i < paint.Length; i++)
            {
                ColorUtility.TryParseHtmlString(paint[i], out var tint);
                _inks[i] = tint;
            }
            var shader = Resources.Load<Shader>("CorrodibleMetal");
            Material Coating(string label, float metallic, bool reveal)
            {
                var mat = new Material(shader) { name = label, color = Color.white };
                mat.SetTexture("_BaseMap", _palette);
                mat.SetFloat("_Metallic", metallic);
                mat.SetFloat(CameraOccluder.Dither, reveal ? 1f : 0f);
                _assets.Add(mat);
                return mat;
            }
            var enamel = Coating("Relay enamel", .16f, false);
            var metal = Coating("Relay housing", .42f, true);
            var b = new Builder();
            Transform Assemble(string label, Vector3 position, bool overhead = false)
            {
                var t = new GameObject(label).transform;
                t.SetParent(_model, false);
                t.localPosition = position;
                var mesh = b.Build(label);
                _assets.Add(mesh);
                t.gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = t.gameObject.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = overhead ? metal : enamel;
                if (overhead) t.gameObject.AddComponent<CameraOccluder>().Mode = CameraOcclusion.Dither;
                else renderer.shadowCastingMode = ShadowCastingMode.Off;
                return t;
            }

            var l = new Vector3(-1.25f, 0f, 2.45f);
            var r = new Vector3(1.25f, 0f, 2.45f);
            var end = new Vector3(0f, 0f, 6.4f);
            PaintFloor(b);
            Socket(b, l, .72f, Cyan, Left);
            Socket(b, r, .72f, Amber, Right);
            Socket(b, end, 1.02f, Gold, Seal);
            Assemble("Contact rings & conductors", Vector3.zero);
            Piston(b, .55f, Cyan, Left);
            _left = Assemble("Port piston", l);
            Piston(b, .55f, Amber, Right);
            _right = Assemble("Starboard piston", r);
            Piston(b, .80f, Gold, Seal);
            _finish = Assemble("Fusion piston", end);
            Frame(b);
            Assemble("Gate rails", new Vector3(0f, 0f, GateZ), true).localScale = new Vector3(1f, .5f, 1f);
            Shutter(b);
            _door = Assemble("Two-key shutter", new Vector3(0f, 0f, GateZ), true);
            Wave(b, Gold);
            _waveA = Assemble("Gold wave", end);
            Wave(b, Ivory);
            _waveB = Assemble("White wave", end);
            _waveA.gameObject.SetActive(false);
            _waveB.gameObject.SetActive(false);
            SetState(false, false, 0f, 0f, false);
        }

        public void SetState(bool left, bool right, float opening, float finishProgress, bool won)
        {
            int lights = (left ? 1 : 0) | (right ? 2 : 0) | (won ? 4 : 0);
            int charge = won ? Steps : Mathf.RoundToInt(Mathf.Clamp01(finishProgress) * Steps);
            float lift = Mathf.Clamp01(opening) * SlimeRelayCourse.GateTravel;
            if (_settled && _lights == lights && _charge == charge && _lift == lift) return;
            if (_lights != lights || _charge != charge)
            {
                _lights = lights;
                _charge = charge;
                _inks[Left] = _inks[left ? Mint : Blue];
                _inks[Right] = _inks[right ? Mint : Blue];
                _inks[Seal] = _inks[won ? Mint : Gold];
                for (int i = 0; i < Steps; i++)
                    _inks[Meter + i] = _inks[i < charge ? (won ? Mint : Ivory) : Navy];
                _palette.SetPixels32(_inks);
                _palette.Apply(false);
            }
            _settled = Move(_left, left ? -.021f : 0f);
            _settled &= Move(_right, right ? -.021f : 0f);
            _settled &= Move(_finish, -.021f * charge / Steps);
            if (_lift != lift) _door.localPosition = new Vector3(0f, lift, GateZ);
            _lift = lift;
            if ((!won && _waveTime == 0f) || (won && _waveTime > 1.5f)) return;
            _settled = false;
            _waveTime = won ? _waveTime + Time.deltaTime : 0f;
            Pulse(_waveA, _waveTime);
            Pulse(_waveB, _waveTime - .27f);
        }

        private static bool Move(Transform t, float y)
        {
            var p = t.localPosition;
            if (p.y == y) return true;
            p.y = Mathf.MoveTowards(p.y, y, .21f * Time.deltaTime);
            t.localPosition = p;
            return p.y == y;
        }

        private static void Pulse(Transform t, float age)
        {
            bool visible = age > 0f && age < 1.2f;
            if (t.gameObject.activeSelf != visible) t.gameObject.SetActive(visible);
            if (!visible) return;
            float u = age / 1.2f;
            t.localPosition = new Vector3(0f, .06f + u * .94f, 6.4f);
            t.localScale = Vector3.one * Mathf.Lerp(.72f, 1.24f, u);
            t.localRotation = Quaternion.Euler(0f, 65f * u, 0f);
        }

        public void Dispose()
        {
            if (_model) Object.Destroy(_model.gameObject);
            foreach (var asset in _assets) Object.Destroy(asset);
            _assets.Clear();
        }

        private static void PaintFloor(Builder b)
        {
            for (int s = -1; s <= 1; s += 2)
            {
                int paint = s < 0 ? Cyan : Amber;
                int light = s < 0 ? Left : Right;
                b.Box(Navy, new(s*2.48f, .002f, 3.5f), new(.09f, .003f, 8.2f));
                b.Box(paint, new(s*2.48f, .005f, 3.5f), new(.035f, .002f, 8.2f));
                b.Box(Ink, new(s*2.33f, .003f, 3.38f), new(.12f, .005f, 1.95f));
                b.Box(Ink, new(s*2.07f, .003f, 2.45f), new(.54f, .005f, .12f));
                b.Box(light, new(s*2.33f, .007f, 3.38f), new(.057f, .002f, 1.92f));
                b.Box(light, new(s*2.07f, .007f, 2.45f), new(.54f, .002f, .057f));
                for (int i = 0; i < 3; i++)
                {
                    float d = .49f + i*.32f;
                    b.Box(paint, new(s*d, .003f, d+.35f), new(.26f, .004f, .067f), -s*45f);
                    b.Box(Gold, new(s*.118f, .003f, 4.58f + .24f*i), new(.32f, .004f, .066f), s*36f);
                }
            }
        }

        private static void Socket(Builder b, Vector3 at, float radius, int paint, int light)
        {
            Vector3 p = at + Vector3.up * .025f;
            b.Arc(Ink, p, radius*.73f, radius, skirt: .025f);
            b.Arc(Steel, p + Vector3.up*.002f, radius-.022f, radius);
            b.Arc(paint, p + Vector3.up*.003f, radius*.77f, radius*.81f);
            for (int i = 0; i < 4; i++)
                b.Arc((i & 1) == 0 ? paint : light, p + Vector3.up*.004f, radius*.83f, radius*.907f, 90*i-41, 82);
            for (int i = 0; i < Steps; i++)
                b.Arc(i%6 == 0 ? Ivory : Steel, p + Vector3.up*.004f, radius*.922f, radius*.96f,
                    7.5f*i-1, i%6 == 0 ? 2.8f : 1.1f);
            if (paint == Gold)
                for (int i = 0; i < Steps; i++)
                    b.Arc(Meter+i, p + Vector3.up*.006f, .853f, .919f, 7.5f*i, 6.5f);
        }

        private static void Piston(Builder b, float radius, int paint, int light)
        {
            var top = Vector3.up * .049f;
            b.Arc(Navy, top, 0f, radius, skirt: .028f);
            b.Arc(paint, top + Vector3.up*.002f, radius*.87f, radius*.975f);
            b.Arc(light, top + Vector3.up*.003f, radius*.75f, radius*.84f);
            var icon = top + Vector3.up*.004f;
            if (paint == Gold)
            {
                b.Arc(Cyan, icon - Vector3.right*.135f, .181f, .239f, 43, 274);
                b.Arc(Amber, icon + Vector3.right*.135f, .181f, .239f, -137, 274);
                b.Arc(light, icon, 0, .108f);
            }
            else
            {
                b.Arc(paint, icon, .16f, .212f);
                b.Arc(light, icon, 0f, .125f);
            }
        }

        private static void Frame(Builder b)
        {
            for (int s = -1; s <= 1; s += 2)
            {
                float x = s*2.35f;
                int paint = s < 0 ? Cyan : Amber, light = s < 0 ? Left : Right;
                b.Box(Navy, new(x, 3.52f, 0), new(.44f, .2f, .48f));
                b.Box(Navy, new(x, 1.81f, 0), new(.4f, 3.62f, .48f));
                b.Box(Ink, new(x, .15f, 0), new(.4f, .30f, .51f));
                b.Box(paint, new(x, 3.44f, 0), new(.41f, .12f, .50f));
                for (int face = -1; face <= 1; face += 2)
                {
                    b.Box(Ink, new(x, 1.83f, face*.245f), new(.30f, 2.94f, .018f));
                    b.Box(Steel, new(x+s*.108f, 1.83f, face*.26f), new(.045f, 2.93f, .018f));
                    b.Box(paint, new(x-s*.108f, 1.83f, face*.26f), new(.045f, 2.93f, .018f));
                    b.Box(light, new(x, 1.20f, face*.26f), new(.096f, 1.45f, .018f));
                    for (int j = 0; j < 6; j++)
                        b.Box(Steel, new(x, 2.34f+j*.128f, face*.26f), new(.113f, .035f, .018f));
                }
            }
        }

        private static void Shutter(Builder b)
        {
            b.Box(Navy, new(0, .775f, 0), new(4.3f, 1.55f, .20f));
            b.Box(Ink, new(0, .084f, 0), new(4.29f, .168f, .214f));
            b.Box(Steel, new(0, 1.49f, 0), new(4.27f, .09f, .225f));
            for (int s = -1; s <= 1; s += 2)
            {
                int paint = s < 0 ? Cyan : Amber, light = s < 0 ? Left : Right;
                b.Box(Blue, new(s*1.25f, .798f, 0), new(1.67f, 1.164f, .22f));
                b.Box(Ink, new(s*1.25f, .796f, 0), new(1.31f, .316f, .236f));
                b.Box(paint, new(s*1.25f, .80f, 0), new(1.30f, .074f, .25f));
                b.Box(Ink, new(s*1.25f, .80f, 0), new(.407f, .40f, .262f), 0f, 45f);
                b.Box(paint, new(s*1.25f, .80f, 0), new(.338f, .338f, .268f), 0f, 45f);
                b.Box(light, new(s*1.25f, .80f, 0), new(.243f, .243f, .274f), 0f, 45f);
                for (int j = 0; j < 3; j++)
                    b.Box(Steel, new(s*(1.58f+j*.12f), 1.184f, 0), new(.055f, .19f, .23f), 0f, -s*30f);
                for (int j = 0; j < 10; j++)
                    b.Box(paint, new(s*(.164f+.202f*j), .087f, 0), new(.103f, .13f, .22f), 0f, s*33f);
            }
            var hub = new Vector3(0, .807f, -.131f);
            b.Arc(Ink, hub, 0, .445f, upright: true);
            b.Arc(Steel, hub - Vector3.forward*.003f, .413f, .438f, upright: true);
            b.Arc(Left, hub - Vector3.forward*.004f, .327f, .38f, 184, 172, true);
            b.Arc(Right, hub - Vector3.forward*.004f, .327f, .38f, 4, 172, true);
            for (int j = 0; j < 2; j++)
            for (int s = -1; s <= 1; s += 2)
                b.Box(Ivory, new(s*.087f, .734f+j*.15f, -.14f), new(.25f, .05f, .009f), 0f, s*38f);
        }

        private static void Wave(Builder b, int ink)
        {
            for (int i = 0; i < 8; i++)
                b.Arc(ink, Vector3.zero, .955f, 1, 45*i, 40);
        }

        internal sealed class Builder
        {
            private readonly List<Vector3> _verts = new();
            private readonly List<Vector2> _uv = new();
            private readonly List<int> _indices = new();

            private void Face(int ink, Vector3 a, Vector3 b, Vector3 c, Vector3 d, bool triangle = false)
            {
                int i = _verts.Count;
                var uv = new Vector2((ink+.5f)/64f, .5f);
                _verts.Add(a); _verts.Add(b); _verts.Add(c);
                _uv.Add(uv); _uv.Add(uv); _uv.Add(uv);
                _indices.Add(i); _indices.Add(i+1); _indices.Add(i+2);
                if (triangle) return;
                _verts.Add(d); _uv.Add(uv);
                _indices.Add(i); _indices.Add(i+2); _indices.Add(i+3);
            }

            public void Box(int ink, Vector3 center, Vector3 size, float yaw = 0f, float roll = 0f)
            {
                Quaternion q = Quaternion.Euler(0f, yaw, roll);
                Vector3 x = q * Vector3.right * (.5f * size.x);
                Vector3 y = q * Vector3.up * (.5f * size.y);
                Vector3 z = q * Vector3.forward * (.5f * size.z);
                void Side(Vector3 p, Vector3 u, Vector3 v) =>
                    Face(ink, p-u-v, p+u-v, p+u+v, p-u+v);
                Side(center+x, y,z); Side(center-x, z,y);
                Side(center+y, z,x); Side(center-y, x,z);
                Side(center+z, x,y); Side(center-z, y,x);
            }

            public void Arc(int ink, Vector3 center, float inner, float outer,
                float from = 0f, float degrees = 360f, bool upright = false, float skirt = 0f)
            {
                int count = Mathf.CeilToInt(degrees/5f);
                Vector3 radial = upright ? Vector3.up : Vector3.forward;
                Vector3 Point(float angle) => Vector3.right * Mathf.Sin(angle) + radial * Mathf.Cos(angle);
                Vector3 a = Point(from * Mathf.Deg2Rad);
                for (int i = 1; i <= count; i++)
                {
                    Vector3 b = Point((from + degrees*i/count)*Mathf.Deg2Rad);
                    Vector3 edgeA = center + outer*a, edgeB = center + outer*b;
                    Face(ink, edgeA, edgeB, center+inner*b, center+inner*a, inner == 0);
                    if (skirt > 0f)
                        Face(ink, edgeA, edgeA-Vector3.up*skirt, edgeB-Vector3.up*skirt, edgeB);
                    a = b;
                }
            }

            public Mesh Build(string label)
            {
                var mesh = new Mesh { name = label };
                mesh.SetVertices(_verts);
                mesh.SetUVs(0, _uv);
                mesh.SetTriangles(_indices, 0);
                mesh.RecalculateNormals();
                mesh.UploadMeshData(true);
                _verts.Clear();
                _uv.Clear();
                _indices.Clear();
                return mesh;
            }
        }
    }
}

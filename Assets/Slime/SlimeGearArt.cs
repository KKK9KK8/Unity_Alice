using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Builder = Slime.SlimeRelayArt.Builder;

namespace Slime
{
    // Only the three readable alloy meshes belong to the corrosion body.
    // Lights, bearings and floor marks share a single stationary palette.
    internal sealed class SlimeGearArt : System.IDisposable
    {
        private const int Ink = 0, Navy = 1, Steel = 2, Ivory = 3, Cyan = 4, Gold = 5,
            Mint = 6, Danger = 7, Signal = 8, Left = 9, Right = 10, Scale = 11, Steps = 12;
        private readonly List<Object> _assets = new();
        private readonly Color32[] _colors = new Color32[64];
        private readonly Texture2D _palette;
        private int _state = -1;

        public SlimeGearArt(Transform root, Transform rotor, float relayHeight = 0f)
        {
            bool relay = relayHeight > 0f;
            var shader = Resources.Load<Shader>("CorrodibleMetal");
            var steel = new Wheel();
            var dark = new Wheel();
            var brass = new Wheel();
            Machine(steel, dark, brass);
            Alloy("Ground teeth", steel, MetalAlloy.Steel, relay ? "#DCAB86" : "#A5C0D5", .51f, .61f);
            Alloy("Forged spider", dark, MetalAlloy.DarkSteel, relay ? "#355A58" : "#344C69", .35f, .38f);
            Alloy("Timing key", brass, MetalAlloy.Brass, relay ? "#FFCC57" : "#FFAE26", .18f, .42f);

            void Alloy(string label, Wheel shape, MetalAlloy alloy, string hex, float wear, float anisotropy)
            {
                ColorUtility.TryParseHtmlString(hex, out Color tint);
                var finish = new Material(shader) { name = label, color = tint };
                finish.SetFloat("_Alloy", (int)alloy);
                finish.SetFloat("_BrushWear", wear);
                finish.SetFloat("_Anisotropy", anisotropy);
                finish.SetFloat("_Metallic", .92f);
                Mount(rotor, shape.Build(label), finish);
            }

            void Mount(Transform parent, Mesh mesh, Material finish)
            {
                _assets.Add(mesh);
                _assets.Add(finish);
                var piece = new GameObject(mesh.name);
                piece.transform.SetParent(parent, false);
                piece.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = piece.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = finish;
                if (parent != rotor) renderer.shadowCastingMode = ShadowCastingMode.Off;
            }

            _palette = new Texture2D(64, 1, TextureFormat.RGBA32, false)
            {
                name = "Tachometer", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            _assets.Add(_palette);
            string[] paints = relay
                ? new[] { "#12282D", "#315150", "#90AEA1", "#FFF8DE",
                    "#AAD6BB", "#FFB940", "#65FFBB", "#FF603B" }
                : new[] { "#122136", "#304662", "#91ABC0", "#FFF8DE",
                    "#0BDCE5", "#FFB326", "#59FFBF", "#FF503A" };
            for (int i = 0; i < paints.Length; i++)
            {
                ColorUtility.TryParseHtmlString(paints[i], out Color color);
                _colors[i] = color;
            }
            SetState(0, false, 0);
            var enamel = new Material(shader) { name = "Generator enamel", color = Color.white };
            enamel.SetTexture("_BaseMap", _palette);
            enamel.SetFloat("_Metallic", .18f);
            enamel.SetFloat(CameraOccluder.Dither, 1f);
            var bench = new Builder();
            if (relay) RelayStand(bench, relayHeight);
            else Stand(bench);
            Mount(root, bench.Build(relay ? "Relay bearing" : "Spin station"), enamel);
        }

        public void SetState(float rpm, bool attached, float load)
        {
            int bars = Mathf.RoundToInt(Mathf.Clamp01(load) * Steps);
            int direction = Mathf.Abs(rpm) < .05f ? 0 : rpm < 0 ? 1 : 2;
            int state = bars + (attached ? 16 : 0) + 32 * direction;
            if (_state == state) return;
            _state = state;
            _colors[Signal] = _colors[attached ? bars >= 10 ? Danger : Mint : Gold];
            _colors[Left] = _colors[direction == 1 ? Cyan : Navy];
            _colors[Right] = _colors[direction == 2 ? Cyan : Navy];
            for (int i = 0; i < Steps; i++)
                _colors[Scale+i] = _colors[i >= bars ? Navy : i < 7 ? Mint : i < 10 ? Gold : Danger];
            _palette.SetPixels32(_colors);
            _palette.Apply(false);
        }

        public void Dispose()
        {
            foreach (var asset in _assets) if (asset) Object.Destroy(asset);
            _assets.Clear();
        }

        private static void Stand(Builder b)
        {
            var ring = new Vector3(0, .012f, 0);
            b.Arc(Navy, ring, .65f, .838f, skirt: .012f);
            b.Arc(Cyan, ring + Vector3.up * .004f, .673f, .72f);
            for (int i = 0; i < 18; i++)
                b.Arc(i % 3 == 0 ? Signal : Steel, ring + Vector3.up * .005f, .757f, .805f, i*20-8, 16);
            // A narrow central bearing behind the hub keeps the spoke gaps clear.
            b.Box(Navy, new(0,.89f,3.18f), new(.34f,1.78f,.34f));
            b.Box(Ink, new(0,.074f,3.2f), new(1.2f,.148f,.68f));
            b.Box(Navy, new(0,1.65f,2.91f), new(.35f,.35f,.48f));
            for (int side = -1; side <= 1; side += 2)
            {
                float x = side * 2.12f;
                b.Box(Navy, new(x,1.03f,2.79f), new(.32f,2.06f,.4f));
                b.Box(Ink, new(x,.085f,2.79f), new(.52f,.17f,.64f));
                b.Box(Ink, new(x,1.06f,2.58f), new(.267f,1.55f,.028f));
                b.Box(Gold, new(x,1.96f,2.79f), new(.346f,.135f,.43f));
                b.Box(Signal, new(x,2.085f,2.79f), new(.25f,.068f,.27f));
                for (int j = 0; j < Steps; j++)
                    b.Box(Scale+j, new(x,.417f+.117f*j,2.553f), new(.185f,.078f,.015f));
                b.Box(Navy, new(x,.005f,1.03f), new(.078f,.01f,3.1f));
                for (int j = 0; j < 3; j++)
                {
                    b.Box(j == 2 ? Signal : Cyan, new(side*.136f,.008f,1.02f+.24f*j),
                        new(.346f,.01f,.078f),side*33);
                    for (int k = -1; k <= 1; k += 2)
                        b.Box(side < 0 ? Left : Right, new(side*(.95f+.265f*j),.007f,1.97f+k*.102f),
                            new(.065f,.013f,.28f),-side*k*34);
                }
            }
        }

        private static void RelayStand(Builder b, float height)
        {
            // Mount the braces behind the rotating body. Keep the arrival
            // and launch sides open and the load indicators below the rim.
            const float foot = 1.38f, baseY = .20f, z = 3.12f;
            float rise = height - baseY;
            float length = Mathf.Sqrt(foot * foot + rise * rise);
            float slope = Mathf.Atan2(foot, rise) * Mathf.Rad2Deg;
            b.Box(Ink, new(0,.075f,z), new(3.25f,.15f,.70f));
            b.Box(Navy, new(0,.177f,z), new(3.12f,.09f,.54f));
            b.Box(Navy, new(0,height,2.96f), new(.48f,.48f,.62f));
            b.Box(Steel, new(0,height,2.79f), new(.53f,.53f,.11f));
            for (int s = -1; s <= 1; s += 2)
            {
                var brace = new Vector3(s * foot * .5f, baseY + rise * .5f, z);
                b.Box(Navy, brace, new(.22f,length,.26f), roll: s * slope);
                b.Box(Steel, brace + Vector3.back * .137f, new(.065f,length,.02f), roll: s * slope);
                b.Box(Ink, new(s*foot,.245f,z), new(.43f,.28f,.52f));
                b.Box(Gold, new(s*foot,.39f,z), new(.44f,.065f,.53f));
                b.Box(Signal, new(s*foot,.25f,z-.27f), new(.24f,.102f,.025f));

                // Both halves read from the centre outward as the load rises.
                b.Box(Ink, new(s*.782f,.104f,z-.363f), new(.955f,.19f,.04f));
                for (int j = 0; j < Steps; j++)
                    b.Box(Scale+j, new(s*(.36f+.076f*j),.105f,z-.39f), new(.052f,.102f,.018f));
            }

            // A pair of right-facing chevrons marks the second handoff.
            b.Box(Ink, new(0,.162f,z-.38f), new(.59f,.324f,.13f));
            for (int j = 0; j < 2; j++)
            for (int s = -1; s <= 1; s += 2)
                b.Box(j == 0 ? Cyan : Signal, new(j*.215f-.105f,.162f+s*.055f,z-.46f),
                    new(.189f,.058f,.024f), roll: -s*39f);
        }

        private static void Machine(Wheel steel, Wheel dark, Wheel brass)
        {
            // Different tooth and spoke counts keep the spin legible even when
            // adjacent teeth travel exactly one pitch between rendered frames.
            const int teeth = 19, arms = 7;
            float[] phase = { -.5f,-.30f,-.247f,-.166f,-.12f,.12f,.166f,.247f,.30f,.5f };
            float[] radius = { 1.40f,1.40f,1.428f,1.557f,1.58f,1.58f,1.557f,1.428f,1.40f,1.40f };
            for (int i = 0; i < teeth; i++)
            for (int j = 1; j < phase.Length; j++)
            {
                Vector3 a = Radial((i+phase[j-1])*360f/teeth);
                Vector3 b = Radial((i+phase[j])*360f/teeth);
                steel.Rim(a, b, radius[j-1], radius[j]);
            }
            dark.Ring(1.10f,1.235f,-.132f,-.119f,96);
            steel.Ring(1.115f,1.135f,-.137f,-.13f,96);
            dark.Ring(0,.445f,-.124f,.124f,56);
            steel.Ring(.251f,.39f,-.141f,-.121f,56);
            brass.Ring(.146f,.257f,-.15f,-.123f,42);
            steel.Ring(0,.158f,-.154f,-.124f,8);
            dark.Ring(0,.078f,-.16f,-.152f,6);
            for (int i = 0; i < arms; i++)
            {
                float a = i*360f/arms;
                dark.Spoke(a,.399f,1.09f,19,11,-.097f,.097f);
                var rib = i == 0 ? brass : steel;
                rib.Spoke(a,.427f,1.06f,9,4,-.12f,-.094f);
                if (i != 0) steel.Ring(0,.047f,-.151f,-.13f,6,Radial(a+8)*1.18f);
                dark.Ring(0,.035f,-.153f,-.139f,6,Radial(a)*.323f);
            }
            brass.Ring(1.136f,1.349f,-.146f,-.12f,12,default,-5f,26f);
            dark.Ring(0,.056f,-.158f,-.143f,8,Radial(8)*1.247f);
            for (int i = 0; i < 2; i++)
                brass.Ring(1.155f,1.34f,-.142f,-.117f,2,default,24+i*5,2.5f);
        }

        private static Vector3 Radial(float degrees)
        {
            float t = degrees * Mathf.Deg2Rad;
            return new Vector3(Mathf.Sin(t), Mathf.Cos(t), 0);
        }

        // Independent faces give the machined edges crisp normals. Clockwise
        // profiles viewed from -Z match the cut builder's front-face test.
        private sealed class Wheel
        {
            private readonly List<Vector3> _points = new();
            private readonly List<int> _triangles = new();

            public Mesh Build(string label)
            {
                var mesh = new Mesh { name = label };
                mesh.SetVertices(_points);
                mesh.SetTriangles(_triangles, 0);
                mesh.RecalculateNormals();
                return mesh;
            }

            private void Face(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
            {
                int k = _points.Count;
                _points.Add(a); _points.Add(b); _points.Add(c); _points.Add(d);
                if (a != b && b != c)
                {
                    _triangles.Add(k); _triangles.Add(k+1); _triangles.Add(k+2);
                }
                if (a != d && c != d)
                {
                    _triangles.Add(k); _triangles.Add(k+2); _triangles.Add(k+3);
                }
            }

            public void Rim(Vector3 a, Vector3 b, float ra, float rb)
            {
                Vector3 A(float r, float z) => a*r + Vector3.forward*z;
                Vector3 B(float r, float z) => b*r + Vector3.forward*z;
                Face(A(1.04f,-.1f), A(1.065f,-.124f), B(1.065f,-.124f), B(1.04f,-.1f));
                Face(A(1.065f,-.124f), A(ra-.024f,-.124f), B(rb-.024f,-.124f), B(1.065f,-.124f));
                Face(A(ra-.024f,-.124f), A(ra,-.1f), B(rb,-.1f), B(rb-.024f,-.124f));
                Face(A(ra,-.1f), A(ra,.1f), B(rb,.1f), B(rb,-.1f));
                Face(A(ra,.1f), A(ra-.024f,.124f), B(rb-.024f,.124f), B(rb,.1f));
                Face(A(ra-.024f,.124f), A(1.04f,.124f), B(1.04f,.124f), B(rb-.024f,.124f));
                Face(A(1.04f,.124f), A(1.04f,-.1f), B(1.04f,-.1f), B(1.04f,.124f));
            }

            public void Spoke(float angle, float lo, float hi, float root, float tip, float front, float back)
            {
                Vector3 Inner(float u) => Radial(angle + root*u)*lo;
                Vector3 Outer(float u) => Radial(angle + 8f + tip*u)*hi;
                for (int i = 0; i < 6; i++)
                {
                    float a = i/3f-1, b = (i+1)/3f-1;
                    Segment(Inner(a),Outer(a),Outer(b),Inner(b),front,back,i==0,i==5);
                }
            }

            public void Ring(float lo, float hi, float front, float back, int n,
                Vector3 center = default, float start = 0, float sweep = 360)
            {
                var a = Radial(start);
                for (int j = 1; j <= n; j++)
                {
                    var b = Radial(start+sweep*j/n);
                    Segment(center+a*lo,center+a*hi,center+b*hi,center+b*lo,front,back,
                        j==1 && sweep<360,j==n && sweep<360);
                    a = b;
                }
            }

            private void Segment(Vector3 a, Vector3 b, Vector3 c, Vector3 d,
                float front, float back, bool first, bool last)
            {
                var f = Vector3.forward*front;
                var r = Vector3.forward*back;
                Face(a+f,b+f,c+f,d+f);
                Face(a+r,d+r,c+r,b+r);
                Face(b+f,b+r,c+r,c+f);
                if (a != d) Face(a+f,d+f,d+r,a+r);
                if (first) Face(a+f,a+r,b+r,b+f);
                if (last) Face(c+f,c+r,d+r,d+f);
            }
        }
    }
}

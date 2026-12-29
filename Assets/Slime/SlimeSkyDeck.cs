using UnityEngine;
using Builder = Slime.SlimeRelayArt.Builder;

namespace Slime
{
    // The deck moves with its one gameplay collider. All markings and lights
    // use the same palette so a signal change never rebuilds the mesh.
    internal sealed class SlimeSkyDeck : System.IDisposable
    {
        private const int Ink = 0, Navy = 1, Blue = 2, Steel = 3, Ivory = 4,
            Amber = 5, Gold = 6, Mint = 7, Ring = 8, Lamp = 9, Trim = 10;
        private readonly Color32[] _colors = new Color32[64];
        private readonly Texture2D _palette;
        private readonly Material _paint;
        private readonly Mesh _mesh;
        private readonly GameObject _model;
        private int _state = -1;

        public SlimeSkyDeck(Transform deck, Vector3 size)
        {
            _palette = new Texture2D(64, 1, TextureFormat.RGBA32, false)
            {
                name = "Landing signals", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            string[] colors = { "#122136", "#304662", "#486781", "#A5C0D5",
                "#FFF8DE", "#FFAB21", "#FFDA43", "#59FFBF" };
            for (int i = 0; i < colors.Length; i++)
            {
                ColorUtility.TryParseHtmlString(colors[i], out var tint);
                _colors[i] = tint;
            }
            SetState(false, false);
            _paint = new Material(Resources.Load<Shader>("CorrodibleMetal"))
            {
                name = "Landing deck enamel", color = Color.white
            };
            _paint.SetTexture("_BaseMap", _palette);
            _paint.SetFloat("_Metallic", .22f);
            _paint.SetFloat(CameraOccluder.Dither, 1f);

            var b = new Builder();
            Housing(b, size);
            Target(b, size);
            _mesh = b.Build("Landing deck");
            _model = new GameObject(_mesh.name);
            _model.transform.SetParent(deck, false);
            _model.AddComponent<MeshFilter>().sharedMesh = _mesh;
            _model.AddComponent<MeshRenderer>().sharedMaterial = _paint;
        }

        public void SetVisible(bool visible) => _model.SetActive(visible);

        public void SetState(bool ready, bool won)
        {
            int state = won ? 2 : ready ? 1 : 0;
            if (_state == state) return;
            _state = state;
            _colors[Ring] = _colors[won ? Mint : ready ? Gold : Amber];
            _colors[Lamp] = _colors[won ? Mint : ready ? Ivory : Blue];
            _colors[Trim] = _colors[won ? Mint : ready ? Gold : Steel];
            _palette.SetPixels32(_colors);
            _palette.Apply(false);
        }

        private static void Housing(Builder b, Vector3 size)
        {
            // Plate and stanchion dimensions follow the box. Keep the round
            // badge in absolute units so it stays circular on taller plinths.
            void Box(int ink, Vector3 p, Vector3 span) =>
                b.Box(ink, Vector3.Scale(p, size), Vector3.Scale(span, size));
            Box(Ink, new(0,-.45f,0), new(.99f,.10f,.99f));
            Box(Blue, new(0,-.393f,0), new(.955f,.046f,.955f));
            Box(Navy, new(0,-.02f,0), new(.92f,.72f,.89f));
            Box(Ink, new(0,.334f,0), new(.972f,.078f,.972f));
            Box(Ring, new(0,.385f,0), new(.977f,.036f,.977f));
            Box(Steel, new(0,.435f,0), new(1f,.065f,1f));
            Box(Navy, new(0,.483f,0), new(.987f,.034f,.987f));

            for (int s = -1; s <= 1; s += 2)
            {
                for (int t = -1; t <= 1; t += 2)
                {
                    Box(Blue, new(s*.43f,-.036f,t*.428f), new(.106f,.687f,.112f));
                    Box(Steel, new(s*.46f,-.036f,t*.486f), new(.024f,.646f,.01f));
                    Box(Ink, new(s*.414f,-.036f,t*.486f), new(.045f,.526f,.009f));
                    Box(Lamp, new(s*.414f,.103f,t*.492f), new(.028f,.198f,.006f));
                    Box(Trim, new(s*.43f,.242f,t*.428f), new(.118f,.067f,.122f));
                }
                // Recessed side grilles and flanking front vents.
                Box(Ink, new(s*.461f,-.036f,0), new(.014f,.46f,.63f));
                Box(Ink, new(s*.275f,-.036f,-.449f), new(.123f,.36f,.016f));
                for (int j = -2; j <= 2; j++)
                {
                    Box(Blue, new(s*.47f,j*.078f-.036f,0), new(.012f,.037f,.57f));
                    Box(Blue, new(s*.275f,j*.064f-.036f,-.459f), new(.097f,.03f,.014f));
                }
            }

            float r = Mathf.Min(size.x*.187f, size.y*.275f);
            var badge = new Vector3(0, -.036f*size.y, -.445f*size.z);
            b.Arc(Ink, badge + Vector3.back*.003f, 0, r, upright: true);
            b.Arc(Trim, badge + Vector3.back*.005f, .89f*r, .95f*r, upright: true);
            for (int i = 0; i < 2; i++)
            for (int s = -1; s <= 1; s += 2)
            {
                var at = badge + new Vector3(s*.248f*r, (i*.46f-.23f)*r, -.013f);
                b.Box(i == 0 ? Trim : Ring, at, new(.70f*r,.19f*r,.012f), roll: -s*36f);
            }
        }

        private static void Target(Builder b, Vector3 size)
        {
            float r = .456f * Mathf.Min(size.x, size.z);
            Vector3 top = Vector3.up * (size.y*.5f);
            b.Arc(Ink, top + Vector3.up*.004f, 0, r, skirt: .005f);
            b.Arc(Steel, top + Vector3.up*.006f, .96f*r, r);
            b.Arc(Ring, top + Vector3.up*.006f, .69f*r, .82f*r);
            b.Arc(Blue, top + Vector3.up*.006f, 0, .625f*r);
            b.Arc(Ring, top + Vector3.up*.008f, 0, .135f*r);
            b.Arc(Trim, top + Vector3.up*.008f, .28f*r, .32f*r);
            for (int i = 0; i < 4; i++)
            {
                float a = 90f*i;
                b.Arc(Lamp, top + Vector3.up*.006f, .855f*r, .92f*r, a-37, 74);
                var direction = Quaternion.Euler(0, a, 0) * Vector3.forward;
                b.Box(Ivory, top + direction*(.51f*r) + Vector3.up*.008f,
                    new(.048f*r,.003f,.215f*r), a);
                int x = i < 2 ? -1 : 1, z = i%2 == 0 ? -1 : 1;
                var corner = top + new Vector3(x*.417f*size.x, .002f, z*.417f*size.z);
                b.Box(Trim, corner, new(.22f*r,.005f,.049f*r), 45f*x*z);
            }
        }

        public void Dispose()
        {
            if (_model) Object.Destroy(_model);
            Object.Destroy(_mesh);
            Object.Destroy(_paint);
            Object.Destroy(_palette);
        }
    }
}

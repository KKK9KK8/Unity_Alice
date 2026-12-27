using System.Collections.Generic;
using UnityEngine;

namespace Slime
{
    // One draw per pickup. The glass glints, meniscus and graduated label
    // share an opaque atlas so they also work behind the translucent slime.
    internal sealed class SlimeReagentArt : System.IDisposable
    {
        private readonly Transform _root;
        private readonly Mesh _flask;
        private readonly Material[] _paint = new Material[3];
        private const int Ink = 0, Steel = 1, Glass = 2, White = 3, Dye = 4, Light = 5, Liquid = 6;

        public SlimeReagentArt(Transform parent)
        {
            _root = new GameObject("Reagent pickups").transform;
            _root.SetParent(parent, false);
            _flask = BuildFlask();
            var shader = Resources.Load<Shader>("CorrodibleMetal");
            Fill(CorrosionStyle.Oxidizing, "氧化液", new Color32(255, 63, 22, 255), new Color32(255, 179, 77, 255),
                new[] { "01001110010", "10010001001", "10010001001", "10010001001", "01001110010" });
            Fill(CorrosionStyle.Acid, "酸液", new Color32(255, 181, 0, 255), new Color32(255, 250, 87, 255),
                new[] { "01001000000", "01001000100", "01111001110", "01001000100", "01001000000" });
            Fill(CorrosionStyle.Copper, "铜离子溶液", new Color32(0, 105, 255, 255), new Color32(21, 241, 255, 255),
                new[] { "00111000000", "01000010010", "01000010010", "01000010010", "00111001110" });

            void Fill(CorrosionStyle kind, string label, Color32 dye, Color32 light, string[] symbol)
            {
                var paint = new Material(shader) { name = label, color = Color.white };
                paint.SetTexture("_BaseMap", Label(label, dye, light, symbol));
                paint.SetFloat("_Metallic", .34f);
                _paint[(int)kind] = paint;
            }
        }

        public Transform Create(Vector3 world, CorrosionStyle style)
        {
            var paint = _paint[(int)style];
            var go = new GameObject(paint.name);
            go.transform.SetParent(_root, false);
            go.transform.position = world;
            go.AddComponent<MeshFilter>().sharedMesh = _flask;
            go.AddComponent<MeshRenderer>().sharedMaterial = paint;
            return go.transform;
        }

        public void Dispose()
        {
            if (_root) Object.Destroy(_root.gameObject);
            if (_flask) Object.Destroy(_flask);
            foreach (var paint in _paint)
            {
                if (!paint) continue;
                Object.Destroy(paint.GetTexture("_BaseMap"));
                Object.Destroy(paint);
            }
        }

        private static Texture2D Label(string name, Color32 dye, Color32 light, string[] symbol)
        {
            Color32[] swatches = { new(22, 39, 60, 255), new(79, 111, 132, 255),
                new(162, 220, 237, 255), new(248, 255, 255, 255), dye, light };
            var pixels = new Color32[128 * 64];
            for (int y = 0; y < 64; y++)
            for (int x = 0; x < 128; x++)
            {
                // The last eight rows are solid swatches for the machined parts.
                if (y >= 56)
                {
                    pixels[y * 128 + x] = swatches[x * swatches.Length / 128];
                    continue;
                }
                Color32 c = Color32.Lerp(dye, light, .75f * y / 56f);
                if (y < 4 || y > 50) c = light;
                if ((x >= 24 && x < 28 && y > 12 && y < 48) ||
                    (x >= 29 && x < 31 && y > 37 && y < 48) ||
                    (x >= 96 && x < 99 && y > 6 && y < 31)) c = Color32.Lerp(c, swatches[White], .82f);
                if (y >= 8 && y <= 44 && y % 6 < 2 && x >= 3 && x < (y % 12 < 2 ? 18 : 12))
                    c = swatches[White];
                if (x >= 37 && x < 91 && y >= 13 && y < 43)
                {
                    c = swatches[Ink];
                    if (x >= 42 && x < 86 && y >= 18 && y < 38 && symbol[(37-y)/4][(x-42)/4] == '1')
                        c = swatches[White];
                }
                pixels[y * 128 + x] = c;
            }
            var atlas = new Texture2D(128, 64, TextureFormat.RGBA32, false)
            {
                name = name, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp
            };
            atlas.SetPixels32(pixels);
            atlas.Apply(false, true);
            return atlas;
        }

        private static Mesh BuildFlask()
        {
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var uv = new List<Vector2>();
            var indices = new List<int>();
            const int segments = 24;
            float radius = .21f, height = 0f;
            void Turn(int ink, float r, float h)
            {
                // Split the label at both sides, so it reads from either approach.
                Vector2 paint = new((ink + .5f) / 6f, 60f / 64f);
                for (int i = 0; i < segments; i++)
                {
                    float u = (i % (segments/2)) * (2f / segments);
                    int start = vertices.Count;
                    Ring(i, u);
                    Ring(i+1, u + 2f / segments);
                    void Ring(int j, float s)
                    {
                        float a = 2f * Mathf.PI * j / segments - Mathf.PI * .5f;
                        var radial = new Vector3(Mathf.Sin(a), 0, -Mathf.Cos(a));
                        var normal = ((h - height) * radial + (radius - r) * Vector3.up).normalized;
                        vertices.Add(radius * radial + height * Vector3.up);
                        vertices.Add(r * radial + h * Vector3.up);
                        normals.Add(normal);
                        normals.Add(normal);
                        uv.Add(ink == Liquid ? new Vector2(s, .5f / 64f) : paint);
                        uv.Add(ink == Liquid ? new Vector2(s, 55.5f / 64f) : paint);
                    }
                    indices.Add(start); indices.Add(start+1); indices.Add(start+2);
                    if (r > 0f) { indices.Add(start+2); indices.Add(start+1); indices.Add(start+3); }
                }
                radius = r;
                height = h;
            }

            Turn(Ink, .238f, .009f);
            Turn(Steel, .238f, .026f);
            Turn(Ink, .225f, .038f);
            Turn(Light, .198f, .038f);
            Turn(Ink, .155f, .038f);
            Turn(Steel, .16f, .065f);
            Turn(Glass, .17f, .082f);
            Turn(Dye, .18f, .11f);
            Turn(Liquid, .164f, .316f);
            Turn(White, .159f, .322f);
            Turn(Glass, .145f, .344f);
            Turn(White, .079f, .40f);
            Turn(Glass, .074f, .418f);
            Turn(Glass, .074f, .454f);
            Turn(White, .096f, .46f);
            Turn(Steel, .096f, .477f);
            Turn(Ink, .085f, .482f);
            Turn(Ink, .085f, .528f);
            Turn(Dye, .076f, .54f);
            Turn(Light, .059f, .54f);
            Turn(Ink, 0f, .54f);
            var mesh = new Mesh { name = "Reagent flask" };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uv);
            mesh.SetTriangles(indices, 0);
            mesh.UploadMeshData(true);
            return mesh;
        }
    }
}

using System.Collections.Generic;
using UnityEngine;

namespace Slime
{
    // Trace the half-value contour of the bilinear through-hole mask, then intersect its
    // extrusion with each convex mesh separately. All geometry stays in the piece's space.
    internal sealed class EtchedSection
    {
        private readonly int _u, _v, _depth, _width, _height;
        private readonly Vector2 _origin, _cell;
        private readonly float _shell;
        private Color32[] _pixels;
        private int _layerOffset;
        public readonly MetalAlloy[] Alloys;
        public readonly bool[] Coverage;
        public readonly Material[] SectionMaterials;
        public readonly Bounds[] CellBounds;
        private readonly List<Solid> _solids = new();
        private readonly List<Span> _front = new(), _back = new();
        private readonly List<float> _cuts = new();
        private readonly List<Span> _crossings = new();
        private readonly List<Vector3> _vertices = new();
        private readonly List<Vector2> _uv = new();
        private readonly List<List<int>> _submeshes = new();
        private int _contourCell;

        // Projected surface triangles store the depth plane and three inward edge equations.
        private struct Triangle
        {
            public Vector3 A, B, C, Depth;
            public bool Front;

            public static Vector3 Edge(Vector3 p, Vector3 q) =>
                new Vector3(p.y - q.y, q.x - p.x, p.x * q.y - p.y * q.x);

            public static bool Clip(Vector3 equation, Vector3 p, Vector3 q, ref float lo, ref float hi)
            {
                float a = Vector3.Dot(equation, p);
                float b = Vector3.Dot(equation, q);
                if (a < 0 && b < 0) return false;
                if (a < 0) lo = Mathf.Max(lo, a / (a - b));
                if (b < 0) hi = Mathf.Min(hi, a / (a - b));
                return hi > lo;
            }
        }

        private class Solid
        {
            public Vector2 Min, Max;
            public bool HasOpening;
            public int Offset;
            public List<int> Indices;
            public List<Triangle> Faces = new();
            public List<int>[] Bins;
        }

        private struct Span
        {
            public float Lo, Hi, Start, Slope;
            public float Depth(float t) => Start + Slope * t;
        }

        private static readonly int Alloy = Shader.PropertyToID("_Alloy");

        private static MetalAlloy ReadAlloy(Renderer surface)
        {
            var material = surface.sharedMaterial;
            return material && material.HasProperty(Alloy)
                ? (MetalAlloy)Mathf.RoundToInt(material.GetFloat(Alloy)) : MetalAlloy.Steel;
        }

        public int LayerOf(Renderer surface) => System.Array.IndexOf(Alloys, ReadAlloy(surface));

        public EtchedSection(Transform root, Renderer[] surfaces, Vector3 center, Vector3 size,
            int u, int v, int width, int height, float shell, Mesh openMesh = null)
        {
            _u = u;
            _v = v;
            _depth = 3 - u - v;
            _width = width;
            _height = height;
            // The contact grid stays two-dimensional. At every cell, each alloy
            // has its own presence, depth bounds, remaining thickness and cut mask.
            var alloys = new List<MetalAlloy>();
            foreach (var surface in surfaces)
            {
                var alloy = ReadAlloy(surface);
                if (!alloys.Contains(alloy)) alloys.Add(alloy);
            }
            if (alloys.Count == 0) alloys.Add(MetalAlloy.Steel);
            Alloys = alloys.ToArray();
            Coverage = new bool[width * height * Alloys.Length];
            CellBounds = new Bounds[Coverage.Length];
            var finishes = new List<Material>();
            // Clipping a triangle to a rectangle produces at most seven vertices.
            var polygon = new Vector3[8];
            var scratch = new Vector3[8];
            _shell = shell / root.lossyScale[_depth];
            _cell = new Vector2(size[u] / width, size[v] / height);
            _origin = new Vector2(center[u] - size[u] * 0.5f, center[v] - size[v] * 0.5f);
            foreach (var surface in surfaces)
            {
                if (!surface.TryGetComponent<MeshFilter>(out var filter) || !filter.sharedMesh) continue;
                var mesh = filter.sharedMesh;
                var toLocal = root.worldToLocalMatrix * surface.localToWorldMatrix;
                Vector3[] vertices;
                int[] indices;
                if (mesh.isReadable)
                {
                    vertices = mesh.vertices;
                    indices = mesh.triangles;
                }
                else
                {
                    // Preserve a closed cut for imported meshes without a CPU copy.
                    var b = mesh.bounds;
                    vertices = new Vector3[8];
                    for (int i = 0; i < 8; i++)
                        vertices[i] = new Vector3((i & 1) == 0 ? b.min.x : b.max.x,
                            (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                    indices = new[] { 0,2,3, 0,3,1, 4,5,7, 4,7,6, 0,4,6, 0,6,2,
                                      1,3,7, 1,7,5, 0,1,5, 0,5,4, 2,6,7, 2,7,3 };
                }

                // Keep one slot per shared finish, even when a fragment contains just
                // one of the original solids. Fragment renderer arrays are filtered.
                var finish = surface.sharedMaterial;
                int slot = finishes.IndexOf(finish);
                if (slot < 0)
                {
                    slot = finishes.Count;
                    finishes.Add(finish);
                    _submeshes.Add(new List<int>());
                }
                var solid = new Solid
                {
                    Min = Vector2.positiveInfinity, Max = Vector2.negativeInfinity,
                    HasOpening = mesh == openMesh,
                    Offset = LayerOf(surface) * width * height,
                    Indices = _submeshes[slot]
                };
                if (indices.Length > 3 * 64)
                    solid.Bins = new List<int>[(width + 1) * (height + 1)];
                for (int i = 0; i < vertices.Length; i++)
                {
                    Vector3 p = toLocal.MultiplyPoint3x4(vertices[i]);
                    vertices[i] = new Vector3(p[u], p[v], p[_depth]);
                    solid.Min = Vector2.Min(solid.Min, vertices[i]);
                    solid.Max = Vector2.Max(solid.Max, vertices[i]);
                }
                for (int i = 0; i < indices.Length; i += 3)
                {
                    Vector3 a = vertices[indices[i]], b = vertices[indices[i+1]], c = vertices[indices[i+2]];
                    Vector3 n = Vector3.Cross(b - a, c - a);
                    if (Mathf.Abs(n.z) < 1e-9f) continue;
                    float sign = Mathf.Sign(n.z);
                    var face = new Triangle
                    {
                        Front = n.z < 0,
                        A = sign * Triangle.Edge(a,b), B = sign * Triangle.Edge(b,c), C = sign * Triangle.Edge(c,a),
                        Depth = new Vector3(-n.x, -n.y, Vector3.Dot(a, n)) / n.z
                    };
                    solid.Faces.Add(face);
                    MarkCells(solid, a, b, c, polygon, scratch);
                }
                _solids.Add(solid);
            }
            SectionMaterials = finishes.ToArray();
            if (System.Array.IndexOf(Coverage, true) < 0) System.Array.Fill(Coverage, true);
        }

        // Only actual metal can bridge a cut. Project triangles once, testing the cell
        // rectangle rather than just its centre so a thin curved rim is not discarded.
        private void MarkCells(Solid solid, Vector3 a, Vector3 b, Vector3 c, Vector3[] polygon, Vector3[] scratch)
        {
            Vector2 lo = Vector2.Min(a, Vector2.Min(b, c)) - _origin;
            Vector2 hi = Vector2.Max(a, Vector2.Max(b, c)) - _origin;
            // Contour quads straddle texel centres. Index their overlapping faces once
            // so short segments around a curved hole needn't scan the whole sphere.
            if (solid.Bins != null)
            {
                int l = Mathf.Max(0, Mathf.FloorToInt(lo.x / _cell.x + .4999f));
                int r = Mathf.Min(_width, Mathf.FloorToInt(hi.x / _cell.x + .5001f));
                int btm = Mathf.Max(0, Mathf.FloorToInt(lo.y / _cell.y + .4999f));
                int top = Mathf.Min(_height, Mathf.FloorToInt(hi.y / _cell.y + .5001f));
                for (int row = btm; row <= top; row++)
                for (int col = l; col <= r; col++)
                {
                    int bin = row * (_width + 1) + col;
                    (solid.Bins[bin] ??= new List<int>()).Add(solid.Faces.Count - 1);
                }
            }
            int x0 = Mathf.Max(0, Mathf.FloorToInt(lo.x / _cell.x));
            int y0 = Mathf.Max(0, Mathf.FloorToInt(lo.y / _cell.y));
            int x1 = Mathf.Min(_width, Mathf.CeilToInt(hi.x / _cell.x));
            int y1 = Mathf.Min(_height, Mathf.CeilToInt(hi.y / _cell.y));
            for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int i = solid.Offset + y * _width + x;
                float l = _origin.x + x * _cell.x, bottom = _origin.y + y * _cell.y;
                polygon[0] = a;
                polygon[1] = b;
                polygon[2] = c;
                int n = ClipCell(polygon, scratch, 3, 0, l, 1);
                n = ClipCell(scratch, polygon, n, 0, l + _cell.x, -1);
                n = ClipCell(polygon, scratch, n, 1, bottom, 1);
                n = ClipCell(scratch, polygon, n, 1, bottom + _cell.y, -1);
                for (int k = 0; k < n; k++)
                {
                    Vector3 point = default;
                    point[_u] = polygon[k].x;
                    point[_v] = polygon[k].y;
                    point[_depth] = polygon[k].z;
                    if (!Coverage[i]) CellBounds[i] = new Bounds(point, Vector3.zero);
                    else CellBounds[i].Encapsulate(point);
                    Coverage[i] = true;
                }
            }
        }

        private static int ClipCell(Vector3[] src, Vector3[] dst, int count, int axis, float edge, int sign)
        {
            if (count < 3) return 0;
            int n = 0;
            Vector3 a = src[count - 1];
            float da = (a[axis] - edge) * sign;
            for (int i = 0; i < count; i++)
            {
                Vector3 b = src[i];
                float db = (b[axis] - edge) * sign;
                if ((da < 0 && db > 0) || (da > 0 && db < 0))
                    dst[n++] = Vector3.LerpUnclamped(a, b, da / (da - db));
                if (db >= 0) dst[n++] = b;
                a = b;
                da = db;
            }
            return n;
        }

        // Intersect with the authored box to preserve the particle broad phase.
        public Bounds FitBox(Bounds box, int start, int width, int height, float[] damage)
        {
            Bounds patch = default;
            bool found = false;
            for (int offset = start; offset < damage.Length; offset += _width * _height)
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = offset + y * _width + x;
                if (damage[i] >= 1) continue;
                if (!found) patch = CellBounds[i];
                else patch.Encapsulate(CellBounds[i]);
                found = true;
            }
            Vector3 lo = Vector3.Max(box.min, patch.min), hi = Vector3.Min(box.max, patch.max);
            for (int axis = 0; axis < 3; axis++)
                if (hi[axis] - lo[axis] < .001f) return box;
            box.SetMinMax(lo, hi);
            return box;
        }

        private int Hole(int x, int y) =>
            _pixels[_layerOffset + Mathf.Clamp(y, 0, _height - 1) * _width + Mathf.Clamp(x, 0, _width - 1)].g > 0 ? 1 : 0;

        // Fragments reuse the parent projection and scratch buffers, sequentially on the main thread.
        public void Rebuild(Mesh mesh, Color32[] pixels)
        {
            _pixels = pixels;
            _vertices.Clear();
            _uv.Clear();
            foreach (var indices in _submeshes) indices.Clear();
            for (_layerOffset = 0; _layerOffset < pixels.Length; _layerOffset += _width * _height)
                TraceLayer();
            mesh.Clear();
            if (_vertices.Count == 0) return;
            mesh.SetVertices(_vertices);
            mesh.SetUVs(0, _uv);
            mesh.subMeshCount = _submeshes.Count;
            for (int i = 0; i < _submeshes.Count; i++)
                mesh.SetTriangles(_submeshes[i], i, false);
            mesh.RecalculateBounds();
            mesh.RecalculateNormals();
        }

        private void TraceLayer()
        {
            Vector2 dx = new Vector2(_cell.x, 0), dy = new Vector2(0, _cell.y);
            // Duplicate border texels to match the clamped texture at open notches.
            for (int y = -1; y < _height; y++)
            for (int x = -1; x < _width; x++)
            {
                int mask = Hole(x,y) | (Hole(x+1,y) << 1) | (Hole(x+1,y+1) << 2) | (Hole(x,y+1) << 3);
                if (mask == 0 || mask == 15) continue;
                _contourCell = (y + 1) * (_width + 1) + x + 1;
                Vector2 o = _origin + (x + 0.5f) * dx + (y + 0.5f) * dy;
                switch (mask)
                {
                    case 1: case 14: Corner(o, dx, dy); break;
                    case 2: case 13: Corner(o + dx, -dx, dy); break;
                    case 4: case 11: Corner(o + dx + dy, -dx, -dy); break;
                    case 8: case 7: Corner(o + dy, dx, -dy); break;
                    case 3: case 12: Segment(o + dy/2, o + dy/2 + dx); break;
                    case 6: case 9: Segment(o + dx/2, o + dx/2 + dy); break;
                    default: // Opposite corners meet at the bilinear saddle.
                        Segment(o + dy/2, o + dy/2 + dx);
                        Segment(o + dx/2, o + dx/2 + dy);
                        break;
                }
            }
        }

        private void Corner(Vector2 origin, Vector2 x, Vector2 y)
        {
            // (1-u)(1-v) = 0.5 inside a texel quad with one unlike corner.
            Vector2 prev = origin + x * 0.5f;
            for (int i = 1; i <= 8; i++)
            {
                float v = i / 16f;
                Vector2 next = origin + x * (1f - 0.5f / (1f - v)) + y * v;
                Segment(prev, next);
                prev = next;
            }
        }

        private void Segment(Vector2 a, Vector2 b)
        {
            Vector2 min = Vector2.Min(a,b), max = Vector2.Max(a,b);
            Vector3 p = new Vector3(a.x, a.y, 1), q = new Vector3(b.x, b.y, 1);
            foreach (var solid in _solids)
            {
                if (solid.Offset != _layerOffset) continue;
                if (min.x > solid.Max.x || min.y > solid.Max.y || max.x < solid.Min.x || max.y < solid.Min.y) continue;
                _front.Clear();
                _back.Clear();
                _cuts.Clear();
                var candidates = solid.Bins?[_contourCell];
                int count = solid.Bins == null ? solid.Faces.Count : candidates?.Count ?? 0;
                for (int i = 0; i < count; i++)
                {
                    var f = solid.Faces[candidates == null ? i : candidates[i]];
                    float lo = 0, hi = 1;
                    if (!Triangle.Clip(f.A, p, q, ref lo, ref hi) ||
                        !Triangle.Clip(f.B, p, q, ref lo, ref hi) ||
                        !Triangle.Clip(f.C, p, q, ref lo, ref hi)) continue;
                    (f.Front ? _front : _back).Add(new Span
                    {
                        Lo = lo, Hi = hi, Start = Vector3.Dot(f.Depth, p), Slope = Vector3.Dot(f.Depth, q-p)
                    });
                    if (solid.HasOpening)
                    {
                        _cuts.Add(lo);
                        _cuts.Add(hi);
                    }
                }

                if (solid.HasOpening)
                {
                    TraceOpening(solid, a, b);
                    continue;
                }
                foreach (var front in _front)
                foreach (var back in _back)
                {
                    float lo = Mathf.Max(front.Lo, back.Lo), hi = Mathf.Min(front.Hi, back.Hi);
                    if (lo + 1e-5f >= hi) continue;
                    Vector2 l = Vector2.Lerp(a, b, lo), r = Vector2.Lerp(a, b, hi);
                    float f0 = front.Depth(lo), f1 = front.Depth(hi), b0 = back.Depth(lo), b1 = back.Depth(hi);
                    if (_shell <= 0) Strip(solid.Indices, l, r, f0, f1, b0, b1);
                    else
                    {
                        float d0 = Mathf.Clamp((b0 - f0) / 2, -_shell, _shell);
                        float d1 = Mathf.Clamp((b1 - f1) / 2, -_shell, _shell);
                        Strip(solid.Indices, l, r, f0, f1, f0+d0, f1+d1);
                        Strip(solid.Indices, l, r, b0-d0, b1-d1, b0, b1);
                    }
                }
            }
        }

        // A section through a closed ring can cross four faces. Pair intersections
        // in depth order between triangle boundaries, leaving the centre empty.
        private void TraceOpening(Solid solid, Vector2 a, Vector2 b)
        {
            _cuts.Sort();
            for (int k = 1; k < _cuts.Count; k++)
            {
                float lo = _cuts[k - 1], hi = _cuts[k], mid = (lo + hi) * .5f;
                if (hi - lo < 1e-5f) continue;
                _crossings.Clear();
                AddCrossings(_front, mid);
                AddCrossings(_back, mid);
                Vector2 l = Vector2.Lerp(a, b, lo), r = Vector2.Lerp(a, b, hi);
                for (int i = 1; i < _crossings.Count; i += 2)
                {
                    var near = _crossings[i - 1];
                    var far = _crossings[i];
                    Strip(solid.Indices, l, r, near.Depth(lo), near.Depth(hi), far.Depth(lo), far.Depth(hi));
                }
            }
        }

        private void AddCrossings(List<Span> spans, float t)
        {
            foreach (var span in spans)
            {
                if (t < span.Lo || t > span.Hi) continue;
                float depth = span.Depth(t);
                int i = 0;
                while (i < _crossings.Count && _crossings[i].Depth(t) < depth - 1e-6f) i++;
                if (i == _crossings.Count || _crossings[i].Depth(t) > depth + 1e-6f)
                    _crossings.Insert(i, span);
            }
        }

        private void Strip(List<int> indices, Vector2 l, Vector2 r,
            float nearL, float nearR, float farL, float farR)
        {
            int start = _vertices.Count;
            Vertex(l, nearL, 0); Vertex(r, nearR, 0);
            Vertex(l, farL, 1); Vertex(r, farR, 1);
            indices.Add(start); indices.Add(start+1); indices.Add(start+2);
            indices.Add(start+2); indices.Add(start+1); indices.Add(start+3);
        }

        private void Vertex(Vector2 p, float depth, float t)
        {
            Vector3 vertex = Vector3.zero;
            vertex[_u] = p.x;
            vertex[_v] = p.y;
            vertex[_depth] = depth;
            _vertices.Add(vertex);
            _uv.Add(new Vector2(0, t));
        }
    }
}

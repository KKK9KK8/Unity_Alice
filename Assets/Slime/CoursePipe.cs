using System.Collections.Generic;
using UnityEngine;

namespace Slime
{
    internal static class CoursePipe
    {
        // The two mirrored sections meet at the middle of the barrel and bore.
        // Positive depth runs from the front of each flange towards that joint.
        public static Mesh Build(float radius, float length)
        {
            const int segments = 72, body = 0, steel = 1, paint = 2, lining = 3;
            const float face = .023f, innerLip = .027f, outerLip = .136f;
            float half = length * .5f;
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var indices = new[] { new List<int>(), new List<int>(), new List<int>(), new List<int>() };
            var radial = new Vector3[segments];
            for (int i = 0; i < segments; i++)
            {
                float angle = i * (Mathf.PI * 2 / segments);
                radial[i] = new Vector3(Mathf.Cos(angle), Mathf.Sin(angle), 0);
            }

            for (int sign = -1; sign <= 1; sign += 2)
            {
                Vector3 axis = Vector3.forward * sign;
                Vector3 Point(int i, float r, float depth) =>
                    radial[i % segments] * (radius + r) + axis * (half - depth);
                void Triangle(int slot, int a, int b, int c)
                {
                    var list = indices[slot];
                    list.Add(a);
                    list.Add(sign > 0 ? b : c);
                    list.Add(sign > 0 ? c : b);
                }
                void Flat(int slot, Vector3 a, Vector3 b, Vector3 c, Vector3? d = null)
                {
                    int k = vertices.Count;
                    Vector3 n = Vector3.Cross(b - a, c - a).normalized * sign;
                    vertices.Add(a); vertices.Add(b); vertices.Add(c);
                    normals.Add(n); normals.Add(n); normals.Add(n);
                    Triangle(slot, k, k + 1, k + 2);
                    if (!d.HasValue) return;
                    vertices.Add(d.Value); normals.Add(n);
                    Triangle(slot, k, k + 2, k + 3);
                }

                // Each strip shares vertices around the circumference, but has
                // its own normal across the steps and bevels in the profile.
                float r = 0, z = half;
                void Strip(int slot, float nextR, float nextZ)
                {
                    int k = vertices.Count;
                    for (int i = 0; i < segments; i++)
                    {
                        Vector3 n = (radial[i] * (nextZ - z) + axis * (nextR - r)).normalized;
                        vertices.Add(Point(i, r, z)); vertices.Add(Point(i, nextR, nextZ));
                        normals.Add(n); normals.Add(n);
                        int a = k + 2*i, b = k + 2*((i+1) % segments);
                        Triangle(slot, a, a+1, b);
                        Triangle(slot, b, a+1, b+1);
                    }
                    r = nextR; z = nextZ;
                }

                Strip(lining, 0, .068f);
                Strip(steel, 0, .038f);
                Strip(steel, .014f, face);
                Strip(steel, innerLip, face);

                // Divide a 30-degree annular panel into six fans ending on
                // the bolt footprint. There is no overlapping face underneath.
                int[] cuts = { 0, 3, 6, 7, 10, 13, 14 };
                for (int i = 0; i < segments; i += 6)
                {
                    Vector3 Edge(int j) => j % 14 < 7 ? Point(i+j%14, outerLip, face) : Point(i+13-j, innerLip, face);
                    Vector3 centre = Point(i+3, .082f, face);
                    Vector3 Hex(int j, float size, float lift) =>
                        centre + size * radial[(i+3+(j+5)*12) % segments] + axis * lift;
                    for (int j = 0; j < 6; j++)
                    {
                        var a = Hex(j, .033f, 0);
                        var b = Hex(j+1, .033f, 0);
                        int start = cuts[j], end = cuts[j+1], pivot = (start+end+1)/2;
                        for (int t = start; t < end; t++)
                            Flat(paint, t < pivot ? a : b, Edge(t), Edge(t+1));
                        Flat(paint, a, Edge(pivot), b);
                        var c = Hex(j, .028f, .005f);
                        var d = Hex(j+1, .028f, .005f);
                        var e = Hex(j, .028f, .018f);
                        var f = Hex(j+1, .028f, .018f);
                        var g = Hex(j, .023f, face);
                        var h = Hex(j+1, .023f, face);
                        Flat(lining, a,b,d,c);
                        Flat(steel, c,d,f,e);
                        Flat(steel, e,f,h,g);
                        Flat(steel, centre+axis*face,g,h);
                    }
                }

                r = outerLip;
                // Close the corners between each round socket and its rectangular plate.
                Vector3 Corner(int i, float depth)
                {
                    Vector3 v = radial[i % segments];
                    float scale = (radius + .063f) / Mathf.Max(Mathf.Abs(v.x), Mathf.Abs(v.y));
                    return v * scale + axis * (half - depth);
                }
                for (int i = 0; i < segments; i++)
                {
                    Flat(body, Point(i,.04f,.046f), Corner(i,.046f), Corner(i+1,.046f), Point(i+1,.04f,.046f));
                    Flat(body, Point(i,.04f,.15f), Point(i+1,.04f,.15f), Corner(i+1,.15f), Corner(i,.15f));
                }
                Strip(steel, .148f, face);
                Strip(steel, .158f, .034f);
                Strip(paint, .158f, .098f);
                Strip(body, .147f, .109f);
                Strip(body, .09f, .109f);
                Strip(steel, .072f, .127f);
                Strip(body, .072f, .148f);
                Strip(steel, .077f, .153f);
                Strip(steel, .077f, .172f);
                Strip(body, .062f, .187f);
                Strip(body, .062f, .58f * half);
                Strip(steel, .085f, .61f * half);
                Strip(paint, .085f, .68f * half);
                Strip(steel, .062f, .71f * half);
                Strip(body, .062f, half);
            }
            var mesh = new Mesh { name = "Flanged pipe", subMeshCount = indices.Length };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            for (int i = 0; i < indices.Length; i++) mesh.SetTriangles(indices[i], i, false);
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}

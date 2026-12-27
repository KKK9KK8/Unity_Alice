using UnityEngine;

namespace Slime
{
    // A closed, unit-sized band around Y. Shape scales it to the oval breastplate.
    internal static class BrassBand
    {
        public static Mesh Create()
        {
            const int segments = 64;
            const int stride = 8; // Two vertices per face, split at the four hard rims.
            const float innerRatio = .81f;
            var vertices = new Vector3[(segments + 1) * stride];
            var normals = new Vector3[vertices.Length];
            var tangents = new Vector4[vertices.Length];
            var uv = new Vector2[vertices.Length];
            var indices = new int[segments * 4 * 6];
            int vertex = 0, index = 0;
            Vector3 halfHeight = Vector3.up * .5f;

            for (int i = 0; i <= segments; i++)
            {
                // Coincident seam positions with separate U=0 and U=1 coordinates.
                float u = (float)i / segments;
                float angle = i == segments ? 0 : u * (2 * Mathf.PI);
                Vector3 radial = new(Mathf.Cos(angle), 0, -Mathf.Sin(angle));
                Vector4 tangent = new(radial.z, 0, -radial.x, 1);
                Vector3 outer = radial * .5f, inner = outer * innerRatio;

                // Walk the section in order so the inner wall faces the bore.
                Pair(outer - halfHeight, outer + halfHeight, radial);
                Pair(outer + halfHeight, inner + halfHeight, Vector3.up);
                Pair(inner + halfHeight, inner - halfHeight, -radial);
                Pair(inner - halfHeight, outer - halfHeight, Vector3.down);

                void Pair(Vector3 a, Vector3 b, Vector3 normal)
                {
                    int k = vertex;
                    vertex += 2;
                    vertices[k] = a;
                    vertices[k + 1] = b;
                    normals[k] = normals[k + 1] = normal;
                    tangents[k] = tangents[k + 1] = tangent;
                    uv[k] = new Vector2(u, 0);
                    uv[k + 1] = new Vector2(u, 1);
                    if (i == segments) return;
                    indices[index++] = k;
                    indices[index++] = k + stride;
                    indices[index++] = k + 1;
                    indices[index++] = k + 1;
                    indices[index++] = k + stride;
                    indices[index++] = k + stride + 1;
                }
            }

            return new Mesh
            {
                name = "Brass band",
                vertices = vertices,
                normals = normals,
                tangents = tangents,
                uv = uv,
                triangles = indices
            };
        }
    }
}

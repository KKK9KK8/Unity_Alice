using System.Collections.Generic;
using UnityEngine;

namespace Slime
{
    // Connected components on the actual cut grid. Only a shared edge carries load.
    // Label 0 is the support, -1 is empty, positive labels are independent islands.
    internal sealed class MetalSupport
    {
        private readonly int _width;
        private readonly bool[] _material, _anchors;
        private readonly int[] _parents;
        private readonly int[] _offsets, _neighbours;

        public MetalSupport(int width, int height, bool[] material, bool[] anchors)
            : this(width, height, material, anchors, null) { }

        public MetalSupport(int width, int height, bool[] material, bool[] anchors, Bounds[] bounds)
        {
            _width = width;
            _material = material;
            _anchors = anchors;
            int cells = width * height;
            if (material.Length == cells)
            {
                // A single layer uses the original grid scan. Its worst case is a checkerboard.
                _parents = new int[1 + (cells + 1) / 2];
                return;
            }

            // In a stack every sample could be isolated. Cache only bonds to earlier
            // samples so the forward scan sees each bond once and never wraps rows.
            _parents = new int[1 + material.Length];
            _offsets = new int[material.Length + 1];
            var neighbours = new List<int>();
            for (int i = 0; i < material.Length; i++)
            {
                _offsets[i] = neighbours.Count;
                if (!material[i]) continue;
                int cell = i % cells, x = cell % width, y = cell / width;
                for (int j = cell; j <= i; j += cells)
                {
                    if (x > 0) Connect(j - 1);
                    if (y > 0) Connect(j - width);
                    if (j == i) break;
                    Connect(j);
                    if (x + 1 < width) Connect(j + 1);
                    if (y + 1 < height) Connect(j + width);
                }

                void Connect(int other)
                {
                    if (material[other] && Touching(bounds[i], bounds[other]))
                        neighbours.Add(other);
                }
            }
            _offsets[material.Length] = neighbours.Count;
            _neighbours = neighbours.ToArray();
        }

        private static bool Touching(Bounds a, Bounds b)
        {
            // A shared face is enough. A gap in depth, a line or a point is not.
            const float epsilon = 1e-5f;
            Vector3 overlap = Vector3.Min(a.max, b.max) - Vector3.Max(a.min, b.min);
            int axes = 0;
            for (int axis = 0; axis < 3; axis++)
            {
                if (overlap[axis] < -epsilon) return false;
                if (overlap[axis] > epsilon) axes++;
            }
            return axes >= 2;
        }

        private int Root(int i)
        {
            while (_parents[i] != i)
                i = _parents[i] = _parents[_parents[i]];
            return i;
        }

        public void Evaluate(float[] damage, int[] labels)
        {
            int next = _offsets == null ? ScanGrid(damage, labels) : ScanLayers(damage, labels);
            // Unions always point down to a smaller ID. Resolve and compact in one pass.
            int islands = 0;
            for (int i = 1; i <= next; i++)
                _parents[i] = _parents[i] == i ? ++islands : _parents[_parents[i]];
            for (int i = 0; i < labels.Length; i++)
                if (labels[i] > 0) labels[i] = _parents[labels[i]];
        }

        private int Join(int a, int b)
        {
            a = Root(a);
            b = Root(b);
            if (a > b) return _parents[a] = b;
            return _parents[b] = a;
        }

        private int ScanLayers(float[] damage, int[] labels)
        {
            int next = 0;
            for (int i = 0; i < labels.Length; i++)
            {
                if (!_material[i] || damage[i] >= 1f)
                {
                    labels[i] = -1;
                    continue;
                }
                int id = _anchors[i] ? 0 : -1;
                for (int j = _offsets[i]; j < _offsets[i + 1]; j++)
                {
                    int other = labels[_neighbours[j]];
                    if (other < 0 || other == id) continue;
                    id = id < 0 ? other : Join(id, other);
                }
                if (id < 0)
                {
                    id = ++next;
                    _parents[id] = id;
                }
                labels[i] = id;
            }
            return next;
        }

        private int ScanGrid(float[] damage, int[] labels)
        {
            int next = 0;
            for (int row = 0; row < labels.Length; row += _width)
            {
                int left = -1;
                for (int i = row; i < row + _width; i++)
                {
                    if (!_material[i] || damage[i] >= 1f)
                    {
                        labels[i] = left = -1;
                        continue;
                    }
                    int below = row == 0 ? -1 : labels[i - _width];
                    if (left < 0) left = below;
                    else if (below >= 0 && below != left) left = Join(left, below);
                    if (_anchors[i])
                    {
                        if (left > 0) _parents[Root(left)] = 0;
                        left = 0;
                    }
                    else if (left < 0)
                    {
                        left = ++next;
                        _parents[left] = left;
                    }
                    labels[i] = left;
                }
            }
            return next;
        }
    }
}

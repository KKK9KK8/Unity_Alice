using System;
using Unity.Collections;
using Unity.Mathematics;

namespace Slime
{
    // Reverse flood shared by all separated blobs. Coordinates, including the
    // collider padding, are in simulation units. No per-blob path or stable ID.
    internal sealed class SlimeReturnField
    {
        private const float Cell = 1.25f;
        private const int Side = 203, Half = Side / 2, Count = Side * Side;
        private const int LookAhead = 7;
        private readonly int[] _queue = new int[Count];
        private int[] _parent = new int[Count], _previous = new int[Count];
        private int _head, _tail;
        private int2 _origin, _seed;
        private float3 _goal;
        private uint _geometry;
        private bool _ready, _havePrevious;

        public void Reset()
        {
            _ready = _havePrevious = false;
        }

        public void Update(float3 goal, NativeList<MyBoxCollider> boxes,
            NativeList<MetalContact> metals, int budget = 1300)
        {
            _goal = goal;
            int2 cell = (int2)math.round(goal.xz / Cell);
            if (!_ready || math.cmax(math.abs(cell - _origin - Half)) > 16)
            {
                Reset();
                _origin = cell - Half;
            }

            uint hash = Obstacles(boxes, metals, false);
            // Keep advancing the same wave while the target walks. Nearby drops
            // steer towards the live centre as soon as it is directly visible.
            if (!_ready || hash != _geometry ||
                (_head == _tail && math.any(cell != _seed)) || math.cmax(math.abs(cell - _seed)) > 6)
            {
                if (_ready && (_head == _tail || !_havePrevious))
                {
                    (_previous, _parent) = (_parent, _previous);
                    _havePrevious = true;
                }
                _geometry = hash;
                _seed = cell;
                _ready = true;
                Array.Clear(_parent, 0, Count);
                // Impassable border permits branch-free neighbour indexing.
                for (int i = 0; i < Side; i++)
                {
                    _parent[i] = _parent[Count - i - 1] = -1;
                    _parent[i * Side] = _parent[(i + 1) * Side - 1] = -1;
                }
                Obstacles(boxes, metals, true);
                _head = _tail = 0;
                int destination = NearestFree(cell - _origin, goal.xz / Cell - _origin);
                if (destination != 0)
                {
                    _parent[destination] = destination;
                    _queue[_tail++] = destination;
                }
            }

            while (_head < _tail && budget-- > 0)
            {
                int i = _queue[_head++];
                Visit(i, i - 1);
                Visit(i, i + 1);
                Visit(i, i - Side);
                Visit(i, i + Side);
            }
        }

        private void Visit(int from, int to)
        {
            if (_parent[to] != 0) return;
            _parent[to] = from;
            _queue[_tail++] = to;
        }

        // A thin horizontal slice just above the particle floor lets drops pass
        // under a lintel. Portable objects are handled by the contact solver.
        private uint Obstacles(NativeList<MyBoxCollider> boxes, NativeList<MetalContact> metals, bool paint)
        {
            uint hash = 0;
            int count = metals.IsCreated ? metals.Length : 0;
            for (int m = -1; m < count; m++)
            {
                if (m >= 0 && metals[m].Movable) continue;
                int first = m < 0 ? 0 : metals[m].FirstBox;
                int end = m >= 0 ? metals[m].EndBox : count > 0 ? metals[0].FirstBox : boxes.Length;
                for (int i = first; i < end; i++)
                {
                    MyBoxCollider b = boxes[i];
                    if (m >= 0 && metals[m].Oriented) b = metals[m].WorldBounds(b);
                    if (b.Center.y + b.Extent.y <= 1.01f || b.Center.y - b.Extent.y > 1.55f) continue;
                    // Leave a little clearance at turns, while still admitting
                    // a 0.4-world-unit gap after the solver's own padding.
                    float2 extent = b.Extent.xz + .37f;
                    int2 lo = math.max(1, (int2)math.ceil((b.Center.xz - extent) / Cell) - _origin);
                    int2 hi = math.min(Side - 2, (int2)math.floor((b.Center.xz + extent) / Cell) - _origin);
                    if (math.any(lo > hi)) continue;
                    if (b.Bore > 0)
                    {
                        // Width of the circular opening at the height sampled by the field.
                        float h = b.Center.y - 1.55f;
                        float half = math.sqrt(math.max(0f, b.Bore * b.Bore - h * h));
                        int left = (int)math.floor((b.Center.x - half) / Cell) - _origin.x;
                        int right = (int)math.ceil((b.Center.x + half) / Cell) - _origin.x;
                        Stamp(lo, new int2(math.min(hi.x, left), hi.y), paint, ref hash);
                        lo.x = math.max(lo.x, right);
                    }
                    Stamp(lo, hi, paint, ref hash);
                }
            }
            return hash;
        }

        private void Stamp(int2 lo, int2 hi, bool paint, ref uint hash)
        {
            if (lo.x > hi.x) return;
            hash = unchecked(hash * 16777619u ^ math.hash(new int4(lo, hi)));
            if (!paint) return;
            for (int z = lo.y; z <= hi.y; z++)
                Array.Fill(_parent, -1, z * Side + lo.x, hi.x - lo.x + 1);
        }

        // A blob can lie against a wall, or its bounding-box centre can lie
        // inside one. Project to the closest free sample, not through the wall.
        private int NearestFree(int2 cell, float2 position)
        {
            int index = cell.y * Side + cell.x;
            if (_parent[index] >= 0) return index;
            int nearest = 0;
            float best = float.MaxValue;
            for (int z = math.max(1, cell.y - 3); z <= math.min(Side - 2, cell.y + 3); z++)
            for (int x = math.max(1, cell.x - 3); x <= math.min(Side - 2, cell.x + 3); x++)
            {
                int i = z * Side + x;
                float d = math.distancesq(position, new float2(x, z));
                if (d >= best || _parent[i] < 0) continue;
                nearest = i;
                best = d;
            }
            return nearest;
        }

        public bool TryGetTarget(float3 from, out float3 waypoint)
        {
            waypoint = from;
            if (!_ready) return false;
            int2 cell = (int2)math.round(from.xz / Cell) - _origin;
            if (math.any(cell < 1) || math.any(cell > Side - 2)) return false;
            int start = NearestFree(cell, from.xz / Cell - _origin);
            if (start == 0) return false;

            int2 end = (int2)math.round(_goal.xz / Cell) - _origin;
            if (math.cmax(math.abs(end - cell)) <= 24 && Visible(start, end.y * Side + end.x))
            {
                waypoint = _goal;
                return true;
            }

            // While a new wave spreads, reuse an older path only where it is
            // still clear on today's collision grid. Cut corners by sight only.
            int[] route = _head < _tail && _parent[start] == 0 && _havePrevious ? _previous : _parent;
            int next = start;
            for (int step = 0; step < LookAhead; step++)
            {
                int i = route[next];
                if (i <= 0 || i == next || !Visible(start, i)) break;
                next = i;
            }
            if (next == start) return false;
            waypoint.xz = (float2)(_origin + new int2(next % Side, next / Side)) * Cell;
            return true;
        }

        // Supercover line. At an exact diagonal crossing both adjacent cells
        // must be clear, so droplets cannot cut through the tip of a barrier.
        private bool Visible(int start, int end)
        {
            int dx = end % Side - start % Side, dz = end / Side - start / Side;
            int sx = dx < 0 ? -1 : 1, sz = dz < 0 ? -Side : Side;
            dx = math.abs(dx);
            dz = math.abs(dz);
            int error = dz - dx;
            while (start != end)
            {
                if (error == 0 && (_parent[start + sx] < 0 || _parent[start + sz] < 0)) return false;
                if (error <= 0)
                {
                    start += sx;
                    error += 2 * dz;
                }
                else
                {
                    start += sz;
                    error -= 2 * dx;
                }
                if (_parent[start] < 0) return false;
            }
            return true;
        }
    }
}

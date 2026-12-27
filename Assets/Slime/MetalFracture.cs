using System.Collections.Generic;
using UnityEngine;

namespace Slime
{
    public sealed partial class CorrodibleMetal
    {
        public MetalMount mount;
        [Tooltip("Support rectangle in the two cut axes, relative to the box centre, in local units.")]
        public Rect bracket = new(-.1f, -.1f, .2f, .2f);

        // One list per authored part, including pieces split off already falling fragments.
        private const int FragmentBudget = 12;
        private const float Residue = .15f; // equivalent fraction of one pristine cell
        private readonly List<CorrodibleMetal> _fragments = new();
        public IReadOnlyList<CorrodibleMetal> Fragments => _fragments;
        private CorrodibleMetal _source;
        internal bool IsFragment => _source;
        private int _initialCells;
        private MetalSupport _support;
        private int[] _labels, _counts;
        private static readonly Color32 Missing = new(255, 255, 0, 255);

        public void AttachTo(Rect area)
        {
            mount = MetalMount.Bracket;
            bracket = area;
        }

        private void InitializeSupport()
        {
            var anchors = new bool[_damage.Length];
            if (!_source && !carryable)
            {
                for (int i = 0; i < anchors.Length; i++)
                {
                    if (!_builder.Coverage[i]) continue;
                    int x = i % _width, y = (i % Cells) / _width;
                    var cell = _builder.CellBounds[i];
                    // Only the metal actually inside the mounting strip can hang
                    // directly from it. A nearby badge may occupy the same texel.
                    anchors[i] = mount switch
                    {
                        MetalMount.BothEnds => x == 0 || x == _width - 1,
                        MetalMount.Bracket => bracket.Overlaps(new Rect(
                            cell.min[_u] - _center[_u], cell.min[_v] - _center[_v],
                            cell.size[_u], cell.size[_v])),
                        _ => y == 0
                    };
                }
            }
            _support = new MetalSupport(_width, _height, _builder.Coverage, anchors, _builder.CellBounds);
            _labels = new int[_damage.Length];
            _counts = new int[1 + _damage.Length];
        }

        private void ResetGrid()
        {
            _solidCells = 0;
            System.Array.Clear(_initialByLayer, 0, _initialByLayer.Length);
            System.Array.Clear(_reactingLayers, 0, _reactingLayers.Length);
            for (int i = 0; i < _damage.Length; i++)
            {
                bool metal = _builder.Coverage[i];
                if (metal)
                {
                    _solidCells++;
                    _initialByLayer[i / Cells]++;
                }
                _damage[i] = metal ? 0 : 1;
                _pixels[i] = metal ? default : new Color32(0, 255, 0, 255);
            }
            _initialCells = _solidCells;
        }

        // Run only on a topology change. No scratch allocations in the connected case.
        private float ReleaseUnsupported()
        {
            _support.Evaluate(_damage, _labels);
            System.Array.Clear(_counts, 0, _counts.Length);
            int last = 0, keep = 0;
            foreach (int id in _labels)
            {
                if (id <= 0) continue;
                _counts[id]++;
                if (id > last) last = id;
                // A free body's largest island keeps its existing velocity and grip.
                if (_body && _counts[id] > _counts[keep]) keep = id;
            }
            if (last == 0 || (last == 1 && keep == 1)) return 0;

            var owner = _source ? _source : this;
            // Bound PhysX and particle contact costs even for a checkerboard cut. Keep
            // the largest islands first. Excess fines dissolve into the slime.
            while (Application.isPlaying && owner._fragments.Count < FragmentBudget)
            {
                int largest = 0;
                for (int id = 1; id <= last; id++)
                    if (id != keep && _counts[id] > _counts[largest]) largest = id;
                if (largest == 0) break;
                SpawnFragment(owner, largest);
                _counts[largest] = 0;
            }

            float removed = 0;
            for (int i = 0; i < _damage.Length; i++)
            {
                if (_labels[i] <= 0 || _labels[i] == keep) continue;
                removed += 1f - _damage[i];
                _solidCells--;
                _damage[i] = 1f;
                _pixels[i] = Missing;
            }
            _mapDirty = true;
            return removed;
        }

        private void SpawnFragment(CorrodibleMetal owner, int id)
        {
            Bounds region = IslandBounds(id, out float remaining);
            if (remaining < Residue) return;
            var go = new GameObject(owner.name + " · 碎片") { layer = gameObject.layer };
            var t = go.transform;
            t.SetParent(transform.parent, false);
            t.localScale = transform.localScale;
            t.SetLocalPositionAndRotation(transform.localPosition, transform.localRotation);
            var box = go.AddComponent<BoxCollider>();
            box.size = _size;
            box.center = _center;
            box.sharedMaterial = _boxes[0].sharedMaterial;

            // Share the original meshes and materials. Mask out everything except this
            // island. The section builder closes its cut against the same projected faces.
            foreach (var surface in _surfaces)
            {
                if (!surface.bounds.Intersects(region) ||
                    !surface.TryGetComponent<MeshFilter>(out var filter) || !filter.sharedMesh) continue;
                var child = new GameObject(surface.name) { layer = surface.gameObject.layer };
                child.transform.SetParent(t, false);
                child.transform.SetPositionAndRotation(surface.transform.position, surface.transform.rotation);
                var scale = surface.transform.lossyScale;
                var group = t.lossyScale;
                child.transform.localScale = new(scale.x / group.x, scale.y / group.y, scale.z / group.z);
                child.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                var renderer = child.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = surface.sharedMaterials;
                renderer.shadowCastingMode = surface.shadowCastingMode;
                renderer.receiveShadows = surface.receiveShadows;
                // Carry each source renderer's overrides into the fragment. Initialize
                // replaces only its etch properties, keeping custom textures and tints.
                surface.GetPropertyBlock(_properties);
                renderer.SetPropertyBlock(_properties);
            }

            if (TryGetComponent<CameraOccluder>(out var rule) && rule.isActiveAndEnabled)
                go.AddComponent<CameraOccluder>().Mode = rule.Mode;
            var piece = go.AddComponent<CorrodibleMetal>();
            piece._source = owner;
            piece.style = style;
            piece.seconds = seconds;
            piece.shellThickness = shellThickness;
            piece.Initialize(_player, this, id);
            if (_body) piece._body.linearVelocity = _body.linearVelocity;
            else if (TryGetComponent<Rigidbody>(out var drive))
                piece._body.linearVelocity = drive.GetPointVelocity(piece._body.worldCenterOfMass);
        }

        // The largest island keeps its body on a second split. Its size and mass
        // must follow the remaining metal even when no further island broke off.
        private void UpdateFragmentBody(Bounds localBounds)
        {
            Vector3 size = Vector3.Scale(localBounds.size, transform.lossyScale);
            carryable = size.sqrMagnitude <= .95f * .95f;
            _body.mass = Mathf.Clamp(_solidCells * .005f, .04f, 3f);
            if (!carryable && IsCarried)
            {
                _gripTime = 0;
                SetCarried(false);
            }
        }

        private Bounds IslandBounds(int id, out float remaining)
        {
            remaining = 0;
            int x0 = _width, x1 = 0, y0 = _height, y1 = 0;
            for (int i = 0; i < _labels.Length; i++)
            {
                if (_labels[i] != id) continue;
                remaining += 1f - _damage[i];
                int x = i % _width, y = (i % Cells) / _width;
                x0 = Mathf.Min(x0, x);
                x1 = Mathf.Max(x1, x + 1);
                y0 = Mathf.Min(y0, y);
                y1 = Mathf.Max(y1, y + 1);
            }
            Vector3 p = _center, size = _size;
            p[_u] += ((x0 + x1) * .5f / _width - .5f) * size[_u];
            p[_v] += ((y0 + y1) * .5f / _height - .5f) * size[_v];
            size[_u] *= (x1 - x0) / (float)_width;
            size[_v] *= (y1 - y0) / (float)_height;
            var world = transform.localToWorldMatrix;
            var width = world.MultiplyVector(Vector3.right * size.x);
            var height = world.MultiplyVector(Vector3.up * size.y);
            var depth = world.MultiplyVector(Vector3.forward * size.z);
            static Vector3 Abs(Vector3 v) => new(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
            return new Bounds(world.MultiplyPoint3x4(p), Abs(width) + Abs(height) + Abs(depth));
        }

        private void CopyIsland(CorrodibleMetal parent, int id)
        {
            float remaining = 0;
            for (int i = 0; i < _damage.Length; i++)
            {
                bool included = parent._labels[i] == id;
                _damage[i] = included ? parent._damage[i] : 1f;
                if (included) _initialByLayer[i / Cells]++;
                _pixels[i] = included ? parent._pixels[i] :
                    _builder.Coverage[i] ? Missing : new Color32(0, 255, 0, 255);
                remaining += 1f - _damage[i];
            }
            _initialCells = _solidCells = parent._counts[id];
            Progress = 1f - remaining / _initialCells;
        }

        private void DiscardFragment()
        {
            _source._fragments.Remove(this);
            gameObject.SetActive(false);
            Destroy(gameObject);
        }

        private void ClearFragments()
        {
            for (int i = _fragments.Count - 1; i >= 0; i--)
                if (_fragments[i]) _fragments[i].DiscardFragment();
            _fragments.Clear();
        }
    }
}

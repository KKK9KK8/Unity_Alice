using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Slime
{
    public enum CorrosionStyle { Oxidizing, Acid, Copper }
    public enum MetalMount { Bottom, BothEnds, Bracket }

    /// Through-thickness corrosion on the two broad axes of the local box.
    [DisallowMultipleComponent, RequireComponent(typeof(BoxCollider))]
    public sealed partial class CorrodibleMetal : MonoBehaviour
    {
        [Tooltip("Approximate seconds of dense contact to perforate one area.")]
        [Min(0.1f)] public float seconds = 3f;
        [Tooltip("Small pieces can be entrained by nearby slime. Translation only.")]
        public bool carryable;
        [Tooltip("Use projected mesh coverage for the intact shape (wheels, spokes and cutouts).")]
        public bool followMeshOutline;
        [Tooltip("Wall thickness in world units for hollow objects. Zero fills the entire section.")]
        [Min(0)] public float shellThickness;
        public CorrosionStyle style;
        public AcidProfile acid = new();
        public float Progress { get; private set; }
        public bool Consumed => _damage != null && _solidCells == 0;
        public bool Perforated => !Consumed && _damage != null && (_source || _solidCells < _initialCells);
        public bool Reacting { get; private set; }
        public bool IsCarried { get; private set; }
        // The motor of a moving panel owns its motion. Only carryable items
        // and fragments are driven by the player's grip.
        internal bool SupportsPassenger => _body || TryGetComponent<Rigidbody>(out _) || _hasRotated ||
            (transform.position - _initialPosition).sqrMagnitude > .00001f;

        public bool HasAlloy(MetalAlloy alloy)
        {
            int layer = _builder == null ? -1 : System.Array.IndexOf(_builder.Alloys, alloy);
            return layer >= 0 && _liveByLayer[layer] > 0;
        }

        // Loss from this body only. Detached pieces have their own initial amounts.
        public float AlloyProgress(MetalAlloy alloy)
        {
            int layer = _builder == null ? -1 : System.Array.IndexOf(_builder.Alloys, alloy);
            if (layer < 0 || _initialByLayer[layer] == 0) return 1f;
            float left = 0;
            for (int i = layer * Cells; i < (layer + 1) * Cells; i++) left += 1f - _damage[i];
            return Mathf.Clamp01(1f - left / _initialByLayer[layer]);
        }

        private static readonly int Map = Shader.PropertyToID("_EtchMap");
        private static readonly int Center = Shader.PropertyToID("_EtchCenter");
        private static readonly int Rotation = Shader.PropertyToID("_EtchRotation");
        private static readonly int AxisU = Shader.PropertyToID("_EtchU");
        private static readonly int AxisV = Shader.PropertyToID("_EtchV");
        private static readonly int Active = Shader.PropertyToID("_EtchActive");
        private static readonly int Finish = Shader.PropertyToID("_EtchStyle");
        private static readonly int Section = Shader.PropertyToID("_IsSection");
        private static readonly int BrushOrigin = Shader.PropertyToID("_BrushOrigin");

        // The first box is the original authoring collider. Keep its initial dimensions for
        // reset, since all boxes in the pool can subsequently change their size and centre.
        private List<BoxCollider> _boxes = new();
        // Multi-box outlines are authored by RebuildBoxes. Cache those same
        // offsets for the solver instead of querying every PhysX shape per tick.
        private MyBoxCollider[] _outline;
        private Vector3 _initialPosition, _center, _size, _span, _paintedPosition;
        private Quaternion _paintedRotation, _initialRotation;
        private bool _hasRotated;
        private int _u, _v, _width, _height, _solidCells, _boxCount;
        private float[] _damage, _rate;
        private bool[] _used, _occupied, _reactingLayers;
        private int[] _surfaceLayers, _initialByLayer, _liveByLayer;
        private int Cells => _width * _height;
        private Mesh _openMesh;
        private Bounds _opening;

        // The projected mask alone cannot describe a passage along a second axis.
        internal void SetOpening(Mesh mesh, Bounds opening)
        {
            _openMesh = mesh;
            _opening = opening;
        }
        private Color32[] _pixels;
        private Texture2D[] _maps;
        private bool _mapDirty;
        private MaterialPropertyBlock _properties;
        private Renderer[] _surfaces;
        private EtchedSection _builder;
        private MeshRenderer _section;
        private Mesh _sectionMesh;
        private bool _sectionDirty;
        private CorrosionStyle _appliedStyle;
        private Rigidbody _body;
        private Collider _player;
        private float _gripTime;

        internal int Initialize(Collider player, CorrodibleMetal splitFrom = null, int island = 0)
        {
            _player = player;
            if (_section) _section.gameObject.SetActive(false);
            _surfaces = GetComponentsInChildren<Renderer>();
            bool fresh = _damage == null || _damage.Length == 0;
            if (fresh)
            {
                var box = GetComponent<BoxCollider>();
                _boxes.Add(box);
                _boxCount = 1;
                _initialPosition = transform.position;
                _initialRotation = transform.rotation;
                _center = box.center;
                _size = box.size;
                _span = Vector3.Scale(_size, transform.lossyScale);
                int thin = _span.z <= Mathf.Min(_span.x, _span.y) ? 2 : (_span.x < _span.y ? 0 : 1);
                _u = thin == 0 ? 2 : 0;
                _v = thin == 1 ? 2 : 1;
                _width = Mathf.Clamp(Mathf.CeilToInt(_span[_u] / 0.07f), 1, 48);
                _height = Mathf.Clamp(Mathf.CeilToInt(_span[_v] / 0.07f), 1, 48);
                int cells = _width * _height;

                // Slightly uneven thickness prevents a fully wetted face from vanishing
                // all at once. Use local coordinates so resetting a piece is repeatable.
                if (!_source)
                {
                    _rate = new float[cells];
                    for (int i = 0; i < cells; i++)
                        _rate[i] = 0.76f + 0.5f * Mathf.PerlinNoise(
                            0.32f + (i % _width) * 0.43f, 0.11f + (i / _width) * 0.43f);
                }
            }

            // Unity preserves the damage arrays across a script reload, but not the
            // projection and connectivity helpers. Rebind fragments to the root's caches.
            if (_source)
            {
                _rate = _source._rate;
                acid = _source.acid;
            }
            _builder ??= _source ? _source._builder : new EtchedSection(transform, _surfaces,
                _center, _size, _u, _v, _width, _height, shellThickness, _openMesh);
            int layers = _builder.Alloys.Length;
            _surfaceLayers = new int[_surfaces.Length];
            for (int i = 0; i < _surfaces.Length; i++) _surfaceLayers[i] = _builder.LayerOf(_surfaces[i]);
            if (fresh)
            {
                _damage = new float[layers * Cells];
                _pixels = new Color32[_damage.Length];
                _initialByLayer = new int[layers];
            }
            _reactingLayers = new bool[layers];
            _liveByLayer = new int[layers];
            _occupied = new bool[Cells];
            _used = new bool[Cells];
            if (_section) _section.sharedMaterials = _builder.SectionMaterials;
            if (_support == null) InitializeSupport();
            if (splitFrom) CopyIsland(splitFrom, island);
            else if (fresh) ResetGrid();

            if (carryable || _source)
            {
                if (!TryGetComponent(out _body)) _body = gameObject.AddComponent<Rigidbody>();
                _body.constraints = RigidbodyConstraints.FreezeRotation;
                if (!_source) _body.mass = 0.25f;
                _body.isKinematic = Consumed;
                _body.useGravity = !IsCarried;
            }
            RebuildBoxes();
            if (_source)
            {
                if (!_source._fragments.Contains(this)) _source._fragments.Add(this);
            }
            _sectionDirty = Perforated;
            _properties = new MaterialPropertyBlock();
            _maps ??= new Texture2D[layers];
            for (int layer = 0; layer < layers; layer++)
            {
                if (_maps[layer]) continue;
                _maps[layer] = new Texture2D(_width, _height, TextureFormat.RGBA32, false, true)
                {
                    name = $"Metal damage ({_builder.Alloys[layer]})",
                    wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear
                };
            }
            UploadDamage();
            // The particle job emits one footprint shared by all layers.
            return Cells;
        }

        private void OnDestroy()
        {
            ClearFragments();
            if (_maps != null)
                foreach (var map in _maps)
                {
                    if (!map) continue;
                    if (Application.isPlaying) Destroy(map);
                    else DestroyImmediate(map);
                }
            if (_sectionMesh) Destroy(_sectionMesh);
            if (_section) Destroy(_section.gameObject);
        }

        internal MetalContact AppendBoxes(NativeList<MyBoxCollider> boxes, int offset)
        {
            int first = boxes.Length;
            Transform frame = transform;
            Vector3 scale = frame.lossyScale;
            Vector3 origin = frame.TransformPoint(_center);
            Quaternion rotation = frame.rotation;
            _hasRotated |= rotation != _initialRotation;
            Vector3 scaledOrigin = origin * PBF_Utils.InvScale;
            if (_boxCount > 1)
            {
                for (int i = 0; i < _boxCount; i++)
                {
                    var rect = _outline[i];
                    rect.Center += (Unity.Mathematics.float3)scaledOrigin;
                    boxes.Add(rect);
                }
            }
            else if (_boxCount == 1 && _boxes[0].enabled)
            {
                BoxCollider box = _boxes[0];
                boxes.Add(new MyBoxCollider
                {
                    Center = (origin + Vector3.Scale(box.center - _center, scale)) * PBF_Utils.InvScale,
                    Extent = Vector3.Scale(box.size, scale) * (0.5f * PBF_Utils.InvScale) + Vector3.one
                });
            }
            var contact = new MetalContact
            {
                FirstBox = first, EndBox = boxes.Length, Offset = offset,
                Inert = !acid.Active,
                U = _u, V = _v, Width = _width, Height = _height,
                Center = scaledOrigin, Rotation = rotation,
                Oriented = followMeshOutline || _hasRotated || rotation != Quaternion.identity,
                Extent = _span * (0.5f * PBF_Utils.InvScale), Movable = carryable,
                Carried = IsCarried,
                SurfaceVelocity = IsCarried ? _body.linearVelocity * PBF_Utils.InvScale : Vector3.zero,
                MassCenter = _body ? _body.worldCenterOfMass * PBF_Utils.InvScale : Vector3.zero
            };
            if (contact.Oriented) contact.BroadExtent = contact.WorldExtent(contact.Extent + 1.15f);
            return contact;
        }

        internal bool Expose(MetalContact contact, NativeArray<float> exposure, float dt, AcidProfile child = null)
        {
            if (Consumed) return false;
            if (carryable) UpdateGrip(contact, dt);
            if (contact.Count == 0 || dt <= 0f || (!acid.Active && (child == null || !child.Active)))
            {
                if (Reacting)
                {
                    Reacting = false;
                    System.Array.Clear(_reactingLayers, 0, _reactingLayers.Length);
                    ApplyAppearance();
                }
                return false;
            }

            int before = _solidCells;
            float cellArea = Mathf.Max(.0001f, 100f * _span[_u] * _span[_v] / Cells);
            float remaining = 0f;
            bool reacting = false, activityChanged = false;
            for (int layer = 0; layer < _builder.Alloys.Length; layer++)
            {
                if (_liveByLayer[layer] == 0) continue;
                MetalAlloy alloy = _builder.Alloys[layer];
                float dose = dt / Mathf.Max(.1f, seconds);
                float3 rateA = acid.Contributions(style, alloy) * dose;
                float3 rateB = (child?.Contributions(style, alloy) ?? float3.zero) * dose;
                bool useA = math.csum(rateA) > 0f, useB = math.csum(rateB) > 0f;
                bool changed = false;
                int offset = layer * Cells;
                for (int cell = 0; cell < Cells; cell++)
                {
                    int i = offset + cell;
                    if (_damage[i] >= 1f) continue;
                    float hitA = useA ? exposure[contact.Offset + cell] : 0f;
                    float hitB = useB ? exposure[contact.SecondOffset + cell] : 0f;
                    float total = hitA + hitB;
                    if (total > 0f)
                    {
                        // Saturate coverage once, then share the remaining thickness
                        // proportionally. A neutral body can never spend the other's dose.
                        float scale = _rate[cell] * Mathf.Sqrt(Mathf.Clamp01(total / 14f)) / total;
                        float3 a = rateA * hitA, b = rateB * hitB;
                        scale = Mathf.Min(scale, (1f - _damage[i]) / math.csum(a + b));
                        float3 used = hitA > 0f ? acid.Spend(a * scale, cellArea) : float3.zero;
                        if (hitB > 0f) used += child.Spend(b * scale, cellArea);
                        float applied = math.csum(used);
                        if (applied <= 0f)
                        {
                            remaining += 1f - _damage[i];
                            continue;
                        }
                        // The division above can round a fully paid cell one ULP
                        // below 1, leaving a speck of collision in a finished hole.
                        float depth = _damage[i] + applied;
                        _damage[i] = depth >= 1f - 1e-6f ? 1f : depth;
                        if (_damage[i] >= 1f) _solidCells--;
                        byte value = (byte)(_damage[i] * 255f);
                        // Remember which reagent last touched this cell. Premultiply
                        // by damage so filtering with intact neighbours keeps the hue.
                        byte finish = (byte)((int)AcidProfile.Dominant(used) * value / 2);
                        _mapDirty |= _pixels[i].r != value || _pixels[i].b != finish;
                        _pixels[i] = new Color32(value, _damage[i] >= 1f ? (byte)255 : (byte)0, finish, 255);
                        changed = true;
                    }
                    remaining += 1f - _damage[i];
                }
                activityChanged |= changed != _reactingLayers[layer];
                _reactingLayers[layer] = changed;
                reacting |= changed;
            }
            Reacting = reacting;
            if (activityChanged && !_mapDirty) ApplyAppearance();
            if (!reacting) return false;
            if (_solidCells != before && !Consumed)
                remaining -= ReleaseUnsupported();
            Progress = Mathf.Clamp01(1f - remaining / _initialCells);
            // Don't keep a full-sized collider for the last film on a free body.
            if (_body && !Consumed && remaining < Residue)
            {
                System.Array.Fill(_damage, 1f);
                System.Array.Fill(_pixels, new Color32(255, 255, 0, 255));
                _mapDirty = true;
                _solidCells = 0;
                Progress = 1f;
            }
            if (Consumed)
            {
                Reacting = false;
                if (_body)
                {
                    SetCarried(false);
                    _body.isKinematic = true;
                }
            }
            if (_solidCells != before) RebuildBoxes();
            if (Consumed && _source) DiscardFragment();
            return _solidCells != before;
        }

        // Merge each still-solid run down through consecutive rows. Only rebuild when a cell
        // actually opens. Both PhysX and PBF read the resulting rectangles.
        private void RebuildBoxes()
        {
            _sectionDirty = true;
            // A hole opens only after the last surviving metal at this projection is gone.
            System.Array.Clear(_occupied, 0, _occupied.Length);
            System.Array.Clear(_liveByLayer, 0, _liveByLayer.Length);
            for (int i = 0; i < _damage.Length; i++)
            {
                if (_damage[i] >= 1f) continue;
                _occupied[i % Cells] = true;
                _liveByLayer[i / Cells]++;
            }
            System.Array.Clear(_used, 0, _used.Length);
            int count = 0;
            Bounds fragmentBounds = default;
            for (int y = 0; y < _height; y++)
            for (int x = 0; x < _width; x++)
            {
                int start = y * _width + x;
                if (!Solid(start)) continue;
                int w = 1;
                while (x + w < _width && Solid(start + w)) w++;
                int h = 1;
                while (y + h < _height)
                {
                    int k = 0;
                    while (k < w && Solid(start + h * _width + k)) k++;
                    if (k < w) break;
                    h++;
                }
                for (int row = 0; row < h; row++)
                    for (int col = 0; col < w; col++)
                        _used[start + row * _width + col] = true;

                Vector3 center = _center, size = _size;
                center[_u] += ((x + 0.5f * w) / _width - 0.5f) * _size[_u];
                center[_v] += ((y + 0.5f * h) / _height - 0.5f) * _size[_v];
                size[_u] *= (float)w / _width;
                size[_v] *= (float)h / _height;
                var fit = new Bounds(center, size);
                if (_source || (Perforated && _builder.Alloys.Length > 1))
                    fit = _builder.FitBox(fit, start, w, h, _damage);
                if (count == 0) fragmentBounds = fit;
                else fragmentBounds.Encapsulate(fit);

                var owner = _source ? _source : this;
                if (owner._openMesh && Perforated && owner._opening.Intersects(fit))
                    AddAroundOpening(ref count, fit, owner._opening);
                else AddBox(ref count, fit.min, fit.max);
            }
            for (int i = count; i < _boxCount; i++) _boxes[i].enabled = false;
            _boxCount = count;
            if (count > 1)
            {
                if (_outline == null || _outline.Length < count)
                    _outline = new MyBoxCollider[Mathf.NextPowerOfTwo(count)];
                Vector3 units = transform.lossyScale * PBF_Utils.InvScale;
                for (int i = 0; i < count; i++)
                {
                    var box = _boxes[i];
                    _outline[i] = new MyBoxCollider
                    {
                        Center = Vector3.Scale(box.center - _center, units),
                        Extent = Vector3.Scale(box.size, units) * .5f + Vector3.one
                    };
                }
            }
            if (_source && count > 0) UpdateFragmentBody(fragmentBounds);
        }

        // Subtract the inscribed opening of a band so its centre can slide down
        // the post. The resulting non-overlapping boxes also drive particle contact.
        private void AddAroundOpening(ref int count, Bounds fit, Bounds opening)
        {
            Vector3 lo = fit.min, hi = fit.max;
            Vector3 a = Vector3.Max(lo, opening.min), b = Vector3.Min(hi, opening.max);
            for (int axis = 1; axis <= 3; axis++)
            {
                int d = axis % 3; // first preserve all metal above/below the band
                Vector3 end = hi;
                end[d] = a[d];
                AddBox(ref count, lo, end);
                Vector3 start = lo;
                start[d] = b[d];
                AddBox(ref count, start, hi);
                lo[d] = a[d];
                hi[d] = b[d];
            }
        }

        private void AddBox(ref int count, Vector3 lo, Vector3 hi)
        {
            Vector3 size = hi - lo;
            if (size.x < .0001f || size.y < .0001f || size.z < .0001f) return;
            if (count == _boxes.Count)
            {
                var extra = gameObject.AddComponent<BoxCollider>();
                extra.sharedMaterial = _boxes[0].sharedMaterial;
                _boxes.Add(extra);
            }
            var box = _boxes[count++];
            box.size = size;
            box.center = (lo + hi) * .5f;
            box.enabled = true;
            if (IsCarried && _player) Physics.IgnoreCollision(box, _player);
        }

        private bool Solid(int i) => !_used[i] && !Consumed && (_occupied[i] || (!followMeshOutline && !Perforated));

        private void UpdateGrip(MetalContact contact, float dt)
        {
            // Require actual contact to pick up. Brief gaps between particles should not
            // drop the piece, but a scattered or distant blob can no longer hold it.
            if (contact.GripCount >= (IsCarried ? 1 : 12) && contact.NearbyCount >= (IsCarried ? 48 : 100))
                _gripTime = 0.15f;
            else
                _gripTime -= dt;
            SetCarried(_gripTime > 0f);
            if (!IsCarried || contact.NearbyCount < 48) return;

            // Blend in the steering centre so that particles displaced by this same
            // collider cannot continually push the target back into the trailing wake.
            Vector3 target = (Vector3)contact.NearbyCenter + Vector3.up * 0.09f;
            if (_player)
                target = Vector3.Lerp(target, _player.bounds.center + Vector3.up * 0.24f, 0.75f);
            Vector3 toSlime = target - _body.worldCenterOfMass;
            Vector3 desired = Vector3.ClampMagnitude(toSlime * 6f, 2f);
            _body.linearVelocity = Vector3.Lerp(_body.linearVelocity, desired, 1f - Mathf.Exp(-14f * dt));
        }

        private void SetCarried(bool carried)
        {
            if (IsCarried == carried) return;
            IsCarried = carried;
            // The carried prop is part of the visible subject, not the background.
            if (TryGetComponent<CameraOccluder>(out var rule)) rule.Refresh();
            _body.useGravity = !carried;
            // The player's hidden steering sphere must not eject an object from inside
            // the blob. Particle and environment collisions stay active throughout.
            if (_player)
                for (int i = 0; i < _boxCount; i++) Physics.IgnoreCollision(_boxes[i], _player, carried);
        }

        internal void Restore()
        {
            ClearFragments();
            if (_body)
            {
                _gripTime = 0f;
                SetCarried(false);
                _body.isKinematic = false;
                _body.linearVelocity = Vector3.zero;
                _body.position = _initialPosition;
                transform.position = _initialPosition;
            }
            Progress = 0f;
            Reacting = false;
            ResetGrid();
            RebuildBoxes();
            UploadDamage();
        }

        private void UploadDamage()
        {
            _mapDirty = false;
            for (int layer = 0; layer < _maps.Length; layer++)
            {
                if (_liveByLayer[layer] == 0) continue;
                _maps[layer].SetPixelData(_pixels, 0, layer * Cells);
                _maps[layer].Apply(false);
            }
            if (_sectionDirty) RebuildSection();
            ApplyAppearance();
        }

        private void RebuildSection()
        {
            _sectionDirty = false;
            if (!Application.isPlaying || !Perforated || _surfaces.Length == 0)
            {
                if (_section) _section.gameObject.SetActive(false);
                return;
            }
            if (!_section)
            {
                var go = new GameObject("Etched section") { layer = gameObject.layer };
                go.transform.SetParent(transform, false);
                _sectionMesh = new Mesh { name = "Metal cut walls", indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
                _sectionMesh.MarkDynamic();
                go.AddComponent<MeshFilter>().sharedMesh = _sectionMesh;
                _section = go.AddComponent<MeshRenderer>();
                _section.sharedMaterials = _builder.SectionMaterials;
            }
            _builder.Rebuild(_sectionMesh, _pixels);
            _section.gameObject.SetActive(_sectionMesh.vertexCount > 0);
        }

        public void SetStyle(CorrosionStyle value)
        {
            style = value;
            foreach (var piece in _fragments) piece.SetStyle(value);
            if (_properties != null && style != _appliedStyle) ApplyAppearance();
        }

        private void LateUpdate()
        {
            if (_properties == null) return; // Waiting for the first fixed step after a domain reload.
            // Several fixed ticks can run before one rendered frame.
            if (_mapDirty)
            {
                UploadDamage();
                return;
            }
            // PhysX integrates after FixedUpdate. Keep the cutout attached to a moving piece.
            if (_appliedStyle != style || (!Consumed && (transform.position != _paintedPosition ||
                !transform.rotation.Equals(_paintedRotation))))
                ApplyAppearance();
        }

        private void ApplyAppearance()
        {
            _paintedPosition = transform.position;
            _paintedRotation = transform.rotation;
            var q = _paintedRotation;
            Vector4 orientation = followMeshOutline || _hasRotated || q != Quaternion.identity ?
                new Vector4(q.x, q.y, q.z, q.w) : Vector4.zero;
            _appliedStyle = style;
            Vector3 u = Vector3.zero, v = Vector3.zero;
            u[_u] = 1f / _span[_u];
            v[_v] = 1f / _span[_v];
            u = q * u;
            v = q * v;
            Vector3 origin = transform.TransformPoint(_center);
            void SetSurface(Renderer surface, int layer, bool section)
            {
                surface.enabled = !Consumed && (section || _liveByLayer[layer] > 0);
                if (section)
                {
                    _properties.Clear();
                    // Cut walls are generated after the original renderer setup.
                    if (TryGetComponent<CameraOccluder>(out var rule) && rule.UsesDither)
                        _properties.SetFloat(CameraOccluder.Dither, 1f);
                }
                else surface.GetPropertyBlock(_properties);
                _properties.SetTexture(Map, _maps[layer]);
                _properties.SetVector(Center, origin);
                _properties.SetVector(Rotation, orientation);
                _properties.SetVector(BrushOrigin, _source ? _source._initialPosition : _initialPosition);
                _properties.SetVector(AxisU, u);
                _properties.SetVector(AxisV, v);
                _properties.SetFloat(Active, !section && Reacting && _reactingLayers[layer] ? 1f : 0f);
                _properties.SetFloat(Finish, (int)style);
                _properties.SetFloat(Section, section ? 1f : 0f);
                surface.SetPropertyBlock(_properties);
            }
            for (int i = 0; i < _surfaces.Length; i++) SetSurface(_surfaces[i], _surfaceLayers[i], false);
            if (_section && _section.gameObject.activeSelf) SetSurface(_section, 0, true);
        }
    }
}

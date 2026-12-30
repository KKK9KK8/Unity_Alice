using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using Stopwatch = System.Diagnostics.Stopwatch;
using Probe = Slime.RuntimePerfProbe;

namespace Slime
{
    public partial class Slime_PBF : MonoBehaviour
    {
        [System.Serializable]
        public enum RenderMode
        {
            Particles,
            Surface, // Original CPU Marching Cubes, serialized value 1
            GpuSurface,
        }
        
        private struct SlimeInstance
        {
            public bool Active;
            public float3 Center;
            public Vector3 Pos;
            public Vector3 Dir;
            public float Radius;
            public int ControllerID;
        }
        

        [SerializeField, Range(0, 1)] private float bubbleSpeed = 0.2f;
        [SerializeField, Range(0, 100)] private float viscosityStrength = 1.0f;
        [Tooltip("Local resistance to stretching. High relative speed breaks these short-lived bonds.")]
        [SerializeField, Range(0f, 1f)] private float cohesion = .9f;
        [SerializeField, Range(0.1f, 100)] private float concentration = 10f;
        private const float DefaultGravity = -5f;
        [SerializeField, Range(-10, 10)] private float gravity = DefaultGravity;
        [SerializeField, Range(0, 5)] private float threshold = 1f;
        [SerializeField] private bool useAnisotropic = true;

        [Tooltip("Radius of the droplet drawn around a particle with no neighbours, in simulation units " +
                 "(rest particle spacing is about 0.76). Shrinks with each neighbour; needs at least two.")]
        [SerializeField, Range(0.25f, 0.9f)] private float dropletRadius = 0.6f;

        [Tooltip("How many FixedUpdate ticks between two connected-component passes. 1 = every tick.")]
        [SerializeField, Min(1)] private int ccaInterval = 1;
        private int _ccaTick;
        private float _lastGrounded = float.NegativeInfinity;
        private bool _measuredComponents;
        private bool _trackFlight;
        private const float GroundGrace = .08f;

        [Tooltip("Grows the component bounds so the controller radius keeps the magnitude it had when " +
                 "components were measured on the density field. 0.55 reproduces the old radius on a " +
                 "resting blob; 0 = use the raw particle bounds.")]
        [SerializeField, Range(0f, 2f)] private float ccaBoundsPadding = 0.55f;

        [Tooltip("Control belongs to the blob the player is standing closest to. A challenger has to be " +
                 "this many times closer than the blob that is currently controlled before it takes over. " +
                 "1 = follow the nearest blob instantly, which lets two blobs next to each other trade " +
                 "control.")]
        [SerializeField, Range(1f, 2f)] private float controlSwitchRatio = 1.25f;

        [Tooltip("A challenger also has to be at least this much closer, in simulation units (rest " +
                 "particle spacing is about 0.76). The ratio alone cannot tell two blobs apart when the " +
                 "player is almost equidistant from both; 0 disables this term.")]
        [SerializeField, Min(0f)] private float controlSwitchMargin = 0.5f;

        [Tooltip("Minimum FixedUpdate ticks between two automatic control switches, so a blob that is only " +
                 "briefly ahead cannot steal control. 50 ticks is about one second.")]
        [SerializeField, Min(0)] private int controlSwitchDwell = 30;

        [Tooltip("Share of the concentration the blobs the player does not control keep. 0 lets them " +
                 "collapse into a flat pancake under gravity; a little keeps them as a puddle with some " +
                 "thickness until the player comes to collect them.")]
        [SerializeField, Range(0f, 1f)] private float puddleConcentration = 0.15f;

        [Tooltip("Radius of the full-strength pull, relative to the sum of the blob's half extents.")]
        [SerializeField, Range(0.1f, 2f)] private float controllerRadiusScale = 0.6f;

        [Tooltip("Pull retained by the stretched end of the controlled blob. Zero restores the hard cutoff.")]
        [SerializeField, Range(0f, 1f)] private float tailPull = 1f;
        [SerializeField] private bool autoReturn;
        [Tooltip("Ground speed of detached blobs in world units per second.")]
        [SerializeField, Range(.3f, 3f)] private float returnSpeed = 1.65f;
        [Tooltip("Maximum number of cells expanded by the shared return field per fixed step.")]
        [SerializeField, Range(128, 4096)] private int returnBudget = 1300;
        private SlimeReturnField _returnField;

        [Tooltip("Lower bound for the controller radius, in simulation units (rest particle spacing is " +
                 "about 0.76). Keeps a small blob together even when its bounds are tiny.")]
        [SerializeField, Range(0.1f, 4f)] private float controllerRadiusMin = 1f;

        [Tooltip("While gathering (P), a particle further than this from the blob being gathered onto is " +
                 "moved to the edge of that range instead of being pulled back at the solver's speed cap " +
                 "of 30 units per second - one that was flung out of the scene would otherwise take " +
                 "minutes to return. 0 = never move anything, just pull.")]
        [SerializeField, Min(0f)] private float gatherSnapDistance = 60f;

        [Tooltip("Only the controlled blob gets a face. Turn off to put a face on every blob again.")]
        [SerializeField] private bool eyesOnlyOnControlled = true;

        [Tooltip("Upper bound on faces when eyesOnlyOnControlled is off. Faces are presentation only - " +
                 "nothing in the solver reads them - so the count is capped instead of following the " +
                 "number of blobs. Matching every face against every blob cost 15.8 ms per fixed step " +
                 "at 790 blobs.")]
        [SerializeField, Range(1, 32)] private int maxFaces = 8;

        [Tooltip("How many component boxes componentDebug draws. Labels are only drawn for the blobs " +
                 "that own a face; 790 labels alone cost about 23 ms per Scene view repaint.")]
        [SerializeField, Min(0)] private int componentDebugMax = 128;

        [Tooltip("Logs every control switch.")]
        [SerializeField] private bool logControlSwitch = true;

        [Tooltip("Solver substeps per FixedUpdate tick. 2 is the tuned default; 1 halves the solver " +
                 "cost but makes the slime softer and more compressible.")]
        [SerializeField, Range(1, 4)] private int substeps = 2;

        [Tooltip("Fixed steps per surface rebuild and component update. 1 = every step. " +
                 "Changing renderers refreshes the surface immediately without advancing component tracking.")]
        [SerializeField, Min(1)] private int surfaceInterval = 1;
        private int _surfaceTick;
        
        [SerializeField] private Mesh faceMesh;
        [SerializeField] private Material faceMat;
        [SerializeField] private Material mat;
        [SerializeField] private Mesh particleMesh;
        [SerializeField] private Material particleMat;
        [SerializeField] private Material bubblesMat;
        
        public Transform trans;
        [Tooltip("Surface = CPU Marching Cubes. GpuSurface = compute + raymarch. F2 switches between them.")]
        public RenderMode renderMode = RenderMode.GpuSurface;
        public RenderMode ActiveRenderMode { get; private set; }
        public double FixedCpuMs { get; private set; }
        public double SurfaceCpuMs { get; private set; }
        private RenderMode? _requestedMode;
        private GpuSlimeSurface _gpu;
        internal float FlightSmoothing { get; set; }
        private MaterialPropertyBlock _corrosionTint;
        private bool _rebuild;
        private long _fixedTicks, _surfaceTicks;
        private int _samples;
        public int blockNum;
        public int bubblesNum;
        public float3 minPos;
        public float3 maxPos;

        public bool gridDebug;
        public bool componentDebug;

        #region Buffers
        
        private NativeArray<Particle> _particles;
        private NativeArray<Particle> _particlesTemp;
        private NativeArray<float3> _posPredict;
        private NativeArray<float3> _posOld;
        private NativeArray<float> _lambdaBuffer;
        private NativeArray<Simulation_PBF.PredictedNeighbours> _predictedNeighbours;
        private NativeArray<float3> _velocityBuffer;
        private NativeArray<float3> _velocityTempBuffer;
        private NativeArray<byte> _support;
        private NativeArray<float3> _filmContacts;
        private NativeArray<int2> _cellTable;
        private NativeArray<int3> _cellBounds;
        private NativeArray<int2> _hashes;
        private NativeArray<int> _idBuffer;
        private NativeArray<float4x4> _covBuffer;
        private NativeArray<float> _dropletRadiusBuffer;
        private NativeHashSet<int3> _dropletSeen;
        private NativeList<int3> _dropletKeys;
        private NativeList<MyBoxCollider> _colliderBuffer;
        private int _staticBoxCount;
        private NativeList<MyBoxCollider> _nearbyStatics;
        private float3 _windowCenter, _windowExtent;
        private NativeList<MetalContact> _metalContacts;
        private NativeList<float> _metalExposure;
        private NativeList<ReactionContact> _wetContacts;
        private SlimeReactions _reactions;
        private readonly List<CorrodibleMetal> _metalRoots = new();
        private readonly List<CorrodibleMetal> _metals = new();
        
        private NativeArray<float3> _boundsBuffer;
        private int _gridCapacity;
        private NativeArray<float> _gridBuffer;
        private NativeArray<float> _gridTempBuffer;
        private NativeHashMap<int3, int> _gridLut;
        private NativeArray<int4> _blockBuffer;
        private NativeArray<int> _blockColorBuffer;
        
        private NativeArray<Effects.Bubble> _bubblesBuffer;
        private NativeList<int> _bubblesPoolBuffer;
        
        private NativeList<Effects.Component> _componentsBuffer;
        // Union-find scratch for the particle level connected components, one entry per particle.
        private NativeArray<int> _ccaParent;
        private NativeArray<int> _ccaRootToId;
        // Cell coord -> first particle in it, rebuilt by the CCA. Keyed by the true coordinate, so
        // it cannot be dragged off the slime by an outlier the way the solver's dense table can.
        private NativeHashMap<int3, int> _ccaCells;
        private NativeList<ParticleController> _controllerBuffer;
        
        private ComputeBuffer _particlePosBuffer;
        private ComputeBuffer _particleCovBuffer;
        private ComputeBuffer _bubblesDataBuffer;
        
        #endregion
        
        private float3 _lastMousePos;
        private bool _mouseDown;
        private float3 _velocityY = float3.zero;
        private Bounds _bounds;
        private Vector3 _velocity = Vector3.zero;
        private Rigidbody _playerBody;
        private float _playerClearance;
        private bool _particlesRelocated;
        private int _mergedPasses;
        private int _gatherTicks;
        private const int RequiredMergedPasses = 5;

        private LMarchingCubes _marchingCubes;
        private Mesh _mesh;
        
        private int batchCount = 64;
        private bool _connect;
        private NativeList<SlimeInstance> _slimeInstances;
        private int _controlledInstance;
        // Control state, tracked by position because component ids are rebuilt on every CCA pass.
        private bool _hasControl;
        private float3 _controlCenter;
        private int _controlledComponent = -1;
        private int _ticksSinceControlSwitch;
        // Set when control changes hands, so the face jumps to the new blob instead of flying over.
        private bool _snapEye;
        private Stack<int> _instancePool;
        // Components that own a face this tick, controlled blob first. Rebuilt every tick.
        private readonly List<int> _faceComponents = new List<int>(32);

        void Awake()
        {
            QualitySettings.vSyncCount = 0;
            // Let desktop presentation follow the actual render cost.
            Application.targetFrameRate = Application.isMobilePlatform ? 60 : -1;
        }

        void Start()
        {
            Initialize();
        }

        /// <summary>
        /// Allocates every native container. Start runs once, but a script recompile in play mode
        /// reloads the domain and recreates this object without running Start again, so the loop
        /// would keep handing default containers to the jobs - which aborts them and floods the
        /// console. FixedUpdate therefore re-initializes when the containers are gone.
        /// </summary>
        private void Initialize()
        {
            _chemistry = GetComponent<MetalCorrosionDemo>();
            if (_chemistry && !_chemistry.enabled) _chemistry = null;
            _playerBody = trans.GetComponent<Rigidbody>();
            // PBF has a floor at world y=0 even beyond the finite Plane collider.
            // Use a relative offset, independent of how far the player has already fallen.
            var playerCollider = trans.GetComponent<Collider>();
            _playerClearance = playerCollider != null
                ? Mathf.Max(PBF_Utils.Scale, trans.position.y - playerCollider.bounds.min.y)
                : PBF_Utils.Scale;

            _particles = new NativeArray<Particle>(PBF_Utils.Num, Allocator.Persistent);
            float half = PBF_Utils.Width / 2.0f;
            for (int i = 0; i < PBF_Utils.Width / 2; i++)
            for (int j = 0; j < PBF_Utils.Width; j++)
            for (int k = 0; k < PBF_Utils.Width; k++)
            {
                var idx = i * PBF_Utils.Width * PBF_Utils.Width + j * PBF_Utils.Width + k;
                _particles[idx] = new Particle
                {
                    Position = new float3(k - half, j, i - half) * 0.5f,
                    ID = 0,
                };
            }

            int particleNum = PBF_Utils.Num;
            _particlesTemp = new NativeArray<Particle>(particleNum, Allocator.Persistent);
            _posPredict = new NativeArray<float3>(particleNum, Allocator.Persistent);
            _posOld = new NativeArray<float3>(particleNum, Allocator.Persistent);
            _lambdaBuffer = new NativeArray<float>(particleNum, Allocator.Persistent);
            _predictedNeighbours = new NativeArray<Simulation_PBF.PredictedNeighbours>(
                particleNum, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _velocityBuffer = new NativeArray<float3>(particleNum, Allocator.Persistent);
            _velocityTempBuffer = new NativeArray<float3>(particleNum, Allocator.Persistent);
            _support = new NativeArray<byte>(particleNum, Allocator.Persistent);
            _filmContacts = new NativeArray<float3>(particleNum, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _filmSample = new NativeArray<FilmSample>(1, Allocator.Persistent);
            _boundsBuffer = new NativeArray<float3>(2, Allocator.Persistent);
            // Blocks are discovered at runtime and can exceed GridNum (spread-out or split slime),
            // so the dense buffers grow on demand; GridNum is only the starting size.
            _gridCapacity = PBF_Utils.GridNum;
            int gridCells = PBF_Utils.GridSize * _gridCapacity;
            _gridBuffer = new NativeArray<float>(gridCells, Allocator.Persistent);
            _gridTempBuffer = new NativeArray<float>(gridCells, Allocator.Persistent);
            _gridLut = new NativeHashMap<int3, int>(PBF_Utils.GridNum, Allocator.Persistent);
            _covBuffer = new NativeArray<float4x4>(particleNum, Allocator.Persistent);
            _dropletRadiusBuffer = new NativeArray<float>(particleNum, Allocator.Persistent);
            _dropletSeen = new NativeHashSet<int3>(64, Allocator.Persistent);
            _dropletKeys = new NativeList<int3>(64, Allocator.Persistent);
            _blockBuffer = new NativeArray<int4>(_gridCapacity, Allocator.Persistent);
            _blockColorBuffer = new NativeArray<int>(9, Allocator.Persistent);
            
            _bubblesBuffer  = new NativeArray<Effects.Bubble>(PBF_Utils.BubblesCount, Allocator.Persistent);
            _bubblesPoolBuffer = new NativeList<int>(PBF_Utils.BubblesCount, Allocator.Persistent);

            _cellTable = new NativeArray<int2>(
                PBF_Utils.CellTableCap * PBF_Utils.CellTableCap * PBF_Utils.CellTableCap, Allocator.Persistent);
            _cellBounds = new NativeArray<int3>(2, Allocator.Persistent);
            _hashes = new NativeArray<int2>(particleNum, Allocator.Persistent);
            // Component id per particle, carried through the per-substep sort by BuildCellTableJob.
            _idBuffer = new NativeArray<int>(particleNum, Allocator.Persistent);
            
            _componentsBuffer = new NativeList<Effects.Component>(16, Allocator.Persistent);
            _ccaParent = new NativeArray<int>(particleNum, Allocator.Persistent);
            _ccaRootToId = new NativeArray<int>(particleNum, Allocator.Persistent);
            _ccaCells = new NativeHashMap<int3, int>(particleNum, Allocator.Persistent);
            _controllerBuffer = new NativeList<ParticleController>(16, Allocator.Persistent);
            _controllerBuffer.Add(new ParticleController
            {
                Center = float3.zero,
                Radius = PBF_Utils.InvScale,
                Velocity = float3.zero,
                Concentration = concentration,
            });
            InitializePrediction(particleNum);

            foreach (string arg in System.Environment.GetCommandLineArgs())
            {
                if (arg == "-slime-surface=mc") renderMode = RenderMode.Surface;
                if (arg == "-slime-surface=gpu") renderMode = RenderMode.GpuSurface;
                if (arg == "-slime-surface=particles") renderMode = RenderMode.Particles;
            }

            _particlePosBuffer = new ComputeBuffer(particleNum, sizeof(float) * 4);
            _particleCovBuffer = new ComputeBuffer(particleNum, sizeof(float) * 16);
            _bubblesDataBuffer  = new ComputeBuffer(PBF_Utils.BubblesCount, sizeof(float) * 8);
            particleMat.SetBuffer("_ParticleBuffer", _particlePosBuffer);
            particleMat.SetBuffer("_CovarianceBuffer", _particleCovBuffer);
            bubblesMat.SetBuffer("_BubblesBuffer", _bubblesDataBuffer);

            _slimeInstances = new NativeList<SlimeInstance>(16,  Allocator.Persistent);
            _slimeInstances.Add(new SlimeInstance()
            {
                Center = Vector3.zero,
                Pos = Vector3.zero,
                Dir = Vector3.right,
                Radius = 1
            });
            _instancePool = new Stack<int>();
            var colliders = GetComponentsInChildren<BoxCollider>();
            var relay = GetComponent<SlimeRelayCourse>();
            var gear = GetComponent<SlimeGearCourse>();
            _colliderBuffer = new NativeList<MyBoxCollider>(colliders.Length, Allocator.Persistent);
            foreach (var box in colliders)
            {
                if (!box.enabled || box.TryGetComponent<CorrodibleMetal>(out _)) continue;
                if (relay && box == relay.Door) relay.DoorIndex = _colliderBuffer.Length;
                if (gear && box == gear.Deck) gear.DeckIndex = _colliderBuffer.Length;
                float3 halfSize = box.bounds.extents * PBF_Utils.InvScale;
                float3 extent = halfSize + PBF_Utils.h;
                bool flowPost = box.TryGetComponent<SlimeFlowPost>(out var post) && post.isActiveAndEnabled;
                // Keep a narrow channel beside a post usable even against a wall.
                if (flowPost) extent.xz = halfSize.xz + post.clearance * PBF_Utils.InvScale;
                // Full padding on both sides makes slender posts much wider
                // than their visible profile and pinches off the trailing fluid.
                else if (math.max(halfSize.x, halfSize.z) < PBF_Utils.h && halfSize.y > PBF_Utils.h)
                    extent.xz -= .15f * PBF_Utils.h;
                _colliderBuffer.Add(new MyBoxCollider
                {
                    Center = box.bounds.center * PBF_Utils.InvScale,
                    Extent = extent,
                    FlowPost = flowPost
                });
            }
            if (TryGetComponent<SlimeObstacleCourse>(out var course) && course.isActiveAndEnabled)
                course.AppendPipes(_colliderBuffer);
            _staticBoxCount = _colliderBuffer.Length;
            _nearbyStatics = new NativeList<MyBoxCollider>(math.max(1, _staticBoxCount), Allocator.Persistent);
            _windowExtent = new float3(-1f);

            _metalRoots.Clear();
            int cells = 0;
            var metals = GetComponentsInChildren<CorrodibleMetal>();
            foreach (var metal in metals)
            {
                if (metal.IsFragment) continue;
                _metalRoots.Add(metal);
                cells += metal.Initialize(playerCollider);
            }
            // Fragments survive a play-mode script reload. Reconnect them only after
            // every root has rebuilt the shared mesh projection, in any hierarchy order.
            foreach (var metal in metals)
                if (metal.IsFragment) cells += metal.Initialize(playerCollider);
            _metalContacts = new NativeList<MetalContact>(_metalRoots.Count, Allocator.Persistent);
            _metalExposure = new NativeList<float>(cells * 2, Allocator.Persistent);
            _wetContacts = new NativeList<ReactionContact>(_metalRoots.Count * 2, Allocator.Persistent);
            if (_chemistry) _reactions = new SlimeReactions(transform);
            SyncMetalBoxes();
        }

        // Reuse the surface bounds. The complete set remains available to
        // outliers, teleports and particles crossing this window between rebuilds.
        private void RefreshStaticWindow()
        {
            if (_staticBoxCount <= 8) return;
            float3 center = (minPos + maxPos) * .5f;
            float3 extent = (maxPos - minPos) * .5f + 3f * PBF_Utils.h;
            if (math.all((center == _windowCenter) & (extent == _windowExtent))) return;
            _windowCenter = center;
            _windowExtent = extent;
            _nearbyStatics.Clear();
            for (int i = 0; i < _staticBoxCount; i++)
            {
                var box = _colliderBuffer[i];
                if (math.all(math.abs(center - box.Center) <= extent + box.Extent + PBF_Utils.h))
                    _nearbyStatics.AddNoResize(box);
            }
        }

        // Optional course equipment is created on first use. The normal
        // snapshot skips hidden machinery and grows the buffers as needed.
        internal void RegisterMetal(CorrodibleMetal root)
        {
            if (_metalRoots.Contains(root)) return;
            root.Initialize(_playerBody.GetComponent<Collider>());
            _metalRoots.Add(root);
        }

        private void SyncMetalBoxes()
        {
            _colliderBuffer.ResizeUninitialized(_staticBoxCount);
            // Snapshot the owners before scheduling. Splits in Expose only change the next snapshot.
            _metals.Clear();
            foreach (var root in _metalRoots)
            {
                if (!root || !root.gameObject.activeInHierarchy) continue;
                if (!root.Consumed) _metals.Add(root);
                var fragments = root.Fragments;
                for (int i = 0; i < fragments.Count; i++)
                    if (fragments[i] && fragments[i].gameObject.activeInHierarchy) _metals.Add(fragments[i]);
            }
            _metalContacts.ResizeUninitialized(_metals.Count);
            _wetContacts.ResizeUninitialized(_metals.Count * 2);
            int offset = 0;
            var child = _chemistry ? _chemistry.Child : null;
            for (int i = 0; i < _metals.Count; i++)
            {
                var metal = _metals[i];
                var entry = metal.AppendBoxes(_colliderBuffer, offset);
                entry.SecondOffset = offset;
                offset += entry.Width * entry.Height;
                if (child != null)
                {
                    entry.Inert &= !child.Active;
                    entry.SecondOffset = offset;
                    offset += entry.Width * entry.Height;
                }
                _metalContacts[i] = entry;
            }
            _metalExposure.ResizeUninitialized(offset);
        }

        private void CorrodeMetals()
        {
            new Simulation_PBF.MetalContactJob
            {
                Boxes = _colliderBuffer.AsArray(), Ps = _particles, Contacts = _metalContacts.AsArray(),
                WetContacts = _wetContacts.AsArray(),
                Exposure = _metalExposure.AsArray(), ControlledComponent = _controlledComponent,
                PartnerComponent = _passenger, CarrierIndexPlusOne = _carrier + 1, FilmContacts = _filmContacts
            }.Run();
            bool changed = false;
            var child = _chemistry ? _chemistry.Child : null;
            for (int i = 0; i < _metals.Count; i++)
            {
                var contact = _metalContacts[i];
                var metal = _metals[i];
                if (!metal || !metal.isActiveAndEnabled) continue;
                // Debit deltas exclude dry, immune and already dissolved cells.
                float3 a = metal.acid.Contents, b = child?.Contents ?? float3.zero;
                changed |= metal.Expose(contact, _metalExposure.AsArray(), Time.fixedDeltaTime, child);
                if (_reactions == null || contact.Count == 0) continue;
                _reactions.Record(0, a - metal.acid.Contents, contact, _wetContacts[i * 2]);
                if (child != null) _reactions.Record(1, b - child.Contents, contact, _wetContacts[i * 2 + 1]);
            }
            CheckAdhesion();
            if (changed) SyncMetalBoxes();
        }

        public void ResetMetals()
        {
            ReleasePartner();
            if (!_metalContacts.IsCreated) return;
            foreach (var root in _metalRoots)
                if (root) root.Restore();
            SyncMetalBoxes();
        }

        private void OnDisable()
        {
            FinishPrediction();
            _reactions?.Reset();
            ReleasePartner();
            if (_shadowMaterial) Destroy(_shadowMaterial);
            _shadowMaterial = null;
            _gpu?.Dispose();
            _gpu = null;
            _requestedMode = null;
        }

        private bool SelectRenderer()
        {
            if (_requestedMode == renderMode) return false;
            _requestedMode = renderMode;
            _gpu?.Dispose();
            _gpu = null;
            ActiveRenderMode = renderMode;
            if (renderMode == RenderMode.GpuSurface)
            {
                try
                {
                    _gpu = new GpuSlimeSurface();
                    _gpu.Initialize(_particlePosBuffer, _bubblesDataBuffer, mat, faceMat);
                }
                catch (System.Exception e)
                {
                    _gpu?.Dispose();
                    _gpu = null;
                    ActiveRenderMode = RenderMode.Surface;
                    Debug.LogWarning($"[Slime] GPU unavailable, using Marching Cubes. {e.Message}", this);
                }
            }
            if (ActiveRenderMode == RenderMode.Surface)
            {
                _marchingCubes ??= new LMarchingCubes();
                // Each backend has its own bubble simulation. Do not resume stale bubbles
                // at their pre-switch positions after the slime has moved.
                _bubblesPoolBuffer.Clear();
                for (int i = 0; i < _bubblesBuffer.Length; i++)
                {
                    _bubblesBuffer[i] = new Effects.Bubble { LifeTime = -1 };
                    _bubblesPoolBuffer.Add(i);
                }
            }
            blockNum = bubblesNum = _samples = 0;
            _fixedTicks = _surfaceTicks = 0;
            SurfaceCpuMs = FixedCpuMs = 0;
            Debug.Log($"[Slime] Active renderer {ActiveRenderMode}", this);
            return true;
        }

        private void OnDestroy()
        {
            DisposePrediction();
            _reactions?.Dispose();
            if (_wetContacts.IsCreated) _wetContacts.Dispose();
            if (_particles.IsCreated) _particles.Dispose();
            if (_particlesTemp.IsCreated) _particlesTemp.Dispose();
            if (_cellTable.IsCreated) _cellTable.Dispose();
            if (_cellBounds.IsCreated) _cellBounds.Dispose();
            if (_hashes.IsCreated) _hashes.Dispose();
            if (_idBuffer.IsCreated) _idBuffer.Dispose();
            if (_posPredict.IsCreated) _posPredict.Dispose();
            if (_posOld.IsCreated) _posOld.Dispose();
            if (_lambdaBuffer.IsCreated) _lambdaBuffer.Dispose();
            if (_predictedNeighbours.IsCreated) _predictedNeighbours.Dispose();
            if (_velocityBuffer.IsCreated) _velocityBuffer.Dispose();
            if (_velocityTempBuffer.IsCreated) _velocityTempBuffer.Dispose();
            if (_support.IsCreated) _support.Dispose();
            if (_filmContacts.IsCreated) _filmContacts.Dispose();
            if (_filmSample.IsCreated) _filmSample.Dispose();
            if (_boundsBuffer.IsCreated) _boundsBuffer.Dispose();
            if (_gridBuffer.IsCreated) _gridBuffer.Dispose();
            if (_gridTempBuffer.IsCreated) _gridTempBuffer.Dispose();
            if (_covBuffer.IsCreated) _covBuffer.Dispose();
            if (_dropletRadiusBuffer.IsCreated) _dropletRadiusBuffer.Dispose();
            if (_dropletSeen.IsCreated) _dropletSeen.Dispose();
            if (_dropletKeys.IsCreated) _dropletKeys.Dispose();
            if (_gridLut.IsCreated) _gridLut.Dispose();
            if (_blockBuffer.IsCreated) _blockBuffer.Dispose();
            if (_blockColorBuffer.IsCreated) _blockColorBuffer.Dispose();
            if (_bubblesBuffer.IsCreated) _bubblesBuffer.Dispose();
            if (_bubblesPoolBuffer.IsCreated) _bubblesPoolBuffer.Dispose();
            if (_componentsBuffer.IsCreated) _componentsBuffer.Dispose();
            if (_ccaParent.IsCreated) _ccaParent.Dispose();
            if (_ccaRootToId.IsCreated) _ccaRootToId.Dispose();
            if (_ccaCells.IsCreated) _ccaCells.Dispose();
            if (_controllerBuffer.IsCreated) _controllerBuffer.Dispose();
            if (_slimeInstances.IsCreated) _slimeInstances.Dispose();
            if (_colliderBuffer.IsCreated)  _colliderBuffer.Dispose();
            if (_nearbyStatics.IsCreated) _nearbyStatics.Dispose();
            if (_metalContacts.IsCreated) _metalContacts.Dispose();
            if (_metalExposure.IsCreated) _metalExposure.Dispose();

            _marchingCubes?.Dispose();
            _particlePosBuffer?.Release();
            _particleCovBuffer?.Release();
            _bubblesDataBuffer?.Release();

        }

        void Update()
        {
            // Same domain reload case as FixedUpdate: nothing to draw or read while uninitialized.
            if (!_particles.IsCreated)
                return;

            _velocity = _playerBody.linearVelocity;

            if (Input.GetKeyDown(KeyCode.F2))
                renderMode = renderMode == RenderMode.GpuSurface ? RenderMode.Surface : RenderMode.GpuSurface;
            if (!_requestedMode.HasValue) return;
            if (_gpu != null && Time.timeScale > 0 && !AttachedMetal) PreparePrediction();
            _reactions?.Draw();
            RefreshChemistryTint();
            if (ActiveRenderMode == RenderMode.Particles)
            {
                Graphics.DrawMeshInstancedProcedural(particleMesh, 0, particleMat, _bounds, PBF_Utils.Num, _corrosionTint,
                    ShadowCastingMode.Off);
                return;
            }

            MaterialPropertyBlock motion = null;
            if (_gpu != null)
            {
                // The measured child centre follows the same mass across Tab.
                // Interpolate only its rendering between full-size physics steps.
                float blend = surfaceInterval == 1 && (InAirControl || PartnerFlying) ? FlightSmoothing : 0f;
                motion = _gpu.FlightMotion(blend, _previousChildPosition, _childPosition);
                _gpu.Draw(_bounds, concentration > 5 ? faceMesh : null, _corrosionTint, motion);
            }
            else if (_mesh != null)
                Graphics.DrawMesh(_mesh, Matrix4x4.TRS(_bounds.min, Quaternion.identity, Vector3.one), mat, 0,
                    null, 0, _corrosionTint, ShadowCastingMode.Off, true);
            DrawTransmittedShadows(motion);
            // The bubble shader expands each live slot into a camera-facing quad.
            Graphics.DrawProcedural(bubblesMat, _bounds, MeshTopology.Triangles, 6,
                PBF_Utils.BubblesCount, null, motion, ShadowCastingMode.Off, false);

            if (_gpu == null && concentration > 5)
            {
                for (int i = 0; i < _slimeInstances.Length; i++)
                {
                    var slime = _slimeInstances[i];
                    if (!slime.Active) continue;
                    // A face on a blob the player does not control is exactly the stray eye that used
                    // to float next to a handful of particles.
                    if (eyesOnlyOnControlled && i != _controlledInstance) continue;

                    Graphics.DrawMesh(faceMesh, Matrix4x4.TRS(slime.Pos * PBF_Utils.Scale,
                        Quaternion.LookRotation(-slime.Dir),
                        0.2f * math.sqrt(slime.Radius * PBF_Utils.Scale) * Vector3.one), faceMat, 0);
                }
            }
        }

        private void FixedUpdate()
        {
            // A domain reload in play mode rebuilds the managed object without re-running Start, so
            // every container is a default struct again while the loop keeps ticking.
            if (!_particles.IsCreated)
            {
                Initialize();
                if (!_particles.IsCreated) return;
            }

            _fixedFrame = Time.frameCount;
            long start = Stopwatch.GetTimestamp();
            if (trans.position.y < 0f)
                PlacePlayer(trans.position);
            bool switched = SelectRenderer();
            Probe.BeginFixedStep(ActiveRenderMode);
            Probe.Begin(PerfStage.FixedTotal);

            // Movable metal bodies advanced in PhysX after the previous tick.
            if (_metalRoots.Count > 0) SyncMetalBoxes();
            PreparePassenger();
            RefreshStaticWindow();
            Profiler.BeginSample("Simulate");
            Probe.Begin(PerfStage.Simulate);
            // Each substep depends on the previous one. The first main-thread
            // consumer is UpdateFilm, so only wait once for the whole tick.
            JobHandle simulation = default;
            var ready = ConsumePrediction();
            int first = ready == Prediction.TwoSubsteps ? 2 :
                ready == Prediction.Substep || ready == Prediction.SecondPressure ? 1 : 0;
            bool pressureReady = ready == Prediction.Pressure || ready == Prediction.SecondPressure;
            for (int i = first; i < substeps; i++)
            {
                if (i != first || !pressureReady)
                    simulation = Predict(_particles, _velocityBuffer, _controllerBuffer, _particles, i, simulation);
                simulation = ResolveContacts(i, simulation);
            }
            simulation.Complete();
            Probe.End(PerfStage.Simulate);
            Profiler.EndSample();

            UpdateFilm();
            _reactions?.BeginStep();
            if (_metals.Count > 0) CorrodeMetals();
            _reactions?.EndStep(Time.fixedDeltaTime);

            _measuredComponents = false;
            _surfaceTick++;
            bool scheduled = surfaceInterval <= 1 || _surfaceTick % surfaceInterval == 0;
            _rebuild = switched || scheduled || _particlesRelocated;
            if (_rebuild)
            {
                long surfaceStart = Stopwatch.GetTimestamp();
                Probe.Begin(PerfStage.SurfaceTotal);
                if (ActiveRenderMode == RenderMode.Surface)
                    Surface();
                else
                {
                    // The CPU needs only an AABB for draw culling, never a copy of the field.
                    new Reconstruction.CalcBoundsJob { Ps = _particles, Bounds = _boundsBuffer }.Run();
                    float blockSize = PBF_Utils.CellSize * 4;
                    minPos = math.floor(_boundsBuffer[0] / blockSize) * blockSize;
                    maxPos = math.ceil(_boundsBuffer[1] / blockSize) * blockSize;
                    if (_gpu != null)
                    {
                        Profiler.BeginSample("Slime.GPU.Rebuild");
                        Probe.Begin(PerfStage.GpuSubmit);
                        _gpu.Rebuild(_particles, _velocityBuffer, useAnisotropic, threshold, dropletRadius,
                            bubbleSpeed * 0.01f, viscosityStrength / 50, minPos.y);
                        Probe.End(PerfStage.GpuSubmit);
                        Profiler.EndSample();
                        blockNum = _gpu.Blocks;
                        bubblesNum = _gpu.LivingBubbles;
                    }
                }
                Probe.End(PerfStage.SurfaceTotal);
                _surfaceTicks += Stopwatch.GetTimestamp() - surfaceStart;
            }
            // Airborne shape forces need a fresh centre and velocity even when
            // surface updates are throttled independently from the solver.
            bool splitStep = Splitting;
            if (splitStep) _splitRemaining = math.max(0f, _splitRemaining - Time.fixedDeltaTime);
            if (scheduled || _particlesRelocated || _trackFlight || splitStep) TrackComponents(splitStep);

            Probe.Begin(PerfStage.Control);
            Control();
            Probe.End(PerfStage.Control);

            if (ActiveRenderMode == RenderMode.Surface)
            {
                Probe.Begin(PerfStage.Bubbles);
                Bubbles();
                Probe.End(PerfStage.Bubbles);
                bubblesNum = PBF_Utils.BubblesCount - _bubblesPoolBuffer.Length;
                _bubblesDataBuffer.SetData(_bubblesBuffer);
            }
            else if (_gpu != null)
            {
                if (_rebuild) _gpu.ProjectEyes();
            }
            else
            {
                _particlePosBuffer.SetData(_particles);
                particleMat.SetInt("_Aniso", 0);
            }

            _bounds.SetMinMax(minPos * PBF_Utils.Scale, maxPos * PBF_Utils.Scale);
            if (ActiveRenderMode != RenderMode.Surface) _bounds.Expand(0.8f);
            Probe.End(PerfStage.FixedTotal);
            _fixedTicks += Stopwatch.GetTimestamp() - start;
            if (++_samples == 30)
            {
                double ms = 1000.0 / Stopwatch.Frequency / _samples;
                FixedCpuMs = _fixedTicks * ms;
                SurfaceCpuMs = _surfaceTicks * ms;
                _fixedTicks = _surfaceTicks = _samples = 0;
            }
        }

        private void Surface()
        {
            Profiler.BeginSample("Render");
            Probe.Begin(PerfStage.Render);

            var handle = new Reconstruction.ComputeMeanPosJob
            {
                Ps = _particles,
                MeanPos = _particlesTemp,
                GMatrix = _covBuffer,
                DropletRadius = _dropletRadiusBuffer,
                IsolatedDropletRadius = dropletRadius,
                ComputeCovariance = useAnisotropic,
                CellTable = _cellTable,
                CellBounds = _cellBounds,
            }.Schedule(_particles.Length, batchCount);

            if (useAnisotropic)
            {
                handle = new Reconstruction.ComputeCovarianceJob
                {
                    GMatrix = _covBuffer,
                }.Schedule(_particles.Length, batchCount, handle);
            }

            new Reconstruction.CalcBoundsJob()
            {
                Ps = _particles,
                Bounds = _boundsBuffer,
            }.Schedule(handle).Complete();

            Profiler.EndSample();
            Probe.End(PerfStage.Render);

            _gridLut.Clear();
            float blockSize = PBF_Utils.CellSize * 4;
            minPos = math.floor(_boundsBuffer[0] / blockSize) * blockSize;
            maxPos = math.ceil(_boundsBuffer[1] / blockSize) * blockSize;

            Profiler.BeginSample("Allocate");
            Probe.Begin(PerfStage.Allocate);

            // Discover the blocks first; the dense buffers are sized to fit them afterwards.
            new Reconstruction.AllocateBlockJob()
            {
                Ps = _particlesTemp,
                GridLut = _gridLut,
                MinPos = minPos,
            }.Schedule().Complete();

            var keys = _gridLut.GetKeyArray(Allocator.TempJob);
            blockNum = keys.Length;

            EnsureGridCapacity(blockNum);

            new Reconstruction.ClearGridBlocksJob
            {
                Grid = _gridBuffer,
                BlockCount = math.min(blockNum, _gridCapacity),
            }.Schedule().Complete();

            new Reconstruction.ColorBlockJob()
            {
                Keys = keys,
                Blocks = _blockBuffer,
                BlockColors = _blockColorBuffer,
            }.Schedule().Complete();

            Profiler.EndSample();
            Probe.End(PerfStage.Allocate);

            Profiler.BeginSample("Splat");
            Probe.Begin(PerfStage.Splat);

#if USE_SPLAT_SINGLE_THREAD
            handle = new Reconstruction.DensityProjectionJob()
            {
                Ps = _particlesTemp,
                GMatrix = _covBuffer,
                Grid = _gridBuffer,
                GridLut = _gridLut,
                MinPos = minPos,
                UseAnisotropic = useAnisotropic,
            }.Schedule();
#elif USE_SPLAT_COLOR8
            for (int i = 0; i < 8; i++)
            {
                int2 slice = new int2(_blockColorBuffer[i], _blockColorBuffer[i + 1]);
                int count = slice.y - slice.x;
                handle = new Reconstruction.DensitySplatColoredJob()
                {
                    ColorKeys = _blockBuffer.Slice(slice.x, count),
                    Ps = _particlesTemp,
                    GMatrix = _covBuffer,
                    Grid = _gridBuffer,
                    GridLut = _gridLut,
                    CellTable = _cellTable,
                    CellBounds = _cellBounds,
                    MinPos = minPos,
                    UseAnisotropic = useAnisotropic,
                }.Schedule(count, count, handle);
            }
#else
            handle = new Reconstruction.DensityProjectionParallelJob()
            {
                Ps = _particlesTemp,
                GMatrix = _covBuffer,
                GridLut = _gridLut,
                Grid = _gridBuffer,
                CellTable = _cellTable,
                CellBounds = _cellBounds,
                Keys = keys,
                UseAnisotropic = useAnisotropic,
                MinPos = minPos,
            }.Schedule(keys.Length, batchCount);
#endif
            handle.Complete();
            Profiler.EndSample();
            Probe.End(PerfStage.Splat);

            Profiler.BeginSample("Blur");
            Probe.Begin(PerfStage.Blur);

            new Reconstruction.GridBlurJob()
            {
                Keys = keys,
                GridLut = _gridLut,
                GridRead = _gridBuffer,
                GridWrite = _gridTempBuffer,
            }.Schedule(keys.Length, batchCount, handle).Complete();

            // Fragments of one or two particles never reach the threshold; give them a droplet.
            // Only the blocks that actually hold such a particle are visited.
            new Reconstruction.CollectDropletBlocksJob
            {
                Ps = _particlesTemp,
                DropletRadius = _dropletRadiusBuffer,
                GridLut = _gridLut,
                Seen = _dropletSeen,
                DropletKeys = _dropletKeys,
                MinPos = minPos,
            }.Schedule().Complete();

            if (_dropletKeys.Length > 0)
            {
                new Reconstruction.DropletJob
                {
                    Ps = _particlesTemp,
                    DropletRadius = _dropletRadiusBuffer,
                    GridLut = _gridLut,
                    CellTable = _cellTable,
                    CellBounds = _cellBounds,
                    Keys = _dropletKeys.AsArray(),
                    BlurredGrid = _gridTempBuffer,
                    Threshold = threshold,
                    MinPos = minPos,
                }.Schedule(_dropletKeys.Length, batchCount).Complete();
            }

            Profiler.EndSample();
            Probe.End(PerfStage.Blur);

            Profiler.BeginSample("Marching cubes");
            Probe.Begin(PerfStage.MarchingCubes);
            _mesh = _marchingCubes.MarchingCubesParallel(keys, _gridLut, _gridTempBuffer, threshold, PBF_Utils.Scale * PBF_Utils.CellSize);
            Profiler.EndSample();
            Probe.End(PerfStage.MarchingCubes);
            
            keys.Dispose();
        }

        private void TrackComponents(bool splitStep)
        {
            Profiler.BeginSample("CCA");
            Probe.Begin(PerfStage.Cca);
            _ccaTick++;
            if (splitStep || _trackFlight || _particlesRelocated || ccaInterval <= 1 || _ccaTick % ccaInterval == 0)
            {
                _componentsBuffer.Clear();
                new Effects.ConnectComponentParticleJob
                {
                    Particles = _particles,
                    Support = _support,
                    Velocity = _velocityBuffer,
                    Parent = _ccaParent,
                    RootToId = _ccaRootToId,
                    CellToParticle = _ccaCells,
                    Components = _componentsBuffer,
                    BoundsPadding = ccaBoundsPadding,
                    PreserveGroups = Splitting ? _controllerBuffer.Length : 0,
                    AdheredIdPlusOne = (_carrier >= 0 ? _passenger : _leavingGroup) + 1,
                    Anchor = _worldAnchor,
                    BondRadiusSq = _bondRadiusSq,
                }.Schedule().Complete();
                _particlesRelocated = false;
                _measuredComponents = true;
                CheckMixture();

                // Only freshly measured, sustained connectivity completes a recall.
                // Fragments can touch for a single step and then separate again.
                if (_connect)
                {
                    bool allTogether = _componentsBuffer.Length == 1 &&
                                       _componentsBuffer[0].ParticleCount == _particles.Length;
                    _mergedPasses = allTogether ? _mergedPasses + 1 : 0;
                    if (_mergedPasses >= RequiredMergedPasses) _connect = false;
                }
            }

            Profiler.EndSample();
            Probe.End(PerfStage.Cca);
        }

        /// <summary>
        /// AllocateBlockJob hands out contiguous offsets (0 .. blockCount-1) * GridSize, and nothing
        /// stops the block count at GridNum once the slime spreads out or splits. Every dense buffer is
        /// therefore grown to hold all allocated blocks before anything indexes it.
        /// </summary>
        private void EnsureGridCapacity(int blockCount)
        {
            if (blockCount <= _gridCapacity && _gridBuffer.IsCreated) return;

            int oldCapacity = _gridCapacity;
            int capacity = math.max(_gridCapacity, PBF_Utils.GridNum);
            while (capacity < blockCount) capacity *= 2;

            if (_gridBuffer.IsCreated) _gridBuffer.Dispose();
            if (_gridTempBuffer.IsCreated) _gridTempBuffer.Dispose();
            if (_blockBuffer.IsCreated) _blockBuffer.Dispose();

            _gridCapacity = capacity;
            int gridCells = PBF_Utils.GridSize * capacity;
            _gridBuffer = new NativeArray<float>(gridCells, Allocator.Persistent);
            _gridTempBuffer = new NativeArray<float>(gridCells, Allocator.Persistent);
            _blockBuffer = new NativeArray<int4>(capacity, Allocator.Persistent);

            if (oldCapacity != capacity)
                Debug.LogWarning($"[Slime] surface grid grew {oldCapacity} -> {capacity} blocks ({blockCount} needed). " +
                                 "Surface cost scales with the block count.", this);
        }

        // The solver advances a fixed internal interval on each substep.
        private float StepScale => Time.fixedDeltaTime / (substeps * PBF_Utils.DeltaTime);

        private float AirGravity => Physics.gravity.y * (gravity / DefaultGravity) * PBF_Utils.InvScale * StepScale * StepScale;

        private JobHandle Predict(NativeArray<Particle> particles, NativeArray<float3> velocities,
            NativeList<ParticleController> controllers, NativeArray<Particle> projected,
            int substep, JobHandle dependency)
        {
            var handle = new Simulation_PBF.ApplyForceJob
            {
                Ps = particles,
                Velocity = velocities,
                PsNew = _particlesTemp,
                Controllers = controllers,
                Gravity = gravity,
                Substep = substep,
                AirGravity = AirGravity,
            }.Schedule(particles.Length, batchCount, dependency);

            handle = new Simulation_PBF.CalcCellBoundsJob
            {
                Ps = _particlesTemp,
                CellBounds = _cellBounds,
            }.Schedule(handle);

            handle = new Simulation_PBF.BuildCellTableJob
            {
                Hashes = _hashes,
                CellBounds = _cellBounds,
                CellTable = _cellTable,
                PsRaw = particles,
                PsNew = _particlesTemp,
                PosOld = _posOld,
                PosPredict = _posPredict,
                IdOut = _idBuffer,
            }.Schedule(handle);

            handle = new Simulation_PBF.ComputeLambdaJob
            {
                CellTable = _cellTable,
                CellBounds = _cellBounds,
                PosPredict = _posPredict,
                Lambda = _lambdaBuffer,
                Neighbours = _predictedNeighbours,
            }.Schedule(particles.Length, batchCount, handle);

            return new Simulation_PBF.ComputeDeltaPosJob
            {
                CellTable = _cellTable,
                CellBounds = _cellBounds,
                PosPredict = _posPredict,
                Lambda = _lambdaBuffer,
                Neighbours = _predictedNeighbours,
                PsNew = projected,
                Id = _idBuffer,
            }.Schedule(particles.Length, batchCount, handle);
        }

        private JobHandle ResolveContacts(int substep, JobHandle handle, bool predicting = false)
        {
            float step = StepScale;
            var particles = predicting ? _predictedParticles : _particles;
            handle = new Simulation_PBF.UpdateJob
            {
                Ps = particles,
                PosOld = _posOld,
                Colliders = (predicting ? _predictedBoxes : _colliderBuffer).AsArray(),
                Metals = (predicting ? _predictedMetals : _metalContacts).AsArray(),
                StaticBoxCount = _staticBoxCount,
                NearbyStatics = (predicting ? _predictedStatics : _nearbyStatics).AsArray(),
                WindowCenter = _windowCenter,
                WindowExtent = _windowExtent,
                ControlledComponent = _controlledComponent,
                PassengerComponent = _passenger, CarrierIndexPlusOne = _carrier + 1,
                FilmNormal = _worldNormal, FilmPlane = _filmPlane,
                FilmContacts = _filmContacts, RecordFilm = substep == substeps - 1,
                LeavingComponent = _leavingGroup,
                SurfaceSpeedScale = step,
                Support = predicting ? _predictedSupport : _support,
                Velocity = _velocityTempBuffer,
            }.Schedule(_particles.Length, batchCount, handle);

            return new Simulation_PBF.ApplyViscosityJob
            {
                Ps = particles,
                Cohesion = cohesion,
                SpeedToWorld = PBF_Utils.Scale / step,
                CellTable = _cellTable,
                CellBounds = _cellBounds,
                PosPredict = _posPredict,
                Neighbours = _predictedNeighbours,
                VelocityR = _velocityTempBuffer,
                VelocityW = predicting ? _predictedVelocities : _velocityBuffer,
                ViscosityStrength = viscosityStrength,
            }.Schedule(_particles.Length, batchCount, handle);
        }

        // Teleporting a falling rigidbody without cancelling its downward speed can
        // send it straight through the ground again on the next physics step.
        private void PlacePlayer(Vector3 position)
        {
            position.y = Mathf.Max(position.y, _playerClearance);
            _playerBody.position = position;
            trans.position = position;
            _velocity = _playerBody.linearVelocity;
            if (_velocity.y < 0f)
            {
                _velocity.y = 0f;
                _playerBody.linearVelocity = _velocity;
            }
        }

        // If the direct pull is blocked by a step or wall, aim over its top.
        // Use the same padded boxes as the solver so no particle has to cross a solid.
        private float3 GatherTarget(float3 from, float3 destination)
        {
            float3 delta = destination - from;
            float distance = math.length(delta);
            if (distance < 0.01f) return destination;
            float3 direction = delta / distance;
            var ray = new Ray(from + direction * 0.01f, direction);
            // Farther walls require a steeper pull to clear the top against gravity.
            float lift = PBF_Utils.h + distance * math.saturate(-gravity / math.max(concentration, 0.01f));
            float3 target = destination;
            // Cast once in each moving part's frame, then clear its world-space top.
            for (int m = -1; m < _metalContacts.Length; m++)
            {
                var metal = m < 0 ? default : _metalContacts[m];
                int end = m < 0 ? _staticBoxCount : metal.EndBox;
                var cast = metal.Oriented
                    ? new Ray(metal.ToFrame(ray.origin), math.rotate(math.conjugate(metal.Rotation), direction))
                    : ray;
                for (int i = metal.FirstBox; i < end; i++)
                {
                    var box = _colliderBuffer[i];
                    if (box.Extent.x <= 0f) continue;
                    var bounds = new Bounds(box.Center, 2f * box.Extent);
                    if (!bounds.IntersectRay(cast, out float hit) || hit >= distance - 0.01f) continue;
                    if (metal.Oriented) box = metal.WorldBounds(box);
                    target.y = math.max(target.y, box.Center.y + box.Extent.y + lift);
                }
            }
            return target;
        }

        private void Control()
        {
            _controllerBuffer.Clear();
            _trackFlight = false;

            int controlled = Splitting ? _controlledComponent : SelectControlledComponent();
            FollowControlledBody();
            int parked = _splitSession ? PartnerIndex() : -1;
            if (!Splitting && parked < 0)
            {
                if (_splitSession) ReleasePartner();
                _splitSession = false;
                InAirControl = false;
            }
            if (controlled < 0 || _snapEye) _lastGrounded = float.NegativeInfinity;
            if (_measuredComponents && controlled >= 0)
            {
                var main = _componentsBuffer[controlled];
                if (InAirControl) _flingAge += Time.fixedDeltaTime;
                // A few trailing drops or a scrape against a wall cannot re-arm a jump.
                if (HasStandingSupport(main, InAirControl) &&
                    main.VerticalMotion.y * PBF_Utils.Scale <= .4f * StepScale &&
                    (!InAirControl || _flingAge >= .17f))
                {
                    InAirControl = false;
                    _lastGrounded = Time.fixedTime;
                }
            }

            // Gathering is a request to become one blob, so every blob is pulled to the same point
            // instead of to its own centre. Holding each one on its own centre - which is what this
            // used to do, even while gathering - keeps them apart for good: they all arrive next to
            // the player and sit there as separate balls that the density solve pushes apart.
            float3 gatherCenter = controlled >= 0
                ? _componentsBuffer[controlled].Center
                : (float3)trans.position * PBF_Utils.InvScale;

            if (_connect) _gatherTicks++;
            if (_connect && gatherSnapDistance > 0f)
                SnapStraysToGatherCenter(gatherCenter);

            bool returning = autoReturn && !_splitSession && !_connect && controlled >= 0 && _componentsBuffer.Length > 1;
            if (returning)
            {
                _returnField ??= new SlimeReturnField();
                _returnField.Update(gatherCenter, _colliderBuffer, _metalContacts, returnBudget);
            }
            else _returnField?.Reset();

            // Keep the projection on the displayed pose when surfaceInterval skips a tick.
            if (_rebuild) _shadowCandidateCount = 0;
            for (int i = 0; i < _componentsBuffer.Length; i++)
            {
                var component = _componentsBuffer[i];
                if (_rebuild && component.ParticleCount >= MinShadowThreshold)
                    _shadowCandidates[_shadowCandidateCount++] = component;
                // Half extent in simulation units; components are measured on particles now.
                float3 extent = component.BoundsMax - component.Center;
                // float radius = math.max(extent.x , math.max(extent.y, extent.z)) * 1.5f;
                float radius = math.max(controllerRadiusMin, (extent.x + extent.y + extent.z) * controllerRadiusScale);
                float3 center = component.Center;
                if (extent.y < 3 * PBF_Utils.CellSize)
                    center.y += extent.y * PBF_Utils.Scale;

                if (_connect && i != controlled)
                {
                    // Give the normal pull time to collect free fragments before routing strays.
                    bool routing = _gatherTicks * Time.fixedDeltaTime > 1.5f;
                    float3 target = routing ? GatherTarget(component.Center, gatherCenter) : gatherCenter;
                    // Cover the whole fragment plus the vertical offset in ApplyForceJob.
                    float reach = routing ? math.length(extent) + PBF_Utils.h : radius;
                    _controllerBuffer.Add(new ParticleController()
                    {
                        Center = target,
                        Radius = math.distance(center, target) + reach,
                        Velocity = float3.zero,
                        Concentration = concentration,
                    });
                    continue;
                }

                var controller = new ParticleController
                {
                    Center = center,
                    Radius = radius,
                    Concentration = i == controlled ? concentration : concentration * puddleConcentration,
                    TailPull = i == controlled ? tailPull : 0f,
                    FreeFall = component.SupportCount == 0,
                    VerticalMotion = component.VerticalMotion,
                };
                _trackFlight |= controller.FreeFall || InAirControl || (i == parked && AttachedMetal);
                if (i == parked)
                    GuidePartner(ref controller, component);
                if (returning && i != controlled && _returnField.TryGetTarget(component.Center, out var waypoint))
                {
                    // Controller IDs change on every sort. Momentum lives on the particles
                    // so a split or merge cannot give a blob another blob's old direction.
                    float2 offset = waypoint.xz - component.Center.xz;
                    float scale = StepScale * PBF_Utils.InvScale;
                    controller.Velocity.xz = math.normalizesafe(offset) * (returnSpeed * scale);
                    controller.ReturnDrive = .24f / substeps;
                    controller.Concentration = concentration * math.max(puddleConcentration, .38f);
                    controller.TailPull = tailPull;
                }
                _controllerBuffer.Add(controller);
            }

            RearrangeInstances(controlled);
            // Consumed by the controlled instance; never let it leak into a later tick.
            _snapEye = false;
        }

        /// <summary>
        /// Moves particles that are further than gatherSnapDistance from the gather centre back to
        /// the edge of that range. The solver caps a particle's speed at 30 units per second, so a
        /// particle that was flung out of the scene would otherwise need minutes to come home and
        /// the slime could not close up while the player waits for it.
        ///
        /// Runs on the main thread between job chains, where every buffer is free to write.
        /// </summary>
        private void SnapStraysToGatherCenter(float3 gatherCenter)
        {
            float limit = gatherSnapDistance;
            float limitSq = limit * limit;

            for (int i = 0; i < _particles.Length; i++)
            {
                Particle p = _particles[i];
                float3 offset = p.Position - gatherCenter;
                float distSq = math.lengthsq(offset);
                if (!math.isfinite(distSq) || distSq <= limitSq) continue;

                p.Position = gatherCenter + math.normalizesafe(offset) * (limit * 0.5f);
                _particles[i] = p;
                _velocityBuffer[i] = float3.zero;
            }
        }

        /// <summary>
        /// Decides which component the player controls: the one the player is closest to.
        ///
        /// Component ids are rebuilt on every CCA pass and the particles behind them are re-sorted
        /// every substep, so an id means nothing from one tick to the next. The blob that is
        /// controlled right now is therefore recognised by where it was last tick, and a challenger
        /// has to be clearly closer (ratio, plus an absolute margin) and the previous switch old
        /// enough (dwell) before it takes over. Without both, two blobs next to each other trade
        /// control - and the face - every few ticks.
        ///
        /// Distance is measured to the component's box rather than to its centre: the player stands
        /// on the surface of a blob, so a big puddle whose edge is next to the player is closer than
        /// a speck whose centre happens to be nearer. Standing on a blob gives distance 0, which is
        /// also why control does not flip while the player keeps walking with their own blob.
        /// </summary>
        private int SelectControlledComponent()
        {
            int count = _componentsBuffer.Length;
            _ticksSinceControlSwitch++;

            if (count == 0)
            {
                _hasControl = false;
                _controlledComponent = -1;
                return -1;
            }

            float3 playerPos = (float3)trans.position * PBF_Utils.InvScale;

            int nearest = 0;
            float nearestDst = DistanceToComponent(_componentsBuffer[0], playerPos);
            for (int i = 1; i < count; i++)
            {
                float dst = DistanceToComponent(_componentsBuffer[i], playerPos);
                if (dst < nearestDst)
                {
                    nearestDst = dst;
                    nearest = i;
                }
            }

            int current = -1;
            float currentDst = 0f;
            if (_hasControl)
            {
                // Same box distance, so a blob that absorbed another one is still recognised: the
                // centre moves when two blobs merge, but the old centre usually stays inside the box.
                float minDst = float.MaxValue;
                for (int i = 0; i < count; i++)
                {
                    float dst = DistanceToComponent(_componentsBuffer[i], _controlCenter);
                    if (dst < minDst)
                    {
                        minDst = dst;
                        current = i;
                    }
                }
                currentDst = DistanceToComponent(_componentsBuffer[current], playerPos);
            }

            int target = nearest;
            if (current >= 0)
            {
                bool clearlyCloser = currentDst > nearestDst * controlSwitchRatio &&
                                     currentDst - nearestDst > controlSwitchMargin;
                bool settled = _ticksSinceControlSwitch >= controlSwitchDwell;
                if (current == nearest || !clearlyCloser || !settled)
                    target = current;
            }

            if (target != current)
            {
                InAirControl = false;
                _ticksSinceControlSwitch = 0;
                _snapEye = true;
                // The player drives a rigidbody, so hand that rigidbody to the new blob instead of
                // dragging the blob across the scene to where the old one was.
                PlacePlayer(_componentsBuffer[target].Center * PBF_Utils.Scale);
                if (logControlSwitch)
                    Debug.Log($"[Slime] control -> component {target} ({_componentsBuffer[target].ParticleCount} particles, " +
                              $"distance {DistanceToComponent(_componentsBuffer[target], playerPos):F2}), " +
                              $"was {(current < 0 ? "none" : _componentsBuffer[current].ParticleCount + " particles, distance " + currentDst.ToString("F2"))}", this);
            }

            _hasControl = true;
            _controlCenter = _componentsBuffer[target].Center;
            _controlledComponent = target;
            return target;
        }

        /// <summary>
        /// Distance from a point to a component's box, 0 when the point is inside it. Both the
        /// control rule and the manual override measure with this, so "the blob the player is on"
        /// means the same thing in both.
        /// </summary>
        private static float DistanceToComponent(Effects.Component component, float3 point)
        {
            float3 outside = math.max(math.max(component.BoundsMin - point, point - component.BoundsMax), 0f);
            return math.length(outside);
        }

        /// <summary>
        /// Manual override (R): hand control to the blob closest to the player right now. The
        /// automatic rule takes over again once the dwell time has passed.
        /// </summary>
        private void ForceControlToNearest()
        {
            if (_componentsBuffer.Length == 0) return;
            InAirControl = false;

            float3 pos = trans.position * PBF_Utils.InvScale;
            int nearest = 0;
            float minDst = float.MaxValue;
            for (int i = 0; i < _componentsBuffer.Length; i++)
            {
                float dst = DistanceToComponent(_componentsBuffer[i], pos);
                if (dst < minDst)
                {
                    minDst = dst;
                    nearest = i;
                }
            }

            _hasControl = true;
            _controlCenter = _componentsBuffer[nearest].Center;
            _controlledComponent = nearest;
            FollowControlledBody();
            _lastGrounded = float.NegativeInfinity;
            _ticksSinceControlSwitch = 0;
            _snapEye = true;
            PlacePlayer(_componentsBuffer[nearest].Center * PBF_Utils.Scale);
        }

        /// <summary>
        /// Picks the blobs that own a face this tick: the controlled one first, then the largest
        /// remaining ones until the budget is spent. Cost is O(components * budget), which stays flat
        /// when the slime shatters into hundreds of specks.
        /// </summary>
        private void PickFaceComponents(int controlledComponent, int budget)
        {
            _faceComponents.Clear();
            int count = _componentsBuffer.Length;
            if (controlledComponent >= 0 && controlledComponent < count)
                _faceComponents.Add(controlledComponent);
            if (budget <= _faceComponents.Count) return;

            for (int i = 0; i < count; i++)
            {
                if (i == controlledComponent) continue;
                int particles = _componentsBuffer[i].ParticleCount;

                if (_faceComponents.Count < budget)
                {
                    int pos = _faceComponents.Count;
                    while (pos > 0 && _componentsBuffer[_faceComponents[pos - 1]].ParticleCount < particles) pos--;
                    _faceComponents.Insert(pos, i);
                }
                else if (particles > _componentsBuffer[_faceComponents[budget - 1]].ParticleCount)
                {
                    int pos = budget - 1;
                    while (pos > 0 && _componentsBuffer[_faceComponents[pos - 1]].ParticleCount < particles) pos--;
                    _faceComponents.RemoveAt(budget - 1);
                    _faceComponents.Insert(pos, i);
                }
            }
        }

        /// <summary>
        /// Binds faces to a bounded set of blobs. The binding is decided first and only then applied,
        /// because which face is the controlled one has to be known before the player velocity is
        /// written into a controller.
        ///
        /// This used to match every face against every blob. Faces are presentation only - the solver
        /// reads controllers, never instances - so that quadratic pass bought nothing but cost, and it
        /// cost 15.8 ms per fixed step once 790 blobs existed, which is what pinned the editor to
        /// 10 fps. Controllers are still built for every blob; only faces are capped.
        /// </summary>
        private void RearrangeInstances(int controlledComponent)
        {
            int budget = eyesOnlyOnControlled ? 1 : math.max(1, maxFaces);
            PickFaceComponents(controlledComponent, budget);
            int faceCount = _faceComponents.Count;

            var bound = new NativeArray<int>(math.max(faceCount, 1), Allocator.Temp);
            var instanceUsed = new NativeArray<bool>(math.max(_slimeInstances.Length, 1), Allocator.Temp);
            for (int i = 0; i < bound.Length; i++) bound[i] = -1;

            // Keep the face that already sits closest to each chosen blob.
            for (int f = 0; f < faceCount; f++)
            {
                float3 center = _controllerBuffer[_faceComponents[f]].Center;
                int instanceID = -1;
                float minDst = float.MaxValue;
                for (int j = 0; j < _slimeInstances.Length; j++)
                {
                    if (instanceUsed[j] || !_slimeInstances[j].Active) continue;
                    float dst = math.lengthsq(center - _slimeInstances[j].Center);
                    if (dst < minDst)
                    {
                        minDst = dst;
                        instanceID = j;
                    }
                }
                if (instanceID < 0) continue;
                instanceUsed[instanceID] = true;
                bound[f] = instanceID;
            }

            // Faces whose blob lost its slot go back to the pool.
            for (int i = 0; i < _slimeInstances.Length; i++)
            {
                if (instanceUsed[i] || !_slimeInstances[i].Active) continue;
                var slime = _slimeInstances[i];
                slime.Active = false;
                _slimeInstances[i] = slime;
                _instancePool.Push(i);
            }

            // Chosen blobs without a face get one. UpdateInstanceController places it on the surface.
            for (int f = 0; f < faceCount; f++)
            {
                if (bound[f] >= 0) continue;
                int controllerID = _faceComponents[f];
                var controller = _controllerBuffer[controllerID];
                SlimeInstance slime = new SlimeInstance()
                {
                    Active = true,
                    Center = controller.Center,
                    Radius = controller.Radius,
                    Dir = math.normalizesafe(
                        math.lengthsq(controller.Velocity) < 1e-3f
                            ? (float3)trans.position - controller.Center
                            : controller.Velocity,
                        new float3(1, 0, 0)),
                    Pos = controller.Center,
                    ControllerID = controllerID,
                };
                int instanceID;
                if (_instancePool.Count > 0)
                {
                    instanceID = _instancePool.Pop();
                    _slimeInstances[instanceID] = slime;
                }
                else
                {
                    instanceID = _slimeInstances.Length;
                    _slimeInstances.Add(slime);
                }
                bound[f] = instanceID;
            }

            // Control follows the chosen component, not whichever face happens to sit next to the player.
            // PickFaceComponents put the controlled blob first, so its face is bound[0].
            _controlledInstance = controlledComponent >= 0 && faceCount > 0 ? bound[0] : -1;

            for (int f = 0; f < faceCount; f++)
            {
                if (bound[f] < 0) continue;
                UpdateInstanceController(bound[f], _faceComponents[f]);
            }

            bound.Dispose();
            instanceUsed.Dispose();
        }

        private void UpdateInstanceController(int instanceID, int controllerID)
        {
            var slime = _slimeInstances[instanceID];
            var controller = _controllerBuffer[controllerID];
            bool controlled = instanceID == _controlledInstance;

            if (controlled && InAirControl)
            {
                controller.Velocity = _playerBody.linearVelocity * (PBF_Utils.InvScale * StepScale);
                controller.ReturnDrive = .16f / substeps;
                controller.FreeFall = true;
            }
            else if (controlled)
                controller.Velocity = _velocity * PBF_Utils.InvScale;

            slime.ControllerID = controllerID;
            float speed = 0.1f;
            if (controlled && _snapEye)
            {
                // Control just changed hands: the face has to appear on the new blob, not fly over
                // from the old one.
                _snapEye = false;
                slime.Radius = controller.Radius;
                slime.Center = controller.Center;
                slime.Pos = controller.Center;
            }
            else
            {
                slime.Radius = math.lerp(slime.Radius, controller.Radius, speed);
                slime.Center = math.lerp(slime.Center, controller.Center, speed);
            }
            Vector3 vec = controller.Velocity;
            if (vec.sqrMagnitude > 1e-4f)
            {
                var newDir = Vector3.Slerp(slime.Dir, vec.normalized, speed);
                newDir.y = math.clamp(newDir.y, -0.2f, 0.5f);
                slime.Dir = newDir.normalized;
            }
            else
                slime.Dir = Vector3.Slerp(slime.Dir, new Vector3(slime.Dir.x, 0, slime.Dir.z), speed);

            // A face nobody can see does not need to be traced onto the surface.
            if (_gpu != null && _rebuild && (controlled || !eyesOnlyOnControlled))
            {
                slime.Pos = controller.Center; // Keep a current starting point when switching back to MC.
                _gpu.QueueFace(controller.Center, slime.Dir, 0.2f * math.sqrt(slime.Radius * PBF_Utils.Scale));
            }
            else if (ActiveRenderMode == RenderMode.Surface && (controlled || !eyesOnlyOnControlled))
            {
                // Same field the mesh is extracted from, so the eye stays on the visible surface.
                new Effects.RayInsectJob
                {
                    GridLut = _gridLut,
                    Grid = _gridTempBuffer,
                    Result = _boundsBuffer,
                    Threshold = threshold,
                    Pos = controller.Center,
                    Dir = slime.Dir,
                    MinPos = minPos,
                }.Schedule().Complete();

                float3 newPos = _boundsBuffer[0];
                if (math.all(math.isfinite(newPos)))
                    slime.Pos = Vector3.Lerp(slime.Pos + vec * PBF_Utils.DeltaTime, newPos, 0.1f);
                else
                    slime.Pos = controller.Center;
            }
            else
                slime.Pos = controller.Center;

            _slimeInstances[instanceID] = slime;

            if (controlled)
            {
                controller.Center = trans.position * PBF_Utils.InvScale;
                _controllerBuffer[controllerID] = controller;
            }
        }

        #region GM API

        /// <summary>
        /// Read-only view of the simulation state, for debug UI. Safe to read from Update or OnGUI:
        /// every job chain is completed inside FixedUpdate, so nothing is in flight on the worker
        /// threads while the main thread is here.
        /// </summary>
        public int ParticleCount => _particles.IsCreated ? _particles.Length : 0;

        public int ComponentCount => _componentsBuffer.IsCreated ? _componentsBuffer.Length : 0;

        internal bool TryGetControlledBounds(out Bounds bounds)
        {
            bounds = default;
            if (!_componentsBuffer.IsCreated || _controlledComponent < 0 ||
                _controlledComponent >= _componentsBuffer.Length) return false;
            var c = _componentsBuffer[_controlledComponent];
            bounds.SetMinMax(c.BoundsMin * PBF_Utils.Scale, c.BoundsMax * PBF_Utils.Scale);
            return true;
        }

        public int ControlledParticleCount =>
            _componentsBuffer.IsCreated && _controlledComponent >= 0 && _controlledComponent < _componentsBuffer.Length
                ? _componentsBuffer[_controlledComponent].ParticleCount
                : 0;

        public int MeshVertexCount => ActiveRenderMode != RenderMode.Surface || _mesh == null ? 0 : _mesh.vertexCount;

        public int GridCapacity => _gridCapacity;

        public int FaceCount => _faceComponents.Count;

        public bool Gathering => _connect || _recallPeel > 0;

        // Give the controlled particles the same take-off impulse as the player.
        // Waiting for a centre spring to lift them delays both the apex and landing.
        internal bool TryJump(float speed)
        {
            if (Splitting || InAirControl || !isActiveAndEnabled || !_particles.IsCreated || _controlledComponent < 0 ||
                _controlledComponent >= _controllerBuffer.Length || _particlesRelocated ||
                Time.fixedTime - _lastGrounded > GroundGrace) return false;
            _lastGrounded = float.NegativeInfinity;
            _trackFlight = true;
            var controller = _controllerBuffer[_controlledComponent];
            controller.FreeFall = true;
            // Apply once in the first force job, without a separate main-thread particle loop.
            controller.TakeoffDelta = speed * PBF_Utils.InvScale * StepScale - controller.VerticalMotion.y;
            _controllerBuffer[_controlledComponent] = controller;
            return true;
        }

        /// <summary>Same as the P key: pull every blob back into one.</summary>
        public void RequestGather()
        {
            if (AttachedMetal && !_connect)
            {
                if (_recallPeel == 0) _recallPeel = .001f;
                return;
            }
            BeginGather();
        }

        private void BeginGather()
        {
            EndSplit();
            if (!_connect) _mergedPasses = _gatherTicks = 0;
            _connect = true;
        }

        /// <summary>Same as the R key: hand control to the blob closest to the player right now.</summary>
        public void RequestControlToNearest() => ForceControlToNearest();

        /// <summary>
        /// Throws every particle into a random box around <paramref name="center"/> (world units) and
        /// gives it an outward velocity, so the slime shatters into fragments the player has to walk
        /// over and collect again. <paramref name="speed"/> is in world units per second.
        /// </summary>
        public void Scatter(Vector3 center, float halfExtent, float speed, int seed)
        {
            if (!_particles.IsCreated || !_velocityBuffer.IsCreated) return;
            EndSplit();
            _returnField?.Reset();

            // The old component IDs and controllers refer to the pre-scatter positions.
            _lastGrounded = float.NegativeInfinity;
            _particlesRelocated = true;
            _mergedPasses = _gatherTicks = 0;
            float3 c = (float3)center * PBF_Utils.InvScale;
            float half = math.max(0.01f, halfExtent * PBF_Utils.InvScale);
            float v = speed * PBF_Utils.InvScale * StepScale;
            var rng = new Unity.Mathematics.Random((uint)math.max(1, seed));

            for (int i = 0; i < _particles.Length; i++)
            {
                float3 offset = new float3(rng.NextFloat(-half, half), rng.NextFloat(0f, half * 0.6f), rng.NextFloat(-half, half));
                var p = _particles[i];
                p.Position = c + offset;
                p.ID = -1;
                _particles[i] = p;
                _velocityBuffer[i] = math.normalizesafe(offset, new float3(0f, 1f, 0f)) * v;
            }
        }

        /// <summary>
        /// Transfer momentum along a weapon's swept segment in world space.
        /// Mass is relative to the whole slime. Returns the slowed velocity of the
        /// striking object, which the caller can use for follow-through or damage.
        /// </summary>
        public Vector3 ApplySweptImpact(Vector3 from, Vector3 to, float radius, Vector3 velocity, float massRatio)
        {
            if (!_particles.IsCreated || radius <= 0f || massRatio <= 0f) return velocity;
            float3 start = (float3)from * PBF_Utils.InvScale;
            float3 segment = (float3)(to - from) * PBF_Utils.InvScale;
            float3 projection = segment / math.max(1e-8f, math.lengthsq(segment));
            float invRadius = PBF_Utils.Scale / radius;
            float ContactWeight(float3 position)
            {
                float3 offset = position - start;
                float t = math.saturate(math.dot(offset, projection));
                return math.saturate(1f - math.lengthsq(offset - segment * t) * invRadius * invRadius);
            }

            // A wider hit entrains more fluid. Share its incoming momentum with
            // just that fluid, using the same weights in both directions.
            float mass = massRatio * _particles.Length;
            float speedScale = PBF_Utils.InvScale * StepScale;
            float3 momentum = (float3)velocity * (speedScale * mass);
            float wetMass = 0f;
            for (int i = 0; i < _particles.Length; i++)
            {
                float weight = ContactWeight(_particles[i].Position);
                wetMass += weight;
                momentum += _velocityBuffer[i] * weight;
            }
            if (wetMass == 0f) return velocity;
            float3 shared = momentum / (mass + wetMass);
            for (int i = 0; i < _particles.Length; i++)
            {
                float weight = ContactWeight(_particles[i].Position);
                if (weight > 0f) _velocityBuffer[i] = math.lerp(_velocityBuffer[i], shared, weight);
            }
            return shared / speedScale;
        }

        /// <summary>
        /// Pushes the particles around <paramref name="center"/> (world units) away from it.
        /// <paramref name="strength"/> is in world units per second at the centre and fades to zero at
        /// the radius.
        /// </summary>
        public void AddRadialImpulse(Vector3 center, float radius, float strength)
        {
            if (!_particles.IsCreated || !_velocityBuffer.IsCreated) return;

            float3 c = (float3)center * PBF_Utils.InvScale;
            float r = math.max(0.01f, radius * PBF_Utils.InvScale);
            float s = strength * PBF_Utils.InvScale * StepScale;

            for (int i = 0; i < _particles.Length; i++)
            {
                float3 d = _particles[i].Position - c;
                float len = math.length(d);
                if (len > r) continue;
                _velocityBuffer[i] += math.normalizesafe(d, new float3(0f, 1f, 0f)) * (s * (1f - len / r));
            }
        }

        /// <summary>
        /// Puts the particles back into the initial cube, stops them and drops the player on top of
        /// it. Same layout as Initialize, so tuning always starts from a known shape.
        /// </summary>
        public void ResetParticles() => ResetParticlesAt(Vector3.zero);

        internal void ResetParticlesAt(Vector3 offset)
        {
            if (!_particles.IsCreated) return;
            _reactions?.Reset();
            if (TryGetComponent<SlimeGearCourse>(out var gear)) gear.ExitSkyRelay();
            JoinChemistry(true);
            ShedParticles = 0;
            EndSplit();
            _returnField?.Reset();

            float half = PBF_Utils.Width / 2.0f;
            float3 sum = float3.zero;
            for (int i = 0; i < PBF_Utils.Width / 2; i++)
            for (int j = 0; j < PBF_Utils.Width; j++)
            for (int k = 0; k < PBF_Utils.Width; k++)
            {
                int idx = i * PBF_Utils.Width * PBF_Utils.Width + j * PBF_Utils.Width + k;
                float3 position = new float3(k - half, j, i - half) * 0.5f + (float3)offset * PBF_Utils.InvScale;
                _particles[idx] = new Particle { Position = position, ID = 0 };
                sum += position;
            }

            if (_velocityBuffer.IsCreated)
                for (int i = 0; i < _velocityBuffer.Length; i++)
                    _velocityBuffer[i] = float3.zero;

            _connect = false;
            _mergedPasses = 0;
            _particlesRelocated = true;
            // Discard the old pull target before the first step at the new start.
            _controllerBuffer.Clear();
            _hasControl = false;
            _controlledComponent = -1;
            _playerBody.linearVelocity = Vector3.zero;
            PlacePlayer(sum / _particles.Length * PBF_Utils.Scale);
        }

        #endregion

        private void Bubbles()
        {
            var handle = new Effects.GenerateBubblesJobs()
            {
                GridLut = _gridLut,
                Keys = _blockBuffer,
                Grid = _gridBuffer,
                BubblesStack = _bubblesPoolBuffer,
                BubblesBuffer = _bubblesBuffer,
                Speed = 0.01f * bubbleSpeed,
                Threshold = threshold * 1.2f,
                BlockCount = blockNum,
                MinPos = minPos,
                Seed = (uint)Time.frameCount,
            }.Schedule();

            handle = new Effects.BubblesViscosityJob()
            {
                CellTable = _cellTable,
                CellBounds = _cellBounds,
                Particles = _particles,
                VelocityR = _velocityBuffer,
                BubblesBuffer = _bubblesBuffer,
                Controllers = _controllerBuffer,
                ViscosityStrength = viscosityStrength / 50,
            }.Schedule(_bubblesBuffer.Length, batchCount, handle);

            handle = new Effects.UpdateBubblesJob()
            {
                GridLut = _gridLut,
                Grid = _gridBuffer,
                BubblesStack = _bubblesPoolBuffer,
                BubblesBuffer = _bubblesBuffer,
                Threshold = threshold * 1.2f,
                MinPos = minPos,
            }.Schedule(handle);
            
            handle.Complete();
        }

        private void OnDrawGizmos()
        {
            if (!Application.isPlaying)
                return;

            // A domain reload in play mode recreates this object without re-running Start, so the
            // native containers are gone while the Scene view keeps drawing.
            if (!_componentsBuffer.IsCreated || !_slimeInstances.IsCreated)
                return;

            Gizmos.color = Color.yellow;
            Gizmos.DrawWireCube(_bounds.center, _bounds.size);
            if (gridDebug && ActiveRenderMode == RenderMode.Surface)
            {
                Gizmos.color = Color.blue;
                for (var i = 0; i < blockNum; i++)
                {
                    var block = _blockBuffer[i];
                    Vector3 blockMinPos = new Vector3(block.x, block.y, block.z) * PBF_Utils.CellSize * 0.4f +
                                          _bounds.min;
                    Vector3 size = new Vector3(PBF_Utils.CellSize, PBF_Utils.CellSize, PBF_Utils.CellSize) * 0.4f;
                    Gizmos.DrawWireCube(blockMinPos + size * 0.5f, size);
                }
            }

            if (componentDebug)
            {
                int drawn = 0;
                for (var i = 0; i < _componentsBuffer.Length; i++)
                {
                    bool controlled = i == _controlledComponent;
                    if (!controlled && drawn >= componentDebugMax) continue;
                    drawn++;

                    var c = _componentsBuffer[i];
                    var size = (c.BoundsMax - c.BoundsMin) * PBF_Utils.Scale;
                    var center = c.Center * PBF_Utils.Scale;
                    Gizmos.color = controlled ? Color.red : Color.green;
                    Gizmos.DrawWireCube((Vector3)center, size);
                }

#if UNITY_EDITOR
                // Labels are the expensive part - roughly 30 us each, so 790 of them cost about 23 ms
                // per Scene view repaint. Only the blobs that own a face get one.
                for (int f = 0; f < _faceComponents.Count; f++)
                {
                    int i = _faceComponents[f];
                    if (i < 0 || i >= _componentsBuffer.Length) continue;
                    var c = _componentsBuffer[i];
                    UnityEditor.Handles.Label((Vector3)(c.Center * PBF_Utils.Scale),
                        $"{c.ParticleCount} particles{(i == _controlledComponent ? " [control]" : "")}");
                }
#endif

                for (var i = 0; i < _slimeInstances.Length; i++)
                {
                    var slime = _slimeInstances[i];
                    if (!slime.Active) continue;
                    Gizmos.DrawWireSphere(slime.Center * PBF_Utils.Scale, slime.Radius * PBF_Utils.Scale);
#if UNITY_EDITOR
                    UnityEditor.Handles.Label(slime.Center * PBF_Utils.Scale, $"id:{i}");
#endif
                    if (_connect)
                        Gizmos.DrawLine(slime.Center * PBF_Utils.Scale + new float3(0, 0.1f, 0), trans.position + new Vector3(0, 0.1f, 0));
                }

                Gizmos.color = Color.cyan;
                var savedMatrix = Gizmos.matrix;
                for (int m = -1; m < _metalContacts.Length; m++)
                {
                    var metal = m < 0 ? default : _metalContacts[m];
                    int end = m < 0 ? _staticBoxCount : metal.EndBox;
                    if (metal.Oriented)
                        Gizmos.matrix = Matrix4x4.TRS(metal.Center * PBF_Utils.Scale, metal.Rotation, Vector3.one);
                    for (int i = metal.FirstBox; i < end; i++)
                    {
                        var c = _colliderBuffer[i];
                        var center = metal.Oriented ? c.Center - metal.Center : c.Center;
                        Gizmos.DrawWireCube(center * PBF_Utils.Scale, c.Extent * PBF_Utils.Scale * 2);
                    }
                    Gizmos.matrix = savedMatrix;
                }
            }
        }
    }
}

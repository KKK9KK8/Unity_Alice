using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Slime
{
    public struct Particle 
    {
        public float3 Position;
        // 16 byte CPU/GPU stride. Low word is the transient component ID.
        // Stable state travels through the existing spatial sort in the high
        // word: reservoir (1 bit), wetting (8 bits), release timer (7 bits).
        public int PackedID;
        public int ID
        {
            readonly get => (short)PackedID;
            set => PackedID = (PackedID & ~0xffff) | (value & 0xffff);
        }
        public int Body
        {
            readonly get => (PackedID >> 16) & 1;
            set => PackedID = (PackedID & ~(1 << 16)) | ((value & 1) << 16);
        }
        public float Wetness
        {
            readonly get => ((PackedID >> 17) & 255) * (1f / 255f);
            set => PackedID = (PackedID & ~(255 << 17)) | ((int)(math.saturate(value)*255f + .5f) << 17);
        }
        public int PeelTicks
        {
            readonly get => (int)((uint)PackedID >> 25);
            set => PackedID = (PackedID & 0x1ffffff) | (math.clamp(value, 0, 127) << 25);
        }
    }
    
    public struct ParticleController
    {
        public float3 Center;
        public float Radius;
        public float3 Velocity;
        public float Concentration;
        public float TailPull;
        public float ReturnDrive;
        public bool Adhered;
        public float3 Spin;
        public bool FreeFall;
        public float2 VerticalMotion;
        public float TakeoffDelta;
    }
    
    public struct MyBoxCollider
    {
        public float3 Center;
        public float3 Extent;
        // Nonzero for a hollow pipe along Z. Both radii include particle clearance.
        public float Bore;
        public bool FlowPost;
    }

    // Separate from MetalContact, which is copied by the hot collision loops.
    // Reuse the final wet contacts for sound, vapour and surface highlights.
    public struct ReactionContact
    {
        public float3 Point, Normal;
        public int Count;

        public void Add(float3 point, float3 offset)
        {
            Point += point;
            Normal += offset;
            Count++;
        }
    }

    public struct MetalContact
    {
        // One range of merged solids and one slice of the shared exposure map.
        public int FirstBox, EndBox, Offset, SecondOffset;
        public int U, V, Width, Height;
        public float3 Center, Extent;
        public bool Movable, Carried, Inert;
        public float3 SurfaceVelocity;
        public int Count, GripCount, NearbyCount;
        public float3 MassCenter, NearbyCenter;
        public int PartnerHits;
        public float3 PartnerPoint, PartnerNormal;
        // All rectangles of one metal share a frame. Keep their origin at
        // Center so the unrotated case needs no extra transforms.
        public bool Oriented;
        public quaternion Rotation;
        public float3 BroadExtent, AngularVelocity;
        public float ReleaseInset;

        public void ClearContactResults()
        {
            Count = NearbyCount = GripCount = PartnerHits = 0;
            PartnerPoint = PartnerNormal = NearbyCenter = float3.zero;
        }

        public float3 ToFrame(float3 p) => Center + math.rotate(math.conjugate(Rotation), p - Center);
        public float3 ToWorld(float3 p) => Center + math.rotate(Rotation, p - Center);

        // Closest point on the actual remaining metal, excluding the particle
        // clearance. The first padded rectangle can be across a tooth gap.
        public bool ClosestFace(NativeArray<MyBoxCollider> boxes, float3 p, float limitSq, out float3 offset)
        {
            offset = float3.zero;
            bool found = false;
            for (int b = FirstBox; b < EndBox; b++)
            {
                var box = boxes[b];
                float3 local = p - box.Center;
                float3 d = local - math.clamp(local, 1f - box.Extent, box.Extent - 1f);
                float r2 = math.lengthsq(d);
                if (r2 >= limitSq) continue;
                offset = d;
                limitSq = r2;
                found = true;
            }
            return found;
        }
        public float3 WorldExtent(float3 size)
        {
            var axes = new float3x3(Rotation);
            return math.abs(axes.c0)*size.x + math.abs(axes.c1)*size.y + math.abs(axes.c2)*size.z;
        }

        public MyBoxCollider WorldBounds(MyBoxCollider box)
        {
            if (Oriented)
            {
                box.Center = ToWorld(box.Center);
                box.Extent = WorldExtent(box.Extent);
            }
            return box;
        }
    }

    public static class PBF_Utils
    {
        public const int Width = 16;
        public const int Num = Width * Width * Width / 2;
        public const int BubblesCount = 2048;
        public const float PredictStep = 0.02f;
        public const float DeltaTime = 0.02f;
        public const float TargetDensity = 1.5f;
        public const int GridSize = 4 * 4 * 4;
        public const int GridNum = 768;
        // Particles with fewer neighbours than this get a droplet in the surface reconstruction
        public const int DropletNeighbours = 3;

        public const float h = 1.0f;
        public const float h2 = h * h;
        public const float CellSize = 0.5f * h;
        public const float Mass = 1.0f;
        public const float Scale = 0.1f;
        public const float InvScale = 10f;
    
        public struct Int2Comparer : IComparer<int2>
        {
            public int Compare(int2 lhs, int2 rhs) => lhs.x - rhs.x;
        }
        public struct BlockComparer : IComparer<int4>
        {
            public int Compare(int4 lhs, int4 rhs) => lhs.w - rhs.w;
        }

        public const int CellTableCap = 64;

        public static int3 GetCoord(float3 pos)
        {
            return (int3)math.floor(pos / h);
        }

        /// <summary>
        /// Slot of a cell in the dense table. The table is a spatial hash with period cellDims: a
        /// cell outside the window wraps onto a slot another cell may already own. Every caller
        /// filters the candidates it gets back by distance, so an aliased candidate only costs a
        /// little work. Dropping the cell instead - which is what this used to do - left every
        /// particle without neighbours the moment one outlier stretched the window past
        /// CellTableCap, and the whole slime fell apart into one blob per cell.
        /// </summary>
        public static int CellTableIndex(int3 cell, int3 cellMin, int3 cellDims)
        {
            // The bounds job rounds each dimension up to a power of two.
            // This also wraps negative neighbours without a second modulo.
            int3 local = (cell - cellMin) & (cellDims - 1);
            return local.x + cellDims.x * (local.y + cellDims.y * local.z);
        }

        public static int2 GetCellRange(int3 cell, int3 cellMin, int3 cellDims, NativeArray<int2> cellTable)
        {
            return cellTable[CellTableIndex(cell, cellMin, cellDims)];
        }
    
        private const float KernelPoly6 = 315 / (64 * math.PI * h2 * h2 * h2 * h2 * h);

        public static float SmoothingKernelPoly6(float r2)
        {
            if (r2 < h2)
            {
                float v = h2 - r2;
                return v * v * v * KernelPoly6;
            }
            return 0;
        }
    
        public static float SmoothingKernelPoly6(float dst, float radius)
        {
            if (dst < radius)
            {
                float scale = 315 / (64 * math.PI * math.pow(radius, 9));
                float v = radius * radius - dst * dst;
                return v * v * v * scale;
            }
            return 0;
        }
    
        private const float Spiky3 = 15 / (h2*h2*h2 * math.PI);
        public static float DerivativeSpikyPow3(float r)
        {
            if (r <= h)
            {
                float v = h - r;
                return -v * v * 3 * Spiky3;
            }
            return 0;
        }
        public static float DerivativeSpikyPow3(float dst, float radius)
        {
            if (dst <= radius)
            {
                float scale = 45 / (math.pow(radius, 6) * math.PI);
                float v = radius - dst;
                return -v * v * scale;
            }
            return 0;
        }
        public static float SpikyKernelPow3(float r)
        {
            if (r < h)
            {
                float v = h - r;
                return v * v * v * Spiky3;
            }
            return 0;
        }
        private static float SpikyKernelPow3(float dst, float radius)
        {
            if (dst < radius)
            {
                float scale = 15 / (math.PI * math.pow(radius, 6));
                float v = radius - dst;
                return v * v * v * scale;
            }
            return 0;
        }
    }

    public static class Simulation_PBF
    {
        // Collect contacts once per fixed tick, independent of solver substeps. Positions and
        // distances here use PBF units. Each particle can wet a given piece only once.
        [BurstCompile]
        public struct MetalContactJob : IJob
        {
            [ReadOnly] public NativeArray<MyBoxCollider> Boxes;
            [ReadOnly] public NativeArray<Particle> Ps;
            [ReadOnly] public NativeArray<float3> FilmContacts;
            public NativeArray<MetalContact> Contacts;
            public NativeArray<float> Exposure;
            [WriteOnly] public NativeArray<ReactionContact> WetContacts;
            public int ControlledComponent;
            public int PartnerComponent;
            public int CarrierIndexPlusOne;

            public void Execute()
            {
                for (int j = 0; j < Exposure.Length; j++) Exposure[j] = 0f;
                for (int i = 0; i < Contacts.Length; i++)
                {
                    var contact = Contacts[i];
                    if (contact.FirstBox == contact.EndBox) continue;
                    contact.ClearContactResults();
                    ReactionContact first = default, second = default;
                    float3 reach = contact.Oriented ? contact.BroadExtent : contact.Extent + 1.15f;
                    for (int j = 0; j < Ps.Length; j++)
                    {
                        float3 p = Ps[j].Position;
                        float3 relative = p - contact.Center;
                        // Detached puddles still corrode the metal, but must not tug it
                        // away from the moving blob or keep it suspended after release.
                        bool grip = contact.Movable && ControlledComponent >= 0 && Ps[j].ID == ControlledComponent;
                        if (grip && math.distancesq(p, contact.MassCenter) < 8f * 8f)
                        {
                            contact.NearbyCount++;
                            contact.NearbyCenter += p;
                        }
                        if (math.any(math.abs(relative) > reach)) continue;
                        if (contact.Oriented) p = contact.ToFrame(p);

                        if (i + 1 == CarrierIndexPlusOne && Ps[j].ID == PartnerComponent)
                        {
                            // The 10 cm dry collision envelope is useful for
                            // boarding, but cannot keep an eroded gap wet.
                            float3 point = FilmContacts[j];
                            float3 offset = p - point;
                            if (Ps[j].PeelTicks == 0 && math.lengthsq(offset) < .55f * .55f)
                            {
                                Wet(contact, point - contact.Center, Ps[j].Body);
                                if (Ps[j].Body == 0) first.Add(point, offset);
                                else second.Add(point, offset);
                                contact.Count++;
                                contact.PartnerHits++;
                                contact.PartnerPoint += point;
                                contact.PartnerNormal += offset;
                            }
                            continue;
                        }

                        for (int b = contact.FirstBox; b < contact.EndBox; b++)
                        {
                            // The solver pushes particle centres one radius outside the solid.
                            MyBoxCollider box = Boxes[b];
                            if (math.any(math.abs(p - box.Center) > box.Extent + 0.15f)) continue;
                            float3 hit = box.Center + math.clamp(p - box.Center, 1f - box.Extent, box.Extent - 1f);
                            // The wider free-flight clearance must not briefly
                            // restart corrosion as a wet patch leaves the plate.
                            if ((Ps[j].PeelTicks > 0 || Ps[j].Wetness > 0) &&
                                math.distancesq(p, hit) >= .55f * .55f) continue;
                            Wet(contact, hit - contact.Center, Ps[j].Body);
                            if (Ps[j].Body == 0) first.Add(hit, p - hit);
                            else second.Add(hit, p - hit);
                            contact.Count++;
                            if (grip) contact.GripCount++;
                            if (PartnerComponent >= 0 && Ps[j].ID == PartnerComponent && Ps[j].PeelTicks == 0)
                            {
                                contact.PartnerHits++;
                                contact.PartnerPoint += hit;
                                contact.PartnerNormal += p - hit;
                            }
                            break;
                        }
                    }
                    if (contact.NearbyCount > 0)
                        contact.NearbyCenter *= PBF_Utils.Scale / contact.NearbyCount;
                    if (WetContacts.IsCreated)
                    {
                        WetContacts[i * 2] = first;
                        WetContacts[i * 2 + 1] = second;
                    }
                    Contacts[i] = contact;
                }
            }

            private void Wet(MetalContact c, float3 delta, int body)
            {
                if (c.Inert) return;
                int start = body == 1 ? c.SecondOffset : c.Offset;
                const float radius = 2.1f;
                float2 size = 2f * new float2(c.Extent[c.U], c.Extent[c.V]);
                int2 dims = new int2(c.Width, c.Height);
                float2 cell = size / dims;
                float2 hit = new float2(delta[c.U], delta[c.V]) + 0.5f * size;
                int2 low = math.max(0, (int2)((hit - radius) / cell));
                int2 high = math.min(dims - 1, (int2)((hit + radius) / cell));
                for (int y = low.y; y <= high.y; y++)
                for (int x = low.x; x <= high.x; x++)
                {
                    float2 d = (new float2(x, y) + 0.5f) * cell - hit;
                    // Large authoring boxes can reach the grid resolution cap.
                    d = math.max(math.abs(d) - math.max(cell * 0.5f - 0.35f, 0f), 0f);
                    float weight = math.saturate(1f - math.lengthsq(d) / (radius * radius));
                    Exposure[start + y * c.Width + x] += weight;
                }
            }
        }

        [BurstCompile]
        public struct CalcCellBoundsJob : IJob
        {
            [ReadOnly] public NativeArray<Particle> Ps;

            // [0] = min occupied cell coord, [1] = table dims per axis (span clamped to CellTableCap)
            [WriteOnly] public NativeArray<int3> CellBounds;

            public void Execute()
            {
                int3 min = math.int3(int.MaxValue);
                int3 max = math.int3(int.MinValue);
                for (int i = 0; i < Ps.Length; ++i)
                {
                    float3 pos = Ps[i].Position;
                    // A non-finite position floors to int.MinValue and would poison the bounds
                    if (!math.all(math.isfinite(pos))) continue;

                    int3 coord = PBF_Utils.GetCoord(pos);
                    min = math.min(min, coord);
                    max = math.max(max, coord);
                }

                CellBounds[0] = min;
                // Reserve distinct slots for all three offsets even in a flat puddle.
                CellBounds[1] = math.ceilpow2(math.clamp(max - min + 1, 4, PBF_Utils.CellTableCap));
            }
        }

        // Counting sort by wrapped slot. Even an empty cell gets an insertion
        // point, so a run of consecutive cells can be traversed as one range.
        [BurstCompile]
        public unsafe struct BuildCellTableJob : IJob
        {
            [ReadOnly] public NativeArray<int3> CellBounds;
            [ReadOnly] public NativeArray<Particle> PsRaw, PsNew;
            public NativeArray<int2> CellTable, Hashes;
            [WriteOnly] public NativeArray<float3> PosOld, PosPredict;
            [WriteOnly] public NativeArray<int> IdOut;

            public void Execute()
            {
                int3 min = CellBounds[0], dims = CellBounds[1];
                int count = dims.x * dims.y * dims.z;
                UnsafeUtility.MemClear(CellTable.GetUnsafePtr(), count * sizeof(int2));
                for (int i = 0; i < PsNew.Length; ++i)
                {
                    int slot = PBF_Utils.CellTableIndex(PBF_Utils.GetCoord(PsNew[i].Position), min, dims);
                    int rank = CellTable[slot].y;
                    Hashes[i] = new int2(slot, rank);
                    CellTable[slot] = new int2(0, rank + 1);
                }
                int start = 0;
                for (int slot = 0; slot < count; ++slot)
                {
                    int end = start + CellTable[slot].y;
                    CellTable[slot] = new int2(start, end);
                    start = end;
                }
                // Carry the full packed ID, prior position and prediction together.
                for (int i = 0; i < PsNew.Length; ++i)
                {
                    int2 hash = Hashes[i];
                    int dst = CellTable[hash.x].x + hash.y;
                    PosPredict[dst] = PsNew[i].Position;
                    PosOld[dst] = PsRaw[i].Position;
                    IdOut[dst] = PsRaw[i].PackedID;
                }
            }
        }

        [BurstCompile]
        public struct ApplyForceJob : IJobParallelFor
        {
            [ReadOnly] public NativeList<ParticleController> Controllers;
            [ReadOnly] public NativeArray<Particle> Ps;
            [WriteOnly] public NativeArray<Particle> PsNew;
            [ReadOnly] public NativeArray<float3> Velocity;
            public float Gravity;
            public float AirGravity;
            public int Substep;

            public void Execute(int i)
            {
                Particle p = Ps[i];

                bool hasController = p.PeelTicks == 0 && (uint)p.ID < (uint)Controllers.Length;
                ParticleController cl = hasController ? Controllers[p.ID] : default;
                float3 velocity = Velocity[i] * .99f;
                velocity.y += Gravity * PBF_Utils.DeltaTime;
                if (hasController && cl.Adhered)
                {
                    // No steering-sphere lift or radial control force in a film.
                    // Viscosity transmits the wall motion into the outer layers.
                    float3 fromCenter = p.Position - cl.Center;
                    float3 flow = cl.Velocity + math.cross(cl.Spin, fromCenter);
                    // A freshly arrived or peeling particle can slide. Only
                    // wetted particles entrain the rest via neighbour viscosity.
                    velocity = math.lerp(velocity, flow, cl.ReturnDrive * p.Wetness);
                    float stretch = math.saturate((math.length(fromCenter) - cl.Radius) * .65f);
                    velocity -= fromCenter * ((.006f + .12f * stretch) * (.3f + .7f * p.Wetness));
                }
                else if (hasController)
                {
                    // The lift is capped: a gather controller reaches across the whole scene, and
                    // 5% of that radius would put the target hundreds of units up in the sky.
                    float3 toCenter = cl.Center + new float3(0, math.min(cl.Radius * 0.05f, 1f), 0) - p.Position;
                    float len = math.length(toCenter);

                    if (len < cl.Radius || cl.TailPull > 0f)
                    {
                        float3 inward = math.normalizesafe(toCenter);
                        float pull = cl.Concentration;
                        if (cl.FreeFall) pull *= .86f;
                        if (cl.TailPull > 0f)
                        {
                            // Keep stretching through a slit even when the steering sphere
                            // has crossed it. Damp separation, never the slide along a wall.
                            float stretch = math.smoothstep(.78f, 1.24f, len / cl.Radius);
                            pull *= math.lerp(1f, cl.TailPull, stretch);
                            float outward = math.max(0f, math.dot(cl.Velocity - velocity, inward));
                            velocity += inward * (outward * stretch * cl.TailPull * .12f);
                        }
                        velocity = math.lerp(velocity, cl.Velocity,
                            (1f - math.saturate(len * .1f)) * pull * .002f);
                        velocity += pull * PBF_Utils.DeltaTime * math.min(1, len) * inward;
                    }
                    // Advect a returning puddle as a whole. Leave gravity, obstacle
                    // projection and pressure in control of its height and shape.
                    if (cl.ReturnDrive > 0f)
                        velocity.xz = math.lerp(velocity.xz, cl.Velocity.xz, cl.ReturnDrive);
                }

                if (!hasController || cl.FreeFall)
                {
                    // Advance the whole blob ballistically. Spring and damp only
                    // the motion relative to that trajectory, preserving its mean.
                    const float dt = PBF_Utils.DeltaTime;
                    float vy = Velocity[i].y + (Substep == 0 ? cl.TakeoffDelta : 0f);
                    float t = Substep * dt;
                    float rise = cl.VerticalMotion.y + cl.TakeoffDelta;
                    float height = cl.VerticalMotion.x + t * (rise + .5f * AirGravity * (t + dt));
                    float restoring = (height - p.Position.y) * (cl.Concentration * .2f * dt);
                    float damping = (rise + t * AirGravity - vy) * (hasController ? .085f : 0f);
                    velocity.y = vy + AirGravity * dt + restoring + damping;
                }

                // A controller built from a component that still held a bad particle would otherwise
                // hand NaN to every particle it touches.
                if (!math.all(math.isfinite(velocity)))
                    velocity = float3.zero;

                p.Position += velocity * PBF_Utils.PredictStep;
                PsNew[i] = p;
            }
        }

        // All three kernels use the same predicted positions throughout a substep.
        // Preserve the wrapped stencil order for both sums. Pressure uses a subset
        // of the wider viscosity candidates, even after contact projection.
        public struct PredictedNeighbours
        {
            public const float ReachSq = 1.55f * 1.55f * PBF_Utils.h2;
            public FixedList128Bytes<ushort> Indices;
            public ulong PressureMask;

            // 63 indices fit, so bit 63 can only be set by overflow. In that case
            // both consumers scan the original stencil without a neighbour limit.
            public bool Overflowed => PressureMask == ulong.MaxValue;

            public void Record(int j, float r2)
            {
                if (r2 > ReachSq) return;
                if (Indices.Length == Indices.Capacity || j > ushort.MaxValue)
                {
                    PressureMask = ulong.MaxValue;
                    return;
                }
                if (r2 < PBF_Utils.h2) PressureMask |= 1UL << Indices.Length;
                Indices.Add((ushort)j);
            }
        }

        [BurstCompile]
        public struct ComputeLambdaJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> PosPredict;
            [ReadOnly] public NativeArray<int2> CellTable;
            // read inside Execute: filled by CalcCellBoundsJob earlier in the same job chain
            [ReadOnly] public NativeArray<int3> CellBounds;
            [WriteOnly] public NativeArray<float> Lambda;
            [WriteOnly] public NativeArray<PredictedNeighbours> Neighbours;

            public void Execute(int i)
            {
                float3 pos = PosPredict[i];
                int3 coord = PBF_Utils.GetCoord(pos);
                int3 cellMin = CellBounds[0];
                int3 cellDims = CellBounds[1];
                float rho = 0.0f;
                float3 grad_i = float3.zero;
                float sigmaGrad = 0.0f;
                PredictedNeighbours neighbours = default;
                int x = (coord.x - cellMin.x) & (cellDims.x - 1);
                // Merge the three x cells on interior rows. Across a wrap, visit
                // all three separately to keep the original summation order.
                int stride = x > 0 && x < cellDims.x - 1 ? 3 : 1;
                for (int dz = -1; dz <= 1; ++dz)
                for (int dy = -1; dy <= 1; ++dy)
                for (int dx = -1; dx <= 1; dx += stride)
                {
                    int slot = PBF_Utils.CellTableIndex(coord + math.int3(dx, dy, dz), cellMin, cellDims);
                    int end = CellTable[slot + stride - 1].y;
                    for (int j = CellTable[slot].x; j < end; j++)
                    {
                        if (i == j)
                            continue;

                        float3 dir = pos - PosPredict[j];
                        float r2 = math.lengthsq(dir);
                        neighbours.Record(j, r2);
                        if (r2 > PBF_Utils.h2) continue;

                        float r = math.sqrt(r2);
                        rho += PBF_Utils.SmoothingKernelPoly6(r2) / PBF_Utils.TargetDensity;
                        // Two particles predicted to the same spot give a zero direction, and
                        // math.normalize(0) is NaN. One NaN lambda is enough to take the whole
                        // surface down, because it spreads through every neighbour loop.
                        float3 grad_j = PBF_Utils.DerivativeSpikyPow3(r) / PBF_Utils.TargetDensity * math.normalizesafe(dir);
                        sigmaGrad += math.lengthsq(grad_j);
                        grad_i += grad_j;
                    }
                }

                sigmaGrad += math.dot(grad_i, grad_i);
                float c = math.max(-0.2f, rho / PBF_Utils.TargetDensity - 1.0f);
                float lambda = -c / (sigmaGrad + 1e-5f);
                Lambda[i] = math.isfinite(lambda) ? lambda : 0f;
                Neighbours[i] = neighbours;
            }
        }

        [BurstCompile]
        public struct ComputeDeltaPosJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> PosPredict;
            [ReadOnly] public NativeArray<float> Lambda;
            [ReadOnly] public NativeArray<PredictedNeighbours> Neighbours;
            [ReadOnly] public NativeArray<int2> CellTable;
            // read inside Execute: filled by CalcCellBoundsJob earlier in the same job chain
            [ReadOnly] public NativeArray<int3> CellBounds;
            [WriteOnly] public NativeArray<Particle> PsNew;
            // Component id carried through the counting sort. Writing 0 here used to make every
            // particle read Controllers[0] in ApplyForceJob, so the pull towards the blob - and the
            // player velocity with it - was anchored on whichever component happened to be id 0.
            [ReadOnly] public NativeArray<int> Id;
            private const float TensileDq = 0.25f * PBF_Utils.h;
            private const float TensileK = 0.1f;
            // private const int TensileN = 4;

            public void Execute(int i)
            {
                float3 position = PosPredict[i];
                float3 dp = float3.zero;
                float W_dp = PBF_Utils.SmoothingKernelPoly6(TensileDq * TensileDq);

                float lambda = Lambda[i];
                var neighbours = Neighbours[i];
                if (!neighbours.Overflowed)
                {
                    for (ulong mask = neighbours.PressureMask; mask != 0; mask &= mask - 1)
                    {
                        int j = neighbours.Indices[math.tzcnt(mask)];
                        float3 dir = position - PosPredict[j];
                        dp += Correction(dir, math.dot(dir, dir), lambda + Lambda[j], W_dp);
                    }
                }
                else
                {
                    int3 coord = PBF_Utils.GetCoord(position);
                    int3 cellMin = CellBounds[0];
                    int3 cellDims = CellBounds[1];
                    for (int dz = -1; dz <= 1; ++dz)
                    for (int dy = -1; dy <= 1; ++dy)
                    for (int dx = -1; dx <= 1; ++dx)
                    {
                        int2 range = PBF_Utils.GetCellRange(coord + math.int3(dx, dy, dz), cellMin, cellDims, CellTable);
                        for (int j = range.x; j < range.y; j++)
                        {
                            if (i == j) continue;
                            float3 dir = position - PosPredict[j];
                            float r2 = math.dot(dir, dir);
                            if (r2 >= PBF_Utils.h2) continue;
                            dp += Correction(dir, r2, lambda + Lambda[j], W_dp);
                        }
                    }
                }

                dp /= PBF_Utils.TargetDensity;

                PsNew[i] = new Particle
                {
                    Position = position - dp,
                    PackedID = Id[i],
                };
            }

            private static float3 Correction(float3 dir, float r2, float lambdaSum, float referenceWeight)
            {
                // Coincident particles give a zero direction; normalizesafe keeps that finite.
                float3 spiky = PBF_Utils.SpikyKernelPow3(math.sqrt(r2)) * math.normalizesafe(dir);
                float corr = PBF_Utils.SmoothingKernelPoly6(r2) / referenceWeight;
                float tensile = -TensileK * corr * corr * corr * corr;
                return (lambdaSum + tensile) * spiky;
            }
        }

        [BurstCompile]
        public struct UpdateJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<MyBoxCollider> Colliders;
            [ReadOnly] public NativeArray<MetalContact> Metals;
            public int StaticBoxCount;
            [ReadOnly] public NativeArray<MyBoxCollider> NearbyStatics;
            public float3 WindowCenter, WindowExtent;
            public int ControlledComponent;
            public int PassengerComponent, CarrierIndexPlusOne;
            public float3 FilmNormal;
            public float FilmPlane;
            [WriteOnly] public NativeArray<float3> FilmContacts;
            public bool RecordFilm;
            public int LeavingComponent;
            public float SurfaceSpeedScale;
            [WriteOnly] public NativeArray<byte> Support;
            // Keep the particle centre just outside the metal. A full smoothing
            // radius of empty space leaves a visible trench in the reconstructed skin.
            private const float WetSkin = .2f;
            [ReadOnly] public NativeArray<float3> PosOld;
            [WriteOnly] public NativeArray<float3> Velocity;
            public NativeArray<Particle> Ps;

            public void Execute(int i)
            {
                Particle p = Ps[i];
                bool peeling = p.PeelTicks > 0;
                bool inFilm = CarrierIndexPlusOne > 0 && p.ID == PassengerComponent && p.ID >= 0 && !peeling;
                if (RecordFilm && !inFilm)
                {
                    // A cooldown may expire in this substep. Never reuse the
                    // previous occupant's projected face after the spatial sort.
                    if (peeling && CarrierIndexPlusOne > 0 && p.ID == PassengerComponent)
                        FilmContacts[i] = new float3(float.MaxValue);
                    if (peeling) p.PeelTicks--;
                    if (p.Wetness > 0) p.Wetness = math.max(0, p.Wetness - .12f);
                }

                // float3 relativePos = p.Position - BoundsCenter;
                // float3 toBoundary = math.abs(relativePos);
                // float3 sign = math.sign(relativePos);
                // relativePos = math.select(relativePos, sign * BoundsExtent, toBoundary > BoundsExtent);
                // p.Position = relativePos + BoundsCenter;
                float3 beforeProjection = p.Position;
                p.Position.y = math.max(1f, p.Position.y);
                if (StaticBoxCount > 8 && math.all(math.abs(p.Position - WindowCenter) <= WindowExtent))
                    ResolveBoxes(ref p, NearbyStatics, 0, NearbyStatics.Length);
                else
                    ResolveBoxes(ref p, Colliders, 0, StaticBoxCount);
                int held = -1;
                float3 nearest = new float3(1f, 0f, 0f);
                for (int m = 0; m < Metals.Length; m++)
                {
                    var metal = Metals[m];
                    bool riding = inFilm && m + 1 == CarrierIndexPlusOne;
                    // Every remaining rectangle lies in the original padded box.
                    // Test the current position because an earlier solid may have moved it.
                    if (!riding && (metal.Oriented || metal.EndBox - metal.FirstBox > 1) &&
                        math.any(math.abs(p.Position - metal.Center) >
                            (metal.Oriented ? metal.BroadExtent : metal.Extent + 1.001f))) continue;
                    float3 previous = p.Position;
                    if (metal.Oriented) p.Position = metal.ToFrame(previous);
                    float3 input = p.Position;
                    ResolveBoxes(ref p, Colliders, metal.FirstBox, metal.EndBox,
                        metal.Carried || riding ? 1f - WetSkin :
                        peeling ? .8f * math.saturate(p.PeelTicks * .12f) :
                        p.ID == LeavingComponent ? metal.ReleaseInset : 0f);
                    float3 projected = p.Position;
                    if (metal.Oriented)
                        p.Position = math.any(input != projected) ? metal.ToWorld(projected) : previous;
                    if (!riding && (!metal.Carried || p.ID < 0 || p.ID != ControlledComponent)) continue;

                    // Only the closest real face contributes. A perforated object
                    // can have many overlapping padded boxes around a single seam.
                    float reachSq = riding ? 5f * 5f : math.lengthsq(nearest);
                    bool found = metal.ClosestFace(Colliders, projected, reachSq, out var delta);
                    // Corrosion runs on the same particle order after the last
                    // substep. Reuse the projection instead of scanning twice.
                    if (riding && RecordFilm)
                        FilmContacts[i] = found ? projected - delta : new float3(float.MaxValue);
                    if (found)
                    {
                        nearest = metal.Oriented ? math.rotate(metal.Rotation, delta) : delta;
                        held = m;
                    }
                }
                // Includes elevated platforms, metal fragments and the inside of pipes.
                if (Support.IsCreated)
                {
                    float3 correction = p.Position - beforeProjection;
                    bool upward = correction.y > .0001f && correction.y * correction.y >= math.lengthsq(correction.xz);
                    Support[i] = (byte)(p.Position.y <= 1.001f || upward ? 1 : 0);
                }
                float3 vel = (p.Position - PosOld[i]) / PBF_Utils.DeltaTime;
                if (held >= 0)
                {
                    // Damp sliding and separation relative to the moving metal.
                    // The short-range spring acts on velocity, never displacing a
                    // particle through another solid or pinning it to a lost grip.
                    float gap = math.length(nearest);
                    float3 normal = math.normalizesafe(nearest);
                    float wet = math.saturate((1f - gap) / (1f - WetSkin));
                    var support = Metals[held];
                    float3 speed = support.SurfaceVelocity;
                    if (support.Oriented) speed += math.cross(support.AngularVelocity, p.Position - support.Center);
                    float3 relative = vel - speed * SurfaceSpeedScale;
                    float separating = math.max(0f, math.dot(relative, normal));
                    if (inFilm && held + 1 == CarrierIndexPlusOne)
                    {
                        // Wetting pressure acts towards the closest solid face.
                        // Leave tangential motion free to spread around edges;
                        // the innermost layer drags against the moving wall.
                        float thickness = math.max(0f, gap - WetSkin);
                        float facing = math.saturate(math.dot(normal, FilmNormal));
                        float grip = p.Wetness;
                        float press = math.min(2.35f, thickness * 1.8f) * math.lerp(.42f, 1.24f, grip);
                        // Let the meniscus curl over a lip without drawing the
                        // entire sheet through the hole onto the opposite side.
                        float depth = FilmPlane - math.dot(p.Position, FilmNormal);
                        float rim = math.saturate((depth + .25f) * 1.5f);
                        vel += FilmNormal * (rim * 1.15f);
                        vel -= wet * (.13f + .33f * grip) * relative +
                            (press * math.lerp(.45f, 1f, facing) + .35f * grip * separating) * normal;
                    }
                    else
                    {
                        float pull = 2.5f * math.max(0f, gap - WetSkin);
                        vel -= wet * (.14f * relative + (pull + .34f * separating) * normal);
                    }
                }
                // NaN is sticky: a particle that goes non-finite stays non-finite and poisons every
                // neighbour loop it takes part in, which is how a single bad particle empties the
                // whole surface. Put it back where it was and drop its velocity instead.
                if (!math.all(math.isfinite(p.Position)) || !math.all(math.isfinite(vel)))
                {
                    float3 fallback = PosOld[i];
                    if (!math.all(math.isfinite(fallback)))
                        fallback = new float3(0f, 1f, 0f);
                    p.Position = fallback;
                    Velocity[i] = float3.zero;
                    Ps[i] = p;
                    return;
                }

                // Keep the splash limit for horizontal motion, but allow a fall
                // to traverse up to one simulation cell per substep.
                float down = math.min(0f, vel.y + 30f);
                vel.y -= down;
                vel = math.min(30, math.length(vel)) * math.normalizesafe(vel);
                vel.y = math.max(-PBF_Utils.h / PBF_Utils.PredictStep, vel.y + down);
                Velocity[i] = vel;
                Ps[i] = p;
            }

            private void ResolveBoxes(ref Particle p, NativeArray<MyBoxCollider> boxes, int first, int end, float inset = 0f)
            {
                for (int c = first; c < end; c++)
                {
                    MyBoxCollider box = boxes[c];
                    box.Extent -= inset;
                    float3 dir = p.Position - box.Center;
                    float3 vec = math.abs(dir);
                    if (!math.all(vec < box.Extent)) continue;
                    float3 remain = box.Extent - vec;
                    if (box.Bore > 0f)
                    {
                        float radius = math.length(dir.xy);
                        float inner = radius - box.Bore, outer = box.Extent.x - radius;
                        if (inner <= 0f || outer <= 0f) continue;
                        // Chamfer the mouth so that forward pressure also slides a
                        // droplet into the opening, instead of catching on a corner.
                        const float bevel = .55f;
                        if (inner < bevel && remain.z < bevel)
                        {
                            float push = .5f * math.max(0f, inner + remain.z - bevel);
                            p.Position.xy -= dir.xy * (push / radius);
                            p.Position.z += math.sign(dir.z) * push;
                        }
                        else if (remain.z < math.min(inner, outer))
                            p.Position.z = box.Center.z + math.sign(dir.z) * box.Extent.z;
                        else
                        {
                            p.Position.xy = box.Center.xy + dir.xy * ((inner < outer ? box.Bore : box.Extent.x) / radius);
                            p.Position.y = math.max(1f, p.Position.y);
                        }
                        continue;
                    }
                    bool pushX = remain.x <= remain.y && remain.x <= remain.z;
                    bool pushY = !pushX && remain.y <= remain.z;
                    bool3 pushAxis = new bool3(pushX, pushY, !pushX && !pushY);
                    float3 side = math.select(new float3(-1f), new float3(1f), dir >= 0f);
                    // Redirect pressure on a post's flat face toward its nearest
                    // side. Once clear of the face, normal cohesion closes the wake.
                    if (box.FlowPost && !pushY && p.ID == ControlledComponent)
                    {
                        if (pushX) p.Position.z += side.z * math.min(remain.x, .16f);
                        else p.Position.x += side.x * math.min(remain.z, .16f);
                    }
                    p.Position = math.select(p.Position, box.Center + side * box.Extent, pushAxis);
                }
            }
        }

        [BurstCompile]
        public struct ApplyViscosityJob : IJobParallelFor
        {
            private const float RestLength = .76f * PBF_Utils.h;
            private const float BreakLength = 1.28f * PBF_Utils.h;
            private const float BreakSpeed = 4.5f; // world units per second
            private const float Damping = .58f;
            [ReadOnly] public NativeArray<Particle> Ps;
            [ReadOnly] public NativeArray<float3> PosPredict;
            [ReadOnly] public NativeArray<float3> VelocityR;
            [ReadOnly] public NativeArray<PredictedNeighbours> Neighbours;
            [ReadOnly] public NativeArray<int2> CellTable;
            // read inside Execute: filled by CalcCellBoundsJob earlier in the same job chain
            [ReadOnly] public NativeArray<int3> CellBounds;
            [WriteOnly] public NativeArray<float3> VelocityW;
            public float ViscosityStrength;
            public float Cohesion;
            public float SpeedToWorld;

            private struct Forces
            {
                public float3 Viscosity, Tension;
                public float Weight, Links;
            }

            public void Execute(int i)
            {
                float3 pos = PosPredict[i];
                Forces sum = default;
                float3 here = Ps[i].Position;
                // Keep internal cohesion within a newly detached drop without
                // letting the film immediately pull those particles back in.
                bool leaving = Ps[i].PeelTicks > 0;
                float3 vel = VelocityR[i];
                var neighbours = Neighbours[i];
                if (!neighbours.Overflowed)
                {
                    for (int n = 0; n < neighbours.Indices.Length; n++)
                    {
                        int j = neighbours.Indices[n];
                        // The outer shell has zero viscosity weight. Only a
                        // projected cohesion link can contribute for those pairs.
                        float r2 = (neighbours.PressureMask & (1UL << n)) != 0
                            ? math.lengthsq(pos - PosPredict[j]) : PBF_Utils.h2;
                        Accumulate(j, r2, here, vel, leaving, ref sum);
                    }
                }
                else
                {
                    int3 coord = PBF_Utils.GetCoord(pos);
                    int3 cellMin = CellBounds[0];
                    int3 cellDims = CellBounds[1];
                    for (int dz = -1; dz <= 1; ++dz)
                    for (int dy = -1; dy <= 1; ++dy)
                    for (int dx = -1; dx <= 1; ++dx)
                    {
                        int2 range = PBF_Utils.GetCellRange(coord + math.int3(dx, dy, dz), cellMin, cellDims, CellTable);
                        for (int j = range.x; j < range.y; j++)
                        {
                            if (i == j) continue;
                            float r2 = math.lengthsq(pos - PosPredict[j]);
                            if (r2 > PredictedNeighbours.ReachSq) continue;
                            Accumulate(j, r2, here, vel, leaving, ref sum);
                        }
                    }
                }

                // Crowded particles at a bottleneck must not extrapolate past the
                // neighbourhood velocity and eject droplets on the next substep.
                float mix = ViscosityStrength * PBF_Utils.DeltaTime / PBF_Utils.TargetDensity;
                float blend = math.min(mix * sum.Weight, .85f);
                float3 viscous = sum.Viscosity * (blend / math.max(1e-5f, sum.Weight));
                // Reserve part of the velocity budget for viscosity in dense plugs.
                float gain = math.min(Cohesion, (.92f - blend) / Damping);
                VelocityW[i] = vel + viscous + sum.Tension * (gain / math.max(2f, sum.Links));
            }

            private void Accumulate(int j, float r2, float3 here, float3 vel, bool leaving, ref Forces sum)
            {
                if (leaving && Ps[j].PeelTicks == 0) return;
                float3 delta = Ps[j].Position - here;
                float d2 = math.lengthsq(delta);
                bool linked = d2 >= .001f && d2 < BreakLength * BreakLength;
                if (!linked && r2 >= PBF_Utils.h2) return;
                float3 relative = VelocityR[j] - vel;
                float w = PBF_Utils.SmoothingKernelPoly6(r2);
                sum.Viscosity += relative * w;
                sum.Weight += w;

                // Re-form local links after contact projection. Only pull
                // along the line of separation so neighbours can slide.
                if (!linked) return;
                float inv = math.rsqrt(d2);
                float d = d2 * inv;
                float3 axis = delta * inv;
                float separating = math.max(0f, math.dot(relative, axis));
                float bond = math.saturate((BreakLength - d) / .30f)
                           * math.saturate((BreakSpeed - separating * SpeedToWorld) / 2f);
                float pull = 9f * math.max(0f, d - RestLength) + Damping * separating;
                sum.Tension += axis * (pull * bond);
                sum.Links += bond;
            }
        }
    }
}

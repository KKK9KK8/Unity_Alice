#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Slime
{
    public static class SlimePhysicsCheck
    {
        [UnityEditor.MenuItem("Tools/Slime/Check slime physics")]
        public static void Run()
        {
            CheckCells();
            CheckSplit();
            quaternion a = quaternion.RotateZ(math.radians(179f)), b = quaternion.RotateZ(math.radians(-179f));
            float3 rate = Slime_PBF.AngularVelocity(a, b, .02f);
            Require(math.distance(rate, new float3(0, 0, math.radians(100f))) < .001f, "Spin crossed the quaternion seam");
            Require(math.distance(rate, -Slime_PBF.AngularVelocity(b, a, .02f)) < .001f, "Reverse spin has the wrong sign");
            float tension = Pair(1.05f, 0f).x;
            Require(tension > 0f, "Stretched neighbours did not attract");
            Require(Pair(1.05f, 3f).x > tension, "Separation was not damped");
            float3 slide = Pair(1.05f, 0f, 4f);
            Require(math.distance(slide, new float3(tension, 0f, 0f)) < 1e-5f, "Bond resisted sliding");
            Require(math.lengthsq(Pair(1.05f, 28f)) < 1e-10f, "Fast separation did not break the bond");
            Require(math.lengthsq(Pair(1.45f, 3f)) < 1e-10f, "Distant particles were linked");
            CheckFreeFall();
            CheckWetting();
            CheckAirHandoff();
            Debug.Log("Physics PASS");
        }

        private static void CheckAirHandoff()
        {
            var patch = new Effects.Component { ParticleCount = 378, SupportCount = 4 };
            Require(Slime_PBF.HasStandingSupport(patch, false) && !Slime_PBF.HasStandingSupport(patch, true),
                "Brushing a tooth must not end steering or invalidate a handoff");
            patch.SupportCount = 19;
            Require(Slime_PBF.HasStandingSupport(patch, true), "A supported passenger must be able to land");
            var descent = new Vector3(3f, -2f, -1f);
            var coast = Slime_PBF.SteerFlight(descent, Vector3.zero, .02f);
            var turn = Slime_PBF.SteerFlight(descent, Vector3.forward, .02f);
            Require(coast.x > 2.9f && coast.x < descent.x && coast.z < 0 && coast.y == descent.y,
                "Catching a descending blob must preserve its trajectory");
            Require(turn.z > coast.z && turn.z < 0 && turn.y == descent.y,
                "Air steering must turn gradually without lifting the blob");
            for (int i = 0; i < 100; i++)
                turn = Slime_PBF.SteerFlight(turn, Vector3.right, .02f);
            Require(turn.x <= 5.851f && turn.y == descent.y, "Unbounded acceleration in flight");
            Debug.Log("AIR HANDOFF PASS");
        }

        private static void CheckWetting()
        {
            // Spatial sorts carry the whole packed word. Relabelling a blob
            // (including the -1 sentinel) must preserve its wetting state.
            var p = new Particle { Body=1, Wetness=.6f, PeelTicks=85, ID=-1 };
            Require(p.Body == 1 && p.ID == -1 && p.PeelTicks == 85 &&
                    math.abs(p.Wetness - .6f) < .001f, "Component bits overlap wetting");
            p.ID = 7;
            p.Body = 0;
            Require(p.ID == 7 && p.PeelTicks == 85 && math.abs(p.Wetness - .6f) < .001f,
                "Changing chemistry erased a particle's wetting history");

            using var ps = new NativeArray<Particle>(new[]
            {
                new Particle { ID=2, Body=1, Position=new float3(9,0,-.2f) },
                new Particle { ID=2, Body=1, Position=new float3(14,0,-.2f) },
                new Particle { ID=2, Body=1, Position=new float3(14.7f,0,-.2f) },
                new Particle { ID=0, Position=new float3(15,0,-.2f) }
            }, Allocator.TempJob);
            using var hits = new NativeArray<float3>(new[]
            {
                new float3(9,0,0), new float3(14,0,0), new float3(14.7f,0,0), new float3(15,0,0)
            }, Allocator.TempJob);
            using var v = new NativeArray<float3>(4, Allocator.TempJob);
            using var result = new NativeArray<FilmSample>(1, Allocator.TempJob);
            var job = new WetFilmJob
            {
                Particles=ps, Contacts=hits, Velocity=v, Result=result,
                Radius=5, Center=ps[0].Position, Normal=new float3(0,0,-1),
                Passenger=2, SpeedToWorld=.2f, Dt=.02f, Age=1, DropBudget=5
            };
            for (int i = 0; i < 16; i++) job.Run();
            Require(ps[0].Wetness > .95f && ps[1].Wetness > .95f && ps[3].Wetness == 0,
                "Low-speed contact failed to wet only the passenger");
            var saturated = ps.ToArray();
            job.Surface.AngularVelocity = new float3(0,0,3.5f);
            var velocities = v;
            for (int i = 0; i < 3; i++)
                velocities[i] = math.cross(job.Surface.AngularVelocity, ps[i].Position) * .5f;
            for (int i = 0; i < 8 && result[0].Released == 0; i++) job.Run();
            Require(result[0].Released == 2 && ps[0].Wetness > .9f && ps[0].PeelTicks == 0 &&
                    ps[1].PeelTicks > 0 && ps[2].PeelTicks > 0 && ps[3].PeelTicks == 0 &&
                    v[1].y > 0 && v[1].z < 0 && ps[1].Body == 1, "The outer patch must shed first");
            ps.CopyFrom(saturated);
            for (int i = 0; i < v.Length; i++) velocities[i] = 0;
            job.Surface = default;
            job.Pull = math.normalizesafe(new float3(1,0,-1));
            job.DropBudget = 0;
            for (int i = 1; i <= 11; i++)
            {
                job.Recall = i * job.Dt / WetFilmJob.RecallTime;
                job.Run();
            }
            Require(ps[0].Wetness > .5f && ps[0].PeelTicks == 0 && ps[1].PeelTicks > 0 &&
                    ps[2].PeelTicks > 0 && result[0].Released == 0 && v[1].z < v[0].z,
                "Recall should peel the near edge before the centre without flinging it");
            Debug.Log("WETTING PASS");
        }

        private static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        // Start close to a negative cell boundary. The pair is already in hash order,
        // and even the distant control remains inside the same neighbour stencil.
        private static float3 Pair(float distance, float separation, float slide = 0f)
        {
            float3 a = new(-2.9f, 1f, 0f), b = a + new float3(distance, 0f, 0f);
            float3 drift = new(2f, -1f, 3f);
            using var ps = new NativeArray<Particle>(new[]
            {
                new Particle { Position = a }, new Particle { Position = b }
            }, Allocator.TempJob);
            using var predicted = new NativeArray<float3>(new[] { a, b }, Allocator.TempJob);
            using var input = new NativeArray<float3>(new[] { drift, drift + new float3(separation, slide, 0f) }, Allocator.TempJob);
            using var output = new NativeArray<float3>(2, Allocator.TempJob);
            using var bounds = new NativeArray<int3>(2, Allocator.TempJob);
            using var hashes = new NativeArray<int2>(2, Allocator.TempJob);
            new Simulation_PBF.CalcCellBoundsJob { Ps = ps, CellBounds = bounds }.Run();
            new Simulation_PBF.HashJob { Ps = ps, CellBounds = bounds, Hashes = hashes }.Run(2);
            int3 dims = bounds[1];
            using var table = new NativeArray<int2>(dims.x * dims.y * dims.z, Allocator.TempJob);
            new Simulation_PBF.BuildCellTableJob { Hashes = hashes, CellBounds = bounds, CellTable = table }.Run();
            new Simulation_PBF.ApplyViscosityJob
            {
                Ps = ps, PosPredict = predicted, CellBounds = bounds, CellTable = table,
                VelocityR = input, VelocityW = output, ViscosityStrength = 0f,
                Cohesion = 1f, SpeedToWorld = .2f
            }.Run(2);
            Require(math.distance(output[0] + output[1], input[0] + input[1]) < 1e-5f, "Pair momentum changed");
            return output[0] - input[0];
        }

        private static void CheckCells()
        {
            using var ps = new NativeArray<Particle>(new[]
            {
                new Particle { Position = new float3(-8f, -5f, -2f) },
                new Particle { Position = new float3(-8f, -4f, 2f) }
            }, Allocator.TempJob);
            using var bounds = new NativeArray<int3>(2, Allocator.TempJob);
            new Simulation_PBF.CalcCellBoundsJob { Ps = ps, CellBounds = bounds }.Run();
            int3 min = bounds[0], dims = bounds[1];
            Require(math.all(dims == new int3(4, 4, 8)), "Unexpected dimensions for a 1 x 2 x 5 span");
            var seen = new HashSet<int>();
            for (int z = -1; z <= 1; z++)
            for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            {
                int3 offset = new(x, y, z);
                int slot = PBF_Utils.CellTableIndex(min + offset, min, dims);
                int3 wrapped = (offset + dims) % dims;
                Require(slot == wrapped.x + dims.x * (wrapped.y + dims.y * wrapped.z), "Incorrect wrapped slot");
                Require(seen.Add(slot), "Neighbour visited twice in a thin grid");
            }
        }

        private static void CheckSplit()
        {
            int lastCount = 0;
            for (int i = 0; i <= 150; i++)
            {
                float fraction = ControllerTest.ChargeFraction(i * .01f);
                int count = Slime_PBF.SplitCount(PBF_Utils.Num, fraction);
                Require(count >= lastCount && count >= 410 && count <= 1536, "Charge is out of range or dropped");
                if (i == 0) Require(count == 410, "Tap should split off 20%");
                if (i == 75) Require(count == 1024, "Half-mass window missing");
                lastCount = count;
            }
            Require(lastCount == 1536, "Full charge should split off 75%");
            // Five neighbours in one blob and a stray with its own label.
            // Projection order deliberately differs from particle index.
            int[] order = { 4, 2, 0, 3, 1, 5 };
            var input = new Particle[order.Length];
            for (int i = 0; i < input.Length; i++)
                input[i] = new Particle { Position = new float3(.1f * order[i], 1f, 0), ID = i == 5 ? 1 : 0 };
            using var ps = new NativeArray<Particle>(input, Allocator.TempJob);
            using var scratch = new NativeArray<int2>(ps.Length, Allocator.TempJob);
            new Slime_PBF.DivideJob
            {
                Particles = ps, Scratch = scratch, Source = 0, Child = 2, ChildCount = 2, Direction = new float3(1,0,0)
            }.Run();
            for (int i = 0; i < ps.Length; i++)
            {
                Require(ps[i].ID == (i == 5 ? 1 : order[i] >= 3 ? 2 : 0), "Split changed the wrong particle");
                Require(math.all(ps[i].Position == input[i].Position), "Split teleported a particle");
            }

            using var components = new NativeList<Effects.Component>(Allocator.TempJob);
            using var support = new NativeArray<byte>(new byte[] { 1, 0, 0, 0, 0, 0 }, Allocator.TempJob);
            using var velocity = new NativeArray<float3>(ps.Length, Allocator.TempJob);
            using var parent = new NativeArray<int>(ps.Length, Allocator.TempJob);
            using var ids = new NativeArray<int>(ps.Length, Allocator.TempJob);
            using var cells = new NativeHashMap<int3,int>(ps.Length, Allocator.TempJob);
            var scan = new Effects.ConnectComponentParticleJob
            {
                Particles = ps, Support = support, Velocity = velocity, Components = components,
                Parent = parent, RootToId = ids, CellToParticle = cells, PreserveGroups = 3
            };
            scan.Run();
            Require(components.Length == 3 && components[0].ParticleCount == 3 &&
                components[2].ParticleCount == 2 && components[2].SupportCount == 1 &&
                components[0].SupportCount == 0, "Split labels or support leaked across groups");
            components.Clear();
            scan.PreserveGroups = 0;
            scan.Run();
            Require(components.Length == 1 && components[0].ParticleCount == ps.Length,
                "Touching particles did not reconnect after split");
        }

        private static void CheckFreeFall()
        {
            using var controllers = new NativeList<ParticleController>(Allocator.TempJob);
            controllers.Add(new ParticleController { Center = new float3(0f, 6f, 0f), Radius = 4f, Concentration = 30f,
                FreeFall = true, VerticalMotion = new float2(5f, -8f) });
            using var ps = new NativeArray<Particle>(new[]
            {
                new Particle { Position = new float3(0f, 3f, 0f) },
                new Particle { Position = new float3(0f, 7f, 0f) }
            }, Allocator.TempJob);
            using var predicted = new NativeArray<Particle>(2, Allocator.TempJob);
            using var velocity = new NativeArray<float3>(new[]
            {
                new float3(0f, -9f, 0f), new float3(0f, -7f, 0f)
            }, Allocator.TempJob);
            new Simulation_PBF.ApplyForceJob
            {
                Controllers = controllers, Ps = ps, PsNew = predicted, Velocity = velocity,
                Gravity = -5f, AirGravity = -24.525f
            }.Run(2);
            float mean = (velocity[0].y + velocity[1].y) * .5f;
            Require(math.abs(mean - (-8f - 24.525f * PBF_Utils.DeltaTime)) < 1e-5f, "Free fall was damped");
            Require(velocity[1].y - velocity[0].y < 2f, "Vertical stretch was not resisted");
        }
    }
}
#endif

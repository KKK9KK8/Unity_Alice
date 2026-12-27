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
            float tension = Pair(1.05f, 0f).x;
            Require(tension > 0f, "Stretched neighbours did not attract");
            Require(Pair(1.05f, 3f).x > tension, "Separation was not damped");
            float3 slide = Pair(1.05f, 0f, 4f);
            Require(math.distance(slide, new float3(tension, 0f, 0f)) < 1e-5f, "Bond resisted sliding");
            Require(math.lengthsq(Pair(1.05f, 28f)) < 1e-10f, "Fast separation did not break the bond");
            Require(math.lengthsq(Pair(1.45f, 3f)) < 1e-10f, "Distant particles were linked");
            CheckFreeFall();
            Debug.Log("Physics PASS");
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

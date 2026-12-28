#if UNITY_EDITOR
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
namespace Slime
{
    public static class EtchCheck
    {
        [UnityEditor.MenuItem("Tools/Slime/Check metal corrosion")]
        public static void Run()
        {
            CheckReturn();
            CheckSupport();
            CheckSectionMaterials();
            var go = new GameObject("Test plate") { hideFlags = HideFlags.DontSave };
            try { CheckPlate(go); }
            finally { Object.DestroyImmediate(go); }
        }

        private static void CheckReturn()
        {
            var field = new SlimeReturnField();
            using var boxes = new NativeList<MyBoxCollider>(Allocator.Temp);
            using var metals = new NativeList<MetalContact>(Allocator.Temp);
            metals.Add(new MetalContact { FirstBox = 0, EndBox = 2 });
            var start = new float3(-10, 1.2f, 0);
            var goal = new float3(10, 1.2f, 0);
            void Wall(float span, float gap)
            {
                // Keep the same box count so only the changed geometry invalidates the route.
                boxes.Clear();
                for (int side = -1; side <= 1; side += 2)
                    boxes.Add(new MyBoxCollider
                    {
                        Center = new float3(0, 2, side * (span + gap) * .5f),
                        Extent = new float3(1.5f, 3, (span - gap) * .5f)
                    });
                field.Update(goal, boxes, metals, 50000);
            }

            Wall(7.5f, 0);
            var bounds = new Bounds(new Vector3(0, 2, 0), new Vector3(3, 6, 15));
            var pos = start;
            for (int step = 0; step < 16 && math.any(pos != goal); step++)
            {
                if (!field.TryGetTarget(pos, out var next))
                    throw new System.Exception("Missing return route around a finite wall");
                if (bounds.IntersectRay(new Ray(pos, next - pos), out float hit) && hit <= math.distance(pos, next))
                    throw new System.Exception("Return route crossed a wall corner");
                pos = next;
            }
            if (math.any(pos != goal)) throw new System.Exception("Return route never reached the player");
            Wall(7.5f, 2);
            if (!field.TryGetTarget(start, out var direct) || math.any(direct != goal))
                throw new System.Exception("Return route ignored a new opening");
            Wall(256, 0);
            if (field.TryGetTarget(start, out var wait) || math.any(wait != start))
                throw new System.Exception("An unreachable drop must wait");
            Debug.Log("RETURN PASS");
        }

        private static void CheckSectionMaterials()
        {
            var go = new GameObject("Test metal seam") { hideFlags = HideFlags.DontSave };
            var shader = Resources.Load<Shader>("CorrodibleMetal");
            var steel = new Material(shader);
            var brass = new Material(shader);
            brass.SetFloat("_Alloy", (int)MetalAlloy.Brass);
            var cut = new Mesh();
            try
            {
                var cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
                Renderer Half(float x, Material finish)
                {
                    var half = new GameObject("Half");
                    half.transform.SetParent(go.transform, false);
                    half.transform.localPosition = new Vector3(x, 0, 0);
                    half.transform.localScale = new Vector3(.5f, 1, .1f);
                    half.AddComponent<MeshFilter>().sharedMesh = cube;
                    var renderer = half.AddComponent<MeshRenderer>();
                    renderer.sharedMaterial = finish;
                    return renderer;
                }
                var surfaces = new[] { Half(-.25f, steel), Half(.25f, brass) };
                var builder = new EtchedSection(go.transform, surfaces, Vector3.zero,
                    new Vector3(1, 1, .1f), 0, 1, 8, 4, 0);
                var pixels = new Color32[64];
                for (int i = 0; i < pixels.Length; i++) pixels[i].g = (byte)(i % 32 < 16 ? 255 : 0);
                builder.Rebuild(cut, pixels);
                if (cut.subMeshCount != 2 || builder.SectionMaterials[0] != steel ||
                    builder.SectionMaterials[1] != brass || cut.GetIndexCount(0) == 0 || cut.GetIndexCount(1) == 0)
                    throw new System.Exception("Missing cut-wall materials at metal seam");
                var vertices = cut.vertices;
                for (int slot = 0; slot < 2; slot++)
                    foreach (int i in cut.GetTriangles(slot))
                        if ((slot == 0 ? 1 : -1) * vertices[i].x > .0001f)
                            throw new System.Exception("Cut crossed the metal seam with the wrong material");

                // A separated brass piece reuses the projection, but none of the steel.
                for (int i = 0; i < pixels.Length; i++) pixels[i].g = (byte)(i < 32 || i % 8 < 6 ? 255 : 0);
                builder.Rebuild(cut, pixels);
                if (cut.GetIndexCount(0) != 0 || cut.GetIndexCount(1) == 0)
                    throw new System.Exception("Isolated brass piece has the wrong cut");
                Debug.Log("ALLOY PASS");
                CheckAcid(go, surfaces);
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(cut);
                Object.DestroyImmediate(steel);
                Object.DestroyImmediate(brass);
            }
        }

        private static void CheckAcid(GameObject go, Renderer[] surfaces)
        {
            // Stack both halves in depth. Each sample wets both metals equally.
            surfaces[0].transform.localPosition = Vector3.back * .05f;
            surfaces[1].transform.localPosition = Vector3.forward * .05f;
            var box = go.AddComponent<BoxCollider>();
            box.size = new Vector3(.5f, 1, .2f);
            var metal = go.AddComponent<CorrodibleMetal>();
            metal.SetStyle(CorrosionStyle.Acid);
            metal.acid.strength = .4f;
            using var exposure = new NativeArray<float>(metal.Initialize(null), Allocator.Temp);
            var hits = exposure;
            for (int i = 0; i < hits.Length; i++) hits[i] = 14f;
            var contact = new MetalContact { Count = 1 };
            metal.Expose(contact, exposure, 4f * metal.seconds);
            if (metal.HasAlloy(MetalAlloy.Steel) || !metal.HasAlloy(MetalAlloy.Brass) ||
                metal.AlloyProgress(MetalAlloy.Brass) != 0f || !box.enabled ||
                Mathf.Abs(box.size.z - .1f) > .0001f || Mathf.Abs(box.center.z - .05f) > .0001f)
                throw new System.Exception("Weak acid must leave the brass and its own collision intact");

            metal.SetStyle(CorrosionStyle.Oxidizing);
            metal.acid.strength = 1.6f;
            metal.Expose(contact, exposure, 2f * metal.seconds);
            if (!metal.Consumed || box.enabled)
                throw new System.Exception("Strong oxidizing acid must dissolve the surviving brass");
            metal.Restore();
            if (!metal.HasAlloy(MetalAlloy.Steel) || !metal.HasAlloy(MetalAlloy.Brass) ||
                metal.Progress != 0f || !box.enabled || box.center != Vector3.zero ||
                Mathf.Abs(box.size.z - .2f) > .0001f)
                throw new System.Exception("Reset must restore both alloys and the original collision");
            metal.acid.ClearStock();
            metal.SetStyle(CorrosionStyle.Copper);
            metal.Expose(contact, exposure, metal.seconds);
            if (metal.Progress != 0f || metal.Reacting) throw new System.Exception("Neutral slime damaged metal");
            metal.acid.Refill(CorrosionStyle.Copper);
            metal.Expose(contact, exposure, metal.seconds * 4);
            float spent = metal.AlloyProgress(MetalAlloy.Steel);
            if (metal.acid.Active || spent <= 0f || spent >= 1f || metal.AlloyProgress(MetalAlloy.Brass) > 0f)
                throw new System.Exception("Copper supply must run out partway through the steel only");
            metal.Expose(contact, exposure, metal.seconds);
            if (metal.Reacting || metal.AlloyProgress(MetalAlloy.Steel) != spent)
                throw new System.Exception("An empty vial kept reacting");
            metal.acid.Refill(CorrosionStyle.Acid);
            metal.acid.Select(CorrosionStyle.Copper);
            if (metal.acid.Active || metal.acid.Stock(CorrosionStyle.Acid) != AcidProfile.Bottle)
                throw new System.Exception("Switching vials changed the supply");
            Debug.Log("ACID PASS");
            CheckMixture();
        }

        private static void CheckMixture()
        {
            var parent = new AcidProfile { strength = .2f };
            var child = new AcidProfile();
            parent.ClearStock();
            parent.Refill(CorrosionStyle.Acid);
            parent.Refill(CorrosionStyle.Copper);
            const float share = 410f / 2048;
            parent.DivideInto(child, share);
            float dose = AcidProfile.Bottle * share;
            if (child.Remaining != dose || child.Stock(CorrosionStyle.Acid) != dose ||
                parent.Remaining + dose != AcidProfile.Bottle || parent.Selected != child.Selected)
                throw new System.Exception("Split must divide active and stored doses by particle count");
            child.Refill(CorrosionStyle.Oxidizing);
            child.strength = 1f;
            child.Spend(new float3(1,0,0), 2f);
            if (parent.Stock(CorrosionStyle.Oxidizing) != 0 || parent.Selected != CorrosionStyle.Copper)
                throw new System.Exception("Child pickup changed its parent");
            parent.Recombine(child, share);
            if (child.Active || !parent.Mixed || math.abs(parent.strength - (.2f + .8f * share)) > 1e-6f ||
                math.distance(parent.Weights, new float3(8,10,10) / 28f) > 1e-6f)
                throw new System.Exception("Reunion must blend remaining doses and mass-weight strength");
            parent.DivideInto(child, .5f);
            child.Cycle();
            if (!parent.Mixed || child.Mixed || parent.Remaining != 14f || child.Remaining != 4f)
                throw new System.Exception("Selecting a single dose must only affect one body");
            for (int i = 0; i < 3; i++) child.Cycle();
            if (!child.Mixed || child.Remaining != parent.Remaining)
                throw new System.Exception("Cycling must restore the mixture without consuming stock");
            Debug.Log("MIXTURE PASS");
        }

        private static void CheckSupport()
        {
            // A bridge suspended from both ends and an island touching only at a corner.
            var material = new bool[15];
            System.Array.Fill(material, true);
            var mounts = new bool[15];
            mounts[10] = mounts[14] = true;
            var grid = new MetalSupport(5, 3, material, mounts);
            var wear = new float[15];
            var labels = new int[15];
            wear[1] = wear[6] = wear[11] = 1;
            grid.Evaluate(wear, labels);
            if (labels[0] != 0 || labels[1] != -1 || labels[2] != 0)
                throw new System.Exception("One cut must leave both halves attached");
            wear[3] = wear[8] = wear[13] = wear[9] = 1;
            grid.Evaluate(wear, labels);
            if (labels[0] != 0 || labels[14] != 0 || labels[2] <= 0 || labels[2] != labels[12] ||
                labels[4] <= 0 || labels[4] == labels[2])
                throw new System.Exception("Two separate islands must fall after a second cut");
            // The lower right cell only touches the supported edge diagonally.
            wear[8] = wear[13] = 0;
            grid.Evaluate(wear, labels);
            if (labels[2] != 0 || labels[4] <= 0)
                throw new System.Exception("Diagonal contact cannot carry a fragment");
            System.Array.Clear(wear, 0, wear.Length);
            grid.Evaluate(wear, labels);
            if (System.Array.Exists(labels, id => id != 0))
                throw new System.Exception("Restoring the grid must restore all bonds");

            // Only the middle layer touches the mount. Projection alone cannot bridge a gap.
            var layers = new MetalSupport(1, 1, new[] { true, true, true }, new[] { true, false, false },
                new[] { new Bounds(Vector3.zero, Vector3.one), new Bounds(Vector3.forward, Vector3.one),
                    new Bounds(Vector3.forward * 2.1f, Vector3.one) });
            var damage = new float[3];
            var ids = new int[3];
            layers.Evaluate(damage, ids);
            if (ids[0] != 0 || ids[1] != 0 || ids[2] <= 0)
                throw new System.Exception("Only touching layers can share support");
            damage[0] = 1f;
            layers.Evaluate(damage, ids);
            if (ids[0] != -1 || ids[1] <= 0 || ids[2] <= 0 || ids[1] == ids[2])
                throw new System.Exception("Loss of the mounted layer must release the attached trim");
            Debug.Log("SUPPORT PASS");
        }

        private static void CheckPlate(GameObject go)
        {
            go.transform.position = Vector3.up;
            go.AddComponent<BoxCollider>().size = new Vector3(2, 2, .1f);
            var metal = go.AddComponent<CorrodibleMetal>();
            using var boxes = new NativeList<MyBoxCollider>(Allocator.Temp);
            using var contactBuffer = new NativeArray<MetalContact>(1, Allocator.Temp);
            var contacts = contactBuffer;
            using var exposure = new NativeArray<float>(metal.Initialize(null), Allocator.Temp);
            using var particles = new NativeArray<Particle>(128, Allocator.Temp);
            var ps = particles;
            using var old = new NativeArray<float3>(128, Allocator.Temp);
            using var velocity = new NativeArray<float3>(128, Allocator.Temp);
            void Sync()
            {
                boxes.Clear();
                contacts[0] = metal.AppendBoxes(boxes, 0);
                Physics.SyncTransforms();
            }
            void Check(float x, bool blocked)
            {
                Vector3 position = go.transform.TransformPoint(new Vector3(x*.1f,0,-.02f)) * PBF_Utils.InvScale;
                ps[0] = new Particle { Position = position };
                new Simulation_PBF.UpdateJob { Ps = ps, PosOld = old, Velocity = velocity,
                    Colliders = boxes.AsArray(), Metals = contacts }.Execute(0);
                bool phys = false;
                var ray = new Ray(go.transform.TransformPoint(new Vector3(x*.1f,0,-1)), go.transform.forward);
                foreach (var b in go.GetComponents<BoxCollider>())
                    phys |= b.enabled && b.Raycast(ray, out _, 2);
                var local = go.transform.InverseTransformPoint(ps[0].Position * PBF_Utils.Scale);
                if (phys != blocked || (local.z < -.1f) != blocked)
                    throw new System.Exception($"Collision mismatch at {x}, phys={phys}, p={ps[0].Position}");
            }
            Sync();
            Check(0,true);
            for (int i=0;i<ps.Length;i++)
                ps[i] = new Particle { ID = i % 2, Position = new float3((i%11-5)*.36f,10+(i/11-5)*.36f,-1.5f) };
            new Simulation_PBF.MetalContactJob
            {
                Ps=ps, Boxes=boxes.AsArray(), Contacts=contacts, Exposure=exposure, PartnerComponent=1
            }.Execute();
            if (contacts[0].PartnerHits != ps.Length / 2 || contacts[0].Count != ps.Length ||
                contacts[0].PartnerNormal.z >= 0)
                throw new System.Exception("Passenger contacts must be separate from total corrosion exposure");
            metal.Expose(contacts[0],exposure,6);
            Sync();
            Check(0,false);
            Check(8,true);
            ps[0] = new Particle { ID = 1, Position = new float3(0, 10, -.7f) };
            new Simulation_PBF.MetalContactJob
            {
                Ps=ps.GetSubArray(0,1), Boxes=boxes.AsArray(), Contacts=contacts,
                Exposure=exposure, PartnerComponent=1
            }.Execute();
            if (contacts[0].PartnerHits != 0) throw new System.Exception("Passenger stuck to a hole");
            // PhysX and the particle solver must agree on the remaining rim
            // after the metal turns, including rotations outside the XY plane.
            go.transform.rotation = Quaternion.Euler(18, -37, 61);
            Sync();
            Check(0,false);
            Check(8,true);
            ps[0] = new Particle { ID = 1,
                Position = go.transform.TransformPoint(new Vector3(.8f, 0, -.14f)) * PBF_Utils.InvScale };
            new Simulation_PBF.MetalContactJob
            {
                Ps=ps.GetSubArray(0,1), Boxes=boxes.AsArray(), Contacts=contacts,
                Exposure=exposure, PartnerComponent=1
            }.Execute();
            if (contacts[0].PartnerHits != 1 ||
                math.distance(contacts[0].PartnerPoint - contacts[0].Center, new float3(8,0,-.5f)) > .001f)
                throw new System.Exception("Rotating metal lost its local contact point");
            using var wetPoints = new NativeArray<float3>(new[] { contacts[0].PartnerPoint }, Allocator.TempJob);
            var film = new Simulation_PBF.MetalContactJob
            {
                Ps=ps.GetSubArray(0,1), Boxes=boxes.AsArray(), Contacts=contacts,
                Exposure=exposure, PartnerComponent=1, CarrierIndexPlusOne=1, FilmContacts=wetPoints
            };
            film.Execute();
            if (contacts[0].PartnerHits != 0 || contacts[0].Count != 0)
                throw new System.Exception("Dry clearance cannot sustain adhesion or corrosion");
            ps[0] = new Particle { ID = 1,
                Position = go.transform.TransformPoint(new Vector3(.8f, 0, -.07f)) * PBF_Utils.InvScale };
            film.Execute();
            if (contacts[0].PartnerHits != 1 || contacts[0].Count != 1)
                throw new System.Exception("Wet rim did not sustain adhesion");
            go.transform.rotation = Quaternion.identity;
            int fragments = boxes.Length;
            metal.Restore();
            Sync();
            Check(0,true);
            // Both bodies can touch one plate, even with the same temporary
            // component ID. Their contact footprints and doses must stay local.
            using var paired = new NativeArray<float>(exposure.Length * 2, Allocator.Temp);
            var main = metal.acid;
            var child = new AcidProfile();
            main.ClearStock();
            child.ClearStock();
            main.Refill(CorrosionStyle.Copper);
            child.Refill(CorrosionStyle.Acid);
            var dual = contacts[0];
            dual.SecondOffset = exposure.Length;
            dual.Inert = false;
            contacts[0] = dual;
            ps[0] = new Particle { ID=1, Body=0, Position=new float3(-5,10,-1.5f) };
            ps[1] = new Particle { ID=1, Body=1, Position=new float3(5,10,-1.5f) };
            using var patches = new NativeArray<ReactionContact>(2, Allocator.Temp);
            new Simulation_PBF.MetalContactJob
            {
                Ps=ps.GetSubArray(0,2), Boxes=boxes.AsArray(), Contacts=contacts,
                Exposure=paired, WetContacts=patches, PartnerComponent=-1
            }.Execute();
            if (patches[0].Count != 1 || patches[1].Count != 1 ||
                patches[0].Point.x >= 0 || patches[1].Point.x <= 0 ||
                patches[0].Normal.z >= 0 || patches[1].Normal.z >= 0)
                throw new System.Exception("Reaction emitters must stay on each body's side of a shared plate");
            for (int i = 0; i < exposure.Length; i++)
            {
                bool left = dual.U == 0 ? i % dual.Width < dual.Width / 2 : i / dual.Width < dual.Height / 2;
                if (paired[i + (left ? dual.SecondOffset : 0)] > 0f)
                    throw new System.Exception("Metal exposure crossed between reservoirs");
            }
            metal.Expose(contacts[0], paired, .04f, child);
            if (main.Remaining >= AcidProfile.Bottle || child.Remaining >= AcidProfile.Bottle)
                throw new System.Exception("Each body must pay for its own damage on a shared plate");
            main.Recombine(child, .5f);
            float3 steel = main.Contributions(default, MetalAlloy.Steel);
            float3 brass = main.Contributions(default, MetalAlloy.Brass);
            if (!main.Mixed || child.Active || steel.y <= 0 || steel.z <= 0 || brass.y <= 0 || brass.z != 0)
                throw new System.Exception("Mixed copper must react on steel only");
            float copper = main.Stock(CorrosionStyle.Copper);
            main.Spend(brass, .2f);
            if (main.Stock(CorrosionStyle.Copper) != copper)
                throw new System.Exception("Brass spent copper from a mixed reservoir");
            Debug.Log("MIXED PLATE PASS");
            Debug.Log($"ETCH PASS fragments={fragments} restored={boxes.Length}");
        }
    }
}
#endif

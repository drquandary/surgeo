using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;
using UnityEngine;
using UnityEngine.TestTools;

namespace Surgeo.Tests
{
    /// <summary>
    /// PlayMode tests of the laparoscopy tissue tools on a small hollow tube (a layered wall swept along a straight line,
    /// held at its open end, no gravity): a ligating clip squeezes the tube flat along its closing direction and a little
    /// wider across it; a tied loop squeezes it round to a waist; a tissue bed holds the particles near its points and
    /// lets them go band by band. And the mesh blend that fills the abdomen and tilts the table.
    /// </summary>
    public class LaparoscopyRuntimeTests
    {
        readonly List<GameObject> _created = new List<GameObject>();
        Vector3 _gravity;

        [SetUp]
        public void SetUp()
        {
            _gravity = Physics.gravity;
            Physics.gravity = Vector3.zero;
        }

        [TearDown]
        public void TearDown()
        {
            Physics.gravity = _gravity;
            foreach (var go in _created) if (go != null) Object.Destroy(go);
            _created.Clear();
        }

        /// <summary>A tube 30 mm long along +x, radius 3 mm, from the origin of a body placed at y = 1 m.</summary>
        LayeredTissueBody Tube(out Vector3[] line)
        {
            var pts = new List<Vec3>();
            var radii = new List<float>();
            for (int i = 0; i <= 10; i++) { pts.Add(new Vec3(0.003f * i, 0f, 0f)); radii.Add(0.003f); }
            line = new Vector3[pts.Count];
            for (int i = 0; i < pts.Count; i++) line[i] = new Vector3(pts[i].x, 1f, 0f);
            MeshData surface = HollowOrganMesh.Sweep(pts, radii, 0.0012f, true, "test tube");
            var go = new GameObject("test tube");
            _created.Add(go);
            go.SetActive(false);
            go.transform.position = new Vector3(0f, 1f, 0f);
            go.AddComponent<MeshFilter>();
            go.AddComponent<MeshRenderer>();
            var body = go.AddComponent<SoftBodyObject>();
            body.Substeps = 6;
            body.SimulateWhenInvisible = true;
            body.CollisionLayers = 0;
            var tissue = go.AddComponent<LayeredTissueBody>();
            tissue.SurfaceMesh = CoreConvert.ToUnityMesh(surface);
            var spec = new LayeredTissueSpec { Shell = true, PinRim = true, PinBottom = false };
            spec.Layers.Add(new TissueLayerSpec("Wall", 0.0004f, 1, "Muscle", "Bowel"));
            spec.Layers.Add(new TissueLayerSpec("Mucosa", 0.0005f, 1, "GenericSoft", "Mucosa"));
            tissue.Spec = spec;
            tissue.BuildOnStart = false;
            go.AddComponent<LayeredTissueRenderer>();
            go.SetActive(true);
            tissue.Build();
            return tissue;
        }

        static void Extent(SoftBodyObject body, IEnumerable<int> particles, Vector3 centre, Vector3 axis, Vector3 n, out float alongN, out float across)
        {
            Vector3 b = Vector3.Cross(axis, n);
            alongN = 0f; across = 0f;
            foreach (int i in particles)
            {
                Vector3 d = body.GetParticleWorldPosition(i) - centre;
                alongN = Mathf.Max(alongN, Mathf.Abs(Vector3.Dot(d, n)));
                across = Mathf.Max(across, Mathf.Abs(Vector3.Dot(d, b)));
            }
        }

        static List<int> Band(SoftBodyObject body, Vector3 centre, Vector3 axis, float half)
        {
            var band = new List<int>();
            for (int i = 0; i < body.State.ParticleCount; i++)
            {
                Vector3 d = body.GetParticleWorldPosition(i) - centre;
                if (Mathf.Abs(Vector3.Dot(d, axis)) <= half && d.sqrMagnitude < 0.006f * 0.006f) band.Add(i);
            }
            return band;
        }

        [UnityTest]
        public IEnumerator ClipSqueezesTheTubeFlatAndLoopToAWaist()
        {
            LayeredTissueBody tube = Tube(out Vector3[] line);
            SoftBodyObject body = tube.Body;
            Assert.IsTrue(body.IsReady);
            for (int i = 0; i < 10; i++) yield return new WaitForFixedUpdate();
            Vector3 axis = Vector3.right;
            Vector3 clipAt = new Vector3(0.012f, 1f, 0f), loopAt = new Vector3(0.024f, 1f, 0f);
            List<int> clipBand = Band(body, clipAt, axis, 0.0008f);
            List<int> loopBand = Band(body, loopAt, axis, 0.0008f);
            Extent(body, clipBand, clipAt, axis, Vector3.up, out float n0, out float b0);
            Assert.Greater(n0, 0.0025f, "the tube is round to start with");

            Ligature clip = Ligature.TieClip(body, clipAt, axis, Vector3.up, 0.0012f, 0.006f, null, null, null);
            Ligature loop = Ligature.Tie(body, loopAt, axis, 0.0012f, 0.006f, 0f, null);
            _created.Add(clip.gameObject);
            _created.Add(loop.gameObject);
            Assert.Greater(clip.Count, 10, "the clip holds a band of the wall");
            Assert.Greater(loop.Count, 10, "the loop holds a band of the wall");
            Assert.AreEqual(0.003f, clip.StartRadius, 0.0008f, "the clip starts at the tube's half thickness along its closing direction");
            for (int k = 1; k <= 30; k++)
            {
                clip.Radius = Mathf.Lerp(clip.StartRadius, 0.00015f, k / 30f);
                loop.Radius = Mathf.Lerp(loop.StartRadius, 0.0012f, k / 30f);
                yield return new WaitForFixedUpdate();
            }
            for (int i = 0; i < 60; i++) yield return new WaitForFixedUpdate();
            for (int i = 0; i < body.State.ParticleCount; i++) Assert.IsTrue(body.State.Positions[i].IsFinite, "particle " + i);

            Extent(body, clipBand, CentreOf(body, clipBand), axis, Vector3.up, out float n1, out float b1);
            Debug.Log("Surgeo test: clip band " + (n0 * 2000f).ToString("0.0") + " x " + (b0 * 2000f).ToString("0.0") + " mm to " + (n1 * 2000f).ToString("0.0") + " x " + (b1 * 2000f).ToString("0.0") + " mm.");
            Assert.Less(n1, 0.0008f, "flat along the clip's closing direction (under 1.6 mm through)");
            Assert.Greater(b1, b0 * 0.95f, "not narrower across it");

            Vector3 lc = CentreOf(body, loopBand);
            float r = 0f;
            foreach (int i in loopBand)
            {
                Vector3 d = body.GetParticleWorldPosition(i) - lc;
                r = Mathf.Max(r, (d - axis * Vector3.Dot(d, axis)).magnitude);
            }
            Debug.Log("Surgeo test: loop waist radius " + (r * 1000f).ToString("0.00") + " mm.");
            Assert.Less(r, 0.0018f, "the loop squeezes the tube to a waist");
        }

        static Mesh Quad(float lift)
        {
            var m = new Mesh { name = "quad " + lift };
            m.vertices = new[] { new Vector3(0f, 0f, 0f), new Vector3(1f, 0f, 0f), new Vector3(0f, lift, 1f), new Vector3(1f, lift, 1f) };
            m.triangles = new[] { 0, 2, 1, 1, 2, 3 };
            m.RecalculateNormals();
            return m;
        }

        /// <summary>
        /// A mesh blend puts the blended shape on its filter (only the vertices that move change), and a weight set in a
        /// physics step is put on in the frame's Update (once, however many steps the frame has).
        /// </summary>
        [UnityTest]
        public IEnumerator MeshBlendBlendsTheMovingVerticesAndAppliesStepWeightsInUpdate()
        {
            var go = new GameObject("blend target");
            _created.Add(go);
            var filter = go.AddComponent<MeshFilter>();
            go.AddComponent<MeshRenderer>();
            Mesh from = Quad(0f), to = Quad(1f);
            filter.sharedMesh = from;
            var blendGo = new GameObject("blend");
            _created.Add(blendGo);
            var blend = blendGo.AddComponent<MeshBlend>();
            blend.Entries.Add(new MeshBlend.Entry { Filter = filter, From = from, To = to });
            blend.SetWeight(0.5f);
            Vector3[] v = filter.sharedMesh.vertices;
            Assert.AreEqual(0f, v[0].y, 1e-6f, "a vertex that does not move stays");
            Assert.AreEqual(0.5f, v[2].y, 1e-6f, "a moving vertex is half way");
            yield return new WaitForFixedUpdate();
            blend.SetWeight(1f);
            yield return null;
            Assert.AreSame(to, filter.sharedMesh, "the full weight shows the end shape after the frame's Update");
            blend.SetWeight(0.25f);
            Assert.AreEqual(0.25f, filter.sharedMesh.vertices[3].y, 1e-6f, "back to a quarter");
            Object.Destroy(from);
            Object.Destroy(to);
        }

        static Vector3 CentreOf(SoftBodyObject body, List<int> particles)
        {
            Vector3 c = Vector3.zero;
            foreach (int i in particles) c += body.GetParticleWorldPosition(i);
            return particles.Count > 0 ? c / particles.Count : c;
        }

        [UnityTest]
        public IEnumerator TissueBedHoldsItsBandsAndReleasesThemFromTheStart()
        {
            LayeredTissueBody tube = Tube(out Vector3[] line);
            // The bed: points along the tube's top, in the patient space of a root at the origin.
            var root = new GameObject("test root");
            _created.Add(root);
            var bed = new List<Vector3>();
            for (int i = 0; i <= 30; i++) bed.Add(new Vector3(0.001f * i, 1.003f, 0f));
            var tb = tube.gameObject.AddComponent<TissueBed>();
            tb.Layered = tube;
            tb.Space = root.transform;
            tb.BedPoints = bed.ToArray();
            tb.Line = line;
            tb.Reach = 0.0015f;
            tb.Bands = 6;
            tb.LetGoSeconds = 0f;   // let go at once: a band let go over time is still held until it is off
            for (int i = 0; i < 5; i++) yield return new WaitForFixedUpdate();
            int held = tb.HeldCount;
            Assert.Greater(held, 10, "the bed holds the particles along the tube's top");
            tb.Release(0.5f);
            Assert.Less(tb.HeldCount, held, "half released");
            Assert.Greater(tb.HeldCount, 0, "the far half still held");
            tb.Release(1f);
            Assert.AreEqual(0, tb.HeldCount, "all released");
            for (int i = 0; i < 10; i++) yield return new WaitForFixedUpdate();
            Assert.AreEqual(0f, tb.Released - 1f, 1e-6f);
            tb.Restore();
            for (int i = 0; i < 3; i++) yield return new WaitForFixedUpdate();
            Assert.AreEqual(held, tb.HeldCount, "restored");
        }

        /// <summary>
        /// A bed on a surface: each held place keeps its place on the surface as drawn, lifted to Gap off it where it lay
        /// in it as built (the layers round it by as much), and goes where the surface goes when its mesh changes.
        /// </summary>
        [UnityTest]
        public IEnumerator TissueBedRidesOnItsSurfaceAndLiftsWhatLayInIt()
        {
            LayeredTissueBody tube = Tube(out Vector3[] line);
            var root = new GameObject("test root");
            _created.Add(root);
            var bed = new List<Vector3>();
            for (int i = 0; i <= 30; i++) bed.Add(new Vector3(0.001f * i, 1.003f, 0f));
            // The surface 1 mm under the tube's top (the top lies 1 mm in it).
            Mesh Plane(float y)
            {
                var m = new Mesh
                {
                    vertices = new[] { new Vector3(-0.01f, y, -0.01f), new Vector3(0.04f, y, -0.01f), new Vector3(-0.01f, y, 0.01f), new Vector3(0.04f, y, 0.01f) },
                    triangles = new[] { 0, 2, 1, 1, 2, 3 },
                };
                m.RecalculateBounds();
                return m;
            }
            MeshFilter surface = Static("bed surface", Plane(1.002f).vertices, new[] { 0, 2, 1, 1, 2, 3 });
            var tb = tube.gameObject.AddComponent<TissueBed>();
            tb.Layered = tube;
            tb.Space = root.transform;
            tb.BedPoints = bed.ToArray();
            tb.Line = line;
            tb.Reach = 0.0015f;
            tb.Bands = 6;
            tb.Surfaces.Add(surface);
            SoftBodyObject body = tube.Body;
            var top = new List<int>();
            for (int i = 0; i < body.State.ParticleCount; i++)
                if (body.GetParticleWorldPosition(i).y > 1.0028f) top.Add(i);
            Assert.Greater(top.Count, 5, "the tube's top row");
            for (int i = 0; i < 40; i++) yield return new WaitForFixedUpdate();
            Assert.Greater(tb.BoundCount, 10, "the held places are on the surface");
            Assert.AreEqual(0.002f, tb.LargestLift, 0.0003f, "the top lay 1 mm in the surface: lifted 2 mm, to 1 mm off it");
            Assert.AreEqual(1.001f, CentreOf(body, top).y, 0.0005f, "the top held 1 mm off the surface, on the tube's side");
            // The surface goes 2 mm down (a blend, a push): the bed with it.
            surface.sharedMesh = Plane(1.000f);
            for (int i = 0; i < 40; i++) yield return new WaitForFixedUpdate();
            Assert.AreEqual(0.999f, CentreOf(body, top).y, 0.0005f, "the top went down with the surface");
        }

        /// <summary>A lap surgeon with no operation of its own, never started: what the static boundary reads of it.</summary>
        sealed class IdleLapSurgeon : Surgeo.Demo.LapSurgeonBase
        {
            protected override string[] Titles => new[] { "Ready" };
            protected override Surgeo.Demo.LapProcedure Recogniser => null;
            protected override IEnumerator Run() { yield break; }
        }

        /// <summary>A closed sphere (outward winding) of radius r about c, world positions.</summary>
        static (Vector3[] v, int[] t) Sphere(float r, Vector3 c)
        {
            MeshData m = ProceduralMeshes.IcoSphere(r, 3);
            var v = new Vector3[m.Positions.Length];
            for (int i = 0; i < v.Length; i++) v[i] = CoreConvert.ToVector3(m.Positions[i]) + c;
            return (v, m.Triangles);
        }

        [UnityTest]
        public IEnumerator StaticBoundaryPutsBackWhatLiesInAnOrganDeeperThanAsBuilt()
        {
            // Without gravity: held only at its ends, the tube can sag away from where the organ comes down.
            Vector3 g = Physics.gravity;
            Physics.gravity = Vector3.zero;
            try { yield return StaticBoundaryCase(); }
            finally { Physics.gravity = g; }
        }

        IEnumerator StaticBoundaryCase()
        {
            LayeredTissueBody tube = Tube(out _);
            SoftBodyObject body = tube.Body;
            Vector3 c = new Vector3(0f, 1f, 0f);
            // The cavity: a lining box 20 cm across round the tube, open at the back, and the gas in it.
            var pos = new List<Vector3>();
            var tris = new List<int>();
            void Quad(Vector3 p0, Vector3 u, Vector3 v)
            {
                int b = pos.Count;
                pos.Add(p0); pos.Add(p0 + u); pos.Add(p0 + v); pos.Add(p0 + u + v);
                tris.AddRange(new[] { b, b + 2, b + 1, b + 1, b + 2, b + 3 });
            }
            Quad(c + new Vector3(-0.1f, -0.1f, -0.1f), new Vector3(0.2f, 0f, 0f), new Vector3(0f, 0.2f, 0f));
            Quad(c + new Vector3(-0.1f, -0.1f, -0.1f), new Vector3(0f, 0.2f, 0f), new Vector3(0f, 0f, 0.2f));
            Quad(c + new Vector3(0.1f, -0.1f, -0.1f), new Vector3(0f, 0f, 0.2f), new Vector3(0f, 0.2f, 0f));
            Quad(c + new Vector3(-0.1f, -0.1f, -0.1f), new Vector3(0f, 0f, 0.2f), new Vector3(0.2f, 0f, 0f));
            Quad(c + new Vector3(-0.1f, 0.1f, -0.1f), new Vector3(0.2f, 0f, 0f), new Vector3(0f, 0f, 0.2f));
            MeshFilter lining = Static("lining", pos.ToArray(), tris.ToArray());
            // An organ 3 cm across 12 mm over the tube, and a small one round the tube's far end as built (the end goes
            // on into it, as the cystic artery into the hepatic artery).
            Vector3 organAt = new Vector3(0.015f, 1.03f, 0f);
            var (ov, ot) = Sphere(0.015f, organAt);
            MeshFilter organ = Static("organ", ov, ot);
            var (jv, jt) = Sphere(0.004f, new Vector3(0.028f, 1f, 0f));
            MeshFilter joint = Static("joined organ", jv, jt);
            var cg = new GameObject("clearance");
            _created.Add(cg);
            var clear = cg.AddComponent<ScopeClearance>();
            clear.Static.Add(lining);
            clear.Static.Add(organ);
            clear.Static.Add(joint);
            clear.SeedGas(c + new Vector3(0f, -0.05f, -0.05f));
            Assert.IsTrue(clear.GasKnown);
            // The director and the surgeon, never started (the boundary reads the clearance, the step and the leaving).
            var sg = new GameObject("surgeon");
            _created.Add(sg);
            sg.SetActive(false);
            var director = sg.AddComponent<Surgeo.Demo.LapDirector>();
            director.Clearance = clear;
            var surgeon = sg.AddComponent<IdleLapSurgeon>();
            surgeon.enabled = false;
            surgeon.Director = director;
            var bg = new GameObject("boundary");
            _created.Add(bg);
            var boundary = bg.AddComponent<Surgeo.Demo.LapStaticBoundary>();
            boundary.Surgeon = surgeon;
            for (int i = 0; i < 10; i++) yield return null;
            Assert.AreEqual(0, boundary.TotalMoves, "what lies in an organ as built (the tube's end in the joined organ) stays: " + boundary.Describe());
            Assert.Greater(boundary.Looked, 0, "the boundary looked at the tube: " + boundary.Describe());

            // The organ comes down 2 cm in one frame (a push, a blend): 8 mm into the tube's top.
            var moved = new Vector3[ov.Length];
            for (int i = 0; i < ov.Length; i++) moved[i] = ov[i] - new Vector3(0f, 0.02f, 0f);
            var down = new Mesh { vertices = moved, triangles = ot };
            down.RecalculateBounds();
            organ.sharedMesh = down;
            Vector3 centre = organAt - new Vector3(0f, 0.02f, 0f);
            // How deep the tube's free particles lie in the organ now (before the boundary's next look).
            float came = 0f;
            for (int i = 0; i < body.State.ParticleCount; i++)
                if (body.State.InvMass[i] > 0f) came = Mathf.Max(came, 0.015f - Vector3.Distance(body.GetParticleWorldPosition(i), centre));
            for (int i = 0; i < 10; i++) yield return null;
            Assert.Greater(came, 0.003f, "the organ came onto the tube");
            // What the boundary makes of the deepest free particle now (its drawn vertex).
            int deepest = -1;
            float deep = float.MinValue;
            for (int i = 0; i < body.State.ParticleCount; i++)
            {
                if (body.State.InvMass[i] <= 0f) continue;
                float d = 0.015f - Vector3.Distance(body.GetParticleWorldPosition(i), centre);
                if (d > deep) { deep = d; deepest = i; }
            }
            var lay = body.GetComponent<LayeredTissueRenderer>();
            int vtx = -1;
            for (int v = 0; v < lay.VertexCount && vtx < 0; v++) if (lay.ParticleOf(v) == deepest) vtx = v;
            string seen = vtx >= 0 ? boundary.Explain(body, vtx, body.GetParticleWorldPosition(deepest), "organ") : "no drawn vertex";
            Assert.Greater(boundary.TotalMoves, 0, "the particles the organ came " + (came * 1000f).ToString("0.0") + " mm onto were put back: " + boundary.Describe() + "; the deepest now " + (deep * 1000f).ToString("0.0") + " mm: " + seen);
            // What was drawn last frame (a coroutine goes on after the physics and before the boundary of this frame,
            // so the drawn mesh, not the particles, is what the picture showed): no free particle's vertex lies more
            // than the tolerance in the organ.
            Mesh drawn = body.GetComponent<MeshFilter>().sharedMesh;
            Vector3[] dv = drawn.vertices;
            var layered = body.GetComponent<LayeredTissueRenderer>();
            float drawnDeepest = 0f;
            int looked = 0;
            for (int v = 0; v < dv.Length; v++)
            {
                int p = layered.ParticleOf(v);
                if (p < 0 || body.State.InvMass[p] <= 0f) continue;
                looked++;
                drawnDeepest = Mathf.Max(drawnDeepest, 0.015f - Vector3.Distance(body.transform.TransformPoint(dv[v]), centre));
            }
            Assert.Greater(looked, 50, "the tube's free vertices");
            Assert.LessOrEqual(drawnDeepest, boundary.Tolerance + 0.0002f, "the drawn tube is out of the organ (" + (drawnDeepest * 1000f).ToString("0.00") + " mm)");
        }

        /// <summary>A mesh object (world positions, no transform) for the clearance tests.</summary>
        MeshFilter Static(string name, Vector3[] positions, int[] triangles)
        {
            var go = new GameObject(name);
            _created.Add(go);
            var mesh = new Mesh { vertices = positions, triangles = triangles };
            mesh.RecalculateBounds();
            var f = go.AddComponent<MeshFilter>();
            f.sharedMesh = mesh;
            return f;
        }

        [Test]
        public void ScopeClearanceTellsTheGasFromAnOrganAndTheWall()
        {
            // A lining 20 cm across round (0, 1, 0), open at the back (+z), and an organ 6 cm across in it. The lining's
            // triangles face out of the box here: its side comes from the lens, not from the winding.
            var pos = new List<Vector3>();
            var tris = new List<int>();
            void Quad(Vector3 p0, Vector3 u, Vector3 v)
            {
                int b = pos.Count;
                pos.Add(p0); pos.Add(p0 + u); pos.Add(p0 + v); pos.Add(p0 + u + v);
                tris.AddRange(new[] { b, b + 2, b + 1, b + 1, b + 2, b + 3 });
            }
            Vector3 c = new Vector3(0f, 1f, 0f);
            Quad(c + new Vector3(-0.1f, -0.1f, -0.1f), new Vector3(0.2f, 0f, 0f), new Vector3(0f, 0.2f, 0f));
            Quad(c + new Vector3(-0.1f, -0.1f, -0.1f), new Vector3(0f, 0.2f, 0f), new Vector3(0f, 0f, 0.2f));
            Quad(c + new Vector3(0.1f, -0.1f, -0.1f), new Vector3(0f, 0f, 0.2f), new Vector3(0f, 0.2f, 0f));
            Quad(c + new Vector3(-0.1f, -0.1f, -0.1f), new Vector3(0f, 0f, 0.2f), new Vector3(0.2f, 0f, 0f));
            Quad(c + new Vector3(-0.1f, 0.1f, -0.1f), new Vector3(0.2f, 0f, 0f), new Vector3(0f, 0f, 0.2f));
            MeshFilter lining = Static("lining", pos.ToArray(), tris.ToArray());
            MeshData sphere = ProceduralMeshes.IcoSphere(0.03f, 3);
            var sp = new Vector3[sphere.Positions.Length];
            Vector3 organAt = c + new Vector3(0f, 0f, 0.04f);
            for (int i = 0; i < sp.Length; i++) sp[i] = CoreConvert.ToVector3(sphere.Positions[i]) + organAt;
            MeshFilter organ = Static("organ", sp, sphere.Triangles);
            var go = new GameObject("clearance");
            _created.Add(go);
            var clear = go.AddComponent<ScopeClearance>();
            clear.Static.Add(lining);
            clear.Static.Add(organ);
            Assert.AreEqual(-1, clear.Where(c), "not known before a point in the gas is given");
            Assert.IsFalse(clear.GasKnown);
            Vector3 lens = c + new Vector3(0f, 0f, -0.06f);
            clear.SeedGas(lens);
            Assert.IsTrue(clear.GasKnown);
            Assert.AreEqual(0, clear.Where(lens), "the lens is in the gas");
            Assert.AreEqual(0, clear.Where(c + new Vector3(0.06f, -0.06f, -0.03f)), "the cavity");
            Assert.AreEqual(2, clear.Where(organAt), "the organ's inside");
            Assert.AreEqual(2, clear.Where(c + new Vector3(0f, 0f, -0.13f)), "in front of the lining: the wall");
            Assert.AreEqual(0f, clear.ToolClearance(organAt, 0.01f), "an instrument in the organ is in tissue");
            Assert.Greater(clear.ToolClearance(c + new Vector3(0f, 0f, -0.04f), 0.01f), 0.005f, "in the gas, clear of the organ by about 3.5 cm");
            Assert.Greater(clear.GasVoxels * clear.Voxel * clear.Voxel * clear.Voxel * 1000f, 6f, "litres of gas");
        }

        /// <summary>A flat grid of quads (cells about step metres) from p0 along u and v (unit) for lu and lv metres.</summary>
        static void Grid(List<Vector3> pos, List<int> tris, Vector3 p0, Vector3 u, Vector3 v, float lu, float lv, float step)
        {
            int nu = Mathf.Max(1, Mathf.CeilToInt(lu / step)), nv = Mathf.Max(1, Mathf.CeilToInt(lv / step));
            int b = pos.Count;
            for (int i = 0; i <= nu; i++) for (int j = 0; j <= nv; j++) pos.Add(p0 + u * (lu * i / nu) + v * (lv * j / nv));
            for (int i = 0; i < nu; i++)
                for (int j = 0; j < nv; j++)
                {
                    int a0 = b + i * (nv + 1) + j, a1 = a0 + nv + 1, a2 = a0 + 1, a3 = a1 + 1;
                    tris.AddRange(new[] { a0, a1, a2, a2, a1, a3 });
                }
        }

        [UnityTest]
        public IEnumerator LiningGivesWayToAShaftEndOnAndWhatLiesBehindGoesWithIt()
        {
            // A lining 20 cm across round (0, 1, 0) (its floor and roof in 4 mm cells), a part of the wall under its floor
            // (a slab 5 mm behind it), and a grasper down through a port in the roof whose tip goes 4 mm under the floor,
            // end on: the floor is pushed ahead of the tip (a tent, not slid across the shaft), the slab goes with it (it
            // still lies behind the floor), the roof where the shaft comes in through the port stays, and all comes back
            // when the grasper is drawn up.
            var pos = new List<Vector3>();
            var tris = new List<int>();
            Vector3 c = new Vector3(0f, 1f, 0f);
            Grid(pos, tris, c + new Vector3(-0.1f, -0.1f, -0.1f), Vector3.right, Vector3.forward, 0.2f, 0.2f, 0.004f); // floor
            Grid(pos, tris, c + new Vector3(-0.1f, 0.1f, -0.1f), Vector3.right, Vector3.forward, 0.2f, 0.2f, 0.004f);  // roof
            Grid(pos, tris, c + new Vector3(-0.1f, -0.1f, -0.1f), Vector3.right, Vector3.up, 0.2f, 0.2f, 0.02f);
            Grid(pos, tris, c + new Vector3(-0.1f, -0.1f, 0.1f), Vector3.right, Vector3.up, 0.2f, 0.2f, 0.02f);
            Grid(pos, tris, c + new Vector3(-0.1f, -0.1f, -0.1f), Vector3.forward, Vector3.up, 0.2f, 0.2f, 0.02f);
            Grid(pos, tris, c + new Vector3(0.1f, -0.1f, -0.1f), Vector3.forward, Vector3.up, 0.2f, 0.2f, 0.02f);
            MeshFilter lining = Static("lining", pos.ToArray(), tris.ToArray());
            Mesh liningBuilt = lining.sharedMesh;
            Vector3[] liningAt = liningBuilt.vertices;
            var wp = new List<Vector3>();
            var wt = new List<int>();
            Grid(wp, wt, c + new Vector3(-0.05f, -0.105f, -0.05f), Vector3.right, Vector3.forward, 0.1f, 0.1f, 0.004f); // its top, 5 mm under the floor
            Grid(wp, wt, c + new Vector3(-0.05f, -0.14f, -0.05f), Vector3.right, Vector3.forward, 0.1f, 0.1f, 0.02f);
            MeshFilter wall = Static("wall part", wp.ToArray(), wt.ToArray());
            Mesh wallBuilt = wall.sharedMesh;
            Vector3[] wallAt = wallBuilt.vertices;
            var clearGo = new GameObject("clearance");
            _created.Add(clearGo);
            var clear = clearGo.AddComponent<ScopeClearance>();
            clear.Static.Add(lining);
            clear.SeedGas(c);
            Assert.IsTrue(clear.GasKnown);
            Assert.IsTrue(clear.BehindLiningSide(c + new Vector3(0f, -0.105f, 0f)), "the slab lies behind the lining");
            var portGo = new GameObject("port");
            _created.Add(portGo);
            portGo.transform.SetPositionAndRotation(c + new Vector3(0f, 0.103f, 0f), Quaternion.LookRotation(Vector3.down, Vector3.forward));
            var port = portGo.AddComponent<Trocar>();
            var toolGo = new GameObject("grasper");
            _created.Add(toolGo);
            var tip = new GameObject("tip").transform;
            tip.SetParent(toolGo.transform, false);
            tip.localPosition = new Vector3(0f, 0f, 0.3f);
            var tool = toolGo.AddComponent<LapInstrument>();
            tool.Tip = tip;
            tool.Port = port;
            Vector3 pivot = portGo.transform.position;
            Vector3 tipAt = c + new Vector3(0.002f, -0.104f, 0.001f);
            tool.PlaceTip(tipAt, pivot, Vector3.forward);
            var giveGo = new GameObject("give");
            _created.Add(giveGo);
            var give = giveGo.AddComponent<OrganGive>();
            give.Clearance = clear;
            give.Lining = lining;
            give.Wall.Add(wall);
            give.Tools.Add(tool);
            give.Back = Vector3.forward;
            yield return new WaitForSeconds(1f);
            Assert.AreNotSame(liningBuilt, lining.sharedMesh, "the lining pushed: a copy of its mesh is shown");
            Assert.AreNotSame(wallBuilt, wall.sharedMesh, "the slab behind it too");
            float r = tool.ShaftRadius + give.Gap;
            Vector3 a = pivot + Vector3.down * 0.015f, b = tool.Tip.position;
            Vector3[] lv = lining.sharedMesh.vertices, wv = wall.sharedMesh.vertices;
            float least = float.MaxValue, roofMoved = 0f, floorUnder = float.MaxValue, slabUnder = float.MaxValue;
            for (int i = 0; i < lv.Length; i++)
            {
                Vector3 ab = b - a;
                float t = Mathf.Clamp01(Vector3.Dot(lv[i] - a, ab) / ab.sqrMagnitude);
                least = Mathf.Min(least, (lv[i] - (a + ab * t)).magnitude);
                if (liningAt[i].y > c.y + 0.05f) roofMoved = Mathf.Max(roofMoved, (lv[i] - liningAt[i]).magnitude);
                Vector2 off = new Vector2(lv[i].x - b.x, lv[i].z - b.z);
                if (liningAt[i].y < c.y - 0.05f && off.magnitude < 0.003f) floorUnder = Mathf.Min(floorUnder, lv[i].y);
            }
            float slabMoved = 0f;
            for (int i = 0; i < wv.Length; i++)
            {
                Vector2 off = new Vector2(wv[i].x - b.x, wv[i].z - b.z);
                if (wallAt[i].y > c.y - 0.11f && off.magnitude < 0.003f) { slabUnder = Mathf.Min(slabUnder, wv[i].y); slabMoved = Mathf.Max(slabMoved, wallAt[i].y - wv[i].y); }
            }
            Debug.Log("[Surgeo] Lining give test: least distance of the lining from the shaft " + (least * 1000f).ToString("0.0") + " mm (radius and gap " + (r * 1000f).ToString("0.0") + " mm), the floor under the tip " + ((b.y - floorUnder) * 1000f).ToString("0.0") + " mm below it, the slab " + ((floorUnder - slabUnder) * 1000f).ToString("0.0") + " mm under the floor (moved " + (slabMoved * 1000f).ToString("0.0") + " mm), the roof moved " + (roofMoved * 1000f).ToString("0.0") + " mm; push " + (give.LargestLiningPush * 1000f).ToString("0.0") + " mm, left " + (give.LargestLiningLeft * 1000f).ToString("0.0") + " mm.");
            Assert.Greater(least, r - 0.0015f, "no part of the lining in the shaft");
            Assert.Greater(b.y - floorUnder, r - 0.0015f, "the floor is pushed ahead of the tip");
            Assert.Greater(floorUnder - slabUnder, 0.003f, "the slab still lies behind the floor");
            Assert.Greater(slabMoved, 0.006f, "the slab went with the floor");
            Assert.Less(roofMoved, 0.0005f, "the roof where the shaft comes in stays");
            Assert.Less(give.LargestLiningLeft, 0.001f);
            // Drawn up into the cavity: the lining and the slab come back, their built meshes shown again.
            tool.PlaceTip(c + new Vector3(0.002f, 0.05f, 0.001f), pivot, Vector3.forward);
            yield return new WaitForSeconds(3f);
            Assert.AreSame(liningBuilt, lining.sharedMesh, "the lining given back");
            Assert.AreSame(wallBuilt, wall.sharedMesh, "the slab given back");
            Assert.AreEqual(0, give.PushedOrgans);
        }

        [UnityTest]
        public IEnumerator AnOrganThatHidesTheTargetIsPutOffTheLineOfSight()
        {
            // A round organ 6 cm across between the lens at (0, 1, 0) and a point 20 cm on, 5 mm off the line: it goes off
            // the line of sight (across it, not on along it towards the target), and back when the sight is cleared.
            MeshData sphere = ProceduralMeshes.IcoSphere(0.03f, 3);
            Vector3 at = new Vector3(0.005f, 1f, 0.1f);
            var sp = new Vector3[sphere.Positions.Length];
            for (int i = 0; i < sp.Length; i++) sp[i] = CoreConvert.ToVector3(sphere.Positions[i]) + at;
            MeshFilter organ = Static("organ", sp, sphere.Triangles);
            Mesh built = organ.sharedMesh;
            var giveGo = new GameObject("give");
            _created.Add(giveGo);
            var give = giveGo.AddComponent<OrganGive>();
            give.Organs.Add(organ);
            give.Back = Vector3.down;
            Vector3 lens = new Vector3(0f, 1f, 0f), to = new Vector3(0f, 1f, 0.2f);
            give.SetSight(lens, to, 0.006f);
            yield return new WaitForSeconds(1f);
            Assert.AreNotSame(built, organ.sharedMesh, "pushed");
            Assert.IsTrue(give.SightPushing);
            Vector3[] v = organ.sharedMesh.vertices;
            float least = float.MaxValue, alongMoved = 0f;
            Vector3 centre = Vector3.zero;
            for (int i = 0; i < v.Length; i++)
            {
                Vector3 ab = to - lens;
                float t = Mathf.Clamp01(Vector3.Dot(v[i] - lens, ab) / ab.sqrMagnitude);
                least = Mathf.Min(least, (v[i] - (lens + ab * t)).magnitude);
                centre += v[i];
                alongMoved = Mathf.Max(alongMoved, Mathf.Abs(v[i].z - sp[i].z));
            }
            centre /= v.Length;
            Debug.Log("[Surgeo] Sight test: least distance from the line of sight " + (least * 1000f).ToString("0.0") + " mm, organ moved " + ((centre - at) * 1000f).ToString("F1") + " mm, most along the line " + (alongMoved * 1000f).ToString("0.0") + " mm.");
            Assert.Greater(least, 0.006f - 0.0015f, "off the line of sight");
            Assert.Greater(centre.x - at.x, 0.01f, "across it, off its nearer side (+x)");
            Assert.Less(alongMoved, 0.002f, "not on along it towards the target");
            give.ClearSight();
            yield return new WaitForSeconds(3f);
            Assert.AreSame(built, organ.sharedMesh, "given back");
        }

        /// <summary>A box from lo to hi, its faces in cells of about step metres.</summary>
        MeshFilter Box(string name, Vector3 lo, Vector3 hi, float step)
        {
            var pos = new List<Vector3>();
            var tris = new List<int>();
            Vector3 d = hi - lo;
            Grid(pos, tris, lo, Vector3.right, Vector3.up, d.x, d.y, step);
            Grid(pos, tris, new Vector3(lo.x, lo.y, hi.z), Vector3.right, Vector3.up, d.x, d.y, step);
            Grid(pos, tris, lo, Vector3.right, Vector3.forward, d.x, d.z, step);
            Grid(pos, tris, new Vector3(lo.x, hi.y, lo.z), Vector3.right, Vector3.forward, d.x, d.z, step);
            Grid(pos, tris, lo, Vector3.up, Vector3.forward, d.y, d.z, step);
            Grid(pos, tris, new Vector3(hi.x, lo.y, lo.z), Vector3.up, Vector3.forward, d.y, d.z, step);
            return Static(name, pos.ToArray(), tris.ToArray());
        }

        [UnityTest]
        public IEnumerator AnOrganNextToAPushedOneMovesWithItAtTheSeam()
        {
            // Two sections of an organ side by side, touching at x = 0, and a shaft through the left one 8 mm from the
            // seam: the left one goes left (its nearer side), and the right one's face at the seam goes with it (no gap
            // opens between them), while its far side stays.
            MeshFilter a = Box("left section", new Vector3(-0.03f, 0.97f, 0.08f), new Vector3(0f, 1.03f, 0.14f), 0.003f);
            MeshFilter b = Box("right section", new Vector3(0f, 0.97f, 0.08f), new Vector3(0.03f, 1.03f, 0.14f), 0.003f);
            Vector3[] bAt = b.sharedMesh.vertices;
            var portGo = new GameObject("port");
            _created.Add(portGo);
            portGo.transform.SetPositionAndRotation(new Vector3(-0.008f, 1f, 0f), Quaternion.LookRotation(Vector3.forward, Vector3.up));
            var port = portGo.AddComponent<Trocar>();
            var toolGo = new GameObject("grasper");
            _created.Add(toolGo);
            var tip = new GameObject("tip").transform;
            tip.SetParent(toolGo.transform, false);
            tip.localPosition = new Vector3(0f, 0f, 0.3f);
            var tool = toolGo.AddComponent<LapInstrument>();
            tool.Tip = tip;
            tool.Port = port;
            tool.PlaceTip(new Vector3(-0.008f, 1f, 0.16f), portGo.transform.position, Vector3.up);
            var giveGo = new GameObject("give");
            _created.Add(giveGo);
            var give = giveGo.AddComponent<OrganGive>();
            give.Organs.Add(a);
            give.Organs.Add(b);
            give.Tools.Add(tool);
            give.Back = Vector3.down;
            yield return new WaitForSeconds(1f);
            Vector3[] av = a.sharedMesh.vertices, bv = b.sharedMesh.vertices;
            // The seam near the shaft: the left section's right face and the right section's left face at y 1, z 0.11.
            float aRight = float.MinValue, bLeft = float.MaxValue, bFar = 0f;
            foreach (Vector3 v in av) if (Mathf.Abs(v.y - 1f) < 0.002f && Mathf.Abs(v.z - 0.11f) < 0.002f) aRight = Mathf.Max(aRight, v.x);
            for (int i = 0; i < bv.Length; i++)
            {
                if (Mathf.Abs(bAt[i].y - 1f) < 0.002f && Mathf.Abs(bAt[i].z - 0.11f) < 0.002f && bAt[i].x < 0.001f) bLeft = Mathf.Min(bLeft, bv[i].x);
                if (bAt[i].x > 0.029f) bFar = Mathf.Max(bFar, (bv[i] - bAt[i]).magnitude);
            }
            Debug.Log("[Surgeo] Seam test: the left section's face at the seam " + (aRight * 1000f).ToString("0.0") + " mm, the right section's " + (bLeft * 1000f).ToString("0.0") + " mm (gap " + ((bLeft - aRight) * 1000f).ToString("0.0") + " mm), its far side moved " + (bFar * 1000f).ToString("0.0") + " mm; push " + (give.LargestPush * 1000f).ToString("0.0") + " mm.");
            Assert.Less(aRight, -0.008f, "the left section went left, off the shaft");
            Assert.Less(bLeft - aRight, 0.0015f, "no gap at the seam");
            Assert.Less(bFar, 0.0005f, "the right section's far side stays");
        }

        [Test]
        public void ShaftColliderStopsShortOfTheJaws()
        {
            // A grasper's shaft from 10 cm to its hinge at 43 cm: the capsule round it ends 4 mm short of the hinge and is
            // the shaft's radius and a little more; the instrument is a kinematic body.
            var go = new GameObject("grasper");
            _created.Add(go);
            var hinge = new GameObject("Jaws").transform;
            hinge.SetParent(go.transform, false);
            hinge.localPosition = new Vector3(0f, 0f, 0.43f);
            var jaw = new GameObject("Jaw A").transform;
            jaw.SetParent(hinge, false);
            var tip = new GameObject("Tip").transform;
            tip.SetParent(go.transform, false);
            tip.localPosition = new Vector3(0f, 0f, 0.439f);
            var inst = go.AddComponent<LapInstrument>();
            inst.Tip = tip;
            inst.JawA = jaw;
            CapsuleCollider cap = inst.AddShaftCollider(0.1f, 0.004f);
            Assert.AreEqual(2, cap.direction);
            Assert.AreEqual(0.43f - 0.004f, cap.center.z + 0.5f * cap.height - cap.radius, 1e-5f, "ends 4 mm short of the hinge");
            Assert.AreEqual(0.1f, cap.center.z - 0.5f * cap.height + cap.radius, 1e-5f, "from 10 cm");
            Assert.Greater(cap.radius, inst.ShaftRadius);
            Assert.IsTrue(go.GetComponent<Rigidbody>().isKinematic);
            Assert.AreSame(cap, inst.AddShaftCollider(), "one collider");
        }

        [Test]
        public void SurfaceProbeMeasuresASegmentAgainstATriangle()
        {
            // A triangle in the plane z = 0; a segment through it, one 3 mm above it, one beside its edge, one past a corner.
            Vector3 a = new Vector3(0f, 0f, 0f), b = new Vector3(0.01f, 0f, 0f), c = new Vector3(0f, 0.01f, 0f);
            Assert.AreEqual(0f, Demo.SurfaceGeometry.SegmentTriangleDistanceSq(new Vector3(0.002f, 0.002f, -0.01f), new Vector3(0.002f, 0.002f, 0.01f), a, b, c, out Vector3 at), 1e-12f, "crosses");
            Assert.AreEqual(0f, at.z, 1e-6f);
            Assert.AreEqual(0.003f * 0.003f, Demo.SurfaceGeometry.SegmentTriangleDistanceSq(new Vector3(-0.01f, 0.002f, 0.003f), new Vector3(0.02f, 0.002f, 0.003f), a, b, c, out _), 1e-10f, "parallel, 3 mm above");
            Assert.AreEqual(0.002f * 0.002f, Demo.SurfaceGeometry.SegmentTriangleDistanceSq(new Vector3(0.002f, -0.002f, -0.01f), new Vector3(0.002f, -0.002f, 0.01f), a, b, c, out _), 1e-10f, "beside the edge y = 0");
            float d = Mathf.Sqrt(Demo.SurfaceGeometry.SegmentTriangleDistanceSq(new Vector3(0.013f, -0.004f, 0f), new Vector3(0.013f, -0.004f, 0.01f), a, b, c, out _));
            Assert.AreEqual(0.005f, d, 1e-6f, "past the corner b (3 and 4 mm off it)");
        }

        [Test]
        public void CannulaGoesDeeperAndStillStartsAtTheSkin()
        {
            // A trocar fully in with its cannula 12 mm deeper than its InsideLength: the body (and the cannula's end) is
            // 12 mm farther in, the tip 52 mm past the pivot; at Insertion 0 the obturator's tip is at the skin as before.
            var go = new GameObject("port");
            _created.Add(go);
            var body = new GameObject("Body").transform;
            body.SetParent(go.transform, false);
            var port = go.AddComponent<Trocar>();
            port.Body = body;
            port.InsideLength = 0.04f;
            port.PivotDepth = 0.015f;
            port.ObturatorTip = 0.012f;
            port.Deeper = 0.012f;
            port.Insertion = 1f;
            port.ObturatorOut = 1f;
            port.Apply();
            Assert.AreEqual(0.052f, port.Inside, 1e-6f);
            Assert.AreEqual(0.012f, body.localPosition.z, 1e-6f, "the body 12 mm farther in");
            Assert.AreEqual(0.052f, Vector3.Dot(port.TipPosition - go.transform.position, go.transform.forward), 1e-5f, "the cannula's end");
            port.Insertion = 0f;
            port.ObturatorOut = 0f;
            port.Apply();
            Assert.AreEqual(-0.015f, Vector3.Dot(port.TipPosition - go.transform.position, go.transform.forward), 1e-5f, "the obturator's tip at the skin");
            Assert.AreEqual(-(0.04f + 0.012f + 0.015f), body.localPosition.z, 1e-5f, "the body where it started without Deeper");
        }

        [UnityTest]
        public IEnumerator OrganGivesWayToAShaftAndComesBack()
        {
            // A round organ 6 cm across at (0, 1, 0.1) and a grasper through a port at (0, 1, 0) whose shaft goes right
            // through it 8 mm to the right of its middle: the organ goes left (its nearer side is the right), off the
            // shaft, and comes back when the grasper is drawn back.
            MeshData sphere = ProceduralMeshes.IcoSphere(0.03f, 3);
            Vector3 at = new Vector3(0f, 1f, 0.1f);
            var sp = new Vector3[sphere.Positions.Length];
            for (int i = 0; i < sp.Length; i++) sp[i] = CoreConvert.ToVector3(sphere.Positions[i]) + at;
            MeshFilter organ = Static("organ", sp, sphere.Triangles);
            Mesh built = organ.sharedMesh;
            var portGo = new GameObject("port");
            _created.Add(portGo);
            portGo.transform.SetPositionAndRotation(new Vector3(0f, 1f, 0f), Quaternion.LookRotation(Vector3.forward, Vector3.up));
            var port = portGo.AddComponent<Trocar>();
            var toolGo = new GameObject("grasper");
            _created.Add(toolGo);
            var tip = new GameObject("tip").transform;
            tip.SetParent(toolGo.transform, false);
            tip.localPosition = new Vector3(0f, 0f, 0.3f);
            var tool = toolGo.AddComponent<LapInstrument>();
            tool.Tip = tip;
            tool.Port = port;
            Vector3 pivot = portGo.transform.position;
            tool.PlaceTip(new Vector3(0.008f, 1f, 0.14f), pivot, Vector3.up);
            var giveGo = new GameObject("give");
            _created.Add(giveGo);
            var give = giveGo.AddComponent<OrganGive>();
            give.Organs.Add(organ);
            give.Tools.Add(tool);
            give.Back = Vector3.down;
            yield return new WaitForSeconds(1f);
            Assert.AreNotSame(built, organ.sharedMesh, "pushed: a copy of the mesh is shown");
            Vector3[] v = organ.sharedMesh.vertices;
            float r = tool.ShaftRadius + give.Gap;
            Vector3 a = pivot + tool.transform.forward * give.WallDepth, b = tool.Tip.position;
            float least = float.MaxValue;
            Vector3 centre = Vector3.zero;
            foreach (Vector3 p in v)
            {
                Vector3 ab = b - a;
                float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / ab.sqrMagnitude);
                least = Mathf.Min(least, (p - (a + ab * t)).magnitude);
                centre += p;
            }
            centre /= v.Length;
            Debug.Log("[Surgeo] OrganGive test: least distance from the shaft " + (least * 1000f).ToString("0.0") + " mm (shaft radius and gap " + (r * 1000f).ToString("0.0") + " mm), organ moved " + ((centre - at) * 1000f).ToString("F1") + " mm, push " + (give.LargestPush * 1000f).ToString("0.0") + " mm, left " + (give.LargestLeft * 1000f).ToString("0.0") + " mm.");
            Assert.Greater(least, r - 0.0015f, "no part of the organ in the shaft");
            Assert.Less(centre.x - at.x, -0.006f, "the organ went left, off its nearer side");
            Assert.Less(give.LargestLeft, 0.001f);
            // Drawn back in front of the organ: it comes back and the built mesh is shown again.
            tool.PlaceTip(new Vector3(0.008f, 1f, 0.04f), pivot, Vector3.up);
            yield return new WaitForSeconds(3f);
            Assert.AreSame(built, organ.sharedMesh, "given back");
            Assert.AreEqual(0, give.PushedOrgans);
        }
    }
}

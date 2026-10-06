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
    }
}

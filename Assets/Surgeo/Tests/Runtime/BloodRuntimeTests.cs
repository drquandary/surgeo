using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;
using UnityEngine;
using UnityEngine.TestTools;

namespace Surgeo.Tests
{
    /// <summary>
    /// PlayMode tests of the drawn blood: an uncut patch stays dry; a cut opens wound walls that bleed (TissueBleeding),
    /// the blood runs down the walls, only the cut makes blood, and it reaches the renderer's vertex colours with the
    /// signature the shader looks for; an instrument dipped into the wound picks up blood from its tip (InstrumentBlood).
    /// </summary>
    public class BloodRuntimeTests
    {
        private readonly List<GameObject> _created = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _created) if (go != null) Object.Destroy(go);
            _created.Clear();
        }

        private LayeredTissueBody Patch(Vector3 position, out TissueBleeding bleeding)
        {
            var go = new GameObject("bleeding patch");
            _created.Add(go);
            go.SetActive(false);
            go.transform.position = position;
            go.AddComponent<MeshFilter>();
            go.AddComponent<MeshRenderer>();
            var body = go.AddComponent<SoftBodyObject>();
            body.Substeps = 6;
            body.SimulateWhenInvisible = true;
            body.CollisionLayers = 0;
            var tissue = go.AddComponent<LayeredTissueBody>();
            tissue.Width = 0.06f;
            tissue.Length = 0.04f;
            tissue.Spacing = 0.004f;
            tissue.BuildOnStart = false;
            bleeding = go.AddComponent<TissueBleeding>();
            // Fast bleeding and a thin wall coat, so the blood runs within the few seconds of a test.
            bleeding.BleedRate = 0.6f;
            bleeding.WallHold = 0.02f;
            go.SetActive(true);
            tissue.Build();
            return tissue;
        }

        /// <summary>A 30 mm incision along x through the skin and into the fat (15 mm deep).</summary>
        private static int Incise(LayeredTissueBody tissue)
        {
            SoftBodyObject body = tissue.Body;
            int cuts = 0;
            for (int k = 0; k < 30; k++)
            {
                float x0 = -0.015f + k * 0.001f, x1 = x0 + 0.001f, z = 0.0007f, depth = 0.015f;
                Transform t = body.transform;
                Vector3 b0 = t.TransformPoint(new Vector3(x0, 0.02f, z)), t0 = t.TransformPoint(new Vector3(x0, -depth, z));
                Vector3 b1 = t.TransformPoint(new Vector3(x1, 0.02f, z)), t1 = t.TransformPoint(new Vector3(x1, -depth, z));
                BladeSweep sweep = BladeSweep.FromSegments(CoreConvert.ToVec3(b0), CoreConvert.ToVec3(t0), CoreConvert.ToVec3(b1), CoreConvert.ToVec3(t1), 1f / 60f);
                if (body.ApplyCut(in sweep, out CutResult result)) cuts++;
            }
            return cuts;
        }

        private static IEnumerator Wait(float seconds)
        {
            float t0 = Time.time;
            while (Time.time - t0 < seconds) yield return null;
        }

        [UnityTest]
        public IEnumerator CutWoundBleedsRunsDownAndColoursTheVertices()
        {
            LayeredTissueBody tissue = Patch(new Vector3(2f, 1f, 0f), out TissueBleeding bleeding);
            for (int i = 0; i < 10; i++) yield return null;
            Assert.AreEqual(0, bleeding.SourceCount, "an uncut patch does not bleed");
            Assert.AreEqual(0.0, bleeding.Film.Total(), 1e-9, "and stays dry");
            Color32[] dry = tissue.TissueRenderer.Mesh.colors32;
            Assert.AreEqual(tissue.TissueRenderer.VertexCount, dry.Length, "the renderer writes a colour per vertex");
            foreach (Color32 c in dry) Assert.AreEqual(255, c.r, "no blood in the colours");

            // Blade steps shorter than the tissue's MinCutAdvance are gathered, so fewer cuts than steps.
            Assert.Greater(Incise(tissue), 10, "the steps cut");
            Assert.AreEqual(1, tissue.Model.Incisions.Count, "one incision");
            yield return Wait(2.5f);

            BloodFilm film = bleeding.Film;
            Vec3[] pos = tissue.Body.State.Positions;
            Debug.Log("Surgeo test: " + bleeding.Summary());
            Assert.Greater(bleeding.SourceCount, 20, "the wound walls bleed");
            Assert.Greater(film.Total(), 0.5, "blood on the wound");
            Assert.AreEqual(film.Bled - film.Dripped, film.Total(), 1e-2, "blood comes only from the cut and leaves only by drips");

            // The blood runs down: its mean height is below the mean height of the bleeding points.
            double sourceY = 0, sourceN = 0, bloodY = 0, blood = 0;
            for (int i = 0; i < film.Count; i++)
            {
                if (film.Rate(i) > 0f) { sourceY += pos[i].y; sourceN++; }
                bloodY += film.Amount[i] * pos[i].y;
                blood += film.Amount[i];
            }
            sourceY /= sourceN; bloodY /= blood;
            Debug.Log("Surgeo test: mean height of the bleeding points " + (sourceY * 1000).ToString("0.00") + " mm, of the blood " + (bloodY * 1000).ToString("0.00") + " mm (simulation space)");
            Assert.Less(bloodY, sourceY - 0.0005, "the blood collects lower than where it comes from");

            // Vertex colours: the shader's signature everywhere, blood near the cut, dry skin far from it.
            LayeredTissueRenderer r = tissue.TissueRenderer;
            Color32[] colors = r.Mesh.colors32;
            Vector3[] vertices = r.Mesh.vertices;
            Assert.AreEqual(r.VertexCount, colors.Length);
            int bloody = 0, farDryChecked = 0;
            for (int v = 0; v < colors.Length; v++)
            {
                Color32 c = colors[v];
                Assert.AreEqual(128, c.g); Assert.AreEqual(64, c.b); Assert.AreEqual(191, c.a);
                if (c.r < 230) bloody++;
                if (Mathf.Abs(vertices[v].z) > 0.015f && vertices[v].y > -0.0005f) { Assert.AreEqual(255, c.r, "skin far from the cut is dry"); farDryChecked++; }
            }
            Assert.Greater(bloody, 20, "bloody vertices");
            Assert.Greater(farDryChecked, 10);
        }

        [UnityTest]
        public IEnumerator InstrumentPicksUpBloodFromTheWound()
        {
            Shader shader = Shader.Find("Surgeo/TissueHDRP");
            if (shader == null) { Assert.Ignore("Surgeo/TissueHDRP is not available (HDRP not set up)."); yield break; }
            LayeredTissueBody tissue = Patch(new Vector3(-2f, 1f, 0f), out TissueBleeding bleeding);
            for (int i = 0; i < 5; i++) yield return null;
            Assert.Greater(Incise(tissue), 10);
            yield return Wait(2f);

            // A thin rod standing in the middle of the wound: 20 mm long, from 5 mm above the skin to 15 mm deep.
            var rod = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _created.Add(rod);
            Object.Destroy(rod.GetComponent<Collider>());
            rod.transform.position = tissue.transform.TransformPoint(new Vector3(0f, -0.005f, 0.0007f));
            rod.transform.localScale = new Vector3(0.0015f, 0.02f, 0.0015f);
            var material = new Material(shader);
            rod.GetComponent<MeshRenderer>().sharedMaterial = material;
            var blood = rod.AddComponent<InstrumentBlood>();
            var part = new InstrumentBlood.Part { Renderer = rod.GetComponent<MeshRenderer>(), Axis = Vector3.down, Length = 1f };
            blood.Parts = new[] { part };
            yield return Wait(1f);

            Debug.Log("Surgeo test: " + blood.Summary() + "; " + bleeding.Summary());
            Assert.Greater(part.Covered, 0.004f, "the rod is bloody from its tip up");
            Assert.Less(part.Covered, 0.0201f);
            Assert.Greater(part.Amount, 0f);
            Material own = part.Renderer.material;
            Assert.Greater(own.GetFloat("_SurgeoBloodAmount"), 0f, "the band is switched on");
            Assert.Less(own.GetVector("_SurgeoBloodAxis").w, 0.5f, "and starts above the tip");
            Object.Destroy(material);
        }
    }
}

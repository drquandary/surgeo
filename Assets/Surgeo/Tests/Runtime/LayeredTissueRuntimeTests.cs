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
    /// PlayMode tests of the layered tissue in Unity: LayeredTissueBody builds the model and hands it to a
    /// SoftBodyObject (Burst solver), a blade sweep through SoftBodyObject.ApplyCut goes to the layered cutter, the
    /// renderer shows the wound walls per layer, the solver keeps running on the changed constraints, the skin pre
    /// tension opens the wound and retractor style grips hold one wound edge.
    /// </summary>
    public class LayeredTissueRuntimeTests
    {
        private readonly List<GameObject> _created = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _created) if (go != null) Object.Destroy(go);
            _created.Clear();
        }

        private LayeredTissueBody Patch(Vector3 position)
        {
            var go = new GameObject("layered patch");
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
            go.SetActive(true);
            tissue.Build();
            return tissue;
        }

        /// <summary>A vertical blade (base 20 mm above the surface, tip depth below it) from local (x0, z0) to (x1, z1), in world space.</summary>
        private static BladeSweep Sweep(Transform patch, float x0, float z0, float x1, float z1, float depth)
        {
            Vector3 b0 = patch.TransformPoint(new Vector3(x0, 0.02f, z0)), t0 = patch.TransformPoint(new Vector3(x0, -depth, z0));
            Vector3 b1 = patch.TransformPoint(new Vector3(x1, 0.02f, z1)), t1 = patch.TransformPoint(new Vector3(x1, -depth, z1));
            return BladeSweep.FromSegments(CoreConvert.ToVec3(b0), CoreConvert.ToVec3(t0), CoreConvert.ToVec3(b1), CoreConvert.ToVec3(t1), 1f / 60f);
        }

        [UnityTest]
        public IEnumerator CutThroughTheBodyOpensAWoundWithWalls()
        {
            LayeredTissueBody tissue = Patch(new Vector3(0f, 1f, 0f));
            SoftBodyObject body = tissue.Body;
            Assert.IsTrue(body.IsReady, "the body runs with the external renderer");
            Assert.AreSame(tissue, body.CutHandler);
            Assert.IsNotNull(tissue.TissueRenderer);
            Assert.IsNull(tissue.Model.Validate());
            // Every tetrahedron carries its layer (the asset went through the serializer, which drops the field).
            var layers = new HashSet<int>();
            for (int i = 0; i < body.State.Volume.Count; i++) layers.Add(body.State.Volume.Items[i].Layer);
            Assert.AreEqual(4, layers.Count, "skin, fat, fascia and muscle tetrahedra");
            int skinWallsBefore = tissue.TissueRenderer.TriangleCount(1);
            Assert.Greater(tissue.TissueRenderer.TriangleCount(0), 0, "the skin is drawn");

            for (int i = 0; i < 20; i++) yield return new WaitForFixedUpdate();
            // 1 mm blade steps along x at z = 0.7 mm, 6 mm deep (through the skin).
            int cuts = 0;
            for (int k = 0; k < 30; k++)
            {
                float x0 = -0.015f + k * 0.001f;
                BladeSweep sweep = Sweep(body.transform, x0, 0.0007f, x0 + 0.001f, 0.0007f, 0.006f);
                if (body.ApplyCut(in sweep, out CutResult result)) cuts++;
            }
            Assert.Greater(cuts, 20, "the steps cut");
            Assert.AreEqual(1, tissue.Model.Incisions.Count, "one incision");
            Assert.IsNull(tissue.Model.Validate());
            IncisionRecord rec = tissue.Model.Incisions.Incisions[0];
            for (int i = 1; i < rec.Count - 1; i++) Assert.IsTrue(rec.IsOpen(i), "no bridge at point " + i);
            tissue.TissueRenderer.Refresh();
            Assert.Greater(tissue.TissueRenderer.TriangleCount(1), skinWallsBefore, "skin wound walls are drawn");
            Assert.Greater(tissue.TissueRenderer.Mesh.subMeshCount, 4);

            // The solver keeps running on the rebuilt constraints; the pre tensioned skin opens the wound.
            for (int i = 0; i < 90; i++) yield return new WaitForFixedUpdate();
            for (int i = 0; i < body.State.ParticleCount; i++) Assert.IsTrue(body.State.Positions[i].IsFinite, "particle " + i);
            float gap = tissue.WoundGap(rec, out float max);
            Debug.Log("Surgeo test: layered wound gap " + (gap * 1000f).ToString("0.00") + " mm (max " + (max * 1000f).ToString("0.00") + " mm), backend " + body.BackendName);
            Assert.Greater(gap, 0.0008f, "the wound gapes");
            Assert.Less(max, 0.01f, "and does not explode");
            Assert.AreEqual(0, tissue.Model.CountInvertedTets(), "no inverted tetrahedra");
        }

        /// <summary>
        /// A 10 mm incision (skin cut through, fat opened to level 2), one wound edge gripped and pulled 5 mm: that edge
        /// follows, the other stays nearly where it was. Run with the parallel (coloured) and the single threaded
        /// constraint solve of the Burst backend.
        /// </summary>
        [UnityTest]
        public IEnumerator GripOnOneWoundEdgePullsOnlyThatEdge() => Grip(true);

        [UnityTest]
        public IEnumerator GripOnOneWoundEdgePullsOnlyThatEdgeSerialSolve() => Grip(false);

        private IEnumerator Grip(bool parallel)
        {
            LayeredTissueBody tissue = Patch(new Vector3(0.5f, 1f, 0f));
            SoftBodyObject body = tissue.Body;
            body.ParallelConstraints = parallel;
            yield return new WaitForFixedUpdate();
            for (int k = 0; k < 30; k++)
            {
                float x0 = -0.015f + k * 0.001f;
                BladeSweep sweep = Sweep(body.transform, x0, 0.0005f, x0 + 0.001f, 0.0005f, 0.010f);
                body.ApplyCut(in sweep, out _);
            }
            IncisionRecord rec = tissue.Model.Incisions.Incisions[0];
            for (int i = 0; i < 30; i++) yield return new WaitForFixedUpdate();
            Vector3 centre = body.transform.position;
            int mid = rec.Count / 2;
            Vector3 a = body.GetParticleWorldPosition(tissue.Model.Node(rec.SideA[mid], 0));
            Vector3 b = body.GetParticleWorldPosition(tissue.Model.Node(rec.SideB[mid], 0));
            Vector3 away = Vector3.ProjectOnPlane(a - b, Vector3.up).normalized;
            LayeredTissueBody.WoundRetraction grip = tissue.GripWoundEdge(rec, 0, centre, 0.015f, 777);
            Assert.Greater(grip.Count, 10, "the grip holds particles of one edge");
            // Diagnostics: no held particle may belong to the other edge's columns (above the cut depth).
            var otherSide = new HashSet<int>();
            for (int i = 0; i < rec.Count; i++)
                if (rec.IsOpen(i))
                    for (int l = 0; l < rec.Levels[i]; l++) otherSide.Add(tissue.Model.Node(rec.SideB[i], l));
            int heldOther = 0;
            foreach (var h in grip.Held) if (otherSide.Contains(h.particle)) heldOther++;
            Debug.Log("Surgeo test: grip " + grip.Count + " particles (" + heldOther + " of the other edge), edge A " + a.ToString("F4") + ", edge B " + b.ToString("F4") +
                      ", away " + away.ToString("F3") + ", gap " + ((a - b).magnitude * 1000f).ToString("0.00") + " mm, backend " + body.BackendName + ", fixed step " + Time.fixedDeltaTime);
            Assert.AreEqual(0, heldOther, "the grip holds nothing of the other edge");
            // Pull the grip 5 mm away from the wound, along the direction from the other edge to the gripped one.
            Vector3 aBefore = a, bBefore = b;
            for (int i = 1; i <= 60; i++)
            {
                tissue.SetRetraction(grip, away * (0.005f * i / 60f));
                yield return new WaitForFixedUpdate();
            }
            for (int i = 0; i < 30; i++) yield return new WaitForFixedUpdate();
            Vector3 aAfter = body.GetParticleWorldPosition(tissue.Model.Node(rec.SideA[mid], 0));
            Vector3 bAfter = body.GetParticleWorldPosition(tissue.Model.Node(rec.SideB[mid], 0));
            float movedA = Vector3.Dot(aAfter - aBefore, away), movedB = Vector3.Dot(bAfter - bBefore, away);
            Debug.Log("Surgeo test: " + (parallel ? "parallel" : "serial") + " solve: gripped edge moved " + (movedA * 1000f).ToString("0.00") + " mm, other edge " + (movedB * 1000f).ToString("0.00") + " mm, inverted " + tissue.Model.CountInvertedTets() + ", levels " + string.Join("", rec.Levels));
            Assert.Greater(movedA, 0.0035f, "the gripped edge follows the grip");
            Assert.Less(Mathf.Abs(movedB), movedA * 0.35f, "the other edge stays nearly where it was");
            Assert.LessOrEqual(tissue.Model.CountInvertedTets(), body.State.Volume.Count / 500, "at most 0.2 % inverted tetrahedra");
            tissue.ReleaseRetraction(grip);
            Assert.AreEqual(0, body.State.Attachments.Count);
            for (int i = 0; i < body.State.ParticleCount; i++) Assert.IsTrue(body.State.Positions[i].IsFinite);
        }
    }
}

using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Tissue;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Demo;
using Surgeo.Runtime;
using UnityEngine;
using UnityEngine.TestTools;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Tests
{
    /// <summary>
    /// PlayMode tests of the parts the full body appendectomy is made of: a cut across a sheet leaves two pieces
    /// (SoftBodyPieces), SoftBodyRestSupport lets released particles go, SoftBodyRegionAnchor pins only its region,
    /// KeepSourceNormals shades a body with its source normals at rest, and AppendectomyProcedure recognises a
    /// division and a removal on a plain soft body. Small procedural meshes keep them fast.
    /// </summary>
    public class SurgeryPartsTests
    {
        private readonly List<GameObject> _created = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _created) if (go != null) Object.Destroy(go);
            _created.Clear();
        }

        private SoftBodyObject Body(string name, MeshData data, SimulationMode mode, Vector3 position, bool keepNormals = false, int voxelResolution = 0)
        {
            var go = new GameObject(name);
            _created.Add(go);
            go.SetActive(false);
            go.transform.position = position;
            Mesh mesh = CoreConvert.ToUnityMesh(data);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>();
            var body = go.AddComponent<SoftBodyObject>();
            body.SourceMesh = mesh;
            body.Quality = QualityPreset.QuestLow;
            body.Resolution = ResolutionPreset.Low;
            if (keepNormals || voxelResolution > 0)
            {
                // The repair stage must keep the source normals for KeepSourceNormals to have them.
                BuildSettings settings = BuildSettings.ForQuality(QualityPreset.QuestLow);
                if (keepNormals) settings.RecalculateNormals = false;
                if (voxelResolution > 0) settings.VoxelResolution = voxelResolution;
                body.Resolution = ResolutionPreset.Custom;
                body.BuildSettings = settings;
            }
            body.Mode = mode;
            body.SimulateWhenInvisible = true;
            body.KeepSourceNormals = keepNormals;
            body.MaterialPreset = SoftBodyMaterialPreset.CreateFrom(MaterialPresetData.Liver());
            BuildReport report = body.Generate(mesh);
            Assert.IsTrue(report.Success, report.Summary());
            return body;
        }

        private static BladeSweep AcrossX(Bounds b, float x)
        {
            Vector3 c = b.center, e = b.extents * 1.5f + Vector3.one * 0.01f;
            return new BladeSweep(
                CoreConvert.ToVec3(new Vector3(x, c.y + e.y, c.z - e.z)), CoreConvert.ToVec3(new Vector3(x, c.y - e.y, c.z - e.z)),
                CoreConvert.ToVec3(new Vector3(x, c.y + e.y, c.z + e.z)), CoreConvert.ToVec3(new Vector3(x, c.y - e.y, c.z + e.z)),
                Vec3.UnitX, 0.5f, 5f, 3);
        }

        [UnityTest]
        public IEnumerator CutAcrossASheetLeavesTwoPieces()
        {
            SoftBodyObject body = Body("sheet", ProceduralMeshes.Plane(0.2f, 0.1f, 20, 10, "sheet"), SimulationMode.Surface, new Vector3(0f, 1f, 0f));
            body.gameObject.SetActive(true);
            yield return new WaitForFixedUpdate();
            var labels = new int[body.State.ParticleCount];
            Assert.AreEqual(1, SoftBodyPieces.Label(body.State, labels), "one piece before the cut");

            var cuttable = body.gameObject.AddComponent<CuttableObject>();
            cuttable.MaxTrianglesPerCut = 100000;
            var sweep = AcrossX(body.WorldBounds, 0.0013f);
            Assert.IsTrue(cuttable.TryCut(in sweep, 5f, out CutResult result), result != null ? result.Reason : "no result");
            labels = new int[body.State.ParticleCount];
            int pieces = SoftBodyPieces.Label(body.State, labels);
            Assert.AreEqual(2, pieces, "a full cut across the sheet makes two pieces");
            int[] sizes = SoftBodyPieces.Sizes(labels, pieces, body.State.ParticleCount);
            Assert.GreaterOrEqual(sizes[0], sizes[1], "largest piece first");
            Assert.Greater(sizes[1], body.State.ParticleCount / 4, "both halves are substantial");
            // Every particle left of the cut is in another piece than every particle right of it.
            int left = -1, right = -1;
            for (int i = 0; i < body.State.ParticleCount; i++)
            {
                float x = body.GetParticleWorldPosition(i).x;
                if (x < -0.02f) { if (left < 0) left = labels[i]; else Assert.AreEqual(left, labels[i]); }
                if (x > 0.02f) { if (right < 0) right = labels[i]; else Assert.AreEqual(right, labels[i]); }
            }
            Assert.AreNotEqual(left, right);
        }

        [UnityTest]
        public IEnumerator RestSupportLetsReleasedParticlesGo()
        {
            SoftBodyObject body = Body("held", ProceduralMeshes.Plane(0.2f, 0.2f, 10, 10, "held"), SimulationMode.Surface, new Vector3(0f, 1f, 0f));
            var support = body.gameObject.AddComponent<SoftBodyRestSupport>();
            support.Compliance = 1e-5f;
            body.gameObject.SetActive(true);
            yield return new WaitForFixedUpdate();
            int all = support.SupportedCount;
            Assert.AreEqual(body.State.ParticleCount, all, "every particle is supported");
            var right = new List<int>();
            for (int i = 0; i < body.State.ParticleCount; i++) if (body.GetParticleWorldPosition(i).x > 0.001f) right.Add(i);
            support.Release(right);
            Assert.AreEqual(right.Count, support.ReleasedCount);
            Assert.AreEqual(all - right.Count, support.SupportedCount);
            Assert.AreEqual(all - right.Count, body.State.Attachments.Count);
            for (int i = 0; i < 60; i++) yield return new WaitForFixedUpdate();
            // The held half stays, the released half sags under gravity.
            float heldY = float.MaxValue, freeY = float.MaxValue;
            for (int i = 0; i < body.State.ParticleCount; i++)
            {
                // Classify by the rest position: the released flap swings down about the middle line.
                Vector3 rest = body.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[i]));
                Vector3 w = body.GetParticleWorldPosition(i);
                if (rest.x < -0.05f) heldY = Mathf.Min(heldY, w.y);
                if (rest.x > 0.08f) freeY = Mathf.Min(freeY, w.y);
            }
            Assert.Greater(heldY, 0.995f, "supported particles stay at rest height");
            Assert.Less(freeY, heldY - 0.005f, "released particles fall");
            support.OnPatientReset();
            Assert.AreEqual(0, support.ReleasedCount, "a reset clears the released set");
        }

        [UnityTest]
        public IEnumerator RestSupportFollowShapeCarriesTheBodyWhole()
        {
            // A hollow body 4 cm across gripped at one side and the grip carried 4.5 cm: held at rest it stays where it
            // lay (the grip only stretches it); with FollowShape the held places go with it and it comes whole, in shape
            // (the gall bladder carried off its bed; let go of altogether, its wall crumpled).
            var results = new List<(float came, float outOfShape)>();
            foreach (bool follow in new[] { false, true })
            {
                SoftBodyObject body = Body(follow ? "follows" : "stays", ProceduralMeshes.Sphere(0.02f, 10, 20, "gall bladder"), SimulationMode.Surface, new Vector3(follow ? 1.3f : 1f, 1f, 0f));
                var support = body.gameObject.AddComponent<SoftBodyRestSupport>();
                support.Compliance = 0.05f;
                body.gameObject.SetActive(true);
                yield return new WaitForFixedUpdate();
                support.FollowShape = follow;
                SoftBodyState s = body.State;
                int n = s.ParticleCount;
                Vector3 centre = body.WorldBounds.center;
                int grip = GrabOwnerIds.Next();
                var far = new List<int>();
                var all = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    all.Add(i);
                    Vector3 w = body.GetParticleWorldPosition(i);
                    if (w.x < centre.x) far.Add(i);
                    if (w.x > centre.x + 0.0165f) body.AddAttachment(i, w, 0f, 1f, grip);
                }
                Assert.Greater(far.Count, 10);
                Vector3 farStart = MeanWorld(body, far);
                var carry = new Vector3(0.04f, 0.02f, 0f);
                Vector3 last = Vector3.zero;
                for (int k = 0; k < 100; k++)
                {
                    float t = Mathf.Clamp01((k + 1) / 50f);
                    Vector3 now = carry * (t * t * (3f - 2f * t));
                    Vector3 d = now - last;
                    last = now;
                    body.MoveAttachments(grip, p => p + d);
                    yield return new WaitForFixedUpdate();
                }
                Quat fit = Quat.Identity;
                Assert.IsTrue(RigidFit.Fit(s.Positions, s.RestPositions, all, n, ref fit, out Vec3 c, out Vec3 c0, 40));
                double sq = 0;
                for (int i = 0; i < n; i++) sq += (RigidFit.Place(s.RestPositions[i], fit, c, c0) - s.Positions[i]).LengthSq;
                results.Add((Vector3.Dot(MeanWorld(body, far) - farStart, carry.normalized), (float)System.Math.Sqrt(sq / n)));
            }
            Debug.Log($"[Surgeo] FollowShape: carried 44.7 mm; held at rest the far half came {results[0].came * 1000f:F1} mm ({results[0].outOfShape * 1000f:F2} mm out of shape), following {results[1].came * 1000f:F1} mm ({results[1].outOfShape * 1000f:F2} mm)");
            Assert.Greater(results[1].came, 0.6f * 0.0447f, "with FollowShape the far side comes with the grip");
            Assert.Less(results[1].outOfShape, 0.003f, "and the body keeps its shape");
            Assert.Less(results[0].came, 0.3f * 0.0447f, "held at rest it stays where it lay");
            Assert.Greater(results[0].outOfShape, results[1].outOfShape, "and the grip pulls it out of shape");
        }

        private static Vector3 MeanWorld(SoftBodyObject body, List<int> particles)
        {
            Vector3 sum = Vector3.zero;
            foreach (int i in particles) sum += body.GetParticleWorldPosition(i);
            return sum / particles.Count;
        }

        [UnityTest]
        public IEnumerator RestSupportHoldsASliverCutFreeNextToARimAnchor()
        {
            // Two blade passes across a rimmed sheet, close together and between two columns of particles: the sliver
            // between them is made of cut edge particles only. The rim anchor holds the original rim, the wound edges of
            // the halves stay free (so retractors can open them), and the sliver, whose particles have no inside
            // neighbour, gets the rest support instead of falling through (the flank artifact of the full body scene).
            SoftBodyObject body = Body("rimmed", ProceduralMeshes.Plane(0.2f, 0.1f, 20, 10, "rimmed"), SimulationMode.Surface, new Vector3(-0.5f, 1f, 0f));
            var rim = body.gameObject.AddComponent<SoftBodyRimAnchor>();
            var support = body.gameObject.AddComponent<SoftBodyRestSupport>();
            support.Compliance = 1e-3f;
            body.gameObject.SetActive(true);
            yield return new WaitForFixedUpdate();
            int rimCount = rim.PinnedCount;
            Assert.Greater(rimCount, 0, "the rim is pinned");
            Assert.AreEqual(body.State.ParticleCount - rimCount, support.SupportedCount, "every particle but the rim is supported");

            // Put both passes in the widest gap between particle columns near the middle of the sheet.
            var xs = new List<float>();
            for (int i = 0; i < body.State.ParticleCount; i++) xs.Add(body.GetParticleWorldPosition(i).x);
            xs.Sort();
            float gapStart = 0f, gapWidth = 0f;
            for (int i = 1; i < xs.Count; i++)
            {
                if (Mathf.Abs(xs[i] + 0.5f) > 0.05f) continue;
                if (xs[i] - xs[i - 1] > gapWidth) { gapWidth = xs[i] - xs[i - 1]; gapStart = xs[i - 1]; }
            }
            Assert.Greater(gapWidth, 0.003f, "a gap between particle columns");
            float x0 = gapStart + gapWidth * 0.35f, x1 = gapStart + gapWidth * 0.65f;

            var cuttable = body.gameObject.AddComponent<CuttableObject>();
            cuttable.MaxTrianglesPerCut = 100000;
            var sweepA = AcrossX(body.WorldBounds, x0);
            Assert.IsTrue(cuttable.TryCut(in sweepA, 5f, out CutResult a), a != null ? a.Reason : "no result");
            var sweepB = AcrossX(body.WorldBounds, x1);
            Assert.IsTrue(cuttable.TryCut(in sweepB, 5f, out CutResult b), b != null ? b.Reason : "no result");

            SoftBodyState s = body.State;
            int n = s.ParticleCount;
            var labels = new int[n];
            int pieces = SoftBodyPieces.Label(s, labels);
            Assert.GreaterOrEqual(pieces, 3, "two passes across the sheet leave two halves and a sliver");
            // The sliver: the pieces whose particles all rest between the passes (within 0.1 mm).
            var outside = new bool[pieces];
            for (int i = 0; i < n; i++)
            {
                float rx = body.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i])).x;
                if (rx < x0 - 0.0001f || rx > x1 + 0.0001f) outside[labels[i]] = true;
            }
            var sliver = new List<int>();
            for (int i = 0; i < n; i++) if (!outside[labels[i]]) sliver.Add(i);
            Assert.Greater(sliver.Count, 0, "a sliver between the passes");
            foreach (int p in sliver) Assert.IsTrue(support.IsSupported(p), "every particle of the sliver is supported");
            int interior = 0, freeEdges = 0;
            for (int i = 0; i < n; i++)
            {
                if ((s.Flags[i] & ParticleFlags.Boundary) == 0) interior++;
                else if ((s.Flags[i] & ParticleFlags.CutGenerated) != 0 && !support.IsSupported(i)) freeEdges++;
            }
            Assert.AreEqual(interior + support.EdgeOnlyCount + support.LooseParticleCount, support.SupportedCount, "inside particles plus the edge-only and loose ones, nothing else");
            Assert.Greater(freeEdges, 0, "the wound edges of the halves stay free (for retractors)");

            for (int i = 0; i < 60; i++) yield return new WaitForFixedUpdate();
            float worstDrop = 0f;
            foreach (int p in sliver) worstDrop = Mathf.Max(worstDrop, 1f - body.GetParticleWorldPosition(p).y);
            Assert.Less(worstDrop, 0.005f, "the sliver stays in place (worst drop " + (worstDrop * 1000f).ToString("0.0") + " mm, " + sliver.Count + " particles)");
            Assert.AreEqual(0, CountBelow(body, 0.95f), "nothing of the sheet falls away");
        }

        private static int CountBelow(SoftBodyObject body, float y)
        {
            int count = 0;
            for (int i = 0; i < body.State.ParticleCount; i++) if (body.GetParticleWorldPosition(i).y < y) count++;
            return count;
        }

        [UnityTest]
        public IEnumerator RegionAnchorPinsOnlyItsRegion()
        {
            SoftBodyObject body = Body("anchored", ProceduralMeshes.Plane(0.2f, 0.1f, 20, 10, "anchored"), SimulationMode.Surface, new Vector3(0.5f, 1f, 0f));
            var anchor = body.gameObject.AddComponent<SoftBodyRegionAnchor>();
            anchor.LocalCenter = new Vector3(-0.1f, 0f, 0f);
            anchor.Radius = 0.03f;
            var outside = body.gameObject.AddComponent<SoftBodyRegionAnchor>();
            outside.LocalCenter = new Vector3(-0.1f, 0f, 0f);
            outside.Radius = 0.03f;
            outside.Outside = true;
            outside.enabled = false;
            body.gameObject.SetActive(true);
            yield return new WaitForFixedUpdate();
            Assert.Greater(anchor.PinnedCount, 0);
            foreach (int p in anchor.PinnedParticles)
            {
                Vector3 local = body.transform.InverseTransformPoint(body.GetParticleWorldPosition(p));
                Assert.LessOrEqual((local - anchor.LocalCenter).magnitude, anchor.Radius + 1e-4f, "pinned particle " + p + " lies in the region");
            }
            outside.enabled = true;
            yield return new WaitForFixedUpdate();
            Assert.AreEqual(body.State.ParticleCount, anchor.PinnedCount + outside.PinnedCount, "inside and outside anchors split the particles");
            for (int i = 0; i < 40; i++) yield return new WaitForFixedUpdate();
            // The particles of the inside anchor have not moved from their rest positions.
            foreach (int p in anchor.PinnedParticles)
                Assert.Less(Vector3.Distance(body.GetParticleWorldPosition(p), body.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]))), 0.002f);
        }

        [UnityTest]
        public IEnumerator KeepSourceNormalsShadesWithTheSourceNormalsAtRest()
        {
            MeshData plane = ProceduralMeshes.Plane(0.2f, 0.2f, 8, 8, "tilted");
            Vec3 tilt = new Vec3(0.3f, 1f, 0.1f).Normalized;
            for (int i = 0; i < plane.Normals.Length; i++) plane.Normals[i] = tilt;
            SoftBodyObject keep = Body("keep", plane, SimulationMode.Surface, new Vector3(0f, 1f, 0f), true);
            SoftBodyObject plain = Body("plain", plane, SimulationMode.Surface, new Vector3(0.5f, 1f, 0f), false);
            keep.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = 1e-6f;
            plain.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = 1e-6f;
            keep.gameObject.SetActive(true);
            plain.gameObject.SetActive(true);
            for (int i = 0; i < 3; i++) yield return new WaitForFixedUpdate();
            Vector3 expected = CoreConvert.ToVector3(tilt);
            Vector3[] kn = keep.GetComponent<MeshFilter>().sharedMesh.normals;
            Vector3[] pn = plain.GetComponent<MeshFilter>().sharedMesh.normals;
            Assert.Greater(kn.Length, 0);
            for (int i = 0; i < kn.Length; i++) Assert.Greater(Vector3.Dot(kn[i].normalized, expected), 0.999f, "vertex " + i + " keeps the source normal");
            float plainDot = 1f;
            for (int i = 0; i < pn.Length; i++) plainDot = Mathf.Min(plainDot, Vector3.Dot(pn[i].normalized, Vector3.up));
            Assert.Greater(plainDot, 0.999f, "without the option the computed (flat) normal is used");
        }

        [UnityTest]
        public IEnumerator ProcedureRecognisesDivisionAndRemoval()
        {
            // A hollow tube standing in for the appendix wall (layered Shell, as in the full body scene): its open end at
            // y = 0 is the pinned base, the tip at y = 80 mm is closed. A blade across it at 25 mm divides it.
            var line = new List<Vec3>();
            var radii = new List<float>();
            for (int k = 0; k <= 8; k++) { line.Add(new Vec3(0f, 0.01f * k, 0f)); radii.Add(0.005f); }
            MeshData tube = HollowOrganMesh.Sweep(line, radii, 0.0015f, true, "tube");
            var go = new GameObject("appendix");
            _created.Add(go);
            go.SetActive(false);
            go.transform.position = new Vector3(0f, 1f, 0f);
            go.AddComponent<MeshFilter>();
            go.AddComponent<MeshRenderer>();
            // No camera sees the test object: it must simulate anyway (the full body scene sets this too).
            go.AddComponent<SoftBodyObject>().SimulateWhenInvisible = true;
            var wall = go.AddComponent<LayeredTissueBody>();
            wall.SurfaceMesh = CoreConvert.ToUnityMesh(tube);
            wall.Spec = LayeredTissueSpec.BowelWall();
            go.AddComponent<CuttableObject>().MaxTrianglesPerCut = 100000;
            var support = go.AddComponent<SoftBodyRestSupport>();
            support.Compliance = 0.05f;
            var procedureGo = new GameObject("procedure");
            _created.Add(procedureGo);
            procedureGo.SetActive(false);
            var procedure = procedureGo.AddComponent<AppendectomyProcedure>();
            procedure.Appendix = wall;
            procedure.RemovalDistance = 0.05f;
            procedure.CheckInterval = 1;
            go.SetActive(true);
            procedureGo.SetActive(true);
            for (int i = 0; i < 5; i++) yield return new WaitForFixedUpdate();
            Assert.IsNotNull(wall.Model, "the wall is built");
            procedure.ComputePieces();
            Assert.AreEqual(1, procedure.AppendixPieces);

            // Stepped blade across the tube at 25 mm, from one side to the other (the full body scene's division stroke).
            float y = go.transform.TransformPoint(new Vector3(0f, 0.025f, 0f)).y;
            wall.ResetBlade();
            Vector3 prevBase = new Vector3(-0.012f, y, 0.02f), prevTip = new Vector3(-0.012f, y, -0.02f);
            for (int k = 1; k <= 40; k++)
            {
                float x = -0.012f + 0.024f * k / 40f;
                Vector3 b = new Vector3(x, y, 0.02f), t = new Vector3(x, y, -0.02f);
                var sweep = BladeSweep.FromSegments(CoreConvert.ToVec3(prevBase), CoreConvert.ToVec3(prevTip), CoreConvert.ToVec3(b), CoreConvert.ToVec3(t), 1f / 60f);
                wall.Body.ApplyCut(in sweep, out _);
                prevBase = b; prevTip = t;
                if (k % 4 == 0) yield return new WaitForFixedUpdate();
            }
            wall.ResetBlade();
            procedure.ComputePieces();
            Assert.GreaterOrEqual(procedure.AppendixPieces, 2, "the cut divides the tube");
            Assert.Greater(procedure.FreePieceFraction, 0.4f, "the free piece is the part away from the base");
            SoftBodyState s = wall.Body.State;
            foreach (int p in procedure.FreePieceParticles) Assert.AreEqual((ParticleFlags)0, s.Flags[p] & ParticleFlags.Pinned, "no base particle in the free piece");

            // Release it and carry it away with an attachment: the procedure sees the removal.
            support.Release(new List<int>(procedure.FreePieceParticles));
            var grabbed = new List<int>(procedure.FreePieceParticles);
            foreach (int p in grabbed) wall.Body.AddAttachment(p, wall.Body.GetParticleWorldPosition(p), 1e-6f, 1f, 77);
            int steps0 = s.StepCount;
            for (int i = 0; i < 60; i++)
            {
                wall.Body.MoveAttachments(77, w => w + new Vector3(0f, 0.0025f, 0.0015f));
                yield return new WaitForFixedUpdate();
                if (i % 15 == 14) { procedure.Measure(); TestContext.WriteLine("carry step " + (i + 1) + ": " + procedure.Status() + ", solver steps " + (s.StepCount - steps0) + ", attachments " + s.Attachments.Count); }
            }
            procedure.Measure();
            Assert.Greater(procedure.FreePieceDistance, 0.05f, "free piece carried away: " + procedure.Status());
            Assert.IsTrue(procedure.IsDone(AppendectomyStep.AppendixDivided));
            Assert.IsTrue(procedure.IsDone(AppendectomyStep.AppendixRemoved));
            Assert.AreEqual(AppendectomyStep.NotStarted, procedure.Step, "steps complete in order: no incision yet, so the step stays at the start");
        }
    }
}

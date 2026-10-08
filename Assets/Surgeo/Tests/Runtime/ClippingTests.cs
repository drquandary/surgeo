using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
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
    /// PlayMode tests of the parts that keep tissue from passing through other things in the full body appendectomy:
    /// SoftBodySurfaceContact holds a falling soft sheet on a static mesh (no collider) and on another soft body's
    /// surface, a one sided static mesh pushes a sheet that got behind it out to its front, and the operative sweep (the space the operation uses) keeps its voxels through a save and grows as
    /// asked.
    /// </summary>
    public class ClippingTests
    {
        private readonly List<GameObject> _created = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _created) if (go != null) Object.Destroy(go);
            _created.Clear();
        }

        private SoftBodyObject Sheet(string name, float size, int segments, Vector3 position)
        {
            var go = new GameObject(name);
            _created.Add(go);
            go.SetActive(false);
            go.transform.position = position;
            Mesh mesh = CoreConvert.ToUnityMesh(ProceduralMeshes.Plane(size, size, segments, segments, name));
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>();
            var body = go.AddComponent<SoftBodyObject>();
            body.SourceMesh = mesh;
            body.Quality = QualityPreset.QuestLow;
            body.Resolution = ResolutionPreset.Low;
            body.Mode = SimulationMode.Surface;
            body.SimulateWhenInvisible = true;
            body.MaterialPreset = SoftBodyMaterialPreset.CreateFrom(MaterialPresetData.Liver());
            // The speed limit the full body scene gives the appendix (particles cannot cross a contact slab in a substep).
            body.MaxVelocity = 0.25f;
            BuildReport report = body.Generate(mesh);
            Assert.IsTrue(report.Success, report.Summary());
            return body;
        }

        private SoftBodySurfaceContact.StaticSurface StaticFloor(Vector3 position, int segments = 6)
        {
            // A mesh with no collider: only the contact can hold the sheet.
            var go = new GameObject("static floor");
            _created.Add(go);
            go.transform.position = position;
            return new SoftBodySurfaceContact.StaticSurface { Mesh = CoreConvert.ToUnityMesh(ProceduralMeshes.Plane(0.3f, 0.3f, segments, segments, "floor")), Transform = go.transform };
        }

        private static float LowestY(SoftBodyObject body)
        {
            float y = float.MaxValue;
            for (int i = 0; i < body.State.ParticleCount; i++) y = Mathf.Min(y, body.GetParticleWorldPosition(i).y);
            return y;
        }

        [UnityTest]
        public IEnumerator SurfaceContactHoldsASheetOnAStaticMesh()
        {
            SoftBodySurfaceContact.StaticSurface floor = StaticFloor(new Vector3(0f, 0.97f, 0f));
            SoftBodyObject held = Sheet("held", 0.1f, 10, new Vector3(0f, 1f, 0f));
            var contact = held.gameObject.AddComponent<SoftBodySurfaceContact>();
            contact.StaticSurfaces = new[] { floor };
            SoftBodyObject free = Sheet("free", 0.1f, 10, new Vector3(0.6f, 1f, 0f));
            held.gameObject.SetActive(true);
            free.gameObject.SetActive(true);
            for (int i = 0; i < 60; i++) yield return new WaitForFixedUpdate();
            Assert.Greater(contact.StaticTriangleCount, 0, "the floor's triangles are read");
            Assert.Greater(LowestY(held), 0.968f, "the sheet rests on the static mesh (lowest particle " + LowestY(held).ToString("0.0000") + " m)");
            Assert.Less(LowestY(free), 0.95f, "without the contact the same sheet falls through where the mesh would be");
        }

        [UnityTest]
        public IEnumerator SurfaceContactHoldsASheetOnAFineStaticMesh()
        {
            // 1,152 floor triangles, a few hundred of them under the sheet: the Burst collision step tests each particle
            // only against the triangles in its cell of the shape grid (NativeSoftBodyBuffers.UseGrid).
            SoftBodySurfaceContact.StaticSurface floor = StaticFloor(new Vector3(0f, 0.97f, 0f), 24);
            SoftBodyObject held = Sheet("held fine", 0.1f, 10, new Vector3(0f, 1f, 0f));
            var contact = held.gameObject.AddComponent<SoftBodySurfaceContact>();
            contact.StaticSurfaces = new[] { floor };
            held.gameObject.SetActive(true);
            int most = 0;
            for (int i = 0; i < 60; i++)
            {
                yield return new WaitForFixedUpdate();
                most = Mathf.Max(most, contact.LastTriangleCount);
            }
            Assert.Greater(most, 64, "enough triangles near the sheet for the shape grid (" + most + ")");
            Assert.Greater(LowestY(held), 0.968f, "the sheet rests on the fine static mesh (lowest particle " + LowestY(held).ToString("0.0000") + " m)");
        }

        [UnityTest]
        public IEnumerator OneSidedStaticSurfacePushesASheetBehindItOutToItsFront()
        {
            // A one sided floor (its front up, 10 mm back reach), only its triangles in a region round the sheet; the
            // sheet starts 4 mm behind it: it is pushed out to the front and rests on it (a two sided floor pushes it on
            // through, and it falls).
            SoftBodySurfaceContact.StaticSurface floor = StaticFloor(new Vector3(0f, 0.97f, 0f), 24);
            Vector3[] v = floor.Mesh.vertices;
            int[] t = floor.Mesh.triangles;
            Vector3 n = Vector3.Cross(v[t[1]] - v[t[0]], v[t[2]] - v[t[0]]);
            floor.OneSided = true;
            floor.Flip = n.y < 0f;
            floor.BackReach = 0.01f;
            SoftBodyObject behind = Sheet("behind", 0.1f, 10, new Vector3(0f, 0.966f, 0f));
            var contact = behind.gameObject.AddComponent<SoftBodySurfaceContact>();
            contact.SetStatic(new[] { floor }, new Bounds(new Vector3(0f, 0.97f, 0f), new Vector3(0.14f, 0.06f, 0.14f)));
            behind.gameObject.SetActive(true);
            for (int i = 0; i < 60; i++) yield return new WaitForFixedUpdate();
            Assert.Greater(contact.StaticTriangleCount, 0, "the floor's triangles in the region are read");
            Assert.Less(contact.StaticTriangleCount, t.Length / 3, "only those in the region (" + contact.StaticTriangleCount + " of " + t.Length / 3 + ")");
            Assert.Greater(LowestY(behind), 0.968f, "pushed out to the front and resting on it (lowest particle " + LowestY(behind).ToString("0.0000") + " m)");
        }

        [UnityTest]
        public IEnumerator SurfaceContactHoldsASheetOnAnotherSoftBody()
        {
            SoftBodyObject below = Sheet("below", 0.3f, 12, new Vector3(0f, 0.97f, 0f));
            var pin = below.gameObject.AddComponent<SoftBodyRegionAnchor>();
            pin.LocalCenter = Vector3.zero;
            pin.Radius = 1f;
            SoftBodyObject above = Sheet("above", 0.1f, 10, new Vector3(0f, 1f, 0f));
            var contact = above.gameObject.AddComponent<SoftBodySurfaceContact>();
            contact.Others = new[] { below };
            below.gameObject.SetActive(true);
            above.gameObject.SetActive(true);
            for (int i = 0; i < 60; i++) yield return new WaitForFixedUpdate();
            Assert.Greater(LowestY(below), 0.969f, "the pinned sheet stays");
            Assert.Greater(LowestY(above), 0.968f, "the falling sheet rests on the other body's surface (lowest particle " + LowestY(above).ToString("0.0000") + " m)");
        }

        [Test]
        public void OperativeSweepKeepsItsVoxelsAndGrows()
        {
            // Points well inside their voxels (a point on a voxel face lands on either side by float rounding).
            var sweep = new OperativeSweep(new Vector3(-0.01f, -0.01f, -0.01f), 0.001f, 20, 20, 20);
            sweep.Mark(new Vector3(0.0005f, 0.0005f, 0.0005f));
            sweep.Mark(new Vector3(0.0055f, 0.0025f, -0.0025f));
            sweep.Mark(new Vector3(1f, 1f, 1f)); // off the grid: ignored
            Assert.AreEqual(2, sweep.Count());
            Assert.IsTrue(sweep.Contains(new Vector3(0.0003f, 0.0006f, 0.0007f)), "a point in the same voxel");
            Assert.IsFalse(sweep.Contains(new Vector3(0.0015f, 0.0005f, 0.0005f)), "a point in the next voxel");
            OperativeSweep back = OperativeSweep.FromBytes(sweep.ToBytes());
            Assert.IsNotNull(back);
            Assert.AreEqual(sweep.Count(), back.Count());
            Assert.AreEqual(sweep.Origin, back.Origin);
            Assert.AreEqual(20, back.Nz);
            Assert.IsTrue(back.Contains(new Vector3(0.0057f, 0.0023f, -0.0026f)), "the saved copy keeps the voxel");
            var one = new OperativeSweep(Vector3.zero, 0.001f, 9, 9, 9);
            one.Set(4, 4, 4);
            Assert.AreEqual(27, one.Dilated(1).Count(), "one voxel grown by one is a 3 x 3 x 3 cube");
            Assert.AreEqual(125, one.Dilated(2).Count());
            Assert.IsNull(OperativeSweep.FromBytes(new byte[] { 1, 2, 3 }));
        }
    }
}

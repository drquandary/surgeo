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
    /// surface, and the operative sweep (the space the operation uses) keeps its voxels through a save and grows as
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
            BuildReport report = body.Generate(mesh);
            Assert.IsTrue(report.Success, report.Summary());
            return body;
        }

        private MeshCollider StaticFloor(Vector3 position)
        {
            // A mesh collider on its own layer that the sheet does not collide with: only the contact can hold it.
            var go = new GameObject("static floor");
            _created.Add(go);
            go.transform.position = position;
            go.layer = 31;
            var c = go.AddComponent<MeshCollider>();
            c.sharedMesh = CoreConvert.ToUnityMesh(ProceduralMeshes.Plane(0.3f, 0.3f, 6, 6, "floor"));
            return c;
        }

        private static float LowestY(SoftBodyObject body)
        {
            float y = float.MaxValue;
            for (int i = 0; i < body.State.ParticleCount; i++) y = Mathf.Min(y, body.GetParticleWorldPosition(i).y);
            return y;
        }

        [UnityTest]
        public IEnumerator SurfaceContactHoldsASheetOnAStaticMeshCollider()
        {
            MeshCollider floor = StaticFloor(new Vector3(0f, 0.97f, 0f));
            SoftBodyObject held = Sheet("held", 0.1f, 10, new Vector3(0f, 1f, 0f));
            held.CollisionLayers = ~(1 << 31);
            var contact = held.gameObject.AddComponent<SoftBodySurfaceContact>();
            contact.StaticSurfaces = new[] { floor };
            SoftBodyObject free = Sheet("free", 0.1f, 10, new Vector3(0.6f, 1f, 0f));
            free.CollisionLayers = ~(1 << 31);
            held.gameObject.SetActive(true);
            free.gameObject.SetActive(true);
            for (int i = 0; i < 60; i++) yield return new WaitForFixedUpdate();
            Assert.Greater(contact.StaticTriangleCount, 0, "the floor's triangles are read");
            Assert.Greater(LowestY(held), 0.968f, "the sheet rests on the static mesh (lowest particle " + LowestY(held).ToString("0.0000") + " m)");
            Assert.Less(LowestY(free), 0.9f, "without the contact the same sheet falls through where the mesh would be");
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
            var sweep = new OperativeSweep(new Vector3(-0.01f, -0.01f, -0.01f), 0.001f, 20, 20, 20);
            sweep.Mark(Vector3.zero);
            sweep.Mark(new Vector3(0.005f, 0.002f, -0.003f));
            sweep.Mark(new Vector3(1f, 1f, 1f)); // off the grid: ignored
            Assert.AreEqual(2, sweep.Count());
            Assert.IsTrue(sweep.Contains(new Vector3(0.0002f, 0.0003f, 0.0004f)));
            OperativeSweep back = OperativeSweep.FromBytes(sweep.ToBytes());
            Assert.IsNotNull(back);
            Assert.AreEqual(sweep.Count(), back.Count());
            Assert.AreEqual(sweep.Origin, back.Origin);
            Assert.AreEqual(20, back.Nz);
            Assert.IsTrue(back.Contains(new Vector3(0.0055f, 0.0025f, -0.0025f)));
            var one = new OperativeSweep(Vector3.zero, 0.001f, 9, 9, 9);
            one.Set(4, 4, 4);
            Assert.AreEqual(27, one.Dilated(1).Count(), "one voxel grown by one is a 3 x 3 x 3 cube");
            Assert.AreEqual(125, one.Dilated(2).Count());
            Assert.IsNull(OperativeSweep.FromBytes(new byte[] { 1, 2, 3 }));
        }
    }
}

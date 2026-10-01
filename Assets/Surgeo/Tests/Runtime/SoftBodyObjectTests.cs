using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Runtime;
using UnityEngine;
using UnityEngine.TestTools;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Tests
{
    /// <summary>
    /// PlayMode tests of the Unity runtime layer: a generated icosphere dropped on a box collider settles above it with a
    /// finite render mesh, a cut adds render vertices and fires TopologyChanged, the Burst and managed backends agree
    /// within float tolerance, and rigid mode assets get a MeshCollider and a Rigidbody instead of a simulation.
    /// The tests build the assets at runtime (QuestLow resolution keeps them fast) and drive the fixed step through
    /// WaitForFixedUpdate so SoftBodyManager runs its normal FixedUpdate.
    /// </summary>
    public class SoftBodyObjectTests
    {
        private readonly List<GameObject> _created = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _created) if (go != null) UnityEngine.Object.Destroy(go);
            _created.Clear();
        }

        private GameObject CreateGround(float y = 0f)
        {
            var ground = new GameObject("ground");
            _created.Add(ground);
            var box = ground.AddComponent<BoxCollider>();
            box.size = new Vector3(10f, 0.1f, 10f);
            box.center = new Vector3(0f, -0.05f, 0f);
            ground.transform.position = new Vector3(0f, y, 0f);
            return ground;
        }

        private SoftBodyObject CreateBody(string name, Vector3 position, SoftBodySolverBackend backend, MaterialPresetData material = null, float radius = 0.1f, int subdivisions = 2)
        {
            var go = new GameObject(name);
            _created.Add(go);
            go.SetActive(false);
            go.transform.position = position;
            MeshData data = ProceduralMeshes.IcoSphere(radius, subdivisions, name);
            Mesh mesh = CoreConvert.ToUnityMesh(data);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>();
            var body = go.AddComponent<SoftBodyObject>();
            body.SourceMesh = mesh;
            body.Quality = QualityPreset.QuestLow;
            body.Resolution = ResolutionPreset.Low;
            body.Mode = SimulationMode.Surface;
            body.Backend = backend;
            body.SimulateWhenInvisible = true;
            body.MaterialPreset = SoftBodyMaterialPreset.CreateFrom(material ?? MaterialPresetData.Rubber());
            BuildReport report = body.Generate(mesh);
            Assert.IsTrue(report.Success, report.Summary());
            Assert.Greater(body.Asset.ParticleCount, 0);
            go.SetActive(true);
            Assert.IsTrue(body.IsReady, "body initializes in Awake");
            return body;
        }

        private static void AssertFiniteMesh(SoftBodyObject body)
        {
            Mesh mesh = body.GetComponent<MeshFilter>().sharedMesh;
            Assert.IsNotNull(mesh);
            Vector3[] verts = mesh.vertices;
            Assert.Greater(verts.Length, 0);
            for (int i = 0; i < verts.Length; i++)
            {
                Vector3 v = verts[i];
                Assert.IsFalse(float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsNaN(v.z) || float.IsInfinity(v.x) || float.IsInfinity(v.y) || float.IsInfinity(v.z), "vertex " + i + " is finite");
            }
        }

        [UnityTest]
        public IEnumerator IcosphereDropsOntoPlaneAndRestsAboveIt()
        {
            CreateGround();
            SoftBodyObject body = CreateBody("sphere", new Vector3(0f, 0.15f, 0f), SoftBodySolverBackend.Auto);
            float startMinY = body.WorldBounds.min.y;
            for (int i = 0; i < 60; i++) yield return new WaitForFixedUpdate();

            Assert.Greater(body.State.StepCount, 30, "the manager stepped the body");
            AssertFiniteMesh(body);
            float minY = float.MaxValue;
            for (int p = 0; p < body.State.ParticleCount; p++)
            {
                Vector3 w = body.GetParticleWorldPosition(p);
                Assert.IsFalse(float.IsNaN(w.y));
                minY = Mathf.Min(minY, w.y);
            }
            float tolerance = body.State.ParticleRadius * body.SimToWorldScale + body.CollisionMargin + 0.01f;
            Assert.GreaterOrEqual(minY, -tolerance, "the body rests on the collider, not through it");
            Assert.Less(minY, startMinY, "the body fell under gravity");
            Assert.Greater(body.State.Contacts.Count, 0, "resting contacts are reported");
        }

        [UnityTest]
        public IEnumerator CutAddsVerticesAndFiresTopologyChanged()
        {
            CreateGround();
            SoftBodyObject body = CreateBody("cutSphere", new Vector3(0f, 0.12f, 0f), SoftBodySolverBackend.Managed);
            for (int i = 0; i < 20; i++) yield return new WaitForFixedUpdate();

            Mesh mesh = body.GetComponent<MeshFilter>().sharedMesh;
            int verticesBefore = mesh.vertexCount;
            int particlesBefore = body.State.ParticleCount;
            int fired = 0;
            body.TopologyChanged += _ => fired++;

            // Blade spanning the whole height sweeping across the whole depth at x = centre (world space).
            Bounds b = body.WorldBounds;
            Vector3 c = b.center;
            Vector3 e = b.extents * 1.3f;
            var sweep = new BladeSweep(
                CoreConvert.ToVec3(new Vector3(c.x, c.y + e.y, c.z - e.z)), CoreConvert.ToVec3(new Vector3(c.x, c.y - e.y, c.z - e.z)),
                CoreConvert.ToVec3(new Vector3(c.x, c.y + e.y, c.z + e.z)), CoreConvert.ToVec3(new Vector3(c.x, c.y - e.y, c.z + e.z)),
                Vec3.UnitX, 0.5f, 5f, 1);
            var cuttable = body.gameObject.AddComponent<CuttableObject>();
            cuttable.MaxTrianglesPerCut = 100000;
            int events = 0;
            cuttable.Cut += ev => events++;
            Assert.IsTrue(cuttable.CanBeCutBy(SurgicalToolKind.Scalpel, 1));
            bool did = cuttable.TryCut(in sweep, 5f, out CutResult result);
            Assert.IsTrue(did, "cut through the middle: " + (result != null ? result.Reason : "no result"));
            Assert.AreEqual(1, fired, "TopologyChanged fired once");
            Assert.AreEqual(1, events, "CutEvent fired once");
            Assert.Greater(body.State.ParticleCount, particlesBefore, "the cut duplicated particles");
            Assert.Greater(mesh.vertexCount, verticesBefore, "the render mesh gained vertices");
            Assert.IsNull(body.State.Surface.Validate());
            AssertFiniteMesh(body);

            for (int i = 0; i < 20; i++) yield return new WaitForFixedUpdate();
            AssertFiniteMesh(body);
            Assert.AreEqual(mesh.vertexCount, body.Renderer.VertexCount);
        }

        [UnityTest]
        public IEnumerator BurstBackendMatchesManagedBackend()
        {
            CreateGround();
            // Two identical bodies at the same place (soft bodies carry no colliders, so they do not interact); same asset
            // settings and the same ground box in the same relative position, different backends.
            SoftBodyObject managed = CreateBody("managed", new Vector3(0f, 0.15f, 0f), SoftBodySolverBackend.Managed);
            SoftBodyObject burst = CreateBody("burst", new Vector3(0f, 0.15f, 0f), SoftBodySolverBackend.Burst);
            Assert.AreEqual(managed.State.ParticleCount, burst.State.ParticleCount);
            for (int i = 0; i < 40; i++) yield return new WaitForFixedUpdate();

            Assert.AreEqual(managed.State.StepCount, burst.State.StepCount);
            float maxDiff = 0f;
            for (int p = 0; p < managed.State.ParticleCount; p++)
            {
                // Compare in local sim space (positions are relative to each object's own origin).
                float d = Vec3.Distance(managed.State.Positions[p], burst.State.Positions[p]);
                maxDiff = Mathf.Max(maxDiff, d);
            }
            Debug.Log("Burst vs managed after 40 steps: max particle difference " + maxDiff.ToString("0.########") + " m, backend '" + burst.BackendName + "'");
            Assert.Less(maxDiff, 1e-4f, "Burst and managed backends agree within float tolerance");
            Assert.AreEqual(managed.State.Contacts.Count, burst.State.Contacts.Count, "same contact count");
        }

        [UnityTest]
        public IEnumerator GrabConstraintLiftsParticles()
        {
            CreateGround();
            SoftBodyObject body = CreateBody("grab", new Vector3(0f, 0.11f, 0f), SoftBodySolverBackend.Auto, MaterialPresetData.Liver());
            for (int i = 0; i < 20; i++) yield return new WaitForFixedUpdate();

            var anchor = new GameObject("anchor").transform;
            _created.Add(anchor.gameObject);
            Vector3 top = body.WorldBounds.center + Vector3.up * body.WorldBounds.extents.y;
            anchor.position = top;
            var grab = new SoftBodyGrabConstraint(body, 7);
            Assert.IsTrue(grab.Attach(top, 0.03f, anchor, 1e-7f), "particles found near the top");
            Assert.Greater(grab.ParticleCount, 0);
            float topBefore = body.WorldBounds.max.y;
            for (int i = 0; i < 40; i++)
            {
                anchor.position += Vector3.up * 0.002f;
                grab.Update();
                yield return new WaitForFixedUpdate();
            }
            Assert.Greater(body.WorldBounds.max.y, topBefore + 0.03f, "the grabbed particles followed the anchor upward");
            Assert.Greater(grab.EstimatedForce, 0f);
            grab.Release();
            Assert.IsFalse(grab.IsAttached);
            Assert.AreEqual(0, body.State.Attachments.Count);
        }

        [UnityTest]
        public IEnumerator RigidModeAssetGetsColliderAndRigidbody()
        {
            var go = new GameObject("rigid");
            _created.Add(go);
            go.SetActive(false);
            MeshData data = ProceduralMeshes.Cube(0.1f, 2, "rigidCube");
            Mesh mesh = CoreConvert.ToUnityMesh(data);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>();
            var body = go.AddComponent<SoftBodyObject>();
            body.Mode = SimulationMode.Rigid;
            body.Quality = QualityPreset.QuestLow;
            BuildReport report = body.Generate(mesh);
            Assert.IsTrue(report.Success, report.Summary());
            Assert.AreEqual(SimulationMode.Rigid, body.Asset.Mode);
            go.SetActive(true);
            yield return null;
            Assert.IsTrue(body.IsRigid);
            Assert.IsFalse(body.IsReady, "rigid bodies do not simulate particles");
            Assert.IsNotNull(go.GetComponent<MeshCollider>());
            Assert.IsNotNull(go.GetComponent<Rigidbody>());
            Assert.IsTrue(go.GetComponent<MeshCollider>().convex, "small meshes get a convex collider");
        }

        [UnityTest]
        public IEnumerator RuntimeMeshLoaderCreatesASimulatingBody()
        {
            CreateGround();
            MeshData data = ProceduralMeshes.IcoSphere(0.08f, 2, "loaded");
            var settings = BuildSettings.ForQuality(QualityPreset.QuestLow);
            SoftBodyObject body = RuntimeMeshLoader.CreateFromObjText(Surgeo.Core.IO.ObjIO.ToText(data), null, MaterialPresetData.Fat(), settings);
            _created.Add(body.gameObject);
            body.transform.position = new Vector3(0f, 0.2f, 0f);
            body.SimulateWhenInvisible = true;
            Assert.IsTrue(body.IsReady);
            Assert.IsNotNull(body.GetComponent<CuttableObject>());
            for (int i = 0; i < 30; i++) yield return new WaitForFixedUpdate();
            Assert.Greater(body.State.StepCount, 10);
            AssertFiniteMesh(body);
        }
    }
}

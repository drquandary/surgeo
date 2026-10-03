using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Tests
{
    /// <summary>
    /// PlayMode tests of where blood that leaves the tissue goes (BloodStains): a drop from the underside of a wall cut
    /// through falls on the collider under it, a drop from a cut that does not go through stays in the wound, blood
    /// running off the skin band reaches the cloth downhill and soaks in, and a moving surface (a swab) keeps its stains
    /// in its own frame.
    /// </summary>
    public class BloodStainRuntimeTests
    {
        private readonly List<GameObject> _created = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _created) if (go != null) Object.DestroyImmediate(go);
            _created.Clear();
        }

        private BloodStains Stains()
        {
            var go = new GameObject("stains");
            _created.Add(go);
            var s = go.AddComponent<BloodStains>();
            s.LandOn = 1 << 0;
            return s;
        }

        [Test]
        public void ADropFromTheUndersideFallsOnTheColliderUnderIt()
        {
            BloodStains s = Stains();
            var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _created.Add(floor);
            floor.transform.position = new Vector3(10f, -0.105f, 0f);
            floor.transform.localScale = new Vector3(0.2f, 0.01f, 0.2f);
            Physics.SyncTransforms();
            s.Land(new TissueBleeding.Drop { Point = new Vector3(10f, 0f, 0f), Normal = Vector3.down, Amount = 0.5f, Falls = true });
            Assert.AreEqual(1, s.Fell);
            Assert.AreEqual(1, s.Field.Count);
            Vector3 c = new Vector3(s.Field.Stains[0].Centre.x, s.Field.Stains[0].Centre.y, s.Field.Stains[0].Centre.z);
            Assert.AreEqual(-0.1f, c.y, 1e-3f, "on the top of the floor");
            Assert.AreEqual(BloodStainField.Kind.Film, s.Field.Stains[0].Kind);
            Assert.AreEqual(floor.GetComponent<Collider>().GetInstanceID(), s.Field.Stains[0].Surface);
        }

        [Test]
        public void ADropFromACutThatDoesNotGoThroughStaysInTheWound()
        {
            BloodStains s = Stains();
            s.Land(new TissueBleeding.Drop { Point = new Vector3(20f, 0f, 0f), Normal = Vector3.right, Amount = 0.4f });
            Assert.AreEqual(1, s.Held);
            Assert.AreEqual(0.4, s.HeldAmount, 1e-6);
            Assert.AreEqual(0, s.Field.Count);
        }

        [Test]
        public void BloodRunningOffTheSkinSoaksIntoTheClothDownhill()
        {
            BloodStains s = Stains();
            // Cloth: a flat sheet from x = 30.05 to 30.3 at y = 0.
            var mesh = new Mesh();
            mesh.vertices = new[] { new Vector3(0.05f, 0f, -0.1f), new Vector3(0.3f, 0f, -0.1f), new Vector3(0.3f, 0f, 0.1f), new Vector3(0.05f, 0f, 0.1f) };
            mesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            var cloth = new GameObject("cloth");
            _created.Add(cloth);
            cloth.transform.position = new Vector3(30f, 0f, 0f);
            s.Cloth.Add(new BloodStains.ClothSurface { Mesh = mesh, Transform = cloth.transform });
            // Skin sloping down towards +x (its normal leans that way), the drop at x = 30.
            Vector3 n = new Vector3(Mathf.Sin(0.3f), Mathf.Cos(0.3f), 0f);
            s.Land(new TissueBleeding.Drop { Point = new Vector3(30f, 0.01f, 0f), Normal = n, Amount = 0.3f, FromTop = true });
            Assert.AreEqual(1, s.Soaked, "soaked into the cloth");
            Assert.AreEqual(1, s.Field.Count);
            BloodStainField.Stain st = s.Field.Stains[0];
            Assert.AreEqual(BloodStainField.Kind.Cloth, st.Kind);
            Assert.AreEqual(30.05f, st.Centre.x, 0.004f, "where the run first reaches the cloth");
            Assert.AreEqual(0f, st.Centre.y, 1e-4f);
            Assert.Greater(st.Normal.y, 0.99f, "facing up");
            // Uphill (the skin leaning the other way): no cloth within reach that way.
            s.Land(new TissueBleeding.Drop { Point = new Vector3(30f, 0.01f, 0f), Normal = new Vector3(-n.x, n.y, 0f), Amount = 0.3f, FromTop = true });
            Assert.AreEqual(1, s.Lost);
        }

        [Test]
        public void AMovingSurfaceKeepsItsStainsInItsFrame()
        {
            BloodStains s = Stains();
            var swab = new GameObject("swab");
            _created.Add(swab);
            swab.transform.position = new Vector3(40f, 1f, 0f);
            s.RegisterSurface(7, swab.transform, 0.006f);
            s.LandAt(new Vector3(40.01f, 1f, 0f), Vector3.down, 7, BloodStainField.Kind.Cloth, 1f);
            Assert.AreEqual(0.01f, s.Field.Stains[0].Centre.x, 1e-5f, "in the swab's own frame");
            Assert.IsTrue(s.FrameOf(7, out Transform f, out float depth));
            Assert.AreEqual(swab.transform, f);
            Assert.AreEqual(0.006f, depth, 1e-6f);
            Assert.IsFalse(s.FrameOf(8, out _, out _), "a static surface has no frame");
        }
    }
}

using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Editor.BodyParts3D;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Tests
{
    /// <summary>
    /// Geometry of the full body appendectomy scene builder: the supine turn puts the head at +x, the back down and the
    /// patient's left at -z (a proper rotation, no mirror); the surface probe finds the front sheet of a two sheet skin
    /// and its outward normal; the local axis of a tube follows the tube.
    /// </summary>
    public class FullBodySurgeryTests
    {
        [Test]
        public void SupineRotationLaysThePatientOnTheBack()
        {
            Quaternion q = FullBodySurgerySceneBuilder.SupineRotation;
            Assert.Greater(Vector3.Dot(q * Vector3.up, Vector3.right), 0.9999f, "head (catalog +Y) towards +x");
            Assert.Greater(Vector3.Dot(q * Vector3.forward, Vector3.down), 0.9999f, "back (catalog +Z, posterior) down onto the table");
            Assert.Greater(Vector3.Dot(q * Vector3.right, Vector3.back), 0.9999f, "patient's left (catalog +X) towards -z");
            // The front of the body (catalog -Z) faces up.
            Assert.Greater(Vector3.Dot(q * Vector3.back, Vector3.up), 0.9999f);
        }

        [Test]
        public void OnSurfaceFindsTheFrontSheetAndItsOutwardNormal()
        {
            // Two parallel sheets in the catalog XY plane: the outer skin at z = -0.10, the inner one 2 mm behind it.
            MeshData outer = ProceduralMeshes.Plane(0.2f, 0.2f, 4, 4, "outer");
            MeshData inner = ProceduralMeshes.Plane(0.2f, 0.2f, 4, 4, "inner");
            var toXY = new Transform3(new Mat3(1f, 0f, 0f, 0f, 0f, 1f, 0f, 1f, 0f), new Vec3(0f, 0f, -0.1f));
            outer.Transform(toXY);
            inner.Transform(new Transform3(new Mat3(1f, 0f, 0f, 0f, 0f, 1f, 0f, 1f, 0f), new Vec3(0f, 0f, -0.098f)));
            MeshData both = ProceduralMeshes.Merge(new[] { outer, inner }, new[] { Vec3.Zero, Vec3.Zero });

            Vector3 p = FullBodySurgerySceneBuilder.OnSurface(both, 0.013f, -0.021f, out Vector3 normal);
            Assert.AreEqual(-0.1f, p.z, 1e-5f, "the frontmost sheet");
            Assert.AreEqual(0.013f, p.x, 1e-6f);
            Assert.AreEqual(-0.021f, p.y, 1e-6f);
            Assert.Greater(Vector3.Dot(normal, Vector3.back), 0.999f, "outward normal points to the front (-z)");
            Assert.AreEqual(-0.098f, FullBodySurgerySceneBuilder.DeepestZ(both, 0.013f, -0.021f), 1e-5f, "the deepest sheet");
            Assert.IsTrue(float.IsNaN(FullBodySurgerySceneBuilder.DeepestZ(both, 0.5f, 0f)), "a line that misses gives NaN");
        }

        [Test]
        public void LocalAxisFollowsATube()
        {
            MeshData tube = ProceduralMeshes.Cylinder(0.005f, 0.08f, 12, 16, "tube");
            Vec3 dir = new Vec3(0.9f, -0.1f, 0.42f).Normalized;
            // Turn the tube (along y) onto dir.
            Quaternion q = Quaternion.FromToRotation(Vector3.up, CoreConvert.ToVector3(dir));
            for (int i = 0; i < tube.VertexCount; i++) tube.Positions[i] = CoreConvert.ToVec3(q * CoreConvert.ToVector3(tube.Positions[i]));
            FullBodySurgerySceneBuilder.LocalAxis(tube, Vec3.Zero, 0.1f, out Vec3 centre, out Vec3 axis);
            Assert.Greater(Mathf.Abs(Vec3.Dot(axis, dir)), 0.995f, "axis along the tube");
            Assert.Less(centre.Length, 0.002f, "centre at the middle");
            Vec3 section = FullBodySurgerySceneBuilder.SectionCentre(tube, Vector3.zero, CoreConvert.ToVector3(dir), 0.02f, 0.004f);
            Assert.Less(Vec3.Distance(section, dir * 0.02f), 0.002f, "cross section centre on the axis");
        }
    }
}

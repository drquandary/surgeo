using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;
using Surgeo.Core.Topology;
using Surgeo.Editor.BodyParts3D;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Tests
{
    /// <summary>
    /// Geometry of the full body appendectomy scene builder: the supine turn puts the head at +x, the back down and the
    /// patient's left at -z (a proper rotation, no mirror); the surface probe finds the front sheet of a two sheet skin
    /// and its outward normal; the local axis of a tube follows the tube; the abdominal wall thickness reaches from the
    /// skin to the back of the muscle (filled in where the rays miss, clamped); the appendix wall is swept from the base
    /// end, which is its open (pinned) rim.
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

        /// <summary>A plane in the catalog XY plane at depth z, wound with its normal to the front (-z), shifted in x and y.</summary>
        private static MeshData Sheet(float size, int segments, float z, float shiftX, float shiftY, string name)
        {
            MeshData m = ProceduralMeshes.Plane(size, size, segments, segments, name);
            m.Transform(new Transform3(new Mat3(1f, 0f, 0f, 0f, 0f, 1f, 0f, 1f, 0f), new Vec3(shiftX, shiftY, z)));
            return m;
        }

        [Test]
        public void WallThicknessReachesTheBackOfTheMuscle()
        {
            // Skin window at z = -0.10 (20 x 20 cm), a muscle slab half as wide from z = -0.09 to z = -0.07 behind it.
            MeshData window = Sheet(0.2f, 10, -0.10f, 0f, 0f, "window");
            Assert.Less(window.TriangleNormal(0).z, 0f, "the window faces the front");
            MeshData front = Sheet(0.1f, 7, -0.09f, 0.0013f, 0.0007f, "front");
            MeshData back = Sheet(0.1f, 7, -0.07f, 0.0013f, 0.0007f, "back");
            MeshData muscle = ProceduralMeshes.Merge(new[] { front, back }, new[] { Vec3.Zero, Vec3.Zero });
            float total = LayeredTissueSpec.AbdominalWall().TotalThickness;

            float[] scale = FullBodySurgerySceneBuilder.WallThicknessScale(window, muscle, total, out string note);
            Assert.AreEqual(window.VertexCount, scale.Length);
            int outside = 0;
            for (int i = 0; i < scale.Length; i++)
            {
                Assert.AreEqual(0.03f, scale[i] * total, 2e-4f, "vertex " + i + ": skin to the back of the muscle (" + note + ")");
                if (Mathf.Abs(window.Positions[i].x) > 0.06f) outside++;
            }
            Assert.Greater(outside, 0, "some window vertices lie beside the muscle and are filled from their neighbours");
            StringAssert.Contains("filled from neighbours", note);

            // One sheet only: its first hit plus 10 mm.
            scale = FullBodySurgerySceneBuilder.WallThicknessScale(window, front, total, out note);
            Assert.AreEqual(0.02f, scale[window.VertexCount / 2] * total, 2e-4f, note);

            // A very thick wall (130 mm) is clamped.
            MeshData far = Sheet(0.1f, 7, 0.03f, 0.0013f, 0.0007f, "far");
            scale = FullBodySurgerySceneBuilder.WallThicknessScale(window, ProceduralMeshes.Merge(new[] { front, far }, new[] { Vec3.Zero, Vec3.Zero }), total, out note);
            Assert.AreEqual(FullBodySurgerySceneBuilder.MaxThicknessScale, scale[window.VertexCount / 2], 1e-5f, note);

            // The plan's depth: the thickest column near the line.
            float depth = FullBodySurgerySceneBuilder.WallDepthAlong(window, scale, total, new Vector3(-0.01f, 0f, -0.1f), new Vector3(0.01f, 0f, -0.1f), 0.006f);
            Assert.AreEqual(FullBodySurgerySceneBuilder.MaxThicknessScale * total, depth, 1e-5f);
        }

        [Test]
        public void AppendixWallStartsOpenAtTheBase()
        {
            // A closed tube 60 mm long, 4 mm radius, along +x (turned from y), away from the origin like the catalog appendix.
            MeshData tube = ProceduralMeshes.Cylinder(0.004f, 0.06f, 16, 30, "tube");
            tube.Transform(new Transform3(new Mat3(0f, 1f, 0f, -1f, 0f, 0f, 0f, 0f, 1f), new Vec3(-0.08f, 0.88f, -0.11f)));
            MeshData wall = FullBodySurgerySceneBuilder.AppendixWallSurface(tube, FullBodySurgerySceneBuilder.AppendixSpacing, out Vec3[] line, out float[] radii);
            Assert.Greater(line.Length, 4);
            Assert.Less(line[0].x, line[line.Length - 1].x, "the line runs from the base (smallest x) to the tip");
            Assert.Less(line[0].x, -0.08f - 0.02f, "the line starts near the base end, not in the middle");
            // The calibre along the middle of the tube (the end slices take part of the caps).
            for (int i = radii.Length / 4; i < radii.Length * 3 / 4; i++) Assert.AreEqual(0.004f, radii[i], 0.001f, "the calibre of the tube");
            TopologyMesh topo = TopologyMesh.Build(wall.VertexCount, wall.Triangles);
            int rim = 0;
            for (int i = 0; i < wall.VertexCount; i++)
            {
                if (!topo.IsBoundaryVertex(i)) continue;
                rim++;
                Assert.Less(Vec3.Distance(wall.Positions[i], line[0]), 0.006f, "every open rim vertex is at the base end of the line");
            }
            Assert.Greater(rim, 5, "the base end is open");
            Assert.Greater(Vec3.Dot(wall.TriangleNormal(0), wall.Positions[wall.Triangles[0]] - line[0]), -1e-3f, "wound outward");
        }
    }
}

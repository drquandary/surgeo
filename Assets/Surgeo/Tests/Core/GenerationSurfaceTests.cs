using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;
using Surgeo.Core.Topology;

namespace Surgeo.Tests
{
    public class GenerationSurfaceTests
    {
        [Test]
        public void PlaneCountsMassesAndBoundaryFlags()
        {
            var plane = ProceduralMeshes.ValidationShape("plane");
            var settings = GenerationTestUtil.Settings();
            var material = GenerationTestUtil.Material();
            var asset = GenerationTestUtil.Surface(plane, settings, out var report, material);
            GenerationTestUtil.AssertAssetConsistent(asset);
            Assert.AreEqual(SimulationMode.Surface, asset.Mode);
            Assert.AreEqual(plane.VertexCount, asset.ParticleCount, "one particle per simulation vertex");
            Assert.AreEqual(plane.VertexCount, asset.SurfaceParticleCount);
            for (int i = 0; i < plane.VertexCount; i++) Assert.AreEqual(plane.Positions[i], asset.RestPositions[i], "particle " + i + " keeps the vertex position and order");
            CollectionAssert.AreEqual(plane.Triangles, asset.SurfaceTriangles);

            var topo = TopologyMesh.Build(plane);
            topo.CountEdgeTypes(out int boundary, out int manifold, out int nonManifold);
            Assert.AreEqual(0, nonManifold);
            Assert.AreEqual(topo.EdgeCount, GenerationTestUtil.CountType(asset, DistanceConstraintType.Structural), "one structural constraint per unique edge");
            Assert.AreEqual(manifold, GenerationTestUtil.CountType(asset, DistanceConstraintType.Bend), "one bend constraint per interior edge");
            Assert.AreEqual(topo.EdgeCount + manifold, asset.DistanceConstraints.Length);
            Assert.AreEqual(0, asset.BendingConstraints.Length, "distance bending mode stores no dihedral constraints");
            Assert.AreEqual(manifold, report.BendingConstraints);
            Assert.AreEqual(asset.DistanceConstraints.Length, report.DistanceConstraints);
            Assert.AreEqual(plane.TriangleCount, report.SimulationTriangles);

            // Boundary flags exactly on the rim of the 0.3 x 0.3 plane.
            int boundaryCount = 0;
            for (int i = 0; i < asset.ParticleCount; i++)
            {
                Vec3 p = asset.RestPositions[i];
                bool onRim = MathF.Abs(MathF.Abs(p.x) - 0.15f) < 1e-5f || MathF.Abs(MathF.Abs(p.z) - 0.15f) < 1e-5f;
                bool flagged = (asset.Flags[i] & ParticleFlags.Boundary) != 0;
                Assert.AreEqual(onRim, flagged, "boundary flag of particle " + i + " at " + p);
                Assert.IsTrue((asset.Flags[i] & ParticleFlags.Surface) != 0);
                if (flagged) boundaryCount++;
            }
            Assert.AreEqual(4 * 12, boundaryCount, "12 segments per side give 48 rim vertices");

            float expectedMass = material.Density * material.Thickness * plane.TotalArea();
            Assert.AreEqual(expectedMass, asset.TotalMass(), expectedMass * 1e-4f, "lumped mass equals density * thickness * area");
            foreach (var c in asset.DistanceConstraints)
            {
                Assert.Greater(c.RestLength, 0f);
                Assert.AreEqual(Vec3.Distance(asset.RestPositions[c.A], asset.RestPositions[c.B]), c.RestLength, 1e-6f);
                Assert.AreEqual(c.Type == DistanceConstraintType.Bend ? material.BendingCompliance : material.StretchCompliance, c.Compliance, 1e-12f);
            }
            Assert.IsFalse(asset.GlobalVolume.Enabled, "open surface has no pressure constraint");
            // 2 * 12 * 13 axis aligned edges of 0.025 and 144 diagonals of 0.025 * sqrt(2).
            float cell = 0.3f / 12f;
            float expectedSpacing = (312f * cell + 144f * cell * MathF.Sqrt(2f)) / 456f;
            Assert.AreEqual(expectedSpacing, asset.ParticleSpacing, 1e-5f, "average edge length of a grid with diagonals");
            Assert.AreEqual(expectedSpacing, report.ParticleSpacing, 1e-5f);
            Assert.AreEqual(MathF.Max(material.Thickness * 0.5f, asset.ParticleSpacing * 0.25f), asset.ParticleRadius, 1e-7f);
        }

        [Test]
        public void ClosedIcosphereGetsGlobalVolumeConstraint()
        {
            var sphere = ProceduralMeshes.IcoSphere(0.1f, 3);
            var asset = GenerationTestUtil.Surface(sphere, GenerationTestUtil.Settings(), out var report);
            GenerationTestUtil.AssertAssetConsistent(asset);
            Assert.IsTrue(asset.GlobalVolume.Enabled);
            float expected = GenerationTestUtil.SphereVolume(0.1f);
            Assert.AreEqual(expected, asset.GlobalVolume.RestVolume, expected * 0.02f, "rest volume within 2 percent of 4/3 pi r^3 (faceted sphere is slightly smaller)");
            Assert.AreEqual(1f, asset.GlobalVolume.Pressure);
            Assert.AreEqual(GenerationTestUtil.Material().VolumeCompliance, asset.GlobalVolume.Compliance, 1e-12f);
            for (int i = 0; i < asset.ParticleCount; i++) Assert.AreEqual(0, (int)(asset.Flags[i] & ParticleFlags.Boundary), "closed surface has no boundary particle");
            Assert.AreEqual(sphere.VertexCount, asset.SurfaceParticleCount);
            // Closed genus 0: E = 3F/2, every edge interior, so bend constraints equal edge count.
            Assert.AreEqual(sphere.TriangleCount * 3 / 2, GenerationTestUtil.CountType(asset, DistanceConstraintType.Structural));
            Assert.AreEqual(sphere.TriangleCount * 3 / 2, GenerationTestUtil.CountType(asset, DistanceConstraintType.Bend));
            Assert.AreEqual(expected, report.EnclosedVolume, expected * 0.02f);
        }

        [Test]
        public void InvertedWindingIsFlippedBeforeVolumeConstraint()
        {
            var sphere = ProceduralMeshes.IcoSphere(0.1f, 2);
            sphere.FlipWinding();
            Assert.Less(sphere.SignedVolume(), 0f);
            var asset = GenerationTestUtil.Surface(sphere, GenerationTestUtil.Settings(), out var report);
            Assert.IsTrue(asset.GlobalVolume.Enabled);
            Assert.Greater(asset.GlobalVolume.RestVolume, 0f);
            Assert.IsTrue(GenerationTestUtil.HasWarningContaining(report, "inverted"));
            Assert.Greater(asset.SurfaceAsMesh().SignedVolume(), 0f, "stored triangles are outward after the flip");
        }

        [Test]
        public void GlobalVolumeCanBeDisabledBySettings()
        {
            var settings = GenerationTestUtil.Settings();
            settings.GlobalVolumeConstraintForClosedSurfaces = false;
            var asset = GenerationTestUtil.Surface(ProceduralMeshes.IcoSphere(0.1f, 2), settings, out _);
            Assert.IsFalse(asset.GlobalVolume.Enabled);
            Assert.Greater(asset.GlobalVolume.RestVolume, 0f, "the rest volume is still measured for later use");
        }

        [Test]
        public void DihedralRestAnglesFollowTheMullerConvention()
        {
            var settings = GenerationTestUtil.Settings();
            settings.Bending = BendingMode.Dihedral;

            // Flat sheet: both normals share the edge direction, so they point to opposite sides and the angle is pi.
            var plane = ProceduralMeshes.ValidationShape("plane");
            var flat = GenerationTestUtil.Surface(plane, settings, out var report);
            var topo = TopologyMesh.Build(plane);
            topo.CountEdgeTypes(out _, out int manifold, out _);
            Assert.AreEqual(manifold, flat.BendingConstraints.Length, "one dihedral constraint per interior edge");
            Assert.AreEqual(manifold, report.BendingConstraints);
            Assert.AreEqual(0, GenerationTestUtil.CountType(flat, DistanceConstraintType.Bend), "dihedral mode adds no bend distance constraints");
            foreach (var b in flat.BendingConstraints)
            {
                Assert.AreEqual(MathUtil.PI, b.RestAngle, 1e-4f, "flat rest angle");
                // The stored quadruple must reproduce the angle with the documented formula.
                float check = SimulationMeshGenerator.DihedralRestAngle(flat.RestPositions[b.A], flat.RestPositions[b.B], flat.RestPositions[b.C], flat.RestPositions[b.D]);
                Assert.AreEqual(b.RestAngle, check, 1e-6f);
                // (A,B,C) is a surface triangle wound as stored and D is the vertex across the edge.
                Assert.IsTrue(ContainsWoundTriangle(flat.SurfaceTriangles, b.A, b.B, b.C), "(A,B,C) must be a stored triangle with A->B forward");
                Assert.IsTrue(ContainsWoundTriangle(flat.SurfaceTriangles, b.B, b.A, b.D), "(B,A,D) must be a stored triangle");
            }

            // Unit cube with one quad per face: 6 face diagonals are flat (pi), 12 cube edges fold by 90 degrees (pi/2).
            var cube = ProceduralMeshes.Cube(0.1f, 1);
            var boxAsset = GenerationTestUtil.Surface(cube, settings, out _);
            int flatCount = 0, rightAngleCount = 0;
            foreach (var b in boxAsset.BendingConstraints)
            {
                if (MathF.Abs(b.RestAngle - MathUtil.PI) < 1e-4f) flatCount++;
                else if (MathF.Abs(b.RestAngle - MathUtil.PI * 0.5f) < 1e-4f) rightAngleCount++;
                else Assert.Fail("unexpected cube rest angle " + b.RestAngle);
            }
            Assert.AreEqual(6, flatCount);
            Assert.AreEqual(12, rightAngleCount);

            // Icosphere: every fold is convex, small and nearly equal (subdivided icosahedron triangles vary slightly).
            var sphere = ProceduralMeshes.IcoSphere(0.1f, 3);
            var sphereAsset = GenerationTestUtil.Surface(sphere, settings, out _);
            Assert.AreEqual(sphere.TriangleCount * 3 / 2, sphereAsset.BendingConstraints.Length);
            float min = float.MaxValue, max = float.MinValue;
            foreach (var b in sphereAsset.BendingConstraints)
            {
                float fold = MathUtil.PI - b.RestAngle;
                Assert.Greater(fold, 0f, "convex fold");
                Assert.Less(fold, 0.5f, "small fold");
                min = MathF.Min(min, fold); max = MathF.Max(max, fold);
            }
            TestContext.WriteLine("icosphere fold angles: min " + min.ToString("0.####") + " max " + max.ToString("0.####") + " rad");
            Assert.Less(max - min, 0.12f, "fold angles of an icosphere agree within about 7 degrees");
            Assert.Greater(min, 0.05f, "subdivision 3 icosphere folds by more than 3 degrees per edge");
        }

        [Test]
        public void BendingNoneProducesNoBendingConstraints()
        {
            var settings = GenerationTestUtil.Settings();
            settings.Bending = BendingMode.None;
            var asset = GenerationTestUtil.Surface(ProceduralMeshes.ValidationShape("cloth"), settings, out var report);
            Assert.AreEqual(0, asset.BendingConstraints.Length);
            Assert.AreEqual(0, GenerationTestUtil.CountType(asset, DistanceConstraintType.Bend));
            Assert.AreEqual(0, report.BendingConstraints);
            Assert.Greater(GenerationTestUtil.CountType(asset, DistanceConstraintType.Structural), 0);
        }

        [TestCase("plane")]
        [TestCase("cloth")]
        [TestCase("cube")]
        [TestCase("cylinder")]
        [TestCase("torus")]
        [TestCase("blob")]
        [TestCase("organLike")]
        [TestCase("twoMaterials")]
        [TestCase("closedSurface")]
        [TestCase("openSurface")]
        public void EveryShapeGivesConsistentSurfaceAsset(string name)
        {
            var mesh = ProceduralMeshes.ValidationShape(name);
            var material = GenerationTestUtil.Material();
            var asset = GenerationTestUtil.Surface(mesh, GenerationTestUtil.Settings(), out var report, material);
            GenerationTestUtil.AssertAssetConsistent(asset);
            Assert.IsTrue(report.Success, report.Summary());
            Assert.AreEqual(mesh.VertexCount, asset.SurfaceParticleCount, "no vertex is dropped when every submesh is deformable");
            var topo = TopologyMesh.Build(mesh);
            topo.CountEdgeTypes(out int boundary, out int manifold, out _);
            Assert.AreEqual(topo.EdgeCount, GenerationTestUtil.CountType(asset, DistanceConstraintType.Structural));
            Assert.AreEqual(manifold, GenerationTestUtil.CountType(asset, DistanceConstraintType.Bend));
            Assert.AreEqual(boundary == 0, asset.GlobalVolume.Enabled, "pressure constraint exactly for closed surfaces");
            if (boundary == 0)
            {
                float v = MathF.Abs(mesh.SignedVolume());
                Assert.AreEqual(v, asset.GlobalVolume.RestVolume, v * 1e-4f);
            }
            int boundaryParticles = 0;
            for (int i = 0; i < asset.ParticleCount; i++)
            {
                Assert.AreEqual(topo.IsBoundaryVertex(i), (asset.Flags[i] & ParticleFlags.Boundary) != 0, "boundary flag " + i);
                Assert.Greater(asset.InverseMass[i], 0f, "no pinned particles without rigid submeshes");
                if ((asset.Flags[i] & ParticleFlags.Boundary) != 0) boundaryParticles++;
            }
            Assert.AreEqual(boundary == 0, boundaryParticles == 0);
            float expectedMass = material.Density * material.Thickness * mesh.TotalArea();
            Assert.AreEqual(expectedMass, asset.TotalMass(), expectedMass * 1e-3f, "lumped mass matches the area");
            foreach (var c in asset.DistanceConstraints) Assert.Greater(c.RestLength, 0f);
            Assert.AreEqual(mesh.TriangleCount, asset.SurfaceTriangleCount);
            int[] ids = SimulationMeshGenerator.TriangleSubMeshIds(mesh);
            CollectionAssert.AreEqual(ids, asset.SurfaceTriangleSubMesh, "submesh ids are carried per simulation triangle");
        }

        [Test]
        public void IgnoredSubMeshIsExcludedFromTheSimulationSurface()
        {
            var sphere = ProceduralMeshes.TwoMaterialSphere();
            var settings = GenerationTestUtil.Settings();
            settings.SubMeshRoles = new[] { SubMeshRole.Deformable, SubMeshRole.Ignored };
            var asset = GenerationTestUtil.Surface(sphere, settings, out var report);
            GenerationTestUtil.AssertAssetConsistent(asset);
            int bandTriangles = 0;
            for (int t = 0; t < sphere.TriangleCount; t++) if (sphere.TriangleSubMeshIds[t] == 1) bandTriangles++;
            Assert.AreEqual(sphere.TriangleCount - bandTriangles, asset.SurfaceTriangleCount, "band triangles removed");
            foreach (int id in asset.SurfaceTriangleSubMesh) Assert.AreEqual(0, id, "no simulation triangle carries the ignored submesh id");
            // Vertices used only by the band vanish, vertices on the band border stay (they are used by cap triangles).
            var bandOnly = new HashSet<int>();
            var capUsed = new HashSet<int>();
            for (int t = 0; t < sphere.TriangleCount; t++)
                for (int j = 0; j < 3; j++)
                    (sphere.TriangleSubMeshIds[t] == 1 ? bandOnly : capUsed).Add(sphere.Triangles[t * 3 + j]);
            bandOnly.ExceptWith(capUsed);
            Assert.Greater(bandOnly.Count, 0);
            Assert.AreEqual(sphere.VertexCount - bandOnly.Count, asset.SurfaceParticleCount);
            // The two caps are open now: boundary particles exist and the pressure constraint is off.
            int boundaryParticles = 0;
            for (int i = 0; i < asset.ParticleCount; i++) if ((asset.Flags[i] & ParticleFlags.Boundary) != 0) boundaryParticles++;
            Assert.Greater(boundaryParticles, 0);
            Assert.IsFalse(asset.GlobalVolume.Enabled);
            // Constraints still index the compacted particle set consistently.
            var topo = GenerationTestUtil.SurfaceTopology(asset);
            Assert.AreEqual(topo.EdgeCount, GenerationTestUtil.CountType(asset, DistanceConstraintType.Structural));
            Assert.AreEqual(report.SurfaceParticles, asset.SurfaceParticleCount);
        }

        [Test]
        public void RigidSubMeshIsPinnedAndHasNoBending()
        {
            var sphere = ProceduralMeshes.TwoMaterialSphere();
            var settings = GenerationTestUtil.Settings();
            settings.SubMeshRoles = new[] { SubMeshRole.Deformable, SubMeshRole.Rigid };
            var rigid = GenerationTestUtil.Surface(sphere, settings, out _);
            var free = GenerationTestUtil.Surface(sphere, GenerationTestUtil.Settings(), out _);
            GenerationTestUtil.AssertAssetConsistent(rigid);
            Assert.AreEqual(sphere.VertexCount, rigid.SurfaceParticleCount, "rigid triangles stay in the surface");
            var rigidVertices = new HashSet<int>();
            for (int t = 0; t < sphere.TriangleCount; t++)
                if (sphere.TriangleSubMeshIds[t] == 1) for (int j = 0; j < 3; j++) rigidVertices.Add(sphere.Triangles[t * 3 + j]);
            int pinned = 0;
            for (int i = 0; i < rigid.ParticleCount; i++)
            {
                bool isPinned = (rigid.Flags[i] & ParticleFlags.Pinned) != 0;
                Assert.AreEqual(rigidVertices.Contains(i), isPinned, "pinned flag " + i);
                Assert.AreEqual(isPinned, rigid.InverseMass[i] == 0f, "pinned particles have zero inverse mass");
                if (isPinned) pinned++;
            }
            Assert.AreEqual(rigidVertices.Count, pinned);
            Assert.Less(GenerationTestUtil.CountType(rigid, DistanceConstraintType.Bend), GenerationTestUtil.CountType(free, DistanceConstraintType.Bend), "no bending across rigid triangles");
            Assert.AreEqual(GenerationTestUtil.CountType(free, DistanceConstraintType.Structural), GenerationTestUtil.CountType(rigid, DistanceConstraintType.Structural));
            Assert.IsTrue(rigid.GlobalVolume.Enabled, "the surface is still closed");
        }

        private static bool ContainsWoundTriangle(int[] tris, int a, int b, int c)
        {
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                int p = tris[i], q = tris[i + 1], r = tris[i + 2];
                if ((p == a && q == b && r == c) || (q == a && r == b && p == c) || (r == a && p == b && q == c)) return true;
            }
            return false;
        }
    }
}

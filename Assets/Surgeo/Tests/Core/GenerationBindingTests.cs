using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Tests
{
    public class GenerationBindingTests
    {
        [Test]
        public void HighresBlobBindsToItsSimplifiedSurface()
        {
            var render = ProceduralMeshes.ValidationShape("highres");
            Assert.AreEqual(20480, render.TriangleCount);
            var sim = MeshSimplifier.Simplify(render, SimplifyOptions.ForTriangles(2000));
            var settings = GenerationTestUtil.Settings();
            var asset = GenerationTestUtil.Surface(sim, settings, out var report);
            var sw = Stopwatch.StartNew();
            RenderMeshBinder.Bind(render, asset, settings, report);
            sw.Stop();
            var binding = asset.Binding;
            Assert.AreEqual(render.VertexCount, binding.Count);
            Assert.AreEqual(render.VertexCount, GenerationTestUtil.CountKind(binding, BindingKind.Triangle), "every render vertex is within three spacings of the simulation surface");
            Assert.AreEqual(render.VertexCount, report.BoundRenderVertices);
            Assert.AreEqual(render.VertexCount, report.RenderVertices);
            Assert.AreEqual(0, binding.BindingTets.Length);
            Assert.IsFalse(GenerationTestUtil.HasWarningContaining(report, "fallback"));
            foreach (var e in binding.Entries)
            {
                Assert.IsTrue(e.Element >= 0 && e.Element < asset.SurfaceTriangleCount, "slot id in range");
                Assert.AreEqual(1f, e.Weights.x + e.Weights.y + e.Weights.z, 1e-4f, "barycentric weights sum to one");
                Assert.IsTrue(e.Weights.IsFinite && !float.IsNaN(e.Offset));
            }

            // Apply at rest reproduces the render mesh.
            var topo = TopologyMesh.Build(asset.SurfaceParticleCount, asset.SurfaceTriangles);
            var outPos = new Vec3[render.VertexCount];
            RenderMeshBinder.Apply(binding, asset.RestPositions, topo.RawTriangles, outPos);
            float diag = render.ComputeBounds().Size.Length;
            float maxErr = 0f, maxOffset = 0f;
            for (int i = 0; i < outPos.Length; i++)
            {
                maxErr = MathF.Max(maxErr, Vec3.Distance(outPos[i], render.Positions[i]));
                maxOffset = MathF.Max(maxOffset, MathF.Abs(binding.Entries[i].Offset));
            }
            TestContext.WriteLine("highres blob binding: " + sw.ElapsedMilliseconds + " ms, max rest error " + maxErr.ToString("0.#######") + " (diag " + diag.ToString("0.###") + "), max offset " + maxOffset.ToString("0.#####"));
            Assert.Less(maxErr, 1e-4f * diag, "rest positions reproduced");
            Assert.Greater(maxOffset, 0f, "offsets carry the detail lost by simplification");

            // A rigid translation of the particles moves every vertex by exactly that translation.
            var moved = new Vec3[asset.ParticleCount];
            var shift = new Vec3(1f, 2f, 3f);
            for (int i = 0; i < moved.Length; i++) moved[i] = asset.RestPositions[i] + shift;
            var outMoved = new Vec3[render.VertexCount];
            RenderMeshBinder.Apply(binding, moved, topo.RawTriangles, outMoved);
            for (int i = 0; i < outMoved.Length; i++)
                Assert.Less(Vec3.Distance(outMoved[i], outPos[i] + shift), 1e-5f, "vertex " + i + " translated");

            // Smooth normals are unit length and point outward on a star shaped blob.
            var normals = new Vec3[render.VertexCount];
            RenderMeshBinder.ApplyNormals(render.Triangles, outPos, normals);
            int outward = 0;
            for (int i = 0; i < normals.Length; i++)
            {
                Assert.AreEqual(1f, normals[i].Length, 1e-4f, "unit normal " + i);
                if (Vec3.Dot(normals[i], render.Positions[i]) > 0f) outward++;
            }
            Assert.AreEqual(normals.Length, outward, "all normals outward");
            // The combined overload gives the same result.
            var pos2 = new Vec3[render.VertexCount];
            var nrm2 = new Vec3[render.VertexCount];
            RenderMeshBinder.Apply(binding, asset.RestPositions, topo.RawTriangles, pos2, nrm2, render.Triangles);
            for (int i = 0; i < pos2.Length; i++)
            {
                Assert.AreEqual(outPos[i], pos2[i]);
                Assert.AreEqual(normals[i], nrm2[i]);
            }
        }

        [Test]
        public void DeadSlotsKeepThePreviousPositionAndUnboundStaysUntouched()
        {
            var sim = ProceduralMeshes.IcoSphere(0.1f, 2);
            var render = ProceduralMeshes.IcoSphere(0.1f, 3);
            var settings = GenerationTestUtil.Settings();
            var asset = GenerationTestUtil.Surface(sim, settings, out var report);
            RenderMeshBinder.Bind(render, asset, settings, report);
            var topo = TopologyMesh.Build(asset.SurfaceParticleCount, asset.SurfaceTriangles);
            var outPos = new Vec3[render.VertexCount];
            RenderMeshBinder.Apply(asset.Binding, asset.RestPositions, topo.RawTriangles, outPos);
            // Kill one slot: vertices bound to it keep whatever was in the output buffer.
            int slot = asset.Binding.Entries[0].Element;
            topo.RemoveTriangle(slot);
            Assert.AreEqual(-1, topo.RawTriangles[slot * 3]);
            var sentinel = new Vec3(9f, 9f, 9f);
            var outAgain = new Vec3[render.VertexCount];
            for (int i = 0; i < outAgain.Length; i++) outAgain[i] = sentinel;
            asset.Binding.Entries[1].Kind = BindingKind.Unbound;
            RenderMeshBinder.Apply(asset.Binding, asset.RestPositions, topo.RawTriangles, outAgain);
            int kept = 0;
            for (int i = 0; i < outAgain.Length; i++)
            {
                bool dead = asset.Binding.Entries[i].Kind == BindingKind.Triangle && asset.Binding.Entries[i].Element == slot;
                if (dead || i == 1) { Assert.AreEqual(sentinel, outAgain[i], "vertex " + i + " untouched"); kept++; }
                else Assert.AreEqual(outPos[i], outAgain[i], "vertex " + i + " still applied");
            }
            Assert.GreaterOrEqual(kept, 2);
        }

        [Test]
        public void BindVertexMatchesTheFullBind()
        {
            var render = ProceduralMeshes.ValidationShape("blob");
            var sim = MeshSimplifier.Simplify(render, SimplifyOptions.ForTriangles(500));
            var settings = GenerationTestUtil.Settings();
            var asset = GenerationTestUtil.Surface(sim, settings, out var report);
            RenderMeshBinder.Bind(render, asset, settings, report);
            var topo = TopologyMesh.Build(asset.SurfaceParticleCount, asset.SurfaceTriangles);
            var allSlots = new List<int>(topo.TriangleSlotCount);
            for (int t = 0; t < topo.TriangleSlotCount; t++) allSlots.Add(t);
            var bvh = new TriangleBVH(asset.RestPositions, asset.SurfaceTriangles);
            var local = new List<int>();
            int compared = 0;
            for (int i = 0; i < render.VertexCount; i += 7)
            {
                var full = asset.Binding.Entries[i];
                if (full.Kind != BindingKind.Triangle) continue;
                Vec3 p = render.Positions[i];
                // Global candidate set and a local one (everything within two spacings), both must agree with Bind.
                var viaAll = RenderMeshBinder.BindVertex(p, asset.RestPositions, topo.RawTriangles, allSlots, null);
                local.Clear();
                bvh.QueryBox(new Bounds3(p - new Vec3(asset.ParticleSpacing * 2f), p + new Vec3(asset.ParticleSpacing * 2f)), local);
                var viaLocal = RenderMeshBinder.BindVertex(p, asset.RestPositions, topo.RawTriangles, local, null);
                foreach (var e in new[] { viaAll, viaLocal })
                {
                    Assert.AreEqual(BindingKind.Triangle, e.Kind);
                    Assert.AreEqual(full.Element, e.Element, "slot for vertex " + i);
                    Assert.AreEqual(full.Weights, e.Weights, "weights for vertex " + i);
                    Assert.AreEqual(full.Offset, e.Offset, "offset for vertex " + i);
                }
                compared++;
            }
            Assert.Greater(compared, 50);
            Assert.AreEqual(BindingKind.Unbound, RenderMeshBinder.BindVertex(Vec3.Zero, asset.RestPositions, topo.RawTriangles, new List<int>(), null).Kind);
            // Dead candidates are skipped.
            var dead = new List<int> { 0 };
            topo.RemoveTriangle(0);
            Assert.AreEqual(BindingKind.Unbound, RenderMeshBinder.BindVertex(render.Positions[0], asset.RestPositions, topo.RawTriangles, dead, null).Kind);
        }

        [Test]
        public void KidneyRenderMeshBindsToItsVolumeAssetQuickly()
        {
            var render = GenerationTestUtil.KidneyRenderAndSim(out var sim, out var settings);
            Assert.AreEqual(2310, render.TriangleCount);
            var sw = Stopwatch.StartNew();
            var asset = GenerationTestUtil.Volume(sim, settings, out var report);
            double genMs = sw.Elapsed.TotalMilliseconds;
            RenderMeshBinder.Bind(render, asset, settings, report);
            sw.Stop();
            TestContext.WriteLine("kidney: volume generation " + genMs.ToString("0") + " ms, binding " + (sw.Elapsed.TotalMilliseconds - genMs).ToString("0") + " ms; " + report.Summary());
            Assert.Less(sw.Elapsed.TotalSeconds, 2.0, "volume generation plus binding under two seconds");
            GenerationTestUtil.AssertAssetConsistent(asset);
            Assert.AreEqual(SimulationMode.Volume, asset.Mode);
            Assert.Greater(asset.InteriorParticleCount, 30);
            var binding = asset.Binding;
            int tri = GenerationTestUtil.CountKind(binding, BindingKind.Triangle);
            int tet = GenerationTestUtil.CountKind(binding, BindingKind.Tetrahedron);
            int near = GenerationTestUtil.CountKind(binding, BindingKind.NearestParticles);
            int unbound = GenerationTestUtil.CountKind(binding, BindingKind.Unbound);
            TestContext.WriteLine("kidney binding: triangle " + tri + ", tet " + tet + ", nearest " + near + ", unbound " + unbound);
            Assert.AreEqual(0, unbound);
            Assert.GreaterOrEqual(tri, render.VertexCount * 0.95f);
            Assert.AreEqual(render.VertexCount, tri + tet + near);
            var topo = TopologyMesh.Build(asset.SurfaceParticleCount, asset.SurfaceTriangles);
            var outPos = new Vec3[render.VertexCount];
            RenderMeshBinder.Apply(binding, asset.RestPositions, topo.RawTriangles, outPos);
            float diag = render.ComputeBounds().Size.Length;
            for (int i = 0; i < outPos.Length; i++)
                if (binding.Entries[i].Kind == BindingKind.Triangle) Assert.Less(Vec3.Distance(outPos[i], render.Positions[i]), 1e-4f * diag, "rest error of vertex " + i);
        }

        [Test]
        public void InteriorRenderVerticesBindToTetrahedra()
        {
            // A sphere shell with a small sphere inside it as one render mesh: inner vertices are far from the surface.
            var outer = ProceduralMeshes.IcoSphere(0.1f, 3, "shell");
            var inner = ProceduralMeshes.IcoSphere(0.02f, 1, "core");
            var render = ProceduralMeshes.Merge(new[] { outer, inner }, new[] { Vec3.Zero, new Vec3(0.005f, 0f, 0f) });
            var sim = ProceduralMeshes.IcoSphere(0.1f, 3);
            var settings = GenerationTestUtil.Settings();
            settings.VoxelResolution = 12;
            var asset = GenerationTestUtil.Volume(sim, settings, out var report);
            Assert.AreEqual(SimulationMode.Volume, asset.Mode);
            RenderMeshBinder.Bind(render, asset, settings, report);
            var binding = asset.Binding;
            int firstInner = outer.VertexCount;
            int tets = 0, nearest = 0;
            for (int i = 0; i < render.VertexCount; i++)
            {
                var e = binding.Entries[i];
                if (i < firstInner) { Assert.AreEqual(BindingKind.Triangle, e.Kind, "shell vertex " + i); continue; }
                Assert.AreNotEqual(BindingKind.Triangle, e.Kind, "core vertex " + i + " is far from the surface");
                Assert.AreNotEqual(BindingKind.Unbound, e.Kind);
                if (e.Kind == BindingKind.Tetrahedron)
                {
                    tets++;
                    Assert.IsTrue(e.Element >= 0 && e.Element * 4 + 3 < binding.BindingTets.Length, "tet index into the binding copy");
                    Assert.AreEqual(1f, e.Weights.x + e.Weights.y + e.Weights.z + e.W4, 1e-4f);
                    Assert.GreaterOrEqual(MathF.Min(MathF.Min(e.Weights.x, e.Weights.y), MathF.Min(e.Weights.z, e.W4)), RenderMeshBinder.TetWeightTolerance);
                }
                else nearest++;
            }
            TestContext.WriteLine("core vertices: " + tets + " tetrahedron, " + nearest + " nearest particle");
            Assert.Greater(tets, inner.VertexCount / 2, "most core vertices lie inside lattice or skin tets");
            Assert.AreEqual(binding.BindingTets.Length / 4, CountDistinctTets(binding), "binding tets are a compact copy of only the used tets");
            Assert.Less(binding.BindingTets.Length / 4, asset.VolumeConstraints.Length);

            var topo = TopologyMesh.Build(asset.SurfaceParticleCount, asset.SurfaceTriangles);
            var outPos = new Vec3[render.VertexCount];
            RenderMeshBinder.Apply(binding, asset.RestPositions, topo.RawTriangles, outPos);
            for (int i = firstInner; i < render.VertexCount; i++)
                if (binding.Entries[i].Kind == BindingKind.Tetrahedron)
                    Assert.Less(Vec3.Distance(outPos[i], render.Positions[i]), 1e-6f, "tet interpolation reproduces vertex " + i);
            // Translation moves tet and nearest particle bound vertices rigidly.
            var moved = new Vec3[asset.ParticleCount];
            var shift = new Vec3(-1f, 0.5f, 2f);
            for (int i = 0; i < moved.Length; i++) moved[i] = asset.RestPositions[i] + shift;
            var outMoved = new Vec3[render.VertexCount];
            RenderMeshBinder.Apply(binding, moved, topo.RawTriangles, outMoved);
            for (int i = 0; i < outMoved.Length; i++) Assert.Less(Vec3.Distance(outMoved[i], outPos[i] + shift), 1e-5f);
        }

        [Test]
        public void NearestParticleFallbackTriggersAWarning()
        {
            // Surface asset (no tets) with render vertices far away from it.
            var sim = ProceduralMeshes.IcoSphere(0.1f, 3);
            var render = ProceduralMeshes.Merge(new[] { ProceduralMeshes.IcoSphere(0.1f, 3), ProceduralMeshes.IcoSphere(0.02f, 2) }, new[] { Vec3.Zero, Vec3.Zero });
            var settings = GenerationTestUtil.Settings();
            var asset = GenerationTestUtil.Surface(sim, settings, out var report);
            RenderMeshBinder.Bind(render, asset, settings, report);
            int near = GenerationTestUtil.CountKind(asset.Binding, BindingKind.NearestParticles);
            Assert.AreEqual(162, near, "the 162 inner vertices use the fallback");
            Assert.AreEqual(642, GenerationTestUtil.CountKind(asset.Binding, BindingKind.Triangle));
            Assert.IsTrue(GenerationTestUtil.HasWarningContaining(report, "nearest particle"));
            for (int i = 0; i < asset.Binding.Entries.Length; i++)
            {
                var e = asset.Binding.Entries[i];
                if (e.Kind != BindingKind.NearestParticles) continue;
                Assert.AreEqual(1f, e.Weights.x + e.Weights.y + e.Weights.z, 1e-5f);
                Assert.IsTrue(e.Element != e.Element2 && e.Element2 != e.Element3 && e.Element != e.Element3, "three distinct particles");
                Assert.IsTrue(e.Element >= 0 && e.Element2 >= 0 && e.Element3 >= 0);
            }
        }

        [Test]
        public void IgnoredSubMeshRenderVerticesAreUnbound()
        {
            var sphere = ProceduralMeshes.TwoMaterialSphere();
            var settings = GenerationTestUtil.Settings();
            settings.SubMeshRoles = new[] { SubMeshRole.Deformable, SubMeshRole.Ignored };
            var asset = GenerationTestUtil.Surface(sphere, settings, out var report);
            foreach (int id in asset.SurfaceTriangleSubMesh) Assert.AreEqual(0, id);
            RenderMeshBinder.Bind(sphere, asset, settings, report);
            var bandOnly = new HashSet<int>();
            var capUsed = new HashSet<int>();
            for (int t = 0; t < sphere.TriangleCount; t++)
                for (int j = 0; j < 3; j++)
                    (sphere.TriangleSubMeshIds[t] == 1 ? bandOnly : capUsed).Add(sphere.Triangles[t * 3 + j]);
            bandOnly.ExceptWith(capUsed);
            Assert.Greater(bandOnly.Count, 0);
            for (int i = 0; i < sphere.VertexCount; i++)
            {
                var e = asset.Binding.Entries[i];
                if (bandOnly.Contains(i)) Assert.AreEqual(BindingKind.Unbound, e.Kind, "band vertex " + i);
                else Assert.AreEqual(BindingKind.Triangle, e.Kind, "cap vertex " + i);
            }
            Assert.AreEqual(sphere.VertexCount - bandOnly.Count, report.BoundRenderVertices);
            // Unbound vertices are untouched by Apply.
            var topo = TopologyMesh.Build(asset.SurfaceParticleCount, asset.SurfaceTriangles);
            var outPos = new Vec3[sphere.VertexCount];
            RenderMeshBinder.Apply(asset.Binding, asset.RestPositions, topo.RawTriangles, outPos);
            foreach (int v in bandOnly) Assert.AreEqual(Vec3.Zero, outPos[v]);
            // The same with a Rigid band: also unbound, since rigid parts follow their own transform.
            settings.SubMeshRoles = new[] { SubMeshRole.Deformable, SubMeshRole.Rigid };
            var rigidAsset = GenerationTestUtil.Surface(sphere, settings, out var rigidReport);
            RenderMeshBinder.Bind(sphere, rigidAsset, settings, rigidReport);
            foreach (int v in bandOnly) Assert.AreEqual(BindingKind.Unbound, rigidAsset.Binding.Entries[v].Kind);
        }

        [Test]
        public void EmptyInputsAreHandled()
        {
            var asset = new SoftBodyAssetData();
            var report = new BuildReport();
            RenderMeshBinder.Bind(ProceduralMeshes.IcoSphere(0.1f, 1), asset, null, report);
            Assert.AreEqual(42, asset.Binding.Count);
            foreach (var e in asset.Binding.Entries) Assert.AreEqual(BindingKind.Unbound, e.Kind);
            Assert.IsFalse(report.Success);
            var withSurface = GenerationTestUtil.Surface(ProceduralMeshes.IcoSphere(0.1f, 1), GenerationTestUtil.Settings(), out var r2);
            RenderMeshBinder.Bind(new MeshData(), withSurface, null, r2);
            Assert.AreEqual(0, withSurface.Binding.Count);
        }

        private static int CountDistinctTets(RenderBindingData binding)
        {
            var seen = new HashSet<long>();
            int[] t = binding.BindingTets;
            for (int i = 0; i + 3 < t.Length; i += 4)
            {
                long key = ((long)t[i] << 48) ^ ((long)t[i + 1] << 32) ^ ((long)t[i + 2] << 16) ^ t[i + 3];
                seen.Add(key);
            }
            return seen.Count;
        }
    }
}

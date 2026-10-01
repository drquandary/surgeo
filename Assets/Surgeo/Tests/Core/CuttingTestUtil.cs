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
    /// <summary>Shared helpers for the cutting tests: state construction, blade sweeps and consistency checks.</summary>
    internal static class CuttingTestUtil
    {
        public static BuildSettings Settings(BendingMode bending = BendingMode.Distance)
        {
            var s = new BuildSettings();
            s.ApplyResolutionPreset();
            s.Bending = bending;
            return s;
        }

        public static SoftBodyState SurfaceState(MeshData mesh, MaterialPresetData material = null, BendingMode bending = BendingMode.Distance, BuildSettings settings = null)
        {
            material ??= MaterialPresetData.Skin();
            settings ??= Settings(bending);
            var asset = new SoftBodyAssetData();
            var report = new BuildReport();
            SimulationMeshGenerator.GenerateSurface(mesh, material, settings, asset, report);
            Assert.IsTrue(report.Success, report.Summary());
            return SoftBodyState.FromAsset(asset, material);
        }

        public static SoftBodyState VolumeState(MeshData mesh, MaterialPresetData material = null, BuildSettings settings = null)
        {
            material ??= MaterialPresetData.Liver();
            settings ??= Settings();
            var asset = new SoftBodyAssetData();
            var report = new BuildReport();
            VolumeGenerator.GenerateVolume(mesh, material, settings, asset, report);
            Assert.IsTrue(report.Success, report.Summary());
            Assert.AreEqual(SimulationMode.Volume, asset.Mode, report.Summary());
            return SoftBodyState.FromAsset(asset, material);
        }

        /// <summary>A blade of half height halfDepth around the path from a to b (the edge is along up), moving at speed.</summary>
        public static BladeSweep Sweep(Vec3 from, Vec3 to, Vec3 up, float halfDepth, float speed = 0.5f, float force = 0f)
        {
            up = up.Normalized;
            var s = new BladeSweep(from + up * halfDepth, from - up * halfDepth, to + up * halfDepth, to - up * halfDepth, Vec3.Cross(up, (to - from).Normalized).Normalized, speed, force);
            return s;
        }

        public static CutSettings DefaultSettings() => new CutSettings { MaxTrianglesPerCut = 256 };

        public static int Components(SoftBodyState s, out int[] labels)
        {
            labels = new int[s.ParticleCount];
            return s.Surface.ConnectedComponents(labels);
        }

        public static int Components(SoftBodyState s) => Components(s, out _);

        public static int BoundaryEdges(SoftBodyState s)
        {
            s.Surface.CountEdgeTypes(out int boundary, out _, out _);
            return boundary;
        }

        public static int BoundaryLoops(SoftBodyState s) => s.Surface.BoundaryLoops().Count;

        public static float TotalMass(SoftBodyState s)
        {
            double m = 0.0;
            for (int i = 0; i < s.ParticleCount; i++) if (s.InvMass[i] > 0f) m += 1.0 / s.InvMass[i];
            return (float)m;
        }

        public static int CountFlag(SoftBodyState s, ParticleFlags flag)
        {
            int n = 0;
            for (int i = 0; i < s.ParticleCount; i++) if ((s.Flags[i] & flag) == flag) n++;
            return n;
        }

        public static int CountType(SoftBodyState s, DistanceConstraintType type)
        {
            int n = 0;
            for (int i = 0; i < s.Distance.Count; i++) if (s.Distance.Items[i].Type == type) n++;
            return n;
        }

        /// <summary>
        /// Topology valid, every number finite, every constraint index in range, no distance, bending or volume constraint
        /// joining two surface particles of different components, every surface edge has exactly one structural constraint.
        /// </summary>
        public static void AssertConsistent(SoftBodyState s, string context = "")
        {
            Assert.IsNull(s.Surface.Validate(), "topology " + context);
            Assert.AreEqual(s.ParticleCount, s.Surface.VertexCount, "surface vertex count tracks particles " + context);
            int n = s.ParticleCount;
            for (int i = 0; i < n; i++)
            {
                Assert.IsTrue(s.Positions[i].IsFinite && s.PrevPositions[i].IsFinite && s.Velocities[i].IsFinite && s.RestPositions[i].IsFinite, "particle " + i + " finite " + context);
                Assert.IsFalse(float.IsNaN(s.InvMass[i]) || float.IsInfinity(s.InvMass[i]) || s.InvMass[i] < 0f, "inverse mass " + i + " " + context);
            }
            int comps = Components(s, out int[] labels);
            var edgeConstraints = new Dictionary<long, int>(EdgeKeyComparer.Instance);
            for (int i = 0; i < s.Distance.Count; i++)
            {
                var c = s.Distance.Items[i];
                Assert.IsTrue(c.A >= 0 && c.A < n && c.B >= 0 && c.B < n && c.A != c.B, "distance constraint " + i + " indices " + context);
                Assert.IsFalse(float.IsNaN(c.RestLength) || c.RestLength < 0f, "rest length " + i + " " + context);
                if (labels[c.A] >= 0 && labels[c.B] >= 0) Assert.AreEqual(labels[c.A], labels[c.B], "distance constraint " + i + " (" + c.Type + " " + c.A + "," + c.B + ") joins two components " + context);
                if (c.Type == DistanceConstraintType.Structural)
                {
                    long k = TopologyMesh.EdgeKey(c.A, c.B);
                    edgeConstraints.TryGetValue(k, out int count);
                    edgeConstraints[k] = count + 1;
                }
            }
            for (int i = 0; i < s.Bending.Count; i++)
            {
                var c = s.Bending.Items[i];
                Assert.IsTrue(c.A >= 0 && c.A < n && c.B >= 0 && c.B < n && c.C >= 0 && c.C < n && c.D >= 0 && c.D < n, "bending " + i + " " + context);
                if (labels[c.A] >= 0 && labels[c.C] >= 0) Assert.AreEqual(labels[c.A], labels[c.C], "bending " + i + " joins components " + context);
                if (labels[c.A] >= 0 && labels[c.D] >= 0) Assert.AreEqual(labels[c.A], labels[c.D], "bending " + i + " joins components " + context);
            }
            for (int i = 0; i < s.Volume.Count; i++)
            {
                var c = s.Volume.Items[i];
                Assert.IsTrue(c.A >= 0 && c.A < n && c.B >= 0 && c.B < n && c.C >= 0 && c.C < n && c.D >= 0 && c.D < n, "tet " + i + " " + context);
                int l = -1;
                foreach (int p in new[] { c.A, c.B, c.C, c.D })
                {
                    if (labels[p] < 0) continue;
                    if (l < 0) l = labels[p]; else Assert.AreEqual(l, labels[p], "tet " + i + " joins components " + context);
                }
            }
            // Every alive surface edge carries exactly one structural constraint (no duplicates, none missing).
            foreach (long key in s.Surface.EdgeKeys)
            {
                edgeConstraints.TryGetValue(key, out int count);
                TopologyMesh.DecodeEdgeKey(key, out int a, out int b);
                Assert.AreEqual(1, count, "structural constraints on edge (" + a + "," + b + ") " + context);
            }
            Assert.AreEqual(s.Surface.EdgeCount, edgeConstraints.Count, "structural constraints only on surface edges " + context);
            Assert.AreEqual(s.Surface.TriangleSlotCount, s.SurfaceTriangleSubMesh.Count, "submesh ids per slot " + context);
        }

        public static float MinTriangleQuality(SoftBodyState s, IList<int> slots)
        {
            float min = 1f;
            for (int k = 0; k < slots.Count; k++)
            {
                int t = slots[k];
                if (!s.Surface.IsAlive(t)) continue;
                s.Surface.GetTriangle(t, out int a, out int b, out int c);
                min = MathF.Min(min, MathUtil.TriangleQuality(s.Positions[a], s.Positions[b], s.Positions[c]));
            }
            return min;
        }

        public static string Describe(CutResult r) => r.ToString();
    }
}

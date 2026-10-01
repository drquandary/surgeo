using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// Inspects a mesh and decides what kind of thing it is (open surface, thin shell, solid, ...) and how it should be
    /// simulated. Linear in the mesh size: topology through <see cref="TopologyMesh"/>, welding through a spatial hash,
    /// thickness through a bounded number of BVH ray casts. Never throws on garbage input.
    /// </summary>
    public static class SoftBodyMeshAnalyzer
    {
        /// <summary>Upper bound on the number of surface samples used for the thickness estimate.</summary>
        public const int ThicknessSampleCount = 2048;

        /// <summary>Which optional parts of the analysis to run (the repair stage skips what it does not need).</summary>
        public sealed class Options
        {
            /// <summary>Compute topology on the welded connectivity (settings.WeldToleranceRelative). Off means exact indices only.</summary>
            public bool WeldForTopology = true;
            public bool ComputeThickness = true;
            public bool ComputeBoundaryLoops = true;
            /// <summary>When several significant components exist, analyze the largest one to pick the mode.</summary>
            public bool ClassifyLargestComponent = true;
            public static readonly Options Default = new Options();
        }

        public static MeshAnalysisReport Analyze(MeshData mesh, BuildSettings settings) => Analyze(mesh, settings, Options.Default);

        public static MeshAnalysisReport Analyze(MeshData mesh, BuildSettings settings, Options options)
        {
            settings ??= new BuildSettings();
            options ??= Options.Default;
            var sw = Stopwatch.StartNew();
            var r = new MeshAnalysisReport();
            if (mesh == null || mesh.Positions == null || mesh.Triangles == null)
            {
                r.Classification = GeometryClass.Invalid;
                r.Notes.Add("Mesh is null or has no arrays.");
                r.AnalysisMilliseconds = sw.Elapsed.TotalMilliseconds;
                return r;
            }
            try
            {
                AnalyzeCore(mesh, settings, options, r, 0);
            }
            catch (Exception ex)
            {
                // Analysis is diagnostic; a crash here must not take the pipeline down.
                r.Classification = GeometryClass.Invalid;
                r.Notes.Add("Analysis failed: " + ex.GetType().Name + ": " + ex.Message);
            }
            r.AnalysisMilliseconds = sw.Elapsed.TotalMilliseconds;
            return r;
        }

        private static void AnalyzeCore(MeshData mesh, BuildSettings settings, Options options, MeshAnalysisReport r, int depth)
        {
            Vec3[] pos = mesh.Positions;
            int[] tris = mesh.Triangles;
            r.VertexCount = pos.Length;
            r.TriangleCount = tris.Length / 3;
            r.SubMeshCount = mesh.SubMeshCount;
            r.HasNormals = mesh.HasNormals;
            r.HasUVs = mesh.HasUVs;
            if (tris.Length % 3 != 0) r.Notes.Add("Index count " + tris.Length + " is not a multiple of 3, trailing indices ignored.");

            // ---- bounds
            r.Bounds = ProcessingUtil.FiniteBounds(pos, out int nanCount);
            r.NaNVertexCount = nanCount;
            Vec3 size = r.Bounds.Size;
            r.BoundsDiagonal = size.Length;
            float minDim = size.MinComponent, maxDim = size.MaxComponent;
            r.AspectRatio = maxDim <= 0f ? 1f : (minDim <= maxDim * 1e-6f ? float.PositiveInfinity : maxDim / minDim);
            if (nanCount > 0) r.Notes.Add(nanCount + " vertices have NaN or infinite coordinates.");

            // ---- welding (duplicates + welded connectivity)
            float tolerance = settings.WeldToleranceRelative * r.BoundsDiagonal;
            int[] weldMap = null;
            if (pos.Length > 1)
            {
                weldMap = ProcessingUtil.BuildWeldMap(pos, tolerance, out int welded);
                r.DuplicateVertexCount = welded;
                if (!options.WeldForTopology) weldMap = null;
            }

            // ---- triangle classification
            int n = r.TriangleCount;
            double area = 0.0;
            float minQ = settings.MinTriangleQuality;
            for (int t = 0; t < n; t++)
            {
                if (!ProcessingUtil.IsIndexValid(tris, t, pos)) { r.OutOfRangeTriangleCount++; continue; }
                int a = tris[t * 3], b = tris[t * 3 + 1], c = tris[t * 3 + 2];
                int wa = a, wb = b, wc = c;
                if (weldMap != null) { wa = weldMap[a]; wb = weldMap[b]; wc = weldMap[c]; }
                if (a == b || b == c || a == c || wa == wb || wb == wc || wa == wc) { r.DegenerateTriangleCount++; continue; }
                Vec3 pa = pos[a], pb = pos[b], pc = pos[c];
                float ar = MathUtil.TriangleArea(pa, pb, pc);
                float q = MathUtil.TriangleQuality(pa, pb, pc);
                area += ar;
                if (ar <= 0f || q < minQ) r.DegenerateTriangleCount++;
                else if (q < ProcessingUtil.ThinTriangleQuality) r.ThinTriangleCount++;
            }
            r.SurfaceArea = (float)area;

            // ---- topology on the welded connectivity
            var tb = ProcessingUtil.BuildTopology(mesh, weldMap);
            TopologyMesh topo = tb.Topo;
            int[] corners = tb.Corners;
            int validTris = tb.TriangleCount;
            r.ValidTriangleCount = validTris;
            r.EdgeCount = topo.EdgeCount;
            topo.CountEdgeTypes(out r.BoundaryEdgeCount, out r.ManifoldEdgeCount, out r.NonManifoldEdgeCount);
            r.IsClosed = validTris > 0 && r.BoundaryEdgeCount == 0;

            // Boundary vertices with more than two boundary edges break the manifold property even without non manifold edges.
            bool manifoldVertices = true;
            int inconsistent = 0;
            double edgeSum = 0.0;
            float edgeMin = float.PositiveInfinity, edgeMax = 0f;
            {
                var boundaryPerVertex = new int[pos.Length];
                var edgeTris = new List<int>(4);
                foreach (long key in topo.EdgeKeys)
                {
                    TopologyMesh.DecodeEdgeKey(key, out int a, out int b);
                    float len = Vec3.Distance(pos[a], pos[b]);
                    edgeSum += len;
                    if (len < edgeMin) edgeMin = len;
                    if (len > edgeMax) edgeMax = len;
                    int count = topo.EdgeTriangleCount(a, b);
                    if (count == 1)
                    {
                        if (++boundaryPerVertex[a] > 2) manifoldVertices = false;
                        if (++boundaryPerVertex[b] > 2) manifoldVertices = false;
                    }
                    else if (count == 2)
                    {
                        topo.GetEdgeTriangles(a, b, edgeTris);
                        bool f0 = ProcessingUtil.TraversesForward(corners, edgeTris[0], a, b);
                        bool f1 = ProcessingUtil.TraversesForward(corners, edgeTris[1], a, b);
                        if (f0 == f1) inconsistent++;
                    }
                }
            }
            r.IsManifold = validTris > 0 && r.NonManifoldEdgeCount == 0 && manifoldVertices;
            r.WindingInconsistentEdges = inconsistent;
            r.AverageEdgeLength = r.EdgeCount > 0 ? (float)(edgeSum / r.EdgeCount) : 0f;
            r.MinEdgeLength = r.EdgeCount > 0 ? edgeMin : 0f;
            r.MaxEdgeLength = edgeMax;

            if (options.ComputeBoundaryLoops && r.BoundaryEdgeCount > 0) r.BoundaryLoopCount = topo.BoundaryLoops().Count;

            // ---- components
            int[] compCounts = Array.Empty<int>();
            int[] triLabels = null;
            if (validTris > 0)
            {
                triLabels = new int[topo.TriangleSlotCount];
                int compCount = topo.TriangleComponents(triLabels);
                compCounts = new int[compCount];
                for (int t = 0; t < validTris; t++) if (triLabels[t] >= 0) compCounts[triLabels[t]]++;
                Array.Sort(compCounts);
                Array.Reverse(compCounts);
            }
            r.ComponentCount = compCounts.Length;
            r.ComponentTriangleCounts = compCounts;
            int significant = 0;
            if (compCounts.Length > 0)
            {
                float threshold = compCounts[0] * settings.DropTinyComponentsFraction;
                for (int i = 0; i < compCounts.Length; i++) if (compCounts[i] >= threshold && compCounts[i] > 0) significant++;
            }
            r.SignificantComponentCount = significant;

            // ---- volume, winding, thickness
            double signedVolume = ProcessingUtil.SignedVolume(pos, corners, validTris);
            r.SignedVolume = (float)signedVolume;
            r.WindingLooksInverted = r.IsClosed && signedVolume < 0.0;
            bool nearlyClosed = validTris > 0 && (r.IsClosed || r.BoundaryEdgeFraction < settings.OpenBoundaryFraction);
            if (options.ComputeThickness && nearlyClosed && r.SurfaceArea > 0f)
            {
                r.EstimatedThickness = EstimateThickness(pos, corners, validTris, signedVolume, r.BoundsDiagonal, ThicknessSampleCount);
            }

            // ---- classification
            Classify(r, settings);
            if (r.Classification == GeometryClass.MultiComponent && options.ClassifyLargestComponent && depth == 0 && triLabels != null)
            {
                // The mode comes from the largest piece: extract it and classify it on its own.
                int largestLabel = -1, largestCount = -1;
                var perLabel = new int[compCounts.Length];
                for (int t = 0; t < validTris; t++) if (triLabels[t] >= 0) perLabel[triLabels[t]]++;
                for (int i = 0; i < perLabel.Length; i++) if (perLabel[i] > largestCount) { largestCount = perLabel[i]; largestLabel = i; }
                var keep = new List<int>(largestCount);
                for (int t = 0; t < validTris; t++) if (triLabels[t] == largestLabel) keep.Add(tb.TopoToMesh[t]);
                var sub = mesh.ExtractTriangles(keep, mesh.Name + "_largest");
                var subReport = new MeshAnalysisReport();
                AnalyzeCore(sub, settings, options, subReport, depth + 1);
                r.RecommendedMode = subReport.RecommendedMode;
                r.EstimatedThickness = subReport.EstimatedThickness;
                r.Notes.Add("Largest component (" + largestCount + " tris) classified as " + subReport.Classification + ".");
            }

            // ---- budget estimates
            Estimate(r, settings);
            AddNotes(r, settings);
        }

        /// <summary>Applies the classification rules to an already filled report.</summary>
        public static void Classify(MeshAnalysisReport r, BuildSettings settings)
        {
            if (r.ValidTriangleCount == 0 || !(r.SurfaceArea > 0f) || float.IsNaN(r.SurfaceArea) || float.IsInfinity(r.SurfaceArea))
            {
                r.Classification = GeometryClass.Invalid;
                r.RecommendedMode = SimulationMode.Surface;
                return;
            }
            bool thin = r.EstimatedThickness > 0f && r.BoundsDiagonal > 0f && r.EstimatedThickness / r.BoundsDiagonal < settings.ThinShellThicknessRatio;
            GeometryClass cls;
            SimulationMode mode;
            if (r.BoundaryEdgeCount > 0 && r.BoundaryEdgeFraction >= settings.OpenBoundaryFraction)
            {
                cls = GeometryClass.OpenSurface; mode = SimulationMode.Surface;
            }
            else if (r.BoundaryEdgeCount > 0 || r.NonManifoldEdgeCount > 0)
            {
                cls = GeometryClass.NearlyClosed; mode = thin ? SimulationMode.Surface : SimulationMode.Volume;
            }
            else if (thin)
            {
                cls = GeometryClass.ThinClosedShell; mode = SimulationMode.Surface;
            }
            else
            {
                cls = GeometryClass.ClosedSolid; mode = SimulationMode.Volume;
            }
            if (r.SignificantComponentCount > 1) cls = GeometryClass.MultiComponent;
            r.Classification = cls;
            r.RecommendedMode = mode;
        }

        /// <summary>Rough particle and constraint budget from the triangle target, used for the Quest cost estimate.</summary>
        public static void Estimate(MeshAnalysisReport r, BuildSettings settings)
        {
            int simTris = Math.Min(r.ValidTriangleCount, Math.Max(1, settings.TargetSurfaceTriangles));
            if (r.ValidTriangleCount == 0) simTris = 0;
            r.EstimatedSimulationTriangles = simTris;
            // Vertex to triangle ratio survives simplification roughly (Euler), so scale the source ratio.
            int usedVerts = Math.Max(1, r.VertexCount - r.DuplicateVertexCount - r.NaNVertexCount);
            float ratio = r.ValidTriangleCount > 0 ? MathUtil.Clamp((float)usedVerts / r.ValidTriangleCount, 0.3f, 1.5f) : 0.5f;
            int surface = simTris > 0 ? Math.Max(3, (int)(simTris * ratio) + 2) : 0;
            int interior = 0;
            bool volumeMode = r.RecommendedMode == SimulationMode.Volume && simTris > 0;
            if (volumeMode && r.SurfaceArea > 0f)
            {
                float spacing = MathF.Sqrt(2f * r.SurfaceArea / simTris) * MathF.Max(0.25f, settings.InteriorSpacingMultiplier);
                float vol = MathF.Abs(r.SignedVolume);
                if (spacing > 0f) interior = (int)Math.Min(int.MaxValue / 2, vol / (spacing * spacing * spacing));
            }
            int total = surface + interior;
            if (settings.MaxParticles > 0 && total > settings.MaxParticles)
            {
                float scale = (float)settings.MaxParticles / total;
                surface = (int)(surface * scale);
                interior = settings.MaxParticles - surface;
                total = settings.MaxParticles;
            }
            r.EstimatedSurfaceParticles = surface;
            r.EstimatedInteriorParticles = interior;
            r.EstimatedParticles = total;
            int surfaceEdges = (int)(simTris * 1.5f);
            int lattice = interior * (settings.LatticeShearConstraints ? 6 : 3);
            r.EstimatedDistanceConstraints = surfaceEdges + lattice + (interior > 0 ? surface : 0);
            r.EstimatedBendingConstraints = settings.Bending == BendingMode.None ? 0 : surfaceEdges;
            r.EstimatedVolumeConstraints = volumeMode && settings.GenerateVolumeConstraints ? interior * 5 : 0;
        }

        private static void AddNotes(MeshAnalysisReport r, BuildSettings settings)
        {
            if (r.DuplicateVertexCount > 0) r.Notes.Add(r.DuplicateVertexCount + " duplicate vertices will be welded (tolerance " + settings.WeldToleranceRelative + " x diagonal).");
            if (r.OutOfRangeTriangleCount > 0) r.Notes.Add(r.OutOfRangeTriangleCount + " triangles reference vertices outside the range or non finite positions and will be dropped.");
            if (r.DegenerateTriangleCount > 0) r.Notes.Add(r.DegenerateTriangleCount + " degenerate triangles (repeated index, zero area or quality below " + settings.MinTriangleQuality + ").");
            if (r.ThinTriangleCount > 0) r.Notes.Add(r.ThinTriangleCount + " thin triangles (quality below " + ProcessingUtil.ThinTriangleQuality + ").");
            if (r.NonManifoldEdgeCount > 0) r.Notes.Add(r.NonManifoldEdgeCount + " non manifold edges (more than two triangles).");
            if (r.BoundaryEdgeCount > 0) r.Notes.Add(r.BoundaryEdgeCount + " boundary edges in " + r.BoundaryLoopCount + " loops (" + (r.BoundaryEdgeFraction * 100f).ToString("0.##") + "% of edges).");
            if (r.WindingInconsistentEdges > 0) r.Notes.Add(r.WindingInconsistentEdges + " edges have inconsistent winding.");
            if (r.WindingLooksInverted) r.Notes.Add("Closed mesh with negative signed volume: normals point inward.");
            if (r.SignificantComponentCount > 1) r.Notes.Add(r.SignificantComponentCount + " significant components (" + r.ComponentCount + " total).");
            else if (r.ComponentCount > 1) r.Notes.Add((r.ComponentCount - 1) + " tiny components will be dropped.");
            if (r.Classification == GeometryClass.ThinClosedShell) r.Notes.Add("Closed but thin (thickness " + (r.ThicknessRatio * 100f).ToString("0.##") + "% of the diagonal): simulated as a surface with a pressure constraint.");
            if (r.TriangleCount > settings.TargetSurfaceTriangles) r.Notes.Add("Simplification will reduce " + r.TriangleCount + " to about " + settings.TargetSurfaceTriangles + " triangles.");
        }

        /// <summary>
        /// Median distance from area weighted surface samples to the opposite surface along the inward normal.
        /// Rays that miss (open regions) are ignored. Returns 0 when nothing was hit.
        /// </summary>
        internal static float EstimateThickness(Vec3[] pos, int[] corners, int triCount, double signedVolume, float diagonal, int maxSamples)
        {
            if (triCount == 0 || diagonal <= 0f) return 0f;
            var bvh = new TriangleBVH(pos, corners, triCount);
            float inwardSign = signedVolume < 0.0 ? 1f : -1f;
            float eps = MathF.Max(diagonal * 1e-5f, 1e-9f);
            var distances = new List<float>(Math.Min(triCount, maxSamples));
            var weights = new List<float>(Math.Min(triCount, maxSamples));

            void Sample(int t, float weight)
            {
                int i = t * 3;
                Vec3 a = pos[corners[i]], b = pos[corners[i + 1]], c = pos[corners[i + 2]];
                Vec3 nrm = MathUtil.TriangleNormalRaw(a, b, c);
                float len = nrm.Length;
                if (len <= 1e-30f) return;
                Vec3 dir = nrm * (inwardSign / len);
                Vec3 origin = (a + b + c) * (1f / 3f) + dir * eps;
                int hit = bvh.Raycast(origin, dir, out float tHit);
                if (hit < 0 || hit == t) return;
                distances.Add(tHit + eps);
                weights.Add(weight);
            }

            if (triCount <= maxSamples)
            {
                for (int t = 0; t < triCount; t++)
                {
                    int i = t * 3;
                    float ar = MathUtil.TriangleArea(pos[corners[i]], pos[corners[i + 1]], pos[corners[i + 2]]);
                    if (ar > 0f) Sample(t, ar);
                }
            }
            else
            {
                // Systematic sampling proportional to area: equal weights afterwards.
                var cumulative = new double[triCount];
                double total = 0.0;
                for (int t = 0; t < triCount; t++)
                {
                    int i = t * 3;
                    total += MathUtil.TriangleArea(pos[corners[i]], pos[corners[i + 1]], pos[corners[i + 2]]);
                    cumulative[t] = total;
                }
                if (total <= 0.0) return 0f;
                int cursor = 0;
                for (int k = 0; k < maxSamples; k++)
                {
                    double target = (k + 0.5) / maxSamples * total;
                    while (cursor < triCount - 1 && cumulative[cursor] < target) cursor++;
                    Sample(cursor, 1f);
                }
            }
            return ProcessingUtil.WeightedMedian(distances, weights);
        }
    }
}

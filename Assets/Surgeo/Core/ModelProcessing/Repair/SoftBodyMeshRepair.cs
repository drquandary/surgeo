using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// Turns an arbitrary triangle mesh into the cleanest surface it can: welded, without degenerate or duplicate
    /// triangles and dangling fins, tiny components dropped, small holes closed, consistently wound with outward
    /// normals, optionally rescaled. Every step is also available on its own so the validator can offer single fixes.
    /// Nothing here mutates the input mesh; every public method returns a new <see cref="MeshData"/>.
    /// UVs, normals (first occurrence on weld) and <see cref="MeshData.TriangleSubMeshIds"/> survive every step.
    /// </summary>
    public static class SoftBodyMeshRepair
    {
        private const string Stage = "repair";

        /// <summary>
        /// Boundary vertices closer than this fraction of the average edge length are zipped together (crack repair).
        /// Well below the spacing of any real boundary loop, well above the gaps exporters and scanners leave.
        /// </summary>
        public const float CrackZipEdgeFraction = 0.2f;

        /// <summary>Runs the full repair pipeline driven by the settings and fills the report counters. Never throws.</summary>
        public static MeshData Repair(MeshData source, BuildSettings settings, BuildReport report)
        {
            settings ??= new BuildSettings();
            report ??= new BuildReport();
            if (source == null)
            {
                report.Error(Stage, "Source mesh is null.");
                return new MeshData(Array.Empty<Vec3>(), Array.Empty<int>(), "null");
            }

            MeshData work;
            try
            {
                work = source.Clone();
                if (work.Positions == null) work.Positions = Array.Empty<Vec3>();
                if (work.Triangles == null) work.Triangles = Array.Empty<int>();
                if (work.Normals != null && work.Normals.Length != work.Positions.Length) work.Normals = null;
                if (work.UVs != null && work.UVs.Length != work.Positions.Length) work.UVs = null;
                if (work.Triangles.Length % 3 != 0)
                {
                    report.Warn(Stage, "Index count " + work.Triangles.Length + " is not a multiple of 3; trailing indices dropped.");
                    Array.Resize(ref work.Triangles, work.Triangles.Length - work.Triangles.Length % 3);
                }
                if (work.TriangleSubMeshIds != null && work.TriangleSubMeshIds.Length != work.TriangleCount) work.TriangleSubMeshIds = null;
                ProcessingUtil.EnsureTriangleSubMeshIds(work);
            }
            catch (Exception ex)
            {
                report.Error(Stage, "Could not read the source mesh: " + ex.Message);
                return new MeshData(Array.Empty<Vec3>(), Array.Empty<int>(), source.Name ?? "mesh");
            }
            int[] materials = ProcessingUtil.MaterialIndices(work, out int subMeshCount);

            if (report.SourceTriangles == 0 && report.SourceVertices == 0)
            {
                report.SourceVertices = work.VertexCount;
                report.SourceTriangles = work.TriangleCount;
                report.SourceSubMeshes = subMeshCount;
                report.SourceBounds = ProcessingUtil.FiniteBounds(work.Positions, out _);
            }

            float diagonal = ProcessingUtil.FiniteBounds(work.Positions, out int nanVerts).Size.Length;
            if (nanVerts > 0) report.Warn(Stage, nanVerts + " vertices have NaN or infinite coordinates; triangles using them are dropped.");
            var sw = new Stopwatch();

            // 1. indices
            work = Step(work, report, sw, "validateIndices", m =>
            {
                int dropped = ValidateIndicesInPlace(m);
                if (dropped > 0) report.Warn(Stage, dropped + " triangles with out of range indices or non finite vertices dropped.");
                if (m.TriangleCount == 0) report.Error(Stage, "No valid triangles survive index validation.");
            });

            // 2. weld
            float tolerance = MathF.Max(0f, settings.WeldToleranceRelative) * diagonal;
            work = Step(work, report, sw, "weld", m =>
            {
                int welded = WeldVerticesInPlace(m, tolerance, out int collapsed);
                report.WeldedVertices = welded;
                report.RemovedDegenerateTriangles += collapsed;
                if (welded > 0) report.Info(Stage, "Welded " + welded + " vertices (tolerance " + tolerance.ToString("0.#######") + ").");
            });

            // 2b. hairline cracks between boundary vertices
            work = Step(work, report, sw, "cracks", m =>
            {
                int zipped = ZipCracksInPlace(m, CrackZipEdgeFraction, out int collapsed);
                report.WeldedVertices += zipped;
                report.RemovedDegenerateTriangles += collapsed;
                if (zipped > 0) report.Info(Stage, "Zipped " + zipped + " boundary vertices across hairline cracks.");
            });

            // 3. degenerate + duplicate triangles
            if (settings.RemoveDegenerateTriangles)
            {
                work = Step(work, report, sw, "degenerate", m =>
                {
                    int removed = RemoveDegenerateTrianglesInPlace(m, settings.MinTriangleQuality, out int duplicates);
                    report.RemovedDegenerateTriangles += removed;
                    if (removed > 0) report.Info(Stage, "Removed " + removed + " degenerate triangles (" + duplicates + " of them duplicates).");
                });
            }

            // 4. dangling fins on non manifold edges
            work = Step(work, report, sw, "fins", m =>
            {
                int fins = RemoveDanglingFinsInPlace(m);
                if (fins > 0) report.Info(Stage, "Removed " + fins + " dangling fin triangles from non manifold edges.");
            });

            // 5. tiny components
            if (settings.DropTinyComponentsFraction > 0f)
            {
                work = Step(work, report, sw, "components", m =>
                {
                    int dropped = DropTinyComponentsInPlace(m, settings.DropTinyComponentsFraction, out int droppedTris);
                    report.DroppedComponents = dropped;
                    if (dropped > 0) report.Info(Stage, "Dropped " + dropped + " tiny components (" + droppedTris + " triangles).");
                });
            }

            // 6. winding (before hole closing so boundary loops walk in a consistent direction)
            int flips = 0;
            if (settings.FixWinding)
            {
                work = Step(work, report, sw, "winding", m => { flips += FixWindingInPlace(m); });
            }

            // 7. holes
            if (settings.CloseHolesUpToVertices >= 3)
            {
                work = Step(work, report, sw, "holes", m =>
                {
                    int closed = CloseSmallHolesInPlace(m, settings.CloseHolesUpToVertices, out int addedTris);
                    report.ClosedHoles = closed;
                    if (closed > 0)
                    {
                        report.Info(Stage, "Closed " + closed + " holes with " + addedTris + " triangles.");
                        if (settings.FixWinding) flips += FixWindingInPlace(m);
                    }
                });
            }
            report.FlippedTriangles = flips;
            if (flips > 0) report.Info(Stage, "Flipped " + flips + " triangles for consistent outward winding.");

            // 8. compaction
            work = Step(work, report, sw, "compact", m =>
            {
                int unused = RemoveUnusedVerticesInPlace(m);
                if (unused > 0) report.Info(Stage, "Removed " + unused + " unused vertices.");
            });

            // 9. normals
            bool normalsValid = HasValidNormals(work);
            if (settings.RecalculateNormals || !normalsValid)
            {
                work = Step(work, report, sw, "normals", m =>
                {
                    if (!normalsValid && !settings.RecalculateNormals) report.Info(Stage, "Normals missing or invalid; recalculated.");
                    RecalculateNormalsInPlace(m);
                });
            }

            // 10. scale
            work = Step(work, report, sw, "scale", m =>
            {
                float scale = NormalizeScaleInPlace(m, settings.NormalizeLargestDimensionTo);
                report.ScaleApplied = scale;
                if (MathF.Abs(scale - 1f) > 1e-6f) report.Info(Stage, "Rescaled by " + scale.ToString("0.######") + " so the largest dimension is " + settings.NormalizeLargestDimensionTo + ".");
            });

            // 11. submesh ranges and final statistics
            try
            {
                ProcessingUtil.EnsureTriangleSubMeshIds(work);
                work.RebuildSubMeshesFromIds(subMeshCount, materials);
            }
            catch (Exception ex)
            {
                report.Error(Stage, "Submesh rebuild failed: " + ex.Message);
                work.EnsureSubMeshes();
            }
            sw.Restart();
            FillReportStatistics(work, settings, report);
            report.StageMilliseconds["repair.stats"] = sw.Elapsed.TotalMilliseconds;
            if (work.TriangleCount == 0) report.Error(Stage, "Repair produced an empty mesh.");
            else
            {
                if (!report.IsClosed) report.Warn(Stage, "Mesh is still open after repair (" + report.BoundaryEdges + " boundary edges in " + report.BoundaryLoops + " loops).");
                if (report.NonManifoldEdges > 0) report.Warn(Stage, report.NonManifoldEdges + " non manifold edges remain after repair.");
            }
            return work;
        }

        /// <summary>Runs one step under a try/catch: on failure the previous mesh is kept and an error is recorded.</summary>
        private static MeshData Step(MeshData current, BuildReport report, Stopwatch sw, string name, Action<MeshData> action)
        {
            var backup = current.Clone();
            sw.Restart();
            try
            {
                action(current);
                report.StageMilliseconds["repair." + name] = sw.Elapsed.TotalMilliseconds;
                return current;
            }
            catch (Exception ex)
            {
                report.Error(Stage, "Step '" + name + "' failed and was skipped: " + ex.GetType().Name + ": " + ex.Message);
                report.StageMilliseconds["repair." + name] = sw.Elapsed.TotalMilliseconds;
                return backup;
            }
        }

        /// <summary>Copies the final topology and geometry numbers into the build report.</summary>
        public static void FillReportStatistics(MeshData mesh, BuildSettings settings, BuildReport report)
        {
            var opts = new SoftBodyMeshAnalyzer.Options { WeldForTopology = false, ComputeThickness = true, ComputeBoundaryLoops = true, ClassifyLargestComponent = false };
            var a = SoftBodyMeshAnalyzer.Analyze(mesh, settings, opts);
            report.ComponentCount = a.ComponentCount;
            report.BoundaryEdges = a.BoundaryEdgeCount;
            report.NonManifoldEdges = a.NonManifoldEdgeCount;
            report.BoundaryLoops = a.BoundaryLoopCount;
            report.IsClosed = a.IsClosed;
            report.IsManifold = a.IsManifold;
            report.EstimatedThickness = a.EstimatedThickness;
            report.SurfaceArea = a.SurfaceArea;
            report.EnclosedVolume = a.IsClosed ? a.SignedVolume : 0f;
            if (report.Classification == GeometryClass.Unknown) report.Classification = a.Classification;
        }

        // ------------------------------------------------------------------------------------------------ public single steps

        /// <summary>Drops triangles whose indices are outside the vertex range or reference non finite vertices.</summary>
        public static MeshData ValidateIndices(MeshData mesh, out int droppedTriangles)
        {
            var m = Prepare(mesh);
            droppedTriangles = ValidateIndicesInPlace(m);
            return m;
        }

        /// <summary>Merges vertices closer than tolerance (position only, first occurrence keeps its UV and normal). Triangles that collapse are removed.</summary>
        public static MeshData WeldVertices(MeshData mesh, float tolerance) => WeldVertices(mesh, tolerance, out _, out _);

        public static MeshData WeldVertices(MeshData mesh, float tolerance, out int weldedVertices, out int collapsedTriangles)
        {
            var m = Prepare(mesh);
            weldedVertices = WeldVerticesInPlace(m, tolerance, out collapsedTriangles);
            return m;
        }

        /// <summary>Zips boundary vertices closer than edgeFraction times the average edge length (hairline crack repair). Interior vertices are untouched.</summary>
        public static MeshData ZipCracks(MeshData mesh, float edgeFraction, out int zippedVertices)
        {
            var m = Prepare(mesh);
            zippedVertices = ZipCracksInPlace(m, edgeFraction, out _);
            return m;
        }

        /// <summary>Removes triangles with repeated or invalid indices, zero area, quality below minQuality, and duplicate triangles.</summary>
        public static MeshData RemoveDegenerateTriangles(MeshData mesh, float minQuality) => RemoveDegenerateTriangles(mesh, minQuality, out _);

        public static MeshData RemoveDegenerateTriangles(MeshData mesh, float minQuality, out int removed)
        {
            var m = Prepare(mesh);
            removed = RemoveDegenerateTrianglesInPlace(m, minQuality, out _);
            return m;
        }

        /// <summary>Removes triangles hanging off a non manifold edge whose other two edges are free (fins).</summary>
        public static MeshData RemoveDanglingFins(MeshData mesh, out int removed)
        {
            var m = Prepare(mesh);
            removed = RemoveDanglingFinsInPlace(m);
            return m;
        }

        /// <summary>Makes winding consistent across manifold edges and outward for closed components. Returns the number of flipped triangles.</summary>
        public static MeshData FixWinding(MeshData mesh) => FixWinding(mesh, out _);

        public static MeshData FixWinding(MeshData mesh, out int flipped)
        {
            var m = Prepare(mesh);
            flipped = FixWindingInPlace(m);
            return m;
        }

        /// <summary>Keeps components whose triangle count is at least fraction times the largest component.</summary>
        public static MeshData DropTinyComponents(MeshData mesh, float fraction) => DropTinyComponents(mesh, fraction, out _);

        public static MeshData DropTinyComponents(MeshData mesh, float fraction, out int droppedComponents)
        {
            var m = Prepare(mesh);
            droppedComponents = DropTinyComponentsInPlace(m, fraction, out _);
            return m;
        }

        /// <summary>Fan triangulates boundary loops with at most maxLoopVertices vertices (a centroid vertex is added for loops longer than 3).</summary>
        public static MeshData CloseSmallHoles(MeshData mesh, int maxLoopVertices) => CloseSmallHoles(mesh, maxLoopVertices, out _);

        public static MeshData CloseSmallHoles(MeshData mesh, int maxLoopVertices, out int closedHoles)
        {
            var m = Prepare(mesh);
            closedHoles = CloseSmallHolesInPlace(m, maxLoopVertices, out _);
            return m;
        }

        /// <summary>Removes vertices no triangle references.</summary>
        public static MeshData RemoveUnusedVertices(MeshData mesh, out int removed)
        {
            var m = Prepare(mesh);
            removed = RemoveUnusedVerticesInPlace(m);
            return m;
        }

        /// <summary>Area weighted smooth normals on a copy. Triangles with invalid indices are ignored.</summary>
        public static MeshData RecalculateNormals(MeshData mesh)
        {
            var m = Prepare(mesh);
            RecalculateNormalsInPlace(m);
            return m;
        }

        internal static void RecalculateNormalsInPlace(MeshData m)
        {
            var n = new Vec3[m.Positions.Length];
            int tc = m.TriangleCount;
            for (int t = 0; t < tc; t++)
            {
                if (!ProcessingUtil.IsIndexValid(m.Triangles, t, m.Positions)) continue;
                m.GetTriangle(t, out int a, out int b, out int c);
                Vec3 fn = MathUtil.TriangleNormalRaw(m.Positions[a], m.Positions[b], m.Positions[c]);
                n[a] += fn; n[b] += fn; n[c] += fn;
            }
            for (int i = 0; i < n.Length; i++) n[i] = n[i].Normalized;
            m.Normals = n;
        }

        /// <summary>
        /// Uniformly rescales so the largest bounds dimension equals settings.NormalizeLargestDimensionTo (0 keeps the scale).
        /// The object stays at its source origin. sourceToSim is identity when nothing changed.
        /// </summary>
        public static MeshData NormalizeScale(MeshData mesh, BuildSettings settings, out Transform3 sourceToSim)
        {
            var m = Prepare(mesh);
            float scale = NormalizeScaleInPlace(m, settings == null ? 0f : settings.NormalizeLargestDimensionTo);
            sourceToSim = MathF.Abs(scale - 1f) > 1e-6f ? new Transform3(Mat3.Scale(new Vec3(scale)), Vec3.Zero) : Transform3.Identity;
            return m;
        }

        /// <summary>True when the mesh carries one finite, non zero normal per vertex.</summary>
        public static bool HasValidNormals(MeshData mesh)
        {
            if (!mesh.HasNormals) return false;
            for (int i = 0; i < mesh.Normals.Length; i++)
            {
                Vec3 n = mesh.Normals[i];
                if (!n.IsFinite || n.LengthSq < 1e-12f) return false;
            }
            return true;
        }

        // ------------------------------------------------------------------------------------------------ in place implementations

        private static MeshData Prepare(MeshData mesh)
        {
            var m = mesh.Clone();
            if (m.Positions == null) m.Positions = Array.Empty<Vec3>();
            if (m.Triangles == null) m.Triangles = Array.Empty<int>();
            if (m.Triangles.Length % 3 != 0) Array.Resize(ref m.Triangles, m.Triangles.Length - m.Triangles.Length % 3);
            if (m.Normals != null && m.Normals.Length != m.Positions.Length) m.Normals = null;
            if (m.UVs != null && m.UVs.Length != m.Positions.Length) m.UVs = null;
            if (m.TriangleSubMeshIds != null && m.TriangleSubMeshIds.Length != m.TriangleCount) m.TriangleSubMeshIds = null;
            ProcessingUtil.EnsureTriangleSubMeshIds(m);
            return m;
        }

        /// <summary>Removes the flagged triangles keeping TriangleSubMeshIds aligned. Returns the number removed.</summary>
        private static int RemoveTriangles(MeshData m, bool[] remove)
        {
            int n = m.TriangleCount;
            int keep = 0;
            for (int t = 0; t < n; t++) if (!remove[t]) keep++;
            if (keep == n) return 0;
            var tris = new int[keep * 3];
            var ids = m.TriangleSubMeshIds != null ? new int[keep] : null;
            int w = 0;
            for (int t = 0; t < n; t++)
            {
                if (remove[t]) continue;
                tris[w * 3] = m.Triangles[t * 3]; tris[w * 3 + 1] = m.Triangles[t * 3 + 1]; tris[w * 3 + 2] = m.Triangles[t * 3 + 2];
                if (ids != null) ids[w] = m.TriangleSubMeshIds[t];
                w++;
            }
            m.Triangles = tris;
            if (ids != null) m.TriangleSubMeshIds = ids;
            m.EnsureSubMeshes();
            return n - keep;
        }

        internal static int ValidateIndicesInPlace(MeshData m)
        {
            int n = m.TriangleCount;
            var remove = new bool[n];
            int count = 0;
            for (int t = 0; t < n; t++)
            {
                if (!ProcessingUtil.IsIndexValid(m.Triangles, t, m.Positions)) { remove[t] = true; count++; }
            }
            if (count > 0) RemoveTriangles(m, remove);
            return count;
        }

        internal static int WeldVerticesInPlace(MeshData m, float tolerance, out int collapsedTriangles)
        {
            collapsedTriangles = 0;
            int n = m.VertexCount;
            if (n == 0) return 0;
            int[] map = ProcessingUtil.BuildWeldMap(m.Positions, tolerance, out int welded);
            if (welded == 0) return 0;
            ApplyWeldMapInPlace(m, map, out collapsedTriangles);
            return welded;
        }

        /// <summary>
        /// Welds boundary vertices that lie within edgeFraction times the average edge length of each other and are not
        /// already joined by an edge. Closes the hairline cracks scans and exporters leave behind without touching interior vertices.
        /// </summary>
        internal static int ZipCracksInPlace(MeshData m, float edgeFraction, out int collapsedTriangles)
        {
            collapsedTriangles = 0;
            if (edgeFraction <= 0f || m.TriangleCount == 0) return 0;
            var tb = ProcessingUtil.BuildTopology(m);
            var topo = tb.Topo;
            int n = m.VertexCount;
            var isBoundary = new bool[n];
            int boundaryCount = 0;
            double lengthSum = 0.0;
            int edges = 0;
            foreach (long key in topo.EdgeKeys)
            {
                TopologyMesh.DecodeEdgeKey(key, out int a, out int b);
                lengthSum += Vec3.Distance(m.Positions[a], m.Positions[b]);
                edges++;
                if (topo.EdgeTriangleCount(a, b) != 1) continue;
                if (!isBoundary[a]) { isBoundary[a] = true; boundaryCount++; }
                if (!isBoundary[b]) { isBoundary[b] = true; boundaryCount++; }
            }
            if (boundaryCount < 2 || edges == 0) return 0;
            float tolerance = (float)(lengthSum / edges) * edgeFraction;
            if (!(tolerance > 0f)) return 0;

            var index = new int[boundaryCount];
            var pts = new Vec3[boundaryCount];
            Vec3 origin = ProcessingUtil.FiniteBounds(m.Positions, out _).Min;
            int k = 0;
            for (int v = 0; v < n; v++) if (isBoundary[v]) { index[k] = v; pts[k] = m.Positions[v].IsFinite ? m.Positions[v] - origin : Vec3.Zero; k++; }
            var hash = new Spatial.SpatialHash(tolerance * 2f, boundaryCount);
            hash.BuildPoints(pts);
            var map = new int[n];
            for (int v = 0; v < n; v++) map[v] = v;
            var candidates = new List<int>(16);
            float tolSq = tolerance * tolerance;
            Vec3 ext = new Vec3(tolerance);
            int welded = 0;
            for (int i = 0; i < boundaryCount; i++)
            {
                int vi = index[i];
                if (!m.Positions[vi].IsFinite) continue;
                candidates.Clear();
                hash.QueryBox(pts[i] - ext, pts[i] + ext, candidates);
                int best = -1;
                float bestSq = tolSq;
                for (int c = 0; c < candidates.Count; c++)
                {
                    int j = candidates[c];
                    if (j >= i) continue;
                    int vj = index[j];
                    if (topo.HasEdge(vi, vj)) continue;
                    float d = Vec3.DistanceSq(pts[i], pts[j]);
                    if (d <= bestSq) { bestSq = d; best = vj; }
                }
                if (best >= 0) { map[vi] = map[best]; welded++; }
            }
            if (welded == 0) return 0;
            ApplyWeldMapInPlace(m, map, out collapsedTriangles);
            return welded;
        }

        /// <summary>Merges vertices according to map (representatives precede the vertices mapped to them) and drops collapsed triangles.</summary>
        private static void ApplyWeldMapInPlace(MeshData m, int[] map, out int collapsedTriangles)
        {
            collapsedTriangles = 0;
            int n = m.VertexCount;
            // Compact representatives in index order (a representative always precedes the vertices mapped to it).
            var newIndex = new int[n];
            int count = 0;
            for (int i = 0; i < n; i++) newIndex[i] = map[i] == i ? count++ : -1;
            var pos = new Vec3[count];
            var nrm = m.HasNormals ? new Vec3[count] : null;
            var uv = m.HasUVs ? new Vec2[count] : null;
            for (int i = 0; i < n; i++)
            {
                int ni = newIndex[i];
                if (ni < 0) continue;
                pos[ni] = m.Positions[i];
                if (nrm != null) nrm[ni] = m.Normals[i];
                if (uv != null) uv[ni] = m.UVs[i];
            }
            for (int i = 0; i < n; i++) if (newIndex[i] < 0) newIndex[i] = newIndex[map[i]];
            int tc = m.TriangleCount;
            var remove = new bool[tc];
            for (int t = 0; t < tc; t++)
            {
                int i = t * 3;
                int a = m.Triangles[i], b = m.Triangles[i + 1], c = m.Triangles[i + 2];
                if (a < 0 || b < 0 || c < 0 || a >= n || b >= n || c >= n) continue; // out of range stays for ValidateIndices
                a = newIndex[a]; b = newIndex[b]; c = newIndex[c];
                m.Triangles[i] = a; m.Triangles[i + 1] = b; m.Triangles[i + 2] = c;
                if (a == b || b == c || a == c) { remove[t] = true; collapsedTriangles++; }
            }
            m.Positions = pos;
            m.Normals = nrm;
            m.UVs = uv;
            if (collapsedTriangles > 0) RemoveTriangles(m, remove);
        }

        internal static int RemoveDegenerateTrianglesInPlace(MeshData m, float minQuality, out int duplicates)
        {
            duplicates = 0;
            int n = m.TriangleCount;
            var remove = new bool[n];
            var seen = new HashSet<(int, int, int)>();
            int count = 0;
            Vec3[] pos = m.Positions;
            for (int t = 0; t < n; t++)
            {
                int i = t * 3;
                int a = m.Triangles[i], b = m.Triangles[i + 1], c = m.Triangles[i + 2];
                bool bad = !ProcessingUtil.IsIndexValid(m.Triangles, t, pos) || a == b || b == c || a == c;
                if (!bad)
                {
                    float area = MathUtil.TriangleArea(pos[a], pos[b], pos[c]);
                    if (!(area > 0f) || MathUtil.TriangleQuality(pos[a], pos[b], pos[c]) < minQuality) bad = true;
                }
                if (!bad)
                {
                    // Same vertex set in any order counts as a duplicate face.
                    int x = a, y = b, z = c, tmp;
                    if (x > y) { tmp = x; x = y; y = tmp; }
                    if (y > z) { tmp = y; y = z; z = tmp; }
                    if (x > y) { tmp = x; x = y; y = tmp; }
                    if (!seen.Add((x, y, z))) { bad = true; duplicates++; }
                }
                if (bad) { remove[t] = true; count++; }
            }
            if (count > 0) RemoveTriangles(m, remove);
            return count;
        }

        internal static int RemoveDanglingFinsInPlace(MeshData m)
        {
            int totalRemoved = 0;
            for (int pass = 0; pass < 8; pass++)
            {
                var tb = ProcessingUtil.BuildTopology(m);
                var topo = tb.Topo;
                int n = m.TriangleCount;
                var remove = new bool[n];
                int removed = 0;
                for (int tt = 0; tt < tb.TriangleCount; tt++)
                {
                    int a = tb.Corners[tt * 3], b = tb.Corners[tt * 3 + 1], c = tb.Corners[tt * 3 + 2];
                    int ab = topo.EdgeTriangleCount(a, b), bc = topo.EdgeTriangleCount(b, c), ca = topo.EdgeTriangleCount(c, a);
                    bool fin = (ab > 2 && bc == 1 && ca == 1) || (bc > 2 && ab == 1 && ca == 1) || (ca > 2 && ab == 1 && bc == 1);
                    if (fin) { remove[tb.TopoToMesh[tt]] = true; removed++; }
                }
                if (removed == 0) break;
                RemoveTriangles(m, remove);
                totalRemoved += removed;
            }
            return totalRemoved;
        }

        internal static int DropTinyComponentsInPlace(MeshData m, float fraction, out int droppedTriangles)
        {
            droppedTriangles = 0;
            if (fraction <= 0f || m.TriangleCount == 0) return 0;
            var tb = ProcessingUtil.BuildTopology(m);
            var labels = new int[tb.Topo.TriangleSlotCount];
            int compCount = tb.Topo.TriangleComponents(labels);
            if (compCount <= 1) return 0;
            var counts = new int[compCount];
            for (int t = 0; t < tb.TriangleCount; t++) if (labels[t] >= 0) counts[labels[t]]++;
            int largest = 0;
            for (int i = 0; i < compCount; i++) largest = Math.Max(largest, counts[i]);
            float threshold = largest * fraction;
            var dropComp = new bool[compCount];
            int dropped = 0;
            for (int i = 0; i < compCount; i++) if (counts[i] < threshold) { dropComp[i] = true; dropped++; }
            if (dropped == 0) return 0;
            var remove = new bool[m.TriangleCount];
            for (int t = 0; t < tb.TriangleCount; t++)
            {
                if (labels[t] >= 0 && dropComp[labels[t]]) { remove[tb.TopoToMesh[t]] = true; droppedTriangles++; }
            }
            RemoveTriangles(m, remove);
            return dropped;
        }

        internal static int FixWindingInPlace(MeshData m)
        {
            var tb = ProcessingUtil.BuildTopology(m);
            var topo = tb.Topo;
            int n = tb.TriangleCount;
            if (n == 0) return 0;
            int[] corners = (int[])tb.Corners.Clone();
            Vec3[] pos = m.Positions;
            var visited = new bool[n];
            var flipped = new bool[n];
            var compOf = new int[n];
            var queue = new Queue<int>();
            var edgeTris = new List<int>(4);
            var compTris = new List<int>();
            int totalFlips = 0;

            for (int seed = 0; seed < n; seed++)
            {
                if (visited[seed]) continue;
                compTris.Clear();
                visited[seed] = true;
                queue.Enqueue(seed);
                while (queue.Count > 0)
                {
                    int t = queue.Dequeue();
                    compTris.Add(t);
                    int i = t * 3;
                    for (int e = 0; e < 3; e++)
                    {
                        int a = corners[i + e], b = corners[i + (e + 1) % 3];
                        topo.GetEdgeTriangles(a, b, edgeTris);
                        // Only propagate across manifold edges; non manifold and boundary edges carry no orientation.
                        if (edgeTris.Count != 2) continue;
                        int o = edgeTris[0] == t ? edgeTris[1] : edgeTris[0];
                        if (visited[o]) continue;
                        visited[o] = true;
                        // t traverses a->b, so o must traverse b->a.
                        if (ProcessingUtil.TraversesForward(corners, o, a, b))
                        {
                            int j = o * 3;
                            int tmp = corners[j + 1]; corners[j + 1] = corners[j + 2]; corners[j + 2] = tmp;
                            flipped[o] = !flipped[o];
                        }
                        queue.Enqueue(o);
                    }
                }
                // Component decided: minimise changes relative to the source (majority), then outward for closed components.
                int flips = 0;
                for (int k = 0; k < compTris.Count; k++) if (flipped[compTris[k]]) flips++;
                bool flipAll = flips * 2 > compTris.Count;
                bool closed = true;
                double volume = 0.0;
                for (int k = 0; k < compTris.Count; k++)
                {
                    int t = compTris[k];
                    int i = t * 3;
                    int a = corners[i], b = corners[i + 1], c = corners[i + 2];
                    if (closed && (topo.EdgeTriangleCount(a, b) == 1 || topo.EdgeTriangleCount(b, c) == 1 || topo.EdgeTriangleCount(c, a) == 1)) closed = false;
                    volume += MathUtil.TetVolume(Vec3.Zero, pos[a], pos[b], pos[c]);
                }
                if (closed && volume != 0.0) flipAll = volume < 0.0;
                if (flipAll)
                {
                    for (int k = 0; k < compTris.Count; k++)
                    {
                        int t = compTris[k];
                        int i = t * 3;
                        int tmp = corners[i + 1]; corners[i + 1] = corners[i + 2]; corners[i + 2] = tmp;
                        flipped[t] = !flipped[t];
                    }
                }
            }
            // Write back: flip the mesh triangle when its final orientation differs from the source.
            for (int t = 0; t < n; t++)
            {
                if (!flipped[t]) continue;
                int mt = tb.TopoToMesh[t] * 3;
                int tmp = m.Triangles[mt + 1]; m.Triangles[mt + 1] = m.Triangles[mt + 2]; m.Triangles[mt + 2] = tmp;
                totalFlips++;
            }
            return totalFlips;
        }

        internal static int CloseSmallHolesInPlace(MeshData m, int maxLoopVertices, out int addedTriangles)
        {
            addedTriangles = 0;
            if (maxLoopVertices < 3 || m.TriangleCount == 0) return 0;
            var tb = ProcessingUtil.BuildTopology(m);
            var topo = tb.Topo;
            var loops = topo.BoundaryLoops();
            if (loops.Count == 0) return 0;
            var newPos = new List<Vec3>();
            var newNrm = m.HasNormals ? new List<Vec3>() : null;
            var newUv = m.HasUVs ? new List<Vec2>() : null;
            var newTris = new List<int>();
            var newIds = new List<int>();
            var edgeTris = new List<int>(4);
            var usedVertices = new HashSet<int>();
            int baseVertex = m.VertexCount;
            int closed = 0;
            var distinct = new HashSet<int>();
            foreach (var loop in loops)
            {
                int k = loop.Count;
                if (k < 3 || k > maxLoopVertices) continue;
                // The loop must be a real cycle of boundary edges with distinct vertices.
                distinct.Clear();
                bool ok = true;
                for (int i = 0; i < k && ok; i++)
                {
                    int a = loop[i], b = loop[(i + 1) % k];
                    if (!distinct.Add(a) || !topo.IsBoundaryEdge(a, b) || usedVertices.Contains(a)) ok = false;
                }
                if (!ok) continue;
                // Submesh id from the triangle on the first boundary edge.
                topo.GetEdgeTriangles(loop[0], loop[1], edgeTris);
                int subId = edgeTris.Count > 0 ? m.TriangleSubMeshIds[tb.TopoToMesh[edgeTris[0]]] : 0;
                Vec3 centroid = Vec3.Zero;
                for (int i = 0; i < k; i++) centroid += m.Positions[loop[i]];
                centroid /= k;
                // A patch whose triangles face against their neighbours would fold the surface onto itself: that is the
                // outer rim of a small open patch (capping a disk), not a hole. Leave those alone.
                if (!PatchContinuesSurface(m, tb, loop, k == 3 ? (Vec3?)null : centroid, edgeTris)) continue;
                if (k == 3)
                {
                    // Loop direction follows the existing triangles, so the patch runs the other way.
                    newTris.Add(loop[2]); newTris.Add(loop[1]); newTris.Add(loop[0]);
                    newIds.Add(subId);
                    addedTriangles++;
                }
                else
                {
                    Vec3 nrm = Vec3.Zero;
                    Vec2 uv = Vec2.Zero;
                    for (int i = 0; i < k; i++)
                    {
                        if (newNrm != null) nrm += m.Normals[loop[i]];
                        if (newUv != null) uv += m.UVs[loop[i]];
                    }
                    int center = baseVertex + newPos.Count;
                    newPos.Add(centroid);
                    newNrm?.Add(nrm.Normalized);
                    newUv?.Add(uv * (1f / k));
                    for (int i = 0; i < k; i++)
                    {
                        int a = loop[i], b = loop[(i + 1) % k];
                        newTris.Add(b); newTris.Add(a); newTris.Add(center);
                        newIds.Add(subId);
                        addedTriangles++;
                    }
                }
                for (int i = 0; i < k; i++) usedVertices.Add(loop[i]);
                closed++;
            }
            if (closed == 0) return 0;
            if (newPos.Count > 0)
            {
                int oldCount = m.VertexCount;
                Array.Resize(ref m.Positions, oldCount + newPos.Count);
                for (int i = 0; i < newPos.Count; i++) m.Positions[oldCount + i] = newPos[i];
                if (newNrm != null) { Array.Resize(ref m.Normals, oldCount + newNrm.Count); for (int i = 0; i < newNrm.Count; i++) m.Normals[oldCount + i] = newNrm[i]; }
                if (newUv != null) { Array.Resize(ref m.UVs, oldCount + newUv.Count); for (int i = 0; i < newUv.Count; i++) m.UVs[oldCount + i] = newUv[i]; }
            }
            int oldTris = m.Triangles.Length;
            Array.Resize(ref m.Triangles, oldTris + newTris.Count);
            for (int i = 0; i < newTris.Count; i++) m.Triangles[oldTris + i] = newTris[i];
            int oldIds = m.TriangleSubMeshIds.Length;
            Array.Resize(ref m.TriangleSubMeshIds, oldIds + newIds.Count);
            for (int i = 0; i < newIds.Count; i++) m.TriangleSubMeshIds[oldIds + i] = newIds[i];
            m.EnsureSubMeshes();
            return closed;
        }

        /// <summary>
        /// True when every patch triangle (fan around center, or the single triangle when center is null) has positive
        /// area and does not face against the existing triangle across its boundary edge.
        /// </summary>
        private static bool PatchContinuesSurface(MeshData m, ProcessingUtil.TopologyBuild tb, List<int> loop, Vec3? center, List<int> edgeTris)
        {
            int k = loop.Count;
            for (int i = 0; i < k; i++)
            {
                int a = loop[i], b = loop[(i + 1) % k];
                Vec3 third = center ?? m.Positions[loop[(i + 2) % k]];
                Vec3 patchNormal = MathUtil.TriangleNormalRaw(m.Positions[b], m.Positions[a], third);
                if (patchNormal.LengthSq <= 1e-30f) return false;
                tb.Topo.GetEdgeTriangles(a, b, edgeTris);
                if (edgeTris.Count != 1) return false;
                int t = edgeTris[0] * 3;
                Vec3 existing = MathUtil.TriangleNormalRaw(m.Positions[tb.Corners[t]], m.Positions[tb.Corners[t + 1]], m.Positions[tb.Corners[t + 2]]);
                float dot = Vec3.Dot(patchNormal.Normalized, existing.Normalized);
                if (dot < -0.2f) return false;
            }
            return true;
        }

        internal static int RemoveUnusedVerticesInPlace(MeshData m)
        {
            int n = m.VertexCount;
            if (n == 0) return 0;
            var used = new bool[n];
            int[] tris = m.Triangles;
            for (int i = 0; i < tris.Length; i++) { int v = tris[i]; if (v >= 0 && v < n) used[v] = true; }
            var newIndex = new int[n];
            int count = 0;
            for (int i = 0; i < n; i++) newIndex[i] = used[i] ? count++ : -1;
            if (count == n) return 0;
            var pos = new Vec3[count];
            var nrm = m.HasNormals ? new Vec3[count] : null;
            var uv = m.HasUVs ? new Vec2[count] : null;
            for (int i = 0; i < n; i++)
            {
                int ni = newIndex[i];
                if (ni < 0) continue;
                pos[ni] = m.Positions[i];
                if (nrm != null) nrm[ni] = m.Normals[i];
                if (uv != null) uv[ni] = m.UVs[i];
            }
            for (int i = 0; i < tris.Length; i++) { int v = tris[i]; if (v >= 0 && v < n) tris[i] = newIndex[v]; }
            m.Positions = pos;
            m.Normals = nrm;
            m.UVs = uv;
            return n - count;
        }

        /// <summary>Returns the uniform scale factor applied (1 when nothing changed).</summary>
        internal static float NormalizeScaleInPlace(MeshData m, float targetLargestDimension)
        {
            if (targetLargestDimension <= 0f || m.VertexCount == 0) return 1f;
            float maxDim = ProcessingUtil.FiniteBounds(m.Positions, out _).MaxDimension;
            if (maxDim <= 0f || float.IsNaN(maxDim) || float.IsInfinity(maxDim)) return 1f;
            float scale = targetLargestDimension / maxDim;
            if (MathF.Abs(scale - 1f) <= 1e-6f) return 1f;
            for (int i = 0; i < m.Positions.Length; i++) m.Positions[i] *= scale;
            return scale;
        }
    }
}

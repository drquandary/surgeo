using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Binds render vertices to the simulation geometry once (build time) and applies particle motion to them
    /// every frame without allocating.
    ///
    /// Triangle bindings reference a triangle slot of the simulation surface TopologyMesh (slot id == index into
    /// SurfaceTriangles / 3 at build time). Weights are the planar barycentric coordinates of the vertex projected
    /// onto the triangle plane (not clamped to the triangle) and Offset is the signed distance to that plane along
    /// the unit face normal, so Apply reproduces the rest position exactly:
    ///   p = w.x * A + w.y * B + w.z * C + Offset * normalize(cross(B - A, C - A)).
    /// The face normal (not a smooth vertex normal) is used both at bind time and in Apply so the two agree.
    ///
    /// Vertices farther than <see cref="FarDistanceInSpacings"/> particle spacings from the surface bind to the
    /// tetrahedron containing them (Element indexes <see cref="RenderBindingData.BindingTets"/>, a private copy of the
    /// tets so cutting may edit VolumeConstraints freely) or, failing that, to their three nearest particles with
    /// inverse distance weights. Vertices used only by triangles of Ignored or Rigid submeshes stay Unbound.
    /// </summary>
    public static class RenderMeshBinder
    {
        private const string Stage = "binding";
        /// <summary>Render vertices farther than this many particle spacings from the surface use tet or nearest particle binding.</summary>
        public const float FarDistanceInSpacings = 3f;
        /// <summary>Tetrahedron binding accepts barycentric weights down to this value (slightly outside is fine).</summary>
        public const float TetWeightTolerance = -1e-3f;
        /// <summary>Candidate triangles whose squared distance is within this relative tolerance of the best are ties, broken by the lowest slot id.</summary>
        public const float TieRelativeTolerance = 1e-5f;
        /// <summary>Warn when more than this fraction of the vertices needed the nearest particle fallback.</summary>
        public const float FallbackWarningFraction = 0.05f;

        // ------------------------------------------------------------------ build time

        public static void Bind(MeshData renderMesh, SoftBodyAssetData asset, BuildReport report) => Bind(renderMesh, asset, null, report);

        /// <summary>Binds every render vertex. settings supplies the submesh roles (null falls back to asset.SettingsUsed, then to all Deformable).</summary>
        public static void Bind(MeshData renderMesh, SoftBodyAssetData asset, BuildSettings settings, BuildReport report)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            report ??= new BuildReport();
            settings ??= asset.SettingsUsed;
            var binding = asset.Binding ??= new RenderBindingData();
            binding.BindingTets = Array.Empty<int>();
            if (renderMesh == null || renderMesh.VertexCount == 0)
            {
                binding.Entries = Array.Empty<RenderBindingEntry>();
                report.Warn(Stage, "Render mesh is empty; nothing to bind.");
                return;
            }
            int n = renderMesh.VertexCount;
            var entries = new RenderBindingEntry[n];
            report.RenderVertices = n;
            if (asset.SurfaceParticleCount == 0 || asset.SurfaceTriangleCount == 0)
            {
                for (int i = 0; i < n; i++) entries[i].Kind = BindingKind.Unbound;
                binding.Entries = entries;
                report.BoundRenderVertices = 0;
                report.Error(Stage, "The asset has no simulation surface to bind to.");
                return;
            }

            Vec3[] particles = asset.RestPositions;
            int[] tris = asset.SurfaceTriangles;
            var bvh = new TriangleBVH(particles, tris);
            bool[] bindable = BindableVertices(renderMesh, settings);
            float spacing = asset.ParticleSpacing > 0f ? asset.ParticleSpacing : SpatialHash.SuggestCellSize(new MeshData(particles, tris), 1f);
            float farDistance = FarDistanceInSpacings * spacing;

            // Tet lookup (volume assets only): hash of tet centroids, query radius = largest centroid to corner distance.
            VolumeConstraintData[] tets = asset.VolumeConstraints ?? Array.Empty<VolumeConstraintData>();
            SpatialHash tetHash = null;
            Vec3[] tetCentroids = null;
            float tetRadius = 0f;
            int[] tetRemap = null;
            var bindingTets = new List<int>();
            if (tets.Length > 0)
            {
                tetCentroids = new Vec3[tets.Length];
                for (int t = 0; t < tets.Length; t++)
                {
                    var q = tets[t];
                    Vec3 a = particles[q.A], b = particles[q.B], c = particles[q.C], d = particles[q.D];
                    Vec3 cen = (a + b + c + d) * 0.25f;
                    tetCentroids[t] = cen;
                    float r = MathF.Sqrt(MathF.Max(MathF.Max(Vec3.DistanceSq(cen, a), Vec3.DistanceSq(cen, b)), MathF.Max(Vec3.DistanceSq(cen, c), Vec3.DistanceSq(cen, d))));
                    tetRadius = MathF.Max(tetRadius, r);
                }
                tetRadius *= 1.001f;
                tetHash = new SpatialHash(MathF.Max(tetRadius, spacing), tets.Length);
                tetHash.BuildPoints(tetCentroids);
                tetRemap = new int[tets.Length];
                for (int t = 0; t < tets.Length; t++) tetRemap[t] = -1;
            }

            // Nearest particle lookup for the fallback.
            var particleHash = new SpatialHash(MathF.Max(1e-5f, spacing * 2f), particles.Length);
            particleHash.BuildPoints(particles);
            float searchLimit = Bounds3.FromPoints(particles).Size.Length + spacing;

            var candidates = new List<int>(64);
            int triangleCount = 0, tetCount = 0, nearestCount = 0, unboundCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (!bindable[i]) { entries[i].Kind = BindingKind.Unbound; unboundCount++; continue; }
                Vec3 p = renderMesh.Positions[i];
                int best = bvh.ClosestPoint(p, out Vec3 closest, out _);
                if (best < 0) { entries[i].Kind = BindingKind.Unbound; unboundCount++; continue; }
                float dist = Vec3.Distance(p, closest);
                if (dist > farDistance)
                {
                    if (tetHash != null && TryBindTetrahedron(p, particles, tets, tetCentroids, tetHash, tetRadius, tetRemap, bindingTets, candidates, out entries[i]))
                    {
                        tetCount++;
                        continue;
                    }
                    entries[i] = BindNearestParticles(p, particles, particleHash, spacing, searchLimit, candidates);
                    nearestCount++;
                    continue;
                }
                // Gather every triangle that could tie with the closest one, then pick deterministically (lowest slot on ties),
                // which is the same rule BindVertex uses for local rebinding after cuts.
                float margin = dist * (1f + TieRelativeTolerance) + spacing * 1e-6f;
                candidates.Clear();
                bvh.QueryBox(new Bounds3(p - new Vec3(margin), p + new Vec3(margin)), candidates);
                int slot = SelectClosestSlot(p, particles, tris, candidates);
                if (slot < 0) slot = best;
                entries[i] = MakeTriangleEntry(p, slot, particles[tris[slot * 3]], particles[tris[slot * 3 + 1]], particles[tris[slot * 3 + 2]]);
                triangleCount++;
            }

            binding.Entries = entries;
            binding.BindingTets = bindingTets.ToArray();
            report.BoundRenderVertices = n - unboundCount;
            report.Info(Stage, "Bound " + (n - unboundCount) + "/" + n + " render vertices: " + triangleCount + " triangle, " + tetCount + " tetrahedron, " + nearestCount + " nearest particle, " + unboundCount + " unbound.");
            if (nearestCount > FallbackWarningFraction * Math.Max(1, n - unboundCount))
                report.Warn(Stage, nearestCount + " of " + (n - unboundCount) + " bound render vertices (" + (100f * nearestCount / Math.Max(1, n - unboundCount)).ToString("0.#") + " percent) are farther than " + FarDistanceInSpacings + " particle spacings from the simulation surface and use the nearest particle fallback. Consider a finer simulation surface or volume mode.");
        }

        /// <summary>
        /// Binds one vertex to the closest alive triangle among candidateSlots (used by cutting for local rebinding).
        /// simVertexNormals may be null; the binding is defined by the face normal so Apply is exact, so it is not needed.
        /// Returns Kind = Unbound when no candidate is alive.
        /// </summary>
        public static RenderBindingEntry BindVertex(Vec3 position, Vec3[] particlePositions, int[] rawSlotTriangles, IList<int> candidateSlots, Vec3[] simVertexNormals)
        {
            var entry = new RenderBindingEntry { Kind = BindingKind.Unbound };
            if (candidateSlots == null || candidateSlots.Count == 0) return entry;
            int slot = SelectClosestSlot(position, particlePositions, rawSlotTriangles, candidateSlots);
            if (slot < 0) return entry;
            int s = slot * 3;
            return MakeTriangleEntry(position, slot, particlePositions[rawSlotTriangles[s]], particlePositions[rawSlotTriangles[s + 1]], particlePositions[rawSlotTriangles[s + 2]]);
        }

        /// <summary>Closest alive slot to p; ties (within TieRelativeTolerance on the squared distance) go to the lowest slot id. -1 when none.</summary>
        public static int SelectClosestSlot(Vec3 p, Vec3[] particlePositions, int[] rawSlotTriangles, IList<int> candidateSlots)
        {
            float bestD = float.MaxValue;
            int count = candidateSlots.Count;
            for (int k = 0; k < count; k++)
            {
                float d = SlotDistanceSq(p, particlePositions, rawSlotTriangles, candidateSlots[k]);
                if (d < bestD) bestD = d;
            }
            if (bestD == float.MaxValue) return -1;
            float limit = bestD * (1f + TieRelativeTolerance) + 1e-20f;
            int bestSlot = int.MaxValue;
            for (int k = 0; k < count; k++)
            {
                int slot = candidateSlots[k];
                if (slot >= bestSlot) continue;
                if (SlotDistanceSq(p, particlePositions, rawSlotTriangles, slot) <= limit) bestSlot = slot;
            }
            return bestSlot == int.MaxValue ? -1 : bestSlot;
        }

        private static float SlotDistanceSq(Vec3 p, Vec3[] particles, int[] raw, int slot)
        {
            int s = slot * 3;
            if (slot < 0 || s + 2 >= raw.Length) return float.MaxValue;
            int a = raw[s], b = raw[s + 1], c = raw[s + 2];
            if (a < 0 || b < 0 || c < 0) return float.MaxValue;
            Vec3 closest = MathUtil.ClosestPointOnTriangle(p, particles[a], particles[b], particles[c], out _);
            return Vec3.DistanceSq(p, closest);
        }

        /// <summary>Planar barycentric weights of p on the triangle plane plus the signed distance to the plane along the unit face normal.</summary>
        public static RenderBindingEntry MakeTriangleEntry(Vec3 p, int slot, Vec3 a, Vec3 b, Vec3 c)
        {
            Vec3 n = Vec3.Cross(b - a, c - a);
            float len = n.Length;
            var e = new RenderBindingEntry { Kind = BindingKind.Triangle, Element = slot, Element2 = -1, Element3 = -1 };
            e.Weights = MathUtil.Barycentric(p, a, b, c);
            e.Offset = len > MathUtil.SmallEpsilon ? Vec3.Dot(p - a, n) / len : 0f;
            return e;
        }

        private static bool TryBindTetrahedron(Vec3 p, Vec3[] particles, VolumeConstraintData[] tets, Vec3[] centroids, SpatialHash hash, float radius, int[] remap, List<int> bindingTets, List<int> candidates, out RenderBindingEntry entry)
        {
            entry = default;
            candidates.Clear();
            hash.QuerySphere(p, radius, candidates);
            int bestTet = -1;
            float bestMin = float.MinValue;
            float wa = 0f, wb = 0f, wc = 0f, wd = 0f;
            float r2 = radius * radius;
            for (int k = 0; k < candidates.Count; k++)
            {
                int t = candidates[k];
                if (Vec3.DistanceSq(p, centroids[t]) > r2) continue;
                var q = tets[t];
                if (!MathUtil.TetBarycentric(p, particles[q.A], particles[q.B], particles[q.C], particles[q.D], out float a, out float b, out float c, out float d)) continue;
                float min = MathF.Min(MathF.Min(a, b), MathF.Min(c, d));
                if (min < TetWeightTolerance || min <= bestMin) continue;
                bestMin = min; bestTet = t; wa = a; wb = b; wc = c; wd = d;
            }
            if (bestTet < 0) return false;
            if (remap[bestTet] < 0)
            {
                remap[bestTet] = bindingTets.Count / 4;
                var q = tets[bestTet];
                bindingTets.Add(q.A); bindingTets.Add(q.B); bindingTets.Add(q.C); bindingTets.Add(q.D);
            }
            entry = new RenderBindingEntry { Kind = BindingKind.Tetrahedron, Element = remap[bestTet], Element2 = -1, Element3 = -1, Weights = new Vec3(wa, wb, wc), W4 = wd, Offset = 0f };
            return true;
        }

        private static RenderBindingEntry BindNearestParticles(Vec3 p, Vec3[] particles, SpatialHash hash, float spacing, float searchLimit, List<int> candidates)
        {
            int n0 = -1, n1 = -1, n2 = -1;
            float d0 = float.MaxValue, d1 = float.MaxValue, d2 = float.MaxValue;
            float radius = MathF.Max(spacing * 2f, 1e-5f);
            int found = 0;
            while (found < 3 && radius <= searchLimit)
            {
                candidates.Clear();
                hash.QuerySphere(p, radius, candidates);
                found = 0; n0 = n1 = n2 = -1; d0 = d1 = d2 = float.MaxValue;
                float r2 = radius * radius;
                for (int k = 0; k < candidates.Count; k++)
                {
                    int q = candidates[k];
                    float d = Vec3.DistanceSq(p, particles[q]);
                    if (d > r2 || q == n0 || q == n1 || q == n2) continue;
                    if (d < d0) { n2 = n1; d2 = d1; n1 = n0; d1 = d0; n0 = q; d0 = d; }
                    else if (d < d1) { n2 = n1; d2 = d1; n1 = q; d1 = d; }
                    else if (d < d2) { n2 = q; d2 = d; }
                    else continue;
                    if (found < 3) found++;
                }
                radius *= 2f;
            }
            if (found < 3)
            {
                // Sparse asset: brute force over every particle.
                n0 = n1 = n2 = -1; d0 = d1 = d2 = float.MaxValue;
                for (int q = 0; q < particles.Length; q++)
                {
                    float d = Vec3.DistanceSq(p, particles[q]);
                    if (d < d0) { n2 = n1; d2 = d1; n1 = n0; d1 = d0; n0 = q; d0 = d; }
                    else if (d < d1) { n2 = n1; d2 = d1; n1 = q; d1 = d; }
                    else if (d < d2) { n2 = q; d2 = d; }
                }
                if (n1 < 0) n1 = n0;
                if (n2 < 0) n2 = n1;
                if (d1 == float.MaxValue) d1 = d0;
                if (d2 == float.MaxValue) d2 = d1;
            }
            float eps = spacing * 1e-4f;
            float w0 = 1f / (MathF.Sqrt(d0) + eps), w1 = 1f / (MathF.Sqrt(d1) + eps), w2 = 1f / (MathF.Sqrt(d2) + eps);
            float inv = 1f / (w0 + w1 + w2);
            return new RenderBindingEntry
            {
                Kind = BindingKind.NearestParticles, Element = n0, Element2 = n1, Element3 = n2,
                Weights = new Vec3(w0 * inv, w1 * inv, w2 * inv), W4 = 0f, Offset = 0f
            };
        }

        /// <summary>True for vertices that belong to at least one Deformable or Cuttable triangle (or to no triangle at all).</summary>
        public static bool[] BindableVertices(MeshData renderMesh, BuildSettings settings)
        {
            int n = renderMesh.VertexCount;
            var bindable = new bool[n];
            bool anyRestricted = false;
            if (settings != null && settings.SubMeshRoles != null)
                for (int s = 0; s < settings.SubMeshRoles.Length; s++)
                    if (settings.SubMeshRoles[s] == SubMeshRole.Ignored || settings.SubMeshRoles[s] == SubMeshRole.Rigid) anyRestricted = true;
            if (!anyRestricted)
            {
                for (int i = 0; i < n; i++) bindable[i] = true;
                return bindable;
            }
            var hasTriangle = new bool[n];
            int[] subIds = TriangleSubMeshIds(renderMesh);
            int[] tris = renderMesh.Triangles;
            for (int t = 0; t < subIds.Length; t++)
            {
                SubMeshRole role = settings.RoleOf(subIds[t]);
                bool deformable = role == SubMeshRole.Deformable || role == SubMeshRole.Cuttable;
                for (int j = 0; j < 3; j++)
                {
                    int v = tris[t * 3 + j];
                    if (v < 0 || v >= n) continue;
                    hasTriangle[v] = true;
                    if (deformable) bindable[v] = true;
                }
            }
            for (int i = 0; i < n; i++) if (!hasTriangle[i]) bindable[i] = true;
            return bindable;
        }

        private static int[] TriangleSubMeshIds(MeshData mesh)
        {
            int n = mesh.TriangleCount;
            if (mesh.TriangleSubMeshIds != null && mesh.TriangleSubMeshIds.Length == n) return mesh.TriangleSubMeshIds;
            var ids = new int[n];
            if (mesh.SubMeshes != null)
                for (int s = 0; s < mesh.SubMeshes.Length; s++)
                {
                    var r = mesh.SubMeshes[s];
                    int t0 = Math.Max(0, r.TriangleStart), t1 = Math.Min(n, t0 + r.TriangleCount);
                    for (int t = t0; t < t1; t++) ids[t] = s;
                }
            return ids;
        }

        // ------------------------------------------------------------------ per frame (no allocations)

        /// <summary>
        /// Writes the deformed position of every bound render vertex. rawSlotTriangles is TopologyMesh.RawTriangles
        /// (3 ints per slot, -1 when dead); vertices bound to a dead slot and Unbound vertices keep their previous value.
        /// </summary>
        public static void Apply(RenderBindingData binding, Vec3[] particlePositions, int[] rawSlotTriangles, Vec3[] outPositions)
        {
            RenderBindingEntry[] entries = binding.Entries;
            int[] tets = binding.BindingTets;
            int n = Math.Min(entries.Length, outPositions.Length);
            int slotLimit = rawSlotTriangles.Length - 2;
            for (int i = 0; i < n; i++)
            {
                ref RenderBindingEntry e = ref entries[i];
                switch (e.Kind)
                {
                    case BindingKind.Triangle:
                        {
                            int s = e.Element * 3;
                            if (s < 0 || s >= slotLimit) break;
                            int a = rawSlotTriangles[s];
                            if (a < 0) break;
                            Vec3 pa = particlePositions[a], pb = particlePositions[rawSlotTriangles[s + 1]], pc = particlePositions[rawSlotTriangles[s + 2]];
                            Vec3 p = pa * e.Weights.x + pb * e.Weights.y + pc * e.Weights.z;
                            if (e.Offset != 0f)
                            {
                                Vec3 nrm = Vec3.Cross(pb - pa, pc - pa);
                                float len = nrm.Length;
                                if (len > MathUtil.SmallEpsilon) p += nrm * (e.Offset / len);
                            }
                            outPositions[i] = p;
                            break;
                        }
                    case BindingKind.Tetrahedron:
                        {
                            int t = e.Element * 4;
                            if (t < 0 || t + 3 >= tets.Length) break;
                            outPositions[i] = particlePositions[tets[t]] * e.Weights.x + particlePositions[tets[t + 1]] * e.Weights.y
                                            + particlePositions[tets[t + 2]] * e.Weights.z + particlePositions[tets[t + 3]] * e.W4;
                            break;
                        }
                    case BindingKind.NearestParticles:
                        outPositions[i] = particlePositions[e.Element] * e.Weights.x + particlePositions[e.Element2] * e.Weights.y + particlePositions[e.Element3] * e.Weights.z;
                        break;
                }
            }
        }

        /// <summary>Apply followed by smooth normals over the render triangles when outNormals is not null.</summary>
        public static void Apply(RenderBindingData binding, Vec3[] particlePositions, int[] rawSlotTriangles, Vec3[] outPositions, Vec3[] outNormals, int[] renderTriangles)
        {
            Apply(binding, particlePositions, rawSlotTriangles, outPositions);
            if (outNormals != null && renderTriangles != null) ApplyNormals(renderTriangles, outPositions, outNormals);
        }

        /// <summary>Area weighted smooth normals of the render mesh, written in place without allocations.</summary>
        public static void ApplyNormals(int[] renderTriangles, Vec3[] positions, Vec3[] outNormals)
        {
            int n = Math.Min(positions.Length, outNormals.Length);
            for (int i = 0; i < n; i++) outNormals[i] = Vec3.Zero;
            for (int t = 0; t + 2 < renderTriangles.Length; t += 3)
            {
                int a = renderTriangles[t], b = renderTriangles[t + 1], c = renderTriangles[t + 2];
                if (a < 0 || b < 0 || c < 0 || a >= n || b >= n || c >= n) continue;
                Vec3 pa = positions[a];
                Vec3 fn = Vec3.Cross(positions[b] - pa, positions[c] - pa);
                outNormals[a] += fn; outNormals[b] += fn; outNormals[c] += fn;
            }
            for (int i = 0; i < n; i++)
            {
                float len = outNormals[i].Length;
                if (len > MathUtil.SmallEpsilon) outNormals[i] *= 1f / len;
            }
        }
    }
}

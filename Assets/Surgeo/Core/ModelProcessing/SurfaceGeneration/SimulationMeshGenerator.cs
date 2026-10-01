using System;
using System.Collections.Generic;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// Turns a simulation surface mesh (already repaired and simplified) into surface particles and surface
    /// constraints inside a <see cref="SoftBodyAssetData"/>. Surface particles are the vertices of the simulation
    /// surface, in vertex order, and come first in the particle arrays; the volume generator appends interior
    /// particles after them. Vertices used only by triangles of an Ignored submesh are dropped, so particle
    /// indices equal simulation vertex indices only when nothing was dropped.
    ///
    /// Dihedral bending convention (Muller et al. 2007, Position Based Dynamics, section 4.3):
    ///   A = p1, B = p2 (shared edge, traversed A to B by triangle (A,B,C)), C = p3, D = p4 (opposite vertices),
    ///   n1 = normalize(cross(B - A, C - A)), n2 = normalize(cross(B - A, D - A)), RestAngle = acos(dot(n1, n2)).
    /// Both normals are taken with the same edge direction, so a flat sheet has RestAngle = pi (the two normals
    /// point to opposite sides); a convex fold gives a value below pi. The solver kernel evaluates
    /// C = acos(dot(n1, n2)) - RestAngle with exactly these normals.
    /// </summary>
    public static class SimulationMeshGenerator
    {
        private const string Stage = "surface";

        public static void GenerateSurface(MeshData simSurface, MaterialPresetData material, BuildSettings settings, SoftBodyAssetData asset, BuildReport report)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            settings ??= new BuildSettings();
            material ??= MaterialPresetData.GenericSoft();
            report ??= new BuildReport();

            ClearSurfaceData(asset);
            asset.Mode = SimulationMode.Surface;
            asset.MaterialPresetName = material.Name;
            if (simSurface == null || simSurface.Positions == null || simSurface.Triangles == null || simSurface.TriangleCount == 0)
            {
                report.Error(Stage, "Simulation surface is empty.");
                return;
            }
            if (string.IsNullOrEmpty(asset.SourceName)) asset.SourceName = simSurface.Name;

            // ---- 1. triangle roles and the kept triangle set
            int[] subIds = TriangleSubMeshIds(simSurface);
            int vertexCount = simSurface.VertexCount;
            var used = new bool[vertexCount];
            var keptTris = new List<int>(simSurface.Triangles.Length);
            var keptSub = new List<int>(simSurface.TriangleCount);
            int ignoredTris = 0, degenerateTris = 0, rigidTris = 0;
            for (int t = 0; t < simSurface.TriangleCount; t++)
            {
                int a = simSurface.Triangles[t * 3], b = simSurface.Triangles[t * 3 + 1], c = simSurface.Triangles[t * 3 + 2];
                if (a < 0 || b < 0 || c < 0 || a >= vertexCount || b >= vertexCount || c >= vertexCount) { degenerateTris++; continue; }
                if (a == b || b == c || a == c) { degenerateTris++; continue; }
                SubMeshRole role = settings.RoleOf(subIds[t]);
                if (role == SubMeshRole.Ignored) { ignoredTris++; continue; }
                if (role == SubMeshRole.Rigid) rigidTris++;
                used[a] = used[b] = used[c] = true;
                keptTris.Add(a); keptTris.Add(b); keptTris.Add(c);
                keptSub.Add(subIds[t]);
            }
            if (degenerateTris > 0) report.Warn(Stage, degenerateTris + " degenerate or out of range simulation triangles skipped.");
            if (ignoredTris > 0) report.Info(Stage, ignoredTris + " triangles of Ignored submeshes excluded from the simulation surface.");
            if (keptTris.Count == 0)
            {
                report.Error(Stage, "No simulation triangles remain after applying submesh roles.");
                return;
            }

            // ---- 2. particles (vertex order, compacted when vertices were dropped)
            var vertexToParticle = new int[vertexCount];
            int particleCount = 0;
            for (int v = 0; v < vertexCount; v++) vertexToParticle[v] = used[v] ? particleCount++ : -1;
            if (particleCount < vertexCount) report.Info(Stage, (vertexCount - particleCount) + " unused vertices dropped from the particle set.");

            var rest = new Vec3[particleCount];
            for (int v = 0; v < vertexCount; v++) if (vertexToParticle[v] >= 0) rest[vertexToParticle[v]] = simSurface.Positions[v];
            var tris = keptTris.ToArray();
            for (int i = 0; i < tris.Length; i++) tris[i] = vertexToParticle[tris[i]];
            var triSub = keptSub.ToArray();
            int triCount = tris.Length / 3;

            // ---- 3. topology, closedness and winding
            var topo = TopologyMesh.Build(particleCount, tris);
            topo.CountEdgeTypes(out int boundaryEdges, out int manifoldEdges, out int nonManifoldEdges);
            bool closed = boundaryEdges == 0;
            float signedVolume = closed ? (float)SignedVolume(rest, tris) : 0f;
            if (closed && signedVolume < 0f)
            {
                // Inverted winding: flip so that outward normals and the pressure constraint agree.
                for (int i = 0; i < tris.Length; i += 3) { int tmp = tris[i + 1]; tris[i + 1] = tris[i + 2]; tris[i + 2] = tmp; }
                signedVolume = -signedVolume;
                topo = TopologyMesh.Build(particleCount, tris);
                report.Warn(Stage, "Simulation surface winding was inverted (negative enclosed volume); triangles flipped.");
            }
            if (nonManifoldEdges > 0) report.Warn(Stage, nonManifoldEdges + " non manifold edges on the simulation surface; bending is skipped across them.");

            // ---- 4. flags and masses
            var flags = new ParticleFlags[particleCount];
            for (int p = 0; p < particleCount; p++)
            {
                flags[p] = ParticleFlags.Surface;
                if (topo.IsBoundaryVertex(p)) flags[p] |= ParticleFlags.Boundary;
            }
            var rigidTri = new bool[triCount];
            for (int t = 0; t < triCount; t++)
            {
                if (settings.RoleOf(triSub[t]) != SubMeshRole.Rigid) continue;
                rigidTri[t] = true;
                flags[tris[t * 3]] |= ParticleFlags.Pinned;
                flags[tris[t * 3 + 1]] |= ParticleFlags.Pinned;
                flags[tris[t * 3 + 2]] |= ParticleFlags.Pinned;
            }
            float[] masses = MassCalculator.LumpedAreaMasses(rest, tris, particleCount, material.Density, material.Thickness, out float totalArea);
            var invMass = new float[particleCount];
            MassCalculator.ToInverseMass(masses, flags, invMass);

            // ---- 5. structural distance constraints, one per unique edge (sorted keys keep the output deterministic)
            var edgeKeys = new List<long>(topo.EdgeCount);
            foreach (long k in topo.EdgeKeys) edgeKeys.Add(k);
            edgeKeys.Sort();
            var distance = new List<DistanceConstraintData>(edgeKeys.Count * 2);
            float stretch = material.StretchCompliance;
            double spacingSum = 0.0;
            for (int i = 0; i < edgeKeys.Count; i++)
            {
                TopologyMesh.DecodeEdgeKey(edgeKeys[i], out int a, out int b);
                float len = Vec3.Distance(rest[a], rest[b]);
                spacingSum += len;
                distance.Add(new DistanceConstraintData(a, b, len, stretch, DistanceConstraintType.Structural));
            }
            float spacing = edgeKeys.Count > 0 ? (float)(spacingSum / edgeKeys.Count) : FallbackSpacing(rest);

            // ---- 6. bending across manifold interior edges
            var bending = new List<BendingConstraintData>();
            int bendCount = 0;
            if (settings.Bending != BendingMode.None)
            {
                float bendCompliance = material.BendingCompliance;
                var edgeTris = new List<int>(4);
                for (int i = 0; i < edgeKeys.Count; i++)
                {
                    TopologyMesh.DecodeEdgeKey(edgeKeys[i], out int a, out int b);
                    topo.GetEdgeTriangles(a, b, edgeTris);
                    if (edgeTris.Count != 2) continue;
                    int t0 = edgeTris[0], t1 = edgeTris[1];
                    if (rigidTri[t0] || rigidTri[t1]) continue;
                    // A to B must be the traversal direction of the first triangle so (A,B,C) and (B,A,D) are consistently wound.
                    if (!TraversesForward(topo, t0, a, b)) { int tmp = a; a = b; b = tmp; }
                    int c = topo.OppositeVertex(t0, a, b);
                    int d = topo.OppositeVertex(t1, a, b);
                    if (c < 0 || d < 0 || c == d) continue;
                    if (settings.Bending == BendingMode.Distance)
                    {
                        distance.Add(new DistanceConstraintData(c, d, Vec3.Distance(rest[c], rest[d]), bendCompliance, DistanceConstraintType.Bend));
                    }
                    else
                    {
                        float angle = DihedralRestAngle(rest[a], rest[b], rest[c], rest[d]);
                        bending.Add(new BendingConstraintData(a, b, c, d, angle, bendCompliance));
                    }
                    bendCount++;
                }
            }

            // ---- 7. write the asset
            asset.RestPositions = rest;
            asset.InverseMass = invMass;
            asset.Flags = flags;
            asset.SurfaceParticleCount = particleCount;
            asset.SurfaceTriangles = tris;
            asset.SurfaceTriangleSubMesh = triSub;
            asset.DistanceConstraints = distance.ToArray();
            asset.BendingConstraints = bending.ToArray();
            asset.VolumeConstraints = Array.Empty<VolumeConstraintData>();
            asset.ParticleSpacing = spacing;
            asset.ParticleRadius = MathF.Max(material.Thickness * 0.5f, spacing * 0.25f);
            asset.GlobalVolume = new GlobalVolumeConstraintData
            {
                RestVolume = closed ? signedVolume : 0f,
                Compliance = material.VolumeCompliance,
                Pressure = 1f,
                Enabled = closed && settings.GlobalVolumeConstraintForClosedSurfaces && signedVolume > 0f
            };
            if (asset.CollisionProxyTriangles == null || asset.CollisionProxyTriangles.Length == 0) asset.CollisionProxyTriangles = (int[])tris.Clone();

            // ---- 8. report
            report.SimulationTriangles = triCount;
            report.SurfaceParticles = particleCount;
            report.InteriorParticles = 0;
            report.TotalParticles = particleCount;
            report.DistanceConstraints = distance.Count;
            report.BendingConstraints = bendCount;
            report.VolumeConstraints = 0;
            report.ParticleSpacing = spacing;
            // The repair stage measures the full resolution mesh; only fill these when nothing did.
            if (report.SurfaceArea <= 0f) report.SurfaceArea = totalArea;
            if (closed && report.EnclosedVolume <= 0f) report.EnclosedVolume = signedVolume;
            report.Info(Stage, "Surface: " + particleCount + " particles, " + triCount + " triangles, " + edgeKeys.Count + " structural and " + bendCount + " bending constraints, spacing " + spacing.ToString("0.####") + (closed ? ", closed (volume " + signedVolume.ToString("0.######") + ")" : ", open (" + boundaryEdges + " boundary edges)") + (rigidTris > 0 ? ", " + rigidTris + " rigid triangles" : "") + ".");
        }

        /// <summary>
        /// Rest dihedral angle in the Muller 2007 convention: n1 = normalize(cross(b - a, c - a)), n2 = normalize(cross(b - a, d - a)),
        /// angle = acos(dot(n1, n2)). A flat configuration returns pi. Evaluated as atan2(|n1 x n2|, n1 . n2), which is the same
        /// angle but keeps full float precision near 0 and pi where acos of a rounded dot product loses about 4 digits.
        /// </summary>
        public static float DihedralRestAngle(Vec3 a, Vec3 b, Vec3 c, Vec3 d)
        {
            Vec3 e = b - a;
            Vec3 n1 = Vec3.Cross(e, c - a).Normalized;
            Vec3 n2 = Vec3.Cross(e, d - a).Normalized;
            if (n1.LengthSq < 0.5f || n2.LengthSq < 0.5f) return MathUtil.PI;
            return MathF.Atan2(Vec3.Cross(n1, n2).Length, Vec3.Dot(n1, n2));
        }

        /// <summary>Per triangle submesh ids without mutating the mesh (TriangleSubMeshIds when valid, else the range index, else 0).</summary>
        public static int[] TriangleSubMeshIds(MeshData mesh)
        {
            int n = mesh.TriangleCount;
            if (mesh.TriangleSubMeshIds != null && mesh.TriangleSubMeshIds.Length == n) return mesh.TriangleSubMeshIds;
            var ids = new int[n];
            if (mesh.SubMeshes != null)
            {
                for (int s = 0; s < mesh.SubMeshes.Length; s++)
                {
                    var r = mesh.SubMeshes[s];
                    int t0 = Math.Max(0, r.TriangleStart), t1 = Math.Min(n, t0 + r.TriangleCount);
                    for (int t = t0; t < t1; t++) ids[t] = s;
                }
            }
            return ids;
        }

        private static bool TraversesForward(TopologyMesh topo, int t, int a, int b)
        {
            topo.GetTriangle(t, out int p, out int q, out int r);
            return (p == a && q == b) || (q == a && r == b) || (r == a && p == b);
        }

        private static double SignedVolume(Vec3[] pos, int[] tris)
        {
            double sum = 0.0;
            for (int i = 0; i + 2 < tris.Length; i += 3) sum += MathUtil.TetVolume(Vec3.Zero, pos[tris[i]], pos[tris[i + 1]], pos[tris[i + 2]]);
            return sum;
        }

        private static float FallbackSpacing(Vec3[] pos)
        {
            if (pos.Length < 2) return 0.01f;
            var b = Bounds3.FromPoints(pos);
            return MathF.Max(1e-4f, b.Size.Length / MathF.Max(1f, MathF.Sqrt(pos.Length)));
        }

        private static void ClearSurfaceData(SoftBodyAssetData asset)
        {
            asset.RestPositions = Array.Empty<Vec3>();
            asset.InverseMass = Array.Empty<float>();
            asset.Flags = Array.Empty<ParticleFlags>();
            asset.SurfaceParticleCount = 0;
            asset.SurfaceTriangles = Array.Empty<int>();
            asset.SurfaceTriangleSubMesh = Array.Empty<int>();
            asset.DistanceConstraints = Array.Empty<DistanceConstraintData>();
            asset.BendingConstraints = Array.Empty<BendingConstraintData>();
            asset.VolumeConstraints = Array.Empty<VolumeConstraintData>();
            asset.CollisionProxyTriangles = Array.Empty<int>();
            asset.GlobalVolume = default;
            asset.VoxelOccupancy = Array.Empty<byte>();
            asset.VoxelDimensions = Vec3i.Zero;
            asset.VoxelSize = 0f;
        }
    }
}

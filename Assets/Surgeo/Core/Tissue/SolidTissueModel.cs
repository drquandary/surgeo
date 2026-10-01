using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Tissue
{
    /// <summary>Settings of a <see cref="SolidTissueModel"/>.</summary>
    [Serializable]
    public sealed class SolidTissueSpec
    {
        /// <summary>Material preset (MaterialPresetData.ByName): stiffness, density, capsule thickness.</summary>
        public string Preset = "Liver";
        /// <summary>
        /// Spacing of the particles on the cut walls (metres) and the longest blade travel cut at once: a longer sweep is
        /// cut in steps of this length.
        /// </summary>
        public float WallSpacing = 0.003f;
        /// <summary>A crossing within SnapFraction x WallSpacing of a vertex uses that vertex (no sliver triangles).</summary>
        public float SnapFraction = 0.3f;
        /// <summary>Blade steps shorter than this are held back until the blade has moved further (metres).</summary>
        public float MinCutAdvance = 0.001f;
        /// <summary>A stroke that starts within this distance of the open front of an incision continues it (metres).</summary>
        public float ContinueRadius = 0.003f;
        /// <summary>Links from every new wall particle to the nearest surface particles on each side.</summary>
        public int WallAnchors = 3;
        /// <summary>Keep the enclosed volume (global volume constraint over the closed surface, walls included).</summary>
        public bool KeepVolume = true;
        /// <summary>Scale on the stiffness of the internal links (1: a column of the material per link).</summary>
        public float LinkStiffness = 1f;

        /// <summary>Kidney: the Kidney preset (E from renal MR elastography, see MaterialPresetData.Kidney).</summary>
        public static SolidTissueSpec Kidney() => new SolidTissueSpec { Preset = "Kidney", WallSpacing = 0.003f };

        /// <summary>Liver: the Liver preset (E from elastography, see MaterialPresetData.Liver).</summary>
        public static SolidTissueSpec Liver() => new SolidTissueSpec { Preset = "Liver", WallSpacing = 0.004f };
    }

    /// <summary>What one call of <see cref="SolidTissueModel.Cut"/> did.</summary>
    public sealed class SolidCutResult
    {
        public bool Cut;
        public string Reason = "";
        public int IncisionId = -1;
        public bool Continued;
        public int Steps;
        public int SplitVertices;
        public int NewParticles;
        public int WallTriangles;
        public int SeveredLinks;
        public bool Through;
        public double Milliseconds;

        public void Clear()
        {
            Cut = false; Reason = ""; IncisionId = -1; Continued = false; Steps = 0; SplitVertices = 0; NewParticles = 0;
            WallTriangles = 0; SeveredLinks = 0; Through = false; Milliseconds = 0;
        }

        public override string ToString() =>
            (Cut ? "cut" : "no cut (" + Reason + ")") + ": incision " + IncisionId + (Continued ? " continued" : "") + ", steps " + Steps +
            ", split " + SplitVertices + ", new particles " + NewParticles + ", wall triangles " + WallTriangles + ", severed links " +
            SeveredLinks + (Through ? ", through" : "") + ", " + Milliseconds.ToString("0.00") + " ms";
    }

    /// <summary>One incision of a solid organ: its open front (the crack tip line the next stroke continues from).</summary>
    public sealed class SolidIncision
    {
        public int Id;
        /// <summary>Particles of the current front, from the surface down (the last one on the far surface when Through).</summary>
        public readonly List<int> Front = new List<int>();
        public bool FrontThrough;
        /// <summary>Normal of the blade plane of the first step: side A of the incision lies on its positive side.</summary>
        public Vec3 Normal;
        /// <summary>Surface particles along the opening on side A and side B (the same particle at a closed end).</summary>
        public readonly List<int> OpeningA = new List<int>(), OpeningB = new List<int>();
        public int Steps;
        public int Strokes;
        public float RestLength;
        public bool HasFront => Front.Count > 0;
    }

    /// <summary>
    /// A cuttable solid organ (kidney, liver) as a closed surface of particles with internal shape preserving links
    /// (after Lee, Kim, Choi et al. 2022, "ISPC", doi 10.32604/iasc.2022.020674): every surface particle is linked to the particle on the opposite
    /// side of the organ found by a ray inward along its normal, so the surface keeps the organ's shape and resists
    /// compression without interior elements. A global volume constraint over the closed surface keeps the volume.
    ///
    /// Cutting inserts the cut surface into the closed surface. For every blade step (at most WallSpacing of travel)
    /// the blade line inside the organ is the new front: from where it enters the surface down to the blade tip, or to
    /// where it leaves the far surface (a through cut). The region the blade swept between the last front and the new
    /// one (bounded by the surface paths the blade cut, both fronts and the tip line) is triangulated; its particles
    /// are split into two copies (side A and side B) except on the current front and the tip line, where the tissue is
    /// still whole; the region becomes two walls, one facing each side. Internal links that cross the region are cut,
    /// the links of split particles go to the copy on their side, and every new wall particle is linked to the nearest
    /// surface particles on each side. The surface stays closed and manifold, so the global volume, rendering and
    /// collisions keep working; a cut that reaches through the whole organ leaves two closed pieces (the walls are the
    /// cut faces).
    ///
    /// Not supported (limits): deepening an existing cut, joining two incisions, cuts from inside a wound, and
    /// incisions that cross each other.
    /// </summary>
    public sealed class SolidTissueModel
    {
        public SolidTissueSpec Spec { get; }
        public SoftBodyState State { get; private set; }
        public TopologyMesh Mesh => State.Surface;
        public readonly List<SolidIncision> Incisions = new List<SolidIncision>();
        public int Version { get; private set; }
        /// <summary>Particle mass of the surface particles (kg).</summary>
        public float ParticleMass { get; private set; }
        public float RestVolume { get; private set; }
        /// <summary>Diagnostics: called with one line per blade step (null: off).</summary>
        public Action<string> Trace;

        // Triangle kind per surface slot: 0 outer surface (capsule), 1 wall facing side B (belongs to side A), 2 wall of side B.
        private readonly List<byte> _kind = new List<byte>();
        private readonly HashSet<int> _taken = new HashSet<int>();
        private readonly HashSet<int> _dirty = new HashSet<int>();
        private readonly Dictionary<long, float> _linkArea = new Dictionary<long, float>();
        private float _vertexArea;
        private int _nextId = 1;
        private SolidIncision _active;
        private readonly List<int> _tris = new List<int>(32);
        private readonly List<int> _nbs = new List<int>(32);
        private bool _hasAnchor;
        private Vec3 _anchorBase, _anchorTip;

        private SolidTissueModel(SolidTissueSpec spec) { Spec = spec ?? new SolidTissueSpec(); }

        public const byte KindOuter = 0, KindWallA = 1, KindWallB = 2;
        public byte TriangleKind(int slot) => slot >= 0 && slot < _kind.Count ? _kind[slot] : KindOuter;

        // ================================================================== build

        /// <summary>
        /// Builds the model on a closed surface wound outward (OrganSurface.ShrinkWrap gives one). Returns the model and,
        /// in asset, the simulation data to create the SoftBodyState from; call <see cref="Attach"/> before cutting.
        /// </summary>
        public static SolidTissueModel Build(MeshData surface, SolidTissueSpec spec, out SoftBodyAssetData asset)
        {
            if (surface == null || surface.VertexCount < 4 || surface.TriangleCount < 4) throw new ArgumentException("The organ surface is empty.");
            var model = new SolidTissueModel(spec);
            MaterialPresetData material = MaterialPresetData.ByName(model.Spec.Preset);
            int n = surface.VertexCount;
            Vec3[] p = surface.Positions;
            int[] tri = surface.Triangles;
            var topo = TopologyMesh.Build(n, tri);
            string closed = topo.Validate();
            topo.CountEdgeTypes(out int boundary, out _, out int nonManifold);
            if (boundary > 0 || nonManifold > 0) throw new ArgumentException("The organ surface must be closed and manifold (" + boundary + " boundary, " + nonManifold + " non manifold edges).");

            // Volume, vertex areas and normals.
            double volume = 0, area = 0;
            var vArea = new float[n];
            var normals = new Vec3[n];
            for (int t = 0; t + 2 < tri.Length; t += 3)
            {
                Vec3 a = p[tri[t]], b = p[tri[t + 1]], c = p[tri[t + 2]];
                Vec3 fn = Vec3.Cross(b - a, c - a);
                volume += Vec3.Dot(a, Vec3.Cross(b, c)) / 6.0;
                float ar = 0.5f * fn.Length;
                area += ar;
                for (int k = 0; k < 3; k++) { vArea[tri[t + k]] += ar / 3f; normals[tri[t + k]] += fn; }
            }
            if (volume <= 0) throw new ArgumentException("The organ surface must be wound outward (its volume is " + volume + ").");
            model.RestVolume = (float)volume;
            model._vertexArea = (float)(area / n);

            var dist = new List<DistanceConstraintData>(n * 8);
            var seen = new HashSet<long>(EdgeKeyComparer.Instance);
            double edgeSum = 0;
            int edgeCount = 0;
            foreach (long key in topo.EdgeKeys)
            {
                TopologyMesh.DecodeEdgeKey(key, out int ea, out int eb);
                float len = Vec3.Distance(p[ea], p[eb]);
                dist.Add(new DistanceConstraintData(ea, eb, len, 0f, DistanceConstraintType.Structural));
                edgeSum += len; edgeCount++;
            }
            var list = new List<int>(4);
            foreach (long key in topo.EdgeKeys)
            {
                TopologyMesh.DecodeEdgeKey(key, out int ea, out int eb);
                topo.GetEdgeTriangles(ea, eb, list);
                if (list.Count != 2) continue;
                int c = topo.OppositeVertex(list[0], ea, eb), d = topo.OppositeVertex(list[1], ea, eb);
                if (c < 0 || d < 0 || c == d) continue;
                if (!seen.Add(TopologyMesh.EdgeKey(c, d))) continue;
                dist.Add(new DistanceConstraintData(c, d, Vec3.Distance(p[c], p[d]), 0f, DistanceConstraintType.Bend));
            }
            // Internal shape preserving links: to the vertex of the opposite surface nearest to where the inward ray
            // leaves the organ.
            float spacing = (float)(edgeSum / Math.Max(1, edgeCount));
            var links = new HashSet<long>(EdgeKeyComparer.Instance);
            for (int i = 0; i < n; i++)
            {
                Vec3 nrm = normals[i].Normalized;
                if (!(nrm.LengthSq > 0.5f)) continue;
                Vec3 o = p[i] - nrm * (1e-3f * spacing);
                int hitTri = -1;
                float best = float.MaxValue;
                for (int t = 0; t + 2 < tri.Length; t += 3)
                {
                    if (tri[t] == i || tri[t + 1] == i || tri[t + 2] == i) continue;
                    if (!MathUtil.RayTriangle(o, -nrm, p[tri[t]], p[tri[t + 1]], p[tri[t + 2]], out float s, out _, out _)) continue;
                    if (s > 0f && s < best) { best = s; hitTri = t; }
                }
                if (hitTri < 0 || best < 0.5f * spacing) continue;
                Vec3 hit = o - nrm * best;
                int j = tri[hitTri];
                for (int k = 1; k < 3; k++) if (Vec3.DistanceSq(p[tri[hitTri + k]], hit) < Vec3.DistanceSq(p[j], hit)) j = tri[hitTri + k];
                if (j == i || !links.Add(TopologyMesh.EdgeKey(i, j))) continue;
                dist.Add(new DistanceConstraintData(i, j, Vec3.Distance(p[i], p[j]), 0f, DistanceConstraintType.SurfaceToInterior));
                model._linkArea[TopologyMesh.EdgeKey(i, j)] = 0.5f * (vArea[i] + vArea[j]);
            }

            float mass = (float)(volume * material.Density / n);
            model.ParticleMass = mass;
            var invMass = new float[n];
            var flags = new ParticleFlags[n];
            for (int i = 0; i < n; i++) { invMass[i] = 1f / mass; flags[i] = ParticleFlags.Surface; }
            asset = new SoftBodyAssetData
            {
                SourceName = "SolidTissue",
                Mode = SimulationMode.Surface,
                Classification = GeometryClass.ClosedSolid,
                MaterialPresetName = material.Name,
                RestPositions = (Vec3[])p.Clone(),
                InverseMass = invMass,
                Flags = flags,
                SurfaceParticleCount = n,
                ParticleSpacing = spacing,
                ParticleRadius = spacing * 0.5f,
                SurfaceTriangles = (int[])tri.Clone(),
                SurfaceTriangleSubMesh = new int[tri.Length / 3],
                DistanceConstraints = dist.ToArray(),
                VolumeConstraints = Array.Empty<VolumeConstraintData>(),
                GlobalVolume = new GlobalVolumeConstraintData { RestVolume = (float)volume, Pressure = 1f, Enabled = model.Spec.KeepVolume }
            };
            return model;
        }

        /// <summary>Connects the model to the live state made from the asset of <see cref="Build"/>.</summary>
        public void Attach(SoftBodyState state)
        {
            State = state ?? throw new ArgumentNullException(nameof(state));
            _kind.Clear();
            for (int t = 0; t < state.Surface.TriangleSlotCount; t++) _kind.Add(KindOuter);
            while (state.SurfaceTriangleSubMesh.Count < state.Surface.TriangleSlotCount) state.SurfaceTriangleSubMesh.Add(0);
            ApplyLinkCompliance();
            Version++;
        }

        /// <summary>
        /// Sets the compliance of the internal links: each stands for a column of the material as long as the link with
        /// the cross section of its surface particles, k = E A / L (call again after SoftBodyState.ApplyMaterialCompliance).
        /// </summary>
        public void ApplyLinkCompliance()
        {
            var dist = State.Distance;
            for (int i = 0; i < dist.Count; i++)
            {
                ref DistanceConstraintData c = ref dist.Items[i];
                if (c.Type != DistanceConstraintType.SurfaceToInterior) continue;
                if (!_linkArea.TryGetValue(TopologyMesh.EdgeKey(c.A, c.B), out float a)) a = _vertexArea;
                c.Compliance = LinkCompliance(c.RestLength, a);
            }
            State.ConstraintVersion++;
        }

        /// <summary>Compliance of a link standing for a column of material of length len and cross section area: L / (E A).</summary>
        private float LinkCompliance(float len, float area)
        {
            len = Math.Max(len, 1e-5f);
            // ComplianceForDistance gives scale / (E L) for a solid link; times L^2 / A gives scale L / (E A).
            return State.ComplianceForDistance(DistanceConstraintType.SurfaceToInterior, len) * len * len / (Math.Max(area, 1e-10f) * Math.Max(1e-6f, Spec.LinkStiffness));
        }

        // ================================================================== queries

        public int CountLinks()
        {
            int n = 0;
            for (int i = 0; i < State.Distance.Count; i++) if (State.Distance.Items[i].Type == DistanceConstraintType.SurfaceToInterior) n++;
            return n;
        }

        /// <summary>
        /// Connected pieces (particles joined by any distance constraint or triangle). pieceOf gets the piece of every
        /// particle (-1 for a particle of no triangle).
        /// </summary>
        public int CountPieces(List<int> pieceOf = null)
        {
            int n = State.ParticleCount;
            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;
            int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[a] = b; }
            for (int i = 0; i < State.Distance.Count; i++) Union(State.Distance.Items[i].A, State.Distance.Items[i].B);
            for (int t = 0; t < Mesh.TriangleSlotCount; t++)
            {
                if (!Mesh.IsAlive(t)) continue;
                Mesh.GetTriangle(t, out int a, out int b, out int c);
                Union(a, b); Union(b, c);
            }
            var id = new Dictionary<int, int>();
            pieceOf?.Clear();
            for (int i = 0; i < n; i++)
            {
                // Particles parked after a failed blade step belong to no triangle: no piece.
                if (i >= Mesh.VertexCount || Mesh.VertexValence(i) == 0) { pieceOf?.Add(-1); continue; }
                int r = Find(i);
                if (!id.TryGetValue(r, out int k)) { k = id.Count; id[r] = k; }
                pieceOf?.Add(k);
            }
            return id.Count;
        }

        /// <summary>
        /// The triangles to draw (particle ids, three per triangle) and the submesh of each: 0 the outer surface
        /// (capsule), 1 the cut surfaces.
        /// </summary>
        public void BuildRenderTopology(List<int> triangles, List<int> subMesh)
        {
            triangles.Clear(); subMesh.Clear();
            for (int t = 0; t < Mesh.TriangleSlotCount; t++)
            {
                if (!Mesh.IsAlive(t)) continue;
                Mesh.GetTriangle(t, out int a, out int b, out int c);
                triangles.Add(a); triangles.Add(b); triangles.Add(c);
                subMesh.Add(TriangleKind(t) == KindOuter ? 0 : 1);
            }
        }

        /// <summary>Enclosed volume of the surface in the rest (true) or current (false) shape.</summary>
        public double Volume(bool rest)
        {
            Vec3[] p = rest ? State.RestPositions : State.Positions;
            double v = 0;
            for (int t = 0; t < Mesh.TriangleSlotCount; t++)
            {
                if (!Mesh.IsAlive(t)) continue;
                Mesh.GetTriangle(t, out int a, out int b, out int c);
                v += Vec3.Dot(p[a], Vec3.Cross(p[b], p[c])) / 6.0;
            }
            return v;
        }

        /// <summary>Median distance between the two sides of the opening of an incision (current shape, metres).</summary>
        public float OpeningGap(SolidIncision rec, out float max)
        {
            max = 0f;
            var d = new List<float>();
            for (int i = 0; i < rec.OpeningA.Count; i++)
            {
                if (rec.OpeningA[i] == rec.OpeningB[i]) continue;
                float g = Vec3.Distance(State.Positions[rec.OpeningA[i]], State.Positions[rec.OpeningB[i]]);
                d.Add(g);
                max = Math.Max(max, g);
            }
            if (d.Count == 0) return 0f;
            d.Sort();
            return d[d.Count / 2];
        }

        /// <summary>Checks the surface (closed, manifold, consistently wound) and the bookkeeping. Null when consistent.</summary>
        public string Validate()
        {
            string topo = Mesh.Validate();
            if (topo != null) return "surface: " + topo;
            Mesh.CountEdgeTypes(out int boundary, out _, out int nonManifold);
            if (boundary > 0) return boundary + " boundary edges (the surface must stay closed)";
            if (nonManifold > 0) return nonManifold + " non manifold edges";
            // Every directed edge once: consistent winding.
            var directed = new HashSet<long>();
            for (int t = 0; t < Mesh.TriangleSlotCount; t++)
            {
                if (!Mesh.IsAlive(t)) continue;
                Mesh.GetTriangle(t, out int a, out int b, out int c);
                if (!directed.Add(((long)a << 32) | (uint)b) || !directed.Add(((long)b << 32) | (uint)c) || !directed.Add(((long)c << 32) | (uint)a))
                    return "triangle " + t + " is wound against its neighbour";
            }
            if (_kind.Count < Mesh.TriangleSlotCount) return "triangle kinds out of step";
            for (int i = 0; i < State.Distance.Count; i++)
            {
                var c = State.Distance.Items[i];
                if (c.A < 0 || c.B < 0 || c.A >= State.ParticleCount || c.B >= State.ParticleCount || c.A == c.B) return "distance constraint " + i + " is broken";
            }
            return null;
        }

        // ================================================================== cutting

        /// <summary>Forget the last blade position (call when the blade leaves the tissue or jumps).</summary>
        public void ResetBlade() { _hasAnchor = false; _active = null; }

        /// <summary>
        /// Cuts along one blade sweep (simulation space; the edge runs from Base to Tip). Blade steps are gathered until
        /// the blade moved MinCutAdvance; sweeps longer than WallSpacing are cut in steps. Returns whether anything was cut.
        /// </summary>
        public bool Cut(in BladeSweep sweep, SolidCutResult result)
        {
            result.Clear();
            var sw = Stopwatch.StartNew();
            bool did = false;
            try { did = CutInternal(sweep, result); }
            finally
            {
                if (_dirty.Count > 0) RebuildDirty();
                sw.Stop();
                result.Milliseconds = sw.Elapsed.TotalMilliseconds;
                result.Cut = did;
            }
            return did;
        }

        private bool CutInternal(BladeSweep sweep, SolidCutResult result)
        {
            if (State == null) { result.Reason = "not attached"; return false; }
            if (sweep.IsDegenerate) { result.Reason = "degenerate sweep"; return false; }
            float advance = Math.Max(0f, Spec.MinCutAdvance);
            if (!_hasAnchor || Vec3.Distance(sweep.Tip0, _anchorTip) > Math.Max(advance * 2f, 0.002f) + Vec3.Distance(sweep.Tip0, sweep.Tip1))
            {
                _anchorBase = sweep.Base0; _anchorTip = sweep.Tip0; _hasAnchor = true;
                _active = null;
            }
            Vec3 mid0 = (_anchorBase + _anchorTip) * 0.5f, mid1 = (sweep.Base1 + sweep.Tip1) * 0.5f;
            if (Vec3.Distance(mid0, mid1) < advance) { result.Reason = "gathering blade travel"; return false; }
            Vec3 b0 = _anchorBase, t0 = _anchorTip;
            _anchorBase = sweep.Base1; _anchorTip = sweep.Tip1;
            float travel = Math.Max(Vec3.Distance(b0, sweep.Base1), Vec3.Distance(t0, sweep.Tip1));
            int steps = Math.Max(1, (int)Math.Ceiling(travel / Math.Max(1e-5f, Spec.WallSpacing)));
            bool any = false;
            for (int s = 0; s < steps; s++)
            {
                float f0 = (float)s / steps, f1 = (float)(s + 1) / steps;
                Vec3 sb0 = Vec3.Lerp(b0, sweep.Base1, f0), st0 = Vec3.Lerp(t0, sweep.Tip1, f0);
                Vec3 sb1 = Vec3.Lerp(b0, sweep.Base1, f1), st1 = Vec3.Lerp(t0, sweep.Tip1, f1);
                if (Step(sb0, st0, sb1, st1, result)) { any = true; result.Steps++; }
            }
            if (any) Version++;
            if (!any && string.IsNullOrEmpty(result.Reason)) result.Reason = "the blade does not cross the organ";
            return any;
        }

        // ------------------------------------------------------------------ fronts

        private struct FrontHit
        {
            public bool Empty;
            public bool Through;
            public Vec3 Entry, End;
            public int EntryTri, EndTri;
        }

        /// <summary>The part of the blade line [b, t] inside the organ (current shape): from the first crossing to the tip or the next crossing.</summary>
        private FrontHit FrontOf(Vec3 b, Vec3 t)
        {
            var hits = new List<(float s, int tri)>(4);
            Vec3 d = t - b;
            float len = d.Length;
            var result = new FrontHit { Empty = true };
            if (len < 1e-9f) return result;
            Vec3 dir = d * (1f / len);
            Vec3[] p = State.Positions;
            for (int tr = 0; tr < Mesh.TriangleSlotCount; tr++)
            {
                if (!Mesh.IsAlive(tr)) continue;
                Mesh.GetTriangle(tr, out int a, out int bb, out int c);
                if (!MathUtil.RayTriangle(b, dir, p[a], p[bb], p[c], out float s, out _, out _)) continue;
                if (s > 0f && s < len) hits.Add((s, tr));
            }
            if (hits.Count == 0) return result;
            hits.Sort((x, y) => x.s.CompareTo(y.s));
            result.Empty = false;
            result.Entry = b + dir * hits[0].s;
            result.EntryTri = hits[0].tri;
            if (hits.Count >= 2)
            {
                result.Through = true;
                result.End = b + dir * hits[1].s;
                result.EndTri = hits[1].tri;
            }
            else
            {
                result.End = t;
                result.EndTri = -1;
            }
            // A blade line that only grazes the surface (inside for less than the snap distance) is no front.
            if (Vec3.Distance(result.Entry, result.End) < Math.Max(0f, Spec.SnapFraction) * Spec.WallSpacing) result.Empty = true;
            return result;
        }

        /// <summary>A surface vertex at point x on triangle tri: an existing corner within the snap distance, else a new vertex on the nearest edge or in the face.</summary>
        private int InsertSurfacePoint(Vec3 x, int tri, SolidCutResult result)
        {
            float snap = Math.Max(0f, Spec.SnapFraction) * Spec.WallSpacing;
            Mesh.GetTriangle(tri, out int a, out int b, out int c);
            Vec3[] p = State.Positions;
            int best = -1;
            float bestD = snap;
            foreach (int v in new[] { a, b, c })
            {
                float dv = Vec3.Distance(p[v], x);
                if (dv <= bestD && !_taken.Contains(v)) { bestD = dv; best = v; }
            }
            if (best >= 0) return best;
            Vec3 bary = MathUtil.Barycentric(x, p[a], p[b], p[c]);
            bary = new Vec3(Math.Max(0f, bary.x), Math.Max(0f, bary.y), Math.Max(0f, bary.z));
            float sum = bary.x + bary.y + bary.z;
            if (!(sum > 0f)) bary = new Vec3(1f / 3f, 1f / 3f, 1f / 3f); else bary *= 1f / sum;
            // Near an edge: split the edge (a face split would leave a sliver along it).
            float minB = Math.Min(bary.x, Math.Min(bary.y, bary.z));
            float edgeLen = (Vec3.Distance(p[a], p[b]) + Vec3.Distance(p[b], p[c]) + Vec3.Distance(p[c], p[a])) / 3f;
            if (minB * edgeLen < 0.5f * snap)
            {
                if (bary.z <= bary.x && bary.z <= bary.y) return SplitEdge(a, b, bary.y / Math.Max(1e-9f, bary.x + bary.y), result);
                if (bary.x <= bary.y && bary.x <= bary.z) return SplitEdge(b, c, bary.z / Math.Max(1e-9f, bary.y + bary.z), result);
                return SplitEdge(c, a, bary.x / Math.Max(1e-9f, bary.z + bary.x), result);
            }
            return SplitFace(tri, bary, result);
        }

        /// <summary>New particles along the blade line from the entry vertex down to end (exclusive), WallSpacing apart.</summary>
        private List<int> MakeRows(int top, Vec3 end, int endVertex, SolidCutResult result)
        {
            var rows = new List<int> { top };
            Vec3 a = State.Positions[top];
            Vec3 b = endVertex >= 0 ? State.Positions[endVertex] : end;
            float len = Vec3.Distance(a, b);
            int k = Math.Max(1, (int)Math.Round(len / Math.Max(1e-5f, Spec.WallSpacing)));
            for (int i = 1; i < k; i++) rows.Add(NewInteriorParticle(Vec3.Lerp(a, b, (float)i / k), result));
            if (endVertex >= 0) rows.Add(endVertex);
            else rows.Add(NewInteriorParticle(b, result));
            return rows;
        }

        private int NewInteriorParticle(Vec3 pos, SolidCutResult result)
        {
            Vec3 rest = RestOf(pos);
            int i = State.AddParticle(pos, pos, Vec3.Zero, rest, 1f / ParticleMass, ParticleFlags.Surface | ParticleFlags.CutGenerated);
            _taken.Add(i);
            _dirty.Add(i);
            _stepCreated.Add(i);
            result.NewParticles++;
            return i;
        }

        /// <summary>Rest position of a point inside the organ: its current position less the mean displacement of the nearest outer particles.</summary>
        private Vec3 RestOf(Vec3 pos)
        {
            const int K = 6;
            var best = new List<(float d, int i)>(K + 1);
            Vec3[] p = State.Positions;
            for (int i = 0; i < State.ParticleCount; i++)
            {
                if (_taken.Contains(i)) continue;
                float d = Vec3.DistanceSq(p[i], pos);
                if (best.Count < K || d < best[best.Count - 1].d)
                {
                    best.Add((d, i));
                    best.Sort((x, y) => x.d.CompareTo(y.d));
                    if (best.Count > K) best.RemoveAt(best.Count - 1);
                }
            }
            if (best.Count == 0) return pos;
            Vec3 disp = Vec3.Zero;
            float wsum = 0f;
            foreach (var (d, i) in best)
            {
                float w = 1f / (MathF.Sqrt(d) + 1e-5f);
                disp += (p[i] - State.RestPositions[i]) * w;
                wsum += w;
            }
            return pos - disp * (1f / wsum);
        }

        // ------------------------------------------------------------------ one step

        private readonly List<int> _stepCreated = new List<int>(64);

        /// <summary>
        /// One blade step. When it fails after making particles for a front, the particles no triangle uses are parked
        /// (pinned, massless in effect: they take no part in the body) and an incision with no step is dropped.
        /// </summary>
        private bool Step(Vec3 b0, Vec3 t0, Vec3 b1, Vec3 t1, SolidCutResult result)
        {
            _stepCreated.Clear();
            int incisions = Incisions.Count;
            string before = result.Reason;
            bool ok = StepCore(b0, t0, b1, t1, result);
            Trace?.Invoke("step " + (ok ? "ok" : "failed (" + result.Reason + ")") + ", particles " + State.ParticleCount + ", front " + (_active != null ? _active.Front.Count + (_active.FrontThrough ? " through" : "") : "none"));
            if (ok) return true;
            foreach (int i in _stepCreated)
            {
                if (Mesh.VertexValence(i) > 0) continue;
                State.InvMass[i] = 0f;
                State.Flags[i] |= ParticleFlags.Pinned;
                result.NewParticles--;
            }
            for (int k = Incisions.Count - 1; k >= incisions; k--)
                if (Incisions[k].Steps == 0) { if (_active == Incisions[k]) _active = null; Incisions.RemoveAt(k); }
            return false;
        }

        private bool StepCore(Vec3 b0, Vec3 t0, Vec3 b1, Vec3 t1, SolidCutResult result)
        {
            Vec3 blade = ((t0 - b0) + (t1 - b1)).Normalized;
            Vec3 travel = ((b1 + t1) - (b0 + t0)) * 0.5f;
            Vec3 m = Vec3.Cross(travel, blade);
            if (m.LengthSq < 1e-18f) return false;
            m = m.Normalized;
            FrontHit lead = FrontOf(b1, t1);
            SolidIncision rec = _active;
            if (rec != null && !rec.HasFront) rec = _active = null;
            if (rec == null) rec = FindContinuation(b0, t0);
            List<int> trail = null;
            bool trailThrough = false, trailIsStart = false;
            if (rec != null)
            {
                trail = new List<int>(rec.Front);
                trailThrough = rec.FrontThrough;
                trailIsStart = rec.Steps == 0; // its front is still the start front: it stays closed
            }
            else
            {
                FrontHit back = FrontOf(b0, t0);
                if (back.Empty && lead.Empty) return false;
                // A blade through the organ that has no incision yet cuts from the flank it entered through (the region
                // back to where the surface meets the blade), not from a closed start front: that would leave the
                // tissue between the flank and the start whole, and the piece would not come off.
                if (!lead.Empty && lead.Through && back.Through) back.Empty = true;
                if (!back.Empty)
                {
                    if (IsWall(back.EntryTri) || (back.Through && IsWall(back.EndTri))) { result.Reason = "blade in a wound"; return false; }
                    int top = InsertSurfacePoint(back.Entry, back.EntryTri, result);
                    int endV = -1;
                    if (back.Through) endV = InsertSurfacePoint(back.End, FindTriangleAt(back.End, back.EndTri), result);
                    if (_taken.Contains(top) || (endV >= 0 && _taken.Contains(endV))) { result.Reason = "the blade starts in a wound"; return false; }
                    trail = MakeRows(top, back.End, endV, result);
                    trailThrough = back.Through;
                    trailIsStart = true;
                }
                rec = new SolidIncision { Id = _nextId++, Normal = m };
                Incisions.Add(rec);
                rec.Strokes++;
                if (trail != null) { rec.OpeningA.Add(trail[0]); rec.OpeningB.Add(trail[0]); }
            }
            if (!lead.Empty && (IsWall(lead.EntryTri) || (lead.Through && IsWall(lead.EndTri)))) { result.Reason = "the blade runs into a wound"; return false; }
            float sideSign = Vec3.Dot(m, rec.Normal) >= 0f ? 1f : -1f;
            Vec3 mA = rec.Normal; // side A lies on +Normal

            // The new front.
            List<int> front = null;
            if (!lead.Empty)
            {
                int top = InsertSurfacePoint(lead.Entry, FindTriangleAt(lead.Entry, lead.EntryTri), result);
                int endV = lead.Through ? InsertSurfacePoint(lead.End, FindTriangleAt(lead.End, lead.EndTri), result) : -1;
                if ((_taken.Contains(top) && (trail == null || !trail.Contains(top))) || (endV >= 0 && _taken.Contains(endV) && (trail == null || !trail.Contains(endV))))
                {
                    result.Reason = "the blade runs into a wound";
                    return false;
                }
                front = MakeRows(top, lead.End, endV, result);
                // A through front whose two ends are neighbours on the surface (the blade at the very flank) is no front:
                // the region closes over the flank instead (a front edge that is also a surface edge would carry four
                // triangles).
                if (front.Count == 2 && lead.Through && Mesh.HasEdge(front[0], front[1]))
                {
                    front = null;
                    lead.Empty = true;
                    lead.Through = false;
                }
            }
            if (trail == null && front == null) return false;

            // The boundary of the swept region, as a closed polygon of particles.
            var poly = new List<int>();
            var onSurface = new HashSet<int>(); // polygon vertices on the outer surface (paths), to be split
            int keepExtra = -1;                 // the closed end where the tip line meets the surface
            if (trail != null && front != null)
            {
                if (trail[0] == front[0] && trailThrough == lead.Through && (!lead.Through || trail[trail.Count - 1] == front[front.Count - 1])) return false;
                List<int> topPath = Walk(trail[0], front[0], m, travel, result);
                if (topPath == null) { result.Reason = "no surface path between the fronts"; return false; }
                poly.AddRange(topPath);                         // trail top .. front top
                for (int i = 1; i < front.Count; i++) poly.Add(front[i]); // down the new front
                if (trailThrough && lead.Through)
                {
                    List<int> bottom = Walk(front[front.Count - 1], trail[trail.Count - 1], m, -travel, result);
                    if (bottom == null) { result.Reason = "no surface path along the far side"; return false; }
                    for (int i = 1; i < bottom.Count; i++) poly.Add(bottom[i]);
                    foreach (int v in bottom) onSurface.Add(v);
                }
                else poly.Add(trail[trail.Count - 1]);
                for (int i = trail.Count - 2; i >= 1; i--) poly.Add(trail[i]); // up the old front
                foreach (int v in topPath) onSurface.Add(v);
            }
            else if (front != null && !lead.Through)
            {
                // Entering the organ with no front behind, the tip inside: the tip line enters the surface at x; the
                // region is bounded by the surface from x up to the front's top, the front and the tip line back to x.
                int x = SurfacePointOnSegment(t0, t1, result);
                if (x < 0)
                {
                    // The blade came down into the organ (the tip line is inside all along): the incision starts at this
                    // front, closed; the next step cuts from it.
                    rec.Front.Clear(); rec.Front.AddRange(front);
                    rec.FrontThrough = false;
                    rec.OpeningA.Add(front[0]); rec.OpeningB.Add(front[0]);
                    for (int i = 1; i < front.Count; i++) AddAnchors(front[i], mA);
                    result.IncisionId = rec.Id;
                    _active = rec;
                    return true;
                }
                List<int> side = Walk(x, front[0], m, (State.Positions[front[0]] - State.Positions[x]), result);
                if (side == null) { result.Reason = "no surface path from the tip line to the front"; return false; }
                poly.AddRange(side);                                          // x .. front top
                for (int i = 1; i < front.Count; i++) poly.Add(front[i]);    // down the front to its tip
                for (int i = 1; i < side.Count - 1; i++) onSurface.Add(side[i]);
                rec.OpeningA.Add(front[0]); rec.OpeningB.Add(front[0]);
                keepExtra = x;
            }
            else if (front != null)
            {
                // Entering the organ with no front behind: the region reaches back to where the surface meets the blade.
                List<int> flank = Walk(front[front.Count - 1], front[0], m, -travel, result);
                if (flank == null) { result.Reason = "no surface path round the flank"; return false; }
                poly.AddRange(flank);                                   // front end .. around .. front top
                for (int i = 1; i < front.Count - 1; i++) poly.Add(front[i]); // down the front
                foreach (int v in flank) onSurface.Add(v);
                rec.OpeningA.Add(front[0]); rec.OpeningB.Add(front[0]);
            }
            else if (!trailThrough)
            {
                // Leaving the organ with the tip inside: the tip line leaves the surface at x; the region is bounded by
                // the surface from the old front's top to x, the tip line back to the old front's tip and the old front.
                int x = SurfacePointOnSegment(t1, t0, result);
                if (x < 0) { result.Reason = "the blade tip line does not cross the surface"; ClearFront(rec); return false; }
                List<int> side = Walk(trail[0], x, m, travel, result);
                if (side == null) { result.Reason = "no surface path from the front to the tip line"; ClearFront(rec); return false; }
                poly.AddRange(side);                                          // trail top .. x
                for (int i = trail.Count - 1; i >= 1; i--) poly.Add(trail[i]); // the old tip, up the old front
                foreach (int v in side) onSurface.Add(v);
                keepExtra = x;
            }
            else
            {
                // Leaving the organ: the region reaches forward to where the surface meets the blade.
                List<int> flank = Walk(trail[0], trail[trail.Count - 1], m, travel, result);
                if (flank == null) { result.Reason = "no surface path round the flank"; return false; }
                poly.AddRange(flank);                                   // trail top .. around .. trail end
                for (int i = trail.Count - 2; i >= 1; i--) poly.Add(trail[i]); // up the old front
                foreach (int v in flank) onSurface.Add(v);
            }
            if (poly.Count < 3) return false;
            if (new HashSet<int>(poly).Count != poly.Count) { result.Reason = "the region folds on itself (" + string.Join(",", poly) + (trail != null ? "; trail " + string.Join(",", trail) : "") + (front != null ? "; front " + string.Join(",", front) : "") + ")"; return false; }

            // A boundary edge of the region that is already a wound lip (outer surface on one side, a wall on the other):
            // the blade runs along an earlier wound. Opening there would put three sheets on one edge; the step is refused.
            for (int i = 0; i < poly.Count; i++)
            {
                int a = poly[i], b = poly[(i + 1) % poly.Count];
                if (!Mesh.HasEdge(a, b)) continue;
                Mesh.GetEdgeTriangles(a, b, _nbs);
                int outerCount = 0, wallCount0 = 0;
                foreach (int t in _nbs) { if (TriangleKind(t) == KindOuter) outerCount++; else wallCount0++; }
                if (outerCount > 0 && wallCount0 > 0) { result.Reason = "the blade runs along a wound edge"; return false; }
            }

            // Which region vertices open (split into two copies): all but the new front, the tip line and a starting front.
            var keep = new HashSet<int>();
            if (front != null) foreach (int v in front) keep.Add(v);
            if (trail != null && trailIsStart) foreach (int v in trail) keep.Add(v);
            if (trail != null && !trailThrough) keep.Add(trail[trail.Count - 1]);
            // A through cut that stops going through (the new front ends inside): the old front's end on the far
            // surface is where the far opening ends, closed.
            if (trail != null && trailThrough && front != null && !lead.Through) keep.Add(trail[trail.Count - 1]);
            if (front != null && !lead.Through) keep.Add(front[front.Count - 1]);
            if (keepExtra >= 0) keep.Add(keepExtra);
            // A particle on an edge of the crack bottom (the tip line inside the tissue, down to where it meets the far
            // surface) stays closed: opening it would tear that edge apart.
            foreach (int v in poly)
            {
                if (keep.Contains(v) || v >= Mesh.VertexCount) continue;
                Mesh.GetVertexNeighbours(v, _nbs);
                foreach (int x in _nbs)
                {
                    if (!_sealedEdges.Contains(TopologyMesh.EdgeKey(v, x))) continue;
                    keep.Add(v);
                    break;
                }
            }
            // A surface edge of the boundary between two closed particles (the first step, from the start front's top to
            // the new front's top) must open too: it gets a middle particle.
            for (int i = 0; i < poly.Count; i++)
            {
                int a = poly[i], b = poly[(i + 1) % poly.Count];
                if (!keep.Contains(a) || !keep.Contains(b) || !Mesh.HasEdge(a, b) || !EdgeIsOuter(a, b)) continue;
                int mid = SplitEdge(a, b, 0.5f, result);
                _taken.Add(mid);
                poly.Insert(i + 1, mid);
                i++;
            }

            // Triangulate the region in the blade plane.
            Vec3 u = travel.Normalized, w = blade;
            Vec3[] p = State.Positions;
            var pts = new Vec2[poly.Count];
            for (int i = 0; i < poly.Count; i++) pts[i] = new Vec2(Vec3.Dot(p[poly[i]], u), Vec3.Dot(p[poly[i]], w));
            if (!IsSimple(pts))
            {
                result.Reason = "the swept region crosses itself";
                if (Trace != null)
                {
                    var sb = new System.Text.StringBuilder("  crossing region:");
                    for (int i = 0; i < poly.Count; i++) sb.Append(" " + poly[i] + "(" + (pts[i].x * 1000f).ToString("0.0") + "," + (pts[i].y * 1000f).ToString("0.0") + ")");
                    Trace(sb.ToString());
                }
                return false;
            }
            List<int> triangles = EarClip(pts);
            if (triangles == null) { result.Reason = "the swept region could not be triangulated"; return false; }

            var polyEdges = new HashSet<long>(EdgeKeyComparer.Instance);
            for (int i = 0; i < poly.Count; i++) polyEdges.Add(TopologyMesh.EdgeKey(poly[i], poly[(i + 1) % poly.Count]));
            // The region's triangles over particles. An inner edge between two kept (unsplit) particles would be shared by
            // both walls (four triangles on one edge): it gets a middle particle, which opens like the rest.
            var region = new List<int[]>();
            foreach (int[] t in Chunk(triangles)) region.Add(new[] { poly[t[0]], poly[t[1]], poly[t[2]] });
            var inner = new List<int>();
            for (int guard = 0; guard < 64; guard++)
            {
                int ea = -1, eb = -1;
                var edgeUse = new Dictionary<long, int>();
                foreach (int[] t in region)
                    for (int k = 0; k < 3; k++)
                    {
                        long key = TopologyMesh.EdgeKey(t[k], t[(k + 1) % 3]);
                        edgeUse[key] = edgeUse.TryGetValue(key, out int u0) ? u0 + 1 : 1;
                    }
                foreach (var kv in edgeUse)
                {
                    if (kv.Value < 2 || polyEdges.Contains(kv.Key)) continue;
                    TopologyMesh.DecodeEdgeKey(kv.Key, out int x, out int y);
                    // Also an inner edge that already is an edge of the surface (the path went round a triangle):
                    // the walls would lie on it.
                    if ((keep.Contains(x) && keep.Contains(y)) || Mesh.HasEdge(x, y)) { ea = x; eb = y; break; }
                }
                if (ea < 0) break;
                int mid = State.AddParticle((p[ea] + p[eb]) * 0.5f, (State.PrevPositions[ea] + State.PrevPositions[eb]) * 0.5f, Vec3.Zero,
                    (State.RestPositions[ea] + State.RestPositions[eb]) * 0.5f, 1f / ParticleMass, ParticleFlags.Surface | ParticleFlags.CutGenerated);
                _taken.Add(mid); _dirty.Add(mid); _stepCreated.Add(mid);
                result.NewParticles++;
                inner.Add(mid);
                var next = new List<int[]>();
                foreach (int[] t in region)
                {
                    int ia = Array.IndexOf(t, ea), ib = Array.IndexOf(t, eb);
                    if (ia < 0 || ib < 0) { next.Add(t); continue; }
                    int ic = 3 - ia - ib;
                    // Keep the winding: replace eb by mid in one half and ea by mid in the other.
                    var h1 = (int[])t.Clone(); h1[ib] = mid;
                    var h2 = (int[])t.Clone(); h2[ia] = mid;
                    next.Add(h1); next.Add(h2);
                }
                region = next;
            }
            var copy = new Dictionary<int, int>();
            // The internal links of the region's particles, found once (split particles hand them on by side).
            _linksOf.Clear();
            var inPoly = new HashSet<int>(poly);
            _regionNow.Clear();
            _regionNow.UnionWith(poly);
            _regionNow.UnionWith(inner);
            _dropLinks.Clear();
            for (int i = 0; i < State.Distance.Count; i++)
            {
                DistanceConstraintData c = State.Distance.Items[i];
                if (c.Type != DistanceConstraintType.SurfaceToInterior) continue;
                if (inPoly.Contains(c.A)) AddLinkIndex(c.A, i);
                if (inPoly.Contains(c.B)) AddLinkIndex(c.B, i);
            }
            Vec3 planePoint = Vec3.Zero;
            foreach (int v in poly) planePoint += State.Positions[v];
            planePoint *= 1f / poly.Count;
            SettleBoundarySides(poly, keep, polyEdges, mA, planePoint);
            foreach (int v in poly)
            {
                if (keep.Contains(v)) continue;
                int q = SplitVertex(v, poly, polyEdges, mA, planePoint, result);
                if (q != v) copy[v] = q;
            }

            if (Trace != null)
            {
                var sb = new System.Text.StringBuilder("  region:");
                foreach (int v in poly) sb.Append(" " + v + (keep.Contains(v) ? "k" : "") + (copy.TryGetValue(v, out int cq) ? "->" + cq : ""));
                if (trail != null) sb.Append(" | trail " + string.Join(",", trail) + (trailIsStart ? " (start)" : ""));
                if (front != null) sb.Append(" | front " + string.Join(",", front));
                Trace(sb.ToString());
            }
            // Links that lay in the cut (between two particles of the region) are dropped.
            if (_dropLinks.Count > 0)
            {
                var drop = new List<int>(new HashSet<int>(_dropLinks));
                drop.Sort();
                for (int k = drop.Count - 1; k >= 0; k--) State.Distance.RemoveAtSwapBack(drop[k]);
                State.ConstraintVersion++;
                result.SeveredLinks += drop.Count;
                _dropLinks.Clear();
            }
            // Middle particles open too: a copy for side B.
            foreach (int v in inner)
            {
                int q = State.DuplicateParticle(v);
                _taken.Add(q); _dirty.Add(q); _stepCreated.Add(q);
                result.NewParticles++;
                copy[v] = q;
            }
            // The walls: each region triangle twice, the side A copy facing side B (-Normal) and the side B copy facing side A.
            int wallCount = 0;
            p = State.Positions; // new particles may have grown the arrays
            double polyArea = 0;
            for (int i = 0; i < pts.Length; i++) { Vec2 pa = pts[i], pb = pts[(i + 1) % pts.Length]; polyArea += (double)pa.x * pb.y - (double)pb.x * pa.y; }
            float facing = (float)Math.Sign(polyArea) * Vec3.Dot(Vec3.Cross(u, w), mA);
            // Where the region's boundary runs along the outer surface, the side A wall must run each such edge the other
            // way from the side A outer triangle on it; that decides the facing without geometry (a thin or strongly
            // curved region can project either way).
            for (int i = 0; i < poly.Count; i++)
            {
                int ea = poly[i], eb = poly[(i + 1) % poly.Count];
                Mesh.GetEdgeTriangles(ea, eb, _nbs);
                int outer = -1;
                foreach (int t in _nbs) if (TriangleKind(t) == KindOuter) { outer = t; break; }
                if (outer < 0 || _nbs.Count != 1) continue;
                // The region triangle on this edge, in the polygon's winding.
                foreach (int[] t in region)
                {
                    int ia = Array.IndexOf(t, ea), ib = Array.IndexOf(t, eb);
                    if (ia < 0 || ib < 0) continue;
                    bool regionForward = (ia + 1) % 3 == ib;          // the region triangle runs ea -> eb
                    bool outerForward = HasDirectedEdge(outer, ea, eb); // the outer triangle runs ea -> eb
                    // The A wall is the region triangle as is when facing <= 0, turned round otherwise; it must run the
                    // edge against the outer triangle.
                    bool wallAsIs = regionForward != outerForward;
                    facing = wallAsIs ? -1f : 1f;
                    i = poly.Count;
                    break;
                }
            }
            foreach (int[] t in region)
            {
                int a = t[0], b = t[1], c = t[2];
                // Every region triangle keeps the polygon's winding (ear clipping and the middle particles keep it), so
                // one test orients them all: the polygon counter clockwise in (u, w) has its normal along u x w.
                if (facing > 0f) (b, c) = (c, b);
                AddTri(a, b, c, KindWallA);
                int ab = copy.TryGetValue(a, out int qa) ? qa : a, bb = copy.TryGetValue(b, out int qb) ? qb : b, cb = copy.TryGetValue(c, out int qc) ? qc : c;
                AddTri(ab, cb, bb, KindWallB);
                wallCount += 2;
                foreach (int v in new[] { a, b, c, ab, bb, cb }) { _taken.Add(v); _dirty.Add(v); }
            }
            result.WallTriangles += wallCount;

            // The crack bottom edges of this region: its boundary edges between two kept particles that are not a front.
            for (int i = 0; i < poly.Count; i++)
            {
                int a = poly[i], b = poly[(i + 1) % poly.Count];
                if (!keep.Contains(a) || !keep.Contains(b)) continue;
                if (front != null && front.Contains(a) && front.Contains(b)) continue;
                if (trail != null && trail.Contains(a) && trail.Contains(b)) continue;
                _sealedEdges.Add(TopologyMesh.EdgeKey(a, b));
            }
            // Links across the region are cut.
            var restTris = new List<(Vec3, Vec3, Vec3)>();
            Vec3[] r = State.RestPositions;
            foreach (int[] t in region) restTris.Add((r[t[0]], r[t[1]], r[t[2]]));
            result.SeveredLinks += SeverLinks(restTris, copy);

            // Anchors for the new front's inner particles.
            if (front != null)
                for (int i = 1; i < front.Count; i++)
                    if (!(lead.Through && i == front.Count - 1)) AddAnchors(front[i], mA);

            // The record.
            if (front != null)
            {
                rec.Front.Clear(); rec.Front.AddRange(front);
                rec.FrontThrough = lead.Through;
            }
            else ClearFront(rec);
            if (trail != null && front != null)
            {
                // Opening along the top path (the trail's top was listed before).
                List<int> topPath = TopPathFromPoly(poly, front[0]);
                for (int i = 1; i < topPath.Count; i++)
                {
                    int v = topPath[i];
                    rec.OpeningA.Add(v);
                    rec.OpeningB.Add(copy.TryGetValue(v, out int q) ? q : v);
                }
                // The trail's top, now open.
                int last = rec.OpeningA.IndexOf(trail[0]);
                if (last >= 0 && copy.TryGetValue(trail[0], out int qt)) rec.OpeningB[last] = qt;
                rec.RestLength += Vec3.Distance(State.RestPositions[trail[0]], State.RestPositions[front[0]]);
            }
            rec.Steps++;
            result.Through |= lead.Through || trailThrough;
            result.IncisionId = rec.Id;
            _active = rec.HasFront ? rec : null;
            return true;
        }

        /// <summary>A surface vertex where the segment from a to b first crosses the outer surface (current shape), or -1.</summary>
        private int SurfacePointOnSegment(Vec3 a, Vec3 b, SolidCutResult result)
        {
            Vec3 d = b - a;
            float len = d.Length;
            if (len < 1e-9f) return -1;
            Vec3 dir = d * (1f / len);
            Vec3[] p = State.Positions;
            int best = -1;
            float bestS = float.MaxValue;
            for (int t = 0; t < Mesh.TriangleSlotCount; t++)
            {
                if (!Mesh.IsAlive(t) || TriangleKind(t) != KindOuter) continue;
                Mesh.GetTriangle(t, out int x, out int y, out int z);
                if (!MathUtil.RayTriangle(a, dir, p[x], p[y], p[z], out float s, out _, out _)) continue;
                if (s >= 0f && s <= len && s < bestS) { bestS = s; best = t; }
            }
            if (best < 0) return -1;
            int v = InsertSurfacePoint(a + dir * bestS, best, result);
            return _taken.Contains(v) ? -1 : v;
        }

        private static List<int> TopPathFromPoly(List<int> poly, int frontTop)
        {
            var path = new List<int>();
            foreach (int v in poly) { path.Add(v); if (v == frontTop) break; }
            return path;
        }

        private void ClearFront(SolidIncision rec)
        {
            rec.Front.Clear();
            rec.FrontThrough = false;
            if (_active == rec) _active = null;
        }

        private bool IsWall(int tri) => tri >= 0 && TriangleKind(tri) != KindOuter;

        private bool HasDirectedEdge(int t, int from, int to)
        {
            Mesh.GetTriangle(t, out int a, out int b, out int c);
            return (a == from && b == to) || (b == from && c == to) || (c == from && a == to);
        }

        // Particles that stay closed for good: the crack bottom inside the tissue, the ends of the tip line on the
        // surface, the particles of a start front.
        private readonly HashSet<long> _sealedEdges = new HashSet<long>(EdgeKeyComparer.Instance);

        private bool EdgeIsWallOnly(int a, int b)
        {
            Mesh.GetEdgeTriangles(a, b, _tris);
            if (_tris.Count == 0) return false;
            foreach (int t in _tris) if (TriangleKind(t) == KindOuter) return false;
            return true;
        }

        private int FindTriangleAt(Vec3 x, int hint)
        {
            if (hint >= 0 && Mesh.IsAlive(hint)) return hint;
            // The hint was split by an earlier insertion this step: the nearest alive triangle.
            int best = -1;
            float bestD = float.MaxValue;
            Vec3[] p = State.Positions;
            for (int t = 0; t < Mesh.TriangleSlotCount; t++)
            {
                if (!Mesh.IsAlive(t) || TriangleKind(t) != KindOuter) continue;
                Mesh.GetTriangle(t, out int a, out int b, out int c);
                float d = Vec3.DistanceSq(MathUtil.ClosestPointOnTriangle(x, p[a], p[b], p[c], out _), x);
                if (d < bestD) { bestD = d; best = t; }
            }
            return best;
        }

        private SolidIncision FindContinuation(Vec3 b0, Vec3 t0)
        {
            SolidIncision best = null;
            float bestD = Spec.ContinueRadius;
            foreach (SolidIncision rec in Incisions)
            {
                if (!rec.HasFront) continue;
                Vec3 top = State.Positions[rec.Front[0]];
                float d = Vec3.Distance(top, MathUtil.ClosestPointOnSegment(top, b0, t0, out _));
                if (d < bestD) { bestD = d; best = rec; }
            }
            if (best != null) best.Strokes++;
            return best;
        }

        // ------------------------------------------------------------------ surface paths

        /// <summary>
        /// The path over the outer surface from vertex from to vertex to that follows the plane through from with normal
        /// m (the blade plane), leaving from in the direction dir. Crossed edges are split (or a vertex within the snap
        /// distance is used). Returns the vertices from .. to, or null when the walk does not arrive.
        /// </summary>
        private List<int> Walk(int from, int to, Vec3 m, Vec3 dir, SolidCutResult result)
        {
            // The path is planned first without changing the surface, so a walk that fails leaves nothing behind (a
            // failed step would otherwise refine the surface along a lost path, again at every later blade step).
            var plan = PlanWalk(from, to, m, dir);
            if (plan == null) return null;
            var path = new List<int>(plan.Count);
            foreach (var (v, a, b, t) in plan)
                path.Add(v >= 0 ? v : SplitEdge(a, b, t, result));
            return path;
        }

        /// <summary>
        /// The surface path from vertex from to vertex to along the plane through from with normal m, heading along
        /// dir: each item is a vertex (v) or a crossing of the edge (a, b) at t that will get a new vertex (v = -1).
        /// Null when there is no such path over the outer surface.
        /// </summary>
        private List<(int v, int a, int b, float t)> PlanWalk(int from, int to, Vec3 m, Vec3 dir)
        {
            var path = new List<(int v, int a, int b, float t)> { (from, -1, -1, 0f) };
            if (from == to) return path;
            Vec3[] p = State.Positions;
            float snap = Math.Max(0f, Spec.SnapFraction) * Spec.WallSpacing;
            Vec3 o = p[from];
            Vec3 span = p[to] - p[from];
            float spanLen2 = Math.Max(span.LengthSq, 1e-18f);
            bool Within(int vtx) { float f = Vec3.Dot(p[vtx] - p[from], span) / spanLen2; return f >= 0f && f <= 1f; }
            var visited = new HashSet<int> { from };
            var crossed = new HashSet<long>(EdgeKeyComparer.Instance);
            // A walk that goes much farther than the straight distance, or takes far more steps than its length needs,
            // has lost its way (round the organ, or in circles).
            float maxLength = 2.5f * (float)Math.Sqrt(spanLen2) + 3f * Spec.WallSpacing, walked = 0f;
            int limit = Math.Min(4096, 16 + (int)(maxLength / (0.1f * Spec.WallSpacing)));
            Vec3 heading = dir, pos = o;
            int cur = from;          // the walk is at this vertex, or (cur < 0) at a point of edge (ea, eb) going into triangle inT
            int ea = -1, eb = -1, inT = -1;
            while (limit-- > 0)
            {
                int x, y, fromTri;
                float f;
                if (cur >= 0)
                {
                    if (Mesh.HasEdge(cur, to) && EdgeIsOuter(cur, to)) { path.Add((to, -1, -1, 0f)); return path; }
                    // The outer triangle of the fan whose opposite edge the plane crosses ahead.
                    Mesh.GetVertexTriangles(cur).CopyToList(_tris);
                    int bestTri = -1, bx = -1, by = -1;
                    float bestScore = float.NegativeInfinity, bestF = 0f;
                    foreach (int t in _tris)
                    {
                        if (TriangleKind(t) != KindOuter) continue;
                        OppositeEdge(t, cur, out int tx, out int ty);
                        float sx = Vec3.Dot(p[tx] - o, m), sy = Vec3.Dot(p[ty] - o, m);
                        if (sx * sy > 0f) continue;
                        float tf = Math.Abs(sx - sy) > 1e-20f ? sx / (sx - sy) : 0.5f;
                        Vec3 hit = p[tx] + (p[ty] - p[tx]) * tf;
                        Vec3 step = hit - pos;
                        float score = Vec3.Dot(step.Normalized, heading.Normalized);
                        // Prefer the direction toward the target when it is near.
                        score += 0.5f * Vec3.Dot(step.Normalized, (p[to] - pos).Normalized);
                        if (score > bestScore) { bestScore = score; bestTri = t; bx = tx; by = ty; bestF = tf; }
                    }
                    if (bestTri < 0) return null;
                    x = bx; y = by; f = bestF; fromTri = bestTri;
                }
                else
                {
                    // Inside triangle inT, entered across (ea, eb): the plane leaves it across one of its other edges.
                    int z = Mesh.OppositeVertex(inT, ea, eb);
                    if (z == to) { path.Add((to, -1, -1, 0f)); return path; }
                    float sa = Vec3.Dot(p[ea] - o, m), sz = Vec3.Dot(p[z] - o, m);
                    if (sa * sz <= 0f) { x = ea; y = z; } else { x = z; y = eb; }
                    float sx = Vec3.Dot(p[x] - o, m), sy = Vec3.Dot(p[y] - o, m);
                    f = Math.Abs(sx - sy) > 1e-20f ? sx / (sx - sy) : 0.5f;
                    fromTri = inT;
                }
                float fc = Math.Min(0.95f, Math.Max(0.05f, f));
                Vec3 xp = p[x] + (p[y] - p[x]) * f;
                // Crossing near an end: the path goes through that vertex, unless it lies beyond the target (or behind the
                // start) along the walk: the path would overshoot the front and the region would fold.
                int next = -1;
                if (x == to || (Vec3.Distance(xp, p[x]) <= snap && !_taken.Contains(x) && Within(x))) next = x;
                else if (y == to || (Vec3.Distance(xp, p[y]) <= snap && !_taken.Contains(y) && Within(y))) next = y;
                if (next >= 0)
                {
                    if (next != to && _taken.Contains(next)) return null;
                    if (!visited.Add(next)) return null;
                    heading = p[next] - pos;
                    walked += heading.Length;
                    pos = p[next];
                    path.Add((next, -1, -1, 0f));
                    if (next == to) return path;
                    if (walked > maxLength) return null;
                    cur = next;
                    continue;
                }
                if (!EdgeIsOuter(x, y) || !crossed.Add(TopologyMesh.EdgeKey(x, y))) return null;
                Mesh.GetEdgeTriangles(x, y, _nbs);
                if (_nbs.Count != 2) return null;
                int other = _nbs[0] == fromTri ? _nbs[1] : _nbs[0];
                if (other == fromTri || TriangleKind(other) != KindOuter) return null;
                Vec3 at = p[x] + (p[y] - p[x]) * fc;
                heading = at - pos;
                walked += heading.Length;
                if (walked > maxLength) return null;
                pos = at;
                path.Add((-1, x, y, fc));
                cur = -1; ea = x; eb = y; inT = other;
            }
            return null;
        }

        private void OppositeEdge(int t, int v, out int x, out int y)
        {
            Mesh.GetTriangle(t, out int a, out int b, out int c);
            if (a == v) { x = b; y = c; }
            else if (b == v) { x = c; y = a; }
            else { x = a; y = b; }
        }

        private bool EdgeIsOuter(int a, int b)
        {
            Mesh.GetEdgeTriangles(a, b, _nbs);
            foreach (int t in _nbs) if (TriangleKind(t) != KindOuter) return false;
            return _nbs.Count > 0;
        }

        // ------------------------------------------------------------------ splitting

        /// <summary>
        /// Splits vertex v of the region into v (side A) and a copy (side B). Its triangles are grouped by the edges they
        /// share, with the region's boundary edges as barriers; wall triangles keep their side, outer triangles go by
        /// the side of their group's middle (Normal points to side A). Links of v go to the copy on their other end's
        /// side. Returns the copy, or v when nothing lies on side B.
        /// </summary>
        private int SplitVertex(int v, List<int> poly, HashSet<long> polyEdges, Vec3 normalA, Vec3 planePoint, SolidCutResult result)
        {
            bool[] sideB = GroupSides(v, polyEdges, normalA, planePoint, out int[] group, out int groups, null, out var geometric);
            int count = _tris.Count;
            bool anyB = false, anyA = false;
            for (int i = 0; i < count; i++) { if (sideB[group[i]]) anyB = true; else anyA = true; }
            if (Trace != null)
            {
                var sb = new System.Text.StringBuilder("    split " + v + ": groups " + groups);
                for (int i = 0; i < count; i++) sb.Append(" [" + _tris[i] + " k" + TriangleKind(_tris[i]) + " g" + group[i] + (sideB[group[i]] ? " B" : " A") + "]");
                foreach (var (g, d) in geometric) sb.Append(" g" + g + " d=" + (d * 1000f).ToString("0.00"));
                Trace(sb.ToString());
            }
            if (!anyB || !anyA) return v;
            int q = State.DuplicateParticle(v);
            _taken.Add(v); _taken.Add(q);
            _dirty.Add(v); _dirty.Add(q);
            for (int i = 0; i < count; i++)
                if (sideB[group[i]]) Mesh.ReplaceCorner(_tris[i], v, q);
            // Links of v: to the copy on the other end's side (rest shape).
            Vec3[] r = State.RestPositions;
            var dist = State.Distance;
            if (_linksOf.TryGetValue(v, out List<int> mine))
            {
                foreach (int i in mine)
                {
                    ref DistanceConstraintData c = ref dist.Items[i];
                    if (c.A != v && c.B != v) continue;
                    int other = c.A == v ? c.B : c.A;
                    int side = SideOf(other, v, normalA);
                    // A link between two particles of the cut itself lies in the cut: no side to give it.
                    if (side == 0) { _dropLinks.Add(i); continue; }
                    if (side < 0) { if (c.A == v) c.A = q; else c.B = q; }
                }
            }
            State.ConstraintVersion++;
            result.SplitVertices++;
            result.NewParticles++;
            return q;
        }

        /// <summary>
        /// Where the region's boundary runs along the outer surface, the two outer triangles on each such edge lie on
        /// the two sides of the cut, and walking round the polygon the triangle that runs the edge forward is always on
        /// the same side. So one choice settles them all: it is taken by vote, first from the groups whose side the
        /// earlier walls decide, then from the local geometry at each edge. Without this, each particle would pick its
        /// side alone, and a large or curved region could open one edge the wrong way round (a tear in the surface).
        /// </summary>
        private void SettleBoundarySides(List<int> poly, HashSet<int> keep, HashSet<long> polyEdges, Vec3 normalA, Vec3 planePoint)
        {
            _preSide.Clear();
            var left = new List<int>();
            var right = new List<int>();
            var mids = new List<Vec3>();
            Vec3[] p = State.Positions;
            for (int i = 0; i < poly.Count; i++)
            {
                int ea = poly[i], eb = poly[(i + 1) % poly.Count];
                if (!Mesh.HasEdge(ea, eb)) continue;
                Mesh.GetEdgeTriangles(ea, eb, _nbs);
                if (_nbs.Count != 2 || TriangleKind(_nbs[0]) != KindOuter || TriangleKind(_nbs[1]) != KindOuter) continue;
                bool f0 = HasDirectedEdge(_nbs[0], ea, eb), f1 = HasDirectedEdge(_nbs[1], ea, eb);
                if (f0 == f1) continue;
                left.Add(f0 ? _nbs[0] : _nbs[1]);
                right.Add(f0 ? _nbs[1] : _nbs[0]);
                mids.Add((p[ea] + p[eb]) * 0.5f);
            }
            if (left.Count == 0) return;
            var leftSet = new HashSet<int>(left);
            var rightSet = new HashSet<int>(right);
            if (leftSet.Overlaps(rightSet)) return;
            // Vote > 0: the forward (left) triangles are side B.
            int strong = 0;
            var reliable = new List<bool>();
            foreach (int v in poly)
            {
                if (keep.Contains(v)) continue;
                bool[] sides = GroupSides(v, polyEdges, normalA, planePoint, out int[] group, out _, reliable, out _);
                for (int i = 0; i < _tris.Count; i++)
                {
                    if (!reliable[group[i]]) continue;
                    int t = _tris[i];
                    bool b = sides[group[i]];
                    if (leftSet.Contains(t)) strong += b ? 1 : -1;
                    else if (rightSet.Contains(t)) strong += b ? -1 : 1;
                }
            }
            bool leftB;
            if (strong != 0) leftB = strong > 0;
            else
            {
                float weak = 0f;
                for (int k = 0; k < left.Count; k++)
                {
                    float dl = Vec3.Dot(Centroid(left[k]) - mids[k], normalA), dr = Vec3.Dot(Centroid(right[k]) - mids[k], normalA);
                    weak += dl < dr ? 1f : -1f;
                }
                leftB = weak > 0f;
            }
            foreach (int t in left) _preSide[t] = leftB;
            foreach (int t in right) _preSide[t] = !leftB;
            Trace?.Invoke("  boundary sides: " + left.Count + " edges, walls vote " + strong + ", forward side " + (leftB ? "B" : "A"));
        }

        private Vec3 Centroid(int t)
        {
            Mesh.GetTriangle(t, out int a, out int b, out int c);
            Vec3[] p = State.Positions;
            return (p[a] + p[b] + p[c]) * (1f / 3f);
        }

        /// <summary>Outer surface triangles on the region's boundary edges whose side is settled for this step (true: side B).</summary>
        private readonly Dictionary<int, bool> _preSide = new Dictionary<int, bool>();

        /// <summary>
        /// The triangles round v (in _tris) in groups that stay together, and the side of each group. reliable, when
        /// given, is filled with whether each group's side comes from walls or a settled boundary triangle (not from
        /// geometry).
        /// </summary>
        private bool[] GroupSides(int v, HashSet<long> polyEdges, Vec3 normalA, Vec3 planePoint, out int[] group, out int groups, List<bool> reliable, out List<(int g, float d)> geometric)
        {
            Mesh.GetVertexTriangles(v).CopyToList(_tris);
            int count = _tris.Count;
            group = new int[count];
            for (int i = 0; i < count; i++) group[i] = -1;
            groups = 0;
            for (int i = 0; i < count; i++)
            {
                if (group[i] >= 0) continue;
                var stack = new Stack<int>();
                stack.Push(i);
                group[i] = groups;
                while (stack.Count > 0)
                {
                    int cur = stack.Pop();
                    Mesh.GetTriangle(_tris[cur], out int a, out int b, out int c);
                    foreach (int x in new[] { a, b, c })
                    {
                        if (x == v || polyEdges.Contains(TopologyMesh.EdgeKey(v, x))) continue;
                        for (int j = 0; j < count; j++)
                        {
                            if (group[j] >= 0 || !Mesh.TriangleHasVertex(_tris[j], x)) continue;
                            // The outer surface and the walls of each side are different sheets: they meet only along
                            // wound edges and at the closed front.
                            if (TriangleKind(_tris[j]) != TriangleKind(_tris[cur])) continue;
                            group[j] = groups;
                            stack.Push(j);
                        }
                    }
                }
                groups++;
            }
            Vec3[] p = State.Positions;
            var sideB = new bool[groups];
            geometric = new List<(int g, float d)>();
            reliable?.Clear();
            for (int g = 0; g < groups; g++) reliable?.Add(false);
            for (int g = 0; g < groups; g++)
            {
                Vec3 centre = Vec3.Zero;
                int k = 0, wallB = 0, wallA = 0;
                for (int i = 0; i < count; i++)
                {
                    if (group[i] != g) continue;
                    byte kind = TriangleKind(_tris[i]);
                    if (kind == KindWallB) wallB++;
                    else if (kind == KindWallA) wallA++;
                    Mesh.GetTriangle(_tris[i], out int a, out int b, out int c);
                    centre += (p[a] + p[b] + p[c]) * (1f / 3f);
                    k++;
                }
                int preA = 0, preB = 0;
                for (int i = 0; i < count; i++)
                    if (group[i] == g && _preSide.TryGetValue(_tris[i], out bool pb)) { if (pb) preB++; else preA++; }
                if (preA != preB && wallA + wallB == 0) { sideB[g] = preB > preA; if (reliable != null) reliable[g] = true; }
                else if (wallA + wallB > 0) { sideB[g] = wallB > wallA; if (reliable != null) reliable[g] = true; }
                else
                {
                    // An outer group next to an earlier wall (across an opened edge at v) is on that wall's side.
                    int touchA = 0, touchB = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (group[i] != g) continue;
                        Mesh.GetTriangle(_tris[i], out int a, out int b, out int c);
                        foreach (int x in new[] { a, b, c })
                        {
                            if (x == v) continue;
                            Mesh.GetEdgeTriangles(v, x, _nbs);
                            foreach (int t in _nbs)
                            {
                                byte kind = TriangleKind(t);
                                if (kind == KindWallA) touchA++;
                                else if (kind == KindWallB) touchB++;
                            }
                        }
                    }
                    if (touchA != touchB) { sideB[g] = touchB > touchA; if (reliable != null) reliable[g] = true; }
                    else if (k > 0) geometric.Add((g, Vec3.Dot(centre * (1f / k) - planePoint, normalA)));
                }
            }
            // Outer groups with no wall beside them go by their side of the blade plane. A path vertex may lie off the
            // plane (a vertex within the snap distance is used), so with two such groups the one farther to side A is A.
            if (geometric.Count == 2)
            {
                bool firstA = geometric[0].d >= geometric[1].d;
                sideB[geometric[0].g] = !firstA;
                sideB[geometric[1].g] = firstA;
            }
            else foreach (var (g, d) in geometric) sideB[g] = d < 0f;
            return sideB;
        }

        private readonly Dictionary<int, List<int>> _linksOf = new Dictionary<int, List<int>>();

        /// <summary>
        /// The side of particle x as seen from a particle v that is being split: a particle of the walls of one side
        /// only is on that side; any other goes by the side of the blade plane through v it lies on (rest shape).
        /// </summary>
        private int SideOf(int x, int v, Vec3 normalA)
        {
            bool wallA = false, wallB = false;
            if (x < Mesh.VertexCount)
                foreach (int t in Mesh.GetVertexTriangles(x))
                {
                    byte k = TriangleKind(t);
                    if (k == KindWallA) wallA = true; else if (k == KindWallB) wallB = true;
                }
            if (wallA != wallB) return wallA ? 1 : -1;
            // On the region being cut, or on the front of the cut (walls of both sides): in the cut.
            if (_regionNow.Contains(x) || (wallA && wallB)) return 0;
            Vec3[] r = State.RestPositions;
            return Vec3.Dot(r[x] - r[v], normalA) < 0f ? -1 : 1;
        }

        private readonly HashSet<int> _regionNow = new HashSet<int>();
        private readonly List<int> _dropLinks = new List<int>();

        /// <summary>True when the segment (rest shape) passes through a wall of an earlier cut (side A walls; the B walls lie on them).</summary>
        private bool CrossesWalls(Vec3 a, Vec3 b)
        {
            Vec3[] r = State.RestPositions;
            Vec3 lo = new Vec3(Math.Min(a.x, b.x), Math.Min(a.y, b.y), Math.Min(a.z, b.z)), hi = new Vec3(Math.Max(a.x, b.x), Math.Max(a.y, b.y), Math.Max(a.z, b.z));
            for (int t = 0; t < _kind.Count && t < Mesh.TriangleSlotCount; t++)
            {
                if (_kind[t] != KindWallA || !Mesh.IsAlive(t)) continue;
                Mesh.GetTriangle(t, out int x, out int y, out int z);
                Vec3 p = r[x], q = r[y], u = r[z];
                if (Math.Max(p.x, Math.Max(q.x, u.x)) < lo.x || Math.Min(p.x, Math.Min(q.x, u.x)) > hi.x ||
                    Math.Max(p.y, Math.Max(q.y, u.y)) < lo.y || Math.Min(p.y, Math.Min(q.y, u.y)) > hi.y ||
                    Math.Max(p.z, Math.Max(q.z, u.z)) < lo.z || Math.Min(p.z, Math.Min(q.z, u.z)) > hi.z) continue;
                if (MathUtil.SegmentTriangle(a, b, p, q, u, out float s, out _) && s > 1e-3f && s < 1f - 1e-3f) return true;
            }
            return false;
        }

        private void AddLinkIndex(int v, int i)
        {
            if (!_linksOf.TryGetValue(v, out List<int> list)) _linksOf[v] = list = new List<int>(4);
            list.Add(i);
        }

        /// <summary>Removes the internal links whose rest segment crosses one of the region triangles.</summary>
        private int SeverLinks(List<(Vec3 a, Vec3 b, Vec3 c)> region, Dictionary<int, int> copy)
        {
            if (region.Count == 0) return 0;
            Bounds3 box = Bounds3.Empty;
            foreach (var t in region) { box.Encapsulate(t.a); box.Encapsulate(t.b); box.Encapsulate(t.c); }
            Vec3[] r = State.RestPositions;
            var dist = State.Distance;
            int removed = 0;
            for (int i = dist.Count - 1; i >= 0; i--)
            {
                ref DistanceConstraintData c = ref dist.Items[i];
                if (c.Type != DistanceConstraintType.SurfaceToInterior) continue;
                Vec3 a = r[c.A], b = r[c.B];
                if (Math.Max(a.x, b.x) < box.Min.x || Math.Min(a.x, b.x) > box.Max.x || Math.Max(a.y, b.y) < box.Min.y || Math.Min(a.y, b.y) > box.Max.y ||
                    Math.Max(a.z, b.z) < box.Min.z || Math.Min(a.z, b.z) > box.Max.z) continue;
                bool cross = false;
                foreach (var t in region)
                {
                    if (!MathUtil.SegmentTriangle(a, b, t.a, t.b, t.c, out float s, out _)) continue;
                    // Touching the region at an end (a link of a region particle) is no crossing.
                    if (s > 1e-3f && s < 1f - 1e-3f) { cross = true; break; }
                }
                if (!cross) continue;
                dist.RemoveAtSwapBack(i);
                removed++;
            }
            if (removed > 0) State.ConstraintVersion++;
            return removed;
        }

        /// <summary>Links a new wall particle to the nearest outer particles on each side of the cut.</summary>
        private void AddAnchors(int v, Vec3 normalA)
        {
            int k = Math.Max(0, Spec.WallAnchors);
            if (k == 0) return;
            Vec3[] r = State.RestPositions;
            var plus = new List<(float d, int i)>(k + 1);
            var minus = new List<(float d, int i)>(k + 1);
            for (int i = 0; i < State.ParticleCount; i++)
            {
                if (i == v) continue;
                Vec3 d = r[i] - r[v];
                float side = Vec3.Dot(d, normalA);
                if (Math.Abs(side) < 0.5f * Spec.WallSpacing) continue;
                var list = side > 0f ? plus : minus;
                float dd = d.LengthSq;
                if (list.Count == k && dd >= list[k - 1].d) continue;
                if (_taken.Contains(i) || Mesh.VertexValence(i) == 0) continue;
                // Keep the k nearest, sorted (insertion into a short list).
                int at = list.Count;
                while (at > 0 && list[at - 1].d > dd) at--;
                list.Insert(at, (dd, i));
                if (list.Count > k) list.RemoveAt(k);
            }
            float area = Spec.WallSpacing * Spec.WallSpacing;
            foreach (var listSide in new[] { plus, minus })
            {
                for (int j = 0; j < Math.Min(k, listSide.Count); j++)
                {
                    int o = listSide[j].i;
                    if (CrossesWalls(r[v], r[o])) continue;
                    float len = Vec3.Distance(r[v], r[o]);
                    var c = new DistanceConstraintData(v, o, len, 0f, DistanceConstraintType.SurfaceToInterior);
                    c.Compliance = LinkCompliance(len, area);
                    State.Distance.Add(c);
                    _linkArea[TopologyMesh.EdgeKey(v, o)] = area;
                }
            }
            State.ConstraintVersion++;
        }

        // ------------------------------------------------------------------ topology primitives

        private void AddTri(int a, int b, int c, byte kind)
        {
            int t = Mesh.AddTriangle(a, b, c);
            while (_kind.Count <= t) _kind.Add(KindOuter);
            _kind[t] = kind;
            while (State.SurfaceTriangleSubMesh.Count < Mesh.TriangleSlotCount) State.SurfaceTriangleSubMesh.Add(0);
            State.SurfaceTriangleSubMesh.Items[t] = kind == KindOuter ? 0 : 1;
        }

        private int LerpParticle(int a, int b, float t)
        {
            SoftBodyState s = State;
            int i = s.AddParticle(Vec3.Lerp(s.Positions[a], s.Positions[b], t), Vec3.Lerp(s.PrevPositions[a], s.PrevPositions[b], t),
                Vec3.Lerp(s.Velocities[a], s.Velocities[b], t), Vec3.Lerp(s.RestPositions[a], s.RestPositions[b], t), 1f / ParticleMass,
                ParticleFlags.Surface | ParticleFlags.CutGenerated);
            _dirty.Add(i);
            return i;
        }

        /// <summary>Splits the outer edge (a, b) at t from a; both triangles on it are split.</summary>
        private int SplitEdge(int a, int b, float t, SolidCutResult result)
        {
            Mesh.GetEdgeTriangles(a, b, _nbs);
            var tris = _nbs.ToArray();
            int w = LerpParticle(a, b, t);
            result.NewParticles++;
            foreach (int tri in tris)
            {
                Mesh.GetTriangle(tri, out int x, out int y, out int z);
                int opp = Mesh.OppositeVertex(tri, a, b);
                byte kind = TriangleKind(tri);
                Mesh.RemoveTriangle(tri);
                bool forward = (x == a && y == b) || (y == a && z == b) || (z == a && x == b);
                if (forward) { AddTri(a, w, opp, kind); AddTri(w, b, opp, kind); }
                else { AddTri(b, w, opp, kind); AddTri(w, a, opp, kind); }
                _dirty.Add(opp);
            }
            _dirty.Add(a); _dirty.Add(b);
            AddLinkFor(w, a, b, t);
            return w;
        }

        /// <summary>Splits triangle t at barycentric point bary with a new vertex.</summary>
        private int SplitFace(int t, Vec3 bary, SolidCutResult result)
        {
            Mesh.GetTriangle(t, out int a, out int b, out int c);
            byte kind = TriangleKind(t);
            SoftBodyState s = State;
            Vec3 P(Vec3[] arr) => arr[a] * bary.x + arr[b] * bary.y + arr[c] * bary.z;
            int w = s.AddParticle(P(s.Positions), P(s.PrevPositions), P(s.Velocities), P(s.RestPositions), 1f / ParticleMass, ParticleFlags.Surface | ParticleFlags.CutGenerated);
            result.NewParticles++;
            Mesh.RemoveTriangle(t);
            AddTri(a, b, w, kind); AddTri(b, c, w, kind); AddTri(c, a, w, kind);
            _dirty.Add(a); _dirty.Add(b); _dirty.Add(c); _dirty.Add(w);
            // Its internal link: that of the nearest corner, redirected from the new vertex.
            int near = bary.x >= bary.y && bary.x >= bary.z ? a : (bary.y >= bary.z ? b : c);
            CopyLink(w, near);
            return w;
        }

        /// <summary>A new edge vertex takes the internal link of the nearer end.</summary>
        private void AddLinkFor(int w, int a, int b, float t) => CopyLink(w, t < 0.5f ? a : b);

        private void CopyLink(int w, int from)
        {
            var dist = State.Distance;
            int count = dist.Count;
            Vec3[] r = State.RestPositions;
            for (int i = 0; i < count; i++)
            {
                DistanceConstraintData c = dist.Items[i];
                if (c.Type != DistanceConstraintType.SurfaceToInterior || (c.A != from && c.B != from)) continue;
                int other = c.A == from ? c.B : c.A;
                if (other == w) continue;
                if (CrossesWalls(r[w], r[other])) continue; // a link through an earlier cut would tie its sides again
                float len = Vec3.Distance(r[w], r[other]);
                _linkArea.TryGetValue(TopologyMesh.EdgeKey(c.A, c.B), out float area);
                if (!(area > 0f)) area = _vertexArea;
                var d = new DistanceConstraintData(w, other, len, 0f, DistanceConstraintType.SurfaceToInterior);
                d.Compliance = LinkCompliance(len, area);
                dist.Add(d);
                _linkArea[TopologyMesh.EdgeKey(w, other)] = area;
                break;
            }
            State.ConstraintVersion++;
        }

        /// <summary>Rebuilds the surface edge and bend constraints around every changed particle.</summary>
        private void RebuildDirty()
        {
            var dist = State.Distance;
            Vec3[] r = State.RestPositions;
            var edges = new HashSet<long>(EdgeKeyComparer.Instance);
            var bends = new HashSet<long>(EdgeKeyComparer.Instance);
            var near = new HashSet<int>(_dirty);
            foreach (int v in _dirty)
            {
                if (v >= Mesh.VertexCount) continue;
                foreach (int t in Mesh.GetVertexTriangles(v))
                {
                    Mesh.GetTriangle(t, out int a, out int b, out int c);
                    near.Add(a); near.Add(b); near.Add(c);
                }
            }
            // Edges of changed particles, and every bend next to them (a bend joins the far corners of two triangles,
            // which need not have changed themselves: across an opened edge the two are no longer neighbours).
            for (int i = dist.Count - 1; i >= 0; i--)
            {
                ref DistanceConstraintData c = ref dist.Items[i];
                if (c.Type == DistanceConstraintType.Structural && (_dirty.Contains(c.A) || _dirty.Contains(c.B))) dist.RemoveAtSwapBack(i);
                else if (c.Type == DistanceConstraintType.Bend && (near.Contains(c.A) || near.Contains(c.B))) dist.RemoveAtSwapBack(i);
            }
            foreach (int v in near)
            {
                if (v >= Mesh.VertexCount) continue;
                Mesh.GetVertexNeighbours(v, _nbs);
                foreach (int x in _nbs)
                {
                    if (!_dirty.Contains(v) && !_dirty.Contains(x)) continue;
                    long key = TopologyMesh.EdgeKey(v, x);
                    if (!edges.Add(key)) continue;
                    var c = new DistanceConstraintData(v, x, Vec3.Distance(r[v], r[x]), 0f, DistanceConstraintType.Structural);
                    c.Compliance = State.ComplianceForDistance(c.Type, c.RestLength);
                    dist.Add(c);
                }
            }
            // Bends across every edge next to a changed particle (the opposite corners of its two triangles).
            foreach (int v in near)
            {
                if (v >= Mesh.VertexCount) continue;
                Mesh.GetVertexNeighbours(v, _nbs);
                foreach (int x in _nbs)
                {
                    Mesh.GetEdgeTriangles(v, x, _tris);
                    if (_tris.Count != 2) continue;
                    int c1 = Mesh.OppositeVertex(_tris[0], v, x), c2 = Mesh.OppositeVertex(_tris[1], v, x);
                    if (c1 < 0 || c2 < 0 || c1 == c2) continue;
                    long key = TopologyMesh.EdgeKey(c1, c2);
                    if (!bends.Add(key)) continue;
                    var c = new DistanceConstraintData(c1, c2, Vec3.Distance(r[c1], r[c2]), 0f, DistanceConstraintType.Bend);
                    c.Compliance = State.ComplianceForDistance(c.Type, c.RestLength);
                    dist.Add(c);
                }
            }
            // Bends of an old pair may now exist twice (kept from before and added again): remove duplicates.
            var seen = new HashSet<long>(EdgeKeyComparer.Instance);
            for (int i = dist.Count - 1; i >= 0; i--)
            {
                ref DistanceConstraintData c = ref dist.Items[i];
                if (c.Type != DistanceConstraintType.Bend) continue;
                if (!seen.Add(TopologyMesh.EdgeKey(c.A, c.B))) dist.RemoveAtSwapBack(i);
            }
            _dirty.Clear();
            State.ConstraintVersion++;
            Version++;
        }

        // ------------------------------------------------------------------ triangulation

        private static IEnumerable<int[]> Chunk(List<int> tris)
        {
            for (int i = 0; i + 2 < tris.Count; i += 3) yield return new[] { tris[i], tris[i + 1], tris[i + 2] };
        }

        /// <summary>Ear clipping of a simple polygon (either winding). Returns index triples, or null when it fails.</summary>
        public static List<int> EarClip(Vec2[] pts)
        {
            int n = pts.Length;
            var result = new List<int>((n - 2) * 3);
            if (n < 3) return null;
            double area = 0;
            for (int i = 0; i < n; i++) { Vec2 a = pts[i], b = pts[(i + 1) % n]; area += (double)a.x * b.y - (double)b.x * a.y; }
            float sign = area >= 0 ? 1f : -1f;
            var idx = new List<int>(n);
            for (int i = 0; i < n; i++) idx.Add(i);
            int guard = n * n + 10;
            while (idx.Count > 3 && guard-- > 0)
            {
                bool clipped = false;
                // The best ear: the one with the largest smallest angle (no slivers when there is a choice).
                int bestK = -1;
                float bestQ = -1f;
                for (int k = 0; k < idx.Count; k++)
                {
                    int i0 = idx[(k + idx.Count - 1) % idx.Count], i1 = idx[k], i2 = idx[(k + 1) % idx.Count];
                    Vec2 a = pts[i0], b = pts[i1], c = pts[i2];
                    float cross = ((b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x)) * sign;
                    if (cross <= 1e-18f) continue;
                    bool inside = false;
                    foreach (int j in idx)
                    {
                        if (j == i0 || j == i1 || j == i2) continue;
                        if (InTriangle(pts[j], a, b, c, sign)) { inside = true; break; }
                    }
                    if (inside) continue;
                    float q = MinAngleQuality(a, b, c);
                    if (q > bestQ) { bestQ = q; bestK = k; }
                }
                if (bestK >= 0)
                {
                    int i0 = idx[(bestK + idx.Count - 1) % idx.Count], i1 = idx[bestK], i2 = idx[(bestK + 1) % idx.Count];
                    result.Add(i0); result.Add(i1); result.Add(i2);
                    idx.RemoveAt(bestK);
                    clipped = true;
                }
                if (!clipped) return null;
            }
            if (idx.Count == 3) { result.Add(idx[0]); result.Add(idx[1]); result.Add(idx[2]); }
            return result;
        }

        /// <summary>True when no two edges of the closed polygon cross (edges sharing a corner are not tested).</summary>
        public static bool IsSimple(Vec2[] pts)
        {
            int n = pts.Length;
            for (int i = 0; i < n; i++)
            {
                Vec2 a = pts[i], b = pts[(i + 1) % n];
                for (int j = i + 2; j < n; j++)
                {
                    if (i == 0 && j == n - 1) continue;
                    Vec2 c = pts[j], d = pts[(j + 1) % n];
                    float d1 = Cross2(a, b, c), d2 = Cross2(a, b, d), d3 = Cross2(c, d, a), d4 = Cross2(c, d, b);
                    if (((d1 > 0f && d2 < 0f) || (d1 < 0f && d2 > 0f)) && ((d3 > 0f && d4 < 0f) || (d3 < 0f && d4 > 0f))) return false;
                }
            }
            return true;
        }

        private static float Cross2(Vec2 a, Vec2 b, Vec2 c) => (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);

        private static bool InTriangle(Vec2 p, Vec2 a, Vec2 b, Vec2 c, float sign)
        {
            float c1 = ((b.x - a.x) * (p.y - a.y) - (b.y - a.y) * (p.x - a.x)) * sign;
            float c2 = ((c.x - b.x) * (p.y - b.y) - (c.y - b.y) * (p.x - b.x)) * sign;
            float c3 = ((a.x - c.x) * (p.y - c.y) - (a.y - c.y) * (p.x - c.x)) * sign;
            return c1 >= 0f && c2 >= 0f && c3 >= 0f;
        }

        private static float Len(Vec2 v) => MathF.Sqrt(v.x * v.x + v.y * v.y);

        private static float MinAngleQuality(Vec2 a, Vec2 b, Vec2 c)
        {
            float ab = Len(b - a), bc = Len(c - b), ca = Len(a - c);
            float area2 = Math.Abs((b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x));
            float longest = Math.Max(ab, Math.Max(bc, ca));
            return longest > 0f ? area2 / (longest * longest) : 0f;
        }
    }
}

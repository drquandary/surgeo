using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Soft body to soft body contact, one way: the particles of this body collide with the surface triangles of other
    /// soft bodies (the others are not pushed back). For a <see cref="LayeredTissueBody"/> the surface is every face it
    /// can draw (skin, the walls of every incision, the outer rim and the bottom), so a body passing through a wound
    /// meets the wound walls; for any other body it is the state's surface. Only the triangles whose bounds touch this
    /// body's bounds (plus a margin) and come within <see cref="Reach"/> of one of its particles are added, as two sided
    /// triangle shapes of a small thickness, every step.
    /// <see cref="StaticSurfaces"/> adds the triangles of static meshes near the body the same way (the anatomy the
    /// body lies on and is taken out past: it rests on them instead of falling through).
    /// Use: the appendix taken out through the abdominal wall (it slides past the wound walls instead of through them).
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(SoftBodyObject))]
    [AddComponentMenu("Surgeo/Soft Body Surface Contact")]
    public sealed class SoftBodySurfaceContact : MonoBehaviour, ISoftBodyShapeProvider
    {
        [Tooltip("Bodies whose surfaces this body collides with.")]
        public SoftBodyObject[] Others = Array.Empty<SoftBodyObject>();
        /// <summary>A static surface: a readable mesh asset and the transform it sits at (it does not move).</summary>
        [Serializable]
        public struct StaticSurface
        {
            public Mesh Mesh;
            public Transform Transform;
            [Tooltip("One sided: the mesh is a closed surface or a lining whose triangles' winding faces out (Flip: in); a particle that got behind a triangle, straight behind it and at most StaticBackReach deep, is pushed out to the front (two sided triangles push it on through).")]
            public bool OneSided;
            public bool Flip;
            [Tooltip("How deep (world metres) behind a one sided triangle of this mesh a particle is still pushed out (0: StaticBackReach); less than the organ is thick, or a particle beside a thin organ would be pushed through it.")]
            public float BackReach;
            /// <summary>
            /// When set, each triangle's front on its own (one sided triangles only): called with its centre and unit
            /// winding normal (world), it returns 1 (the front is along the normal), -1 (against it) or 0 (two sided).
            /// For a surface with no one winding (a lining made of an inner and an outer sheet).
            /// </summary>
            [NonSerialized] public Func<Vector3, Vector3, int> Front;
            /// <summary>
            /// When set, each one sided triangle's back reach on its own (world metres; 0: two sided), called with its
            /// centre and its front (unit, world): less than the organ is thick behind it there (at a thin edge a particle
            /// on the far side lies within the reach of the near side's triangles and would be pushed through).
            /// </summary>
            [NonSerialized] public Func<Vector3, Vector3, float> ReachAt;
        }

        [Tooltip("Static surfaces (they do not move) whose triangles this body collides with, two sided: own mesh assets, not the drawn meshes (static batching replaces a static part's drawn mesh with a combined one in a build).")]
        public StaticSurface[] StaticSurfaces = Array.Empty<StaticSurface>();
        [Tooltip("Thickness of the other bodies' surface triangles (world metres).")]
        public float Thickness = 0.001f;
        [Tooltip("Thickness of the static surfaces' triangles (world metres): thick enough that a particle cannot cross one within a substep.")]
        public float StaticThickness = 0.002f;

        /// <summary>What a static surface's Front returns for a triangle the contact leaves out (a face against another organ).</summary>
        public const int DropTriangle = int.MinValue;
        [Tooltip("The static meshes are coarsened for the contact by clustering their vertices in cells of this size (world metres; 0: as they are).")]
        public float StaticCluster = 0.003f;
        [Tooltip("How deep (world metres) behind a one sided static triangle a particle is still pushed out to its front.")]
        public float StaticBackReach = 0.008f;
        [Tooltip("Friction of the contact (low: the tissue slides along the other tissue).")]
        public float Friction = 0.1f;
        [Tooltip("Extra margin (world metres) round this body's bounds when picking triangles.")]
        public float Margin = 0.01f;
        [Tooltip("Only triangles within this distance (world metres) of a particle of this body, plus the farthest a particle travels in one step, are added (cells of that size).")]
        public float Reach = 0.004f;
        [Tooltip("At most this many triangles per step (the nearest to this body's centre).")]
        public int MaxTriangles = 4096;
        [Tooltip("Only particles at least this far (world metres) from their rest position look for triangles (0: all). A body resting where it was built needs no contact; one that moves (lifted, fallen, carried) does.")]
        public float ActiveDistance = 0f;
        /// <summary>
        /// When set, ActiveDistance holds back only these particles (those that lay inside the static anatomy as built:
        /// where the body is joined to an organ); the others look for triangles always (a pushed organ moved onto a body
        /// at rest went into it while no particle of the body had moved).
        /// </summary>
        [NonSerialized] public bool[] Joined;

        /// <summary>Triangles added at the last step.</summary>
        public int LastTriangleCount { get; private set; }

        private Matrix4x4 _lastWorldToSim = Matrix4x4.identity;
        private float _lastSimToWorldScale = 1f;

        /// <summary>
        /// Distance (world metres) from a world point to the nearest triangle added at the last step (diagnostics);
        /// float.MaxValue when none was added.
        /// </summary>
        public float NearestTriangleDistance(Vector3 worldPoint)
        {
            int count = Math.Min(LastTriangleCount, _candidates.Count);
            if (count == 0) return float.MaxValue;
            Vec3 p = CoreConvert.ToVec3(_lastWorldToSim.MultiplyPoint3x4(worldPoint));
            float best = float.MaxValue;
            for (int i = 0; i < count; i++)
            {
                var t = _candidates[i];
                Vec3 q = MathUtil.ClosestPointOnTriangle(p, t.a, t.b, t.c, out _);
                best = Math.Min(best, Vec3.Distance(p, q));
            }
            return best * _lastSimToWorldScale;
        }

        public bool ProvidesShapes => isActiveAndEnabled && ((Others != null && Others.Length > 0) || (StaticSurfaces != null && StaticSurfaces.Length > 0));

        /// <summary>Static triangles found at the first step (world space).</summary>
        public int StaticTriangleCount => _staticA != null ? _staticCount : 0;

        [Tooltip("Log the static triangles every time they are made again.")]
        public bool LogStatic = true;

        /// <summary>
        /// Replaces the static surfaces; their triangles are made again at the next step (the meshes as they are then: a
        /// mesh a blend moves is read again each time this is called).
        /// </summary>
        public void SetStatic(StaticSurface[] surfaces) => SetStatic(surfaces, default);

        /// <summary>The static surfaces, only their triangles in the region (world; size zero: all of them).</summary>
        public void SetStatic(StaticSurface[] surfaces, Bounds region)
        {
            StaticSurfaces = surfaces ?? Array.Empty<StaticSurface>();
            StaticRegion = region;
            _staticDirty = true;
        }

        [Tooltip("Only the static triangles in this region (world) are kept (size zero: all).")]
        public Bounds StaticRegion;

        private SoftBodyObject _body;
        private readonly Dictionary<int, Topology> _topologies = new Dictionary<int, Topology>();
        private readonly List<int> _scratchSub = new List<int>(4096);
        private readonly List<(float d, Vec3 a, Vec3 b, Vec3 c, Vec3 n, float r)> _candidates = new List<(float, Vec3, Vec3, Vec3, Vec3, float)>(1024);
        private readonly HashSet<long> _cells = new HashSet<long>();
        // Static triangles in world space and a grid of them (cells of StaticCell, each triangle in every cell its
        // bounds grown by Reach touch).
        private const float StaticCell = 0.01f;
        private Vector3[] _staticA, _staticB, _staticC, _staticN;
        private float[] _staticR;
        // The static triangles in use (the arrays are kept and grown) and whether they are to be made again.
        private int _staticCount;
        private bool _staticDirty = true;
        // The grid is made with this much room round each triangle and kept while the same triangles moved less than
        // that since it was made (a pushed organ moves its triangles a little every frame; the grid then holds every
        // triangle in every cell it reaches, and the pick below tests the triangles where they are now).
        private const float GridSlack = 0.003f;
        private long[] _staticKey = new long[0], _gridKey = new long[0];
        private Vector3[] _gridA = new Vector3[0], _gridB = new Vector3[0], _gridC = new Vector3[0];
        private int _gridCount = -1;
        private readonly int[] _builds = new int[4];
        private int _freshReads;
        private readonly int[] _freshWhy = new int[5];
        private bool _cappedLogged;
        private int[] _staticStamp;
        private int _stamp;
        private readonly Dictionary<long, List<int>> _staticGrid = new Dictionary<long, List<int>>();
        private readonly HashSet<long> _staticCells = new HashSet<long>();

        private sealed class Topology
        {
            public int Version = int.MinValue;
            public SoftBodyState State;
            public readonly List<int> Triangles = new List<int>(8192);
        }

        private void OnEnable()
        {
            _body = GetComponent<SoftBodyObject>();
            if (_body != null && !_body.ShapeProviders.Contains(this)) _body.ShapeProviders.Add(this);
        }

        private void OnDisable()
        {
            if (_body != null) _body.ShapeProviders.Remove(this);
        }

        public void AppendShapes(SoftBodyObject body, List<CollisionShape> shapes, List<Collider> sources)
        {
            LastTriangleCount = 0;
            if (body == null || body.State == null) return;
            Bounds own = body.WorldBounds;
            own.Expand(2f * Margin);
            Matrix4x4 worldToSim = body.WorldToSim;
            _lastWorldToSim = worldToSim;
            _lastSimToWorldScale = body.SimToWorldScale;
            float thickness = Thickness * body.WorldToSimScale;
            Vector3 centre = own.center;
            _candidates.Clear();
            // Cells (size Reach plus the farthest a particle of this body travels in one step) that hold a particle of
            // this body: a triangle is kept only when its bounds, grown by that size, touch one of them, so the solver
            // sees the few triangles near the body, not all in its bounds, and a fast particle still meets the triangle
            // it reaches within the step.
            float travel = 0f;
            {
                Vec3[] vel = body.State.Velocities;
                float fastest2 = 0f;
                if (vel != null) for (int i = 0; i < body.State.ParticleCount && i < vel.Length; i++) fastest2 = Math.Max(fastest2, vel[i].LengthSq);
                travel = Mathf.Sqrt(fastest2) * body.SimToWorldScale * Time.fixedDeltaTime;
            }
            float cell = Mathf.Max(0.001f, Reach + Mathf.Min(travel, 0.05f));
            float inv = 1f / cell;
            bool statics = StaticSurfaces != null && StaticSurfaces.Length > 0;
            long cost = FrameCost.Begin();
            if (statics && (_staticA == null || _staticDirty)) BuildStatic();
            FrameCost.End("Surface contact: static build", cost);
            cost = FrameCost.Begin();
            _cells.Clear();
            _staticCells.Clear();
            {
                Vec3[] own3 = body.State.Positions;
                Vec3[] rest = body.State.RestPositions;
                Matrix4x4 simToWorld = body.SimToWorld;
                const float invStatic = 1f / StaticCell;
                float active = ActiveDistance * body.WorldToSimScale;
                float active2 = active * active;
                for (int i = 0; i < body.State.ParticleCount; i++)
                {
                    if (active > 0f && rest != null && i < rest.Length && (Joined == null || (i < Joined.Length && Joined[i])) && (own3[i] - rest[i]).LengthSq < active2) continue;
                    Vector3 w = simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(own3[i]));
                    _cells.Add(Key(Mathf.FloorToInt(w.x * inv), Mathf.FloorToInt(w.y * inv), Mathf.FloorToInt(w.z * inv)));
                    if (statics) _staticCells.Add(Key(Mathf.FloorToInt(w.x * invStatic), Mathf.FloorToInt(w.y * invStatic), Mathf.FloorToInt(w.z * invStatic)));
                }
            }
            FrameCost.End("Surface contact: particle cells", cost);
            cost = FrameCost.Begin();
            if (statics && _staticCount > 0)
            {
                _stamp++;
                foreach (long key in _staticCells)
                {
                    if (!_staticGrid.TryGetValue(key, out List<int> list)) continue;
                    for (int k = 0; k < list.Count; k++)
                    {
                        int t = list[k];
                        if (_staticStamp[t] == _stamp) continue;
                        _staticStamp[t] = _stamp;
                        Vector3 a = _staticA[t], b = _staticB[t], c = _staticC[t];
                        Vector3 min = Vector3.Min(a, Vector3.Min(b, c)), max = Vector3.Max(a, Vector3.Max(b, c));
                        // A one sided triangle also reaches the particles up to StaticBackReach behind it.
                        Vector3 fn = _staticN[t];
                        float near = fn.sqrMagnitude > 0f ? Mathf.Max(cell, _staticR[t]) : cell;
                        if (!NearParticles(min - Vector3.one * near, max + Vector3.one * near, inv)) continue;
                        float d = (((a + b + c) * (1f / 3f)) - centre).sqrMagnitude;
                        Vec3 nSim = fn.sqrMagnitude > 0f ? CoreConvert.ToVec3(worldToSim.MultiplyVector(fn)).Normalized : Vec3.Zero;
                        _candidates.Add((d, CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(a)), CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(b)), CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(c)), nSim, _staticR[t]));
                    }
                }
            }
            FrameCost.End("Surface contact: static pick", cost);
            cost = FrameCost.Begin();
            int staticCount = _candidates.Count;
            foreach (SoftBodyObject other in Others ?? Array.Empty<SoftBodyObject>())
            {
                if (other == null || other == body || other.State == null) continue;
                List<int> tris = TrianglesOf(other);
                if (tris == null) continue;
                Vec3[] pos = other.State.Positions;
                int n = other.State.ParticleCount;
                Matrix4x4 otherToWorld = other.SimToWorld;
                // This body's grown bounds in the other body's simulation space: most of its triangles are far away and
                // are rejected there, before any transform.
                Matrix4x4 worldToOther = other.WorldToSim;
                Vector3 olo = Vector3.positiveInfinity, ohi = Vector3.negativeInfinity;
                for (int k = 0; k < 8; k++)
                {
                    Vector3 c = worldToOther.MultiplyPoint3x4(new Vector3((k & 1) == 0 ? own.min.x : own.max.x, (k & 2) == 0 ? own.min.y : own.max.y, (k & 4) == 0 ? own.min.z : own.max.z));
                    olo = Vector3.Min(olo, c); ohi = Vector3.Max(ohi, c);
                }
                for (int k = 0; k + 2 < tris.Count; k += 3)
                {
                    int ia = tris[k], ib = tris[k + 1], ic = tris[k + 2];
                    if (ia >= n || ib >= n || ic >= n) continue;
                    Vec3 pa = pos[ia], pb = pos[ib], pc = pos[ic];
                    if (Math.Max(pa.x, Math.Max(pb.x, pc.x)) < olo.x || Math.Min(pa.x, Math.Min(pb.x, pc.x)) > ohi.x ||
                        Math.Max(pa.y, Math.Max(pb.y, pc.y)) < olo.y || Math.Min(pa.y, Math.Min(pb.y, pc.y)) > ohi.y ||
                        Math.Max(pa.z, Math.Max(pb.z, pc.z)) < olo.z || Math.Min(pa.z, Math.Min(pb.z, pc.z)) > ohi.z) continue;
                    Vector3 a = otherToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[ia]));
                    Vector3 b = otherToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[ib]));
                    Vector3 c = otherToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[ic]));
                    Vector3 min = Vector3.Min(a, Vector3.Min(b, c)), max = Vector3.Max(a, Vector3.Max(b, c));
                    if (max.x < own.min.x || min.x > own.max.x || max.y < own.min.y || min.y > own.max.y || max.z < own.min.z || min.z > own.max.z) continue;
                    if (!NearParticles(min - Vector3.one * cell, max + Vector3.one * cell, inv)) continue;
                    float d = (((a + b + c) * (1f / 3f)) - centre).sqrMagnitude;
                    _candidates.Add((d, CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(a)), CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(b)), CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(c)), Vec3.Zero, 0f));
                }
            }
            // Static triangles carry a negative d while sorting so a cap never drops them before the moving ones.
            if (_candidates.Count > MaxTriangles)
            {
                if (!_cappedLogged) { _cappedLogged = true; Debug.LogWarning("Surgeo: " + name + ": " + _candidates.Count + " triangles near it, more than the " + MaxTriangles + " a step takes: the farthest from its centre are left out."); }
                for (int i = 0; i < staticCount; i++) { var t = _candidates[i]; t.d = -1f / (1f + t.d); _candidates[i] = t; }
                _candidates.Sort((x, y) => x.d.CompareTo(y.d));
                staticCount = 0;
                for (int i = 0; i < _candidates.Count; i++) if (_candidates[i].d < 0f) staticCount++;
            }
            int count = Math.Min(_candidates.Count, Math.Max(0, MaxTriangles));
            int id = GetInstanceID();
            float staticThickness = StaticThickness * body.WorldToSimScale;
            for (int i = 0; i < count; i++)
            {
                var t = _candidates[i];
                if (i < staticCount && t.n.LengthSq > 0.5f) shapes.Add(CollisionShape.TriangleFront(t.a, t.b, t.c, t.n, staticThickness * 0.5f, t.r * body.WorldToSimScale, Friction, id));
                else shapes.Add(CollisionShape.Triangle(t.a, t.b, t.c, i < staticCount ? staticThickness : thickness, Friction, id));
                sources.Add(null);
            }
            LastTriangleCount = count;
            FrameCost.End("Surface contact: other bodies and shapes", cost);
        }

        /// <summary>
        /// For each static mesh, the triangles near the region (3 cm round it) with each one's front and back reach (the
        /// callbacks are asked once), and the vertices they use: found again only when the region leaves that or the
        /// mesh changes its triangles; each build then reads the mesh's vertices and moves only those (a drawn organ the
        /// shafts push changes shape every frame).
        /// </summary>
        private sealed class StaticCache
        {
            public Bounds Region;
            public int IndexCount = -1;
            public int[] Tris = new int[0];
            public float[] Side = new float[0];
            public float[] Reach = new float[0];
            public int[] Verts = new int[0];
            public Transform Transform;
            public Matrix4x4 Matrix;
        }

        // By transform and vertex count, not by mesh: a pushed or blended organ is drawn with a working copy of its mesh
        // (same vertices and triangles), and keyed by mesh every swap read the surface afresh (162 of 500 builds, run p9).
        private readonly Dictionary<(Transform, int), StaticCache> _staticCache = new Dictionary<(Transform, int), StaticCache>();
        private Vector3[] _staticWorld = new Vector3[0];

        /// <summary>The static meshes changed shape (a push): the triangles are read again at the next step.</summary>
        public void MarkStaticDirty() => _staticDirty = true;

        /// <summary>World triangles of the static surfaces in the region and their grid (made again after SetStatic or MarkStaticDirty).</summary>
        private void BuildStatic()
        {
            _staticDirty = false;
            _staticCount = 0;
            if (_staticA == null) { _staticA = new Vector3[256]; _staticB = new Vector3[256]; _staticC = new Vector3[256]; _staticN = new Vector3[256]; _staticR = new float[256]; _staticKey = new long[256]; }
            int surfaceIndex = -1;
            bool region = StaticRegion.size.sqrMagnitude > 0f;
            Vector3 rlo = StaticRegion.min, rhi = StaticRegion.max;
            foreach (StaticSurface f in StaticSurfaces)
            {
                surfaceIndex++;
                Mesh m = f.Mesh;
                if (m == null || f.Transform == null) continue;
                if (!m.isReadable) { Debug.LogWarning("Surgeo: " + name + ": static surface '" + m.name + "' is not readable; left out."); continue; }
                Matrix4x4 toWorld = f.Transform.localToWorldMatrix;
                int indexCount = 0;
                for (int sm = 0; sm < m.subMeshCount; sm++) indexCount += (int)m.GetIndexCount(sm);
                long readCost = FrameCost.Begin();
                List<Vector3> local = VerticesThisFrame(m);
                FrameCost.End("Surface contact: static vertex reads", readCost);
                int nv = local.Count;
                if (_staticWorld.Length < nv) _staticWorld = new Vector3[nv + nv / 4];
                _staticCache.TryGetValue((f.Transform, nv), out StaticCache cache);
                bool fresh = cache == null || cache.IndexCount != indexCount || cache.Transform != f.Transform || cache.Matrix != toWorld ||
                             (region && (!cache.Region.Contains(rlo) || !cache.Region.Contains(rhi)));
                if (fresh)
                {
                    _freshReads++;
                    _freshWhy[cache == null ? 0 : cache.IndexCount != indexCount ? 1 : cache.Transform != f.Transform ? 2 : cache.Matrix != toWorld ? 3 : 4]++;
                    long freshCost = FrameCost.Begin();
                    cache = new StaticCache { IndexCount = indexCount, Transform = f.Transform, Matrix = toWorld };
                    cache.Region = StaticRegion;
                    cache.Region.Expand(2f * 0.03f);
                    Vector3 clo = cache.Region.min, chi = cache.Region.max;
                    for (int i = 0; i < nv; i++) _staticWorld[i] = toWorld.MultiplyPoint3x4(local[i]);
                    int[] t = m.triangles;
                    var tris = new List<int>(); var side = new List<float>(); var rch = new List<float>(); var used = new HashSet<int>();
                    // The mesh coarsened for the contact: its vertices clustered in StaticCluster cells (each cluster one
                    // of its own vertices), the triangles that keep three clusters, once each. The organs are drawn
                    // with 1 to 2 mm triangles; near the gall bladder 4,000 of them filled the step's cap and the
                    // triangles left out let it into the liver (c33).
                    var clusterOf = new Dictionary<long, int>();
                    var seen = new HashSet<(int, int, int)>();
                    float cinv = StaticCluster > 0f ? 1f / StaticCluster : 0f;
                    int Cluster(int v)
                    {
                        if (cinv <= 0f) return v;
                        Vector3 w = _staticWorld[v];
                        long key = Key(Mathf.FloorToInt(w.x * cinv), Mathf.FloorToInt(w.y * cinv), Mathf.FloorToInt(w.z * cinv));
                        if (!clusterOf.TryGetValue(key, out int r)) clusterOf[key] = r = v;
                        return r;
                    }
                    for (int k = 0; k + 2 < t.Length; k += 3)
                    {
                        int ia = t[k], ib = t[k + 1], ic = t[k + 2];
                        if (ia >= nv || ib >= nv || ic >= nv) continue;
                        if (region)
                        {
                            Vector3 qa = _staticWorld[ia], qb = _staticWorld[ib], qc = _staticWorld[ic];
                            Vector3 lo = Vector3.Min(qa, Vector3.Min(qb, qc)), hi = Vector3.Max(qa, Vector3.Max(qb, qc));
                            if (hi.x < clo.x || lo.x > chi.x || hi.y < clo.y || lo.y > chi.y || hi.z < clo.z || lo.z > chi.z) continue;
                        }
                        ia = Cluster(ia); ib = Cluster(ib); ic = Cluster(ic);
                        if (ia == ib || ib == ic || ia == ic) continue;
                        int m0 = Mathf.Min(ia, Mathf.Min(ib, ic)), m2 = Mathf.Max(ia, Mathf.Max(ib, ic)), m1 = ia + ib + ic - m0 - m2;
                        if (!seen.Add((m0, m1, m2))) continue;
                        Vector3 pa = _staticWorld[ia], pb = _staticWorld[ib], pc = _staticWorld[ic];
                        float sd = 0f, r = 0f;
                        if (f.OneSided)
                        {
                            Vector3 fn = Vector3.Cross(pb - pa, pc - pa);
                            if (fn.sqrMagnitude > 1e-20f)
                            {
                                // Not normalized: Unity's normalized is zero under 1e-5, every triangle under 5 square mm (the
                                // lining field's fronts at the cystic artery were zero so, p24).
                                fn /= fn.magnitude;
                                sd = f.Flip ? -1f : 1f;
                                if (f.Front != null)
                                {
                                    int fr = f.Front((pa + pb + pc) * (1f / 3f), fn * sd);
                                    // A face against another organ (between two liver segments) is no boundary: left out.
                                    if (fr == DropTriangle) continue;
                                    sd *= fr;
                                }
                                if (sd != 0f)
                                {
                                    r = f.BackReach > 0f ? f.BackReach : StaticBackReach;
                                    if (f.ReachAt != null) r = Mathf.Min(r, f.ReachAt((pa + pb + pc) * (1f / 3f), fn * sd));
                                    if (r <= 0f) { sd = 0f; r = 0f; }
                                }
                            }
                        }
                        tris.Add(ia); tris.Add(ib); tris.Add(ic); side.Add(sd); rch.Add(r);
                        used.Add(ia); used.Add(ib); used.Add(ic);
                    }
                    cache.Tris = tris.ToArray(); cache.Side = side.ToArray(); cache.Reach = rch.ToArray();
                    cache.Verts = new int[used.Count];
                    used.CopyTo(cache.Verts);
                    _staticCache[(f.Transform, nv)] = cache;
                    FrameCost.End("Surface contact: static surfaces read afresh", freshCost);
                }
                else
                {
                    foreach (int i in cache.Verts) if (i < nv) _staticWorld[i] = toWorld.MultiplyPoint3x4(local[i]);
                }
                for (int k = 0, j = 0; k + 2 < cache.Tris.Length; k += 3, j++)
                {
                    int ia = cache.Tris[k], ib = cache.Tris[k + 1], ic = cache.Tris[k + 2];
                    if (ia >= nv || ib >= nv || ic >= nv) continue;
                    Vector3 pa = _staticWorld[ia], pb = _staticWorld[ib], pc = _staticWorld[ic];
                    // Every triangle the cache kept (those in the region and 3 cm round it when it was read): the same
                    // triangles from build to build while the organs are pushed, so the grid can be kept (left to the
                    // region alone, triangles crossing its edge changed the set in 182 of 500 builds, run p9).
                    Vector3 fn = Vector3.zero;
                    if (cache.Side[j] != 0f)
                    {
                        fn = Vector3.Cross(pb - pa, pc - pa);
                        fn = fn.sqrMagnitude > 1e-20f ? fn / fn.magnitude * cache.Side[j] : Vector3.zero;
                    }
                    int at = _staticCount++;
                    if (at >= _staticA.Length)
                    {
                        int grown = _staticA.Length * 2;
                        Array.Resize(ref _staticA, grown); Array.Resize(ref _staticB, grown); Array.Resize(ref _staticC, grown);
                        Array.Resize(ref _staticN, grown); Array.Resize(ref _staticR, grown); Array.Resize(ref _staticKey, grown);
                    }
                    _staticA[at] = pa; _staticB[at] = pb; _staticC[at] = pc; _staticN[at] = fn;
                    _staticR[at] = fn.sqrMagnitude > 0f ? cache.Reach[j] : 0f;
                    // Which triangle of which surface (and the surface's cache), to know the grid's triangles are the same.
                    _staticKey[at] = ((long)surfaceIndex << 40) ^ ((long)cache.GetHashCode() << 24) ^ j;
                }
            }
            if (_staticStamp == null || _staticStamp.Length < _staticCount) _staticStamp = new int[_staticCount + _staticCount / 4];
            long gridCost = FrameCost.Begin();
            bool keep = _gridCount == _staticCount;
            int why = keep ? 0 : 1;
            const float slack2 = GridSlack * GridSlack;
            _gridMoved.Clear();
            for (int t = 0; keep && t < _staticCount; t++)
            {
                if (_gridKey[t] != _staticKey[t]) { keep = false; why = 2; break; }
                if ((_staticA[t] - _gridA[t]).sqrMagnitude > slack2 || (_staticB[t] - _gridB[t]).sqrMagnitude > slack2 || (_staticC[t] - _gridC[t]).sqrMagnitude > slack2) _gridMoved.Add(t);
            }
            // The same triangles, some moved farther than the slack (the pushed ones): only those are put in their cells again.
            if (keep && _gridMoved.Count > 0)
            {
                why = 3;
                if (_gridMoved.Count <= _staticCount / 4)
                {
                    foreach (int t in _gridMoved)
                    {
                        GridCells(t, _gridA[t], _gridB[t], _gridC[t], false);
                        _gridA[t] = _staticA[t]; _gridB[t] = _staticB[t]; _gridC[t] = _staticC[t];
                        GridCells(t, _gridA[t], _gridB[t], _gridC[t], true);
                    }
                }
                else keep = false;
            }
            _builds[why]++;
            if (_builds[0] + _builds[1] + _builds[2] + _builds[3] == 500)
            {
                Debug.Log("Surgeo: " + name + ": static contact, 500 builds of " + _staticCount + " triangles: grid kept " + _builds[0] + ", made again for another count " + _builds[1] + ", other triangles " + _builds[2] + ", moved over " + (GridSlack * 1000f).ToString("0") + " mm " + _builds[3] + "; surfaces read afresh " + _freshReads + " (new " + _freshWhy[0] + ", other triangles " + _freshWhy[1] + ", other transform " + _freshWhy[2] + ", moved transform " + _freshWhy[3] + ", out of the region " + _freshWhy[4] + "; " + StaticSurfaces.Length + " surfaces).");
                _builds[0] = _builds[1] = _builds[2] = _builds[3] = 0; _freshReads = 0; Array.Clear(_freshWhy, 0, 5);
            }
            if (keep) { FrameCost.End("Surface contact: static grid", gridCost); return; }
            if (_gridKey.Length < _staticCount)
            {
                int size = _staticCount + _staticCount / 4;
                _gridKey = new long[size]; _gridA = new Vector3[size]; _gridB = new Vector3[size]; _gridC = new Vector3[size];
            }
            Array.Copy(_staticKey, _gridKey, _staticCount);
            Array.Copy(_staticA, _gridA, _staticCount); Array.Copy(_staticB, _gridB, _staticCount); Array.Copy(_staticC, _gridC, _staticCount);
            _gridCount = _staticCount;
            // The cells' lists are kept and emptied (the triangles are read again often while the shafts push the organs).
            foreach (List<int> list in _staticGrid.Values) list.Clear();
            for (int t = 0; t < _staticCount; t++) GridCells(t, _staticA[t], _staticB[t], _staticC[t], true);
            FrameCost.End("Surface contact: static grid", gridCost);
            if (LogStatic) Debug.Log("Surgeo: " + name + ": " + _staticCount + " static triangles from " + StaticSurfaces.Length + " parts to collide with.");
        }

        private readonly List<int> _gridMoved = new List<int>(1024);

        /// <summary>Triangle t (corners a, b, c) put in, or taken out of, every grid cell its bounds grown by its reach and the slack touch.</summary>
        private void GridCells(int t, Vector3 a, Vector3 b, Vector3 c, bool add)
        {
            const float inv = 1f / StaticCell;
            float g = Mathf.Max(Mathf.Max(0.001f, Reach), _staticR[t]) + GridSlack;
            Vector3 min = Vector3.Min(a, Vector3.Min(b, c)) - Vector3.one * g;
            Vector3 max = Vector3.Max(a, Vector3.Max(b, c)) + Vector3.one * g;
            int x0 = Mathf.FloorToInt(min.x * inv), x1 = Mathf.FloorToInt(max.x * inv);
            int y0 = Mathf.FloorToInt(min.y * inv), y1 = Mathf.FloorToInt(max.y * inv);
            int z0 = Mathf.FloorToInt(min.z * inv), z1 = Mathf.FloorToInt(max.z * inv);
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                    {
                        long key = Key(x, y, z);
                        if (add)
                        {
                            if (!_staticGrid.TryGetValue(key, out List<int> list)) _staticGrid[key] = list = new List<int>(8);
                            list.Add(t);
                        }
                        else if (_staticGrid.TryGetValue(key, out List<int> list)) list.Remove(t);
                    }
        }

        // A static mesh's vertices read once a frame for every body that collides with it (the meshes change only when
        // drawn shapes are written, in LateUpdate, so every physics step of a frame reads the same vertices).
        private static readonly Dictionary<Mesh, (int frame, List<Vector3> verts)> s_vertices = new Dictionary<Mesh, (int, List<Vector3>)>();

        private static List<Vector3> VerticesThisFrame(Mesh m)
        {
            int frame = Time.frameCount;
            if (s_vertices.TryGetValue(m, out var had) && had.frame == frame) return had.verts;
            List<Vector3> verts = had.verts ?? new List<Vector3>(8192);
            m.GetVertices(verts);
            s_vertices[m] = (frame, verts);
            return verts;
        }

        private static long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        /// <summary>True when a cell in the box holds a particle of this body (a large box is accepted without the test).</summary>
        private bool NearParticles(Vector3 min, Vector3 max, float inv)
        {
            int x0 = Mathf.FloorToInt(min.x * inv), x1 = Mathf.FloorToInt(max.x * inv);
            int y0 = Mathf.FloorToInt(min.y * inv), y1 = Mathf.FloorToInt(max.y * inv);
            int z0 = Mathf.FloorToInt(min.z * inv), z1 = Mathf.FloorToInt(max.z * inv);
            if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > 512) return true;
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                        if (_cells.Contains(Key(x, y, z))) return true;
            return false;
        }

        /// <summary>The particle triangles of another body's surface, rebuilt when its topology changed.</summary>
        private List<int> TrianglesOf(SoftBodyObject other)
        {
            int key = other.GetInstanceID();
            if (!_topologies.TryGetValue(key, out Topology topo)) _topologies[key] = topo = new Topology();
            var layered = other.GetComponent<LayeredTissueBody>();
            if (layered != null && layered.Model != null)
            {
                LayeredTissueModel model = layered.Model;
                if (topo.Version != model.Version || !ReferenceEquals(topo.State, other.State))
                {
                    model.BuildRenderTopology(topo.Triangles, _scratchSub, null);
                    topo.Version = model.Version;
                    topo.State = other.State;
                }
                return topo.Triangles;
            }
            SoftBodyState s = other.State;
            if (s.Surface == null) return null;
            if (!ReferenceEquals(topo.State, s) || topo.Version != s.TopologyVersion)
            {
                topo.Triangles.Clear();
                int[] raw = s.Surface.RawTriangles;
                int slots = s.Surface.TriangleSlotCount;
                for (int t = 0; t < slots; t++)
                {
                    if (!s.Surface.IsAlive(t)) continue;
                    topo.Triangles.Add(raw[t * 3]); topo.Triangles.Add(raw[t * 3 + 1]); topo.Triangles.Add(raw[t * 3 + 2]);
                }
                topo.Version = s.TopologyVersion;
                topo.State = s;
            }
            return topo.Triangles;
        }
    }
}

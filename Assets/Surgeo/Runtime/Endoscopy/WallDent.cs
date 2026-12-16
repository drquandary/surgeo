using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Dents in static meshes of the abdominal wall where a needle or a trocar presses on it: before the point goes
    /// through, the whole wall (skin, muscle, the peritoneum inside) is pushed in round it (tenting); after, a small
    /// dent stays round the cannula. A dent pushes the vertices near its axis (within Radius of the line, and within
    /// Reach along it of the centre) along the axis by Depth times (1 - (r / Radius)^2)^2. The meshes keep their own
    /// shape otherwise: the dent works on a copy of whatever mesh the filter shows (a MeshBlend may change it; the
    /// copy is then made again), and only the vertices round a dent and their normals are rewritten.
    /// It is the one writer of its meshes: another push on them (the lining giving way to a shaft, <see cref="OrganGive"/>)
    /// comes in through <see cref="Extra"/> and is added on top of the dents (two writers took turns copying the lining:
    /// 28 ms in a frame). It runs after OrganGive in a frame, so a push shows in the frame it is worked out.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Wall Dent")]
    [DefaultExecutionOrder(250)]
    public sealed partial class WallDent : MonoBehaviour
    {
        /// <summary>Another push on a target mesh, added after the dents (local positions of the mesh as built or blended).</summary>
        public interface IMeshPush
        {
            bool Pushes(MeshFilter f);
            void AddPush(MeshFilter f, Vector3[] baseLocal, Vector3[] v, List<int> touched, HashSet<int> touchedSet);
        }

        public List<MeshFilter> Targets = new List<MeshFilter>();
        [Tooltip("A dent deepens or comes back at most this fast (m/s; 0: at once). At once, the Veress needle's click let the wall's 13 mm tent go in one frame and the jump probe saw the lining jump 12.5 mm (run j4v).")]
        public float MaxDepthSpeed = 0.06f;
        [Tooltip("A dent widens or narrows at most this fast (m/s; with MaxDepthSpeed above 0). The click narrowed the needle's tent from 22 to 6 mm at once and the wall between jumped 11.6 mm (run j6v).")]
        public float MaxRadiusSpeed = 0.1f;
        [Tooltip("No vertex is drawn moving faster than this (m/s) off where it was drawn the frame before, all dents and the extra push together (0: at once). The lining's push from OrganGive came and went at once: it was drawn 3.6 mm off its place in one frame and stopped there (jump probe, run j18v, step 10, the hook near the lining).")]
        // 0.2 m/s with OrganGive's MaxGiveSpeed (the lining fell up to 16 mm behind a shaft at 0.08, run j25v, step 10).
        public float MaxVertexSpeed = 0.2f;
        [Tooltip("Nor does its speed change faster than this (m/s per s): it slows down to stop at its place.")]
        public float MaxVertexAccel = 1.5f;
        /// <summary>The other push on the targets (null none).</summary>
        public IMeshPush Extra;
        /// <summary>Goes up when a target's base mesh changes (a blend put another mesh or another shape on it).</summary>
        public int Version { get; private set; }

        /// <summary>The extra push on a target changed: that mesh is written again this frame (the others are not).</summary>
        public void MarkDirty(MeshFilter f) { if (f != null) _dirtyOne.Add(f); }

        /// <summary>
        /// A writer that keeps ONE working mesh on a target and writes new positions into it (StackedBlend, made only by the scene
        /// switch -surgeo-data-moves-embed 1) calls this after each write: Step sees only another mesh put on the filter, so a dent or
        /// push on that mesh went on being drawn over the shape its base had when the dent began (run N2: the lining drawn as it was
        /// before the gas, from the Veress needle on, for the whole run). The base's positions are taken again and the target is
        /// written again this frame (after this, in LateUpdate). True when a dent's work was on that mesh. Nothing else calls it.
        /// </summary>
        public bool BaseRewritten(MeshFilter f, Mesh m)
        {
            Work w = Find(f);
            if (w == null || m == null || w.Base != m) return false;
            if (!Rebase(w, m)) { f.sharedMesh = m; Forget(w); _easing.Remove(f); return true; }
            _dirtyOne.Add(f);
            return true;
        }

        /// <summary>The mesh a target shows without the dents and pushes (its base): what OrganGive works from.</summary>
        public Mesh BaseMesh(MeshFilter f)
        {
            Work w = Find(f);
            if (w != null) return f.sharedMesh == w.Copy || f.sharedMesh == w.Base ? w.Base : f.sharedMesh;
            return f != null ? f.sharedMesh : null;
        }

        struct Dent
        {
            public Vector3 Centre, Axis;
            public float Radius, Depth, Reach;
        }

        sealed class Work
        {
            public MeshFilter Filter;
            public Mesh Base, Copy;
            public Vector3[] BaseV, BaseN, V, N;
            public int[] Tris;
            public int[] AdjStart, Adj; // vertex to triangles
            public readonly List<int> Touched = new List<int>();
            public readonly HashSet<int> TouchedSet = new HashSet<int>();
            // The dents' moves, kept until the dents change (the extra push changes far more often).
            public readonly List<int> DentIndex = new List<int>();
            public readonly List<Vector3> DentMove = new List<Vector3>();
            public bool DentValid;
            // Each vertex's move off its base as drawn, and its speed, while it eases toward its place.
            public Vector3[] ShownOff, ShownVel;
            public readonly List<int> Moving = new List<int>();
            public readonly HashSet<int> MovingSet = new HashSet<int>();
            public bool Easing;
        }

        readonly HashSet<MeshFilter> _easing = new HashSet<MeshFilter>();
        readonly List<int> _ease = new List<int>();

        /// <summary>The vertices touched now or still on their way: drawn from where they were toward their place at no more than MaxVertexSpeed, their speed changing at no more than MaxVertexAccel.</summary>
        void EaseVertices(Work w, MeshFilter f)
        {
            w.Easing = false;
            int n = w.V.Length;
            if (w.ShownOff == null || w.ShownOff.Length != n) { w.ShownOff = new Vector3[n]; w.ShownVel = new Vector3[n]; w.Moving.Clear(); w.MovingSet.Clear(); }
            // The most a local length is stretched in the world (the largest axis of the transform, not its x scale alone:
            // limits set by the x scale alone are looser along a longer axis; suspected for the portal vein vertices
            // drawn with 3.4 mm jumps, twice what the limits allow, runs j22v and j23v, steps 10 and 12).
            float scale = Mathf.Max(1e-6f, MeshBlend.Stretch(f.transform));
            float dt = Mathf.Max(1e-4f, Time.deltaTime), vmax = MaxVertexSpeed / scale, amax = MaxVertexAccel > 0f ? MaxVertexAccel / scale : float.MaxValue;
            _ease.Clear();
            _ease.AddRange(w.Touched);
            foreach (int i in w.Moving) if (!w.TouchedSet.Contains(i)) _ease.Add(i);
            w.Moving.Clear();
            w.MovingSet.Clear();
            foreach (int i in _ease)
            {
                Vector3 want = w.V[i] - w.BaseV[i];
                Vector3 d = want - w.ShownOff[i];
                float dist = d.magnitude;
                Vector3 v0 = w.ShownVel[i];
                if (dist < 1e-9f && v0 == Vector3.zero)
                {
                    // At its place: kept on the list while off its base, so it eases back when the push goes.
                    if (w.ShownOff[i].sqrMagnitude > 0f && w.MovingSet.Add(i)) w.Moving.Add(i);
                    continue;
                }
                float speed = Mathf.Min(vmax, Mathf.Min(Mathf.Sqrt(2f * amax * dist), dist / dt));
                Vector3 vWant = dist > 1e-9f ? d * (speed / dist) : Vector3.zero;
                Vector3 dv = vWant - v0;
                float dvl = dv.magnitude, dvMax = amax * dt;
                Vector3 v = dvl > dvMax ? v0 + dv * (dvMax / dvl) : vWant;
                Vector3 move = v * dt;
                // Stopped at its place only when the speed that takes keeps within the change allowed, and the speed kept
                // is the one drawn (set to its place while the speed kept was the one asked for, a vertex went on next
                // frame at a speed it had not been drawn at: the left portal vein 3.3 mm, jump probe, run j24v, step 10).
                if (Vector3.Dot(move, d) > 0f && move.sqrMagnitude > dist * dist)
                {
                    Vector3 vd = d / dt;
                    if ((vd - v0).sqrMagnitude <= dvMax * dvMax) { move = d; v = vd; }
                }
                Vector3 off = w.ShownOff[i] + move;
                w.ShownOff[i] = off;
                w.ShownVel[i] = v;
                w.V[i] = w.BaseV[i] + off;
                if (w.TouchedSet.Add(i)) w.Touched.Add(i);
                if ((d - move).sqrMagnitude > 1e-14f || v.sqrMagnitude > 1e-12f) w.Easing = true;
                if ((off.sqrMagnitude > 0f || v.sqrMagnitude > 0f) && w.MovingSet.Add(i)) w.Moving.Add(i);
            }
            if (w.Easing) _easing.Add(f); else _easing.Remove(f);
        }

        // The dents as drawn (_dents) and as set (_want; they ease toward it at MaxDepthSpeed); a cleared dent comes back to
        // nothing before it goes.
        readonly Dictionary<int, Dent> _dents = new Dictionary<int, Dent>();
        readonly Dictionary<int, Dent> _want = new Dictionary<int, Dent>();
        readonly HashSet<int> _clearing = new HashSet<int>();
        readonly List<int> _ids = new List<int>();
        readonly List<Work> _work = new List<Work>();
        readonly HashSet<MeshFilter> _dirtyOne = new HashSet<MeshFilter>();
        bool _dirty;

        /// <summary>Sets (or moves) dent id: world centre on the wall, the axis it pushes along (world), radius, depth, reach (m).</summary>
        public void Set(int id, Vector3 centre, Vector3 axis, float radius, float depth, float reach = 0.035f)
        {
            var dent = new Dent { Centre = centre, Axis = axis.normalized, Radius = Mathf.Max(1e-4f, radius), Depth = depth, Reach = reach };
            _clearing.Remove(id);
            if (MaxDepthSpeed <= 0f || !Application.isPlaying) { _want.Remove(id); _dents[id] = dent; DentsChanged(); return; }
            _want[id] = dent;
            if (!_dents.ContainsKey(id)) { dent.Depth = 0f; _dents[id] = dent; DentsChanged(); }
        }

        public void Clear(int id)
        {
            if (MaxDepthSpeed > 0f && Application.isPlaying && _dents.TryGetValue(id, out Dent shown))
            {
                Dent to = _want.TryGetValue(id, out Dent w) ? w : shown;
                to.Depth = 0f;
                _want[id] = to;
                _clearing.Add(id);
                return;
            }
            _want.Remove(id);
            _clearing.Remove(id);
            if (_dents.Remove(id)) DentsChanged();
        }

        public void ClearAll() { _want.Clear(); _clearing.Clear(); if (_dents.Count > 0) { _dents.Clear(); DentsChanged(); } }

        /// <summary>The drawn dents toward the ones set: the depth at most MaxDepthSpeed, the radius at most MaxRadiusSpeed, the rest at once.</summary>
        void Ease(float dt)
        {
            if (_want.Count == 0) return;
            _ids.Clear();
            _ids.AddRange(_want.Keys);
            bool changed = false;
            foreach (int id in _ids)
            {
                Dent to = _want[id];
                Dent was = _dents.TryGetValue(id, out Dent d) ? d : to;
                Dent now = to;
                now.Depth = Mathf.MoveTowards(was.Depth, to.Depth, MaxDepthSpeed * dt);
                if (MaxRadiusSpeed > 0f) now.Radius = Mathf.MoveTowards(was.Radius, to.Radius, MaxRadiusSpeed * dt);
                if (now.Depth == to.Depth && now.Radius == to.Radius) _want.Remove(id);
                if (_clearing.Contains(id) && now.Depth == 0f) { _clearing.Remove(id); _want.Remove(id); _dents.Remove(id); changed = true; continue; }
                if (!was.Equals(now)) { _dents[id] = now; changed = true; }
            }
            if (changed) DentsChanged();
        }

        void DentsChanged()
        {
            _dirty = true;
            foreach (Work w in _work) w.DentValid = false;
        }

        public int Count => _dents.Count;

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                long cost = FrameCost.Begin();
                Ease(Time.deltaTime);
                Step();
                FrameCost.End("WallDent", cost);
            }
            finally { Surgeo.Runtime.FrameCost.End("Script WallDent LateUpdate", fcStart); }
        }

        void Step()
        {
            // A mesh blend may have put another mesh on a filter: work on that one.
            foreach (MeshFilter f in Targets)
            {
                if (f == null) continue;
                Work w = Find(f);
                if (w == null || f.sharedMesh == w.Copy || f.sharedMesh == w.Base) continue;
                // The same mesh in another shape (the blend's working copy as the wall rises): take its positions
                // and normals, keep the triangles, the adjacency and the dented copy. Another mesh: start again.
                if (!Rebase(w, f.sharedMesh)) Forget(w);
                _dirty = true;
            }
            // The meshes still easing toward their places are written again too.
            foreach (MeshFilter f in _easing) _dirtyOne.Add(f);
            if (_dirty)
            {
                _dirty = false;
                _dirtyOne.Clear();
                foreach (MeshFilter f in Targets) if (f != null) Apply(f);
                return;
            }
            if (_dirtyOne.Count == 0) return;
            _applying.Clear();
            _applying.AddRange(_dirtyOne);
            _dirtyOne.Clear();
            foreach (MeshFilter f in _applying) if (f != null && Targets.Contains(f)) Apply(f);
        }

        readonly List<MeshFilter> _applying = new List<MeshFilter>();

        Work Find(MeshFilter f)
        {
            foreach (Work w in _work) if (w.Filter == f) return w;
            return null;
        }

        bool Rebase(Work w, Mesh m)
        {
            if (m == null || !m.isReadable || m.vertexCount != w.BaseV.Length) return false;
            m.GetVertices(_scratchV);
            m.GetNormals(_scratchN);
            _scratchV.CopyTo(w.BaseV);
            if (w.BaseN != null && _scratchN.Count == w.BaseN.Length) _scratchN.CopyTo(w.BaseN);
            // Every vertex follows the new shape; the dents are put back on it by Apply.
            System.Array.Copy(w.BaseV, w.V, w.V.Length);
            if (w.BaseN != null && w.BaseN.Length == w.N.Length) System.Array.Copy(w.BaseN, w.N, w.N.Length);
            w.Touched.Clear();
            w.TouchedSet.Clear();
            w.DentValid = false;
            w.Base = m;
            Version++;
            w.Copy.SetVertices(w.V);
            MeshBlend.Wrote(w.Copy);
            if (w.BaseN != null) w.Copy.SetNormals(w.N);
            w.Copy.bounds = m.bounds;
            return true;
        }

        readonly List<Vector3> _scratchV = new List<Vector3>(), _scratchN = new List<Vector3>();

        void Forget(Work w)
        {
            if (w.Copy != null) Destroy(w.Copy);
            _work.Remove(w);
            Version++;
        }

        Work Prepare(MeshFilter f)
        {
            Work w = Find(f);
            if (w != null) return w;
            Mesh m = f.sharedMesh;
            if (m == null || !m.isReadable) return null;
            w = new Work { Filter = f, Base = m, BaseV = m.vertices, BaseN = m.normals, Tris = m.triangles };
            w.V = (Vector3[])w.BaseV.Clone();
            w.N = w.BaseN != null && w.BaseN.Length == w.BaseV.Length ? (Vector3[])w.BaseN.Clone() : new Vector3[w.BaseV.Length];
            int n = w.BaseV.Length;
            var count = new int[n + 1];
            foreach (int v in w.Tris) count[v + 1]++;
            for (int i = 0; i < n; i++) count[i + 1] += count[i];
            w.AdjStart = count;
            w.Adj = new int[w.Tris.Length];
            var fill = new int[n];
            for (int t = 0; t < w.Tris.Length; t++) { int v = w.Tris[t]; w.Adj[count[v] + fill[v]++] = t / 3; }
            w.Copy = Instantiate(m);
            w.Copy.name = m.name + " (dented)";
            w.Copy.MarkDynamic();
            _work.Add(w);
            return w;
        }

        void Apply(MeshFilter f)
        {
            Work w = Find(f);
            bool extra = Extra != null && Extra.Pushes(f);
            if (_dents.Count == 0 && !extra && (w == null || MaxVertexSpeed <= 0f || w.Moving.Count == 0))
            {
                if (w != null) { f.sharedMesh = w.Base; Forget(w); }
                _easing.Remove(f);
                return;
            }
            if (w == null) w = Prepare(f);
            if (w == null) return;
            // Back to the base where the last dents and pushes were.
            foreach (int i in w.Touched) { w.V[i] = w.BaseV[i]; w.N[i] = w.BaseN != null && i < w.BaseN.Length ? w.BaseN[i] : Vector3.zero; }
            w.Touched.Clear();
            w.TouchedSet.Clear();
            if (!w.DentValid) Dents(w, f);
            for (int k = 0; k < w.DentIndex.Count; k++)
            {
                int i = w.DentIndex[k];
                if (w.TouchedSet.Add(i)) w.Touched.Add(i);
                w.V[i] += w.DentMove[k];
            }
            if (extra) Extra.AddPush(f, w.BaseV, w.V, w.Touched, w.TouchedSet);
            if (MaxVertexSpeed > 0f && Application.isPlaying) EaseVertices(w, f);
            // Normals of the moved vertices from all their triangles.
            if (UseBurst) NormalsBurst(w);
            else foreach (int i in w.Touched)
            {
                Vector3 sum = Vector3.zero;
                for (int k = w.AdjStart[i]; k < w.AdjStart[i + 1]; k++)
                {
                    int t = w.Adj[k] * 3;
                    Vector3 a = w.V[w.Tris[t]], b = w.V[w.Tris[t + 1]], cc = w.V[w.Tris[t + 2]];
                    sum += Vector3.Cross(b - a, cc - a);
                }
                // Divided by its length, not normalized: Unity's normalized is zero under 1e-5, the summed cross products of
                // triangles of a few square mm (suspected to have left small-triangle vertices with no normal).
                if (sum.sqrMagnitude > 1e-20f) w.N[i] = sum / sum.magnitude;
            }
            w.Copy.SetVertices(w.V);
            w.Copy.SetNormals(w.N);
            MeshBlend.Wrote(w.Copy);
            f.sharedMesh = w.Copy;
        }

        /// <summary>The dents' moves of a target's base vertices (worked out again only when the dents change).</summary>
        void Dents(Work w, MeshFilter f)
        {
            w.DentIndex.Clear();
            w.DentMove.Clear();
            Matrix4x4 toLocal = f.transform.worldToLocalMatrix;
            if (UseBurst) { DentsBurst(w, toLocal); w.DentValid = true; return; }
            var at = new Dictionary<int, int>();
            foreach (Dent d in _dents.Values)
            {
                Vector3 c = toLocal.MultiplyPoint3x4(d.Centre);
                Vector3 axis = toLocal.MultiplyVector(d.Axis);
                float scale = axis.magnitude;
                if (scale < 1e-8f) continue;
                axis /= scale;
                float radius = d.Radius * scale, reach = d.Reach * scale, depth = d.Depth * scale;
                Vector3 push = axis * depth;
                for (int i = 0; i < w.BaseV.Length; i++)
                {
                    Vector3 rel = w.BaseV[i] - c;
                    float along = Vector3.Dot(rel, axis);
                    if (along > reach || along < -reach) continue;
                    float r2 = (rel - axis * along).sqrMagnitude;
                    if (r2 >= radius * radius) continue;
                    float q = 1f - r2 / (radius * radius);
                    if (at.TryGetValue(i, out int k)) w.DentMove[k] += push * (q * q);
                    else { at[i] = w.DentIndex.Count; w.DentIndex.Add(i); w.DentMove.Add(push * (q * q)); }
                }
            }
            w.DentValid = true;
        }

        [Tooltip("The dents' moves and the moved vertices' normals worked out in Burst (in C# the wall dents were 12 ms a frame, p29, step 6, with the checks off).")]
        public bool UseBurst = true;
        float4[] _dentBuf = new float4[0];
        int[] _idxBuf = new int[0], _touchBuf = new int[0];
        Vector3[] _moveBuf = new Vector3[0];

        /// <summary>Dents' moves of the base vertices in Burst: the same weights as the C# loop, summed over the dents (local).</summary>
        unsafe void DentsBurst(Work w, Matrix4x4 toLocal)
        {
            int nd = 0;
            if (_dentBuf.Length < 2 * _dents.Count) _dentBuf = new float4[2 * _dents.Count + 4];
            foreach (Dent d in _dents.Values)
            {
                Vector3 c = toLocal.MultiplyPoint3x4(d.Centre);
                Vector3 axis = toLocal.MultiplyVector(d.Axis);
                float scale = axis.magnitude;
                if (scale < 1e-8f) continue;
                axis /= scale;
                _dentBuf[2 * nd] = new float4(c.x, c.y, c.z, d.Radius * scale);
                _dentBuf[2 * nd + 1] = new float4(axis.x, axis.y, axis.z, d.Reach * scale);
                nd++;
            }
            if (nd == 0) return;
            var depth = new float[nd];
            int j = 0;
            foreach (Dent d in _dents.Values)
            {
                Vector3 axis = toLocal.MultiplyVector(d.Axis);
                float scale = axis.magnitude;
                if (scale < 1e-8f) continue;
                depth[j++] = d.Depth * scale;
            }
            int n = w.BaseV.Length;
            if (_idxBuf.Length < n) { _idxBuf = new int[n]; _moveBuf = new Vector3[n]; }
            int count = 0;
            fixed (Vector3* bv = w.BaseV)
            fixed (float4* dents = _dentBuf)
            fixed (float* dp = depth)
            fixed (int* idx = _idxBuf)
            fixed (Vector3* mv = _moveBuf)
            {
                var job = new DentJob { Base = (float3*)bv, N = n, Dents = dents, Depth = dp, Count = nd, Index = idx, Move = (float3*)mv, Out = &count };
                job.Run();
            }
            for (int k = 0; k < count; k++) { w.DentIndex.Add(_idxBuf[k]); w.DentMove.Add(_moveBuf[k]); }
        }

        [BurstCompile]
        unsafe struct DentJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public float3* Base, Move;
            [NativeDisableUnsafePtrRestriction] public float4* Dents;
            [NativeDisableUnsafePtrRestriction] public float* Depth;
            [NativeDisableUnsafePtrRestriction] public int* Index, Out;
            public int N, Count;

            public void Execute()
            {
                int o = 0;
                for (int i = 0; i < N; i++)
                {
                    float3 sum = 0f;
                    bool any = false;
                    for (int d = 0; d < Count; d++)
                    {
                        float4 cr = Dents[2 * d], ar = Dents[2 * d + 1];
                        float3 rel = Base[i] - cr.xyz, axis = ar.xyz;
                        float along = math.dot(rel, axis), reach = ar.w, radius = cr.w;
                        if (along > reach || along < -reach) continue;
                        float r2 = math.lengthsq(rel - axis * along);
                        if (r2 >= radius * radius) continue;
                        float q = 1f - r2 / (radius * radius);
                        sum += axis * Depth[d] * (q * q);
                        any = true;
                    }
                    if (!any) continue;
                    Index[o] = i;
                    Move[o] = sum;
                    o++;
                }
                *Out = o;
            }
        }

        /// <summary>The touched vertices' normals from all their triangles, in Burst (as the C# loop).</summary>
        unsafe void NormalsBurst(Work w)
        {
            int t = w.Touched.Count;
            if (t == 0) return;
            if (_touchBuf.Length < t) _touchBuf = new int[t + t / 4];
            w.Touched.CopyTo(0, _touchBuf, 0, t);
            fixed (Vector3* v = w.V)
            fixed (Vector3* nn = w.N)
            fixed (int* tris = w.Tris)
            fixed (int* adjStart = w.AdjStart)
            fixed (int* adj = w.Adj)
            fixed (int* touched = _touchBuf)
            {
                var job = new NormalJob { V = (float3*)v, N = (float3*)nn, Tris = tris, AdjStart = adjStart, Adj = adj, Touched = touched, Count = t };
                job.Run();
            }
        }

        [BurstCompile]
        unsafe struct NormalJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public float3* V, N;
            [NativeDisableUnsafePtrRestriction] public int* Tris, AdjStart, Adj, Touched;
            public int Count;

            public void Execute()
            {
                for (int k = 0; k < Count; k++)
                {
                    int i = Touched[k];
                    float3 sum = 0f;
                    for (int j = AdjStart[i]; j < AdjStart[i + 1]; j++)
                    {
                        int t = Adj[j] * 3;
                        float3 a = V[Tris[t]], b = V[Tris[t + 1]], c = V[Tris[t + 2]];
                        sum += math.cross(b - a, c - a);
                    }
                    float l2 = math.lengthsq(sum);
                    if (l2 > 1e-20f) N[i] = sum / math.sqrt(l2);
                }
            }
        }

        void OnDestroy()
        {
            foreach (Work w in _work) if (w.Copy != null) Destroy(w.Copy);
            _work.Clear();
        }
    }
}

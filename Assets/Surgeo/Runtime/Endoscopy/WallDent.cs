using System.Collections.Generic;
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
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Wall Dent")]
    public sealed class WallDent : MonoBehaviour
    {
        public List<MeshFilter> Targets = new List<MeshFilter>();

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
        }

        readonly Dictionary<int, Dent> _dents = new Dictionary<int, Dent>();
        readonly List<Work> _work = new List<Work>();
        bool _dirty;

        /// <summary>Sets (or moves) dent id: world centre on the wall, the axis it pushes along (world), radius, depth, reach (m).</summary>
        public void Set(int id, Vector3 centre, Vector3 axis, float radius, float depth, float reach = 0.035f)
        {
            _dents[id] = new Dent { Centre = centre, Axis = axis.normalized, Radius = Mathf.Max(1e-4f, radius), Depth = depth, Reach = reach };
            _dirty = true;
        }

        public void Clear(int id) { if (_dents.Remove(id)) _dirty = true; }

        public void ClearAll() { if (_dents.Count > 0) { _dents.Clear(); _dirty = true; } }

        public int Count => _dents.Count;

        void LateUpdate()
        {
            long cost = FrameCost.Begin();
            Step();
            FrameCost.End("WallDent", cost);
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
            if (!_dirty) return;
            _dirty = false;
            foreach (MeshFilter f in Targets) if (f != null) Apply(f);
        }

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
            w.Base = m;
            w.Copy.SetVertices(w.V);
            if (w.BaseN != null) w.Copy.SetNormals(w.N);
            w.Copy.bounds = m.bounds;
            return true;
        }

        readonly List<Vector3> _scratchV = new List<Vector3>(), _scratchN = new List<Vector3>();

        void Forget(Work w)
        {
            if (w.Copy != null) Destroy(w.Copy);
            _work.Remove(w);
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
            if (_dents.Count == 0)
            {
                if (w != null) { f.sharedMesh = w.Base; Forget(w); }
                return;
            }
            if (w == null) w = Prepare(f);
            if (w == null) return;
            // Back to the base where the last dents were.
            foreach (int i in w.Touched) { w.V[i] = w.BaseV[i]; w.N[i] = w.BaseN != null && i < w.BaseN.Length ? w.BaseN[i] : Vector3.zero; }
            w.Touched.Clear();
            w.TouchedSet.Clear();
            Matrix4x4 toLocal = f.transform.worldToLocalMatrix;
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
                    if (w.TouchedSet.Add(i)) w.Touched.Add(i);
                    w.V[i] += push * (q * q);
                }
            }
            // Normals of the moved vertices from all their triangles.
            foreach (int i in w.Touched)
            {
                Vector3 sum = Vector3.zero;
                for (int k = w.AdjStart[i]; k < w.AdjStart[i + 1]; k++)
                {
                    int t = w.Adj[k] * 3;
                    Vector3 a = w.V[w.Tris[t]], b = w.V[w.Tris[t + 1]], cc = w.V[w.Tris[t + 2]];
                    sum += Vector3.Cross(b - a, cc - a);
                }
                if (sum.sqrMagnitude > 1e-20f) w.N[i] = sum.normalized;
            }
            w.Copy.SetVertices(w.V);
            w.Copy.SetNormals(w.N);
            f.sharedMesh = w.Copy;
        }

        void OnDestroy()
        {
            foreach (Work w in _work) if (w.Copy != null) Destroy(w.Copy);
            _work.Clear();
        }
    }
}

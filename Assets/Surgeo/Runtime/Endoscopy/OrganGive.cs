using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The static organs give way to the laparoscopic instruments: where a shaft (or the jaws) would pass into an organ,
    /// the part of the organ round it is pushed off the shaft, fully within Core of the pressed stretch (measured across
    /// the push, so the organ moves as a column) and less out to Reach beyond (a bowel loop pushed aside, the liver
    /// dented under an instrument), and comes back when the
    /// instrument goes. The push is across the shaft, the way that needs the least (the organ leaves the shaft through
    /// its nearest side). Without it the instruments, moved on scripted paths among organs that do not move, went
    /// through the small bowel and into the liver.
    /// Cost: an organ's vertices are kept in 2 cm cells (only those near a shaft are looked at), a shaft that has not
    /// moved is not looked at again, and an organ's mesh is written only when its push changed. A pushed organ shows a
    /// copy of its mesh (kept for the next time) and its renderer is dynamic for ray tracing while it is pushed.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Organ Give")]
    [DefaultExecutionOrder(200)]
    public sealed class OrganGive : MonoBehaviour
    {
        public List<MeshFilter> Organs = new List<MeshFilter>();
        public List<LapInstrument> Tools = new List<LapInstrument>();
        [Tooltip("For the first point of a shaft in the cavity and the inside of the organs (else WallDepth past the pivot, and the vertices near the shaft only).")]
        public ScopeClearance Clearance;
        [Tooltip("The patient's back (world): of two ways that need about the same push, the one nearer this.")]
        public Vector3 Back = new Vector3(0f, 0f, 1f);
        [Tooltip("Tissue keeps this far (m) from a shaft's surface.")]
        public float Gap = 0.0015f;
        [Tooltip("The organ moves fully within this distance (m) of the pressed stretch of shaft.")]
        public float Core = 0.008f;
        [Tooltip("Beyond Core the push fades out over this distance (m).")]
        public float Reach = 0.03f;
        [Tooltip("The most an organ is pushed (m).")]
        public float MaxPush = 0.045f;
        [Tooltip("How fast the push grows and comes back (per second).")]
        public float Grow = 60f, Relax = 4f;
        [Tooltip("The shaft from the pivot this far (m) lies in the wall when the cavity is not known.")]
        public float WallDepth = 0.03f;

        /// <summary>The largest push now (m), the most tissue still in a shaft after the push now (m), and the organs pushed now.</summary>
        public float LargestPush { get; private set; }
        public float LargestLeft { get; private set; }
        public int PushedOrgans => _pushed.Count;

        const float CellSize = 0.02f;
        const int Ways = 12;

        /// <summary>An organ's vertices as built (world) in cells.</summary>
        sealed class Basis
        {
            public Mesh Mesh;
            public Vector3[] Local, World;
            public Bounds Bounds;
            public Vector3 Origin;
            public int Nx, Ny, Nz;
            public int[] Start, Index;

            /// <summary>The vertices of the cells that overlap the box.</summary>
            public void Gather(Bounds box, List<int> into)
            {
                into.Clear();
                Vector3 lo = box.min - Origin, hi = box.max - Origin;
                int x0 = Mathf.Max(0, Mathf.FloorToInt(lo.x / CellSize)), y0 = Mathf.Max(0, Mathf.FloorToInt(lo.y / CellSize)), z0 = Mathf.Max(0, Mathf.FloorToInt(lo.z / CellSize));
                int x1 = Mathf.Min(Nx - 1, Mathf.FloorToInt(hi.x / CellSize)), y1 = Mathf.Min(Ny - 1, Mathf.FloorToInt(hi.y / CellSize)), z1 = Mathf.Min(Nz - 1, Mathf.FloorToInt(hi.z / CellSize));
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            int c = (x * Ny + y) * Nz + z;
                            for (int k = Start[c]; k < Start[c + 1]; k++) into.Add(Index[k]);
                        }
            }
        }

        sealed class Contact { public Vector3 Push, TargetDir, From, To, LastA, LastB; public float Target, Need; public bool Seen, Pressing; }

        sealed class Pushed
        {
            public MeshFilter Filter;
            public MeshRenderer Renderer;
            public UnityEngine.Experimental.Rendering.RayTracingMode Mode;
            public Basis Basis;
            public Mesh Work;
            public Vector3[] Current;
            public readonly List<int> Touched = new List<int>();
            public readonly Dictionary<LapInstrument, Contact> Contacts = new Dictionary<LapInstrument, Contact>();
            public float AppliedSum = -1f;
        }

        readonly Dictionary<MeshFilter, Pushed> _pushed = new Dictionary<MeshFilter, Pushed>();
        readonly Dictionary<MeshFilter, Basis> _bases = new Dictionary<MeshFilter, Basis>();
        readonly Dictionary<MeshFilter, Mesh> _works = new Dictionary<MeshFilter, Mesh>();
        readonly Dictionary<(MeshFilter, LapInstrument), (Vector3 a, Vector3 b)> _clearPose = new Dictionary<(MeshFilter, LapInstrument), (Vector3 a, Vector3 b)>();
        readonly List<MeshFilter> _drop = new List<MeshFilter>();
        readonly List<Vector3> _tmp = new List<Vector3>(16384);
        readonly List<int> _near = new List<int>(16384);
        readonly List<LapInstrument> _gone = new List<LapInstrument>();
        readonly Vector3[] _dirs = new Vector3[Ways];
        readonly float[] _need = new float[Ways];

        void Start()
        {
            // A mesh the wall dents work on is theirs: both copying it in turn cost a copy of it every frame.
            foreach (WallDent d in FindObjectsByType<WallDent>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                foreach (MeshFilter f in d.Targets) Organs.Remove(f);
        }

        void LateUpdate()
        {
            long cost = FrameCost.Begin();
            float dt = Mathf.Max(1e-4f, Time.deltaTime);
            foreach (Pushed p in _pushed.Values) foreach (Contact c in p.Contacts.Values) c.Seen = false;
            foreach (LapInstrument tool in Tools)
            {
                if (tool == null || tool.Port == null || tool.Tip == null || !tool.gameObject.activeInHierarchy) continue;
                if (!Shaft(tool, out Vector3 a, out Vector3 b)) continue;
                float r = tool.ShaftRadius + Gap;
                Bounds box = new Bounds(a, Vector3.zero);
                box.Encapsulate(b);
                box.Expand(2f * (r + 0.002f));
                foreach (MeshFilter f in Organs)
                {
                    if (f == null || !f.gameObject.activeInHierarchy) continue;
                    Basis basis = BasisOf(f);
                    if (basis == null || !basis.Bounds.Intersects(box)) continue;
                    Press(f, basis, tool, a, b, r);
                }
            }
            // Follow the targets (fast in, slow out) and apply.
            LargestPush = 0f;
            LargestLeft = 0f;
            _drop.Clear();
            foreach (var kv in _pushed)
            {
                Pushed p = kv.Value;
                bool any = false;
                _gone.Clear();
                float sum = 0f;
                foreach (var ck in p.Contacts)
                {
                    Contact c = ck.Value;
                    if (!c.Seen) { c.Target = 0f; c.Need = 0f; c.Pressing = false; }
                    float now = c.Push.magnitude;
                    float k = 1f - Mathf.Exp(-dt * (c.Target > now ? Grow : Relax));
                    Vector3 dir = now > 1e-6f ? c.Push / now : c.TargetDir;
                    if (c.Pressing && c.TargetDir.sqrMagnitude > 0f) dir = now < 1e-5f ? c.TargetDir : Vector3.Slerp(dir, c.TargetDir, k).normalized;
                    float m = Mathf.Lerp(now, c.Target, k);
                    // The last fraction of a millimetre on the way back is let go at once (the tail cost a mesh write a frame).
                    if (!c.Pressing && m < 3e-4f) m = 0f;
                    c.Push = dir * m;
                    if (c.Pressing) LargestLeft = Mathf.Max(LargestLeft, c.Need - m);
                    LargestPush = Mathf.Max(LargestPush, m);
                    sum += m * 7.3f + Vector3.Dot(c.Push, new Vector3(1f, 2.1f, 3.7f)) + c.From.sqrMagnitude + c.To.sqrMagnitude * 1.7f;
                    if (m > 0f || c.Pressing) any = true; else _gone.Add(ck.Key);
                }
                foreach (LapInstrument g in _gone) p.Contacts.Remove(g);
                if (!any || p.Contacts.Count == 0) { _drop.Add(kv.Key); continue; }
                if (Mathf.Abs(sum - p.AppliedSum) > 5e-5f) { Apply(p); p.AppliedSum = sum; }
            }
            foreach (MeshFilter f in _drop) Release(f, true);
            FrameCost.End("OrganGive", cost);
        }

        /// <summary>The stretch of the shaft in the cavity: from its first point in the gas (or WallDepth past the pivot) to the tip.</summary>
        bool Shaft(LapInstrument tool, out Vector3 a, out Vector3 b)
        {
            Vector3 pivot = tool.Port.transform.position, tip = tool.Tip.position;
            Vector3 axis = tool.transform.forward;
            float len = Vector3.Dot(tip - pivot, axis);
            a = b = tip;
            if (len <= WallDepth) return false;
            float start = WallDepth;
            if (Clearance != null && Clearance.GasKnown)
            {
                start = -1f;
                for (float t = 0.005f; t < Mathf.Min(len, 0.06f); t += 0.003f)
                    if (Clearance.Where(pivot + axis * t) == 0) { start = t; break; }
                if (start < 0f) start = Mathf.Min(len, 0.06f);
            }
            if (start >= len) return false;
            a = pivot + axis * start;
            b = tip;
            return true;
        }

        /// <summary>The organ as built (or as a blend left it): its vertices in cells. A pushed organ keeps its basis.</summary>
        Basis BasisOf(MeshFilter f)
        {
            Mesh shown = f.sharedMesh;
            if (_pushed.TryGetValue(f, out Pushed p))
            {
                if (shown == p.Work) return p.Basis;
                // Something else changed the mesh (a blend): start again from it.
                Release(f, false);
            }
            if (shown == null || !shown.isReadable) return null;
            if (_works.TryGetValue(f, out Mesh w) && shown == w) return null;
            if (_bases.TryGetValue(f, out Basis b) && b.Mesh == shown) return b;
            shown.GetVertices(_tmp);
            int n = _tmp.Count;
            b = new Basis { Mesh = shown, Local = _tmp.ToArray(), World = new Vector3[n] };
            Matrix4x4 m = f.transform.localToWorldMatrix;
            var bounds = new Bounds(n > 0 ? m.MultiplyPoint3x4(_tmp[0]) : f.transform.position, Vector3.zero);
            for (int i = 0; i < n; i++) { b.World[i] = m.MultiplyPoint3x4(_tmp[i]); bounds.Encapsulate(b.World[i]); }
            b.Bounds = bounds;
            b.Origin = bounds.min;
            b.Nx = Mathf.Max(1, Mathf.CeilToInt(bounds.size.x / CellSize) + 1);
            b.Ny = Mathf.Max(1, Mathf.CeilToInt(bounds.size.y / CellSize) + 1);
            b.Nz = Mathf.Max(1, Mathf.CeilToInt(bounds.size.z / CellSize) + 1);
            int cells = b.Nx * b.Ny * b.Nz;
            b.Start = new int[cells + 1];
            var cellOf = new int[n];
            for (int i = 0; i < n; i++)
            {
                Vector3 q = b.World[i] - b.Origin;
                int c = (Mathf.Min(b.Nx - 1, (int)(q.x / CellSize)) * b.Ny + Mathf.Min(b.Ny - 1, (int)(q.y / CellSize))) * b.Nz + Mathf.Min(b.Nz - 1, (int)(q.z / CellSize));
                cellOf[i] = c;
                b.Start[c + 1]++;
            }
            for (int c = 0; c < cells; c++) b.Start[c + 1] += b.Start[c];
            b.Index = new int[n];
            var fill = (int[])b.Start.Clone();
            for (int i = 0; i < n; i++) b.Index[fill[cellOf[i]]++] = i;
            _bases[f] = b;
            return b;
        }

        /// <summary>
        /// How far, and which way, the organ must go off the shaft from a to b (radius r) now. The stretch of shaft in the
        /// organ: where its surface's vertices come within r of the axis, and where the shaft is inside it (a closed
        /// organ, from the clearance field). Of twelve ways across the shaft the one that needs the least push is taken
        /// (the organ leaves the shaft through its nearest side), the patient's back and the last way taken a little
        /// preferred (so the push does not swing between ways that need about the same). Only the vertices within the
        /// most push of the shaft are looked at: a way the organ reaches farther than that needs at least the most push.
        /// </summary>
        void Press(MeshFilter f, Basis basis, LapInstrument tool, Vector3 a, Vector3 b, float r)
        {
            Pushed p = _pushed.TryGetValue(f, out Pushed q) ? q : null;
            Contact c = p != null && p.Contacts.TryGetValue(tool, out Contact cc) ? cc : null;
            // Not moved since the last look: the same answer.
            if (c != null && (a - c.LastA).sqrMagnitude < 4e-8f && (b - c.LastB).sqrMagnitude < 4e-8f) { c.Seen = true; return; }
            if (c == null && _clearPose.TryGetValue((f, tool), out var last) && (a - last.a).sqrMagnitude < 4e-8f && (b - last.b).sqrMagnitude < 4e-8f) return;
            Vector3 ab = b - a;
            float l2 = Mathf.Max(1e-10f, ab.sqrMagnitude), len = Mathf.Sqrt(l2);
            Vector3 axis = ab / len;
            float lim = r + MaxPush + 0.005f;
            // First the vertices close round the shaft (where it crosses the surface), then, for the push, those within
            // the most push of the stretch it crosses only.
            Bounds box = new Bounds(a, Vector3.zero);
            box.Encapsulate(b);
            box.Expand(2f * (r + 0.002f));
            basis.Gather(box, _near);
            Vector3[] world = basis.World;
            float tMin = float.MaxValue, tMax = float.MinValue;
            foreach (int i in _near)
            {
                Vector3 v = world[i];
                float t = Mathf.Clamp01(Vector3.Dot(v - a, ab) / l2);
                if ((v - (a + ab * t)).sqrMagnitude < r * r) { tMin = Mathf.Min(tMin, t); tMax = Mathf.Max(tMax, t); }
            }
            // Inside the organ (a closed one): the shaft points the clearance field puts in it.
            if (Clearance != null && Clearance.GasKnown)
            {
                string name = f.name;
                int n = Mathf.Max(1, Mathf.CeilToInt(len / 0.003f));
                for (int i = 0; i <= n; i++)
                {
                    float t = (float)i / n;
                    if (Clearance.OrganAt(a + ab * t) != name) continue;
                    tMin = Mathf.Min(tMin, t); tMax = Mathf.Max(tMax, t);
                }
            }
            if (tMax < tMin) { NoPress(f, tool, c, a, b); return; }
            float pad = r / len;
            float lo = tMin - pad, hi = tMax + pad;
            box = new Bounds(a + ab * Mathf.Clamp01(lo), Vector3.zero);
            box.Encapsulate(a + ab * Mathf.Clamp01(hi));
            box.Expand(2f * lim);
            basis.Gather(box, _near);
            Vector3 back = Back - axis * Vector3.Dot(Back, axis);
            if (back.sqrMagnitude < 1e-6f) back = Vector3.Cross(axis, Mathf.Abs(axis.y) < 0.9f ? Vector3.up : Vector3.right);
            back.Normalize();
            Vector3 side = Vector3.Cross(axis, back);
            for (int k = 0; k < Ways; k++) { float ang = k * Mathf.PI * 2f / Ways; _dirs[k] = back * Mathf.Cos(ang) + side * Mathf.Sin(ang); _need[k] = 0f; }
            foreach (int i in _near)
            {
                Vector3 v = world[i];
                float t = Vector3.Dot(v - a, ab) / l2;
                if (t < lo || t > hi) continue;
                Vector3 radial = v - (a + ab * Mathf.Clamp01(t));
                radial -= axis * Vector3.Dot(radial, axis);
                if (radial.sqrMagnitude > lim * lim) continue;
                for (int k = 0; k < Ways; k++)
                {
                    float sk = Vector3.Dot(radial, _dirs[k]);
                    if (sk >= r) continue;
                    if ((radial - _dirs[k] * sk).sqrMagnitude > r * r) continue;
                    _need[k] = Mathf.Max(_need[k], r - sk);
                }
            }
            int best = 0;
            float bestScore = float.MaxValue;
            for (int k = 0; k < Ways; k++)
            {
                float score = _need[k] + 0.002f * (1f - Vector3.Dot(_dirs[k], back)) * 0.5f;
                if (c != null && c.TargetDir.sqrMagnitude > 0f) score += 0.003f * (1f - Vector3.Dot(_dirs[k], c.TargetDir)) * 0.5f;
                if (score < bestScore) { bestScore = score; best = k; }
            }
            float need = _need[best];
            if (need <= 0f) { NoPress(f, tool, c, a, b); return; }
            if (p == null) p = Take(f, basis);
            if (p == null) return;
            if (c == null) { c = new Contact(); p.Contacts[tool] = c; }
            c.Seen = true;
            c.Pressing = true;
            c.Target = Mathf.Min(MaxPush, need);
            c.Need = need;
            c.TargetDir = _dirs[best];
            c.From = a + ab * Mathf.Clamp01(tMin);
            c.To = a + ab * Mathf.Clamp01(tMax);
            c.LastA = a;
            c.LastB = b;
            _clearPose.Remove((f, tool));
        }

        void NoPress(MeshFilter f, LapInstrument tool, Contact c, Vector3 a, Vector3 b)
        {
            if (c != null) { c.Seen = true; c.Pressing = false; c.Target = 0f; c.Need = 0f; c.LastA = a; c.LastB = b; }
            else _clearPose[(f, tool)] = (a, b);
        }

        Pushed Take(MeshFilter f, Basis basis)
        {
            if (!_works.TryGetValue(f, out Mesh work) || work == null)
            {
                work = Instantiate(basis.Mesh);
                work.name = basis.Mesh.name + " (pushed)";
                work.MarkDynamic();
                _works[f] = work;
            }
            else work.SetVertices(basis.Local);
            var p = new Pushed { Filter = f, Basis = basis, Work = work, Current = (Vector3[])basis.Local.Clone() };
            f.sharedMesh = work;
            p.Renderer = f.GetComponent<MeshRenderer>();
            if (p.Renderer != null)
            {
                p.Mode = p.Renderer.rayTracingMode;
                p.Renderer.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.DynamicGeometry;
            }
            _pushed[f] = p;
            return p;
        }

        /// <summary>The pushes on the organ's mesh: only the vertices near a pressed stretch move (and those moved before go back).</summary>
        void Apply(Pushed p)
        {
            Basis basis = p.Basis;
            foreach (int i in p.Touched) p.Current[i] = basis.Local[i];
            p.Touched.Clear();
            Matrix4x4 toLocal = p.Filter.transform.worldToLocalMatrix;
            float grow = 0f, far = Core + Reach;
            foreach (Contact c in p.Contacts.Values)
            {
                float m = c.Push.magnitude;
                if (m < 1e-6f) continue;
                grow = Mathf.Max(grow, m);
                Vector3 local = toLocal.MultiplyVector(c.Push);
                Vector3 along = c.Push / m;
                Vector3 ab = c.To - c.From;
                float l2 = ab.sqrMagnitude;
                // Along the push the column is whole out to the push and Core either side, then fades over Reach.
                float column = m + Core;
                // The column's box: the pressed stretch moved both ways along the push, grown by the fade across it.
                Vector3 reach = along * (column + Reach);
                Bounds box = new Bounds(c.From, Vector3.zero);
                box.Encapsulate(c.To);
                box.Encapsulate(c.From + reach); box.Encapsulate(c.From - reach);
                box.Encapsulate(c.To + reach); box.Encapsulate(c.To - reach);
                box.Expand(2f * far);
                basis.Gather(box, _near);
                foreach (int i in _near)
                {
                    Vector3 v = basis.World[i];
                    float t = l2 > 1e-10f ? Mathf.Clamp01(Vector3.Dot(v - c.From, ab) / l2) : 0f;
                    // Distance across the push: the organ moves as a column along the push (all of it in the shaft's
                    // way moves the whole way; fading by the distance from the pressed stretch, the far side of a loop
                    // moved less and swept back through the shaft).
                    Vector3 off = v - (c.From + ab * t);
                    float sm = Vector3.Dot(off, along);
                    float d = (off - along * sm).magnitude;
                    if (d >= far) continue;
                    float dm = Mathf.Abs(sm) - column;
                    if (dm >= Reach) continue;
                    float w = d <= Core ? 1f : 1f - (d - Core) / Reach;
                    w = w * w * (3f - 2f * w);
                    if (dm > 0f) { float w2 = 1f - dm / Reach; w *= w2 * w2 * (3f - 2f * w2); }
                    if (p.Current[i] == basis.Local[i]) p.Touched.Add(i);
                    p.Current[i] += local * w;
                }
            }
            p.Work.SetVertices(p.Current);
            Bounds bb = basis.Mesh.bounds;
            bb.Expand(2f * grow + 0.002f);
            p.Work.bounds = bb;
        }

        void Release(MeshFilter f, bool restore)
        {
            if (!_pushed.TryGetValue(f, out Pushed p)) return;
            if (restore && f != null && f.sharedMesh == p.Work) f.sharedMesh = p.Basis.Mesh;
            if (p.Renderer != null) p.Renderer.rayTracingMode = p.Mode;
            if (!restore && p.Work != null) { _works.Remove(f); Destroy(p.Work); }
            _pushed.Remove(f);
            foreach (LapInstrument t in Tools) _clearPose.Remove((f, t));
        }

        /// <summary>Gives every organ back at once (a reset).</summary>
        public void ReleaseAll()
        {
            var all = new List<MeshFilter>(_pushed.Keys);
            foreach (MeshFilter f in all) Release(f, true);
            _clearPose.Clear();
            LargestPush = LargestLeft = 0f;
        }

        void OnDisable() => ReleaseAll();

        void OnDestroy()
        {
            foreach (Mesh m in _works.Values) if (m != null) Destroy(m);
            _works.Clear();
        }
    }
}

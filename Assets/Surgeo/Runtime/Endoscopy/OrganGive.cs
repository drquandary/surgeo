using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The static organs give way to the laparoscopic instruments: where a shaft (or the jaws) would pass into an organ,
    /// the part of the organ round it is pushed off the shaft, fully within Core of where it presses and less out to
    /// Reach beyond (a bowel loop pushed aside, the liver dented under an instrument), and comes back when the
    /// instrument goes. The push is across the shaft, the way that needs the least (the organ leaves the shaft through
    /// its nearest side). Without it the instruments, moved on scripted paths among organs that do not move, went
    /// through the small bowel and into the liver.
    /// An organ mesh is copied when it is first pushed (its renderer then becomes dynamic for ray tracing) and is given
    /// back when the push is gone.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Organ Give")]
    [DefaultExecutionOrder(200)]
    public sealed class OrganGive : MonoBehaviour
    {
        public List<MeshFilter> Organs = new List<MeshFilter>();
        public List<LapInstrument> Tools = new List<LapInstrument>();
        [Tooltip("For the first point of a shaft in the cavity (else WallDepth past the pivot).")]
        public ScopeClearance Clearance;
        [Tooltip("The patient's back (world): of two ways that need about the same push, the one nearer this.")]
        public Vector3 Back = new Vector3(0f, 0f, 1f);
        [Tooltip("Tissue keeps this far (m) from a shaft's surface.")]
        public float Gap = 0.0015f;
        [Tooltip("The organ moves fully within this distance (m) of where the shaft presses (and of the pressed stretch of shaft).")]
        public float Core = 0.008f;
        [Tooltip("Beyond Core the push fades out over this distance (m).")]
        public float Reach = 0.03f;
        [Tooltip("The most an organ is pushed (m).")]
        public float MaxPush = 0.035f;
        [Tooltip("How fast the push grows and comes back (per second).")]
        public float Grow = 30f, Relax = 4f;
        [Tooltip("The shaft from the pivot this far (m) lies in the wall when the cavity is not known.")]
        public float WallDepth = 0.03f;

        /// <summary>The largest push now (m), the most tissue still in a shaft after the push now (m), and the organs pushed now.</summary>
        public float LargestPush { get; private set; }
        public float LargestLeft { get; private set; }
        public int PushedOrgans => _pushed.Count;

        sealed class Contact { public Vector3 Push, TargetDir, From, To; public float Target, Need; public bool Seen; }
        sealed class Pushed
        {
            public MeshFilter Filter;
            public MeshRenderer Renderer;
            public UnityEngine.Experimental.Rendering.RayTracingMode Mode;
            public Mesh Base, Work;
            public Vector3[] Local, World, Current;
            public Bounds BaseBounds;
            public readonly Dictionary<LapInstrument, Contact> Contacts = new Dictionary<LapInstrument, Contact>();
        }

        readonly Dictionary<MeshFilter, Pushed> _pushed = new Dictionary<MeshFilter, Pushed>();
        readonly Dictionary<MeshFilter, (Mesh mesh, Vector3[] world, Bounds bounds)> _base = new Dictionary<MeshFilter, (Mesh, Vector3[], Bounds)>();
        readonly List<MeshFilter> _drop = new List<MeshFilter>();
        readonly List<Vector3> _tmp = new List<Vector3>(16384);
        readonly List<LapInstrument> _gone = new List<LapInstrument>();

        void LateUpdate()
        {
            long cost = FrameCost.Begin();
            float dt = Mathf.Max(1e-4f, Time.deltaTime);
            LargestLeft = 0f;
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
                    var basis = Basis(f);
                    if (basis.world == null || !basis.bounds.Intersects(box)) continue;
                    Press(f, basis.world, tool, a, b, r);
                }
            }
            // Follow the targets (fast in, slow out) and apply.
            LargestPush = 0f;
            _drop.Clear();
            foreach (var kv in _pushed)
            {
                Pushed p = kv.Value;
                bool any = false;
                _gone.Clear();
                foreach (var ck in p.Contacts)
                {
                    Contact c = ck.Value;
                    if (!c.Seen) { c.Target = 0f; c.Need = 0f; }
                    float now = c.Push.magnitude;
                    float k = 1f - Mathf.Exp(-dt * (c.Target > now ? Grow : Relax));
                    Vector3 dir = c.Push.sqrMagnitude > 1e-12f ? c.Push / now : Vector3.zero;
                    if (c.Seen && c.TargetDir.sqrMagnitude > 0f) dir = now < 1e-5f ? c.TargetDir : Vector3.Slerp(dir, c.TargetDir, k).normalized;
                    float m = Mathf.Lerp(now, c.Target, k);
                    c.Push = dir * m;
                    if (c.Seen) LargestLeft = Mathf.Max(LargestLeft, c.Need - m);
                    LargestPush = Mathf.Max(LargestPush, m);
                    if (m > 2e-5f || c.Seen) any = true; else _gone.Add(ck.Key);
                }
                foreach (LapInstrument g in _gone) p.Contacts.Remove(g);
                if (!any || p.Contacts.Count == 0) { _drop.Add(kv.Key); continue; }
                Apply(p);
            }
            foreach (MeshFilter f in _drop) Release(f);
            FrameCost.End("OrganGive", cost);
        }

        /// <summary>The stretch of the shaft in the cavity: from its first point in the gas (or WallDepth past the pivot) to the tip.</summary>
        bool Shaft(LapInstrument tool, out Vector3 a, out Vector3 b)
        {
            Vector3 pivot = tool.Port.transform.position, tip = tool.Tip.position;
            Vector3 d = tip - pivot;
            float len = Vector3.Dot(d, tool.transform.forward);
            a = b = tip;
            if (len <= WallDepth) return false;
            Vector3 axis = tool.transform.forward;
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

        (Mesh mesh, Vector3[] world, Bounds bounds) Basis(MeshFilter f)
        {
            Mesh shown = f.sharedMesh;
            if (_pushed.TryGetValue(f, out Pushed p))
            {
                if (shown == p.Work) return (p.Base, p.World, p.BaseBounds);
                // Something else changed the mesh (a blend): start again from it.
                Release(f, false);
            }
            if (shown == null || !shown.isReadable) return (null, null, default);
            if (_base.TryGetValue(f, out var b) && b.mesh == shown) return b;
            shown.GetVertices(_tmp);
            var world = new Vector3[_tmp.Count];
            Matrix4x4 m = f.transform.localToWorldMatrix;
            var bounds = new Bounds(m.MultiplyPoint3x4(_tmp.Count > 0 ? _tmp[0] : Vector3.zero), Vector3.zero);
            for (int i = 0; i < world.Length; i++) { world[i] = m.MultiplyPoint3x4(_tmp[i]); bounds.Encapsulate(world[i]); }
            b = (shown, world, bounds);
            _base[f] = b;
            return b;
        }

        /// <summary>
        /// How far, and which way, the organ must go off the shaft from a to b (radius r) now. The stretch of shaft in the
        /// organ: where its surface's vertices come within r of the axis, and where the shaft is inside it (a closed
        /// organ, from the clearance field). Of twelve ways across the shaft the one that needs the least push is taken
        /// (the organ leaves the shaft through its nearest side), the patient's back and the last way taken a little
        /// preferred (so the push does not swing between ways that need about the same).
        /// </summary>
        void Press(MeshFilter f, Vector3[] world, LapInstrument tool, Vector3 a, Vector3 b, float r)
        {
            Vector3 ab = b - a;
            float l2 = Mathf.Max(1e-10f, ab.sqrMagnitude), len = Mathf.Sqrt(l2);
            Vector3 axis = ab / len;
            float tMin = float.MaxValue, tMax = float.MinValue;
            for (int i = 0; i < world.Length; i++)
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
            Pushed p = _pushed.TryGetValue(f, out Pushed q) ? q : null;
            Contact c = p != null && p.Contacts.TryGetValue(tool, out Contact cc) ? cc : null;
            if (tMax < tMin)
            {
                if (c != null) { c.Seen = true; c.Target = 0f; c.Need = 0f; }
                return;
            }
            float pad = r / len;
            float lo = tMin - pad, hi = tMax + pad;
            // Twelve ways across the shaft.
            Vector3 back = Back - axis * Vector3.Dot(Back, axis);
            if (back.sqrMagnitude < 1e-6f) back = Vector3.Cross(axis, Mathf.Abs(axis.y) < 0.9f ? Vector3.up : Vector3.right);
            back.Normalize();
            Vector3 side = Vector3.Cross(axis, back);
            for (int k = 0; k < Ways; k++) { float ang = k * Mathf.PI * 2f / Ways; _dirs[k] = back * Mathf.Cos(ang) + side * Mathf.Sin(ang); _need[k] = 0f; }
            for (int i = 0; i < world.Length; i++)
            {
                Vector3 v = world[i];
                float t = Vector3.Dot(v - a, ab) / l2;
                if (t < lo || t > hi) continue;
                Vector3 radial = v - (a + ab * Mathf.Clamp01(t));
                radial -= axis * Vector3.Dot(radial, axis);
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
            if (need <= 0f) { if (c != null) { c.Seen = true; c.Target = 0f; c.Need = 0f; } return; }
            if (p == null) p = Take(f);
            if (p == null) return;
            if (c == null) { c = new Contact(); p.Contacts[tool] = c; }
            c.Seen = true;
            c.Target = Mathf.Min(MaxPush, need);
            c.Need = need;
            c.TargetDir = _dirs[best];
            c.From = a + ab * Mathf.Clamp01(tMin);
            c.To = a + ab * Mathf.Clamp01(tMax);
        }

        const int Ways = 12;
        readonly Vector3[] _dirs = new Vector3[Ways];
        readonly float[] _need = new float[Ways];

        Pushed Take(MeshFilter f)
        {
            var b = Basis(f);
            if (b.mesh == null) return null;
            var p = new Pushed { Filter = f, Base = b.mesh, World = b.world, BaseBounds = b.bounds };
            p.Local = b.mesh.vertices;
            p.Current = (Vector3[])p.Local.Clone();
            p.Work = Instantiate(b.mesh);
            p.Work.name = b.mesh.name + " (pushed)";
            p.Work.MarkDynamic();
            f.sharedMesh = p.Work;
            p.Renderer = f.GetComponent<MeshRenderer>();
            if (p.Renderer != null)
            {
                p.Mode = p.Renderer.rayTracingMode;
                p.Renderer.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.DynamicGeometry;
            }
            _pushed[f] = p;
            return p;
        }

        void Apply(Pushed p)
        {
            Matrix4x4 toLocal = p.Filter.transform.worldToLocalMatrix;
            float grow = 0f;
            System.Array.Copy(p.Local, p.Current, p.Local.Length);
            foreach (Contact c in p.Contacts.Values)
            {
                float m = c.Push.magnitude;
                if (m < 1e-6f) continue;
                grow = Mathf.Max(grow, m);
                Vector3 local = toLocal.MultiplyVector(c.Push);
                Vector3 ab = c.To - c.From;
                float l2 = ab.sqrMagnitude;
                float far = Core + Reach;
                for (int i = 0; i < p.World.Length; i++)
                {
                    Vector3 v = p.World[i];
                    float t = l2 > 1e-10f ? Mathf.Clamp01(Vector3.Dot(v - c.From, ab) / l2) : 0f;
                    float d = (v - (c.From + ab * t)).magnitude;
                    if (d >= far) continue;
                    float w = d <= Core ? 1f : 1f - (d - Core) / Reach;
                    w = w * w * (3f - 2f * w);
                    p.Current[i] += local * w;
                }
            }
            p.Work.SetVertices(p.Current);
            Bounds bb = p.Base.bounds;
            bb.Expand(2f * grow + 0.002f);
            p.Work.bounds = bb;
        }

        void Release(MeshFilter f) => Release(f, true);

        void Release(MeshFilter f, bool restore)
        {
            if (!_pushed.TryGetValue(f, out Pushed p)) return;
            if (restore && f != null && f.sharedMesh == p.Work) f.sharedMesh = p.Base;
            if (p.Renderer != null) p.Renderer.rayTracingMode = p.Mode;
            if (p.Work != null) Destroy(p.Work);
            _pushed.Remove(f);
        }

        /// <summary>Gives every organ back at once (a reset).</summary>
        public void ReleaseAll()
        {
            var all = new List<MeshFilter>(_pushed.Keys);
            foreach (MeshFilter f in all) Release(f);
            LargestPush = LargestLeft = 0f;
        }

        void OnDisable() => ReleaseAll();
    }
}

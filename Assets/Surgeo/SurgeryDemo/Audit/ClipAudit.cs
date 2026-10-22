using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// The clip audit (player flag -surgeo-clip-audit [folder]): what the picture shows passing through what, in any
    /// scene, with no knowledge of the procedure. It does not use the solver's fields, the clearance grid or any of the
    /// fix-up layers, so they are not marking their own work: every few frames it copies what is drawn (every soft body's
    /// drawn mesh, every anatomy mesh as drawn with its blends, gives and dents, every instrument's shaft and cannula) and
    /// checks the copy on worker threads:
    ///   1. a soft body's drawn vertex inside an anatomy mesh (generalized winding number on the drawn mesh), deeper than
    ///      Tolerance; counted twice: against zero (the goal) and deeper than the same material point lay at the first
    ///      look (the old rule, so today's code has a fair baseline);
    ///   2. the same behind the lining (the lining's gas side is the side most soft vertices lie on at the first look);
    ///   3. a soft body's drawn surface inside an instrument's shaft or cannula;
    ///   4. an anatomy mesh inside an instrument's shaft past its cannula (the give failed);
    ///   5. drawn jumps (every frame, on the main thread, in the cavity): a vertex whose motion changes by more than JumpMm from one
    ///      frame to the next, or drawn faster than JumpSpeed;
    ///   6. tissue health (once a second): volume elements inverted (not slivers) and the longest edge extension;
    ///   7. frame time: median, p99, frames over 33.3 and 100 ms, the longest (and the audit's own main thread cost).
    /// The anatomy is every MeshFilter with an <see cref="AnatomyPart"/> (its role says lining or organ) or, in a scene
    /// with none, the clearance's static meshes (the first is the lining). Steps come from <see cref="Phase"/> (the lap
    /// surgeons set it; without, the whole run is one step). Logs "[Surgeo] Clip audit step ..." and "Clip audit total";
    /// writes clip_audit.csv (one row per event, capped) and clip_audit.json (per step counts, for Tools/clip_gate.py).
    /// </summary>
    [DefaultExecutionOrder(32000)]
    public sealed class ClipAudit : MonoBehaviour
    {
        /// <summary>The run's step now: index, name, whether the run is going, whether it is over (null: one step, always going).</summary>
        public static Func<(int index, string name, bool active, bool finished)> Phase;
        /// <summary>A soft body not checked against the anatomy now (one taken out through a port).</summary>
        public static Func<SoftBodyObject, bool> Exempt;
        public static ClipAudit Instance { get; private set; }

        public string OutputFolder;
        public int SampleEvery = 5;
        public float Tolerance = 0.001f;
        /// <summary>
        /// A point goes behind the lining (or back) only when it passed within this (m) of the lining since the last look.
        /// The lining is an open sheet (its mean winding over the soft bodies about -0.7, not -1): far from its triangles the
        /// winding number's 0.5 crossing near the openings moves with the drawn wall, and in the CT patient's case the gall
        /// bladder's fundus was counted 17 mm behind the lining from step 8 while no lining triangle was within 16 mm of it
        /// and both solver fields put it 16 to 19 mm in the gas (runs ct2, ct_trace1, ct_trace2). 0: the winding number alone.
        /// </summary>
        public float LiningFlipReach = 0.01f;
        /// <summary>Counts soft bodies' drawn vertices inside other (closed) soft bodies ("-surgeo-clip-audit-no-soft": off).</summary>
        public bool SoftAgainstSoft = !SurgeoCommandLine.Has("-surgeo-clip-audit-no-soft");
        /// <summary>How near (m) another soft surface a drawn vertex's side of it is kept (soft_through_soft).</summary>
        public float SoftSideReach = 0.005f;
        /// <summary>How far (m) past another soft surface a drawn vertex must be to count as through it: nearer is a flip of a vertex lying on it (half of them were under 0.5 mm, many as built).</summary>
        public float SoftThroughMin = 0.0005f;

        /// <summary>The share of a triangle list's edges that only one triangle has (0: closed).</summary>
        static float OpenEdgeShare(int[] tris)
        {
            if (tris == null || tris.Length < 3) return 1f;
            var count = new Dictionary<long, int>(tris.Length);
            for (int t = 0; t + 2 < tris.Length; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    int u = tris[t + e], w = tris[t + (e + 1) % 3];
                    long key = u < w ? ((long)u << 32) | (uint)w : ((long)w << 32) | (uint)u;
                    count.TryGetValue(key, out int c); count[key] = c + 1;
                }
            int open = 0;
            foreach (int c in count.Values) if (c == 1) open++;
            return count.Count > 0 ? (float)open / count.Count : 1f;
        }
        int _sideKept;
        public float JumpMm = 2f;
        public float JumpSpeed = 0.25f;
        /// <summary>The most csv rows for one step and kind (the first steps had filled a cap over the whole run).</summary>
        public int MaxRows = 3000;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            if (!SurgeoCommandLine.Has("-surgeo-clip-audit") || Instance != null) return;
            string folder = SurgeoCommandLine.RawValue("-surgeo-clip-audit");
            if (string.IsNullOrEmpty(folder) || folder.StartsWith("-")) folder = Path.Combine(Application.persistentDataPath, "clip_audit");
            var go = new GameObject("Clip audit");
            DontDestroyOnLoad(go);
            var a = go.AddComponent<ClipAudit>();
            a.OutputFolder = folder;
            if (int.TryParse(SurgeoCommandLine.RawValue("-surgeo-clip-audit-every"), out int every) && every > 0) a.SampleEvery = every;
            Debug.Log("[Surgeo] Clip audit: on, every " + a.SampleEvery + " frames, writing to " + folder + ".");
        }

        // ------------------------------------------------------------------ tallies

        sealed class Tally
        {
            public int Samples, Frames;
            public long InOrgan, InOrganNew, Behind, BehindNew, SoftInTool, AnatomyInTool, Jumps, Census, SoftInSoft, SoftInSoftNew, SoftThrough;
            public float WInOrgan, WInOrganNew, WBehind, WBehindNew, WSoftInTool, WAnatomyInTool, WJump, WSoftInSoft, WSoftInSoftNew, WSoftThrough;
            public string NInOrgan = "", NInOrganNew = "", NBehind = "", NBehindNew = "", NSoftInTool = "", NAnatomyInTool = "", NJump = "", NSoftInSoft = "", NSoftInSoftNew = "", NSoftThrough = "";
            public int Inverted; public string NInverted = "";
            public float Extension; public string NExtension = "";
            /// <summary>The most an organ was pushed off an instrument or the camera's sight (OrganGive), and frames it was over 10 mm.</summary>
            public float OrganPush; public int OrganPushOver10;
            public readonly List<float> FrameMs = new List<float>(1024);
            public double AuditMs;
            public string Name = "";

            public static void Max(ref float w, ref string n, float v, string what) { if (v > w) { w = v; n = what; } }

            public string Line()
            {
                FrameStats(out float med, out float p99, out int over33, out int over100, out float longest);
                string W(float m, string n) => (m * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm" + (n.Length > 0 ? ", " + n : "");
                return Samples + " samples, " + Frames + " frames: soft inside an organ " + InOrgan + " (most " + W(WInOrgan, NInOrgan) + "), deeper than as built " + InOrganNew + " (most " + W(WInOrganNew, NInOrganNew) +
                       "); behind the lining " + Behind + " (most " + W(WBehind, NBehind) + "), deeper than as built " + BehindNew + " (most " + W(WBehindNew, NBehindNew) +
                       "); soft inside another soft body " + SoftInSoft + " (most " + W(WSoftInSoft, NSoftInSoft) + "), deeper than as built " + SoftInSoftNew + " (most " + W(WSoftInSoftNew, NSoftInSoftNew) + "); soft through another soft surface " + SoftThrough + " (most " + W(WSoftThrough, NSoftThrough) +
                       "); soft in a shaft or cannula " + SoftInTool + " (most " + W(WSoftInTool, NSoftInTool) + "); anatomy in a shaft " + AnatomyInTool + " (most " + W(WAnatomyInTool, NAnatomyInTool) +
                       "); drawn jumps " + Jumps + " (most " + W(WJump, NJump) + "); inverted elements, most " + Inverted + (NInverted.Length > 0 ? " (" + NInverted + ")" : "") + "; longest extension " + W(Extension, NExtension) +
                       "; organs pushed off the instruments, most " + W(OrganPush, "") + ", frames over 10 mm " + OrganPushOver10 +
                       "; frames median " + F(med) + " ms, p99 " + F(p99) + " ms, over 33.3 ms " + over33 + ", over 100 ms " + over100 + ", longest " + F(longest) + " ms; audit main thread " + F((float)(AuditMs / Math.Max(1, Frames))) + " ms a frame";
            }

            public void FrameStats(out float med, out float p99, out int over33, out int over100, out float longest)
            {
                med = p99 = longest = 0f; over33 = over100 = 0;
                if (FrameMs.Count == 0) return;
                var s = new List<float>(FrameMs); s.Sort();
                med = s[s.Count / 2]; p99 = s[Math.Min(s.Count - 1, (int)(s.Count * 0.99f))]; longest = s[s.Count - 1];
                foreach (float f in s) { if (f > 33.34f) over33++; if (f > 100f) over100++; }
            }

            public void Add(Tally t)
            {
                Samples += t.Samples; Frames += t.Frames; InOrgan += t.InOrgan; InOrganNew += t.InOrganNew; Behind += t.Behind; BehindNew += t.BehindNew;
                SoftInTool += t.SoftInTool; AnatomyInTool += t.AnatomyInTool; Jumps += t.Jumps; AuditMs += t.AuditMs; SoftInSoft += t.SoftInSoft; SoftInSoftNew += t.SoftInSoftNew; SoftThrough += t.SoftThrough;
                Max(ref WSoftInSoft, ref NSoftInSoft, t.WSoftInSoft, t.NSoftInSoft); Max(ref WSoftInSoftNew, ref NSoftInSoftNew, t.WSoftInSoftNew, t.NSoftInSoftNew); Max(ref WSoftThrough, ref NSoftThrough, t.WSoftThrough, t.NSoftThrough);
                Max(ref WInOrgan, ref NInOrgan, t.WInOrgan, t.NInOrgan); Max(ref WInOrganNew, ref NInOrganNew, t.WInOrganNew, t.NInOrganNew);
                Max(ref WBehind, ref NBehind, t.WBehind, t.NBehind); Max(ref WBehindNew, ref NBehindNew, t.WBehindNew, t.NBehindNew);
                Max(ref WSoftInTool, ref NSoftInTool, t.WSoftInTool, t.NSoftInTool); Max(ref WAnatomyInTool, ref NAnatomyInTool, t.WAnatomyInTool, t.NAnatomyInTool);
                Max(ref WJump, ref NJump, t.WJump, t.NJump); Max(ref Extension, ref NExtension, t.Extension, t.NExtension);
                if (t.Inverted > Inverted) { Inverted = t.Inverted; NInverted = t.NInverted; }
                OrganPush = Math.Max(OrganPush, t.OrganPush); OrganPushOver10 += t.OrganPushOver10;
                FrameMs.AddRange(t.FrameMs);
            }

            public string Json(int index)
            {
                FrameStats(out float med, out float p99, out int over33, out int over100, out float longest);
                var sb = new StringBuilder();
                sb.Append("{\"step\":").Append(index).Append(",\"name\":\"").Append(Esc(Name)).Append("\",\"samples\":").Append(Samples).Append(",\"frames\":").Append(Frames);
                void C(string k, long c, float w) => sb.Append(",\"").Append(k).Append("\":").Append(c).Append(",\"").Append(k).Append("_most_mm\":").Append(F(w * 1000f));
                C("in_organ", InOrgan, WInOrgan); C("in_organ_new", InOrganNew, WInOrganNew); C("behind_lining", Behind, WBehind); C("behind_lining_new", BehindNew, WBehindNew);
                C("soft_in_soft", SoftInSoft, WSoftInSoft); C("soft_in_soft_new", SoftInSoftNew, WSoftInSoftNew); C("soft_through_soft", SoftThrough, WSoftThrough);
                C("soft_in_tool", SoftInTool, WSoftInTool); C("anatomy_in_tool", AnatomyInTool, WAnatomyInTool); C("jumps", Jumps, WJump);
                sb.Append(",\"organ_push_most_mm\":").Append(F(OrganPush * 1000f)).Append(",\"organ_push_frames_over_10mm\":").Append(OrganPushOver10);
                sb.Append(",\"inverted_most\":").Append(Inverted).Append(",\"extension_most_mm\":").Append(F(Extension * 1000f));
                sb.Append(",\"frame_median_ms\":").Append(F(med)).Append(",\"frame_p99_ms\":").Append(F(p99)).Append(",\"frames_over_33ms\":").Append(over33).Append(",\"frames_over_100ms\":").Append(over100).Append(",\"frame_longest_ms\":").Append(F(longest));
                sb.Append(",\"audit_ms_a_frame\":").Append(F((float)(AuditMs / Math.Max(1, Frames)))).Append('}');
                return sb.ToString();
            }
        }

        static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

        readonly Dictionary<int, Tally> _steps = new Dictionary<int, Tally>();
        Tally StepTally(int index, string name) { if (!_steps.TryGetValue(index, out Tally t)) _steps[index] = t = new Tally { Name = name }; return t; }

        // ------------------------------------------------------------------ what is drawn

        sealed class SoftDrawn
        {
            public SoftBodyObject Body;
            public MeshFilter Filter;
            public Renderer Renderer;
            public Mesh Mesh;
            public int Version = -1;
            public int[] Tris = Array.Empty<int>();
            public readonly List<Vector3> Local = new List<Vector3>(4096);
            public readonly List<Vector3> RestLocal = new List<Vector3>(4096);
            public Vector3[] Prev = Array.Empty<Vector3>(), Prev2 = Array.Empty<Vector3>();
            public int PrevCount = -1, History;
            // Per material point (rest place to 0.5 mm) and anatomy mesh: how deep it lay at the first look.
            public readonly Dictionary<(long, int), float> Base = new Dictionary<(long, int), float>();
            public bool BaseTaken;
            public float NextCensus;
            public int Id;
            // Per material point and other soft body (by Id): how deep in it the point lay at the first look it was seen in it.
            public readonly Dictionary<(long, int), float> SoftBase = new Dictionary<(long, int), float>();
            public bool SoftBaseTaken;
            // Per material point and other soft body (by Id): the side of that body's surface it was first seen on (within
            // SoftSideReach of it; forgotten once farther: it may have gone round a free edge).
            public readonly Dictionary<(long, int), bool> SoftSide = new Dictionary<(long, int), bool>();
            // Per material point and lining mesh: where it was at the last look and whether it lay behind the lining.
            public readonly Dictionary<(long, int), (Vec3 p, bool behind)> LiningSide = new Dictionary<(long, int), (Vec3, bool)>();
        }

        sealed class Anatomy
        {
            public MeshFilter Filter;
            public bool Lining;
            public string Name;
            public int[] Tris = Array.Empty<int>();
            public Mesh Mesh;
            public int Version = -1;
            public readonly List<Vector3> Local = new List<Vector3>(8192);
        }

        // A copy of one sample, checked on the workers.
        sealed class Snapshot
        {
            public int Step; public string StepName;
            public float Time;
            public readonly List<(SoftDrawn d, Vec3[] p, int n, int[] tris, long[] key, bool exempt)> Soft = new List<(SoftDrawn, Vec3[], int, int[], long[], bool)>();
            public readonly List<(Anatomy a, Vec3[] p, int n, int[] tris)> Static = new List<(Anatomy, Vec3[], int, int[])>();
            public readonly List<(Vec3 a, Vec3 b, float r, int kind, string name)> Tools = new List<(Vec3, Vec3, float, int, string)>();
        }

        readonly List<SoftDrawn> _soft = new List<SoftDrawn>();
        readonly List<Anatomy> _anatomy = new List<Anatomy>();
        float _nextFind;
        int _frames;
        Task _check;
        float _liningSign;
        bool _liningSignKnown;
        StreamWriter _csv;
        readonly Dictionary<(int, string), int> _rows = new Dictionary<(int, string), int>();

        /// <summary>Writes a row unless its step and kind have MaxRows already (under _lock).</summary>
        void Write(int step, string kind, string row)
        {
            if (_csv == null) return;
            _rows.TryGetValue((step, kind), out int n);
            if (n >= MaxRows) return;
            _rows[(step, kind)] = n + 1;
            _csv.WriteLine(row);
        }
        readonly object _lock = new object();
        long _lastStamp;
        bool _done;
        int _phaseSeen = int.MinValue;

        void Awake() { Instance = this; }

        void Start()
        {
            try
            {
                Directory.CreateDirectory(OutputFolder);
                _csv = new StreamWriter(Path.Combine(OutputFolder, "clip_audit.csv"), false, new UTF8Encoding(false));
                _csv.WriteLine("time,step,kind,body,in,depth_mm,x,y,z");
            }
            catch (Exception e) { Debug.LogWarning("[Surgeo] Clip audit: no csv (" + e.Message + ")."); }
        }

        (int index, string name, bool active, bool finished) Now() => Phase != null ? Phase() : (0, "run", true, false);

        void LateUpdate()
        {
            if (_done) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var (index, name, active, finished) = Now();
            if (finished) { Finish(); return; }
            float frameMs = _lastStamp != 0 ? (float)((t0 - _lastStamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency) : 0f;
            _lastStamp = t0;
            if (!active) return;
            if (index != _phaseSeen) { if (_phaseSeen != int.MinValue) FlushStep(_phaseSeen); _phaseSeen = index; }
            Tally step;
            float push = _give != null && _give.isActiveAndEnabled ? _give.LargestPush : 0f;
            lock (_lock)
            {
                step = StepTally(index, name); step.Frames++; if (frameMs > 0f) step.FrameMs.Add(frameMs);
                step.OrganPush = Math.Max(step.OrganPush, push); if (push > 0.01f) step.OrganPushOver10++;
            }
            if (Time.unscaledTime >= _nextFind) { Find(); _nextFind = Time.unscaledTime + 2f; }
            Jumps(index, name);
            Census(index, name);
            _frames++;
            if (_frames % Math.Max(1, SampleEvery) == 0 && (_check == null || _check.IsCompleted))
            {
                Snapshot s = Take(index, name);
                if (s != null) _check = Task.Run(() => Check(s));
            }
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            lock (_lock) step.AuditMs += ms;
        }

        OrganGive _give;

        void Find()
        {
            if (_give == null) _give = FindAnyObjectByType<OrganGive>();
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
            {
                bool have = false;
                foreach (SoftDrawn d in _soft) if (d.Body == b) { have = true; break; }
                if (have) continue;
                MeshFilter f = b.GetComponent<MeshFilter>();
                Renderer r = b.GetComponent<Renderer>();
                if (f == null || r == null) continue;
                _soft.Add(new SoftDrawn { Body = b, Filter = f, Renderer = r, Id = b.GetInstanceID() });
            }
            if (_anatomy.Count > 0) return;
            var meshes = AnatomyMeshes(out string source);
            foreach (var (f, lining) in meshes) _anatomy.Add(new Anatomy { Filter = f, Lining = lining, Name = f.name });
            if (_anatomy.Count > 0) Debug.Log("[Surgeo] Clip audit: " + _anatomy.Count + " anatomy meshes (" + source + "), " + _soft.Count + " soft bodies.");
        }

        /// <summary>
        /// The scene's anatomy meshes, whatever the surgery: every MeshFilter with an <see cref="AnatomyPart"/> that is not
        /// soft (a wall is the lining), or, in a scene with none, the clearance's static meshes (the first the lining).
        /// </summary>
        public static List<(MeshFilter filter, bool lining)> AnatomyMeshes(out string source)
        {
            var list = new List<(MeshFilter, bool)>();
            var parts = FindObjectsByType<AnatomyPart>(FindObjectsSortMode.None);
            if (parts.Length > 0)
            {
                source = "anatomy parts";
                foreach (AnatomyPart p in parts)
                {
                    if (p.Role == AnatomyRole.Soft) continue;
                    MeshFilter f = p.GetComponent<MeshFilter>();
                    if (f != null) list.Add((f, p.Role == AnatomyRole.Wall));
                }
                return list;
            }
            source = "the clearance's static meshes, the first the lining";
            ScopeClearance clear = FindAnyObjectByType<ScopeClearance>();
            if (clear == null) return list;
            for (int i = 0; i < clear.Static.Count; i++)
                if (clear.Static[i] != null) list.Add((clear.Static[i], i == 0));
            return list;
        }

        static long Key(Vector3 p) => ((long)(Mathf.FloorToInt(p.x * 2000f) & 0x1FFFFF) << 42) | ((long)(Mathf.FloorToInt(p.y * 2000f) & 0x1FFFFF) << 21) | (long)(Mathf.FloorToInt(p.z * 2000f) & 0x1FFFFF);
        static Vec3 V(Vector3 v) => new Vec3(v.x, v.y, v.z);
        static Vector3 U(Vec3 v) => new Vector3(v.x, v.y, v.z);

        bool Visible(SoftDrawn d) => d.Body != null && d.Filter != null && d.Renderer != null && d.Body.isActiveAndEnabled && d.Renderer.enabled && d.Renderer.gameObject.activeInHierarchy;

        static int VersionOf(Mesh m)
        {
            int v = m.vertexCount;
            for (int s = 0; s < m.subMeshCount; s++) v += 7919 * (int)m.GetIndexCount(s);
            return v;
        }

        Snapshot Take(int index, string name)
        {
            var s = new Snapshot { Step = index, StepName = name, Time = Time.time };
            Bounds soft = default; bool any = false;
            foreach (SoftDrawn d in _soft)
            {
                if (!Visible(d)) continue;
                Mesh m = d.Filter.sharedMesh;
                if (m == null || !m.isReadable) continue;
                int version = VersionOf(m);
                if (m != d.Mesh || version != d.Version) { d.Mesh = m; d.Version = version; d.Tris = m.triangles; m.GetUVs(SoftBodyRenderer.RestPositionUVChannel, d.RestLocal); }
                m.GetVertices(d.Local);
                Matrix4x4 toWorld = d.Filter.transform.localToWorldMatrix;
                int n = d.Local.Count;
                var p = new Vec3[n];
                var key = new long[n];
                bool rest = d.RestLocal.Count == n;
                for (int i = 0; i < n; i++)
                {
                    Vector3 w = toWorld.MultiplyPoint3x4(d.Local[i]);
                    p[i] = V(w);
                    key[i] = rest ? Key(toWorld.MultiplyPoint3x4(d.RestLocal[i])) : i;
                    if (!any) { soft = new Bounds(w, Vector3.zero); any = true; } else soft.Encapsulate(w);
                }
                bool exempt = Exempt != null && Exempt(d.Body);
                s.Soft.Add((d, p, n, d.Tris, key, exempt));
            }
            if (!any) return null;
            soft.Expand(0.02f);
            foreach (Anatomy a in _anatomy)
            {
                if (a.Filter == null) continue;
                Renderer r = a.Filter.GetComponent<Renderer>();
                if (r != null && (!r.enabled || !r.gameObject.activeInHierarchy)) continue;
                if (r != null && !a.Lining && !r.bounds.Intersects(soft)) continue;
                Mesh m = a.Filter.sharedMesh;
                if (m == null || !m.isReadable) continue;
                int version = VersionOf(m);
                if (m != a.Mesh || version != a.Version) { a.Mesh = m; a.Version = version; a.Tris = m.triangles; }
                m.GetVertices(a.Local);
                Matrix4x4 toWorld = a.Filter.transform.localToWorldMatrix;
                int n = a.Local.Count;
                var p = new Vec3[n];
                for (int i = 0; i < n; i++) p[i] = V(toWorld.MultiplyPoint3x4(a.Local[i]));
                s.Static.Add((a, p, n, a.Tris));
            }
            foreach (LapInstrument inst in FindObjectsByType<LapInstrument>(FindObjectsSortMode.None)) ToolCapsules(inst, s.Tools);
            return s;
        }

        /// <summary>
        /// An instrument in a port (fully in): its cannula (kind 2, from the pivot to the cannula's end) and its shaft past
        /// the cannula to where its working end starts (kind 0: the jaws' hinge, 9 mm short of a hook's tip, 3 mm short of
        /// any other tip). The jaws and the hook's wire work on tissue and are not checked.
        /// </summary>
        static void ToolCapsules(LapInstrument inst, List<(Vec3, Vec3, float, int, string)> into)
        {
            if (inst == null || inst.Tip == null || !inst.gameObject.activeInHierarchy || inst.Tool == LapTool.VeressNeedle || inst.Tool == LapTool.Scope || inst.Tool == LapTool.Scalpel) return;
            Trocar port = inst.Port;
            if (port == null || !port.gameObject.activeInHierarchy || port.Insertion < 0.999f) return;
            Vector3 pivot = port.transform.position, axis = inst.transform.forward;
            float inside = port.Inside;
            into.Add((V(pivot + port.transform.forward * port.PivotDepth), V(pivot + port.transform.forward * inside), 0.5f * port.Diameter, 2, port.Label));
            float depth = Vector3.Dot(inst.Tip.position - pivot, axis);
            if (depth <= inside) return;
            Transform hinge = inst.JawA != null ? inst.JawA.parent : null;
            float work = hinge != null && hinge != inst.transform ? Vector3.Dot(hinge.position - pivot, axis) : inst.Tool == LapTool.Hook ? depth - 0.009f : depth - 0.003f;
            if (work > inside + 0.002f) into.Add((V(pivot + axis * inside), V(pivot + axis * work), inst.ShaftRadius, 0, inst.name));
        }

        // ------------------------------------------------------------------ the checks (workers)

        void Check(Snapshot s)
        {
            try
            {
                var tests = new MeshInsideTest[s.Static.Count];
                Parallel.For(0, s.Static.Count, i =>
                {
                    var (a, p, n, tris) = s.Static[i];
                    var t = new MeshInsideTest { Cell = a.Lining ? 0.015f : 0.01f };
                    t.Build(p, n, tris, tris.Length);
                    tests[i] = t;
                });
                var local = new Tally();
                local.Samples = 1;
                var rows = new List<string>();
                // The lining's gas side: the side most soft vertices lie on at the first look.
                if (!_liningSignKnown)
                {
                    for (int i = 0; i < s.Static.Count; i++)
                    {
                        if (!s.Static[i].a.Lining) continue;
                        double sum = 0; int count = 0;
                        foreach (var sd in s.Soft) for (int v = 0; v < sd.n; v += 7) { sum += tests[i].Winding(sd.p[v]); count++; }
                        float mean = count > 0 ? (float)(sum / count) : -1f;
                        _liningSign = mean >= 0f ? 1f : -1f;
                        _liningSignKnown = true;
                        Debug.Log("[Surgeo] Clip audit: the lining's mean winding over the soft bodies at the first look " + mean.ToString("0.00", CultureInfo.InvariantCulture) + " (the gas is where its winding is " + (_liningSign > 0 ? "over" : "under") + " " + (_liningSign > 0 ? "0.5" : "-0.5") + ").");
                    }
                }
                foreach (var sd in s.Soft)
                {
                    if (sd.exempt) continue;
                    SoftDrawn d = sd.d;
                    bool first = !d.BaseTaken;
                    var deep = new float[sd.n * s.Static.Count];
                    var side = new sbyte[sd.n * s.Static.Count];
                    Parallel.For(0, sd.n, v =>
                    {
                        Vec3 p = sd.p[v];
                        for (int i = 0; i < s.Static.Count; i++)
                        {
                            MeshInsideTest t = tests[i];
                            bool lining = s.Static[i].a.Lining;
                            if (p.x < t.Min.x || p.y < t.Min.y || p.z < t.Min.z || p.x > t.Max.x || p.y > t.Max.y || p.z > t.Max.z) { if (lining) { deep[v * s.Static.Count + i] = 0f; side[v * s.Static.Count + i] = 1; } continue; }
                            float w = t.Winding(p);
                            bool inside = lining ? !(w * _liningSign > 0.5f) : MathF.Abs(w) > 0.5f;
                            if (lining)
                            {
                                // The same side as at the last look unless it came near the lining on the way.
                                if (LiningFlipReach > 0f && d.LiningSide.TryGetValue((sd.key[v], i), out var last) && last.behind != inside &&
                                    t.NearestToSegment(last.p, p, LiningFlipReach, out _) == float.MaxValue)
                                {
                                    inside = last.behind;
                                    System.Threading.Interlocked.Increment(ref _sideKept);
                                }
                                side[v * s.Static.Count + i] = (sbyte)(inside ? 2 : 1);
                            }
                            if (!inside) continue;
                            float dist = t.Nearest(p, 0.05f, out _, out _);
                            deep[v * s.Static.Count + i] = dist == float.MaxValue ? 0.05f : dist;
                        }
                    });
                    for (int v = 0; v < sd.n; v++)
                        for (int i = 0; i < s.Static.Count; i++)
                            if (side[v * s.Static.Count + i] != 0) d.LiningSide[(sd.key[v], i)] = (sd.p[v], side[v * s.Static.Count + i] == 2);
                    for (int v = 0; v < sd.n; v++)
                        for (int i = 0; i < s.Static.Count; i++)
                        {
                            float dp = deep[v * s.Static.Count + i];
                            var k = (sd.key[v], i);
                            if (first) { if (dp > 0f) d.Base[k] = dp; continue; }
                            if (dp <= Tolerance) continue;
                            d.Base.TryGetValue(k, out float built);
                            Anatomy an = s.Static[i].a;
                            string what = d.Body.name + " vertex " + v + " in " + an.Name;
                            if (an.Lining)
                            {
                                local.Behind++; Tally.Max(ref local.WBehind, ref local.NBehind, dp, what);
                                if (dp > built + Tolerance) { local.BehindNew++; Tally.Max(ref local.WBehindNew, ref local.NBehindNew, dp - built, what); rows.Add(Row(s, "behind_lining", d.Body.name, "lining", dp, sd.p[v])); }
                            }
                            else
                            {
                                local.InOrgan++; Tally.Max(ref local.WInOrgan, ref local.NInOrgan, dp, what);
                                if (dp > built + Tolerance) { local.InOrganNew++; Tally.Max(ref local.WInOrganNew, ref local.NInOrganNew, dp - built, what); rows.Add(Row(s, "in_organ", d.Body.name, an.Name, dp, sd.p[v])); }
                            }
                        }
                    d.BaseTaken = true;
                    if (first)
                    {
                        int count = d.Base.Count; float most = 0f;
                        foreach (float f in d.Base.Values) most = MathF.Max(most, f);
                        Debug.Log("[Surgeo] Clip audit: " + d.Body.name + " at the first look has " + count + " vertex and mesh pairs inside the anatomy (as built, most " + (most * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm); the goal is none.");
                    }
                }
                // Soft against soft: each drawn vertex inside another soft body's drawn surface (a closed one: an open sheet
                // has no inside), counted as for the anatomy, against zero and deeper than at its first look.
                MeshInsideTest[] softTests = null;
                if (s.Soft.Count > 1 || s.Tools.Count > 0)
                {
                    softTests = new MeshInsideTest[s.Soft.Count];
                    Parallel.For(0, s.Soft.Count, i => { var t = new MeshInsideTest { Cell = 0.01f }; t.Build(s.Soft[i].p, s.Soft[i].n, s.Soft[i].tris, s.Soft[i].tris.Length); softTests[i] = t; });
                }
                if (s.Soft.Count > 1 && SoftAgainstSoft)
                {
                    var closed = new bool[s.Soft.Count];
                    for (int j = 0; j < s.Soft.Count; j++) closed[j] = OpenEdgeShare(s.Soft[j].tris) < 0.02f;
                    for (int a = 0; a < s.Soft.Count; a++)
                    {
                        var sa = s.Soft[a];
                        if (sa.exempt) continue;
                        for (int bi = 0; bi < s.Soft.Count; bi++)
                        {
                            if (bi == a || s.Soft[bi].exempt) continue;
                            MeshInsideTest t = softTests[bi];
                            SoftDrawn otherB = s.Soft[bi].d;
                            // Through its surface (open or closed): on the other side of the nearest triangle than first seen.
                            var sideNow = new sbyte[sa.n];
                            var sideDist = new float[sa.n];
                            Parallel.For(0, sa.n, v =>
                            {
                                Vec3 p = sa.p[v];
                                float dist = t.Nearest(p, SoftSideReach, out Vec3 near, out int tri);
                                if (tri < 0) return;
                                float side = Vec3.Dot(p - near, t.TriangleNormal(tri));
                                float nl2 = t.TriangleNormal(tri).LengthSq;
                                // Beside an edge (off the plane by less than half its distance): no side, as the solver.
                                if (dist > 1e-5f && side * side < 0.25f * dist * dist * nl2) { sideNow[v] = 2; return; }
                                sideNow[v] = (sbyte)(side >= 0f ? 1 : -1);
                                sideDist[v] = dist;
                            });
                            for (int v = 0; v < sa.n; v++)
                            {
                                var k = (sa.key[v], otherB.Id);
                                sbyte now = sideNow[v];
                                if (now == 0) { sa.d.SoftSide.Remove(k); continue; }
                                if (now == 2) { continue; }
                                if (!sa.d.SoftSide.TryGetValue(k, out bool front)) { sa.d.SoftSide[k] = now > 0; continue; }
                                if (front == (now > 0) || sideDist[v] < SoftThroughMin) continue;
                                local.SoftThrough++;
                                Tally.Max(ref local.WSoftThrough, ref local.NSoftThrough, sideDist[v], sa.d.Body.name + " vertex " + v + " through " + otherB.Body.name);
                                rows.Add(Row(s, "soft_through_soft", sa.d.Body.name, otherB.Body.name, sideDist[v], sa.p[v]));
                            }
                            if (!closed[bi]) continue;
                            var deep = new float[sa.n];
                            Parallel.For(0, sa.n, v =>
                            {
                                Vec3 p = sa.p[v];
                                if (p.x < t.Min.x || p.y < t.Min.y || p.z < t.Min.z || p.x > t.Max.x || p.y > t.Max.y || p.z > t.Max.z) return;
                                if (MathF.Abs(t.Winding(p)) <= 0.5f) return;
                                float dist = t.Nearest(p, 0.05f, out _, out _);
                                deep[v] = dist == float.MaxValue ? 0.05f : dist;
                            });
                            SoftDrawn other = s.Soft[bi].d;
                            for (int v = 0; v < sa.n; v++)
                            {
                                float dp = deep[v];
                                var k = (sa.key[v], other.Id);
                                if (!sa.d.SoftBaseTaken) { if (dp > 0f) sa.d.SoftBase[k] = dp; continue; }
                                if (dp <= Tolerance) continue;
                                sa.d.SoftBase.TryGetValue(k, out float built);
                                string what = sa.d.Body.name + " vertex " + v + " in " + other.Body.name;
                                local.SoftInSoft++; Tally.Max(ref local.WSoftInSoft, ref local.NSoftInSoft, dp, what);
                                if (dp > built + Tolerance) { local.SoftInSoftNew++; Tally.Max(ref local.WSoftInSoftNew, ref local.NSoftInSoftNew, dp - built, what); rows.Add(Row(s, "soft_in_soft", sa.d.Body.name, other.Body.name, dp, sa.p[v])); }
                            }
                        }
                        sa.d.SoftBaseTaken = true;
                    }
                }
                // Instruments: the soft drawn surfaces and the anatomy against each shaft and cannula.
                if (s.Tools.Count > 0)
                {
                    foreach (var (a, b, r, kind, name) in s.Tools)
                    {
                        for (int i = 0; i < s.Soft.Count; i++)
                        {
                            float dist = softTests[i].NearestToSegment(a, b, r, out Vec3 near);
                            if (dist == float.MaxValue) continue;
                            float depth = r - dist;
                            if (depth <= Tolerance) continue;
                            string what = s.Soft[i].d.Body.name + " in " + name + (kind == 2 ? "'s cannula" : "'s shaft");
                            local.SoftInTool++; Tally.Max(ref local.WSoftInTool, ref local.NSoftInTool, depth, what);
                            rows.Add(Row(s, kind == 2 ? "soft_in_cannula" : "soft_in_shaft", s.Soft[i].d.Body.name, name, depth, near));
                        }
                        if (kind != 0) continue;
                        // Past the cannula (5 mm on: the lining round its end is pierced by it).
                        Vec3 from = a + (b - a).Normalized * MathF.Min(0.005f, (b - a).Length);
                        for (int i = 0; i < s.Static.Count; i++)
                        {
                            float dist = tests[i].NearestToSegment(from, b, r, out Vec3 near);
                            if (dist == float.MaxValue) continue;
                            float depth = r - dist;
                            if (depth <= Tolerance) continue;
                            string what = s.Static[i].a.Name + " in " + name + "'s shaft";
                            local.AnatomyInTool++; Tally.Max(ref local.WAnatomyInTool, ref local.NAnatomyInTool, depth, what);
                            rows.Add(Row(s, "anatomy_in_shaft", s.Static[i].a.Name, name, depth, near));
                        }
                    }
                }
                lock (_lock)
                {
                    StepTally(s.Step, s.StepName).Add(local);
                    foreach (string row in rows) Write(s.Step, row.Split(',')[2], row);
                }
            }
            catch (Exception e) { Debug.LogWarning("[Surgeo] Clip audit: a check failed (" + e.GetType().Name + ": " + e.Message + ")."); }
        }

        static string Row(Snapshot s, string kind, string body, string inName, float depth, Vec3 at)
            => s.Time.ToString("0.00", CultureInfo.InvariantCulture) + "," + s.Step + "," + kind + "," + body.Replace(',', ' ') + "," + inName.Replace(',', ' ') + "," + (depth * 1000f).ToString("0.00", CultureInfo.InvariantCulture) + "," +
               at.x.ToString("0.0000", CultureInfo.InvariantCulture) + "," + at.y.ToString("0.0000", CultureInfo.InvariantCulture) + "," + at.z.ToString("0.0000", CultureInfo.InvariantCulture);

        // ------------------------------------------------------------------ every frame (main thread)

        void Jumps(int index, string name)
        {
            float dt = Mathf.Max(1e-4f, Time.deltaTime);
            float fast = JumpSpeed * dt, sudden = JumpMm * 0.001f;
            // In the cavity only (the lining's bounds and 1 cm): a specimen carried out through a port and away is moved
            // by the script, fast, outside the patient (the appendix in its bag, 2058 vertices a frame, run bk8, step 13).
            Bounds cavity = default;
            bool hasCavity = false;
            foreach (Anatomy a in _anatomy)
                if (a.Lining && a.Filter != null && a.Filter.TryGetComponent(out Renderer lr)) { if (!hasCavity) cavity = lr.bounds; else cavity.Encapsulate(lr.bounds); hasCavity = true; }
            if (hasCavity) cavity.Expand(0.02f);
            foreach (SoftDrawn d in _soft)
            {
                if (!Visible(d)) { d.History = 0; continue; }
                Mesh m = d.Filter.sharedMesh;
                if (m == null || !m.isReadable) continue;
                m.GetVertices(d.Local);
                int n = d.Local.Count;
                Matrix4x4 toWorld = d.Filter.transform.localToWorldMatrix;
                if (n != d.PrevCount) { d.Prev = new Vector3[n]; d.Prev2 = new Vector3[n]; d.PrevCount = n; d.History = 0; }
                int jumps = 0; float most = 0f; int at = -1;
                for (int i = 0; i < n; i++)
                {
                    Vector3 w = toWorld.MultiplyPoint3x4(d.Local[i]);
                    if (d.History >= 2 && (!hasCavity || cavity.Contains(w) || cavity.Contains(d.Prev[i])))
                    {
                        Vector3 move = w - d.Prev[i], before = d.Prev[i] - d.Prev2[i];
                        float change = (move - before).magnitude, speed = move.magnitude;
                        float over = Mathf.Max(change - sudden, speed - fast);
                        if (over > 0f) { jumps++; if (Mathf.Max(change, speed) > most) { most = Mathf.Max(change, speed); at = i; } }
                    }
                    d.Prev2[i] = d.Prev[i];
                    d.Prev[i] = w;
                }
                d.History = Mathf.Min(d.History + 1, 2);
                if (jumps > 0)
                {
                    lock (_lock)
                    {
                        Tally t = StepTally(index, name);
                        t.Jumps += jumps;
                        Tally.Max(ref t.WJump, ref t.NJump, most, d.Body.name + " vertex " + at);
                        // One row a body a frame: how many of its vertices jumped (in the "in" column) and the worst.
                        Vector3 w = d.Prev[at];
                        Write(index, "jump", Time.time.ToString("0.00", CultureInfo.InvariantCulture) + "," + index + ",jump," + d.Body.name.Replace(',', ' ') + "," + jumps + " vertices (worst " + at + ")," +
                              (most * 1000f).ToString("0.00", CultureInfo.InvariantCulture) + "," + w.x.ToString("0.0000", CultureInfo.InvariantCulture) + "," + w.y.ToString("0.0000", CultureInfo.InvariantCulture) + "," + w.z.ToString("0.0000", CultureInfo.InvariantCulture));
                    }
                }
            }
        }

        void Census(int index, string name)
        {
            foreach (SoftDrawn d in _soft)
            {
                if (!Visible(d) || Time.time < d.NextCensus) continue;
                d.NextCensus = Time.time + 1f;
                SoftBodyState s = d.Body.State;
                if (s == null) continue;
                var vols = new List<float>(s.Volume.Count);
                for (int i = 0; i < s.Volume.Count; i++) vols.Add(Mathf.Abs(s.Volume.Items[i].RestVolume));
                vols.Sort();
                float median = vols.Count > 0 ? vols[vols.Count / 2] : 0f;
                int inverted = 0;
                for (int i = 0; i < s.Volume.Count; i++)
                {
                    var c = s.Volume.Items[i];
                    if (c.RestVolume == 0f || Mathf.Abs(c.RestVolume) < 0.1f * median) continue;
                    float sixV = Vec3.Dot(s.Positions[c.B] - s.Positions[c.A], Vec3.Cross(s.Positions[c.C] - s.Positions[c.A], s.Positions[c.D] - s.Positions[c.A]));
                    if (sixV != 0f && (sixV > 0f) != (c.RestVolume > 0f)) inverted++;
                }
                float longest = 0f;
                for (int i = 0; i < s.Distance.Count; i++)
                {
                    var c = s.Distance.Items[i];
                    if (c.Type == DistanceConstraintType.Bend || c.RestLength <= ConstraintKernels.MinLength) continue;
                    longest = Mathf.Max(longest, Vec3.Distance(s.Positions[c.A], s.Positions[c.B]) - c.RestLength);
                }
                longest *= d.Body.SimToWorldScale;
                lock (_lock)
                {
                    Tally t = StepTally(index, name);
                    if (inverted > t.Inverted) { t.Inverted = inverted; t.NInverted = d.Body.name; }
                    Tally.Max(ref t.Extension, ref t.NExtension, longest, d.Body.name);
                }
            }
        }

        // ------------------------------------------------------------------ output

        void FlushStep(int index)
        {
            lock (_lock)
            {
                if (!_steps.TryGetValue(index, out Tally t)) return;
                Debug.Log("[Surgeo] Clip audit step " + index + " '" + t.Name + "': " + t.Line() + "; lining sides kept (no lining within " + (LiningFlipReach * 1000f).ToString("0", CultureInfo.InvariantCulture) + " mm of the way) " + System.Threading.Interlocked.Exchange(ref _sideKept, 0) + ".");
            }
        }

        public void Finish()
        {
            if (_done) return;
            _done = true;
            try { _check?.Wait(10000); } catch { }
            if (_phaseSeen != int.MinValue) FlushStep(_phaseSeen);
            var total = new Tally { Name = "total" };
            var json = new StringBuilder("{\"steps\":[");
            bool firstStep = true;
            lock (_lock)
            {
                var keys = new List<int>(_steps.Keys); keys.Sort();
                foreach (int k in keys) { total.Add(_steps[k]); if (!firstStep) json.Append(','); json.Append(_steps[k].Json(k)); firstStep = false; }
            }
            json.Append("],\"total\":").Append(total.Json(-1)).Append('}');
            Debug.Log("[Surgeo] Clip audit total: " + total.Line() + ".");
            try
            {
                File.WriteAllText(Path.Combine(OutputFolder, "clip_audit.json"), json.ToString());
                _csv?.Flush(); _csv?.Dispose(); _csv = null;
            }
            catch (Exception e) { Debug.LogWarning("[Surgeo] Clip audit: could not write the summary (" + e.Message + ")."); }
        }

        void OnApplicationQuit() => Finish();
        void OnDestroy() { Finish(); if (Instance == this) Instance = null; }
    }
}

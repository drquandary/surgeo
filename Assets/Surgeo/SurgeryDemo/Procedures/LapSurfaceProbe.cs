using System.Collections.Generic;
using System.IO;
using System.Text;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// What the picture shows passing through what (with the tool probe, player flag -surgeo-lap-tool-check [folder]).
    /// At the end of a frame once SampleEvery physics steps have passed it measures, against the surfaces as they are drawn now:
    ///   * each instrument in a port as capsules: its cannula past the wall, its shaft from the cannula's end to where the
    ///     working end starts (the jaws' hinge, the hook's wire, the last 3 mm of a tube), and its working end (each jaw
    ///     from the hinge to its tip, the hook's wire), against every soft body's drawn mesh (the gall bladder, the
    ///     ducts, the appendix, the bowel): how far the drawn surface comes inside the capsule (the capsule's radius
    ///     less the least distance from its axis to a triangle; the radius when the axis crosses the surface). The
    ///     jaws against the tissue they hold are counted apart (a grasp pinches it);
    ///   * each soft body's drawn vertices against the static anatomy as drawn: the clearance field (the organs as built,
    ///     to about a voxel) finds the vertices in an organ or behind the lining, and the organ's or the lining's drawn
    ///     mesh (pushed by the organ give, dented, blended) says how deep: behind its nearest triangle, along its normal;
    ///     less how deep the same vertex lay at the first look (the body as built: a fold's root under the lining).
    /// The tool probe's own counts check the shafts against the clearance field (particles, organs as built), which
    /// did not see a shaft in a hollow organ's lumen (far from every particle) nor the jaws: a grasper's shaft went
    /// through the gall bladder with "in a soft body 0". Logs at the end of every step and at the end; writes
    /// lap_surface_check.csv (one row per event deeper than 1 mm).
    /// </summary>
    [DefaultExecutionOrder(400)]
    public sealed class LapSurfaceProbe : MonoBehaviour
    {
        public LapSurgeonBase Surgeon;
        public string OutputFolder;
        [Tooltip("Measure every this many physics steps.")]
        public int SampleEvery = 5;
        [Tooltip("A shaft, jaw or cannula counts when the drawn surface comes more than this (m) inside it.")]
        public float Tolerance = 0.001f;
        [Tooltip("The jaws in the tissue they hold count beyond this (m).")]
        public float HeldTolerance = 0.002f;
        [Tooltip("A soft body counts inside a static organ or behind the lining beyond this (m; the field's voxel).")]
        public float StaticTolerance = 0.003f;

        sealed class Tally
        {
            public int Samples, Shaft, JawsFree, JawsHeld, Cannula, InOrgan, BehindLining, Impossible, GasLost, BehindUnref;
            public float WShaft, WJawsFree, WJawsHeld, WCannula, WInOrgan, WBehind;
            public string NShaft = "", NJawsFree = "", NJawsHeld = "", NCannula = "", NInOrgan = "", NBehind = "";
            // option C: per world tissue, the samples with a point deeper than the tolerance and the worst depth (m), in an organ and behind the lining.
            public readonly Dictionary<string, (int n, float worst)> WorldIn = new Dictionary<string, (int, float)>(), WorldBehind = new Dictionary<string, (int, float)>();
            public float WorstInDepth, WorstBehindDepth;
            public string WorstInText = "", WorstBehindText = "";
            public int WorldSkipped;
            public float WorstExempt; public string WorstExemptText = "";
            public readonly HashSet<string> SkippedOrgans = new HashSet<string>();

            static void Bump(Dictionary<string, (int n, float worst)> d, string k, float depth, int samples)
            {
                d.TryGetValue(k, out var have);
                d[k] = (have.n + samples, Mathf.Max(have.worst, depth));
            }
            public void CountWorld(Dictionary<string, (int n, float worst)> d, string k, float depth) => Bump(d, k, depth, 1);

            void AddWorld(Tally t)
            {
                foreach (var kv in t.WorldIn) Bump(WorldIn, kv.Key, kv.Value.worst, kv.Value.n);
                foreach (var kv in t.WorldBehind) Bump(WorldBehind, kv.Key, kv.Value.worst, kv.Value.n);
                if (t.WorstInDepth > WorstInDepth) { WorstInDepth = t.WorstInDepth; WorstInText = t.WorstInText; }
                if (t.WorstBehindDepth > WorstBehindDepth) { WorstBehindDepth = t.WorstBehindDepth; WorstBehindText = t.WorstBehindText; }
                if (t.WorstExempt > WorstExempt) { WorstExempt = t.WorstExempt; WorstExemptText = t.WorstExemptText; }
                WorldSkipped += t.WorldSkipped;
                foreach (string o in t.SkippedOrgans) SkippedOrgans.Add(o);
            }

            static string Per(Dictionary<string, (int n, float worst)> d)
            {
                if (d.Count == 0) return "none";
                var b = new StringBuilder();
                foreach (var kv in d) b.Append(b.Length > 0 ? ", " : "").Append(kv.Key).Append(" ").Append(kv.Value.n).Append(" samples, worst ").Append((kv.Value.worst * 1000f).ToString("0.0")).Append(" mm");
                return b.ToString();
            }

            /// <summary>New detail line for world tissues (regress.py does not read it); "" when there is nothing to say.</summary>
            public string WorldLine()
            {
                if (WorldIn.Count == 0 && WorldBehind.Count == 0 && WorldSkipped == 0 && WorstInText.Length == 0 && WorstBehindText.Length == 0) return "";
                return "world tissues (points deeper than 3 mm past their as-built depth, per tissue): in an organ [" + Per(WorldIn) + "]; behind the lining [" + Per(WorldBehind) +
                       "]; in-organ points skipped because the world holds that organ as particles (left to its own overlap statistics) " + WorldSkipped + (SkippedOrgans.Count > 0 ? " (" + string.Join(", ", SkippedOrgans) + ")" : "") +
                       "; worst in-organ point: " + (WorstInText.Length > 0 ? WorstInText : "none") + "; worst behind-lining point: " + (WorstBehindText.Length > 0 ? WorstBehindText : "none");
            }

            public void Add(Tally t)
            {
                AddWorld(t);
                Samples += t.Samples; Shaft += t.Shaft; JawsFree += t.JawsFree; JawsHeld += t.JawsHeld; Cannula += t.Cannula; InOrgan += t.InOrgan; BehindLining += t.BehindLining; Impossible += t.Impossible; GasLost += t.GasLost; BehindUnref += t.BehindUnref;
                Max(ref WShaft, ref NShaft, t.WShaft, t.NShaft); Max(ref WJawsFree, ref NJawsFree, t.WJawsFree, t.NJawsFree); Max(ref WJawsHeld, ref NJawsHeld, t.WJawsHeld, t.NJawsHeld);
                Max(ref WCannula, ref NCannula, t.WCannula, t.NCannula); Max(ref WInOrgan, ref NInOrgan, t.WInOrgan, t.NInOrgan); Max(ref WBehind, ref NBehind, t.WBehind, t.NBehind);
            }

            public static void Max(ref float w, ref string n, float v, string what) { if (v > w) { w = v; n = what; } }
            static string W(float m, string n) => (m * 1000f).ToString("0.0") + " mm" + (n.Length > 0 ? ", " + n : "");
            public string Line() =>
                Samples + " samples: a shaft in a soft body's drawn surface " + Shaft + " (most " + W(WShaft, NShaft) + "); jaws in soft tissue they do not hold " + JawsFree +
                " (most " + W(WJawsFree, NJawsFree) + "); jaws in the tissue they hold, more than 2 mm, " + JawsHeld + " (most " + W(WJawsHeld, NJawsHeld) + "); a cannula in a soft body " + Cannula +
                " (most " + W(WCannula, NCannula) + "); a soft body drawn inside a static organ, more than 3 mm, " + InOrgan + " (most " + W(WInOrgan, NInOrgan) + "); behind the lining, more than 3 mm, " +
                BehindLining + " (most " + W(WBehind, NBehind) + "); readings deeper than the organ can hold, not counted, " + Impossible +
                "; behind the lining with the clearance grid's gas leaked out of the body, not counted, " + GasLost +
                "; behind the lining at world points lying more than 3.5 mm behind it at rest (the tissue's own volume in the cavity reference), not counted, " + BehindUnref +
                "; worst excursion beyond its rest baseline at those exempt points " + (WorstExempt * 1000f).ToString("0.0") + " mm" + (WorstExemptText.Length > 0 ? " (" + WorstExemptText + ")" : "");
        }

        public struct Capsule { public Vector3 A, B; public float R; public int Kind; } // Kind 0 shaft, 1 working end, 2 cannula

        sealed class Drawn
        {
            public SoftBodyObject Body;
            public MeshFilter Filter;
            public bool KindKnown;
            public LayeredTissueRenderer Layered;
            public SolidTissueRenderer Solid;
            public Renderer Renderer;
            public Mesh Mesh;
            public int[] Tris = new int[0];
            public int TriVersion = -1;
            public readonly List<Vector3> Local = new List<Vector3>(4096);
            public Vector3[] World = new Vector3[0];
            public int Count;
            public Bounds Box;
            // How deep each vertex lay in the static anatomy at the first look (the body as built: a fold's root under
            // the lining, a duct's end at its junction): only what goes deeper than that counts.
            public float[] Base;
            public readonly Dictionary<(long, string), float> BaseAt = new Dictionary<(long, string), float>();
            // Each drawn vertex's rest place (world; the renderers keep it in a uv channel): the material point it draws,
            // whatever its number.
            public readonly List<Vector3> RestLocal = new List<Vector3>(4096);
            public Vector3[] RestWorld = new Vector3[0];
            public int RestCount;
            // Each vertex's last measure in the static anatomy: where it was, the organ ("" the lining, null none), the depth, the sample.
            public Vector3[] LastAt = new Vector3[0];
            public float[] LastDepth = new float[0];
            public string[] LastOrgan = new string[0];
            public int[] LastSample = new int[0];
        }

        Tally _step = new Tally(), _total = new Tally();
        int _phase = -1, _tick, _sampledAt;
        string _phaseName = "";
        bool _done;
        StreamWriter _csv;
        readonly List<Drawn> _drawn = new List<Drawn>();
        readonly List<Capsule> _caps = new List<Capsule>(8);
        int _explained;
        readonly List<SoftBodyObject> _held = new List<SoftBodyObject>(4);
        readonly Dictionary<Transform, (Vector3 a, Vector3 b, float r)> _jawShape = new Dictionary<Transform, (Vector3, Vector3, float)>();
        float _nextFind;
        // The static meshes as drawn, per sample when a soft body's vertex is found in them (world triangles in 1 cm cells).
        sealed class StaticDrawn
        {
            public MeshFilter Filter;
            public float MaxDepth = -1f;
            public int Sample = -1;
            public Vector3[] World = new Vector3[0];
            public int[] Tris = new int[0];
            public Mesh TriMesh;
            public int TriVersion = -1;
            public readonly Dictionary<long, List<int>> Cells = new Dictionary<long, List<int>>();
            public readonly List<Vector3> Local = new List<Vector3>(8192);
            public int[] Stamp = new int[0];
            // The triangles near the soft bodies and their vertices, for the mesh and the region they were found for.
            public readonly List<int> Region = new List<int>(4096);
            public readonly List<int> RegionVerts = new List<int>(4096);
            public bool[] Mark = new bool[0];
            public Mesh RegionMesh;
            public int RegionVersion = -1;
            public Bounds RegionBox;
        }
        readonly Dictionary<string, StaticDrawn> _static = new Dictionary<string, StaticDrawn>();
        StaticDrawn _lining;
        int _sampleIndex;
        bool[] _leavingMask;
        Bounds _queryBox;
        int _query;
        float _staticKey = float.NaN;
        readonly Dictionary<Mesh, int[]> _trisOf = new Dictionary<Mesh, int[]>();
        readonly Dictionary<Mesh, int> _trisVersion = new Dictionary<Mesh, int>();
        // 5 mm cells: the nearest triangle of a point in tissue is mostly found in the 27 cells round it (1 cm cells held
        // 4 times the triangles to test).
        const float StaticCell = 0.005f;

        void Start()
        {
            try
            {
                if (!string.IsNullOrEmpty(OutputFolder))
                {
                    Directory.CreateDirectory(OutputFolder);
                    _csv = new StreamWriter(Path.Combine(OutputFolder, "lap_surface_check.csv"), false, new UTF8Encoding(false));
                    _csv.WriteLine("time,step,kind,what,in,depth_mm,x,y,z,from_end_mm,as_built_mm,base_mm,moved_mm,holds");
                }
            }
            catch (System.Exception e) { Debug.LogWarning("[Surgeo] Surface probe: no csv (" + e.Message + ")."); }
        }

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (Surgeon != null && !_done && Surgeon.ScriptedRunActive) _tick++;
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapSurfaceProbe FixedUpdate", fcStart); }
        }

        /// <summary>
        /// Samples at the end of the frame, after everything that moves a drawn surface (the physics, the organ give, the
        /// wall dents, the static boundary, the renderers): what the picture shows. In a physics step (FixedUpdate) it had
        /// read the generic renderer's bodies (the soft ileum) as their step left them, before the boundary of the frame,
        /// a state never drawn when a frame takes two physics steps (l64).
        /// </summary>
        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (Surgeon == null || _done) return;
                if (!Surgeon.ScriptedRunActive)
                {
                    if (Surgeon.ScriptedRunFinished) Finish();
                    return;
                }
                if (Surgeon.PhaseIndex != _phase) { Flush(); _phase = Surgeon.PhaseIndex; _phaseName = Surgeon.Phase; }
                if (_tick - _sampledAt < Mathf.Max(1, SampleEvery)) return;
                _sampledAt = _tick;
                if (Time.time >= _nextFind) { Find(); _nextFind = Time.time + 2f; }
                ScopeClearance clear = Surgeon.Director != null ? Surgeon.Director.Clearance : null;
                long cost = FrameCost.Begin();
                Sample(clear);
                FrameCost.End("Surface probe", cost);
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapSurfaceProbe LateUpdate", fcStart); }
        }

        void Find()
        {
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
            {
                bool have = false;
                foreach (Drawn d in _drawn) if (d.Body == b) { have = true; break; }
                if (have) continue;
                MeshFilter f = b.GetComponent<MeshFilter>();
                Renderer r = b.GetComponent<Renderer>();
                if (f == null || r == null) continue;
                _drawn.Add(new Drawn { Body = b, Filter = f, Renderer = r });
            }
        }

        // The clearance grid's first gas (voxels): once its flood holds over 4 times that, it has leaked out of the body
        // (the lining flat when the gas goes out: 22 l against 2 to 3.4 in every case, w10-w15), the lining's side is not
        // known and a point in the abdomen reads as behind the lining (the ileocaecal junction at rest, 25.4 mm, inside the
        // cavity by a ray to the umbilicus: A9's samples in steps 15-17, w15appa9). Those samples are counted apart.
        int _gasFirst;
        // Per world tissue: the baseline (m) of each (point, organ) read, kept; and the largest one, for the "as built" line.
        // A world tissue's own volume was taken out of the statics to become particles, so the lining reference (the gas
        // cavity's shape) reads its inside as wall. A point whose rest place is more than this behind the reference is not
        // measured against the lining (it is measured against a hole shaped like itself).
        int _liningBaseSample = -1;
        const float UnreferencedBase = 0.0035f, BorderlineBase = 0.0025f;

        /// <summary>Every strided point's rest depth behind the lining reference, all at once (independent of motion), logged per tissue.</summary>
        void LiningBaselines(ScopeClearance clear, WorldTissue wt, WorldBase wbase, int every)
        {
            int np = wt.PointCount;
            var lb = new float[np];
            for (int k = 0; k < np; k++) lb[k] = -1f;
            int unref = 0, border = 0, n = 0, worst = -1;
            float max = 0f;
            for (int i = 0; i < np; i += every)
            {
                float b = Mathf.Max(0f, RefDepth(_lining, wt.RestPoint(i)));
                lb[i] = b; n++;
                if (b > UnreferencedBase) unref++; else if (b >= BorderlineBase) border++;
                if (b > max) { max = b; worst = i; }
            }
            wbase.Lining = lb;
            Debug.Log("[Surgeo] Surface probe: " + unref + " points of " + wt.name + " lie > 3.5 mm behind the lining at rest (its own volume in the cavity reference); they are not counted in behind_lining. " + border + " more lie 2.5 to 3.5 mm (counted). Of " + n + " points read, the largest lining baseline is " + (max * 1000f).ToString("0.0") + " mm" + (worst >= 0 ? " (point " + worst + ", rest place " + ClassOf(clear, wt.RestPoint(worst)) + ")" : "") + ".");
        }

        sealed class WorldBase
        {
            public readonly Dictionary<(int, string), float> At = new Dictionary<(int, string), float>();
            public float Max; public int MaxPoint = -1; public string MaxOrgan = ""; public string MaxRestClass = ""; public float[] Lining;   // per point (strided; -1 not read): its rest place's depth behind the lining reference, all at first use
        }
        readonly Dictionary<WorldTissue, WorldBase> _worldBase = new Dictionary<WorldTissue, WorldBase>();
        // Static organs the world holds as particles (by name; rebuilt when the set of world tissues changes).
        readonly Dictionary<string, bool> _heldByWorld = new Dictionary<string, bool>();
        int _heldByWorldCount = -1;

        /// <summary>True when the world holds this static organ as particles: it claims it (DissectWorld.ClaimsStatic: the liver and the other organs it simulates), or a world tissue is it (same name or FJ id). Its as-built mesh does not say where it is: the particles give way.</summary>
        bool HeldByWorld(string organ)
        {
            if (WorldTissue.All.Count != _heldByWorldCount) { _heldByWorld.Clear(); _heldByWorldCount = WorldTissue.All.Count; }
            if (_heldByWorld.TryGetValue(organ, out bool known)) return known;
            bool held = DissectWorld.ClaimsStatic(organ);
            string fj = FjId(organ);
            foreach (WorldTissue t in WorldTissue.All)
            {
                if (held) break;
                if (t == null) continue;
                if (string.Equals(organ, t.name, System.StringComparison.OrdinalIgnoreCase) || string.Equals(organ, t.TissueName, System.StringComparison.OrdinalIgnoreCase)) held = true;
                else if (fj.Length > 0 && (FjId(t.name) == fj || FjId(t.TissueName) == fj)) held = true;
            }
            _heldByWorld[organ] = held;
            return held;
        }

        /// <summary>The FJ id in a name ("FJ2817"), or "".</summary>
        static string FjId(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            int k = name.IndexOf("FJ", System.StringComparison.Ordinal);
            if (k < 0) return "";
            int e = k + 2;
            while (e < name.Length && char.IsDigit(name[e])) e++;
            return e > k + 2 ? name.Substring(k, e - k) : "";
        }

        static string ClassOf(ScopeClearance clear, Vector3 p)
        {
            int w = clear.Where(p);
            if (w == 0) return "clear (gas)";
            if (w == 1) return "on a surface voxel";
            if (w == 2) { string o = clear.OrganAt(p); return o.Length > 0 ? "in organ " + o : "behind the lining (wall)"; }
            return "unknown";
        }

        /// <summary>
        /// The worst world point of a sample, for the step's detail line: its class now and at its rest place, how far it
        /// has moved from rest, and the depths that made the count (drawn static mesh now, less the baseline from the
        /// organ's reference shape; the reference shape's depth at the point now and at rest, mm). A point under 3 mm from
        /// rest and counted deep would be a baseline or frame artefact, not tissue that went there.
        /// </summary>
        string WorldWorst(ScopeClearance clear, WorldTissue wt, string wname, int i, float counted, float raw, float baseDepth, string organ)
        {
            Vector3 p = wt.PointNow(i), r = wt.RestPoint(i);
            StaticDrawn sd = organ.Length > 0 ? (_static.TryGetValue(organ, out StaticDrawn f) ? f : null) : _lining;
            float refNow = sd != null ? RefDepth(sd, p) : float.NaN, refRest = sd != null ? RefDepth(sd, r) : float.NaN;
            Transform patient = Surgeon.Director != null ? Surgeon.Director.Patient : null;
            Vector3 c = patient != null ? patient.InverseTransformPoint(p) : p;
            return wname + " point " + i + " of " + wt.PointCount + " at " + c.ToString("F3") + ": counted " + (counted * 1000f).ToString("0.0") + " mm (drawn " + (raw * 1000f).ToString("0.0") + " less baseline " + (baseDepth * 1000f).ToString("0.0") +
                   "); now " + ClassOf(clear, p) + ", at rest " + ClassOf(clear, r) + ", moved from rest " + (Vector3.Distance(p, r) * 1000f).ToString("0.0") + " mm; reference shape depth now " + (refNow * 1000f).ToString("0.0") + " mm, at rest " + (refRest * 1000f).ToString("0.0") + " mm";
        }

        void Sample(ScopeClearance clear)
        {
            _step.Samples++;
            bool gasLost = false;
            if (clear != null && clear.GasKnown)
            {
                if (_gasFirst == 0 && clear.GasVoxels > 0) _gasFirst = clear.GasVoxels;
                gasLost = _gasFirst > 0 && clear.GasVoxels > 4 * _gasFirst;
            }
            // The drawn soft bodies now (world).
            foreach (Drawn d in _drawn) Refresh(d);
            long costTools = FrameCost.Begin();
            float shaft = 0f, jawsFree = 0f, jawsHeld = 0f, cannula = 0f;
            string nShaft = "", nFree = "", nHeld = "", nCannula = "";
            foreach (LapInstrument inst in Surgeon.Tools)
            {
                if (!Capsules(inst)) continue;
                Surgeon.HeldBy(inst, _held);
                foreach (Drawn d in _drawn)
                {
                    if (d.Count == 0) continue;
                    bool held = _held.Contains(d.Body);
                    foreach (Capsule c0 in _caps)
                    {
                        Capsule c = c0;
                        // Tissue the jaws hold bunches at their root: for a held body the shaft is checked up to 6 mm
                        // short of the jaws' hinge (the clevis is part of the jaws; tissue deep in them met it, c35).
                        if (held && c.Kind == 0 && inst.JawA != null)
                        {
                            Vector3 ab = c.B - c.A;
                            float len = ab.magnitude;
                            if (len <= 0.007f) continue;
                            c.B = c.A + ab * ((len - 0.006f) / len);
                        }
                        float depth = Depth(c, d, out Vector3 at);
                        if (depth <= 0f) continue;
                        string what = inst.name + " in " + d.Body.name;
                        if (c.Kind == 0) { if (depth > shaft) { shaft = depth; nShaft = what; } }
                        else if (c.Kind == 2) { if (depth > cannula) { cannula = depth; nCannula = (inst.Port != null ? inst.Port.name : "cannula") + " in " + d.Body.name; } }
                        else if (held) { if (depth > jawsHeld) { jawsHeld = depth; nHeld = what; } }
                        else if (depth > jawsFree) { jawsFree = depth; nFree = what; }
                        float tol = c.Kind == 1 && held ? HeldTolerance : Tolerance;
                        if (depth > tol)
                        {
                            Vector3 ab = c.B - c.A;
                            float fromEnd = ab.magnitude - Vector3.Dot(at - c.A, ab.sqrMagnitude > 1e-12f ? ab.normalized : Vector3.forward);
                            Row(c.Kind == 0 ? "shaft" : c.Kind == 2 ? "cannula" : held ? "jaws held" : "jaws", c.Kind == 2 && inst.Port != null ? inst.Port.name : inst.name, d.Body.name, depth, at, fromEnd);
                        }
                    }
                }
            }
            if (shaft > Tolerance) _step.Shaft++;
            if (jawsFree > Tolerance) _step.JawsFree++;
            if (jawsHeld > HeldTolerance) _step.JawsHeld++;
            if (cannula > Tolerance) _step.Cannula++;
            Tally.Max(ref _step.WShaft, ref _step.NShaft, shaft, nShaft);
            Tally.Max(ref _step.WJawsFree, ref _step.NJawsFree, jawsFree, nFree);
            Tally.Max(ref _step.WJawsHeld, ref _step.NJawsHeld, jawsHeld, nHeld);
            Tally.Max(ref _step.WCannula, ref _step.NCannula, cannula, nCannula);
            FrameCost.End("Surface probe tools", costTools);

            // The soft bodies against the static anatomy.
            if (clear == null || !clear.GasKnown) return;
            long costOrgans = FrameCost.Begin();
            _sampleIndex++;
            MapStatic(clear);
            float blendKey = 0f;
            if (Surgeon.Director != null)
            {
                if (Surgeon.Director.Insufflation != null) blendKey += 1e6f * Surgeon.Director.Insufflation.Weight;
                if (Surgeon.Director.TableTilt != null) blendKey += 3e6f * Surgeon.Director.TableTilt.Weight;
                foreach (MeshBlend m in Surgeon.Director.Moves) if (m != null) blendKey += 7e6f * m.Weight;
            }
            float staticKey = OrganGive.Writes + blendKey;
            // Every 10th sample all again (a wall dent writes the lining without the organ give).
            bool staticSame = staticKey == _staticKey && _sampleIndex % 10 != 0;
            _staticKey = staticKey;
            // Only the static triangles near the drawn soft bodies are looked at (all of the lining's, every sample, had
            // cost 100 to 200 ms a sample, c27).
            bool anyBox = false;
            foreach (Drawn d in _drawn)
            {
                if (d.Count == 0) continue;
                if (!anyBox) { _queryBox = d.Box; anyBox = true; }
                else _queryBox.Encapsulate(d.Box);
            }
            // option C: the world's data tissues (their surface points) in the box too
            foreach (WorldTissue wt in WorldTissue.All)
            {
                if (wt == null || !wt.Ready || wt.PointCount == 0) continue;
                var wb = new Bounds(wt.PointNow(0), Vector3.zero);
                for (int i = 0; i < wt.PointCount; i += 7) wb.Encapsulate(wt.PointNow(i));
                if (!anyBox) { _queryBox = wb; anyBox = true; } else _queryBox.Encapsulate(wb);
            }
            _queryBox.Expand(2f * 0.025f);
            float inOrgan = 0f, behind = 0f;
            string nOrgan = "", nBehind = "";
            foreach (Drawn d in _drawn)
            {
                if (d.Count == 0) continue;
                // A specimen in the bag on its way out leaves through the wall with it (inside the pouch).
                if (Surgeon.Leaving.Contains(d.Body)) continue;
                float wo = 0f, wb = 0f, built = 0f;
                string organ = "";
                Vector3 atO = Vector3.zero, atB = Vector3.zero;
                int iO = -1, iB = -1;
                bool first = d.Base == null;
                if (first) d.Base = new float[0];
                _bodyCentre = d.Box.center;
                if (d.LastAt.Length < d.Count) { d.LastAt = new Vector3[d.Count + d.Count / 4]; d.LastDepth = new float[d.LastAt.Length]; d.LastOrgan = new string[d.LastAt.Length]; d.LastSample = new int[d.LastAt.Length]; }
                // The particles on their way out in the bag (the divided appendix; its stump stays) are left out too.
                bool leaving = Surgeon.LeavingParticles(d.Body, ref _leavingMask);
                LayeredTissueRenderer leavingLayered = leaving ? d.Body.GetComponent<LayeredTissueRenderer>() : null;
                SolidTissueRenderer leavingSolid = leaving && leavingLayered == null ? d.Body.GetComponent<SolidTissueRenderer>() : null;
                for (int i = 0; i < d.Count; i++)
                {
                    if (leaving)
                    {
                        int pi = leavingLayered != null ? leavingLayered.ParticleOf(i) : leavingSolid != null ? leavingSolid.ParticleOf(i) : -1;
                        if (pi >= 0 && pi < _leavingMask.Length && _leavingMask[pi]) continue;
                    }
                    Vector3 p = d.World[i];
                    string o;
                    float depth;
                    // A vertex that moved under 0.3 mm since it was last measured, with the static shapes unchanged
                    // (no push written, no blend moved), keeps its last measure (most of the probe's time had gone to
                    // measuring the same vertices at rest again).
                    if (!first && staticSame && d.LastSample[i] == _sampleIndex - 1 && (p - d.LastAt[i]).sqrMagnitude < 0.09e-6f)
                    {
                        o = d.LastOrgan[i];
                        depth = d.LastDepth[i];
                        d.LastSample[i] = _sampleIndex;
                        if (o == null) continue;
                    }
                    else
                    {
                        d.LastAt[i] = p;
                        d.LastSample[i] = _sampleIndex;
                        d.LastOrgan[i] = null;
                        int where = clear.Where(p);
                        if (where == 2) o = clear.OrganAt(p);
                        else continue;
                        StaticDrawn sd = o.Length > 0 ? (_static.TryGetValue(o, out StaticDrawn f) ? f : null) : _lining;
                        if (sd == null) continue;
                        depth = Behind(sd, p);
                        // Deeper than the organ can hold a point (3 times its volume over its area, and 2 mm: a convex
                        // body's inradius is at most that) is not a reading of the inside but of a sheared, pushed tube's
                        // far wall (7.6 mm in the left portal vein's trunk, 1.5 mm volume over area, c67): not counted,
                        // counted apart (as the static boundary takes it).
                        if (o.Length > 0 && depth > MaxDepthOf(sd)) { _step.Impossible++; depth = 0f; }
                        d.LastOrgan[i] = o;
                        d.LastDepth[i] = depth;
                    }
                    // How deep the vertex's material point lay in the organ as built (its rest place against the organ's
                    // shape with the gas in, the table flat, nothing lifted, nothing pushed): only what goes deeper than
                    // that counts. A soft tube's end inside the static tube it continues, a bed in its fossa. (Kept by the
                    // first look's place, a vertex that moved 0.5 mm before it was looked at again lost its baseline: the
                    // gall bladder's 4 mm in segment V counted from step 4 on, c39.)
                    float baseDepth = RestBase(d, i, o);
                    if (first) built = Mathf.Max(built, baseDepth);
                    depth -= baseDepth;
                    if (o.Length > 0) { if (depth > wo) { wo = depth; organ = o; atO = p; iO = i; } }
                    else if (depth > wb) { wb = depth; atB = p; iB = i; }
                }
                if (first) Debug.Log("[Surgeo] Surface probe: " + d.Body.name + " as built lies at most " + (built * 1000f).ToString("0.0") + " mm in the static anatomy where it lies in it at the first look (" + d.RestCount + " rest places; only deeper than as built counts).");
                if (wo > inOrgan) { inOrgan = wo; nOrgan = d.Body.name + " in " + organ; }
                if (wb > behind) { behind = wb; nBehind = d.Body.name; }
                // How deep the same point lies in the organ as built (with the blends, without the pushes off the shafts):
                // tells whether the soft body went into the organ or the drawn organ was pushed onto it.
                // With the vertex's depth as built (its baseline) and how far it is from its rest place.
                if (wo > StaticTolerance) Row("soft in organ", d.Body.name, organ, wo, atO, -1f, _static.TryGetValue(organ, out StaticDrawn so) ? BuiltBehind(so, atO, RestBase(d, iO, organ)) : -1f, RestBase(d, iO, organ), iO >= 0 && iO < d.RestCount ? Vector3.Distance(atO, d.RestWorld[iO]) : -1f, HoldsOf(d, iO));
                if (wb > 0.006f && _liningLooks < 12 && _lining != null && clear != null) LiningLook(d, atB, wb, clear);
                if (wb > StaticTolerance) Row("soft behind lining", d.Body.name, "", wb, atB, -1f, _lining != null ? BuiltBehind(_lining, atB, RestBase(d, iB, "")) : -1f, RestBase(d, iB, ""), iB >= 0 && iB < d.RestCount ? Vector3.Distance(atB, d.RestWorld[iB]) : -1f, HoldsOf(d, iB));
            }
            // option C: the world's data tissues, by their surface points (at most about 4,000 a tissue a sample), each
            // counted only deeper than its rest place lay in the same organ (as built)
            if (clear != null)
                foreach (WorldTissue wt in WorldTissue.All)
                {
                    if (wt == null || !wt.Ready) continue;
                    int np = wt.PointCount;
                    if (!_worldBase.TryGetValue(wt, out WorldBase wbase)) _worldBase[wt] = wbase = new WorldBase();
                    int every = Mathf.Max(1, np / 4000);
                    string wname = wt.name + " (world)";
                    if (wbase.Lining != null && wbase.Lining.Length != np) { wbase.Lining = null; wbase.At.Clear(); wbase.Max = 0f; wbase.MaxPoint = -1; }
                    if (wbase.Lining == null && _lining != null)
                    {
                        // one tissue's first-use baselines a sample (about 4,000 reads each), the others wait
                        if (_liningBaseSample == _sampleIndex) continue;
                        _liningBaseSample = _sampleIndex;
                        LiningBaselines(clear, wt, wbase, every);
                    }
                    int iBehU = -1; float wBehU = 0f, wIn = 0f, wBeh = 0f, rawIn = 0f, rawBeh = 0f, baseIn = 0f, baseBeh = 0f;
                    int iIn = -1, iBeh = -1;
                    string orgIn = "";
                    for (int i = 0; i < np; i += every)
                    {
                        if (wt.IsGone(i)) continue;
                        Vector3 p = wt.PointNow(i);
                        if (clear.Where(p) != 2) continue;
                        string o = clear.OrganAt(p);
                        // An organ the world holds as particles gives way: its as-built mesh is not where it is. Not measured
                        // against it here (the world's own overlap statistics say how deep tissues lie in each other).
                        if (o.Length > 0 && HeldByWorld(o)) { _step.WorldSkipped++; _step.SkippedOrgans.Add(o); continue; }
                        StaticDrawn sd = o.Length > 0 ? (_static.TryGetValue(o, out StaticDrawn f) ? f : null) : _lining;
                        if (sd == null) continue;
                        float depth = Behind(sd, p);
                        if (o.Length > 0 && depth > MaxDepthOf(sd)) { _step.Impossible++; continue; }
                        // The baseline as the soft bodies have it: the rest place against the organ's reference shape (gas in,
                        // table flat), whatever the grid calls the rest place now. (Against the drawn mesh at the first look,
                        // and only where the rest place was in the same organ, the lining the gas lifts later read 22 mm.)
                        float bi;
                        if (o.Length == 0 && wbase.Lining != null) bi = Mathf.Max(0f, wbase.Lining[i]);
                        else if (!wbase.At.TryGetValue((i, o), out bi))
                        {
                            Vector3 rest = wt.RestPoint(i);
                            bi = Mathf.Max(0f, RefDepth(sd, rest));
                            wbase.At[(i, o)] = bi;
                            if (bi > wbase.Max)
                            {
                                wbase.Max = bi; wbase.MaxPoint = i; wbase.MaxOrgan = o; wbase.MaxRestClass = ClassOf(clear, rest);
                            }
                        }
                        float raw = depth;
                        depth -= bi;
                        if (o.Length > 0) { if (depth > inOrgan) { inOrgan = depth; nOrgan = wname + " in " + o; } if (depth > wIn) { wIn = depth; rawIn = raw; baseIn = bi; iIn = i; orgIn = o; } }
                        else if (bi > UnreferencedBase) { if (depth > wBehU) { wBehU = depth; iBehU = i; } }      // not counted: its rest place is behind the lining reference
                        else if (depth > wBeh) { wBeh = depth; rawBeh = raw; baseBeh = bi; iBeh = i; }
                    }
                    if (wBehU > StaticTolerance && !gasLost) _step.BehindUnref++;
                    if (iBehU >= 0 && wBehU > _step.WorstExempt) { _step.WorstExempt = wBehU; _step.WorstExemptText = wname + " point " + iBehU + ", baseline " + (wbase.Lining[iBehU] * 1000f).ToString("0.0") + " mm, moved from rest " + (Vector3.Distance(wt.PointNow(iBehU), wt.RestPoint(iBehU)) * 1000f).ToString("0.0") + " mm"; }
                    if (wBeh > 0f) { if (wBeh > behind) { behind = wBeh; nBehind = wname; } }
                    if (wIn > StaticTolerance) _step.CountWorld(_step.WorldIn, wname, wIn);
                    if (wBeh > StaticTolerance && !gasLost) _step.CountWorld(_step.WorldBehind, wname, wBeh);
                    if (iIn >= 0 && wIn > StaticTolerance && wIn > _step.WorstInDepth) { _step.WorstInDepth = wIn; _step.WorstInText = WorldWorst(clear, wt, wname, iIn, wIn, rawIn, baseIn, orgIn); }
                    if (iBeh >= 0 && wBeh > StaticTolerance && !gasLost && wBeh > _step.WorstBehindDepth) { _step.WorstBehindDepth = wBeh; _step.WorstBehindText = WorldWorst(clear, wt, wname, iBeh, wBeh, rawBeh, baseBeh, ""); }
                }
            if (inOrgan > StaticTolerance) _step.InOrgan++;
            if (behind > StaticTolerance) { if (gasLost) _step.GasLost++; else _step.BehindLining++; }
            Tally.Max(ref _step.WInOrgan, ref _step.NInOrgan, inOrgan, nOrgan);
            if (!gasLost) Tally.Max(ref _step.WBehind, ref _step.NBehind, behind, nBehind);
            FrameCost.End("Surface probe organs", costOrgans);
        }

        void MapStatic(ScopeClearance clear)
        {
            if (_static.Count > 0 || clear.Static.Count == 0) return;
            for (int i = 0; i < clear.Static.Count; i++)
            {
                MeshFilter f = clear.Static[i];
                if (f == null) continue;
                var sd = new StaticDrawn { Filter = f };
                if (i == 0) _lining = sd;
                else _static[f.name] = sd;
            }
        }

        /// <summary>How deep (m) a point can lie in the organ at all: 3 times its volume over its area as built, and 2 mm (no limit when not readable).</summary>
        float MaxDepthOf(StaticDrawn sd)
        {
            if (sd.MaxDepth >= 0f) return sd.MaxDepth;
            sd.MaxDepth = float.MaxValue;
            Mesh m = Surgeon.Give != null ? Surgeon.Give.BuiltMesh(sd.Filter) : null;
            if (m == null && sd.Filter != null) m = sd.Filter.sharedMesh;
            if (m == null || !m.isReadable) return sd.MaxDepth;
            Vector3[] v = m.vertices;
            int[] t = m.triangles;
            Matrix4x4 w = sd.Filter.transform.localToWorldMatrix;
            for (int i = 0; i < v.Length; i++) v[i] = w.MultiplyPoint3x4(v[i]);
            double volume = 0.0, area = 0.0;
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                volume += Vector3.Dot(v[t[k]], Vector3.Cross(v[t[k + 1]], v[t[k + 2]])) / 6.0;
                area += 0.5 * Vector3.Cross(v[t[k + 1]] - v[t[k]], v[t[k + 2]] - v[t[k]]).magnitude;
            }
            if (area > 0.0) sd.MaxDepth = 3f * (float)(System.Math.Abs(volume) / area) + 0.002f;
            return sd.MaxDepth;
        }

        /// <summary>How far (m) the point lies behind the static mesh as drawn now: along the normal of its nearest triangle within 2 cm (0 in front of it or with none near).</summary>
        /// <summary>1 when the lining triangle's front (the gas side, else the side the body being measured is on) is along its winding, -1 against it; kept per triangle.</summary>
        // The lining's front: the surgeon's one answer, which the static boundary reads too (the side the gas is on when
        // first asked, else the winding: by the middle of the body being measured, the side of a triangle under the
        // ileocaecal junction went with the junction's middle, behind the lining, and its vertices in front read 9 mm
        // behind, l44).
        float LiningFront(int tri, Vector3 centre, Vector3 normal) => Surgeon.LiningFront(tri, centre, normal);

        Vector3 _bodyCentre;

        int _lastTri = -1;
        int _liningLooks;

        /// <summary>
        /// Why a vertex is behind the lining (logged for the first few over 6 mm): its nearest drawn lining triangle, the
        /// front taken for it and the gas's side now, and how far that triangle is from where it lies without the dents
        /// and pushes.
        /// </summary>
        void LiningLook(Drawn d, Vector3 at, float wb, ScopeClearance clear)
        {
            _liningLooks++;
            float depth = Behind(_lining, at);
            int t = _lastTri;
            if (t < 0) { Debug.Log("[Surgeo] Surface probe: " + d.Body.name + " " + (wb * 1000f).ToString("0.0") + " mm behind the lining: no drawn triangle near."); return; }
            Vector3 a = _lining.World[_lining.Tris[t]], b = _lining.World[_lining.Tris[t + 1]], c = _lining.World[_lining.Tris[t + 2]];
            Vector3 centre = (a + b + c) / 3f, n = Unit(Vector3.Cross(b - a, c - a));
            sbyte front = (sbyte)LiningFront(t, centre, n);
            int gas = LapSurgeonBase.GasSide(clear, centre, n);
            float moved = -1f;
            Mesh built = Surgeon.Give != null ? Surgeon.Give.BuiltMesh(_lining.Filter) : null;
            if (built != null && built.isReadable)
            {
                int ver = MeshBlend.VersionOf(built) * 31 + built.vertexCount;
                if (!_builtCache.TryGetValue(built, out var cached) || cached.ver != ver) _builtCache[built] = cached = (ver, built.vertices, built.triangles);
                if (t + 2 < cached.t.Length && _lining.Tris[t] < cached.v.Length)
                {
                    Matrix4x4 w = _lining.Filter.transform.localToWorldMatrix;
                    Vector3 cb = (w.MultiplyPoint3x4(cached.v[_lining.Tris[t]]) + w.MultiplyPoint3x4(cached.v[_lining.Tris[t + 1]]) + w.MultiplyPoint3x4(cached.v[_lining.Tris[t + 2]])) / 3f;
                    moved = Vector3.Distance(cb, centre);
                }
            }
            Transform patient = Surgeon.Director != null ? Surgeon.Director.Patient : null;
            Vector3 pc = patient != null ? patient.InverseTransformPoint(at) : at;
            Debug.Log("[Surgeo] Surface probe: " + d.Body.name + " " + (wb * 1000f).ToString("0.0") + " mm behind the lining at " + pc.ToString("F4") + " (catalog; " + (depth * 1000f).ToString("0.0") + " mm before its baseline): its nearest lining triangle " + (t / 3) +
                      " has its front " + (front > 0 ? "along" : front < 0 ? "against" : "not set for") + " its winding, the gas now " + (gas > 0 ? "along" : gas < 0 ? "against" : "on neither side of") + " it; it lies " + (moved >= 0f ? (moved * 1000f).ToString("0.0") + " mm" : "an unknown way") + " from where it lies without the dents and pushes" + FieldsAt(at) +
                      "; the probe's triangle in " + (_lining.Filter != null ? _lining.Filter.name : "?") + " (world) " + a.ToString("F4") + " " + b.ToString("F4") + " " + c.ToString("F4") + ", winding normal " + n.ToString("F3") + ", the point " + at.ToString("F4") + ".");
        }

        /// <summary>What the static fields (-surgeo-lap-field) read at a point, for the looks.</summary>
        string FieldsAt(Vector3 at)
        {
            if (Surgeon == null || !Surgeon.FieldOn) return "";
            var (o, l) = Surgeon.FieldAt(at);
            return "; the static fields there: lining " + (float.IsNaN(l) ? "none" : (l * 1000f).ToString("0.0") + " mm") + ", organs " + (float.IsNaN(o) ? "none" : (o * 1000f).ToString("0.0") + " mm") + Surgeon.LiningExplain(at);
        }

        float Behind(StaticDrawn sd, Vector3 p)
        {
            _lastTri = -1;
            if (sd.Filter == null) return 0f;
            if (sd.Sample != _sampleIndex)
            {
                sd.Sample = _sampleIndex;
                Mesh m = sd.Filter.sharedMesh;
                if (m == null || !m.isReadable) { sd.Tris = new int[0]; return 0f; }
                int version = m.vertexCount;
                for (int k = 0; k < m.subMeshCount; k++) version += 7919 * (int)m.GetIndexCount(k);
                if (m != sd.TriMesh || version != sd.TriVersion)
                {
                    sd.TriMesh = m;
                    sd.TriVersion = version;
                    // A pushed organ's drawn mesh changes between its own and the push's copy: their triangles are kept.
                    if (!_trisOf.TryGetValue(m, out int[] tris) || _trisVersion[m] != version) { _trisOf[m] = tris = m.triangles; _trisVersion[m] = version; }
                    sd.Tris = tris;
                }
                long cost = FrameCost.Begin();
                m.GetVertices(sd.Local);
                int n = sd.Local.Count;
                if (sd.World.Length < n) sd.World = new Vector3[n];
                Matrix4x4 w = sd.Filter.transform.localToWorldMatrix;
                // The triangles near the soft bodies (within 3 cm round the query box) are found again only when the
                // query box leaves that region or the mesh changes; each sample moves only their vertices (all of the
                // lining's vertices and triangles every sample had cost 80 to 140 ms, c29).
                bool remake = sd.RegionMesh != m || sd.RegionVersion != version || !sd.RegionBox.Contains(_queryBox.min) || !sd.RegionBox.Contains(_queryBox.max);
                if (remake)
                {
                    sd.RegionMesh = m;
                    sd.RegionVersion = version;
                    sd.RegionBox = _queryBox;
                    sd.RegionBox.Expand(2f * 0.03f);
                    for (int k = 0; k < n; k++) sd.World[k] = w.MultiplyPoint3x4(sd.Local[k]);
                    sd.Region.Clear();
                    sd.RegionVerts.Clear();
                    if (sd.Mark.Length < n) sd.Mark = new bool[n];
                    else System.Array.Clear(sd.Mark, 0, sd.Mark.Length);
                    Vector3 rlo = sd.RegionBox.min, rhi = sd.RegionBox.max;
                    for (int t = 0; t + 2 < sd.Tris.Length; t += 3)
                    {
                        int a = sd.Tris[t], b = sd.Tris[t + 1], c = sd.Tris[t + 2];
                        if (a >= n || b >= n || c >= n) continue;
                        Vector3 lo = Vector3.Min(sd.World[a], Vector3.Min(sd.World[b], sd.World[c])), hi = Vector3.Max(sd.World[a], Vector3.Max(sd.World[b], sd.World[c]));
                        if (hi.x < rlo.x || lo.x > rhi.x || hi.y < rlo.y || lo.y > rhi.y || hi.z < rlo.z || lo.z > rhi.z) continue;
                        sd.Region.Add(t);
                        if (!sd.Mark[a]) { sd.Mark[a] = true; sd.RegionVerts.Add(a); }
                        if (!sd.Mark[b]) { sd.Mark[b] = true; sd.RegionVerts.Add(b); }
                        if (!sd.Mark[c]) { sd.Mark[c] = true; sd.RegionVerts.Add(c); }
                    }
                    sd.Cells.Clear();
                }
                else
                {
                    foreach (int k in sd.RegionVerts) if (k < n) sd.World[k] = w.MultiplyPoint3x4(sd.Local[k]);
                    foreach (List<int> list in sd.Cells.Values) list.Clear();
                }
                foreach (int t in sd.Region)
                {
                    int a = sd.Tris[t], b = sd.Tris[t + 1], c = sd.Tris[t + 2];
                    if (a >= n || b >= n || c >= n) continue;
                    Vector3 lo = Vector3.Min(sd.World[a], Vector3.Min(sd.World[b], sd.World[c])), hi = Vector3.Max(sd.World[a], Vector3.Max(sd.World[b], sd.World[c]));
                    for (int x = Mathf.FloorToInt(lo.x / StaticCell); x <= Mathf.FloorToInt(hi.x / StaticCell); x++)
                        for (int y = Mathf.FloorToInt(lo.y / StaticCell); y <= Mathf.FloorToInt(hi.y / StaticCell); y++)
                            for (int z = Mathf.FloorToInt(lo.z / StaticCell); z <= Mathf.FloorToInt(hi.z / StaticCell); z++)
                            {
                                long key = Key(x, y, z);
                                if (!sd.Cells.TryGetValue(key, out List<int> list)) sd.Cells[key] = list = new List<int>(8);
                                list.Add(t);
                            }
                }
                FrameCost.End("Surface probe organ meshes", cost);
            }
            float best = float.MaxValue;
            Vector3 nearAt = Vector3.zero, sum = Vector3.zero;
            int cx = Mathf.FloorToInt(p.x / StaticCell), cy = Mathf.FloorToInt(p.y / StaticCell), cz = Mathf.FloorToInt(p.z / StaticCell);
            // Ring by ring out from the point's cell (each triangle once); a triangle in ring r + 1 lies at least r cells
            // away, so the search stops when the nearest found is nearer (all 125 cells for every point in tissue had
            // cost most of the probe's 100 to 200 ms a sample, c28).
            _query++;
            int triCount = sd.Tris.Length / 3;
            if (sd.Stamp.Length < triCount) sd.Stamp = new int[triCount];
            for (int r = 0; r <= 4; r++)
            {
                for (int x = cx - r; x <= cx + r; x++)
                    for (int y = cy - r; y <= cy + r; y++)
                        for (int z = cz - r; z <= cz + r; z++)
                        {
                            if (Mathf.Max(Mathf.Abs(x - cx), Mathf.Max(Mathf.Abs(y - cy), Mathf.Abs(z - cz))) != r) continue;
                            if (!sd.Cells.TryGetValue(Key(x, y, z), out List<int> list)) continue;
                            foreach (int t in list)
                            {
                                if (sd.Stamp[t / 3] == _query) continue;
                                sd.Stamp[t / 3] = _query;
                                Vector3 a = sd.World[sd.Tris[t]], b = sd.World[sd.Tris[t + 1]], c = sd.World[sd.Tris[t + 2]];
                                float d2 = SurfaceGeometry.PointTriangleDistanceSq(p, a, b, c, out Vector3 near);
                                // Triangles that share the nearest point (an edge, a corner) tell its side together: their
                                // normals summed (by the first one alone, a point beside a convex edge read as inside).
                                bool tie = best < float.MaxValue && (near - nearAt).sqrMagnitude <= 1e-12f;
                                if (!tie && d2 >= best) continue;
                                Vector3 nrm = Vector3.Cross(b - a, c - a);
                                if (nrm.sqrMagnitude <= 1e-20f) continue;
                                nrm = Unit(nrm);
                                // The lining has no one winding: its front is the side the gas is on, else the side the
                                // body's middle is on (as the contact takes it; by the winding, a vertex in front of a
                                // triangle wound outwards counted as behind the lining, c38).
                                if (sd == _lining) nrm *= LiningFront(t, (a + b + c) / 3f, nrm);
                                if (!tie) { best = d2; nearAt = near; sum = nrm; _lastTri = t; }
                                else sum += nrm;
                            }
                        }
                float reached = r * StaticCell;
                if (best < float.MaxValue && best <= reached * reached) break;
            }
            if (best == float.MaxValue || sum.sqrMagnitude < 1e-12f) return 0f;
            return Mathf.Max(0f, -Vector3.Dot(p - nearAt, Unit(sum)));
        }

        /// <summary>The organ ("" behind the lining) in tissue 1.5 voxels from the point along an axis, or null.</summary>
        static string NextOrgan(ScopeClearance clear, Vector3 p)
        {
            float o = 1.5f * Mathf.Max(0.0015f, clear.Voxel);
            for (int k = 0; k < 6; k++)
            {
                Vector3 q = p + (k == 0 ? Vector3.right : k == 1 ? Vector3.left : k == 2 ? Vector3.up : k == 3 ? Vector3.down : k == 4 ? Vector3.forward : Vector3.back) * o;
                if (clear.Where(q) == 2) return clear.OrganAt(q);
            }
            return null;
        }

        /// <summary>A place quantised to 0.5 mm (a resting vertex keeps its key).</summary>
        static long PlaceKey(Vector3 p) => Key(Mathf.FloorToInt(p.x * 2000f), Mathf.FloorToInt(p.y * 2000f), Mathf.FloorToInt(p.z * 2000f));

        /// <summary>
        /// What holds the particle a drawn vertex draws: its attachments as owner:compliance:how far (mm) the particle is
        /// from the attachment's target, joined by '|' ("free" for none; "" when the vertex's particle is not known).
        /// </summary>
        string HoldsOf(Drawn d, int vertex)
        {
            if (vertex < 0 || d.Body == null || d.Body.State == null) return "";
            int particle = -1;
            var layered = d.Body.GetComponent<LayeredTissueRenderer>();
            if (layered != null) particle = layered.ParticleOf(vertex);
            else { var solid = d.Body.GetComponent<SolidTissueRenderer>(); if (solid != null) particle = solid.ParticleOf(vertex); }
            if (particle < 0) return "";
            Surgeo.Core.Deformable.SoftBodyState s = d.Body.State;
            var items = s.Attachments.Items;
            var sb = new StringBuilder();
            Matrix4x4 m = d.Body.SimToWorld;
            Vector3 at = d.Body.GetParticleWorldPosition(particle);
            for (int i = 0; i < s.Attachments.Count; i++)
            {
                if (items[i].Particle != particle) continue;
                if (sb.Length > 0) sb.Append('|');
                sb.Append(items[i].Owner).Append(':').Append(items[i].Compliance.ToString("0e0")).Append(':').Append((Vector3.Distance(at, m.MultiplyPoint3x4(CoreConvert.ToVector3(items[i].Target))) * 1000f).ToString("0.0"));
            }
            return sb.Length > 0 ? "p" + particle + " " + sb : "p" + particle + " free";
        }

        /// <summary>How deep (m) the drawn vertex's material point lay in the organ ("" the lining) as built: its rest place against the organ's reference shape (kept by rest place, 0.5 mm, and organ).</summary>
        static int ParticleOfVertex(Drawn d, int vertex)
        {
            if (d.Body == null) return -1;
            if (!d.KindKnown) { d.KindKnown = true; d.Layered = d.Body.GetComponent<LayeredTissueRenderer>(); d.Solid = d.Body.GetComponent<SolidTissueRenderer>(); }
            if (d.Layered != null) return d.Layered.ParticleOf(vertex);
            return d.Solid != null ? d.Solid.ParticleOf(vertex) : -1;
        }

        float RestBase(Drawn d, int i, string organ)
        {
            if (i < 0 || i >= d.RestCount || organ == null) return 0f;
            Vector3 r = d.RestWorld[i];
            // A body drawn at its particles: the particle's own rest place, as the static boundary takes it (the drawn
            // vertex's rest in the mesh lagged a cut that moved rest places: the mesoappendix's fixed root read 9.3 mm
            // in the ascending colon over a rest place of 0, while it lay exactly where it was built, l99).
            int pi = ParticleOfVertex(d, i);
            Surgeo.Core.Deformable.SoftBodyState st = d.Body != null ? d.Body.State : null;
            if (pi >= 0 && st != null && st.RestPositions != null && pi < st.RestPositions.Length)
                r = d.Body.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(st.RestPositions[pi]));
            var key = (PlaceKey(r), organ);
            if (d.BaseAt.TryGetValue(key, out float b)) return b;
            StaticDrawn sd = organ.Length > 0 ? (_static.TryGetValue(organ, out StaticDrawn f) ? f : null) : _lining;
            b = sd != null ? Mathf.Max(0f, RefDepth(sd, r)) : 0f;
            d.BaseAt[key] = b;
            return b;
        }

        sealed class RefShapeData
        {
            public Mesh Mesh;
            public Vector3[] World;
            public int[] Tris;
            public readonly Dictionary<long, List<int>> Cells = new Dictionary<long, List<int>>();
        }

        readonly Dictionary<MeshFilter, RefShapeData> _ref = new Dictionary<MeshFilter, RefShapeData>();
        const float RefCell = 0.01f;

        /// <summary>
        /// The organ's shape as built, the reference for the baseline: with the gas in (the insufflation's end shape),
        /// the table flat and nothing lifted (the start shape of the tilt and the moves), without the pushes off the
        /// shafts; triangles in 1 cm cells.
        /// </summary>
        RefShapeData RefShape(MeshFilter f)
        {
            if (f == null) return null;
            if (_ref.TryGetValue(f, out RefShapeData have)) return have;
            Mesh m = null;
            string from = "as drawn";
            LapDirector dir = Surgeon.Director;
            if (dir != null && dir.Insufflation != null)
                foreach (MeshBlend.Entry e in dir.Insufflation.Entries)
                    if (e.Filter == f && e.To != null) { m = e.To; from = "the gas's end shape"; break; }
            if (m == null && dir != null && dir.TableTilt != null)
                foreach (MeshBlend.Entry e in dir.TableTilt.Entries)
                    if (e.Filter == f && e.From != null) { m = e.From; from = "the tilt's start shape"; break; }
            if (m == null && dir != null)
                foreach (MeshBlend b in dir.Moves)
                {
                    if (b == null || m != null) continue;
                    foreach (MeshBlend.Entry e in b.Entries)
                        if (e.Filter == f && e.From != null) { m = e.From; from = b.Label + "'s start shape"; break; }
                }
            if (m == null && Surgeon.Give != null) { m = Surgeon.Give.BuiltMesh(f); from = "as built (no push)"; }
            if (m == null) m = f.sharedMesh;
            RefShapeData r = MakeShape(m, f);
            _ref[f] = r;
            Debug.Log("[Surgeo] Surface probe: the baseline of " + f.name + " is measured against its shape " + from + (r == null ? " (not readable: none)" : "") + ".");
            return r;
        }

        /// <summary>The mesh's triangles (world, the filter's transform) in 1 cm cells; null when it cannot be read.</summary>
        static RefShapeData MakeShape(Mesh m, MeshFilter f)
        {
            if (m == null || !m.isReadable || f == null) return null;
            var r = new RefShapeData { Mesh = m, World = m.vertices, Tris = m.triangles };
            Matrix4x4 tw = f.transform.localToWorldMatrix;
            for (int i = 0; i < r.World.Length; i++) r.World[i] = tw.MultiplyPoint3x4(r.World[i]);
            for (int t = 0; t + 2 < r.Tris.Length; t += 3)
            {
                Vector3 a = r.World[r.Tris[t]], b = r.World[r.Tris[t + 1]], c = r.World[r.Tris[t + 2]];
                Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)), hi = Vector3.Max(a, Vector3.Max(b, c));
                for (int x = Mathf.FloorToInt(lo.x / RefCell); x <= Mathf.FloorToInt(hi.x / RefCell); x++)
                    for (int y = Mathf.FloorToInt(lo.y / RefCell); y <= Mathf.FloorToInt(hi.y / RefCell); y++)
                        for (int z = Mathf.FloorToInt(lo.z / RefCell); z <= Mathf.FloorToInt(hi.z / RefCell); z++)
                        {
                            long key = Key(x, y, z);
                            if (!r.Cells.TryGetValue(key, out List<int> list)) r.Cells[key] = list = new List<int>(8);
                            list.Add(t);
                        }
            }
            return r;
        }

        /// <summary>How far (m) the point lies behind the organ's reference shape (negative in front; 0 with no triangle within 3 cm).</summary>
        float RefDepth(StaticDrawn sd, Vector3 p) => DepthIn(RefShape(sd.Filter), sd, p, out _);

        /// <summary>
        /// How far (m) the point lies behind the shape's nearest triangle (negative in front; 0 with none within 3 cm): ring
        /// by ring of 1 cm cells out from the point's (a point 12 mm deep had found no triangle within the 1 cm it looked,
        /// and its baseline came out 0, l46). tri: the triangle's first index, -1 none.
        /// </summary>
        float DepthIn(RefShapeData r, StaticDrawn sd, Vector3 p, out int tri)
        {
            tri = -1;
            if (r == null) return 0f;
            float best = float.MaxValue;
            Vector3 nearAt = Vector3.zero, sum = Vector3.zero;
            int cx = Mathf.FloorToInt(p.x / RefCell), cy = Mathf.FloorToInt(p.y / RefCell), cz = Mathf.FloorToInt(p.z / RefCell);
            _query++;
            int triCount = r.Tris.Length / 3;
            if (_refStamp.Length < triCount) _refStamp = new int[triCount];
            for (int ring = 0; ring <= 3; ring++)
            {
                for (int x = cx - ring; x <= cx + ring; x++)
                    for (int y = cy - ring; y <= cy + ring; y++)
                        for (int z = cz - ring; z <= cz + ring; z++)
                        {
                            if (Mathf.Max(Mathf.Abs(x - cx), Mathf.Max(Mathf.Abs(y - cy), Mathf.Abs(z - cz))) != ring) continue;
                            if (!r.Cells.TryGetValue(Key(x, y, z), out List<int> list)) continue;
                            foreach (int t in list)
                            {
                                if (_refStamp[t / 3] == _query) continue;
                                _refStamp[t / 3] = _query;
                                Vector3 a = r.World[r.Tris[t]], b = r.World[r.Tris[t + 1]], c = r.World[r.Tris[t + 2]];
                                float d2 = SurfaceGeometry.PointTriangleDistanceSq(p, a, b, c, out Vector3 near);
                                bool tie = best < float.MaxValue && (near - nearAt).sqrMagnitude <= 1e-12f;
                                if (!tie && d2 >= best) continue;
                                Vector3 nrm = Vector3.Cross(b - a, c - a);
                                if (nrm.sqrMagnitude <= 1e-20f) continue;
                                nrm = Unit(nrm);
                                if (sd == _lining) nrm *= LiningFront(t, (a + b + c) / 3f, nrm);
                                if (!tie) { best = d2; nearAt = near; sum = nrm; tri = t; }
                                else sum += nrm;
                            }
                        }
                // A triangle in the next ring lies at least ring cells away.
                float reached = ring * RefCell;
                if (best < float.MaxValue && best <= reached * reached) break;
            }
            if (best == float.MaxValue || sum.sqrMagnitude < 1e-12f) return 0f;
            return -Vector3.Dot(p - nearAt, Unit(sum));
        }

        int[] _refStamp = new int[0];

        /// <summary>How far (m) the point lies behind the organ's mesh as built (the blends' shape, not the pushes), less its depth when first looked at; -1 when not known.</summary>
        float BuiltBehind(StaticDrawn drawn, Vector3 p, float baseDepth)
        {
            if (drawn == null || drawn.Filter == null || Surgeon.Give == null) return -1f;
            Mesh built = Surgeon.Give.BuiltMesh(drawn.Filter);
            if (built == null || !built.isReadable) return -1f;
            int ver = MeshBlend.VersionOf(built) * 31 + built.vertexCount;
            // In cells, as the reference (it had looked only at triangles with a corner within 3 cm, and a big lining
            // triangle near the point was not among them).
            if (!_builtShape.TryGetValue(drawn.Filter, out var have) || have.mesh != built || have.ver != ver) _builtShape[drawn.Filter] = have = (built, ver, MakeShape(built, drawn.Filter));
            if (have.shape == null) return -1f;
            float depth = DepthIn(have.shape, drawn, p, out int tri);
            return tri >= 0 ? Mathf.Max(0f, depth - baseDepth) : 0f;
        }

        readonly Dictionary<MeshFilter, (Mesh mesh, int ver, RefShapeData shape)> _builtShape = new Dictionary<MeshFilter, (Mesh, int, RefShapeData)>();

        readonly Dictionary<Mesh, (int ver, Vector3[] v, int[] t)> _builtCache = new Dictionary<Mesh, (int, Vector3[], int[])>();

        static long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        /// <summary>v at length 1 (Vector3.normalized gives zero below 1e-5: the normal of a triangle with sides under about 3 mm, so the depth in a small organ read 0, the boundary's test).</summary>
        static Vector3 Unit(Vector3 v) { float m = v.magnitude; return m > 1e-20f ? v / m : Vector3.zero; }

        void Row(string kind, string what, string inName, float depth, Vector3 at, float fromEnd = -1f, float built = -1f, float baseDepth = -1f, float moved = -1f, string holds = "")
        {
            if (_csv == null) return;
            Transform patient = Surgeon.Director != null ? Surgeon.Director.Patient : null;
            Vector3 c = patient != null ? patient.InverseTransformPoint(at) : at;
            _csv.WriteLine(Time.time.ToString("F2") + "," + _phase + "," + kind + "," + what.Replace(',', ' ') + "," + inName.Replace(',', ' ') + "," + (depth * 1000f).ToString("F1") + "," +
                           c.x.ToString("F4") + "," + c.y.ToString("F4") + "," + c.z.ToString("F4") + "," + (fromEnd >= 0f ? (fromEnd * 1000f).ToString("F0") : "") + "," +
                           (built >= 0f ? (built * 1000f).ToString("F1") : "") + "," + (baseDepth >= 0f ? (baseDepth * 1000f).ToString("F1") : "") + "," + (moved >= 0f ? (moved * 1000f).ToString("F1") : "") + "," + holds);
        }

        void Refresh(Drawn d)
        {
            d.Count = 0;
            if (d.Body == null || d.Filter == null || d.Renderer == null || !d.Body.isActiveAndEnabled || !d.Renderer.enabled || !d.Renderer.gameObject.activeInHierarchy) return;
            Mesh m = d.Filter.sharedMesh;
            if (m == null || !m.isReadable) return;
            int version = m.vertexCount;
            for (int s = 0; s < m.subMeshCount; s++) version += 7919 * (int)m.GetIndexCount(s);
            Matrix4x4 toWorld = d.Filter.transform.localToWorldMatrix;
            if (m != d.Mesh || d.TriVersion != version)
            {
                d.Mesh = m;
                d.Tris = m.triangles;
                d.TriVersion = version;
                m.GetUVs(SoftBodyRenderer.RestPositionUVChannel, d.RestLocal);
                d.RestCount = d.RestLocal.Count;
                if (d.RestWorld.Length < d.RestCount) d.RestWorld = new Vector3[d.RestCount + d.RestCount / 4];
                for (int i = 0; i < d.RestCount; i++) d.RestWorld[i] = toWorld.MultiplyPoint3x4(d.RestLocal[i]);
            }
            m.GetVertices(d.Local);
            int n = d.Local.Count;
            if (d.World.Length < n) d.World = new Vector3[n + n / 4];
            Bounds box = new Bounds(n > 0 ? toWorld.MultiplyPoint3x4(d.Local[0]) : Vector3.zero, Vector3.zero);
            for (int i = 0; i < n; i++) { Vector3 w = toWorld.MultiplyPoint3x4(d.Local[i]); d.World[i] = w; box.Encapsulate(w); }
            d.Count = n;
            d.Box = box;
        }

        /// <summary>
        /// The capsules of an instrument's cannula (Kind 2: from where its axis leaves the wall to the cannula's end) and
        /// shaft (Kind 0: from the cannula's end, or the wall's, to where the working end starts), as the probe checks
        /// them; the static boundary keeps the soft bodies out of the same ones. Returns 0 when the instrument is not in a
        /// port fully in, 1 when its tip is within its cannula (only the cannula's capsule), 2 when it is past it (work:
        /// where its working end starts and from: where its shaft starts, along its axis from the pivot).
        /// </summary>
        public static int ShaftCapsules(LapSurgeonBase surgeon, LapInstrument inst, List<Capsule> into, out float work, out float from)
        {
            work = from = 0f;
            if (inst == null || inst.Tip == null || !inst.gameObject.activeInHierarchy || inst.Tool == LapTool.VeressNeedle || inst.Tool == LapTool.Scope) return 0;
            Trocar port = inst.Port;
            if (port == null || port.Insertion < 0.999f) return 0;
            Vector3 pivot = port.transform.position, axis = inst.transform.forward;
            float depth = Vector3.Dot(inst.Tip.position - pivot, axis);
            float inside = port.Inside;
            ScopeClearance clear = surgeon != null && surgeon.Director != null ? surgeon.Director.Clearance : null;
            float wall = clear != null && clear.GasKnown ? LapSurgeonBase.WallEnd(clear, pivot, port.transform.forward) : 0.03f;
            if (inside > wall + 0.001f)
                into.Add(new Capsule { A = pivot + port.transform.forward * wall, B = pivot + port.transform.forward * inside, R = 0.5f * port.Diameter + 0.0016f, Kind = 2 });
            if (depth <= inside) return 1;
            // Where the working end starts, along the axis from the pivot.
            Transform hinge = inst.JawA != null ? inst.JawA.parent : null;
            if (hinge != null && hinge != inst.transform) work = Vector3.Dot(hinge.position - pivot, axis);
            else if (inst.Tool == LapTool.Hook) work = depth - 0.009f;
            else work = depth - 0.003f;
            from = Mathf.Max(inside, wall);
            if (work > from + 0.001f) into.Add(new Capsule { A = pivot + axis * from, B = pivot + axis * work, R = inst.ShaftRadius, Kind = 0 });
            return 2;
        }

        /// <summary>The instrument's capsules now (false when it is not in a port fully in).</summary>
        bool Capsules(LapInstrument inst)
        {
            _caps.Clear();
            int k = ShaftCapsules(Surgeon, inst, _caps, out float work, out float from);
            if (k == 0) return false;
            if (k == 1) return _caps.Count > 0;
            Vector3 pivot = inst.Port.transform.position, axis = inst.transform.forward;
            if (inst.JawA != null) AddJaw(inst.JawA);
            if (inst.JawB != null) AddJaw(inst.JawB);
            if (inst.JawA == null)
            {
                float r = inst.Tool == LapTool.Hook ? 0.0006f : inst.ShaftRadius;
                _caps.Add(new Capsule { A = pivot + axis * Mathf.Max(work, from), B = inst.Tip.position, R = r, Kind = 1 });
            }
            return true;
        }

        void AddJaw(Transform jaw)
        {
            if (!_jawShape.TryGetValue(jaw, out var s))
            {
                // The jaw's meshes in its own space: a capsule along its +Z from its pivot to its far end.
                float zMax = 0f, xMin = float.MaxValue, xMax = float.MinValue, yMin = float.MaxValue, yMax = float.MinValue;
                bool any = false;
                foreach (MeshFilter f in jaw.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (f.sharedMesh == null) continue;
                    Bounds b = f.sharedMesh.bounds;
                    for (int k = 0; k < 8; k++)
                    {
                        Vector3 corner = new Vector3((k & 1) == 0 ? b.min.x : b.max.x, (k & 2) == 0 ? b.min.y : b.max.y, (k & 4) == 0 ? b.min.z : b.max.z);
                        Vector3 q = jaw.InverseTransformPoint(f.transform.TransformPoint(corner));
                        zMax = Mathf.Max(zMax, q.z); xMin = Mathf.Min(xMin, q.x); xMax = Mathf.Max(xMax, q.x); yMin = Mathf.Min(yMin, q.y); yMax = Mathf.Max(yMax, q.y);
                        any = true;
                    }
                }
                if (!any) { s = (Vector3.zero, new Vector3(0f, 0f, 0.015f), 0.001f); }
                else
                {
                    float r = Mathf.Clamp(0.5f * Mathf.Min(xMax - xMin, yMax - yMin), 0.0006f, 0.0018f);
                    Vector3 mid = new Vector3(0.5f * (xMin + xMax), 0.5f * (yMin + yMax), 0f);
                    s = (mid + new Vector3(0f, 0f, r), mid + new Vector3(0f, 0f, Mathf.Max(r, zMax - r)), r);
                }
                _jawShape[jaw] = s;
            }
            _caps.Add(new Capsule { A = jaw.TransformPoint(s.a), B = jaw.TransformPoint(s.b), R = s.r * jaw.lossyScale.x, Kind = 1 });
        }

        /// <summary>How far (m) the drawn surface comes inside the capsule: its radius less the least distance from its axis to a triangle (0 when none comes inside).</summary>
        static float Depth(Capsule c, Drawn d, out Vector3 at)
        {
            at = c.B;
            Bounds box = new Bounds(c.A, Vector3.zero);
            box.Encapsulate(c.B);
            box.Expand(2f * c.R);
            if (!box.Intersects(d.Box)) return 0f;
            float best = c.R * c.R;
            bool hit = false;
            Vector3 lo = box.min, hi = box.max;
            int[] t = d.Tris;
            Vector3[] w = d.World;
            int n = d.Count;
            for (int i = 0; i + 2 < t.Length; i += 3)
            {
                int ia = t[i], ib = t[i + 1], ic = t[i + 2];
                if (ia >= n || ib >= n || ic >= n) continue;
                Vector3 a = w[ia], b = w[ib], cc = w[ic];
                if (Mathf.Max(a.x, Mathf.Max(b.x, cc.x)) < lo.x || Mathf.Min(a.x, Mathf.Min(b.x, cc.x)) > hi.x) continue;
                if (Mathf.Max(a.y, Mathf.Max(b.y, cc.y)) < lo.y || Mathf.Min(a.y, Mathf.Min(b.y, cc.y)) > hi.y) continue;
                if (Mathf.Max(a.z, Mathf.Max(b.z, cc.z)) < lo.z || Mathf.Min(a.z, Mathf.Min(b.z, cc.z)) > hi.z) continue;
                float d2 = SurfaceGeometry.SegmentTriangleDistanceSq(c.A, c.B, a, b, cc, out Vector3 near);
                if (d2 < best) { best = d2; hit = true; at = near; }
            }
            return hit ? c.R - Mathf.Sqrt(best) : 0f;
        }

        void Flush()
        {
            if (_phase < 0) return;
            Debug.Log("[Surgeo] Surface probe step " + _phase + " '" + _phaseName + "': " + _step.Line() + ".");
            string wl = _step.WorldLine();
            if (wl.Length > 0) Debug.Log("[Surgeo] Surface probe world step " + _phase + " '" + _phaseName + "': " + wl + ".");
            _total.Add(_step);
            _step = new Tally();
        }

        void Finish()
        {
            if (_done) return;
            _done = true;
            Flush();
            Debug.Log("[Surgeo] Surface probe total: " + _total.Line() + ".");
            foreach (var kv in _worldBase)
                if (kv.Key != null && kv.Value.MaxPoint >= 0)
                    Debug.Log("[Surgeo] Surface probe: world tissue " + kv.Key.name + " as built lies at most " + (kv.Value.Max * 1000f).ToString("0.0") + " mm in the static anatomy (point " + kv.Value.MaxPoint + " in " + (kv.Value.MaxOrgan.Length > 0 ? kv.Value.MaxOrgan : "the lining") + ", its rest place " + kv.Value.MaxRestClass + "; " + kv.Value.At.Count + " baselines; only deeper than that counts).");
            string twl = _total.WorldLine();
            if (twl.Length > 0) Debug.Log("[Surgeo] Surface probe world total: " + twl + ".");
            if (_csv != null) { _csv.Flush(); _csv.Dispose(); _csv = null; }
        }

        void OnDestroy() => Finish();
        void OnApplicationQuit() => Finish();
    }

    /// <summary>Closest point and distance helpers for the surface probe (and its test).</summary>
    public static class SurfaceGeometry
    {
        /// <summary>Squared least distance between the segment p0 p1 and the triangle a b c (0 when the segment crosses it); near: the point on the triangle.</summary>
        public static float SegmentTriangleDistanceSq(Vector3 p0, Vector3 p1, Vector3 a, Vector3 b, Vector3 c, out Vector3 near)
        {
            // Crossing: the segment passes through the triangle.
            Vector3 n = Vector3.Cross(b - a, c - a);
            float nn = n.sqrMagnitude;
            if (nn > 1e-20f)
            {
                float d0 = Vector3.Dot(p0 - a, n), d1 = Vector3.Dot(p1 - a, n);
                if ((d0 <= 0f && d1 >= 0f) || (d0 >= 0f && d1 <= 0f))
                {
                    float den = d0 - d1;
                    float s = Mathf.Abs(den) > 1e-30f ? d0 / den : 0f;
                    Vector3 x = p0 + (p1 - p0) * s;
                    if (Inside(x, a, b, c, n)) { near = x; return 0f; }
                }
            }
            float best = PointTriangleDistanceSq(p0, a, b, c, out near);
            float e = PointTriangleDistanceSq(p1, a, b, c, out Vector3 q);
            if (e < best) { best = e; near = q; }
            e = SegmentSegmentDistanceSq(p0, p1, a, b, out q); if (e < best) { best = e; near = q; }
            e = SegmentSegmentDistanceSq(p0, p1, b, c, out q); if (e < best) { best = e; near = q; }
            e = SegmentSegmentDistanceSq(p0, p1, c, a, out q); if (e < best) { best = e; near = q; }
            return best;
        }

        static bool Inside(Vector3 x, Vector3 a, Vector3 b, Vector3 c, Vector3 n)
        {
            return Vector3.Dot(Vector3.Cross(b - a, x - a), n) >= 0f && Vector3.Dot(Vector3.Cross(c - b, x - b), n) >= 0f && Vector3.Dot(Vector3.Cross(a - c, x - c), n) >= 0f;
        }

        /// <summary>Squared distance from p to the triangle a b c; near: the closest point on it (Ericson, Real-Time Collision Detection 5.1.5).</summary>
        public static float PointTriangleDistanceSq(Vector3 p, Vector3 a, Vector3 b, Vector3 c, out Vector3 near)
        {
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) { near = a; return ap.sqrMagnitude; }
            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) { near = b; return bp.sqrMagnitude; }
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) { float v = d1 / (d1 - d3); near = a + ab * v; return (p - near).sqrMagnitude; }
            Vector3 cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) { near = c; return cp.sqrMagnitude; }
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) { float w = d2 / (d2 - d6); near = a + ac * w; return (p - near).sqrMagnitude; }
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f) { float w = (d4 - d3) / ((d4 - d3) + (d5 - d6)); near = b + (c - b) * w; return (p - near).sqrMagnitude; }
            float den = 1f / (va + vb + vc);
            float vv = vb * den, ww = vc * den;
            near = a + ab * vv + ac * ww;
            return (p - near).sqrMagnitude;
        }

        /// <summary>Squared distance between segments p1 q1 and p2 q2; near: the closest point on the second (Ericson 5.1.9).</summary>
        public static float SegmentSegmentDistanceSq(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2, out Vector3 near)
        {
            Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = d1.sqrMagnitude, e = d2.sqrMagnitude, f = Vector3.Dot(d2, r);
            float s, t;
            if (a <= 1e-20f && e <= 1e-20f) { near = p2; return r.sqrMagnitude; }
            if (a <= 1e-20f) { s = 0f; t = Mathf.Clamp01(f / e); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e <= 1e-20f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else
                {
                    float b = Vector3.Dot(d1, d2), den = a * e - b * b;
                    s = den > 1e-20f ? Mathf.Clamp01((b * f - c * e) / den) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                    else if (t > 1f) { t = 1f; s = Mathf.Clamp01((b - c) / a); }
                }
            }
            Vector3 c1 = p1 + d1 * s;
            near = p2 + d2 * t;
            return (c1 - near).sqrMagnitude;
        }
    }
}

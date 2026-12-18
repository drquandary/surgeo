using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // Self-checks printed as pass/fail lines (-surgeo-selfcheck 1), so a run's summary does not rest on pictures alone. Generic: no
    // case, organ or id is named here. Each line starts "[Surgeo] SELFCHECK <kind> step='<step>'" and ends PASS or FAIL;
    // Tools/Regress/selfcheck_summary.py reads them back from the player log.
    //   census: organ renderers inside the scope's frustum (plus a margin) that are NOT drawn by the level-set path: drawn by a
    //           StaticSplatRenderer, by the world's old mesh skin, or as the plain mesh. PASS when none.
    //   clip:   for each clip placed, the particles it squeezed (the ClipPick slab rule, taken from the first positions after the request).
    //           FAIL reasons: empty_group (nothing squeezed); off_its_group (the pivot's distance to the nearest squeezed particle is over
    //           1 mm more than at placement); torn (a squeezed particle is over twice as far from the group's centroid as at placement,
    //           at least 0.5 mm). A group mostly bagged (with_specimen=1) is judged the same. drift_mm and turn_deg (the pivot's place
    //           and the clip's turn in the group's best-fit frame) are information only. Not done: a group split in two by a cut.
    //   tip:    per instrument, the deepest a tip or jaw capsule (TipCapsule) lay in particles since the last report: FAIL over 1 mm.
    //           The capsules are those of the moment the position readback was asked for. An instrument that holds, is active or is
    //           engaged (at work on tissue) has no capsule: tissue grasped or clipped is meant to be inside its tool.
    //   bag:    the particles in the bag now (the specimen's final check is read from the bag log lines by the summary script).
    public sealed partial class DissectWorld
    {
        public static readonly bool SelfCheck = SurgeoCommandLine.RawValue("-surgeo-selfcheck") == "1";
        const float SelfCheckLimit = 0.001f;
        const float SelfCheckTurnLimit = 25f;      // degrees a clip may turn in its group frame since it was placed
        const float SeeRange = 0.15f;      // the census looks this far from the scope tip (m)

        sealed class ScClip
        {
            public string Name; public int Organ; public Vector3 At, Axis, Squeeze; public float Half, Reach;
            public Vector4 Open;      // the open jaws' span ClipPick also took (x half gap along the closing way, y half length; 0 = none)
            public Transform Mark; public int[] Group; public int Version; public float FirstOffset = float.NaN;
            public float[] D0; public float NearSq0 = float.NaN;      // each squeezed particle's distance from the group's centroid, and the pivot's from the nearest one, at placement
            public Vector3[] Axes, PrevAxes; public Vector3 Off0; public Quaternion Rel0; public bool Framed;
            public int Slot = -1;      // the clip's slot on the GPU (ClipReq.Slot), for -surgeo-selfcheck-clip-own
        }
        // ---- -surgeo-selfcheck-clip-own 1 (default 0): check (b) judges the particles the clip holds on the GPU (ClipPick's own list,
        // read back by ClipGroupTry, the list the drawn clip follows), not a list the check rebuilds on the CPU from later positions.
        // The rebuilt list is not the clip's: ClipPick leaves out pinned and loose particles and takes the positions of the step it ran,
        // the CPU rule takes neither, and caps at the first 256 by index where the GPU keeps the first 256 to arrive. Run G (12-02,
        // rootG2/rootG3): the cystic duct's clip 4 held 161 and 42 particles, the check judged 74 and 111; clip 6 held 195 and 208, the
        // check judged 256. Its "torn" verdicts were on particles no clip squeezed. Generic: no case or organ names.
        static readonly bool s_ScClipOwn = SurgeoCommandLine.RawValue("-surgeo-selfcheck-clip-own") == "1";
        // ---- -surgeo-selfcheck-clip-why 1 (default 0, information only): for a torn clip, its particles past twice their placed distance from the
        // group's mean: how many, how far, which _info flags they carry (pinned, cut loose, bagged, fine), and the nearest instrument tip capsule
        // to them (the tips of the readback's moment). ClipMatch leaves out pinned and hard-held particles (Pinned(): a particle in the jaws), so
        // jaws on a clip's tissue would carry part of its group away. Runs H1, H2, I1 (12-03): cystic duct clips torn while the gall bladder came
        // off the liver bed, judged on their own particles; -surgeo-world-clip-fine did not stop it.
        static readonly bool s_ScClipWhy = SurgeoCommandLine.RawValue("-surgeo-selfcheck-clip-why") == "1";
        void ClipTornWhy(ScClip c, Vector3[] x, Vector3 mean, string step)
        {
            int far = 0, pin = 0, loose = 0, bag = 0, fine = 0; float most = 0f, tipNear = float.MaxValue; string tipName = "none";
            for (int i = 0; i < c.Group.Length && c.D0 != null && i < c.D0.Length; i++)
            {
                int a = c.Group[i]; float d = (x[a] - mean).magnitude;
                if (d <= 2f * Mathf.Max(c.D0[i], 0.0005f)) continue;
                far++; most = Mathf.Max(most, d);
                int f = _info[a];
                if ((f & PinBit) != 0) pin++;
                if ((f & Loose) != 0) loose++;
                if ((f & BagBit) != 0) bag++;
                if ((f & FineBit) != 0) fine++;
                foreach (var cap in _scSnap[_posVersion & 1])
                {
                    Vector3 seg = cap.p1 - cap.p0; float t = Mathf.Clamp01(Vector3.Dot(x[a] - cap.p0, seg) / Mathf.Max(1e-8f, seg.sqrMagnitude));
                    float dd = (x[a] - (cap.p0 + seg * t)).magnitude - cap.r;
                    if (dd < tipNear) { tipNear = dd; tipName = cap.name; }
                }
            }
            Debug.Log("[Surgeo] SELFCHECK clip why step='" + step + "' clip='" + (c.Mark != null ? c.Mark.name : c.Name) + "' far=" + far + " of " + c.Group.Length + " farthest_mm=" + (most * 1000f).ToString("0.00") +
                      " pinned=" + pin + " loose=" + loose + " bagged=" + bag + " fine=" + fine + " nearest_tip='" + tipName + "' tip_mm=" + (tipNear < float.MaxValue ? (tipNear * 1000f).ToString("0.0") : "none") + " INFO");
        }
        readonly List<ScClip> _scClips = new List<ScClip>();
        readonly Dictionary<string, float> _scTip = new Dictionary<string, float>();
        readonly Dictionary<string, (float depth, string organ)> _scStatic = new Dictionary<string, (float depth, string organ)>();
        int _scVersion = -1, _scAskedStep = -100000;
        static readonly int SelfCheckEvery = Mathf.Max(1, (int)Arg("-surgeo-selfcheck-every", 10f));      // steps between forced position readbacks (not every step: it costs frame time)
        // the tips' capsules when each position readback was asked for (the positions are of that moment, not of the frame they arrive in)
        readonly List<(string name, Vector3 p0, Vector3 p1, float r)>[] _scSnap = { new List<(string, Vector3, Vector3, float)>(), new List<(string, Vector3, Vector3, float)>() };
        // each clip's first offset from its group's centroid (the clip model's pivot against the vessel)

        void SelfCheckNoteClip(int organ, string name, Vector3 centre, Vector3 axis, Vector3 squeeze, float half, float reach, Vector4 open, int slot)
        {
            if (!SelfCheck) return;
            _scClips.Add(new ScClip { Name = name, Organ = organ, At = centre, Axis = axis, Squeeze = squeeze, Half = half, Reach = reach, Open = open, Version = _posVersion, Slot = slot });
            ToolChecksNoteAction("clip", centre, organ);      // -surgeo-selfcheck-tools (DissectWorld.ToolChecks.cs): is the clip seen
        }

        /// <summary>The clip just placed (its model drawn): the latest request without one belongs to it.</summary>
        public void SelfCheckClipPlaced(Transform mark)
        {
            if (!SelfCheck || mark == null) return;
            for (int i = _scClips.Count - 1; i >= 0; i--) if (_scClips[i].Mark == null) { _scClips[i].Mark = mark; return; }
        }

        /// <summary>Each step (PositionsUpkeep): keeps the positions read back, picks each clip's group, and the tips' depth in particles.</summary>
        void SelfCheckTick()
        {
            if (!SelfCheck || !_built) return;
            PieceChecksTick();      // -surgeo-selfcheck-pieces (DissectWorld.PieceChecks.cs): before the tips' snapshot below, on the same values
            ToolChecksTick();       // -surgeo-selfcheck-tools (DissectWorld.ToolChecks.cs): before this step's readback request
            CensusTick();
            SeeThroughTick();       // -surgeo-selfcheck-holes (DissectWorld.SeeThrough.cs): after the census, which goes first in the depth pass
            if (StaticSplatRenderer.StaticDepthOrgans > 0 && _step % 10 == 0) SelfCheckStaticDepth();      // every 10th step and at each step end (SelfCheckReport)
            if (_step - _scAskedStep >= SelfCheckEvery)
            {
                _scAskedStep = _step; _posAsked = Time.unscaledTime;
                // the capsules now: the readback this asks for (version + 1, or the one after if one is under way) shows the particles as of about now
                if (!_posReading)      // a readback under way will show the particles of an earlier moment: that one's snapshot stays
                {
                    var snap = _scSnap[(_posVersion + 1) & 1]; snap.Clear();
                    foreach (LapInstrument li in LapInstrument.All)
                        if (li != null && li.isActiveAndEnabled && !li.Engaged && li.TipCapsule(out Vector3 s0, out Vector3 s1, out float sr)) snap.Add((li.name, s0, s1, sr));
                }
            }
            if (_posVersion <= 0 || _posVersion == _scVersion) return;
            _scVersion = _posVersion;
            Vector3[] x = _posX[_posVersion & 1]; int[] og = _posOrgan[_posVersion & 1];
            if (x == null || og == null) return;
            MotionChecksSample(x, og);
            foreach (ScClip c in _scClips)
            {
                if (c.Group != null || _posVersion <= c.Version) continue;
                if (s_ScClipOwn && c.Slot >= 0)
                {
                    // the clip's own particles (ClipGroupTry: one read-back a few steps after ClipPick ran); until they are there, no group yet
                    if (ClipGroupTry(c.Slot, out int[] own)) { c.Group = (int[])own.Clone(); Debug.Log("[Surgeo] SELFCHECK clip own: '" + c.Name + "' slot " + c.Slot + " judged on the " + own.Length + " particles the clip holds."); }
                    continue;
                }
                // ClipPick's rule (DissectWorld.compute): the organ's particles in a slab Half either side of the centre along the axis, within Reach,
                // or in the open jaws' span when the plan asked for it (-surgeo-world-clip-open-pick). Without the open span here, a clip that took
                // only open-span particles (the plan's FALLBACK) was checked against an empty group: empty_group though it held 44 to 87 particles
                // (fillshade_ls cystic artery clip 3, fillshade_adrenal middle suprarenal artery clip 3)
                Vector3 ax = c.Axis.normalized, sq = Vector3.ProjectOnPlane(c.Squeeze, ax).normalized;
                var list = new List<int>(64);
                for (int a = 0; a < _nodes && list.Count < ClipCap; a++)
                {
                    if (og[a] != c.Organ) continue;
                    Vector3 d = x[a] - c.At;
                    float u = Vector3.Dot(d, ax);
                    if (Mathf.Abs(u) > c.Half) continue;
                    float w = Vector3.Dot(d, sq);
                    Vector3 v = d - u * ax - w * sq;
                    bool inOpen = c.Open.x > 0f && Mathf.Abs(w) <= c.Open.x && v.magnitude <= c.Open.y;
                    if (v.sqrMagnitude + w * w > c.Reach * c.Reach && !inOpen) continue;
                    list.Add(a);
                }
                c.Group = list.ToArray();
            }
            foreach (var cap in _scSnap[_posVersion & 1])
            {
                string toolName = cap.name; Vector3 p0 = cap.p0, p1 = cap.p1; float r = cap.r;
                Vector3 lo = Vector3.Min(p0, p1) - Vector3.one * (r + 0.01f), hi = Vector3.Max(p0, p1) + Vector3.one * (r + 0.01f);
                Vector3 seg = p1 - p0; float sl = Mathf.Max(1e-8f, seg.sqrMagnitude);
                float deepest = 0f;
                for (int a = 0; a < _nodes; a++)
                {
                    if (og[a] < 0) continue;
                    Vector3 q = x[a];
                    if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) continue;
                    float t = Mathf.Clamp01(Vector3.Dot(q - p0, seg) / sl);
                    float dist = (q - (p0 + seg * t)).magnitude;
                    float pr = (_info[a] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                    deepest = Mathf.Max(deepest, r + pr - dist);
                }
                _scTip.TryGetValue(toolName, out float was);
                _scTip[toolName] = Mathf.Max(was, deepest);
            }
        }

        /// <summary>
        /// The best-fit frame of a point group: its mean and the principal axes of its covariance (Jacobi), unit, right handed. Given
        /// reference axes, each axis is the one most parallel to a reference axis, its sign turned to agree.
        /// </summary>
        static void GroupFrame(Vector3[] x, int[] idx, Vector3[] reference, out Vector3 mean, out Vector3[] ax, out float spreadRatio)
        {
            mean = Vector3.zero;
            foreach (int a in idx) mean += x[a];
            mean /= Mathf.Max(1, idx.Length);
            float[,] c = new float[3, 3];
            foreach (int a in idx) { Vector3 d = x[a] - mean; for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) c[i, j] += d[i] * d[j]; }
            float[,] v = { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
            for (int sweep = 0; sweep < 24; sweep++)
            {
                float off = Mathf.Abs(c[0, 1]) + Mathf.Abs(c[0, 2]) + Mathf.Abs(c[1, 2]);
                if (off < 1e-14f) break;
                for (int p = 0; p < 2; p++) for (int q = p + 1; q < 3; q++)
                {
                    if (Mathf.Abs(c[p, q]) < 1e-18f) continue;
                    float th = 0.5f * Mathf.Atan2(2f * c[p, q], c[q, q] - c[p, p]), cs = Mathf.Cos(th), sn = Mathf.Sin(th);
                    for (int k = 0; k < 3; k++) { float a = c[k, p], b = c[k, q]; c[k, p] = cs * a - sn * b; c[k, q] = sn * a + cs * b; }
                    for (int k = 0; k < 3; k++) { float a = c[p, k], b = c[q, k]; c[p, k] = cs * a - sn * b; c[q, k] = sn * a + cs * b; }
                    for (int k = 0; k < 3; k++) { float a = v[k, p], b = v[k, q]; v[k, p] = cs * a - sn * b; v[k, q] = sn * a + cs * b; }
                }
            }
            var e = new Vector3[3]; var w = new float[3];
            for (int i = 0; i < 3; i++) { e[i] = new Vector3(v[0, i], v[1, i], v[2, i]).normalized; w[i] = c[i, i]; }
            Array.Sort(w, e); Array.Reverse(e);      // the largest spread first
            // the least ratio between the neighbouring principal spreads (standard deviations): near 1, two axes are not told apart
            spreadRatio = Mathf.Min(Mathf.Sqrt(Mathf.Max(w[2], 1e-20f) / Mathf.Max(w[1], 1e-20f)), Mathf.Sqrt(Mathf.Max(w[1], 1e-20f) / Mathf.Max(w[0], 1e-20f)));
            ax = new Vector3[3];
            if (reference != null)
            {
                var used = new bool[3];
                for (int r = 0; r < 3; r++)
                {
                    int best = -1; float bd = -1f;
                    for (int i = 0; i < 3; i++) if (!used[i] && Mathf.Abs(Vector3.Dot(e[i], reference[r])) > bd) { bd = Mathf.Abs(Vector3.Dot(e[i], reference[r])); best = i; }
                    used[best] = true;
                    ax[r] = Vector3.Dot(e[best], reference[r]) < 0f ? -e[best] : e[best];
                }
            }
            else ax = e;
            if (Vector3.Dot(Vector3.Cross(ax[0], ax[1]), ax[2]) < 0f) ax[2] = -ax[2];
        }

        /// <summary>
        /// Check (e): how deep each instrument lies inside the static organs on the paper's surface (they have no particles, so nothing pushes
        /// them): the tip and jaw points (the capsule when there is one, else the tip and 2, 4, 6 mm behind it) and the shaft from 5 mm past
        /// its port to the tip every 5 mm, each deeper by the instrument's radius (the capsule's surface, not its axis). Every 10th step and at each
        /// step end. For each tool, the organs its own trocar's axis pierces (on it or within 3 mm, outer end to inner end) are left out.
        /// </summary>
        void SelfCheckStaticDepth()
        {
            var pierced = new HashSet<string>();
            foreach (LapInstrument li in LapInstrument.All)
            {
                if (li == null || !li.isActiveAndEnabled || li.Tip == null) continue;
                var pts = new List<(Vector3 p, float r)>(24);
                Vector3 fwd = li.transform.forward;
                if (li.WireHook)
                {
                    var wire = li.CurrentWire;
                    for (int k = 0; k <= 9; k++) pts.Add((Vector3.Lerp(wire.Root, wire.Bend, k / 9f), LapInstrument.WireRadius));
                    for (int k = 1; k <= 4; k++) pts.Add((Vector3.Lerp(wire.Bend, wire.End, k / 4f), LapInstrument.WireRadius));
                }
                else if (li.TipCapsule(out Vector3 c0, out Vector3 c1, out float cr))
                {
                    float len = (c1 - c0).magnitude; int ns = Mathf.Max(1, Mathf.CeilToInt(len / 0.002f));
                    for (int i = 0; i <= ns; i++) pts.Add((Vector3.Lerp(c0, c1, i / (float)ns), cr));
                }
                else for (int i = 0; i < 4; i++) pts.Add((li.Tip.position - fwd * (0.002f * i), li.ShaftRadius));
                // The organs this tool's own port pierces (the wall's muscles, the lining) are left out for it: any organ that lies on, or within 3 mm of,
                // the trocar's axis from its outer end to its inner end. Decided by the geometry of the port, not by names.
                pierced.Clear();
                if (li.Port != null)
                {
                    Trocar tr = li.Port; Vector3 ta = tr.transform.forward, outer = tr.transform.position - ta * (tr.PivotDepth + 0.005f), inner = tr.transform.position + ta * (tr.Inside + 0.005f);
                    for (float d = 0f; d <= 1.0001f; d += 0.05f) StaticSplatRenderer.StaticOrgansNear(Vector3.Lerp(outer, inner, d), 0.003f, pierced);
                }
                Vector3 from = li.Port != null ? li.Port.transform.position + (li.Tip.position - li.Port.transform.position).normalized * 0.005f : li.Tip.position - fwd * 0.2f;
                if (li.WireHook)
                {
                    // The tip is off axis. Only the shaft up to the wire root has shaft radius.
                    Vector3 root = li.CurrentWire.Root;
                    Vector3 start = li.Port != null ? li.Port.transform.position : root - fwd * 0.2f;
                    from = root + fwd * (Vector3.Dot(start - root, fwd) + 0.005f);
                    float length = Vector3.Dot(root - from, fwd);
                    int n = Mathf.Max(1, Mathf.CeilToInt(length / 0.002f));
                    if (length > 0f) for (int k = 0; k <= n; k++) pts.Add((Vector3.Lerp(from, root, k / (float)n), li.ShaftRadius));
                }
                else
                {
                    float shaftLen = (li.Tip.position - from).magnitude;
                    if (shaftLen > 0.005f) for (float d = 0f; d < shaftLen; d += 0.005f) pts.Add((Vector3.Lerp(from, li.Tip.position, d / shaftLen), li.ShaftRadius));
                }
                Vector3 peak = default;
                float peakRadius = 0f;
                float best = 0f; string bestOrgan = null;
                foreach (var pr in pts)
                {
                    float depth = StaticSplatRenderer.StaticDepthAt(pr.p, out string organ, pierced);
                    if (organ == null) continue;
                    depth += pr.r;
                    if (depth > best) { best = depth; bestOrgan = organ; peak = pr.p; peakRadius = pr.r; }
                }
                _scStatic.TryGetValue(li.name, out var was);
                if (li.WireHook && best > Mathf.Max(was.depth, 0.001f))
                    WirePeak(li, "static", peak, peakRadius, best, bestOrgan, pierced);
                if (best > was.depth) _scStatic[li.name] = (best, bestOrgan);
                else if (!_scStatic.ContainsKey(li.name)) _scStatic[li.name] = (0f, null);
            }
        }

        static readonly bool AuditPeakMesh = SurgeoCommandLine.RawValue("-surgeo-lap-contact-detour") == "1" &&
            SurgeoCommandLine.RawValue("-surgeo-lap-pose-audit") == "1";

        void WirePeak(LapInstrument li, string check, Vector3 point, float radius, float depth, string organ, HashSet<string> pierced)
        {
            float built = StaticSplatRenderer.StaticDepthAsBuiltAlong(point, point, 0.002f, radius + 0.002f, pierced, out string other, out _);
            string mm = other == null ? "none" : ((built + radius) * 1000f).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            // StaticSolid is negative inside. Convert to penetration and preserve missing samples.
            bool guardActive = StaticSolid.Active;
            bool guardHit = StaticSolid.Distance(point, out _, out float guard);
            string guardMm = guardHit ? ((radius - guard) * 1000f).ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "missing";
            if (AuditPeakMesh)
                Debug.Log($"[Surgeo] PeakMesh frame={Time.frameCount} check={check} organ='{organ}' at={point:F6} radius_mm={radius*1000f:F2} " +
                          StaticSplatRenderer.PeakMeshSample(organ, point));
            Debug.Log($"[Surgeo] WirePeak check={check} step={_step} frame={Time.frameCount} tool='{li.name}' at={point:F6} radius_mm={radius * 1000f:F2} live_mm={depth * 1000f:F2} live='{organ}' built_mm={mm} built='{other}' guard_mm={guardMm} guard_active={guardActive} guard_missing={!guardHit} tip={li.Tip.position:F6} axis={li.transform.forward:F6} up={li.transform.up:F6}");
        }

        // ---- census v2 (-surgeo-census-depth 1): organs SEEN on a plain mesh, by the depth test of CensusDepthPass
        readonly Dictionary<MeshRenderer, int> _cdSeenStep = new Dictionary<MeshRenderer, int>();
        readonly Queue<(string step, SortedSet<string> names, int frustumOnly, int frame)> _cdEnds = new Queue<(string, SortedSet<string>, int, int)>();
        bool _cdEndWait;
        int _cdLastFrame = -1000, _cdConvBase, _cdConvFramesBase;
        Endoscope _cdScope;
        int _cdSelfNext;
        readonly HashSet<MeshRenderer> _cdAsked = new HashSet<MeshRenderer>();      // meshes RequestConvert was called for, until they are seen converted
        // -surgeo-selfcheck-static-levelset 1 (default off; CHANGES WHAT (a) MEASURES): a static organ in view that is drawn with the paper's level-set surface
        // (StaticSplatRenderer.OnLevelSet) is not a census failure; one that fell back to the old bake still is. Such organs are not simulated, so the census
        // line counts them in static_levelset=M right after not_levelset=N (the owner decides whether a still organ with the paper's surface meets need 1).
        // It also counts plain meshes by the size floor (a bounds diagonal of 5 mm, IsPlainTissueMesh) instead of 200 vertices: STRICTER, the low-poly
        // atlas bowel and small vessels are no longer invisible to the census.
        static readonly bool s_ScStaticLs = SurgeoCommandLine.RawValue("-surgeo-selfcheck-static-levelset") == "1";
        readonly Dictionary<SortedSet<string>, int> _cdStaticLs = new Dictionary<SortedSet<string>, int>();      // a queued step's static_levelset count, by its base name set
        string StaticLsKey(SortedSet<string> baseNames)
        {
            if (!s_ScStaticLs) return "";
            _cdStaticLs.TryGetValue(baseNames, out int n); _cdStaticLs.Remove(baseNames);
            return " static_levelset=" + n;
        }

        // -surgeo-census-selftest-world 1 (default off): the census self-test also takes points on the WORLD's drawn tissue. Its points were statics and the
        // lining only, nearest first, with no occlusion test (CensusSelfTestPoints), while the world's own organs (gall bladder, liver), which no static draws,
        // lie in front of them: in every stored depth-mode run "on the visible surface" read 0 to 3 % for every mapping (fast1_ls: buffer 44-97 mm, the
        // points 130-142 mm) and the fail-safe blocked the census and every conversion. Here: from the positions the self-check already reads back (no new
        // readback), the particle nearest the lens in each cell of a 16 x 16 screen grid, inside the scope's round field, of a world organ the world draws
        // (its level set or its skin), moved toward the lens by half its lattice spacing: the paper's surface lies at the particle radius h / 2 outside the
        // outer particle centres (quad_splat_ms.glsl:259, rad = h / 2). The test, its 10 % threshold and its fail-safe are unchanged.
        static readonly bool s_ScSelfWorld = SurgeoCommandLine.RawValue("-surgeo-census-selftest-world") == "1";

        // -surgeo-census-selftest-inside 1 (default off): the census self-test waits until the scope's lens is in the abdomen: past the inner end of the
        // cannula of a port it goes through (Trocar: +Z into the abdomen, the cannula InsideLength + Deeper beyond the pivot; the lens on that axis
        // within the port's bore). Run depthD1 (12-02): both tries ran at the Veress needle and the umbilical port, with the lens still outside the
        // body, so every test point lay behind the wall (the buffer read 46 to 100 mm, the points 137 to 162 mm, a near-constant ratio of 0.5), and
        // the second try passed by chance at 10.9 % on the row-flipped reading, which the census then used. Test-only reading; no name is used.
        static readonly bool s_ScSelfInside = SurgeoCommandLine.RawValue("-surgeo-census-selftest-inside") == "1";

        static bool LensInAbdomen(Camera cam)
        {
            Vector3 p = cam.transform.position;
            foreach (Trocar t in UnityEngine.Object.FindObjectsByType<Trocar>(FindObjectsSortMode.None))
            {
                if (t == null || t.Insertion < 0.99f) continue;
                Vector3 v = p - t.transform.position, f = t.transform.forward;
                float along = Vector3.Dot(v, f);
                if (along > t.InsideLength + t.Deeper && (v - along * f).magnitude < Mathf.Max(0.01f, t.Diameter)) return true;
            }
            return false;
        }
        void CensusWorldPoints(Camera cam, List<Vector3> pts, int max)
        {
            if (!_built || _posVersion <= 0 || _coarse == null) return;
            Vector3[] x = _posX[_posVersion & 1]; int[] og = _posOrgan[_posVersion & 1];
            if (x == null || og == null) return;
            const int G = 16;
            var best = new int[G * G]; var bestZ = new float[G * G];
            for (int c = 0; c < best.Length; c++) { best[c] = -1; bestZ[c] = float.MaxValue; }
            var drawn = new bool[_organs.Count];
            for (int oi = 0; oi < _organs.Count; oi++)
            {
                Organ o = _organs[oi];
                bool shown = o.Renderer == null || (o.Renderer.enabled && o.Renderer.gameObject.activeInHierarchy);
                drawn[oi] = !o.Lining && shown && (_ls.ContainsKey(o) || (o.Draw != null && o.Draw.activeInHierarchy));
            }
            float w = cam.pixelWidth, h = cam.pixelHeight, r = 0.45f * (_cdScope != null ? _cdScope.MaskDiameter : 1.08f) * h;      // a 10 % margin inside the round field
            int n = Mathf.Min(x.Length, og.Length);
            for (int a = 0; a < n; a++)
            {
                int oi = og[a];
                if (oi < 0 || oi >= drawn.Length || !drawn[oi]) continue;      // skipped (pinned, lining, loose, bagged) or not drawn by the world
                Vector3 v = cam.WorldToViewportPoint(x[a]);
                if (v.z <= cam.nearClipPlane || v.x < 0f || v.x >= 1f || v.y < 0f || v.y >= 1f) continue;
                float dx = (v.x - 0.5f) * w, dy = (v.y - 0.5f) * h;
                if (dx * dx + dy * dy > r * r) continue;
                int cell = Mathf.Min(G - 1, (int)(v.x * G)) + G * Mathf.Min(G - 1, (int)(v.y * G));
                if (v.z < bestZ[cell]) { bestZ[cell] = v.z; best[cell] = a; }
            }
            Vector3 eye = cam.transform.position;
            int added = 0;
            for (int c = 0; c < best.Length && added < max && pts.Count < 512; c++)
            {
                int a = best[c];
                if (a < 0) continue;
                float hs = a < _nodesC || _fine == null ? _coarse.H : _fine.H;
                pts.Add(x[a] + (eye - x[a]).normalized * (0.5f * hs)); added++;
            }
            Debug.Log("[Surgeo] census self-test: " + added + " points on the world's drawn tissue (the particle nearest the lens in each of the " + (G * G) + " screen cells, moved h / 2 toward it; positions version " + _posVersion + ").");
        }

        /// <summary>The plain tissue meshes in the scope's frustum that are drawn as meshes now (not the world's, not on the paper surface).</summary>
        List<MeshRenderer> CensusCandidates(Camera cam)
        {
            var list = new List<MeshRenderer>();
            Plane[] planes = GeometryUtility.CalculateFrustumPlanes(cam);
            var skip = new HashSet<Renderer>();
            foreach (Organ o in _organs) if (o.Renderer != null) skip.Add(o.Renderer);
            foreach (StaticSplatRenderer ssr in UnityEngine.Object.FindObjectsByType<StaticSplatRenderer>(FindObjectsSortMode.None)) { var m = ssr.GetComponent<MeshRenderer>(); if (m != null) skip.Add(m); }
            foreach (MeshRenderer mr in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            {
                if (!mr.enabled || mr.forceRenderingOff || !mr.gameObject.activeInHierarchy || skip.Contains(mr)) continue;
                if (!StaticSplatRenderer.IsPlainTissueMesh(mr, StaticSplatRenderer.EveryOn, false, s_ScStaticLs)) continue;
                if (!GeometryUtility.TestPlanesAABB(planes, mr.bounds)) continue;
                list.Add(mr);
            }
            return list;
        }

        /// <summary>Up to 512 points on surfaces that are certainly drawn: the meshes of the static level-set organs and the lining (front or back facing the lens), in the frustum.</summary>
        Vector3[] CensusSelfTestPoints(Camera cam)
        {
            var pts = new List<Vector3>(512);
            if (s_ScSelfWorld) CensusWorldPoints(cam, pts, 256);      // -surgeo-census-selftest-world 1: the world's front-most tissue first (nothing when off)
            Plane[] planes = GeometryUtility.CalculateFrustumPlanes(cam);
            Vector3 eye = cam.transform.position;
            var rends = new List<MeshRenderer>();
            foreach (StaticSplatRenderer ssr in UnityEngine.Object.FindObjectsByType<StaticSplatRenderer>(FindObjectsSortMode.None))
            { var m = ssr.GetComponent<MeshRenderer>(); if (m != null && ssr.isActiveAndEnabled && GeometryUtility.TestPlanesAABB(planes, m.bounds)) rends.Add(m); }
            rends.Sort((a, b) => (a.bounds.center - eye).sqrMagnitude.CompareTo((b.bounds.center - eye).sqrMagnitude));
            foreach (MeshRenderer mr in rends)
            {
                var mf = mr.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null || !mf.sharedMesh.isReadable) continue;
                Vector3[] v = mf.sharedMesh.vertices, nrm = mf.sharedMesh.normals;
                if (nrm.Length != v.Length) continue;
                int step = Mathf.Max(1, v.Length / 128);
                Transform t = mr.transform;
                for (int i = 0; i < v.Length && pts.Count < 512; i += step)
                {
                    Vector3 w = t.TransformPoint(v[i]);
                    Vector3 to = (eye - w).normalized, n = t.TransformDirection(nrm[i]).normalized;
                    if (Mathf.Abs(Vector3.Dot(n, to)) < 0.3f) continue;      // facing the lens (the lining normals may point either way)
                    bool inside = true;
                    foreach (Plane pl in planes) if (pl.GetDistanceToPoint(w) < 0f) { inside = false; break; }
                    if (inside) pts.Add(w);
                }
                if (pts.Count >= 512) break;
            }
            return pts.ToArray();
        }

        bool CensusCamera(out Camera cam, out float mask)
        {
            cam = null; mask = 1.08f;
            if (_cdScope == null) _cdScope = UnityEngine.Object.FindFirstObjectByType<Endoscope>();
            if (_cdScope == null || !_cdScope.InScope || _cdScope.Camera == null || !_cdScope.Camera.isActiveAndEnabled) return false;
            cam = _cdScope.Camera; mask = _cdScope.MaskDiameter;
            return true;
        }

        void CensusMerge(Dictionary<MeshRenderer, int> seen)
        {
            foreach (var kv in seen)
            {
                if (kv.Key == null || kv.Value < CensusDepth.MinSamples) continue;
                CensusDepth.NoteFirstSeen(kv.Key);
                // only when the self-test showed the depth read works: a suspect test reads every mesh as seen
                if (CensusDepth.SelfTestDone && !CensusDepth.Suspect && !CensusDepth.Broken && !_cdAsked.Contains(kv.Key)) { _cdAsked.Add(kv.Key); StaticSplatRenderer.RequestConvert(kv.Key); }      // on demand (-surgeo-static-levelset-ondemand 1; idempotent)
                _cdSeenStep.TryGetValue(kv.Key, out int was);
                if (kv.Value > was) _cdSeenStep[kv.Key] = kv.Value;
            }
        }

        void CensusUnavailable((string step, SortedSet<string> names, int frustumOnly, int frame) end, string why)
        {
            Debug.Log("[Surgeo] SELFCHECK census step='" + end.step + "' depth_test=unavailable (" + why + ") frustum_only_plain=" + end.frustumOnly + " not_levelset=" + end.names.Count + StaticLsKey(end.names) + " FAIL");
        }

        /// <summary>Every 30 frames, and when a step's end is waiting: one depth test (nothing on the frames between). Any request in flight times out after 240 frames.</summary>
        void CensusTick()
        {
            if (!CensusDepth.On) return;
            if (CensusDepth.Busy && Time.frameCount - CensusDepth.RequestFrame > 240) CensusDepth.Drop();      // its fail callback says so; Busy cannot stick
            if (_cdEnds.Count > 0 && !_cdEndWait && Time.frameCount - _cdEnds.Peek().frame > 480)
                CensusUnavailable(_cdEnds.Dequeue(), "no depth test was issued: the scope camera was not in view");
            if (CensusDepth.Busy || !CensusCamera(out Camera cam, out float mask)) return;
            if (CensusDepth.Broken)
            {
                while (_cdEnds.Count > 0) CensusUnavailable(_cdEnds.Dequeue(), "the depth dispatch did not run");
                return;
            }
            if (!CensusDepth.SelfTestDone && Time.frameCount >= _cdSelfNext && (!s_ScSelfInside || LensInAbdomen(cam)))      // -surgeo-census-selftest-inside 1: not before the lens is in
            {
                // the first census of the run: which pixel row mapping puts surfaces that are certainly drawn on the depth buffer surface
                Vector3[] stp = CensusSelfTestPoints(cam);
                if (stp.Length >= CensusDepth.SelfTestMin)
                {
                    CensusDepth.RequestSelfTest(cam, mask, stp, (f, best, diag) =>
                    {
                        Debug.Log("[Surgeo] census self-test (try " + CensusDepth.SelfTestTries + ", " + stp.Length + " points): on the visible surface: " + CensusDepth.CombinationNames[0] + " " + (f[0] * 100f).ToString("0.0") + " %, " + CensusDepth.CombinationNames[1] + " " + (f[1] * 100f).ToString("0.0") + " %, " +
                                  CensusDepth.CombinationNames[2] + " " + (f[2] * 100f).ToString("0.0") + " %, " + CensusDepth.CombinationNames[3] + " " + (f[3] * 100f).ToString("0.0") + " %; using " + (CensusDepth.Suspect ? "none: the depth test looks broken (all under 10 %)" : CensusDepth.CombinationNames[best]) + ".");
                        Debug.Log("[Surgeo] census self-test numbers: " + diag);
                        if (CensusDepth.s_SelfConsistent) Debug.Log("[Surgeo] census self-test consistent (-surgeo-census-selftest-consistent, decides the reading): " + CensusDepth.SelfConsistentNote);
                        _cdSelfNext = Time.frameCount + 90;      // a suspect test is tried again 90 frames on (3 tries)
                    },
                        () => Debug.LogWarning("[Surgeo] census self-test: no answer (dispatch skipped or timed out)."));
                    return;
                }
                // fewer than 32 known surfaces in view: tried again at the next census; the lines say self_test=none meanwhile
            }
            if (_cdEnds.Count > 0 && !_cdEndWait)
            {
                _cdEndWait = true;
                var end = _cdEnds.Peek();
                bool ok = CensusDepth.Request(cam, mask, CensusCandidates(cam),
                    seen => { CensusMerge(seen); _cdEnds.Dequeue(); _cdEndWait = false; CensusFinish(end.step, end.names, end.frustumOnly); },
                    () => { _cdEnds.Dequeue(); _cdEndWait = false; CensusUnavailable(end, CensusDepth.Broken ? "the depth dispatch did not run" : "no answer in 240 frames"); });
                if (!ok) _cdEndWait = false;
                _cdLastFrame = Time.frameCount;
                return;
            }
            if (_cdEnds.Count == 0 && Time.frameCount - _cdLastFrame >= 30)
            {
                _cdLastFrame = Time.frameCount;
                CensusDepth.Request(cam, mask, CensusCandidates(cam), seen => CensusMerge(seen));
            }
        }

        void CensusFinish(string step, SortedSet<string> baseNames, int frustumOnly)
        {
            // those asked for that are no longer plain meshes have been converted (the attacher's log line has the splats and time)
            _cdAsked.RemoveWhere(m => { if (m != null && StaticSplatRenderer.IsPlainTissueMesh(m, StaticSplatRenderer.EveryOn, false, s_ScStaticLs) && !m.forceRenderingOff) return false; CensusDepth.NoteConverted(m); return true; });
            var all = new SortedSet<string>(baseNames);
            int seenPlain = 0;
            var sb = new System.Text.StringBuilder();
            foreach (string n in baseNames) sb.Append(sb.Length > 0 ? " | " : "").Append(n);
            foreach (var kv in _cdSeenStep)
            {
                if (kv.Key == null || !StaticSplatRenderer.IsPlainTissueMesh(kv.Key, StaticSplatRenderer.EveryOn, false, s_ScStaticLs) || kv.Key.forceRenderingOff) continue;      // converted since
                seenPlain++; all.Add("seen-plain-mesh:" + kv.Key.name);
                sb.Append(sb.Length > 0 ? " | " : "").Append("seen-plain-mesh:").Append(kv.Key.name).Append(" (").Append(kv.Value).Append(" of ").Append(CensusDepth.SamplesPerMesh).Append(" samples)");
            }
            bool available = CensusDepth.SelfTestDone && !CensusDepth.Suspect && !CensusDepth.Broken && CensusDepth.Source >= 0 && CensusDepth.Source < CensusDepth.SourceOk.Length && CensusDepth.SourceOk[CensusDepth.Source];      // the chosen source must still answer (review note)
            int conv = CensusDepth.ConvertedCount - _cdConvBase, convFrames = CensusDepth.ConvertedFramesSum - _cdConvFramesBase;
            _cdConvBase = CensusDepth.ConvertedCount; _cdConvFramesBase = CensusDepth.ConvertedFramesSum;
            _cdSeenStep.Clear();
            Debug.Log("[Surgeo] SELFCHECK census step='" + step + "' not_levelset=" + all.Count + StaticLsKey(baseNames) + (CensusDepth.Suspect ? " depth_test=suspect" : "") + " self_test=" + (CensusDepth.Suspect ? "suspect" : (CensusDepth.SelfTestDone ? "ok" : "none")) + " seen_plain_mesh=" + seenPlain + " frustum_only_plain=" + frustumOnly + " converted_on_demand=" + conv +
                      " converted_after_frames=" + (conv > 0 ? (convFrames / (float)conv).ToString("0.0") : "n/a") + (all.Count > 0 ? " [" + sb + "]" : "") + " " + (all.Count == 0 && available ? "PASS" : "FAIL"));      // fail safe: a depth test not shown to work cannot pass
        }

        /// <summary>The lines for the step that has just finished (Done), to the log.</summary>
        public void SelfCheckReport(string step, Camera cam)
        {
            PieceChecksReport(step);      // -surgeo-selfcheck-pieces (DissectWorld.PieceChecks.cs): first, so step=<n> counts every call (the n-th Done)
            if (!SelfCheck || !_built) return;
            LetGoReport(step);      // -surgeo-selfcheck-letgo 1 (DissectWorld.LetGo.cs)
            string head = "[Surgeo] SELFCHECK ";
            // (a) organs in view not drawn the paper's way
            var names = new SortedSet<string>();
            int frustumOnly = 0;      // plain meshes in the frustum, range and cavity (the old test, no occlusion): info in depth mode
            int staticLs = 0;         // -surgeo-selfcheck-static-levelset 1: statics in view on the level-set path (not simulated), left out of names
            if (cam != null)
            {
                Plane[] planes = GeometryUtility.CalculateFrustumPlanes(cam);
                // What can be seen: in the frustum, within SeeRange of the scope tip, and inside the insufflated cavity (the box of the lining's
                // renderers, when the world has a lining); not an instrument, cannula or rig object (below)
                Vector3 eye = cam.transform.position;
                bool haveCavity = false; Bounds cavity = default;
                foreach (Organ lo in _organs)
                {
                    // the lining organ of the world has no Renderer: its filter's renderer, else its vertices as built
                    if (!lo.Lining) continue;
                    Renderer lr = lo.Filter != null ? lo.Filter.GetComponent<Renderer>() : null;
                    Bounds lb = default; bool got = false;
                    if (lr != null) { lb = lr.bounds; got = true; }
                    else if (lo.V != null && lo.V.Length > 0) { lb = new Bounds(lo.V[0], Vector3.zero); foreach (Vector3 v in lo.V) lb.Encapsulate(v); got = true; }
                    if (!got) continue;
                    if (!haveCavity) { cavity = lb; haveCavity = true; } else cavity.Encapsulate(lb);
                }
                bool InView(Renderer rr)
                {
                    if (rr == null) return false;
                    Bounds b = rr.bounds; b.Expand(0.02f);
                    if (b.SqrDistance(eye) > SeeRange * SeeRange || !GeometryUtility.TestPlanesAABB(planes, b)) return false;
                    return !haveCavity || cavity.Contains(rr.bounds.center);
                }
                var worldOrgan = new HashSet<Renderer>();
                var statics = new HashSet<Renderer>();
                foreach (StaticSplatRenderer ssr in UnityEngine.Object.FindObjectsByType<StaticSplatRenderer>(FindObjectsSortMode.None))
                {
                    var smr = ssr.GetComponent<MeshRenderer>();
                    if (smr != null) statics.Add(smr);
                }
                foreach (Organ o in _organs)
                {
                    if (o.Renderer == null) continue;
                    worldOrgan.Add(o.Renderer);
                    if (!InView(o.Renderer)) continue;
                    if (_ls.ContainsKey(o)) continue;      // the level-set path
                    if (o.Draw != null && o.Draw.activeInHierarchy) names.Add((o.Lining ? "lining-worldskin:" : "worldskin:") + o.Name);
                    else if (statics.Contains(o.Renderer)) names.Add((o.Lining ? "lining-static:" : "static:") + o.Name);
                }
                foreach (Renderer smr in statics)
                {
                    if (smr == null || worldOrgan.Contains(smr) || !smr.gameObject.activeInHierarchy || !InView(smr)) continue;
                    if (s_ScStaticLs && smr.GetComponent<StaticSplatRenderer>() is StaticSplatRenderer ssl && ssl.OnLevelSet) { staticLs++; continue; }      // the paper's surface, not simulated: counted, not failed
                    names.Add("static:" + smr.name);
                }
                // the one rule shared with StaticSplatRenderer.TryAttach ('every'): IsPlainTissueMesh; the cavity applies only when 'every' is on
                foreach (MeshRenderer mr in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
                {
                    if (mr.forceRenderingOff || worldOrgan.Contains(mr) || statics.Contains(mr)) continue;
                    if (!StaticSplatRenderer.IsPlainTissueMesh(mr, StaticSplatRenderer.EveryOn, false, s_ScStaticLs)) continue;
                    if (InView(mr)) { if (CensusDepth.On) frustumOnly++; else names.Add("oldmesh:" + mr.name); }      // depth mode: the old count is info only
                }
            }
            if (CensusDepth.On && cam != null)
            {
                // census v2: the plain meshes the scope SEES are known only when the depth test comes back, a few frames on: the line is written then
                var baseNames = new SortedSet<string>(names);
                if (s_ScStaticLs) _cdStaticLs[baseNames] = staticLs;      // printed with this step's line (StaticLsKey)
                _cdEnds.Enqueue((step, baseNames, frustumOnly, Time.frameCount));      // queued: a line is never lost to the next step's
                CensusTick();
            }
            else
            {
            var sbn = new System.Text.StringBuilder();
            foreach (string n in names) sbn.Append(sbn.Length > 0 ? " | " : "").Append(n);
            Debug.Log(head + "census step='" + step + "' not_levelset=" + names.Count + (s_ScStaticLs ? " static_levelset=" + staticLs : "") + (names.Count > 0 ? " [" + sbn + "]" : "") + (cam == null ? " (no scope camera)" : "") + " " + (names.Count == 0 && cam != null ? "PASS" : "FAIL"));
            }
            // (b) clips
            Vector3[] x = _posVersion > 0 ? _posX[_posVersion & 1] : null; int[] og = _posVersion > 0 ? _posOrgan[_posVersion & 1] : null;
            foreach (ScClip c in _scClips)
            {
                if (c.Mark == null || x == null) continue;
                Vector3 p = c.Mark.position;      // the clip model's pivot (the follow keeps its offset from where the tissue goes)
                int n = c.Group != null ? c.Group.Length : 0;
                float dGroup = float.MaxValue, dNear = float.MaxValue;
                float drift = float.MaxValue, turn = 0f; bool turnKnown = false; Vector3 mean = Vector3.zero;
                if (n > 0)
                {
                    foreach (int a in c.Group) dGroup = Mathf.Min(dGroup, (x[a] - p).magnitude);
                    GroupFrame(x, c.Group, c.Framed ? c.PrevAxes : null, out mean, out Vector3[] ax, out float ratio);      // matched to the last step's axes, so a swing of any size keeps them
                    Vector3 d = p - mean;
                    Vector3 off = new Vector3(Vector3.Dot(d, ax[0]), Vector3.Dot(d, ax[1]), Vector3.Dot(d, ax[2]));
                    Quaternion frame = Quaternion.LookRotation(ax[2], ax[1]);      // the group's turn: the right handed frame of its axes
                    Quaternion rel = Quaternion.Inverse(frame) * c.Mark.rotation;
                    if (!c.Framed) { c.Axes = ax; c.Off0 = off; c.Rel0 = rel; c.Framed = true; c.FirstOffset = d.magnitude; }
                    c.PrevAxes = ax;
                    drift = (off - c.Off0).magnitude;      // the pivot's place in the group's frame against its place when placed
                    turnKnown = n >= 3 && ratio >= 1.3f;      // fewer than 3 points, or two nearly equal spreads: no turn to tell
                    turn = turnKnown ? Quaternion.Angle(rel, c.Rel0) : 0f;      // the clip's turn in that frame
                }
                for (int a = 0; a < _nodes; a++) if (og[a] == c.Organ) dNear = Mathf.Min(dNear, (x[a] - p).magnitude);
                // The verdict (FollowOwn moves the clip rigidly with its group, so the pivot's place in the group is constant by construction; the
                // PCA drift and turn above are information only): the group must exist, the pivot must stay as near its squeezed particles as it
                // was placed, and the group must not come apart.
                bool withSpec = false;
                if (n > 0) { int bg = 0; foreach (int a in c.Group) if ((_info[a] & BagBit) != 0) bg++; withSpec = bg * 2 > n; }
                if (n > 0 && c.D0 == null)
                {
                    c.D0 = new float[n]; c.NearSq0 = dGroup;
                    for (int i = 0; i < n; i++) c.D0[i] = (x[c.Group[i]] - mean).magnitude;
                }
                string fail = "";
                if (n == 0) fail = "empty_group";
                else if (ToolChecks && c.NearSq0 > TcClipPlaceLimit(c.Reach)) fail = "placed_off_tissue";      // -surgeo-selfcheck-tools (DissectWorld.ToolChecks.cs)
                else if (dGroup > c.NearSq0 + SelfCheckLimit) fail = "off_its_group";
                else for (int i = 0; i < n && c.D0 != null && i < c.D0.Length; i++)
                    if ((x[c.Group[i]] - mean).magnitude > 2f * Mathf.Max(c.D0[i], 0.0005f)) { fail = "torn"; break; }
                if (fail == "torn" && s_ScClipWhy) ClipTornWhy(c, x, mean, step);
                string reason = (fail != "" ? " reason=" + fail : "") + " with_specimen=" + (withSpec ? 1 : 0) + " d_nearest_squeezed_at_placement_mm=" + (float.IsNaN(c.NearSq0) ? "none" : (c.NearSq0 * 1000f).ToString("0.00"));
                if (ToolChecks) reason += " placed_limit_mm=" + (TcClipPlaceLimit(c.Reach) * 1000f).ToString("0.00");      // -surgeo-selfcheck-tools: (b)'s placement limit
                bool pass = fail == "";
                Debug.Log(head + "clip step='" + step + "' clip='" + c.Mark.name + "' tissue='" + c.Name + "' squeezed=" + n + " d_squeezed_mm=" + (n > 0 ? ((mean - p).magnitude * 1000f).ToString("0.00") : "none") + " d_nearest_squeezed_mm=" + (n > 0 ? (dGroup * 1000f).ToString("0.00") : "none") + " d_nearest_particle_mm=" + (dNear < float.MaxValue ? (dNear * 1000f).ToString("0.00") : "none") + " offset_when_placed_mm=" + (float.IsNaN(c.FirstOffset) ? "none" : (c.FirstOffset * 1000f).ToString("0.00")) + " drift_mm=" + (drift < float.MaxValue ? (drift * 1000f).ToString("0.00") : "none") + " turn_deg=" + (turnKnown ? turn.ToString("0.0") : "n/a") + reason + " " + (pass ? "PASS" : "FAIL"));
            }
            // (d) instruments
            foreach (var kv in _scTip) Debug.Log(head + "tip step='" + step + "' tool='" + kv.Key + "' deepest_mm=" + (kv.Value * 1000f).ToString("0.00") + " " + (kv.Value <= SelfCheckLimit ? "PASS" : "FAIL"));
            _scTip.Clear();
            MotionChecksReport(head, step);
            ToolChecksReport(head, step);      // -surgeo-selfcheck-tools (DissectWorld.ToolChecks.cs)
            SeeThroughNoteStep(step);          // -surgeo-selfcheck-holes (DissectWorld.SeeThrough.cs): the step's sample, taken a few frames on
            // (e) instruments in static organs
            if (StaticSplatRenderer.StaticDepthOrgans > 0) SelfCheckStaticDepth();
            if (StaticSplatRenderer.StaticDepthOrgans > 0)
                foreach (var kv in _scStatic) Debug.Log(head + "static step='" + step + "' tool='" + kv.Key + "' organ='" + (kv.Value.organ ?? "none") + "' deepest_mm=" + (kv.Value.depth * 1000f).ToString("0.00") + " " + (kv.Value.depth <= SelfCheckLimit ? "PASS" : "FAIL"));
            else Debug.Log(head + "static step='" + step + "' no static organ on the paper surface kept a depth grid INFO");
            _scStatic.Clear();
            StaticSplatRenderer.StaticPairsReport(head, step);      // (x) -surgeo-selfcheck-static-pairs 1 (StaticSplatRenderer.PairCheck.cs); off: nothing
            // (c) the bag, now
            Debug.Log(head + "bag step='" + step + "' bagged_particles=" + BaggedNow + " INFO");
        }
    }
}

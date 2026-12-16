using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // Tool checks (-surgeo-selfcheck-tools 1, with -surgeo-selfcheck 1; default 0). Run I5 (12-04) passed every instrument check while
    // the video showed shafts crossing, shafts through the liver and the pancreas, and clips put on out of sight. Why the old checks passed:
    //   (d) tip and (s) shaft measure how deep PARTICLES lie inside a tool's capsule. The tools' own colliders push the world's particles off
    //       every shaft (LapInstrument.AddShaftCollider, 1.5 mm over the shaft, every group, DissectWorld.GatherShapes) and off the working
    //       ends (-surgeo-lap-tip-colliders): the particles sit at the capsule's surface by construction, so a shaft driven through the
    //       liver reads 0.00 mm while the liver's particles stand round it as a tunnel. (d) also leaves out a tool that holds, burns or is
    //       engaged, and both sample only every 10th step, the tips' snapshot paired with a readback asked up to 9 steps later.
    //   (e) static reads the depth grid through the DRAWN surface (StaticSplatRenderer.DepthLocal follows OrganGive's dent): OrganGive
    //       dents every static organ off the shafts, so a shaft reads clear of the dent it makes itself (I5: 0.00 mm on every line).
    //   Nothing compared tool with tool, nothing read the planner's "no clear way", and nothing asked whether a clip or a cut was seen.
    // The checks here (one line per step each, "[Surgeo] SELFCHECK <kind> step='<step>' ... PASS|FAIL"):
    //   (k) tool_pair:     every pair of tools in the body, sampled every world step: the closest distance between their capsules (the shaft
    //                      from the cannula's inner end to the jaws' hinge, and the working end from the hinge to the jaws' far end; radius
    //                      the shaft's) less both radii. FAIL when they overlap more than 0.5 mm.
    //   (r) tool_in_organ: each tool's shaft and working end inside an organ: static organs AS BUILT (no dent; trilinear on the kept grids,
    //                      every -surgeo-selfcheck-tools-static-every steps, its own port's organs left out), and the world's organs from
    //                      the positions read back (every readback, spread over the steps until the next): a stretch of shaft counts as
    //                      inside an organ when that organ's particles stand round it in at least -surgeo-selfcheck-tools-ring (6) of 8
    //                      sectors within 5.5 mm of its surface (a tunnel), 4 mm slices; plus any particle left inside the capsule. A
    //                      working end that holds, burns or is engaged on tissue is left out (its tissue is meant to be in it), and the shaft
    //                      is judged to 3 mm short of the hinge (10 mm when the jaws are at work). The depth is the longer of: the static
    //                      depth plus the shaft's radius, the tunnel's length (whole 4 mm slices), the deepest particle in the capsule. FAIL over 1 mm.
    //   (n) no_clear_way:  a tool the planner sent to a goal with no clear way (LapInstrument.MustReach, set where it logs "no clear way")
    //                      whose shaft or working end then lay in an organ, by (r)'s measures, more than 1 mm. One line per tool in the body.
    //   (w) action_view:   at each clip (DissectWorld.ClipOrgan) and cut (DissectWorld.Cut / OnSweep) the tool doing it (the nearest engaged
    //                      tool's working end, else the nearest tool) is tested from the scope's camera: its jaws' far end inside the round
    //                      image (Endoscope.MaskDiameter) and not hidden, a ray from the lens to 3 mm short of it meeting no other tool, no
    //                      drawn static surface and no world particle (2 or more of one organ). FAIL when off screen or hidden; it says by
    //                      what. Clips are all tested; cuts at most once per -surgeo-selfcheck-tools-view-every (15) steps for each tool.
    //                      An act with no tool within 40 mm (tool='none') counts off screen: it was made where no jaws were; the reason
    //                      names the nearest working end and its distance.
    //   (b) clip, here too: a clip FAILs (placed_off_tissue) when put on farther than the tube's radius + 2 mm from what it squeezes
    //                      (TcClipPlaceLimit, read in DissectWorld.SelfCheck.cs).
    //   tools_cost (INFO): the measured time of these checks in the step.
    // Generic: no case, organ or step names in any decision. Test-only readings; nothing in the simulation changes.
    public sealed partial class DissectWorld
    {
        static readonly bool s_ToolFlag = SurgeoCommandLine.RawValue("-surgeo-selfcheck-tools") == "1";
        static bool ToolChecks => SelfCheck && s_ToolFlag;
        const float TcPairLimit = 0.0005f;        // (k) tools may touch, not overlap by more than this
        const float TcSlice = 0.004f;             // (r) tunnel slices along a capsule
        const float TcRingOut = 0.0055f;          // (r) particles this far past the capsule's surface count for the ring (the shaft's collider gap 1.5 mm + two particle radii)
        const float TcTipSpare = 0.003f;          // (w) the ray stops this short of the jaws' end (the tissue they work on lies there)
        static readonly int TcRingMin = Mathf.Clamp((int)Arg("-surgeo-selfcheck-tools-ring", 6f), 1, 8);
        static readonly int TcViewEvery = Mathf.Max(1, (int)Arg("-surgeo-selfcheck-tools-view-every", 15f));
        static readonly int TcStaticEvery = Mathf.Max(1, (int)Arg("-surgeo-selfcheck-tools-static-every", 2f));

        struct TcCap { public LapInstrument Li; public string Tool; public Vector3 A, B, RB; public float R; public bool Jaws, Exempt, Blocked; public int Skip; public bool TunnelOnly; }      // RB: where (r) stops (B for (k)); Skip, TunnelOnly: -surgeo-lap-shaft-guard (DissectWorld.ShaftGuard.cs)
        sealed class TcPair { public string A, B, Parts = ""; public float Overlap = float.NegativeInfinity; public int Samples, LastStep = int.MinValue; }
        sealed class TcIn
        {
            public float Static = float.NegativeInfinity, Tunnel, Overlap; public string StaticOrgan, StaticPart, TunnelOrgan, TunnelPart, OverlapOrgan, OverlapPart;
            public int StaticSamples, ParticleSamples;
        }
        sealed class TcBlock { public int Moves, Samples; public float Worst; public string Organ, How; }
        sealed class TcView { public string Action, Tool, Tissue; public int Actions, Tested, Off, Hidden; public readonly Dictionary<string, int> By = new Dictionary<string, int>(); }

        readonly List<TcCap> _tcCaps = new List<TcCap>(), _tcViewCaps = new List<TcCap>();
        readonly Dictionary<long, TcPair> _tcPairs = new Dictionary<long, TcPair>();
        readonly Dictionary<string, TcIn> _tcIn = new Dictionary<string, TcIn>();
        readonly Dictionary<string, TcBlock> _tcBlock = new Dictionary<string, TcBlock>();
        readonly Dictionary<string, TcView> _tcView = new Dictionary<string, TcView>();
        readonly HashSet<string> _tcInBody = new HashSet<string>();
        readonly Dictionary<LapInstrument, bool> _tcWasBlocked = new Dictionary<LapInstrument, bool>();
        readonly Dictionary<LapInstrument, MeshFilter[]> _tcJawMf = new Dictionary<LapInstrument, MeshFilter[]>();
        readonly Dictionary<Trocar, (Vector3 at, Quaternion rot, HashSet<string> organs)> _tcPierced = new Dictionary<Trocar, (Vector3, Quaternion, HashSet<string>)>();
        readonly Dictionary<string, int> _tcViewLast = new Dictionary<string, int>();
        bool _tcStarted;
        int _tcWhyLines;
        // cost
        long _tcTickMax, _tcTickSum, _tcViewMax; int _tcTickCount, _tcViewTests, _tcChunks;
        // the particle pass: the capsules when a readback was asked for, then the pass over its positions, a share of the particles each step
        readonly List<TcCap> _tcSnap = new List<TcCap>();
        int _tcSnapStep = -1, _tcLastStarted;
        readonly List<TcCap> _tcJob = new List<TcCap>();
        int _tcJobVersion = -1, _tcJobNext, _tcJobChunk;
        readonly List<Dictionary<long, byte>> _tcRing = new List<Dictionary<long, byte>>();      // per job capsule: (organ << 16 | slice) -> sectors seen
        float[] _tcJobOverlap = new float[0]; int[] _tcJobOverlapOrgan = new int[0];
        Vector3[] _tcJobU = new Vector3[0], _tcJobV = new Vector3[0];

        /// <summary>Each world step, from SelfCheckTick (before the readback request of this step): the capsules, (k), (n)'s count, (r) static, the particle pass.</summary>
        void ToolChecksTick()
        {
            if (!ToolChecks || !_built) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!_tcStarted)
            {
                _tcStarted = true;
                string st = ToolChecksSelfTest();
                Debug.Log("[Surgeo] selfcheck tools on (-surgeo-selfcheck-tools 1): tool against tool (k), tools in organs as built and in particle tunnels (r), moves with no clear way (n), clips and cuts in view (w); ring " + TcRingMin + " of 8 sectors, static every " + TcStaticEvery + " steps, cuts tested every " + TcViewEvery + " steps a tool; self-test " + st + ".");
            }
            PressKeepCaps();      // -surgeo-lap-press-mm (DissectWorld.Press.cs): the capsules of the step before, for (r)'s snapshot; off, nothing
            TcGather(_tcCaps, true);
            // (k) every pair of tools, every step
            for (int i = 0; i < _tcCaps.Count; i++)
                for (int j = i + 1; j < _tcCaps.Count; j++)
                {
                    TcCap a = _tcCaps[i], b = _tcCaps[j];
                    if (a.Li == b.Li) continue;
                    float gap = SegSegDist(a.A, a.B, b.A, b.B) - a.R - b.R;
                    int ia = a.Li.GetInstanceID(), ib = b.Li.GetInstanceID();
                    long key = ia < ib ? ((long)ia << 32) ^ (uint)ib : ((long)ib << 32) ^ (uint)ia;
                    if (!_tcPairs.TryGetValue(key, out TcPair p))
                    {
                        bool ab = string.CompareOrdinal(a.Tool, b.Tool) <= 0;
                        _tcPairs[key] = p = new TcPair { A = ab ? a.Tool : b.Tool, B = ab ? b.Tool : a.Tool };
                    }
                    if (p.LastStep != _step) { p.LastStep = _step; p.Samples++; }
                    if (-gap > p.Overlap) { p.Overlap = -gap; p.Parts = (a.Tool == p.A ? Part(a) + " x " + Part(b) : Part(b) + " x " + Part(a)); }
                }
            // (n) the tools sent with no clear way: moves (the flag set anew) and steps
            foreach (LapInstrument li in LapInstrument.All)
            {
                if (li == null || !_tcInBodyNow.Contains(li)) continue;
                _tcWasBlocked.TryGetValue(li, out bool was);
                if (li.MustReach)
                {
                    TcBlock bl = BlockRec(li.name);
                    bl.Samples++;
                    if (!was) bl.Moves++;
                }
                _tcWasBlocked[li] = li.MustReach;
            }
            // (r) static organs as built
            if (_step % TcStaticEvery == 0 && StaticSplatRenderer.StaticDepthOrgans > 0)
                foreach (TcCap c in _tcCaps)
                {
                    if (c.Exempt) continue;
                    HashSet<string> pierced = Pierced(c.Li.Port);
                    float d = StaticSplatRenderer.StaticDepthAsBuiltAlong(c.A, c.RB, 0.002f, c.R + 0.002f, pierced, out string organ, out _);
                    TcIn rec = InRec(c.Tool);
                    rec.StaticSamples++;
                    if (organ == null) continue;
                    d += c.R;
                    if (d > rec.Static) { rec.Static = d; rec.StaticOrgan = organ; rec.StaticPart = Part(c); }
                    if (c.Blocked) NoteBlocked(c.Tool, d, organ, "static as built");
                }
            // the particle pass: snapshot the capsules when this step's upkeep asks for a readback (PositionsUpkeep's own test), start a pass when it arrives
            if (!_posReading && _gX != null && _step - _posStep >= PosEvery)
            {
                _tcSnap.Clear(); _tcSnap.AddRange(PressSnapCaps()); _tcSnapStep = _step;      // -surgeo-lap-press-mm: the capsules the positions were solved against (off: this step's)
            }
            if (_posVersion > 0 && _posVersion != _tcLastStarted && _tcSnapStep == _posStep && _tcSnapStep >= 0)
            {
                _tcLastStarted = _posVersion;
                if (_tcJobVersion >= 0 && _tcJobNext < _nodes) TcJobRun(int.MaxValue);      // the last pass not done yet (rare): finished now, on its own positions
                TcJobStart();
            }
            if (_tcJobVersion >= 0 && _tcJobNext < _nodes) TcJobRun(_tcJobChunk);
            long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            _tcTickSum += dt; _tcTickCount++; _tcTickMax = Math.Max(_tcTickMax, dt);
        }

        readonly HashSet<LapInstrument> _tcInBodyNow = new HashSet<LapInstrument>();

        static string Part(TcCap c) => c.Jaws ? "working end" : "shaft";

        TcIn InRec(string tool) { if (!_tcIn.TryGetValue(tool, out TcIn r)) _tcIn[tool] = r = new TcIn(); return r; }
        TcBlock BlockRec(string tool) { if (!_tcBlock.TryGetValue(tool, out TcBlock r)) _tcBlock[tool] = r = new TcBlock(); return r; }
        void NoteBlocked(string tool, float depth, string organ, string how)
        {
            TcBlock bl = BlockRec(tool);
            if (depth > bl.Worst) { bl.Worst = depth; bl.Organ = organ; bl.How = how; }
        }

        /// <summary>The capsules of the tools in the body now: in a port and past its cannula's inner end (ShaftCapsule). Each tool gives its shaft
        /// (cannula's inner end to the jaws' hinge) and its working end (hinge to the jaws' far end), radius the shaft's.</summary>
        void TcGather(List<TcCap> into, bool note)
        {
            into.Clear();
            if (note) _tcInBodyNow.Clear();
            foreach (LapInstrument li in LapInstrument.All)
            {
                if (!ShaftCapsule(li, out Vector3 p0, out Vector3 p1, out float r)) continue;
                Vector3 axis = li.transform.forward, hinge = p1 + axis * ShaftSpare;
                if (note) { _tcInBodyNow.Add(li); _tcInBody.Add(li.name); }
                Vector3 end = li.Tip.position + axis * Mathf.Max(0.002f, JawReachCached(li));
                if (Vector3.Dot(end - hinge, axis) < 0.002f) end = hinge + axis * 0.002f;
                bool atWork = li.Holding || li.Active || li.Engaged;
                // (r) on the shaft stops ShaftSpare short of the hinge, as check (s) and the shaft's collider do; 10 mm short when the jaws are at work
                // (the tissue they hold bunches round the hinge)
                Vector3 rEnd = hinge - axis * (atWork && !BurnShaftFull(li) ? 0.010f : ShaftSpare);      // -surgeo-lap-burn-shaft (JawsTrue.cs): a jawless burner to the spare
                if (Vector3.Dot(rEnd - p0, axis) < 0.001f) rEnd = p0 + axis * 0.001f;
                // -surgeo-lap-shaft-guard 1: a burning tool's working end at work is still measured for tunnels of the organs it is not working on
                int workOrgan = -1;
                bool workKnown = atWork && ShaftGuardWorkOf(li, out workOrgan);
                into.Add(new TcCap { Li = li, Tool = li.name, A = p0, B = hinge, RB = rEnd, R = r, Jaws = false, Exempt = false, Blocked = li.MustReach, Skip = -1 });
                if (li.WireHook)
                {
                    var wire = li.CurrentWire;
                    for (int part = 0; part < 2; part++)
                    {
                        Vector3 stop = part == 0 ? wire.Bend : wire.End;
                        into.Add(new TcCap { Li = li, Tool = li.name, A = part == 0 ? wire.Root : wire.Bend,
                            B = stop, RB = stop, R = LapInstrument.WireRadius, Jaws = true,
                            Exempt = atWork && !workKnown, Blocked = li.MustReach,
                            Skip = workKnown ? workOrgan : -1, TunnelOnly = workKnown });
                    }
                    continue;
                }
                float rw = r; JawsTrueEnd(li, hinge, ref end, ref rw);      // -surgeo-lap-jaws-true (JawsTrue.cs): off, unchanged
                into.Add(new TcCap { Li = li, Tool = li.name, A = hinge, B = end, RB = end, R = rw, Jaws = true, Exempt = atWork && !workKnown, Blocked = li.MustReach, Skip = workKnown ? workOrgan : -1, TunnelOnly = workKnown });
            }
        }

        /// <summary>LapInstrument.JawReach without its allocation (the jaws' mesh filters kept per tool).</summary>
        float JawReachCached(LapInstrument li)
        {
            if (li.Tip == null || (li.JawA == null && li.JawB == null)) return 0f;
            if (!_tcJawMf.TryGetValue(li, out MeshFilter[] fs))
            {
                var l = new List<MeshFilter>();
                if (li.JawA != null) l.AddRange(li.JawA.GetComponentsInChildren<MeshFilter>(true));
                if (li.JawB != null) l.AddRange(li.JawB.GetComponentsInChildren<MeshFilter>(true));
                _tcJawMf[li] = fs = l.ToArray();
            }
            float best = 0f;
            Vector3 axis = li.transform.forward, tip = li.Tip.position;
            foreach (MeshFilter f in fs)
            {
                if (f == null || f.sharedMesh == null) continue;
                Bounds b = f.sharedMesh.bounds;
                for (int k = 0; k < 8; k++)
                {
                    Vector3 corner = new Vector3((k & 1) == 0 ? b.min.x : b.max.x, (k & 2) == 0 ? b.min.y : b.max.y, (k & 4) == 0 ? b.min.z : b.max.z);
                    best = Mathf.Max(best, Vector3.Dot(f.transform.TransformPoint(corner) - tip, axis));
                }
            }
            return best;
        }

        /// <summary>The static organs a port's own axis pierces (as check (e) leaves out), kept until the port moves 1 mm or turns.</summary>
        HashSet<string> Pierced(Trocar tr)
        {
            if (tr == null) return null;
            Vector3 at = tr.transform.position; Quaternion rot = tr.transform.rotation;
            if (_tcPierced.TryGetValue(tr, out var have) && (have.at - at).sqrMagnitude < 1e-6f && Quaternion.Angle(have.rot, rot) < 0.5f) return have.organs;
            var set = new HashSet<string>();
            Vector3 ta = tr.transform.forward, outer = at - ta * (tr.PivotDepth + 0.005f), inner = at + ta * (tr.Inside + 0.005f);
            for (float d = 0f; d <= 1.0001f; d += 0.05f) StaticSplatRenderer.StaticOrgansNear(Vector3.Lerp(outer, inner, d), 0.003f, set);
            _tcPierced[tr] = (at, rot, set);
            return set;
        }

        // ------------------------------------------------------------------ (r) in the world's particles

        void TcJobStart()
        {
            _tcJob.Clear();
            foreach (TcCap k in _tcSnap) if (!k.Exempt) _tcJob.Add(k);      // a working end at work on tissue is left out
            _tcJobVersion = _posVersion; _tcJobNext = 0;
            // done within the steps before the next readback (each copy is kept until the one after next arrives)
            int chunks = Mathf.Clamp(PosEvery - 2, 1, 8);
            _tcJobChunk = Mathf.Max(1, (_nodes + chunks - 1) / chunks);
            int n = _tcJob.Count;
            while (_tcRing.Count < n) _tcRing.Add(new Dictionary<long, byte>());
            for (int c = 0; c < n; c++) _tcRing[c].Clear();
            if (_tcJobOverlap.Length < n) { _tcJobOverlap = new float[n]; _tcJobOverlapOrgan = new int[n]; _tcJobU = new Vector3[n]; _tcJobV = new Vector3[n]; }
            _tcPieces.Clear();
            for (int c = 0; c < n; c++)
            {
                TcCap k = _tcJob[c];
                _tcJobOverlap[c] = 0f; _tcJobOverlapOrgan[c] = -1;
                float len = (k.RB - k.A).magnitude;
                Vector3 ax = len > 1e-6f ? (k.RB - k.A) / len : Vector3.forward;
                Vector3 u = Vector3.Cross(ax, Mathf.Abs(ax.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
                _tcJobU[c] = u; _tcJobV[c] = Vector3.Cross(ax, u);
                // pieces of at most 20 mm, so a long slanted shaft's box does not take in a large part of the world
                int np = Mathf.Max(1, Mathf.CeilToInt(len / 0.02f));
                Vector3 m = Vector3.one * (k.R + TcRingOut + 0.001f);
                for (int q = 0; q < np; q++)
                {
                    Vector3 a = Vector3.Lerp(k.A, k.RB, q / (float)np), b = Vector3.Lerp(k.A, k.RB, (q + 1) / (float)np);
                    _tcPieces.Add(new TcPiece { Cap = c, A = a, B = b, From = len * q / np, Lo = Vector3.Min(a, b) - m, Hi = Vector3.Max(a, b) + m });
                }
            }
            if (n == 0) _tcJobNext = _nodes;
        }

        struct TcPiece { public int Cap; public Vector3 A, B, Lo, Hi; public float From; }
        readonly List<TcPiece> _tcPieces = new List<TcPiece>();

        /// <summary>Up to count particles of the job's positions against its capsules; at the end, each capsule's tunnel and overlap go to (r) and (n).</summary>
        void TcJobRun(int count)
        {
            int slot = _tcJobVersion & 1;
            Vector3[] x = _posX[slot]; int[] og = _posOrgan[slot];
            // the copy is good while it is the newest or the one before it
            if (x == null || og == null || _posVersion - _tcJobVersion > 1) { _tcJobNext = _nodes; _tcJobVersion = -1; return; }
            _tcChunks++;
            int np = _tcPieces.Count, end = (int)Math.Min((long)_nodes, (long)_tcJobNext + count);
            end = Mathf.Min(end, Mathf.Min(x.Length, og.Length));
            for (int a = _tcJobNext; a < end; a++)
            {
                int oi = og[a];
                bool pinOnly = false;
                if (oi < 0)
                {
                    if (!PressCountsPinned(a, oi)) continue;      // -surgeo-lap-press-mm: a pinned particle counts for "particles in it" (off: never)
                    oi = -1 - oi; pinOnly = true;
                }
                Vector3 q = x[a];
                for (int pi = 0; pi < np; pi++)
                {
                    TcPiece pc = _tcPieces[pi];
                    if (q.x < pc.Lo.x || q.y < pc.Lo.y || q.z < pc.Lo.z || q.x > pc.Hi.x || q.y > pc.Hi.y || q.z > pc.Hi.z) continue;
                    int c = pc.Cap;
                    TcCap k = _tcJob[c];
                    if (oi == k.Skip) continue;      // -surgeo-lap-shaft-guard: the organ a burning tool works on (Skip -1 otherwise: never an organ)
                    Vector3 seg = pc.B - pc.A; float l2 = seg.sqrMagnitude, len = Mathf.Sqrt(l2);
                    float t = Vector3.Dot(q - pc.A, seg) / Mathf.Max(1e-10f, l2);
                    Vector3 rad = q - (pc.A + seg * Mathf.Clamp01(t));
                    float dist = rad.magnitude;
                    float pr = (_info[a] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                    float over = k.R + pr - dist;      // the pieces lie on one line: the most over them is the capsule's
                    if (over > _tcJobOverlap[c]) { _tcJobOverlap[c] = over; _tcJobOverlapOrgan[c] = oi; }
                    if (pinOnly || t < 0f || t >= 1f || dist > k.R + TcRingOut) continue;
                    int slice = Mathf.Min(65535, (int)((pc.From + t * len) / TcSlice));
                    int sector = SectorOf(rad, _tcJobU[c], _tcJobV[c]);
                    long key = ((long)oi << 16) | (uint)slice;
                    _tcRing[c].TryGetValue(key, out byte bits);
                    _tcRing[c][key] = (byte)(bits | (1 << sector));
                }
            }
            _tcJobNext = end;
            if (_tcJobNext < _nodes) return;
            // the pass is done: each capsule's longest tunnel by organ, and its overlap
            for (int c = 0; c < _tcJob.Count; c++)
            {
                TcCap k = _tcJob[c];
                TcIn rec = InRec(k.Tool);
                rec.ParticleSamples++;
                TunnelOf(_tcRing[c], TcRingMin, out int organ, out int slices);
                float tunnel = slices * TcSlice;
                if (tunnel > rec.Tunnel) { rec.Tunnel = tunnel; rec.TunnelOrgan = CleanName(OrganName(organ)); rec.TunnelPart = Part(k); }
                float ov = k.TunnelOnly ? 0f : _tcJobOverlap[c];      // TunnelOnly (-surgeo-lap-shaft-guard): a burning end touches tissue by its work; only a tunnel counts
                if (ov > rec.Overlap) { rec.Overlap = ov; rec.OverlapOrgan = CleanName(OrganName(_tcJobOverlapOrgan[c])); rec.OverlapPart = Part(k); }
                if (k.Blocked)
                {
                    if (tunnel > 0f) NoteBlocked(k.Tool, tunnel, CleanName(OrganName(organ)), "particles round the " + Part(k));
                    if (ov > 0f) NoteBlocked(k.Tool, ov, CleanName(OrganName(_tcJobOverlapOrgan[c])), "particles in the " + Part(k));
                }
            }
            _tcJobVersion = -1;
        }

        static string CleanName(string s) => s == null ? "none" : s.Replace("'", "");

        /// <summary>Which of 8 sectors round the axis a radial vector lies in (u, v: the axis's frame).</summary>
        static int SectorOf(Vector3 rad, Vector3 u, Vector3 v)
        {
            float ang = Mathf.Atan2(Vector3.Dot(rad, v), Vector3.Dot(rad, u));      // -pi..pi
            return Mathf.Clamp((int)((ang + Mathf.PI) * (8f / (2f * Mathf.PI))), 0, 7);
        }

        /// <summary>The organ with the most slices whose sectors seen number at least min (a tunnel round the capsule), and how many.</summary>
        static void TunnelOf(Dictionary<long, byte> ring, int min, out int organ, out int slices)
        {
            organ = -1; slices = 0;
            Dictionary<int, int> count = null;
            foreach (var kv in ring)
            {
                if (PopCount(kv.Value) < min) continue;
                int oi = (int)(kv.Key >> 16);
                if (count == null) count = new Dictionary<int, int>();
                count.TryGetValue(oi, out int n); count[oi] = ++n;
                if (n > slices) { slices = n; organ = oi; }
            }
        }

        static int PopCount(byte b) { int n = 0; for (int v = b; v != 0; v &= v - 1) n++; return n; }

        // ------------------------------------------------------------------ (w) clips and cuts in view

        /// <summary>A clip asked for (ClipOrgan) or a cut (Cut, OnSweep) at a point of an organ: the tool doing it is tested from the scope's camera.</summary>
        void ToolChecksNoteAction(string action, Vector3 at, int organ)
        {
            if (!ToolChecks || !_built) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            // the tool: the nearest working end among the engaged tools that do not hold, else among all (not the scope), within 40 mm
            LapInstrument tool = null; float best = 0.04f; bool engagedOnly = true;
            for (int pass = 0; pass < 2 && tool == null; pass++, engagedOnly = false)
                foreach (LapInstrument li in LapInstrument.All)
                {
                    if (li == null || !li.isActiveAndEnabled || li.Tip == null || li.Tool == LapTool.Scope) continue;
                    if (engagedOnly && (!li.Engaged || li.Holding)) continue;
                    float d = (JawEnd(li) - at).magnitude;
                    if (d < best) { best = d; tool = li; }
                }
            string tissue = CleanName(OrganName(organ));
            string toolName = tool != null ? tool.name : "none";
            string key = action + "|" + toolName;
            if (!_tcView.TryGetValue(key, out TcView v)) _tcView[key] = v = new TcView { Action = action, Tool = toolName, Tissue = tissue };
            v.Actions++;
            if (tool != null && action != "clip" && _tcViewLast.TryGetValue(key, out int last) && _step - last < TcViewEvery) return;      // a cut tested lately: counted only
            _tcViewLast[key] = _step;
            v.Tested++;
            string why = ViewTest(tool, at, out bool off, out bool hidden);
            if (tool == null) why = NoToolWhy(action, at);      // counted off screen (as before), with a clearer reason
            if (off) v.Off++;
            if (hidden) v.Hidden++;
            if (off || hidden)
            {
                v.By.TryGetValue(why, out int n); v.By[why] = n + 1;
                if (_tcWhyLines++ < 40) Debug.Log("[Surgeo] SELFCHECK action_view_why step=" + _step + " action='" + action + "' tool='" + toolName + "' tissue='" + tissue + "' " + (off ? "off_screen" : "hidden") + " by='" + why + "' INFO");
            }
            long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            _tcViewTests++; _tcViewMax = Math.Max(_tcViewMax, dt);
        }

        /// <summary>(w) an action with no tool within 40 mm: which working end is nearest and how far; the act was made where no tool was.</summary>
        string NoToolWhy(string action, Vector3 at)
        {
            LapInstrument near = null; float d = float.MaxValue;
            foreach (LapInstrument li in LapInstrument.All)
            {
                if (li == null || !li.isActiveAndEnabled || li.Tip == null || li.Tool == LapTool.Scope) continue;
                float e = (JawEnd(li) - at).magnitude;
                if (e < d) { d = e; near = li; }
            }
            return "no tool at the " + action + ": " + (near != null ? "the nearest working end (" + near.name + ") " + (d * 1000f).ToString("0") + " mm away" : "no tool in the scene") +
                   ", over 40 mm; the " + action + " was made where no jaws were";
        }

        // (b) with -surgeo-selfcheck-tools (DissectWorld.SelfCheck.cs): a clip FAILs (placed_off_tissue) when its pivot at placement lies more than
        // the structure's radius + TcClipPlaceSpare from the nearest particle it squeezes. Run K1 (12-04): clips closed where the applier
        // stopped 16 to 115 mm short read d_nearest_squeezed_at_placement_mm 18 to 112 and PASSED ((b) measured only drift since placement).
        // Stored runs' clips put on at the tube read 0.1 to 3.8 mm. Every clip's reach is the structure's radius x TcClipReachPerRadius
        // (LapSurgeonBase.WorldClip, LapDataSurgeon.PlanClip, LapCholeSurgeon), so the radius is read back from it.
        const float TcClipReachPerRadius = 1.8f;
        const float TcClipPlaceSpare = 0.002f;
        static float TcClipPlaceLimit(float reach) => reach / TcClipReachPerRadius + TcClipPlaceSpare;

        Vector3 JawEnd(LapInstrument li) => li.Tip.position + li.transform.forward * Mathf.Max(0f, JawReachCached(li));

        /// <summary>The jaws' far end of the tool from the scope's camera: off the round image, or hidden (by what); "" when seen.</summary>
        string ViewTest(LapInstrument tool, Vector3 at, out bool off, out bool hidden)
        {
            off = false; hidden = false;
            if (tool == null) { off = true; return "no tool within 40 mm of the action"; }
            if (!CensusCamera(out Camera cam, out float mask)) { off = true; return "no scope camera in view"; }
            Vector3 p = JawEnd(tool), eye = cam.transform.position;
            Vector3 vp = cam.WorldToViewportPoint(p);
            float w = cam.pixelWidth, h = cam.pixelHeight, dx = (vp.x - 0.5f) * w, dy = (vp.y - 0.5f) * h, rr = 0.5f * mask * h;
            if (vp.z <= cam.nearClipPlane) { off = true; return "behind the lens"; }
            if (dx * dx + dy * dy > rr * rr) { off = true; return "outside the round image (" + (Mathf.Sqrt(dx * dx + dy * dy) / Mathf.Max(1f, rr) * 100f).ToString("0") + " % of its radius)"; }
            Vector3 dir = p - eye; float len = dir.magnitude;
            if (len < TcTipSpare + 0.002f) return "";
            dir /= len;
            Vector3 a = eye + dir * Mathf.Min(0.005f, 0.5f * len), b = p - dir * TcTipSpare;
            // other tools (and this tool's own shaft, which can lie between the lens and its jaws)
            TcGather(_tcViewCaps, false);
            foreach (TcCap c in _tcViewCaps)
            {
                if (c.Li == tool && c.Jaws) continue;
                if (SegSegDist(a, b, c.A, c.B) < c.R) { hidden = true; return "tool " + c.Tool + " (" + Part(c) + ")"; }
            }
            // drawn static surfaces
            if (StaticSplatRenderer.StaticDepthOrgans > 0 && StaticSplatRenderer.StaticFirstAlong(a, b, 0.0015f, 0.0005f, null, out string so, out Vector3 sat))
            { hidden = true; return "static " + so + " " + ((sat - eye).magnitude * 1000f).ToString("0") + " mm from the lens"; }
            // the world's particles (the last positions read back): 2 or more of one organ on the ray
            if (_posVersion > 0)
            {
                Vector3[] x = _posX[_posVersion & 1]; int[] og = _posOrgan[_posVersion & 1];
                if (x != null && og != null)
                {
                    Vector3 lo = Vector3.Min(a, b) - Vector3.one * 0.002f, hi = Vector3.Max(a, b) + Vector3.one * 0.002f, seg = b - a;
                    float l2 = Mathf.Max(1e-10f, seg.sqrMagnitude);
                    Dictionary<int, int> hits = null; int most = 0, mostOrgan = -1;
                    int n = Mathf.Min(_nodes, Mathf.Min(x.Length, og.Length));
                    for (int i = 0; i < n; i++)
                    {
                        int oi = og[i];
                        if (oi < 0) continue;
                        Vector3 q = x[i];
                        if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) continue;
                        float t = Mathf.Clamp01(Vector3.Dot(q - a, seg) / l2);
                        float pr = (_info[i] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                        if ((q - (a + seg * t)).sqrMagnitude >= pr * pr) continue;
                        if (hits == null) hits = new Dictionary<int, int>();
                        hits.TryGetValue(oi, out int k); hits[oi] = ++k;
                        if (k > most) { most = k; mostOrgan = oi; }
                    }
                    if (most >= 2) { hidden = true; return "world " + CleanName(OrganName(mostOrgan)) + " (" + most + " particles on the line)"; }
                }
            }
            return "";
        }

        // ------------------------------------------------------------------ the step's lines

        void ToolChecksReport(string head, string step)
        {
            if (!ToolChecks) return;
            if (_tcJobVersion >= 0 && _tcJobNext < _nodes) TcJobRun(int.MaxValue);      // a pass under way is finished in this step
            string s = "step='" + step + "'";
            // (k)
            if (_tcPairs.Count == 0) Debug.Log(head + "tool_pair " + s + " tools='none' no two tools in the body PASS");
            foreach (TcPair p in _tcPairs.Values)
            {
                bool ok = p.Overlap <= TcPairLimit;
                Debug.Log(head + "tool_pair " + s + " tools='" + p.A + " | " + p.B + "' overlap_mm=" + (Mathf.Max(0f, p.Overlap) * 1000f).ToString("0.00") + " closest_gap_mm=" + (-p.Overlap * 1000f).ToString("0.00") + " parts='" + p.Parts + "' samples=" + p.Samples + " " + (ok ? "PASS" : "FAIL"));
            }
            // (r)
            if (_tcInBody.Count == 0) Debug.Log(head + "tool_in_organ " + s + " tool='none' no tool in the body PASS");
            foreach (string tool in _tcInBody)
            {
                TcIn r = InRec(tool);
                float st = r.Static > 0f ? r.Static : 0f;
                float depth = Mathf.Max(st, Mathf.Max(r.Tunnel, r.Overlap));
                string organ = "none", how = "none", part = "none";
                if (depth > 0f)
                {
                    if (depth == st) { organ = r.StaticOrgan; how = "static as built"; part = r.StaticPart; }
                    else if (depth == r.Tunnel) { organ = r.TunnelOrgan; how = "particles round it"; part = r.TunnelPart; }
                    else { organ = r.OverlapOrgan; how = "particles in it"; part = r.OverlapPart; }
                }
                Debug.Log(head + "tool_in_organ " + s + " tool='" + tool + "' depth_mm=" + (depth * 1000f).ToString("0.00") + " organ='" + CleanName(organ) + "' how='" + how + "' part='" + part +
                          "' static_mm=" + (st * 1000f).ToString("0.00") + " static_organ='" + CleanName(r.StaticOrgan) + "' tunnel_mm=" + (r.Tunnel * 1000f).ToString("0") + " tunnel_organ='" + CleanName(r.TunnelOrgan) +
                          "' overlap_mm=" + (r.Overlap * 1000f).ToString("0.00") + " static_samples=" + r.StaticSamples + " particle_samples=" + r.ParticleSamples + " " + (depth <= SelfCheckLimit ? "PASS" : "FAIL"));
            }
            // (n)
            if (_tcInBody.Count == 0) Debug.Log(head + "no_clear_way " + s + " tool='none' no tool in the body PASS");
            foreach (string tool in _tcInBody)
            {
                _tcBlock.TryGetValue(tool, out TcBlock b);
                bool blocked = b != null && b.Samples > 0;
                bool ok = !blocked || b.Worst <= SelfCheckLimit;
                Debug.Log(head + "no_clear_way " + s + " tool='" + tool + "' blocked_moves=" + (b != null ? b.Moves : 0) + " blocked_samples=" + (b != null ? b.Samples : 0) + " depth_mm=" + (blocked ? (b.Worst * 1000f).ToString("0.00") : "0.00") +
                          " organ='" + (blocked && b.Organ != null ? CleanName(b.Organ) : "none") + "' how='" + (blocked && b.How != null ? b.How : "none") + "' " + (ok ? "PASS" : "FAIL"));
            }
            // (w)
            foreach (TcView v in _tcView.Values)
            {
                string by = "none"; int most = 0;
                foreach (var kv in v.By) if (kv.Value > most) { most = kv.Value; by = kv.Key; }
                bool ok = v.Off == 0 && v.Hidden == 0 && v.Tested > 0;
                Debug.Log(head + "action_view " + s + " action='" + v.Action + "' tool='" + v.Tool + "' tissue='" + v.Tissue + "' actions=" + v.Actions + " tested=" + v.Tested + " off_screen=" + v.Off + " hidden=" + v.Hidden + " most_by='" + by.Replace("'", "") + "' " + (ok ? "PASS" : "FAIL"));
            }
            double us = 1e6 / System.Diagnostics.Stopwatch.Frequency;
            Debug.Log(head + "tools_cost " + s + " ticks=" + _tcTickCount + " mean_us=" + (_tcTickCount > 0 ? (_tcTickSum * us / _tcTickCount).ToString("0") : "0") + " max_us=" + (_tcTickMax * us).ToString("0") + " particle_chunks=" + _tcChunks + " view_tests=" + _tcViewTests + " view_max_us=" + (_tcViewMax * us).ToString("0") + " INFO");
            _tcPairs.Clear(); _tcIn.Clear(); _tcBlock.Clear(); _tcView.Clear(); _tcInBody.Clear();
            _tcTickSum = 0; _tcTickCount = 0; _tcTickMax = 0; _tcChunks = 0; _tcViewTests = 0; _tcViewMax = 0; _tcWhyLines = 0;
        }

        // ------------------------------------------------------------------ geometry and its self-test

        /// <summary>The closest distance between the segments p1-q1 and p2-q2 (Ericson, Real-Time Collision Detection 5.1.9).</summary>
        static float SegSegDist(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
        {
            Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
            const float Eps = 1e-14f;
            float s, t;
            if (a <= Eps && e <= Eps) { s = 0f; t = 0f; }
            else if (a <= Eps) { s = 0f; t = Mathf.Clamp01(f / e); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e <= Eps) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else
                {
                    float b = Vector3.Dot(d1, d2), denom = a * e - b * b;
                    s = denom > Eps ? Mathf.Clamp01((b * f - c * e) / denom) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                    else if (t > 1f) { t = 1f; s = Mathf.Clamp01((b - c) / a); }
                }
            }
            return ((p1 + d1 * s) - (p2 + d2 * t)).magnitude;
        }

        /// <summary>The geometry the checks rest on: segment distances, the sectors, the tunnel rule. "ok" or what failed.</summary>
        public static string ToolChecksSelfTest()
        {
            Vector3 o = Vector3.zero, z = new Vector3(0f, 0f, 0.1f);
            if (Mathf.Abs(SegSegDist(o, z, new Vector3(0.01f, -0.05f, 0.05f), new Vector3(0.01f, 0.05f, 0.05f)) - 0.01f) > 1e-6f) return "crossing segments 10 mm apart";
            if (Mathf.Abs(SegSegDist(o, z, new Vector3(0.003f, 0f, 0f), new Vector3(0.003f, 0f, 0.1f)) - 0.003f) > 1e-6f) return "parallel segments 3 mm apart";
            if (Mathf.Abs(SegSegDist(o, z, new Vector3(0f, 0f, 0.13f), new Vector3(0f, 0.04f, 0.13f)) - 0.03f) > 1e-6f) return "past the end: 30 mm";
            if (SegSegDist(o, z, new Vector3(-0.01f, 0f, 0.05f), new Vector3(0.01f, 0f, 0.05f)) > 1e-6f) return "segments through each other";
            if (Mathf.Abs(SegSegDist(o, o, new Vector3(0f, 0.002f, 0f), new Vector3(0f, 0.002f, 0f)) - 0.002f) > 1e-6f) return "two points";
            // two shafts of 2.5 mm whose axes are 4 mm apart overlap 1 mm: (k) fails; 5.4 mm apart they are clear
            if (!(0.0025f + 0.0025f - SegSegDist(o, z, new Vector3(0.004f, -0.05f, 0.05f), new Vector3(0.004f, 0.05f, 0.05f)) > TcPairLimit)) return "(k) overlap of 1 mm not over the limit";
            if (0.0025f + 0.0025f - SegSegDist(o, z, new Vector3(0.0054f, -0.05f, 0.05f), new Vector3(0.0054f, 0.05f, 0.05f)) > 0f) return "(k) 5.4 mm apart is not clear";
            Vector3 u = Vector3.right, v = Vector3.up;
            var seen = new bool[8];
            for (int k = 0; k < 8; k++) { float ang = (k + 0.5f) * Mathf.PI / 4f; seen[SectorOf(new Vector3(Mathf.Cos(ang), Mathf.Sin(ang), 0f), u, v)] = true; }
            foreach (bool b in seen) if (!b) return "sectors: 8 directions 45 degrees apart do not fill the 8 sectors";
            // a ring of organ 3 all round slices 0 to 2, organ 5 on one side of slices 0 to 9: the tunnel is organ 3's, 3 slices
            var ring = new Dictionary<long, byte>();
            for (int sl = 0; sl < 3; sl++) ring[(3L << 16) | (uint)sl] = 0xFF;
            for (int sl = 0; sl < 10; sl++) ring[(5L << 16) | (uint)sl] = 0x0F;
            ring[(3L << 16) | 7u] = 0x3F;      // 6 of 8: counts at 6, not at 7
            TunnelOf(ring, 6, out int organ, out int slices);
            if (organ != 3 || slices != 4) return "tunnel at 6 of 8: expected organ 3, 4 slices, got " + organ + ", " + slices;
            TunnelOf(ring, 7, out organ, out slices);
            if (organ != 3 || slices != 3) return "tunnel at 7 of 8: expected organ 3, 3 slices, got " + organ + ", " + slices;
            TunnelOf(new Dictionary<long, byte> { [(5L << 16) | 1u] = 0x0F }, 6, out organ, out slices);
            if (organ != -1 || slices != 0) return "half a ring is not a tunnel";
            if (PopCount(0xFF) != 8 || PopCount(0x00) != 0 || PopCount(0x81) != 2) return "pop count";
            return "ok";
        }
    }
}

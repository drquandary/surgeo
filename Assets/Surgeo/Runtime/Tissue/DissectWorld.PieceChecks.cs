using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // Checks for needs 3, 5 and 7 (-surgeo-selfcheck-pieces 1, with -surgeo-selfcheck 1; default 0). They only read the world: no
    // simulation state is written (the walks use the world's scratch marks, as TissuePieces does for the surgeon). One line per
    // procedure step each, in the formats of TONIGHT_1130.md section 5; step=<n> counts the world's step reports (1 = the first).
    //   tube:    each data tissue the case made as a tube (WorldTissue.Kind "tube", the builder's structure kind) is in 1 piece plus one
    //            per divide: a step in which a cut was asked on it (WorldDivide sends all its rounds in one step). A piece counts when it
    //            has at least max(N, 3 % of the tube's particles), N = -surgeo-selfcheck-pieces-min (20): the surgeon's own rule for a
    //            piece when it measures a divide "through" (LapSurgeonBase.PlanWorld.cs WorldBefore), so slivers of the cut do not
    //            count. The tube's bagged part counts as one piece (in the bag or out). Under the rule: small= the pieces that are
    //            not a cut's slivers, small_particles= theirs. A cut's slivers are the small pieces that, when the cut's step is judged,
    //            hold a particle that lay at its quad: their particles are kept as known slivers, and later a small piece is excused
    //            only when all its particles are known slivers (so a stump that crumbles beside an old cut is counted).
    //            PASS when pieces == expected and small_particles is at most -surgeo-selfcheck-pieces-small-pct (1) % of the tube: a
    //            torn tube has more pieces, a divide that did not go through fewer, a tube breaking into dots sheds small pieces.
    //            A cut after a divide that did not go through is its retry, not a second divide.
    //   floater: groups of particles joined through the blocks (the flood of TissuePieces, every organ, so glue still on joins a
    //            tissue to its organ) that hold no pinned particle, no bagged particle and none within the grasp's reach (+1 mm) of
    //            a hold that is on, at the last position sample with the jaws of that moment: the world keeps the held particles on
    //            the GPU only (_Held), so held is by distance and the line says so (held_by=distance near_held=<groups it saved>).
    //            Counted when at least N particles. largest is the largest free group of any size. PASS when none is counted.
    //   shaft:   each instrument's shaft in the body, from its cannula's inner end to 3 mm short of where its working end starts (the
    //            spare of its own shaft collider, LapInstrument.AddShaftCollider): how deep it lay in particles (as check (d) measures
    //            the tips, on the positions read back with the shafts of that moment) or in a static organ (as check (e), its port's
    //            organs left out). PASS at 1 mm or less.
    // Not the paper's: a test-only reading (the paper has no such check); nothing in the simulation changes.
    public sealed partial class DissectWorld
    {
        static readonly bool s_PieceFlag = SurgeoCommandLine.RawValue("-surgeo-selfcheck-pieces") == "1";
        static bool PieceChecks => SelfCheck && s_PieceFlag;
        // the least particles a free group or a tube's piece has to count: smaller ones are slivers of a cut
        static readonly int PieceMin = Mathf.Max(1, (int)Arg("-surgeo-selfcheck-pieces-min", 20f));
        const float ShaftSpare = 0.003f;          // LapInstrument.AddShaftCollider's spare: the shaft ends this short of the working end
        const float HoldNearMargin = 0.001f;      // a particle within the grasp's reach plus this of a hold's jaws counts as held
        // small pieces (not slivers of a cut) may hold at most this share of a tube's particles
        static readonly float SmallShare = Arg("-surgeo-selfcheck-pieces-small-pct", 1f) / 100f;

        int _pcStep, _pcVersion = -1;
        readonly HashSet<int> _pcCutNow = new HashSet<int>();      // organs a cut was asked on since the last step report
        readonly Dictionary<int, int> _pcDivides = new Dictionary<int, int>();
        readonly HashSet<int> _pcShort = new HashSet<int>();       // tubes whose last divide did not go through (fewer pieces than expected)
        readonly HashSet<int> _pcUnjudged = new HashSet<int>();    // tubes cut since their last line
        readonly Dictionary<int, int> _pcJudged = new Dictionary<int, int>();      // tube -> the step its last line was printed at
        int[] _pcCutStep;      // per particle: the step whose cut marked it (it lay at the cut's quad), 0 none
        bool[] _pcSliver;      // per particle: in a small piece that held a fresh mark when its cut's step was judged (a known sliver)
        // the shafts' capsules and the holds' jaws when each position readback was asked for (as the tips' _scSnap)
        readonly List<(string name, Vector3 p0, Vector3 p1, float r)>[] _pcSnap = { new List<(string, Vector3, Vector3, float)>(), new List<(string, Vector3, Vector3, float)>() };
        readonly List<(int slot, Vector3 at)>[] _pcHoldSnap = { new List<(int, Vector3)>(), new List<(int, Vector3)>() };
        readonly int[] _pcSnapFor = { -1, -1 };      // the positions' version each slot's snapshot was taken for: another is not paired with it
        readonly List<int>[] _pcHoldNear = new List<int>[HoldCount];      // per hold, the particles near its jaws at the last sample
        sealed class PcShaft { public float Part, Stat; public string StatOrgan, PartOrgan; public int PartSamples; }
        readonly Dictionary<string, PcShaft> _pcShaft = new Dictionary<string, PcShaft>();
        byte[] _pcAnchor;      // 1: bagged, 2: near a hold's jaws
        readonly List<int[]> _pcGroups = new List<int[]>();

        /// <summary>
        /// A cut asked on a tissue (Cut, the quad b0 t0 b1 t1, world): the tube check counts a divide in each step that has one, and
        /// marks with this step the tissue's particles that lie at the quad (within 2 spacings and 0.5 mm of its plane and box, on the
        /// last positions read back): a sliver is parted by the cut's plane, so one of its particles lies within a spacing of it. The
        /// marks only decide which small pieces become known slivers when this step is judged (PieceTubes).
        /// </summary>
        void PieceChecksNoteCut(int organ, Vector3 b0, Vector3 t0, Vector3 b1, Vector3 t1)
        {
            if (!PieceChecks) return;
            _pcCutNow.Add(organ);
            if (_posVersion <= 0 || _organNodes == null || organ < 0 || organ >= _organNodes.Length || _organNodes[organ] == null) return;
            Vector3[] x = _posX[_posVersion & 1];
            Vector3 n = Vector3.Cross(t0 - b0, b1 - b0);
            if (x == null || n.sqrMagnitude < 1e-16f) return;
            n.Normalize();
            PieceMarksFit();
            float sp = _organs[organ].Fine && _fine != null ? _fine.H : _h, m = 2f * sp + 0.0005f;
            Vector3 mv = Vector3.one * m, lo = Vector3.Min(Vector3.Min(b0, t0), Vector3.Min(b1, t1)) - mv, hi = Vector3.Max(Vector3.Max(b0, t0), Vector3.Max(b1, t1)) + mv;
            foreach (int a in _organNodes[organ])
            {
                if (a >= x.Length || a >= _pcCutStep.Length) continue;
                Vector3 q = x[a];
                if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) continue;
                if (Mathf.Abs(Vector3.Dot(q - b0, n)) <= m) _pcCutStep[a] = _pcStep + 1;      // the step under way (its report makes _pcStep this)
            }
        }

        /// <summary>The per particle marks sized to the world (a rebuild that changes the particles drops the old ones).</summary>
        void PieceMarksFit()
        {
            if (_pcCutStep == null || _pcCutStep.Length != _nodes) _pcCutStep = new int[_nodes];
            if (_pcSliver == null || _pcSliver.Length != _nodes) _pcSliver = new bool[_nodes];
        }

        /// <summary>
        /// The shaft's capsule in the body, from the tool's own geometry: from its cannula's inner end (the pivot plus the port's Inside
        /// along the shaft, as LapSurfaceProbe.ShaftCapsules) to ShaftSpare short of where the working end starts (TipCapsule's rule,
        /// LapInstrument.cs:75-77), radius ShaftRadius. False when the tool is in no port or its shaft does not reach past its cannula.
        /// </summary>
        static bool ShaftCapsule(LapInstrument li, out Vector3 p0, out Vector3 p1, out float r)
        {
            p0 = p1 = Vector3.zero; r = 0f;
            if (li == null || !li.isActiveAndEnabled || li.Tip == null || li.Port == null) return false;
            Transform t = li.transform;
            float work = li.JawA != null && li.JawA.parent != null && li.JawA.parent != t ? li.JawA.parent.localPosition.z
                       : li.Tool == LapTool.Hook ? li.Tip.localPosition.z - 0.009f
                       : li.Tip.localPosition.z - 0.004f;
            Vector3 axis = t.forward, end = t.TransformPoint(new Vector3(0f, 0f, work)) - axis * ShaftSpare;      // the hinge as TipCapsule places it
            float s0 = Vector3.Dot(li.Port.transform.position - t.position, axis) + li.Port.Inside, s1 = Vector3.Dot(end - t.position, axis);
            if (s1 <= s0 + 0.001f) return false;
            p0 = t.position + axis * s0; p1 = end; r = li.ShaftRadius;
            return true;
        }

        /// <summary>How far (m) a particle of radius pr at q lies inside the capsule p0-p1 of radius r (negative: clear of it).</summary>
        static float CapsuleDepth(Vector3 p0, Vector3 p1, float r, Vector3 q, float pr)
        {
            Vector3 seg = p1 - p0;
            float t = Mathf.Clamp01(Vector3.Dot(q - p0, seg) / Mathf.Max(1e-8f, seg.sqrMagnitude));
            return r + pr - (q - (p0 + seg * t)).magnitude;
        }

        PcShaft ShaftRec(string name)
        {
            if (!_pcShaft.TryGetValue(name, out PcShaft s)) _pcShaft[name] = s = new PcShaft();
            return s;
        }

        /// <summary>Each step, from SelfCheckTick: the shafts and holds snapshotted with the tips, the static organs every 10th step,
        /// and the shafts in particles when new positions are in.</summary>
        void PieceChecksTick()
        {
            if (!PieceChecks) return;
            PressKeepShafts();      // -surgeo-lap-press-mm (DissectWorld.Press.cs): the shafts of the step before, for the snapshot; off, nothing
            // the same moment and slot as the tips' snapshot in SelfCheckTick (this runs just before it, on the same values)
            if (_step - _scAskedStep >= SelfCheckEvery && !_posReading)
            {
                int slot = (_posVersion + 1) & 1;
                _pcSnapFor[slot] = _posVersion + 1;
                var snap = _pcSnap[slot]; snap.Clear();
                if (PressOn) PressShaftSnap(snap);      // -surgeo-lap-press-mm: the shafts the positions were solved against
                else
                foreach (LapInstrument li in LapInstrument.All)
                    if (ShaftCapsule(li, out Vector3 a, out Vector3 b, out float r)) snap.Add((li.name, a, b, r));
                var hs = _pcHoldSnap[slot]; hs.Clear();
                for (int k = 0; k < HoldCount; k++) if (_holdSlots[k].On && _holdSlots[k].Follow != null) hs.Add((k, _holdSlots[k].Follow.position));
            }
            if (StaticSplatRenderer.StaticDepthOrgans > 0 && _step % 10 == 0) ShaftStatic();
            if (_posVersion <= 0 || _posVersion == _pcVersion) return;
            _pcVersion = _posVersion;
            Vector3[] x = _posX[_posVersion & 1]; int[] og = _posOrgan[_posVersion & 1];
            if (x == null || og == null || _pcSnapFor[_posVersion & 1] != _posVersion) return;      // a readback asked without a snapshot: not sampled
            ShaftSample(x, og, _pcSnap[_posVersion & 1], _pcHoldSnap[_posVersion & 1]);
        }

        /// <summary>One pass over the positions read back: each shaft's depth in particles (the radii of check (d)), and the particles near
        /// each hold's jaws (pinned, lining, loose and bagged particles are skipped, as the positions mark them).</summary>
        void ShaftSample(Vector3[] x, int[] og, List<(string name, Vector3 p0, Vector3 p1, float r)> caps, List<(int slot, Vector3 at)> holds)
        {
            for (int k = 0; k < HoldCount; k++) { if (_pcHoldNear[k] == null) _pcHoldNear[k] = new List<int>(); _pcHoldNear[k].Clear(); }
            int nc = caps.Count, nh = holds.Count;
            if (nc == 0 && nh == 0) return;
            var lo = new Vector3[nc]; var hi = new Vector3[nc]; var deep = new float[nc]; var deepOg = new int[nc];
            for (int c = 0; c < nc; c++)
            {
                Vector3 m = Vector3.one * (caps[c].r + 0.01f);
                lo[c] = Vector3.Min(caps[c].p0, caps[c].p1) - m; hi[c] = Vector3.Max(caps[c].p0, caps[c].p1) + m;
            }
            float hr = GraspReachMax + HoldNearMargin, hr2 = hr * hr;
            int n = Mathf.Min(_nodes, Mathf.Min(x.Length, og.Length));
            for (int a = 0; a < n; a++)
            {
                int oga = og[a];
                bool pinOnly = oga < 0 && PressCountsPinned(a, oga);      // -surgeo-lap-press-mm: a pinned particle counts for the shaft's depth (off: never)
                if (oga < 0 && !pinOnly) continue;
                Vector3 q = x[a];
                if (!pinOnly) for (int h = 0; h < nh; h++) if ((q - holds[h].at).sqrMagnitude <= hr2) _pcHoldNear[holds[h].slot].Add(a);
                if (nc == 0) continue;
                float pr = (_info[a] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                for (int c = 0; c < nc; c++)
                {
                    if (q.x < lo[c].x || q.y < lo[c].y || q.z < lo[c].z || q.x > hi[c].x || q.y > hi[c].y || q.z > hi[c].z) continue;
                    float dd = CapsuleDepth(caps[c].p0, caps[c].p1, caps[c].r, q, pr);
                    if (dd > deep[c]) { deep[c] = dd; deepOg[c] = pinOnly ? -1 - oga : oga; }
                }
            }
            for (int c = 0; c < nc; c++)
            {
                PcShaft s = ShaftRec(caps[c].name);
                if (deep[c] > s.Part) { s.Part = deep[c]; s.PartOrgan = deepOg[c] >= 0 && deepOg[c] < _organs.Count ? _organs[deepOg[c]].Name.Replace("'", "") : null; }      // the organ of the deepest particle (information; quotes dropped for the log)
                s.PartSamples++;
            }
        }

        /// <summary>Each shaft in the static organs (StaticDepthAt, every 2 mm, deeper by the shaft's radius), the organs its own port
        /// pierces left out, as check (e) does (DissectWorld.SelfCheck.cs SelfCheckStaticDepth).</summary>
        void ShaftStatic()
        {
            var pierced = new HashSet<string>();
            foreach (LapInstrument li in LapInstrument.All)
            {
                if (!ShaftCapsule(li, out Vector3 p0, out Vector3 p1, out float r)) continue;
                pierced.Clear();
                Trocar tr = li.Port; Vector3 ta = tr.transform.forward, outer = tr.transform.position - ta * (tr.PivotDepth + 0.005f), inner = tr.transform.position + ta * (tr.Inside + 0.005f);
                for (float d = 0f; d <= 1.0001f; d += 0.05f) StaticSplatRenderer.StaticOrgansNear(Vector3.Lerp(outer, inner, d), 0.003f, pierced);
                PcShaft s = ShaftRec(li.name);
                int ns = Mathf.Max(1, Mathf.CeilToInt((p1 - p0).magnitude / 0.002f));
                for (int i = 0; i <= ns; i++)
                {
                    float depth = StaticSplatRenderer.StaticDepthAt(Vector3.Lerp(p0, p1, i / (float)ns), out string organ, pierced);
                    if (organ == null) continue;
                    depth += r;
                    if (li.WireHook && depth > Mathf.Max(s.Stat, 0.001f))
                        WirePeak(li, "shaft", Vector3.Lerp(p0, p1, i / (float)ns), r, depth, organ, pierced);
                    if (depth > s.Stat) { s.Stat = depth; s.StatOrgan = organ; }
                }
            }
        }

        bool SweepPending(int organ)
        {
            foreach (Sweep w in _sweeps) if (w.Organ == organ) return true;
            return false;
        }

        /// <summary>
        /// A tube's pieces on plain arrays, as TissuePieces walks them (the seeds' particles keep allows, FloodCore, one stamp): returns
        /// those of at least need particles. A piece under it that holds a fresh mark (cutStep over judged: a cut since the tube was
        /// last judged lay there) is a cut's sliver: its particles become known slivers. A piece under it that is all known slivers is
        /// excused. Any other is small: small counts them, smallParticles their particles.
        /// </summary>
        static int TubeTally(IList<int> seeds, int[] regNodes, int[] nodeReg, int[] regOn, int[] regAlt, int[] info, int nr, int[] seen, int mark, int[] regStamp, int stamp,
            Func<int, bool> keep, int need, int[] cutStep, int judged, bool[] sliver, List<int> queue, out int small, out int smallParticles)
        {
            small = 0; smallParticles = 0;
            int big = 0, pm = 0;
            for (int s = 0; s < seeds.Count; s++)
            {
                int a = seeds[s];
                if (seen[a] == mark || (info[a] & Loose) != 0 || (keep != null && !keep(a))) continue;
                queue.Clear();
                FloodCore(a, regNodes, nodeReg, regOn, regAlt, info, nr, seen, mark, regStamp, stamp, keep, false, queue, ref pm, out _);
                if (queue.Count >= need) { big++; continue; }
                bool fresh = false, known = sliver != null;
                foreach (int q in queue)
                {
                    if (cutStep != null && q < cutStep.Length && cutStep[q] > judged) fresh = true;
                    if (known && (q >= sliver.Length || !sliver[q])) known = false;
                }
                if (fresh && sliver != null) { foreach (int q in queue) if (q < sliver.Length) sliver[q] = true; continue; }
                if (fresh || known) continue;
                small++; smallParticles += queue.Count;
            }
            return big;
        }

        /// <summary>The tube's verdict: its pieces as expected, and its small pieces (not a cut's slivers) at most share of its particles.</summary>
        static bool TubeOk(int pieces, int expected, int smallParticles, int total, float share) => pieces == expected && smallParticles <= share * total;

        /// <summary>
        /// The free groups, on plain arrays: every particle not cut loose is walked once (FloodCore, no organ filter, one stamp: a block
        /// holds one group's particles); a group is attached when it holds a pinned particle or a particle anchor marks (1 bagged, 2 near
        /// a hold's jaws). groups gets the free groups of at least minSize; particles their particles; largest the largest free group of
        /// any size; nearOnly the groups only the hold's distance rule attached. Returns the free groups of at least minSize.
        /// </summary>
        static int FreeGroups(int nodes, int[] regNodes, int[] nodeReg, int[] regOn, int[] regAlt, int[] info, int nr, int[] seen, int mark, int[] regStamp, int stamp,
            byte[] anchor, int minSize, List<int> queue, List<int[]> groups, out int particles, out int largest, out int nearOnly)
        {
            particles = 0; largest = 0; nearOnly = 0;
            groups?.Clear();
            int count = 0, pm = 0;
            for (int a = 0; a < nodes; a++)
            {
                if (seen[a] == mark || (info[a] & Loose) != 0) continue;
                queue.Clear();
                FloodCore(a, regNodes, nodeReg, regOn, regAlt, info, nr, seen, mark, regStamp, stamp, null, false, queue, ref pm, out bool held);
                if (held) continue;
                bool bagged = false, near = false;
                if (anchor != null)
                    foreach (int q in queue)
                    {
                        if (q >= anchor.Length) continue;
                        if ((anchor[q] & 1) != 0) { bagged = true; break; }
                        if ((anchor[q] & 2) != 0) near = true;
                    }
                if (bagged) continue;
                if (near) { nearOnly++; continue; }
                largest = Math.Max(largest, queue.Count);
                if (queue.Count < minSize) continue;
                count++; particles += queue.Count;
                groups?.Add(queue.ToArray());
            }
            return count;
        }

        /// <summary>The lines for the step that has just finished, first in SelfCheckReport: every call is counted (step=<n> is the n-th
        /// Done, the surgeon's PhaseIndex + 1 in a run whose steps run in order), the lines need the world built.</summary>
        void PieceChecksReport(string title)
        {
            if (!PieceChecks) return;
            _pcStep++;
            if (!_built) return;
            string head = "[Surgeo] SELFCHECK ";
            Debug.Log("[Surgeo] pieces check: step=" + _pcStep + " is '" + title + "'.");
            PieceTubes(head);
            PieceFloaters(head);
            if (StaticSplatRenderer.StaticDepthOrgans > 0) ShaftStatic();
            foreach (var kv in _pcShaft)
            {
                PcShaft s = kv.Value;
                if (s.PartSamples == 0) continue;      // its shaft was in no position sample of the step: nothing measured, no line
                float depth = Mathf.Max(s.Part, s.Stat);
                string into = depth <= 0f ? "none" : s.Stat > s.Part ? s.StatOrgan : s.PartOrgan != null ? "particles of " + s.PartOrgan : "particles";
                Debug.Log(head + "shaft step=" + _pcStep + " tool='" + kv.Key + "' depth=" + (depth * 1000f).ToString("0.00") + " into='" + into + "' " + (depth <= SelfCheckLimit ? "PASS" : "FAIL"));
            }
            _pcShaft.Clear();
            _pcCutNow.Clear();
        }

        void PieceTubes(string head)
        {
            if (!_dataMode || _organNodes == null) return;
            PieceMarksFit();
            for (int ob = 0; ob < _bodyCount && ob < _bodies.Count; ob++)
            {
                WorldTissue t = _bodies[ob].Data;
                if (t == null || t.Kind != "tube" || LiveOrgan(t) != ob || ob >= _organNodes.Length || _organNodes[ob] == null || _organNodes[ob].Count == 0) continue;
                if (_pcCutNow.Contains(ob))
                {
                    // a cut after a divide that did not go through is its retry, not a second divide
                    if (!_pcShort.Contains(ob)) { _pcDivides.TryGetValue(ob, out int dv); _pcDivides[ob] = dv + 1; }
                    _pcUnjudged.Add(ob);
                }
                if (SweepPending(ob)) { Debug.Log("[Surgeo] pieces check: step=" + _pcStep + " tube '" + _organs[ob].Name + "' has a cut not yet applied: judged at the next step."); continue; }
                int organ = ob, total = _organNodes[ob].Count, need = Mathf.Max(PieceMin, Mathf.CeilToInt(0.03f * total)), bagged = 0;
                Func<int, bool> mine = b => ((_info[b] >> 16) & 0xFFF) == organ && (_bagged == null || !_bagged[b]);      // TissuePieces' own rule (Data.cs:158)
                _pcJudged.TryGetValue(ob, out int judged);      // marks of later steps are fresh: the cuts since this tube's last line
                BeginSeen();
                _stamp++;
                int big = TubeTally(_organNodes[ob], _regNodesA, _nodeRegA, _regOn, _regAltA, _info, NR, _seenA, _seenMark, _regStamp, _stamp, mine, need, _pcCutStep, judged, _pcSliver, _floodQ, out int small, out int smallParticles);
                _pcJudged[ob] = _pcStep;
                if (_bagged != null) foreach (int a in _organNodes[ob]) if (a < _bagged.Length && _bagged[a]) bagged++;
                _pcDivides.TryGetValue(ob, out int divides);
                int pieces = big + (bagged >= need ? 1 : 0), expected = 1 + divides;
                // only a divide judged now sets or clears the retry flag: a shortfall for another reason (a bagged part under the rule) does not
                if (_pcUnjudged.Remove(ob)) { if (pieces < expected) _pcShort.Add(ob); else _pcShort.Remove(ob); }
                Debug.Log(head + "tube step=" + _pcStep + " name='" + _organs[ob].Name + "' pieces=" + pieces + " expected=" + expected + " small=" + small + " small_particles=" + smallParticles + " " + (TubeOk(pieces, expected, smallParticles, total, SmallShare) ? "PASS" : "FAIL"));
            }
        }

        void PieceFloaters(string head)
        {
            if (_regNodesA == null || _nodeRegA == null || _regOn == null || _regAltA == null || _regStamp == null || _info == null || _nodes <= 0) return;
            if (_pcAnchor == null || _pcAnchor.Length != _nodes) _pcAnchor = new byte[_nodes]; else Array.Clear(_pcAnchor, 0, _pcAnchor.Length);
            if (_bagged != null) for (int a = 0; a < _nodes && a < _bagged.Length; a++) if (_bagged[a]) _pcAnchor[a] |= 1;
            // the holds' particles are known on the GPU only (_Held): a hold that is on now anchors the particles that lay within the
            // grasp's reach + 1 mm of its jaws at the last sample (positions and jaws of the same moment)
            for (int k = 0; k < HoldCount; k++)
                if (_holdSlots[k].On && _pcHoldNear[k] != null) foreach (int a in _pcHoldNear[k]) if (a < _nodes) _pcAnchor[a] |= 2;
            BeginSeen();
            _stamp++;
            int loose = FreeGroups(_nodes, _regNodesA, _nodeRegA, _regOn, _regAltA, _info, NR, _seenA, _seenMark, _regStamp, _stamp, _pcAnchor, PieceMin, _floodQ, _pcGroups, out int particles, out int largest, out int nearHeld);
            Debug.Log(head + "floater step=" + _pcStep + " loose=" + loose + " particles=" + particles + " largest=" + largest + " held_by=distance near_held=" + nearHeld + " " + (loose == 0 ? "PASS" : "FAIL"));
            // what the three largest free groups are made of, and where they were built (information)
            _pcGroups.Sort((p, q) => q.Length.CompareTo(p.Length));
            for (int g = 0; g < _pcGroups.Count && g < 3; g++)
            {
                int[] grp = _pcGroups[g];
                var by = new Dictionary<int, int>(); Vector3 c = Vector3.zero;
                foreach (int a in grp) { int ob = (_info[a] >> 16) & 0xFFF; by.TryGetValue(ob, out int v); by[ob] = v + 1; c += _rest[a]; }
                c /= Mathf.Max(1, grp.Length);
                var sb = new System.Text.StringBuilder("[Surgeo] pieces check: step=" + _pcStep + " free group of " + grp.Length + " particles, rest centre " + c.ToString("F4") + ":");
                foreach (var kv in by) sb.Append(" '").Append(OrganName(kv.Key) ?? ("organ " + kv.Key)).Append("' ").Append(kv.Value).Append(';');
                Debug.Log(sb.ToString());
            }
            _pcGroups.Clear();
        }

        /// <summary>The checks' rules on a few particles and blocks (the graph of PiecesSelfTest): a pinned group is attached and a free
        /// one is counted, a group under the size limit is not, a bagged particle or one near a hold attaches its group (the latter counted
        /// as near_held), glue still on joins; a tube's small pieces are counted unless a cut's quad marked them, and its verdict fails on
        /// other pieces than expected or small pieces over the share; a capsule's depth in a particle. "ok" or what failed.</summary>
        public static string PieceChecksSelfTest()
        {
            const int nr = NR, nodes = 7;
            // blocks: 0 = {0,1,2}, 1 = {2,3}, 2 = {4,5,6}, 3 = {3,4} off (released glue), its parts 4 = {3} and 5 = {4}
            var regNodes = new int[6 * 64]; for (int i = 0; i < regNodes.Length; i++) regNodes[i] = -1;
            void Put(int r, params int[] ns) { for (int i = 0; i < ns.Length; i++) regNodes[r * 64 + i] = ns[i]; }
            Put(0, 0, 1, 2); Put(1, 2, 3); Put(2, 4, 5, 6); Put(3, 3, 4); Put(4, 3); Put(5, 4);
            var regOn = new[] { 1, 1, 1, 0, 1, 1 };
            var regAlt = new[] { -1, -1, -1, -1, -1, -1, 4, 5, -1, -1, -1, -1 };
            var nodeReg = new int[nr * nodes]; for (int i = 0; i < nodeReg.Length; i++) nodeReg[i] = -1;
            void In(int a, params int[] rs) { for (int i = 0; i < rs.Length; i++) nodeReg[nr * a + i] = rs[i]; }
            In(0, 0); In(1, 0); In(2, 0, 1); In(3, 1, 3); In(4, 2, 3); In(5, 2); In(6, 2);
            // nodes 0 to 3 a tissue (group 1, organ 0), 4 to 6 an organ (group 2, organ 1); node 0 pinned, node 6 cut loose
            var info = new int[nodes]; info[0] |= PinBit; info[6] |= Loose;
            for (int i = 0; i < nodes; i++) info[i] |= i < 4 ? 1 : 2;
            for (int i = 4; i < nodes; i++) info[i] |= 1 << 16;
            var groups = new List<int[]>();
            int nearOnly = 0;
            int Free(int[] on, byte[] anchor, int min, out int parts, out int largest) =>
                FreeGroups(nodes, regNodes, nodeReg, on, regAlt, info, nr, new int[nodes], 1, new int[6], 1, anchor, min, new List<int>(), groups, out parts, out largest, out nearOnly);
            int n = Free(regOn, null, 1, out int p, out int lg);
            if (n != 1 || p != 2 || lg != 2 || nearOnly != 0 || groups.Count != 1 || groups[0].Length != 2) return "free: expected one free group of 2 (the loose one left out), got " + n + " / " + p + " / " + lg;
            n = Free(regOn, null, 3, out p, out lg);
            if (n != 0 || p != 0 || lg != 2) return "size limit 3: expected none counted and largest 2, got " + n + " / " + p + " / " + lg;
            var anchor = new byte[nodes]; anchor[5] = 1;
            n = Free(regOn, anchor, 1, out p, out lg);
            if (n != 0 || lg != 0 || nearOnly != 0) return "bagged: expected the group attached by the bag, got " + n + " / " + lg + " / near " + nearOnly;
            anchor[5] = 2;
            n = Free(regOn, anchor, 1, out p, out lg);
            if (n != 0 || lg != 0 || nearOnly != 1) return "near a hold: expected the group attached and counted as near_held, got " + n + " / " + lg + " / near " + nearOnly;
            anchor[5] = 3;
            n = Free(regOn, anchor, 1, out p, out lg);
            if (n != 0 || nearOnly != 0) return "bagged and near: expected the bag to decide, got " + n + " / near " + nearOnly;
            var glued = (int[])regOn.Clone(); glued[3] = 1;
            n = Free(glued, null, 1, out p, out lg);
            if (n != 0 || lg != 0) return "glue on: expected all joined to the pinned piece, got " + n + " / " + lg;
            // the tube's pieces: {0,1,2,3} and {4,5} (6 loose); under need a piece is small unless it is a cut's sliver
            var all = new[] { 0, 1, 2, 3, 4, 5, 6 };
            int Tally(int[] on, Func<int, bool> keep, int need, int[] cutStep, int judged, bool[] sl, out int sm, out int smp) =>
                TubeTally(all, regNodes, nodeReg, on, regAlt, info, nr, new int[nodes], 1, new int[6], 1, keep, need, cutStep, judged, sl, new List<int>(), out sm, out smp);
            int big = Tally(regOn, null, 3, null, 0, null, out int small, out int smallP);
            if (big != 1 || small != 1 || smallP != 2) return "tube: expected 1 piece and 1 small of 2, got " + big + " / " + small + " / " + smallP;
            big = Tally(regOn, null, 5, null, 0, null, out small, out smallP);
            if (big != 0 || small != 2 || smallP != 6) return "tube: expected 2 small pieces of 6 particles under need 5, got " + big + " / " + small + " / " + smallP;
            big = Tally(regOn, b => ((info[b] >> 16) & 0xFFF) == 1, 2, null, 0, null, out small, out smallP);
            if (big != 1 || small != 0) return "tube: expected organ 1's own piece of 2, got " + big + " / " + small;
            // a cut in step 1 marked particles 3 and 5 (they lay at its quad); judging step 1 (the tube's last line was step 0): {4,5}
            // holds a fresh mark, so it is the cut's sliver and its particles become known slivers; 3 is in the big piece and is not one
            var cutStep = new int[nodes]; cutStep[3] = 1; cutStep[5] = 1;
            var sliver = new bool[nodes];
            big = Tally(regOn, null, 3, cutStep, 0, sliver, out small, out smallP);
            if (big != 1 || small != 0 || !sliver[4] || !sliver[5] || sliver[3]) return "sliver: expected {4,5} kept as the cut's sliver, got " + big + " / " + small + " / known " + sliver[3] + sliver[4] + sliver[5];
            // two steps later (last line at step 2): the marks are old, the known sliver is still excused
            big = Tally(regOn, null, 3, cutStep, 2, sliver, out small, out smallP);
            if (big != 1 || small != 0) return "sliver later: expected the known sliver excused, got " + big + " / " + small;
            // and then the stump crumbles beside the old cut (block 1 lets go): particle 3, marked by the old cut, is a piece alone and counts
            var crumbled = (int[])regOn.Clone(); crumbled[1] = 0;
            big = Tally(crumbled, null, 3, cutStep, 2, sliver, out small, out smallP);
            if (big != 1 || small != 1 || smallP != 1) return "crumble: expected the new piece beside the old cut counted, got " + big + " / " + small + " / " + smallP;
            if (TubeOk(2, 2, smallP, nodes, 0.01f)) return "crumble: expected the tube to fail on it";
            if (!TubeOk(2, 2, 11, 1127, 0.01f) || TubeOk(2, 2, 12, 1127, 0.01f)) return "tube: 1 % of 1127 is 11 particles of small pieces";
            if (TubeOk(3, 2, 0, 1127, 0.01f) || TubeOk(1, 2, 0, 1127, 0.01f)) return "tube: pieces other than expected must fail";
            Vector3 c0 = Vector3.zero, c1 = new Vector3(0f, 0f, 0.01f);
            if (Mathf.Abs(CapsuleDepth(c0, c1, 0.0025f, new Vector3(0.003f, 0f, 0.005f), 0.0005f)) > 1e-6f) return "capsule: a touching particle is not at 0";
            if (Mathf.Abs(CapsuleDepth(c0, c1, 0.0025f, new Vector3(0.001f, 0f, 0.005f), 0.0005f) - 0.002f) > 1e-6f) return "capsule: expected 2 mm deep";
            if (CapsuleDepth(c0, c1, 0.0025f, new Vector3(0.001f, 0f, 0.02f), 0.0005f) >= 0f) return "capsule: a particle past the end is not clear";
            return "ok";
        }
    }
}

using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Option C (2026-11-20): the plan's verbs on tissue the particle world holds alone (ITissue: a WorldTissue made from
    /// data). Nothing here names the old soft bodies (Tools/Regress/boundary_check.py): a structure is grasped, clipped,
    /// cut and bagged through its handle, and the world parts, holds and carries it.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        /// <summary>The clip shown on a clip applier's jaws (a case's own; none: no clip drawn).</summary>
        protected virtual Transform PlanClipModel => null;
        /// <summary>The bag's pouch (a case's own; none: the bag verb cannot carry a specimen).</summary>
        protected virtual Transform PlanBagPouch => null;

        // what each instrument holds of the world's tissue (its owner's grasp), the sweeps given to each structure
        readonly Dictionary<LapInstrument, PlanStructure> _worldHeld = new Dictionary<LapInstrument, PlanStructure>();
        readonly Dictionary<string, int> _worldCuts = new Dictionary<string, int>();
        readonly Dictionary<string, Vector3> _worldCutRest = new Dictionary<string, Vector3>();      // where (rest, world) each tube was cut across
        /// <summary>A switch given with a value over 0.5 (as the Arg switches elsewhere): on.</summary>
        int _strokeCount;

        bool _bridgeThrough; string _bridgeNumbers = "";

        /// <summary>
        /// The bridges still joining the two sides of a division line, stroked: DissectWorld.FindBridges gives the blocks holding both sides; the
        /// tool (lift, approach from the port's side of the sheet, stroke along the line, Engaged only around the stroke) goes along them, and
        /// each stroke's own swept segment is sent as a cut quad across the sheet's thickness (the divide's quads, tied to where the tip went). Up to
        /// budget strokes in at most 4 rounds; each round re-finds the bridges and re-tests "through". Sets _bridgeThrough and _bridgeNumbers.
        /// </summary>
        IEnumerator WorldDivideBridges(ProcedureAction x, PlanStructure s, LapInstrument tool, Trocar port, Vector3[] pts, WorldBaseline before, int budget)
        {
            ITissue t = s.World; var wt = (WorldTissue)t;
            _bridgeThrough = false; _bridgeNumbers = "";
            var restLine = new Vector3[pts.Length];
            for (int k = 0; k < pts.Length; k++) restLine[k] = W(pts[k]);
            float reach = 0.0035f;
            if (tool.TipCapsule(out Vector3 cp0, out Vector3 cp1, out float cpr)) reach = Mathf.Max(0.002f, cpr);
            int left = budget, madeTotal = 0;
            _planTool = tool;
            for (int round = 1; round <= 4 && left > 0; round++)
            {
                var means = new List<Vector3>();
                int nb = DissectWorld.Instance != null ? DissectWorld.Instance.FindBridges(wt, restLine, reach, means) : 0;
                Debug.Log("[Surgeo] Plan (world): " + s.Name + " '" + x.Line + "' bridges round " + round + ": " + nb + " blocks still hold both sides of the line (" + left + " strokes left of " + budget + ").");
                if (nb == 0) break;
                Vector3 portAt = port.transform.position;
                var P = new List<Vector3>(); var O = new List<Vector3>(); var dirOf = new Dictionary<Vector3, Vector3>();
                foreach (Vector3 rm in means)
                {
                    Vector3 now = t.Now(rm, 0.004f);
                    int ki = 0; float bd = float.MaxValue;
                    for (int k = 0; k < restLine.Length; k++) { float dd = (restLine[k] - rm).sqrMagnitude; if (dd < bd) { bd = dd; ki = k; } }
                    Vector3 ld = WorldNow(s, pts[Mathf.Min(ki + 1, pts.Length - 1)], 0.004f) - WorldNow(s, pts[Mathf.Max(ki - 1, 0)], 0.004f);
                    ld = ld.sqrMagnitude > 1e-10f ? ld.normalized : Vector3.right;
                    Vector3 n = WorldNormal(t, now, 0.008f, ld, portAt);
                    if (Vector3.Dot(n, portAt - now) < 0f) n = -n;      // the port's side of the sheet: the tool never goes through it
                    Vector3 pt = now + n * 0.0005f;
                    P.Add(pt); O.Add(n); dirOf[pt] = ld;
                }
                var chains = new List<List<Vector3>>(); var chainOut = new List<List<Vector3>>(); var chainOn = new List<ITissue>();
                WorldChainPoints(P, O, reach, chains, chainOut, chainOn, t);
                var singleDirs = new List<Vector3>();
                foreach (List<Vector3> ch in chains) singleDirs.Add(dirOf.TryGetValue(ch[0], out Vector3 dv) ? dv : Vector3.right);
                int cuts = 0;
                yield return WorldStrokeChains(tool, port, chains, chainOut, singleDirs, reach, (ci, si, tipA, tipB) =>
                {
                    Vector3 a = tipA, b = tipB, sd = (b - a).sqrMagnitude > 1e-10f ? (b - a).normalized : singleDirs[ci];
                    a -= sd * 0.0005f; b += sd * 0.0005f;
                    Vector3 mid = (a + b) * 0.5f;
                    Vector3 n = WorldNormal(t, mid, 0.008f, b - a, portAt);
                    float thick = 0.0025f, midOff = 0f;
                    if (!_worldNormalFell) thick = WorldThickness(t, mid, n, out midOff);
                    a += n * midOff; b += n * midOff;
                    float hd = thick + 0.001f;
                    t.Cut(a - n * hd, a + n * hd, b - n * hd, b + n * hd);
                    cuts++;
                }, left);
                left -= _strokeCount; madeTotal += _strokeCount;
                yield return WorldCutsApplied(t);
                _bridgeThrough = WorldThrough(t, before, out _bridgeNumbers);
                Debug.Log("[Surgeo] Plan (world): " + s.Name + " '" + x.Line + "' bridges round " + round + ": " + _strokeCount + " strokes in " + chains.Count + " chains (reach " + (reach * 1000f).ToString("0.0") + " mm), " + cuts + " cut quads: " + _bridgeNumbers + (_bridgeThrough ? ": through." : ": not through."));
                if (_bridgeThrough) break;
            }
            if (madeTotal > 0) Count(s.Name);
            if (!_bridgeThrough && _bridgeNumbers.Length == 0) WorldThrough(t, before, out _bridgeNumbers);
        }


        /// <summary>
        /// Chains points nearest neighbour into strokes' paths: a chain breaks where the next point lies over 2 reach away or faces the other way
        /// (the outward directions disagree). Appends to chains / chainOut / chainOn (the tissue each chain's ends are mapped to rest on).
        /// </summary>
        static void WorldChainPoints(List<Vector3> pts, List<Vector3> outs, float reach, List<List<Vector3>> chains, List<List<Vector3>> chainOut, List<ITissue> chainOn, ITissue on)
        {
            var used = new bool[pts.Count];
            for (int start = 0; start < pts.Count; start++)
            {
                if (used[start]) continue;
                var cp = new List<Vector3>(); var co = new List<Vector3>();
                int cur = start;
                while (cur >= 0)
                {
                    used[cur] = true; cp.Add(pts[cur]); co.Add(outs[cur]);
                    int nxt = -1; float nd = 2f * reach;
                    for (int j = 0; j < pts.Count; j++)
                    {
                        if (used[j]) continue;
                        float dd = (pts[j] - pts[cur]).magnitude;
                        if (dd < nd && Vector3.Dot(outs[j], outs[cur]) >= 0f) { nd = dd; nxt = j; }
                    }
                    cur = nxt;
                }
                chains.Add(cp); chainOut.Add(co); chainOn.Add(on);
            }
        }

        /// <summary>
        /// The dissecting tool along chains of points: between chains the tip lifts 6 mm toward the port and comes in to the next chain's start
        /// from 4 mm out along its outward direction (Engaged off: the tissue pushes it as any move); each stroke runs between consecutive points
        /// (a single point: a short stroke of one reach along singleDirs[chain], or across the outward direction when none), Engaged only around it.
        /// onStroke gets the chain index and the tip's actual swept segment. _strokeCount gets the strokes made; at most maxStrokes (0: all).
        /// </summary>
        IEnumerator WorldStrokeChains(LapInstrument dis, Trocar dport, List<List<Vector3>> chains, List<List<Vector3>> chainOut, List<Vector3> singleDirs, float reach, System.Action<int, int, Vector3, Vector3> onStroke, int maxStrokes = 0)
        {
            _strokeCount = 0;
            bool dEnergy = dis.Tool == LapTool.Hook || dis.Tool == LapTool.Sealer;
            Vector3 portAt = dport.transform.position;
            for (int ci = 0; ci < chains.Count; ci++)
            {
                if (maxStrokes > 0 && _strokeCount >= maxStrokes) break;
                List<Vector3> cp = chains[ci], co = chainOut[ci];
                Vector3 tipNow = dis.Tip.position;
                Vector3 back = (portAt - tipNow).sqrMagnitude > 1e-8f ? (portAt - tipNow).normalized : Vector3.up;
                dis.Engaged = false;      // lifts and approaches are pushed by the tissue as any move is
                yield return MoveTip(dis, dport, tipNow + back * 0.006f, 0.3f);
                yield return MoveTip(dis, dport, cp[0] + co[0] * 0.004f, 0.5f);
                int nStr = Mathf.Max(1, cp.Count - 1);
                for (int si = 0; si < nStr; si++)
                {
                    if (maxStrokes > 0 && _strokeCount >= maxStrokes) break;
                    Vector3 sdir = singleDirs != null && ci < singleDirs.Count && singleDirs[ci].sqrMagnitude > 1e-8f ? singleDirs[ci].normalized : Vector3.Cross(co[si], Vector3.up).normalized;
                    Vector3 sa = cp.Count > 1 ? cp[si] : cp[si] - sdir * (0.5f * reach), sb = cp.Count > 1 ? cp[si + 1] : cp[si] + sdir * (0.5f * reach);
                    Scope((sa + sb) * 0.5f, 0.055f);
                    dis.Engaged = true;      // only the stroke itself: the tip pushes nothing of the tissue's while it dissects
                    yield return MoveTip(dis, dport, sa, 0.3f);
                    Vector3 tipA = dis.Tip.position;
                    if (dEnergy) { dis.Active = true; if (Smoke != null) { Smoke.transform.position = dis.Tip.position; Smoke.Play(); } }
                    yield return Tween(0.4f, u => { Through(dis, dport, Vector3.Lerp(sa, sb, u), 0f); if (Smoke != null && dEnergy) Smoke.transform.position = dis.Tip.position; });
                    if (dEnergy) { dis.Active = false; if (Smoke != null) Smoke.Stop(); }
                    dis.Engaged = false;
                    onStroke(ci, si, tipA, dis.Tip.position);
                    _strokeCount++;
                }
            }
            dis.Engaged = false;
        }

        /// <summary>The rest place (world) of the tissue's surface point now nearest a point (now): the swept tip taken back to rest.</summary>
        static Vector3 RestNearNow(ITissue t, Vector3 now) => RestNearNow(t, now, out _);

        /// <summary>As above, and how far (m) the nearest surface point lay from the point: a tip that stopped short of the tissue must not release what is that far from it.</summary>
        static Vector3 RestNearNow(ITissue t, Vector3 now, out float dist)
        {
            int best = -1; float bd = float.MaxValue;
            for (int i = 0; i < t.PointCount; i++) { float d = (t.PointNow(i) - now).sqrMagnitude; if (d < bd) { bd = d; best = i; } }
            dist = best >= 0 ? Mathf.Sqrt(bd) : float.MaxValue;
            return best >= 0 ? t.RestPoint(best) : now;
        }

        static float ArgN(string flag)
        {
            string v = SurgeoCommandLine.RawValue(flag);
            return !string.IsNullOrEmpty(v) && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : 0f;
        }
        static bool Arg1(string flag)
        {
            string v = SurgeoCommandLine.RawValue(flag);
            return !string.IsNullOrEmpty(v) && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) && f > 0.5f;
        }
        readonly List<Transform> _worldClips = new List<Transform>();
        int _worldBagOwner;
        string _worldBagKept;
        // what the verbs measured, kept for the plan's checks: once the specimen is bagged its pieces are out of the world,
        // so a re-count would read a clean division as one piece (review B1); a cut does not heal, so the measurement stands
        readonly Dictionary<string, KeyValuePair<bool, string>> _worldThroughSeen = new Dictionary<string, KeyValuePair<bool, string>>();
        readonly List<int> _worldSizes = new List<int>();
        Vector3 _worldLastNormal;
        bool _worldNormalLogged, _worldSweepsPending, _worldNormalFell, _worldCutTimedOut;

        struct WorldBaseline { public int Need, Big, Total; }

        /// <summary>
        /// The pieces before the first sweep: need is max(20, 3 % of the particles), big the number of pieces with at least
        /// that many (sizes by absolute value: a piece holding a pinned particle may be reported negative).
        /// </summary>
        WorldBaseline WorldBefore(ITissue t)
        {
            _worldSizes.Clear();
            t.Pieces(_worldSizes);
            int total = 0; foreach (int v in _worldSizes) total += Mathf.Abs(v);
            int need = Mathf.Max(20, Mathf.CeilToInt(0.03f * total)), big = 0;
            foreach (int v in _worldSizes) if (Mathf.Abs(v) >= need) big++;
            return new WorldBaseline { Need = need, Big = big, Total = total };
        }

        /// <summary>
        /// Through when the pieces of at least the baseline's need rose above the baseline's number of them: fragments
        /// present at the build, slivers off the rim, a sheet built in two leaves and a second division do not fool it.
        /// </summary>
        bool WorldThrough(ITissue t, WorldBaseline b, out string numbers)
        {
            _worldSizes.Clear();
            int count = t.Pieces(_worldSizes), big = 0;
            foreach (int v in _worldSizes) if (Mathf.Abs(v) >= b.Need) big++;
            numbers = big + " pieces of at least " + b.Need + " particles (before " + b.Big + ", of " + b.Total + " particles), " + count + " in all" + (_worldSweepsPending ? " (sweeps pending)" : "");
            return big > b.Big;
        }

        /// <summary>What the verb measured of the structure (true when it measured nothing: the plan never cut it).</summary>
        bool WorldThroughSeen(string name, out string numbers)
        {
            numbers = "";
            if (!_worldThroughSeen.TryGetValue(name, out KeyValuePair<bool, string> v)) return true;
            numbers = v.Value;
            return v.Key;
        }

        /// <summary>A structure that must be measured through: a sheet flagged Through, or one that frees a specimen (named in any Frees).</summary>
        bool PlanMustBeThrough(string name)
        {
            if (PlanThroughSheet(name)) return true;
            if (_planInv != null) foreach (ProcedureStructure st in _planInv.Structures) if (st.Frees != null && System.Array.IndexOf(st.Frees, name) >= 0) return true;
            return false;
        }

        /// <summary>Holds anything: old soft tissue (_holds) or the world's (the retract, carry and draw checks ask this).</summary>
        bool HoldsAnything(LapInstrument inst) => Holding(inst) || WorldHolding(inst);

        /// <summary>True when the instrument holds tissue of the world through the plan (its jaws are to open on release).</summary>
        bool WorldHolding(LapInstrument tool) => tool != null && _worldHeld.ContainsKey(tool);

        void WorldLetGo(LapInstrument tool)
        {
            if (tool == null || !_worldHeld.TryGetValue(tool, out PlanStructure s)) return;
            if (s.World != null) s.World.Release(PlanOwner(tool));
            _worldHeld.Remove(tool);
        }

        /// <summary>Where a structure's tissue at a rest point (patient space) is now (world), from its handle.</summary>
        Vector3 WorldNow(PlanStructure s, Vector3 restPatient, float radius) => s.World.Now(W(restPatient), radius);

        /// <summary>The structure's centre at share t now (world) and its direction there, from its handle.</summary>
        Vector3 WorldPlanNow(PlanStructure s, float t, out Vector3 axis)
        {
            WorldPiecesOnce(s);
            float share = s.Share(t);
            float r = Mathf.Max(0.004f, 2.5f * s.HalfWidth);
            Vector3 c = WorldNow(s, PlanRest(s.Line, share, out Vector3 dir), r);
            Vector3 a = WorldNow(s, PlanRest(s.Line, Mathf.Max(0f, share - 0.03f), out _), r);
            Vector3 b = WorldNow(s, PlanRest(s.Line, Mathf.Min(1f, share + 0.03f), out _), r);
            axis = (b - a).sqrMagnitude > 1e-10f ? (b - a).normalized : D(dir);
            return c;
        }

        /// <summary>The best fitting plane's normal of the tissue's points now within radius of a point (world).</summary>
        Vector3 WorldNormal(ITissue t, Vector3 at, float radius, Vector3 stroke, Vector3 portAt)
        {
            _worldNormalFell = false;
            Vector3 dir = stroke.normalized, n = Vector3.up;
            int found = 0; bool ok = false;
            // wider refits (2x, 4x the radius) before any fallback; a fit lying along the stroke would flatten the quad
            for (int widen = 1; widen <= 4 && !ok; widen *= 2)
            {
                n = WorldNormalFit(t, at, radius * widen, out found, out ok);
                if (ok && Vector3.Cross(n, dir).sqrMagnitude < 0.09f) ok = false;
            }
            if (!ok)
            {
                _worldNormalFell = true;
                Vector3 f;
                if (_worldLastNormal.sqrMagnitude > 0.5f && Vector3.Cross(_worldLastNormal, dir).sqrMagnitude > 0.09f) f = _worldLastNormal;
                else
                {
                    // the quad stands across the sheet, its normal in the plane of the stroke and the port's direction,
                    // square to the stroke (a cross product here would lay the quad in the sheet, review B1)
                    f = Vector3.ProjectOnPlane(portAt - at, dir);
                    if (f.sqrMagnitude < 1e-8f) f = Vector3.ProjectOnPlane(Anterior, dir);
                    if (f.sqrMagnitude < 1e-8f) f = Vector3.ProjectOnPlane(Vector3.right, dir);
                    f.Normalize();
                }
                if (!_worldNormalLogged) { _worldNormalLogged = true; Debug.LogWarning("[Surgeo] Plan (world): a sheet stroke found no usable plane in " + found + " points (refit at 2x and 4x too); its normal is taken from the last stroke or the port direction."); }
                n = f;
            }
            _worldLastNormal = n;
            return n;
        }

        /// <summary>The plane's normal from the points near a point; ok false for fewer than 3 points or points on a line.</summary>
        static Vector3 WorldNormalFit(ITissue t, Vector3 at, float radius, out int found, out bool ok)
        {
            var pts = new List<Vector3>();
            float r2 = radius * radius;
            for (int i = 0; i < t.PointCount; i++) { Vector3 p = t.PointNow(i); if ((p - at).sqrMagnitude <= r2) pts.Add(p); }
            found = pts.Count; ok = false;
            if (pts.Count < 3) return Vector3.up;
            Vector3 m = Vector3.zero; foreach (Vector3 p in pts) m += p; m /= pts.Count;
            // the covariance's smallest axis: power iteration on (trace I - C), whose largest axis it is
            float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
            foreach (Vector3 p in pts) { Vector3 d = p - m; xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z; yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z; }
            float tr = xx + yy + zz;
            Vector3 v = new Vector3(0.577f, 0.577f, 0.577f);
            for (int k = 0; k < 32; k++)
            {
                Vector3 w = new Vector3((tr - xx) * v.x - xy * v.y - xz * v.z, -xy * v.x + (tr - yy) * v.y - yz * v.z, -xz * v.x - yz * v.y + (tr - zz) * v.z);
                float l = w.magnitude; if (l < 1e-12f) break; v = w / l;
            }
            Vector3 Cm(Vector3 q) => new Vector3(xx * q.x + xy * q.y + xz * q.z, xy * q.x + yy * q.y + yz * q.z, xz * q.x + yz * q.y + zz * q.z);
            // the largest spread by power iteration, the smallest at v: points on a line have both the other spreads tiny
            Vector3 u = new Vector3(0.577f, 0.577f, 0.577f);
            for (int k = 0; k < 32; k++) { Vector3 w = Cm(u); float l = w.magnitude; if (l < 1e-12f) break; u = w / l; }
            float lmax = Cm(u).magnitude, lmin = Vector3.Dot(v, Cm(v)), lmid = tr - lmax - lmin;
            ok = lmax > 1e-12f && lmid > 0.01f * lmax;
            return v;
        }

        /// <summary>The structure's radius round its centre line near a point now (its surface points' mean distance off the axis).</summary>
        static float WorldRadius(ITissue t, Vector3 c, Vector3 axis, float fallback)
        {
            float sum = 0f; int n = 0;
            for (int i = 0; i < t.PointCount; i++)
            {
                Vector3 d = t.PointNow(i) - c;
                float along = Vector3.Dot(d, axis);
                if (Mathf.Abs(along) > 0.0015f) continue;
                float off = (d - along * axis).magnitude;
                if (off > 0.012f) continue;
                sum += off; n++;
            }
            return n > 0 ? sum / n : fallback;
        }

        /// <summary>
        /// A big organ's real half-width at a station, from its rest points (the bed's glue is tested at rest) about the line's
        /// rest point, within 1.5 mm along the axis, with no cap (WorldRadius drops points past 12 mm, so on a spleen the bed's
        /// release reached almost nothing). The sorted off-axis distances stop at the first gap of 5 mm, so the far pole of a
        /// curved organ is not counted.
        /// </summary>
        static float WorldHalfWidth(ITissue t, Vector3 restC, Vector3 restAxis, float fallback)
        {
            var offs = new List<float>();
            for (int i = 0; i < t.PointCount; i++)
            {
                Vector3 d = t.RestPoint(i) - restC;
                float along = Vector3.Dot(d, restAxis);
                if (Mathf.Abs(along) > 0.0015f) continue;
                offs.Add((d - along * restAxis).magnitude);
            }
            if (offs.Count == 0) return fallback;
            offs.Sort();
            float best = offs[0];
            for (int k = 1; k < offs.Count; k++) { if (offs[k] - offs[k - 1] >= 0.005f) break; best = offs[k]; }
            return best;
        }

        /// <summary>How far the tissue's surface stands from the centre towards a side now: the largest reach of its points
        /// within 1.5 mm along the axis and about 30 degrees of the side (a stroke goes on the measured surface, not at a mean radius).</summary>
        static float WorldSurface(ITissue t, Vector3 c, Vector3 axis, Vector3 side, float fallback)
        {
            float best = float.MinValue;
            for (int i = 0; i < t.PointCount; i++)
            {
                Vector3 d = t.PointNow(i) - c;
                float along = Vector3.Dot(d, axis);
                if (Mathf.Abs(along) > 0.0015f) continue;
                Vector3 off = d - along * axis;
                float m = off.magnitude;
                if (m < 1e-6f || Vector3.Dot(off / m, side) < 0.866f) continue;
                best = Mathf.Max(best, Vector3.Dot(off, side));
            }
            return best > 0f ? best : fallback;
        }

        /// <summary>Waits until nothing is pending in the world (every sweep given is applied), at most 30 s; after one timeout in a run, 4 s (a stalled world would cost 30 s a wait).</summary>
        IEnumerator WorldCutsApplied(ITissue t)
        {
            float cap = _worldCutTimedOut ? 4f : 30f;
            float start = Time.time, until = start + cap;
            while (t.Cutting && Time.time < until) yield return null;
            _worldSweepsPending = t.Cutting;   // given up with sweeps still waiting: the numbers say so
            if (!_worldSweepsPending) _worldCutTimedOut = false;   // a wait that completed normally: the world is not stalled
            if (_worldSweepsPending)
            {
                _worldCutTimedOut = true;
                Debug.LogWarning("[Surgeo] Plan (world): " + t.TissueName + ": sweeps still pending after " + (Time.time - start).ToString("0.0") + " s (the " + cap.ToString("0") + " s cap" + (cap < 30f ? ", shortened after an earlier timeout" : "") + "); the pieces are counted with sweeps pending.");
            }
            yield return Wait(0.2f);
        }

        /// <summary>The dry run's staying pieces (top 6 by blocks shared with the specimen), one line each: the piece, where it lies along its structure's line, why it stays.</summary>
        void WorldLogStays(PlanStructure specimen)
        {
            var w = DissectWorld.Instance;
            if (w == null) return;
            foreach (DissectWorld.BagStay st in w.LastBagStays)
            {
                PlanStructure ps = PlanFindOf(st.Tissue);
                string range = "no line";
                if (ps != null)
                {
                    var shares = new List<float>();
                    foreach (Vector3 q in st.Rest) { float sh = LineShareOfRest(ps, q); if (sh >= 0f) shares.Add(sh); }
                    if (shares.Count > 0) { shares.Sort(); range = Pct(shares[0]) + "-" + Pct(shares[shares.Count - 1]) + " %"; }
                }
                var glue = new System.Text.StringBuilder();
                var names = new List<KeyValuePair<string, int>>(st.GlueTo);
                names.Sort((x, y) => y.Value != x.Value ? y.Value.CompareTo(x.Value) : string.CompareOrdinal(x.Key, y.Key));
                foreach (var kv in names) { if (glue.Length > 0) glue.Append(", "); glue.Append(kv.Key + " " + kv.Value); }
                // what the shared blocks are: one tissue's own (a specimen-side particle of the piece's tissue: a bridge a cut left) or a join to another tissue;
                // and where along the piece they sit (10 bins of its structure's line)
                int same = 0, both = 0; var bothN = new Dictionary<string, int>(); var sameShares = new List<float>();
                var joinN = new Dictionary<string, int>(); var joinShares = new Dictionary<string, List<float>>();
                var hist = new int[10]; int noPlace = 0;
                foreach (DissectWorld.BagShared bl in st.Blocks)
                {
                    bool own = bl.Spec.ContainsKey(st.Tissue), mixed = own && bl.Spec.Count > 1;
                    if (mixed) { both++; foreach (var kv in bl.Spec) if (kv.Key != st.Tissue) { bothN.TryGetValue(kv.Key, out int bc); bothN[kv.Key] = bc + 1; } }
                    else if (own) same++;
                    foreach (var kv in bl.Spec)
                    {
                        if (own && kv.Key != st.Tissue) continue;
                        PlanStructure os = PlanFindOf(kv.Key);
                        List<float> sl = own ? sameShares : (joinShares.TryGetValue(kv.Key, out List<float> jl) ? jl : (joinShares[kv.Key] = new List<float>()));
                        if (!own) { joinN.TryGetValue(kv.Key, out int jc); joinN[kv.Key] = jc + 1; }
                        if (os != null) foreach (Vector3 q in kv.Value) { float sh = LineShareOfRest(os, q); if (sh >= 0f) sl.Add(sh); }
                    }
                    float at = ps != null ? LineShareOfRest(ps, bl.StayAt) : -1f;
                    if (at < 0f) noPlace++; else hist[Mathf.Min(9, (int)(at * 10f))]++;
                }
                System.Func<List<float>, string> span = l => { if (l == null || l.Count == 0) return ""; l.Sort(); return ", specimen side share " + Pct(l[0]) + "-" + Pct(l[l.Count - 1]) + " %"; };
                var kinds = new System.Text.StringBuilder();
                if (same + both > 0) kinds.Append(same + " same-tissue (" + st.Tissue + span(sameShares) + ")");
                if (both > 0) kinds.Append(", " + both + " both (" + st.Tissue + " + " + string.Join(" + ", bothN.Keys) + ": cutting the bridge leaves the join)");
                foreach (var kv in joinN) { if (kinds.Length > 0) kinds.Append(", "); kinds.Append(kv.Value + " joins to " + kv.Key + span(joinShares[kv.Key])); }
                Debug.Log("[Surgeo] Plan (world): bag of " + specimen.Name + ": stays: " + st.Tissue + " piece " + st.Size + " particles (share " + range + "): glue " + st.GlueBlocks + " blocks" + (glue.Length > 0 ? " to " + glue : "") + ", pins " + st.Pins + "; shares " + st.Shared + " blocks: " + kinds + "; along the piece: [" + string.Join(" ", hist) + "]" + (noPlace > 0 ? " (" + noPlace + " not placed)" : "") + ".");
            }
        }

        /// <summary>The kind of a narrow sheet's line: "glue" (released from its far organ), "join" (a seam to a data tissue: its joins to it released), or null (a free sheet's line: cut).</summary>
        static string WorldLineKind(PlanStructure s, string name)
        {
            if (!(s.World is WorldTissue wt) || name == null) return null;
            if (name.StartsWith("seam_"))
            {
                int i = wt.SeamNames == null ? -1 : System.Array.IndexOf(wt.SeamNames, name);
                string k = i >= 0 && wt.SeamKinds != null && i < wt.SeamKinds.Length ? wt.SeamKinds[i] : null;
                return k == "glue" || k == "join" ? k : null;
            }
            return wt.Narrow ? "glue" : null;
        }

        /// <summary>
        /// Dividing a narrow sheet along a glue line: the tool strokes along the line (about 6 mm each), the glue under each stroke
        /// lets go (ReleaseBed, within the sheet's extent from the line plus 1 mm), and no blade goes through. Through when no glue
        /// is left along the whole line and at least one join was let go; else the step fails with the count left. A "join" line (a seam to a data
        /// tissue) lets go of the sheet's joins to that tissue instead (the sheet stays glued to its far organ). Glue shared with another data tissue is
        /// that tissue's to release. After a sheet's last glue line none of its own glue may be left anywhere.
        /// </summary>
        IEnumerator WorldDivideGlue(ProcedureAction x, PlanStructure s, LapInstrument tool, Vector3[] pts, bool keep, string kind)
        {
            ITissue t = s.World;
            bool joins = kind == "join";
            ITissue other = null;
            if (joins)
            {
                other = PlanFindOf(x.Line.Substring(5))?.World;
                if (other == null) { PlanFail(x, "seam '" + x.Line + "' names no world tissue"); yield break; }
            }
            var rest = new Vector3[pts.Length];
            for (int k = 0; k < pts.Length; k++) rest[k] = W(pts[k]);
            // each point's extent of the sheet from the line there (at rest), plus 1 mm: the release radius
            float radius = 0f;
            for (int k = 0; k < pts.Length; k += Mathf.Max(1, pts.Length / 8))
            {
                Vector3 dir = (rest[Mathf.Min(k + 1, rest.Length - 1)] - rest[Mathf.Max(k - 1, 0)]).normalized;
                if (dir.sqrMagnitude < 0.5f) continue;
                radius = Mathf.Max(radius, WorldHalfWidth(t, rest[k], dir, 0.003f));
            }
            radius += 0.001f;
            int before = joins ? t.JoinsLeft(other, rest, radius) : t.GlueLeftAlong(rest, radius);
            Trocar port = PlanPort(tool, WorldNow(s, pts[0], 0.004f), 0.003f);
            if (port == null) { PlanFail(x, "no port"); yield break; }
            yield return PlanPortIn(port);
            if (tool.Port != port) yield return InsertInto(tool, port, 0.06f, 2.2f);
            bool energy = tool.Tool == LapTool.Hook || tool.Tool == LapTool.Sealer;
            _planTool = tool;
            int broke = 0, strokes = 0, slivers = 0, incomplete = 0;
            int from = 0;
            while (from + 1 < pts.Length)
            {
                int to = from + 1; float len = 0f;
                while (to < pts.Length - 1 && len < 0.006f) { len += (rest[to] - rest[to - 1]).magnitude; to++; }
                Vector3 a = WorldNow(s, pts[from], 0.004f), b = WorldNow(s, pts[to], 0.004f);
                if (joins) SeamOffsetStroke(s, x.Line, rest, from, to, ref a, ref b);      // -surgeo-lap-seam-offset-mm (Uncover.cs): off, unchanged
                Vector3[] guide = null;
                bool trace = HookTraceOn && joins && ShaftGuardOn && SolidOn && tool.Tool == LapTool.Hook;
                if (trace && tool.WireHook)
                {
                    var targets = new Vector3[to - from + 1];
                    for (int k = from; k <= to; k++) targets[k - from] = WorldNow(s, pts[k], 0.004f);
                    yield return WireChooseRoll(tool, port, targets);
                    a = WorldNow(s, pts[from], 0.004f);
                    b = WorldNow(s, pts[to], 0.004f);
                    SeamOffsetStroke(s, x.Line, rest, from, to, ref a, ref b);
                }
                if (trace) HookContactPose(tool, port, WorldNow(s, pts[from], 0.004f), ref a);
                Scope((a + b) * 0.5f, 0.055f);
                yield return MoveTip(tool, port, a, 0.6f);
                bool connected = WorldUsesConnectedContactRoute(x, s, tool);
                bool[] sgReached = null;      // -surgeo-lap-shaft-guard 1: the line's points the jaws reached in this stroke
                if (ShaftGuardOn)
                {
                    yield return ShaftApproach(tool, port, a, b, s.Name + " '" + x.Line + "'");
                    if (trace)
                    {
                        // Re-score once after exposure. The initial roll may have stopped
                        // mid-turn as tissue moved. The current angle wins equal scores.
                        if (tool.WireHook)
                        {
                            var updated = new Vector3[to - from + 1];
                            for (int k = from; k <= to; k++) updated[k - from] = WorldNow(s, pts[k], 0.004f);
                            yield return WireChooseRoll(tool, port, updated);
                        }
                        // The exposure search may have displaced both ends since MoveTip.
                        Vector3 start = WorldNow(s, pts[from], 0.004f);
                        Vector3 finish = WorldNow(s, pts[to], 0.004f);
                        a = start; b = finish;
                        SeamOffsetStroke(s, x.Line, rest, from, to, ref a, ref b);
                        bool first = HookContactPose(tool, port, start, ref a);
                        bool last = HookContactPose(tool, port, finish, ref b);
                        if (first && ShaftJawsFrom(tool, start) > ShaftReachTol)
                            yield return MoveTip(tool, port, a, 0.5f);
                        Debug.Log("[Surgeo] Hook trace " + x.Line + " clear endpoints " + first + "/" + last +
                                  ", actual start distance mm " + SgMm(ShaftJawsFrom(tool, start)));
                    }
                    var sgPts = new Vector3[to - from + 1];
                    for (int k = from; k <= to; k++) sgPts[k - from] = WorldNow(s, pts[k], 0.004f);
                    if (trace && PoseAudit && SnapshotOn)
                        AuditPose(System.IO.Path.Combine(SnapshotDir, "audit", _auditStep + "_" + _replayTrial + "_" + (++_auditStroke)), sgPts,
                                  connected && tool.Port != null ? tool.Port.transform.position : port.transform.position);
                    if (connected)
                    {
                        sgReached = new bool[sgPts.Length];
                        yield return FollowContactRoute(tool, SolidPort(tool, port), sgPts,
                            i => WorldNow(s, pts[from + i], 0.004f), sgReached);
                        if (!sgReached[sgReached.Length - 1]) incomplete++;
                    }
                    else
                    {
                        ShaftStrokeBegin(tool, sgPts);
                        if (trace && HookPathOn) guide = HookPath(tool, port, sgPts, a, b);
                    }
                }
                if (!connected)
                {
                    if (energy) { tool.Active = true; if (Smoke != null) { Smoke.transform.position = tool.Tip.position; Smoke.Play(); } }
                    yield return Tween(0.5f, u => { Through(tool, port, guide == null ? Vector3.Lerp(a, b, u) : HookPathAt(guide, u), 0f); if (Smoke != null && energy) Smoke.transform.position = tool.Tip.position; });
                    if (energy) { tool.Active = false; if (Smoke != null) Smoke.Stop(); }
                    if (ShaftGuardOn) sgReached = ShaftStrokeEnd(s.Name + " '" + x.Line + "'");
                }
                if (ShaftGuardOn) broke += ShaftReleaseGlue(t, joins, other, rest, from, to, radius, sgReached, ref slivers);
                else if (joins) { var sub = new Vector3[to - from + 1]; System.Array.Copy(rest, from, sub, 0, sub.Length); broke += t.ReleaseJoins(other, sub, radius, out int sl); slivers += sl; }
                else for (int k = from; k < to; k++) broke += t.ReleaseBedOwn(rest[k], rest[k + 1], radius);
                strokes++; from = to;
                if (_replayTrial > 0)
                {
                    _replayStrokes++;
                    if (ReplayStrokeLimitReached) break;
                }
            }
            int left = joins ? t.JoinsLeft(other, rest, radius) : t.GlueLeftAlong(rest, radius);
            bool through = left == 0 && broke > 0 && incomplete == 0;
            // the sheet is never cut, so it is one piece: the bag keeps it while any glue of its own is on. After its last glue line none may be left
            int ownLeft = 0, joinsAll = 0;
            if (through && !joins)
            {
                bool later = false;
                for (int i = _planFlat.IndexOf(x) + 1; i > 0 && i < _planFlat.Count; i++)
                    if (_planFlat[i].Verb == "divide_sheet" && _planFlat[i].Structure == s.Name && WorldLineKind(s, _planFlat[i].Line) == "glue") { later = true; break; }
                if (!later) ownLeft = t.GlueLeftOwn();
            }
            // after the last join line to a tissue none of the sheet's joins to it may be left anywhere (those outside the line's reach would tear at the bag)
            if (through && joins)
            {
                bool later = false;
                for (int i = _planFlat.IndexOf(x) + 1; i > 0 && i < _planFlat.Count; i++)
                    if (_planFlat[i].Verb == "divide_sheet" && _planFlat[i].Structure == s.Name && _planFlat[i].Line == x.Line) { later = true; break; }
                if (!later) { joinsAll = t.JoinsLeft(other); Debug.Log("[Surgeo] Plan (world): " + s.Name + " after its last '" + x.Line + "': " + joinsAll + " joins to " + x.Line.Substring(5) + " left over the whole sheet."); }
            }
            Debug.Log("[Surgeo] Plan (world): " + s.Name + " along '" + x.Line + "' (" + (joins ? "join line to " + x.Line.Substring(5) : "glue line") + ", " + strokes + " strokes, radius " + (radius * 1000f).ToString("0.0") + " mm): " + (joins ? "joins" : "glue") + " before " + before + ", let go " + broke + ", left " + left + (joins ? ", slivers " + slivers : "") + (ownLeft > 0 ? "; its own glue still on elsewhere " + ownLeft : "") + (joinsAll > 0 ? "; joins elsewhere on the sheet " + joinsAll : "") + (through && ownLeft == 0 && joinsAll == 0 ? ": through." : ": not through."));
            if (!keep) yield return Withdraw(tool, 1.6f);
            _planTool = null;
            if (incomplete > 0) PlanFail(x, incomplete + " strokes lacked continuous contact on " + x.Line + ShaftTakeNote());
            else if (through && ownLeft == 0 && joinsAll == 0)
            {
                _planDivided.Add(s.Name);
                _worldThroughSeen[s.Name] = new KeyValuePair<bool, string>(true, (joins ? "joins released along '" : "glue released along '") + x.Line + "': " + broke + " blocks");
            }
            else if (through && joinsAll > 0) PlanFail(x, "joins to " + x.Line.Substring(5) + " still on elsewhere on " + s.Name + " after its last '" + x.Line + "': " + joinsAll + ShaftTakeNote());
            else if (through) PlanFail(x, "glue still on elsewhere on " + s.Name + " after its last glue line: " + ownLeft + " joins of its own" + ShaftTakeNote());
            else PlanFail(x, (joins ? "joins not released along '" : "glue not released along '") + x.Line + "': " + left + " left of " + before + " (" + broke + " let go)" + ShaftTakeNote());
        }

        /// <summary>True when the tissue has points and every one went with the bagged specimen.</summary>
        static bool WorldAllGone(ITissue t)
        {
            if (t == null || t.PointCount == 0) return false;
            for (int i = 0; i < t.PointCount; i++) if (!t.IsGone(i)) return false;
            return true;
        }

        readonly HashSet<string> _worldPiecesLogged = new HashSet<string>();

        /// <summary>
        /// The first time a world structure is bound (AnatomyLoad, or the first PlanNow on it once the world has built): its
        /// pieces before any cut. ITissue gives sizes only (no point belongs to a piece there), so the share range of a big
        /// piece along the line cannot be told from here; the sizes say how many big pieces stand at the build.
        /// </summary>
        void WorldPiecesOnce(PlanStructure s)
        {
            if (s == null || s.World == null || _worldPiecesLogged.Contains(s.Name)) return;
            // one flood: every piece's size and rest points (largest first); the big ones are picked from it below
            var sizes = new List<int>(); var allPts = new List<List<Vector3>>();
            int count = s.World.PiecePoints(0, sizes, allPts);
            if (count == 0) return;   // not built yet: asked again at the next PlanNow
            _worldPiecesLogged.Add(s.Name);
            int total = 0; foreach (int v in sizes) total += Mathf.Abs(v);
            int need = Mathf.Max(20, Mathf.CeilToInt(0.03f * total)), big = 0;
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < sizes.Count && i < 12; i++) { if (i > 0) sb.Append(", "); sb.Append(sizes[i]); }
            if (sizes.Count > 12) sb.Append(", ... " + (sizes.Count - 12) + " more");
            foreach (int v in sizes) if (Mathf.Abs(v) >= need) big++;
            // each big piece's place along the line: the share range of its particles' rest places (whole line), and the middle 90 %
            var bigSizes = new List<int>(); var bigPts = new List<List<Vector3>>();
            for (int i = 0; i < sizes.Count && i < allPts.Count; i++) if (Mathf.Abs(sizes[i]) >= need) { bigSizes.Add(sizes[i]); bigPts.Add(allPts[i]); }
            var where = new System.Text.StringBuilder();
            for (int i = 0; i < bigPts.Count; i++)
            {
                var shares = new List<float>(bigPts[i].Count);
                foreach (Vector3 q in bigPts[i]) { float sh = LineShareOfRest(s, q); if (sh >= 0f) shares.Add(sh); }
                where.Append(" piece " + (i + 1) + ": " + Mathf.Abs(bigSizes[i]) + " particles" + (bigSizes[i] < 0 ? " (holds a pin)" : "") + ", ");
                if (shares.Count == 0) { where.Append("no line to place it on;"); continue; }
                shares.Sort();
                where.Append("line share " + Pct(shares[0]) + " to " + Pct(shares[shares.Count - 1]) + " % (middle 90 %: " + Pct(shares[(int)(0.05f * (shares.Count - 1))]) + " to " + Pct(shares[(int)(0.95f * (shares.Count - 1))]) + ");");
            }
            Debug.Log("[Surgeo] Plan (world): " + s.Name + " at first bind: " + count + " pieces of " + total + " particles, " + big + " of at least " + need + " (sizes " + sb + "; negative = holds a pin);" + where);
            // a tube is one rod: more than one piece of this many particles at the build is an error (regress: built_pieces_extra)
            const int BuiltPieceMin = 50;
            if (s.World is Surgeo.Runtime.WorldTissue made && made.Kind == "tube")
            {
                int solid = 0; var sz = new System.Text.StringBuilder();
                foreach (int v in sizes) if (Mathf.Abs(v) >= BuiltPieceMin) { if (solid++ > 0) sz.Append(", "); sz.Append(Mathf.Abs(v)); }
                if (solid > 1) Debug.LogError("[Surgeo] Dissect world: built pieces: '" + s.Name + "' (tube) is " + solid + " pieces of >= " + BuiltPieceMin + " particles (sizes " + sz + ")");
            }
        }

        /// <summary>The index of the tissue's point now nearest a place (-1 when it has none) and its distance.</summary>
        static int WorldNearest(ITissue t, Vector3 p, out float dist)
        {
            int best = -1; float bd = float.MaxValue;
            for (int i = 0; i < t.PointCount; i++) { float d = (t.PointNow(i) - p).sqrMagnitude; if (d < bd) { bd = d; best = i; } }
            dist = best >= 0 ? Mathf.Sqrt(bd) : float.MaxValue;
            return best;
        }

        /// <summary>The main (longest spread) axis of some points, by power iteration; ratio is the largest spread over the mean of the other two.</summary>
        static Vector3 WorldMainAxis(List<Vector3> pts, Vector3 fallback, out float ratio)
        {
            ratio = 0f;
            if (pts.Count < 6) return fallback;
            Vector3 m = Vector3.zero; foreach (Vector3 p in pts) m += p; m /= pts.Count;
            float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
            foreach (Vector3 p in pts) { Vector3 d = p - m; xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z; yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z; }
            Vector3 Cm(Vector3 q) => new Vector3(xx * q.x + xy * q.y + xz * q.z, xy * q.x + yy * q.y + yz * q.z, xz * q.x + yz * q.y + zz * q.z);
            Vector3 u = fallback.sqrMagnitude > 0.5f ? fallback.normalized : new Vector3(0.577f, 0.577f, 0.577f);
            for (int k = 0; k < 32; k++) { Vector3 w = Cm(u); float l = w.magnitude; if (l < 1e-14f) return fallback; u = w / l; }
            float lmax = Vector3.Dot(u, Cm(u)), tr = xx + yy + zz, other = Mathf.Max(0f, tr - lmax) * 0.5f;
            ratio = other > 1e-14f ? lmax / other : 1e6f;
            return u;
        }

        /// <summary>The share of the whole line (0..1) nearest a rest place (world); -1 when the structure has no line.</summary>
        float LineShareOfRest(PlanStructure s, Vector3 restWorld)
        {
            if (s.Line == null || s.Line.Length < 2) return -1f;
            Vector3 r = Patient != null ? Patient.InverseTransformPoint(restWorld) : restWorld;
            float arc = 0f, bestArc = 0f, bestD = float.MaxValue;
            for (int i = 1; i < s.Line.Length; i++)
            {
                Vector3 a = s.Line[i - 1], b = s.Line[i], ab = b - a;
                float len = ab.magnitude, u = len > 1e-9f ? Mathf.Clamp01(Vector3.Dot(r - a, ab) / (len * len)) : 0f;
                float d = (a + ab * u - r).sqrMagnitude;
                if (d < bestD) { bestD = d; bestArc = arc + u * len; }
                arc += len;
            }
            return arc > 1e-9f ? bestArc / arc : 0f;
        }

        // the whole-line share of each clip the world took, per structure (the cut must lie between two of them)
        readonly Dictionary<string, List<float>> _worldClipShares = new Dictionary<string, List<float>>();
        // -surgeo-world-clip-spacing: where each stored clip closed (world, at placement), parallel to _worldClipShares
        readonly Dictionary<string, List<Vector3>> _worldClipCentres = new Dictionary<string, List<Vector3>>();

        static float NearestClip(List<Vector3> have, Vector3 p, out int which)
        {
            which = -1; float best = float.MaxValue;
            for (int i = 0; i < have.Count; i++) { float d = (have[i] - p).magnitude; if (d < best) { best = d; which = i; } }
            return best;
        }

        /// <summary>True when a whole-line share lies between two clips the world took on the structure (or nothing can be checked: fewer than two clips stored). Planned shares only.</summary>
        bool WorldBracketed(PlanStructure s, float share)
        {
            if (!_worldClipShares.TryGetValue(s.Name, out List<float> clips) || clips.Count < 2) return true;
            bool lo = false, hi = false;
            foreach (float c in clips) { if (c < share) lo = true; if (c > share) hi = true; }
            return lo && hi;
        }

        static string Pct(float share) => share < 0f ? "?" : (share * 100f).ToString("0.0");

        /// <summary>
        /// Aims a cut or a clip across the line only. at and axis come from WorldPlanNow (the planned point of the line now,
        /// its tangent carried to now). The cluster is the structure's own points in the +-1.5 mm slab along the tangent and
        /// within 2 radii of that point (no flood); the move to its centroid is kept across the tangent only (the along part
        /// is dropped, so the share stays the planned one); a move over 2 radii is not trusted (the planned point stays and the
        /// cut's through-test decides). The axis is the tangent, or the cluster's fitted axis when within 20 degrees of it.
        /// </summary>
        void WorldAim(PlanStructure s, string what, float structShare, ref Vector3 at, ref Vector3 axis)
        {
            ITissue t = s.World;
            const float slab = 0.0015f, ball = 0.008f;
            Vector3 tan = axis.sqrMagnitude > 1e-10f ? axis.normalized : axis;
            float planShare = s.Share(structShare);
            string head = "[Surgeo] Plan (world): " + s.Name + " " + what + " at " + Pct(planShare) + " % (planned share kept): ";
            float radius = Mathf.Max(s.HalfWidth, WorldRadius(t, at, tan, s.HalfWidth));
            var cluster = new List<Vector3>(); Vector3 sum = Vector3.zero;
            for (int i = 0; i < t.PointCount; i++)
            {
                Vector3 d = t.PointNow(i) - at;
                float along = Vector3.Dot(d, tan);
                if (Mathf.Abs(along) > slab || (d - along * tan).magnitude > 2f * radius) continue;
                Vector3 q = t.PointNow(i);
                cluster.Add(q); sum += q;
            }
            if (cluster.Count == 0) { Debug.LogWarning(head + "aim not trusted: no tissue in the slab within " + (2f * radius * 1000f).ToString("0.0") + " mm of the line; the planned point is used."); return; }
            Vector3 centroid = sum / cluster.Count;
            // the real tube radius there: the cluster's mean distance across from its own centroid
            float rc = 0f;
            foreach (Vector3 q in cluster) { Vector3 d = q - centroid; rc += (d - Vector3.Dot(d, tan) * tan).magnitude; }
            rc /= cluster.Count;
            Vector3 move = centroid - at;
            float alongMove = Vector3.Dot(move, tan);
            Vector3 across = move - alongMove * tan;
            // trusted only when the planned point lies in or at the tube's wall
            if (across.magnitude > Mathf.Max(s.HalfWidth, rc) + 0.001f) { Debug.LogWarning(head + "aim not trusted (moved " + (across.magnitude * 1000f).ToString("0.0") + " mm across, tube radius " + (rc * 1000f).ToString("0.0") + " mm); the planned point is used, the cut's through-test decides."); return; }
            Vector3 aimed = at + across;
            var near = new List<Vector3>();
            for (int i = 0; i < t.PointCount; i++) { Vector3 q = t.PointNow(i); if ((q - aimed).sqrMagnitude <= ball * ball) near.Add(q); }
            Vector3 fit = WorldMainAxis(near, tan, out float ratio);
            if (Vector3.Dot(fit, tan) < 0f) fit = -fit;
            bool fitted = ratio >= 4f && Vector3.Angle(fit, tan) <= 20f;
            Vector3 ax = fitted ? fit : tan;
            Debug.Log(head + "moved " + (across.magnitude * 1000f).ToString("0.0") + " mm across (" + (Mathf.Abs(alongMove) * 1000f).ToString("0.0") + " mm along dropped); axis turned " + Vector3.Angle(tan, ax).ToString("0") + " degrees (" + (fitted ? "fitted" : "tangent" + (ratio >= 4f ? ", the fit lay " + Vector3.Angle(fit, tan).ToString("0") + " degrees off" : ", no fit")) + "); " + cluster.Count + " points, tube radius " + (rc * 1000f).ToString("0.0") + " mm.");
            at = aimed; axis = ax;
        }

        /// <summary>
        /// A sheet line's point moved along the sheet's normal onto the surface now: the nearest surface point among those
        /// within 3 mm of the normal's line, and only its offset along the normal is taken (the point keeps its place along
        /// and across the line). With opposite (the second and third passes), the nearest face on the other side of the
        /// normal when one lies within 7 mm of the first, so a fold of two leaves has both cut. off is the distance moved;
        /// the planned point is kept when no point lies there within 15 mm.
        /// </summary>
        static Vector3 WorldSnapAlong(ITissue t, Vector3 p, Vector3 n, bool opposite, out float off)
        {
            float best = float.MaxValue, bestAlong = 0f;
            for (int i = 0; i < t.PointCount; i++)
            {
                Vector3 d = t.PointNow(i) - p;
                float along = Vector3.Dot(d, n);
                if ((d - along * n).sqrMagnitude > 0.003f * 0.003f || Mathf.Abs(along) > 0.015f) continue;
                if (Mathf.Abs(along) < best) { best = Mathf.Abs(along); bestAlong = along; }
            }
            off = best < float.MaxValue ? best : 0f;
            if (best == float.MaxValue) { WorldNearest(t, p, out off); return p; }
            if (opposite)
            {
                float sign = bestAlong >= 0f ? 1f : -1f, alt = float.MaxValue, altAlong = 0f;
                for (int i = 0; i < t.PointCount; i++)
                {
                    Vector3 d = t.PointNow(i) - p;
                    float along = Vector3.Dot(d, n);
                    if ((d - along * n).sqrMagnitude > 0.003f * 0.003f || along * sign >= 0f || Mathf.Abs(along - bestAlong) > 0.007f) continue;
                    if (Mathf.Abs(along) < alt) { alt = Mathf.Abs(along); altAlong = along; }
                }
                if (alt < float.MaxValue) { off = alt; return p + n * altAlong; }
            }
            return p + n * bestAlong;
        }

        /// <summary>A sheet's thickness at a place along its normal (m): the spread of the points within 6 mm; 2.5 mm when too few. mid is where the middle of that spread lies along the normal from the place.</summary>
        static float WorldThickness(ITissue t, Vector3 at, Vector3 n, out float mid)
        {
            float lo = float.MaxValue, hi = float.MinValue; int k = 0;
            for (int i = 0; i < t.PointCount; i++)
            {
                Vector3 p = t.PointNow(i);
                if ((p - at).sqrMagnitude > 0.006f * 0.006f) continue;
                float d = Vector3.Dot(p - at, n);
                lo = Mathf.Min(lo, d); hi = Mathf.Max(hi, d); k++;
            }
            mid = 0f;
            if (k < 4) return 0.0025f;
            mid = 0.5f * (lo + hi);
            return Mathf.Clamp(hi - lo, 0.001f, 0.006f);
        }

        /// <summary>True only for the connected glue/join strokes whose approach must not count as work.</summary>
        bool WorldUsesConnectedContactRoute(ProcedureAction x, PlanStructure s, LapInstrument tool)
        {
            if (!ConnectedStrokes || !ShaftGuardOn || !SolidOn || x == null || s == null || tool == null) return false;
            if (x.Verb != "divide_sheet" || (tool.Tool != LapTool.Hook && tool.Tool != LapTool.Sealer)) return false;
            return WorldLineKind(s, x.Line) != null;
        }

        /// <summary>The verbs on a structure the world holds alone (s.World set). The verbs without a structure stay with PlanAct.</summary>
        /// <summary>The action, with its tool marked as at work (no tip capsule in the world, -surgeo-lap-tip-colliders 2) until the action is over: its jaws reopened and, unless kept, withdrawn.</summary>
        IEnumerator PlanActWorld(ProcedureAction x, bool keep, PlanStructure s, LapInstrument tool)
        {
            // A connected contact route owns its engagement: its approach is not work.
            // Every other action keeps the existing action-long engagement.
            bool connectedRoute = ContactPhase && WorldUsesConnectedContactRoute(x, s, tool);
            bool engage = tool != null && x.Verb != "look" && !connectedRoute;
            if (engage) tool.Engaged = true;
            else if (connectedRoute) tool.Engaged = false;
            ActGuardBegin(s.World, s.Name, tool);      // -surgeo-lap-act-guard 1: the tissue this action divides (left out of the burn guard)
            ShaftGuardBegin(s.World, tool);      // -surgeo-lap-shaft-guard 1: the tissue this action works on (left out of its working end's measure)
            yield return PlanActWorldBody(x, keep, s, tool);
            ActGuardEnd();
            ShaftGuardEnd();
            if (tool != null && (engage || connectedRoute)) tool.Engaged = false;
        }

        IEnumerator PlanActWorldBody(ProcedureAction x, bool keep, PlanStructure s, LapInstrument tool)
        {
            ITissue t = s.World;
            switch (x.Verb)
            {
                case "look":
                {
                    Scope(WorldPlanNow(s, x.Share, out _) + Anterior * 0.003f, x.Distance * 0.001f);
                    yield return Wait(Mathf.Max(0.5f, x.Seconds));
                    break;
                }

                case "grasp":
                {
                    if (AuthoredOn && AuthoredPoseOf(x) != null) { yield return AuthoredGrasp(x, s, tool); break; }     // -surgeo-lap-authored 1 (LapSurgeonBase.Authored.cs): the description's own port and poses
                    Vector3 c = WorldPlanNow(s, x.Share, out _);
                    Trocar port = PlanPort(tool, c, Mathf.Max(0.012f, s.Reach), PlanKeepFree(x));
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.055f, 2.2f);
                    c = WorldPlanNow(s, x.Share, out _);
                    Scope(c, 0.09f);
                    _planTool = tool;
                    if (ExposeOn) { yield return ExposeWorldGrasp(x, s, tool, port, c); break; }     // -surgeo-lap-expose: a point its port reaches clear, the grip checked
                    if (GraspVerifyOn) { yield return GraspVerifyPlainWorld(x, s, tool, port, c); break; }     // -surgeo-lap-grasp-verify 1 (LapSurgeonBase.GraspVerify.cs)
                    // the jaws open onto the tissue's surface nearest the port, then close and take its particles there
                    Vector3 toPort = (port.transform.position - c).normalized;
                    Vector3 surface = c;
                    float best = float.MaxValue;
                    for (int i = 0; i < t.PointCount; i++)
                    {
                        Vector3 p = t.PointNow(i);
                        float d = (p - c).sqrMagnitude;
                        if (d > 0.012f * 0.012f) continue;
                        float score = -Vector3.Dot(p - c, toPort);   // the most towards the port
                        if (score < best) { best = score; surface = p; }
                    }
                    yield return Jaws(tool, 1f, 0.3f);
                    yield return MoveTip(tool, port, surface + toPort * 0.004f, 1.6f);
                    yield return MoveTip(tool, port, surface - toPort * 0.001f, 0.8f);
                    yield return Jaws(tool, 0.15f, 0.3f);
                    bool held = t.Grasp(tool.Tip.position, s.GrabRadius, PlanOwner(tool), tool.Tip);
                    if (held) _worldHeld[tool] = s;
                    Debug.Log("[Surgeo] Plan (world): " + tool.name + (held ? " holds " : " could not hold ") + s.Name + " within " + (s.GrabRadius * 1000f).ToString("0.0") + " mm of its tip.");
                    yield return Wait(0.3f);
                    break;
                }

                case "clip":
                case "ligate":
                {
                    Trocar port = PlanPort(tool, WorldPlanNow(s, x.Shares[0], out _), 0.004f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.05f, 2.2f);
                    _planTool = tool;
                    bool allOn = true;
                    foreach (float share0 in x.Shares)
                    {
                        float share = share0;
                        if (ApproachOn)
                        {
                            // -surgeo-lap-approach 1 (LapSurgeonBase.Approach.cs): a clear whole-tool approach to this share before the applier moves
                            yield return ApproachSite(x, s, tool, port, share0, true);
                            if (!_apOk) { allOn = false; PlanFail(x, _apWhy); continue; }
                            share = _apShare; port = _apPort;
                        }
                        yield return WorldClip(s, share, tool, port); if (!_worldClipOn) { allOn = false; PlanFail(x, "the world took no clip at " + (share * 100f).ToString("0") + " %" + ActTakeNote() + ClipSeenTakeNote()); }
                    }
                    if (allOn) _planClosed.Add(s.Name);
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    break;
                }

                case "divide":
                {
                    ProcedureStructure known = _planInv != null ? _planInv.Structure(s.Name) : null;
                    if (known != null && known.NeedsClosure && !_planClosed.Contains(s.Name)) { PlanFail(x, "its clips or ties are not on"); break; }
                    yield return WorldDivide(x, s, tool);
                    break;
                }

                case "staple":
                {
                    yield return WorldStaple(x, s, tool);
                    break;
                }

                case "divide_sheet":
                {
                    if (!s.Lines.TryGetValue(x.Line, out Vector3[] pts) || pts.Length < 2)
                    {
                        // a seam line exists only where the sheet lies on that tissue (and has a free side beside it)
                        if (x.Line != null && x.Line.StartsWith("seam_"))
                        {
                            string other = x.Line.Substring(5);
                            if (!(s.World is WorldTissue swt) || swt.Touches == null || System.Array.IndexOf(swt.Touches, other) < 0)
                            { Debug.Log("[Surgeo] Plan (world): " + s.Name + " does not touch " + other + ", nothing to divide along '" + x.Line + "'; passed."); break; }
                            PlanFail(x, "touches " + other + " but has no seam line '" + x.Line + "' (no free side beside it)");
                            break;
                        }
                        PlanFail(x, "no line '" + x.Line + "'"); break;
                    }
                    // a narrow sheet is glued to its far organ, not pinned: dividing it is letting that glue go along the line (no blade quads)
                    string lineKind = WorldLineKind(s, x.Line);
                    if (lineKind != null) { yield return WorldDivideGlue(x, s, tool, pts, keep, lineKind); break; }
                    Trocar port = PlanPort(tool, WorldNow(s, pts[0], 0.004f), 0.003f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.06f, 2.2f);
                    bool energy = tool.Tool == LapTool.Hook || tool.Tool == LapTool.Sealer;
                    _planTool = tool;
                    WorldBaseline before = WorldBefore(t);
                    bool through = false; string numbers = "";
                    // a seam line (where the sheet lies on another tissue) is divided through or the step fails: the specimen cannot leave by tearing it
                    bool seamLine = x.Line != null && x.Line.StartsWith("seam_");
                    bool must = seamLine || PlanMustBeThrough(s.Name);
                    _worldLastNormal = Vector3.zero;
                    // the point spacing of the line, for running the first and last strokes past its ends
                    float spacing = 0f;
                    for (int k = 0; k + 1 < pts.Length; k++) spacing += (WorldNow(s, pts[k + 1], 0.004f) - WorldNow(s, pts[k], 0.004f)).magnitude;
                    spacing /= pts.Length - 1;
                    // two point spacings past the ends, but no more than 4 mm: on a long ligament that would drive the tip into the organs beside it
                    // (a seam line already runs 1.5 mm past the rim, so 2.5 mm more: 4 mm in all)
                    float ext = Mathf.Min(2f * spacing, seamLine ? 0.0025f : 0.004f);
                    for (int pass = 0; pass < 3; pass++)
                    {
                        float side = pass == 0 ? 0f : (pass == 1 ? 0.0015f : -0.0015f);
                        bool[][] sgReached = ShaftGuardOn ? new bool[pts.Length][] : null;      // -surgeo-lap-shaft-guard 1: per stroke, its start, middle and end reached by the jaws
                        // the line's points once per pass, moved along the sheet's normal onto its surface now (not along the line or
                        // across it: the overshoot past the rim stays, shared ends stay shared); strokes join the points
                        var sp = new Vector3[pts.Length]; var spOff = new float[pts.Length];
                        var passStart = new Vector3[pts.Length]; var passDir = new Vector3[pts.Length];   // for how far the sheet moves across the line during the pass
                        for (int k = 0; k < pts.Length; k++)
                        {
                            Vector3 pw = WorldNow(s, pts[k], 0.004f);
                            passStart[k] = pw;
                            Vector3 dk = WorldNow(s, pts[Mathf.Min(k + 1, pts.Length - 1)], 0.004f) - WorldNow(s, pts[Mathf.Max(k - 1, 0)], 0.004f);
                            passDir[k] = dk;
                            sp[k] = pw;
                            if (dk.sqrMagnitude < 1e-10f) continue;
                            Vector3 nk = WorldNormal(t, pw, 0.008f, dk, port.transform.position);
                            if (_worldNormalFell) { WorldNearest(t, pw, out spOff[k]); continue; }
                            sp[k] = WorldSnapAlong(t, pw, nk, pass > 0, out spOff[k]);
                        }
                        for (int k = 0; k + 1 < pts.Length; k++)
                        {
                            Vector3 p0 = sp[k], p1 = sp[k + 1];
                            float off0 = spOff[k], off1 = spOff[k + 1];
                            if ((p1 - p0).sqrMagnitude < 1e-10f) { Debug.Log("[Surgeo] Plan (world): " + s.Name + " '" + x.Line + "' stroke " + k + " has no length (duplicate line points); skipped."); continue; }
                            Vector3 n = WorldNormal(t, (p0 + p1) * 0.5f, 0.008f, p1 - p0, port.transform.position);
                            // the sheet's thickness from its points, the stroke centred in it (not when the normal is a fallback); the edge reaches thickness + 1 mm each way
                            float thick = 0.0025f, midOff = 0f;
                            if (!_worldNormalFell) { thick = WorldThickness(t, (p0 + p1) * 0.5f, n, out midOff); if (pass > 0) midOff = 0f; }   // later passes keep the face they snapped to (a fold's other leaf)
                            p0 += n * midOff; p1 += n * midOff;
                            float hd = thick + 0.001f;
                            Debug.Log("[Surgeo] Plan (world): " + s.Name + " '" + x.Line + "' pass " + (pass + 1) + " stroke " + k + ": planned ends " + (off0 * 1000f).ToString("0.0") + " and " + (off1 * 1000f).ToString("0.0") + " mm from the surface (along the normal) before the snap, thickness " + (thick * 1000f).ToString("0.0") + " mm, edge half-depth " + (hd * 1000f).ToString("0.0") + " mm.");
                            if (side != 0f) { Vector3 acr = Vector3.Cross(n, p1 - p0).normalized; p0 += acr * side; p1 += acr * side; }
                            // past the line's ends by two point spacings, along its direction there, so no rim bridge survives
                            Vector3 sd = (p1 - p0).normalized;
                            if (k == 0) p0 -= sd * ext;
                            if (k + 2 == pts.Length) p1 += sd * ext;
                            // consecutive strokes overlap by about 1 mm
                            if (k > 0) p0 -= sd * 0.0005f;
                            if (k + 2 < pts.Length) p1 += sd * 0.0005f;
                            Scope((p0 + p1) * 0.5f, 0.055f);
                            Vector3 toPort = Vector3.Dot(port.transform.position - (p0 + p1) * 0.5f, n) >= 0f ? n : -n;
                            yield return MoveTip(tool, port, p0 + toPort * 0.002f, 0.9f);
                            if (ShaftGuardOn) { yield return ShaftApproach(tool, port, p0 + toPort * 0.002f, p1 + toPort * 0.001f, s.Name + " '" + x.Line + "'"); ShaftStrokeBegin(tool, p0, (p0 + p1) * 0.5f, p1); }
                            if (energy) { tool.Active = true; if (Smoke != null) { Smoke.transform.position = tool.Tip.position; Smoke.Play(); } }
                            else yield return Jaws(tool, 1f, 0.2f);
                            // the blade's edge through the sheet's thickness (+ 1 mm each way), swept along the stroke in two quads (a 6 mm quad still crosses)
                            const int steps = 2;
                            for (int q = 0; q < steps; q++)
                            {
                                Vector3 a = Vector3.Lerp(p0, p1, (float)q / steps), b = Vector3.Lerp(p0, p1, (float)(q + 1) / steps);
                                if (q > 0) a -= sd * 0.0005f;           // the two quads overlap by about 1 mm
                                if (q + 1 < steps) b += sd * 0.0005f;
                                // animation only: the world is cut once per pass by the batch below, all quads on one readback
                                Through(tool, port, b + toPort * 0.001f, 0f);
                                if (Smoke != null && energy) Smoke.transform.position = tool.Tip.position;
                                yield return Wait(0.12f);
                            }
                            if (energy) { tool.Active = false; if (Smoke != null) Smoke.Stop(); }
                            else yield return Jaws(tool, 0f, 0.2f);
                            if (sgReached != null) sgReached[k] = ShaftStrokeEnd(s.Name + " '" + x.Line + "' stroke " + k);
                        }
                        // the strokes above were each cut where the sheet was a moment before; the sheet moves as it is cut (held, drawn
                        // taut), so the whole line goes again as ONE batch of quads in a single frame, from the points' places now: the
                        // world takes them all on one position readback and every quad lies where the sheet is, not where it was
                        {
                            float accAcross = 0f, maxAcross = 0f;
                            for (int k = 0; k < pts.Length; k++)
                            {
                                Vector3 mv = WorldNow(s, pts[k], 0.004f) - passStart[k];
                                Vector3 ld = passDir[k].sqrMagnitude > 1e-10f ? passDir[k].normalized : Vector3.zero;
                                float across = (mv - ld * Vector3.Dot(mv, ld)).magnitude;
                                accAcross += across; maxAcross = Mathf.Max(maxAcross, across);
                            }
                            var bsp = new Vector3[pts.Length];
                            for (int k = 0; k < pts.Length; k++)
                            {
                                Vector3 pw = WorldNow(s, pts[k], 0.004f);
                                Vector3 dk = WorldNow(s, pts[Mathf.Min(k + 1, pts.Length - 1)], 0.004f) - WorldNow(s, pts[Mathf.Max(k - 1, 0)], 0.004f);
                                bsp[k] = pw;
                                if (dk.sqrMagnitude < 1e-10f) continue;
                                Vector3 nk = WorldNormal(t, pw, 0.008f, dk, port.transform.position);
                                if (_worldNormalFell) continue;
                                bsp[k] = WorldSnapAlong(t, pw, nk, pass > 0, out _);
                            }
                            int nq = 0;
                            for (int k = 0; k + 1 < pts.Length; k++)
                            {
                                Vector3 p0 = bsp[k], p1 = bsp[k + 1];
                                if ((p1 - p0).sqrMagnitude < 1e-10f) continue;
                                Vector3 n = WorldNormal(t, (p0 + p1) * 0.5f, 0.008f, p1 - p0, port.transform.position);
                                float thick = 0.0025f, midOff = 0f;
                                if (!_worldNormalFell) { thick = WorldThickness(t, (p0 + p1) * 0.5f, n, out midOff); if (pass > 0) midOff = 0f; }
                                p0 += n * midOff; p1 += n * midOff;
                                float hd = thick + 0.001f;
                                if (side != 0f) { Vector3 acr = Vector3.Cross(n, p1 - p0).normalized; p0 += acr * side; p1 += acr * side; }
                                Vector3 sd = (p1 - p0).normalized;
                                if (k == 0) p0 -= sd * ext;
                                if (k + 2 == pts.Length) p1 += sd * ext;
                                if (k > 0) p0 -= sd * 0.0005f;
                                if (k + 2 < pts.Length) p1 += sd * 0.0005f;
                                for (int q = 0; q < 2; q++)
                                {
                                    Vector3 qa = Vector3.Lerp(p0, p1, q * 0.5f), qb = Vector3.Lerp(p0, p1, (q + 1) * 0.5f);
                                    if (q > 0) qa -= sd * 0.0005f;
                                    if (q < 1) qb += sd * 0.0005f;
                                    if (sgReached != null && !ShaftQuadReached(sgReached, k, q)) continue;      // -surgeo-lap-shaft-guard 1: not cut where the jaws did not go
                                    t.Cut(qa - n * hd, qa + n * hd, qb - n * hd, qb + n * hd);
                                    nq++;
                                }
                            }
                            if (nq > 0) Count(s.Name);
                            Debug.Log("[Surgeo] Plan (world): " + s.Name + " '" + x.Line + "' pass " + (pass + 1) + ": the sheet moved " + (maxAcross * 1000f).ToString("0.00") + " mm at most (" + (accAcross / pts.Length * 1000f).ToString("0.00") + " mm mean) across the line during the pass; batch of " + nq + " quads queued in one frame at step " + (DissectWorld.Instance != null ? DissectWorld.Instance.ProbeSteps : -1) + " (one readback).");
                        }
                        yield return WorldCutsApplied(t);
                        through = WorldThrough(t, before, out numbers);
                        Debug.Log("[Surgeo] Plan (world): " + s.Name + " along '" + x.Line + "', pass " + (pass + 1) + ": " + numbers + (through ? ": through." : ": not through."));
                        if (through || !must) break;
                    }
                    // -surgeo-world-divide-bridges N: still not through after its passes, the sheet is joined across the line by bridges (blocks that
                    // hold particles of both sides); the same tool strokes along them, a cut quad from each stroke's own swept segment, up to N strokes
                    int bridgeBudget = Mathf.RoundToInt(ArgN("-surgeo-world-divide-bridges"));
                    if (!through && must && bridgeBudget > 0 && s.World is WorldTissue)
                    {
                        yield return WorldDivideBridges(x, s, tool, port, pts, before, bridgeBudget);
                        through = _bridgeThrough; numbers = _bridgeNumbers;
                    }
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    if (seamLine) Debug.Log("[Surgeo] Plan (world): seam step " + s.Name + " along '" + x.Line + "': pieces before " + before.Big + " (of at least " + before.Need + " particles), after: " + numbers + (through ? ": through." : ": not through."));
                    // a sheet that must come through (flagged Through, or named in a Frees) is divided only when measured so; any
                    // other is opened once its strokes are given, and logged as opened, not as divided through
                    if (must)
                    {
                        _worldThroughSeen[s.Name] = new KeyValuePair<bool, string>(through, numbers);
                        if (through) _planDivided.Add(s.Name);
                        else PlanFail(x, "not through: " + numbers + ShaftTakeNote());
                    }
                    else Debug.Log("[Surgeo] Plan (world): " + s.Name + " opened along '" + x.Line + "' (" + numbers + "); not counted as divided through.");
                    break;
                }

                case "dissect_off":
                {
                    // read before any stroke: a tissue with no bed has no glue to let go
                    int glue0 = t.GlueLeft();
                    if (glue0 == 0)
                    {
                        // 0 is also what GlueLeft says of a world not built, not in data mode or without this organ: passed only when it is built
                        if (!t.Ready) { PlanFail(x, "cannot tell whether it has a bed: the world is not built (" + s.Name + " not ready)"); break; }
                        // a structure (or, for the main tissue, the case) that declares a Bed has one: no glue under it is a build that did not make it
                        if (t is WorldTissue declared && declared.BedSet && declared.Bed != null && declared.Bed.Length > 0 && declared.Pieces() > 0)
                        {
                            // 0 now is also what is left once the glue has been released: only a build that glued nothing is a false pass
                            if (DissectWorld.Instance == null || DissectWorld.Instance.GlueAtBuild(declared) == 0)
                            { PlanFail(x, "declared bed not glued: " + s.Name + " declares " + string.Join(", ", declared.Bed) + " but the build glued it to none of it"); break; }
                            Debug.Log("[Surgeo] Plan (world): " + s.Name + " dissect_off: its glue (" + DissectWorld.Instance.GlueAtBuild(declared) + " blocks at the build) is already released; passed.");
                            break;
                        }
                        if (t.Pieces() > 0) { Debug.Log("[Surgeo] Plan (world): " + s.Name + " dissect_off: no bed, nothing to release (no glue at all); passed."); break; }
                        if (WorldAllGone(t)) { Debug.Log("[Surgeo] Plan (world): " + s.Name + " dissect_off: it has no pieces left in the world (bagged); nothing to release; passed."); break; }
                        PlanFail(x, "cannot tell whether it has a bed: " + s.Name + " has no pieces in this world build (not live)");
                        break;
                    }
                    Trocar port = PlanPort(tool, WorldPlanNow(s, x.Share, out _), Mathf.Max(0.012f, s.Reach));
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.06f, 2.2f);
                    _planTool = tool;
                    int strokes = Mathf.Clamp(x.Strokes, 1, 40), broke = 0;
                    for (int i = 0; i < strokes; i++)
                    {
                        float t0 = Mathf.Lerp(x.Share, x.ShareTo, (float)i / strokes), t1 = Mathf.Lerp(x.Share, x.ShareTo, (float)(i + 1) / strokes);
                        Vector3 c0 = WorldPlanNow(s, t0, out Vector3 ax0), c1 = WorldPlanNow(s, t1, out Vector3 ax1);
                        // on the organ's rim on its bed's side, turned towards the port until the shaft reaches it clear
                        Vector3 bedSide = Vector3.ProjectOnPlane(D(s.BedSide), ax0).normalized;
                        float r0 = WorldRadius(t, c0, ax0, 0.008f);   // only the fallback: the stroke goes on the measured surface
                        Vector3 toPort = Vector3.ProjectOnPlane(port.transform.position - c0, ax0);
                        float turn = Vector3.SignedAngle(bedSide, toPort, ax0) >= 0f ? 1f : -1f;
                        Vector3 side = bedSide;
                        float e0 = r0 + 0.001f, e1 = e0;
                        for (int k = 0; k <= 16; k++)
                        {
                            float angle = (k % 2 == 1 ? 1f : -1f) * turn * 15f * ((k + 1) / 2);
                            side = Quaternion.AngleAxis(angle, ax0) * bedSide;
                            e0 = WorldSurface(t, c0, ax0, side, r0) + 0.001f; e1 = WorldSurface(t, c1, ax1, side, r0) + 0.001f;
                            // the world's own test (ShaftClearOfAll knows only the old soft bodies, so here it was always true): the shaft meets at most 4 mm of particle tissue
                            if (WorldShaftIn(port.transform.position, c0 + side * e0, 0.002f, tool.ShaftRadius, out _) <= 0.004f && WorldShaftIn(port.transform.position, c1 + side * e1, 0.002f, tool.ShaftRadius, out _) <= 0.004f) break;
                        }
                        Vector3 a = c0 + side * e0, b = c1 + side * e1;
                        Scope((a + b) * 0.5f - bedSide * 0.01f, 0.06f);
                        yield return MoveTip(tool, port, a, 0.8f);
                        if (ShaftGuardOn) { yield return ShaftApproach(tool, port, a, b, s.Name + " off its bed"); ShaftStrokeBegin(tool, a, (a + b) * 0.5f, b); }      // -surgeo-lap-shaft-guard 1
                        tool.Active = true;
                        if (Smoke != null) { Smoke.transform.position = a; Smoke.Play(); }
                        yield return Tween(1.4f, u =>
                        {
                            Through(tool, port, Vector3.Lerp(a, b, u), 0f);
                            if (Smoke != null) Smoke.transform.position = tool.Tip.position;
                        });
                        bool[] sgReached = ShaftGuardOn ? ShaftStrokeEnd(s.Name + " off its bed, stroke " + i) : null;
                        tool.Active = false;
                        if (Smoke != null) Smoke.Stop();
                        // the glue under the stroke lets go (at rest: the structure's line there, out to its rim and the bed)
                        Vector3 ra = W(PlanRest(s.Line, s.Share(t0), out Vector3 dr0)), rb = W(PlanRest(s.Line, s.Share(t1), out Vector3 dr1));
                        // the organ's real half-width at both stations, measured at rest (where the glue is tested), no cap
                        float hw = Mathf.Max(WorldHalfWidth(t, ra, D(dr0).normalized, r0), WorldHalfWidth(t, rb, D(dr1).normalized, r0));
                        if (ShaftGuardOn) broke += ShaftReleaseBed(t, ra, rb, hw + 0.008f, sgReached);      // -surgeo-lap-shaft-guard 1: only where the jaws went
                        else broke += t.ReleaseBed(ra, rb, hw + 0.008f);
                        Vector3 draw = -bedSide * 0.004f + D(s.StrokeDraw) * s.StrokeDraw.magnitude;
                        foreach (var kv in _worldHeld) if (kv.Value == s && kv.Key != null && kv.Key.Port != null) StartCoroutine(MoveTip(kv.Key, kv.Key.Port, kv.Key.Tip.position + draw, 0.6f));
                    }
                    int glue = t.GlueLeft();
                    bool whole = Mathf.Min(x.Share, x.ShareTo) <= 0.001f && Mathf.Max(x.Share, x.ShareTo) >= 0.999f;
                    Debug.Log("[Surgeo] Plan (world): " + s.Name + " off its bed in " + strokes + " strokes, " + broke + " joins to the organs under it let go, " + glue + " left" + (whole ? " (whole line)." : "."));
                    // measured, not assumed: nothing let go, or glue left after a pass over the whole line, is not dissected off
                    if (broke == 0) PlanFail(x, "bed not released: no join let go in " + strokes + " strokes (" + glue + " of " + glue0 + " left)" + ShaftTakeNote());
                    else if (whole && glue > 0) PlanFail(x, "bed not free: " + glue + " joins left after a pass over the whole line (" + broke + " let go)" + ShaftTakeNote());
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    break;
                }

                case "bag":
                {
                    ProcedureStructure known = _planInv != null ? _planInv.Structure(s.Name) : null;
                    bool free = true;
                    if (known != null && known.Frees != null) foreach (string f in known.Frees) if (!_planDivided.Contains(f)) { free = false; PlanFail(x, "still attached by " + f); }
                    if (!free) break;
                    // its own glue to the bed: a specimen still joined is not bagged (the world would keep it in the patient)
                    // (a stump the target names itself for, Root free, is held by its bed on purpose: it stays, so it is not counted)
                    bool hasStump = known != null && known.Frees != null && System.Array.IndexOf(known.Frees, s.Name) >= 0;
                    Vector3 stumpRest = hasStump ? W(PlanRest(s.Line, s.Share(0f), out _)) : Vector3.zero;
                    int glueLeft = t.SpecimenGlue(hasStump, stumpRest, out int specimenPieces);
                    if (specimenPieces == 0) { PlanFail(x, "no specimen: all of it is held (pinned" + (hasStump ? " or its stump" : "") + ")"); break; }
                    if (glueLeft > 0) { PlanFail(x, "still glued to its bed: " + glueLeft + " joins"); break; }
                    // a specimen that leaves by tearing its joins to tissue that stays is a false success: dry run of the bag's own marking
                    {
                        var perTissue = new List<KeyValuePair<string, int>>();
                        yield return WorldCutsApplied(t);
                        int tears = t.BagTears(perTissue, out int bagJoins);
                        const int allowed = 10;
                        if (DissectWorld.Instance != null && DissectWorld.Instance.DryCrumbPieces > 0) Debug.Log("[Surgeo] Plan (world): bag of " + s.Name + ": dry run: " + DissectWorld.Instance.DryCrumbPieces + " crumbs (pinned pieces under 50 particles joined to the specimen, " + DissectWorld.Instance.DryCrumbParticles + " particles) would be taken away with it; their joins are not counted.");
                        if (tears > 0) WorldLogStays(s);
                        // -surgeo-world-bag-ignore-divided 1: blocks the specimen shares with a tissue the plan has itself divided, and that lie
                        // within about one block of that tissue's cut (a vessel's staying stump touching the specimen's own cut piece of another
                        // vessel), are contact, not attachment: they do not count against the allowance. Blocks farther from the cut count (a
                        // stump fused to the specimen along its length is still attached). The tolerance of 10 sat one block from the count
                        // of 11 in runs F, G and I and failed the bag step on it.
                        if (Arg1("-surgeo-world-bag-ignore-divided") && tears > allowed && DissectWorld.Instance != null)
                        {
                            DissectWorld dw = DissectWorld.Instance;
                            float near = 1.25f * dw.BlockSize; int exempt = 0;
                            var note = new System.Text.StringBuilder();
                            foreach (var kv in perTissue)
                            {
                                if (!_planDivided.Contains(kv.Key) || !_worldCutRest.TryGetValue(kv.Key, out Vector3 cutAt) || !dw.LastTearAt.TryGetValue(kv.Key, out List<Vector3> at)) continue;
                                int c = 0;
                                foreach (Vector3 p in at) if ((p - cutAt).magnitude <= near) c++;
                                c = Mathf.Min(c, kv.Value);
                                exempt += c; note.Append(" ").Append(kv.Key).Append(" ").Append(c).Append(" of ").Append(kv.Value).Append(";");
                            }
                            Debug.Log("[Surgeo] Plan (world): bag of " + s.Name + ": " + exempt + " of " + tears + " blocks that would tear lie within " + (near * 1000f).ToString("0.0") + " mm of a divided tissue's cut (contact, not attachment; exempted):" + note);
                            tears -= exempt;
                        }
                        // -surgeo-world-bag-dissect-joins N (N passes at most; default off): the plan's own divisions are done (the "still attached by"
                        // check above passed) but the specimen still shares blocks with a tissue the plan divided across. The surgeon dissects it off:
                        // the case's hook, sealer or scissors goes along the shared blocks themselves (where the dry run found them, taken to where
                        // they are now, chained along the specimen's line), from the staying tissue's side, never through the specimen, and the
                        // specimen's joins let go only within the tool's reach of the tip's own swept segment (taken back to rest, as the bed's release
                        // is). A wide attachment takes more strokes. After each pass the dry run is counted again; not done when the passes run out.
                        int dissectPasses = Mathf.RoundToInt(ArgN("-surgeo-world-bag-dissect-joins"));
                        if (dissectPasses > 0 && tears > allowed && s.Line != null && s.Line.Length >= 2)
                        {
                            // the dissecting tools the case has, in the order hook, sealer, scissors; each is tried from the staying side, then from the
                            // other side, before the next (a pass that lets go nothing moves on to the next way; one that lets go some repeats its way)
                            var dTools = new List<LapInstrument>();
                            foreach (LapTool want in new[] { LapTool.Hook, LapTool.Sealer, LapTool.Scissors })
                                foreach (LapInstrument ti in Tools) if (ti != null && ti.Tool == want) { dTools.Add(ti); break; }
                            LapInstrument dis = dTools.Count > 0 ? dTools[0] : null;
                            if (dis == null) Debug.LogWarning("[Surgeo] Plan (world): bag of " + s.Name + ": no hook, sealer or scissors to dissect the specimen's joins with.");
                            else
                            {
                                float reach = 0.0035f;
                                if (dis.TipCapsule(out Vector3 cp0, out Vector3 cp1, out float cpr)) reach = Mathf.Max(0.002f, cpr);
                                Trocar dport = PlanPort(dis, WorldNow(s, s.Line[0], 0.004f), 0.003f);
                                if (dport == null) Debug.LogWarning("[Surgeo] Plan (world): bag of " + s.Name + ": no port for the dissecting tool.");
                                else
                                {
                                    yield return PlanPortIn(dport);
                                    if (dis.Port != dport) yield return InsertInto(dis, dport, 0.06f, 2.2f);
                                    _planTool = dis;
                                    int totalStrokes = 0, variant = 0;
                                    for (int pass = 1; pass <= dissectPasses && tears > allowed; pass++)
                                    {
                                        int toolIx = variant / 2; bool flip = (variant & 1) == 1;
                                        if (toolIx >= dTools.Count) break;
                                        if (dTools[toolIx] != dis)
                                        {
                                            // the next tool: the last one out, this one in by its own port
                                            dis.Engaged = false; yield return Withdraw(dis, 1.6f);
                                            dis = dTools[toolIx];
                                            if (dis.TipCapsule(out cp0, out cp1, out cpr)) reach = Mathf.Max(0.002f, cpr);
                                            dport = PlanPort(dis, WorldNow(s, s.Line[0], 0.004f), 0.003f);
                                            if (dport == null) { variant += 2; pass--; continue; }
                                            yield return PlanPortIn(dport);
                                            if (dis.Port != dport) yield return InsertInto(dis, dport, 0.06f, 2.2f);
                                            _planTool = dis;
                                        }
                                        // the shared blocks now, tissue by tissue: each staying divided tissue's torn blocks, their rest means taken to
                                        // where that tissue is now, a little out from the specimen's middle (the staying side; the other side on a flipped
                                        // pass). Each tissue's points are chained nearest neighbour; a chain breaks where the next point lies over 2 reach
                                        // away or faces the other way, so a stroke never crosses the specimen.
                                        var specNow = Vector3.zero; int specN = Mathf.Max(1, t.PointCount);
                                        for (int i = 0; i < t.PointCount; i++) specNow += t.PointNow(i);
                                        specNow /= specN;
                                        var chains = new List<List<Vector3>>(); var chainOut = new List<List<Vector3>>(); var chainOn = new List<ITissue>();
                                        var restByPt = new Dictionary<Vector3, Vector3>();
                                        foreach (var kv in perTissue)
                                        {
                                            if (!_planDivided.Contains(kv.Key)) continue;
                                            PlanStructure os = PlanFindOf(kv.Key);
                                            if (os == null || os.World == null || DissectWorld.Instance == null || !DissectWorld.Instance.LastTearAt.TryGetValue(kv.Key, out List<Vector3> rests)) continue;
                                            var pts = new List<Vector3>(); var outs = new List<Vector3>();
                                            foreach (Vector3 rm in rests)
                                            {
                                                Vector3 now = os.World.Now(rm, 0.004f);
                                                Vector3 outward = (now - specNow).sqrMagnitude > 1e-10f ? (now - specNow).normalized : Vector3.up;
                                                if (flip) outward = -outward;
                                                Vector3 pt = now + outward * 0.001f;
                                                pts.Add(pt); outs.Add(outward); restByPt[pt] = rm;
                                            }
                                            WorldChainPoints(pts, outs, reach, chains, chainOut, chainOn, os.World);
                                        }
                                        if (chains.Count == 0) break;
                                        int passBroke = 0, passSlivers = 0, passStrokes = 0, reached = 0; float missSum = 0f, missMax = 0f;
                                        yield return WorldStrokeChains(dis, dport, chains, chainOut, null, reach, (ci, si, tipA, tipB) =>
                                        {
                                            ITissue on = chainOn[ci];
                                            List<Vector3> cpt = chains[ci];
                                            Vector3 sa = cpt[si], sb = cpt.Count > 1 ? cpt[si + 1] : cpt[si];
                                            float miss = Mathf.Max((tipA - sa).magnitude, (tipB - sb).magnitude);
                                            missSum += miss; missMax = Mathf.Max(missMax, miss);
                                            // the tip's actual swept segment, taken back to rest on this chain's own tissue
                                            Vector3 ra = RestNearNow(on, tipA, out float distA), rb = RestNearNow(on, tipB, out float distB);
                                            // the radius shrinks by how far the tip lay from the tissue it was taken back onto (none when it stopped further short than that)
                                            float nearRadius = reach + 0.0015f - Mathf.Max(distA, distB);
                                            if (nearRadius > 0f) { passBroke += t.ReleaseJoins(on, new[] { ra, rb }, nearRadius, out int sv); passSlivers += sv; }
                                            // and the blocks the dry run found, by where their specimen-side particles lie: whichever tissues the two sides are (a staying
                                            // ligament can share a block with an attachment sheet that goes in the bag, which ReleaseJoins of the gland alone never finds)
                                            if (DissectWorld.Instance != null) { passBroke += nearRadius > 0f ? DissectWorld.Instance.ReleaseTearBlocksAlong(new[] { ra, rb }, nearRadius, out int svt) : (svt = 0); passSlivers += svt; }
                                            // and when the tip really got to the blocks it was sent to (within 1.5 reach at both ends: not blocked, not pushed off),
                                            // along those blocks' own rest places: the nearest surface point of a whole tissue can lie on another piece of it
                                            // The radius shrinks by the miss: the tip was `miss` off the blocks, so only joins within reach + 1.5 mm - miss of their
                                            // rest segment are within what it swept; none when the tip missed by more than that.
                                            float relRadius = reach + 0.0015f - miss;
                                            if (relRadius > 0f && restByPt.TryGetValue(sa, out Vector3 qa) && restByPt.TryGetValue(sb, out Vector3 qb))
                                            {
                                                reached++;
                                                if ((qa - qb).sqrMagnitude < 1e-10f) qb = qa + new Vector3(1e-4f, 0f, 0f);
                                                passBroke += t.ReleaseJoins(on, new[] { qa, qb }, relRadius, out int sv2); passSlivers += sv2;
                                                if (DissectWorld.Instance != null) { passBroke += DissectWorld.Instance.ReleaseTearBlocksAlong(new[] { qa, qb }, relRadius, out int svt2); passSlivers += svt2; }
                                            }
                                        });
                                        passStrokes = _strokeCount;
                                        totalStrokes += passStrokes;
                                        yield return WorldCutsApplied(t);
                                        int was = tears;
                                        perTissue.Clear();
                                        tears = t.BagTears(perTissue, out bagJoins);
                                        Debug.Log("[Surgeo] Plan (world): bag of " + s.Name + ": dissect pass " + pass + " of " + dissectPasses + " with " + dis.name + (flip ? " from the other side" : "") + ": " + passStrokes + " strokes in " + chains.Count + " chains (reach " + (reach * 1000f).ToString("0.0") + " mm; the tip came close enough to release along the blocks in " + reached + ", missed by " + (passStrokes > 0 ? missSum / passStrokes * 1000f : 0f).ToString("0.0") + " mm on average, " + (missMax * 1000f).ToString("0.0") + " mm at most), " + passBroke + " joins let go (" + passSlivers + " slivers); blocks that would tear " + was + " -> " + tears + " (joins " + bagJoins + ", allowed " + allowed + ").");
                                        if (passBroke == 0) variant++;
                                    }
                                    dis.Engaged = false;
                                    _planTool = null;
                                    yield return Withdraw(dis, 1.6f);
                                    Debug.Log("[Surgeo] Plan (world): bag of " + s.Name + ": dissected with " + totalStrokes + " strokes; blocks that would tear now " + tears + " (allowed " + allowed + ").");
                                }
                            }
                        }
                        if (tears > allowed)
                        {
                            var tb = new System.Text.StringBuilder();
                            for (int i = 0; i < perTissue.Count; i++) { if (i > 0) tb.Append(", "); tb.Append(perTissue[i].Key + " by " + perTissue[i].Value); }
                            PlanFail(x, "still joined to " + tb + " blocks (" + tears + " would tear; allowed " + allowed + "; joins " + bagJoins + ")");
                            break;
                        }
                        Debug.Log("[Surgeo] Plan (world): bag of " + s.Name + ": dry run, " + tears + " blocks would tear (allowed " + allowed + "; joins " + bagJoins + ").");
                    }
                    Trocar port = PlanPort(tool, WorldPlanNow(s, 0.5f, out _), 0.03f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    yield return WorldBag(s, tool, port);
                    {
                        var w = DissectWorld.Instance;
                        Debug.Log("[Surgeo] Plan (world): bag of " + s.Name + ": bagged now " + (w != null ? w.BaggedNow : 0) + ", pinned particles the bag met " + (w != null ? w.LastBagPinnedMet : 0) + ", glue left before " + glueLeft + ".");
                    }
                    if (_worldBagKept != null) { PlanFail(x, _worldBagKept); _worldBagKept = null; }
                    break;
                }

                case "suction":
                {
                    Vector3 p = W(PlanRest(s.Line, s.Share(x.Share), out _));
                    Trocar port = PlanPort(tool, p, 0.004f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.05f, 2.0f);
                    Scope(p, 0.07f);
                    _planTool = tool;
                    yield return MoveTip(tool, port, p, 1.6f);
                    Vector3 at = tool.Tip.position;
                    yield return Tween(2.5f, u => Through(tool, port, at + PatientLeft * 0.006f * Mathf.Sin(u * 12f) + Cranial * 0.005f * Mathf.Cos(u * 9f), 0f));
                    yield return Wait(1.0f);
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    break;
                }

                default:
                    PlanFail(x, "'" + x.Verb + "' is not done on the world's tissue yet");
                    break;
            }
        }

        /// <summary>Cuts a tube across at x.Share (the sweeps and the through-measure): through only when the world's pieces rose above the baseline.</summary>
        IEnumerator WorldDivide(ProcedureAction x, PlanStructure s, LapInstrument tool)
        {
            ITissue t = s.World;
            // the cut lies between two clips, by the planned share: plan numbers and which clips were taken, so it is asked before any instrument moves
            if (!WorldBracketed(s, s.Share(x.Share)))
            {
                Debug.LogWarning("[Surgeo] Plan (world): " + s.Name + " the cut at line share " + Pct(s.Share(x.Share)) + " % lies outside its clips; not cut.");
                PlanFail(x, "the cut would land outside the clips");
                yield break;
            }
            _worldCutRest[s.Name] = W(PlanRest(s.Line, s.Share(x.Share), out _));
            Vector3 at = WorldPlanNow(s, x.Share, out Vector3 axis);
            Trocar port = PlanPort(tool, at, 0.004f);
            if (port == null) { PlanFail(x, "no port"); yield break; }
            yield return PlanPortIn(port);
            if (ApproachOn)
            {
                // -surgeo-lap-approach 1 (LapSurgeonBase.Approach.cs): a clear whole-tool approach to the cut before the tool moves (the share stays: it lies between its clips)
                yield return ApproachSite(x, s, tool, port, x.Share, false);
                if (!_apOk) { PlanFail(x, _apWhy); yield break; }
                port = _apPort;
            }
            if (tool.Port != port) yield return InsertInto(tool, port, 0.05f, 2.0f);
            at = WorldPlanNow(s, x.Share, out axis);
            WorldAim(s, "approach", x.Share, ref at, ref axis);
            Scope(at + Anterior * 0.003f, 0.05f);
            JawsViewBegin(tool, port, at, "the cut of " + s.Name);      // -surgeo-lap-aim-jaws 1
            _planTool = tool;
            yield return Jaws(tool, 1f, 0.3f);
            yield return MoveTip(tool, port, at, 1.2f);
            // the pieces it is in before the first sweep: "through" is a rise above this, not pieces >= 2
            WorldBaseline before = WorldBefore(t);
            bool through = false; string numbers = "";
            bool actRefused = false;      // -surgeo-lap-act-guard 1: the jaws were not at the tube: no cut
            // across the tube: the blade's edge along the shaft's way through it, swept across the tube's width as the
            // jaws close; again wider while it is still in one piece
            for (int round = 0; round < 3; round++)
            {
                if (round == 0 && AimJawsOn) yield return JawsViewClose();      // -surgeo-lap-aim-jaws 1: the scope there and its line to the jaws checked
                at = WorldPlanNow(s, x.Share, out axis);
                WorldAim(s, "cut round " + (round + 1), x.Share, ref at, ref axis);
                float r = WorldRadius(t, at, axis, 0.003f);
                Vector3 v = Vector3.ProjectOnPlane(tool.Tip.position - port.transform.position, axis).normalized;
                if (v.sqrMagnitude < 0.5f) v = Vector3.ProjectOnPlane(Anterior, axis).normalized;
                Vector3 u = Vector3.Cross(axis, v).normalized;
                float half = (r + s.CutHalf) * (1f + 0.5f * round);
                int steps = Mathf.Clamp(s.CutSteps / 3, 3, 12);
                if (ActGuardOn && !ActJawsAtWorld(tool, "cut", s.Name, t, at, r)) { actRefused = true; break; }      // -surgeo-lap-act-guard 1: not cut where the jaws are not
                // what is in the jaws goes too: each sheet that touches this tube (its Touches) and has points inside the cut square
                // is cut by the same sweeps (they count as intended: the strip it left on the tube parts at the tube's own cut)
                // a sheet with CutAcross (not Narrow) is cut across its full width; every other sheet, a Narrow one too, by the square as before
                List<ITissue> alsoCut = WorldSheetsInSquare(s, at, axis, u, v, half);
                List<SheetAcross> across = WorldSheetsAcross(s, at, axis);
                // the whole square goes to the world as ONE quad when the jaws start to close: strips cut one frame apart land on
                // different planes when the tube shifts as it is partly cut (cut_rule_check.py: 0.2 mm a strip breaks a cut), so
                // the sweeps below only close the jaws
                var axialIdx = WorldAxialPoints(t, at, axis, r + 0.002f);
                float axial0 = WorldAxialMean(t, axialIdx, at, axis);
                t.Cut(at - u * half - v * half, at - u * half + v * half, at + u * half - v * half, at + u * half + v * half);
                foreach (ITissue sh in alsoCut) sh.Cut(at - u * half - v * half, at - u * half + v * half, at + u * half - v * half, at + u * half + v * half);
                foreach (SheetAcross sa in across) sa.Sheet.Cut(sa.C00, sa.C01, sa.C10, sa.C11);   // the same batch as the tube's quad
                Count(s.Name);
                for (int k = 0; k < steps; k++)
                {
                    tool.Jaw = 1f - (k + 1f) / steps;
                    yield return null;
                }
                float axial1 = WorldAxialMean(t, axialIdx, at, axis);
                Debug.Log("[Surgeo] Plan (world): " + s.Name + " cut round " + (round + 1) + ": tube moved " + ((axial1 - axial0) * 1000f).ToString("0.00") + " mm along its axis during the round (" + axialIdx.Count + " points at the cut plane); the whole " + (2000f * half).ToString("0") + " mm square sent as one quad.");
                yield return WorldCutsApplied(t);
                foreach (SheetAcross sa in across)
                    Debug.Log("[Surgeo] Plan (world): the cut of " + s.Name + " also cut " + sa.Name + " across its full width: " + (sa.Width * 1000f).ToString("0") + " mm in the tube's cut plane (" + sa.Points + " of its points there, out to the far rim + 2 mm); its pieces " + sa.Before + " before, " + sa.Sheet.Pieces() + " after" + (_worldSweepsPending ? " (sweeps pending)" : "") + ".");
                through = WorldThrough(t, before, out numbers);
                Debug.Log("[Surgeo] Plan (world): " + s.Name + " cut across at " + (x.Share * 100f).ToString("0") + " % (radius " + (r * 1000f).ToString("0.0") + " mm, one quad " + (2000f * half).ToString("0") + " mm wide): " + numbers + (through ? ": through." : ": not through."));
                if (through) break;
                yield return Jaws(tool, 1f, 0.2f);
            }
            yield return Jaws(tool, 0f, 0.3f);
            if (AimJawsOn) yield return JawsViewHold();
            yield return Withdraw(tool, 1.6f);
            JawsViewEnd();
            _planTool = null;
            // not through means not divided: the bag and the checks trust this set
            _worldThroughSeen[s.Name] = new KeyValuePair<bool, string>(through, numbers);
            if (through) _planDivided.Add(s.Name);
            else PlanFail(x, actRefused ? "not cut: " + ActLastWhy : "not through: " + numbers);
        }

        /// <summary>Indices of the tissue's points near the cut plane through at (normal axis): within 3 mm along it and radius across.</summary>
        static List<int> WorldAxialPoints(ITissue t, Vector3 at, Vector3 axis, float radius)
        {
            var idx = new List<int>();
            for (int i = 0; i < t.PointCount; i++)
            {
                Vector3 d = t.PointNow(i) - at;
                float al = Vector3.Dot(d, axis);
                if (Mathf.Abs(al) <= 0.003f && (d - axis * al).magnitude <= radius) idx.Add(i);
            }
            return idx;
        }

        /// <summary>Mean position of those points along axis from at (0 for none).</summary>
        static float WorldAxialMean(ITissue t, List<int> idx, Vector3 at, Vector3 axis)
        {
            if (idx.Count == 0) return 0f;
            float sum = 0f;
            foreach (int i in idx) sum += Vector3.Dot(t.PointNow(i) - at, axis);
            return sum / idx.Count;
        }

        /// <summary>A sheet's full-width cut at a tube's divide: its quad's corners (world) and what to log.</summary>
        sealed class SheetAcross
        {
            public ITissue Sheet; public string Name; public Vector3 C00, C01, C10, C11; public float Width; public int Points, Before;
        }

        /// <summary>
        /// Each sheet that touches tube s (its Touches names it), not Narrow, with points in the tube's cut plane (within 3 mm of the
        /// plane through at, normal axis, and 80 mm of at): one quad in that plane, from the sheet's near end of its points to its far
        /// rim + 2 mm, along the sheet's across direction (the builder's LineFrames at the line point nearest the tube, else the
        /// direction to the points' centre; signed to point outward from the tube) and over the points' spread the other way (at least 3 mm each side of the tube's axis, + 1 mm).
        /// </summary>
        List<SheetAcross> WorldSheetsAcross(PlanStructure s, Vector3 at, Vector3 axis)
        {
            var found = new List<SheetAcross>();
            Vector3 restAt = s.World.PointCount > 0 ? RestNear(s.World, at) : at;
            foreach (PlanStructure sh in _anatS.Values)
            {
                if (sh == null || sh == s || sh.World == null || !(sh.World is WorldTissue wt) || !wt.CutAcross || wt.Narrow || wt.Touches == null || System.Array.IndexOf(wt.Touches, s.Name) < 0) continue;
                var pts = new List<Vector3>(); Vector3 sum = Vector3.zero;
                for (int i = 0; i < wt.PointCount; i++)
                {
                    Vector3 q = wt.PointNow(i), d = q - at;
                    float al = Vector3.Dot(d, axis);
                    if (Mathf.Abs(al) > 0.003f || (d - al * axis).magnitude > 0.08f) continue;
                    pts.Add(q); sum += q - al * axis;
                }
                if (pts.Count == 0) continue;
                Vector3 toCentre = Vector3.ProjectOnPlane(sum / pts.Count - at, axis);
                Vector3 w = Vector3.zero; string how = "the direction to its points' centre";
                if (wt.LineFrames != null && wt.LinesFlat != null && wt.LinesFlat.Length > 0 && wt.LineFrames.Length >= 3 * wt.LinesFlat.Length)
                {
                    int best = 0; float bd = float.MaxValue;
                    for (int i = 0; i < wt.LinesFlat.Length; i++) { float d = (wt.LinesFlat[i] - restAt).sqrMagnitude; if (d < bd) { bd = d; best = i; } }
                    Vector3 acr = Vector3.ProjectOnPlane(wt.LineFrames[3 * best + 1], axis);
                    if (acr.magnitude > 0.3f) { w = acr.normalized; how = "the builder's across"; }
                }
                if (w == Vector3.zero) { if (toCentre.magnitude < 1e-4f) continue; w = toCentre.normalized; }
                else if (Vector3.Dot(w, toCentre) < 0f && toCentre.magnitude > 0.002f) w = -w;   // outward from the tube
                Vector3 p = Vector3.Cross(axis, w).normalized;
                float minA = 0f, maxA = 0f, minB = -0.003f, maxB = 0.003f;
                foreach (Vector3 q in pts)
                {
                    Vector3 d = q - at;
                    float a = Vector3.Dot(d, w), b = Vector3.Dot(d, p);
                    minA = Mathf.Min(minA, a); maxA = Mathf.Max(maxA, a); minB = Mathf.Min(minB, b); maxB = Mathf.Max(maxB, b);
                }
                float a0 = minA - 0.001f, a1 = maxA + 0.002f, b0 = minB - 0.001f, b1 = maxB + 0.001f;
                var sa = new SheetAcross
                {
                    Sheet = wt, Name = sh.Name, Width = a1 - a0, Points = pts.Count, Before = wt.Pieces(),
                    C00 = at + w * a0 + p * b0, C01 = at + w * a0 + p * b1, C10 = at + w * a1 + p * b0, C11 = at + w * a1 + p * b1,
                };
                found.Add(sa);
                Debug.Log("[Surgeo] Plan (world): the cut of " + s.Name + " also parts the sheet " + sh.Name + " across its full width (" + (sa.Width * 1000f).ToString("0") + " mm along " + how + ", " + ((b1 - b0) * 1000f).ToString("0") + " mm over; " + pts.Count + " of its points within 3 mm of the cut plane).");
            }
            return found;
        }

        /// <summary>The sheets that touch tube s (their Touches names it) and have a point inside the cut square: within the blade's 3 mm of the
        /// plane through at (normal axis) and within half along u and v. Logged.</summary>
        List<ITissue> WorldSheetsInSquare(PlanStructure s, Vector3 at, Vector3 axis, Vector3 u, Vector3 v, float half)
        {
            var found = new List<ITissue>();
            foreach (PlanStructure sh in _anatS.Values)
            {
                if (sh == null || sh == s || sh.World == null || !(sh.World is WorldTissue wt) || (wt.CutAcross && !wt.Narrow) || wt.Touches == null || System.Array.IndexOf(wt.Touches, s.Name) < 0) continue;
                int n = 0;
                for (int i = 0; i < sh.World.PointCount; i++)
                {
                    Vector3 d = sh.World.PointNow(i) - at;
                    if (Mathf.Abs(Vector3.Dot(d, axis)) <= 0.003f && Mathf.Abs(Vector3.Dot(d, u)) <= half && Mathf.Abs(Vector3.Dot(d, v)) <= half) n++;
                }
                if (n > 0) { found.Add(sh.World); Debug.Log("[Surgeo] Plan (world): the cut of " + s.Name + " also parts the sheet " + sh.Name + " (it touches it; " + n + " of its points in the square)."); }
            }
            return found;
        }

        /// <summary>
        /// A stapler (the "stapler" tool kind is reserved: no instrument is built for it yet, so the clip applier stands in): two rows of clips across the tube (3 mm either side of x.Share along it) and a division between them,
        /// one action with one tool. The tool is a stapler when the case lays one, else the clip applier's shape.
        /// </summary>
        IEnumerator WorldStaple(ProcedureAction x, PlanStructure s, LapInstrument tool)
        {
            Vector3 mid = WorldPlanNow(s, x.Share, out _);
            // share per millimetre along the tube, from a probe a hundredth of the line away (no tool needed: checked before
            // the stapler goes in, so a row off the tube's end fails with nothing left in the port)
            float probe = x.Share + 0.01f <= 1f ? 0.01f : -0.01f;
            float metres = (WorldPlanNow(s, x.Share + probe, out _) - mid).magnitude;
            float want = metres > 1e-5f ? 0.003f * Mathf.Abs(probe) / metres : 0.03f;
            float d = Mathf.Clamp(want, 0.002f, 0.2f);
            if (d != want) Debug.Log("[Surgeo] Plan (world): stapler on " + s.Name + ": row spacing clamped from " + (want * 100f).ToString("0.0") + " % to " + (d * 100f).ToString("0.0") + " % of the line (" + (metres > 1e-5f ? (d * metres / Mathf.Abs(probe) * 1000f).ToString("0.0") + " mm" : "no line length") + " not 3 mm).");
            float lo = x.Share - d, hi = x.Share + d;
            if (lo < 0f || hi > 1f) { PlanFail(x, "a row would fall off the tube's ends (rows at " + (lo * 100f).ToString("0.0") + " % and " + (hi * 100f).ToString("0.0") + " %)"); yield break; }
            Trocar port = PlanPort(tool, mid, 0.004f);
            if (port == null) { PlanFail(x, "no port"); yield break; }
            yield return PlanPortIn(port);
            if (tool.Port != port) yield return InsertInto(tool, port, 0.05f, 2.2f);
            _planTool = tool;
            float rowMm = metres > 1e-5f ? d * metres / Mathf.Abs(probe) * 1000f : 0f;
            Debug.Log("[Surgeo] Plan (world): stapler on " + s.Name + ": rows at " + (lo * 100f).ToString("0.0") + " % and " + (hi * 100f).ToString("0.0") + " %, cut at " + (x.Share * 100f).ToString("0.0") + " % (" + (metres > 1e-5f ? rowMm.ToString("0.0") + " mm either side" : "line has no length: default spacing") + ").");
            yield return WorldClip(s, lo, tool, port);
            bool lowOn = _worldClipOn;
            yield return WorldClip(s, hi, tool, port);
            if (!lowOn || !_worldClipOn) { PlanFail(x, "the world took no clip on a row"); yield return Withdraw(tool, 1.6f); _planTool = null; yield break; }
            _planClosed.Add(s.Name);
            yield return WorldDivide(x, s, tool);
        }

        bool _worldClipOn;   // the last WorldClip: did the world take the clip

        void Count(string name) { _worldCuts.TryGetValue(name, out int c); _worldCuts[name] = c + 1; }

        /// <summary>A clip across the tube at share t: the applier's jaws across it, closed, the world's squeezed group; the clip drawn follows the tissue.</summary>
        // -surgeo-world-clip-snap 1: a clip whose jaws would squeeze too few of the vessel's own particles moves along the vessel to the nearest place
        // that has enough. Enough: at least 3 and at least a quarter of what a clip across the whole tube there takes (slab thickness and
        // cross-section over the particle spacing, DissectWorld.ClipSlabCount). A quarter: whole-tube clips of the adrenal's vein took 139 to 158
        // particles (about 160 expected), the failed ones 0 and 9; a quarter (about 40) separates them, and a tube pinched by a neighbour or
        // the lining still passes. The search keeps the planned order: it stays between the midpoints to the planned neighbours on the same
        // structure (clips and the division), so clips keep their order and none crosses the cut.
        static readonly bool s_ClipSnap = ArgN("-surgeo-world-clip-snap") > 0.5f;
        // -surgeo-world-clip-recount 1 (default off): a clip is never placed on nothing. Off, a re-aim in the clip-time loop's last pass was
        // placed uncounted: clipcheck_ls cystic duct clip 5 was re-aimed "6.6 mm to 172" and its slot held 0 particles. With it:
        // - with -surgeo-world-clip-snap: snap's two passes as before, and the count is made after the LAST re-aim too. After a re-aim the
        //   count and the clip keep the reach the re-aim counted with (WorldSlabAt's): WorldRadius is the mean distance of the tube's points
        //   round a centre, so it read 3.15 mm at the first aim (the "8.3 mm gap" = 2 (r + 1 mm)) and about 1.3 mm at the re-aimed centroid,
        //   and the count there (need 184 -> 33) was not the count the re-aim reported. A short count that is already the whole tube (at
        //   least 90 % of the tissue's particles in the slab within twice the reach, and at least half the need) is kept, not re-aimed: the
        //   first re-aim there came from that radius (need 184 while the duct's whole slab held 151). Past snap's two passes only an EMPTY
        //   clip is re-aimed, up to ClipRecountAims re-aims in all. After a re-aim the positions are waited for (bounded); none, no clip.
        // - without snap: one count at clip time, no re-aim and no open pick (the plan's place stays); empty, no clip.
        // A refused clip: the world takes none and the caller's "Plan: NOT DONE" line says so.
        // Deviation: the paper has no surgical clip and no planner (its "clip" is clip space); this is the scripted surgeon's rule, not its
        // maths. The 90 %, twice the reach and half the need are this rule's own numbers.
        static readonly bool s_ClipRecount = ArgN("-surgeo-world-clip-recount") > 0.5f;
        // -surgeo-world-clip-spacing MM (default 0: off). A clip whose jaws would close within MM of a clip already on the same structure (where
        // the world took it, not its planned share) is moved along the line, away from that clip, in steps of ClipSpacingStep of the
        // structure's share, to the first place with enough particles in the jaws (WorldSlabAt) and MM from every clip on it; with none within
        // ClipSpacingSteps steps the place farthest from them among those tried is kept
        // (a refused clip left the cut unbracketed in run I9). 2.4 mm is the jaws' slab (2 x 1.2 mm): no particle in two clips. The share stored for the cut's bracket is the one it was put at.
        // Run I7 (12-03): the third cystic duct clip, planned at 72 %, closed 1.5 mm from the second (45 %) because the duct had moved; the
        // cut at 60 % went through its group (duct in 3 pieces, clip torn, a loose piece). Generic: by distance along the structure.
        static readonly float s_ClipSpacingM = ArgN("-surgeo-world-clip-spacing") / 1000f;
        const float ClipSpacingStep = 0.05f;
        const int ClipSpacingSteps = 8;
        const int ClipRecountAims = 3;
        Vector3[] _snapPos; int[] _snapOrg; float _snapShare; bool _snapHave;
        float _slabReach;      // the reach WorldSlabAt counted with last (-surgeo-world-clip-recount keeps it after a re-aim)

        /// <summary>The planned shares (structure's own 0..1) of the other clips and divisions on a structure that lie either side of share: the midpoints to them.</summary>
        void WorldClipBounds(PlanStructure s, float share, out float lo, out float hi)
        {
            float prev = -1f, next = 2f;
            foreach (ProcedureAction a in _planFlat)
            {
                if (a == null || a.Structure != s.Name) continue;
                if (a.Verb == "clip" || a.Verb == "ligate") { foreach (float c in a.Shares) { if (Mathf.Abs(c - share) < 1e-4f) continue; if (c < share) prev = Mathf.Max(prev, c); else next = Mathf.Min(next, c); } }
                else if (a.Verb == "divide") { float c = a.Share; if (Mathf.Abs(c - share) < 1e-4f) continue; if (c < share) prev = Mathf.Max(prev, c); else next = Mathf.Min(next, c); }
            }
            lo = prev < 0f ? 0f : 0.5f * (prev + share); hi = next > 1f ? 1f : 0.5f * (share + next);
        }

        /// <summary>Fresh particle positions of the world (the readback runs only while asked; it is asked now and waited for, 1.5 s at most).</summary>
        IEnumerator WorldFreshPositions()
        {
            _snapHave = false;
            DissectWorld w = DissectWorld.Instance;
            if (w == null) yield break;
            w.TryPositions(out _, out _, out int v0);
            for (float waited = 0f; waited < 1.5f; waited += 0.1f)
            {
                yield return Tween(0.1f, u => { });
                if (w.TryPositions(out Vector3[] pos, out int[] org, out int v) && v > v0 + 1) { _snapPos = pos; _snapOrg = org; _snapHave = true; yield break; }
            }
            if (w.TryPositions(out Vector3[] p2, out int[] o2, out _)) { _snapPos = p2; _snapOrg = o2; _snapHave = true; }
        }

        /// <summary>Counts the particles a clip would take at a structure share, and the across-axis move to their centroid (kept inside reach).</summary>
        bool WorldSlabAt(PlanStructure s, float local, float reachScale, out int count, out int need, out Vector3 centre, out Vector3 axis)
        {
            count = 0; need = 3; centre = Vector3.zero; axis = Vector3.right;
            DissectWorld w = DissectWorld.Instance;
            centre = WorldPlanNow(s, local, out axis);
            float radius = WorldRadius(s.World, centre, axis, 0.002f);
            float reach = radius * 1.8f * reachScale;
            _slabReach = reach;
            if (w == null || !w.ClipSlabCount(s.World, _snapPos, _snapOrg, centre, axis, 0.0012f, reach, out count, out Vector3 cen, out int expected)) return false;
            // the jaws' centre across the tube to the particles' centroid (the along part dropped: the share stays)
            if (count > 0)
            {
                Vector3 ax = axis.normalized, mv = cen - centre; mv -= Vector3.Dot(mv, ax) * ax;
                if (mv.magnitude <= reach) { centre += mv; w.ClipSlabCount(s.World, _snapPos, _snapOrg, centre, axis, 0.0012f, reach, out count, out _, out expected); }
            }
            need = Mathf.Max(3, Mathf.CeilToInt(0.25f * expected));
            return true;
        }

        /// <summary>Sets _snapShare to the share a clip planned at `share` is placed at (the same when it has enough particles or nothing better is found).</summary>
        IEnumerator WorldClipSnap(PlanStructure s, float share)
        {
            _snapShare = share;
            if (!s_ClipSnap || s.World == null || s.Line == null || s.Line.Length < 2) yield break;
            yield return WorldFreshPositions();
            if (!_snapHave) yield break;
            WorldClipBounds(s, share, out float lo, out float hi);
            // only the vessel's own particles near the span the search may take (its box plus 12 mm), scanned for every candidate: not the whole world's
            {
                Vector3 bmin = Vector3.positiveInfinity, bmax = Vector3.negativeInfinity;
                for (int k = 0; k <= 24; k++)
                {
                    Vector3 cc = WorldPlanNow(s, Mathf.Lerp(lo, hi, k / 24f), out _);
                    bmin = Vector3.Min(bmin, cc); bmax = Vector3.Max(bmax, cc);
                }
                Vector3 m = Vector3.one * 0.012f;
                if (DissectWorld.Instance != null && DissectWorld.Instance.ClipPrefilter(s.World, _snapPos, _snapOrg, bmin - m, bmax + m, out Vector3[] fp, out int[] fo)) { _snapPos = fp; _snapOrg = fo; }
            }
            if (!WorldSlabAt(s, share, 1f, out int count, out int need, out _, out _)) yield break;
            if (count >= need) { Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip snap at " + Pct(s.Share(share)) + " %: " + count + " particles in the jaws (need " + need + "); kept."); yield break; }
            float lineLen = Mathf.Max(1e-4f, Length(s.Line)), span = Mathf.Max(1e-3f, Mathf.Abs(s.To - s.From));
            float step = Mathf.Clamp(0.0006f / (lineLen * span), 1e-4f, 0.02f);      // 0.6 mm along the line
            for (int k = 1; k * step <= 1f; k++)
            {
                bool any = false;
                for (int dir = -1; dir <= 1; dir += 2)
                {
                    float c = share + dir * k * step;
                    if (c < lo || c > hi) continue;
                    any = true;
                    if (WorldSlabAt(s, c, 1f, out int n2, out int need2, out _, out _) && n2 >= need2)
                    {
                        _snapShare = c;
                        Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip snap: planned " + Pct(s.Share(share)) + " % has " + count + " particles (need " + need + "); moved to " + Pct(s.Share(c)) + " % with " + n2 + " (need " + need2 + "), " + (k * step * lineLen * span * 1000f).ToString("0.0") + " mm along, allowed " + Pct(s.Share(lo)) + " to " + Pct(s.Share(hi)) + " %.");
                        yield break;
                    }
                }
                if (!any) break;
            }
            Debug.LogWarning("[Surgeo] Plan (world): " + s.Name + " clip snap: planned " + Pct(s.Share(share)) + " % has " + count + " particles (need " + need + ") and none is better inside " + Pct(s.Share(lo)) + " to " + Pct(s.Share(hi)) + " %; placed as planned.");
        }

        IEnumerator WorldClip(PlanStructure s, float share, LapInstrument applier, Trocar port)
        {
            ITissue t = s.World;
            yield return WorldClipSnap(s, share);
            share = _snapShare;
            Vector3 centre = WorldPlanNow(s, share, out Vector3 axis);
            WorldAim(s, "clip (first aim)", share, ref centre, ref axis);
            float radius = WorldRadius(t, centre, axis, 0.002f);
            Vector3 shaft = (centre - port.transform.position).normalized;
            Vector3 squeeze = Vector3.Cross(shaft, axis);
            if (squeeze.sqrMagnitude < 1e-6f) squeeze = Vector3.ProjectOnPlane(Anterior, axis);
            squeeze.Normalize();
            Transform model = PlanClipModel;
            bool clip = applier.Tool == LapTool.ClipApplier && model != null;
            Scope(centre + Anterior * 0.003f, 0.07f);
            JawsViewBegin(applier, port, centre, "the " + (applier.Tool == LapTool.ClipApplier ? "clip" : "tie") + " on " + s.Name);      // -surgeo-lap-aim-jaws 1
            if (clip) model.gameObject.SetActive(true);
            yield return Jaws(applier, 1f, 0.3f);
            yield return MoveTipOriented(applier, port, centre - shaft * 0.006f, squeeze, 3.0f);
            centre = WorldPlanNow(s, share, out axis);
            WorldAim(s, "clip (placing)", share, ref centre, ref axis);
            if (s_ClipSnap && _snapHave && DissectWorld.Instance != null)
            {
                yield return WorldFreshPositions();      // the jaws took seconds to come in: the particles' places now
                // the jaws' centre across the tube to the centroid of the vessel's own particles in the slab (the along part dropped)
                float rr = WorldRadius(t, centre, axis, 0.002f) * 1.8f;
                if (DissectWorld.Instance.ClipSlabCount(t, _snapPos, _snapOrg, centre, axis, 0.0012f, rr, out int pc, out Vector3 pcen, out _) && pc > 0)
                {
                    Vector3 ax = axis.normalized, mv = pcen - centre; mv -= Vector3.Dot(mv, ax) * ax;
                    if (mv.magnitude <= rr) { centre += mv; Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip snap: jaw centre moved " + (mv.magnitude * 1000f).ToString("0.0") + " mm across to the centroid of " + pc + " particles."); }
                }
            }
            squeeze = Vector3.Cross(shaft, axis);
            if (squeeze.sqrMagnitude < 1e-6f) squeeze = Vector3.ProjectOnPlane(Anterior, axis);
            squeeze.Normalize();
            radius = WorldRadius(t, centre, axis, 0.002f);
            yield return MoveTipOriented(applier, port, centre + shaft * ClipTipPast(applier, s), squeeze, 1.6f);
            if (AimJawsOn) yield return JawsViewClose();      // -surgeo-lap-aim-jaws 1: the jaws at the vessel: the scope there and its line to them checked (before the count and the clip)
            float openGap = 0f, openLen = 0f;      // set when this clip gathers from its open jaws (-surgeo-world-clip-open-pick, a fallback only)
            int aimCount = -1; bool unread = false;      // -surgeo-world-clip-recount: what the jaws hold at the aim they close at (-1: not counted); no positions after a re-aim
            if (s_ClipSnap && DissectWorld.Instance != null)
            {
                // The vessel can move while the jaws come in (the held gland, the tilt: the slab is 2.4 mm thick), and the GPU takes the particles
                // in the slab at the next step. So once more, with the particles' places now: the count ClipPick will find (its own rule, which
                // ClipSlabCount follows); if it is short the clip is aimed again at the planned fraction as the vessel lies now. Runs F to paper4
                // (adrenal): clips counted 81 and 294 at the snap took 0 and 20.
                int tries = s_ClipRecount ? ClipRecountAims + 1 : 2;
                for (int fix = 0; fix < tries; fix++)
                {
                    openGap = 0f; openLen = 0f; aimCount = -1;
                    yield return WorldFreshPositions();
                    for (int wait = 0; s_ClipRecount && fix > 0 && !_snapHave && wait < 3; wait++) yield return WorldFreshPositions();      // after a re-aim: never uncounted
                    if (!_snapHave) { unread = s_ClipRecount && fix > 0; break; }
                    if (!DissectWorld.Instance.ClipSlabCount(t, _snapPos, _snapOrg, centre, axis, 0.0012f, radius * 1.8f, out int vc, out _, out int vexp)) { unread = s_ClipRecount && fix > 0; break; }
                    aimCount = vc;
                    int vneed = Mathf.Max(3, Mathf.CeilToInt(0.25f * vexp));
                    if (vc < vneed && DissectWorld.ClipOpenOn)
                    {
                        // The closed slab is short (the vessel moved while the jaws came in): this clip, and only this one, gathers what lies between its open
                        // jaws as they close. The open gap follows the vessel: 2 radii + 2 mm, never more than the jaws open.
                        float gapHalf = Mathf.Min(radius + 0.001f, DissectWorld.ClipOpenGapHalf), lenHalf = DissectWorld.ClipOpenLenHalf;
                        int openN = DissectWorld.Instance.ClipOpenCount(t, _snapPos, _snapOrg, centre, axis, squeeze, 0.0012f, radius * 1.8f, gapHalf, lenHalf);
                        if (openN >= vneed)
                        {
                            Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip open pick FALLBACK: the closed slab has " + vc + " particles (need " + vneed + "), the open span (" + (gapHalf * 2e3f).ToString("0.0") + " mm gap, " + (lenHalf * 2e3f).ToString("0.0") + " mm long) " + openN + ".");
                            openGap = gapHalf; openLen = lenHalf; aimCount = openN; break;
                        }
                        Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip open pick: the open span (" + (gapHalf * 2e3f).ToString("0.0") + " mm gap) has " + openN + " (need " + vneed + "), the closed slab " + vc + "; not enough either.");
                    }
                    if (vc >= vneed) { Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip snap at clip time: " + vc + " particles in the jaws (need " + vneed + (fix > 0 ? ", after re-aiming" : "") + ")."); break; }
                    if (s_ClipRecount && vc > 0 && 2 * vc >= vneed && DissectWorld.Instance.ClipSlabCount(t, _snapPos, _snapOrg, centre, axis, 0.0012f, radius * 3.6f, out int wide, out _, out _) && vc >= 0.9f * wide)
                    { Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip recount: " + vc + " particles in the jaws (need " + vneed + "), " + wide + " of the tissue within twice the reach: the whole tube is in the jaws; kept."); break; }
                    if (s_ClipRecount && (fix == tries - 1 || (fix >= 2 && vc > 0)))
                    {
                        // the count after the last re-aim (above); past snap's two passes only an empty clip is re-aimed
                        if (vc > 0) Debug.LogWarning("[Surgeo] Plan (world): " + s.Name + " clip recount: only " + vc + " particles in the jaws (need " + vneed + ") after " + fix + " re-aims; placed as aimed.");
                        break;
                    }
                    if (!WorldSlabAt(s, share, 1f, out int rc, out int rneed, out Vector3 c2, out Vector3 a2) || rc < rneed)
                    { Debug.LogWarning("[Surgeo] Plan (world): " + s.Name + " clip snap at clip time: only " + vc + " particles in the jaws (need " + vneed + ") and " + (rc > 0 ? rc + " when re-aimed" : "none when re-aimed") + (s_ClipRecount && vc == 0 ? "; not placed (-surgeo-world-clip-recount)." : "; placed as aimed.")); break; }
                    Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip snap at clip time: the vessel moved while the jaws came in (" + vc + " particles, need " + vneed + "); re-aimed " + ((c2 - centre).magnitude * 1000f).ToString("0.0") + " mm to " + rc + (s_ClipRecount ? " (reach " + (_slabReach * 1e3f).ToString("0.0") + " mm, kept for the count and the clip)" : "") + ".");
                    centre = c2; axis = a2;
                    squeeze = Vector3.Cross(shaft, axis);
                    if (squeeze.sqrMagnitude < 1e-6f) squeeze = Vector3.ProjectOnPlane(Anterior, axis);
                    squeeze.Normalize();
                    radius = s_ClipRecount ? _slabReach / 1.8f : WorldRadius(t, centre, axis, 0.002f);
                    yield return MoveTipOriented(applier, port, centre + shaft * ClipTipPast(applier, s), squeeze, 0.8f);
                }
            }
            else if (s_ClipRecount && DissectWorld.Instance != null)
            {
                // -surgeo-world-clip-recount without -surgeo-world-clip-snap: one count at clip time, no re-aim, no open pick (the plan's place stays)
                yield return WorldFreshPositions();
                if (_snapHave && DissectWorld.Instance.ClipSlabCount(t, _snapPos, _snapOrg, centre, axis, 0.0012f, radius * 1.8f, out int oc, out _, out _)) aimCount = oc;
            }
            if (s_ClipRecount && (aimCount == 0 || unread))
            {
                // -surgeo-world-clip-recount: never a clip on nothing. The world takes none; the caller's PlanFail writes the "Plan: NOT DONE" line.
                Debug.LogWarning("[Surgeo] Plan (world): " + s.Name + " clip recount: " + (unread ? "no particle positions after the re-aim (waited)" : "0 particles in the jaws") + " at " + Pct(s.Share(share)) + " % after the last aim; NOT placed (the world takes no clip).");
                _worldClipOn = false;
                yield return Jaws(applier, 0.6f, 0.25f);
                yield return MoveTip(applier, port, centre - shaft * 0.015f, 1.6f);
                JawsViewEnd();
                yield break;
            }
            if (s_ClipSpacingM > 0f && _worldClipCentres.TryGetValue(s.Name, out List<Vector3> haveC) && haveC.Count > 0 &&
                NearestClip(haveC, centre, out int nearI) < s_ClipSpacingM)
            {
                // -surgeo-world-clip-spacing: too near a clip already on this structure; along the line away from it. With no place MM from
                // every clip, the place farthest from them among those tried (the aimed one included) is kept: a clip refused leaves the cut
                // unbracketed and the specimen attached (run I9, 12-03: 2.4 mm against 2.5, refused; the bag step was NOT DONE).
                float was = NearestClip(haveC, centre, out _);
                float dir = Mathf.Sign(s.Share(share) - _worldClipShares[s.Name][nearI]);
                if (dir == 0f) dir = 1f;
                bool found = false;
                float bestD = was, bestSh = share; Vector3 bestC = centre, bestA = axis;
                for (int k = 1; k <= ClipSpacingSteps && !found; k++)
                {
                    float sh = share + dir * ClipSpacingStep * k;
                    if (sh < 0.02f || sh > 0.98f) break;
                    yield return WorldFreshPositions();
                    if (!WorldSlabAt(s, sh, 1f, out int sc, out int sneed, out Vector3 c2, out Vector3 a2) || sc < sneed) continue;
                    float d2 = NearestClip(haveC, c2, out _);
                    if (d2 > bestD) { bestD = d2; bestSh = sh; bestC = c2; bestA = a2; }
                    if (d2 >= s_ClipSpacingM) found = true;
                }
                bool moved = bestSh != share;
                Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip spacing: " + (was * 1000f).ToString("0.0") + " mm from a clip already on it (under " +
                          (s_ClipSpacingM * 1000f).ToString("0.0") + " mm); " + (found ? "moved" : moved ? "no place that far within " + ClipSpacingSteps + " steps, the farthest kept: moved" : "no farther place within " + ClipSpacingSteps + " steps: kept") +
                          " from " + Pct(s.Share(share)) + " % to " + Pct(s.Share(bestSh)) + " % (" + (bestD * 1000f).ToString("0.0") + " mm from the nearest clip).");
                share = bestSh; centre = bestC; axis = bestA;
                squeeze = Vector3.Cross(shaft, axis);
                if (squeeze.sqrMagnitude < 1e-6f) squeeze = Vector3.ProjectOnPlane(Anterior, axis);
                squeeze.Normalize();
                radius = s_ClipRecount ? _slabReach / 1.8f : WorldRadius(t, centre, axis, 0.002f);
                yield return MoveTipOriented(applier, port, centre + shaft * ClipTipPast(applier, s), squeeze, 1.2f);
            }
            if (ActGuardOn && !ActJawsAtWorld(applier, applier.Tool == LapTool.ClipApplier ? "clip" : "tie", s.Name, t, centre, radius))
            {
                // -surgeo-lap-act-guard 1: the jaws are not at the structure (they stopped short of it): no clip where they are; they back off
                // from where they are, and the caller's PlanFail writes the "Plan: NOT DONE" line (the plan goes on)
                _worldClipOn = false;
                yield return Jaws(applier, 0.6f, 0.25f);
                Vector3 jawsAt = applier.Tip.position;
                yield return MoveTip(applier, port, jawsAt - (jawsAt - port.transform.position).normalized * 0.015f, 1.6f);
                JawsViewEnd();
                yield break;
            }
            if (ClipSeenOn)
            {
                // -surgeo-lap-clip-seen 1 (LapSurgeonBase.Approach.cs): closed only when the scope sees the jaws and the place; else they back off
                yield return ClipSeenGate(applier, centre, t, "the " + (applier.Tool == LapTool.ClipApplier ? "clip" : "tie") + " on " + s.Name + " at " + (share * 100f).ToString("0") + " %");
                if (!_clipSeen)
                {
                    _worldClipOn = false;
                    yield return Jaws(applier, 0.6f, 0.25f);
                    Vector3 jawsAt = applier.Tip.position;
                    yield return MoveTip(applier, port, jawsAt - (jawsAt - port.transform.position).normalized * 0.015f, 1.6f);
                    JawsViewEnd();
                    yield break;
                }
            }
            if (openGap > 0f && DissectWorld.Instance != null) DissectWorld.Instance.ClipOpenNext(openGap, openLen);
            bool on = t.Clip(centre, axis, squeeze, 0.0012f, radius * 1.8f);
            _worldClipOn = on;
            if (s.Line != null && s.Line.Length >= 2)
            {
                // which end of the line the clip lies nearer, by its rest place (a clip landing at the other end of the line than its share says is a mirrored line)
                float dStart = (centre - W(s.Line[0])).magnitude, dEnd = (centre - W(s.Line[s.Line.Length - 1])).magnitude;
                Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip at line share " + Pct(s.Share(share)) + " % (planned " + (share * 100f).ToString("0") + " %) at (" + centre.x.ToString("0.0000") + ", " + centre.y.ToString("0.0000") + ", " + centre.z.ToString("0.0000") + "), nearer the line's " + (dStart <= dEnd ? "start" : "end") + " (" + (dStart * 1e3f).ToString("0.0") + " mm from the start, " + (dEnd * 1e3f).ToString("0.0") + " mm from the end).");
            }
            if (on)
            {
                // where along the whole line the world took it: the cut must lie between two such places
                float cs = s.Share(share);   // the planned share, not a re-projected one
                if (cs >= 0f)
                {
                    if (!_worldClipShares.TryGetValue(s.Name, out List<float> cl)) _worldClipShares[s.Name] = cl = new List<float>();
                    cl.Add(cs);
                    if (!_worldClipCentres.TryGetValue(s.Name, out List<Vector3> cc)) _worldClipCentres[s.Name] = cc = new List<Vector3>();
                    while (cc.Count < cl.Count - 1) cc.Add(new Vector3(float.MaxValue, float.MaxValue, float.MaxValue));      // keep the lists parallel
                    cc.Add(centre);
                    Debug.Log("[Surgeo] Plan (world): " + s.Name + " clip stored at line share " + Pct(cs) + " % (" + cl.Count + " on it).");
                }
            }
            Transform placed = null;
            if (clip)
            {
                placed = Instantiate(model.gameObject, model.position, model.rotation).transform;
                placed.name = "Clip on " + s.Name + " " + (_worldClips.Count + 1);
                model.gameObject.SetActive(false);
                var follow = placed.gameObject.AddComponent<WorldClipFollow>();
                follow.Tissue = t; follow.Rest = t.PointCount > 0 ? RestNear(t, centre) : centre; follow.Radius = Mathf.Max(0.003f, radius * 1.5f);
                follow.UseGroup = on; follow.ClipSlot = on && DissectWorld.Instance != null ? DissectWorld.Instance.LastClipSlot : -1; follow.GroupCentre = centre; follow.GroupAxis = axis; follow.GroupSqueeze = squeeze; follow.GroupHalf = 0.0012f; follow.GroupReach = radius * 1.8f;
                _worldClips.Add(placed);
                if (DissectWorld.SelfCheck && DissectWorld.Instance != null) DissectWorld.Instance.SelfCheckClipPlaced(placed);
            }
            yield return Tween(0.5f, u => applier.Jaw = 1f - u);
            Debug.Log("[Surgeo] Plan (world): " + (applier.Tool == LapTool.ClipApplier ? "clip" : "tie") + " on " + s.Name + " at " + (share * 100f).ToString("0") + " % (radius " + (radius * 1000f).ToString("0.0") + " mm" + (on ? ")" : "; the world took no clip)") + ".");
            if (AimJawsOn) yield return JawsViewHold();
            yield return Jaws(applier, 0.6f, 0.25f);
            yield return MoveTip(applier, port, centre - shaft * 0.015f, 1.6f);
            JawsViewEnd();
            if (LapDirector.ClipView2 && on && Director != null)
            {
                // -surgeo-scope-clip-view 2: the eye taken from where the clip, seen from the cap round it, has a clear line (no shaft, no tissue between);
                // the applier drawn back out of the frustum; then the picture
                var corners = new List<Vector3>();
                Vector3 pivotAt = centre;
                if (placed != null)
                {
                    pivotAt = placed.position;
                    foreach (Renderer rr in placed.GetComponentsInChildren<Renderer>())
                    {
                        Bounds bb = rr.bounds;
                        for (int ci = 0; ci < 8; ci++) corners.Add(bb.center + Vector3.Scale(bb.extents, new Vector3((ci & 1) != 0 ? 1f : -1f, (ci & 2) != 0 ? 1f : -1f, (ci & 4) != 0 ? 1f : -1f)));
                    }
                }
                bool found = Director.ClipViewPose(pivotAt, corners.ToArray(), applier, out Vector3 eyeAt, out Vector3 tipBack, out string viewInfo);
                Debug.Log("[Surgeo] Scope clip view (" + s.Name + " clip " + _worldClips.Count + "): " + viewInfo + ".");
                if (found)
                {
                    yield return MoveTip(applier, port, tipBack, 1.4f);
                    Director.ForceLens(eyeAt);
                    Scope(pivotAt, 0.04f);
                    yield return Wait(2.4f);      // the scope turns and slides at a limited speed
                    Moment("clipview_" + s.Name.Replace(' ', '_') + "_" + _worldClips.Count);
                    Director.ClearForcedLens();
                }
                else
                {
                    yield return MoveTip(applier, port, centre - shaft * 0.06f, 1.4f);
                    Scope(centre + Anterior * 0.003f, 0.05f);
                    yield return Wait(0.6f);
                    Moment("clipview_" + s.Name.Replace(' ', '_') + "_" + _worldClips.Count);
                }
            }
            else if (LapDirector.ClearView && on)
            {
                // -surgeo-scope-clear-view 1: the applier drawn well back, the scope aimed at the clip (the pose search keeps its shaft out of the line), and a picture of it
                yield return MoveTip(applier, port, centre - shaft * 0.06f, 1.4f);
                Scope(centre + Anterior * 0.003f, 0.05f);
                yield return Wait(0.6f);
                Moment("clipview_" + s.Name.Replace(' ', '_') + "_" + _worldClips.Count);
            }
            if (clip) model.gameObject.SetActive(true);
        }

        /// <summary>The rest place (world) of the tissue's surface point now nearest a point.</summary>
        static Vector3 RestNear(ITissue t, Vector3 now)
        {
            int best = 0; float bd = float.MaxValue;
            for (int i = 0; i < t.PointCount; i++) { float d = (t.PointNow(i) - now).sqrMagnitude; if (d < bd) { bd = d; best = i; } }
            return t.RestPoint(best) + (now - t.PointNow(best));
        }

        /// <summary>
        /// The specimen into the bag and out through the port: the pouch opens in the gas by it, the grasper holding the
        /// structure carries it in and lets go, the world bags it with what is still joined to it (BagTissue) and the pouch
        /// holds that; the pouch closes and comes out; the specimen is taken out of the world.
        /// </summary>
        IEnumerator WorldBag(PlanStructure s, LapInstrument bag, Trocar port)
        {
            ITissue t = s.World;
            Transform pouch = PlanBagPouch;
            if (bag == null || port == null || pouch == null) { Debug.LogWarning("[Surgeo] Plan (world): no bag or pouch; " + s.Name + " is not bagged."); _worldBagKept = "no bag or pouch: " + s.Name + " not bagged"; yield break; }
            if (_worldBagOwner == 0) _worldBagOwner = GrabOwnerIds.Next();
            LapInstrument holder = null;
            foreach (var kv in _worldHeld) if (kv.Value == s && kv.Key != null && kv.Key.Port != null) { holder = kv.Key; break; }
            Trocar holderPort = holder != null ? holder.Port : null;
            yield return InsertInto(bag, port, 0.07f, 2.2f);
            const float bagScale = 0.6f;
            yield return ShowGrowing(pouch, 0.8f, 0.12f, bagScale);
            Vector3 mouth0 = WorldPlanNow(s, 0.5f, out _) + Anterior * 0.02f, mouth = mouth0;
            Scope(mouth0, 0.10f);
            int lifted = 0;
            for (; lifted <= 6; lifted++)
            {
                mouth = mouth0 + Anterior * (0.01f * lifted);
                if (PouchInGas(port, mouth, bagScale, 0.05f)) break;
            }
            yield return MoveTip(bag, port, mouth, 1.8f);
            if (holder != null && holderPort != null)
            {
                Vector3 into = BagPoint(pouch, 0f);
                yield return MoveTip(holder, holderPort, into, 2.4f);
            }
            int n = t.Bag(_worldBagOwner, pouch);
            yield return Wait(0.3f);
            if (holder != null && holderPort != null)
            {
                yield return Jaws(holder, 1f, 0.3f);
                WorldLetGo(holder);
                LetGo(PlanOwner(holder));
                Vector3 pivot = holderPort.transform.position;
                yield return MoveTip(holder, holderPort, holder.Tip.position - (holder.Tip.position - pivot).normalized * 0.03f, 1.0f);
            }
            // what is in the bag now (the world keeps a piece still held by a pin or the bed's glue in the patient, A2)
            int now = DissectWorld.Instance != null ? DissectWorld.Instance.BaggedNow : n;
            Debug.Log("[Surgeo] Plan (world): " + now + " particles of " + s.Name + " and what is joined to it in the bag (" + n + " marked, " + (n - now) + " kept in the patient as still held)" + (lifted > 6 ? " (its pouch still meets the organs)" : "") + ".");
            if (now <= 0) _worldBagKept = "the specimen is still held (by a pin or the bed's glue): " + n + " particles marked, none bagged";
            // the pouch closes over it and the specimen is taken out of the world then (held rigidly, a spleen would stand
            // out of the closed pouch and be drawn through the wall)
            Vector3 s0 = pouch.localScale;
            yield return Tween(0.8f, u => pouch.localScale = s0 * Mathf.Lerp(1f, 0.45f, u));
            if (now > 0) t.TakeOut();
            yield return Withdraw(bag, 2.4f);
        }

        // ------------------------------------------------------------------ why a port was not found (diagnosis only)

        /// <summary>The port's line to a place, in words: the organ that blocks it (mm of particle tissue on the shaft), the entry angle against the siting's limit, the reach.</summary>
        string PlanPortLine(Trocar p, Vector3 place, float spare, float shaftRadius)
        {
            Vector3 pivot = p.transform.position, to = place - pivot;
            float reach = to.magnitude;
            float entry = Vector3.Angle(p.transform.forward, to);
            string blocked;
            PointOccupancy occ = WorldTools && Director != null ? Director.World : null;
            if (occ == null || DissectWorld.Instance == null) blocked = "blocker unknown (the world's tissue is not built)";
            else
            {
                float mm = WorldShaftIn(pivot, place, spare, shaftRadius, out string organ) * 1000f;
                blocked = mm > 0.5f ? "blocked by " + (string.IsNullOrEmpty(organ) ? "tissue" : organ) + " for " + mm.ToString("0") + " mm" : "clear of tissue";
            }
            return blocked + ", entry " + entry.ToString("0") + " deg from the port's axis (the siting's limit 50), reach " + (reach * 1000f).ToString("0") + " mm";
        }

        /// <summary>No port was found for a tool at a place: every working port's reason, in full (diagnosis only; PlanPort's choice is unchanged).</summary>
        void PlanNoPortReport(LapInstrument tool, Vector3 place, float spare)
        {
            var sb = new System.Text.StringBuilder();
            foreach (Trocar p in WorkingPorts)
            {
                if (p == null) continue;
                string occupant = "free";
                foreach (LapInstrument i in Tools) if (i != null && i != tool && i.Port == p) { occupant = "occupied by " + i.name + (HoldsAnything(i) ? " (holding tissue)" : " (not holding)"); break; }
                bool fits = PlanFits(tool, p);
                float reach = Vector3.Distance(p.transform.position, place), limit = tool.TipDistance - 0.02f;
                sb.Append("\n  ").Append(p.Label).Append(": ").Append(occupant).Append("; ")
                  .Append(fits ? "fits" : "too narrow (cannula " + (p.Diameter * 1000f).ToString("0.0") + " mm, shaft " + (2f * tool.ShaftRadius * 1000f).ToString("0.0") + " mm)").Append("; ")
                  .Append(reach > limit ? "TOO FAR (" + (reach * 1000f).ToString("0") + " mm, the tool reaches " + (limit * 1000f).ToString("0") + ")" : "in reach (limit " + (limit * 1000f).ToString("0") + " mm)").Append("; ")
                  .Append(PlanPortLine(p, place, spare, tool.ShaftRadius)).Append(".");
            }
            Debug.LogWarning("[Surgeo] Plan: NO PORT for " + tool.name + " at (" + place.x.ToString("0.000") + ", " + place.y.ToString("0.000") + ", " + place.z.ToString("0.000") + "), spare " + (spare * 1000f).ToString("0") + " mm; each working port:" + sb);
        }

        /// <summary>
        /// Once at the start of the plan (the ports are sited by the builder, -surgeo-data-auto-ports, against the case's structures):
        /// each working port's line to each structure of the plan, as the plan sees it now. The builder's own line per port (its cost
        /// and 'why') is in the scene build log, "port '...' put at".
        /// </summary>
        void PlanPortsAtStart()
        {
            if (_planInv == null) return;
            var sb = new System.Text.StringBuilder();
            var centres = new List<KeyValuePair<string, Vector3>>();
            foreach (ProcedureStructure st in _planInv.Structures)
            {
                PlanStructure ps = PlanFindOf(st.Name);
                if (ps != null) centres.Add(new KeyValuePair<string, Vector3>(st.Name, PlanNow(ps, 0.5f, out _)));
            }
            foreach (Trocar p in WorkingPorts)
            {
                if (p == null) continue;
                sb.Append("\n  ").Append(p.Label).Append(" (").Append((p.Diameter * 1000f).ToString("0")).Append(" mm) at (").Append(p.transform.position.x.ToString("0.000")).Append(", ").Append(p.transform.position.y.ToString("0.000")).Append(", ").Append(p.transform.position.z.ToString("0.000")).Append("):");
                foreach (var kv in centres) sb.Append(" ").Append(kv.Key).Append(" ").Append(PlanPortLine(p, kv.Value, 0.004f, 0.0025f)).Append(";");
            }
            Debug.Log("[Surgeo] Plan: working ports' lines to the plan's structures at the start (shaft radius 2.5 mm, last 4 mm not counted):" + sb);
        }
    }

    /// <summary>A clip drawn on tissue the world holds: it goes where the tissue round its place goes.</summary>
    public sealed class WorldClipFollow : MonoBehaviour
    {
        public ITissue Tissue;
        public Vector3 Rest;
        public float Radius = 0.003f;
        Vector3 _offset; bool _set;
        // -surgeo-world-clip-follow-group 1: the clip goes with the surface points it squeezes (the world's slab rule), not with every
        // point within Radius of its place (which, after a cut, takes in both stumps and the points gone)
        static readonly bool s_Group = float.TryParse(SurgeoCommandLine.RawValue("-surgeo-world-clip-follow-group"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sg) && sg > 0.5f;
        public bool UseGroup;                                  // set by the plan with the clip's jaws (centre, axis, squeeze, half width, reach)
        public Vector3 GroupCentre, GroupAxis, GroupSqueeze; public float GroupHalf, GroupReach;
        int[] _group; Vector3[] _from; Vector3 _place; bool _grouped, _groupFailed, _lost;
        // the clip's own squeezed particles (the world's ClipPick group): their centroid and best-fit turn (the fit of ClipMatch, Mueller's
        // iteration from the last turn) carry the clip's pose from the pose it was placed with. Until they are read back the clip stays put
        // (nothing has moved yet); with none after a few seconds the mesh slab group above is used.
        public int ClipSlot = -1;
        int _ownN; Vector3[] _ownRest; Vector3 _ownCen, _ownPos; Quaternion _ownRot, _ownQ = Quaternion.identity; float _ownWaitFrom = -1f; bool _ownGaveUp, _ownLogged;

        // The places come from the world's ClipGather (every step, a few dozen particles, read back without stalling), so the clip moves
        // as the tissue does, not at the whole-position readback's every 10 steps.
        bool FollowOwn()
        {
            DissectWorld w = DissectWorld.Instance;
            if (ClipSlot < 0 || _ownGaveUp || w == null) return false;
            if (_ownWaitFrom < 0f) _ownWaitFrom = DissectWorld.ReadbackWait ? Time.time : Time.unscaledTime;      // -surgeo-world-readback-wait: game time
            if (!w.ClipPositionsTry(ClipSlot, out Vector3[] pts))
            {
                if ((DissectWorld.ReadbackWait ? Time.time : Time.unscaledTime) - _ownWaitFrom > 6f) { _ownGaveUp = true; return false; }
                return true;
            }
            if (_ownRest == null)
            {
                if (pts.Length < 3) { _ownGaveUp = true; return false; }
                _ownN = pts.Length; _ownRest = (Vector3[])pts.Clone(); _ownCen = Vector3.zero;
                foreach (Vector3 p in _ownRest) _ownCen += p;
                _ownCen /= _ownN; _ownPos = transform.position; _ownRot = transform.rotation;
                return true;
            }
            Vector3 cen = Vector3.zero;
            for (int k = 0; k < _ownN; k++) cen += pts[k];
            cen /= _ownN;
            Vector3 a0 = Vector3.zero, a1 = Vector3.zero, a2 = Vector3.zero;      // columns of sum (x - cen) (rest - restCen)^T
            for (int k = 0; k < _ownN; k++)
            {
                Vector3 dx = pts[k] - cen, dr = _ownRest[k] - _ownCen;
                a0 += dx * dr.x; a1 += dx * dr.y; a2 += dx * dr.z;
            }
            for (int it = 0; it < 6; it++)
            {
                Vector3 r0 = _ownQ * Vector3.right, r1 = _ownQ * Vector3.up, r2 = _ownQ * Vector3.forward;
                Vector3 om = Vector3.Cross(r0, a0) + Vector3.Cross(r1, a1) + Vector3.Cross(r2, a2);
                float den = Mathf.Abs(Vector3.Dot(r0, a0) + Vector3.Dot(r1, a1) + Vector3.Dot(r2, a2)) + 1e-9f;
                om /= den;
                float ang = om.magnitude;
                if (ang < 1e-6f) break;
                _ownQ = Quaternion.AngleAxis(ang * Mathf.Rad2Deg, om / ang) * _ownQ;
            }
            transform.position = cen + _ownQ * (_ownPos - _ownCen);
            transform.rotation = _ownQ * _ownRot;
            if (!_ownLogged) { _ownLogged = true; Debug.Log("[Surgeo] Clip follow: " + name + " follows its own " + _ownN + " squeezed particles (read every step)."); }
            return true;
        }

        void LateUpdate()
        {
            if (Tissue == null || !Tissue.Ready) return;
            if (s_Group && UseGroup && ClipSlot >= 0 && FollowOwn()) return;
            if (s_Group && UseGroup && !_groupFailed && Tissue is WorldTissue wt)
            {
                if (!_grouped)
                {
                    _group = wt.SlabGroup(GroupCentre, GroupAxis, GroupSqueeze, GroupHalf, GroupReach);
                    if (_group.Length == 0) _groupFailed = true;
                    else
                    {
                        _from = new Vector3[_group.Length];
                        for (int k = 0; k < _group.Length; k++) _from[k] = wt.PointNow(_group[k]);
                        _place = transform.position; _grouped = true;
                        Debug.Log("[Surgeo] Clip follow: " + name + " follows " + _group.Length + " surface points of its slab.");
                    }
                }
                if (_grouped)
                {
                    if (wt.GroupMove(_group, _from, out Vector3 mv)) { transform.position = _place + mv; _lost = false; }
                    else if (!_lost) { _lost = true; Debug.Log("[Surgeo] Clip follow: " + name + " has lost all its points (all gone); it stays."); }
                    return;
                }
            }
            Vector3 now = Tissue.Now(Rest, Radius);
            if (!_set) { _offset = transform.position - now; _set = true; }
            transform.position = now + _offset;
        }
    }
}

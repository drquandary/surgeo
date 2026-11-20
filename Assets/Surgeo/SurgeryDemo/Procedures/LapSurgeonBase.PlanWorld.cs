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
        readonly List<Transform> _worldClips = new List<Transform>();
        int _worldBagOwner;
        string _worldBagKept;
        // what the verbs measured, kept for the plan's checks: once the specimen is bagged its pieces are out of the world,
        // so a re-count would read a clean division as one piece (review B1); a cut does not heal, so the measurement stands
        readonly Dictionary<string, KeyValuePair<bool, string>> _worldThroughSeen = new Dictionary<string, KeyValuePair<bool, string>>();
        readonly List<int> _worldSizes = new List<int>();
        Vector3 _worldLastNormal;
        bool _worldNormalLogged, _worldSweepsPending;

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

        /// <summary>Waits until the world has applied the sweeps given to it (at most a few seconds).</summary>
        IEnumerator WorldCutsApplied(ITissue t)
        {
            float until = Time.time + 4f;
            while (t.Cutting && Time.time < until) yield return null;
            _worldSweepsPending = t.Cutting;   // given up with sweeps still waiting: the numbers say so
            yield return Wait(0.2f);
        }

        /// <summary>The verbs on a structure the world holds alone (s.World set). The verbs without a structure stay with PlanAct.</summary>
        IEnumerator PlanActWorld(ProcedureAction x, bool keep, PlanStructure s, LapInstrument tool)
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
                    Vector3 c = WorldPlanNow(s, x.Share, out _);
                    Trocar port = PlanPort(tool, c, Mathf.Max(0.012f, s.Reach), PlanKeepFree(x));
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.055f, 2.2f);
                    c = WorldPlanNow(s, x.Share, out _);
                    Scope(c, 0.09f);
                    _planTool = tool;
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
                    foreach (float share in x.Shares) { yield return WorldClip(s, share, tool, port); if (!_worldClipOn) { allOn = false; PlanFail(x, "the world took no clip at " + (share * 100f).ToString("0") + " %"); } }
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
                    if (!s.Lines.TryGetValue(x.Line, out Vector3[] pts) || pts.Length < 2) { PlanFail(x, "no line '" + x.Line + "'"); break; }
                    Trocar port = PlanPort(tool, WorldNow(s, pts[0], 0.004f), 0.003f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.06f, 2.2f);
                    bool energy = tool.Tool == LapTool.Hook || tool.Tool == LapTool.Sealer;
                    _planTool = tool;
                    WorldBaseline before = WorldBefore(t);
                    bool through = false; string numbers = "";
                    bool must = PlanMustBeThrough(s.Name);
                    _worldLastNormal = Vector3.zero;
                    // the point spacing of the line, for running the first and last strokes past its ends
                    float spacing = 0f;
                    for (int k = 0; k + 1 < pts.Length; k++) spacing += (WorldNow(s, pts[k + 1], 0.004f) - WorldNow(s, pts[k], 0.004f)).magnitude;
                    spacing /= pts.Length - 1;
                    // two point spacings past the ends, but no more than 4 mm: on a long ligament that would drive the tip into the organs beside it
                    float ext = Mathf.Min(2f * spacing, 0.004f);
                    for (int pass = 0; pass < 3; pass++)
                    {
                        float side = pass == 0 ? 0f : (pass == 1 ? 0.0015f : -0.0015f);
                        for (int k = 0; k + 1 < pts.Length; k++)
                        {
                            Vector3 p0 = WorldNow(s, pts[k], 0.004f), p1 = WorldNow(s, pts[k + 1], 0.004f);
                            if ((p1 - p0).sqrMagnitude < 1e-10f) { Debug.Log("[Surgeo] Plan (world): " + s.Name + " '" + x.Line + "' stroke " + k + " has no length (duplicate line points); skipped."); continue; }
                            Vector3 n = WorldNormal(t, (p0 + p1) * 0.5f, 0.008f, p1 - p0, port.transform.position);
                            if (side != 0f) { Vector3 acr = Vector3.Cross(n, p1 - p0).normalized; p0 += acr * side; p1 += acr * side; }
                            // past the line's ends by two point spacings, along its direction there, so no rim bridge survives
                            Vector3 sd = (p1 - p0).normalized;
                            if (k == 0) p0 -= sd * ext;
                            if (k + 2 == pts.Length) p1 += sd * ext;
                            Scope((p0 + p1) * 0.5f, 0.055f);
                            Vector3 toPort = Vector3.Dot(port.transform.position - (p0 + p1) * 0.5f, n) >= 0f ? n : -n;
                            yield return MoveTip(tool, port, p0 + toPort * 0.002f, 0.9f);
                            if (energy) { tool.Active = true; if (Smoke != null) { Smoke.transform.position = tool.Tip.position; Smoke.Play(); } }
                            else yield return Jaws(tool, 1f, 0.2f);
                            // the blade's edge through the sheet's thickness (3 mm each way), swept along the stroke
                            const int steps = 6;
                            for (int q = 0; q < steps; q++)
                            {
                                Vector3 a = Vector3.Lerp(p0, p1, (float)q / steps), b = Vector3.Lerp(p0, p1, (float)(q + 1) / steps);
                                t.Cut(a - n * 0.003f, a + n * 0.003f, b - n * 0.003f, b + n * 0.003f);
                                Count(s.Name);
                                Through(tool, port, b + toPort * 0.001f, 0f);
                                if (Smoke != null && energy) Smoke.transform.position = tool.Tip.position;
                                yield return Wait(0.12f);
                            }
                            if (energy) { tool.Active = false; if (Smoke != null) Smoke.Stop(); }
                            else yield return Jaws(tool, 0f, 0.2f);
                        }
                        yield return WorldCutsApplied(t);
                        through = WorldThrough(t, before, out numbers);
                        Debug.Log("[Surgeo] Plan (world): " + s.Name + " along '" + x.Line + "', pass " + (pass + 1) + ": " + numbers + (through ? ": through." : ": not through."));
                        if (through || !must) break;
                    }
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    // a sheet that must come through (flagged Through, or named in a Frees) is divided only when measured so; any
                    // other is opened once its strokes are given, and logged as opened, not as divided through
                    if (must)
                    {
                        _worldThroughSeen[s.Name] = new KeyValuePair<bool, string>(through, numbers);
                        if (through) _planDivided.Add(s.Name);
                        else PlanFail(x, "not through: " + numbers);
                    }
                    else Debug.Log("[Surgeo] Plan (world): " + s.Name + " opened along '" + x.Line + "' (" + numbers + "); not counted as divided through.");
                    break;
                }

                case "dissect_off":
                {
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
                        tool.Active = true;
                        if (Smoke != null) { Smoke.transform.position = a; Smoke.Play(); }
                        yield return Tween(1.4f, u =>
                        {
                            Through(tool, port, Vector3.Lerp(a, b, u), 0f);
                            if (Smoke != null) Smoke.transform.position = tool.Tip.position;
                        });
                        tool.Active = false;
                        if (Smoke != null) Smoke.Stop();
                        // the glue under the stroke lets go (at rest: the structure's line there, out to its rim and the bed)
                        Vector3 ra = W(PlanRest(s.Line, s.Share(t0), out Vector3 dr0)), rb = W(PlanRest(s.Line, s.Share(t1), out Vector3 dr1));
                        // the organ's real half-width at both stations, measured at rest (where the glue is tested), no cap
                        float hw = Mathf.Max(WorldHalfWidth(t, ra, D(dr0).normalized, r0), WorldHalfWidth(t, rb, D(dr1).normalized, r0));
                        broke += t.ReleaseBed(ra, rb, hw + 0.008f);
                        Vector3 draw = -bedSide * 0.004f + D(s.StrokeDraw) * s.StrokeDraw.magnitude;
                        foreach (var kv in _worldHeld) if (kv.Value == s && kv.Key != null && kv.Key.Port != null) StartCoroutine(MoveTip(kv.Key, kv.Key.Port, kv.Key.Tip.position + draw, 0.6f));
                    }
                    int glue = t.GlueLeft();
                    bool whole = Mathf.Min(x.Share, x.ShareTo) <= 0.001f && Mathf.Max(x.Share, x.ShareTo) >= 0.999f;
                    Debug.Log("[Surgeo] Plan (world): " + s.Name + " off its bed in " + strokes + " strokes, " + broke + " joins to the organs under it let go, " + glue + " left" + (whole ? " (whole line)." : "."));
                    // measured, not assumed: nothing let go, or glue left after a pass over the whole line, is not dissected off
                    if (broke == 0) PlanFail(x, "bed not released: no join let go in " + strokes + " strokes (" + glue + " left)");
                    else if (whole && glue > 0) PlanFail(x, "bed not free: " + glue + " joins left after a pass over the whole line (" + broke + " let go)");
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
            Vector3 at = WorldPlanNow(s, x.Share, out Vector3 axis);
            Trocar port = PlanPort(tool, at, 0.004f);
            if (port == null) { PlanFail(x, "no port"); yield break; }
            yield return PlanPortIn(port);
            if (tool.Port != port) yield return InsertInto(tool, port, 0.05f, 2.0f);
            at = WorldPlanNow(s, x.Share, out axis);
            Scope(at + Anterior * 0.003f, 0.05f);
            _planTool = tool;
            yield return Jaws(tool, 1f, 0.3f);
            yield return MoveTip(tool, port, at, 1.2f);
            // the pieces it is in before the first sweep: "through" is a rise above this, not pieces >= 2
            WorldBaseline before = WorldBefore(t);
            bool through = false; string numbers = "";
            // across the tube: the blade's edge along the shaft's way through it, swept across the tube's width as the
            // jaws close; again wider while it is still in one piece
            for (int round = 0; round < 3; round++)
            {
                at = WorldPlanNow(s, x.Share, out axis);
                float r = WorldRadius(t, at, axis, 0.003f);
                Vector3 v = Vector3.ProjectOnPlane(tool.Tip.position - port.transform.position, axis).normalized;
                if (v.sqrMagnitude < 0.5f) v = Vector3.ProjectOnPlane(Anterior, axis).normalized;
                Vector3 u = Vector3.Cross(axis, v).normalized;
                float half = (r + s.CutHalf) * (1f + 0.5f * round);
                int steps = Mathf.Clamp(s.CutSteps / 3, 3, 12);
                for (int k = 0; k < steps; k++)
                {
                    float a0 = Mathf.Lerp(-half, half, (float)k / steps), a1 = Mathf.Lerp(-half, half, (float)(k + 1) / steps);
                    t.Cut(at + u * a0 - v * half, at + u * a0 + v * half, at + u * a1 - v * half, at + u * a1 + v * half);
                    Count(s.Name);
                    tool.Jaw = 1f - (k + 1f) / steps;
                    yield return null;
                }
                yield return WorldCutsApplied(t);
                through = WorldThrough(t, before, out numbers);
                Debug.Log("[Surgeo] Plan (world): " + s.Name + " cut across at " + (x.Share * 100f).ToString("0") + " % (radius " + (r * 1000f).ToString("0.0") + " mm, " + steps + " sweeps " + (2000f * half).ToString("0") + " mm wide): " + numbers + (through ? ": through." : ": not through."));
                if (through) break;
                yield return Jaws(tool, 1f, 0.2f);
            }
            yield return Jaws(tool, 0f, 0.3f);
            yield return Withdraw(tool, 1.6f);
            _planTool = null;
            // not through means not divided: the bag and the checks trust this set
            _worldThroughSeen[s.Name] = new KeyValuePair<bool, string>(through, numbers);
            if (through) _planDivided.Add(s.Name);
            else PlanFail(x, "not through: " + numbers);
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
        IEnumerator WorldClip(PlanStructure s, float share, LapInstrument applier, Trocar port)
        {
            ITissue t = s.World;
            Vector3 centre = WorldPlanNow(s, share, out Vector3 axis);
            float radius = WorldRadius(t, centre, axis, 0.002f);
            Vector3 shaft = (centre - port.transform.position).normalized;
            Vector3 squeeze = Vector3.Cross(shaft, axis);
            if (squeeze.sqrMagnitude < 1e-6f) squeeze = Vector3.ProjectOnPlane(Anterior, axis);
            squeeze.Normalize();
            Transform model = PlanClipModel;
            bool clip = applier.Tool == LapTool.ClipApplier && model != null;
            Scope(centre + Anterior * 0.003f, 0.07f);
            if (clip) model.gameObject.SetActive(true);
            yield return Jaws(applier, 1f, 0.3f);
            yield return MoveTipOriented(applier, port, centre - shaft * 0.006f, squeeze, 3.0f);
            centre = WorldPlanNow(s, share, out axis);
            yield return MoveTipOriented(applier, port, centre + shaft * 0.002f, squeeze, 1.6f);
            bool on = t.Clip(centre, axis, squeeze, 0.0012f, radius * 1.8f);
            _worldClipOn = on;
            Transform placed = null;
            if (clip)
            {
                placed = Instantiate(model.gameObject, model.position, model.rotation).transform;
                placed.name = "Clip on " + s.Name + " " + (_worldClips.Count + 1);
                model.gameObject.SetActive(false);
                var follow = placed.gameObject.AddComponent<WorldClipFollow>();
                follow.Tissue = t; follow.Rest = t.PointCount > 0 ? RestNear(t, centre) : centre; follow.Radius = Mathf.Max(0.003f, radius * 1.5f);
                _worldClips.Add(placed);
            }
            yield return Tween(0.5f, u => applier.Jaw = 1f - u);
            Debug.Log("[Surgeo] Plan (world): " + (applier.Tool == LapTool.ClipApplier ? "clip" : "tie") + " on " + s.Name + " at " + (share * 100f).ToString("0") + " % (radius " + (radius * 1000f).ToString("0.0") + " mm" + (on ? ")" : "; the world took no clip)") + ".");
            yield return Jaws(applier, 0.6f, 0.25f);
            yield return MoveTip(applier, port, centre - shaft * 0.015f, 1.6f);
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
    }

    /// <summary>A clip drawn on tissue the world holds: it goes where the tissue round its place goes.</summary>
    public sealed class WorldClipFollow : MonoBehaviour
    {
        public ITissue Tissue;
        public Vector3 Rest;
        public float Radius = 0.003f;
        Vector3 _offset; bool _set;

        void LateUpdate()
        {
            if (Tissue == null || !Tissue.Ready) return;
            Vector3 now = Tissue.Now(Rest, Radius);
            if (!_set) { _offset = transform.position - now; _set = true; }
            transform.position = now + _offset;
        }
    }
}

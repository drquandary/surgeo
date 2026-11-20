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
        static Vector3 WorldNormal(ITissue t, Vector3 at, float radius)
        {
            var pts = new List<Vector3>();
            float r2 = radius * radius;
            for (int i = 0; i < t.PointCount; i++) { Vector3 p = t.PointNow(i); if ((p - at).sqrMagnitude <= r2) pts.Add(p); }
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

        /// <summary>Waits until the world has applied the sweeps given to it (at most a few seconds).</summary>
        IEnumerator WorldCutsApplied(ITissue t)
        {
            float until = Time.time + 4f;
            while (t.Cutting && Time.time < until) yield return null;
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
                    foreach (float share in x.Shares) yield return WorldClip(s, share, tool, port);
                    _planClosed.Add(s.Name);
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    break;
                }

                case "divide":
                {
                    ProcedureStructure known = _planInv != null ? _planInv.Structure(s.Name) : null;
                    if (known != null && known.NeedsClosure && !_planClosed.Contains(s.Name)) { PlanFail(x, "its clips or ties are not on"); break; }
                    Vector3 at = WorldPlanNow(s, x.Share, out Vector3 axis);
                    Trocar port = PlanPort(tool, at, 0.004f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.05f, 2.0f);
                    at = WorldPlanNow(s, x.Share, out axis);
                    Scope(at + Anterior * 0.003f, 0.05f);
                    _planTool = tool;
                    yield return Jaws(tool, 1f, 0.3f);
                    yield return MoveTip(tool, port, at, 1.2f);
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
                        int pieces = t.Pieces();
                        Debug.Log("[Surgeo] Plan (world): " + s.Name + " cut across at " + (x.Share * 100f).ToString("0") + " % (radius " + (r * 1000f).ToString("0.0") + " mm, " + steps + " sweeps " + (2000f * half).ToString("0") + " mm wide): " + pieces + " pieces.");
                        if (pieces >= 2) break;
                        yield return Jaws(tool, 1f, 0.2f);
                    }
                    yield return Jaws(tool, 0f, 0.3f);
                    yield return Withdraw(tool, 1.6f);
                    _planTool = null;
                    _planDivided.Add(s.Name);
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
                    for (int pass = 0; pass < 3; pass++)
                    {
                        float side = pass == 0 ? 0f : (pass == 1 ? 0.0015f : -0.0015f);
                        for (int k = 0; k + 1 < pts.Length; k++)
                        {
                            Vector3 p0 = WorldNow(s, pts[k], 0.004f), p1 = WorldNow(s, pts[k + 1], 0.004f);
                            Vector3 n = WorldNormal(t, (p0 + p1) * 0.5f, 0.008f);
                            if (side != 0f) { Vector3 acr = Vector3.Cross(n, p1 - p0).normalized; p0 += acr * side; p1 += acr * side; }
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
                        int pieces = t.Pieces();
                        Debug.Log("[Surgeo] Plan (world): " + s.Name + " along '" + x.Line + "', pass " + (pass + 1) + ": " + pieces + " pieces.");
                        if (pieces >= 2 || !PlanThroughSheet(s.Name)) break;
                    }
                    _planDivided.Add(s.Name);
                    if (!keep) yield return Withdraw(tool, 1.6f);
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
                        Vector3 c0 = WorldPlanNow(s, t0, out Vector3 ax0), c1 = WorldPlanNow(s, t1, out _);
                        // on the organ's rim on its bed's side, turned towards the port until the shaft reaches it clear
                        Vector3 bedSide = Vector3.ProjectOnPlane(D(s.BedSide), ax0).normalized;
                        float r0 = WorldRadius(t, c0, ax0, 0.008f);
                        Vector3 toPort = Vector3.ProjectOnPlane(port.transform.position - c0, ax0);
                        float turn = Vector3.SignedAngle(bedSide, toPort, ax0) >= 0f ? 1f : -1f;
                        Vector3 side = bedSide;
                        for (int k = 0; k <= 16; k++)
                        {
                            float angle = (k % 2 == 1 ? 1f : -1f) * turn * 15f * ((k + 1) / 2);
                            side = Quaternion.AngleAxis(angle, ax0) * bedSide;
                            if (ShaftClearOfAll(port, c0 + side * (r0 + 0.001f), 0.002f) && ShaftClearOfAll(port, c1 + side * (r0 + 0.001f), 0.002f)) break;
                        }
                        Vector3 a = c0 + side * (r0 + 0.001f), b = c1 + side * (r0 + 0.001f);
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
                        Vector3 ra = W(PlanRest(s.Line, s.Share(t0), out _)), rb = W(PlanRest(s.Line, s.Share(t1), out _));
                        broke += t.ReleaseBed(ra, rb, r0 + 0.008f);
                        Vector3 draw = -bedSide * 0.004f + D(s.StrokeDraw) * s.StrokeDraw.magnitude;
                        foreach (var kv in _worldHeld) if (kv.Value == s && kv.Key != null && kv.Key.Port != null) StartCoroutine(MoveTip(kv.Key, kv.Key.Port, kv.Key.Tip.position + draw, 0.6f));
                    }
                    Debug.Log("[Surgeo] Plan (world): " + s.Name + " off its bed in " + strokes + " strokes, " + broke + " joins to the organs under it let go.");
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    break;
                }

                case "bag":
                {
                    ProcedureStructure known = _planInv != null ? _planInv.Structure(s.Name) : null;
                    bool free = true;
                    if (known != null && known.Frees != null) foreach (string f in known.Frees) if (!_planDivided.Contains(f)) { free = false; PlanFail(x, "still attached by " + f); }
                    if (!free) break;
                    Trocar port = PlanPort(tool, WorldPlanNow(s, 0.5f, out _), 0.03f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    yield return WorldBag(s, tool, port);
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
            if (bag == null || port == null || pouch == null) { Debug.LogWarning("[Surgeo] Plan (world): no bag or pouch; " + s.Name + " is not bagged."); yield break; }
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
            Debug.Log("[Surgeo] Plan (world): " + n + " particles of " + s.Name + " and what is joined to it in the bag" + (lifted > 6 ? " (its pouch still meets the organs)" : "") + ".");
            // the pouch closes over it and the specimen is taken out of the world then (held rigidly, a spleen would stand
            // out of the closed pouch and be drawn through the wall)
            Vector3 s0 = pouch.localScale;
            yield return Tween(0.8f, u => pouch.localScale = s0 * Mathf.Lerp(1f, 0.45f, u));
            t.TakeOut();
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

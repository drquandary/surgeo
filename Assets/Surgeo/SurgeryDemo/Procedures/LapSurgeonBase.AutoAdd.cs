using System;
using System.Collections.Generic;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    public abstract partial class LapSurgeonBase
    {
        // -surgeo-world-auto-add R: the points the plan works at and the tools' straight approaches to them, for DissectWorld's choice of extra
        // organs. From the case's own description and anatomy only (no names): for every action the target structure's points (the clip and division
        // points, a sheet line or the stretch a dissection runs along, a grasp's or look's centre, the bag's whole line), and from the working port nearest
        // each target the straight line in, sampled about every 5 mm. Rest places (world), taken at Start so the static skins see the entries.
        void PlanAutoAddCollect()
        {
            DissectWorld.ReachWarnIfIdle();
            if (!DissectWorld.AutoAddWanted) return;
            var pts = new List<Vector3>(); var paths = new List<DissectWorld.AutoToolPath>();
            var routes = new List<DissectWorld.ReachRoute>();      // -surgeo-world-auto-add-route MM (LapSurgeonBase.Reach.cs)
            try
            {
                ProcedureScript script = PlanBuiltIn();
                string file = SurgeoCommandLine.RawValue("-surgeo-agent-plan-file");
                if (!string.IsNullOrEmpty(file)) { try { script = JsonUtility.FromJson<ProcedureScript>(System.IO.File.ReadAllText(file)); } catch (Exception) { } }
                if (script == null || !AnatomyLoad()) { Debug.LogWarning("[Surgeo] world auto-add: no plan description or anatomy at Start; no tool points."); DissectWorld.SetAutoAddPoints(pts, "none"); return; }
                int targets = 0, skipped = 0; var skippedWhy = new System.Text.StringBuilder();
                foreach (ProcedureScriptStep step in script.Steps)
                    foreach (ProcedureAction x in step.Actions)
                    {
                        if (string.IsNullOrEmpty(x.Structure)) continue;
                        // Only an action whose tool works through a port into the cavity gives points: the tool's own data decides (a shaft that fits one
                        // of the working ports, PlanFits). A scalpel's skin incision, the Veress needle and the trocar's insertion have none: their
                        // targets lie outside the cavity, on the skin and the wall, which would count as "reachable" from them.
                        LapInstrument atool = string.IsNullOrEmpty(x.Tool) ? null : PlanToolOf(x.Tool);
                        bool viaPort = false;
                        // the tool's kind is data too: a Veress needle and a scalpel go through the skin, a scope through the camera port, none through a working port
                        if (atool != null && atool.Tool != LapTool.VeressNeedle && atool.Tool != LapTool.Scalpel && atool.Tool != LapTool.Scope)
                            foreach (Trocar wp in WorkingPorts) if (PlanFits(atool, wp)) { viaPort = true; break; }
                        if (!viaPort)
                        {
                            skipped++;
                            if (skippedWhy.Length < 700) skippedWhy.Append(' ').Append(x.Verb).Append(" on ").Append(x.Structure).Append(atool == null ? " (no tool)" : " (" + x.Tool + " does not work through a working port)").Append(';');
                            continue;
                        }
                        PlanStructure s = PlanFindOf(x.Structure);
                        if (s == null || s.Line == null || s.Line.Length == 0) continue;
                        var tp = new List<Vector3>();
                        switch (x.Verb)
                        {
                            case "clip": case "ligate": foreach (float sh in x.Shares) tp.Add(AutoRest(s, sh)); break;
                            case "divide": tp.Add(AutoRest(s, x.Share)); break;
                            case "divide_sheet":
                                if (!string.IsNullOrEmpty(x.Line) && s.Lines.TryGetValue(x.Line, out Vector3[] ln) && ln.Length > 0) foreach (Vector3 q in AutoSample(ln, null)) tp.Add(W(q));
                                else tp.AddRange(AutoLine(s, 0f, 1f));
                                break;
                            case "dissect_off": tp.AddRange(AutoLine(s, x.Share, x.ShareTo)); break;
                            case "bag": tp.AddRange(AutoLine(s, 0f, 1f)); break;
                            default: tp.Add(AutoRest(s, x.Share <= 0f ? 0.5f : x.Share)); break;
                        }
                        if (tp.Count == 0) continue;
                        targets++;
                        pts.AddRange(tp);
                        if (DissectWorld.ReachWanted || DissectWorld.BandWanted) PlanReachRoutes(atool, x, tp, routes);      // -surgeo-world-workset-band uses them too
                        // the tool's straight way in: from the working port nearest the target's middle to each of its points, about every 5 mm
                        if (string.IsNullOrEmpty(x.Tool)) continue;
                        Vector3 mid = Vector3.zero; foreach (Vector3 q in tp) mid += q; mid /= tp.Count;
                        Trocar port = null; float bd = float.MaxValue;
                        foreach (Trocar p in WorkingPorts) { if (p == null) continue; float d = (p.transform.position - mid).sqrMagnitude; if (d < bd) { bd = d; port = p; } }
                        if (port == null) continue;
                        Vector3 from = port.transform.position;
                        var ap = new DissectWorld.AutoToolPath { Tool = x.Tool, Action = x.Verb + (string.IsNullOrEmpty(x.Structure) ? "" : " on " + x.Structure) };
                        foreach (Vector3 q in tp)
                        {
                            float len = (q - from).magnitude;
                            int n = Mathf.Max(1, Mathf.CeilToInt(len / 0.005f));
                            // the candidate points are only the last 30 mm before the target (the way in through the wall and the open cavity is not where an
                            // organ is worked on); the full path from 40 mm in is kept for the check that none goes through a big vessel
                            for (int i = 0; i < n; i++)
                            {
                                Vector3 pp = Vector3.Lerp(from, q, (float)i / n);
                                if ((pp - from).magnitude >= 0.04f) ap.Points.Add(pp);
                                if ((q - pp).magnitude <= 0.03f) pts.Add(pp);
                            }
                        }
                        paths.Add(ap);
                    }
                Debug.Log("[Surgeo] world auto-add: " + targets + " plan targets with tools, " + pts.Count + " points before thinning; " + skipped + " actions give no points (no tool through a working port, or no tool):" + skippedWhy);
            }
            catch (Exception e) { Debug.LogWarning("[Surgeo] world auto-add: could not collect the plan's points: " + e.Message); }
            // thinned to one point per 2.5 mm cell
            var seen = new HashSet<long>(); var thin = new List<Vector3>();
            foreach (Vector3 p in pts)
            {
                long k = ((long)Mathf.FloorToInt(p.x / 0.0025f) * 73856093L) ^ ((long)Mathf.FloorToInt(p.y / 0.0025f) * 19349663L) ^ ((long)Mathf.FloorToInt(p.z / 0.0025f) * 83492791L);
                if (seen.Add(k)) thin.Add(p);
            }
            var pivots = new List<Vector3>();
            foreach (Trocar tp in AllPorts()) if (tp != null) pivots.Add(tp.transform.position);
            DissectWorld.SetAutoAddPivots(pivots);
            DissectWorld.SetAutoAddPaths(paths);
            if (DissectWorld.ReachWanted) DissectWorld.SetReachRoutes(routes);
            DissectWorld.BandSetPlan(routes, CameraPort != null ? CameraPort.transform.position : Vector3.zero, CameraPort != null);      // -surgeo-world-workset-band (DissectWorld.Band.cs): nothing when off
            DissectWorld.SetAutoAddPoints(thin, "plan targets and tool paths");
        }

        Vector3 AutoRest(PlanStructure s, float share) => W(PlanRest(s.Line, s.Share(share), out _));

        /// <summary>The structure's line between two of its own shares, about every 5 mm (rest, world).</summary>
        List<Vector3> AutoLine(PlanStructure s, float a, float b)
        {
            var r = new List<Vector3>();
            float len = 0f;
            for (int i = 1; i < s.Line.Length; i++) len += Vector3.Distance(W(s.Line[i - 1]), W(s.Line[i]));
            int n = Mathf.Max(2, Mathf.CeilToInt(len * Mathf.Abs(s.Share(b) - s.Share(a)) / 0.005f));
            for (int i = 0; i <= n; i++) r.Add(AutoRest(s, Mathf.Lerp(a, b, (float)i / n)));
            return r;
        }

        IEnumerable<Vector3> AutoSample(Vector3[] line, object unused)
        {
            for (int i = 0; i < line.Length; i++)
            {
                yield return line[i];
                if (i + 1 >= line.Length) continue;
                float len = Vector3.Distance(W(line[i]), W(line[i + 1]));
                int n = Mathf.CeilToInt(len / 0.005f);
                for (int k = 1; k < n; k++) yield return Vector3.Lerp(line[i], line[i + 1], (float)k / n);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// A procedure's anatomy as data (-surgeo-agent-anatomy FILE.json): the structures a procedure names, each bound to a
    /// soft body of the scene by name, its centre line found from the body itself; the tools by name and kind; the
    /// effects. With it the runner binds names without the case's C# (PlanFind, PlanInventory, PlanTool): Phase 4a of
    /// Docs/PLAN-ONE-WORLD.md. Written by a person or by Claude Code (the surgeo-procedure skill).
    /// </summary>
    [Serializable]
    public sealed class AnatomySpec
    {
        public AnatomyEntry[] Structures = Array.Empty<AnatomyEntry>();
        /// <summary>Tools by name; none: every instrument of the scene as kind_1, kind_2, ...</summary>
        public AnatomyTool[] Tools = Array.Empty<AnatomyTool>();
        public string[] Effects = Array.Empty<string>();
    }

    [Serializable]
    public sealed class AnatomyEntry
    {
        /// <summary>The name a procedure uses (e.g. gall_bladder).</summary>
        public string Name = "";
        /// <summary>organ, tube or sheet.</summary>
        public string Kind = "organ";
        /// <summary>The soft body's name in the scene, or a part of it (case does not matter).</summary>
        public string Body = "";
        /// <summary>What the centre line runs from and to, in words (for whoever writes a procedure).</summary>
        public string LineFrom = "", LineTo = "";
        /// <summary>
        /// A place the line's start lies nearest (orients the line, and a sheet's lines): a scene object (or part of its
        /// name), or a point on a structure bound before this one, "name@share" (appendix@1: the appendix's tip). When
        /// several soft bodies are named like Body, the one that comes nearest this place.
        /// </summary>
        public string FromNear = "";
        /// <summary>A sheet: the place its lines across begin nearest (line_1 nearest it); none: either side.</summary>
        public string AcrossFrom = "";
        public bool NeedsClosure;
        /// <summary>A sheet its division must part (two pieces or more; ProcedureStructure.Through).</summary>
        public bool Through;
        public string[] Frees = Array.Empty<string>();
        /// <summary>A sheet: how many lines across it to divide it along (line_1, line_2, ...).</summary>
        public int SheetLines = 2;
        /// <summary>The part of the line the structure covers (shares).</summary>
        public float From = 0f, To = 1f;
        public float HalfWidthMm = 3f, ReachMm = 12f, GrabMm = 7f, CutHalfMm = 4f;
        /// <summary>A tube divided across: the blade's sweeps.</summary>
        public int CutSteps = 18;
        /// <summary>An organ on a bed: the side its bed lies on, and how far its holders draw it after each stroke (patient frame).</summary>
        public float[] BedSide = { 0f, 0.6f, 0.8f };
        public float[] StrokeDraw = { 0f, -0.002f, 0f };
    }

    [Serializable]
    public sealed class AnatomyTool
    {
        public string Name = "";
        /// <summary>grasper, hook, sealer, scissors, clip_applier, loop_applier, bag, suction.</summary>
        public string Kind = "";
        /// <summary>The instrument's name in the scene, or a part of it.</summary>
        public string Object = "";
    }

    public abstract partial class LapSurgeonBase
    {
        static readonly string AnatomyFile = SurgeoCommandLine.RawValue("-surgeo-agent-anatomy");
        AnatomySpec _anat;
        bool _anatTried;
        readonly Dictionary<string, PlanStructure> _anatS = new Dictionary<string, PlanStructure>();
        readonly Dictionary<string, LapInstrument> _anatT = new Dictionary<string, LapInstrument>();
        ProcedureInventory _anatInv;

        /// <summary>The kind a procedure names an instrument by.</summary>
        public static string ToolKind(LapTool t)
        {
            switch (t)
            {
                case LapTool.Grasper: case LapTool.Dissector: return "grasper";
                case LapTool.Hook: return "hook";
                case LapTool.Sealer: return "sealer";
                case LapTool.Scissors: return "scissors";
                case LapTool.ClipApplier: return "clip_applier";
                case LapTool.LoopApplier: return "loop_applier";
                case LapTool.BagIntroducer: return "bag";
                case LapTool.Suction: return "suction";
            }
            return null;
        }

        /// <summary>A case's own anatomy as data (a surgery made from data carries it in the scene); the file on the command line comes first.</summary>
        protected virtual string AnatomyText => null;

        protected ProcedureInventory PlanInventoryOf() => AnatomyLoad() ? _anatInv : PlanInventory();
        protected PlanStructure PlanFindOf(string name) => AnatomyLoad() ? (_anatS.TryGetValue(name, out PlanStructure s) ? s : null) : PlanFind(name);
        protected LapInstrument PlanToolOf(string name) => AnatomyLoad() ? (_anatT.TryGetValue(name, out LapInstrument t) ? t : null) : PlanTool(name);

        /// <summary>Reads the anatomy file once and binds it to the scene; false when there is none (the case's own binding).</summary>
        bool AnatomyLoad()
        {
            if (_anatTried) return _anat != null;
            _anatTried = true;
            string from = AnatomyFile, text = null;
            if (string.IsNullOrEmpty(from)) { text = AnatomyText; from = "the case's own anatomy"; }
            if (string.IsNullOrEmpty(from) || (text == null && string.IsNullOrEmpty(AnatomyFile))) return false;
            try { _anat = JsonUtility.FromJson<AnatomySpec>(text ?? System.IO.File.ReadAllText(AnatomyFile)); }
            catch (Exception e) { Debug.LogWarning("[Surgeo] Anatomy: could not read " + from + ": " + e.Message + "; the case's own binding is used."); _anat = null; return false; }
            if (_anat == null) return false;
            var structures = new List<ProcedureStructure>();
            var bodies = FindObjectsByType<SoftBodyObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            // the world's tissues by exact name for ALL structures first: a tissue some structure names exactly is not up for
            // another's substring ("Appendix" is a substring of "Mesoappendix", review B1)
            var exact = new Dictionary<string, WorldTissue>();
            var claimed = new HashSet<WorldTissue>();
            foreach (AnatomyEntry e0 in _anat.Structures ?? Array.Empty<AnatomyEntry>())
                foreach (WorldTissue wt in WorldTissue.All)
                    if (wt != null && wt.TissueName == e0.Name) { exact[e0.Name] = wt; claimed.Add(wt); break; }
            foreach (AnatomyEntry e in _anat.Structures ?? Array.Empty<AnatomyEntry>())
            {
                SoftBodyObject body = null;
                Vector3? near = string.IsNullOrEmpty(e.FromNear) ? (Vector3?)null : NamedCentre(e.FromNear);
                float bodyGap = float.MaxValue;
                foreach (SoftBodyObject b in bodies)
                {
                    if (b == null || b.State == null || b.name.IndexOf(e.Body, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (!near.HasValue) { body = b; break; }
                    // of several bodies named alike (the ileum's parts), the one that comes nearest the place
                    float gap = float.MaxValue;
                    foreach (Vector3 q in PatientPoints(b)) gap = Mathf.Min(gap, (q - near.Value).sqrMagnitude);
                    if (gap < bodyGap) { bodyGap = gap; body = b; }
                }
                // option C: a tissue the world holds alone (made from data), by the structure's name or the body's
                WorldTissue world = null;
                exact.TryGetValue(e.Name, out world);
                if (world == null)
                    foreach (WorldTissue wt in WorldTissue.All)
                        if (wt != null && !claimed.Contains(wt) && !string.IsNullOrEmpty(e.Body) && wt.name.IndexOf(e.Body, StringComparison.OrdinalIgnoreCase) >= 0) { world = wt; break; }
                if (world == null && (body == null || body.State == null)) { Debug.LogWarning("[Surgeo] Anatomy: no soft body in the scene named like '" + e.Body + "' for '" + e.Name + "'."); continue; }
                var s = new PlanStructure
                {
                    Name = e.Name, Tissue = world == null ? body.GetComponent<LayeredTissueBody>() : null, From = e.From, To = e.To,
                    HalfWidth = e.HalfWidthMm * 1e-3f, Reach = e.ReachMm * 1e-3f, GrabRadius = e.GrabMm * 1e-3f, CutHalf = e.CutHalfMm * 1e-3f, CutSteps = Mathf.Clamp(e.CutSteps, 1, 60),
                    BedSide = V(e.BedSide, new Vector3(0f, 0.6f, 0.8f)), StrokeDraw = V(e.StrokeDraw, Vector3.zero),
                };
                if (world != null) s.World = world;
                else if (s.Tissue == null) s.Body = body;
                List<Vector3> pts = world != null ? PatientPoints(world) : PatientPoints(body);
                s.Line = CentreLine(pts, 12, out Vector3 axis1, out Vector3 axis2, out Vector3 mean);
                if (near.HasValue && s.Line.Length >= 2 && (s.Line[s.Line.Length - 1] - near.Value).sqrMagnitude < (s.Line[0] - near.Value).sqrMagnitude) Array.Reverse(s.Line);
                var lineNames = new List<string>();
                Vector3? acrossFrom = string.IsNullOrEmpty(e.AcrossFrom) ? (Vector3?)null : NamedCentre(e.AcrossFrom);
                if (acrossFrom.HasValue && Vector3.Dot(acrossFrom.Value - mean, axis2) > 0f) axis2 = -axis2;
                if (e.Kind == "sheet")
                    for (int k = 1; k <= Mathf.Clamp(e.SheetLines, 1, 6); k++)
                    {
                        string ln = "line_" + k;
                        Vector3[] sl = SheetLine(pts, axis1, axis2, mean, k / (e.SheetLines + 1f));
                        if (near.HasValue && sl.Length >= 2 && (sl[sl.Length - 1] - near.Value).sqrMagnitude < (sl[0] - near.Value).sqrMagnitude) Array.Reverse(sl);
                        s.Lines[ln] = sl;
                        lineNames.Add(ln);
                    }
                // option C: lines the builder measured from the tissue (WorldTissue.Line / Lines, world at rest) stand in place of the fitted ones
                string fromData = "";
                if (world != null)
                {
                    if (world.Line != null && world.Line.Length >= 2)
                    {
                        s.Line = ToPatient(world.Line);
                        if (near.HasValue && (s.Line[s.Line.Length - 1] - near.Value).sqrMagnitude < (s.Line[0] - near.Value).sqrMagnitude) Array.Reverse(s.Line);
                        fromData += " (centre line from the builder's data)";
                    }
                    List<Vector3[]> wl = world.AllLines();
                    if (e.Kind == "sheet" && wl.Count > 0)
                    {
                        // used only when their number is the fitted number (SheetLines), ordered by AcrossFrom so line_k keeps its meaning
                        var good = new List<Vector3[]>();
                        foreach (Vector3[] l in wl) if (l != null && l.Length >= 2) good.Add(ToPatient(l));
                        // more than SheetLines is a family of rows across the sheet (from one side to the other, as the clean builder gives
                        // its mid-surface rows): line_k is the row nearest k/(n+1) of the way across
                        int want = lineNames.Count;
                        if (good.Count > want)
                        {
                            var rows = good; good = new List<Vector3[]>();
                            for (int k = 1; k <= want; k++) good.Add(rows[Mathf.Clamp(Mathf.RoundToInt(k / (want + 1f) * (rows.Count - 1)), 0, rows.Count - 1)]);
                        }
                        if (good.Count != want) Debug.LogWarning("[Surgeo] Anatomy: '" + e.Name + "': the builder gave " + good.Count + " usable lines but " + lineNames.Count + " are fitted (SheetLines); the fitted lines are kept.");
                        else
                        {
                            if (acrossFrom.HasValue)
                            {
                                Vector3 af = acrossFrom.Value;
                                good.Sort((p, q) => ((p[0] + p[p.Length - 1]) * 0.5f - af).sqrMagnitude.CompareTo(((q[0] + q[q.Length - 1]) * 0.5f - af).sqrMagnitude));
                            }
                            s.Lines.Clear(); lineNames.Clear();
                            foreach (Vector3[] sl in good)
                            {
                                if (near.HasValue && (sl[sl.Length - 1] - near.Value).sqrMagnitude < (sl[0] - near.Value).sqrMagnitude) Array.Reverse(sl);
                                string ln = "line_" + (lineNames.Count + 1);
                                s.Lines[ln] = sl; lineNames.Add(ln);
                            }
                            fromData += " (" + lineNames.Count + " lines across from the builder's data" + (acrossFrom.HasValue ? ", line_1 nearest " + e.AcrossFrom : "") + ")";
                        }
                    }
                }
                // the clean sheet builder's seam_<structure> lines (where it lies on another tissue), named in the inventory so a script can divide along them
                int seams = 0;
                if (world is WorldTissue sw && e.Kind == "sheet" && sw.SeamNames != null)
                    foreach (string sn in sw.SeamNames)
                    {
                        Vector3[] seam = sw.SeamLine(sn);
                        if (seam == null || seam.Length < 2) continue;
                        s.Lines[sn] = ToPatient(seam); lineNames.Add(sn); seams++;
                    }
                _anatS[e.Name] = s;
                structures.Add(new ProcedureStructure { Name = e.Name, Kind = e.Kind, LineFrom = e.LineFrom, LineTo = e.LineTo, NeedsClosure = e.NeedsClosure, Through = e.Through, Frees = e.Frees ?? Array.Empty<string>(), Lines = lineNames.ToArray() });
                Debug.Log("[Surgeo] Anatomy: '" + e.Name + "' (" + e.Kind + ") is " + (world != null ? world.name : body.name) + ": centre line " + s.Line.Length + " points, " + (Length(s.Line) * 1e3f).ToString("0") + " mm" + (near.HasValue ? ", from the end nearest " + e.FromNear : "") + (lineNames.Count - seams > 0 ? ", " + (lineNames.Count - seams) + " lines across" : "") + (seams > 0 ? ", " + seams + " seams" : "") + fromData + ".");
                if (world != null) WorldPiecesOnce(s);
            }
            var tools = new List<ProcedureTool>();
            if (_anat.Tools != null && _anat.Tools.Length > 0)
            {
                // by the Object substring first; an instrument is bound to one tool name only
                var used = new HashSet<LapInstrument>();
                var bound = new Dictionary<AnatomyTool, LapInstrument>();
                foreach (AnatomyTool t in _anat.Tools)
                    foreach (LapInstrument i in Tools)
                        if (i != null && !used.Contains(i) && !string.IsNullOrEmpty(t.Object) && i.name.IndexOf(t.Object, StringComparison.OrdinalIgnoreCase) >= 0) { bound[t] = i; used.Add(i); break; }
                // a miss (the file names another scene's instruments) binds by kind and order: the first instrument of the
                // tool's kind not yet bound (those an earlier miss took are already marked used, so the Nth miss gets the Nth)
                foreach (AnatomyTool t in _anat.Tools)
                {
                    if (bound.ContainsKey(t)) continue;
                    foreach (LapInstrument i in Tools)
                    {
                        if (i == null || used.Contains(i) || ToolKind(i.Tool) != t.Kind) continue;
                        bound[t] = i; used.Add(i);
                        Debug.LogWarning("[Surgeo] Anatomy: no instrument named like '" + t.Object + "' for tool '" + t.Name + "'; bound by kind and order to '" + i.name + "'.");
                        break;
                    }
                    if (!bound.ContainsKey(t)) Debug.LogWarning("[Surgeo] Anatomy: no instrument for tool '" + t.Name + "' (" + t.Kind + ", '" + t.Object + "').");
                }
                foreach (AnatomyTool t in _anat.Tools)
                    if (bound.TryGetValue(t, out LapInstrument i)) { _anatT[t.Name] = i; tools.Add(new ProcedureTool { Name = t.Name, Kind = t.Kind, DiameterMm = i.ShaftRadius * 2000f }); }
            }
            else
            {
                var count = new Dictionary<string, int>();
                foreach (LapInstrument i in Tools)
                {
                    string kind = i != null ? ToolKind(i.Tool) : null;
                    if (kind == null) continue;
                    count[kind] = count.TryGetValue(kind, out int c) ? c + 1 : 1;
                    string name = kind + "_" + count[kind];
                    _anatT[name] = i;
                    tools.Add(new ProcedureTool { Name = name, Kind = kind, DiameterMm = i.ShaftRadius * 2000f });
                }
            }
            _anatInv = new ProcedureInventory { Structures = structures.ToArray(), Tools = tools.ToArray(), Effects = _anat.Effects ?? Array.Empty<string>() };
            Debug.Log("[Surgeo] Anatomy: " + structures.Count + " structures and " + tools.Count + " tools bound from " + from + " (tools: " + string.Join(", ", _anatT.Keys) + ").");
            return true;
        }

        static Vector3 V(float[] a, Vector3 fallback) => a != null && a.Length == 3 ? new Vector3(a[0], a[1], a[2]) : fallback;

        static float Length(Vector3[] line) { float l = 0f; for (int i = 1; i < line.Length; i++) l += Vector3.Distance(line[i - 1], line[i]); return l; }

        /// <summary>World points to the patient's frame.</summary>
        Vector3[] ToPatient(Vector3[] world)
        {
            var r = new Vector3[world.Length];
            for (int i = 0; i < r.Length; i++) r[i] = Patient != null ? Patient.InverseTransformPoint(world[i]) : world[i];
            return r;
        }

        /// <summary>The body's particles as they lie now (at the start: as built), in the patient's frame.</summary>
        /// <summary>A world tissue's surface points at rest, patient frame (option C).</summary>
        List<Vector3> PatientPoints(ITissue t)
        {
            var pts = new List<Vector3>(t.PointCount);
            for (int i = 0; i < t.PointCount; i++)
            {
                Vector3 w = t.RestPoint(i);
                pts.Add(Patient != null ? Patient.InverseTransformPoint(w) : w);
            }
            return pts;
        }

        List<Vector3> PatientPoints(SoftBodyObject body)
        {
            var pts = new List<Vector3>(body.State.ParticleCount);
            for (int i = 0; i < body.State.ParticleCount; i++)
            {
                Vector3 w = body.GetParticleWorldPosition(i);
                pts.Add(Patient != null ? Patient.InverseTransformPoint(w) : w);
            }
            return pts;
        }

        static readonly bool PlanStableNames = float.TryParse(SurgeoCommandLine.RawValue("-surgeo-plan-stable-names"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float psn) && psn > 0.5f;
        /// <summary>
        /// The centre of a scene object named like this (a soft body's particles, or a renderer's bounds), patient frame;
        /// "name@share": the point at that share of a structure bound already.
        /// </summary>
        Vector3? NamedCentre(string like)
        {
            int at = like.IndexOf('@');
            if (at > 0 && _anatS.TryGetValue(like.Substring(0, at), out PlanStructure bound) && bound.Line.Length > 0
                && float.TryParse(like.Substring(at + 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float share))
                return PlanRest(bound.Line, bound.Share(share), out _);
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                if (b != null && b.State != null && b.name.IndexOf(like, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Vector3 s = Vector3.zero; List<Vector3> p = PatientPoints(b);
                    foreach (Vector3 q in p) s += q;
                    return p.Count > 0 ? s / p.Count : (Vector3?)null;
                }
            // The renderers named like it, but not the splat draw objects the scene makes of them ("<name> (world splats)", "(splats)",
            // "(shadow)"): those have the bounds of the whole world's box, and which of two matches came first in the scene changed with
            // the objects present (the cystic artery's line ran from the other end in runs G to J, the clips landing mirrored). Of
            // the rest the shortest name, then by name: always the same one.
            // -surgeo-plan-stable-names 1; off, the first renderer found named like it (the old lookup)
            if (!PlanStableNames)
            {
                foreach (Renderer r in FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if (r != null && r.name.IndexOf(like, StringComparison.OrdinalIgnoreCase) >= 0)
                        return Patient != null ? Patient.InverseTransformPoint(r.bounds.center) : r.bounds.center;
                return null;
            }
            Renderer pick = null;
            foreach (Renderer r in FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (r == null || r.name.IndexOf(like, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (r.name.EndsWith(" (world splats)") || r.name.EndsWith(" (splats)") || r.name.EndsWith(" (shadow)")) continue;
                if (pick == null || r.name.Length < pick.name.Length || (r.name.Length == pick.name.Length && string.CompareOrdinal(r.name, pick.name) < 0)) pick = r;
            }
            if (pick != null) return Patient != null ? Patient.InverseTransformPoint(pick.bounds.center) : pick.bounds.center;
            return null;
        }

        /// <summary>
        /// A centre line through the points: their main axis (power iteration on the covariance), the points cut in
        /// bins along it (2nd to 98th percentile) and each bin's mean, so the line follows a curved tube. Also the second
        /// axis (across a sheet) and the mean.
        /// </summary>
        static Vector3[] CentreLine(List<Vector3> pts, int bins, out Vector3 axis1, out Vector3 axis2, out Vector3 mean)
        {
            axis1 = Vector3.right; axis2 = Vector3.up; mean = Vector3.zero;
            if (pts.Count < 4) return pts.ToArray();
            foreach (Vector3 p in pts) mean += p;
            mean /= pts.Count;
            double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
            foreach (Vector3 p in pts) { Vector3 d = p - mean; xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z; yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z; }
            Vector3 Mul(Vector3 v) => new Vector3((float)(xx * v.x + xy * v.y + xz * v.z), (float)(xy * v.x + yy * v.y + yz * v.z), (float)(xz * v.x + yz * v.y + zz * v.z));
            Vector3 a = new Vector3(0.577f, 0.577f, 0.577f);
            for (int it = 0; it < 60; it++) { a = Mul(a); if (a.sqrMagnitude < 1e-30f) { a = Vector3.right; break; } a.Normalize(); }
            Vector3 b = Vector3.Cross(a, Mathf.Abs(a.x) < 0.9f ? Vector3.right : Vector3.up).normalized;
            for (int it = 0; it < 60; it++) { b = Mul(b); b -= Vector3.Dot(b, a) * a; if (b.sqrMagnitude < 1e-30f) { b = Vector3.Cross(a, Vector3.up).normalized; break; } b.Normalize(); }
            axis1 = a; axis2 = b;
            var ts = new List<float>(pts.Count);
            foreach (Vector3 p in pts) ts.Add(Vector3.Dot(p - mean, a));
            var sorted = new List<float>(ts); sorted.Sort();
            float lo = sorted[(int)(0.02f * (sorted.Count - 1))], hi = sorted[(int)(0.98f * (sorted.Count - 1))];
            var sum = new Vector3[bins]; var n = new int[bins];
            for (int i = 0; i < pts.Count; i++)
            {
                if (ts[i] < lo || ts[i] > hi) continue;
                int k = Mathf.Clamp((int)((ts[i] - lo) / Mathf.Max(1e-9f, hi - lo) * bins), 0, bins - 1);
                sum[k] += pts[i]; n[k]++;
            }
            var line = new List<Vector3>(bins);
            for (int k = 0; k < bins; k++) if (n[k] > 0) line.Add(sum[k] / n[k]);
            return line.ToArray();
        }

        /// <summary>A line along a sheet's main axis at share f across it (its second axis, 5th to 95th percentile).</summary>
        static Vector3[] SheetLine(List<Vector3> pts, Vector3 a, Vector3 b, Vector3 mean, float f)
        {
            var across = new List<float>(pts.Count);
            foreach (Vector3 p in pts) across.Add(Vector3.Dot(p - mean, b));
            var sorted = new List<float>(across); sorted.Sort();
            float lo = sorted[(int)(0.05f * (sorted.Count - 1))], hi = sorted[(int)(0.95f * (sorted.Count - 1))];
            float at = Mathf.Lerp(lo, hi, f), band = Mathf.Max(0.0015f, 0.12f * (hi - lo));
            var near = new List<Vector3>();
            for (int i = 0; i < pts.Count; i++) if (Mathf.Abs(across[i] - at) <= band) near.Add(pts[i]);
            List<Vector3> on = near.Count >= 4 ? near : pts;
            Vector3[] line = CentreLine(on, 8, out _, out _, out _);
            if (line.Length < 2) return line;
            // out past both edges of the sheet (the bins stop at the 2nd and 98th percentile): a division along it
            // that stopped short left the sheet whole at its ends (gastrosplenic ligament: 11 incisions, 1 piece, w7spl)
            Vector3 dir = (line[line.Length - 1] - line[0]).normalized;
            float t0 = 0f, t1 = Vector3.Dot(line[line.Length - 1] - line[0], dir);
            foreach (Vector3 q in on) { float t = Vector3.Dot(q - line[0], dir); t0 = Mathf.Min(t0, t); t1 = Mathf.Max(t1, t); }
            var ext = new List<Vector3>(line.Length + 2);
            if (t0 < -1e-4f) ext.Add(line[0] + dir * (t0 - 0.002f));
            ext.AddRange(line);
            float tl = Vector3.Dot(line[line.Length - 1] - line[0], dir);
            if (t1 > tl + 1e-4f) ext.Add(line[0] + dir * (t1 + 0.002f));
            return ext.ToArray();
        }
    }
}

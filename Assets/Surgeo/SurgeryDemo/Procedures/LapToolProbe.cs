using System.Collections.Generic;
using System.IO;
using System.Text;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// Measures where the laparoscopic instruments go during the scripted operation (player flag -surgeo-lap-tool-check
    /// [folder]). Every physics step it samples each instrument on the tray's list along its axis (5 mm apart, from the
    /// handle to the tip) and counts, with the sides of <see cref="ScopeClearance.Where"/> (inside a closed organ or
    /// behind the lining is tissue):
    ///   * in tissue: a point of an instrument in a port, past the wall (after its first point in the gas, at most 6 cm
    ///     past the pivot) and more than 8 mm from the tip, in tissue (an organ, the wall);
    ///   * in a soft body: such a point within the skin of a soft body's surface (the gall bladder, a duct, the bowel),
    ///     more than 15 mm from the tip (the jaws work on them);
    ///   * in the cavity outside its port: a point of an instrument in no port, or of the outside part of one in a port
    ///     (more than 3 cm out from the pivot), in the gas: a shaft swung through the wall or the patient.
    /// The organs and the lining give way to the shafts (<see cref="OrganGive"/>): it also logs how often and how far
    /// they were pushed and the most tissue left in a shaft after the push (what the picture shows; the counts above are
    /// against the organs as built), and two things the push cannot mend:
    ///   * deep under the lining: a shaft point under the lining farther than OrganGive.LiningDepth from it, split into
    ///     in a closed gap (within 6 mm of an organ's surface: a gap between organs the lining's voxels closed, where no
    ///     lining is there to see and the organs round it give way) and in the wall (farther from every surface);
    ///   * in the wall past its cannula: of an instrument in a port, the shaft between the cannula's end (Trocar.Inside
    ///     past the pivot) and where it leaves the wall (its first point in the gas, on a surface or in an organ), more
    ///     than 5 mm (the shaft comes out of the lining away from the cannula);
    ///   * cannulas showing less than 10 mm in the gas: of an instrument out of its cannula's end, how much of the
    ///     cannula lies past where its axis leaves the wall (less: the instrument seems to come out of the lining).
    /// The Veress needle (it goes in without a port) is not counted. Writes lap_tool_check.csv (one row per instrument
    /// and step with a count) and logs, at the end of every step of the operation and at the end, the physics steps
    /// with a count and the most shaft (mm) in each class.
    /// </summary>
    public sealed class LapToolProbe : MonoBehaviour
    {
        public LapSurgeonBase Surgeon;
        public float Spacing = 0.005f;
        public string OutputFolder;

        sealed class Tally
        {
            public int StepsInTissue, StepsInSoft, StepsOutside, StepsUnknown, StepsChecked, StepsLeft, StepsPushed, StepsLiningPushed, StepsLiningLeft, StepsDeep, StepsPast, StepsGap, StepsSight, StepsShort;
            public float LeastShow = float.MaxValue;
            public string LeastShowTool = "";
            public float WorstTissue, WorstSoft, WorstOutside, WorstLeft, WorstPush, WorstLiningPush, WorstLiningLeft, WorstDeep, WorstPast, WorstGap;
            public string WorstPastTool = "";
            public string WorstTissueTool = "", WorstSoftTool = "", WorstOutsideTool = "";
            public void Add(Tally t)
            {
                StepsInTissue += t.StepsInTissue; StepsInSoft += t.StepsInSoft; StepsOutside += t.StepsOutside; StepsUnknown += t.StepsUnknown; StepsChecked += t.StepsChecked;
                StepsLeft += t.StepsLeft; StepsPushed += t.StepsPushed; WorstLeft = Mathf.Max(WorstLeft, t.WorstLeft); WorstPush = Mathf.Max(WorstPush, t.WorstPush);
                StepsLiningPushed += t.StepsLiningPushed; StepsLiningLeft += t.StepsLiningLeft; StepsDeep += t.StepsDeep; StepsPast += t.StepsPast; StepsGap += t.StepsGap; WorstGap = Mathf.Max(WorstGap, t.WorstGap); StepsSight += t.StepsSight;
                WorstLiningPush = Mathf.Max(WorstLiningPush, t.WorstLiningPush); WorstLiningLeft = Mathf.Max(WorstLiningLeft, t.WorstLiningLeft); WorstDeep = Mathf.Max(WorstDeep, t.WorstDeep);
                if (t.WorstPast > WorstPast) { WorstPast = t.WorstPast; WorstPastTool = t.WorstPastTool; }
                StepsShort += t.StepsShort;
                if (t.LeastShow < LeastShow) { LeastShow = t.LeastShow; LeastShowTool = t.LeastShowTool; }
                if (t.WorstTissue > WorstTissue) { WorstTissue = t.WorstTissue; WorstTissueTool = t.WorstTissueTool; }
                if (t.WorstSoft > WorstSoft) { WorstSoft = t.WorstSoft; WorstSoftTool = t.WorstSoftTool; }
                if (t.WorstOutside > WorstOutside) { WorstOutside = t.WorstOutside; WorstOutsideTool = t.WorstOutsideTool; }
            }
            static string Mm(float m) => (m * 1000f).ToString("0");
            public string Line() =>
                "organs pushed aside " + StepsPushed + " (most " + Mm(WorstPush) + " mm), tissue left in a shaft after the push " + StepsLeft + " (more than 1 mm; most " + Mm(WorstLeft) + " mm); organs put off the camera's line of sight " + StepsSight + "; writes easing an organ back before giving it back (all steps) " + OrganGive.EasedBack + "; pushes whose need grew more than 3 mm in a frame (all steps) " + OrganGive.SuddenNeeds + " (most " + Mm(OrganGive.SuddenNeedMost) + " mm); " +
                "lining pushed " + StepsLiningPushed + " (most " + Mm(WorstLiningPush) + " mm), lining left in a shaft " + StepsLiningLeft + " (more than 1 mm; most " + Mm(WorstLiningLeft) + " mm); " +
                "deep under the lining: in a closed gap " + StepsGap + " (most " + Mm(WorstGap) + " mm), in the wall " + StepsDeep + " (most " + Mm(WorstDeep) + " mm); in the wall past its cannula " + StepsPast + " (more than 5 mm; most " + Mm(WorstPast) + " mm" + (WorstPastTool.Length > 0 ? ", " + WorstPastTool : "") + "); " +
                "cannulas showing less than 10 mm in the gas " + StepsShort + " (least " + (LeastShow < float.MaxValue ? Mm(LeastShow) + " mm" + (LeastShowTool.Length > 0 ? ", " + LeastShowTool : "") : "none measured") + "); against the organs as built: " +
                "in tissue " + StepsInTissue + " (most " + (WorstTissue * 1000f).ToString("0") + " mm" + (WorstTissueTool.Length > 0 ? ", " + WorstTissueTool : "") + "), " +
                "in a soft body " + StepsInSoft + " (most " + (WorstSoft * 1000f).ToString("0") + " mm" + (WorstSoftTool.Length > 0 ? ", " + WorstSoftTool : "") + "), " +
                "in the cavity outside a port " + StepsOutside + " (most " + (WorstOutside * 1000f).ToString("0") + " mm" + (WorstOutsideTool.Length > 0 ? ", " + WorstOutsideTool : "") + "); " +
                StepsChecked + " steps checked, " + StepsUnknown + " with the cavity not known";
        }

        Tally _step = new Tally(), _total = new Tally();
        int _phase = -1;
        string _phaseName = "";
        StreamWriter _csv;
        bool _done;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            if (!SurgeoCommandLine.Has("-surgeo-lap-tool-check")) return;
            LapSurgeonBase surgeon = FindAnyObjectByType<LapSurgeonBase>();
            if (surgeon == null) { Debug.LogWarning("Surgeo: -surgeo-lap-tool-check: no laparoscopic surgeon in the scene."); return; }
            var probe = surgeon.gameObject.AddComponent<LapToolProbe>();
            probe.Surgeon = surgeon;
            string folder = SurgeoCommandLine.RawValue("-surgeo-lap-tool-check");
            probe.OutputFolder = string.IsNullOrEmpty(folder) || folder.StartsWith("-") ? Application.persistentDataPath : folder;
            Debug.Log("[Surgeo] Tool probe on (" + probe.OutputFolder + ").");
            var surface = surgeon.gameObject.AddComponent<LapSurfaceProbe>();
            surface.Surgeon = surgeon;
            surface.OutputFolder = probe.OutputFolder;
            var jump = surgeon.gameObject.AddComponent<LapJumpProbe>();
            jump.Surgeon = surgeon;
            jump.OutputFolder = probe.OutputFolder;
        }

        void Start()
        {
            try
            {
                Directory.CreateDirectory(OutputFolder);
                _csv = new StreamWriter(Path.Combine(OutputFolder, "lap_tool_check.csv"), false, new UTF8Encoding(false));
                _csv.WriteLine("time,step,tool,in_tissue_mm,in_soft_mm,outside_mm,tx,ty,tz,sx,sy,sz,ox,oy,oz,pivot_x,pivot_y,pivot_z,tip_x,tip_y,tip_z,tissue_part");
            }
            catch (System.Exception e) { Debug.LogWarning("[Surgeo] Tool probe: no csv (" + e.Message + ")."); }
        }

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                long cost = FrameCost.Begin();
                Probe();
                FrameCost.End("Tool probe", cost);
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapToolProbe FixedUpdate", fcStart); }
        }

        void Probe()
        {
            if (Surgeon == null || _done) return;
            if (!Surgeon.ScriptedRunActive)
            {
                if (Surgeon.ScriptedRunFinished) Finish();
                return;
            }
            if (Surgeon.PhaseIndex != _phase) { Flush(); _phase = Surgeon.PhaseIndex; _phaseName = Surgeon.Phase; }
            ScopeClearance clear = Surgeon.Director != null ? Surgeon.Director.Clearance : null;
            if (clear == null) return;
            _step.StepsChecked++;
            if (!clear.GasKnown) { _step.StepsUnknown++; return; }
            bool tissue = false, soft = false, outside = false, deep = false, past = false, gap = false, shortCannula = false;
            OrganGive give0 = Surgeon.Give;
            float liningDepth = give0 != null ? give0.LiningDepth : 0.012f;
            foreach (LapInstrument inst in Surgeon.Tools)
            {
                if (inst == null || !inst.gameObject.activeInHierarchy || inst.Tool == LapTool.VeressNeedle || inst.Tip == null) continue;
                Measure(inst, clear, out float inTissue, out float inSoft, out float outsideMm, out Vector3 firstT, out Vector3 firstS, out Vector3 firstO);
                MeasureWall(inst, clear, liningDepth, out float deepMm, out float gapMm, out float pastMm, out float showMm);
                if (!float.IsNaN(showMm))
                {
                    if (showMm < 0.01f) shortCannula = true;
                    if (showMm < _step.LeastShow) { _step.LeastShow = showMm; _step.LeastShowTool = inst.name; }
                }
                if (deepMm > 0f) { deep = true; _step.WorstDeep = Mathf.Max(_step.WorstDeep, deepMm); }
                if (gapMm > 0f) { gap = true; _step.WorstGap = Mathf.Max(_step.WorstGap, gapMm); }
                if (pastMm > 0.005f) { past = true; if (pastMm > _step.WorstPast) { _step.WorstPast = pastMm; _step.WorstPastTool = inst.name; } }
                if (inTissue > 0f) { tissue = true; if (inTissue > _step.WorstTissue) { _step.WorstTissue = inTissue; _step.WorstTissueTool = inst.name; } }
                if (inSoft > 0f) { soft = true; if (inSoft > _step.WorstSoft) { _step.WorstSoft = inSoft; _step.WorstSoftTool = inst.name; } }
                if (outsideMm > 0f) { outside = true; if (outsideMm > _step.WorstOutside) { _step.WorstOutside = outsideMm; _step.WorstOutsideTool = inst.name; } }
                if ((inTissue > 0f || inSoft > 0f || outsideMm > 0f) && _csv != null)
                {
                    Transform patient = Surgeon.Director.Patient;
                    string P(Vector3 w, bool has)
                    {
                        if (!has) return ",,";
                        Vector3 c = patient != null ? patient.InverseTransformPoint(w) : w;
                        return c.x.ToString("F4") + "," + c.y.ToString("F4") + "," + c.z.ToString("F4");
                    }
                    _csv.WriteLine(Time.time.ToString("F2") + "," + _phase + "," + inst.name.Replace(',', ' ') + "," + (inTissue * 1000f).ToString("F0") + "," + (inSoft * 1000f).ToString("F0") + "," + (outsideMm * 1000f).ToString("F0") + "," +
                                   P(firstT, inTissue > 0f) + "," + P(firstS, inSoft > 0f) + "," + P(firstO, outsideMm > 0f) + "," + P(inst.Port != null ? inst.Port.transform.position : Vector3.zero, inst.Port != null) + "," + P(inst.Tip.position, true) + "," +
                                   (inTissue > 0f ? clear.OrganAt(firstT).Replace(',', ' ') : ""));
                }
            }
            OrganGive give = Surgeon.Give;
            if (give != null && give.isActiveAndEnabled)
            {
                if (give.LargestPush > 0.0005f) _step.StepsPushed++;
                if (give.LargestLeft > 0.001f) _step.StepsLeft++;
                _step.WorstPush = Mathf.Max(_step.WorstPush, give.LargestPush);
                _step.WorstLeft = Mathf.Max(_step.WorstLeft, give.LargestLeft);
                if (give.SightPushing) _step.StepsSight++;
                if (give.LargestLiningPush > 0.0005f) _step.StepsLiningPushed++;
                if (give.LargestLiningLeft > 0.001f) _step.StepsLiningLeft++;
                _step.WorstLiningPush = Mathf.Max(_step.WorstLiningPush, give.LargestLiningPush);
                _step.WorstLiningLeft = Mathf.Max(_step.WorstLiningLeft, give.LargestLiningLeft);
            }
            if (deep) _step.StepsDeep++;
            if (gap) _step.StepsGap++;
            if (past) _step.StepsPast++;
            if (shortCannula) _step.StepsShort++;
            if (tissue) _step.StepsInTissue++;
            if (soft) _step.StepsInSoft++;
            if (outside) _step.StepsOutside++;
        }

        /// <summary>The shaft (m) of one instrument in each class now, and the first point counted in each (world, from the handle).</summary>
        void Measure(LapInstrument inst, ScopeClearance clear, out float inTissue, out float inSoft, out float outside, out Vector3 firstT, out Vector3 firstS, out Vector3 firstO)
        {
            inTissue = inSoft = outside = 0f;
            firstT = firstS = firstO = inst.Tip.position;
            Vector3 root = inst.transform.position, tip = inst.Tip.position;
            float length = Vector3.Distance(root, tip);
            if (length < 1e-4f) return;
            Vector3 axis = (tip - root) / length;
            Trocar port = inst.Port;
            Vector3 pivot = port != null ? port.transform.position : Vector3.zero;
            bool pastWall = false;
            int n = Mathf.Max(1, Mathf.CeilToInt(length / Spacing));
            for (int i = 0; i <= n; i++)
            {
                float t = length * i / n;
                Vector3 p = root + axis * t;
                float fromTip = length - t;
                int where = clear.Where(p);
                if (port == null)
                {
                    if (where == 0) { if (outside == 0f) firstO = p; outside += Spacing; }
                    continue;
                }
                float depth = Vector3.Dot(p - pivot, axis);
                if (depth < -0.03f)
                {
                    if (where == 0) { if (outside == 0f) firstO = p; outside += Spacing; }
                    continue;
                }
                if (depth <= 0f) continue;
                if (!pastWall)
                {
                    if (where == 0) pastWall = true;
                    else if (depth < 0.06f) continue;
                    else pastWall = true;
                }
                if (where == 2 && fromTip > 0.008f) { if (inTissue == 0f) firstT = p; inTissue += Spacing; }
                else if (where == 0 && fromTip > 0.015f && clear.SoftClearance(p, 0.002f) <= 0f) { if (inSoft == 0f) firstS = p; inSoft += Spacing; }
            }
        }

        /// <summary>
        /// Of an instrument in a port: the shaft deep under the lining (m: in tissue, in no organ, farther than depth from
        /// the lining; from its first point in the gas to the tip) in the wall and in a closed gap between organs, the
        /// shaft in the wall past the cannula's end (m), and how much of the cannula shows past the wall (m; NaN when the
        /// instrument is not out of its cannula).
        /// </summary>
        void MeasureWall(LapInstrument inst, ScopeClearance clear, float depth, out float deep, out float gap, out float past, out float show)
        {
            deep = gap = past = 0f;
            show = float.NaN;
            Trocar port = inst.Port;
            if (port == null || port.Insertion < 0.999f) return;
            Vector3 pivot = port.transform.position, axis = inst.transform.forward;
            float len = Vector3.Dot(inst.Tip.position - pivot, axis);
            if (len <= port.Inside + 0.005f) return;
            // Where the shaft leaves the wall: its first point not in the wall (in the gas, on a surface, in an organ).
            float gas = -1f;
            for (float t = 0.005f; t < Mathf.Min(len, 0.08f); t += 0.0025f)
            {
                Vector3 q = pivot + axis * t;
                if (clear.Where(q) != 2 || clear.OrganAt(q).Length > 0) { gas = t; break; }
            }
            if (gas < 0f) gas = Mathf.Min(len, 0.08f);
            past = Mathf.Max(0f, gas - port.Inside);
            show = port.Inside - gas;
            for (float t = gas; t <= len; t += Spacing)
            {
                Vector3 p = pivot + axis * t;
                if (clear.Where(p) != 2 || clear.OrganAt(p).Length > 0 || clear.UnderLining(p, depth)) continue;
                if (clear.Distance(p, 0.01f) <= 0.006f) gap += Spacing; else deep += Spacing;
            }
        }

        void Flush()
        {
            if (_phase < 0) return;
            Debug.Log("[Surgeo] Tool probe step " + _phase + " '" + _phaseName + "': " + _step.Line() + ".");
            _total.Add(_step);
            _step = new Tally();
        }

        void Finish()
        {
            if (_done) return;
            _done = true;
            Flush();
            string moves = Surgeon != null ? "; moves round tissue " + Surgeon.MovesAround + ", moves with no clear way " + Surgeon.MovesBlocked + (Surgeon.StraightPaths ? " (old straight paths)" : "") : "";
            Debug.Log("[Surgeo] Tool probe total: " + _total.Line() + moves + ".");
            if (_csv != null) { _csv.Flush(); _csv.Dispose(); _csv = null; }
        }

        void OnDestroy() => Finish();
        void OnApplicationQuit() => Finish();
    }
}

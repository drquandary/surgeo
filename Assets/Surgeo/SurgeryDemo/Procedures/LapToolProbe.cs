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
    /// The organs give way to the shafts (<see cref="OrganGive"/>): it also logs how often and how far they were pushed
    /// and the most tissue left in a shaft after the push (what the picture shows; the counts above are against the
    /// organs as built). The Veress needle (it goes in without a port) is not counted. Writes lap_tool_check.csv (one row per instrument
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
            public int StepsInTissue, StepsInSoft, StepsOutside, StepsUnknown, StepsChecked, StepsLeft, StepsPushed;
            public float WorstTissue, WorstSoft, WorstOutside, WorstLeft, WorstPush;
            public string WorstTissueTool = "", WorstSoftTool = "", WorstOutsideTool = "";
            public void Add(Tally t)
            {
                StepsInTissue += t.StepsInTissue; StepsInSoft += t.StepsInSoft; StepsOutside += t.StepsOutside; StepsUnknown += t.StepsUnknown; StepsChecked += t.StepsChecked;
                StepsLeft += t.StepsLeft; StepsPushed += t.StepsPushed; WorstLeft = Mathf.Max(WorstLeft, t.WorstLeft); WorstPush = Mathf.Max(WorstPush, t.WorstPush);
                if (t.WorstTissue > WorstTissue) { WorstTissue = t.WorstTissue; WorstTissueTool = t.WorstTissueTool; }
                if (t.WorstSoft > WorstSoft) { WorstSoft = t.WorstSoft; WorstSoftTool = t.WorstSoftTool; }
                if (t.WorstOutside > WorstOutside) { WorstOutside = t.WorstOutside; WorstOutsideTool = t.WorstOutsideTool; }
            }
            public string Line() =>
                "organs pushed aside " + StepsPushed + " (most " + (WorstPush * 1000f).ToString("0") + " mm), tissue left in a shaft after the push " + StepsLeft + " (more than 1 mm; most " + (WorstLeft * 1000f).ToString("0") + " mm); against the organs as built: " +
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
            bool tissue = false, soft = false, outside = false;
            foreach (LapInstrument inst in Surgeon.Tools)
            {
                if (inst == null || !inst.gameObject.activeInHierarchy || inst.Tool == LapTool.VeressNeedle || inst.Tip == null) continue;
                Measure(inst, clear, out float inTissue, out float inSoft, out float outsideMm, out Vector3 firstT, out Vector3 firstS, out Vector3 firstO);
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
            }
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

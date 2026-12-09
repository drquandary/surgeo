using System;
using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    // -surgeo-lap-clip-seen 1 (LapSurgeonBase.Approach.cs, off by default). Two things for the scripted surgeon:
    // (1) SeenNow / SeenFrom: is a point (the jaws' far end, the place a clip closes on) seen by the scope? The same measure as the
    //     self-check (w) action_view (ViewTest, DissectWorld.ToolChecks.cs): inside the round picture, and a line from the lens to a little
    //     short of the point meeting no tool (the tool's own working end left out), no drawn static surface and no 2 or more particles of
    //     one organ (the tissue the jaws close on may be left out). The surgeon closes a clip only when both are seen.
    // (2) NoteActionNotDone: run K4 (12-09) had no action_view line at all, so (w) read "n/a": (w) is written only from ClipOrgan and the
    //     cuts, and every clip and cut of K4 was refused (the jaws stopped 20 to 34 mm short). With the switch on (and the tool checks on),
    //     a clip or cut the plan gave up on is counted too, as action '<action> not done' (off screen, by the plan's reason), so (w) FAILs
    //     instead of reading n/a.
    // Reading only; nothing in the simulation changes.
    public sealed partial class DissectWorld
    {
        readonly List<TcCap> _seenCaps = new List<TcCap>();

        /// <summary>The far end of a tool's jaws, as the self-check (w) tests it.</summary>
        public Vector3 SeenJawEnd(LapInstrument li) => li != null && li.Tip != null ? JawEnd(li) : Vector3.zero;

        /// <summary>
        /// True when the scope's camera sees the point now: in front of the lens, inside the round picture, and SeenFrom its lens. why: what
        /// keeps it from view ("" when seen).
        /// </summary>
        public bool SeenNow(LapInstrument tool, Vector3 p, int skipOrgan, float spare, out string why)
        {
            if (!CensusCamera(out Camera cam, out float mask)) { why = "no scope camera in view"; return false; }
            Vector3 vp = cam.WorldToViewportPoint(p);
            if (vp.z <= cam.nearClipPlane) { why = "behind the lens"; return false; }
            float w = cam.pixelWidth, h = cam.pixelHeight, dx = (vp.x - 0.5f) * w, dy = (vp.y - 0.5f) * h, rr = 0.5f * mask * h;
            if (dx * dx + dy * dy > rr * rr) { why = "outside the round image (" + (Mathf.Sqrt(dx * dx + dy * dy) / Mathf.Max(1f, rr) * 100f).ToString("0") + " % of its radius)"; return false; }
            return SeenFrom(cam.transform.position, p, tool, skipOrgan, spare, out why);
        }

        /// <summary>
        /// True when the line from eye to spare short of p meets no tool (the tool's own working end left out; its shaft counts), no drawn
        /// static surface and no 2 or more particles of one organ (skipOrgan left out; -1: none). why: what is on the line ("" when clear).
        /// </summary>
        public bool SeenFrom(Vector3 eye, Vector3 p, LapInstrument tool, int skipOrgan, float spare, out string why)
        {
            why = "";
            Vector3 dir = p - eye; float len = dir.magnitude;
            if (len < spare + 0.002f) return true;
            dir /= len;
            Vector3 a = eye + dir * Mathf.Min(0.005f, 0.5f * len), b = p - dir * spare;
            TcGather(_seenCaps, false);
            foreach (TcCap c in _seenCaps)
            {
                if (c.Li == tool && c.Jaws) continue;
                if (SegSegDist(a, b, c.A, c.B) < c.R) { why = "tool " + c.Tool + " (" + Part(c) + ")"; return false; }
            }
            if (StaticSplatRenderer.StaticDepthOrgans > 0 && StaticSplatRenderer.StaticFirstAlong(a, b, 0.0015f, 0.0005f, null, out string so, out Vector3 sat))
            { why = "static " + so + " " + ((sat - eye).magnitude * 1000f).ToString("0") + " mm from the lens"; return false; }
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
                        if (oi < 0 || oi == skipOrgan) continue;
                        Vector3 q = x[i];
                        if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) continue;
                        float t = Mathf.Clamp01(Vector3.Dot(q - a, seg) / l2);
                        float pr = (_info[i] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                        if ((q - (a + seg * t)).sqrMagnitude >= pr * pr) continue;
                        if (hits == null) hits = new Dictionary<int, int>();
                        hits.TryGetValue(oi, out int k); hits[oi] = ++k;
                        if (k > most) { most = k; mostOrgan = oi; }
                    }
                    if (most >= 2) { why = "world " + CleanName(OrganName(mostOrgan)) + " (" + most + " particles on the line)"; return false; }
                }
            }
            return true;
        }

        /// <summary>
        /// A clip or cut the plan gave up on (with the tool checks on): counted for (w) as action '&lt;action&gt; not done', off screen, by why;
        /// one INFO line. Nothing when the tool checks are off.
        /// </summary>
        public void NoteActionNotDone(string action, Vector3 at, int organ, string toolName, string why)
        {
            if (!ToolChecks || !_built) return;
            string tissue = CleanName(OrganName(organ));
            string tn = string.IsNullOrEmpty(toolName) ? "none" : toolName;
            string act = action + " not done";
            string key = act + "|" + tn;
            if (!_tcView.TryGetValue(key, out TcView v)) _tcView[key] = v = new TcView { Action = act, Tool = tn, Tissue = tissue };
            v.Actions++; v.Tested++; v.Off++;
            string by = string.IsNullOrEmpty(why) ? "not done" : why.Replace("'", "");
            if (by.Length > 160) by = by.Substring(0, 160);
            v.By.TryGetValue(by, out int c); v.By[by] = c + 1;
            if (_tcWhyLines++ < 40) Debug.Log("[Surgeo] SELFCHECK action_view_why step=" + _step + " action='" + act + "' tool='" + tn + "' tissue='" + tissue + "' off_screen by='" + by + "' INFO");
        }
    }
}

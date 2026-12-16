using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// "-surgeo-lap-grasp-servo 1" (default off; used by the authored grasp, -surgeo-lap-authored 1): the jaws' last approach
    /// is a closed loop on the moving tissue, as NVIDIA's scripted grasper does (i4h grasp_teacher.py, grasp_geometry.py):
    /// the authored pose brings the open jaws near; then every physics step the target surface point's LIVE place and its
    /// LIVE outward normal (the plane of the surface points within 4 mm of it, turned away from those within 15 mm) are
    /// read; the jaws go to a pre-grasp point 5 mm out along the normal and creep in along it, at most 1 mm a step and
    /// 0.1 mm a step inside 2 mm; they close only when the signed gap (the tip from the surface point, along the normal) is
    /// between -0.5 and 0 mm. Deeper than -0.5 mm (the tissue came at them): back to the pre-grasp point and again, at
    /// most 3 times. Before it moves, the target must face the port (its normal at least 0.25 toward the pivot) and lie
    /// at least 10 mm from the tissue's pins. Every pose goes through the guards (Through); a guard holding the jaws
    /// more than 1 mm off the creep's goal for 30 steps, or 6 s without a close, is a failure. Generic: no organ, case or
    /// step names. Logs start with "[Surgeo] Lap grasp-servo".
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly bool GraspServoOn = Arg1("-surgeo-lap-grasp-servo");
        const float ServoPreMm = 5f, ServoFastMm = 1f, ServoSlowMm = 0.1f, ServoSlowInsideMm = 2f;
        const float ServoCloseLoMm = -0.5f, ServoCloseHiMm = 0f, ServoAimMm = -0.25f;
        const float ServoFaceDot = 0.25f, ServoPinMm = 10f, ServoPatchMm = 4f, ServoSideMm = 15f, ServoSec = 6f;
        const int ServoBacks = 3, ServoStuckSteps = 30;

        bool _svOk;
        string _svWhy;
        bool _svAnnounced;

        /// <summary>The surface point's live place and outward normal (false when it is gone).</summary>
        static bool ServoNormal(ITissue t, int vi, List<int> patch, List<int> side, out Vector3 p, out Vector3 n)
        {
            p = Vector3.zero; n = Vector3.up;
            if (t == null || vi < 0 || vi >= t.PointCount || t.IsGone(vi)) return false;
            p = t.PointNow(vi);
            Vector3 cs = Vector3.zero; int ms = 0;
            foreach (int i in side) if (!t.IsGone(i)) { cs += t.PointNow(i); ms++; }
            cs = ms > 0 ? cs / ms : p;
            var q = new List<Vector3>();
            foreach (int i in patch) if (!t.IsGone(i)) q.Add(t.PointNow(i));
            Vector3 c = Vector3.zero;
            foreach (Vector3 v in q) c += v;
            if (q.Count >= 3)
            {
                c /= q.Count;
                // the patch's plane: the two largest directions of its spread (power iteration), the normal across them
                float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
                foreach (Vector3 v in q) { Vector3 d = v - c; xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z; yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z; }
                Func<Vector3, Vector3> C = v => new Vector3(xx * v.x + xy * v.y + xz * v.z, xy * v.x + yy * v.y + yz * v.z, xz * v.x + yz * v.y + zz * v.z);
                Vector3 e1 = new Vector3(0.57f, 0.61f, 0.55f);
                for (int k = 0; k < 24; k++) { Vector3 w = C(e1); if (w.sqrMagnitude < 1e-20f) break; e1 = w.normalized; }
                float l1 = Vector3.Dot(e1, C(e1));
                Vector3 e2 = Vector3.Cross(e1, Mathf.Abs(e1.x) < 0.9f ? Vector3.right : Vector3.up).normalized;
                for (int k = 0; k < 24; k++) { Vector3 w = C(e2) - l1 * Vector3.Dot(e1, e2) * e1; w -= Vector3.Dot(w, e1) * e1; if (w.sqrMagnitude < 1e-20f) break; e2 = w.normalized; }
                n = Vector3.Cross(e1, e2);
                if (n.sqrMagnitude < 1e-12f) n = p - cs;
            }
            else n = p - cs;
            n = n.normalized;
            if (Vector3.Dot(n, p - cs) < 0f) n = -n;
            return true;
        }

        /// <summary>Why the target cannot be grasped from the port (it faces away, or lies near a pin), or null.</summary>
        static string ServoRefuses(ITissue t, int vi, List<int> patch, List<int> side, Vector3 pivot, out float facing, out float pin)
        {
            facing = 0f; pin = float.MaxValue;
            if (!ServoNormal(t, vi, patch, side, out Vector3 p, out Vector3 n)) return "its target point is gone";
            facing = Vector3.Dot(n, (pivot - p).normalized);
            if (t is WorldTissue wt && wt.Pinned != null) foreach (Vector3 q in wt.Pinned) pin = Mathf.Min(pin, Vector3.Distance(q, t.RestPoint(vi)));
            if (facing < ServoFaceDot) return "its target point faces away from the port (normal " + facing.ToString("0.00") + " toward it, at least " + ServoFaceDot.ToString("0.00") + ")";
            if (pin < ServoPinMm * 0.001f) return "its target point is " + (pin * 1000f).ToString("0.0") + " mm from a pin (at least " + ServoPinMm.ToString("0") + ")";
            return null;
        }

        /// <summary>
        /// The closed-loop last approach on surface point vi of t: the pre-grasp point, the creep, the close window. Sets _svOk
        /// (the jaws are in the window, still open) or _svWhy.
        /// </summary>
        IEnumerator GraspServo(LapInstrument tool, Trocar port, ITissue t, int vi, float roll, string name)
        {
            _svOk = false; _svWhy = null;
            if (!_svAnnounced)
            {
                _svAnnounced = true;
                Debug.Log("[Surgeo] Lap grasp-servo: on (-surgeo-lap-grasp-servo 1): the authored grasp's last approach follows the live surface point along its live normal: pre-grasp " + ServoPreMm.ToString("0") + " mm out, creep "
                          + ServoFastMm.ToString("0.0") + " mm a step (" + ServoSlowMm.ToString("0.0") + " inside " + ServoSlowInsideMm.ToString("0") + " mm), close at a gap of " + ServoCloseLoMm.ToString("0.0") + ".." + ServoCloseHiMm.ToString("0.0") + " mm; the target must face the port and lie "
                          + ServoPinMm.ToString("0") + " mm from pins.");
            }
            var patch = new List<int>();
            var side = new List<int>();
            void Neighbours(int index)
            {
                patch.Clear();
                side.Clear();
                Vector3 center = t.RestPoint(index);
                for (int i = 0; i < t.PointCount; i++)
                {
                    float d = Vector3.Distance(t.RestPoint(i), center);
                    if (d <= ServoPatchMm * 0.001f) patch.Add(i);
                    if (d <= ServoSideMm * 0.001f) side.Add(i);
                }
            }
            Neighbours(vi);
            Vector3 pivot = port.transform.position;
            string no = ServoRefuses(t, vi, patch, side, pivot, out float facing, out float pin);
            // A deformed patch can turn edge-on. Stay within the original contact
            // patch in both configurations, applying the same pin and facing tests.
            if (no != null && !t.IsGone(vi) && facing < ServoFaceDot)
            {
                int best = -1;
                float score = float.NegativeInfinity;
                Vector3 center = t.PointNow(vi);
                foreach (int candidate in patch.ToArray())
                {
                    if (candidate == vi || t.IsGone(candidate)) continue;
                    float mm = Vector3.Distance(t.PointNow(candidate), center) * 1000f;
                    if (mm > ServoPatchMm) continue;
                    Neighbours(candidate);
                    if (ServoRefuses(t, candidate, patch, side, pivot, out float dot, out _) != null) continue;
                    float quality = dot - 0.08f * mm;
                    if (quality > score) { best = candidate; score = quality; }
                }
                if (best >= 0)
                {
                    Neighbours(best);
                    no = ServoRefuses(t, best, patch, side, pivot, out facing, out pin);
                    Debug.Log($"[Surgeo] Lap grasp-servo: {tool.name} local anchor {vi} -> {best}, facing {facing:F2}.");
                    vi = best;
                }
            }
            if (no != null) { _svWhy = no; Debug.LogWarning("[Surgeo] Lap grasp-servo: " + tool.name + " on " + name + ": " + no + "."); yield break; }
            Func<float, Vector3> along = g => { ServoNormal(t, vi, patch, side, out Vector3 p, out Vector3 n); return p + n * g; };
            yield return AuthoredGo(tool, port, () => along(ServoPreMm * 0.001f), 1.0f, roll, 0.0015f, "pre-grasp point " + ServoPreMm.ToString("0") + " mm out along the live normal of " + name);
            if (!_auOk) { _svWhy = "a guard held it " + (_auMiss * 1000f).ToString("0.0") + " mm short of the pre-grasp point"; yield break; }
            int backs = 0, stuck = 0, steps = 0;
            float gap = 0f;
            for (float e = 0f; e < ServoSec; e += Time.fixedDeltaTime)
            {
                while (Paused) yield return _wait;
                if (!ServoNormal(t, vi, patch, side, out Vector3 p, out Vector3 n)) { _svWhy = "the target point is gone"; yield break; }
                gap = Vector3.Dot(tool.Tip.position - p, n);
                if ((tool.Tip.position - p).sqrMagnitude <= 0.001f * 0.001f && gap >= ServoCloseLoMm * 0.001f && gap <= ServoCloseHiMm * 0.001f)
                {
                    facing = Vector3.Dot(n, (pivot - p).normalized);
                    if (facing < ServoFaceDot) { _svWhy = "target turned away before closure"; yield break; }
                    _svOk = true;
                    Debug.Log("[Surgeo] Lap grasp-servo: " + tool.name + " on " + name + ": in the close window after " + steps + " steps (gap " + (gap * 1000f).ToString("0.00") + " mm, " + backs + " back-offs, normal " + facing.ToString("0.00") + " toward the port, " + (pin < 1f ? (pin * 1000f).ToString("0") + " mm from a pin" : "no pins") + ").");
                    yield break;
                }
                if (gap < ServoCloseLoMm * 0.001f)
                {
                    if (++backs > ServoBacks) { _svWhy = "the jaws went more than " + (-ServoCloseLoMm).ToString("0.0") + " mm in " + backs + " times (gap " + (gap * 1000f).ToString("0.0") + " mm)"; yield break; }
                    Debug.Log("[Surgeo] Lap grasp-servo: " + tool.name + " " + (gap * 1000f).ToString("0.0") + " mm in: back to the pre-grasp point (" + backs + " of " + ServoBacks + ").");
                    yield return AuthoredGo(tool, port, () => along(ServoPreMm * 0.001f), 0.6f, roll, 0.0015f, "back to the pre-grasp point");
                    continue;
                }
                float stepMm = gap > ServoSlowInsideMm * 0.001f ? ServoFastMm : ServoSlowMm;
                float aim = Mathf.Max(ServoAimMm * 0.001f, gap - stepMm * 0.001f);
                Vector3 goal = p + n * aim;
                Through(tool, port, goal, roll);
                FollowHolds();
                steps++;
                stuck = Vector3.Distance(tool.Tip.position, goal) > 0.001f ? stuck + 1 : 0;
                if (stuck > ServoStuckSteps) { _svWhy = "a guard held the jaws " + (Vector3.Distance(tool.Tip.position, goal) * 1000f).ToString("0.0") + " mm off the creep's goal for " + ServoStuckSteps + " steps (gap " + (gap * 1000f).ToString("0.0") + " mm)"; yield break; }
                yield return _wait;
            }
            _svWhy = "no close in " + ServoSec.ToString("0") + " s (gap " + (gap * 1000f).ToString("0.0") + " mm)";
        }
    }
}

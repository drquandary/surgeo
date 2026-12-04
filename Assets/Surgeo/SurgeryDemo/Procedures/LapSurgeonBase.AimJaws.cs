using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// -surgeo-lap-aim-jaws 1 (off by default): the viewer sees each clip go on and each cut made. While a clip applier (or a tie) closes
    /// and while scissors cut, the scope looks at the instrument's jaws (its Tip, the working point between the jaws), not the general area,
    /// from 40 to 60 mm, from a lens place whose line to the jaws is clear: of the lens places the camera port can reach (the scope's shaft
    /// within the director's cone round the port's inward direction, the lens deep enough past the pivot, 15 mm from tissue, else 4 mm),
    /// those that have the jaws in the oblique view's picture are scored (the wanted distance, the jaws near the middle of the picture, the
    /// jaws seen from the side rather than along their shaft, near the lens place in use), and their lines of sight to the jaws are tested
    /// best first: against the other instruments' shafts and this instrument's own shaft as it will lie at the jaws (from its port), against
    /// the static surfaces (the clearance field) and the world's particles, all but the last 8 mm (the jaws and the tissue in them). The
    /// first clear one is held (LapDirector.ForceLens: no pose search, no switching between shots) from the instrument's approach until it
    /// backs off; none clear within 60 mm: up to 90 mm (pulled back); none clear at all: the clearest. The move there is the director's
    /// limited turn and slide (no jump). Before the jaws close the scope is given up to 2 s to arrive and the line is checked from where
    /// the lens is to where the jaws are (one new lens place if it is blocked); after they close the view is held still for 1 s.
    /// Log: "[Surgeo] Lap scope: aim at &lt;tool&gt; jaws: clear|blocked by X; ...". Off: nothing here runs (every hook returns at once).
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        public static readonly bool AimJawsOn = SurgeoCommandLine.RawValue("-surgeo-lap-aim-jaws") == "1";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AimJawsAnnounce()
        {
            if (AimJawsOn) Debug.Log("[Surgeo] Lap scope: aim at the jaws on (-surgeo-lap-aim-jaws 1): the scope holds one clear view of the clip applier's and the scissors' jaws, 40 to 60 mm off, from their approach until they back off; 1 s still after each close.");
        }

        const float JawsWant = 0.05f, JawsNear = 0.04f, JawsFar = 0.06f, JawsBack = 0.09f, JawsMin = 0.03f;
        /// <summary>The last part of the line of sight not tested (the jaws themselves and the tissue between them).</summary>
        const float JawsSightNear = 0.008f;
        /// <summary>The lens clearance wanted (the director's tier 1) and the least taken (its tier 2).</summary>
        const float JawsLensFloor = 0.015f, JawsLensMin = 0.004f;
        /// <summary>The longest a window may stay open (game s): a coroutine that ended early does not leave the lens held.</summary>
        const float JawsTimeout = 40f;

        LapInstrument _jawsTool;
        Trocar _jawsPort;
        Vector3 _jawsPoint, _jawsLens;
        string _jawsWhat;
        bool _jawsOn, _jawsRepicked;
        float _jawsSince;

        static string JawsToolName(LapInstrument t) => t != null ? t.name : "the instrument";

        /// <summary>A window opens: the scope's lens place for the jaws at the point jaws (world, where they will close), held from now.</summary>
        protected void JawsViewBegin(LapInstrument tool, Trocar port, Vector3 jaws, string what)
        {
            if (!AimJawsOn || Director == null || tool == null || CameraPort == null || Director.Endoscope == null || Director.Endoscope.Tip == null) return;
            _jawsTool = tool; _jawsPort = port; _jawsPoint = jaws; _jawsWhat = what; _jawsOn = true; _jawsRepicked = false; _jawsSince = Time.time;
            string how = JawsPick(jaws, out Vector3 lens, out string status);
            _jawsLens = lens;
            Director.ForceLens(lens);
            Scope(jaws, Mathf.Max(0.02f, (lens - jaws).magnitude));
            Debug.Log("[Surgeo] Lap scope: aim at " + JawsToolName(tool) + " jaws: " + status + "; planned for " + what + ": " + how + ".");
        }

        /// <summary>With the jaws in place, before they close: the scope given up to 2 s to arrive, the line from the lens to the jaws checked (one new place if blocked), logged.</summary>
        protected IEnumerator JawsViewClose()
        {
            if (!_jawsOn || _jawsTool == null || Director == null || Director.Endoscope == null || Director.Endoscope.Tip == null) yield break;
            yield return JawsSettle(2f);
            Vector3 jaws = _jawsTool.Tip != null ? _jawsTool.Tip.position : _jawsPoint;
            _jawsPoint = jaws;
            Vector3 lens = Director.Endoscope.Tip.position;
            bool clear = JawsSight(lens, jaws, true, out string by, out _) < 0f;
            if (!clear && !_jawsRepicked)
            {
                _jawsRepicked = true;
                Debug.Log("[Surgeo] Lap scope: aim at " + JawsToolName(_jawsTool) + " jaws: blocked by " + by + " with the jaws in place; a new lens place is looked for.");
                string how = JawsPick(jaws, out Vector3 l2, out string st2);
                _jawsLens = l2;
                Director.ForceLens(l2);
                Debug.Log("[Surgeo] Lap scope: aim at " + JawsToolName(_jawsTool) + " jaws: " + st2 + "; again for " + _jawsWhat + ": " + how + ".");
                yield return JawsSettle(2f);
                jaws = _jawsTool.Tip != null ? _jawsTool.Tip.position : _jawsPoint;
                lens = Director.Endoscope.Tip.position;
                clear = JawsSight(lens, jaws, true, out by, out _) < 0f;
            }
            Debug.Log("[Surgeo] Lap scope: aim at " + JawsToolName(_jawsTool) + " jaws: " + (clear ? "clear" : "blocked by " + by) + "; with the jaws in place, before they close (" + _jawsWhat + "): lens " + ((lens - jaws).magnitude * 1000f).ToString("0") +
                      " mm from the jaws, " + ((lens - _jawsLens).magnitude * 1000f).ToString("0") + " mm from the place held, " + JawsInPicture(jaws) + ".");
        }

        /// <summary>After the jaws close: the view held still for about 1 s.</summary>
        protected IEnumerator JawsViewHold()
        {
            if (!_jawsOn) yield break;
            yield return Wait(1f);
        }

        /// <summary>The window ends: the director searches its own poses again.</summary>
        protected void JawsViewEnd()
        {
            if (!_jawsOn) return;
            _jawsOn = false; _jawsTool = null; _jawsPort = null;
            if (Director != null) Director.ClearForcedLens();
        }

        /// <summary>Each LateUpdate (before the aim is followed): the aim on the jaws, the planned point until the tip comes within 30 mm of it, the tip from 10 mm.</summary>
        void AimJawsFollow()
        {
            if (!_jawsOn) return;
            if (_jawsTool == null || Time.time - _jawsSince > JawsTimeout)
            {
                Debug.Log("[Surgeo] Lap scope: aim at the jaws: the window for " + _jawsWhat + " ended without its end (" + (_jawsTool == null ? "no instrument" : "over " + JawsTimeout.ToString("0") + " s") + "); the lens is let go.");
                JawsViewEnd();
                return;
            }
            Vector3 p = _jawsPoint;
            if (_jawsTool.Tip != null)
            {
                Vector3 tip = _jawsTool.Tip.position;
                float w = Mathf.Clamp01(1f - ((tip - _jawsPoint).magnitude - 0.01f) / 0.02f);
                p = Vector3.Lerp(_jawsPoint, tip, w);
            }
            _aimGoal = p;
        }

        /// <summary>Waits (at most seconds, game time) until the scope has stopped moving: the lens within 3 mm of the place held or still for 3 steps.</summary>
        IEnumerator JawsSettle(float seconds)
        {
            if (Director == null || Director.Endoscope == null || Director.Endoscope.Tip == null) yield break;
            float until = Time.time + seconds / Mathf.Max(0.05f, Speed);
            Vector3 last = Director.Endoscope.Tip.position; Quaternion lastR = Director.Endoscope.Tip.rotation;
            int still = 0;
            while (Time.time < until)
            {
                while (Paused) yield return _wait;
                yield return _wait;
                Vector3 now = Director.Endoscope.Tip.position; Quaternion nowR = Director.Endoscope.Tip.rotation;
                if ((now - _jawsLens).magnitude < 0.003f && Quaternion.Angle(nowR, lastR) < 0.5f) break;
                still = (now - last).magnitude < 0.0003f && Quaternion.Angle(nowR, lastR) < 0.3f ? still + 1 : 0;
                if (still >= 3) break;
                last = now; lastR = nowR;
            }
        }

        /// <summary>Where the jaws are in the scope's picture, for the log.</summary>
        string JawsInPicture(Vector3 jaws)
        {
            Camera cam = Director != null && Director.Endoscope != null ? Director.Endoscope.Camera : null;
            if (cam == null) return "picture unknown";
            Vector3 v = cam.WorldToViewportPoint(jaws);
            if (v.z <= 0f) return "the jaws behind the camera";
            float aspect = cam.aspect > 0f ? cam.aspect : 16f / 9f;
            float off = new Vector2((v.x - 0.5f) * aspect, v.y - 0.5f).magnitude;      // in picture heights from the middle
            float r = 0.5f * Director.Endoscope.MaskDiameter;
            return "the jaws " + (off * 100f).ToString("0") + " % of the picture's height from its middle (" + (off <= r ? "inside" : "OUTSIDE") + " the round field)";
        }

        // ------------------------------------------------------------------ the lens place

        float JawsMinInside(Vector3 shaft, Vector3 inward) => Mathf.Max(Director.MinInside, Director.MinDepth / Mathf.Max(0.15f, Vector3.Dot(shaft, inward)));

        /// <summary>The lens's clearance from tissue (m, up to 30 mm): the clearance field (with the soft bodies), the particles the director read, the world's own.</summary>
        float JawsLensClear(Vector3 p)
        {
            float c = 0.03f;
            if (Director.Clearance != null) c = Mathf.Min(c, Director.Clearance.Distance(p, 0.03f));
            if (Director.World != null) c = Mathf.Min(c, Director.World.Distance(new Surgeo.Core.Vec3(p.x, p.y, p.z), 0.03f));
            if (DissectWorld.Instance != null) c = Mathf.Min(c, DissectWorld.Instance.ClearanceAt(p, out _));
            return c;
        }

        /// <summary>
        /// The lens place for the jaws at the point jaws: the clear one best scored, else the clearest. status: "clear" or "blocked by X";
        /// the return says how it was found.
        /// </summary>
        string JawsPick(Vector3 jaws, out Vector3 bestLens, out string status)
        {
            Vector3 pivot = CameraPort.transform.position;
            Vector3 inward = Director.Inward(Director.CameraPortSite);
            Vector3 cur = Director.Endoscope.Tip.position;
            float viewAngle = Director.Endoscope.ViewAngle;
            Vector3 toolDir = _jawsPort != null ? (jaws - _jawsPort.transform.position).normalized : (_jawsTool != null ? _jawsTool.transform.forward : inward);
            Vector3 a1 = Vector3.Cross(inward, Mathf.Abs(inward.y) < 0.9f ? Vector3.up : Vector3.right).normalized, a2 = Vector3.Cross(inward, a1);
            var cands = new List<(Vector3 l, float score, float d, float th, float clear)>();
            int reach = 0;
            for (float tilt = 0f; tilt <= Director.MaxShaftAngle + 1e-3f; tilt += 5f)
            {
                int az = tilt < 1f ? 1 : 24;
                for (int k = 0; k < az; k++)
                {
                    float ang = k * 2f * Mathf.PI / az;
                    Vector3 dir = (inward * Mathf.Cos(tilt * Mathf.Deg2Rad) + (a1 * Mathf.Cos(ang) + a2 * Mathf.Sin(ang)) * Mathf.Sin(tilt * Mathf.Deg2Rad)).normalized;
                    for (float ins = JawsMinInside(dir, inward); ins <= Director.MaxInside + 1e-4f; ins += 0.004f)
                    {
                        Vector3 l = pivot + dir * ins;
                        Vector3 to = jaws - l;
                        float d = to.magnitude;
                        if (d < JawsMin || d > JawsBack) continue;
                        float th = Vector3.Angle(dir, to);
                        if (Mathf.Abs(th - viewAngle) > 22f) continue;      // the jaws well inside the oblique view's round picture
                        reach++;
                        float score = d >= JawsNear && d <= JawsFar ? 0.2f * Mathf.Abs(d - JawsWant) / 0.01f : 1f + (d < JawsNear ? JawsNear - d : d - JawsFar) / 0.01f;
                        score += 0.05f * Mathf.Abs(th - viewAngle);
                        score += 0.5f * Mathf.Abs(Vector3.Dot(to / d, toolDir));      // the jaws from the side, not along their shaft
                        score += 0.5f * (l - cur).magnitude / 0.02f;                   // near the place in use: no swing for little gain
                        cands.Add((l, score, d, th, 0f));
                    }
                }
            }
            if (cands.Count == 0)
            {
                bestLens = cur; status = "blocked by the port's reach (no lens place 30 to 90 mm from the jaws has them in the picture)";
                return "kept the lens where it is";
            }
            cands.Sort((x, y) => x.score.CompareTo(y.score));
            // the lens's clearance, best scored first: under 4 mm left out, under 15 mm counted after every place with 15
            var ok = new List<(Vector3 l, float score, float d, float th, float clear)>();
            int lensChecked = 0;
            for (int i = 0; i < cands.Count && ok.Count < 400 && lensChecked < 2000; i++)
            {
                var c = cands[i];
                float lc = JawsLensClear(c.l); lensChecked++;
                if (lc < JawsLensMin) continue;
                c.clear = lc;
                if (lc < JawsLensFloor) c.score += 3f;
                ok.Add(c);
            }
            if (ok.Count == 0)
            {
                bestLens = cur; status = "blocked by tissue round every lens place (none with 4 mm of clearance among " + lensChecked + ")";
                return "kept the lens where it is";
            }
            ok.Sort((x, y) => x.score.CompareTo(y.score));
            int tested = 0, bestI = -1, clearestI = -1;
            float clearest = -1f; string clearestBy = "";
            for (int i = 0; i < ok.Count && tested < 160; i++)
            {
                tested++;
                float at = JawsSight(ok[i].l, jaws, false, out string by, out float frac);
                if (at < 0f) { bestI = i; break; }
                if (frac > clearest) { clearest = frac; clearestI = i; clearestBy = by; }
            }
            int use = bestI >= 0 ? bestI : clearestI;
            var u = ok[use];
            bestLens = u.l;
            status = bestI >= 0 ? "clear" : "blocked by " + clearestBy;
            return (bestI >= 0 ? "a clear line" : "no clear line; the clearest (" + (clearest * 100f).ToString("0") + " % of it clear)") + " from a lens " + (u.d * 1000f).ToString("0") + " mm from the jaws" +
                   (u.d > JawsFar ? " (pulled back)" : "") + ", " + u.th.ToString("0") + " deg off the shaft (the view " + viewAngle.ToString("0") + "), lens clearance " + (u.clear * 1000f).ToString("0") +
                   " mm, " + ((u.l - cur).magnitude * 1000f).ToString("0") + " mm from the lens now; " + tested + " lines tested of " + ok.Count + " lens places (" + reach + " in reach)";
        }

        /// <summary>
        /// Where (m from the lens) the line from the lens to the jaws is blocked, -1 when clear (all but its last 8 mm). by: what blocks it (an
        /// instrument's name or an organ's); frac: the share of the line clear before it. now: this instrument's shaft as it lies (else as it will
        /// lie at the jaws, from its port).
        /// </summary>
        float JawsSight(Vector3 lens, Vector3 jaws, bool now, out string by, out float frac)
        {
            by = null; frac = 1f;
            Vector3 d = jaws - lens;
            float len = d.magnitude;
            float end = len - JawsSightNear;
            if (end <= 0f) return -1f;
            d /= len;
            Vector3 e = lens + d * end;
            float first = float.MaxValue;
            // the instruments' shafts
            foreach (LapInstrument li in LapInstrument.All)
            {
                if (li == null || !li.isActiveAndEnabled || li.Tool == LapTool.Scope || li.Tip == null) continue;
                Vector3 a, b; float r;
                if (li == _jawsTool)
                {
                    // its own shaft, up to 12 mm short of the jaws (the jaws are what is looked at)
                    Vector3 port = li.Port != null ? li.Port.transform.position : (_jawsPort != null ? _jawsPort.transform.position : li.Tip.position - li.transform.forward * 0.25f);
                    if (!now && _jawsPort != null) port = _jawsPort.transform.position;
                    Vector3 tip = now ? li.Tip.position : jaws;
                    Vector3 sd = (tip - port); float sl = sd.magnitude;
                    if (sl < 0.013f) continue;
                    a = port; b = tip - sd / sl * 0.012f; r = li.ShaftRadius + 0.0015f;
                }
                else
                {
                    Vector3 fwd = li.transform.forward;
                    b = li.Tip.position + fwd * 0.002f;
                    a = li.Port != null ? li.Port.transform.position : b - fwd * 0.25f;
                    r = li.ShaftRadius * 1.3f + 0.0015f;
                }
                if (JawsSegDist(lens, e, a, b, out float s) < r && s * end < first) { first = s * end; by = JawsToolName(li) + "'s shaft"; }
            }
            // the static surfaces (the clearance field: the organs, the lining)
            if (Director.Clearance != null)
            {
                float at = Director.Clearance.BlockedAt(lens, jaws, Director.SightMargin, JawsSightNear, false);
                if (at >= 0f && at < first)
                {
                    first = at;
                    string org = null; Vector3 q = lens + d * at;
                    for (float deeper = 0f; deeper <= 0.02f && string.IsNullOrEmpty(org); deeper += 0.004f) org = Director.Clearance.OrganAt(q + d * deeper);
                    by = string.IsNullOrEmpty(org) ? "a static surface" : org;
                }
            }
            // the world's particles (as the director read them last; else the world's own clearance along the line)
            if (Director.World != null)
            {
                float at = Director.World.BlockedAt(new Surgeo.Core.Vec3(lens.x, lens.y, lens.z), new Surgeo.Core.Vec3(jaws.x, jaws.y, jaws.z), Director.SightMargin + 0.5f * Director.World.Cell, JawsSightNear, out int tag);
                if (at >= 0f && at < first) { first = at; string n = DissectWorld.Instance != null ? DissectWorld.Instance.OrganName(tag) : null; by = string.IsNullOrEmpty(n) ? "particle tissue" : n; }
            }
            // the world's own clearance along the line (its latest particles and the static organs on the paper surface), as the director's
            // view axis guard measures it (3 mm): a line it would call blocked is not taken as clear
            if (DissectWorld.Instance != null)
            {
                for (float s = 0.004f; s <= end && s < first; s += 0.003f)
                    if (DissectWorld.Instance.ClearanceAt(lens + d * s, out string org) < 0.003f) { first = s; by = org ?? "particle tissue"; break; }
            }
            if (first == float.MaxValue) return -1f;
            frac = Mathf.Clamp01(first / end);
            return first;
        }

        /// <summary>The distance between the segments p0-p1 and q0-q1; s: where along p0-p1 (0 to 1) the nearest point lies.</summary>
        static float JawsSegDist(Vector3 p0, Vector3 p1, Vector3 q0, Vector3 q1, out float s)
        {
            Vector3 d1 = p1 - p0, d2 = q1 - q0, r = p0 - q0;
            float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
            float t;
            s = 0f;
            if (a < 1e-12f && e < 1e-12f) return r.magnitude;
            if (a < 1e-12f) { s = 0f; t = Mathf.Clamp01(f / e); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e < 1e-12f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else
                {
                    float b = Vector3.Dot(d1, d2), den = a * e - b * b;
                    s = den > 1e-12f ? Mathf.Clamp01((b * f - c * e) / den) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                    else if (t > 1f) { t = 1f; s = Mathf.Clamp01((b - c) / a); }
                }
            }
            return ((p0 + d1 * s) - (q0 + d2 * t)).magnitude;
        }
    }
}

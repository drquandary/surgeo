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
    /// The instruments and the particle organs (dissect world). The instruments' ways were planned against the organ
    /// meshes and the old soft bodies only; with the dissect world on the organs are particles and lie elsewhere (the
    /// lifted edge of the liver hung across the hook's and the clip applier's shafts, which went through it: video ag3,
    /// steps 10 and 12). The planning's clearance now also counts the particles as last read back (the grid the scope
    /// uses, <see cref="LapDirector.World"/>), the port choice of a played description does too, and each step logs how
    /// much of each shaft lay in particle tissue, by organ. "-surgeo-tools-no-world": as before.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        public static readonly bool WorldTools = DissectWorld.On && !SurgeoCommandLine.Has("-surgeo-tools-no-world");
        // The particles are centres 2 to 3 mm apart: tissue reaches about this far past them.
        const float WorldSkin = 0.002f;

        /// <summary>The clearance of an instrument's axis at a point: the field's, and the particles' where they are known.</summary>
        float ToolClear(ScopeClearance clear, Vector3 p, float max, bool soft = true)
        {
            float c = clear.ToolClearance(p, max, soft);
            if (_solidFor != null && c > 0f) c = Mathf.Min(c, SolidClear(p, max));      // -surgeo-lap-tool-solid 1: the other tools' shafts and the static organs too
            PointOccupancy w = WorldTools && Director != null ? Director.World : null;
            if (w == null || c <= 0f) return c;
            float d = w.Distance(new Vec3(p.x, p.y, p.z), max + WorldSkin) - WorldSkin;
            return Mathf.Min(c, Mathf.Max(0f, d));
        }

        /// <summary>
        /// The length (m) of a straight shaft from a pivot to a point that lies in particle tissue (the last spare of it
        /// not counted: the work itself), and the organ most of it is in.
        /// </summary>
        protected float WorldShaftIn(Vector3 pivot, Vector3 tip, float spare, float radius, out string organ)
        {
            organ = "";
            PointOccupancy w = WorldTools && Director != null ? Director.World : null;
            DissectWorld world = DissectWorld.Instance;
            if (w == null || world == null) return 0f;
            Vector3 dir = tip - pivot;
            float len = dir.magnitude - spare;
            if (len <= 0.01f) return 0f;
            dir.Normalize();
            const float step = 0.003f;
            float inside = 0f;
            int best = -1, bestCount = 0;
            _shaftOrgans.Clear();
            for (float s = 0.01f; s < len; s += step)
            {
                Vector3 q = pivot + dir * s;
                if (w.Distance(new Vec3(q.x, q.y, q.z), radius + WorldSkin, out int tag) >= radius + WorldSkin || tag < 0) continue;
                inside += step;
                _shaftOrgans.TryGetValue(tag, out int k);
                _shaftOrgans[tag] = ++k;
                if (k > bestCount) { bestCount = k; best = tag; }
            }
            if (best >= 0) organ = world.OrganName(best) ?? "";
            return inside;
        }

        readonly Dictionary<int, int> _shaftOrgans = new Dictionary<int, int>();

        /// <summary>
        /// Jaws that hold tissue were stopped 10 mm from "the static anatomy", which with the dissect world on is the
        /// meshes of organs that are particles now and lie elsewhere: the fundus went 12 of the 28 mm asked (runs ag3,
        /// ag6), the liver's edge was not lifted and hung across the working instruments' line. With the world on, held
        /// tissue is stopped only where it would go into anatomy that is not particles (the wall behind the lining,
        /// organs outside the world); the particles' own collisions do the rest. "-surgeo-held-old-guard": as before.
        /// </summary>
        static readonly bool WorldHeld = WorldTools && !SurgeoCommandLine.Has("-surgeo-held-old-guard");
        HashSet<string> _worldNames;

        /// <summary>True when the organ the point lies in (by the field) is particles in the dissect world: its mesh is not where the organ is.</summary>
        bool GhostAt(ScopeClearance clear, Vector3 p)
        {
            if (!WorldHeld) return false;
            DissectWorld world = DissectWorld.Instance;
            if (world == null) return false;
            if (_worldNames == null || _worldNames.Count != world.OrganCount)
            {
                _worldNames = new HashSet<string>();
                for (int i = 0; i < world.OrganCount; i++) { string n = world.OrganName(i); if (!string.IsNullOrEmpty(n)) _worldNames.Add(n); }
            }
            string at = clear.OrganAt(p);
            return at.Length > 0 && _worldNames.Contains(at);
        }
        // Per step: for each instrument and organ, the frames its shaft lay in the organ's particles and the most of it (m).
        readonly Dictionary<string, (int frames, float most, float first, float last, float reach)> _worldIn = new Dictionary<string, (int, float, float, float, float)>();
        int _worldFrames;

        /// <summary>Each frame: how much of each instrument's shaft in a port lies in particle tissue (its last 8 mm, or 25 mm while it holds tissue, not counted).</summary>
        void WorldToolCensus()
        {
            if (!WorldTools || Director == null || Director.World == null) return;
            _worldFrames++;
            foreach (LapInstrument i in Tools)
            {
                if (i == null || i.Port == null || i.Tip == null) continue;
                float mm = WorldShaftIn(i.Port.transform.position, i.Tip.position, Holding(i) ? 0.025f : 0.008f, i.ShaftRadius, out string organ);
                if (mm < 0.004f) continue;
                string key = i.name + " in " + organ;
                _worldIn.TryGetValue(key, out (int frames, float most, float first, float last, float reach) v);
                float reach = mm > v.most ? Vector3.Distance(i.Port.transform.position, i.Tip.position) : v.reach;
                _worldIn[key] = (v.frames + 1, Mathf.Max(v.most, mm), v.frames == 0 ? Time.time : v.first, Time.time, reach);
            }
        }

        /// <summary>The census since the last call, as a line for the log, and resets it.</summary>
        string ReadWorldTools()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(_worldFrames).Append(" frames");
            if (_worldIn.Count == 0) sb.Append(", no shaft in particle tissue");
            foreach (KeyValuePair<string, (int frames, float most, float first, float last, float reach)> kv in _worldIn)
                sb.Append("; ").Append(kv.Key).Append(' ').Append(kv.Value.frames).Append(" frames (most ").Append((kv.Value.most * 1000f).ToString("0")).Append(" mm, with the tip ")
                    .Append((kv.Value.reach * 1000f).ToString("0")).Append(" mm from its port; from ").Append(kv.Value.first.ToString("0.0")).Append(" to ").Append(kv.Value.last.ToString("0.0")).Append(" s)");
            _worldIn.Clear();
            _worldFrames = 0;
            return sb.ToString();
        }

        // ------------------------------------------------------------------ where the working port goes in

        /// <summary>
        /// A played description sites its widest working port itself ("-surgeo-agent-port-as-built": where the scene
        /// has it). The scene's site was chosen on the organ meshes; with the organs as particles the straight line from
        /// it to Calot's triangle went through 42 mm of liver segment IV even with the fundus pushed up (run ag7), and
        /// no path search clears a line whose pivot is fixed. The site is moved along the wall (at most 15 cm, the same
        /// depth of wall under the pivot, 4 cm from the other ports, the cannula itself
        /// clear) to where the straight shafts to the places the description works at with other tools than graspers
        /// pass least particle tissue.
        /// </summary>
        const int SiteSpan = 15;
        static readonly bool SiteSameSide = SurgeoCommandLine.Has("-surgeo-agent-port-same-side");
        protected static readonly bool PlanSiting = WorldTools && !SurgeoCommandLine.Has("-surgeo-agent-port-as-built");

        /// <summary>The places (world, as the structures lie now) the description works at with tools that are not holding graspers.</summary>
        List<Vector3> PlanWorkPlaces()
        {
            var places = new List<Vector3>();
            foreach (ProcedureAction x in _planFlat)
            {
                if (string.IsNullOrEmpty(x.Structure) || string.IsNullOrEmpty(x.Tool)) continue;
                if (x.Verb == "grasp" || x.Verb == "retract" || x.Verb == "release") continue;
                PlanStructure s = PlanFindOf(x.Structure);
                if (s == null) continue;
                if (!string.IsNullOrEmpty(x.Line))
                {
                    if (s.Lines.TryGetValue(x.Line, out Vector3[] line) && line.Length > 0)
                    {
                        // Up to 9 places along the line: with only its ends and middle the site chosen in run ag13 left
                        // one stretch of the second line behind 15 mm of liver.
                        int n = Mathf.Min(9, line.Length);
                        for (int k = 0; k < n; k++) places.Add(W(line[n > 1 ? k * (line.Length - 1) / (n - 1) : 0]));
                    }
                    continue;
                }
                if (s.Line == null || s.Line.Length == 0) continue;
                if (x.Shares != null && x.Shares.Length > 0) { foreach (float t in x.Shares) places.Add(PlanNow(s, t, out _)); continue; }
                places.Add(PlanNow(s, x.Share, out _));
                if (x.Verb == "dissect_off") for (int k = 1; k <= 4; k++) places.Add(PlanNow(s, Mathf.Lerp(x.Share, x.ShareTo, k / 4f), out _));
            }
            return places;
        }

        // "-surgeo-plan-lining 1" (default off): the port for a tool (PlanPort) counts the straight shaft's length behind the lining
        // too (the static clearance field, as Way counts it for "it passes ... behind the lining"), a millimetre of it as
        // PlanLiningWeight of particles: particles give way to a shaft, the lining is pushed aside for it (OrganGive) and what lies
        // behind it shows. Without it the left lower port was chosen "clear" for a sealer whose shaft ran 58 to 112 mm behind the
        // lining to its goals; the lining went 30.6 mm aside (meta_adrenal step 8, frame 756). "2": a port's site (PlanSitePort)
        // counts it as well; in lining_adrenal that moved the 12 mm port 105 mm, its tools came 11 to 13 degrees off the camera's
        // line (22 to 37 before) and its cannula hung in the view from step 12 on, so 1 is the one to use.
        static readonly string PlanLiningArg = SurgeoCommandLine.RawValue("-surgeo-plan-lining");
        static readonly bool PlanLining = PlanLiningArg == "1" || PlanLiningArg == "2";
        static readonly bool PlanLiningSite = PlanLiningArg == "2";
        const float PlanLiningWeight = 2f;

        /// <summary>
        /// -surgeo-plan-lining: the length (m) of a straight shaft from a pivot to a point (the last spare not counted) that lies
        /// behind the lining where no organ is, past the shaft's first point in the gas (the port's own way through the wall left
        /// out), sampled every step; 0 when off or the cavity is not known.
        /// </summary>
        float PlanBehindLining(Vector3 pivot, Vector3 tip, float spare, float step = 0.002f)
        {
            ScopeClearance clear = PlanLining && Director != null ? Director.Clearance : null;
            if (clear == null || !clear.GasKnown) return 0f;
            Vector3 dir = tip - pivot;
            float len = dir.magnitude - spare;
            if (len <= 0f) return 0f;
            dir.Normalize();
            float margin = _pathSettings.Margin, behind = 0f;
            bool inGas = false;
            for (float s = 0f; s < len; s += step)
            {
                Vector3 q = pivot + dir * s;
                float c = clear.ToolClearance(q, 0.004f);
                if (!inGas) { if (c > margin) inGas = true; continue; }
                if (c > margin || clear.ToolClearance(q, 0.004f, false) > margin) continue;
                if (clear.Where(q) == 2 && clear.OrganAt(q).Length == 0) behind += step;
            }
            return behind;
        }

        /// <summary>The mean length (m) of the straight shafts from a pivot to the places that lies in particle tissue plus half the longest, and the organ of the longest
        /// (-surgeo-plan-lining 2: and PlanLiningWeight times the same for their length behind the lining).</summary>
        float PlanSiteCost(Vector3 pivot, List<Vector3> places, out string organ)
        {
            organ = "";
            float sum = 0f, most = 0f, lsum = 0f, lmost = 0f;
            foreach (Vector3 place in places)
            {
                float m = WorldShaftIn(pivot, place, 0.012f, 0.005f, out string o);
                sum += m;
                if (m > most) { most = m; organ = o; }
                if (!PlanLiningSite) continue;
                float l = PlanBehindLining(pivot, place, 0.012f, 0.004f);
                lsum += l;
                lmost = Mathf.Max(lmost, l);
            }
            if (places.Count == 0) return 0f;
            if (PlanLiningWeight * lmost > most) organ = "behind the lining";
            return sum / places.Count + 0.5f * most + PlanLiningWeight * (lsum / places.Count + 0.5f * lmost);
        }

        /// <summary>
        /// A working port that is not in yet goes in now, under vision (a played description that sites its wide port
        /// places it when a tool first needs it: the organs then lie as they do for the work, held and drawn aside).
        /// </summary>
        protected IEnumerator PlanPortIn(Trocar port)
        {
            if (port == null || port.Insertion > 0f) yield break;
            int index = Array.IndexOf(WorkingPorts, port);
            if (index < 0) yield break;
            Vector3 aim = _aimGoal;
            float dist = _distGoal;
            Debug.Log("[Surgeo] Plan: " + port.Label + " goes in now, in '" + Phase + "'.");
            yield return PlaceWorkingPort(index, 3.0f, null);
            Scope(aim, dist);
            yield return Wait(0.8f);
        }

        /// <summary>The index of the widest working port (-1: none).</summary>
        protected int PlanWidePort()
        {
            int best = -1;
            for (int i = 0; i < WorkingPorts.Length; i++)
                if (WorkingPorts[i] != null && (best < 0 || WorkingPorts[i].Diameter > WorkingPorts[best].Diameter + 1e-5f)) best = i;
            return best;
        }

        /// <summary>Sites a working port (before it goes in) for the description's work; see <see cref="PlanSiting"/>.</summary>
        protected void PlanSitePort(int index)
        {
            if (!PlanSiting || index < 0 || index >= WorkingPorts.Length || WorkingPorts[index] == null) return;
            Trocar port = WorkingPorts[index];
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            if (clear == null || Director.World == null || port.Insertion > 0f) return;
            if (PortSiteClearOn) { PortSiteAtEntry(index); return; }     // -surgeo-lap-port-site-clear (LapSurgeonBase.PortSite.cs)
            List<Vector3> places = PlanWorkPlaces();
            if (places.Count == 0) return;
            Vector3 p0 = port.transform.position, axis = port.transform.forward;
            float c0 = PlanSiteCost(p0, places, out string through0);
            if (c0 < 0.003f)
            {
                Debug.Log("[Surgeo] Plan: site of " + port.Label + " kept: its straight shafts to the " + places.Count + " places of the work pass " + (c0 * 1000f).ToString("0.0") + " mm of particle tissue on average.");
                return;
            }
            float wall0 = WallEnd(clear, p0, axis), reach0 = 0f;
            foreach (Vector3 place in places) reach0 = Mathf.Max(reach0, Vector3.Distance(p0, place));
            Vector3 u = Vector3.ProjectOnPlane(-Cranial, axis);
            if (u.sqrMagnitude < 1e-6f) u = Vector3.ProjectOnPlane(Anterior, axis);
            u.Normalize();
            Vector3 v = Vector3.Cross(axis, u).normalized;
            Vector3 mid = CameraPort != null ? CameraPort.transform.position : p0;
            float side0 = Vector3.Dot(p0 - mid, PatientLeft);
            Vector3 best = p0, bestAim = axis, centre = Vector3.zero;
            foreach (Vector3 place in places) centre += place / places.Count;
            // A port on the camera's own line shows its tools end on and large: each degree under 25 off that line
            // counts as half a millimetre of tissue.
            float Shy(Vector3 q) => CameraPort == null ? 0f : Mathf.Max(0f, 25f - Vector3.Angle(centre - CameraPort.transform.position, centre - q)) * 0.0005f;
            float bestScore = c0 + Shy(p0), bestCost = c0;
            string bestThrough = through0;
            int tried = 0, onWall = 0;
            // The longest reach: the shortest of the description's working tools, less 2 cm.
            float reachMost = float.MaxValue;
            foreach (ProcedureAction x in _planFlat)
            {
                if (string.IsNullOrEmpty(x.Tool) || x.Verb == "grasp" || x.Verb == "retract" || x.Verb == "release") continue;
                LapInstrument t = PlanToolOf(x.Tool);
                if (t != null) reachMost = Mathf.Min(reachMost, t.TipDistance - 0.02f);
            }
            if (reachMost == float.MaxValue) reachMost = reach0 + 0.03f;
            var map = new System.Text.StringBuilder();
            for (int iu = -SiteSpan; iu <= SiteSpan; iu++)
            {
                map.Append("\n  ").Append((iu * 10).ToString("+000;-000")).Append(" mm caudal:");
                for (int iv = -SiteSpan; iv <= SiteSpan; iv++)
                {
                    if (iu == 0 && iv == 0) { map.Append(" [").Append((c0 * 1000f).ToString("0")).Append(']'); continue; }
                    float shift = 0.01f * Mathf.Sqrt(iu * iu + iv * iv);
                    if (shift > 0.01f * SiteSpan + 0.0001f) { map.Append("   ."); continue; }
                    tried++;
                    Vector3 flat = p0 + u * (0.01f * iu) + v * (0.01f * iv);
                    // Onto the wall: the point on the port's direction with the same depth of wall under it.
                    Vector3 q = flat;
                    float miss = float.MaxValue;
                    for (float s = -0.06f; s <= 0.0601f; s += 0.0025f)
                    {
                        Vector3 r = flat + axis * s;
                        if (clear.Where(r) != 2 || clear.OrganAt(r).Length > 0) continue;
                        float d = Mathf.Abs(WallEnd(clear, r, axis) - wall0);
                        if (d < miss) { miss = d; q = r; }
                    }
                    if (miss > 0.004f) { map.Append("   w"); continue; }
                    onWall++;
                    // The other side of the midline is allowed (the working hand's port of the French position lies
                    // left of it); "-surgeo-agent-port-same-side": not.
                    float side = Vector3.Dot(q - mid, PatientLeft);
                    if (SiteSameSide && (side * side0 < 0f || Mathf.Abs(side) < Mathf.Min(0.015f, Mathf.Abs(side0)))) { map.Append("   m"); continue; }
                    // The cannula points at the work (at most 60 degrees off the scene's direction, about the wall's normal).
                    Vector3 aim = Vector3.RotateTowards(axis, (centre - q).normalized, 60f * Mathf.Deg2Rad, 0f);
                    bool near = false;
                    foreach (Trocar t in AllPorts()) if (t != null && t != port && Vector3.Distance(t.transform.position, q) < 0.04f) { near = true; break; }
                    if (near) { map.Append("   p"); continue; }
                    if (WorldShaftIn(q, q + aim * 0.06f, 0f, port.Diameter * 0.5f, out _) > 0.004f) { map.Append("   c"); continue; }
                    float reach = 0f;
                    foreach (Vector3 place in places) reach = Mathf.Max(reach, Vector3.Distance(q, place));
                    if (reach > reachMost) { map.Append("   r"); continue; }
                    float cost = PlanSiteCost(q, places, out string through);
                    map.Append(' ').Append((cost * 1000f).ToString("0").PadLeft(3));
                    float score = cost + shift * 0.05f + Shy(q);
                    if (score < bestScore) { bestScore = score; bestCost = cost; best = q; bestThrough = through; bestAim = aim; }
                }
            }
            Debug.Log("[Surgeo] Plan: sites for " + port.Label + " on the wall, 1 cm apart (columns: " + (-SiteSpan * 10) + " to +" + (SiteSpan * 10) + " mm along " + (Vector3.Dot(v, PatientLeft) >= 0f ? "the patient's left" : "the patient's right") + "; mm of particle tissue the straight shafts pass on average; from the camera's port " + (PlanSiteCost(mid, places, out _) * 1000f).ToString("0") + "; w not on the wall, m across or at the midline, p at another port, c the cannula in tissue, r out of reach " + (reachMost * 1000f).ToString("0") + " mm):" + map);
            Vector3 delta = best - p0;
            if (delta.sqrMagnitude < 1e-8f)
            {
                Debug.Log("[Surgeo] Plan: site of " + port.Label + " kept: no site within " + SiteSpan + " cm on the wall is better (" + tried + " tried, " + onWall + " on the wall); its straight shafts to the " + places.Count + " places of the work pass " + (c0 * 1000f).ToString("0") + " mm of particle tissue on average (most in " + through0 + ").");
                return;
            }
            port.transform.rotation = Quaternion.FromToRotation(axis, bestAim) * port.transform.rotation;
            port.transform.position = best;
            Vector3 local = Patient != null ? Patient.InverseTransformVector(delta) : delta;
            if (index + 1 < IncisionRest.Length) IncisionRest[index + 1] += local;
            if (index + 1 < IncisionDomed.Length) IncisionDomed[index + 1] += local;
            Debug.Log("[Surgeo] Plan: site of " + port.Label + " moved " + (delta.magnitude * 1000f).ToString("0") + " mm (" + (Vector3.Dot(delta, -Cranial) * 1000f).ToString("0") + " mm caudal, " + (Vector3.Dot(delta, PatientLeft) * 1000f).ToString("0") + " mm to the patient's left, " + (Vector3.Dot(delta, Anterior) * 1000f).ToString("0") + " mm anterior): its straight shafts to the " + places.Count + " places of the work passed " + (c0 * 1000f).ToString("0") + " mm of particle tissue on average (most in " + through0 + "), now " + (bestCost * 1000f).ToString("0") + " mm" + (bestCost > 0.003f ? " (most in " + bestThrough + ")" : "") + "; " + tried + " sites tried, " + onWall + " on the wall.");
        }
    }
}

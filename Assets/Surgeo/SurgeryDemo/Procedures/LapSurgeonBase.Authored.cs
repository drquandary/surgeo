using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>One authored point: At = (to the patient's left, cranial, anterior) in mm; Seconds for the move to it (0: the default).</summary>
    [Serializable]
    public sealed class AuthoredPoint
    {
        public float[] At = new float[0];
        public float Seconds;
    }

    /// <summary>
    /// A tool action's authored pose (procedure_authored.json, an action's "Pose"), read with -surgeo-lap-authored 1.
    /// grasp: Port (a working port's label); the anchor on the structure: Vertex (its rest mesh's vertex index, the
    /// surface point) or Rest (a rest point, world metres as built: its nearest surface point); the anchor follows the
    /// mean move of the structure's surface points within Radius mm of it at rest (ITissue.Now), so the pose follows the
    /// moving organ. Offset: the closed jaws' tip from the anchor (mm, patient frame). Roll: degrees about the shaft.
    /// Approach: points (mm from the working pose, patient frame) the open jaws pass through in order: the first is
    /// reached straight in along the line from the port's pivot (the port turned onto it), the rest in straight moves.
    /// MinPoints: surface points of the structure within the grasp's reach of the closed jaws (default 3).
    /// retract: Way: the jaws' points (mm from where they are at the start, patient frame) in order; the last is where
    /// the retract ends (the action's Move is then only the log's "asked").
    /// release: Withdraw: points (mm from the jaws at release) the open jaws pass before the shaft comes out.
    /// Tolerance: mm a guard may hold the tip short of a pose before the action is NOT DONE (default 2).
    /// </summary>
    [Serializable]
    public sealed class AuthoredPose
    {
        public string Port = "";
        public int Vertex = -1;
        public float[] Rest = new float[0];
        public float Radius = 4f;
        public float[] Offset = new float[0];
        public float Roll;
        public AuthoredPoint[] Approach = new AuthoredPoint[0];
        public AuthoredPoint[] Way = new AuthoredPoint[0];
        public AuthoredPoint[] Withdraw = new AuthoredPoint[0];
        public int MinPoints;
        public float Tolerance = 2f;
        public bool Has => !string.IsNullOrEmpty(Port) || (Way != null && Way.Length > 0) || (Withdraw != null && Withdraw.Length > 0);
    }

    [Serializable] public sealed class AuthoredAction { public string Verb = "", Tool = "", Structure = ""; public AuthoredPose Pose = new AuthoredPose(); }
    [Serializable] public sealed class AuthoredStep { public string Title = ""; public AuthoredAction[] Actions = new AuthoredAction[0]; }
    [Serializable] public sealed class AuthoredScript { public AuthoredStep[] Steps = new AuthoredStep[0]; }

    /// <summary>
    /// "-surgeo-lap-authored 1" (default off): the description carries each tool action's port and poses, and the runner
    /// plays them instead of searching (STUCK_CODEX: seven searched runs, zero bagged specimens). The description file is
    /// -surgeo-agent-plan-file (or -surgeo-lap-authored-file PATH); its actions with a "Pose" (AuthoredPose) are bound to
    /// the description's actions by step and place (verb and tool must match). An action without one plays as before.
    /// Every authored move goes through Through (or ExposeMove for a holder with -surgeo-lap-expose), so the guards still
    /// check every pose (tool-solid, act-guard, shaft-guard; the world's press): a pose a guard holds back by more than the
    /// pose's Tolerance makes the action NOT DONE, loudly, and a grasp backs out the way it came.
    /// Generic: ports, structures and points come from the data only. Logs start with "[Surgeo] Lap authored".
    /// Tools/Regress/authored_check.py sweeps the same poses offline.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly bool AuthoredOn = Arg1("-surgeo-lap-authored");
        readonly Dictionary<ProcedureAction, AuthoredPose> _auPoses = new Dictionary<ProcedureAction, AuthoredPose>();
        bool _auOk;
        float _auMiss;
        string _auShortWhy;

        static Vector3 AuthoredV(float[] v) => v != null && v.Length >= 3 ? new Vector3(v[0], v[1], v[2]) : Vector3.zero;

        /// <summary>mm in the patient frame (left, cranial, anterior) to a world offset (m).</summary>
        Vector3 AuthoredOff(float[] v) => v == null || v.Length < 3 ? Vector3.zero : (PatientLeft * v[0] + Cranial * v[1] + Anterior * v[2]) * 0.001f;

        AuthoredPose AuthoredPoseOf(ProcedureAction x) => x != null && _auPoses.TryGetValue(x, out AuthoredPose p) ? p : null;

        /// <summary>RunPlan's start: the authored file read and its poses bound to the description's actions.</summary>
        void AuthoredBind(ProcedureScript script)
        {
            _auPoses.Clear();
            string file = SurgeoCommandLine.RawValue("-surgeo-lap-authored-file");
            if (string.IsNullOrEmpty(file)) file = SurgeoCommandLine.RawValue("-surgeo-agent-plan-file");
            if (string.IsNullOrEmpty(file)) { Debug.LogWarning("[Surgeo] Lap authored: on (-surgeo-lap-authored 1) but no file (-surgeo-agent-plan-file or -surgeo-lap-authored-file): nothing authored, the search plays."); return; }
            AuthoredScript a;
            try { a = JsonUtility.FromJson<AuthoredScript>(System.IO.File.ReadAllText(file)); }
            catch (Exception e) { Debug.LogWarning("[Surgeo] Lap authored: could not read " + file + ": " + e.Message + "; nothing authored."); return; }
            var bound = new List<string>();
            for (int i = 0; a != null && a.Steps != null && i < a.Steps.Length && i < script.Steps.Length; i++)
            {
                AuthoredAction[] aa = a.Steps[i].Actions ?? new AuthoredAction[0];
                ProcedureAction[] xs = script.Steps[i].Actions;
                for (int j = 0; j < aa.Length && j < xs.Length; j++)
                {
                    if (aa[j] == null || aa[j].Pose == null || !aa[j].Pose.Has) continue;
                    if (aa[j].Verb != xs[j].Verb || (aa[j].Tool ?? "") != (xs[j].Tool ?? ""))
                    {
                        Debug.LogWarning("[Surgeo] Lap authored: step " + (i + 1) + " action " + (j + 1) + " of " + file + " is '" + aa[j].Verb + " " + aa[j].Tool + "' but the description's is '" + xs[j].Verb + " " + xs[j].Tool + "': its pose is not used.");
                        continue;
                    }
                    _auPoses[xs[j]] = aa[j].Pose;
                    bound.Add(xs[j].Verb + " " + xs[j].Tool + (string.IsNullOrEmpty(aa[j].Pose.Port) ? "" : " from " + aa[j].Pose.Port));
                }
            }
            Debug.Log("[Surgeo] Lap authored: on (-surgeo-lap-authored 1): " + _auPoses.Count + " authored poses from " + file + (bound.Count > 0 ? ": " + string.Join("; ", bound) : "")
                      + ". They play instead of the search; the guards check every pose; a pose held back more than its tolerance is NOT DONE.");
        }

        /// <summary>The tip to a (moving) goal in a straight move through the guards (Through); _auOk when it got within tol of it, _auMiss the shortfall (m).</summary>
        IEnumerator AuthoredGo(LapInstrument tool, Trocar port, Func<Vector3> goal, float seconds, float roll, float tol, string what)
        {
            Vector3 from = tool.Tip.position;
            yield return Tween(seconds, u => Through(tool, port, Vector3.Lerp(from, goal(), u), roll));
            _auMiss = Vector3.Distance(tool.Tip.position, goal());
            _auOk = _auMiss <= tol;
            Debug.Log("[Surgeo] Lap authored: " + tool.name + " " + what + ": " + (_auOk ? "reached (" + (_auMiss * 1000f).ToString("0.0") + " mm off)."
                      : "HELD " + (_auMiss * 1000f).ToString("0.0") + " mm short (a guard refused the pose; its own line says why; tolerance " + (tol * 1000f).ToString("0.0") + " mm)."));
        }

        /// <summary>The authored grasp: its port, the approach, the working pose anchored to the tissue, the grip counted before the hold is taken.</summary>
        IEnumerator AuthoredGrasp(ProcedureAction x, PlanStructure s, LapInstrument tool)
        {
            AuthoredPose a = AuthoredPoseOf(x);
            ITissue t = s.World;
            float tol = Mathf.Max(0.0005f, a.Tolerance * 0.001f);
            Trocar port = null;
            foreach (Trocar p in WorkingPorts) if (p != null && p.Label == a.Port) port = p;
            if (port == null) { PlanFail(x, "authored: no working port labelled '" + a.Port + "'"); yield break; }
            foreach (LapInstrument i in Tools) if (i != null && i != tool && i.Port == port) { PlanFail(x, "authored: " + a.Port + " is taken by " + i.name); yield break; }
            if (!PlanFits(tool, port)) { PlanFail(x, "authored: " + tool.name + " does not fit " + a.Port); yield break; }
            if (tool.Port != null && tool.Port != port) yield return Withdraw(tool, 1.6f);
            // the anchor: a surface point of the structure (rest), followed as the tissue round it moves
            Vector3 rest;
            int vi = -1;
            if (a.Vertex >= 0 && a.Vertex < t.PointCount) { vi = a.Vertex; rest = t.RestPoint(a.Vertex); }
            else if (a.Rest != null && a.Rest.Length >= 3)
            {
                Vector3 want = AuthoredV(a.Rest);
                rest = want; float bd = float.MaxValue;
                for (int i = 0; i < t.PointCount; i++) { float d = (t.RestPoint(i) - want).sqrMagnitude; if (d < bd) { bd = d; rest = t.RestPoint(i); vi = i; } }
            }
            else { PlanFail(x, "authored: the pose names no anchor (Vertex or Rest)"); yield break; }
            float radius = Mathf.Max(0.001f, a.Radius * 0.001f);
            Vector3 offset = AuthoredOff(a.Offset);
            Func<Vector3> work = () => t.Now(rest, radius) + offset;
            var approach = new List<(Vector3 off, float sec)>();
            if (a.Approach != null) foreach (AuthoredPoint p in a.Approach) if (p != null && p.At != null && p.At.Length >= 3) approach.Add((AuthoredOff(p.At), p.Seconds > 0f ? p.Seconds : 1.2f));
            Vector3 pivot = port.transform.position;
            Vector3 first = approach.Count > 0 ? work() + approach[0].off : work();
            Debug.Log("[Surgeo] Lap authored: " + tool.name + " grasp on " + s.Name + " from " + port.Label + ": anchor " + (a.Vertex >= 0 ? "vertex " + a.Vertex : "rest point") + " now " + (work() - offset).ToString("F4") + ", working pose " + work().ToString("F4")
                      + ", " + approach.Count + " approach points, the first " + (Vector3.Distance(first, pivot) * 1000f).ToString("0") + " mm from the pivot.");
            yield return PlanPortIn(port);
            port.AlignWith(first - pivot);
            if (tool.Port != port) yield return InsertInto(tool, port, Mathf.Max(port.Inside + 0.01f, Vector3.Distance(first, pivot)), 2.2f, a.Roll);
            _planTool = tool;
            Scope(work(), 0.09f);
            yield return Jaws(tool, 1f, 0.3f);
            bool ok = true;
            string why = null;
            for (int k = 0; k < approach.Count && ok; k++)
            {
                Vector3 off = approach[k].off;
                yield return AuthoredGo(tool, port, () => work() + off, approach[k].sec, a.Roll, tol, "approach point " + (k + 1) + " of " + approach.Count);
                if (!_auOk) { ok = false; why = "a guard held it " + (_auMiss * 1000f).ToString("0.0") + " mm short of approach point " + (k + 1); }
            }
            if (ok && GraspServoOn && vi >= 0)
            {
                // -surgeo-lap-grasp-servo 1 (LapSurgeonBase.GraspServo.cs): the last approach a closed loop on the live surface point
                yield return GraspServo(tool, port, t, vi, a.Roll, s.Name);
                if (!_svOk) { ok = false; why = "grasp-servo: " + _svWhy; }
            }
            else if (ok)
            {
                yield return AuthoredGo(tool, port, work, 0.8f, a.Roll, tol, "working pose on " + s.Name);
                if (!_auOk) { ok = false; why = "a guard held it " + (_auMiss * 1000f).ToString("0.0") + " mm short of the working pose"; }
            }
            if (!ok) { if (GraspVerifyOn) GraspVerifyBreak(x, tool, "authored: " + why); else PlanFail(x, "authored: " + why); yield return AuthoredBackOut(tool, port, work, approach, a.Roll); yield break; }
            yield return Jaws(tool, 0.15f, 0.3f);
            float reach = ExposeGraspReach(s.GrabRadius);
            List<int> idx = GraspVerifyNear(t, tool.Tip.position, reach, out float gap);
            int need = a.MinPoints > 0 ? a.MinPoints : (GraspVerifyOn ? GraspVerifyPoints : ExposeGripMin);
            Debug.Log("[Surgeo] Lap authored: " + tool.name + " closed on " + s.Name + ": " + (gap * 1000f).ToString("0.0") + " mm from its surface, " + idx.Count + " surface points within the grasp's reach " + (reach * 1000f).ToString("0.0") + " mm (at least " + need + ").");
            if (idx.Count < need)
            {
                string w = idx.Count + " surface points within the grasp's reach of the closed jaws, " + need + " needed (" + (gap * 1000f).ToString("0.0") + " mm from the surface)";
                if (GraspVerifyOn) GraspVerifyRefuses(x, s, tool, idx.Count, gap, reach, need, "authored pose");
                else PlanFail(x, "authored: " + w);
                yield return Jaws(tool, 1f, 0.3f);
                yield return AuthoredBackOut(tool, port, work, approach, a.Roll);
                yield break;
            }
            bool held = t.Grasp(tool.Tip.position, s.GrabRadius, PlanOwner(tool), tool.Tip);
            if (held) { _worldHeld[tool] = s; _exposeGrip[tool] = (t, idx); }
            Debug.Log("[Surgeo] Plan (world): " + tool.name + (held ? " holds " : " could not hold ") + s.Name + " within " + (s.GrabRadius * 1000f).ToString("0.0") + " mm of its tip (authored pose).");
            if (GraspVerifyOn) { yield return GraspVerifyHeld(x, s, tool, idx, reach); if (!_gvOk) yield return AuthoredBackOut(tool, port, work, approach, a.Roll); }
            else if (!held) { PlanFail(x, "authored: the world took no hold"); yield return Jaws(tool, 1f, 0.3f); yield return AuthoredBackOut(tool, port, work, approach, a.Roll); }
            yield return Wait(0.3f);
        }

        /// <summary>Back the open jaws out the way they came (the approach points in reverse); the plan then withdraws the tool.</summary>
        IEnumerator AuthoredBackOut(LapInstrument tool, Trocar port, Func<Vector3> work, List<(Vector3 off, float sec)> approach, float roll)
        {
            if (tool == null || tool.Port == null) yield break;
            yield return Jaws(tool, 1f, 0.3f);
            for (int k = approach.Count - 1; k >= 0; k--)
            {
                Vector3 off = approach[k].off;
                yield return AuthoredGo(tool, port, () => work() + off, approach[k].sec, roll, 1f, "backing out to approach point " + (k + 1));
            }
        }

        /// <summary>The authored retract: the jaws through the Way's points (from where they are at the start); a shortfall past the tolerance is NOT DONE.</summary>
        IEnumerator AuthoredRetract(ProcedureAction x, LapInstrument tool, Vector3 move, float seconds)
        {
            AuthoredPose a = AuthoredPoseOf(x);
            _auShortWhy = null;
            if (tool == null || tool.Port == null) yield break;
            if (a.Way == null || a.Way.Length == 0) { yield return ExposeOn ? ExposeRetract(tool, move, seconds) : MoveTip(tool, tool.Port, tool.Tip.position + move, seconds); yield break; }
            float tol = Mathf.Max(0.0005f, a.Tolerance * 0.001f);
            Vector3 start = tool.Tip.position;
            if (ExposeOn && move.sqrMagnitude > 1e-10f) _exposeDir[tool] = move.normalized;      // the exposure rounds draw the way the retract went
            for (int k = 0; k < a.Way.Length; k++)
            {
                AuthoredPoint p = a.Way[k];
                if (p == null || p.At == null || p.At.Length < 3) continue;
                Vector3 goal = start + AuthoredOff(p.At);
                float sec = p.Seconds > 0f ? p.Seconds : Mathf.Max(1.2f, seconds / a.Way.Length);
                if (ExposeOn) yield return ExposeMove(tool, tool.Port, goal, sec, "authored retract point " + (k + 1) + " of " + a.Way.Length);
                else { Vector3 from = tool.Tip.position; Trocar port = tool.Port; float roll = 0f; yield return Tween(sec, u => Through(tool, port, Vector3.Lerp(from, goal, u), roll)); }
                float miss = Vector3.Distance(tool.Tip.position, goal);
                Debug.Log("[Surgeo] Lap authored: " + tool.name + " retract point " + (k + 1) + " of " + a.Way.Length + ": " + (miss <= tol ? "reached (" + (miss * 1000f).ToString("0.0") + " mm off)." : "HELD " + (miss * 1000f).ToString("0.0") + " mm short (tolerance " + (tol * 1000f).ToString("0.0") + " mm)."));
                if (miss > tol)
                {
                    string why = "authored: the retract was held " + (miss * 1000f).ToString("0.0") + " mm short of its point " + (k + 1) + " of " + a.Way.Length;
                    if (GraspVerifyOn) _auShortWhy = why;      // GraspVerifyAfterRetract reports it with the held tissue's measure
                    else PlanFail(x, why);
                    yield break;
                }
            }
        }

        /// <summary>The release's authored way out: the open jaws through the Withdraw points (from where they are) before the shaft comes out.</summary>
        IEnumerator AuthoredWithdraw(ProcedureAction x, LapInstrument tool)
        {
            AuthoredPose a = AuthoredPoseOf(x);
            if (a == null || a.Withdraw == null || a.Withdraw.Length == 0 || tool == null || tool.Port == null) yield break;
            Vector3 start = tool.Tip.position;
            Trocar port = tool.Port;
            for (int k = 0; k < a.Withdraw.Length; k++)
            {
                AuthoredPoint p = a.Withdraw[k];
                if (p == null || p.At == null || p.At.Length < 3) continue;
                Vector3 goal = start + AuthoredOff(p.At);
                yield return AuthoredGo(tool, port, () => goal, p.Seconds > 0f ? p.Seconds : 1.0f, a.Roll, 1f, "withdrawal point " + (k + 1) + " of " + a.Withdraw.Length);
            }
        }
    }
}

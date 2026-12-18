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
    /// Two switches, both default off. Generic: no case, organ or id is named here.
    ///
    /// "-surgeo-lap-pull-bench 1": a bench of the tissue alone, with no instrument, port, guard or scripted organ move in
    /// it. Two effects are added to what a description may ask for:
    ///   {"Verb": "effect", "Effect": "pull_bench", "Structure": S, "Share": t, "Distance": reach mm, "Move": [left, cranial, anterior] mm}
    ///       the particles of S within reach of its line's point at t are taken by a hold (the same hold jaws use,
    ///       DissectWorld.GraspOrgan) on a handle with no shape, and the handle goes Move at 7.5 mm/s (the mean speed of
    ///       the retractions of run benchR6). Asked again while it holds, the handle goes on by Move.
    ///   {"Verb": "effect", "Effect": "pull_bench_release"}
    ///       the hold lets go.
    ///   {"Verb": "effect", "Effect": "pull_bench_cut", "Structure": S, "Share": t, "Distance": half mm}
    ///       one blade sweep across S at its line's point at t: a square of that half size (default 40 mm) at right
    ///       angles to the line, the same call a blade makes (ITissue.Cut). It waits until the world has applied it and
    ///       says how many pieces S is in. So a pull can be tried on tissue that has been cut, with no instrument.
    /// With step snapshots (-surgeo-world-snapshot-dir) a step's start and end give the particles before and after.
    /// What it answers: does tissue beside held particles follow them, does anything stop following without a trace
    /// (-surgeo-selfcheck-letgo), and does the tissue come back when the hold lets go. Logs start "[Surgeo] Pull bench".
    ///
    /// "-surgeo-selfcheck-scripted-moves 1": every effect played prints a SELFCHECK scripted_move line: PASS for the
    /// table's tilt and the bench's own effects, FAIL for any other (an organ put somewhere by a script, not by gravity,
    /// a tool or its neighbours); one total line when the description has played. RECOVERY_PLAN rule 5.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly bool PullBenchOn = SurgeoCommandLine.RawValue("-surgeo-lap-pull-bench") == "1";
        static readonly bool ScriptedMoveCheck = SurgeoCommandLine.RawValue("-surgeo-selfcheck-scripted-moves") == "1";
        const string PullBenchPull = "pull_bench", PullBenchRelease = "pull_bench_release", PullBenchCut = "pull_bench_cut";
        const float PullBenchSpeed = 0.0075f;      // m/s

        Transform _pullHandle;
        int _pullOwner = -1;
        ITissue _pullTissue;
        int _scriptedMoves, _scriptedEffects;

        static bool PullBenchEffect(string effect) => PullBenchOn && (effect == PullBenchPull || effect == PullBenchRelease || effect == PullBenchCut);

        /// <summary>The bench's effects join the inventory's, so a description that asks for them is playable.</summary>
        void PullBenchInventory(ProcedureInventory inv)
        {
            if (!PullBenchOn || inv == null) return;
            var list = new List<string>(inv.Effects ?? Array.Empty<string>());
            if (!list.Contains(PullBenchPull)) list.Add(PullBenchPull);
            if (!list.Contains(PullBenchRelease)) list.Add(PullBenchRelease);
            if (!list.Contains(PullBenchCut)) list.Add(PullBenchCut);
            inv.Effects = list.ToArray();
        }

        IEnumerator PullBench(ProcedureAction x, PlanStructure s)
        {
            DissectWorld w = DissectWorld.Instance;
            if (x.Effect == PullBenchRelease)
            {
                if (_pullOwner >= 0 && _pullTissue != null)
                {
                    _pullTissue.Release(_pullOwner);
                    Debug.Log("[Surgeo] Pull bench: let go (handle at " + (_pullHandle != null ? _pullHandle.position.ToString("F4") : "none") + ").");
                }
                else Debug.Log("[Surgeo] Pull bench: nothing held to let go.");
                _pullOwner = -1; _pullTissue = null;
                yield return Wait(0.5f);
                yield break;
            }
            if (w == null) { PlanFail(x, "pull bench: no particle world"); yield break; }
            if (x.Effect == PullBenchCut)
            {
                if (s == null || s.World == null) { PlanFail(x, "pull bench: '" + x.Structure + "' is not a structure the particle world holds"); yield break; }
                Vector3 cat = WorldPlanNow(s, x.Share, out Vector3 axis);
                float half = (x.Distance > 0f ? x.Distance : 40f) * 0.001f;
                Vector3 cu = Vector3.Cross(axis, Anterior);
                if (cu.sqrMagnitude < 1e-6f) cu = Vector3.Cross(axis, Cranial);
                cu.Normalize();
                Vector3 cv = Vector3.Cross(axis, cu).normalized;
                s.World.Cut(cat - cu * half - cv * half, cat - cu * half + cv * half, cat + cu * half - cv * half, cat + cu * half + cv * half);
                float cutAsked = Time.time;
                yield return null;
                while (Time.time - cutAsked < 5f && w.CutsPending) yield return null;
                yield return Wait(0.5f);
                int pieces = s.World is WorldTissue wt ? w.TissuePieces(wt) : -1;
                Debug.Log("[Surgeo] Pull bench: cut across " + s.Name + " at share " + x.Share.ToString("0.00") + ", a square of half " + (half * 1e3f).ToString("0") + " mm at " + cat.ToString("F4")
                          + ", normal " + axis.ToString("F3") + ": " + (pieces < 0 ? "pieces not counted" : pieces + (pieces == 1 ? " piece" : " pieces")) + (w.CutsPending ? " (the cut was still being applied)" : "") + ".");
                yield break;
            }
            if (x.Move == null || x.Move.Length != 3) { PlanFail(x, "pull bench: Move needs 3 numbers (mm left, cranial, anterior)"); yield break; }
            if (_pullOwner < 0)
            {
                if (s == null || s.World == null) { PlanFail(x, "pull bench: '" + x.Structure + "' is not a structure the particle world holds"); yield break; }
                Vector3 at = WorldPlanNow(s, x.Share, out _);
                float reach = (x.Distance > 0f ? x.Distance : 6f) * 0.001f;
                if (_pullHandle == null) _pullHandle = new GameObject("Pull bench handle").transform;
                _pullHandle.SetPositionAndRotation(at, Quaternion.identity);
                Scope(at + Anterior * 0.003f, 0.09f);
                yield return Wait(1f);
                at = WorldPlanNow(s, x.Share, out _);
                _pullHandle.SetPositionAndRotation(at, Quaternion.identity);
                int owner = GrabOwnerIds.Next();
                int since = w.StepNow + 1;
                if (!s.World.Grasp(at, reach, owner, _pullHandle)) { PlanFail(x, "pull bench: the world took no hold on " + s.Name); yield break; }
                _pullOwner = owner; _pullTissue = s.World;
                List<int> ids = null;
                float asked = Time.time;
                while (Time.time - asked < 3f && !w.HeldTry(owner, since, out ids)) yield return null;
                int n = ids != null ? ids.Count : -1;
                Debug.Log("[Surgeo] Pull bench: hold on " + s.Name + " at " + at.ToString("F4") + ", reach " + (reach * 1e3f).ToString("0.0") + " mm asked: " + (n < 0 ? "held set not read back" : n + " particles held") + ".");
                if (n >= 0 && n < 3)
                {
                    s.World.Release(owner); _pullOwner = -1; _pullTissue = null;
                    PlanFail(x, "pull bench: the hold took " + n + " particles of " + s.Name + " (at least 3 needed)");
                    yield break;
                }
            }
            Vector3 move = (PatientLeft * x.Move[0] + Cranial * x.Move[1] + Anterior * x.Move[2]) * 0.001f;
            Vector3 p0 = _pullHandle.position;
            float seconds = Mathf.Max(0.5f, move.magnitude / PullBenchSpeed), t0 = Time.time;
            while (Time.time - t0 < seconds)
            {
                _pullHandle.position = p0 + move * Mathf.Clamp01((Time.time - t0) / seconds);
                yield return null;
            }
            _pullHandle.position = p0 + move;
            yield return Wait(0.5f);
            Debug.Log("[Surgeo] Pull bench: handle moved " + (move.magnitude * 1e3f).ToString("0.0") + " mm (left " + x.Move[0].ToString("0.0") + ", cranial " + x.Move[1].ToString("0.0") + ", anterior " + x.Move[2].ToString("0.0") +
                      ") in " + seconds.ToString("0.0") + " s, from " + p0.ToString("F4") + " to " + _pullHandle.position.ToString("F4") + ".");
        }

        /// <summary>-surgeo-selfcheck-scripted-moves 1: an effect is about to play.</summary>
        void ScriptedMoveNote(string effect)
        {
            if (!ScriptedMoveCheck) return;
            bool organMove = effect != "table_tilt" && !PullBenchEffect(effect);
            _scriptedEffects++;
            if (organMove) _scriptedMoves++;
            Debug.Log("[Surgeo] SELFCHECK scripted_move step='" + Phase + "' effect='" + effect + "' organ_move=" + (organMove ? 1 : 0) + " organ_moves_so_far=" + _scriptedMoves + " " + (organMove ? "FAIL" : "PASS"));
        }

        /// <summary>-surgeo-selfcheck-scripted-moves 1: the description has played.</summary>
        void ScriptedMoveTotal()
        {
            if (!ScriptedMoveCheck) return;
            Debug.Log("[Surgeo] SELFCHECK scripted_move step='" + Phase + "' total effects=" + _scriptedEffects + " organ_moves=" + _scriptedMoves + " " + (_scriptedMoves == 0 ? "PASS" : "FAIL"));
        }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// -surgeo-world-follow-moves 1 (default off; the world's side is DissectWorld.FollowMoves.cs): a written procedure's "effect" is
    /// checked and measured. An effect that moved nothing (no handler, no organ move of its label, no blend's weight changed) logs a
    /// WARNING instead of the silent "done"; a move of no parts, or whose weight did not change, a WARNING with its part count and final
    /// weight. Each blend the effect moved gets one line for its static meshes (parts, vertices moved, mean and largest displacement at
    /// its weight now) and, once the world has read its particles back, one line for its simulated particles (asked and achieved
    /// displacement). Off: PlanEffect is called as before.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly bool FollowMovesOn = DissectWorld.FollowMovesOn;

        IEnumerator PlanEffectFollow(string name)
        {
            var blends = new List<MeshBlend>();
            if (Director != null)
            {
                if (Director.TableTilt != null) blends.Add(Director.TableTilt);
                foreach (MeshBlend m in Director.Moves) if (m != null && !blends.Contains(m)) blends.Add(m);
            }
            var before = new float[blends.Count];
            for (int i = 0; i < blends.Count; i++) before[i] = blends[i].Weight;
            MeshBlend named = null;
            if (name == "table_tilt" && Director != null) named = Director.TableTilt;
            else foreach (MeshBlend m in blends) if (string.Equals(m.Label, name, StringComparison.OrdinalIgnoreCase)) { named = m; break; }

            yield return PlanEffect(name);

            var moved = new List<MeshBlend>();
            for (int i = 0; i < blends.Count; i++) if (Mathf.Abs(blends[i].Weight - before[i]) > 1e-4f) moved.Add(blends[i]);
            if (named == null && moved.Count == 0)
            {
                var labels = new List<string>();
                foreach (MeshBlend m in blends) labels.Add("'" + m.Label + "' (" + m.Entries.Count + " parts)");
                Debug.LogWarning("[Surgeo] Plan: effect '" + name + "' did NOTHING: no handler and no organ move of that label in the scene; 0 parts moved, no blend's weight changed (the scene's moves: " +
                                 (labels.Count > 0 ? string.Join(", ", labels) : "none") + ")" + (PlanDataMoves ? "." : "; a data case's Moves need -surgeo-data-moves 1 at the scene's build and in the player."));
                yield break;
            }
            if (named != null && !moved.Contains(named))
                Debug.LogWarning("[Surgeo] Plan: effect '" + name + "': organ move '" + named.Label + "' (" + named.Entries.Count + " parts) did not move: its weight stayed " + named.Weight.ToString("0.000") +
                                 (PlanDataMoves || name == "table_tilt" ? "" : " (a data case's Moves need -surgeo-data-moves 1)") + ".");
            foreach (MeshBlend m in moved)
            {
                if (m.Entries.Count == 0)
                {
                    Debug.LogWarning("[Surgeo] Plan: effect '" + name + "': organ move '" + m.Label + "' moves 0 parts (final weight " + m.Weight.ToString("0.000") + "): its selector matched no static part.");
                }
                else
                {
                    int verts = 0, movedV = 0; double sum = 0; float max = 0f; int unread = 0;
                    foreach (MeshBlend.Entry e in m.Entries)
                    {
                        if (e.Filter == null || e.From == null || e.To == null) continue;
                        if (!e.From.isReadable || !e.To.isReadable) { unread++; continue; }
                        Vector3[] f = e.From.vertices, t = e.To.vertices;
                        if (f.Length != t.Length) { unread++; continue; }
                        Matrix4x4 l2w = e.Filter.transform.localToWorldMatrix;
                        verts += f.Length;
                        for (int v = 0; v < f.Length; v++)
                        {
                            float dm = l2w.MultiplyVector(t[v] - f[v]).magnitude * m.Weight;
                            if (dm <= 1e-6f) continue;
                            movedV++; sum += dm; max = Mathf.Max(max, dm);
                        }
                    }
                    Debug.Log("[Surgeo] Plan: effect '" + name + "': move '" + m.Label + "' at weight " + m.Weight.ToString("0.000") + ": static parts " + m.Entries.Count + ", " + movedV + " of " + verts +
                              " vertices moved, mean " + (movedV > 0 ? sum / movedV * 1e3 : 0).ToString("0.0") + " mm, max " + (max * 1e3f).ToString("0.0") + " mm" + (unread > 0 ? " (" + unread + " parts not readable, not counted)" : "") + ".");
                }
                DissectWorld w = DissectWorld.Instance;
                if (w != null) StartCoroutine(FollowWorldReport(name, m, w, w.FollowStepNow));
            }
        }

        /// <summary>The world's side of a move, once a position readback after the effect's end is in (up to 4 s); the procedure goes on meanwhile.</summary>
        static IEnumerator FollowWorldReport(string name, MeshBlend m, DissectWorld w, int afterStep)
        {
            float t0 = Time.unscaledTime;
            string line;
            while (!w.FollowMoveMeasure(m, afterStep, out line))
            {
                if (Time.unscaledTime - t0 > 4f) { Debug.LogWarning("[Surgeo] Plan: effect '" + name + "': move '" + m.Label + "' in the world: no position readback in 4 s; not measured."); yield break; }
                yield return null;
            }
            Debug.Log("[Surgeo] Plan: effect '" + name + "': move '" + m.Label + "' in the world: " + line + ".");
        }
    }
}

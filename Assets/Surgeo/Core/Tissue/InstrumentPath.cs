using System;
using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    /// <summary>How an instrument's move inside the abdomen is checked (see <see cref="InstrumentPath"/>).</summary>
    public sealed class InstrumentPathSettings
    {
        /// <summary>A shaft point nearer tissue than this (m) blocks the move (the clearance is to the shaft's axis).</summary>
        public float Margin = 0.0005f;
        /// <summary>From the pivot inwards the shaft lies in the wall until its first point in the cavity, at most this far (m).</summary>
        public float MaxWall = 0.06f;
        /// <summary>The jaws work on tissue: the last part of the shaft (m) is not checked where the move starts and ends.</summary>
        public float TipSpare = 0.012f;
        /// <summary>The tip moves at most this far (m) between checked poses.</summary>
        public float Step = 0.003f;
        /// <summary>Points along the shaft this far apart (m).</summary>
        public float ShaftStep = 0.004f;
        /// <summary>The least depth (m) past the pivot the tip is drawn back to for a move round tissue.</summary>
        public float MinDepth = 0.035f;
        /// <summary>The depths tried for the move round tissue go down by this much (m) from the shallower end.</summary>
        public float DepthStep = 0.01f;
        /// <summary>The shells ClearGoal looks on are this far apart (m).</summary>
        public float ShiftStep = 0.002f;
        /// <summary>A goal whose own shaft passes tissue is moved at most this far (m) to one whose shaft does not (ClearGoal).</summary>
        public float MaxGoalShift = 0.012f;
    }

    /// <summary>How a planned move goes.</summary>
    public enum InstrumentPathKind
    {
        /// <summary>The tip straight to the goal: the shaft passes no tissue.</summary>
        Straight,
        /// <summary>Drawn back along the shaft, turned about the pivot in the cavity, pushed in along the new line.</summary>
        Around,
        /// <summary>No clear way found (the goal's own shaft passes tissue, or every turn does): straight.</summary>
        Blocked,
    }

    /// <summary>
    /// The way a laparoscopic instrument's tip goes from one point to another inside the abdomen. The instrument is a
    /// lever through the port's pivot in the wall, so a straight move of the tip sweeps the whole shaft round the
    /// pivot; across an organ the shaft (and the tip) pass through it. A surgeon draws the instrument back first, turns
    /// it in the gas and pushes it in again along the new line. Plan does the same when the straight move is not clear:
    /// it draws the tip back along its shaft to a depth where the turn about the pivot passes no tissue, turns there and
    /// pushes in along the goal's line (whose shaft is the goal's own). The clearance function gives the distance (m) from
    /// a point to the nearest tissue, 0 or less inside tissue.
    /// </summary>
    public static class InstrumentPath
    {
        /// <summary>
        /// True when the shaft through the pivot with its tip at the point passes no tissue: its points from where it
        /// leaves the wall (its first point in the cavity, at most MaxWall from the pivot) to spare (m) before the tip.
        /// at: the first blocked point.
        /// </summary>
        /// <summary>
        /// How much of the shaft (m) from pivot to spare short of the tip lies in tissue or within Margin of it, once inside the
        /// cavity (as <see cref="PoseClear"/>): a shaft that grazes a surface has a few mm, one through an organ centimetres.
        /// </summary>
        public static float BlockedLength(Vec3 pivot, Vec3 tip, Func<Vec3, float> clearance, InstrumentPathSettings s, float spare)
        {
            Vec3 d = tip - pivot;
            float length = d.Length;
            float end = length - spare;
            if (length < 1e-6f || end <= 0f) return 0f;
            Vec3 dir = d / length;
            bool inCavity = false;
            int n = Math.Max(1, (int)Math.Ceiling(end / s.ShaftStep));
            float blocked = 0f, step = end / n;
            for (int i = 0; i <= n; i++)
            {
                float t = end * i / n;
                float c = clearance(pivot + dir * t);
                if (!inCavity)
                {
                    if (c > s.Margin) { inCavity = true; continue; }
                    if (t < s.MaxWall) continue;
                }
                if (c <= s.Margin) blocked += step;
            }
            return blocked;
        }

        public static bool PoseClear(Vec3 pivot, Vec3 tip, Func<Vec3, float> clearance, InstrumentPathSettings s, float spare, out Vec3 at)
        {
            at = tip;
            Vec3 d = tip - pivot;
            float length = d.Length;
            if (length < 1e-6f) return true;
            Vec3 dir = d / length;
            float end = length - spare;
            if (end <= 0f) return true;
            bool inCavity = false;
            int n = Math.Max(1, (int)Math.Ceiling(end / s.ShaftStep));
            for (int i = 0; i <= n; i++)
            {
                float t = end * i / n;
                Vec3 p = pivot + dir * t;
                float c = clearance(p);
                if (!inCavity)
                {
                    if (c > s.Margin) { inCavity = true; continue; }
                    if (t < s.MaxWall) continue;
                }
                if (c <= s.Margin) { at = p; return false; }
            }
            return true;
        }

        /// <summary>True when the tip's straight move from a to b passes no tissue (the shaft through the pivot at every pose).</summary>
        public static bool SegmentClear(Vec3 pivot, Vec3 a, Vec3 b, Func<Vec3, float> clearance, InstrumentPathSettings s, out Vec3 at)
        {
            at = b;
            float length = (b - a).Length;
            int n = Math.Max(1, (int)Math.Ceiling(length / s.Step));
            for (int i = 0; i <= n; i++)
            {
                float u = (float)i / n;
                // The jaws are on tissue at both ends: the spare shrinks to nothing a spare's length from them.
                float fromEnds = Math.Min(u, 1f - u) * length;
                float spare = Math.Max(0f, s.TipSpare - fromEnds);
                if (!PoseClear(pivot, Vec3.Lerp(a, b, u), clearance, s, spare, out at)) return false;
            }
            return true;
        }

        /// <summary>The tip at depth past the pivot, turned from direction a to direction b (both unit).</summary>
        public static Vec3 Arc(Vec3 pivot, Vec3 a, Vec3 b, float depth, float u)
        {
            float cos = Math.Max(-1f, Math.Min(1f, Vec3.Dot(a, b)));
            float angle = (float)Math.Acos(cos);
            if (angle < 1e-4f) return pivot + Vec3.Lerp(a, b, u).Normalized * depth;
            float sin = (float)Math.Sin(angle);
            Vec3 dir = a * ((float)Math.Sin((1f - u) * angle) / sin) + b * ((float)Math.Sin(u * angle) / sin);
            return pivot + dir.Normalized * depth;
        }

        /// <summary>True when the turn at depth from direction a to b passes no tissue.</summary>
        public static bool ArcClear(Vec3 pivot, Vec3 a, Vec3 b, float depth, Func<Vec3, float> clearance, InstrumentPathSettings s, out Vec3 at)
        {
            at = pivot + b * depth;
            float angle = (float)Math.Acos(Math.Max(-1f, Math.Min(1f, Vec3.Dot(a, b))));
            int n = Math.Max(1, (int)Math.Ceiling(angle * depth / s.Step));
            for (int i = 0; i <= n; i++)
                if (!PoseClear(pivot, Arc(pivot, a, b, depth, (float)i / n), clearance, s, 0f, out at)) return false;
            return true;
        }

        /// <summary>
        /// Plans the move of the tip from from to to: the waypoints the tip goes through after from (the last is to).
        /// Straight when the straight move is clear; Around (drawn back to the deepest clear turning depth, turned,
        /// pushed in) when the goal's shaft is clear and a turn is; Blocked (straight) otherwise.
        /// </summary>
        /// <summary>
        /// The nearest point to goal (at most maxShift away, on shells ShiftStep apart, 26 ways each) whose shaft through
        /// the pivot passes no tissue (PoseClear with TipSpare): the goal a surgeon would come at from this port when the
        /// goal's own line passes an organ (the jaws still reach the tissue near it). False when none is.
        /// </summary>
        public static bool ClearGoal(Vec3 pivot, Vec3 goal, Func<Vec3, float> clearance, InstrumentPathSettings s, float maxShift, out Vec3 found)
        {
            found = goal;
            if (PoseClear(pivot, goal, clearance, s, s.TipSpare, out _)) return true;
            for (float r = s.ShiftStep; r <= maxShift + 1e-6f; r += s.ShiftStep)
                for (int x = -1; x <= 1; x++)
                    for (int y = -1; y <= 1; y++)
                        for (int z = -1; z <= 1; z++)
                        {
                            if (x == 0 && y == 0 && z == 0) continue;
                            Vec3 d = new Vec3(x, y, z);
                            Vec3 p = goal + d * (r / (float)Math.Sqrt(d.LengthSq));
                            if (clearance(p) <= 0f) continue;
                            if (!PoseClear(pivot, p, clearance, s, s.TipSpare, out _)) continue;
                            found = p;
                            return true;
                        }
            return false;
        }

        public static InstrumentPathKind Plan(Vec3 pivot, Vec3 from, Vec3 to, Func<Vec3, float> clearance, InstrumentPathSettings s, List<Vec3> waypoints)
        {
            waypoints.Clear();
            if (SegmentClear(pivot, from, to, clearance, s, out _)) { waypoints.Add(to); return InstrumentPathKind.Straight; }
            Vec3 da = from - pivot, db = to - pivot;
            float a = da.Length, b = db.Length;
            if (a < 1e-5f || b < 1e-5f || !PoseClear(pivot, to, clearance, s, s.TipSpare, out _)) { waypoints.Add(to); return InstrumentPathKind.Blocked; }
            da = da / a; db = db / b;
            float top = Math.Min(a, b);
            for (float depth = top; depth >= Math.Min(top, s.MinDepth) - 1e-6f; depth -= s.DepthStep)
            {
                if (!ArcClear(pivot, da, db, depth, clearance, s, out _)) continue;
                if (depth < a - 1e-4f) waypoints.Add(pivot + da * depth);
                float angle = (float)Math.Acos(Math.Max(-1f, Math.Min(1f, Vec3.Dot(da, db))));
                int n = Math.Max(1, (int)Math.Ceiling(angle / 0.15f));
                for (int i = 1; i <= n; i++) waypoints.Add(Arc(pivot, da, db, depth, (float)i / n));
                if (depth < b - 1e-4f) waypoints.Add(to);
                else waypoints[waypoints.Count - 1] = to;
                return InstrumentPathKind.Around;
            }
            waypoints.Add(to);
            return InstrumentPathKind.Blocked;
        }
    }
}

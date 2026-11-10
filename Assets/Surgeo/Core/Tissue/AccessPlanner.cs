using System;
using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    /// <summary>One piece of work for an instrument, as the procedure describes it (no coordinates of how to get there).</summary>
    public sealed class AccessTask
    {
        public string Name = "";
        /// <summary>Where the jaws work (m, the frame of the clearance).</summary>
        public Vec3 Goal;
        /// <summary>The jaws may work anywhere within this (m) of Goal that <see cref="OnWork"/> allows (0: at Goal only).</summary>
        public float Tolerance;
        /// <summary>True for a point the jaws may work at instead of Goal (on the organ's surface, on the tube): null allows any.</summary>
        public Func<Vec3, bool> OnWork;
        /// <summary>The shaft should lie square to this (a tube clipped or cut across; zero: any).</summary>
        public Vec3 SquareTo;
        /// <summary>The shaft should come along this (out of the tissue's surface towards the instrument; zero: any).</summary>
        public Vec3 Along;
        /// <summary>The instrument stays in its port, holding, until the task named here is done (a grasper that retracts); null: free once done.</summary>
        public string HoldsUntil;
        /// <summary>The instrument's shaft diameter (m): it needs a port at least as wide.</summary>
        public float Diameter = 0.005f;
    }

    /// <summary>A port: where the shaft pivots in the wall.</summary>
    public struct AccessPort
    {
        public string Name;
        public Vec3 Pivot;
        public float Diameter;
        /// <summary>The scope's port: no instrument works through it.</summary>
        public bool Camera;
        /// <summary>
        /// How far (m) the shaft runs in the wall at this port (0: not known, the settings' MaxWall). Give it: with the
        /// default 6 cm an organ lying against the wall under the port counts as wall, and shafts were planned through it.
        /// </summary>
        public float Wall;
    }

    /// <summary>How one task would be done from one port.</summary>
    public struct AccessOption
    {
        public int Port;
        /// <summary>Where the jaws work (Goal, or the nearest allowed point the shaft reaches clear).</summary>
        public Vec3 Goal;
        /// <summary>Shaft (m) in or against tissue on the goal's line: 0 is reachable.</summary>
        public float Blocked;
        /// <summary>Where the shaft first meets tissue (when Blocked): what lies there is what has to be drawn aside first.</summary>
        public Vec3 BlockedAt;
        /// <summary>The least clearance (m) of the shaft, the depth (m) past the pivot, how far the goal was moved (m).</summary>
        public float Clearance, Depth, Shift;
        /// <summary>How far (m) the shaft runs in the wall from the pivot before it is in the gas.</summary>
        public float Wall;
        /// <summary>The shaft's angle (rad) off what the task asks (SquareTo, Along): 0 is as asked.</summary>
        public float OffAxis;
        /// <summary>Lower is better; blocked options are worse than every clear one.</summary>
        public float Cost;
        public bool Clear => Blocked <= 0f;
    }

    public sealed class AccessSettings
    {
        public InstrumentPathSettings Path = new InstrumentPathSettings();
        /// <summary>The instrument works between these depths (m) past the pivot (too shallow: no leverage; too deep: its length).</summary>
        public float MinDepth = 0.05f, MaxDepth = 0.30f, BestDepth = 0.14f;
        /// <summary>Costs (m each): of a radian off the asked axis, of a metre the goal is moved, of a metre off the best depth, of a metre short of KeepOff.</summary>
        public float AxisCost = 0.03f, ShiftCost = 2f, DepthCost = 0.15f, NearCost = 2f;
        public float KeepOff = 0.006f;
        /// <summary>A shaft that runs further than this (m) in the wall goes through it aslant: each metre more costs WallCost.</summary>
        public float WallMost = 0.035f, WallCost = 1f;
        /// <summary>A port's shaft may be in the wall this much (m) further than the port's Wall (the wall is thicker aslant).</summary>
        public float WallSlack = 0.01f;
        /// <summary>Two instruments at work together should meet at an angle in this range (rad): under it they fight, over it the hands cross.</summary>
        public float MinMeet = 0.45f, MaxMeet = 1.9f;
        /// <summary>Ports are at least this far apart (m).</summary>
        public float PortGap = 0.05f;
    }

    /// <summary>
    /// Chooses how each piece of work is reached: which port, and where on the tissue, so that the shaft's own line is
    /// clear before the instrument moves at all. The scripted surgeons give each instrument a fixed port and a fixed
    /// point; when that line passes an organ no way of moving helps, and the tool goes through it (lap chole: the hook
    /// and the clip applier from the epigastric port, while the same goals were clear from another port). This ranks
    /// the ports for a task (<see cref="Rank"/>), assigns ports over a whole procedure so that instruments that hold
    /// keep theirs (<see cref="Assign"/>), and chooses port sites on the wall for a set of tasks (<see cref="ChooseSites"/>).
    /// What stays blocked from every port comes back with the point where the shaft first meets tissue: the organ
    /// there has to be retracted first. All of it runs when a step is planned, never per frame.
    /// </summary>
    public static class AccessPlanner
    {
        /// <summary>The least clearance of the shaft from where it enters the cavity to spare short of the tip.</summary>
        public static float ShaftClearance(Vec3 pivot, Vec3 tip, Func<Vec3, float> clearance, InstrumentPathSettings s, float spare)
        {
            Vec3 d = tip - pivot;
            float length = d.Length, end = length - spare;
            if (length < 1e-6f || end <= 0f) return float.MaxValue;
            Vec3 dir = d / length;
            bool inCavity = false;
            float least = float.MaxValue;
            int n = Math.Max(1, (int)Math.Ceiling(end / s.ShaftStep));
            for (int i = 0; i <= n; i++)
            {
                float t = end * i / n;
                float c = clearance(pivot + dir * t);
                if (!inCavity)
                {
                    if (c > s.Margin) inCavity = true;
                    else if (t < s.MaxWall) continue;
                }
                least = Math.Min(least, c);
            }
            return least;
        }

        /// <summary>How far (m) along the line from the pivot to the tip the shaft is in the wall (to its first point in the gas); the whole length when it never is.</summary>
        public static float WallLength(Vec3 pivot, Vec3 tip, Func<Vec3, float> clearance, InstrumentPathSettings s)
        {
            Vec3 d = tip - pivot;
            float length = d.Length;
            if (length < 1e-6f) return 0f;
            Vec3 dir = d / length;
            for (float t = 0f; t < length; t += 0.002f)
                if (clearance(pivot + dir * t) > s.Margin) return t;
            return length;
        }

        /// <summary>How the task would be done from the port (the goal moved within its tolerance when its own line is blocked).</summary>
        public static AccessOption From(AccessPort port, int index, AccessTask task, Func<Vec3, float> clearance, AccessSettings a)
        {
            InstrumentPathSettings s = a.Path;
            float maxWall = s.MaxWall;
            if (port.Wall > 0f) s.MaxWall = port.Wall + a.WallSlack;
            try { return FromWith(port, index, task, clearance, a, s); }
            finally { s.MaxWall = maxWall; }
        }

        static AccessOption FromWith(AccessPort port, int index, AccessTask task, Func<Vec3, float> clearance, AccessSettings a, InstrumentPathSettings s)
        {
            var o = new AccessOption { Port = index, Goal = task.Goal };
            bool clear = InstrumentPath.PoseClear(port.Pivot, task.Goal, clearance, s, s.TipSpare, out Vec3 at);
            if (!clear && task.Tolerance > 0f)
            {
                // The nearest allowed point whose line is clear, on shells out from the goal (26 ways each).
                for (float r = s.ShiftStep; r <= task.Tolerance + 1e-6f && !clear; r += s.ShiftStep)
                    for (int x = -1; x <= 1 && !clear; x++)
                        for (int y = -1; y <= 1 && !clear; y++)
                            for (int z = -1; z <= 1 && !clear; z++)
                            {
                                if (x == 0 && y == 0 && z == 0) continue;
                                var d = new Vec3(x, y, z);
                                Vec3 p = task.Goal + d * (r / d.Length);
                                if (task.OnWork != null && !task.OnWork(p)) continue;
                                if (!InstrumentPath.PoseClear(port.Pivot, p, clearance, s, s.TipSpare, out _)) continue;
                                o.Goal = p; o.Shift = r; clear = true;
                            }
            }
            o.BlockedAt = at;
            o.Blocked = clear ? 0f : Math.Max(s.ShaftStep, InstrumentPath.BlockedLength(port.Pivot, task.Goal, clearance, s, s.TipSpare));
            Vec3 shaft = o.Goal - port.Pivot;
            o.Depth = shaft.Length;
            // A shaft that is never in the gas short of its jaws runs in the wall all its way (the pose check lets the
            // wall's part of the shaft be): not a way in.
            o.Wall = WallLength(port.Pivot, o.Goal, clearance, s);
            if (clear && o.Wall >= o.Depth - s.TipSpare) { clear = false; o.Blocked = o.Depth; o.BlockedAt = port.Pivot; }
            Vec3 dir = o.Depth > 1e-6f ? shaft / o.Depth : new Vec3(0f, 0f, 1f);
            o.Clearance = ShaftClearance(port.Pivot, o.Goal, clearance, s, s.TipSpare);
            float off = 0f;
            if (task.SquareTo.LengthSq > 1e-10f) off += (float)Math.Abs(Math.Asin(Math.Max(-1f, Math.Min(1f, Vec3.Dot(dir, task.SquareTo.Normalized)))));
            if (task.Along.LengthSq > 1e-10f) off += (float)Math.Acos(Math.Max(-1f, Math.Min(1f, -Vec3.Dot(dir, task.Along.Normalized))));
            o.OffAxis = off;
            float depthOff = Math.Abs(o.Depth - a.BestDepth);
            if (o.Depth < a.MinDepth || o.Depth > a.MaxDepth) depthOff += 1f;
            o.Cost = a.AxisCost * off + a.ShiftCost * o.Shift + a.DepthCost * depthOff + a.NearCost * Math.Max(0f, a.KeepOff - Math.Max(0f, o.Clearance));
            o.Cost += a.WallCost * Math.Max(0f, o.Wall - a.WallMost);
            if (port.Diameter + 1e-5f < task.Diameter) o.Cost += 1000f; // the shaft does not go through the cannula: never, whatever else is blocked
            if (!clear) o.Cost += 10f + 100f * o.Blocked;
            return o;
        }

        /// <summary>Every working port's way of doing the task, the best first.</summary>
        public static List<AccessOption> Rank(IReadOnlyList<AccessPort> ports, AccessTask task, Func<Vec3, float> clearance, AccessSettings a)
        {
            var options = new List<AccessOption>(ports.Count);
            for (int i = 0; i < ports.Count; i++)
                if (!ports[i].Camera) options.Add(From(ports[i], i, task, clearance, a));
            options.Sort((p, q) => p.Cost.CompareTo(q.Cost));
            return options;
        }

        /// <summary>
        /// Ports for a whole procedure, the tasks in order: the cheapest assignment in which no port has two instruments
        /// at once (an instrument that holds keeps its port until the task named in HoldsUntil is done) and instruments at
        /// work together meet at a workable angle. Returns each task's option (its Port; Blocked over 0 where no free
        /// port reaches it clear) and the total cost.
        /// </summary>
        public static AccessOption[] Assign(IReadOnlyList<AccessPort> ports, IReadOnlyList<AccessTask> tasks, Func<Vec3, float> clearance, AccessSettings a, out float total)
        {
            int n = tasks.Count;
            var options = new AccessOption[n][];
            for (int t = 0; t < n; t++)
            {
                options[t] = new AccessOption[ports.Count];
                for (int p = 0; p < ports.Count; p++) options[t][p] = From(ports[p], p, tasks[t], clearance, a);
            }
            // Until which task each one keeps its port.
            var until = new int[n];
            for (int t = 0; t < n; t++)
            {
                until[t] = t;
                if (tasks[t].HoldsUntil == null) continue;
                until[t] = n - 1;
                for (int u = t + 1; u < n; u++) if (tasks[u].Name == tasks[t].HoldsUntil) { until[t] = u; break; }
            }
            var best = new AccessOption[n];
            var now = new int[n];
            float bestCost = float.MaxValue;
            void Search(int t, float cost)
            {
                if (cost >= bestCost) return;
                if (t == n)
                {
                    bestCost = cost;
                    for (int i = 0; i < n; i++) best[i] = options[i][now[i]];
                    return;
                }
                for (int p = 0; p < ports.Count; p++)
                {
                    if (ports[p].Camera) continue;
                    bool busy = false;
                    float meet = 0f;
                    for (int e = 0; e < t; e++)
                    {
                        if (until[e] < t) continue;
                        if (now[e] == p) { busy = true; break; }
                        // Two instruments at work near each other: the angle their shafts meet at.
                        Vec3 ga = options[e][now[e]].Goal, gb = options[t][p].Goal;
                        if ((ga - gb).Length > 0.06f) continue;
                        Vec3 da = (ga - ports[now[e]].Pivot).Normalized, db = (gb - ports[p].Pivot).Normalized;
                        float angle = (float)Math.Acos(Math.Max(-1f, Math.Min(1f, Vec3.Dot(da, db))));
                        if (angle < a.MinMeet) meet += a.AxisCost * (a.MinMeet - angle) * 2f;
                        if (angle > a.MaxMeet) meet += a.AxisCost * (angle - a.MaxMeet) * 2f;
                    }
                    if (busy) continue;
                    now[t] = p;
                    Search(t + 1, cost + options[t][p].Cost + meet);
                }
            }
            Search(0, 0f);
            total = bestCost;
            return best;
        }

        /// <summary>
        /// Port sites for a procedure: count of the candidate pivots (points in the wall, e.g. a grid over the domed skin)
        /// from which the tasks are done at the least cost (<see cref="Assign"/> over each set tried), no two nearer than
        /// PortGap nor nearer than that to a fixed port (the camera's). Greedy, then each site swapped for a better one
        /// until none is. Run when the case is built, not at run time.
        /// </summary>
        public static int[] ChooseSites(IReadOnlyList<AccessPort> candidates, IReadOnlyList<AccessPort> fixedPorts, IReadOnlyList<AccessTask> tasks, int count, Func<Vec3, float> clearance, AccessSettings a, out float total)
        {
            int n = tasks.Count, m = candidates.Count;
            // Each task from each candidate, once.
            var cost = new AccessOption[m][];
            for (int c = 0; c < m; c++)
            {
                cost[c] = new AccessOption[n];
                for (int t = 0; t < n; t++) cost[c][t] = From(candidates[c], c, tasks[t], clearance, a);
            }
            var chosen = new List<int>();
            var ports = new List<AccessPort>();
            float Score(List<int> set)
            {
                ports.Clear();
                foreach (AccessPort f in fixedPorts) ports.Add(f);
                foreach (int c in set) ports.Add(candidates[c]);
                Assign(ports, tasks, clearance, a, out float sum);
                return sum;
            }
            bool Apart(int c, List<int> set, int but)
            {
                foreach (AccessPort f in fixedPorts) if ((f.Pivot - candidates[c].Pivot).Length < a.PortGap) return false;
                for (int i = 0; i < set.Count; i++) if (i != but && (candidates[set[i]].Pivot - candidates[c].Pivot).Length < a.PortGap) return false;
                return true;
            }
            // Greedy by each candidate's own costs (the cheap bound), then refined with the true assignment.
            var least = new float[n];
            for (int t = 0; t < n; t++) least[t] = 1e4f;
            for (int k = 0; k < count; k++)
            {
                int bestC = -1;
                float bestGain = float.MinValue;
                for (int c = 0; c < m; c++)
                {
                    if (chosen.Contains(c) || !Apart(c, chosen, -1)) continue;
                    float gain = 0f;
                    for (int t = 0; t < n; t++) gain += Math.Max(0f, least[t] - cost[c][t].Cost);
                    if (gain > bestGain) { bestGain = gain; bestC = c; }
                }
                if (bestC < 0) break;
                chosen.Add(bestC);
                for (int t = 0; t < n; t++) least[t] = Math.Min(least[t], cost[bestC][t].Cost);
            }
            total = Score(chosen);
            // Candidates worth a swap: the few cheapest for each task.
            var worth = new HashSet<int>();
            for (int t = 0; t < n; t++)
            {
                var order = new List<int>(m);
                for (int c = 0; c < m; c++) order.Add(c);
                int tt = t;
                order.Sort((p, q) => cost[p][tt].Cost.CompareTo(cost[q][tt].Cost));
                for (int i = 0; i < Math.Min(6, m); i++) worth.Add(order[i]);
            }
            for (int round = 0; round < 4; round++)
            {
                bool better = false;
                for (int i = 0; i < chosen.Count; i++)
                    foreach (int c in worth)
                    {
                        if (chosen.Contains(c) || !Apart(c, chosen, i)) continue;
                        int old = chosen[i];
                        chosen[i] = c;
                        float sum = Score(chosen);
                        if (sum < total - 1e-5f) { total = sum; better = true; }
                        else chosen[i] = old;
                    }
                if (!better) break;
            }
            return chosen.ToArray();
        }
    }
}

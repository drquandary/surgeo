using System;
using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    /// <summary>How <see cref="PivotPathPlanner"/> searches.</summary>
    public sealed class PivotPlanSettings
    {
        /// <summary>The checks of single poses and moves (shared with <see cref="InstrumentPath"/>).</summary>
        public InstrumentPathSettings Path = new InstrumentPathSettings();
        /// <summary>Directions about the pivot this far apart (rad): 2 degrees is 4 mm of tip at 12 cm.</summary>
        public float AngleStep = 0.035f;
        /// <summary>Depths past the pivot this far apart (m).</summary>
        public float DepthStep = 0.006f;
        /// <summary>Directions are searched this far (rad) to either side of the turn from the start to the goal.</summary>
        public float Sideways = 0.5f;
        /// <summary>The shallowest depth (m) past the pivot the tip is drawn back to.</summary>
        public float MinDepth = 0.02f;
        /// <summary>A pose whose shaft is nearer tissue than this (m) costs more (the way keeps off tissue where it can).</summary>
        public float KeepOff = 0.004f;
        /// <summary>How much longer a way may be to keep KeepOff: a pose touching tissue counts 1 + Shy times its length.</summary>
        public float Shy = 2f;
        /// <summary>
        /// How greedy the search is: the straight distance still to go counts this many times (1: the shortest way, slow;
        /// over 1: up to that many times longer before it is pulled tight, and several times fewer lines marched).
        /// </summary>
        public float Greed = 1.6f;
        /// <summary>The search gives up after this many poses (the move is then Blocked).</summary>
        public int MaxExpand = 30000;
    }

    /// <summary>What a search cost (for the frame budget).</summary>
    public struct PivotPlanStats
    {
        /// <summary>Lines from the pivot marched, clearance samples taken, poses expanded.</summary>
        public int Rays, Samples, Expanded;
        /// <summary>The least clearance (m) of the shaft over the poses of the way found (the searched ones).</summary>
        public float WorstClearance;
    }

    /// <summary>
    /// The way of a laparoscopic instrument's tip from one point to another, searched over every pose the port allows.
    /// The instrument is a straight shaft through the port's pivot, so a pose is a direction from the pivot and a depth,
    /// and the shaft of a pose is the part of its direction's line up to its depth: a pose is free exactly when its depth
    /// is short of the first tissue on its line. So the free poses are what the pivot "sees" (a depth image from the
    /// port), one march along a line gives every depth on it, and a goal whose own line is free can always be reached
    /// (draw back, turn in the gas, push in). <see cref="InstrumentPath.Plan"/> tries the straight move and one turn at
    /// one depth along the great circle; this searches sideways and in depth at once (A* over directions by depths, the
    /// lines marched only as the search meets them), keeps off tissue where a slightly longer way does, then pulls the
    /// way tight (every kept leg checked densely). Planned once per move, not per frame.
    /// </summary>
    public sealed class PivotPathPlanner
    {
        public PivotPlanSettings Settings = new PivotPlanSettings();
        public PivotPlanStats Stats;

        Vec3 _pivot, _c, _e1, _e2;
        float _du, _dv, _r0, _dr;
        int _nu, _nv, _nk;
        Func<Vec3, float> _clear;
        // Per direction: the least clearance of the shaft up to each depth (null: not marched yet); -1 where blocked.
        float[][] _least;
        float[] _g;
        int[] _from;
        byte[] _state;
        readonly List<(float f, int node)> _heap = new List<(float, int)>(1024);
        readonly List<Vec3> _raw = new List<Vec3>(64);

        Vec3 Dir(int iu, int iv)
        {
            float a = (iu - _nu / 2) * _du, b = (iv - _nv / 2) * _dv;
            return (_c + _e1 * (float)Math.Tan(a) + _e2 * (float)Math.Tan(b)).Normalized;
        }

        Vec3 Tip(int iu, int iv, int k) => _pivot + Dir(iu, iv) * (_r0 + k * _dr);
        int Id(int iu, int iv, int k) => iu + _nu * (iv + _nv * k);

        /// <summary>The least clearance of the shaft of pose (iu, iv, k); -1 when it passes tissue or its tip is still in the wall.</summary>
        float Least(int iu, int iv, int k)
        {
            int d = iu + _nu * iv;
            float[] line = _least[d];
            if (line == null)
            {
                line = _least[d] = new float[_nk];
                InstrumentPathSettings s = Settings.Path;
                Vec3 dir = Dir(iu, iv);
                float top = _r0 + (_nk - 1) * _dr;
                bool inCavity = false, blocked = false;
                float least = float.MaxValue;
                int k0 = 0;
                Stats.Rays++;
                int n = Math.Max(1, (int)Math.Ceiling(top / s.ShaftStep));
                for (int i = 0; i <= n && k0 < _nk; i++)
                {
                    float t = top * i / n;
                    if (!blocked)
                    {
                        float c = _clear(_pivot + dir * t);
                        Stats.Samples++;
                        if (!inCavity)
                        {
                            if (c > s.Margin) inCavity = true;
                            else if (t >= s.MaxWall) blocked = true;
                        }
                        else if (c <= s.Margin) blocked = true;
                        if (inCavity && !blocked) least = Math.Min(least, c);
                    }
                    while (k0 < _nk && _r0 + k0 * _dr <= t + 1e-6f) line[k0++] = blocked || !inCavity ? -1f : least;
                    if (blocked) { while (k0 < _nk) line[k0++] = -1f; }
                }
                while (k0 < _nk) line[k0++] = blocked || !inCavity ? -1f : least;
            }
            return line[k];
        }

        void Push(float f, int node)
        {
            _heap.Add((f, node));
            int i = _heap.Count - 1;
            while (i > 0)
            {
                int p = (i - 1) / 2;
                if (_heap[p].f <= _heap[i].f) break;
                (_heap[p], _heap[i]) = (_heap[i], _heap[p]);
                i = p;
            }
        }

        int Pop()
        {
            int top = _heap[0].node;
            int last = _heap.Count - 1;
            _heap[0] = _heap[last];
            _heap.RemoveAt(last);
            int i = 0;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, m = i;
                if (l < last && _heap[l].f < _heap[m].f) m = l;
                if (r < last && _heap[r].f < _heap[m].f) m = r;
                if (m == i) break;
                (_heap[m], _heap[i]) = (_heap[i], _heap[m]);
                i = m;
            }
            return top;
        }

        /// <summary>
        /// True when the tip's straight move from a to b passes no tissue: the whole shaft at every pose, but for spareA
        /// (m) of its end at a and spareB at b, each shrinking to nothing that far along the move (the jaws are on tissue
        /// only where the move starts or ends).
        /// </summary>
        public static bool LegClear(Vec3 pivot, Vec3 a, Vec3 b, Func<Vec3, float> clearance, InstrumentPathSettings s, float spareA, float spareB)
        {
            float length = (b - a).Length;
            int n = Math.Max(1, (int)Math.Ceiling(length / s.Step));
            for (int i = 0; i <= n; i++)
            {
                float u = (float)i / n;
                float spare = Math.Max(Math.Max(0f, spareA - u * length), Math.Max(0f, spareB - (1f - u) * length));
                if (!InstrumentPath.PoseClear(pivot, Vec3.Lerp(a, b, u), clearance, s, spare, out _)) return false;
            }
            return true;
        }

        // The search in progress (Begin, Step).
        Vec3 _fromTip, _toTip, _goalTip;
        int _start, _goal, _ua, _ub, _v0, _ka, _kb, _tries;
        bool _searching;
        List<Vec3> _out;
        /// <summary>The kind of the move once Step has returned true.</summary>
        public InstrumentPathKind Kind { get; private set; }
        /// <summary>A leg between neighbouring poses the dense check refuses bars the deeper pose; the search is run again at most this often.</summary>
        public int MaxTries = 6;

        /// <summary>
        /// Plans the tip's move from from to to about the pivot: the waypoints after from (the last is to). Straight when
        /// the straight move is clear, Around when a way round tissue is found, Blocked (straight) when the goal's own
        /// line from this port passes tissue (no way of moving the tip helps: another port, another point on the
        /// tissue, or the tissue in the way drawn aside first, see <see cref="AccessPlanner"/>) or the search gives up.
        /// All at once; <see cref="Begin"/> and <see cref="Step"/> spread the same search over frames.
        /// </summary>
        public InstrumentPathKind Plan(Vec3 pivot, Vec3 from, Vec3 to, Func<Vec3, float> clearance, List<Vec3> waypoints)
        {
            if (Begin(pivot, from, to, clearance, waypoints)) return Kind;
            while (!Step(int.MaxValue)) { }
            return Kind;
        }

        /// <summary>
        /// Starts a plan (as <see cref="Plan"/>). True when it is settled at once (the straight move is clear, or the
        /// goal's own line is not): Kind and the waypoints are set. Otherwise call <see cref="Step"/> each frame until
        /// it returns true. The clearance must stay valid (and should not change much) until then.
        /// </summary>
        public bool Begin(Vec3 pivot, Vec3 from, Vec3 to, Func<Vec3, float> clearance, List<Vec3> waypoints)
        {
            waypoints.Clear();
            _out = waypoints;
            _searching = false;
            Stats = default;
            Stats.WorstClearance = float.MaxValue;
            InstrumentPathSettings s = Settings.Path;
            _fromTip = from; _toTip = to;
            if (InstrumentPath.SegmentClear(pivot, from, to, clearance, s, out _)) { waypoints.Add(to); Kind = InstrumentPathKind.Straight; return true; }
            Vec3 da = from - pivot, db = to - pivot;
            float a = da.Length, b = db.Length;
            if (a < 1e-5f || b < 1e-5f || !InstrumentPath.PoseClear(pivot, to, clearance, s, s.TipSpare, out _)) { waypoints.Add(to); Kind = InstrumentPathKind.Blocked; return true; }
            da = da / a; db = db / b;
            float angle = (float)Math.Acos(Math.Max(-1f, Math.Min(1f, Vec3.Dot(da, db))));
            if (angle > 2.4f) { waypoints.Add(to); Kind = InstrumentPathKind.Blocked; return true; }

            // The chart: directions as two angles about the middle of the turn, the start and the goal on its points.
            _pivot = pivot; _clear = clearance;
            _c = (da + db).Normalized;
            Vec3 across = db - da;
            _e1 = across.Length > 1e-5f ? (across - _c * Vec3.Dot(across, _c)).Normalized : Square(_c);
            _e2 = Vec3.Cross(_c, _e1).Normalized;
            int half = Math.Max(0, (int)Math.Ceiling(0.5f * angle / Settings.AngleStep));
            _du = half > 0 ? 0.5f * angle / half : Settings.AngleStep;
            _dv = Settings.AngleStep;
            int side = Math.Max(2, (int)Math.Ceiling(Settings.Sideways / Settings.AngleStep));
            // The chart is flat (tangents): kept under 75 degrees from its middle.
            int most = (int)(1.3f / Settings.AngleStep);
            int hu = Math.Min(most, half + side), hv = Math.Min(most, side);
            _nu = 2 * hu + 1; _nv = 2 * hv + 1;
            _r0 = Math.Min(Settings.MinDepth, Math.Min(a, b));
            _dr = Settings.DepthStep;
            _nk = Math.Max(2, (int)Math.Floor((Math.Max(a, b) - _r0) / _dr) + 1);
            int count = _nu * _nv * _nk;
            _least = new float[_nu * _nv][];
            if (_g == null || _g.Length < count) { _g = new float[count]; _from = new int[count]; _state = new byte[count]; }

            // The start and the goal: on their own lines, at the depth step at or short of them (drawn back along the
            // shaft that is there already, pushed in along the goal's own line).
            _ka = Math.Min(_nk - 1, (int)Math.Floor((a - _r0) / _dr + 1e-4f)); _kb = Math.Min(_nk - 1, (int)Math.Floor((b - _r0) / _dr + 1e-4f));
            _ua = hu - half; _ub = hu + half; _v0 = hv;
            _start = Id(_ua, _v0, _ka); _goal = Id(_ub, _v0, _kb);
            _goalTip = Tip(_ub, _v0, _kb);
            _tries = 0;
            Restart();
            _searching = true;
            return false;
        }

        void Restart()
        {
            Array.Clear(_state, 0, _nu * _nv * _nk);
            _heap.Clear();
            _g[_start] = 0f; _from[_start] = -1; _state[_start] = 1;
            Push(Settings.Greed * (Tip(_ua, _v0, _ka) - _goalTip).Length, _start);
        }

        /// <summary>
        /// Goes on with the plan begun, until about maxSamples more clearance samples are taken. True when it is settled
        /// (Kind and the waypoints given to Begin are set).
        /// </summary>
        public bool Step(int maxSamples)
        {
            if (!_searching) return true;
            InstrumentPathSettings s = Settings.Path;
            long stopAt = (long)Stats.Samples + maxSamples;
            while (true)
            {
                bool found = false;
                while (_heap.Count > 0 && Stats.Expanded < Settings.MaxExpand)
                {
                    if (Stats.Samples >= stopAt) return false;
                    int node = Pop();
                    if (_state[node] == 2) continue;
                    _state[node] = 2;
                    Stats.Expanded++;
                    if (node == _goal) { found = true; break; }
                    int iu = node % _nu, iv = node / _nu % _nv, k = node / (_nu * _nv);
                    Vec3 p = Tip(iu, iv, k);
                    // On the start's or the goal's own line where that line itself passes tissue (the shaft as it lies
                    // now; the goal's spare): the tip only goes along that line there, it leaves or joins it higher up.
                    bool held = iv == _v0 && ((iu == _ua && k <= _ka) || (iu == _ub && k <= _kb)) && Least(iu, iv, k) <= s.Margin;
                    for (int dk = -1; dk <= 1; dk++)
                        for (int dvv = -1; dvv <= 1; dvv++)
                            for (int duu = -1; duu <= 1; duu++)
                            {
                                if (duu == 0 && dvv == 0 && dk == 0) continue;
                                int ju = iu + duu, jv = iv + dvv, jk = k + dk;
                                if (ju < 0 || jv < 0 || jk < 0 || ju >= _nu || jv >= _nv || jk >= _nk) continue;
                                int next = Id(ju, jv, jk);
                                if (_state[next] == 2) continue;
                                float least = Least(ju, jv, jk);
                                if (held && (duu != 0 || dvv != 0)) continue;
                                // The goal's own line (checked with its spare) and the shaft as it lies now count as free.
                                if (least <= s.Margin && jv == _v0 && ((ju == _ub && jk <= _kb) || (ju == _ua && jk <= _ka)))
                                {
                                    if (duu != 0 || dvv != 0) continue;
                                    least = s.Margin * 2f;
                                }
                                if (least <= s.Margin) continue;
                                Vec3 q = Tip(ju, jv, jk);
                                float len = (q - p).Length;
                                float shy = least >= Settings.KeepOff ? 0f : Settings.Shy * (1f - least / Settings.KeepOff);
                                float g = _g[node] + len * (1f + shy);
                                if (_state[next] == 1 && g >= _g[next]) continue;
                                _g[next] = g; _from[next] = node; _state[next] = 1;
                                Push(g + Settings.Greed * (q - _goalTip).Length, next);
                            }
                }
                if (!found) return Settle(InstrumentPathKind.Blocked);

                _raw.Clear();
                _rawNode.Clear();
                for (int node = _goal; node >= 0; node = _from[node])
                {
                    int iu = node % _nu, iv = node / _nu % _nv, k = node / (_nu * _nv);
                    _raw.Add(Tip(iu, iv, k));
                    _rawNode.Add(node);
                    float l = Least(iu, iv, k);
                    if (l > 0f) Stats.WorstClearance = Math.Min(Stats.WorstClearance, l);
                }
                _raw.Reverse(); _rawNode.Reverse();
                if ((_raw[0] - _fromTip).Length > 1e-4f) { _raw.Insert(0, _fromTip); _rawNode.Insert(0, -1); } else _raw[0] = _fromTip;
                if ((_raw[_raw.Count - 1] - _toTip).Length > 1e-4f) { _raw.Add(_toTip); _rawNode.Add(-1); } else _raw[_raw.Count - 1] = _toTip;

                // Pulled tight: from each kept point straight to the farthest later one the shaft reaches clear. A
                // shortcut has to keep KeepOff from tissue (the searched way does where it can; pulled tight against the
                // plain margin it grazed every corner); the legs between neighbours need only be clear.
                int at = 0, bad = -1;
                Func<Vec3, float> off = p => _clear(p) - Settings.KeepOff;
                _out.Clear();
                while (at < _raw.Count - 1)
                {
                    int far = at + 1, last = _raw.Count - 1;
                    for (int j = last; j > at + 1; j--)
                        if (LegClear(_pivot, _raw[at], _raw[j], off, s, at == 0 ? s.TipSpare : 0f, j == last ? s.TipSpare : 0f)) { far = j; break; }
                    // Drawn back along the shaft as it lies now, or pushed in along the goal's own line (checked with its
                    // spare at the start): no new tissue is met, whatever the shaft passes there already.
                    bool ownLine = (OnLine(_rawNode[at], _ua, at == 0) && OnLine(_rawNode[far], _ua, false)) || (OnLine(_rawNode[at], _ub, false) && OnLine(_rawNode[far], _ub, far == last));
                    if (far == at + 1 && !ownLine && !LegClear(_pivot, _raw[at], _raw[far], _clear, s, at == 0 ? s.TipSpare : 0f, far == last ? s.TipSpare : 0f)) { bad = far; break; }
                    _out.Add(_raw[far]);
                    at = far;
                }
                if (bad < 0) return Settle(InstrumentPathKind.Around);
                // A leg between neighbouring poses that the dense check refuses (tissue thinner than the grid between two
                // free lines): the deeper of its two poses is barred from there down, and the search run again.
                if (++_tries > MaxTries) return Settle(InstrumentPathKind.Blocked);
                int n0 = _rawNode[bad - 1], n1 = _rawNode[bad];
                // Not a pose on the start's or the goal's own line (those stay): the other one, or the deeper of two.
                bool keep0 = n0 < 0 || OnLine(n0, _ua, false) || OnLine(n0, _ub, false), keep1 = n1 < 0 || OnLine(n1, _ua, false) || OnLine(n1, _ub, false);
                if (keep0 && keep1) return Settle(InstrumentPathKind.Blocked);
                int barred = keep0 ? n1 : keep1 ? n0 : (n0 / (_nu * _nv) >= n1 / (_nu * _nv) ? n0 : n1);
                {
                    int iu = barred % _nu, iv = barred / _nu % _nv, k = barred / (_nu * _nv);
                    float[] line = _least[iu + _nu * iv];
                    for (int kk = k; kk < _nk; kk++) line[kk] = -1f;
                }
                Restart();
            }
        }

        /// <summary>True for a pose of the search on the line of direction u (the start's or the goal's); end: the move's own end point, which lies on it.</summary>
        bool OnLine(int node, int u, bool end) => node < 0 ? end : node % _nu == u && node / _nu % _nv == _v0;

        bool Settle(InstrumentPathKind kind)
        {
            _searching = false;
            Kind = kind;
            if (kind != InstrumentPathKind.Around) { _out.Clear(); _out.Add(_toTip); }
            return true;
        }

        readonly List<int> _rawNode = new List<int>(64);

        static Vec3 Square(Vec3 d)
        {
            Vec3 x = Math.Abs(d.x) < 0.9f ? new Vec3(1f, 0f, 0f) : new Vec3(0f, 1f, 0f);
            return (x - d * Vec3.Dot(x, d)).Normalized;
        }
    }
}

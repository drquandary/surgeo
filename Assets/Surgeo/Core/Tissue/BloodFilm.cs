using System;
using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// Blood on the surface of a soft body, for drawing: an amount per particle (about the film depth: 0.1 a thin wet
    /// film, 1 a pool about a millimetre deep, at most <see cref="MaxAmount"/>) that comes from bleeding particles (the
    /// cut surfaces), runs downhill along the surface edges and collects where the surface is lowest.
    ///
    /// Per step: every source adds its rate times dt, the rate falling from its full value to <see cref="Ooze"/> of it
    /// with time constant <see cref="FadeTime"/> after the particle started bleeding (a fresh cut bleeds, then oozes).
    /// Then the blood above <see cref="Hold"/> (the film that stays on a slope; per particle with SetHold) runs to the
    /// lower neighbours, at most <see cref="FlowRate"/> of the excess per second (times the summed slope, up to 1),
    /// shared in proportion to slope to the power <see cref="FlowPower"/> (slope: height difference over edge length,
    /// along the up direction), so it runs down the steepest way in streaks. Wet blood (above <see cref="SpreadMin"/>)
    /// also spreads to drier neighbours on the flat (<see cref="SpreadRate"/>), so a pool widens. A low point on the
    /// open boundary of the surface that a slope runs down to (the bottom of a wound cut through the wall) keeps at most
    /// <see cref="DripLimit"/> (per particle with SetDripLimit): the rest drips off.
    /// Nothing else is lost: flow and spreading move blood, they do not make or remove it (only <see cref="Take"/>, a
    /// swab, takes blood off).
    ///
    /// This is a drawing model, not fluid dynamics: no inertia, no surface tension, no mixing. It gives the patterns a
    /// surgeon sees in a wound: a rim of blood along a cut, streaks down the wound walls, a pool at the bottom.
    /// </summary>
    public sealed class BloodFilm
    {
        /// <summary>Film that stays on a slope (does not run off).</summary>
        public float Hold = 0.05f;
        /// <summary>Share of the excess above Hold that runs to lower neighbours per second at slope 1.</summary>
        public float FlowRate = 12f;
        /// <summary>Share of the difference to a drier neighbour that wet blood spreads per second.</summary>
        public float SpreadRate = 0.4f;
        /// <summary>Only blood above this spreads on the flat.</summary>
        public float SpreadMin = 0.2f;
        /// <summary>Largest amount on a particle (a deep pool).</summary>
        public float MaxAmount = 2f;
        /// <summary>Most a low point on the open boundary keeps (the rest drips off).</summary>
        public float DripLimit = 0.6f;
        /// <summary>Seconds over which a source falls from its full rate towards Ooze of it.</summary>
        public float FadeTime = 12f;
        /// <summary>Share of the full rate a source keeps after a long time.</summary>
        public float Ooze = 0.25f;
        /// <summary>Slopes below this count as flat (no downhill flow).</summary>
        public float FlatSlope = 0.05f;
        /// <summary>
        /// The moving blood goes to the lower neighbours in proportion to slope to this power: 1 spreads it over the
        /// slope, higher values send it down the steepest way (runs and streaks rather than a sheet).
        /// </summary>
        public float FlowPower = 3f;

        public int Count { get; private set; }
        /// <summary>Blood per particle (only the first Count entries are used).</summary>
        public float[] Amount => _a;
        /// <summary>Blood that dripped off the open boundary so far.</summary>
        public double Dripped { get; private set; }
        /// <summary>Blood the sources made so far.</summary>
        public double Bled { get; private set; }
        /// <summary>
        /// When true, every <see cref="Step"/> lists in <see cref="Drips"/> where blood left the surface and how much (the
        /// drips off the open boundary and what a full particle could not keep), so it can land somewhere else.
        /// </summary>
        public bool RecordDrips;
        /// <summary>The drips of the last step (particle, amount), when <see cref="RecordDrips"/> is on; their sum is the step's increase of Dripped.</summary>
        public readonly List<(int particle, float amount)> Drips = new List<(int, float)>();

        private float[] _a = new float[0];
        private float[] _next = new float[0];
        private float[] _rate = new float[0];
        private float[] _age = new float[0];
        private float[] _holdOf = new float[0];  // per particle Hold (negative: Hold)
        private float[] _dripOf = new float[0];  // per particle DripLimit (negative: DripLimit)
        private bool[] _boundary = new bool[0];
        private bool[] _surface = new bool[0];
        private int[] _start = new int[1];
        private int[] _nbr = new int[0];
        private float[] _w = new float[0];

        /// <summary>Removes all blood, sources and the totals (for a body that was built again).</summary>
        public void Clear()
        {
            Resize(0);
            Bled = 0;
            Dripped = 0;
            Taken = 0;
        }

        /// <summary>Largest amount on any particle.</summary>
        public float Max()
        {
            float m = 0f;
            for (int i = 0; i < Count; i++) if (_a[i] > m) m = _a[i];
            return m;
        }

        /// <summary>Makes room for n particles, keeping the amounts and sources of the first ones (new ones start dry).</summary>
        public void Resize(int n)
        {
            if (n < 0) n = 0;
            if (_a.Length < n)
            {
                int cap = Math.Max(n, _a.Length * 2);
                Array.Resize(ref _a, cap);
                Array.Resize(ref _next, cap);
                Array.Resize(ref _rate, cap);
                Array.Resize(ref _age, cap);
                Array.Resize(ref _holdOf, cap);
                Array.Resize(ref _dripOf, cap);
                Array.Resize(ref _boundary, cap);
                Array.Resize(ref _surface, cap);
                for (int i = Count; i < cap; i++) _age[i] = -1f;
            }
            for (int i = n; i < Count; i++) { _a[i] = 0f; _rate[i] = 0f; _age[i] = -1f; _holdOf[i] = -1f; _dripOf[i] = -1f; }
            for (int i = Count; i < n; i++) { _a[i] = 0f; _rate[i] = 0f; _age[i] = -1f; _holdOf[i] = -1f; _dripOf[i] = -1f; }
            Count = n;
        }

        /// <summary>
        /// The surface the blood moves on: triangles as particle index triplets (each edge joins two neighbours; an edge
        /// of one triangle only is on the open boundary). Call again when the topology changes (after a cut).
        /// Linear in the triangle count (no global sort): about a millisecond per 20 000 triangles.
        /// </summary>
        public void SetTopology(int particleCount, IList<int> triangles)
        {
            Resize(particleCount);
            int n = Count;
            Array.Clear(_surface, 0, n);
            Array.Clear(_boundary, 0, n);
            int m = triangles.Count - triangles.Count % 3;
            if (_tri.Length < m) _tri = new int[Math.Max(m, _tri.Length * 2)];
            triangles.CopyTo(_tri, 0);
            _triCount = m;
            // Every triangle edge in both directions, rows per particle (a shared edge appears twice in a row).
            if (_rowCount.Length < n + 1) { _rowCount = new int[n + 1]; _rawStart = new int[n + 1]; }
            Array.Clear(_rowCount, 0, n + 1);
            for (int t = 0; t < m; t += 3)
            {
                int a = _tri[t], b = _tri[t + 1], c = _tri[t + 2];
                if ((uint)a >= (uint)n || (uint)b >= (uint)n || (uint)c >= (uint)n || a == b || b == c || a == c) continue;
                _rowCount[a] += 2; _rowCount[b] += 2; _rowCount[c] += 2;
            }
            _rawStart[0] = 0;
            for (int i = 0; i < n; i++) _rawStart[i + 1] = _rawStart[i] + _rowCount[i];
            int raw = _rawStart[n];
            if (_raw.Length < raw) _raw = new int[Math.Max(raw, _raw.Length * 2)];
            Array.Clear(_rowCount, 0, n + 1);
            for (int t = 0; t < m; t += 3)
            {
                int a = _tri[t], b = _tri[t + 1], c = _tri[t + 2];
                if ((uint)a >= (uint)n || (uint)b >= (uint)n || (uint)c >= (uint)n || a == b || b == c || a == c) continue;
                _surface[a] = _surface[b] = _surface[c] = true;
                int ka = _rawStart[a] + _rowCount[a]; _raw[ka] = b; _raw[ka + 1] = c; _rowCount[a] += 2;
                int kb = _rawStart[b] + _rowCount[b]; _raw[kb] = c; _raw[kb + 1] = a; _rowCount[b] += 2;
                int kc = _rawStart[c] + _rowCount[c]; _raw[kc] = a; _raw[kc + 1] = b; _rowCount[c] += 2;
            }
            // Per row: sort (rows are short), keep each neighbour once; a neighbour seen once is across a boundary edge.
            if (_start.Length < n + 1) _start = new int[n + 1];
            if (_nbr.Length < raw) { _nbr = new int[Math.Max(raw, _nbr.Length * 2)]; _w = new float[_nbr.Length]; }
            int fill = 0;
            for (int i = 0; i < n; i++)
            {
                _start[i] = fill;
                int r0 = _rawStart[i], r1 = _rawStart[i + 1];
                for (int k = r0 + 1; k < r1; k++)
                {
                    int v = _raw[k], j = k - 1;
                    while (j >= r0 && _raw[j] > v) { _raw[j + 1] = _raw[j]; j--; }
                    _raw[j + 1] = v;
                }
                for (int k = r0; k < r1; )
                {
                    int v = _raw[k], same = 1;
                    while (k + same < r1 && _raw[k + same] == v) same++;
                    if (same == 1) { _boundary[i] = true; _boundary[v] = true; }
                    _nbr[fill++] = v;
                    k += same;
                }
            }
            _start[n] = fill;
        }

        private void Drip(int i, float amount)
        {
            Dripped += amount;
            if (RecordDrips && amount > 0f) Drips.Add((i, amount));
        }

        /// <summary>
        /// The surface normal at particle i (unit; zero when it is on no triangle): the area weighted mean of its
        /// triangles' normals, from the particles' positions and the triangles' winding (SetTopology).
        /// </summary>
        public Vec3 NormalAt(int i, Vec3[] positions)
        {
            if ((uint)i >= (uint)Count || positions == null) return Vec3.Zero;
            Vec3 sum = Vec3.Zero;
            int m = _triCount;
            for (int t = 0; t < m; t += 3)
            {
                int a = _tri[t], b = _tri[t + 1], c = _tri[t + 2];
                if (a != i && b != i && c != i) continue;
                if ((uint)a >= (uint)positions.Length || (uint)b >= (uint)positions.Length || (uint)c >= (uint)positions.Length) continue;
                sum += Vec3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            }
            float len = sum.Length;
            return len > 1e-12f ? sum * (1f / len) : Vec3.Zero;
        }

        private int[] _tri = new int[0];
        private int _triCount;
        private int[] _rowCount = new int[1];
        private int[] _rawStart = new int[1];
        private int[] _raw = new int[0];

        /// <summary>Stops every source (their bleeding clocks are kept).</summary>
        public void ClearSources() { if (Count > 0) Array.Clear(_rate, 0, Count); }

        /// <summary>
        /// Makes particle i bleed at full rate (amount per second), or raises its rate to it. Its clock starts the first
        /// time it becomes a source and keeps running through later calls.
        /// </summary>
        public void SetSource(int i, float rate)
        {
            if ((uint)i >= (uint)Count || !(rate > 0f)) return;
            if (rate > _rate[i]) _rate[i] = rate;
            if (_age[i] < 0f) _age[i] = 0f;
        }

        /// <summary>The film particle i keeps on a slope (negative: back to Hold). For a surface that holds more or less (skin, a cut wall).</summary>
        public void SetHold(int i, float hold) { if ((uint)i < (uint)Count) _holdOf[i] = hold; }
        /// <summary>The most particle i keeps when it is a drip point on the open boundary (negative: back to DripLimit).</summary>
        public void SetDripLimit(int i, float limit) { if ((uint)i < (uint)Count) _dripOf[i] = limit; }
        public float HoldOf(int i) => (uint)i < (uint)Count && _holdOf[i] >= 0f ? _holdOf[i] : Hold;
        public float DripLimitOf(int i) => (uint)i < (uint)Count && _dripOf[i] >= 0f ? _dripOf[i] : DripLimit;
        /// <summary>Every particle back to Hold and DripLimit.</summary>
        public void ClearSurfaceSettings()
        {
            for (int i = 0; i < Count; i++) { _holdOf[i] = -1f; _dripOf[i] = -1f; }
        }

        public bool IsSurface(int i) => (uint)i < (uint)Count && _surface[i];
        public bool IsBoundary(int i) => (uint)i < (uint)Count && _boundary[i];
        public float Rate(int i) => (uint)i < (uint)Count ? _rate[i] : 0f;

        /// <summary>Blood taken off the surface so far (<see cref="Take"/>: a swab).</summary>
        public double Taken { get; private set; }

        /// <summary>Takes up to amount of blood off particle i (a swab soaking it up); returns what it took.</summary>
        public float Take(int i, float amount)
        {
            if ((uint)i >= (uint)Count || !(amount > 0f)) return 0f;
            float t = Math.Min(amount, _a[i]);
            if (t <= 0f) return 0f;
            _a[i] -= t;
            Taken += t;
            return t;
        }

        /// <summary>Adds blood to a particle (for example blood brought by an instrument).</summary>
        public void Add(int i, float amount)
        {
            if ((uint)i >= (uint)Count || !(amount > 0f)) return;
            _a[i] = Math.Min(MaxAmount, _a[i] + amount);
        }

        /// <summary>Total blood on the surface.</summary>
        public double Total()
        {
            double s = 0;
            for (int i = 0; i < Count; i++) s += _a[i];
            return s;
        }

        /// <summary>
        /// One step of dt seconds: sources, downhill flow, spreading, drips. positions are the particles (any frame), up
        /// the direction against gravity in the same frame (unit).
        /// </summary>
        public void Step(float dt, Vec3[] positions, Vec3 up)
        {
            Drips.Clear();
            int n = Count;
            if (n == 0 || !(dt > 0f) || positions == null) return;
            if (positions.Length < n) n = positions.Length;
            dt = Math.Min(dt, 0.1f);

            // Sources.
            for (int i = 0; i < n; i++)
            {
                if (_rate[i] <= 0f) continue;
                float fade = Ooze + (1f - Ooze) * MathF.Exp(-_age[i] / Math.Max(0.01f, FadeTime));
                float add = _rate[i] * fade * dt;
                float room = MaxAmount - _a[i];
                if (add > room) add = Math.Max(0f, room);
                _a[i] += add;
                Bled += add;
                _age[i] += dt;
            }

            // Downhill flow (from the amounts at the start of the step, into a second buffer).
            Array.Copy(_a, _next, n);
            float power = Math.Max(0.5f, FlowPower);
            for (int i = 0; i < n; i++)
            {
                if (!_surface[i]) continue;
                float excess = _a[i] - (_holdOf[i] >= 0f ? _holdOf[i] : Hold);
                if (excess <= 0f) continue;
                float hi = Vec3.Dot(positions[i], up);
                float sum = 0f, wsum = 0f;
                for (int k = _start[i]; k < _start[i + 1]; k++)
                {
                    int j = _nbr[k];
                    float d = Vec3.Distance(positions[i], positions[j]);
                    float s = d > 1e-9f ? (hi - Vec3.Dot(positions[j], up)) / d : 0f;
                    if (s <= FlatSlope) { _w[k] = 0f; continue; }
                    sum += s;
                    float w = power == 1f ? s : (power == 3f ? s * s * s : MathF.Pow(s, power));
                    _w[k] = w;
                    wsum += w;
                }
                if (sum <= 0f || wsum <= 0f) continue;
                float move = excess * Math.Min(1f, FlowRate * dt * Math.Min(1f, sum));
                if (move <= 0f) continue;
                _next[i] -= move;
                for (int k = _start[i]; k < _start[i + 1]; k++)
                    if (_w[k] > 0f) _next[_nbr[k]] += move * (_w[k] / wsum);
            }
            float[] swap = _a; _a = _next; _next = swap;

            // Spreading of wet blood to drier neighbours (each edge once, symmetric).
            if (SpreadRate > 0f)
            {
                Array.Copy(_a, _next, n);
                float f = Math.Min(0.25f, SpreadRate * dt);
                for (int i = 0; i < n; i++)
                {
                    if (!_surface[i] || _a[i] <= SpreadMin) continue;
                    int degree = _start[i + 1] - _start[i];
                    if (degree == 0) continue;
                    for (int k = _start[i]; k < _start[i + 1]; k++)
                    {
                        int j = _nbr[k];
                        float diff = _a[i] - _a[j];
                        if (diff <= 0f) continue;
                        float m = f * diff / degree;
                        _next[i] -= m;
                        _next[j] += m;
                    }
                }
                swap = _a; _a = _next; _next = swap;
            }

            // Drips off the open boundary, and the cap.
            for (int i = 0; i < n; i++)
            {
                float limit = _dripOf[i] >= 0f ? _dripOf[i] : DripLimit;
                if (_boundary[i] && _a[i] > limit)
                {
                    // The lowest point of a slope that ends at the open edge: no neighbour lower, one clearly higher.
                    float hi = Vec3.Dot(positions[i], up);
                    bool lowest = true, slopeAbove = false;
                    for (int k = _start[i]; k < _start[i + 1]; k++)
                    {
                        int j = _nbr[k];
                        float dh = Vec3.Dot(positions[j], up) - hi;
                        if (dh < 0f) { lowest = false; break; }
                        if (dh > FlatSlope * Vec3.Distance(positions[i], positions[j])) slopeAbove = true;
                    }
                    if (lowest && slopeAbove) { Drip(i, _a[i] - limit); _a[i] = limit; }
                }
                if (_a[i] > MaxAmount) { Drip(i, _a[i] - MaxAmount); _a[i] = MaxAmount; }
                if (_a[i] < 0f) _a[i] = 0f;
            }
        }
    }
}

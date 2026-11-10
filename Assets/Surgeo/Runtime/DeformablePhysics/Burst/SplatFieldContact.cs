using System;
using System.Threading;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Splat contact (the Dissectible Anatomy way: the drawn volume is what collides). A soft body drawn as splats
    /// (<see cref="SoftBodySplatRenderer"/>) gets a set of contact points taken from its outer shell of splats, each
    /// embedded in the tetrahedron that holds it (barycentric weights). In every substep of the Burst solver, after the
    /// particle field jobs, each point is checked against the static organs' and the lining's distance fields; a point
    /// deeper than it lay as built (or than any of its tet's particles may lie, so joined and leaving particles keep
    /// their allowance) and the binding's Tolerance is moved out along the field's gradient, at most MaxStep, and the
    /// move goes back to its four particles by their weights and inverse masses (an XPBD point constraint), averaged
    /// over the points that moved each particle (Jacobi). So the surface between the particles, which is what is drawn,
    /// is kept out of the organs and the lining, not only the particles.
    ///
    ///   -surgeo-splat-contact             on (with -surgeo-body-splats)
    ///   -surgeo-splat-contact measure     measure only: the points are checked at the end of each step, nothing moved
    ///   -surgeo-splat-contact-mm f        contact point spacing (default 1 mm, world)
    ///   -surgeo-splat-contact-last        only in the last substep (default every substep)
    /// The end of step check runs in both modes, so a measure run is the control. Logged every 300 steps with the
    /// body's splat line ("Surgeo: splat contact ...").
    /// </summary>
    public sealed class SplatFieldContact : IDisposable
    {
        public static readonly bool On = SurgeoCommandLine.Has("-surgeo-splat-contact");
        public static readonly bool Apply = On && SurgeoCommandLine.RawValue("-surgeo-splat-contact") != "measure";
        public static readonly bool LastOnly = SurgeoCommandLine.Has("-surgeo-splat-contact-last");
        public static float SpacingWorld
        {
            get
            {
                string s = SurgeoCommandLine.RawValue("-surgeo-splat-contact-mm");
                return !string.IsNullOrEmpty(s) && !s.StartsWith("-") && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) && v > 0 ? v * 1e-3f : 1e-3f;
            }
        }

        public NativeArray<int4> Tet;
        public NativeArray<float4> W;
        public NativeArray<float3> Rest;
        /// <summary>Each point's depth at its rest place in the organs' (A) and the lining's (B) field, taken once both are built.</summary>
        public NativeArray<float> RestBaseA, RestBaseB;
        NativeArray<float3> _delta;
        NativeArray<int> _start, _items;
        /// <summary>[0] points past their allowance, [1] past 1 mm, [2] past 3 mm, [3] most past (micrometres), [4] points moved.</summary>
        public NativeArray<int> StatsApply, StatsEnd;
        public int Count { get; private set; }
        public int Particles { get; private set; }
        public int TopologyVersion { get; private set; }
        public bool Used, Retired;
        bool _baseA, _baseB;

        // collected (main thread, after the step's jobs)
        public long Steps, EndPast, EndPast1, EndPast3, Moved, StepsPast3;
        public float EndMost, PassMs;
        public int Passes;

        public SplatFieldContact(int[] tet4, float[] w4, Vector3[] rest, int particles, int topologyVersion)
        {
            int n = rest.Length;
            Count = n; Particles = particles; TopologyVersion = topologyVersion;
            Tet = new NativeArray<int4>(Math.Max(1, n), Allocator.Persistent);
            W = new NativeArray<float4>(Math.Max(1, n), Allocator.Persistent);
            Rest = new NativeArray<float3>(Math.Max(1, n), Allocator.Persistent);
            RestBaseA = new NativeArray<float>(Math.Max(1, n), Allocator.Persistent);
            RestBaseB = new NativeArray<float>(Math.Max(1, n), Allocator.Persistent);
            _delta = new NativeArray<float3>(Math.Max(4, 4 * n), Allocator.Persistent);
            StatsApply = new NativeArray<int>(5, Allocator.Persistent);
            StatsEnd = new NativeArray<int>(5, Allocator.Persistent);
            var cnt = new int[particles + 1];
            for (int k = 0; k < n; k++)
            {
                Tet[k] = new int4(tet4[4 * k], tet4[4 * k + 1], tet4[4 * k + 2], tet4[4 * k + 3]);
                W[k] = new float4(w4[4 * k], w4[4 * k + 1], w4[4 * k + 2], w4[4 * k + 3]);
                Rest[k] = rest[k];
                for (int j = 0; j < 4; j++) { int p = tet4[4 * k + j]; if (p >= 0 && p < particles) cnt[p]++; }
            }
            _start = new NativeArray<int>(particles + 1, Allocator.Persistent);
            int e = 0;
            for (int p = 0; p < particles; p++) { _start[p] = e; e += cnt[p]; }
            _start[particles] = e;
            _items = new NativeArray<int>(Math.Max(1, e), Allocator.Persistent);
            var at = new int[particles];
            for (int p = 0; p < particles; p++) at[p] = _start[p];
            for (int k = 0; k < n; k++)
                for (int j = 0; j < 4; j++) { int p = tet4[4 * k + j]; if (p >= 0 && p < particles) _items[at[p]++] = 4 * k + j; }
        }

        /// <summary>From the body's renderer when it bakes again: disposed now if no solver used it, else by the solver at its next step.</summary>
        public void Retire()
        {
            Retired = true;
            if (!Used) Dispose();
        }

        public void Dispose()
        {
            if (Tet.IsCreated) Tet.Dispose();
            if (W.IsCreated) W.Dispose();
            if (Rest.IsCreated) Rest.Dispose();
            if (RestBaseA.IsCreated) RestBaseA.Dispose();
            if (RestBaseB.IsCreated) RestBaseB.Dispose();
            if (_delta.IsCreated) _delta.Dispose();
            if (_start.IsCreated) _start.Dispose();
            if (_items.IsCreated) _items.Dispose();
            if (StatsApply.IsCreated) StatsApply.Dispose();
            if (StatsEnd.IsCreated) StatsEnd.Dispose();
            if (StatsHold.IsCreated) StatsHold.Dispose();
            if (_shift.IsCreated) _shift.Dispose();
            if (_skip.IsCreated) _skip.Dispose();
            if (_holdCount.IsCreated) _holdCount.Dispose();
        }

        public bool Ready(int particles, int topologyVersion) => Tet.IsCreated && Count > 0 && Particles == particles && TopologyVersion == topologyVersion;

        /// <summary>The points' as built depths in the fields (once each, from the main thread before the step is scheduled).</summary>
        public void EnsureBase(StaticFieldBinding a, StaticFieldBinding b)
        {
            if (!_baseA && a != null && a.Active) { Fill(a, RestBaseA); _baseA = true; }
            if (!_baseB && b != null && b.Active) { Fill(b, RestBaseB); _baseB = true; }
        }

        void Fill(StaticFieldBinding f, NativeArray<float> into)
        {
            float4x4 s2w = f.SimToWorld;
            StaticDistanceField field = f.Field;
            for (int k = 0; k < Count; k++)
            {
                float3 w = math.transform(s2w, Rest[k]);
                into[k] = StaticDistanceField.Sample(field.Dist, field.Origin, field.Dims, field.Cell, w, out float d) ? math.max(0f, -d) : 0f;
            }
        }

        public bool HasBase(StaticFieldBinding a, StaticFieldBinding b) => (a == null || !a.Active || _baseA) && (b == null || !b.Active || _baseB);

        /// <summary>Check (and with apply, move out) every point; then, with apply, the particles take their points' moves.</summary>
        public JobHandle Schedule(NativeArray<Vec3> positions, NativeArray<float> invMass, int n, StaticFieldBinding a, StaticFieldBinding b, bool apply, bool end, JobHandle dep)
            => Schedule(positions, invMass, n, a, b, apply, end, 0f, dep, out _);

        JobHandle Schedule(NativeArray<Vec3> positions, NativeArray<float> invMass, int n, StaticFieldBinding a, StaticFieldBinding b, bool apply, bool end, float maxStep, JobHandle dep, out bool scheduled)
        {
            scheduled = false;
            bool hasA = a != null && a.Active, hasB = b != null && b.Active;
            if (!hasA && !hasB) return dep;
            StaticFieldBinding s = hasA ? a : b;
            StaticDistanceField fa = hasA ? a.Field : b.Field, fb = hasB ? b.Field : a.Field;
            var job = new SplatFieldJob
            {
                Positions = positions, InvMass = invMass, N = n, Tet = Tet, W = W, RestBaseA = RestBaseA, RestBaseB = RestBaseB,
                BaseA = hasA ? a.Base : b.Base, BaseB = hasB ? b.Base : a.Base, CountA = hasA ? a.Count : 0, CountB = hasB ? b.Count : 0,
                HasA = hasA, HasB = hasB,
                DistA = fa.Dist, OriginA = fa.Origin, DimsA = fa.Dims, CellA = fa.Cell, ToleranceA = hasA ? a.Tolerance : 0f, MaxStepA = maxStep > 0f ? maxStep : hasA ? a.MaxStep : 0f,
                DistB = fb.Dist, OriginB = fb.Origin, DimsB = fb.Dims, CellB = fb.Cell, ToleranceB = hasB ? b.Tolerance : 0f, MaxStepB = maxStep > 0f ? maxStep : hasB ? b.MaxStep : 0f,
                SimToWorld = s.SimToWorld, WorldToSim = s.WorldToSim, Apply = apply, Delta = _delta, Stats = maxStep > 0f ? StatsHold : end ? StatsEnd : StatsApply
            };
            JobHandle h = job.Schedule(Count, 64, dep);
            scheduled = true;
            if (maxStep > 0f) return h;
            if (apply) h = new SplatGatherJob { Positions = positions, Delta = _delta, Start = _start, Items = _items, N = Math.Min(n, Particles) }.Schedule(Math.Min(n, Particles), 128, h);
            return h;
        }

        NativeArray<float3> _shift;
        NativeArray<int> _skip, _holdCount;
        public NativeArray<int> StatsHold;
        public long HoldsShifted;

        /// <summary>
        /// Before the substeps: where a point lies past its allowance at the start of the step, the stiff point holds on its
        /// particles (not those that tie it into the anatomy on purpose) have their targets moved by the points' way out
        /// (averaged as the particles' moves), so a hold does not pull the surface between its particles back into an organ
        /// or the lining every iteration (a grasp of four particles held 5 mm behind the lining between them, sc0 and sc1).
        /// On the solver's copy of the holds, as HoldTargetJob.
        /// </summary>
        public JobHandle ScheduleHolds(NativeArray<Vec3> positions, NativeArray<float> invMass, int n, StaticFieldBinding a, StaticFieldBinding b,
                                       NativeArray<AttachmentConstraintData> att, int attCount, System.Collections.Generic.IReadOnlyList<int> skipOwners, float stiff, JobHandle dep)
        {
            if (attCount <= 0) return dep;
            if (!_shift.IsCreated) _shift = new NativeArray<float3>(Math.Max(1, Particles), Allocator.Persistent);
            if (!_skip.IsCreated) _skip = new NativeArray<int>(8, Allocator.Persistent);
            if (!StatsHold.IsCreated) StatsHold = new NativeArray<int>(5, Allocator.Persistent);
            if (!_holdCount.IsCreated) _holdCount = new NativeArray<int>(1, Allocator.Persistent);
            int skips = skipOwners != null ? Math.Min(8, skipOwners.Count) : 0;
            for (int i = 0; i < skips; i++) _skip[i] = skipOwners[i];
            JobHandle h = Schedule(positions, invMass, n, a, b, true, false, 0.02f, dep, out bool scheduled);
            if (!scheduled) return dep;
            h = new SplatShiftJob { Delta = _delta, Start = _start, Items = _items, Shift = _shift }.Schedule(Math.Min(n, Particles), 128, h);
            return new SplatHoldShiftJob { Attachments = att, Shift = _shift, N = Math.Min(n, Particles), Skip = _skip, SkipCount = skips, Stiff = stiff, Stats = _holdCount }.Schedule(attCount, 64, h);
        }

        /// <summary>After the step's jobs are done (main thread): adds this step's counts; every 256 steps times one check pass alone.</summary>
        public void Collect(NativeArray<Vec3> positions, NativeArray<float> invMass, int n, StaticFieldBinding a, StaticFieldBinding b, int passes,
                            NativeArray<AttachmentConstraintData> att, int attCount)
        {
            Steps++;
            if (Steps % 300 == 150) FindWorst(positions, invMass, n, a, b, att, attCount);
            EndPast += StatsEnd[0]; EndPast1 += StatsEnd[1]; EndPast3 += StatsEnd[2];
            if (StatsEnd[2] > 0) StepsPast3++;
            EndMost = math.max(EndMost, StatsEnd[3] * 1e-6f);
            Moved += StatsApply[4];
            if (StatsHold.IsCreated) { HoldsShifted += _holdCount[0]; _holdCount[0] = 0; for (int i = 0; i < 5; i++) StatsHold[i] = 0; }
            for (int i = 0; i < 5; i++) { StatsEnd[i] = 0; StatsApply[i] = 0; }
            Passes = passes;
            if ((Steps & 255) == 1)
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                // A check alone (nothing moved: the step is already read back), on the workers.
                Schedule(positions, invMass, n, a, b, false, false, default).Complete();
                PassMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                for (int i = 0; i < 5; i++) StatsApply[i] = 0;
            }
        }

        /// <summary>The three points deepest past their allowance now (main thread): which field, how deep, their particles' masses and holds.</summary>
        void FindWorst(NativeArray<Vec3> positions, NativeArray<float> invMass, int n, StaticFieldBinding a, StaticFieldBinding b, NativeArray<AttachmentConstraintData> att, int attCount)
        {
            var best = new (int k, int f, float ex, float d, float lim)[3];
            for (int q = 0; q < 3; q++) best[q] = (-1, 0, 0f, 0f, 0f);
            for (int k = 0; k < Count; k++)
            {
                int4 t = Tet[k];
                if (math.any(t < 0) || math.any(t >= n)) continue;
                float4 w = W[k];
                float3 x = w.x * P(positions, t.x) + w.y * P(positions, t.y) + w.z * P(positions, t.z) + w.w * P(positions, t.w);
                for (int f = 0; f < 2; f++)
                {
                    StaticFieldBinding s = f == 0 ? a : b;
                    if (s == null || !s.Active) continue;
                    float3 at = math.transform((float4x4)s.SimToWorld, x);
                    if (!StaticDistanceField.Sample(s.Field.Dist, s.Field.Origin, s.Field.Dims, s.Field.Cell, at, out float d)) continue;
                    float pb = 0f;
                    for (int j = 0; j < 4; j++) { int p = t[j]; if (p < s.Count) pb = math.max(pb, s.BaseOf(p)); }
                    float lim = -(math.max((f == 0 ? RestBaseA : RestBaseB)[k], pb) + s.Tolerance);
                    float ex = lim - d;
                    if (ex <= best[2].ex) continue;
                    best[2] = (k, f, ex, d, lim);
                    Array.Sort(best, (u, v) => v.ex.CompareTo(u.ex));
                }
            }
            var text = new System.Text.StringBuilder();
            for (int q = 0; q < 3; q++)
            {
                if (best[q].k < 0) continue;
                int4 t = Tet[best[q].k];
                int holds = 0; float stiff = float.MaxValue; int owner = 0; int mode = -1;
                for (int i = 0; i < attCount; i++)
                {
                    AttachmentConstraintData c = att[i];
                    if (c.Particle != t.x && c.Particle != t.y && c.Particle != t.z && c.Particle != t.w) continue;
                    holds++;
                    if (c.Compliance < stiff) { stiff = c.Compliance; owner = c.Owner; mode = (int)c.Mode; }
                }
                // The other field's value there: a point squeezed between the two (no room for it) shows both.
                float other = float.NaN;
                {
                    StaticFieldBinding o = best[q].f == 0 ? b : a;
                    float4 w4 = W[best[q].k];
                    float3 x4 = w4.x * P(positions, t.x) + w4.y * P(positions, t.y) + w4.z * P(positions, t.z) + w4.w * P(positions, t.w);
                    if (o != null && o.Active && StaticDistanceField.Sample(o.Field.Dist, o.Field.Origin, o.Field.Dims, o.Field.Cell, math.transform((float4x4)o.SimToWorld, x4), out float od)) other = od;
                }
                text.Append(" [").Append(best[q].f == 0 ? "organs" : "lining").Append(' ').Append((best[q].ex * 1e3f).ToString("0.00")).Append(" mm past (depth ").Append((-best[q].d * 1e3f).ToString("0.00"))
                    .Append(", allowed ").Append((-best[q].lim * 1e3f).ToString("0.00")).Append("), inverse masses ")
                    .Append(invMass[t.x].ToString("0.##")).Append('/').Append(invMass[t.y].ToString("0.##")).Append('/').Append(invMass[t.z].ToString("0.##")).Append('/').Append(invMass[t.w].ToString("0.##"))
                    .Append(", holds on its particles ").Append(holds).Append(", other field ").Append(float.IsNaN(other) ? "n/a" : (other * 1e3f).ToString("0.00") + " mm");
                if (holds > 0) text.Append(" (stiffest ").Append(stiff.ToString("0.#####")).Append(", owner ").Append(owner).Append(", mode ").Append(mode).Append(')');
                text.Append(']');
            }
            LastWorst = text.Length > 0 ? text.ToString() : " none";
        }

        static float3 P(NativeArray<Vec3> pos, int i) { Vec3 p = pos[i]; return new float3(p.x, p.y, p.z); }

        public string LastWorst = "";

        public string Report()
        {
            if (Steps == 0) return "no steps yet";
            string r = (Apply ? "on" : "measure only") + ", " + Count + " points; at the end of the step, points past their allowance a step: " +
                       (EndPast / (double)Steps).ToString("0.0") + ", past 1 mm " + (EndPast1 / (double)Steps).ToString("0.0") + ", past 3 mm " + (EndPast3 / (double)Steps).ToString("0.00") +
                       " (in " + StepsPast3 + " of " + Steps + " steps), most " + (EndMost * 1e3f).ToString("0.00") + " mm; moved in the substeps " + (Moved / (double)Steps).ToString("0") +
                       " a step; hold targets moved with them " + (HoldsShifted / (double)Steps).ToString("0.0") + " a step; one pass " + PassMs.ToString("0.000") + " ms on the workers x " + Passes + " a step; deepest now:" + LastWorst;
            Steps = 0; HoldsShifted = 0; EndPast = 0; EndPast1 = 0; EndPast3 = 0; StepsPast3 = 0; EndMost = 0f; Moved = 0;
            return r;
        }
    }

    [BurstCompile]
    public struct SplatFieldJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<float> InvMass;
        [ReadOnly] public NativeArray<int4> Tet;
        [ReadOnly] public NativeArray<float4> W;
        [ReadOnly] public NativeArray<float> RestBaseA, RestBaseB, BaseA, BaseB, DistA, DistB;
        [NativeDisableParallelForRestriction] public NativeArray<float3> Delta;
        [NativeDisableParallelForRestriction] public NativeArray<int> Stats;
        public int N, CountA, CountB;
        public bool HasA, HasB, Apply;
        public float3 OriginA, OriginB;
        public int3 DimsA, DimsB;
        public float CellA, CellB, ToleranceA, ToleranceB, MaxStepA, MaxStepB;
        public float4x4 SimToWorld, WorldToSim;

        public unsafe void Execute(int k)
        {
            if (Apply) { Delta[4 * k] = 0f; Delta[4 * k + 1] = 0f; Delta[4 * k + 2] = 0f; Delta[4 * k + 3] = 0f; }
            int4 t = Tet[k];
            if (math.any(t < 0) || math.any(t >= N)) return;
            float4 w = W[k];
            float3 x = w.x * P(t.x) + w.y * P(t.y) + w.z * P(t.z) + w.w * P(t.w);
            float3 at = math.transform(SimToWorld, x), was = at;
            float limitA = -(math.max(RestBaseA[k], Most(BaseA, CountA, t)) + ToleranceA);
            float limitB = -(math.max(RestBaseB[k], Most(BaseB, CountB, t)) + ToleranceB);
            float excess = 0f;
            bool moved = false;
            for (int round = 0; round < 2; round++)
            {
                bool any = false;
                if (HasA && Push(DistA, OriginA, DimsA, CellA, limitA, MaxStepA, ref at, ref excess, round == 0)) any = true;
                if (HasB && Push(DistB, OriginB, DimsB, CellB, limitB, MaxStepB, ref at, ref excess, round == 0)) any = true;
                if (!any) break;
                moved = true;
                if (!Apply) break;
            }
            int* s = (int*)Stats.GetUnsafePtr();
            if (excess > 0f)
            {
                Interlocked.Increment(ref s[0]);
                if (excess > 0.001f) Interlocked.Increment(ref s[1]);
                if (excess > 0.003f) Interlocked.Increment(ref s[2]);
                int um = (int)math.min(excess * 1e6f, 1e9f);
                int seen = s[3];
                while (um > seen)
                {
                    int got = Interlocked.CompareExchange(ref s[3], um, seen);
                    if (got == seen) break;
                    seen = got;
                }
            }
            if (!Apply || !moved) return;
            float3 ds = math.transform(WorldToSim, at) - math.transform(WorldToSim, was);
            float4 im = new float4(InvMass[t.x], InvMass[t.y], InvMass[t.z], InvMass[t.w]);
            float denom = math.dot(w * w, im);
            if (denom < 1e-12f) return;
            float4 f = w * im / denom;
            Delta[4 * k] = ds * f.x; Delta[4 * k + 1] = ds * f.y; Delta[4 * k + 2] = ds * f.z; Delta[4 * k + 3] = ds * f.w;
            Interlocked.Increment(ref s[4]);
        }

        float3 P(int i) { Vec3 p = Positions[i]; return new float3(p.x, p.y, p.z); }

        static float Most(in NativeArray<float> b, int count, int4 t)
        {
            float m = 0f;
            if (t.x < count) m = math.max(m, b[t.x]);
            if (t.y < count) m = math.max(m, b[t.y]);
            if (t.z < count) m = math.max(m, b[t.z]);
            if (t.w < count) m = math.max(m, b[t.w]);
            return m;
        }

        static bool Push(in NativeArray<float> dist, float3 origin, int3 dims, float cell, float limit, float maxStep, ref float3 w, ref float excess, bool first)
        {
            if (!StaticDistanceField.SampleGradient(dist, origin, dims, cell, w, out float d, out float3 g, out _)) return false;
            if (d >= limit) return false;
            if (first) excess = math.max(excess, limit - d);
            float gl = math.length(g);
            if (gl < 1e-4f) return false;
            w += g / gl * math.min(limit - d, maxStep);
            return true;
        }
    }

    [BurstCompile]
    public struct SplatGatherJob : IJobParallelFor
    {
        [NativeDisableParallelForRestriction] public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<float3> Delta;
        [ReadOnly] public NativeArray<int> Start, Items;
        public int N;

        public void Execute(int i)
        {
            int a = Start[i], e = Start[i + 1];
            if (a == e) return;
            float3 sum = 0f;
            int c = 0;
            for (int q = a; q < e; q++)
            {
                float3 d = Delta[Items[q]];
                if (math.lengthsq(d) <= 0f) continue;
                sum += d; c++;
            }
            if (c == 0) return;
            sum /= c;
            Vec3 p = Positions[i];
            Positions[i] = new Vec3(p.x + sum.x, p.y + sum.y, p.z + sum.z);
        }
    }

    [BurstCompile]
    public struct SplatShiftJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float3> Delta;
        [ReadOnly] public NativeArray<int> Start, Items;
        [NativeDisableParallelForRestriction] public NativeArray<float3> Shift;

        public void Execute(int i)
        {
            int a = Start[i], e = Start[i + 1];
            float3 sum = 0f;
            int c = 0;
            for (int q = a; q < e; q++)
            {
                float3 d = Delta[Items[q]];
                if (math.lengthsq(d) <= 0f) continue;
                sum += d; c++;
            }
            Shift[i] = c > 0 ? sum / c : 0f;
        }
    }

    [BurstCompile]
    public struct SplatHoldShiftJob : IJobParallelFor
    {
        public NativeArray<AttachmentConstraintData> Attachments;
        [ReadOnly] public NativeArray<float3> Shift;
        [ReadOnly] public NativeArray<int> Skip;
        [NativeDisableParallelForRestriction] public NativeArray<int> Stats;
        public int N, SkipCount;
        public float Stiff;

        public unsafe void Execute(int k)
        {
            AttachmentConstraintData a = Attachments[k];
            if (a.Mode != AttachmentMode.Point || a.Compliance > Stiff) return;
            int q = a.Particle;
            if (q < 0 || q >= N) return;
            for (int t = 0; t < SkipCount; t++) if (Skip[t] == a.Owner) return;
            float3 s = Shift[q];
            if (math.lengthsq(s) <= 0f) return;
            a.Target = new Vec3(a.Target.x + s.x, a.Target.y + s.y, a.Target.z + s.z);
            Attachments[k] = a;
            Interlocked.Increment(ref ((int*)Stats.GetUnsafePtr())[0]);
        }
    }
}

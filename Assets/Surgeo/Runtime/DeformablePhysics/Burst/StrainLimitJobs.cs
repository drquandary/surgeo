using System;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The strain limit's two projections (LapStrainLimit) as Burst jobs, run on the calling thread (Run): the same
    /// serial passes in the same order as the managed loops they replace, so the result is the same up to rounding.
    /// The managed loops cost about 50 ms a frame for the gall bladder (28,847 links, 20,250 tetrahedra; run p1).
    /// </summary>
    public sealed class StrainLimitJobs : IDisposable
    {
        NativeArray<Vec3> _pos;
        NativeArray<float> _w, _volW, _lambda;
        NativeArray<DistanceConstraintData> _dist;
        NativeArray<VolumeConstraintData> _vol;
        NativeArray<int> _out;
        // Scratch for the jobs: the links that can act, compacted, with their reactions; each particle's last move and
        // each volume element's last look (UninvertJob).
        NativeArray<StretchEdge> _edges;
        NativeArray<float> _edgeLambda;
        NativeArray<int> _moved, _looked;
        NativeArray<byte> _state;
        int _n, _m, _vc;

        static void Ensure<T>(ref NativeArray<T> a, int count) where T : struct
        {
            if (a.IsCreated && a.Length >= count) return;
            if (a.IsCreated) a.Dispose();
            a = new NativeArray<T>(Math.Max(16, count + count / 4), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        /// <summary>The body's positions, masses and constraints copied in (the constraints only when asked for).</summary>
        public void Load(Vec3[] pos, int n, float[] w, float[] volW, DistanceConstraintData[] dist, int m, VolumeConstraintData[] vol, int vc)
        {
            _n = n; _m = dist != null ? m : 0; _vc = vol != null ? vc : 0;
            Ensure(ref _pos, n); Ensure(ref _w, n); Ensure(ref _volW, n); Ensure(ref _lambda, _m); Ensure(ref _dist, _m); Ensure(ref _vol, _vc); Ensure(ref _out, 2); Ensure(ref _outF, 1);
            Ensure(ref _edges, _m); Ensure(ref _edgeLambda, _m); Ensure(ref _moved, n); Ensure(ref _looked, _vc); Ensure(ref _state, _vc);
            NativeArray<Vec3>.Copy(pos, 0, _pos, 0, n);
            NativeArray<float>.Copy(w, 0, _w, 0, n);
            NativeArray<float>.Copy(volW, 0, _volW, 0, n);
            if (_m > 0) NativeArray<DistanceConstraintData>.Copy(dist, 0, _dist, 0, _m);
            if (_vc > 0) NativeArray<VolumeConstraintData>.Copy(vol, 0, _vol, 0, _vc);
        }

        /// <summary>The positions copied back.</summary>
        public void Store(Vec3[] pos) => NativeArray<Vec3>.Copy(_pos, 0, pos, 0, _n);

        /// <summary>"-surgeo-strain-verify": each projection also run the old way on a copy and the positions compared bit for bit (logged every 100 calls, and on any difference).</summary>
        public static readonly bool Verify = SurgeoCommandLine.Has("-surgeo-strain-verify");
        NativeArray<Vec3> _ref;
        static long _vCalls, _vDiff;
        static int _vCountsDiff;

        void VerifyStart()
        {
            Ensure(ref _ref, _n);
            NativeArray<Vec3>.Copy(_pos, 0, _ref, 0, _n);
        }

        void VerifyEnd(string what)
        {
            int diff = 0;
            for (int i = 0; i < _n; i++)
            {
                Vec3 a = _pos[i], b = _ref[i];
                if (math.asuint(a.x) != math.asuint(b.x) || math.asuint(a.y) != math.asuint(b.y) || math.asuint(a.z) != math.asuint(b.z)) diff++;
            }
            _vCalls++; _vDiff += diff;
            if (_vCalls % 100 == 0 || diff > 0)
                UnityEngine.Debug.Log("[Surgeo] Strain verify (" + what + "): " + _vCalls + " projections, particles different from the old passes " + _vDiff + " (this one " + diff + "), counts different " + _vCountsDiff + ".");
        }

        public void MaximumDistances(float strain, int passes)
        {
            if (_m <= 0) return;
            if (Verify)
            {
                VerifyStart();
                Ensure(ref _lambda, _m);
                new MaximumDistancesRefJob { Pos = _ref, W = _w, Items = _dist, Lambda = _lambda, Count = _m, Strain = strain, Passes = passes }.Run();
            }
            new MaximumDistancesJob { Pos = _pos, W = _w, Items = _dist, Lambda = _edgeLambda, Edges = _edges, Count = _m, Strain = strain, Passes = passes }.Run();
            if (Verify) VerifyEnd("distances");
        }

        /// <summary>Returns the elements under the share at the first pass and those left after the last.</summary>
        public (int first, int left) Uninvert(float minShare, float maxMove, int passes)
        {
            if (_vc <= 0) return (0, 0);
            int rf = 0, rl = 0;
            if (Verify)
            {
                VerifyStart();
                new UninvertRefJob { Pos = _ref, W = _volW, Items = _vol, Count = _vc, MinShare = minShare, MaxMove = maxMove, Passes = passes, Out = _out }.Run();
                rf = _out[0]; rl = _out[1];
            }
            new UninvertJob { Pos = _pos, W = _volW, Items = _vol, Count = _vc, MinShare = minShare, MaxMove = maxMove, Passes = passes, Out = _out, Moved = _moved, Looked = _looked, State = _state, N = _n }.Run();
            if (Verify) { if (rf != _out[0] || rl != _out[1]) _vCountsDiff++; VerifyEnd("volumes"); }
            return (_out[0], _out[1]);
        }

        /// <summary>The longest extension past rest (sim units) of the stretch edges loaded, as LapStrainLimit's WorstExtension.</summary>
        public float WorstExtension()
        {
            if (_m <= 0) return 0f;
            new WorstJob { Pos = _pos, Items = _dist, Count = _m, Out = _outF }.Run();
            return _outF[0];
        }

        NativeArray<float> _outF;

        public void Dispose()
        {
            if (_outF.IsCreated) _outF.Dispose();
            if (_pos.IsCreated) _pos.Dispose();
            if (_w.IsCreated) _w.Dispose();
            if (_volW.IsCreated) _volW.Dispose();
            if (_lambda.IsCreated) _lambda.Dispose();
            if (_dist.IsCreated) _dist.Dispose();
            if (_vol.IsCreated) _vol.Dispose();
            if (_out.IsCreated) _out.Dispose();
            if (_ref.IsCreated) _ref.Dispose();
            if (_edges.IsCreated) _edges.Dispose();
            if (_edgeLambda.IsCreated) _edgeLambda.Dispose();
            if (_moved.IsCreated) _moved.Dispose();
            if (_looked.IsCreated) _looked.Dispose();
            if (_state.IsCreated) _state.Dispose();
        }

        internal struct StretchEdge { public int A, B; public float Most, Cap; }

        [BurstCompile]
        struct WorstJob : IJob
        {
            [ReadOnly] public NativeArray<Vec3> Pos;
            [ReadOnly] public NativeArray<DistanceConstraintData> Items;
            public NativeArray<float> Out;
            public int Count;

            public void Execute()
            {
                float most = 0f;
                for (int i = 0; i < Count; i++)
                {
                    var c = Items[i];
                    if (c.Type == DistanceConstraintType.Bend || c.RestLength <= ConstraintKernels.MinLength) continue;
                    float e = math.sqrt((Pos[c.B] - Pos[c.A]).LengthSq) - c.RestLength;
                    if (e > most) most = e;
                }
                Out[0] = most;
            }
        }

        /// <summary>
        /// The tensile projection. The links that can act (stretch links over the minimum length with a free end) are
        /// compacted first, in their order, with their caps worked out as before, so the passes do the same arithmetic in
        /// the same order on fewer, smaller items; the check after each pass starts at the link that failed the last one
        /// (any failing link makes the pass infeasible, so where the check starts does not change the result).
        /// </summary>
        [BurstCompile]
        internal struct MaximumDistancesJob : IJob
        {
            public NativeArray<Vec3> Pos;
            [ReadOnly] public NativeArray<float> W;
            [ReadOnly] public NativeArray<DistanceConstraintData> Items;
            public NativeArray<float> Lambda;
            public NativeArray<StretchEdge> Edges;
            public int Count, Passes;
            public float Strain;

            public void Execute()
            {
                const float minLength = ConstraintKernels.MinLength;
                float scale = 1f + math.max(0f, Strain - 1e-5f), capScale = 1f + Strain;
                int k = 0;
                for (int i = 0; i < Count; i++)
                {
                    var c = Items[i];
                    if (c.Type == DistanceConstraintType.Bend || c.RestLength <= minLength) continue;
                    if (W[c.A] + W[c.B] <= 0f) continue;
                    Edges[k] = new StretchEdge { A = c.A, B = c.B, Most = c.RestLength * scale, Cap = c.RestLength * capScale };
                    Lambda[k] = 0f;
                    k++;
                }
                int lastBad = 0;
                for (int pass = 0; pass < Passes; pass++)
                {
                    for (int j = 0; j < k; j++)
                    {
                        var e = Edges[j];
                        float w0 = W[e.A], w1 = W[e.B], sum = w0 + w1;
                        Vec3 d = Pos[e.B] - Pos[e.A];
                        float l2 = d.LengthSq, most = e.Most;
                        if (l2 < minLength * minLength) continue;
                        float lambda = Lambda[j];
                        if (lambda == 0f && l2 <= most * most) continue;
                        float len = math.sqrt(l2);
                        float proposed = lambda - (len - most) / sum;
                        float next = proposed < 0f ? proposed : 0f, change = (next - lambda) / len;
                        Lambda[j] = next;
                        Pos[e.A] = Pos[e.A] - d * (change * w0);
                        Pos[e.B] = Pos[e.B] + d * (change * w1);
                    }
                    bool feasible = true;
                    for (int t = 0; t < k; t++)
                    {
                        int j = lastBad + t;
                        if (j >= k) j -= k;
                        var e = Edges[j];
                        float cap = e.Cap;
                        if ((Pos[e.B] - Pos[e.A]).LengthSq > cap * cap) { feasible = false; lastBad = j; break; }
                    }
                    if (feasible) break;
                }
            }
        }

        [BurstCompile]
        internal struct UninvertJob : IJob
        {
            public NativeArray<Vec3> Pos;
            [ReadOnly] public NativeArray<float> W;
            [ReadOnly] public NativeArray<VolumeConstraintData> Items;
            public NativeArray<int> Out;
            // Moved: the tick of each particle's last move; Looked: the tick an element was last worked out at; State: 1
            // when it was then under the share with no correction possible (counted again while its corners stay put).
            public NativeArray<int> Moved, Looked;
            public NativeArray<byte> State;
            public int Count, Passes, N;
            public float MinShare, MaxMove;

            public void Execute()
            {
                int first = 0, left = 0;
                for (int i = 0; i < N; i++) Moved[i] = 0;
                for (int i = 0; i < Count; i++) Looked[i] = -1;
                int tick = 0;
                for (int pass = 0; pass < Passes; pass++)
                {
                    int bad = 0;
                    for (int i = 0; i < Count; i++)
                    {
                        var c = Items[i];
                        if (c.RestVolume == 0f) continue;
                        tick++;
                        // An element whose corners have not moved since it was last worked out gives the same answer: the
                        // same positions, the same arithmetic. Only one left as it was (in the share, or under it with no
                        // correction possible) is skipped; one corrected has moved corners and is worked out again.
                        int seen = Looked[i];
                        if (seen >= 0 && Moved[c.A] <= seen && Moved[c.B] <= seen && Moved[c.C] <= seen && Moved[c.D] <= seen)
                        {
                            if (State[i] != 0) bad++;
                            continue;
                        }
                        Looked[i] = tick;
                        State[i] = 0;
                        Vec3 p0 = Pos[c.A], e1 = Pos[c.B] - p0, e2 = Pos[c.C] - p0, e3 = Pos[c.D] - p0;
                        Vec3 g1 = Vec3.Cross(e2, e3), g2 = Vec3.Cross(e3, e1), g3 = Vec3.Cross(e1, e2);
                        Vec3 g0 = -(g1 + g2 + g3);
                        float sign = c.RestVolume > 0f ? 1f : -1f;
                        float C = sign * Vec3.Dot(e1, g1) - 6f * MinShare * math.abs(c.RestVolume);
                        if (C >= 0f) continue;
                        bad++;
                        State[i] = 1;
                        float w0 = W[c.A], w1 = W[c.B], w2 = W[c.C], w3 = W[c.D];
                        float sum = w0 * g0.LengthSq + w1 * g1.LengthSq + w2 * g2.LengthSq + w3 * g3.LengthSq;
                        if (!(sum > 1e-30f)) continue;
                        State[i] = 0;
                        // Its corners move (even by nothing, where a corner's weight is 0): it and its neighbours are worked out again.
                        Moved[c.A] = tick; Moved[c.B] = tick; Moved[c.C] = tick; Moved[c.D] = tick;
                        Looked[i] = tick - 1;
                        float dl = -C / sum * sign;
                        // No corner moves more than MaxMove this pass (the whole correction scaled down together).
                        float most = math.max(math.max(math.sqrt(g0.LengthSq) * w0, math.sqrt(g1.LengthSq) * w1), math.max(math.sqrt(g2.LengthSq) * w2, math.sqrt(g3.LengthSq) * w3)) * math.abs(dl);
                        if (most > MaxMove) dl *= MaxMove / most;
                        Pos[c.A] = Pos[c.A] + g0 * (dl * w0);
                        Pos[c.B] = Pos[c.B] + g1 * (dl * w1);
                        Pos[c.C] = Pos[c.C] + g2 * (dl * w2);
                        Pos[c.D] = Pos[c.D] + g3 * (dl * w3);
                    }
                    if (pass == 0) first = bad;
                    left = bad;
                    if (bad == 0) break;
                }
                Out[0] = first;
                Out[1] = left;
            }
        }

        // The passes as they were before the compacted links and the skipped volume elements, for -surgeo-strain-verify.
        [BurstCompile]
        struct MaximumDistancesRefJob : IJob
        {
            public NativeArray<Vec3> Pos;
            [ReadOnly] public NativeArray<float> W;
            [ReadOnly] public NativeArray<DistanceConstraintData> Items;
            public NativeArray<float> Lambda;
            public int Count, Passes;
            public float Strain;

            public void Execute()
            {
                const float minLength = ConstraintKernels.MinLength;
                float scale = 1f + math.max(0f, Strain - 1e-5f), capScale = 1f + Strain;
                for (int i = 0; i < Count; i++) Lambda[i] = 0f;
                for (int pass = 0; pass < Passes; pass++)
                {
                    for (int i = 0; i < Count; i++)
                    {
                        var c = Items[i];
                        if (c.Type == DistanceConstraintType.Bend || c.RestLength <= minLength) continue;
                        float w0 = W[c.A], w1 = W[c.B], sum = w0 + w1;
                        if (sum <= 0f) continue;
                        Vec3 d = Pos[c.B] - Pos[c.A];
                        float l2 = d.LengthSq, most = c.RestLength * scale;
                        if (l2 < minLength * minLength) continue;
                        float lambda = Lambda[i];
                        if (lambda == 0f && l2 <= most * most) continue;
                        float len = math.sqrt(l2);
                        float proposed = lambda - (len - most) / sum;
                        float next = proposed < 0f ? proposed : 0f, change = (next - lambda) / len;
                        Lambda[i] = next;
                        Pos[c.A] = Pos[c.A] - d * (change * w0);
                        Pos[c.B] = Pos[c.B] + d * (change * w1);
                    }
                    bool feasible = true;
                    for (int i = 0; i < Count && feasible; i++)
                    {
                        var c = Items[i];
                        if (c.Type == DistanceConstraintType.Bend || c.RestLength <= minLength || W[c.A] + W[c.B] <= 0f) continue;
                        float cap = c.RestLength * capScale;
                        if ((Pos[c.B] - Pos[c.A]).LengthSq > cap * cap) feasible = false;
                    }
                    if (feasible) break;
                }
            }
        }

        [BurstCompile]
        struct UninvertRefJob : IJob
        {
            public NativeArray<Vec3> Pos;
            [ReadOnly] public NativeArray<float> W;
            [ReadOnly] public NativeArray<VolumeConstraintData> Items;
            public NativeArray<int> Out;
            public int Count, Passes;
            public float MinShare, MaxMove;

            public void Execute()
            {
                int first = 0, left = 0;
                for (int pass = 0; pass < Passes; pass++)
                {
                    int bad = 0;
                    for (int i = 0; i < Count; i++)
                    {
                        var c = Items[i];
                        if (c.RestVolume == 0f) continue;
                        Vec3 p0 = Pos[c.A], e1 = Pos[c.B] - p0, e2 = Pos[c.C] - p0, e3 = Pos[c.D] - p0;
                        Vec3 g1 = Vec3.Cross(e2, e3), g2 = Vec3.Cross(e3, e1), g3 = Vec3.Cross(e1, e2);
                        Vec3 g0 = -(g1 + g2 + g3);
                        float sign = c.RestVolume > 0f ? 1f : -1f;
                        float C = sign * Vec3.Dot(e1, g1) - 6f * MinShare * math.abs(c.RestVolume);
                        if (C >= 0f) continue;
                        bad++;
                        float w0 = W[c.A], w1 = W[c.B], w2 = W[c.C], w3 = W[c.D];
                        float sum = w0 * g0.LengthSq + w1 * g1.LengthSq + w2 * g2.LengthSq + w3 * g3.LengthSq;
                        if (!(sum > 1e-30f)) continue;
                        float dl = -C / sum * sign;
                        // No corner moves more than MaxMove this pass (the whole correction scaled down together).
                        float most = math.max(math.max(math.sqrt(g0.LengthSq) * w0, math.sqrt(g1.LengthSq) * w1), math.max(math.sqrt(g2.LengthSq) * w2, math.sqrt(g3.LengthSq) * w3)) * math.abs(dl);
                        if (most > MaxMove) dl *= MaxMove / most;
                        Pos[c.A] = Pos[c.A] + g0 * (dl * w0);
                        Pos[c.B] = Pos[c.B] + g1 * (dl * w1);
                        Pos[c.C] = Pos[c.C] + g2 * (dl * w2);
                        Pos[c.D] = Pos[c.D] + g3 * (dl * w3);
                    }
                    if (pass == 0) first = bad;
                    left = bad;
                    if (bad == 0) break;
                }
                Out[0] = first;
                Out[1] = left;
            }
        }
    }

    /// <summary>
    /// The strain and inversion limit inside the solver (Rule 4, step 4): in the last substep, after the material
    /// constraints and holds and before the shapes and the static fields, no stretch link is left longer than
    /// (1 + MaximumStrain) times its rest length and no volume element under MinVolumeShare of its rest volume on its own
    /// side, the same passes as LapStrainLimit (StrainLimitJobs) on a worker thread. Grasped particles (point holds at
    /// GraspCompliance or stiffer) stay; bed particles (BedCompliance or stiffer) stay in the volume correction. The
    /// velocity update after takes the moves. Negative values turn that part off.
    /// </summary>
    public sealed class SolverStrainLimit
    {
        public float MaximumStrain = -1f;
        public float MinVolumeShare = -1f;
        public float GraspCompliance = 1e-6f;
        public float BedCompliance = 1e-4f;
        public int Passes = 16, VolumePasses = 16, Rounds = 4;
        /// <summary>A corner moves at most this far (m) in one pass of the volume correction.</summary>
        public float VolumeMaxMove = 0.0005f;
        public bool Active => MaximumStrain >= 0f || MinVolumeShare >= 0f;
        /// <summary>Volume elements under the share at the first pass, summed over the steps (the backend adds, the owner clears).</summary>
        public int Turned, Left, Steps;
    }
}

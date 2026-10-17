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
            NativeArray<Vec3>.Copy(pos, 0, _pos, 0, n);
            NativeArray<float>.Copy(w, 0, _w, 0, n);
            NativeArray<float>.Copy(volW, 0, _volW, 0, n);
            if (_m > 0) NativeArray<DistanceConstraintData>.Copy(dist, 0, _dist, 0, _m);
            if (_vc > 0) NativeArray<VolumeConstraintData>.Copy(vol, 0, _vol, 0, _vc);
        }

        /// <summary>The positions copied back.</summary>
        public void Store(Vec3[] pos) => NativeArray<Vec3>.Copy(_pos, 0, pos, 0, _n);

        public void MaximumDistances(float strain, int passes)
        {
            if (_m <= 0) return;
            new MaximumDistancesJob { Pos = _pos, W = _w, Items = _dist, Lambda = _lambda, Count = _m, Strain = strain, Passes = passes }.Run();
        }

        /// <summary>Returns the elements under the share at the first pass and those left after the last.</summary>
        public (int first, int left) Uninvert(float minShare, float maxMove, int passes)
        {
            if (_vc <= 0) return (0, 0);
            new UninvertJob { Pos = _pos, W = _volW, Items = _vol, Count = _vc, MinShare = minShare, MaxMove = maxMove, Passes = passes, Out = _out }.Run();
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
        }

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

        [BurstCompile]
        struct MaximumDistancesJob : IJob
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
        struct UninvertJob : IJob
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
}

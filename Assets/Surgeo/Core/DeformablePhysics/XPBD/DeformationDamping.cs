using System;
using System.Collections.Generic;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Damps deformation without damping rigid motion (Muller et al. 2007, "Position Based Dynamics", section 3.5):
    /// for every connected piece of the body it fits the rigid motion (centre of mass velocity v_cm and angular velocity w
    /// from the angular momentum and inertia tensor) and moves each particle's velocity toward v_cm + w x r by the
    /// fraction 1 - exp(-rate dt). Falling, sliding and spinning are untouched; jiggle dies out at the material's
    /// DeformationDamping rate. Pieces are the connected components over distance constraints, relabelled only when the
    /// constraint or particle set changes (cuts, tears, grabs), so two halves of a cut are damped independently.
    /// Shared by the managed solver and the Burst backend, called once per step after the velocities are final.
    /// </summary>
    public sealed class DeformationDamping
    {
        private int[] _label = new int[64];
        private int[] _parent = new int[64];
        private int _components;
        private int _constraintVersion = int.MinValue, _particleVersion = int.MinValue, _topologyVersion = int.MinValue, _particleCount = -1;
        // Per component accumulators.
        private double[] _mass = new double[8];
        private Vec3[] _com = new Vec3[8], _vel = new Vec3[8], _ang = new Vec3[8], _omega = new Vec3[8];
        private Mat3[] _inertia = new Mat3[8];

        public int ComponentCount => _components;

        public void Apply(SoftBodyState state, float dt)
        {
            float rate = state.Material.DeformationDamping;
            if (!(rate > 0f) || !(dt > 0f)) return;
            int n = state.ParticleCount;
            if (n == 0) return;
            Relabel(state);
            float k = 1f - MathF.Exp(-rate * dt);
            int nc = _components;
            for (int c = 0; c < nc; c++) { _mass[c] = 0; _com[c] = Vec3.Zero; _vel[c] = Vec3.Zero; _ang[c] = Vec3.Zero; _inertia[c] = Mat3.Zero; }
            Vec3[] x = state.Positions, v = state.Velocities;
            float[] w = state.InvMass;
            for (int i = 0; i < n; i++)
            {
                if (w[i] <= 0f) continue;
                int c = _label[i];
                float m = 1f / w[i];
                _mass[c] += m; _com[c] += x[i] * m; _vel[c] += v[i] * m;
            }
            for (int c = 0; c < nc; c++)
            {
                if (_mass[c] <= 0) continue;
                float inv = (float)(1.0 / _mass[c]);
                _com[c] *= inv; _vel[c] *= inv;
            }
            for (int i = 0; i < n; i++)
            {
                if (w[i] <= 0f) continue;
                int c = _label[i];
                float m = 1f / w[i];
                Vec3 r = x[i] - _com[c];
                _ang[c] += Vec3.Cross(r, v[i] - _vel[c]) * m;
                float rr = Vec3.Dot(r, r);
                ref Mat3 I = ref _inertia[c];
                I.m00 += m * (rr - r.x * r.x); I.m01 -= m * r.x * r.y; I.m02 -= m * r.x * r.z;
                I.m10 -= m * r.y * r.x; I.m11 += m * (rr - r.y * r.y); I.m12 -= m * r.y * r.z;
                I.m20 -= m * r.z * r.x; I.m21 -= m * r.z * r.y; I.m22 += m * (rr - r.z * r.z);
            }
            for (int c = 0; c < nc; c++) _omega[c] = _inertia[c].TryInverse(out Mat3 invI) ? invI * _ang[c] : Vec3.Zero;
            for (int i = 0; i < n; i++)
            {
                if (w[i] <= 0f) continue;
                int c = _label[i];
                Vec3 rigid = _vel[c] + Vec3.Cross(_omega[c], x[i] - _com[c]);
                v[i] += (rigid - v[i]) * k;
            }
        }

        /// <summary>Connected components over distance constraints (union find). Pinned particles do not join pieces.</summary>
        private void Relabel(SoftBodyState state)
        {
            int n = state.ParticleCount;
            if (state.ConstraintVersion == _constraintVersion && state.ParticleVersion == _particleVersion && state.TopologyVersion == _topologyVersion && n == _particleCount) return;
            if (_label.Length < n) { _label = new int[Math.Max(n, _label.Length * 2)]; _parent = new int[_label.Length]; }
            for (int i = 0; i < n; i++) _parent[i] = i;
            var dist = state.Distance;
            for (int i = 0; i < dist.Count; i++)
            {
                ref var c = ref dist.Items[i];
                if (c.A < 0 || c.B < 0 || c.A >= n || c.B >= n) continue;
                if (state.InvMass[c.A] <= 0f || state.InvMass[c.B] <= 0f) continue;
                int ra = Find(c.A), rb = Find(c.B);
                if (ra != rb) _parent[ra] = rb;
            }
            _components = 0;
            for (int i = 0; i < n; i++) _label[i] = -1;
            for (int i = 0; i < n; i++)
            {
                int r = Find(i);
                if (_label[r] < 0) _label[r] = _components++;
                _label[i] = _label[r];
            }
            if (_mass.Length < _components)
            {
                int cap = Math.Max(_components, _mass.Length * 2);
                _mass = new double[cap]; _com = new Vec3[cap]; _vel = new Vec3[cap]; _ang = new Vec3[cap]; _omega = new Vec3[cap]; _inertia = new Mat3[cap];
            }
            _constraintVersion = state.ConstraintVersion; _particleVersion = state.ParticleVersion; _topologyVersion = state.TopologyVersion; _particleCount = n;
        }

        private int Find(int i)
        {
            while (_parent[i] != i) { _parent[i] = _parent[_parent[i]]; i = _parent[i]; }
            return i;
        }
    }
}

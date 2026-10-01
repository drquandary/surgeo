using System;
using System.Collections.Generic;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Particle versus particle repulsion inside one soft body. Two particles closer than 2 * r are pushed apart to
    /// 2 * r along their connecting line, weighted by inverse mass, where r = <see cref="ContactRadius"/> =
    /// max(ParticleRadius, 0.5 * ParticleSpacing): with the asset radius alone (a quarter of the spacing) a sheet
    /// slips between the particles of another sheet, so the contact radius is widened to half the spacing.
    /// Pairs joined by any distance constraint or by an edge of an alive surface triangle are skipped; that lookup is
    /// a HashSet of edge keys rebuilt when ConstraintVersion or TopologyVersion changes.
    ///
    /// Cost per call: one O(n) spatial hash build (cell = 2 r) plus a 27 cell query per free particle, about
    /// 1 to 2 microseconds per particle on a desktop CPU, so roughly 4 to 8 ms per step for 4000 particles at 4
    /// substeps. Off by default (SolverSettings.SelfCollision). No friction between particles, no continuous
    /// collision, and a sheet folded tighter than the contact radius is not unfolded.
    /// </summary>
    public sealed class SelfCollision
    {
        private SpatialHash _hash;
        private readonly List<int> _candidates = new List<int>(64);
        private readonly HashSet<long> _excluded = new HashSet<long>(EdgeKeyComparer.Instance);
        private int _excludedConstraintVersion = int.MinValue;
        private int _excludedTopologyVersion = int.MinValue;
        private int _excludedDistanceVersion = int.MinValue;
        public int LastPairCount { get; private set; }

        public static float ContactRadius(SoftBodyState state) => MathF.Max(state.ParticleRadius, 0.5f * state.ParticleSpacing);

        /// <summary>One repulsion pass over every particle pair within 2 r.</summary>
        public void Solve(SoftBodyState state)
        {
            int n = state.ParticleCount;
            if (n < 2) return;
            float r = ContactRadius(state);
            float diameter = 2f * r;
            float d2 = diameter * diameter;
            if (_hash == null || MathF.Abs(_hash.CellSize - diameter) > diameter * 0.05f) _hash = new SpatialHash(diameter, Math.Max(256, n));
            RefreshExclusions(state);
            Vec3[] pos = state.Positions;
            float[] invMass = state.InvMass;
            _hash.BuildPoints(pos, n);
            int pairs = 0;
            for (int i = 0; i < n; i++)
            {
                float wi = invMass[i];
                Vec3 pi = pos[i];
                _candidates.Clear();
                _hash.QueryBox(pi - new Vec3(diameter), pi + new Vec3(diameter), _candidates);
                for (int k = 0; k < _candidates.Count; k++)
                {
                    int j = _candidates[k];
                    if (j <= i) continue;
                    float wj = invMass[j];
                    float wsum = wi + wj;
                    if (wsum <= 0f) continue;
                    Vec3 pj = pos[j];
                    Vec3 d = pj - pi;
                    float dist2 = d.LengthSq;
                    if (dist2 >= d2 || dist2 < 1e-18f) continue;
                    if (_excluded.Contains(TopologyMesh.EdgeKey(i, j))) continue;
                    float dist = MathF.Sqrt(dist2);
                    float corr = (diameter - dist) / (dist * wsum);
                    Vec3 push = d * corr;
                    pi -= push * wi;
                    pj += push * wj;
                    pos[j] = pj;
                    pairs++;
                }
                pos[i] = pi;
            }
            LastPairCount = pairs;
        }

        private void RefreshExclusions(SoftBodyState state)
        {
            if (state.ConstraintVersion == _excludedConstraintVersion && state.TopologyVersion == _excludedTopologyVersion && state.Distance.Version == _excludedDistanceVersion) return;
            _excludedConstraintVersion = state.ConstraintVersion;
            _excludedTopologyVersion = state.TopologyVersion;
            _excludedDistanceVersion = state.Distance.Version;
            _excluded.Clear();
            var dist = state.Distance;
            for (int i = 0; i < dist.Count; i++)
            {
                ref var c = ref dist.Items[i];
                _excluded.Add(TopologyMesh.EdgeKey(c.A, c.B));
            }
            int[] tris = state.Surface.RawTriangles;
            int end = state.Surface.TriangleSlotCount * 3;
            for (int i = 0; i + 2 < end; i += 3)
            {
                int a = tris[i];
                if (a < 0) continue;
                int b = tris[i + 1], c = tris[i + 2];
                _excluded.Add(TopologyMesh.EdgeKey(a, b));
                _excluded.Add(TopologyMesh.EdgeKey(b, c));
                _excluded.Add(TopologyMesh.EdgeKey(c, a));
            }
        }
    }
}

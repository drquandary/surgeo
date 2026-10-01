using System;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Shape matching clusters (Muller et al. 2005). For a cluster with particles p_i, rest positions q_i and masses m_i:
    ///   c = sum m p / sum m, c0 = sum m q / sum m, A = sum m (p - c)(q - c0)^T, R = polar rotation of A,
    ///   goal_i = R (q_i - c0) + c, p_i += (goal_i - p_i) * stiffness.
    /// Rest centres and offsets are recomputed from RestPositions every call instead of being cached: it costs one
    /// extra pass over the cluster, and it stays correct when cutting rewrites cluster membership or rest positions
    /// without any cache invalidation protocol. Pinned particles (inverse mass 0) neither contribute nor move.
    /// A is normalised before the polar decomposition because Mat3.PolarRotation treats tiny determinants (which
    /// small masses and millimetre offsets produce) as singular.
    ///
    /// Float care: all sums are taken relative to the cluster's first member, so their size is the cluster size and not
    /// the distance to the world origin, and the mass weighted mean of the corrections (zero in exact arithmetic) is
    /// removed before they are applied. Without both, rounding in c and c0 gave every call the same small net push; a
    /// resting body slid on a frictionless floor and a rolling one gained energy until it hit MaxVelocity.
    /// </summary>
    public static class ShapeMatching
    {
        /// <summary>
        /// Applies every cluster once. invH2 (1 / h^2) and iterations (Gauss Seidel passes per substep) turn a cluster's
        /// MassCompliance into the fraction applied per pass; they are unused for clusters with a fixed Stiffness.
        /// Returns the number of clusters that produced a valid rotation.
        /// </summary>
        public static int SolveClusters(Vec3[] positions, Vec3[] restPositions, float[] invMass, int particleCount,
            int[] clusterIndices, int indexCount, ShapeMatchClusterData[] clusters, int clusterCount, float invH2 = 0f, int iterations = 1)
        {
            int solved = 0;
            for (int k = 0; k < clusterCount; k++)
            {
                ShapeMatchClusterData cl = clusters[k];
                if (cl.Stiffness <= 0f || cl.Count < 2) continue;
                int end = cl.Start + cl.Count;
                if (cl.Start < 0 || end > indexCount) continue;
                if (SolveCluster(positions, restPositions, invMass, particleCount, clusterIndices, cl.Start, end, cl.Stiffness, cl.MassCompliance * invH2, iterations)) solved++;
            }
            return solved;
        }

        /// <summary>Applies one cluster with a fixed fraction (stiffness) of the way to the goal.</summary>
        public static bool SolveCluster(Vec3[] positions, Vec3[] restPositions, float[] invMass, int particleCount, int[] clusterIndices, int start, int end, float stiffness)
            => SolveCluster(positions, restPositions, invMass, particleCount, clusterIndices, start, end, stiffness, 0f, 1);

        /// <summary>
        /// Applies one cluster over clusterIndices[start, end). Returns false when the cluster is degenerate.
        /// massAlphaTilde = MassCompliance / h^2. When it is above 0 the fraction moved toward the goal is the XPBD step
        /// of a spring of that compliance on a particle of the cluster's mean mass, 1 / (1 + massAlphaTilde), spread
        /// over the iterations so the result per substep does not depend on the iteration count. Otherwise stiffness is
        /// used as the fraction.
        /// </summary>
        public static bool SolveCluster(Vec3[] positions, Vec3[] restPositions, float[] invMass, int particleCount, int[] clusterIndices, int start, int end, float stiffness, float massAlphaTilde, int iterations)
        {
            // Reference member: every offset below is relative to it.
            int first = -1;
            for (int i = start; i < end; i++)
            {
                int p = clusterIndices[i];
                if (p < 0 || p >= particleCount || invMass[p] <= 0f) continue;
                first = p;
                break;
            }
            if (first < 0) return false;
            Vec3 pRef = positions[first], qRef = restPositions[first];

            // Centres of mass, relative to the reference member.
            Vec3 c = Vec3.Zero, c0 = Vec3.Zero;
            float mass = 0f;
            for (int i = start; i < end; i++)
            {
                int p = clusterIndices[i];
                if (p < 0 || p >= particleCount) continue;
                float w = invMass[p];
                if (w <= 0f) continue;
                float m = 1f / w;
                c += (positions[p] - pRef) * m;
                c0 += (restPositions[p] - qRef) * m;
                mass += m;
            }
            if (mass <= 0f) return false;
            float invMassSum = 1f / mass;
            c *= invMassSum;
            c0 *= invMassSum;
            if (massAlphaTilde > 0f)
            {
                float fraction = 1f / (1f + massAlphaTilde);
                stiffness = iterations > 1 ? 1f - MathF.Pow(1f - fraction, 1f / iterations) : fraction;
            }

            // Covariance A = sum m (p - c)(q - c0)^T, accumulated as nine floats.
            float a00 = 0f, a01 = 0f, a02 = 0f, a10 = 0f, a11 = 0f, a12 = 0f, a20 = 0f, a21 = 0f, a22 = 0f;
            for (int i = start; i < end; i++)
            {
                int p = clusterIndices[i];
                if (p < 0 || p >= particleCount) continue;
                float w = invMass[p];
                if (w <= 0f) continue;
                float m = 1f / w;
                Vec3 u = (positions[p] - pRef) - c;
                Vec3 q = (restPositions[p] - qRef) - c0;
                a00 += m * u.x * q.x; a01 += m * u.x * q.y; a02 += m * u.x * q.z;
                a10 += m * u.y * q.x; a11 += m * u.y * q.y; a12 += m * u.y * q.z;
                a20 += m * u.z * q.x; a21 += m * u.z * q.y; a22 += m * u.z * q.z;
            }
            float scale = MathF.Max(MathF.Abs(a00), MathF.Max(MathF.Abs(a01), MathF.Abs(a02)));
            scale = MathF.Max(scale, MathF.Max(MathF.Abs(a10), MathF.Max(MathF.Abs(a11), MathF.Abs(a12))));
            scale = MathF.Max(scale, MathF.Max(MathF.Abs(a20), MathF.Max(MathF.Abs(a21), MathF.Abs(a22))));
            if (scale < 1e-30f) return false;
            float inv = 1f / scale;
            var a = new Mat3(a00 * inv, a01 * inv, a02 * inv, a10 * inv, a11 * inv, a12 * inv, a20 * inv, a21 * inv, a22 * inv);
            if (MathF.Abs(a.Determinant) < 1e-9f) return false;
            Mat3 r = Mat3.PolarRotation(a);

            // Correction d = goal - p = R (q - c0) - (p - c). Its mass weighted mean is removed so the cluster adds no momentum.
            Vec3 mean = Vec3.Zero;
            for (int i = start; i < end; i++)
            {
                int p = clusterIndices[i];
                if (p < 0 || p >= particleCount) continue;
                float w = invMass[p];
                if (w <= 0f) continue;
                Vec3 d = r * ((restPositions[p] - qRef) - c0) - ((positions[p] - pRef) - c);
                mean += d * (1f / w);
            }
            mean *= invMassSum;

            for (int i = start; i < end; i++)
            {
                int p = clusterIndices[i];
                if (p < 0 || p >= particleCount) continue;
                if (invMass[p] <= 0f) continue;
                Vec3 d = r * ((restPositions[p] - qRef) - c0) - ((positions[p] - pRef) - c);
                positions[p] += (d - mean) * stiffness;
            }
            return true;
        }
    }
}

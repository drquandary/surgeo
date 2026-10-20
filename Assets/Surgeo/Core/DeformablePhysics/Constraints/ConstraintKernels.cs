using System;
using System.Runtime.CompilerServices;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// XPBD constraint projections (Macklin, Muller, Chentanez 2016). Every kernel takes positions by ref,
    /// inverse masses, the per constraint compliance, invH2 = 1 / h^2 for the current substep and the
    /// accumulated Lagrange multiplier of the constraint (reset to 0 at the start of every substep):
    ///   alphaTilde = compliance * invH2
    ///   dLambda = (-C - alphaTilde * lambda) / (sum_i w_i |grad_i C|^2 + alphaTilde)
    ///   p_i += w_i * dLambda * grad_i C
    /// Plain floats, ints and Vec3 only, no managed objects and no exceptions, so the Unity layer can call
    /// the same methods from Burst jobs. Degenerate input (coincident points, zero gradients) leaves the
    /// positions untouched instead of producing NaN.
    /// </summary>
    public static class ConstraintKernels
    {
        /// <summary>Gradient sums below this are treated as degenerate and skipped.</summary>
        public const float MinDenominator = 1e-12f;

        /// <summary>The most a volume solve moves a particle, as a share of the element's rest edge.</summary>
        public const float MaxVolumeMove = 0.1f;
        /// <summary>Distances below this are treated as coincident.</summary>
        public const float MinLength = 1e-9f;

        // ------------------------------------------------------------------ distance

        /// <summary>
        /// Distance constraint C = |p1 - p0| - rest. Returns false (and leaves the points) when the points coincide or
        /// both are pinned. strain = |p1 - p0| / rest - 1 measured before the correction (used for tearing).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool SolveDistance(ref Vec3 p0, ref Vec3 p1, float w0, float w1, float rest, float compliance, float invH2, ref float lambda, out float strain)
        {
            float dx = p1.x - p0.x, dy = p1.y - p0.y, dz = p1.z - p0.z;
            float len = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            strain = rest > MinLength ? len / rest - 1f : 0f;
            float wsum = w0 + w1;
            if (len < MinLength || wsum < MinDenominator) return false;
            float alpha = compliance * invH2;
            float c = len - rest;
            float dLambda = (-c - alpha * lambda) / (wsum + alpha);
            lambda += dLambda;
            // grad at p1 is +n, at p0 is -n.
            float s = dLambda / len;
            float cx = dx * s, cy = dy * s, cz = dz * s;
            p0.x -= cx * w0; p0.y -= cy * w0; p0.z -= cz * w0;
            p1.x += cx * w1; p1.y += cy * w1; p1.z += cz * w1;
            return true;
        }

        // ------------------------------------------------------------------ dihedral bending

        /// <summary>
        /// Dihedral bending, Muller et al. 2007 section 4.3, with p1 = A, p2 = B (shared edge), p3 = C, p4 = D:
        ///   n1 = normalize(cross(p2 - p1, p3 - p1)), n2 = normalize(cross(p2 - p1, p4 - p1)), C = acos(n1 . n2) - restAngle.
        /// A flat sheet has restAngle = pi (see BendingConstraintData). The paper's q_i are minus the gradient of d = n1 . n2,
        /// so grad_i C = q_i / sqrt(1 - d^2); with compliance 0 the update equals the paper's projection exactly.
        /// Skipped when a triangle is degenerate, the configuration is flat or folded (sqrt(1 - d^2) tiny) or the gradient sum is tiny.
        /// </summary>
        public static void SolveBendingDihedral(ref Vec3 p1, ref Vec3 p2, ref Vec3 p3, ref Vec3 p4, float w1, float w2, float w3, float w4,
            float restAngle, float compliance, float invH2, ref float lambda)
        {
            float wsum = w1 + w2 + w3 + w4;
            if (wsum < MinDenominator) return;
            // Relative to p1 as in the paper.
            Vec3 e2 = p2 - p1, e3 = p3 - p1, e4 = p4 - p1;
            Vec3 c23 = Vec3.Cross(e2, e3);
            Vec3 c24 = Vec3.Cross(e2, e4);
            float l23 = c23.Length, l24 = c24.Length;
            if (l23 < MinLength || l24 < MinLength) return;
            float inv23 = 1f / l23, inv24 = 1f / l24;
            Vec3 n1 = c23 * inv23, n2 = c24 * inv24;
            float d = Vec3.Dot(n1, n2);
            if (d < -1f) d = -1f; else if (d > 1f) d = 1f;
            float sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - d * d));
            if (sinTheta < 1e-4f) return;

            Vec3 q3 = (Vec3.Cross(e2, n2) + Vec3.Cross(n1, e2) * d) * inv23;
            Vec3 q4 = (Vec3.Cross(e2, n1) + Vec3.Cross(n2, e2) * d) * inv24;
            Vec3 q2 = -(Vec3.Cross(e3, n2) + Vec3.Cross(n1, e3) * d) * inv23 - (Vec3.Cross(e4, n1) + Vec3.Cross(n2, e4) * d) * inv24;
            Vec3 q1 = -q2 - q3 - q4;

            float invSin = 1f / sinTheta;
            float gradSum = (w1 * q1.LengthSq + w2 * q2.LengthSq + w3 * q3.LengthSq + w4 * q4.LengthSq) * invSin * invSin;
            if (gradSum < MinDenominator) return;
            float c = MathF.Acos(d) - restAngle;
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (gradSum + alpha);
            lambda += dLambda;
            float s = dLambda * invSin;
            p1 += q1 * (s * w1);
            p2 += q2 * (s * w2);
            p3 += q3 * (s * w3);
            p4 += q4 * (s * w4);
        }

        /// <summary>Current dihedral angle in the same convention (pi when flat, or when a triangle is degenerate).</summary>
        public static float DihedralAngle(Vec3 p1, Vec3 p2, Vec3 p3, Vec3 p4)
        {
            Vec3 e2 = p2 - p1;
            Vec3 n1 = Vec3.Cross(e2, p3 - p1).Normalized;
            Vec3 n2 = Vec3.Cross(e2, p4 - p1).Normalized;
            if (n1.LengthSq < 0.5f || n2.LengthSq < 0.5f) return MathUtil.PI;
            return MathUtil.SafeAcos(Vec3.Dot(n1, n2));
        }

        // ------------------------------------------------------------------ tetrahedral volume

        /// <summary>
        /// Tetrahedron volume constraint C = 6 V(p0,p1,p2,p3) - 6 restVolume with V = dot(p1 - p0, cross(p2 - p0, p3 - p0)) / 6
        /// (the same signed volume as MathUtil.TetVolume). Gradients are the face cross products.
        /// </summary>
        public static void SolveVolume(ref Vec3 p0, ref Vec3 p1, ref Vec3 p2, ref Vec3 p3, float w0, float w1, float w2, float w3,
            float restVolume, float compliance, float invH2, ref float lambda)
        {
            float wsum = w0 + w1 + w2 + w3;
            if (wsum < MinDenominator) return;
            Vec3 e1 = p1 - p0, e2 = p2 - p0, e3 = p3 - p0;
            Vec3 g1 = Vec3.Cross(e2, e3);
            Vec3 g2 = Vec3.Cross(e3, e1);
            Vec3 g3 = Vec3.Cross(e1, e2);
            Vec3 g0 = -(g1 + g2 + g3);
            float c = Vec3.Dot(e1, g1) - 6f * restVolume;
            float gradSum = w0 * g0.LengthSq + w1 * g1.LengthSq + w2 * g2.LengthSq + w3 * g3.LengthSq;
            if (gradSum < MinDenominator) return;
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (gradSum + alpha);
            // A crushed or inverted element (faces small for its rest volume) asks for a move of the order of its edge in
            // one solve: capped at MaxVolumeMove of its rest edge a particle (the rest edge of a regular tet of that
            // volume), so it does not throw its corners mm a substep against the distances holding them (the divided
            // appendix's free piece, 3344 elements inverted, shook 3 to 10 mm a frame for 16 s, run sh2). Compared cubed,
            // so the root is taken only when the cap bites.
            float moveSq = dLambda * dLambda * MathF.Max(MathF.Max(w0 * w0 * g0.LengthSq, w1 * w1 * g1.LengthSq), MathF.Max(w2 * w2 * g2.LengthSq, w3 * w3 * g3.LengthSq));
            float capCubed = MaxVolumeMove * MaxVolumeMove * MaxVolumeMove * 8.485281f * MathF.Abs(restVolume);
            if (moveSq * MathF.Sqrt(moveSq) > capCubed && capCubed > 0f)
                dLambda *= MathF.Pow(capCubed, 1f / 3f) / MathF.Sqrt(moveSq);
            lambda += dLambda;
            p0 += g0 * (dLambda * w0);
            p1 += g1 * (dLambda * w1);
            p2 += g2 * (dLambda * w2);
            p3 += g3 * (dLambda * w3);
        }

        // ------------------------------------------------------------------ attachment

        /// <summary>
        /// Point attachment C = |p - target|, scaled by weight (0..1). force = |lambda| * invH2 is the force (N) the
        /// attachment carried so far this substep, compared against BreakForce by the solver.
        /// </summary>
        public static void SolveAttachment(ref Vec3 p, float w, Vec3 target, float compliance, float weight, float invH2, ref float lambda, out float force)
        {
            force = MathF.Abs(lambda) * invH2;
            if (w < MinDenominator || weight <= 0f) return;
            float dx = p.x - target.x, dy = p.y - target.y, dz = p.z - target.z;
            float c = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (!float.IsFinite(c) || c < MinLength) return; // a target that is not finite (NaN) is ignored: it cannot poison the body
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (w + alpha);
            lambda += dLambda;
            float s = dLambda * w * weight / c;
            p.x += dx * s; p.y += dy * s; p.z += dz * s;
            force = MathF.Abs(lambda) * invH2;
        }

        /// <summary>
        /// One sided plane contact C = dot(p - target, normal) &gt;= 0 (normal unit), scaled by weight (0..1): when the
        /// particle lies behind the plane it is moved along the normal towards it (all the way with compliance 0);
        /// in front of it nothing happens. lambda only grows while the contact pushes (it never pulls).
        /// </summary>
        public static void SolvePlaneContact(ref Vec3 p, float w, Vec3 target, Vec3 normal, float compliance, float weight, float invH2, ref float lambda)
        {
            if (w < MinDenominator || weight <= 0f) return;
            float c = (p.x - target.x) * normal.x + (p.y - target.y) * normal.y + (p.z - target.z) * normal.z;
            if (!(c < 0f)) return; // in front of the plane (or not finite): no contact
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (w + alpha);
            if (lambda + dLambda < 0f) dLambda = -lambda; // a contact cannot pull
            lambda += dLambda;
            float s = dLambda * w * weight;
            p.x += normal.x * s; p.y += normal.y * s; p.z += normal.z * s;
        }

        /// <summary>
        /// Two sided plane hold C = dot(p - target, normal) (normal unit), scaled by weight: moves the particle along the
        /// normal only, towards the plane; motion in the plane is free.
        /// </summary>
        public static void SolvePlaneHold(ref Vec3 p, float w, Vec3 target, Vec3 normal, float compliance, float weight, float invH2, ref float lambda)
        {
            if (w < MinDenominator || weight <= 0f) return;
            float c = (p.x - target.x) * normal.x + (p.y - target.y) * normal.y + (p.z - target.z) * normal.z;
            if (!float.IsFinite(c)) return;
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (w + alpha);
            lambda += dLambda;
            float s = dLambda * w * weight;
            p.x += normal.x * s; p.y += normal.y * s; p.z += normal.z * s;
        }

        // ------------------------------------------------------------------ global (closed surface) volume

        /// <summary>
        /// Pass one of the global volume constraint, per triangle: adds the origin based signed volume of (a,b,c) and the
        /// gradient of that volume with respect to each corner (cross product of the other two corners, over 6).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AccumulateGlobalVolume(Vec3 a, Vec3 b, Vec3 c, ref Vec3 ga, ref Vec3 gb, ref Vec3 gc, ref float volume)
        {
            const float sixth = 1f / 6f;
            Vec3 bc = Vec3.Cross(b, c);
            volume += Vec3.Dot(a, bc) * sixth;
            ga += bc * sixth;
            gb += Vec3.Cross(c, a) * sixth;
            gc += Vec3.Cross(a, b) * sixth;
        }

        /// <summary>
        /// Pass two: the XPBD multiplier increment for C = volume - pressure * restVolume given the weighted gradient sum.
        /// Apply p_i += grad_i * dLambda * w_i for every particle. Returns 0 when the gradient sum is tiny.
        /// </summary>
        public static float GlobalVolumeDeltaLambda(float volume, float restVolume, float pressure, float compliance, float invH2, float weightedGradSum, ref float lambda)
        {
            if (weightedGradSum < MinDenominator) return 0f;
            float c = volume - pressure * restVolume;
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (weightedGradSum + alpha);
            lambda += dLambda;
            return dLambda;
        }

        /// <summary>
        /// Full closed surface pressure constraint over alive triangle slots (dead slots have a negative first index).
        /// gradScratch must hold at least particleCount entries; it is cleared here. Array based, so the Unity layer
        /// reproduces it with the two element kernels above inside jobs. Returns the current enclosed volume.
        /// </summary>
        public static float SolveGlobalVolume(Vec3[] positions, float[] invMass, int particleCount, int[] rawTriangles, int triangleSlotCount,
            float restVolume, float pressure, float compliance, float invH2, ref float lambda, Vec3[] gradScratch)
        {
            Array.Clear(gradScratch, 0, particleCount);
            float volume = 0f;
            int end = triangleSlotCount * 3;
            for (int i = 0; i + 2 < end; i += 3)
            {
                int a = rawTriangles[i];
                if (a < 0) continue;
                int b = rawTriangles[i + 1], c = rawTriangles[i + 2];
                AccumulateGlobalVolume(positions[a], positions[b], positions[c], ref gradScratch[a], ref gradScratch[b], ref gradScratch[c], ref volume);
            }
            float gradSum = 0f;
            for (int i = 0; i < particleCount; i++) gradSum += invMass[i] * gradScratch[i].LengthSq;
            float dLambda = GlobalVolumeDeltaLambda(volume, restVolume, pressure, compliance, invH2, gradSum, ref lambda);
            if (dLambda != 0f)
            {
                for (int i = 0; i < particleCount; i++)
                {
                    float w = invMass[i];
                    if (w > 0f) positions[i] += gradScratch[i] * (dLambda * w);
                }
            }
            return volume;
        }
    }
}

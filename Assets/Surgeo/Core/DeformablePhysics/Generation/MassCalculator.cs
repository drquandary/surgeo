using System;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Lumped mass helpers shared by the surface and volume generators. Masses are in kilograms and are
    /// clamped to <see cref="MinMass"/> so that an isolated or zero area particle never produces an
    /// infinite inverse mass by accident (pinning is expressed through <see cref="ParticleFlags.Pinned"/>).
    /// </summary>
    public static class MassCalculator
    {
        /// <summary>Smallest mass a free particle can have (kg).</summary>
        public const float MinMass = 1e-5f;

        /// <summary>
        /// Area attached to each vertex: one third of the area of every incident triangle. Also returns the total area.
        /// Triangles with an index outside the vertex range are ignored.
        /// </summary>
        public static float[] VertexAreas(Vec3[] positions, int[] triangles, int vertexCount, out float totalArea)
        {
            var areas = new float[vertexCount];
            double total = 0.0;
            for (int i = 0; i + 2 < triangles.Length; i += 3)
            {
                int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                if (a < 0 || b < 0 || c < 0 || a >= vertexCount || b >= vertexCount || c >= vertexCount) continue;
                float area = MathUtil.TriangleArea(positions[a], positions[b], positions[c]);
                if (!(area > 0f) || float.IsInfinity(area)) continue;
                float third = area * (1f / 3f);
                areas[a] += third; areas[b] += third; areas[c] += third;
                total += area;
            }
            totalArea = (float)total;
            return areas;
        }

        /// <summary>
        /// Lumped surface masses: mass_i = density * thickness * (one third of the incident triangle areas), clamped to MinMass.
        /// The sum equals density * thickness * totalArea (up to the clamp on isolated vertices).
        /// </summary>
        public static float[] LumpedAreaMasses(Vec3[] positions, int[] triangles, int vertexCount, float density, float thickness, out float totalArea)
        {
            var masses = VertexAreas(positions, triangles, vertexCount, out totalArea);
            float perArea = density * thickness;
            for (int i = 0; i < masses.Length; i++) masses[i] = MathF.Max(MinMass, masses[i] * perArea);
            return masses;
        }

        /// <summary>Mass of a cubic lattice cell of the given edge length.</summary>
        public static float CellMass(float density, float cellSize) => MathF.Max(MinMass, density * cellSize * cellSize * cellSize);

        /// <summary>Mass of an enclosed volume.</summary>
        public static float VolumeMass(float density, float volume) => MathF.Max(0f, density * volume);

        /// <summary>
        /// Adds extraMass to the given particles proportionally to their weights (areas). Particles with zero weight get nothing.
        /// Used to put the volume mass not represented by interior particles onto the surface particles.
        /// </summary>
        public static void DistributeProportionally(float[] masses, float[] weights, int count, float extraMass)
        {
            if (extraMass <= 0f) return;
            double totalWeight = 0.0;
            for (int i = 0; i < count; i++) totalWeight += MathF.Max(0f, weights[i]);
            if (totalWeight <= 0.0) return;
            float scale = (float)(extraMass / totalWeight);
            for (int i = 0; i < count; i++) masses[i] += MathF.Max(0f, weights[i]) * scale;
        }

        /// <summary>Inverse of a clamped mass (never infinite).</summary>
        public static float InverseOf(float mass) => 1f / MathF.Max(MinMass, mass);

        /// <summary>Writes inverse masses: 1 / mass for free particles, 0 for particles flagged Pinned.</summary>
        public static void ToInverseMass(float[] masses, ParticleFlags[] flags, float[] inverseMass)
        {
            for (int i = 0; i < masses.Length; i++)
            {
                bool pinned = flags != null && i < flags.Length && (flags[i] & ParticleFlags.Pinned) != 0;
                inverseMass[i] = pinned ? 0f : InverseOf(masses[i]);
            }
        }

        /// <summary>Sum of masses (kg) over the first count entries.</summary>
        public static float Total(float[] masses, int count = -1)
        {
            int n = count < 0 ? masses.Length : count;
            double sum = 0.0;
            for (int i = 0; i < n; i++) sum += masses[i];
            return (float)sum;
        }
    }
}

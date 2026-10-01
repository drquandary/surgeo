using System;
using System.Collections.Generic;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// One side of a new incision: the particles along it in path order. Side 0 holds the original path particles,
    /// side 1 the duplicates (shared end vertices appear in both). The grab system uses these to let a hand pick up
    /// the wound edge; <see cref="ParticlesNear"/> is the query it needs ("grab the wound edge near this point").
    /// </summary>
    public sealed class CutBoundary
    {
        public int Side;
        public readonly List<int> Particles = new List<int>(32);
        /// <summary>Length along the boundary (metres, from the positions given to ComputeLength).</summary>
        public float Length;

        public CutBoundary() { }
        public CutBoundary(int side) { Side = side; }

        public int Count => Particles.Count;
        public int First => Particles.Count > 0 ? Particles[0] : -1;
        public int Last => Particles.Count > 0 ? Particles[Particles.Count - 1] : -1;

        public void Clear()
        {
            Particles.Clear();
            Length = 0f;
        }

        public float ComputeLength(Vec3[] positions)
        {
            float len = 0f;
            for (int i = 1; i < Particles.Count; i++) len += Vec3.Distance(positions[Particles[i - 1]], positions[Particles[i]]);
            Length = len;
            return len;
        }

        /// <summary>Boundary loops of the surface as ordered vertex lists (original rims plus every cut).</summary>
        public static List<List<int>> FindBoundaryLoops(TopologyMesh surface) => surface.BoundaryLoops();

        /// <summary>
        /// Appends particles flagged with all of requiredFlags (Boundary by default) within radius of p to result, closest first.
        /// Brute force over the particle range; a few thousand particles cost microseconds, and a grab happens rarely.
        /// Returns how many were added.
        /// </summary>
        public static int ParticlesNear(Vec3 p, float radius, Vec3[] positions, ParticleFlags[] flags, int particleCount, List<int> result, ParticleFlags requiredFlags = ParticleFlags.Boundary)
        {
            int start = result.Count;
            float r2 = radius * radius;
            for (int i = 0; i < particleCount; i++)
            {
                if ((flags[i] & requiredFlags) != requiredFlags) continue;
                if (Vec3.DistanceSq(positions[i], p) > r2) continue;
                result.Add(i);
            }
            int added = result.Count - start;
            if (added > 1)
            {
                // Insertion sort by distance (the result is short).
                for (int i = start + 1; i < result.Count; i++)
                {
                    int v = result[i];
                    float d = Vec3.DistanceSq(positions[v], p);
                    int j = i - 1;
                    while (j >= start && Vec3.DistanceSq(positions[result[j]], p) > d) { result[j + 1] = result[j]; j--; }
                    result[j + 1] = v;
                }
            }
            return added;
        }

        /// <summary>Particles of this boundary within radius of p, closest first.</summary>
        public int ParticlesNear(Vec3 p, float radius, Vec3[] positions, List<int> result)
        {
            int start = result.Count;
            float r2 = radius * radius;
            for (int k = 0; k < Particles.Count; k++)
            {
                int i = Particles[k];
                if (Vec3.DistanceSq(positions[i], p) <= r2) result.Add(i);
            }
            for (int i = start + 1; i < result.Count; i++)
            {
                int v = result[i];
                float d = Vec3.DistanceSq(positions[v], p);
                int j = i - 1;
                while (j >= start && Vec3.DistanceSq(positions[result[j]], p) > d) { result[j + 1] = result[j]; j--; }
                result[j + 1] = v;
            }
            return result.Count - start;
        }
    }
}

using System;
using System.Collections.Generic;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// What one call of <see cref="SurfaceCutter.Cut"/> did. Reusable: the cutter clears it at the start of every call,
    /// so a caller keeps one instance per body and reads it after the call (the Unity layer uses NewTriangleSlots and
    /// RemovedTriangleSlots to patch native buffers, Boundaries to offer the wound edge to the grab system).
    /// </summary>
    public sealed class CutResult
    {
        public bool DidCut;
        /// <summary>Accepted by an asynchronous handler; completion arrives through the body's completion event.</summary>
        public bool Pending;
        public long RequestId;
        /// <summary>Particles inserted on split edges, inside triangles, or duplicated along the path.</summary>
        public readonly List<int> NewParticles = new List<int>(64);
        public readonly List<int> NewTriangleSlots = new List<int>(128);
        public readonly List<int> RemovedTriangleSlots = new List<int>(64);
        /// <summary>Points of the incision in order (object space, current positions).</summary>
        public readonly List<Vec3> CutPolyline = new List<Vec3>(32);
        /// <summary>Unit side direction at every polyline point (points toward side 1), parallel to CutPolyline.</summary>
        public readonly List<Vec3> SideDirections = new List<Vec3>(32);
        /// <summary>Particle index at every polyline point (the side 0 vertex), parallel to CutPolyline.</summary>
        public readonly List<int> PathParticles = new List<int>(32);
        /// <summary>The two open edges created by the cut: index 0 keeps the original particles, index 1 holds the duplicates.</summary>
        public readonly List<CutBoundary> Boundaries = new List<CutBoundary>(2);
        public int RemovedConstraints;
        public int AddedConstraints;
        /// <summary>Why nothing was cut (null after a successful cut).</summary>
        public string Reason;
        /// <summary>Alive surface triangles the sweep intersected before the topology edit.</summary>
        public int IntersectedTriangles;
        /// <summary>Time spent in the last Cut call (milliseconds).</summary>
        public double Milliseconds;

        public void Clear()
        {
            DidCut = false;
            Pending=false; RequestId=0;
            NewParticles.Clear();
            NewTriangleSlots.Clear();
            RemovedTriangleSlots.Clear();
            CutPolyline.Clear();
            SideDirections.Clear();
            PathParticles.Clear();
            for (int i = 0; i < Boundaries.Count; i++) Boundaries[i].Clear();
            Boundaries.Clear();
            RemovedConstraints = 0;
            AddedConstraints = 0;
            Reason = null;
            IntersectedTriangles = 0;
            Milliseconds = 0.0;
        }

        /// <summary>Length of the incision (sum of polyline segments).</summary>
        public float PolylineLength
        {
            get
            {
                float len = 0f;
                for (int i = 1; i < CutPolyline.Count; i++) len += Vec3.Distance(CutPolyline[i - 1], CutPolyline[i]);
                return len;
            }
        }

        public override string ToString()
        {
            return DidCut
                ? "Cut: " + IntersectedTriangles + " triangles, " + NewParticles.Count + " new particles, " + NewTriangleSlots.Count + " new / " + RemovedTriangleSlots.Count + " removed slots, " + CutPolyline.Count + " polyline points, constraints -" + RemovedConstraints + " +" + AddedConstraints + ", " + Milliseconds.ToString("0.##") + " ms"
                : "No cut: " + (Reason ?? "unknown");
        }
    }
}

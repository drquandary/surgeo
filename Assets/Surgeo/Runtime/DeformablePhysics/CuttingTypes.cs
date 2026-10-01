using Surgeo.Core.Deformable;
using UnityEngine;

namespace Surgeo.Runtime
{
    public enum SurgicalToolKind { None, Scalpel, Forceps, Probe, Other }

    /// <summary>Anything a blade can cut. Implemented by <see cref="CuttableObject"/>; tools only see this interface.</summary>
    public interface ICuttable
    {
        bool CanBeCutBy(SurgicalToolKind kind, int toolId);
        /// <summary>Attempts a cut with a world space sweep. force is the contact force estimate in newtons (0 when unknown).</summary>
        bool TryCut(in BladeSweep worldSweep, float force, out CutResult result);
        SoftBodyObject Body { get; }
    }

    /// <summary>
    /// A cutter that replaces the built in surface cutter of a <see cref="SoftBodyObject"/> (see SoftBodyObject.CutHandler).
    /// simSweep is in the body's simulation space. Fill result (at least CutPolyline in simulation space, PathParticles
    /// and Reason) and return true when the topology changed; the body then refreshes itself and fires TopologyChanged.
    /// </summary>
    public interface ISoftBodyCutHandler
    {
        bool Cut(SoftBodyObject body, in BladeSweep simSweep, CutResult result);
    }

    /// <summary>What a cut did, in world space, for logging, the demo procedure script and UI.</summary>
    public struct CutEvent
    {
        public SoftBodyObject Body;
        /// <summary>Positive for a committed asynchronous request; zero for an immediate cut.</summary>
        public long RequestId;
        public int ToolId;
        public float Time;
        public int TrianglesCut;
        public int NewParticles;
        public Vector3[] Polyline;
        public float Force;
        public float Speed;
        public int ComponentsAfter;
    }
}

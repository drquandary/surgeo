using System;
using System.Collections.Generic;
using Surgeo.Core.Deformable;

namespace Surgeo.Runtime
{
    public enum SoftBodySolverBackend { Auto, Burst, Managed }

    /// <summary>
    /// One solver instance per body. The manager calls <see cref="Begin"/> for every body (the managed backend steps
    /// synchronously, the Burst backend schedules jobs) and then <see cref="Finish"/> for every body (the Burst
    /// backend completes its jobs and copies the particle arrays back into the managed state), so bodies run in
    /// parallel on the worker threads while the main thread keeps stepping the managed ones.
    /// After Finish the managed <see cref="SoftBodyState"/> is authoritative again: cutting, grabbing and rendering read it.
    /// </summary>
    public interface ISoftBodySolverBackend : IDisposable
    {
        string Name { get; }
        bool IsSleeping { get; }
        /// <summary>Owners of attachments that broke during the last step.</summary>
        IReadOnlyList<int> BrokenAttachmentOwners { get; }
        /// <summary>Copies of the distance constraints torn during the last step (parallel to state.TornThisStep).</summary>
        IReadOnlyList<DistanceConstraintData> TornConstraintsThisStep { get; }
        float LastEnclosedVolume { get; }
        void Begin(SoftBodyState state, SolverSettings settings, float dt, CollisionShape[] shapes, int shapeCount);
        void Finish(SoftBodyState state);
        void Wake();
    }

    /// <summary>Plain C# backend: exactly the Core stepper the CLI and the unit tests use.</summary>
    public sealed class ManagedSolverBackend : ISoftBodySolverBackend
    {
        private readonly XPBDSolverCore _core = new XPBDSolverCore();

        public string Name => "Managed";
        public bool IsSleeping => _core.IsSleeping;
        public IReadOnlyList<int> BrokenAttachmentOwners => _core.BrokenAttachmentOwners;
        public IReadOnlyList<DistanceConstraintData> TornConstraintsThisStep => _core.TornConstraintsThisStep;
        public float LastEnclosedVolume => _core.LastEnclosedVolume;
        public XPBDSolverCore Core => _core;

        public void Begin(SoftBodyState state, SolverSettings settings, float dt, CollisionShape[] shapes, int shapeCount)
        {
            _core.Step(state, settings, dt, shapes, shapeCount);
        }

        public void Finish(SoftBodyState state) { }

        public void Wake() => _core.Wake();

        public void Dispose() { }
    }
}

using System.Collections.Generic;
using Surgeo.Core.Deformable;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A source of collision shapes for one soft body that are not Unity colliders (for example the surface of another
    /// soft body). Registered in <see cref="SoftBodyObject.ShapeProviders"/>; called on the main thread at the start of
    /// every step of that body, after the Unity colliders were gathered.
    /// </summary>
    public interface ISoftBodyShapeProvider
    {
        /// <summary>False skips the provider this step.</summary>
        bool ProvidesShapes { get; }

        /// <summary>
        /// Appends shapes in the simulation space of <paramref name="body"/>, and one source entry per shape (null when the
        /// shape has no Unity collider; rigidbody reactions skip those).
        /// </summary>
        void AppendShapes(SoftBodyObject body, List<CollisionShape> shapes, List<Collider> sources);
    }
}

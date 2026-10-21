using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>What a part of the anatomy is to the collisions (the case manifest's role column).</summary>
    public enum AnatomyRole
    {
        /// <summary>Simulated: a soft body.</summary>
        Soft,
        /// <summary>Kinematic: an organ or vessel drawn from its mesh, moved by blends and gives; soft bodies are kept out of it.</summary>
        Anatomy,
        /// <summary>The lining of the cavity: soft bodies are kept on its gas side.</summary>
        Wall
    }

    /// <summary>
    /// Marks a mesh with its role in the collisions, so that any scene's anatomy is found the same way (the clip audit,
    /// and the baked fields to come) instead of by a procedure's own lists. Scenes without these fall back to the
    /// clearance's static meshes (the first the lining).
    /// </summary>
    public sealed class AnatomyPart : MonoBehaviour
    {
        public AnatomyRole Role = AnatomyRole.Anatomy;
    }
}

using System;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Per body solver configuration. Substeps and Iterations are independent: on Quest the recommended
    /// configuration is several small substeps with a single Gauss Seidel pass each (Macklin et al. 2019,
    /// "Small steps in physics simulation"), because substepping converges faster than iterating for the
    /// same cost.
    /// </summary>
    [Serializable]
    public class SolverSettings
    {
        /// <summary>Substeps per Step call. Each substep predicts, solves, collides and updates velocities.</summary>
        public int Substeps = 4;
        /// <summary>Gauss Seidel passes over all constraints per substep.</summary>
        public int Iterations = 1;
        public Vec3 Gravity = new Vec3(0f, -9.81f, 0f);
        /// <summary>Speed clamp (m/s) applied after every substep. Keeps explosions bounded.</summary>
        public float MaxVelocity = 10f;
        /// <summary>Particles rest at ParticleRadius + CollisionMargin from a collider surface (metres).</summary>
        public float CollisionMargin = 0.001f;
        /// <summary>Multiplies the combined friction coefficient sqrt(shape.Friction * material.Friction).</summary>
        public float FrictionMultiplier = 1f;
        /// <summary>Remove Structural and Lattice constraints whose strain stays above the material TearThreshold.</summary>
        public bool EnableTearing = true;
        /// <summary>
        /// Seconds a constraint must stay above the tear threshold (measured at the end of each step) before it tears.
        /// Filters the one or two step strain spikes that impacts and collisions cause with few substeps.
        /// </summary>
        public float TearPersistence = 0.25f;
        /// <summary>
        /// Inverse mass multiplier, during the constraint passes of a substep, for particles that the previous collision
        /// pass pushed out along a normal within 60 degrees of "up" (against gravity). Contacts are resolved per particle
        /// once per substep, so the constraints press a resting body's contact particles back into the collider every
        /// substep and the body settles sunk in with a flattened patch. Heavier supported particles make the
        /// constraints lift the body onto its contacts instead (the contact form of mass scaling, as in shock
        /// propagation). Shape matching and attachments (grabs) always use the true mass. 1 turns it off. Measured on
        /// drop tests: 0.3 kept stiff 10 cm balls 2 to 5 percent taller than 1 with fewer velocity spikes; 0.01 made
        /// stiff bodies explode on landing, so values far below 0.3 are not recommended.
        /// </summary>
        public float ContactMassScale = 0.3f;
        /// <summary>Particle vs particle repulsion within the body (costly, off by default).</summary>
        public bool SelfCollision = false;
        /// <summary>When every particle is slower than this for 60 steps the body sleeps. 0 never sleeps.</summary>
        public float SleepVelocity = 0f;
        /// <summary>Velocity damping per second used instead of the material value when non negative.</summary>
        public float DampingOverride = -1f;
        /// <summary>
        /// Burst backend only: solve the distance and volume constraints in parallel, one colour at a time (constraints of
        /// one colour share no particle). Gauss Seidel in a different order than the managed solver, so the two backends
        /// no longer agree to the last digit; off by default. Worth it for bodies with tens of thousands of constraints.
        /// </summary>
        public bool ParallelConstraints = false;

        public SolverSettings Clone() => (SolverSettings)MemberwiseClone();

        public static SolverSettings QuestLow => new SolverSettings { Substeps = 2, Iterations = 1 };
        public static SolverSettings QuestBalanced => new SolverSettings { Substeps = 4, Iterations = 1 };
        public static SolverSettings QuestHigh => new SolverSettings { Substeps = 6, Iterations = 2 };
        public static SolverSettings Desktop => new SolverSettings { Substeps = 10, Iterations = 2 };

        public static SolverSettings ForQuality(QualityPreset quality)
        {
            switch (quality)
            {
                case QualityPreset.QuestLow: return QuestLow;
                case QualityPreset.QuestHigh: return QuestHigh;
                case QualityPreset.Desktop: return Desktop;
                default: return QuestBalanced;
            }
        }
    }
}

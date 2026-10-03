using System;
using System.Collections.Generic;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// XPBD time stepper for one <see cref="SoftBodyState"/> (Macklin, Muller, Chentanez 2016 with substepping after
    /// Macklin et al. 2019). One instance per body; it owns the Lagrange multiplier arrays and scratch buffers and does
    /// not allocate after warm up. Per substep h = dt / Substeps:
    ///   1. predict  x* = x + v h + g h^2 (particles with inverse mass 0 stay),
    ///   2. reset the multipliers, run Iterations Gauss Seidel passes: distance, dihedral bending, tetrahedral volume,
    ///      global volume (pressure), shape matching, attachments (last, so grabs win locally). Particles the previous
    ///      collision pass found resting on a collider use their inverse mass times SolverSettings.ContactMassScale in
    ///      these passes (shape matching and attachments excepted), so the body is lifted onto its contacts instead of
    ///      sinking in,
    ///   3. break attachments whose force estimate |lambda| / h^2 exceeds BreakForce,
    ///   4. after the last substep, tear Structural and Lattice constraints whose strain stayed above the TearThreshold (TearDetector),
    ///   5. collide against the shapes (and self collision when enabled),
    ///   6. v = (x - x_prev) / h, then damping v *= max(0, 1 - Damping h) and the MaxVelocity clamp.
    /// Constraint lists may change size between steps (cutting, tearing, grabbing): multiplier arrays are resized at the
    /// start of every step and multipliers are reset every substep, so nothing stale survives a list edit.
    /// </summary>
    public sealed class XPBDSolverCore
    {
        /// <summary>Consecutive slow steps before a body sleeps.</summary>
        public const int SleepSteps = 60;

        /// <summary>Owners of attachments that broke during the last Step (cleared at the start of each Step).</summary>
        public readonly List<int> BrokenAttachmentOwners = new List<int>(8);
        /// <summary>Copies of the distance constraints torn during the last Step, parallel to state.TornThisStep.</summary>
        public readonly List<DistanceConstraintData> TornConstraintsThisStep = new List<DistanceConstraintData>(16);
        /// <summary>Enclosed volume measured by the global volume constraint in the last substep (0 when disabled).</summary>
        public float LastEnclosedVolume { get; private set; }
        public bool IsSleeping => _sleeping;
        public int SleepCounter => _sleepCounter;

        private float[] _lambdaDistance = new float[64];
        private float[] _lambdaBending = new float[16];
        private float[] _lambdaVolume = new float[16];
        private float[] _lambdaAttachment = new float[16];
        private float _lambdaGlobalVolume;
        private Vec3[] _gradScratch = new Vec3[64];
        private readonly List<int> _tearCandidates = new List<int>(64);
        private readonly DeformationDamping _deformationDamping = new DeformationDamping();
        private float[] _solveInvMass = new float[64];
        private int _supportParticleVersion = int.MinValue;
        private readonly CollisionSolverCore _collision = new CollisionSolverCore();
        private readonly SelfCollision _self = new SelfCollision();

        private bool _sleeping;
        private int _sleepCounter;
        private int _sleepConstraintVersion, _sleepTopologyVersion, _sleepParticleVersion;
        private CollisionShape[] _sleepShapes = new CollisionShape[8];
        private int _sleepShapeCount;

        public CollisionSolverCore Collision => _collision;
        public SelfCollision Self => _self;

        public void Step(SoftBodyState state, SolverSettings settings, float dt) => Step(state, settings, dt, null, 0);

        public void Step(SoftBodyState state, SolverSettings settings, float dt, CollisionShape[] shapes, int shapeCount)
        {
            if (state == null || settings == null) return;
            if (shapes == null) shapeCount = 0;
            else if (shapeCount > shapes.Length) shapeCount = shapes.Length;
            if (!(dt > 0f)) return;
            int n = state.ParticleCount;
            EnsureCapacity(state);

            if (_sleeping)
            {
                if (!ShouldWake(state, settings, shapes, shapeCount))
                {
                    state.StepCount++;
                    return;
                }
                _sleeping = false;
                _sleepCounter = 0;
            }

            state.Contacts.Clear();
            state.TornThisStep.Clear();
            TornConstraintsThisStep.Clear();
            BrokenAttachmentOwners.Clear();
            Array.Clear(state.ContactNormals, 0, n);

            int substeps = Math.Max(1, settings.Substeps);
            int iterations = Math.Max(1, settings.Iterations);
            float h = dt / substeps;
            float invH = 1f / h;
            float invH2 = invH * invH;
            float damping = settings.DampingOverride >= 0f ? settings.DampingOverride : state.Material.Damping;
            float dampFactor = MathF.Max(0f, 1f - damping * h);
            float maxV = settings.MaxVelocity;
            float maxV2 = maxV * maxV;
            Vec3 gh = settings.Gravity * h;
            Vec3[] pos = state.Positions, prev = state.PrevPositions, vel = state.Velocities;
            float[] invMass = state.InvMass;

            _collision.BeginStep(state, settings, shapes, shapeCount, dt);

            // Contact mass scaling (SolverSettings.ContactMassScale): support flags come from the previous collision pass
            // and are dropped when the particle set changed or nothing can be touched.
            if (shapeCount <= 0 || state.ParticleVersion != _supportParticleVersion)
            {
                _collision.ClearSupport(n);
                _supportParticleVersion = state.ParticleVersion;
            }
            bool contactMass = shapeCount > 0 && settings.ContactMassScale < 1f && settings.Gravity.LengthSq > 0f;
            float contactScale = MathF.Max(1e-4f, settings.ContactMassScale);
            if (contactMass && _solveInvMass.Length < n) _solveInvMass = new float[Math.Max(n, state.Positions.Length)];

            for (int s = 0; s < substeps; s++)
            {
                bool last = s == substeps - 1;

                // 1. predict
                for (int i = 0; i < n; i++)
                {
                    prev[i] = pos[i];
                    if (invMass[i] <= 0f) continue;
                    Vec3 v = vel[i] + gh;
                    vel[i] = v;
                    pos[i] += v * h;
                }

                // 2. constraints
                ResetLambdas(state);
                float[] solveW = invMass;
                if (contactMass)
                {
                    byte[] sup = _collision.Supported;
                    for (int i = 0; i < n; i++) _solveInvMass[i] = sup[i] != 0 ? invMass[i] * contactScale : invMass[i];
                    solveW = _solveInvMass;
                }
                for (int it = 0; it < iterations; it++) SolveConstraints(state, invH2, iterations, solveW);

                // 3. attachment breaking
                BreakAttachments(state, invH2);

                // 5. collisions
                if (shapeCount > 0) _collision.Collide(state, settings, shapes, shapeCount, h, last);
                if (settings.SelfCollision) _self.Solve(state);

                // 6. velocities
                for (int i = 0; i < n; i++)
                {
                    if (invMass[i] <= 0f) continue;
                    Vec3 v = (pos[i] - prev[i]) * invH;
                    v *= dampFactor;
                    float v2 = v.LengthSq;
                    if (v2 > maxV2 && v2 > 0f) v *= maxV / MathF.Sqrt(v2);
                    vel[i] = v;
                }
            }

            // 4. damping of deformation only (rigid motion of each piece is kept)
            _deformationDamping.Apply(state, dt);

            // 5. tearing, once per step on the final positions (see TearDetector for why not per substep)
            TearDetector.Update(state, settings, dt, TornConstraintsThisStep, _tearCandidates);

            state.UpdateBounds();
            state.StepCount++;
            UpdateSleep(state, settings, shapes, shapeCount);
        }

        // ------------------------------------------------------------------ constraint passes

        /// <summary>One Gauss Seidel pass. w is the inverse mass used by every constraint except shape matching and attachments (see ContactMassScale).</summary>
        private void SolveConstraints(SoftBodyState state, float invH2, int iterations, float[] w)
        {
            Vec3[] pos = state.Positions;
            float[] wTrue = state.InvMass;

            var dist = state.Distance;
            var distItems = dist.Items;
            int distCount = dist.Count;
            var lamD = _lambdaDistance;
            for (int i = 0; i < distCount; i++)
            {
                ref DistanceConstraintData c = ref distItems[i];
                ConstraintKernels.SolveDistance(ref pos[c.A], ref pos[c.B], w[c.A], w[c.B], c.RestLength, c.Compliance, invH2, ref lamD[i], out _);
            }

            var bend = state.Bending;
            int bendCount = bend.Count;
            if (bendCount > 0)
            {
                var items = bend.Items;
                var lam = _lambdaBending;
                for (int i = 0; i < bendCount; i++)
                {
                    ref BendingConstraintData c = ref items[i];
                    ConstraintKernels.SolveBendingDihedral(ref pos[c.A], ref pos[c.B], ref pos[c.C], ref pos[c.D], w[c.A], w[c.B], w[c.C], w[c.D], c.RestAngle, c.Compliance, invH2, ref lam[i]);
                }
            }

            var vol = state.Volume;
            int volCount = vol.Count;
            if (volCount > 0)
            {
                var items = vol.Items;
                var lam = _lambdaVolume;
                for (int i = 0; i < volCount; i++)
                {
                    ref VolumeConstraintData c = ref items[i];
                    ConstraintKernels.SolveVolume(ref pos[c.A], ref pos[c.B], ref pos[c.C], ref pos[c.D], w[c.A], w[c.B], w[c.C], w[c.D], c.RestVolume, c.Compliance, invH2, ref lam[i]);
                }
            }

            ref GlobalVolumeConstraintData gv = ref state.GlobalVolume;
            if (gv.Enabled && gv.RestVolume > 0f)
            {
                LastEnclosedVolume = ConstraintKernels.SolveGlobalVolume(pos, w, state.ParticleCount, state.Surface.RawTriangles, state.Surface.TriangleSlotCount,
                    gv.RestVolume, gv.Pressure, gv.Compliance, invH2, ref _lambdaGlobalVolume, _gradScratch);
            }

            if (state.ShapeClusters.Count > 0)
            {
                // True masses: with the contact scaled ones a few heavy, nearly coplanar contact particles dominated each
                // cluster's rotation fit and the body exploded on landing.
                ShapeMatching.SolveClusters(pos, state.RestPositions, wTrue, state.ParticleCount, state.ShapeMatchIndices.Items, state.ShapeMatchIndices.Count, state.ShapeClusters.Items, state.ShapeClusters.Count, invH2, iterations);
            }

            var att = state.Attachments;
            int attCount = att.Count;
            if (attCount > 0)
            {
                var items = att.Items;
                var lam = _lambdaAttachment;
                bool contacts = false;
                for (int i = 0; i < attCount; i++)
                {
                    ref AttachmentConstraintData a = ref items[i];
                    if (a.Mode == AttachmentMode.PlaneContact) { contacts = true; continue; }
                    if (a.Mode == AttachmentMode.PlaneHold) ConstraintKernels.SolvePlaneHold(ref pos[a.Particle], wTrue[a.Particle], a.Target, a.Normal, a.Compliance, a.Weight, invH2, ref lam[i]);
                    else ConstraintKernels.SolveAttachment(ref pos[a.Particle], wTrue[a.Particle], a.Target, a.Compliance, a.Weight, invH2, ref lam[i], out _);
                }
                // One sided plane contacts (instrument faces) last: a soft attachment on the same particle (a rest
                // support) must not pull it back through the face after the contact pushed it out.
                if (contacts)
                    for (int i = 0; i < attCount; i++)
                    {
                        ref AttachmentConstraintData a = ref items[i];
                        if (!a.IsPlaneContact) continue;
                        ConstraintKernels.SolvePlaneContact(ref pos[a.Particle], wTrue[a.Particle], a.Target, a.Normal, a.Compliance, a.Weight, invH2, ref lam[i]);
                    }
            }
        }

        private void BreakAttachments(SoftBodyState state, float invH2)
        {
            var att = state.Attachments;
            bool removed = false;
            for (int i = att.Count - 1; i >= 0; i--)
            {
                ref AttachmentConstraintData a = ref att.Items[i];
                if (a.BreakForce <= 0f) continue;
                float force = MathF.Abs(_lambdaAttachment[i]) * invH2;
                if (force <= a.BreakForce) continue;
                if (!BrokenAttachmentOwners.Contains(a.Owner)) BrokenAttachmentOwners.Add(a.Owner);
                att.RemoveAtSwapBack(i);
                _lambdaAttachment[i] = _lambdaAttachment[att.Count];
                _lambdaAttachment[att.Count] = 0f;
                removed = true;
            }
            if (removed) state.ConstraintVersion++;
        }

        // ------------------------------------------------------------------ buffers

        private void EnsureCapacity(SoftBodyState state)
        {
            if (_lambdaDistance.Length < state.Distance.Count) _lambdaDistance = new float[Math.Max(state.Distance.Items.Length, state.Distance.Count)];
            if (_lambdaBending.Length < state.Bending.Count) _lambdaBending = new float[Math.Max(state.Bending.Items.Length, state.Bending.Count)];
            if (_lambdaVolume.Length < state.Volume.Count) _lambdaVolume = new float[Math.Max(state.Volume.Items.Length, state.Volume.Count)];
            if (_lambdaAttachment.Length < state.Attachments.Count) _lambdaAttachment = new float[Math.Max(state.Attachments.Items.Length, state.Attachments.Count)];
            if (_gradScratch.Length < state.ParticleCount) _gradScratch = new Vec3[Math.Max(state.Positions.Length, state.ParticleCount)];
        }

        private void ResetLambdas(SoftBodyState state)
        {
            Array.Clear(_lambdaDistance, 0, state.Distance.Count);
            Array.Clear(_lambdaBending, 0, state.Bending.Count);
            Array.Clear(_lambdaVolume, 0, state.Volume.Count);
            Array.Clear(_lambdaAttachment, 0, state.Attachments.Count);
            _lambdaGlobalVolume = 0f;
        }

        // ------------------------------------------------------------------ sleeping

        private void UpdateSleep(SoftBodyState state, SolverSettings settings, CollisionShape[] shapes, int shapeCount)
        {
            if (settings.SleepVelocity <= 0f || state.Attachments.Count > 0)
            {
                _sleepCounter = 0;
                return;
            }
            float threshold2 = settings.SleepVelocity * settings.SleepVelocity;
            int n = state.ParticleCount;
            Vec3[] vel = state.Velocities;
            for (int i = 0; i < n; i++)
            {
                if (vel[i].LengthSq > threshold2)
                {
                    _sleepCounter = 0;
                    return;
                }
            }
            if (++_sleepCounter < SleepSteps) return;
            _sleeping = true;
            for (int i = 0; i < n; i++) if (state.InvMass[i] > 0f) vel[i] = Vec3.Zero;
            _sleepConstraintVersion = state.ConstraintVersion;
            _sleepTopologyVersion = state.TopologyVersion;
            _sleepParticleVersion = state.ParticleVersion;
            if (_sleepShapes.Length < shapeCount) _sleepShapes = new CollisionShape[Math.Max(shapeCount, _sleepShapes.Length * 2)];
            for (int s = 0; s < shapeCount; s++) _sleepShapes[s] = shapes[s];
            _sleepShapeCount = shapeCount;
        }

        private bool ShouldWake(SoftBodyState state, SolverSettings settings, CollisionShape[] shapes, int shapeCount)
        {
            if (settings.SleepVelocity <= 0f) return true;
            if (state.Attachments.Count > 0) return true;
            if (state.ConstraintVersion != _sleepConstraintVersion || state.TopologyVersion != _sleepTopologyVersion || state.ParticleVersion != _sleepParticleVersion) return true;
            if (shapeCount != _sleepShapeCount) return true;
            Bounds3 body = state.Bounds;
            body.Expand(state.ParticleRadius + settings.CollisionMargin);
            for (int s = 0; s < shapeCount; s++)
            {
                if (!ShapeMoved(in shapes[s], in _sleepShapes[s])) continue;
                Bounds3 b = shapes[s].GetBounds();
                b.Expand(state.ParticleRadius + settings.CollisionMargin);
                if (b.Intersects(body)) return true;
            }
            return false;
        }

        private static bool ShapeMoved(in CollisionShape a, in CollisionShape b)
        {
            if (a.Type != b.Type || a.Radius != b.Radius) return true;
            if (a.Center != b.Center || a.P1 != b.P1 || a.P2 != b.P2 || a.Axis != b.Axis || a.HalfExtents != b.HalfExtents) return true;
            return a.Rotation.x != b.Rotation.x || a.Rotation.y != b.Rotation.y || a.Rotation.z != b.Rotation.z || a.Rotation.w != b.Rotation.w;
        }

        /// <summary>Forces the body awake (for example after the caller moved particles directly).</summary>
        public void Wake()
        {
            _sleeping = false;
            _sleepCounter = 0;
        }

        // ------------------------------------------------------------------ statistics

        /// <summary>Largest stretch strain (|p_b - p_a| / rest - 1) over Structural and Lattice constraints.</summary>
        public static float MaxStrain(SoftBodyState state)
        {
            float max = 0f;
            var dist = state.Distance;
            Vec3[] pos = state.Positions;
            for (int i = 0; i < dist.Count; i++)
            {
                ref DistanceConstraintData c = ref dist.Items[i];
                if (c.Type != DistanceConstraintType.Structural && c.Type != DistanceConstraintType.Lattice) continue;
                if (c.RestLength <= ConstraintKernels.MinLength) continue;
                float strain = Vec3.Distance(pos[c.A], pos[c.B]) / c.RestLength - 1f;
                if (strain > max) max = strain;
            }
            return max;
        }

        /// <summary>Kinetic energy (J), largest particle speed (m/s) and mean absolute stretch strain of Structural and Lattice constraints.</summary>
        public static void ComputeStatistics(SoftBodyState state, out float kinetic, out float maxSpeed, out float meanStrain)
        {
            kinetic = state.KineticEnergy();
            maxSpeed = state.MaxSpeed();
            double sum = 0.0;
            int count = 0;
            var dist = state.Distance;
            Vec3[] pos = state.Positions;
            for (int i = 0; i < dist.Count; i++)
            {
                ref DistanceConstraintData c = ref dist.Items[i];
                if (c.Type != DistanceConstraintType.Structural && c.Type != DistanceConstraintType.Lattice) continue;
                if (c.RestLength <= ConstraintKernels.MinLength) continue;
                sum += MathF.Abs(Vec3.Distance(pos[c.A], pos[c.B]) / c.RestLength - 1f);
                count++;
            }
            meanStrain = count > 0 ? (float)(sum / count) : 0f;
        }
    }
}

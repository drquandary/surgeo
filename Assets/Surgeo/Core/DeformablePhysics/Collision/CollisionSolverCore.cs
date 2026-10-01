using System;
using System.Collections.Generic;
using Surgeo.Core.Spatial;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Particle versus <see cref="CollisionShape"/> response for one soft body, called once per substep by the solver.
    /// Every free particle is pushed out to ParticleRadius + CollisionMargin along the contact normal, then Coulomb
    /// friction acts on the tangential displacement of this substep relative to the shape surface velocity
    /// (Macklin et al. 2014): static when the tangential slide is at most mu * depth, otherwise reduced by mu * depth,
    /// with mu = sqrt(shape.Friction * material.Friction) * FrictionMultiplier.
    ///
    /// Broad phase: each shape's bounds expanded by the contact radius against the particle position. When
    /// shapeCount * particleCount exceeds <see cref="HashThreshold"/> a spatial hash of the particles is built once per
    /// step and every finite shape queries it instead (planes always scan every particle).
    /// Contacts and ContactNormals are recorded only when the solver asks for it (last substep).
    /// <see cref="Supported"/> marks, after every Collide call, the particles pushed out along a normal within 60 degrees
    /// of "up" (against gravity); the solver makes them heavier in the next constraint pass (SolverSettings.ContactMassScale).
    /// Allocation free after warm up. Layer masks are not applied (every shape collides with every particle).
    /// </summary>
    public sealed class CollisionSolverCore
    {
        public const int HashThreshold = 200000;

        private SpatialHash _hash;
        private bool _useHash;
        private float _queryExpand;
        private int[] _stamps = new int[64];
        private int _stamp;
        private readonly List<int> _candidates = new List<int>(256);
        private Bounds3[] _shapeBounds = new Bounds3[16];

        public bool UsedHashLastStep => _useHash;

        /// <summary>Per particle: 1 when the last Collide call pushed it out along a supporting normal (see class notes).</summary>
        public byte[] Supported = new byte[64];

        /// <summary>Clears <see cref="Supported"/> for the first n particles (the solver does this when the particle set changes).</summary>
        public void ClearSupport(int n)
        {
            if (Supported.Length < n) Supported = new byte[Math.Max(n, Supported.Length * 2)];
            Array.Clear(Supported, 0, n);
        }

        /// <summary>Decides the broad phase for this step and builds the particle hash when needed.</summary>
        public void BeginStep(SoftBodyState state, SolverSettings settings, CollisionShape[] shapes, int shapeCount, float dt)
        {
            int n = state.ParticleCount;
            _useHash = shapeCount > 0 && (long)shapeCount * n > HashThreshold;
            if (_shapeBounds.Length < shapeCount) _shapeBounds = new Bounds3[Math.Max(shapeCount, _shapeBounds.Length * 2)];
            if (!_useHash) return;
            float cell = MathF.Max(2f * state.ParticleRadius, state.ParticleSpacing * 2f);
            if (_hash == null || MathF.Abs(_hash.CellSize - cell) > cell * 0.25f) _hash = new SpatialHash(cell, Math.Max(1024, n));
            _hash.BuildPoints(state.Positions, n);
            if (_stamps.Length < state.Positions.Length) _stamps = new int[state.Positions.Length];
            // Particles move during the step; the query box grows by the largest possible travel.
            _queryExpand = state.ParticleRadius + settings.CollisionMargin + settings.MaxVelocity * dt + state.ParticleSpacing;
        }

        /// <summary>One substep of collision response. h is the substep length; record fills state.Contacts and ContactNormals.</summary>
        public void Collide(SoftBodyState state, SolverSettings settings, CollisionShape[] shapes, int shapeCount, float h, bool record)
        {
            if (shapeCount <= 0) return;
            int n = state.ParticleCount;
            ClearSupport(n);
            Vec3 up = settings.Gravity.LengthSq > 0f ? -settings.Gravity.Normalized : Vec3.Zero;
            byte[] supported = Supported;
            float contactRadius = state.ParticleRadius + settings.CollisionMargin;
            float materialFriction = MathF.Max(0f, state.Material.Friction);
            Vec3[] pos = state.Positions;
            Vec3[] prev = state.PrevPositions;
            float[] invMass = state.InvMass;

            for (int s = 0; s < shapeCount; s++)
            {
                Bounds3 b = shapes[s].GetBounds();
                b.Expand(contactRadius);
                _shapeBounds[s] = b;
            }

            if (_useHash)
            {
                for (int s = 0; s < shapeCount; s++)
                {
                    ref CollisionShape shape = ref shapes[s];
                    float mu = MathF.Sqrt(MathF.Max(0f, shape.Friction * materialFriction)) * settings.FrictionMultiplier;
                    if (shape.Type == CollisionShapeType.Plane)
                    {
                        for (int i = 0; i < n; i++)
                        {
                            if (invMass[i] <= 0f) continue;
                            Respond(state, in shape, s, i, contactRadius, mu, h, record, pos, prev, supported, up);
                        }
                        continue;
                    }
                    Bounds3 q = _shapeBounds[s];
                    q.Expand(_queryExpand);
                    _candidates.Clear();
                    _stamp++;
                    _hash.QueryBoxUnique(q.Min, q.Max, _candidates, _stamps, _stamp);
                    for (int k = 0; k < _candidates.Count; k++)
                    {
                        int i = _candidates[k];
                        if (invMass[i] <= 0f || !_shapeBounds[s].Contains(pos[i])) continue;
                        Respond(state, in shape, s, i, contactRadius, mu, h, record, pos, prev, supported, up);
                    }
                }
                return;
            }

            for (int i = 0; i < n; i++)
            {
                if (invMass[i] <= 0f) continue;
                for (int s = 0; s < shapeCount; s++)
                {
                    if (!_shapeBounds[s].Contains(pos[i])) continue;
                    ref CollisionShape shape = ref shapes[s];
                    float mu = MathF.Sqrt(MathF.Max(0f, shape.Friction * materialFriction)) * settings.FrictionMultiplier;
                    Respond(state, in shape, s, i, contactRadius, mu, h, record, pos, prev, supported, up);
                }
            }
        }

        private static void Respond(SoftBodyState state, in CollisionShape shape, int shapeIndex, int i, float contactRadius, float mu, float h, bool record, Vec3[] pos, Vec3[] prev, byte[] supported, Vec3 up)
        {
            Vec3 p = pos[i];
            if (!ShapeQueries.Penetrates(in shape, p, contactRadius, out Vec3 normal, out float depth)) return;
            if (Vec3.Dot(normal, up) > 0.5f) supported[i] = 1;
            p += normal * depth;
            if (mu > 0f)
            {
                Vec3 disp = (p - prev[i]) - shape.VelocityAt(p) * h;
                Vec3 tangential = disp - normal * Vec3.Dot(disp, normal);
                float tLen = tangential.Length;
                if (tLen > 1e-12f)
                {
                    float limit = mu * depth;
                    if (tLen <= limit) p -= tangential;
                    else p -= tangential * (limit / tLen);
                }
            }
            pos[i] = p;
            if (!record) return;
            state.ContactNormals[i] = normal;
            state.Contacts.Add(new ContactRecord
            {
                Particle = i,
                ShapeIndex = shapeIndex,
                ShapeId = shape.Id,
                Normal = normal,
                Depth = depth,
                Point = p - normal * contactRadius
            });
        }
    }
}

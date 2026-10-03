using System;
using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// Where blood that left a bleeding surface (<see cref="BloodFilm.Drips"/>) has landed: round stains on other
    /// surfaces (a drape, an organ under the wound, an instrument tray), each holding the blood that landed on it.
    /// A landing close to a stain of the same surface and kind joins it (the stain grows and its centre moves towards
    /// the landing, weighted by amount); otherwise it starts a new stain. A stain's area is its amount times the area one
    /// unit of blood covers on that kind of surface: a film on a smooth surface (an organ) or soaked into cloth, where
    /// it also wicks out over <see cref="WickTime"/> (from half its area to all of it) and dries over
    /// <see cref="DryTime"/> after the last blood reached it (fresh red to dark brown).
    ///
    /// Amounts are in the units of <see cref="BloodFilm"/> (about a millimetre of film on one particle's share of the
    /// surface). Positions in any one frame (the caller's).
    /// </summary>
    public sealed class BloodStainField
    {
        public enum Kind : byte
        {
            /// <summary>A film on a smooth surface (serosa, organ capsule, steel): a glossy pool.</summary>
            Film = 0,
            /// <summary>Soaked into cloth (a drape, a swab): matte, wicks out, dries dark.</summary>
            Cloth = 1
        }

        public struct Stain
        {
            public Vec3 Centre;
            /// <summary>Unit normal of the surface it lies on (the first landing's).</summary>
            public Vec3 Normal;
            /// <summary>The surface it lies on (the caller's id, for example a collider's instance id).</summary>
            public int Surface;
            public Kind Kind;
            /// <summary>Blood in it (units).</summary>
            public float Amount;
            /// <summary>Radius now (same length unit as the positions).</summary>
            public float Radius;
            /// <summary>Seconds since it started.</summary>
            public float Age;
            /// <summary>Seconds since blood last landed on it.</summary>
            public float SinceLast;
            /// <summary>A number fixed at its start (for the drawing: which splat, which turn).</summary>
            public int Seed;

            /// <summary>1 while fresh, falling to 0 as it dries (exp(-SinceLast / dryTime)).</summary>
            public float Wetness(float dryTime) => dryTime > 0f ? MathF.Exp(-SinceLast / dryTime) : 0f;
        }

        /// <summary>Area (squared length unit) one unit of blood covers as a film on a smooth surface.</summary>
        public float FilmArea = 4.5e-5f;
        /// <summary>Area one unit of blood covers soaked into cloth (when it has wicked out fully).</summary>
        public float ClothArea = 9e-5f;
        /// <summary>A landing within this distance of a stain's edge (same surface and kind) joins it.</summary>
        public float JoinDistance = 0.004f;
        public float MinRadius = 0.0012f;
        public float MaxRadius = 0.03f;
        /// <summary>Seconds over which a cloth stain wicks out from half its area to all of it.</summary>
        public float WickTime = 15f;
        /// <summary>Seconds over which a stain dries after the last blood reached it (for the drawing).</summary>
        public float DryTime = 60f;
        /// <summary>Most stains kept; past it a landing joins the nearest stain of its surface, or replaces the smallest.</summary>
        public int MaxStains = 128;

        public IReadOnlyList<Stain> Stains => _stains;
        public int Count => _stains.Count;
        /// <summary>Changes whenever a stain starts, grows or is replaced (not when they only age).</summary>
        public int Version { get; private set; }
        /// <summary>Blood that landed so far.</summary>
        public double Landed { get; private set; }
        /// <summary>Blood of stains that a new one replaced (MaxStains reached, no stain of its surface).</summary>
        public double Lost { get; private set; }

        private readonly List<Stain> _stains = new List<Stain>();
        private int _seed = 12345;

        public void Clear()
        {
            _stains.Clear();
            Landed = 0;
            Lost = 0;
            Version++;
        }

        /// <summary>
        /// Blood landing at point (on a surface with unit normal normal, id surface, of the given kind): joins a stain or
        /// starts one. Returns the stain's index.
        /// </summary>
        public int Land(Vec3 point, Vec3 normal, int surface, Kind kind, float amount)
        {
            if (!(amount > 0f)) return -1;
            Landed += amount;
            Version++;
            int best = -1;
            float bestGap = float.MaxValue;
            for (int i = 0; i < _stains.Count; i++)
            {
                Stain s = _stains[i];
                if (s.Surface != surface || s.Kind != kind) continue;
                float gap = Vec3.Distance(point, s.Centre) - s.Radius;
                if (gap < bestGap) { bestGap = gap; best = i; }
            }
            bool full = _stains.Count >= Math.Max(1, MaxStains);
            if (best >= 0 && (bestGap <= JoinDistance || full))
            {
                Stain s = _stains[best];
                float total = s.Amount + amount;
                s.Centre = (s.Centre * s.Amount + point * amount) * (1f / total);
                s.Amount = total;
                s.SinceLast = 0f;
                s.Radius = RadiusOf(s);
                _stains[best] = s;
                return best;
            }
            _seed = _seed * 1103515245 + 12345;
            var n = new Stain
            {
                Centre = point,
                Normal = normal.LengthSq > 1e-12f ? normal.Normalized : new Vec3(0f, 1f, 0f),
                Surface = surface,
                Kind = kind,
                Amount = amount,
                Seed = (_seed >> 8) & 0x7fffffff
            };
            n.Radius = RadiusOf(n);
            if (!full)
            {
                _stains.Add(n);
                return _stains.Count - 1;
            }
            int smallest = 0;
            for (int i = 1; i < _stains.Count; i++) if (_stains[i].Amount < _stains[smallest].Amount) smallest = i;
            Lost += _stains[smallest].Amount;
            _stains[smallest] = n;
            return smallest;
        }

        /// <summary>Ages every stain by dt seconds (cloth wicks out; everything dries).</summary>
        public void Step(float dt)
        {
            if (!(dt > 0f)) return;
            for (int i = 0; i < _stains.Count; i++)
            {
                Stain s = _stains[i];
                s.Age += dt;
                s.SinceLast += dt;
                if (s.Kind == Kind.Cloth) s.Radius = RadiusOf(s);
                _stains[i] = s;
            }
        }

        /// <summary>The radius a stain has now: from its area (amount times the kind's area per unit), clamped.</summary>
        public float RadiusOf(Stain s)
        {
            float area = s.Amount * (s.Kind == Kind.Cloth ? ClothArea * (1f - 0.5f * MathF.Exp(-s.Age / Math.Max(1e-3f, WickTime))) : FilmArea);
            float r = MathF.Sqrt(Math.Max(0f, area) / MathF.PI);
            return Math.Min(MaxRadius, Math.Max(MinRadius, r));
        }

        /// <summary>Total blood in the stains (Landed minus Lost: stains only gather blood).</summary>
        public double Total()
        {
            double t = 0;
            foreach (Stain s in _stains) t += s.Amount;
            return t;
        }
    }
}

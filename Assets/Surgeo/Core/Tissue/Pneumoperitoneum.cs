using System;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// The shape change of the abdominal wall when the abdomen is filled with gas (pneumoperitoneum, 12 to 15 mmHg of
    /// CO2 for laparoscopy): the anterior wall rises as a dome over the abdomen, most at its middle, and the flanks bulge
    /// a little to the sides. A displacement field in the catalog frame (X = patient's left, Y = up (cranial),
    /// Z = posterior, metres), applied to the parts of the abdominal wall (skin, muscles, the vessels in the wall); the
    /// organs stay where they lie, so the gas space opens between them and the wall.
    ///
    /// Shape: a superellipse region in X and Y (centre, half width, half heights up and down, exponent) with the profile
    /// (1 - r^2)^2 (1 at the centre, 0 with a level slope at the edge), times a front weight that is 1 in front of
    /// FrontZ and 0 behind BackZ (the back of the flank does not move), times a depth weight that is 1 up to WallDepth
    /// under the skin and 0 from WallDepth + WallFade (deep parts, which lie behind the wall, do not move).
    /// The displacement is -Lift along Z (forward) and Bulge times the side (-1 right, +1 left) along X.
    /// Typical: the wall at the umbilicus rises 3 to 5 cm (Lift 0.04).
    /// </summary>
    public sealed class Pneumoperitoneum
    {
        public float CentreX, CentreY = 0.95f;
        public float HalfWidth = 0.14f, HalfUp = 0.15f, HalfDown = 0.15f;
        public float Exponent = 2.5f;
        public float Lift = 0.04f, Bulge = 0.012f;
        public float FrontZ = -0.19f, BackZ = -0.10f;
        public float WallDepth = 0.03f, WallFade = 0.02f;

        /// <summary>0 to 1 over the region in X and Y.</summary>
        public float Profile(float x, float y)
        {
            float u = Math.Abs((x - CentreX) / Math.Max(1e-6f, HalfWidth));
            float dy = y - CentreY;
            float w = Math.Abs(dy / Math.Max(1e-6f, dy >= 0f ? HalfUp : HalfDown));
            float p = Math.Max(1f, Exponent);
            float r = (float)Math.Pow(Math.Pow(u, p) + Math.Pow(w, p), 1.0 / p);
            if (r >= 1f) return 0f;
            float t = 1f - r * r;
            return t * t;
        }

        /// <summary>1 in front of FrontZ, 0 behind BackZ, smooth between.</summary>
        public float Front(float z)
        {
            if (BackZ <= FrontZ) return z <= FrontZ ? 1f : 0f;
            float t = (BackZ - z) / (BackZ - FrontZ);
            t = Math.Max(0f, Math.Min(1f, t));
            return t * t * (3f - 2f * t);
        }

        /// <summary>1 up to WallDepth under the skin, 0 from WallDepth + WallFade, smooth between.</summary>
        public float DepthWeight(float depth)
        {
            if (depth <= WallDepth) return 1f;
            if (WallFade <= 0f || depth >= WallDepth + WallFade) return 0f;
            float t = 1f - (depth - WallDepth) / WallFade;
            return t * t * (3f - 2f * t);
        }

        /// <summary>The displacement of a point of the wall at full insufflation; depth is its distance under the skin.</summary>
        public Vec3 Displacement(Vec3 p, float depth)
        {
            float f = Profile(p.x, p.y) * Front(p.z) * DepthWeight(depth);
            if (f <= 0f) return Vec3.Zero;
            float side = Math.Max(-1f, Math.Min(1f, (p.x - CentreX) / Math.Max(1e-6f, HalfWidth)));
            return new Vec3(Bulge * side * f, 0f, -Lift * f);
        }
    }
}

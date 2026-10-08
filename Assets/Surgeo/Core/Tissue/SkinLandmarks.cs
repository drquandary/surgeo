using System;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// Landmarks on the front of the body surface in the catalog frame (X = patient's left, Y = up, Z = posterior): a
    /// height field of the front (smallest Z per grid cell in X and Y) and the umbilicus as the deepest dent of the
    /// front near the midline.
    /// </summary>
    public sealed class FrontHeight
    {
        public readonly float X0, Y0, Step;
        public readonly int Nx, Ny;
        /// <summary>Front Z per cell (NaN where no triangle covers the cell centre).</summary>
        public readonly float[] Z;

        public FrontHeight(float x0, float y0, float step, int nx, int ny)
        {
            X0 = x0; Y0 = y0; Step = step; Nx = nx; Ny = ny;
            Z = new float[nx * ny];
            for (int i = 0; i < Z.Length; i++) Z[i] = float.NaN;
        }

        public float this[int i, int j] => Z[i * Ny + j];

        /// <summary>The front of the mesh over the grid (cell centres at X0 + i Step, Y0 + j Step).</summary>
        public static FrontHeight Of(Vec3[] positions, int[] triangles, float x0, float y0, float step, int nx, int ny)
        {
            var h = new FrontHeight(x0, y0, step, nx, ny);
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                Vec3 a = positions[triangles[t]], b = positions[triangles[t + 1]], c = positions[triangles[t + 2]];
                float minx = Math.Min(a.x, Math.Min(b.x, c.x)), maxx = Math.Max(a.x, Math.Max(b.x, c.x));
                float miny = Math.Min(a.y, Math.Min(b.y, c.y)), maxy = Math.Max(a.y, Math.Max(b.y, c.y));
                int i0 = Math.Max(0, (int)Math.Ceiling((minx - x0) / step)), i1 = Math.Min(nx - 1, (int)Math.Floor((maxx - x0) / step));
                int j0 = Math.Max(0, (int)Math.Ceiling((miny - y0) / step)), j1 = Math.Min(ny - 1, (int)Math.Floor((maxy - y0) / step));
                if (i1 < i0 || j1 < j0) continue;
                float d = (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y);
                if (Math.Abs(d) < 1e-14f) continue;
                for (int i = i0; i <= i1; i++)
                    for (int j = j0; j <= j1; j++)
                    {
                        float px = x0 + i * step, py = y0 + j * step;
                        float w0 = ((b.y - c.y) * (px - c.x) + (c.x - b.x) * (py - c.y)) / d;
                        float w1 = ((c.y - a.y) * (px - c.x) + (a.x - c.x) * (py - c.y)) / d;
                        float w2 = 1f - w0 - w1;
                        if (w0 < 0f || w1 < 0f || w2 < 0f) continue;
                        float z = w0 * a.z + w1 * b.z + w2 * c.z;
                        int k = i * ny + j;
                        if (float.IsNaN(h.Z[k]) || z < h.Z[k]) h.Z[k] = z;
                    }
            }
            return h;
        }

        /// <summary>The front Z at (x, y) (bilinear between cells; NaN outside or where uncovered).</summary>
        public float At(float x, float y)
        {
            float fx = (x - X0) / Step, fy = (y - Y0) / Step;
            int i = (int)Math.Floor(fx), j = (int)Math.Floor(fy);
            if (i < 0 || j < 0 || i + 1 >= Nx || j + 1 >= Ny) return float.NaN;
            float tx = fx - i, ty = fy - j;
            float a = this[i, j], b = this[i + 1, j], c = this[i, j + 1], d = this[i + 1, j + 1];
            if (float.IsNaN(a) || float.IsNaN(b) || float.IsNaN(c) || float.IsNaN(d)) return float.NaN;
            return (a * (1 - tx) + b * tx) * (1 - ty) + (c * (1 - tx) + d * tx) * ty;
        }

        /// <summary>
        /// The deepest dent of the front within the window (x and y ranges): the cell whose front lies furthest behind
        /// the mean front on a ring of the given radius round it (the umbilicus on the abdomen). Returns the point on the
        /// surface and the dent depth (m); dent is negative when nothing was found.
        /// </summary>
        public Vec3 Dent(float xMin, float xMax, float yMin, float yMax, float ringRadius, out float dent)
        {
            dent = -1f;
            var best = new Vec3(float.NaN, float.NaN, float.NaN);
            int ring = 16;
            for (int i = 0; i < Nx; i++)
                for (int j = 0; j < Ny; j++)
                {
                    float x = X0 + i * Step, y = Y0 + j * Step;
                    float z = this[i, j];
                    if (x < xMin || x > xMax || y < yMin || y > yMax || float.IsNaN(z)) continue;
                    float sum = 0f;
                    int n = 0;
                    for (int a = 0; a < ring; a++)
                    {
                        double ang = a * 2.0 * Math.PI / ring;
                        int ii = i + (int)Math.Round(Math.Cos(ang) * ringRadius / Step), jj = j + (int)Math.Round(Math.Sin(ang) * ringRadius / Step);
                        if (ii < 0 || jj < 0 || ii >= Nx || jj >= Ny || float.IsNaN(this[ii, jj])) continue;
                        sum += this[ii, jj];
                        n++;
                    }
                    if (n < ring * 3 / 4) continue;
                    float d = z - sum / n;
                    if (d > dent) { dent = d; best = new Vec3(x, y, z); }
                }
            return best;
        }
    }

    /// <summary>
    /// Organs that slide when the table tilts (head down and the patient's left side down: the small bowel falls out of
    /// the right lower quadrant and the pelvis towards the left upper abdomen). A displacement field in the catalog
    /// frame: Distance along Direction, full in the right lower region and fading out to the left (X from RightFull to
    /// RightNone) and upwards (Y from LowFull to LowNone).
    /// </summary>
    public sealed class OrganSlide
    {
        public Vec3 Direction = new Vec3(0.75f, 0.6f, 0.1f).Normalized;
        public float Distance = 0.05f;
        public float RightFull = -0.02f, RightNone = 0.06f;
        public float LowFull = 0.90f, LowNone = 1.0f;

        static float Fade(float full, float none, float x)
        {
            if (none == full) return x <= full ? 1f : 0f;
            float t = (x - none) / (full - none);
            t = Math.Max(0f, Math.Min(1f, t));
            return t * t * (3f - 2f * t);
        }

        /// <summary>A place the slide leaves (the bowel held at the ileocaecal junction): none of it within AnchorNone, all of it from AnchorFull on (no anchor when AnchorFull is 0).</summary>
        public Vec3 Anchor;
        public float AnchorNone, AnchorFull;

        public float Weight(Vec3 p)
        {
            float w = Fade(RightFull, RightNone, p.x) * Fade(LowFull, LowNone, p.y);
            if (AnchorFull > AnchorNone) w *= Fade(AnchorFull, AnchorNone, (p - Anchor).Length);
            return w;
        }

        public Vec3 Shift(Vec3 p) => Direction * (Distance * Weight(p));
    }
}

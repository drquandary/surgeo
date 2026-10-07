using System;
using System.Collections.Generic;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// The best rigid move (turn and shift) that takes the rest positions of a set of particles to where they are now:
    /// the centroids give the shift, and the turn is the rotation part of A = sum (x - c)(r - c0)^T, found by the
    /// iteration of Mueller et al. ("A robust method to extract the rotational part of deformations", 2016), started
    /// from the last turn. Unlike the inverse transpose averaging (<see cref="Mat3.PolarRotation"/>) it works when A is
    /// singular, as it is for a flat sheet, and it never flips. Used to move held places with a body (a gall bladder
    /// carried off its bed keeps its shape where it is carried).
    /// </summary>
    public static class RigidFit
    {
        /// <summary>
        /// Fits the particles' rest positions to their positions. <paramref name="turn"/> is the start (the last fit; identity
        /// the first time) and the result. False when fewer than three particles are given.
        /// </summary>
        public static bool Fit(Vec3[] positions, Vec3[] rest, IEnumerable<int> particles, int count, ref Quat turn, out Vec3 centre, out Vec3 restCentre, int iterations = 12)
        {
            centre = Vec3.Zero;
            restCentre = Vec3.Zero;
            if (positions == null || rest == null || particles == null) return false;
            double cx = 0, cy = 0, cz = 0, rx = 0, ry = 0, rz = 0;
            int m = 0;
            foreach (int p in particles)
            {
                if (p < 0 || p >= count) continue;
                Vec3 x = positions[p], r = rest[p];
                cx += x.x; cy += x.y; cz += x.z; rx += r.x; ry += r.y; rz += r.z;
                m++;
            }
            if (m < 3) return false;
            cx /= m; cy /= m; cz /= m; rx /= m; ry /= m; rz /= m;
            var a = new double[9]; // row major
            foreach (int p in particles)
            {
                if (p < 0 || p >= count) continue;
                Vec3 x = positions[p], r = rest[p];
                double px = x.x - cx, py = x.y - cy, pz = x.z - cz, qx = r.x - rx, qy = r.y - ry, qz = r.z - rz;
                a[0] += px * qx; a[1] += px * qy; a[2] += px * qz;
                a[3] += py * qx; a[4] += py * qy; a[5] += py * qz;
                a[6] += pz * qx; a[7] += pz * qy; a[8] += pz * qz;
            }
            turn = Rotation(a, turn, iterations);
            centre = new Vec3((float)cx, (float)cy, (float)cz);
            restCentre = new Vec3((float)rx, (float)ry, (float)rz);
            return true;
        }

        /// <summary>Where a rest position goes under the fit.</summary>
        public static Vec3 Place(Vec3 rest, Quat turn, Vec3 centre, Vec3 restCentre) => centre + turn.Rotate(rest - restCentre);

        /// <summary>The rotation part of a 3x3 matrix (row major), from the start rotation q.</summary>
        public static Quat Rotation(double[] a, Quat q, int iterations)
        {
            double w = q.w, x = q.x, y = q.y, z = q.z;
            double n = Math.Sqrt(w * w + x * x + y * y + z * z);
            if (n < 1e-12 || double.IsNaN(n)) { w = 1; x = y = z = 0; } else { w /= n; x /= n; y /= n; z /= n; }
            for (int it = 0; it < iterations; it++)
            {
                // Columns of R(q).
                double r00 = 1 - 2 * (y * y + z * z), r01 = 2 * (x * y - w * z), r02 = 2 * (x * z + w * y);
                double r10 = 2 * (x * y + w * z), r11 = 1 - 2 * (x * x + z * z), r12 = 2 * (y * z - w * x);
                double r20 = 2 * (x * z - w * y), r21 = 2 * (y * z + w * x), r22 = 1 - 2 * (x * x + y * y);
                // omega = sum_i R.col(i) x A.col(i) / (|sum_i R.col(i) . A.col(i)| + eps)
                double ox = 0, oy = 0, oz = 0, dot = 0;
                Accumulate(r00, r10, r20, a[0], a[3], a[6], ref ox, ref oy, ref oz, ref dot);
                Accumulate(r01, r11, r21, a[1], a[4], a[7], ref ox, ref oy, ref oz, ref dot);
                Accumulate(r02, r12, r22, a[2], a[5], a[8], ref ox, ref oy, ref oz, ref dot);
                double scale = 1.0 / (Math.Abs(dot) + 1e-30);
                ox *= scale; oy *= scale; oz *= scale;
                double angle = Math.Sqrt(ox * ox + oy * oy + oz * oz);
                if (angle < 1e-9 || double.IsNaN(angle)) break;
                double h = 0.5 * angle, s = Math.Sin(h) / angle;
                double dw = Math.Cos(h), dx = ox * s, dy = oy * s, dz = oz * s;
                // q = dq * q
                double nw = dw * w - dx * x - dy * y - dz * z;
                double nx = dw * x + dx * w + dy * z - dz * y;
                double ny = dw * y - dx * z + dy * w + dz * x;
                double nz = dw * z + dx * y - dy * x + dz * w;
                n = Math.Sqrt(nw * nw + nx * nx + ny * ny + nz * nz);
                w = nw / n; x = nx / n; y = ny / n; z = nz / n;
            }
            return new Quat((float)x, (float)y, (float)z, (float)w);
        }

        private static void Accumulate(double rx, double ry, double rz, double ax, double ay, double az, ref double ox, ref double oy, ref double oz, ref double dot)
        {
            ox += ry * az - rz * ay;
            oy += rz * ax - rx * az;
            oz += rx * ay - ry * ax;
            dot += rx * ax + ry * ay + rz * az;
        }
    }
}

using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// The gall bladder and its duct as one hollow organ for a cholecystectomy: a single centre line from where the
    /// cystic duct joins the common hepatic duct (Junction: the open, held end of the tube) along the cystic duct to the
    /// gall bladder's neck, then along the gall bladder to its fundus (the closed end). The cystic duct of an anatomy
    /// model is often short or missing, so it is laid as a gentle curve from the junction to the neck (bowed by Bow
    /// metres towards BowDirection), of DuctRadius, widening over NeckLength into the gall bladder's own radii.
    /// <see cref="HollowOrganMesh.Sweep"/> then makes the wall surface along the line.
    /// </summary>
    public static class BiliaryTree
    {
        public sealed class Line
        {
            public Vec3[] Points;
            public float[] Radii;
            /// <summary>Index of the first point of the gall bladder (the neck) in Points.</summary>
            public int Neck;
            /// <summary>Length (m) of the duct part, junction to neck.</summary>
            public float DuctLength;
        }

        /// <summary>
        /// The combined line. gallbladder: the gall bladder's centre line from its neck to its fundus with the radius at
        /// each point (<see cref="HollowOrganMesh.Centreline"/>); junction: the point on the common hepatic duct.
        /// </summary>
        public static Line Build(Vec3 junction, IList<Vec3> gallbladder, IList<float> radii, float ductRadius, float neckLength, Vec3 bowDirection, float bow, float step)
        {
            if (gallbladder == null || gallbladder.Count < 2 || radii == null || radii.Count != gallbladder.Count) throw new ArgumentException("The gall bladder line needs two points and a radius at each.");
            step = Math.Max(1e-4f, step);
            Vec3 neck = gallbladder[0];
            float ductLength = Vec3.Distance(junction, neck);
            Vec3 dir = ductLength > 1e-6f ? (neck - junction) * (1f / ductLength) : new Vec3(1f, 0f, 0f);
            Vec3 bowN = bowDirection - dir * Vec3.Dot(bowDirection, dir);
            bowN = bowN.LengthSq > 1e-12f ? bowN.Normalized : new Vec3(0f, 0f, 0f);
            // The duct: a quadratic curve from the junction to the neck, its middle bowed out; it ends heading into the
            // gall bladder's own direction there.
            Vec3 gbDir = (gallbladder[1] - gallbladder[0]).Normalized;
            Vec3 control = (junction + neck) * 0.5f + bowN * bow - gbDir * (ductLength * 0.2f);
            var pts = new List<Vec3>();
            var rad = new List<float>();
            int n = Math.Max(2, (int)Math.Ceiling(ductLength / step));
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / n;
                Vec3 a = junction + (control - junction) * t, b = control + (neck - control) * t;
                pts.Add(a + (b - a) * t);
                rad.Add(ductRadius);
            }
            int neckIndex = pts.Count;
            // The gall bladder, its first NeckLength widening from the duct's radius.
            float along = 0f;
            for (int i = 0; i < gallbladder.Count; i++)
            {
                if (i > 0) along += Vec3.Distance(gallbladder[i - 1], gallbladder[i]);
                float k = neckLength > 0f ? Math.Min(1f, along / neckLength) : 1f;
                k = k * k * (3f - 2f * k);
                pts.Add(gallbladder[i]);
                rad.Add(ductRadius + (radii[i] - ductRadius) * k);
            }
            float duct = 0f;
            for (int i = 1; i <= neckIndex && i < pts.Count; i++) duct += Vec3.Distance(pts[i - 1], pts[i]);
            return new Line { Points = pts.ToArray(), Radii = rad.ToArray(), Neck = neckIndex, DuctLength = duct };
        }

        /// <summary>The point at arc length share t (0 junction, 1 fundus) of a line.</summary>
        public static Vec3 At(IList<Vec3> points, float t)
        {
            if (points.Count == 0) return default;
            var arc = new float[points.Count];
            for (int i = 1; i < points.Count; i++) arc[i] = arc[i - 1] + Vec3.Distance(points[i - 1], points[i]);
            float d = Math.Max(0f, Math.Min(1f, t)) * arc[points.Count - 1];
            for (int i = 1; i < points.Count; i++)
            {
                if (arc[i] < d) continue;
                float span = Math.Max(1e-9f, arc[i] - arc[i - 1]);
                return points[i - 1] + (points[i] - points[i - 1]) * ((d - arc[i - 1]) / span);
            }
            return points[points.Count - 1];
        }

        /// <summary>Arc length share (0 to 1) of the point index along a line.</summary>
        public static float ShareOf(IList<Vec3> points, int index)
        {
            float total = 0f, upTo = 0f;
            for (int i = 1; i < points.Count; i++)
            {
                float d = Vec3.Distance(points[i - 1], points[i]);
                total += d;
                if (i <= index) upTo += d;
            }
            return total > 0f ? upTo / total : 0f;
        }

        /// <summary>
        /// A small vessel (the cystic artery) from its origin to the organ it supplies: a gentle curve of even radius,
        /// bowed by bow metres towards bowDirection, sampled every step metres.
        /// </summary>
        public static Vec3[] Vessel(Vec3 origin, Vec3 end, Vec3 bowDirection, float bow, float step)
        {
            float length = Vec3.Distance(origin, end);
            Vec3 dir = length > 1e-6f ? (end - origin) * (1f / length) : new Vec3(1f, 0f, 0f);
            Vec3 bowN = bowDirection - dir * Vec3.Dot(bowDirection, dir);
            bowN = bowN.LengthSq > 1e-12f ? bowN.Normalized : new Vec3(0f, 0f, 0f);
            Vec3 control = (origin + end) * 0.5f + bowN * bow;
            int n = Math.Max(2, (int)Math.Ceiling(length / Math.Max(1e-4f, step)));
            var pts = new Vec3[n + 1];
            for (int i = 0; i <= n; i++)
            {
                float t = (float)i / n;
                Vec3 a = origin + (control - origin) * t, b = control + (end - control) * t;
                pts[i] = a + (b - a) * t;
            }
            return pts;
        }
    }
}

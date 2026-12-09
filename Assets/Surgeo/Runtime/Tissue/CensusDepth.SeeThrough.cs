using System;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// For the see-through check (-surgeo-selfcheck-holes 1, DissectWorld.SeeThrough.cs): a raw request to the census pass. The pass already
    /// reads, for every point it is given, the depth buffer's value at the point's pixel (CensusDepth.compute: words [n, 2n) of each source's
    /// region, "the raw depth at the centre pixel"). A point placed on the ray of a screen sample therefore reads back the depth of what the
    /// scope shows along that ray. No shader or pass change: the same compute, the same read back, the same one-request-at-a-time slot.
    /// </summary>
    public static partial class CensusDepth
    {
        /// <summary>
        /// Asks the pass to read the depth at these world points' pixels at its next frame; done(results, count) on the main thread when read
        /// back (the layout of CensusDepth.compute: 12 count words). False when the census is off, a request is in flight, or there are no points.
        /// </summary>
        public static bool RequestRaw(Camera cam, float maskDiameter, Vector3[] pts, int n, Action<uint[], int> done, Action fail = null)
        {
            if (!On || cam == null || Busy || pts == null) return false;
            n = Mathf.Min(n, Mathf.Min(pts.Length, PointCap));
            if (n <= 0) return false;
            EnsurePass?.Invoke(cam);
            if (Points.Length < PointCap) Points = new Vector4[PointCap];
            s_Owners.Clear();
            for (int i = 0; i < n; i++) Points[i] = new Vector4(pts[i].x, pts[i].y, pts[i].z, 1f);
            Count = n; Camera = cam; MaskDiameter = maskDiameter; RequestFrame = Time.frameCount;
            s_Fail = fail;
            s_Done = done;
            s_InFlight = true; Pending = true;
            return true;
        }

        /// <summary>The raw depth (reversed Z) read at point i's pixel by the source the self-test picked; NaN when that source did not run.</summary>
        public static float RawDepth(uint[] res, int count, int i)
        {
            if (Source < 0 || Source >= SourceOk.Length || !SourceOk[Source] || i < 0 || i >= count) return float.NaN;
            return BitConverter.Int32BitsToSingle((int)res[Source * 6 * count + count + i]);
        }

        /// <summary>Point i's pixel x as projected by the pass, in the picked source's words (negative: behind the camera, off the viewport, or not read).</summary>
        public static float RawPixelX(uint[] res, int count, int i)
        {
            if (i < 0 || i >= count || Source < 0 || Source >= SourceOk.Length) return -1f;
            float px = BitConverter.Int32BitsToSingle((int)res[Source * 6 * count + 3 * count + i]);
            return px >= 0f ? px : -1f;      // NaN (the marker of a dispatch that did not run) reads as not projected
        }

        /// <summary>Linear eye depth (m, along the camera's forward axis) from a raw reversed-Z value read by the pass; +infinity for 0 (nothing drawn).</summary>
        public static float LinearEyeDepth(float z)
        {
            if (!(z > 0f)) return float.PositiveInfinity;
            float d = z + LinP22;
            return Mathf.Abs(d) < 1e-9f ? float.PositiveInfinity : LinP23 / d;
        }
    }
}

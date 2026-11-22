using UnityEngine;

namespace Surgeo.Runtime
{
    public sealed partial class DissectWorld : MonoBehaviour
    {
        /// <summary>
        /// The paper's level-set re-initialisation (ComputeDist.h redistance, :81-113; image_redist_3d_cs.glsl, :100-177; the gradient :36-98).
        /// phi0: +1 inside, -1 outside (the paper's convention), x fastest. Returns the signed distance in voxel units, positive inside, after
        /// the paper's iteration count (the largest image side) or 'iterations' if > 0, with dt 0.2, plus the central difference normal
        /// (outward, unit; zero where the gradient vanishes). Synchronous: dispatches, then reads back.
        /// </summary>
        static void PaperRedistance(ComputeShader cs, float[] phi0, int nx, int ny, int nz, int iterations, out float[] dist, out Vector3[] normal)
        {
            int count = nx * ny * nz;
            if (phi0 == null || phi0.Length != count) throw new System.ArgumentException("phi0 does not match the image size");
            int gx = (nx + 7) / 8, gy = (ny + 7) / 8, gz = (nz + 7) / 8;
            if (gx > 65535 || gy > 65535 || gz > 65535) throw new System.ArgumentException("image too large for one dispatch");
            int iter = iterations > 0 ? iterations : Mathf.Max(nx, Mathf.Max(ny, nz));
            int kIt = cs.FindKernel("PaperRedistance"), kNm = cs.FindKernel("PaperRedistNormal");
            var a = new ComputeBuffer(count, 4); var b = new ComputeBuffer(count, 4); var g = new ComputeBuffer(count, 16);
            try
            {
                a.SetData(phi0);
                cs.SetInts("_RdDims", nx, ny, nz, 0);
                for (int i = 0; i < iter; i++)
                {
                    cs.SetBuffer(kIt, "_RdIn", a); cs.SetBuffer(kIt, "_RdOut", b);
                    cs.Dispatch(kIt, gx, gy, gz);
                    var t = a; a = b; b = t;      // ping-pong
                }
                cs.SetBuffer(kNm, "_RdIn", a); cs.SetBuffer(kNm, "_RdGrad", g);
                cs.Dispatch(kNm, gx, gy, gz);
                dist = new float[count]; a.GetData(dist);
                var gr = new Vector4[count]; g.GetData(gr);
                normal = new Vector3[count];
                for (int i = 0; i < count; i++) normal[i] = new Vector3(-gr[i].x, -gr[i].y, -gr[i].z);      // the gradient of an inside positive field points in; outward is its negative
            }
            finally { a.Release(); b.Release(); g.Release(); }
        }
    }
}

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// -surgeo-static-dent 1: a static organ's splats dent under the instruments (SkinStatic in DissectSplat.compute). Each frame the capsules of every LapInstrument
    /// (its shaft, and the jaws / tip) go to the organs whose bounds they touch; a splat within a capsule's radius + 0.5 mm + a falloff of 8 mm of the axis is pushed
    /// radially out through a C1 map (dist' = R' + W h(dist / (R' + W)), h quadratic with h(0) = 0, h(1) = 1, h'(1) = (R' + W) / W, so the rim joins the untouched
    /// surface with no crease) and its normal turned by the map's Jacobian (n' ~ J^-T n, J = I + (dist'' - 1) r r^T). Only organs a capsule's box touches cost
    /// anything; an organ that stops being dented is skinned once more undented.
    /// DEVIATION D-G: the paper's static scene does not deform (its environment is the analytic box of xpbd_3d_compact_collision_ugrid_cs.glsl:269-280, and tissue that a tool
    /// touches is particles that the SDF/XPBD contact moves, :157, :210). Here a still organ is moved by its splats only: the surface, not a solid.
    /// </summary>
    public sealed partial class StaticSplatRenderer
    {
        static readonly bool s_Dent = SurgeoCommandLine.RawValue("-surgeo-static-dent") == "1";
        const int DentMax = 16;
        static readonly Vector3[] s_CapA = new Vector3[DentMax], s_CapB = new Vector3[DentMax];
        static readonly float[] s_CapR = new float[DentMax];
        static int s_CapN;
        static ComputeBuffer s_DentStat;
        static readonly StaticSplatRenderer[] s_DentOwner = new StaticSplatRenderer[256];
        static int s_DentNext;
        static readonly uint[] s_DentZero2 = new uint[2];
        static int s_DentReadAt = -100; static bool s_DentAny;

        readonly Vector4[] _dentA = new Vector4[DentMax], _dentB = new Vector4[DentMax];
        int _dentSlot = -1; bool _wasDented;

        static ComputeBuffer DentStatBuffer()
        {
            if (s_DentStat == null) { s_DentStat = new ComputeBuffer(512, 4); s_DentStat.SetData(new uint[512]); }
            return s_DentStat;
        }

        /// <summary>The instruments' capsules this frame (world space), once a frame.</summary>
        static void DentGather()
        {
            s_CapN = 0; s_DentAny = false;
            if (!s_Dent) return;
            foreach (LapInstrument li in LapInstrument.All)
                if (li != null && li.isActiveAndEnabled) s_CapN = li.DentCapsules(s_CapA, s_CapB, s_CapR, s_CapN);
        }

        /// <summary>The capsules that touch this organ, in its local space; their count (0: nothing to do, no cost).</summary>
        int DentPrepare()
        {
            if (!s_Dent || s_CapN == 0 || _dentSlot < 0) return 0;
            Bounds bw = _renderer.bounds;
            float scale = Mathf.Max(1e-6f, (transform.lossyScale.x + transform.lossyScale.y + transform.lossyScale.z) / 3f);
            int n = 0;
            for (int i = 0; i < s_CapN && n < DentMax; i++)
            {
                float rp = s_CapR[i] + 0.0005f, w = Mathf.Max(0.008f, rp), reach = rp + w;
                var cb = new Bounds(0.5f * (s_CapA[i] + s_CapB[i]), new Vector3(Mathf.Abs(s_CapA[i].x - s_CapB[i].x), Mathf.Abs(s_CapA[i].y - s_CapB[i].y), Mathf.Abs(s_CapA[i].z - s_CapB[i].z)) + Vector3.one * (2f * reach));
                if (!cb.Intersects(bw)) continue;
                Vector3 pa = transform.InverseTransformPoint(s_CapA[i]), pb = transform.InverseTransformPoint(s_CapB[i]);
                _dentA[n] = new Vector4(pa.x, pa.y, pa.z, rp / scale); _dentB[n] = new Vector4(pb.x, pb.y, pb.z, w / scale);
                n++;
            }
            return n;
        }

        /// <summary>The dispatch's parameters; true when this organ is dented this frame.</summary>
        bool DentParams(CommandBuffer cmd, int nd)
        {
            if (nd > 0)
            {
                cmd.SetComputeVectorArrayParam(_cs, "_DentA", _dentA); cmd.SetComputeVectorArrayParam(_cs, "_DentB", _dentB);
                cmd.SetBufferData(DentStatBuffer(), s_DentZero2, 0, 2 * _dentSlot, 2);
                s_DentAny = true;
            }
            cmd.SetComputeIntParam(_cs, "_DentCount", nd); cmd.SetComputeIntParam(_cs, "_DentSlot", Mathf.Max(0, _dentSlot));
            _wasDented = nd > 0;
            return nd > 0;
        }

        /// <summary>Once in a while, read back what the dents did and log it: per organ the splats moved and the deepest push (mm).</summary>
        static void DentReport()
        {
            if (!s_Dent || !s_DentAny || Time.frameCount - s_DentReadAt < 15) return;
            s_DentReadAt = Time.frameCount;
            AsyncGPUReadback.Request(DentStatBuffer(), req =>
            {
                if (req.hasError) return;
                var d = req.GetData<uint>();
                var sb = new System.Text.StringBuilder(); float most = 0f; int organs = 0;
                for (int s = 0; s < s_DentNext && s < 256; s++)
                {
                    uint moved = d[2 * s]; if (moved == 0 || s_DentOwner[s] == null) continue;
                    float sc = Mathf.Max(1e-6f, (s_DentOwner[s].transform.lossyScale.x + s_DentOwner[s].transform.lossyScale.y + s_DentOwner[s].transform.lossyScale.z) / 3f);
                    float mm = d[2 * s + 1] * 1e-6f * sc * 1e3f; most = Mathf.Max(most, mm); organs++;
                    sb.Append(sb.Length > 0 ? "; " : "").Append(s_DentOwner[s].name).Append(' ').Append(moved).Append(" splats, deepest ").Append(mm.ToString("0.0")).Append(" mm");
                }
                if (organs > 0) Debug.Log("[Surgeo] static-dent: max push " + most.ToString("0.0") + " mm; " + sb + ".");
            });
        }

        void DentRegister()
        {
            _cs.SetBuffer(_kStatic, "_DentStat", DentStatBuffer());      // always bound: the kernel declares it
            if (!s_Dent) return;
            if (s_DentNext < 256) { _dentSlot = s_DentNext++; s_DentOwner[_dentSlot] = this; }
        }
    }
}

using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// -surgeo-static-follow-mm R (default 0: off). A static SHEET follows the world organs it lies against.
    /// DEVIATION D-FW (not from the paper: the paper's tissue is all particles; here the sheets stay static, variants 3-4 of FAST_PILOT_LOG.md,
    /// while the bowel and the colon they hold are world organs that the tilt gravity, the gas gap and the dissection move). In final2 and the
    /// shadow runs the mesentery's pleated frill and the mesocolon's edges were left hanging where the atlas put them once the bowel had moved
    /// (chole step 16, adrenal steps 8-13). With the switch, once the world is built, each splat of a static organ that is a sheet
    /// (OrganGive.IsSheet, the auto-add shape test) is bound to the nearest world particle within R of its rest place (DissectWorld.NearestMoving:
    /// not the lining, not pinned), weight smoothstep(1 - d / R); SkinStatic (DissectSplat.compute) adds weight * (x - rest - drive) of that
    /// particle in the organ's frame: how far the particle went from where the tilt's blend puts it (the sheet's own blend already moves it with
    /// the tilt). Generic: by shape and distance, no names.
    /// </summary>
    public sealed partial class StaticSplatRenderer
    {
        static readonly float s_FollowM = Arg("-surgeo-static-follow-mm", 0f) / 1000f;
        static ComputeBuffer s_FollowDummyB, s_FollowDummyV;
        Vector3[] _followRest;          // the splats' rest places (local), kept only with the switch on, until they are bound
        ComputeBuffer _followBind;
        bool _followOn, _followDone;
        float _followMost;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct FollowB { public int P; public float W; }

        /// <summary>At the build: the kernel's follow buffers are always bound (dummies while off); with the switch on the rest places are kept for the binding.</summary>
        void FollowRegister(StaticSplat[] all)
        {
            if (s_FollowDummyB == null) { s_FollowDummyB = new ComputeBuffer(1, 8); s_FollowDummyB.SetData(new FollowB[] { new FollowB { P = -1 } }); }
            if (s_FollowDummyV == null) { s_FollowDummyV = new ComputeBuffer(1, 12); s_FollowDummyV.SetData(new Vector3[1]); }
            _cs.SetBuffer(_kStatic, "_FollowBind", s_FollowDummyB);
            _cs.SetBuffer(_kStatic, "_FollowX", s_FollowDummyV); _cs.SetBuffer(_kStatic, "_FollowRest", s_FollowDummyV); _cs.SetBuffer(_kStatic, "_FollowDrive", s_FollowDummyV);
            _cs.SetInt("_FollowOn", 0);
            if (s_FollowM <= 0f || Inward) { _followDone = true; return; }
            _followRest = new Vector3[all.Length];
            for (int i = 0; i < all.Length; i++) _followRest[i] = all[i].Rest;
        }

        /// <summary>Each frame: binds once the world is built (sheets only); true while this organ follows (it is skinned every frame then).</summary>
        bool FollowPrepare()
        {
            if (_followOn) return DissectWorld.Instance != null && DissectWorld.Instance.FollowReady;
            if (_followDone) return false;
            DissectWorld w = DissectWorld.Instance;
            if (w == null || !w.FollowReady) return false;
            _followDone = true;
            Mesh m = _filter.sharedMesh;
            if (m == null || !m.isReadable || _followRest == null) { _followRest = null; return false; }
            Vector3[] lv = m.vertices;
            var wv = new Vector3[lv.Length];
            for (int i = 0; i < lv.Length; i++) wv[i] = transform.TransformPoint(lv[i]);
            if (!OrganGive.IsSheet(m, wv, out string why)) { _followRest = null; return false; }
            var bind = new FollowB[_followRest.Length];
            int bound = 0;
            float sum = 0f;
            for (int i = 0; i < bind.Length; i++)
            {
                Vector3 p = transform.TransformPoint(_followRest[i]);
                int a = w.NearestMoving(p, s_FollowM, out float d);
                if (a < 0) { bind[i] = new FollowB { P = -1 }; continue; }
                float k = Mathf.Clamp01(1f - d / s_FollowM);
                bind[i] = new FollowB { P = a, W = k * k * (3f - 2f * k) };
                bound++; sum += d;
            }
            _followRest = null;
            if (bound == 0) { Debug.Log("[Surgeo] static-follow: '" + name + "' is a sheet (" + why + ") but no world particle lies within " + (s_FollowM * 1e3f).ToString("0") + " mm of it: it stays as it is."); return false; }
            _followBind = new ComputeBuffer(bind.Length, 8);
            _followBind.SetData(bind);
            _followOn = true;
            _followMost = 0.08f;      // the bounds' margin while following (m)
            Debug.Log("[Surgeo] static-follow: '" + name + "' (" + why + "): " + bound + " of " + bind.Length + " splats follow the world particle they lie against (within " +
                      (s_FollowM * 1e3f).ToString("0") + " mm, mean " + (sum / bound * 1e3f).ToString("0.0") + " mm).");
            return true;
        }

        void FollowParams(CommandBuffer cmd, bool on)
        {
            if (!on) { cmd.SetComputeIntParam(_cs, "_FollowOn", 0); return; }
            DissectWorld w = DissectWorld.Instance;
            cmd.SetComputeBufferParam(_cs, _kStatic, "_FollowBind", _followBind);
            cmd.SetComputeBufferParam(_cs, _kStatic, "_FollowX", w.FollowX);
            cmd.SetComputeBufferParam(_cs, _kStatic, "_FollowRest", w.FollowRest);
            cmd.SetComputeBufferParam(_cs, _kStatic, "_FollowDrive", w.FollowDrive);
            cmd.SetComputeMatrixParam(_cs, "_FollowW2L", transform.worldToLocalMatrix);
            cmd.SetComputeIntParam(_cs, "_FollowOn", 1);
        }

        void FollowRelease()
        {
            if (_cs != null && s_FollowDummyB != null) _cs.SetBuffer(_kStatic, "_FollowBind", s_FollowDummyB);      // the kernel never holds a released buffer
            _followBind?.Release(); _followBind = null; _followOn = false;
        }
    }
}

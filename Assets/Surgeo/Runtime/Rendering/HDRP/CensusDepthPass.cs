using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Census v2 (-surgeo-census-depth 1, see <see cref="CensusDepth"/>): a custom pass before post processing that, only for the camera a
    /// request names and only when one is pending (every 30 frames and at a step's end, never in between), projects the request's world
    /// points, reads the camera's depth buffer at their pixels in Resources/Surgeo/CensusDepth.compute and reads the 0/1 results back
    /// asynchronously (CommandBuffer.RequestAsyncReadback: nothing waits for the GPU).
    /// </summary>
    [System.Serializable]
    public sealed class CensusDepthPass : CustomPass
    {
        ComputeShader _cs;
        int _kernel;
        ComputeBuffer _points, _out;
        bool _logged;
        static uint[] s_Sentinel = new uint[0];

        protected override void Setup(ScriptableRenderContext renderContext, CommandBuffer cmd)
        {
            _cs = Resources.Load<ComputeShader>("Surgeo/CensusDepth");
            if (_cs != null) _kernel = _cs.FindKernel("CensusDepth");
        }

        protected override void Execute(CustomPassContext ctx)
        {
            if (!CensusDepth.Pending || ctx.hdCamera.camera != CensusDepth.Camera) return;
            if (_cs == null) { Debug.LogWarning("[Surgeo] census depth: the compute shader Resources/Surgeo/CensusDepth is missing."); CensusDepth.Drop(); return; }
            int n = CensusDepth.Count;
            if (_points == null || _points.count < CensusDepth.Points.Length) { _points?.Release(); _points = new ComputeBuffer(CensusDepth.Points.Length, 16); }
            if (_out == null || _out.count < 6 * CensusDepth.Points.Length) { _out?.Release(); _out = new ComputeBuffer(6 * CensusDepth.Points.Length, 4); }
            _points.SetData(CensusDepth.Points, 0, 0, n);
            if (!_logged)
            {
                _logged = true;
                RenderTexture drt = ctx.cameraDepthBuffer.rt;
                RTHandle dh = ctx.cameraDepthBuffer;
                Debug.Log("[Surgeo] census depth: the camera depth buffer is " + (drt != null ? drt.dimension + " " + drt.width + " x " + drt.height + " (slices " + drt.volumeDepth + ", colour format " + drt.graphicsFormat + ", depth stencil format " + drt.depthStencilFormat + ")" : "not a render texture") +
                          ", RTHandle scaling " + dh.useScaling + " factor " + dh.scaleFactor + ", viewport " + ctx.hdCamera.actualWidth + " x " + ctx.hdCamera.actualHeight + ", RTHandles max size " + RTHandles.maxWidth + " x " + RTHandles.maxHeight + ".");
            }
            // a marker in every result word, written before the dispatch: a dispatch that did not run (the texture bind refused) leaves it, and the
            // read back says so, instead of reading as "nothing seen"
            if (s_Sentinel.Length < 6 * n) { s_Sentinel = new uint[6 * CensusDepth.Points.Length]; for (int i = 0; i < s_Sentinel.Length; i++) s_Sentinel[i] = 0xFFFFFFFFu; }
            ctx.cmd.SetBufferData(_out, s_Sentinel, 0, 0, 6 * n);
            Camera cam = ctx.hdCamera.camera;
            Matrix4x4 view = cam.worldToCameraMatrix;
            Matrix4x4 proj = GL.GetGPUProjectionMatrix(cam.projectionMatrix, true);      // reversed Z, the flip baked in: what HDRP renders with
            float w = ctx.hdCamera.actualWidth, h = ctx.hdCamera.actualHeight;
            CensusDepth.LinP22 = proj.m22; CensusDepth.LinP23 = proj.m23;
            ctx.cmd.SetComputeBufferParam(_cs, _kernel, "_CdPoints", _points);
            ctx.cmd.SetComputeBufferParam(_cs, _kernel, "_CdOut", _out);
            ctx.cmd.SetComputeTextureParam(_cs, _kernel, "_CdDepth", ctx.cameraDepthBuffer, 0, RenderTextureSubElement.Depth);      // the depth plane of the depth stencil target (a default bind read zeros in the first run: every point "seen")
            ctx.cmd.SetComputeMatrixParam(_cs, "_CdView", view);
            ctx.cmd.SetComputeMatrixParam(_cs, "_CdProj", proj);
            ctx.cmd.SetComputeVectorParam(_cs, "_CdParams", new Vector4(w, h, 0.5f * CensusDepth.MaskDiameter * h, 0.0015f));
            ctx.cmd.SetComputeVectorParam(_cs, "_CdLin", new Vector4(proj.m22, proj.m23, 0f, 0f));
            ctx.cmd.SetComputeIntParam(_cs, "_CdCount", n);
            ctx.cmd.DispatchCompute(_cs, _kernel, (n + 63) / 64, 1, 1);
            ComputeBuffer outBuf = _out;
            ctx.cmd.RequestAsyncReadback(outBuf, 6 * n * 4, 0, req =>
            {
                if (req.hasError) { CensusDepth.Drop(); return; }
                var data = req.GetData<uint>();
                var res = new uint[data.Length];
                data.CopyTo(res);
                bool skipped = false;
                for (int i = 0; i < res.Length; i++) if (res[i] == 0xFFFFFFFFu) { skipped = true; break; }
                if (skipped) { Debug.LogWarning("[Surgeo] census depth: the dispatch did not run (results still hold the marker): the depth texture was not bound."); CensusDepth.DeliverSkipped(); }
                else CensusDepth.Deliver(res, n);
            });
            CensusDepth.Queued();
        }

        protected override void Cleanup()
        {
            _points?.Release(); _points = null;
            _out?.Release(); _out = null;
        }
    }

    /// <summary>Puts the census pass in place (a global custom pass volume before post processing, on a layer the scope camera reads) when asked.</summary>
    static class CensusDepthInstaller
    {
        static GameObject s_Host;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Register()
        {
            if (!CensusDepth.On) return;
            CensusDepth.EnsurePass = Ensure;
        }

        static void Ensure(Camera cam)
        {
            if (s_Host != null) return;
            var data = cam.GetComponent<HDAdditionalCameraData>();
            int layer = 0;
            if (data != null) for (int i = 0; i < 32; i++) if ((data.volumeLayerMask.value & (1 << i)) != 0) { layer = i; break; }
            s_Host = new GameObject("Census depth pass") { layer = layer };
            Object.DontDestroyOnLoad(s_Host);
            var volume = s_Host.AddComponent<CustomPassVolume>();
            volume.isGlobal = true;
            volume.injectionPoint = CustomPassInjectionPoint.BeforePostProcess;
            var pass = volume.AddPassOfType<CensusDepthPass>();
            pass.name = "Census depth";
            pass.targetColorBuffer = CustomPass.TargetBuffer.None;
            pass.targetDepthBuffer = CustomPass.TargetBuffer.None;
            pass.clearFlags = ClearFlag.None;
            Debug.Log("[Surgeo] census depth: the pass is in place (before post processing, layer " + layer + ", camera '" + cam.name + "').");
        }
    }
}

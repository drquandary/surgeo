using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The camera head pass of <see cref="EndoscopeCameraLook"/>, after post processing: copies the finished picture and
    /// draws the camera head material (edge enhancement, sensor noise) from the copy over the camera colour. A pass
    /// cannot read the colour buffer it draws into (FullScreenCustomPass reading the camera colour after post
    /// processing gave a black picture on Direct3D 12).
    /// </summary>
    [System.Serializable]
    public sealed class EndoscopeCameraHeadPass : CustomPass
    {
        public Material Material;

        static readonly int SourceId = Shader.PropertyToID("_CameraHeadSource");
        RTHandle _copy;

        protected override void Execute(CustomPassContext ctx)
        {
            if (Material == null) return;
            // A plain texture copy (same size and format as the camera colour), so the shader reads pixel for pixel; a
            // CustomPassUtils.Copy blit resamples with the dynamic resolution scale under DLSS and softened the picture.
            RenderTexture src = ctx.cameraColorBuffer.rt;
            if (_copy == null || _copy.rt.width != src.width || _copy.rt.height != src.height || _copy.rt.graphicsFormat != src.graphicsFormat || _copy.rt.volumeDepth != src.volumeDepth)
            {
                _copy?.Release();
                _copy = RTHandles.Alloc(src.width, src.height, slices: src.volumeDepth, colorFormat: src.graphicsFormat, dimension: src.dimension, name: "EndoscopeCameraHeadSource");
            }
            ctx.cmd.CopyTexture(ctx.cameraColorBuffer, _copy);
            ctx.propertyBlock.SetTexture(SourceId, _copy);
            CoreUtils.SetRenderTarget(ctx.cmd, ctx.cameraColorBuffer, ClearFlag.None);
            CoreUtils.DrawFullScreen(ctx.cmd, Material, ctx.propertyBlock, shaderPassId: 0);
        }

        protected override void Cleanup()
        {
            _copy?.Release();
            _copy = null;
        }
    }
}
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    /// <summary>Receiver of debug line segments (Gizmos in the editor, GL in builds).</summary>
    public interface ILineSink
    {
        void Line(Vector3 a, Vector3 b, Color color);
    }

    /// <summary>
    /// Immediate mode GL line list for player builds and the Game view. Lines are accumulated during the frame
    /// (<see cref="Line"/>) and drawn once per camera: OnRenderObject in the built in pipeline, or the
    /// RenderPipelineManager.endCameraRendering callback under URP (OnRenderObject is not raised by scriptable
    /// pipelines for every camera, and drawing from both would double up). Uses Unity's Hidden/Internal-Colored shader.
    /// </summary>
    [AddComponentMenu("Surgeo/Runtime Line Drawer")]
    public sealed class RuntimeLineDrawer : MonoBehaviour, ILineSink
    {
        private struct Segment { public Vector3 A, B; public Color C; }

        private static Material _material;
        private readonly List<Segment> _segments = new List<Segment>(4096);
        [Tooltip("Lines are dropped once drawn so a frame without new submissions draws nothing.")]
        public bool ClearAfterDraw = true;
        public bool DepthTest = false;

        public int SegmentCount => _segments.Count;

        public void Line(Vector3 a, Vector3 b, Color color)
        {
            _segments.Add(new Segment { A = a, B = b, C = color });
        }

        public void Clear() => _segments.Clear();

        private void OnEnable()
        {
            RenderPipelineManager.endCameraRendering += OnEndCameraRendering;
        }

        private void OnDisable()
        {
            RenderPipelineManager.endCameraRendering -= OnEndCameraRendering;
        }

        private void OnEndCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (GraphicsSettings.currentRenderPipeline == null) return;
            Draw(camera);
        }

        private void OnRenderObject()
        {
            if (GraphicsSettings.currentRenderPipeline != null) return;
            Draw(Camera.current);
        }

        private void Draw(Camera camera)
        {
            if (_segments.Count == 0) return;
            if (camera != null && (camera.cameraType == CameraType.Preview || camera.cameraType == CameraType.Reflection)) return;
            EnsureMaterial();
            _material.SetInt("_ZTest", DepthTest ? (int)CompareFunction.LessEqual : (int)CompareFunction.Always);
            _material.SetPass(0);
            GL.PushMatrix();
            GL.Begin(GL.LINES);
            for (int i = 0; i < _segments.Count; i++)
            {
                Segment s = _segments[i];
                GL.Color(s.C);
                GL.Vertex(s.A);
                GL.Vertex(s.B);
            }
            GL.End();
            GL.PopMatrix();
            if (ClearAfterDraw && camera != null && camera.cameraType == CameraType.Game) _segments.Clear();
        }

        private static void EnsureMaterial()
        {
            if (_material != null) return;
            Shader shader = Shader.Find("Hidden/Internal-Colored");
            _material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            _material.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            _material.SetInt("_Cull", (int)CullMode.Off);
            _material.SetInt("_ZWrite", 0);
        }

        /// <summary>The scene wide drawer, created on demand.</summary>
        public static RuntimeLineDrawer Shared
        {
            get
            {
                if (_shared != null) return _shared;
                if (!Application.isPlaying) return null;
                var go = new GameObject("SurgeoRuntimeLines") { hideFlags = HideFlags.DontSave };
                _shared = go.AddComponent<RuntimeLineDrawer>();
                Object.DontDestroyOnLoad(go);
                return _shared;
            }
        }
        private static RuntimeLineDrawer _shared;
    }
}

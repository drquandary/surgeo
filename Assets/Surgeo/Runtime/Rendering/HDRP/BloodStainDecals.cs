using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Tissue;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Draws the stains of a <see cref="BloodStains"/> with HDRP decal projectors: one per stain, centred on it, facing
    /// into the surface it lies on, sized to its radius (the splat atlas, <see cref="BloodSplatTextures"/>, one of four
    /// splats by the stain's seed, turned by it too), a pool material on smooth surfaces (glossy, smooths the surface)
    /// and a soaked material on cloth (matte, keeps the weave). The projection boxes are thin (<see cref="Depth"/>), so
    /// a stain paints only the surface it lies on.
    /// </summary>
    [RequireComponent(typeof(BloodStains))]
    [DefaultExecutionOrder(160)] // after BloodStains (150)
    public sealed class BloodStainDecals : MonoBehaviour
    {
        [Tooltip("Decal material for a pool on a smooth surface (HDRP/Decal with the film splat atlas).")]
        public Material Film;
        [Tooltip("Decal material for blood soaked into cloth (HDRP/Decal with the cloth splat atlas).")]
        public Material Cloth;
        [Tooltip("Decal material for blood soaked into a swab (a moving surface: HDRP/Decal with the gauze splat atlas; Cloth when empty).")]
        public Material Swab;
        [Tooltip("Depth (m) of each projection box on a smooth surface: thin, so a soft body lying near (the appendix, 2.5 mm off the static parts) is not painted.")]
        public float Depth = 0.003f;
        [Tooltip("Depth (m) of each projection box on cloth (the drape over the skin).")]
        public float ClothDepth = 0.005f;
        [Tooltip("Seconds between updates of the decals when no blood landed (cloth stains wick out slowly).")]
        public float Refresh = 0.25f;

        private BloodStains _stains;
        private readonly List<DecalProjector> _pool = new List<DecalProjector>();
        private int _version = int.MinValue;
        private float _last;

        private int _warm;
        private readonly List<GameObject> _warmers = new List<GameObject>();

        /// <summary>
        /// A projector of each material for the first frames, small and far below the room: the decal shaders are ready
        /// before the first stain (otherwise the first one stalls a frame for seconds).
        /// </summary>
        private void Start()
        {
            foreach (Material m in new[] { Film, Cloth, Swab })
            {
                if (m == null) continue;
                var go = new GameObject("Blood stain warm up");
                go.transform.SetParent(transform, false);
                go.transform.position = new Vector3(0f, -50f, 0f);
                var d = go.AddComponent<DecalProjector>();
                d.material = m;
                d.size = new Vector3(0.01f, 0.01f, 0.01f);
                _warmers.Add(go);
            }
        }

        private void LateUpdate()
        {
            if (_warm < 10 && ++_warm == 10) foreach (GameObject go in _warmers) if (go != null) go.SetActive(false);
            if (_stains == null) _stains = GetComponent<BloodStains>();
            if (_stains == null) return;
            BloodStainField f = _stains.Field;
            if (f.Version == _version && Time.time - _last < Refresh) return;
            _version = f.Version;
            _last = Time.time;
            int n = f.Count;
            for (int i = 0; i < n; i++)
            {
                BloodStainField.Stain s = f.Stains[i];
                // Static surfaces: world space; a moving one (a swab): its own frame, the projector its child.
                bool framed = _stains.FrameOf(s.Surface, out Transform frame, out float depth);
                Material m = s.Kind == BloodStainField.Kind.Cloth ? (framed && Swab != null ? Swab : Cloth) : Film;
                if (i >= _pool.Count) _pool.Add(NewProjector(i));
                DecalProjector d = _pool[i];
                if (m == null) { d.gameObject.SetActive(false); continue; }
                Transform parent = framed ? frame : transform;
                if (d.transform.parent != parent) d.transform.SetParent(parent, false);
                Vector3 c = CoreConvert.ToVector3(s.Centre), nrm = CoreConvert.ToVector3(s.Normal);
                if (nrm.sqrMagnitude < 0.5f) nrm = Vector3.up;
                Vector3 side = Vector3.Cross(nrm, Mathf.Abs(nrm.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
                Quaternion rot = Quaternion.LookRotation(-nrm, side) * Quaternion.AngleAxis((s.Seed % 3600) * 0.1f, Vector3.forward);
                if (framed) d.transform.SetLocalPositionAndRotation(c - nrm * (0.5f * depth), rot);
                else d.transform.SetPositionAndRotation(c, rot);
                float half = s.Radius / BloodSplatTextures.Radius;
                d.size = new Vector3(2f * half, 2f * half, framed ? depth * 1.2f : s.Kind == BloodStainField.Kind.Cloth ? ClothDepth : Depth);
                d.pivot = Vector3.zero;
                int v = (s.Seed >> 4) & 3;
                d.uvScale = new Vector2(0.5f, 0.5f);
                d.uvBias = new Vector2((v & 1) * 0.5f, (v >> 1) * 0.5f);
                if (d.material != m) d.material = m;
                d.fadeFactor = 1f;
                if (!d.gameObject.activeSelf) d.gameObject.SetActive(true);
            }
            for (int i = n; i < _pool.Count; i++) if (_pool[i].gameObject.activeSelf) _pool[i].gameObject.SetActive(false);
        }

        private DecalProjector NewProjector(int i)
        {
            var go = new GameObject("Blood stain " + i);
            go.transform.SetParent(transform, false);
            var d = go.AddComponent<DecalProjector>();
            d.drawDistance = 20f;
            d.fadeScale = 0.9f;
            return d;
        }
    }
}

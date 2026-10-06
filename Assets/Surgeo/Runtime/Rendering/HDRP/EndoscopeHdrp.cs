using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Runtime
{
    /// <summary>
    /// HDRP side of the <see cref="Endoscope"/>: in the scope view the camera reads only the volumes on the scope layer
    /// (exposure, a black sky, no reflection probes of the room, the scope's post processing); in the room view only
    /// the room's volumes.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Endoscope HDRP")]
    [RequireComponent(typeof(Endoscope))]
    public sealed class EndoscopeHdrp : MonoBehaviour
    {
        public LayerMask RoomVolumes = 1;
        public LayerMask ScopeVolumes;

        Endoscope _scope;

        void OnEnable()
        {
            _scope = GetComponent<Endoscope>();
            _scope.ModeChanged += OnMode;
        }

        void OnDisable()
        {
            if (_scope != null) _scope.ModeChanged -= OnMode;
        }

        void OnMode(bool inScope)
        {
            if (_scope == null || _scope.Camera == null) return;
            var data = _scope.Camera.GetComponent<HDAdditionalCameraData>();
            if (data == null) return;
            data.volumeLayerMask = inScope ? ScopeVolumes : RoomVolumes;
        }
    }
}

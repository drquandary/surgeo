using UnityEngine;
using UnityEngine.XR;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Flat screen camera for the desktop build (DLSS 5 capture, demos, recordings) when no headset is active.
    /// It orbits a pivot over the operating table and leaves the mouse position, wheel and left/right buttons to the
    /// simulated hands. Middle mouse drag orbits, Shift + middle drag pans the pivot, W/S move closer or farther,
    /// A/D move the pivot sideways, R/F up and down, F1 to F4 jump to the preset views. The keys avoid the ones the
    /// DLSS 5 Autopilot overlays use (Home, Insert, F5, F6, F10). -surgeo-view 1..4 picks the start view.
    /// With a headset active the component does nothing and the XR camera tracking stays in charge.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class DesktopViewController : MonoBehaviour
    {
        [System.Serializable]
        public struct View
        {
            public string Name;
            public Vector3 Pivot;
            public float Yaw, Pitch, Distance;
        }

        [Tooltip("Preset views (F1 to F4). Pivot in world space, yaw and pitch in degrees, distance in metres.")]
        public View[] Views =
        {
            new View { Name = "Surgeon", Pivot = new Vector3(0f, 0.85f, 0.45f), Yaw = 0f, Pitch = 48f, Distance = 0.75f },
            new View { Name = "Close up", Pivot = new Vector3(0f, 0.86f, 0.45f), Yaw = 15f, Pitch = 58f, Distance = 0.38f },
            new View { Name = "Assistant", Pivot = new Vector3(0f, 0.85f, 0.45f), Yaw = 180f, Pitch = 42f, Distance = 0.85f },
            new View { Name = "Room", Pivot = new Vector3(0f, 0.9f, 0.45f), Yaw = -35f, Pitch = 22f, Distance = 2.4f }
        };

        public int StartView = 0;
        public float OrbitDegreesPerPixel = 0.25f;
        public float MoveSpeed = 0.5f;
        public float MinDistance = 0.12f, MaxDistance = 6f;

        [Tooltip("Only take over the camera when no XR headset is active.")]
        public bool OnlyWithoutHeadset = true;

        public bool IsActive { get; private set; }
        /// <summary>True once the person moved the view by hand (orbit, pan, keys, preset); scripted flights stop then.</summary>
        public bool UserTookOver { get; private set; }
        public bool Flying => _flyTime < _flyDuration;

        Vector3 _pivot;
        float _yaw, _pitch, _distance;
        View _flyFrom, _flyTo;
        float _flyTime = 1f, _flyDuration = 0f;

        void Start()
        {
            IsActive = !OnlyWithoutHeadset || !XRSettings.isDeviceActive;
            if (!IsActive) return;
            // The XR tracked pose driver would otherwise reset the camera every frame.
            var tracked = GetComponent("TrackedPoseDriver") as Behaviour;
            if (tracked != null) tracked.enabled = false;
            string arg = SurgeoCommandLine.Value("-surgeo-view");
            int view = StartView;
            if (arg != null && int.TryParse(arg, out int v)) view = v - 1;
            SetView(view);
        }

        public void SetView(int index)
        {
            if (Views == null || Views.Length == 0) return;
            index = Mathf.Clamp(index, 0, Views.Length - 1);
            View view = Views[index];
            _pivot = view.Pivot; _yaw = view.Yaw; _pitch = view.Pitch; _distance = view.Distance;
            ApplyTransform();
        }

        /// <summary>
        /// Moves the view smoothly to the given pivot, angles and distance over seconds (a scripted camera, for example
        /// the scripted surgeon following its instruments). Ignored after the person has moved the view by hand.
        /// </summary>
        public void FlyTo(View view, float seconds)
        {
            if (!IsActive || UserTookOver) return;
            _flyFrom = new View { Pivot = _pivot, Yaw = _yaw, Pitch = _pitch, Distance = _distance };
            _flyTo = view;
            // Turn the short way round.
            _flyTo.Yaw = _flyFrom.Yaw + Mathf.DeltaAngle(_flyFrom.Yaw, view.Yaw);
            _flyTime = 0f;
            _flyDuration = Mathf.Max(0.01f, seconds);
        }

        /// <summary>Lets scripted flights move the view again (after a reset).</summary>
        public void ReleaseToScript() { UserTookOver = false; }

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (!IsActive) return;
                float dt = Time.unscaledDeltaTime;
                bool preset = false;
                if (SurgeoInput.KeyDown(SurgeoKey.F1)) { SetView(0); preset = true; }
                if (SurgeoInput.KeyDown(SurgeoKey.F2)) { SetView(1); preset = true; }
                if (SurgeoInput.KeyDown(SurgeoKey.F3)) { SetView(2); preset = true; }
                if (SurgeoInput.KeyDown(SurgeoKey.F4)) { SetView(3); preset = true; }
                bool moving = SurgeoInput.Key(SurgeoKey.W) || SurgeoInput.Key(SurgeoKey.S) || SurgeoInput.Key(SurgeoKey.A) || SurgeoInput.Key(SurgeoKey.D) || SurgeoInput.Key(SurgeoKey.R) || SurgeoInput.Key(SurgeoKey.F);
                bool dragging = SurgeoInput.MiddleDrag(out Vector2 dragDelta) && dragDelta.sqrMagnitude > 0f;
                if (preset || moving || dragging) { UserTookOver = true; _flyDuration = 0f; _flyTime = 1f; }
                if (_flyTime < _flyDuration)
                {
                    _flyTime += dt;
                    float t = Mathf.Clamp01(_flyTime / _flyDuration);
                    t = t * t * (3f - 2f * t);
                    _pivot = Vector3.Lerp(_flyFrom.Pivot, _flyTo.Pivot, t);
                    _yaw = Mathf.Lerp(_flyFrom.Yaw, _flyTo.Yaw, t);
                    _pitch = Mathf.Lerp(_flyFrom.Pitch, _flyTo.Pitch, t);
                    _distance = Mathf.Lerp(_flyFrom.Distance, _flyTo.Distance, t);
                }
    
                Quaternion rot = Quaternion.Euler(_pitch, _yaw, 0f);
                if (SurgeoInput.MiddleDrag(out Vector2 delta))
                {
                    if (SurgeoInput.Key(SurgeoKey.LeftShift))
                    {
                        float k = _distance * 0.0015f;
                        _pivot += rot * new Vector3(-delta.x * k, -delta.y * k, 0f);
                    }
                    else
                    {
                        _yaw += delta.x * OrbitDegreesPerPixel;
                        _pitch = Mathf.Clamp(_pitch - delta.y * OrbitDegreesPerPixel, -10f, 89f);
                    }
                }
                float speed = MoveSpeed * Mathf.Max(0.3f, _distance) * dt;
                if (SurgeoInput.Key(SurgeoKey.W)) _distance -= speed;
                if (SurgeoInput.Key(SurgeoKey.S)) _distance += speed;
                _distance = Mathf.Clamp(_distance, MinDistance, MaxDistance);
                Vector3 right = Quaternion.Euler(0f, _yaw, 0f) * Vector3.right;
                if (SurgeoInput.Key(SurgeoKey.A)) _pivot -= right * speed;
                if (SurgeoInput.Key(SurgeoKey.D)) _pivot += right * speed;
                if (SurgeoInput.Key(SurgeoKey.R)) _pivot += Vector3.up * speed;
                if (SurgeoInput.Key(SurgeoKey.F)) _pivot -= Vector3.up * speed;
                ApplyTransform();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script DesktopViewController LateUpdate", fcStart); }
        }

        void ApplyTransform()
        {
            Quaternion rot = Quaternion.Euler(_pitch, _yaw, 0f);
            transform.SetPositionAndRotation(_pivot - rot * Vector3.forward * _distance, rot);
        }
    }
}

using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace Surgeo.Runtime
{
    /// <summary>
    /// Desktop and editor stand in for hand tracking. The right hand follows the mouse on a plane in front of the
    /// camera (scroll wheel changes the distance, Q/E roll the hand, right mouse button flips the palm up),
    /// keys 1..5 curl thumb..pinky, space pinches (thumb and index). The left hand is the mirror image,
    /// static, at a fixed offset from the camera. Not available while an XR device is active.
    /// </summary>
    public class SimulatedHandTrackingProvider : MonoBehaviour, IHandTrackingProvider
    {
        [Tooltip("Camera used for the mouse plane. Camera.main when empty.")]
        public Camera Camera;
        public float PlaneDistance = 0.45f;
        public float MinPlaneDistance = 0.15f;
        public float MaxPlaneDistance = 1.5f;
        [Tooltip("Curl change per second while a key is held or released.")]
        public float CurlSpeed = 6f;
        public float RollSpeedDegrees = 120f;
        public float HandScale = 1f;
        public bool SimulateLeftHand = true;
        [Tooltip("Left hand position in camera space.")]
        public Vector3 LeftHandCameraOffset = new Vector3(-0.22f, -0.12f, 0.45f);
        [Tooltip("When true the provider reports unavailable while an XR device is active, so the real provider wins.")]
        public bool DisableWhenXRActive = true;
        [Tooltip("Distance from the wrist to the cursor point along the fingers, so the finger tips sit on the cursor.")]
        public float CursorToWristOffset = 0.12f;

        readonly float[] _curls = new float[HandTrackingData.FingerCount];
        readonly float[] _leftCurls = new float[HandTrackingData.FingerCount];
        readonly bool[] _keyHeld = new bool[HandTrackingData.FingerCount];
        HandTrackingData _left;
        HandTrackingData _right;
        float _roll;
        bool _palmUp;
        bool _pinch;
        bool _hasRightPose;
        Vector3 _rightWristPos;
        Quaternion _rightWristRot = Quaternion.identity;

        public bool IsAvailable
        {
            get
            {
                if (!isActiveAndEnabled) return false;
                if (DisableWhenXRActive && UnityEngine.XR.XRSettings.isDeviceActive) return false;
                return ResolveCamera() != null;
            }
        }

        public string Name => "Simulated (mouse + keyboard)";
        public float[] Curls => _curls;
        public bool PinchHeld => _pinch;

        void Awake()
        {
            _left = HandTrackingData.Create(Handedness.Left);
            _right = HandTrackingData.Create(Handedness.Right);
        }

        Camera ResolveCamera()
        {
            if (Camera != null) return Camera;
            return UnityEngine.Camera.main;
        }

        void Update()
        {
            Camera cam = ResolveCamera();
            if (cam == null) return;
            ReadInput(out Vector2 mouse, out bool hasMouse, out float scroll, out float rollInput, out bool flip);

            if (scroll != 0f) PlaneDistance = Mathf.Clamp(PlaneDistance + scroll * 0.05f, MinPlaneDistance, MaxPlaneDistance);
            _roll += rollInput * RollSpeedDegrees * Time.unscaledDeltaTime;
            if (flip) _palmUp = !_palmUp;

            float step = CurlSpeed * Time.unscaledDeltaTime;
            for (int f = 0; f < HandTrackingData.FingerCount; f++)
            {
                float target = _keyHeld[f] ? 1f : 0f;
                if (_pinch && (f == (int)FingerId.Thumb || f == (int)FingerId.Index)) target = Mathf.Max(target, 0.55f);
                _curls[f] = Mathf.MoveTowards(_curls[f], target, step);
            }

            // Right hand: wrist behind the cursor point so the finger tips land on the cursor.
            Transform ct = cam.transform;
            if (hasMouse)
            {
                Ray ray = cam.ScreenPointToRay(new Vector3(mouse.x, mouse.y, 0f));
                float denom = Vector3.Dot(ray.direction, ct.forward);
                float t = denom > 1e-4f ? PlaneDistance / denom : PlaneDistance;
                Vector3 point = ray.origin + ray.direction * t;
                Vector3 up = _palmUp ? -ct.up : ct.up;
                Quaternion rot = Quaternion.LookRotation(ct.forward, up) * Quaternion.AngleAxis(_roll, Vector3.forward);
                _rightWristPos = point - rot * Vector3.forward * (CursorToWristOffset * HandScale);
                _rightWristRot = rot;
                _hasRightPose = true;
            }
            else if (!_hasRightPose)
            {
                _rightWristPos = ct.TransformPoint(new Vector3(0.2f, -0.15f, PlaneDistance));
                _rightWristRot = Quaternion.LookRotation(ct.forward, ct.up);
                _hasRightPose = true;
            }
            SimulatedHandLayout.Fill(ref _right, Handedness.Right, _rightWristPos, _rightWristRot, _curls, HandScale, _pinch ? 1f : -1f);

            if (SimulateLeftHand)
            {
                Vector3 leftPos = ct.TransformPoint(LeftHandCameraOffset);
                Quaternion leftRot = Quaternion.LookRotation(ct.forward, ct.up);
                SimulatedHandLayout.Fill(ref _left, Handedness.Left, leftPos, leftRot, _leftCurls, HandScale);
            }
            else
            {
                _left.IsTracked = false;
            }
        }

        void ReadInput(out Vector2 mouse, out bool hasMouse, out float scroll, out float roll, out bool flip)
        {
            mouse = Vector2.zero; hasMouse = false; scroll = 0f; roll = 0f; flip = false;
#if ENABLE_INPUT_SYSTEM
            var m = Mouse.current;
            if (m != null)
            {
                mouse = m.position.ReadValue();
                hasMouse = true;
                scroll = Mathf.Clamp(m.scroll.ReadValue().y, -3f, 3f) * 0.1f;
                flip = m.rightButton.wasPressedThisFrame;
            }
            var k = Keyboard.current;
            if (k != null)
            {
                _keyHeld[0] = k.digit1Key.isPressed;
                _keyHeld[1] = k.digit2Key.isPressed;
                _keyHeld[2] = k.digit3Key.isPressed;
                _keyHeld[3] = k.digit4Key.isPressed;
                _keyHeld[4] = k.digit5Key.isPressed;
                _pinch = k.spaceKey.isPressed;
                roll = (k.eKey.isPressed ? 1f : 0f) - (k.qKey.isPressed ? 1f : 0f);
            }
#elif ENABLE_LEGACY_INPUT_MANAGER
            mouse = Input.mousePosition;
            hasMouse = Input.mousePresent;
            scroll = Input.mouseScrollDelta.y * 0.1f;
            flip = Input.GetMouseButtonDown(1);
            _keyHeld[0] = Input.GetKey(KeyCode.Alpha1);
            _keyHeld[1] = Input.GetKey(KeyCode.Alpha2);
            _keyHeld[2] = Input.GetKey(KeyCode.Alpha3);
            _keyHeld[3] = Input.GetKey(KeyCode.Alpha4);
            _keyHeld[4] = Input.GetKey(KeyCode.Alpha5);
            _pinch = Input.GetKey(KeyCode.Space);
            roll = (Input.GetKey(KeyCode.E) ? 1f : 0f) - (Input.GetKey(KeyCode.Q) ? 1f : 0f);
#endif
        }

        /// <summary>Scripted control (tests, automation): sets the curl of one finger directly.</summary>
        public void SetCurl(FingerId finger, float curl) { _curls[(int)finger] = Mathf.Clamp01(curl); }

        /// <summary>Scripted control: places the right wrist. Mouse input keeps overriding it every frame when present.</summary>
        public void SetRightWrist(Vector3 position, Quaternion rotation) { _rightWristPos = position; _rightWristRot = rotation; _hasRightPose = true; }

        public bool TryGetHand(Handedness hand, ref HandTrackingData data)
        {
            if (hand == Handedness.Left) data.CopyFrom(_left); else data.CopyFrom(_right);
            return data.IsTracked && IsAvailable;
        }
    }
}

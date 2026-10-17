using System;
using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The picture of a laparoscope: the desktop camera moves to the lens at the scope's tip and shows what a
    /// laparoscope shows. What makes the picture read as endoscopic (measured against operative video in the InstaSurg
    /// project, see Docs/Laparoscopy.md):
    ///   * the view direction is the scope's: a 30 degree scope looks 30 degrees off its shaft, away from the light post
    ///     (the scope's local up), and the camera head keeps the horizon (image up towards Horizon's up);
    ///   * the field is round: a black ring at the near plane leaves a circle about as high as the screen;
    ///   * the only light is the scope's own, on the lens axis, so the light falls off within the field (bright where the
    ///     lens points, dark in the recesses); every other light in the scene is off while the scope view is on;
    ///   * a working distance of a few centimetres: the near clip plane is a few millimetres.
    /// The camera's volume layer (HDRP: exposure, sky, post processing for the inside of the body) is switched by
    /// <see cref="ModeChanged"/> listeners (EndoscopeHdrp). V toggles between the scope and the room view.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Endoscope")]
    [DefaultExecutionOrder(200)]
    public sealed class Endoscope : MonoBehaviour
    {
        [Tooltip("The lens at the scope's tip: forward (z) along the shaft towards the tip, up (y) towards the light post.")]
        public Transform Tip;
        [Tooltip("Angle of view from the shaft axis (degrees), away from the light post: 0 or 30 for most laparoscopes.")]
        public float ViewAngle = 30f;
        [Tooltip("Vertical field of view of the picture (degrees).")]
        public float FieldOfView = 72f;
        [Tooltip("Up of the picture: the camera head keeps this direction up (the patient root: the front of the body).")]
        public Transform Horizon;
        public Vector3 HorizonUpLocal = new Vector3(0f, 0f, -1f);
        public Camera Camera;
        public DesktopViewController Orbit;
        public Light Lamp;
        [Tooltip("The lamp's distance in front of the lens along the view (m): the light guide fibres sit round the lens.")]
        public float LampForward = 0.0005f;
        [Tooltip("Black ring at the near plane (its mesh is a unit ring: inner radius 1 at z 0).")]
        public Transform Mask;
        [Tooltip("Diameter of the round field as a share of the screen height (above 1 the circle is cut at the top and bottom).")]
        public float MaskDiameter = 1.08f;
        public float NearClip = 0.002f;
        public float FarClip = 2f;
        [Tooltip("Lights that stay on in the scope view besides the lamp.")]
        public List<Light> KeepLights = new List<Light>();

        public bool InScope { get; private set; }
        public event Action<bool> ModeChanged;

        float _orNear, _orFar, _orFov;
        readonly List<Light> _switchedOff = new List<Light>();

        void Start()
        {
            if (Camera == null) Camera = GetComponentInChildren<Camera>();
            if (Mask != null) Mask.gameObject.SetActive(false);
            if (Lamp != null) Lamp.enabled = false;
        }

        void Update()
        {
            if (SurgeoInput.KeyDown(SurgeoKey.V)) { if (InScope) ExitScope(); else EnterScope(); }
        }

        /// <summary>The camera shows the scope's picture.</summary>
        public void EnterScope()
        {
            if (InScope || Camera == null || Tip == null) return;
            InScope = true;
            _orNear = Camera.nearClipPlane; _orFar = Camera.farClipPlane; _orFov = Camera.fieldOfView;
            if (Orbit != null) Orbit.enabled = false;
            Camera.nearClipPlane = NearClip;
            Camera.farClipPlane = FarClip;
            Camera.fieldOfView = FieldOfView;
            _switchedOff.Clear();
            foreach (Light l in FindObjectsByType<Light>(FindObjectsSortMode.None))
            {
                if (l == Lamp || !l.enabled || KeepLights.Contains(l)) continue;
                l.enabled = false;
                _switchedOff.Add(l);
            }
            if (Lamp != null) Lamp.enabled = true;
            if (Mask != null) Mask.gameObject.SetActive(true);
            Place();
            ModeChanged?.Invoke(true);
        }

        /// <summary>The camera goes back to the room view.</summary>
        public void ExitScope()
        {
            if (!InScope) return;
            InScope = false;
            if (Camera != null) { Camera.nearClipPlane = _orNear; Camera.farClipPlane = _orFar; Camera.fieldOfView = _orFov; }
            foreach (Light l in _switchedOff) if (l != null) l.enabled = true;
            _switchedOff.Clear();
            if (Lamp != null) Lamp.enabled = false;
            if (Mask != null) Mask.gameObject.SetActive(false);
            if (Orbit != null) Orbit.enabled = true;
            ModeChanged?.Invoke(false);
        }

        /// <summary>Where the picture is taken from and its rotation (world).</summary>
        public Pose ViewPose()
        {
            Vector3 axis = Tip.forward, post = Tip.up;
            // Tilt the view away from the light post (a positive turn about post x axis takes the axis away from the post).
            Vector3 side = Vector3.Cross(post, axis);
            Vector3 view = side.sqrMagnitude > 1e-8f ? Quaternion.AngleAxis(ViewAngle, side.normalized) * axis : axis;
            Vector3 upWorld = Horizon != null ? Horizon.TransformDirection(HorizonUpLocal) : Vector3.up;
            Vector3 up = Vector3.ProjectOnPlane(upWorld, view);
            if (up.sqrMagnitude < 1e-6f) up = Vector3.ProjectOnPlane(post, view);
            return new Pose(Tip.position, Quaternion.LookRotation(view, up.normalized));
        }

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (InScope) Place();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script Endoscope LateUpdate", fcStart); }
        }

        void Place()
        {
            if (Camera == null || Tip == null) return;
            Pose p = ViewPose();
            Camera.transform.SetPositionAndRotation(p.position, p.rotation);
            if (Lamp != null)
            {
                Lamp.transform.SetPositionAndRotation(p.position + p.rotation * Vector3.forward * LampForward, p.rotation);
            }
            if (Mask != null)
            {
                // The ring just beyond the near plane, scaled so its inner radius is MaskDiameter / 2 of the screen height.
                float d = NearClip * 1.5f;
                float h = d * Mathf.Tan(0.5f * Camera.fieldOfView * Mathf.Deg2Rad);
                Mask.SetPositionAndRotation(Camera.transform.position + Camera.transform.forward * d, Camera.transform.rotation);
                float r = h * MaskDiameter;
                Mask.localScale = new Vector3(r, r, r);
            }
        }

        /// <summary>A flat ring (inner radius 1, outer radius outer) facing -z, for the mask.</summary>
        public static Mesh RingMesh(float outer = 8f, int segments = 160)
        {
            var v = new Vector3[segments * 2];
            var t = new int[segments * 6];
            for (int i = 0; i < segments; i++)
            {
                float a = 2f * Mathf.PI * i / segments;
                var dir = new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f);
                v[2 * i] = dir;
                v[2 * i + 1] = dir * outer;
                int j = (i + 1) % segments;
                // Facing the camera (towards -z, the camera looks along +z): clockwise as the camera sees it.
                t[6 * i] = 2 * i; t[6 * i + 1] = 2 * j; t[6 * i + 2] = 2 * i + 1;
                t[6 * i + 3] = 2 * j; t[6 * i + 4] = 2 * j + 1; t[6 * i + 5] = 2 * i + 1;
            }
            var m = new Mesh { name = "EndoscopeMaskRing" };
            m.vertices = v;
            m.triangles = t;
            m.RecalculateNormals();
            m.bounds = new Bounds(Vector3.zero, Vector3.one * outer * 2f);
            return m;
        }
    }
}

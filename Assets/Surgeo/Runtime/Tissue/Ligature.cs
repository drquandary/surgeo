using System.Collections.Generic;
using Surgeo.Core.Deformable;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A tied loop round a tube of soft tissue (an endoloop round the appendix): the particles of a thin band across the
    /// tube are held at their share of the loop's radius from the band's centre line (each particle's distance from the
    /// line when tied, times Radius over StartRadius, the band's outer radius then; their position along the tube
    /// stays free), so the tube is squeezed to a waist that moves with it. The centre line's direction comes from the
    /// bands a few millimetres either side. Visual (the knot and tail), when set, sits on the waist; Ring (the loop of
    /// thread) is a torus of radius Radius and thread radius ThreadRadius round the visual's forward axis.
    /// </summary>
    [AddComponentMenu("Surgeo/Tissue/Ligature")]
    [DefaultExecutionOrder(-50)]
    public sealed class Ligature : MonoBehaviour
    {
        public SoftBodyObject Body;
        public float Radius = 0.0015f;
        public float Compliance = 1e-6f;
        public Transform Visual;
        [Tooltip("The thread's ring (a child of Visual): its mesh is made again as the loop closes.")]
        public MeshFilter Ring;
        public float ThreadRadius = 0.0004f;

        readonly List<int> _band = new List<int>(), _before = new List<int>(), _after = new List<int>();
        readonly Dictionary<int, float> _radial = new Dictionary<int, float>();
        int _owner;
        SoftBodyState _state;
        float _ringRadius = -1f;
        Mesh _ringMesh;

        public int Count => _band.Count;
        /// <summary>The band's outer radius (m, its farthest particle from the centre line) when tied.</summary>
        public float StartRadius { get; private set; }

        /// <summary>
        /// Ties a loop round the body at the point (world) across the axis (world, along the tube): the band is the
        /// particles within halfWidth of the plane and within reach of the point. A radius of 0 or less leaves the band
        /// as it is (Radius = StartRadius) for the caller to close.
        /// </summary>
        public static Ligature Tie(SoftBodyObject body, Vector3 centre, Vector3 axis, float halfWidth, float reach, float radius, Transform visual, MeshFilter ring = null)
        {
            var go = new GameObject("Ligature");
            var l = go.AddComponent<Ligature>();
            l.Body = body;
            l.Visual = visual;
            l.Ring = ring;
            l._owner = GrabOwnerIds.Next();
            axis.Normalize();
            SoftBodyState s = body.State;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Vector3 p = body.GetParticleWorldPosition(i);
                if ((p - centre).sqrMagnitude > reach * reach) continue;
                float along = Vector3.Dot(p - centre, axis);
                if (Mathf.Abs(along) <= halfWidth) l._band.Add(i);
                else if (along < -2f * halfWidth && along > -4f * halfWidth - 0.004f) l._before.Add(i);
                else if (along > 2f * halfWidth && along < 4f * halfWidth + 0.004f) l._after.Add(i);
            }
            l._state = s;
            // Each band particle's distance from the centre line now.
            Vector3 c = l.Centroid(l._band, out bool ok);
            Vector3 ax = ok ? l.Axis(c) : axis;
            float max = 0f;
            foreach (int i in l._band)
            {
                Vector3 d = body.GetParticleWorldPosition(i) - c;
                float r = (d - ax * Vector3.Dot(d, ax)).magnitude;
                l._radial[i] = r;
                max = Mathf.Max(max, r);
            }
            l.StartRadius = max;
            l.Radius = radius > 0f ? radius : l.StartRadius;
            foreach (int i in l._band) body.AddAttachment(i, body.GetParticleWorldPosition(i), l.Compliance, 1f, l._owner, 0f);
            l.Step();
            return l;
        }

        Vector3 Centroid(List<int> set, out bool ok)
        {
            Vector3 c = Vector3.zero;
            int n = 0;
            foreach (int i in set) { if (i >= Body.State.ParticleCount) continue; c += Body.GetParticleWorldPosition(i); n++; }
            ok = n > 0;
            return n > 0 ? c / n : Vector3.zero;
        }

        void FixedUpdate() => Step();

        void LateUpdate()
        {
            if (Visual == null || Body == null || Body.State == null) return;
            Vector3 c = Centroid(_band, out bool ok);
            if (!ok) return;
            Vector3 axis = Axis(c);
            Visual.SetPositionAndRotation(c, Quaternion.LookRotation(axis, Vector3.ProjectOnPlane(Vector3.up, axis).sqrMagnitude > 1e-6f ? Vector3.ProjectOnPlane(Vector3.up, axis) : Vector3.forward));
            if (Ring != null && Mathf.Abs(Radius - _ringRadius) > 0.02f * Mathf.Max(_ringRadius, 1e-4f))
            {
                // The thread lies on the outside of the waist: the ring's centre line at the waist's radius plus the thread.
                _ringRadius = Radius;
                _ringMesh = CoreConvert.ToUnityMesh(Surgeo.Core.Geometry.ProceduralMeshes.Torus(Radius + ThreadRadius, ThreadRadius, 40, 6, "ligature"), _ringMesh);
                Ring.sharedMesh = _ringMesh;
                Ring.transform.localPosition = Vector3.zero;
                Ring.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
                Ring.transform.localScale = Vector3.one;
            }
        }

        Vector3 Axis(Vector3 c)
        {
            Vector3 a = Centroid(_before, out bool okA), b = Centroid(_after, out bool okB);
            Vector3 axis = okA && okB ? b - a : okB ? b - c : okA ? c - a : Vector3.forward;
            return axis.sqrMagnitude > 1e-10f ? axis.normalized : Vector3.forward;
        }

        /// <summary>Puts the band's targets at the loop's radius from the band's centre line.</summary>
        public void Step()
        {
            if (Body == null || Body.State == null || !ReferenceEquals(Body.State, _state) || _band.Count == 0) return;
            Vector3 c = Centroid(_band, out bool ok);
            if (!ok) return;
            Vector3 axis = Axis(c);
            Matrix4x4 toSim = Body.WorldToSim;
            var items = Body.State.Attachments.Items;
            int k = 0;
            for (int j = 0; j < Body.State.Attachments.Count && k < _band.Count; j++)
            {
                if (items[j].Owner != _owner) continue;
                int i = items[j].Particle;
                if (i >= Body.State.ParticleCount) continue;
                Vector3 p = Body.GetParticleWorldPosition(i);
                Vector3 d = p - c;
                float along = Vector3.Dot(d, axis);
                Vector3 radial = d - axis * along;
                float r = _radial.TryGetValue(i, out float r0) && StartRadius > 1e-6f ? r0 * Radius / StartRadius : Radius;
                Vector3 target = c + axis * along + (radial.sqrMagnitude > 1e-12f ? radial.normalized * r : Vector3.zero);
                items[j].Target = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(target));
                k++;
            }
        }

        /// <summary>Lets go (removes the loop's hold).</summary>
        public void Release()
        {
            if (Body != null) Body.RemoveAttachments(_owner);
            _band.Clear();
        }

        void OnDestroy()
        {
            Release();
            if (_ringMesh != null) Destroy(_ringMesh);
        }
    }
}

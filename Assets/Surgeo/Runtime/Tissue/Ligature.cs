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
    /// A clip (FlatAxis set, <see cref="TieClip"/>): the tube is squeezed flat along FlatAxis (each particle's distance
    /// along it times Radius over StartRadius) and spreads a little across it, as a ligating clip closes on a duct or a
    /// vessel; the clip's two bars (BarA, BarB, children of Visual along its local x) close to either side.
    /// </summary>
    [AddComponentMenu("Surgeo/Tissue/Ligature")]
    [DefaultExecutionOrder(-50)]
    public sealed class Ligature : MonoBehaviour
    {
        /// <summary>The owner ids of every loop's and clip's holds. The dissect world leaves these holds out of its solver: their
        /// targets are worked out from where the tube was when the solver was last read back, a frame or two late, and from
        /// tissue either side that may since have been cut away, and the clipped duct and artery twitched 8 to 16 mm a frame
        /// from the clipping on and the duct's stump was thrown about once the specimen left (runs dw27 to dw31).</summary>
        public static readonly System.Collections.Generic.HashSet<int> Owners = new System.Collections.Generic.HashSet<int>();
        public SoftBodyObject Body;
        public float Radius = 0.0015f;
        public float Compliance = 1e-6f;
        public Transform Visual;
        [Tooltip("The thread's ring (a child of Visual): its mesh is made again as the loop closes.")]
        public MeshFilter Ring;
        public float ThreadRadius = 0.0004f;
        [Tooltip("Clip: the direction (world) the clip squeezes the tube flat along; zero for a round loop.")]
        public Vector3 FlatAxis;
        [Tooltip("Clip: its two bars (local y is the squeeze direction), set at the closed tube's surface.")]
        public Transform BarA, BarB;
        public float BarHalfThickness = 0.0003f;

        readonly List<int> _band = new List<int>(), _before = new List<int>(), _after = new List<int>();
        readonly Dictionary<int, float> _radial = new Dictionary<int, float>();
        readonly Dictionary<int, Vector2> _flat = new Dictionary<int, Vector2>();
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
            l._owner = GrabOwnerIds.Next(); Owners.Add(l._owner);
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
            // The band ties the tissue on purpose, against the organ it sits on: the solver does not put its targets out.
            if (!body.AnatomyTieOwners.Contains(l._owner)) body.AnatomyTieOwners.Add(l._owner);
            l.Step();
            return l;
        }

        /// <summary>
        /// Puts a clip across the body at the point (world) across the axis (world, along the tube), closing along
        /// squeeze (world, across the tube): Radius starts at the band's half thickness along squeeze, for the caller to
        /// close. visual: the clip, its local z along the tube and local y along squeeze; barA and barB its two jaws.
        /// </summary>
        public static Ligature TieClip(SoftBodyObject body, Vector3 centre, Vector3 axis, Vector3 squeeze, float halfWidth, float reach, Transform visual, Transform barA, Transform barB)
        {
            axis.Normalize();
            Vector3 n = Vector3.ProjectOnPlane(squeeze, axis);
            if (n.sqrMagnitude < 1e-10f) n = Vector3.ProjectOnPlane(Vector3.up, axis);
            n.Normalize();
            var go = new GameObject("Clip");
            var l = go.AddComponent<Ligature>();
            l.Body = body;
            l.Visual = visual;
            l.FlatAxis = n;
            l.BarA = barA;
            l.BarB = barB;
            l._owner = GrabOwnerIds.Next(); Owners.Add(l._owner);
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
            Vector3 c = l.Centroid(l._band, out bool ok);
            Vector3 ax = ok ? l.Axis(c) : axis;
            n = Vector3.ProjectOnPlane(n, ax).normalized;
            Vector3 b = Vector3.Cross(ax, n);
            float max = 0f;
            foreach (int i in l._band)
            {
                Vector3 d = body.GetParticleWorldPosition(i) - c;
                Vector3 radial = d - ax * Vector3.Dot(d, ax);
                var f = new Vector2(Vector3.Dot(radial, n), Vector3.Dot(radial, b));
                l._flat[i] = f;
                max = Mathf.Max(max, Mathf.Abs(f.x));
            }
            l.StartRadius = Mathf.Max(1e-4f, max);
            l.Radius = l.StartRadius;
            foreach (int i in l._band) body.AddAttachment(i, body.GetParticleWorldPosition(i), l.Compliance, 1f, l._owner, 0f);
            // The band ties the tissue on purpose, against the organ it sits on: the solver does not put its targets out.
            if (!body.AnatomyTieOwners.Contains(l._owner)) body.AnatomyTieOwners.Add(l._owner);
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

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { Step(); }
            finally { Surgeo.Runtime.FrameCost.End("Script Ligature FixedUpdate", fcStart); }
        }

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (Visual == null || Body == null || Body.State == null) return;
                Vector3 c = Centroid(_band, out bool ok);
                if (!ok) return;
                Vector3 axis = Axis(c);
                if (FlatAxis.sqrMagnitude > 1e-8f)
                {
                    Vector3 n = Vector3.ProjectOnPlane(FlatAxis, axis);
                    if (n.sqrMagnitude < 1e-10f) n = Vector3.ProjectOnPlane(Vector3.up, axis);
                    Visual.SetPositionAndRotation(c, Quaternion.LookRotation(axis, n.normalized));
                    float h = Radius + BarHalfThickness;
                    if (BarA != null) BarA.localPosition = new Vector3(BarA.localPosition.x, h, BarA.localPosition.z);
                    if (BarB != null) BarB.localPosition = new Vector3(BarB.localPosition.x, -h, BarB.localPosition.z);
                    return;
                }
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
            finally { Surgeo.Runtime.FrameCost.End("Script Ligature LateUpdate", fcStart); }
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
            bool clip = FlatAxis.sqrMagnitude > 1e-8f;
            Vector3 fn = Vector3.zero, fb = Vector3.zero;
            float closed = StartRadius > 1e-6f ? Radius / StartRadius : 1f;
            if (clip)
            {
                fn = Vector3.ProjectOnPlane(FlatAxis, axis);
                if (fn.sqrMagnitude < 1e-10f) fn = Vector3.ProjectOnPlane(Vector3.up, axis);
                fn.Normalize();
                fb = Vector3.Cross(axis, fn);
            }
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
                Vector3 target;
                if (clip && _flat.TryGetValue(i, out Vector2 f))
                {
                    // Flat along the squeeze, a little wider across it.
                    target = c + axis * along + fn * (f.x * closed) + fb * (f.y * (1f + 0.35f * (1f - closed)));
                }
                else
                {
                    float r = _radial.TryGetValue(i, out float r0) && StartRadius > 1e-6f ? r0 * Radius / StartRadius : Radius;
                    target = c + axis * along + (radial.sqrMagnitude > 1e-12f ? radial.normalized * r : Vector3.zero);
                }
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

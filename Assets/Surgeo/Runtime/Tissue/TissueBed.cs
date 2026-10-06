using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// An organ held in its bed on another organ (the gall bladder in its fossa on the liver): the particles of the body
    /// whose rest position lies within Reach of the bed (BedPoints, the other organ's surface under it) are held at their
    /// rest place, which moves with the other organ when it is lifted (Lift, a <see cref="OrganSlide"/> scaled by the
    /// weight of the Follow blend, as the liver is when the fundus is pushed up). The bed is released in bands along the
    /// organ's line (Line, from its neck to its fundus): Release(t) frees every band before share t, as the surgeon
    /// dissects the organ off its bed from the neck up.
    /// </summary>
    [AddComponentMenu("Surgeo/Tissue/Tissue Bed")]
    [DefaultExecutionOrder(-50)]
    public sealed class TissueBed : MonoBehaviour
    {
        public LayeredTissueBody Layered;
        public SoftBodyObject Body;
        [Tooltip("Patient root: BedPoints, Line and the lift are in its local space.")]
        public Transform Space;
        public Vector3[] BedPoints = new Vector3[0];
        public Vector3[] Line = new Vector3[0];
        public float Reach = 0.004f;
        public float Compliance = 1e-5f;
        public int Bands = 12;
        [Tooltip("Shares of the line at its start and its end that are not held (a free neck, a free fundus).")]
        public float FreeStart, FreeEnd;
        [Header("Lift of the bed (patient space)")]
        public MeshBlend Follow;
        public Vector3 LiftDirection = new Vector3(0f, 0.86f, 0.5f);
        public float LiftDistance;
        public float LiftRightFull, LiftRightNone = 1f, LiftLowFull = 1f, LiftLowNone = 2f;

        public int HeldCount { get; private set; }
        public float Released { get; private set; }

        struct Item { public int Particle; public int Band; public Vector3 Rest; }

        readonly List<Item> _items = new List<Item>();
        int[] _owners;
        bool[] _bandOn;
        SoftBodyState _state;
        OrganSlide _lift;

        SoftBodyObject B => Body != null ? Body : (Layered != null ? Layered.Body : null);

        void FixedUpdate()
        {
            SoftBodyObject body = B;
            if (body == null || body.State == null) return;
            if (!ReferenceEquals(_state, body.State)) Setup(body);
            if (_items.Count == 0) return;
            float w = Follow != null ? Follow.Weight : 0f;
            Matrix4x4 toSim = body.WorldToSim;
            var items = body.State.Attachments.Items;
            int count = body.State.Attachments.Count;
            for (int j = 0; j < count; j++)
            {
                if (System.Array.IndexOf(_owners, items[j].Owner) < 0) continue;
                if (!_restOf.TryGetValue(items[j].Particle, out Vector3 rest)) continue;
                Vector3 local = rest + (_lift != null && w > 0f ? CoreConvert.ToVector3(_lift.Shift(CoreConvert.ToVec3(rest))) * w : Vector3.zero);
                Vector3 world = Space != null ? Space.TransformPoint(local) : local;
                items[j].Target = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(world));
            }
        }

        readonly Dictionary<int, Vector3> _restOf = new Dictionary<int, Vector3>();

        void Setup(SoftBodyObject body)
        {
            _state = body.State;
            _items.Clear();
            _restOf.Clear();
            Bands = Mathf.Max(1, Bands);
            if (_owners == null || _owners.Length != Bands)
            {
                _owners = new int[Bands];
                for (int k = 0; k < Bands; k++) _owners[k] = GrabOwnerIds.Next();
                _bandOn = new bool[Bands];
            }
            foreach (int o in _owners) body.RemoveAttachments(o);
            _lift = LiftDistance > 0f ? new OrganSlide { Direction = CoreConvert.ToVec3(LiftDirection).Normalized, Distance = LiftDistance, RightFull = LiftRightFull, RightNone = LiftRightNone, LowFull = LiftLowFull, LowNone = LiftLowNone } : null;
            SoftBodyState s = body.State;
            Matrix4x4 simToWorld = body.SimToWorld;
            Matrix4x4 toLocal = Space != null ? Space.worldToLocalMatrix : Matrix4x4.identity;
            float r2 = Reach * Reach;
            // Line arc length for the band of a particle.
            var arc = new float[Line.Length];
            for (int i = 1; i < Line.Length; i++) arc[i] = arc[i - 1] + Vector3.Distance(Line[i - 1], Line[i]);
            float total = Line.Length > 1 ? Mathf.Max(1e-6f, arc[Line.Length - 1]) : 1f;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Vector3 rest = toLocal.MultiplyPoint3x4(simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i])));
                bool near = false;
                foreach (Vector3 q in BedPoints) if ((q - rest).sqrMagnitude <= r2) { near = true; break; }
                if (!near) continue;
                float t = LineParameter(rest, arc, total);
                if (t < FreeStart || t > 1f - FreeEnd) continue;
                int band = Mathf.Clamp((int)(t * Bands), 0, Bands - 1);
                _items.Add(new Item { Particle = i, Band = band, Rest = rest });
                _restOf[i] = rest;
            }
            HeldCount = 0;
            int bandsOn = 0;
            for (int k = 0; k < Bands; k++)
            {
                _bandOn[k] = (k + 0.5f) / Bands >= Released;
                if (!_bandOn[k]) continue;
                bandsOn++;
                foreach (Item it in _items)
                {
                    if (it.Band != k) continue;
                    Vector3 world = Space != null ? Space.TransformPoint(it.Rest) : it.Rest;
                    body.AddAttachment(it.Particle, world, Compliance, 1f, _owners[k], 0f);
                    HeldCount++;
                }
            }
            Debug.Log("[Surgeo] Tissue bed of " + body.name + ": " + HeldCount + " particles held in " + bandsOn + " of " + Bands + " bands (" + BedPoints.Length + " bed points).");
        }

        float LineParameter(Vector3 p, float[] arc, float total)
        {
            if (Line.Length < 2) return 0f;
            float best = float.MaxValue, at = 0f;
            for (int i = 0; i + 1 < Line.Length; i++)
            {
                Vector3 a = Line[i], b = Line[i + 1];
                Vector3 ab = b - a;
                float u = Mathf.Clamp01(Vector3.Dot(p - a, ab) / Mathf.Max(1e-10f, ab.sqrMagnitude));
                float d = (a + ab * u - p).sqrMagnitude;
                if (d < best) { best = d; at = (arc[i] + u * Mathf.Sqrt(ab.sqrMagnitude)) / total; }
            }
            return at;
        }

        /// <summary>Frees the bed from the neck up to share t of the line (bands whose middle lies before t).</summary>
        public void Release(float t)
        {
            Released = Mathf.Max(Released, Mathf.Clamp01(t));
            SoftBodyObject body = B;
            if (body == null || _owners == null) return;
            for (int k = 0; k < _owners.Length; k++)
            {
                if (!_bandOn[k] || (k + 0.5f) / _owners.Length >= Released) continue;
                body.RemoveAttachments(_owners[k]);
                _bandOn[k] = false;
                foreach (Item it in _items) if (it.Band == k) HeldCount--;
            }
        }

        /// <summary>Holds the whole bed again (a reset).</summary>
        public void Restore()
        {
            Released = 0f;
            _state = null;
        }
    }
}

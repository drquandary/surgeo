using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Pure grasp logic for one hand, evaluated every physics step by <see cref="PhysicsGrabConstraint"/>.
    ///
    /// Rigid: the thumb and at least one finger touch the same rigidbody from opposing directions
    /// (dot of contact normals below <see cref="PhysicsHandSettings.OppositionDot"/>) for more than GraspSteps steps
    /// (Pinch with one finger, Tripod with two or more), or the palm and three digits touch it (Power).
    /// Soft: finger tips (or the palm) touch a soft body's collider proxy or are within SoftContactDistance of its
    /// particles while their curl is above SoftGrabCurlThreshold (or the thumb/index pinch is strong).
    /// While a body is held the conditions relax (hysteresis) so the grab does not flicker.
    /// Two handed grasps are resolved by the constraints (both hands hold the same body).
    /// </summary>
    public class GraspDetector
    {
        struct RigidCandidate
        {
            public Rigidbody Body;
            public int FingerMask;      // bit per FingerId (thumb included)
            public int OpposedMask;     // fingers whose contact normal opposes a thumb contact
            public bool Thumb;
            public bool Palm;
            public Vector3 PointSum;
            public int PointCount;
            public int Steps;
            public bool Seen;
            public GraspType Type;
        }

        struct SoftCandidate
        {
            public SoftBodyObject Body;
            public int TouchMask;       // bits 0..4 fingers, bit 5 palm
            public int GripMask;        // touching digits whose curl passes the threshold
            public Vector3 PointSum;
            public int PointCount;
            public int Steps;
            public bool Seen;
            public GraspType Type;
            public FingerId Anchor;
        }

        const int PalmBit = 1 << 5;

        readonly PhysicsHandSettings _settings;
        readonly List<RigidCandidate> _rigid = new List<RigidCandidate>(8);
        readonly List<SoftCandidate> _soft = new List<SoftCandidate>(8);
        readonly List<int> _scratch = new List<int>(64);
        readonly Dictionary<Rigidbody, GrabbableRigid> _markerCache = new Dictionary<Rigidbody, GrabbableRigid>(32);
        readonly Vector3[] _thumbNormals = new Vector3[8];
        Rigidbody _heldRigid;
        SoftBodyObject _heldSoft;

        public bool AllowKinematicTargets = false;

        public GraspType LastType { get; private set; }
        public Rigidbody LastRigid { get; private set; }
        public SoftBodyObject LastSoft { get; private set; }
        public Vector3 LastCenter { get; private set; }
        /// <summary>Finger whose tip anchors a soft grab (index preferred).</summary>
        public FingerId LastAnchorFinger { get; private set; } = FingerId.Index;
        /// <summary>Digits involved in the last grasp: bits 0..4 fingers, bit 5 palm.</summary>
        public int LastDigitMask { get; private set; }

        public GraspDetector(PhysicsHandSettings settings)
        {
            _settings = settings != null ? settings : PhysicsHandSettings.Default;
        }

        /// <summary>The constraint tells the detector what it holds so the release conditions get hysteresis.</summary>
        public void NotifyHeld(Rigidbody rigid, SoftBodyObject soft) { _heldRigid = rigid; _heldSoft = soft; }

        public void NotifyReleased()
        {
            _heldRigid = null;
            _heldSoft = null;
            _rigid.Clear();
            _soft.Clear();
        }

        public GraspType Evaluate(PhysicsHand hand, out Rigidbody rigidTarget, out SoftBodyObject softTarget, out Vector3 center)
        {
            rigidTarget = null;
            softTarget = null;
            center = hand != null ? hand.PalmCenter : Vector3.zero;
            LastType = GraspType.None;
            LastRigid = null;
            LastSoft = null;
            if (hand == null || !hand.IsBuilt || hand.Contacts == null || hand.Tracked.FingerCurl == null)
            {
                _rigid.Clear();
                _soft.Clear();
                return GraspType.None;
            }

            PhysicsHandSettings s = _settings;
            for (int i = 0; i < _rigid.Count; i++) { var c = _rigid[i]; c.Seen = false; c.FingerMask = 0; c.OpposedMask = 0; c.Thumb = false; c.Palm = false; c.PointSum = Vector3.zero; c.PointCount = 0; _rigid[i] = c; }
            for (int i = 0; i < _soft.Count; i++) { var c = _soft[i]; c.Seen = false; c.TouchMask = 0; c.GripMask = 0; c.PointSum = Vector3.zero; c.PointCount = 0; _soft[i] = c; }

            float[] curl = hand.Tracked.FingerCurl;
            float pinch = hand.Tracked.PinchStrengthIndex;
            IReadOnlyList<HandContactTracker.Contact> contacts = hand.Contacts.Current;

            // Collider contacts.
            for (int i = 0; i < contacts.Count; i++)
            {
                HandContactTracker.Contact c = contacts[i];
                if (c.Other == null) continue;
                SoftBodyObject soft = SoftBodyLookup.BodyOf(c.Other);
                if (soft != null)
                {
                    int bit = c.IsPalm ? PalmBit : 1 << (int)c.Finger;
                    float digitCurl = c.IsPalm ? 1f : curl[(int)c.Finger];
                    AddSoftTouch(soft, bit, c.Point, digitCurl, pinch, s);
                    continue;
                }
                Rigidbody rb = c.OtherBody;
                if (rb == null) continue;
                if (rb.isKinematic && !AllowKinematicTargets) continue;
                GrabbableRigid marker = MarkerOf(rb);
                if (marker != null && (!marker.Grabbable || !marker.IsGrabCollider(c.Other))) continue;
                AddRigidTouch(rb, c);
            }

            // Particle proximity (soft bodies usually have no collider).
            for (int f = 0; f < HandTrackingData.FingerCount; f++)
            {
                Vector3 tip = hand.FingerTipPosition((FingerId)f);
                SoftBodyObject body = SoftBodyLookup.FindBodyNear(tip, s.SoftContactDistance, _scratch, out _);
                if (body != null) AddSoftTouch(body, 1 << f, tip, curl[f], pinch, s);
            }
            {
                Vector3 palmPoint = hand.PalmCenter + hand.PalmNormal * (s.PalmBoxSize.y * 0.5f);
                SoftBodyObject body = SoftBodyLookup.FindBodyNear(palmPoint, s.SoftContactDistance, _scratch, out _);
                if (body != null) AddSoftTouch(body, PalmBit, palmPoint, 1f, pinch, s);
            }

            // Opposition between thumb and finger contacts, per rigid body.
            for (int i = 0; i < _rigid.Count; i++)
            {
                RigidCandidate rc = _rigid[i];
                if (!rc.Seen || !rc.Thumb) continue;
                int thumbCount = 0;
                for (int k = 0; k < contacts.Count && thumbCount < _thumbNormals.Length; k++)
                {
                    var c = contacts[k];
                    if (c.OtherBody == rc.Body && !c.IsPalm && c.Finger == FingerId.Thumb) _thumbNormals[thumbCount++] = c.Normal;
                }
                for (int k = 0; k < contacts.Count; k++)
                {
                    var c = contacts[k];
                    if (c.OtherBody != rc.Body || c.IsPalm || c.Finger == FingerId.Thumb) continue;
                    for (int t = 0; t < thumbCount; t++)
                    {
                        if (Vector3.Dot(_thumbNormals[t], c.Normal) < s.OppositionDot) { rc.OpposedMask |= 1 << (int)c.Finger; break; }
                    }
                }
                _rigid[i] = rc;
            }

            // Rigid decision.
            int bestRigid = -1;
            int bestRigidScore = -1;
            for (int i = _rigid.Count - 1; i >= 0; i--)
            {
                RigidCandidate rc = _rigid[i];
                if (!rc.Seen || rc.Body == null) { _rigid.RemoveAt(i); continue; }
                GraspType type = GraspType.None;
                int fingersNoThumb = PopCount(rc.FingerMask & ~1);
                if (rc.Thumb && rc.OpposedMask != 0) type = PopCount(rc.OpposedMask) >= 2 ? GraspType.Tripod : GraspType.Pinch;
                else if (rc.Palm && PopCount(rc.FingerMask) >= 3) type = GraspType.Power;
                else if (rc.Palm && rc.Thumb && fingersNoThumb >= 2) type = GraspType.Power;
                else if (rc.Body == _heldRigid && (rc.FingerMask != 0 || rc.Palm)) type = rc.Type != GraspType.None ? rc.Type : GraspType.Pinch;
                if (type != GraspType.None) { rc.Steps++; rc.Type = type; } else { rc.Steps = 0; rc.Type = GraspType.None; }
                _rigid[i] = rc;
                if (type == GraspType.None || rc.Steps <= s.GraspSteps) continue;
                int score = (rc.Body == _heldRigid ? 1000 : 0) + (int)type * 10 + PopCount(rc.FingerMask) + (rc.Palm ? 1 : 0);
                if (score > bestRigidScore) { bestRigidScore = score; bestRigid = i; }
            }

            // Soft decision.
            int bestSoft = -1;
            int bestSoftScore = -1;
            for (int i = _soft.Count - 1; i >= 0; i--)
            {
                SoftCandidate sc = _soft[i];
                if (!sc.Seen || sc.Body == null) { _soft.RemoveAt(i); continue; }
                bool held = sc.Body == _heldSoft;
                int gripDigits = PopCount(sc.GripMask & ~PalmBit);
                bool palm = (sc.TouchMask & PalmBit) != 0;
                bool thumb = (sc.GripMask & 1) != 0;
                GraspType type = GraspType.None;
                float pinchNeeded = held ? 0.4f : 0.7f;
                if (gripDigits >= 2 || (gripDigits >= 1 && (pinch >= pinchNeeded || palm)))
                {
                    if (palm && gripDigits >= 2) type = GraspType.Power;
                    else if (thumb && gripDigits >= 3) type = GraspType.Tripod;
                    else type = GraspType.Pinch;
                }
                if (type != GraspType.None) { sc.Steps++; sc.Type = type; } else { sc.Steps = 0; sc.Type = GraspType.None; }
                _soft[i] = sc;
                if (type == GraspType.None || sc.Steps <= s.GraspSteps) continue;
                int score = (held ? 1000 : 0) + (int)type * 10 + gripDigits;
                if (score > bestSoftScore) { bestSoftScore = score; bestSoft = i; }
            }

            // Prefer whatever is already held, then rigid.
            bool useSoft = bestSoft >= 0 && (bestRigid < 0 || (_heldSoft != null && _soft[bestSoft].Body == _heldSoft && _rigid[bestRigid].Body != _heldRigid));
            if (useSoft)
            {
                SoftCandidate sc = _soft[bestSoft];
                softTarget = sc.Body;
                center = sc.PointCount > 0 ? sc.PointSum / sc.PointCount : center;
                LastType = sc.Type;
                LastSoft = sc.Body;
                LastCenter = center;
                LastAnchorFinger = sc.Anchor;
                LastDigitMask = sc.GripMask;
                return sc.Type;
            }
            if (bestRigid >= 0)
            {
                RigidCandidate rc = _rigid[bestRigid];
                rigidTarget = rc.Body;
                center = rc.PointCount > 0 ? rc.PointSum / rc.PointCount : center;
                LastType = rc.Type;
                LastRigid = rc.Body;
                LastCenter = center;
                LastAnchorFinger = FirstFinger(rc.OpposedMask != 0 ? rc.OpposedMask : rc.FingerMask & ~1);
                LastDigitMask = rc.FingerMask | (rc.Palm ? PalmBit : 0);
                return rc.Type;
            }
            return GraspType.None;
        }

        void AddRigidTouch(Rigidbody rb, in HandContactTracker.Contact c)
        {
            int idx = -1;
            for (int i = 0; i < _rigid.Count; i++) if (_rigid[i].Body == rb) { idx = i; break; }
            RigidCandidate rc;
            if (idx < 0) { rc = new RigidCandidate { Body = rb }; }
            else rc = _rigid[idx];
            rc.Seen = true;
            if (c.IsPalm) rc.Palm = true;
            else
            {
                rc.FingerMask |= 1 << (int)c.Finger;
                if (c.Finger == FingerId.Thumb) rc.Thumb = true;
            }
            rc.PointSum += c.Point;
            rc.PointCount++;
            if (idx < 0) _rigid.Add(rc); else _rigid[idx] = rc;
        }

        void AddSoftTouch(SoftBodyObject body, int bit, Vector3 point, float digitCurl, float pinch, PhysicsHandSettings s)
        {
            int idx = -1;
            for (int i = 0; i < _soft.Count; i++) if (_soft[i].Body == body) { idx = i; break; }
            SoftCandidate sc;
            if (idx < 0) sc = new SoftCandidate { Body = body, Anchor = FingerId.Index };
            else sc = _soft[idx];
            sc.Seen = true;
            sc.TouchMask |= bit;
            bool held = body == _heldSoft;
            float threshold = held ? s.SoftGrabCurlRelease : s.SoftGrabCurlThreshold;
            bool pinchDigit = bit == (1 << (int)FingerId.Thumb) || bit == (1 << (int)FingerId.Index);
            bool gripping = bit == PalmBit ? false : (digitCurl >= threshold || (pinchDigit && pinch >= (held ? 0.4f : 0.7f)));
            if (gripping)
            {
                bool first = sc.GripMask == 0;
                sc.GripMask |= bit;
                // Anchor: index when it grips, else the first gripping finger that is not the thumb, else the thumb.
                if (bit == (1 << (int)FingerId.Index)) sc.Anchor = FingerId.Index;
                else if (first || (sc.Anchor == FingerId.Thumb && bit != 1)) sc.Anchor = FirstFinger(bit);
                sc.PointSum += point;
                sc.PointCount++;
            }
            if (idx < 0) _soft.Add(sc); else _soft[idx] = sc;
        }

        GrabbableRigid MarkerOf(Rigidbody rb)
        {
            if (_markerCache.TryGetValue(rb, out GrabbableRigid m))
            {
                if (m == null && !ReferenceEquals(m, null)) _markerCache.Remove(rb);
                else return m;
            }
            m = rb.GetComponent<GrabbableRigid>();
            if (_markerCache.Count > 128) _markerCache.Clear();
            _markerCache[rb] = m;
            return m;
        }

        static int PopCount(int mask)
        {
            int n = 0;
            while (mask != 0) { n += mask & 1; mask >>= 1; }
            return n;
        }

        static FingerId FirstFinger(int mask)
        {
            if ((mask & (1 << (int)FingerId.Index)) != 0) return FingerId.Index;
            for (int f = 1; f < HandTrackingData.FingerCount; f++) if ((mask & (1 << f)) != 0) return (FingerId)f;
            return FingerId.Thumb;
        }
    }
}

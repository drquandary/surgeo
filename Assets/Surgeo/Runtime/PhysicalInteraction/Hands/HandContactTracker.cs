using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Sits on every rigidbody of a physics hand (wrist with its palm box, each phalanx) and keeps the list of
    /// current contacts with persistence: a contact survives <see cref="PersistenceTime"/> seconds after the last
    /// collision callback so a missed OnCollisionStay does not flicker the grasp logic. Contacts with colliders of
    /// the same hand (or of <see cref="IgnoreBodies"/>) are dropped. The hand root holds an aggregate tracker whose
    /// <see cref="Current"/> is the union of its <see cref="Sources"/>. Tools (forceps jaws) reuse it with no hand.
    /// </summary>
    public class HandContactTracker : MonoBehaviour
    {
        public struct Contact
        {
            public Collider Other;
            public Rigidbody OtherBody;
            public Vector3 Point;
            /// <summary>Contact normal as reported for this collider (consistent between fingers, so opposing contacts have opposite normals).</summary>
            public Vector3 Normal;
            /// <summary>Impulse magnitude of the last collision callback (N s).</summary>
            public float Impulse;
            /// <summary>Seconds since the contact began.</summary>
            public float Duration;
            public FingerId Finger;
            public bool IsPalm;
            /// <summary>The hand collider involved.</summary>
            public Collider Self;
            /// <summary>Set for contacts of the wrist tracker that are not through the palm box.</summary>
            public bool IsWrist;
            internal float LastSeen;
        }

        [Tooltip("Seconds a contact survives after the last collision callback.")]
        public float PersistenceTime = 0.08f;
        public PhysicsHand Hand;
        public FingerId Finger;
        public bool IsWrist;
        [Tooltip("Contacts through this collider are flagged as palm contacts.")]
        public Collider PalmCollider;
        [Tooltip("Rigidbodies whose colliders never count (a tool ignores its own parts).")]
        public Rigidbody[] IgnoreBodies;
        [Tooltip("When set, Current is the union of these trackers (used by the hand root).")]
        public HandContactTracker[] Sources;

        readonly List<Contact> _contacts = new List<Contact>(16);
        readonly List<Contact> _aggregate = new List<Contact>(64);
        float _aggregateTime = -1f;

        public IReadOnlyList<Contact> Current
        {
            get
            {
                if (Sources == null || Sources.Length == 0) return _contacts;
                if (_aggregateTime != Time.fixedTime)
                {
                    _aggregateTime = Time.fixedTime;
                    _aggregate.Clear();
                    for (int s = 0; s < Sources.Length; s++)
                    {
                        var src = Sources[s];
                        if (src == null) continue;
                        var list = src._contacts;
                        for (int i = 0; i < list.Count; i++) _aggregate.Add(list[i]);
                    }
                }
                return _aggregate;
            }
        }

        public int Count => Current.Count;

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                // Age and expire (callbacks for the step that just ran arrive before this FixedUpdate).
                float now = Time.fixedTime;
                float dt = Time.fixedDeltaTime;
                for (int i = _contacts.Count - 1; i >= 0; i--)
                {
                    Contact c = _contacts[i];
                    bool gone = c.Other == null || now - c.LastSeen > PersistenceTime;
                    if (gone) { _contacts.RemoveAt(i); continue; }
                    c.Duration += dt;
                    _contacts[i] = c;
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script HandContactTracker FixedUpdate", fcStart); }
        }

        void OnCollisionEnter(Collision collision) { Record(collision); }

        void OnCollisionStay(Collision collision) { Record(collision); }

        void OnCollisionExit(Collision collision)
        {
            Collider other = collision.collider;
            for (int i = _contacts.Count - 1; i >= 0; i--)
            {
                if (_contacts[i].Other == other) _contacts.RemoveAt(i);
            }
        }

        bool ShouldIgnore(Collider other)
        {
            if (other == null) return true;
            if (Hand != null && Hand.OwnsCollider(other)) return true;
            if (IgnoreBodies != null)
            {
                Rigidbody rb = other.attachedRigidbody;
                for (int i = 0; i < IgnoreBodies.Length; i++)
                {
                    if (IgnoreBodies[i] != null && IgnoreBodies[i] == rb) return true;
                }
            }
            return false;
        }

        void Record(Collision collision)
        {
            Collider other = collision.collider;
            if (ShouldIgnore(other)) return;
            int n = collision.contactCount;
            if (n == 0) return;
            float impulse = collision.impulse.magnitude;
            // One record per (other collider, own collider): average the contact points of this callback.
            for (int i = 0; i < n; i++)
            {
                ContactPoint cp = collision.GetContact(i);
                Collider self = cp.thisCollider;
                int idx = Find(other, self);
                if (idx < 0)
                {
                    var c = new Contact
                    {
                        Other = other,
                        OtherBody = other.attachedRigidbody,
                        Point = cp.point,
                        Normal = cp.normal,
                        Impulse = impulse,
                        Duration = 0f,
                        Finger = Finger,
                        IsPalm = PalmCollider != null && self == PalmCollider,
                        IsWrist = IsWrist && !(PalmCollider != null && self == PalmCollider),
                        Self = self,
                        LastSeen = Time.fixedTime
                    };
                    _contacts.Add(c);
                }
                else
                {
                    Contact c = _contacts[idx];
                    // Blend points of the same pair within one callback, keep the freshest normal.
                    c.Point = c.LastSeen == Time.fixedTime ? (c.Point + cp.point) * 0.5f : cp.point;
                    c.Normal = cp.normal;
                    c.Impulse = impulse;
                    c.LastSeen = Time.fixedTime;
                    _contacts[idx] = c;
                }
            }
        }

        int Find(Collider other, Collider self)
        {
            for (int i = 0; i < _contacts.Count; i++)
            {
                if (_contacts[i].Other == other && _contacts[i].Self == self) return i;
            }
            return -1;
        }

        /// <summary>True when any current contact touches <paramref name="body"/>.</summary>
        public bool Touches(Rigidbody body)
        {
            var list = Current;
            for (int i = 0; i < list.Count; i++) if (list[i].OtherBody == body) return true;
            return false;
        }

        /// <summary>True when any current contact is with <paramref name="collider"/>.</summary>
        public bool Touches(Collider collider)
        {
            var list = Current;
            for (int i = 0; i < list.Count; i++) if (list[i].Other == collider) return true;
            return false;
        }

        public void Clear() { _contacts.Clear(); _aggregate.Clear(); _aggregateTime = -1f; }
    }
}

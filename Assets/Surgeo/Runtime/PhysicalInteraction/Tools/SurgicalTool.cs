using System;
using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>Forwards collision callbacks from a rigidbody's GameObject to a tool component living elsewhere.</summary>
    public class CollisionRelay : MonoBehaviour
    {
        public Action<Collision> Enter;
        public Action<Collision> Stay;
        public Action<Collision> Exit;
        void OnCollisionEnter(Collision c) { Enter?.Invoke(c); }
        void OnCollisionStay(Collision c) { Stay?.Invoke(c); }
        void OnCollisionExit(Collision c) { Exit?.Invoke(c); }
    }

    /// <summary>
    /// Base of every hand held instrument. A tool is a rigid object with a non kinematic <see cref="Body"/> that the
    /// hands grab like anything else; it learns that it is held through the grab constraints' events.
    /// </summary>
    public abstract class SurgicalTool : MonoBehaviour
    {
        public static readonly List<SurgicalTool> All = new List<SurgicalTool>(8);
        static int _nextToolId = 1;

        public SurgicalToolKind Kind = SurgicalToolKind.Other;
        [Tooltip("Unique id written into blade sweeps and cut events. 0 = assigned automatically.")]
        public int ToolId;
        [Tooltip("The rigidbody the hands grab. Found on this GameObject or its children when empty.")]
        public Rigidbody Body;

        public bool IsHeld => Holder != null;
        public PhysicsHand Holder { get; private set; }
        /// <summary>Second hand holding the tool, if any.</summary>
        public PhysicsHand SecondHolder { get; private set; }
        public float HeldSince { get; private set; }

        public event Action<SurgicalTool, PhysicsHand> GrabbedBy;
        public event Action<SurgicalTool, PhysicsHand> ReleasedBy;

        protected CollisionRelay Relay { get; private set; }

        protected virtual void Awake()
        {
            if (Body == null) Body = GetComponent<Rigidbody>();
            if (Body == null) Body = GetComponentInChildren<Rigidbody>();
            if (ToolId == 0) ToolId = _nextToolId++;
            else if (ToolId >= _nextToolId) _nextToolId = ToolId + 1;
            if (Body != null && Body.gameObject != gameObject)
            {
                Relay = Body.GetComponent<CollisionRelay>();
                if (Relay == null) Relay = Body.gameObject.AddComponent<CollisionRelay>();
                Relay.Enter += OnBodyCollisionEnter;
                Relay.Stay += OnBodyCollisionStay;
                Relay.Exit += OnBodyCollisionExit;
            }
        }

        protected virtual void OnEnable()
        {
            if (!All.Contains(this)) All.Add(this);
            PhysicsGrabConstraint.AnyGrabbed += HandleGrabbed;
            PhysicsGrabConstraint.AnyReleased += HandleReleased;
            // Already held when enabled (for example after a scene reload of the tool).
            var active = PhysicsGrabConstraint.Active;
            for (int i = 0; i < active.Count; i++) if (active[i].IsGrabbing) HandleGrabbed(active[i]);
        }

        protected virtual void OnDisable()
        {
            All.Remove(this);
            PhysicsGrabConstraint.AnyGrabbed -= HandleGrabbed;
            PhysicsGrabConstraint.AnyReleased -= HandleReleased;
        }

        protected virtual void OnDestroy()
        {
            if (Relay != null)
            {
                Relay.Enter -= OnBodyCollisionEnter;
                Relay.Stay -= OnBodyCollisionStay;
                Relay.Exit -= OnBodyCollisionExit;
            }
        }

        void HandleGrabbed(PhysicsGrabConstraint c)
        {
            if (Body == null || c.GrabbedBody != Body) return;
            if (Holder == c.Hand || SecondHolder == c.Hand) return;
            if (Holder == null) { Holder = c.Hand; HeldSince = Time.time; }
            else if (SecondHolder == null) SecondHolder = c.Hand;
            else return;
            OnGrabbed(c.Hand);
            GrabbedBy?.Invoke(this, c.Hand);
        }

        void HandleReleased(PhysicsGrabConstraint c)
        {
            if (Body == null || c.GrabbedBody != Body) return;
            if (c.Hand == Holder) { Holder = SecondHolder; SecondHolder = null; }
            else if (c.Hand == SecondHolder) SecondHolder = null;
            else return;
            OnReleased(c.Hand);
            ReleasedBy?.Invoke(this, c.Hand);
        }

        public virtual void OnGrabbed(PhysicsHand hand) { }
        public virtual void OnReleased(PhysicsHand hand) { }

        // Collision callbacks reach the tool either directly (tool on the rigidbody's GameObject) or through the relay.
        void OnCollisionEnter(Collision c) { if (Body != null && Body.gameObject == gameObject) OnBodyCollisionEnter(c); }
        void OnCollisionStay(Collision c) { if (Body != null && Body.gameObject == gameObject) OnBodyCollisionStay(c); }
        void OnCollisionExit(Collision c) { if (Body != null && Body.gameObject == gameObject) OnBodyCollisionExit(c); }

        protected virtual void OnBodyCollisionEnter(Collision collision) { }
        protected virtual void OnBodyCollisionStay(Collision collision) { }
        protected virtual void OnBodyCollisionExit(Collision collision) { }

        /// <summary>Grip strength of the holding hand (0 when not held).</summary>
        public float HolderGrip => Holder != null ? Holder.GripStrength : 0f;
    }
}

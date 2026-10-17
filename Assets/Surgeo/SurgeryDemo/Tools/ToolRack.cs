using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Keeps the instruments available: every registered tool has a rest pose (its anchor transform, or where it was
    /// at Start). A tool that is not held and has fallen below <see cref="DropHeight"/> or drifted farther than
    /// <see cref="AwayDistance"/> from its slot for <see cref="ReturnAfterSeconds"/> is put back on the rack with zero
    /// velocity. <see cref="ReturnAll"/> resets every tool at once (procedure restart).
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Tool Rack")]
    public class ToolRack : MonoBehaviour
    {
        [Serializable]
        public class Slot
        {
            public SurgicalTool Tool;
            [Tooltip("Rest pose of the tool. Empty = where the tool is at Start.")]
            public Transform Anchor;
            [NonSerialized] public Vector3 RestPosition;
            [NonSerialized] public Quaternion RestRotation = Quaternion.identity;
            [NonSerialized] public bool Captured;
            [NonSerialized] public float AwaySeconds;
        }

        public List<Slot> Slots = new List<Slot>();
        [Tooltip("World height (m) below which a dropped tool returns to the rack.")]
        public float DropHeight = -0.5f;
        [Tooltip("Distance (m) from the slot beyond which a resting tool returns to the rack.")]
        public float AwayDistance = 2.5f;
        public float ReturnAfterSeconds = 2f;
        [Tooltip("Register every SurgicalTool in the scene at Start when the slot list is empty.")]
        public bool AutoRegisterSceneTools = true;

        public int ReturnCount { get; private set; }
        public event Action<ToolRack, SurgicalTool> ToolReturned;

        private void Start()
        {
            if (Slots.Count == 0 && AutoRegisterSceneTools)
            {
                var tools = FindObjectsByType<SurgicalTool>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                for (int i = 0; i < tools.Length; i++) Register(tools[i], null);
            }
            for (int i = 0; i < Slots.Count; i++) Capture(Slots[i]);
        }

        /// <summary>Adds a tool to the rack (no op when it is already registered).</summary>
        public Slot Register(SurgicalTool tool, Transform anchor)
        {
            if (tool == null) return null;
            for (int i = 0; i < Slots.Count; i++) if (Slots[i].Tool == tool) return Slots[i];
            var slot = new Slot { Tool = tool, Anchor = anchor };
            Slots.Add(slot);
            Capture(slot);
            return slot;
        }

        private static void Capture(Slot slot)
        {
            if (slot == null || slot.Tool == null || slot.Captured) return;
            Transform source = slot.Anchor != null ? slot.Anchor : ToolRoot(slot.Tool);
            slot.RestPosition = source.position;
            slot.RestRotation = source.rotation;
            slot.Captured = true;
        }

        private static Transform ToolRoot(SurgicalTool tool) => tool.Body != null ? tool.Body.transform : tool.transform;

        private void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                float dt = Time.fixedDeltaTime;
                for (int i = 0; i < Slots.Count; i++)
                {
                    Slot slot = Slots[i];
                    if (slot == null || slot.Tool == null) continue;
                    if (!slot.Captured) Capture(slot);
                    if (slot.Tool.IsHeld) { slot.AwaySeconds = 0f; continue; }
                    Transform root = ToolRoot(slot.Tool);
                    bool dropped = root.position.y < DropHeight;
                    bool away = Vector3.Distance(root.position, slot.RestPosition) > AwayDistance;
                    if (!dropped && !away) { slot.AwaySeconds = 0f; continue; }
                    slot.AwaySeconds += dt;
                    if (dropped || slot.AwaySeconds >= ReturnAfterSeconds) ReturnToSlot(slot);
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script ToolRack FixedUpdate", fcStart); }
        }

        /// <summary>Teleports the tool (every rigidbody under it, keeping their relative layout) to its rest pose and stops it.</summary>
        public void ReturnToSlot(Slot slot)
        {
            if (slot == null || slot.Tool == null) return;
            Capture(slot);
            Transform root = ToolRoot(slot.Tool);
            Quaternion deltaRot = slot.RestRotation * Quaternion.Inverse(root.rotation);
            Vector3 rootPos = root.position;
            var bodies = slot.Tool.GetComponentsInChildren<Rigidbody>(true);
            for (int i = 0; i < bodies.Length; i++)
            {
                Rigidbody rb = bodies[i];
                Vector3 rel = rb.transform.position - rootPos;
                Vector3 p = slot.RestPosition + deltaRot * rel;
                Quaternion q = deltaRot * rb.transform.rotation;
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
                rb.transform.SetPositionAndRotation(p, q);
                rb.position = p;
                rb.rotation = q;
            }
            if (bodies.Length == 0) slot.Tool.transform.SetPositionAndRotation(slot.RestPosition, slot.RestRotation);
            slot.AwaySeconds = 0f;
            ReturnCount++;
            ToolReturned?.Invoke(this, slot.Tool);
        }

        public void ReturnAll()
        {
            for (int i = 0; i < Slots.Count; i++) if (Slots[i] != null && Slots[i].Tool != null && !Slots[i].Tool.IsHeld) ReturnToSlot(Slots[i]);
        }
    }
}

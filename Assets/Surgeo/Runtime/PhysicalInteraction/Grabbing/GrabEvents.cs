using System;
using UnityEngine;

namespace Surgeo.Runtime
{
    public enum GraspType { None, Pinch, Tripod, Power, TwoHanded }

    public enum GrabReleaseReason { Opened, Slipped, JointBroke, TargetLost, Forced }

    /// <summary>Static grab notifications for loggers and procedure scripts. The GameObject is the grabbed rigidbody's or soft body's.</summary>
    public static class GrabEvents
    {
        public static event Action<PhysicsHand, GameObject, GraspType> OnGrabbed;
        public static event Action<PhysicsHand, GameObject, GraspType> OnReleased;

        internal static void RaiseGrabbed(PhysicsHand hand, GameObject target, GraspType type)
        {
            try { OnGrabbed?.Invoke(hand, target, type); }
            catch (Exception e) { Debug.LogException(e); }
        }

        internal static void RaiseReleased(PhysicsHand hand, GameObject target, GraspType type)
        {
            try { OnReleased?.Invoke(hand, target, type); }
            catch (Exception e) { Debug.LogException(e); }
        }
    }

    /// <summary>Owner ids for SoftBodyGrabConstraint attachments: unique per grabbing entity (hand, forceps jaw).</summary>
    public static class GrabOwnerIds
    {
        static int _next = 1;
        public static int Next() => _next++;
    }
}

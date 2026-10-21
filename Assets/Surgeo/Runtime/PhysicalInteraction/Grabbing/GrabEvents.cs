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
        static readonly bool Log = System.Environment.CommandLine.Contains("-surgeo-owner-log");

        /// <summary>A new hold owner id; with -surgeo-owner-log, which type asked for it is logged (to name the owners in hold reports).</summary>
        public static int Next()
        {
            int id = _next++;
            if (Log)
            {
                var m = new System.Diagnostics.StackFrame(1, false).GetMethod();
                UnityEngine.Debug.Log("[Surgeo] Hold owner " + id + ": " + (m != null && m.DeclaringType != null ? m.DeclaringType.FullName + "." + m.Name : "?") + ".");
            }
            return id;
        }
    }
}

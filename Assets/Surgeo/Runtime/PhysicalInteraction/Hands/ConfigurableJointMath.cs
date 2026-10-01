using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The target rotation helper from Unity's ConfigurableJoint examples (SetTargetRotationLocal), split into a pure
    /// function so it can be tested without a joint. The joint frame is defined by <c>axis</c> and <c>secondaryAxis</c>
    /// in the joint body's local space; the joint drives the body toward <paramref name="targetLocalRotation"/> where
    /// <paramref name="startLocalRotation"/> is the body's rotation relative to the connected body at joint creation.
    /// </summary>
    public static class ConfigurableJointMath
    {
        public static Quaternion TargetRotationLocal(Vector3 axis, Vector3 secondaryAxis, Quaternion targetLocalRotation, Quaternion startLocalRotation)
        {
            // Rotation expressed by the joint's axis and secondary axis.
            Vector3 right = axis;
            Vector3 forward = Vector3.Cross(axis, secondaryAxis).normalized;
            Vector3 up = Vector3.Cross(forward, right).normalized;
            if (forward.sqrMagnitude < 1e-8f || up.sqrMagnitude < 1e-8f) return Quaternion.identity;
            Quaternion worldToJointSpace = Quaternion.LookRotation(forward, up);

            // Joint space is the inverse of world space, so the normal rotation is inverted.
            Quaternion result = Quaternion.Inverse(worldToJointSpace);
            result *= Quaternion.Inverse(targetLocalRotation) * startLocalRotation;
            result *= worldToJointSpace;
            return result;
        }

        /// <summary>Applies <see cref="TargetRotationLocal"/> to a joint that is not configured in world space.</summary>
        public static void SetTargetRotationLocal(ConfigurableJoint joint, Quaternion targetLocalRotation, Quaternion startLocalRotation)
        {
            joint.targetRotation = TargetRotationLocal(joint.axis, joint.secondaryAxis, targetLocalRotation, startLocalRotation);
        }

        /// <summary>Rotation of <paramref name="body"/> relative to <paramref name="reference"/> (both world rotations).</summary>
        public static Quaternion Relative(Quaternion reference, Quaternion body) => Quaternion.Inverse(reference) * body;

        /// <summary>Shortest arc angular velocity (rad/s) that turns <paramref name="from"/> into <paramref name="to"/> in <paramref name="dt"/> seconds.</summary>
        public static Vector3 AngularVelocityToward(Quaternion from, Quaternion to, float dt)
        {
            Quaternion delta = to * Quaternion.Inverse(from);
            delta.ToAngleAxis(out float angle, out Vector3 axis);
            if (angle > 180f) angle -= 360f;
            if (Mathf.Abs(angle) < 1e-4f || float.IsNaN(axis.x) || axis.sqrMagnitude < 1e-8f || dt <= 0f) return Vector3.zero;
            return axis.normalized * (angle * Mathf.Deg2Rad / dt);
        }
    }
}

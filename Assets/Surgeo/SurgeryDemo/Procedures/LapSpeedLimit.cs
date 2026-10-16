using System.Collections.Generic;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// No particle of the bodies given leaves a physics step faster than MaxSpeed (world, m/s): the soft body's own speed
    /// clamp (SoftBodyObject.MaxVelocity, in its sim units), which is 10 m/s by default. Tissue under laparoscopic
    /// instruments moves at tens of mm/s; while the hook divided the peritoneum over Calot's triangle its free particles
    /// gained speed step after step up to 1.4 m/s and were drawn 20 to 58 mm apart from one frame to the next (jump probe,
    /// run j8v, step 10). -surgeo-lap-max-tissue-speed sets MaxSpeed (0: the default clamp).
    /// </summary>
    [DefaultExecutionOrder(-40)]
    public sealed class LapSpeedLimit : MonoBehaviour
    {
        public float MaxSpeed = 0.3f;
        public readonly List<System.Func<SoftBodyObject>> Bodies = new List<System.Func<SoftBodyObject>>();

        void FixedUpdate()
        {
            if (MaxSpeed <= 0f) return;
            foreach (var get in Bodies)
            {
                SoftBodyObject b = get();
                if (b == null) continue;
                b.MaxVelocity = MaxSpeed * b.WorldToSimScale;
            }
        }
    }
}

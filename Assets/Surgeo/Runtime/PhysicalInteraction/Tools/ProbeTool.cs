using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>A blunt probe: it only pushes. Reports the contact force estimate for logging and haptics.</summary>
    public class ProbeTool : SurgicalTool
    {
        float _impulseSum;
        int _contacts;

        /// <summary>Contact force estimate of the last step (N, from collision impulses).</summary>
        public float ContactForce { get; private set; }
        public int ContactCount { get; private set; }

        protected override void Awake()
        {
            base.Awake();
            Kind = SurgicalToolKind.Probe;
        }

        protected override void OnBodyCollisionStay(Collision collision)
        {
            _impulseSum += collision.impulse.magnitude;
            _contacts++;
        }

        protected override void OnBodyCollisionEnter(Collision collision)
        {
            _impulseSum += collision.impulse.magnitude;
            _contacts++;
        }

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                float dt = Time.fixedDeltaTime;
                ContactForce = dt > 0f ? _impulseSum / dt : 0f;
                ContactCount = _contacts;
                _impulseSum = 0f;
                _contacts = 0;
            }
            finally { Surgeo.Runtime.FrameCost.End("Script ProbeTool FixedUpdate", fcStart); }
        }
    }
}

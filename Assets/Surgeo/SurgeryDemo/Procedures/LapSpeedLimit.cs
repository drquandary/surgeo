using System.Collections.Generic;
using Surgeo.Core;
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

        [Tooltip("No particle that a grasp does not hold moves more than this (m) in one physics step, all rules of the step together (soft body step, strain limit, static boundary after the step); 0: off. Its speed leaving the step is held to the same. 1 mm a step (50 mm/s): a point drawn from rest can never change its motion by more than 2 mm between two frames at 30 fps.")]
        public float MaxStepMove = 0f;
        [Tooltip("The surgeon whose grasps' particles are left free (they go with the jaws).")]
        public LapSurgeonBase Surgeon;

        // Per step: the particles caught, the largest asked move (m) and where; per surgeon step, logged at its end.
        int _phase = -1, _caught, _steps, _stepsCaught;
        float _most;
        string _mostWhat = "";
        readonly List<SoftBodyObject> _bodies = new List<SoftBodyObject>();
        readonly List<Vec3[]> _before = new List<Vec3[]>();
        readonly List<(int owner, Transform point)> _holds = new List<(int, Transform)>(4);
        readonly HashSet<int> _grasps = new HashSet<int>();
        bool[] _free = new bool[0];

        void FixedUpdate()
        {
            if (MaxSpeed > 0f)
                foreach (var get in Bodies)
                {
                    SoftBodyObject b = get();
                    if (b == null) continue;
                    b.MaxVelocity = MaxSpeed * b.WorldToSimScale;
                }
        }

        /// <summary>Before the soft bodies' step (order 995): where every particle is.</summary>
        internal void Before()
        {
            if (MaxStepMove <= 0f) return;
            int phase = Surgeon != null ? Surgeon.PhaseIndex : -1;
            if (phase != _phase) { Flush(); _phase = phase; }
            _bodies.Clear();
            int i = 0;
            foreach (var get in Bodies)
            {
                SoftBodyObject b = get();
                if (b == null || b.State == null || b.ExternallyStepped) continue;
                int n = b.State.ParticleCount;
                if (_before.Count <= i) _before.Add(new Vec3[n]);
                if (_before[i].Length < n) _before[i] = new Vec3[n + n / 4];
                System.Array.Copy(b.State.Positions, _before[i], n);
                _bodies.Add(b);
                i++;
            }
        }

        /// <summary>After the step and its rules (order 1005): a move longer than MaxStepMove is cut back to it.</summary>
        internal void After()
        {
            if (MaxStepMove <= 0f || _bodies.Count == 0) return;
            _steps++;
            int caughtBefore = _caught;
            for (int i = 0; i < _bodies.Count; i++)
            {
                SoftBodyObject b = _bodies[i];
                if (b == null || b.State == null) continue;
                SoftBodyState s = b.State;
                int n = Mathf.Min(s.ParticleCount, _before[i].Length);
                if (_free.Length < s.ParticleCount) _free = new bool[s.ParticleCount + s.ParticleCount / 4];
                for (int p = 0; p < n; p++) _free[p] = true;
                if (Surgeon != null)
                {
                    Surgeon.HoldsOn(b, _holds);
                    _grasps.Clear();
                    foreach (var (owner, _) in _holds) _grasps.Add(owner);
                    if (_grasps.Count > 0)
                    {
                        var items = s.Attachments.Items;
                        for (int k = 0; k < s.Attachments.Count; k++)
                            if (_grasps.Contains(items[k].Owner) && items[k].Particle >= 0 && items[k].Particle < n) _free[items[k].Particle] = false;
                    }
                }
                float limit = MaxStepMove * b.WorldToSimScale, limit2 = limit * limit;
                float vmax = limit / Mathf.Max(1e-6f, Time.fixedDeltaTime);
                Vec3[] pos = s.Positions, vel = s.Velocities, was = _before[i];
                float[] inv = s.InvMass;
                for (int p = 0; p < n; p++)
                {
                    if (!_free[p] || (inv != null && p < inv.Length && inv[p] <= 0f)) continue;
                    Vec3 d = pos[p] - was[p];
                    float d2 = d.LengthSq;
                    if (d2 <= limit2) continue;
                    float len = Mathf.Sqrt(d2);
                    pos[p] = was[p] + d * (limit / len);
                    if (vel != null && p < vel.Length)
                    {
                        float v = vel[p].Length;
                        if (v > vmax) vel[p] = vel[p] * (vmax / v);
                    }
                    _caught++;
                    float mm = len / Mathf.Max(1e-9f, b.WorldToSimScale);
                    if (mm > _most) { _most = mm; _mostWhat = b.name + " particle " + p + " at " + Time.time.ToString("0.00") + " s"; }
                }
            }
            if (_caught > caughtBefore) _stepsCaught++;
        }

        void Flush()
        {
            if (_phase >= 0 && _steps > 0)
                Debug.Log("[Surgeo] Step move cap, step " + _phase + ": " + _stepsCaught + " of " + _steps + " physics steps caught a particle (" + _caught + " particle moves cut to " + (MaxStepMove * 1000f).ToString("0.0") + " mm)" + (_caught > 0 ? "; the largest asked " + (_most * 1000f).ToString("0.0") + " mm (" + _mostWhat + ")" : "") + ".");
            _caught = 0; _steps = 0; _stepsCaught = 0; _most = 0f; _mostWhat = "";
        }

        void OnDestroy() => Flush();
        void OnApplicationQuit() => Flush();
    }

    /// <summary>The step move cap's look before the soft bodies' step.</summary>
    [DefaultExecutionOrder(995)]
    public sealed class LapStepCapBefore : MonoBehaviour
    {
        public LapSpeedLimit Limit;
        void FixedUpdate() { if (Limit != null) Limit.Before(); }
    }

    /// <summary>The step move cap after the step, the strain limit and the static boundary after the step.</summary>
    [DefaultExecutionOrder(1005)]
    public sealed class LapStepCapAfter : MonoBehaviour
    {
        public LapSpeedLimit Limit;
        void FixedUpdate() { if (Limit != null) Limit.After(); }
    }
}

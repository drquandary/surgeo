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
        [Tooltip("Nor does its move in a step differ from its move in the step before by more than this (m); 0: off. A point going out and back (a hold's target flipping) changed its drawn motion by twice the move cap (run j17v, step 4: 3.4 mm under a 1 mm cap); held to 0.5 mm, its drawn motion changes by at most about 1.4 mm between two frames at 30 fps.")]
        public float MaxStepChange = 0f;
        [Tooltip("The fixed step (s) MaxStepMove and MaxStepChange are given for: a longer step scales the move cap by the ratio and the change cap by its square (the same speed and the same change of speed), so a 33 ms step does not slow the tissue to 30 mm/s under a 1 mm cap.")]
        public float ReferenceStep = 0.02f;

        /// <summary>The fixed step over ReferenceStep.</summary>
        float StepRatio => ReferenceStep > 0f ? Mathf.Max(1e-6f, Time.fixedDeltaTime) / ReferenceStep : 1f;
        [Tooltip("Nor do the passes before drawing (the static boundary's and the strain limit's late passes) move it more than this (m) from where the step left it; 0: off. Run j17v, step 6: under the step caps the static boundary's late pass still put a gall bladder particle out 4.6 mm before it was drawn, and the step after drew it back in.")]
        public float MaxLateMove = 0f;
        [Tooltip("The surgeon whose grasps' particles are left free (they go with the jaws) when FreeGrasps is set.")]
        public LapSurgeonBase Surgeon;
        [Tooltip("The particles a grasp holds are not capped. Off by default since run j17v (step 8: with the liver's lift the fundus grasp's particles, left free, were drawn 11 mm off their motion; the jaws move at 10 to 30 mm/s, under the cap).")]
        public bool FreeGrasps;
        [Tooltip("A particle held this stiffly (m/N; a point hold that is not a grasp) is capped against its hold's target: its move less the target's move in the step (0: capped as the others). Capped as the others, the cystic artery fell up to 10 mm behind its links' targets and lay up to 8.6 mm behind the lining (runs j25v and j26v, steps 8 and 10).")]
        // Off: with it on, the cystic artery was drawn with 3.3 to 5.6 mm jumps (run j28v, step 5; not seen with it off).
        public float FollowStiff = 0f;
        int _followed;
        int _stamp;
        readonly List<Vec3[]> _tNow = new List<Vec3[]>(), _tLast = new List<Vec3[]>(), _refLast = new List<Vec3[]>();
        readonly List<int[]> _tAt = new List<int[]>(), _tLastAt = new List<int[]>();

        // Per step: the particles caught, the largest asked move (m) and where; per surgeon step, logged at its end.
        int _phase = -1, _caught, _steps, _stepsCaught;
        float _most;
        string _mostWhat = "";
        readonly List<SoftBodyObject> _bodies = new List<SoftBodyObject>();
        readonly List<Vec3[]> _before = new List<Vec3[]>(), _beforeLast = new List<Vec3[]>();
        readonly List<int> _countLast = new List<int>();
        int _changed;
        readonly List<(int owner, Transform point)> _holds = new List<(int, Transform)>(4);
        readonly HashSet<int> _grasps = new HashSet<int>();
        bool[] _free = new bool[0];
        readonly List<int> _counts = new List<int>();
        readonly List<SoftBodyObject> _ids = new List<SoftBodyObject>();

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (MaxSpeed > 0f)
                    foreach (var get in Bodies)
                    {
                        SoftBodyObject b = get();
                        if (b == null) continue;
                        b.MaxVelocity = MaxSpeed * b.WorldToSimScale;
                    }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapSpeedLimit FixedUpdate", fcStart); }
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
                if (_before.Count <= i) { _before.Add(new Vec3[n]); _beforeLast.Add(new Vec3[n]); _countLast.Add(-1); }
                // Where it was before the step before (its move then: the step, its rules and the late passes since).
                var swap = _beforeLast[i]; _beforeLast[i] = _before[i]; _before[i] = swap;
                _countLast[i] = _counts.Count > i && ReferenceEquals(_ids.Count > i ? _ids[i] : null, b) ? _counts[i] : -1;
                if (_before[i].Length < n) _before[i] = new Vec3[n + n / 4];
                System.Array.Copy(b.State.Positions, _before[i], n);
                while (_counts.Count <= i) { _counts.Add(-1); _ids.Add(null); }
                _counts[i] = n; _ids[i] = b;
                _bodies.Add(b);
                i++;
            }
        }

        /// <summary>After the step and its rules (order 1005): a move longer than MaxStepMove is cut back to it.</summary>
        internal void After()
        {
            if (MaxStepMove <= 0f || _bodies.Count == 0) return;
            _steps++;
            // One stamp a physics step for every body (a stamp a body made the step before's never the one less).
            _stamp++;
            int caughtBefore = _caught;
            for (int i = 0; i < _bodies.Count; i++)
            {
                SoftBodyObject b = _bodies[i];
                if (b == null || b.State == null) continue;
                SoftBodyState s = b.State;
                int n = Mathf.Min(s.ParticleCount, _before[i].Length);
                if (_free.Length < s.ParticleCount) _free = new bool[s.ParticleCount + s.ParticleCount / 4];
                for (int p = 0; p < n; p++) _free[p] = true;
                if (Surgeon != null && FreeGrasps)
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
                float limit = MaxStepMove * StepRatio * b.WorldToSimScale, limit2 = limit * limit;
                // The stiff holds' targets now and a step ago: what the particle is asked to move with.
                while (_tNow.Count <= i) { _tNow.Add(new Vec3[0]); _tLast.Add(new Vec3[0]); _refLast.Add(new Vec3[0]); _tAt.Add(new int[0]); _tLastAt.Add(new int[0]); }
                if (_tNow[i].Length < n)
                {
                    int m = n + n / 4;
                    _tNow[i] = new Vec3[m]; _tLast[i] = new Vec3[m]; _refLast[i] = new Vec3[m]; _tAt[i] = new int[m]; _tLastAt[i] = new int[m];
                }
                Vec3[] tNow = _tNow[i], tLast = _tLast[i], refLast = _refLast[i];
                int[] tAt = _tAt[i], tLastAt = _tLastAt[i];
                if (FollowStiff > 0f)
                {
                    if (Surgeon != null && !FreeGrasps) { Surgeon.HoldsOn(b, _holds); _grasps.Clear(); foreach (var (owner, _) in _holds) _grasps.Add(owner); }
                    var items = s.Attachments.Items;
                    for (int k = 0; k < s.Attachments.Count; k++)
                    {
                        int q = items[k].Particle;
                        if (q < 0 || q >= n || items[k].Mode != AttachmentMode.Point || items[k].Compliance > FollowStiff || _grasps.Contains(items[k].Owner)) continue;
                        if (tAt[q] == _stamp) continue;
                        tAt[q] = _stamp;
                        tNow[q] = items[k].Target;
                    }
                }
                Vec3[] pos = s.Positions, vel = s.Velocities, was = _before[i], last = _beforeLast[i];
                float[] inv = s.InvMass;
                bool lastKnown = _countLast[i] == s.ParticleCount && last.Length >= n;
                float change = MaxStepChange * StepRatio * StepRatio * b.WorldToSimScale, change2 = change * change;
                float dt = Mathf.Max(1e-6f, Time.fixedDeltaTime);
                for (int p = 0; p < n; p++)
                {
                    if (!_free[p] || (inv != null && p < inv.Length && inv[p] <= 0f)) continue;
                    // Against its stiff hold's target's move in the step, when it has one (else nothing).
                    bool follows = tAt[p] == _stamp && tLastAt[p] > 0 && tLastAt[p] == _stamp - 1;
                    Vec3 r = follows ? tNow[p] - tLast[p] : new Vec3(0f, 0f, 0f);
                    Vec3 rHad = refLast[p];
                    refLast[p] = r;
                    if (tAt[p] == _stamp) { tLast[p] = tNow[p]; tLastAt[p] = _stamp; }
                    if (follows) _followed++;
                    Vec3 d = pos[p] - was[p] - r;
                    Vec3 asked = d;
                    bool cut = false;
                    if (change > 0f && lastKnown)
                    {
                        Vec3 had = was[p] - last[p] - rHad;
                        Vec3 dd = d - had;
                        float c2 = dd.LengthSq;
                        if (c2 > change2) { d = had + dd * (change / Mathf.Sqrt(c2)); cut = true; _changed++; }
                    }
                    float d2 = d.LengthSq;
                    if (d2 > limit2) { d = d * (limit / Mathf.Sqrt(d2)); cut = true; }
                    if (!cut) continue;
                    d = d + r;
                    pos[p] = was[p] + d;
                    if (vel != null && p < vel.Length) vel[p] = d * (1f / dt);
                    _caught++;
                    float mm = asked.Length / Mathf.Max(1e-9f, b.WorldToSimScale);
                    if (mm > _most) { _most = mm; _mostWhat = b.name + " particle " + p + " at " + Time.time.ToString("0.00") + " s"; }
                }
            }
            if (_caught > caughtBefore) _stepsCaught++;
            if (MaxLateMove > 0f) Keep();
        }

        // Where the last step (or the last late pass) left each particle, for the late cap.
        readonly List<Vec3[]> _left = new List<Vec3[]>();
        readonly List<int> _leftCount = new List<int>();
        int _late, _lateFrames;
        float _lateMost;

        void Keep()
        {
            for (int i = 0; i < _bodies.Count; i++)
            {
                SoftBodyObject b = _bodies[i];
                if (b == null || b.State == null) continue;
                int n = b.State.ParticleCount;
                while (_left.Count <= i) { _left.Add(new Vec3[0]); _leftCount.Add(-1); }
                if (_left[i].Length < n) _left[i] = new Vec3[n + n / 4];
                System.Array.Copy(b.State.Positions, _left[i], n);
                _leftCount[i] = n;
            }
        }

        /// <summary>Before drawing (LateUpdate, after the late passes): a late move longer than MaxLateMove is cut back to it.</summary>
        internal void Late()
        {
            if (MaxLateMove <= 0f || MaxStepMove <= 0f) return;
            bool any = false;
            for (int i = 0; i < _bodies.Count && i < _left.Count; i++)
            {
                SoftBodyObject b = _bodies[i];
                if (b == null || b.State == null || _leftCount[i] != b.State.ParticleCount) continue;
                SoftBodyState s = b.State;
                int n = s.ParticleCount;
                if (_free.Length < n) _free = new bool[n + n / 4];
                for (int p = 0; p < n; p++) _free[p] = true;
                if (Surgeon != null && FreeGrasps)
                {
                    Surgeon.HoldsOn(b, _holds);
                    _grasps.Clear();
                    foreach (var (owner, _) in _holds) _grasps.Add(owner);
                    var items = s.Attachments.Items;
                    if (_grasps.Count > 0)
                        for (int k = 0; k < s.Attachments.Count; k++)
                            if (_grasps.Contains(items[k].Owner) && items[k].Particle >= 0 && items[k].Particle < n) _free[items[k].Particle] = false;
                }
                float limit = MaxLateMove * b.WorldToSimScale, limit2 = limit * limit;
                Vec3[] pos = s.Positions, left = _left[i];
                float[] inv = s.InvMass;
                for (int p = 0; p < n; p++)
                {
                    if (!_free[p] || (inv != null && p < inv.Length && inv[p] <= 0f)) { left[p] = pos[p]; continue; }
                    Vec3 d = pos[p] - left[p];
                    float d2 = d.LengthSq;
                    if (d2 > limit2)
                    {
                        float len = Mathf.Sqrt(d2);
                        pos[p] = left[p] + d * (limit / len);
                        _late++;
                        any = true;
                        float mm = len / Mathf.Max(1e-9f, b.WorldToSimScale);
                        if (mm > _lateMost) _lateMost = mm;
                    }
                    left[p] = pos[p];
                }
                // Drawn as it is now: the soft bodies' step uploads its mesh before the rules after it (the strain limit, the
                // static boundary, the step cap) and the late passes upload only when they move something, so what was drawn
                // and what the jump probe looks at could differ.
                if (b.Renderer != null) b.Renderer.Apply(s);
            }
            if (any) _lateFrames++;
        }

        void Flush()
        {
            if (_phase >= 0 && _steps > 0)
                Debug.Log("[Surgeo] Step move cap, step " + _phase + ": " + _stepsCaught + " of " + _steps + " physics steps caught a particle (" + _caught + " particle moves cut to " + (MaxStepMove * StepRatio * 1000f).ToString("0.0") + " mm or to " + (MaxStepChange * StepRatio * StepRatio * 1000f).ToString("0.0") + " mm from the step before's, " + _changed + " of them by the change; particle steps capped against a stiff hold's target " + _followed + ")" + (_caught > 0 ? "; the largest asked " + (_most * 1000f).ToString("0.0") + " mm (" + _mostWhat + ")" : "") + (MaxLateMove > 0f ? "; before drawing " + _lateFrames + " frames cut " + _late + " late moves to " + (MaxLateMove * 1000f).ToString("0.0") + " mm (the largest asked " + (_lateMost * 1000f).ToString("0.0") + " mm)" : "") + ".");
            _late = 0; _lateFrames = 0; _lateMost = 0f;
            _caught = 0; _changed = 0; _followed = 0; _steps = 0; _stepsCaught = 0; _most = 0f; _mostWhat = "";
        }

        void OnDestroy() => Flush();
        void OnApplicationQuit() => Flush();
    }

    /// <summary>The step move cap's look before the soft bodies' step.</summary>
    [DefaultExecutionOrder(995)]
    public sealed class LapStepCapBefore : MonoBehaviour
    {
        public LapSpeedLimit Limit;
        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            { if (Limit != null) Limit.Before();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapSpeedLimit FixedUpdate", fcStart); }
        }
    }

    /// <summary>The late cap: after the late passes (the strain limit's at 1001), before the jump probe's drawn look (1010).</summary>
    [DefaultExecutionOrder(1005)]
    public sealed class LapStepCapLate : MonoBehaviour
    {
        public LapSpeedLimit Limit;
        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            { if (Limit != null) Limit.Late();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapSpeedLimit LateUpdate", fcStart); }
        }
    }

    /// <summary>The step move cap after the step, the strain limit and the static boundary after the step.</summary>
    [DefaultExecutionOrder(1005)]
    public sealed class LapStepCapAfter : MonoBehaviour
    {
        public LapSpeedLimit Limit;
        void FixedUpdate() { if (!SoftBodyManager.Overlap) OnSoftBodyStep(); }
        void OnEnable() { if (SoftBodyManager.Overlap) SoftBodyManager.AddAfterStep(1005, OnSoftBodyStep); }
        void OnDisable() => SoftBodyManager.RemoveAfterStep(OnSoftBodyStep);
        /// <summary>After the soft bodies' step: in FixedUpdate, or after the overlapped step's finish (SoftBodyManager.Overlap).</summary>
        void OnSoftBodyStep()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            { if (Limit != null) Limit.After();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapSpeedLimit FixedUpdate", fcStart); }
        }
    }
}

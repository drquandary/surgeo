using System.Collections.Generic;
using System.Text;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// One boss per particle: no stiff hold (a grasp, a bed) keeps a particle where the static boundary would put it out of
    /// the anatomy. Each fixed step, after every hold has set its targets and before the soft body step, each stiff hold's
    /// target on the guarded body that lies deeper in a static organ, or behind the lining, than its particle lay there as
    /// built is put out where the boundary would put the particle, and Extra farther (LapStaticBoundary.HoldPlace). The
    /// hold, the lining contact and the boundary then ask for one place. Found by the stretch trace (s1b, 2026-10-14): the
    /// fundus grasper's targets lay 15 to 16 mm behind the lining; the lining contact put the particles out, the grasp drew
    /// them back, and the edges round them were 15 to 17 mm over rest from step 8 to step 14.
    /// Optional (Yield, metres; 0 off): a stiff hold that is not a grasp (a bed) gives way past Yield: its target is drawn
    /// to Yield from the particle (the grasps' pull is not fought by the bed to the full; the bed takes its place again when
    /// the pull stops, as its targets are set again every step).
    /// Logs start with "[Surgeo] Hold guard".
    /// </summary>
    [DefaultExecutionOrder(990)]
    public sealed class LapHoldGuard : MonoBehaviour
    {
        public LapSurgeonBase Surgeon;
        public System.Func<SoftBodyObject> Body;
        public string BodyName = "the body";
        [Tooltip("Holds at this compliance (m/N) or stiffer are guarded (the grasps 1e-6, the bed 1e-5; not the rest support).")]
        public float StiffCompliance = 1e-4f;
        [Tooltip("A target put out goes this far (m) more out of the anatomy than the boundary's margin (the particle's own radius is about 1 mm).")]
        public float Extra = 0.0015f;
        [Tooltip("A stiff hold that is not a grasp gives way past this far (m) from its particle (0: never).")]
        public float Yield = 0f;
        [Tooltip("Only holds at this compliance (m/N) or stiffer give way (the bed; not the rest support).")]
        public float YieldCompliance = 1e-4f;
        [Tooltip("One target per particle: a softer hold on a particle a stiffer hold also holds (the rest support on a bed particle) is given the stiffer one's target, so the two never pull it two ways.")]
        public bool OneTarget;
        [Tooltip("A stiff hold that is not a grasp (a bed) whose target would have to go out farther than this (m) holds its particle where it is instead (0: never).")]
        public float HoldWhereFar = 0f;
        [Tooltip("A target within this (m) of the one last looked at, its particle within 1 mm of where it was, takes the last answer moved with it (within CacheSteps steps, the anatomy near it not moved).")]
        public float SameTarget = 0.0002f;
        [Tooltip("Holds softer than this (m/N; the rest support) keep an answer within SoftSame (m) and for SoftCacheSteps steps.")]
        public float SoftCompliance = 1e-3f;
        public float SoftSame = 0.001f;
        public int SoftCacheSteps = 30;
        [Tooltip("At most this many soft holds' answers a step are looked at again because the anatomy near them moved (0: all).")]
        public int SoftBudget = 150;
        [Tooltip("At most this many of the other holds' answers a step are looked at again because the anatomy near them moved (0: all); the rest keep theirs until they age (CacheSteps).")]
        public int StiffBudget = 300;
        int _softKept, _stiffKept;
        long _placeTicks;
        int _places, _placesSoft, _whyNew, _whyOld, _whyTarget, _whyParticle;

        int _phase = -1;
        int _moved, _yielded, _frames, _copied;
        int[] _boss;
        float _most, _mostYield;
        string _mostWhat = "";
        readonly Dictionary<int, int> _byOwner = new Dictionary<int, int>();
        int _hereOut;
        readonly HashSet<int> _grasps = new HashSet<int>();
        Dictionary<long, Vec3> _offsetPrev = new Dictionary<long, Vec3>(), _offsetNow = new Dictionary<long, Vec3>();
        readonly List<(int owner, Transform point)> _holds = new List<(int, Transform)>(4);
        bool _logged;
        string _costName;

        // Per attachment: the target last looked at, the answer, when (fixed steps), where its particle was and the static
        // anatomy's moved count then; kept CacheSteps steps, and only while neither the particle nor the anatomy near the
        // target moved (kept while the clip applier pushed the hilum's vessels over held places, the answers were stale,
        // run m7, step 12).
        const int CacheSteps = 10;
        Vec3[] _cacheIn = new Vec3[0], _cacheOut = new Vec3[0], _cacheAt = new Vec3[0];
        bool[] _cacheMoved = new bool[0];
        int[] _cacheStep = new int[0], _cacheSerial = new int[0];
        long[] _cacheKey = new long[0];
        int _step, _stale, _far;
        float _mostFar;

        void GrowCache(int capacity)
        {
            int c = Mathf.Max(capacity, _cacheIn.Length * 2);
            System.Array.Resize(ref _cacheIn, c); System.Array.Resize(ref _cacheOut, c); System.Array.Resize(ref _cacheMoved, c);
            System.Array.Resize(ref _cacheStep, c); System.Array.Resize(ref _cacheKey, c);
            System.Array.Resize(ref _cacheAt, c); System.Array.Resize(ref _cacheSerial, c);
        }

        void FixedUpdate()
        {
            if (Surgeon == null || Body == null) return;
            _step++;
            if (Surgeon.PhaseIndex != _phase) { Flush(); _phase = Surgeon.PhaseIndex; }
            LapStaticBoundary boundary = Surgeon.Boundary;
            SoftBodyObject body = Body();
            if (body == null || body.State == null || body.ExternallyStepped) return;
            bool guard = boundary != null && boundary.isActiveAndEnabled;
            if (!guard && Yield <= 0f && !OneTarget) return;
            if (!_logged)
            {
                _logged = true;
                Debug.Log("[Surgeo] Hold guard: on for " + BodyName + ": no hold at " + StiffCompliance.ToString("0e0") + " m/N or stiffer keeps a particle where the static boundary puts it out (" + (Extra * 1000f).ToString("0.0") + " mm more)" + (Yield > 0f ? "; a stiff hold that is not a grasp gives way past " + (Yield * 1000f).ToString("0.0") + " mm" : "") + (OneTarget ? "; a softer hold on a particle a stiffer one holds takes the stiffer one's target" : "") + (guard ? "" : "; the boundary is off, the targets are not put out") + ".");
            }
            long cost = FrameCost.Begin();
            SoftBodyState s = body.State;
            Matrix4x4 toWorld = body.SimToWorld, toSim = body.WorldToSim;
            Surgeon.HoldsOn(body, _holds);
            _grasps.Clear();
            foreach (var (owner, _) in _holds) _grasps.Add(owner);
            // A grasp's targets move with its jaws from where they are: what the guard put out last step is taken off first
            // (its offset), so the grasp's cloud keeps its shape and the guard does not pile up (two pouch targets 0.58 mm
            // apart at rest had come 11.6 mm apart, run s3i, step 14).
            var swap = _offsetPrev; _offsetPrev = _offsetNow; _offsetNow = swap; _offsetNow.Clear();
            float yieldSim = Yield * body.WorldToSimScale;
            float nearSim = 0.001f * body.WorldToSimScale;
            float sameSim = SameTarget * body.WorldToSimScale, softSameSim = SoftSame * body.WorldToSimScale;
            int softBudget = SoftBudget > 0 ? SoftBudget : int.MaxValue, stiffBudget = StiffBudget > 0 ? StiffBudget : int.MaxValue;
            var items = s.Attachments.Items;
            float[] inv = s.InvMass;
            Vec3[] pos = s.Positions;
            int moved = 0;
            // What the non grasp holds asked for, given back after the step (Restore).
            _restore.Clear();
            _restoreBody = Restoring ? body : null;
            if (Restoring)
            {
                if (_asked.Length < s.Attachments.Count) _asked = new Vec3[s.Attachments.Capacity];
                for (int k = 0; k < s.Attachments.Count; k++) _asked[k] = items[k].Target;
            }
            for (int k = 0; k < s.Attachments.Count; k++)
            {
                if (items[k].Compliance > StiffCompliance || items[k].Mode != AttachmentMode.Point) continue;
                int q = items[k].Particle;
                if (q < 0 || q >= s.ParticleCount || (inv != null && q < inv.Length && inv[q] <= 0f)) continue;
                long key = ((long)items[k].Owner << 32) | (uint)q;
                bool grasp = _grasps.Contains(items[k].Owner);
                if (grasp && _offsetPrev.TryGetValue(key, out Vec3 had)) items[k].Target -= had;
                Vec3 wanted = items[k].Target;
                if (guard)
                {
                    // The same target as a few steps ago, its particle where it was and the anatomy near it not moved since (a
                    // bed's place on an organ that has not moved): the same answer.
                    // The same within SameTarget (the rest support's places follow the body's fit and move a little every
                    // step: asked again each step, the guard cost 3 to 5 s a frame in step 10, run j18v): the answer moved
                    // with the target.
                    // A soft hold (the rest support) keeps its answer longer and within more (its 5000 places were most
                    // of the guard's 4 s a frame in step 12, run j19v).
                    bool soft = items[k].Compliance > SoftCompliance;
                    float sSim = soft ? softSameSim : sameSim, nSim = soft ? softSameSim : nearSim;
                    bool known = k < _cacheIn.Length && _cacheStep[k] > 0 && _cacheKey[k] == key;
                    bool young = known && _step - _cacheStep[k] < (soft ? SoftCacheSteps : CacheSteps);
                    bool near = young && (items[k].Target - _cacheIn[k]).LengthSq <= sSim * sSim;
                    bool same = near && (pos[q] - _cacheAt[k]).LengthSq <= nSim * nSim;
                    // Why an answer is worked out again (for the cost line at the end of the step).
                    if (!known) _whyNew++; else if (!young) _whyOld++; else if (!near) _whyTarget++; else if (!same) _whyParticle++;
                    Vector3 w = Vector3.zero;
                    bool wKnown = false;
                    if (same && boundary.MovedSerial != _cacheSerial[k])
                    {
                        w = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(items[k].Target));
                        wKnown = true;
                        Vector3 at = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[q]));
                        if (boundary.MovedSince(_cacheSerial[k], w, (w - at).magnitude + 0.005f, soft ? SoftSame : SameTarget))
                        {
                            // A soft hold's answer is looked at again within a budget a step (the anatomy round the
                            // gall bladder moved every step while the liver was lifted: about 500 of the support's answers
                            // a step were looked at again, run j21v, step 8); the others keep theirs a while longer.
                            // The other holds (the beds) likewise: the pushed portal veins moved near the gall bladder's
                            // beds every step and about 740 of their answers a step were looked at again, 356 s of the
                            // guard in step 10, run j23v.
                            if (soft && softBudget <= 0) _softKept++;
                            else if (!soft && stiffBudget <= 0) _stiffKept++;
                            else { same = false; _stale++; if (soft) softBudget--; else stiffBudget--; }
                        }
                    }
                    if (same)
                    {
                        if (_cacheMoved[k]) { items[k].Target = _cacheOut[k] + (items[k].Target - _cacheIn[k]); moved++; }
                    }
                    else
                    {
                        if (!wKnown) w = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(items[k].Target));
                        Vector3 was = w;
                        Vec3 inSim = items[k].Target;
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        bool put = boundary.HoldPlace(body, q, ref w, Extra);
                        _placeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                        _places++;
                        if (soft) _placesSoft++;
                        // A bed's place deep in the anatomy (an organ pushed over it): put out, it lay up to 40 mm from its
                        // place and drew its particle that far from its neighbours (run m8, step 12); the bed holds the
                        // particle where it is (kept out by the boundary) until its place is clear again.
                        // From HoldWhereFar to twice it the answer goes over from the place put out to where the particle is
                        // (a step between the two at HoldWhereFar flipped support targets 3 to 4 mm from one physics step to
                        // the next, and their particles with them, runs j16v and j17v, steps 4 and 5).
                        if (put && HoldWhereFar > 0f && !grasp && (w - was).magnitude > HoldWhereFar)
                        {
                            float over = Mathf.Clamp01(((w - was).magnitude - HoldWhereFar) / HoldWhereFar);
                            // Where the particle is, put out of the anatomy itself: held where it was, a particle of the
                            // cystic artery 7.9 mm behind the lining was held there (the bed's place 5 mm deep or more,
                            // 2099 times, run j30v, step 9), and the boundary's put-outs drawn back. No Extra: put out
                            // Extra farther, the particle came out past the surface and went back in, step after step (2.3
                            // mm moves of the gall bladder each step, 361 of them, run j31v, step 4; suspected).
                            Vec3 here = pos[q];
                            Vector3 hw = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(here));
                            if (boundary.HoldPlace(body, q, ref hw, 0f)) { here = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(hw)); _hereOut++; }
                            items[k].Target = over >= 1f ? here : Vec3.Lerp(CoreConvert.ToVec3(toSim.MultiplyPoint3x4(w)), here, over);
                            _far++;
                            float fd = (w - was).magnitude;
                            if (fd > _mostFar) _mostFar = fd;
                        }
                        else if (put) items[k].Target = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(w));
                        if (k >= _cacheIn.Length) GrowCache(s.Attachments.Capacity);
                        _cacheIn[k] = inSim; _cacheOut[k] = items[k].Target; _cacheMoved[k] = put; _cacheStep[k] = _step; _cacheKey[k] = key;
                        _cacheAt[k] = pos[q]; _cacheSerial[k] = boundary.MovedSerial;
                        if (put)
                        {
                            moved++;
                            int o = items[k].Owner;
                            _byOwner[o] = (_byOwner.TryGetValue(o, out int c) ? c : 0) + 1;
                            float d = (w - was).magnitude;
                            if (d > _most) { _most = d; _mostWhat = "o" + o + " particle " + q; }
                        }
                    }
                }
                if (grasp)
                {
                    // Each target put out on its own (moved out together by the largest move, some went into other anatomy
                    // and the boundary drew their particles 18 mm off them, run m4, step 12); the edges this stretches
                    // between grasped particles are left to the late pass, which moves grasped particles too.
                    Vec3 off = items[k].Target - wanted;
                    if (off.LengthSq > 0f) _offsetNow[key] = off;
                }
                if (Yield > 0f && items[k].Compliance <= YieldCompliance && !grasp)
                {
                    Vec3 off = items[k].Target - pos[q];
                    float len = off.Length;
                    if (len > yieldSim)
                    {
                        items[k].Target = pos[q] + off * (yieldSim / len);
                        _yielded++;
                        float mm = (len - yieldSim) / Mathf.Max(1e-9f, body.WorldToSimScale);
                        if (mm > _mostYield) _mostYield = mm;
                    }
                }
            }
            if (OneTarget)
            {
                // The stiffest point hold of each particle is its boss; every softer one takes its target.
                int n = s.ParticleCount, count = s.Attachments.Count;
                if (_boss == null || _boss.Length < n) _boss = new int[n + n / 4];
                for (int i = 0; i < n; i++) _boss[i] = -1;
                for (int k = 0; k < count; k++)
                {
                    if (items[k].Mode != AttachmentMode.Point) continue;
                    int q = items[k].Particle;
                    if (q < 0 || q >= n) continue;
                    int b = _boss[q];
                    if (b < 0 || items[k].Compliance < items[b].Compliance) _boss[q] = k;
                }
                for (int k = 0; k < count; k++)
                {
                    if (items[k].Mode != AttachmentMode.Point) continue;
                    int q = items[k].Particle;
                    if (q < 0 || q >= n) continue;
                    int b = _boss[q];
                    if (b < 0 || b == k || items[k].Compliance <= items[b].Compliance) continue;
                    items[k].Target = items[b].Target;
                    _copied++;
                }
            }
            if (Restoring)
                for (int k = 0; k < s.Attachments.Count; k++)
                {
                    if (items[k].Target == _asked[k] || _grasps.Contains(items[k].Owner)) continue;
                    _restore.Add((k, items[k].Owner, items[k].Particle, _asked[k], items[k].Target));
                }
            _moved += moved;
            _frames++;
            FrameCost.End(_costName ??= "Hold guard (" + BodyName + ")", cost);
        }

        [Tooltip("The targets of holds that are not grasps (a bed, the rest support, a sheet's anchors) are given back after the step: their owners and the blends that move them never see the guard's answer as a place they set (taken as one, BlendFollow shifted a gall bladder support target by the table tilt's shift once more each time the guard put it out, and its particle popped 3 to 4 mm: jump probe, run j15v, steps 4 and 5).")]
        public bool Restoring;
        readonly List<(int k, int owner, int particle, Vec3 asked, Vec3 written)> _restore = new List<(int, int, int, Vec3, Vec3)>();
        Vec3[] _asked = new Vec3[0];
        SoftBodyObject _restoreBody;

        /// <summary>After the step (LapHoldGuardRestore): the non grasp holds' targets the guard changed are given back.</summary>
        internal void Restore()
        {
            SoftBodyObject body = _restoreBody;
            if (body == null || body.State == null || _restore.Count == 0) { _restore.Clear(); return; }
            SoftBodyState s = body.State;
            var items = s.Attachments.Items;
            foreach (var (k, owner, particle, asked, written) in _restore)
                if (k < s.Attachments.Count && items[k].Owner == owner && items[k].Particle == particle && items[k].Target == written) items[k].Target = asked;
            _restore.Clear();
        }

        void Flush()
        {
            if (_phase >= 0 && (_moved > 0 || _yielded > 0 || _copied > 0))
            {
                var sb = new StringBuilder("[Surgeo] Hold guard, step ").Append(_phase).Append(": ");
                sb.Append("hold targets put out of the static anatomy ").Append(_moved).Append(" times in ").Append(_frames).Append(" fixed steps (answers looked at again as the anatomy near them moved ").Append(_stale).Append(", soft holds' kept past the budget ").Append(_softKept).Append(", others kept past theirs ").Append(_stiffKept).Append(')');
                sb.Append("; places worked out ").Append(_places).Append(" (soft ").Append(_placesSoft).Append(") in ").Append((_placeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0")).Append(" ms, as new ").Append(_whyNew).Append(", old ").Append(_whyOld).Append(", target moved ").Append(_whyTarget).Append(", particle moved ").Append(_whyParticle);
                if (_moved > 0)
                {
                    sb.Append(" (the most ").Append((_most * 1000f).ToString("0.0")).Append(" mm, ").Append(_mostWhat).Append("; by owner");
                    foreach (var kv in _byOwner) sb.Append(" o").Append(kv.Key).Append(' ').Append(kv.Value);
                    sb.Append(')');
                }
                if (HoldWhereFar > 0f) sb.Append("; beds holding their particle where it is, their place more than ").Append((HoldWhereFar * 1000f).ToString("0.0")).Append(" mm deep, ").Append(_far).Append(" times (the deepest ").Append((_mostFar * 1000f).ToString("0.0")).Append(" mm; where the particle is put out first ").Append(_hereOut).Append(")");
                if (OneTarget) sb.Append("; softer holds given their particle's stiffest hold's target ").Append(_copied).Append(" times");
                if (Yield > 0f) sb.Append("; bed and other stiff holds given way ").Append(_yielded).Append(" times (the most ").Append((_mostYield * 1000f).ToString("0.0")).Append(" mm past ").Append((Yield * 1000f).ToString("0.0")).Append(" mm)");
                Debug.Log(sb.Append('.').ToString());
            }
            _moved = 0; _yielded = 0; _frames = 0; _copied = 0; _stale = 0; _softKept = 0; _stiffKept = 0; _far = 0; _hereOut = 0; _placeTicks = 0; _places = 0; _placesSoft = 0; _whyNew = 0; _whyOld = 0; _whyTarget = 0; _whyParticle = 0; _mostFar = 0f; _most = 0f; _mostYield = 0f; _mostWhat = "";
            _byOwner.Clear();
        }

        void OnDisable() => Flush();
    }

    /// <summary>The hold guards' targets given back after the step and the probes (order 1006).</summary>
    [DefaultExecutionOrder(1007)]
    public sealed class LapHoldGuardRestore : MonoBehaviour
    {
        void FixedUpdate()
        {
            foreach (LapHoldGuard g in GetComponents<LapHoldGuard>()) if (g.Restoring) g.Restore();
        }
    }
}

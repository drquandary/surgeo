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

        int _phase = -1;
        int _moved, _yielded, _frames, _copied;
        int[] _boss;
        float _most, _mostYield;
        string _mostWhat = "";
        readonly Dictionary<int, int> _byOwner = new Dictionary<int, int>();
        readonly HashSet<int> _grasps = new HashSet<int>();
        Dictionary<long, Vec3> _offsetPrev = new Dictionary<long, Vec3>(), _offsetNow = new Dictionary<long, Vec3>();
        readonly List<int> _graspIdx = new List<int>(256);
        readonly Dictionary<int, Vec3> _ownerShift = new Dictionary<int, Vec3>();
        readonly List<(int owner, Transform point)> _holds = new List<(int, Transform)>(4);
        bool _logged;

        // Per attachment: the target last looked at, the answer, and when (fixed steps); kept CacheSteps steps.
        const int CacheSteps = 10;
        Vec3[] _cacheIn = new Vec3[0], _cacheOut = new Vec3[0];
        bool[] _cacheMoved = new bool[0];
        int[] _cacheStep = new int[0];
        long[] _cacheKey = new long[0];
        int _step;

        void GrowCache(int capacity)
        {
            int c = Mathf.Max(capacity, _cacheIn.Length * 2);
            System.Array.Resize(ref _cacheIn, c); System.Array.Resize(ref _cacheOut, c); System.Array.Resize(ref _cacheMoved, c);
            System.Array.Resize(ref _cacheStep, c); System.Array.Resize(ref _cacheKey, c);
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
            var items = s.Attachments.Items;
            float[] inv = s.InvMass;
            Vec3[] pos = s.Positions;
            int moved = 0;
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
                    // The same target as a few steps ago (a bed's place on an organ that has not moved): the same answer.
                    if (k < _cacheIn.Length && _cacheStep[k] > 0 && _step - _cacheStep[k] < CacheSteps && _cacheKey[k] == key && _cacheIn[k] == items[k].Target)
                    {
                        if (_cacheMoved[k]) { items[k].Target = _cacheOut[k]; moved++; }
                    }
                    else
                    {
                        Vector3 w = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(items[k].Target));
                        Vector3 was = w;
                        Vec3 inSim = items[k].Target;
                        bool put = boundary.HoldPlace(body, q, ref w, Extra);
                        if (put) items[k].Target = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(w));
                        if (k >= _cacheIn.Length) GrowCache(s.Attachments.Capacity);
                        _cacheIn[k] = inSim; _cacheOut[k] = items[k].Target; _cacheMoved[k] = put; _cacheStep[k] = _step; _cacheKey[k] = key;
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
                    // A grasp's targets go out together: by the largest move any of them needs (put out one by one, two
                    // fundus targets 0.96 mm apart at rest came 24 mm apart, run m3, step 12).
                    Vec3 off = items[k].Target - wanted;
                    items[k].Target = wanted;
                    _graspIdx.Add(k);
                    int o = items[k].Owner;
                    if (!_ownerShift.TryGetValue(o, out Vec3 most) || off.LengthSq > most.LengthSq) _ownerShift[o] = off;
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
            foreach (int k in _graspIdx)
            {
                Vec3 shift = _ownerShift[items[k].Owner];
                if (shift.LengthSq <= 0f) continue;
                items[k].Target += shift;
                _offsetNow[((long)items[k].Owner << 32) | (uint)items[k].Particle] = shift;
            }
            _graspIdx.Clear();
            _ownerShift.Clear();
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
            _moved += moved;
            _frames++;
            FrameCost.End("Hold guard", cost);
        }

        void Flush()
        {
            if (_phase >= 0 && (_moved > 0 || _yielded > 0 || _copied > 0))
            {
                var sb = new StringBuilder("[Surgeo] Hold guard, step ").Append(_phase).Append(": ");
                sb.Append("hold targets put out of the static anatomy ").Append(_moved).Append(" times in ").Append(_frames).Append(" fixed steps");
                if (_moved > 0)
                {
                    sb.Append(" (the most ").Append((_most * 1000f).ToString("0.0")).Append(" mm, ").Append(_mostWhat).Append("; by owner");
                    foreach (var kv in _byOwner) sb.Append(" o").Append(kv.Key).Append(' ').Append(kv.Value);
                    sb.Append(')');
                }
                if (OneTarget) sb.Append("; softer holds given their particle's stiffest hold's target ").Append(_copied).Append(" times");
                if (Yield > 0f) sb.Append("; bed and other stiff holds given way ").Append(_yielded).Append(" times (the most ").Append((_mostYield * 1000f).ToString("0.0")).Append(" mm past ").Append((Yield * 1000f).ToString("0.0")).Append(" mm)");
                Debug.Log(sb.Append('.').ToString());
            }
            _moved = 0; _yielded = 0; _frames = 0; _copied = 0; _most = 0f; _mostYield = 0f; _mostWhat = "";
            _byOwner.Clear();
        }

        void OnDisable() => Flush();
    }
}

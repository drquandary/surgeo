using System.Text;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// Strain limit after each soft body step (Provot's post-step correction of over-stretched springs): no stretch edge of
    /// the body ends a physics step longer than (1 + MaximumStrain) times its rest length, where its ends can move. The
    /// grasped particles (point holds at GraspCompliance or stiffer) and fixed ones stay; every other particle is moved
    /// (the tensile projection, mass weighted, Passes passes) and its velocity takes the move, as a projection inside
    /// the step would give it. The holds and contacts of the step settle a conflict by stretching single edges many times
    /// their length (the attachments are solved after the distances in each pass): the stretch trace found edges of the
    /// gall bladder 20 to 39 mm over rest between a grasped or supported particle and a free one. The gall bladder wall
    /// stiffens with stretch and is damaged past its stiffest point in uniaxial tests (Li 2019, Biomed Eng Lett 9:189):
    /// it does not stretch to many times its length. Runs after the manager's step, before the census and the late rules
    /// (the static boundary keeps the last word on clipping). Logs start with "[Surgeo] Strain limit".
    /// </summary>
    [DefaultExecutionOrder(1001)]
    public sealed class LapStrainLimit : MonoBehaviour
    {
        public LapSurgeonBase Surgeon;
        public System.Func<SoftBodyObject> Body;
        public string BodyName = "the body";
        [Tooltip("Largest strain (length over rest, less 1) a stretch edge keeps after a step.")]
        public float MaximumStrain = 0.5f;
        [Range(1, 64)] public int Passes = 16;
        [Tooltip("Point holds at this compliance (m/N) or stiffer stay put (the grasps).")]
        public float GraspCompliance = 1e-6f;
        [Tooltip("After the strain limit: no volume element is left turned inside out or flatter than this share of its rest volume (negative: off). Its corners are moved apart along its volume gradient, the grasped ones staying.")]
        public float MinVolumeShare = -1f;
        [Range(1, 32)] public int VolumePasses = 16;
        [Tooltip("The strain limit and the volume correction take turns this many times (each with its share of the passes), the volume correction last: one after the other, the second undid the first (run m2: the strain limit after the late volume correction left 554 to 652 elements inverted as drawn).")]
        [Range(1, 8)] public int Rounds = 4;
        [Tooltip("Strain limit passes of the late pass (on what is drawn): a tool that pushes the lining 18 mm moves many particles at once (run m6, step 12: 10.9 mm left after 16).")]
        [Range(1, 64)] public int LatePasses = 48;
        [Tooltip("A corner moves at most this far (m) in one pass of the volume correction (a nearly flat element has a small gradient and asked for 33 mm, run s3h).")]
        public float VolumeMaxMove = 0.0005f;
        [Tooltip("Grasped corners take this share of a volume correction and their grasp's target goes with them (0: they stay; a share moved the pouch grasp's targets apart over the steps, run s3i).")]
        public float GraspVolumeShare = 0f;
        [Tooltip("Corners held at this compliance (m/N) or stiffer that are not grasped (the bed) stay in the volume correction: the bed sets its targets again every step and drew them back (run s3i: 170 inverted elements with a bed corner from step 9).")]
        public float BedVolumeCompliance = 1e-4f;
        [Tooltip("The volume correction again after the late rules (the static boundary), and the boundary once more for the body: at step 14 the boundary turned over 1,000 elements of the bed it let go (run s3i).")]
        public bool LateVolume = true;
        [Tooltip("After the boundary's last look: where it put a particle out by at most this (m), the particle stays there and the late pass runs once more round it; each particle that moves goes only where the boundary would leave it (out of the static anatomy and the shafts), else it stays (0: off). A farther move may be out of an organ's far side: that particle may move.")]
        public float FollowMost = 0f;

        float[] _mass = new float[0], _lambda = new float[0], _volMass = new float[0];
        bool[] _grasped = new bool[0];
        Vec3[] _before = new Vec3[0], _kept = new Vec3[0], _pre = new Vec3[0];
        int _followFrames, _followHeld, _followMoved, _followBack, _followRejected;
        float _followMostGain;
        int _phase = -1, _steps, _moved, _turned, _left;
        float _mostBefore, _mostAfter, _mostMove;
        bool _logged;

        void FixedUpdate()
        {
            if (Surgeon == null || Body == null) return;
            if (Surgeon.PhaseIndex != _phase) { Flush(); _phase = Surgeon.PhaseIndex; }
            SoftBodyObject body = Body();
            if (body == null || body.State == null || body.ExternallyStepped || body.IsRigid) return;
            if (!_logged) { _logged = true; Debug.Log("[Surgeo] Strain limit: on for " + BodyName + ": after each step " + (MaximumStrain >= 0f ? "no stretch edge past " + ((1f + MaximumStrain) * 100f).ToString("0") + " % of its rest length where its ends can move (" + Passes + " passes)" : "no strain limit") + (MinVolumeShare >= 0f ? "; no volume element under " + (MinVolumeShare * 100f).ToString("0") + " % of its rest volume on its own side (" + VolumePasses + " passes)" : "") + "; grasped particles (" + GraspCompliance.ToString("0e0") + " m/N) stay."); }
            long cost = FrameCost.Begin();
            SoftBodyState s = body.State;
            int n = s.ParticleCount, m = s.Distance.Count;
            if (_mass.Length < n) { _mass = new float[s.Positions.Length]; _before = new Vec3[s.Positions.Length]; _volMass = new float[s.Positions.Length]; _grasped = new bool[s.Positions.Length]; }
            if (_lambda.Length < m) _lambda = new float[s.Distance.Capacity];
            System.Array.Copy(s.InvMass, _mass, n);
            System.Array.Copy(s.InvMass, _volMass, n);
            System.Array.Clear(_grasped, 0, n);
            var att = s.Attachments.Items;
            for (int k = 0; k < s.Attachments.Count; k++)
            {
                if (att[k].Mode != AttachmentMode.Point || att[k].Particle < 0 || att[k].Particle >= n) continue;
                int q = att[k].Particle;
                if (att[k].Compliance <= GraspCompliance)
                {
                    _mass[q] = 0f;
                    if (!_grasped[q]) { _grasped[q] = true; _volMass[q] *= GraspVolumeShare; }
                }
                else if (att[k].Compliance <= BedVolumeCompliance) _volMass[q] = 0f;
            }
            Vec3[] pos = s.Positions;
            System.Array.Copy(pos, _before, n);
            System.Array.Clear(_lambda, 0, m);
            float toMm = 1000f / Mathf.Max(1e-9f, body.WorldToSimScale);
            float worst = WorstExtension(s);
            if (worst * toMm > _mostBefore) _mostBefore = worst * toMm;
            // The strain limit and the volume correction in turns (a volume correction alone after the limit left an edge
            // 35 mm over rest, run s3h; the limit alone after the correction undid it, run m2); the grasped corners' share of a
            // correction takes their grasp's targets with them.
            Project(s, body.WorldToSimScale, m, false);
            if (MinVolumeShare >= 0f)
            {
                for (int k = 0; k < s.Attachments.Count; k++)
                {
                    if (att[k].Mode != AttachmentMode.Point || att[k].Compliance > GraspCompliance) continue;
                    int q = att[k].Particle;
                    if (q < 0 || q >= n) continue;
                    Vec3 d = pos[q] - _before[q];
                    if (d.LengthSq > 0f) att[k].Target += d;
                }
            }
            float dt = Time.fixedDeltaTime;
            Vec3[] vel = s.Velocities;
            int moved = 0;
            for (int i = 0; i < n; i++)
            {
                Vec3 d = pos[i] - _before[i];
                float l2 = d.LengthSq;
                if (l2 <= 0f) continue;
                moved++;
                if (vel != null && i < vel.Length && dt > 0f) vel[i] += d / dt;
                float mm = Mathf.Sqrt(l2) * toMm;
                if (mm > _mostMove) _mostMove = mm;
            }
            if (moved > 0) body.NotifyPositionsMoved();
            float after = WorstExtension(s);
            if (after * toMm > _mostAfter) _mostAfter = after * toMm;
            _moved += moved;
            _steps++;
            FrameCost.End("Strain limit", cost);
        }

        /// <summary>
        /// The tensile projection (as the Core stepper's tensile boundary): each stretch edge longer than (1 + strain) times
        /// its rest length is shortened to it, its ends moved by their inverse masses, the reactions accumulated one sided
        /// over the passes; stops after a pass that leaves every edge within the limit.
        /// </summary>
        static void MaximumDistances(Vec3[] pos, float[] w, DistanceConstraintData[] items, int count, float[] lambda, float strain, int passes)
        {
            float scale = 1f + Mathf.Max(0f, strain - 1e-5f), capScale = 1f + strain;
            for (int pass = 0; pass < passes; pass++)
            {
                for (int i = 0; i < count; i++)
                {
                    var c = items[i];
                    if (c.Type == DistanceConstraintType.Bend || c.RestLength <= ConstraintKernels.MinLength) continue;
                    float w0 = w[c.A], w1 = w[c.B], sum = w0 + w1;
                    if (sum <= 0f) continue;
                    Vec3 d = pos[c.B] - pos[c.A];
                    float l2 = d.LengthSq, most = c.RestLength * scale;
                    if (l2 < ConstraintKernels.MinLength * ConstraintKernels.MinLength) continue;
                    if (lambda[i] == 0f && l2 <= most * most) continue;
                    float len = Mathf.Sqrt(l2);
                    float proposed = lambda[i] - (len - most) / sum;
                    float next = proposed < 0f ? proposed : 0f, change = (next - lambda[i]) / len;
                    lambda[i] = next;
                    pos[c.A] -= d * (change * w0);
                    pos[c.B] += d * (change * w1);
                }
                bool feasible = true;
                for (int i = 0; i < count && feasible; i++)
                {
                    var c = items[i];
                    if (c.Type == DistanceConstraintType.Bend || c.RestLength <= ConstraintKernels.MinLength || w[c.A] + w[c.B] <= 0f) continue;
                    float cap = c.RestLength * capScale;
                    if ((pos[c.B] - pos[c.A]).LengthSq > cap * cap) feasible = false;
                }
                if (feasible) break;
            }
        }

        /// <summary>
        /// Each volume element whose signed volume (on its rest volume's side) is under MinVolumeShare of its rest volume:
        /// its corners moved along the volume's gradient (mass weighted, grasped corners fixed) until it is not, pass by pass.
        /// </summary>
        /// <summary>The strain limit and the volume correction in turns (Rounds), the volume correction last.</summary>
        void Project(SoftBodyState s, float scale, int m, bool late)
        {
            int rounds = Mathf.Clamp(Rounds, 1, 8);
            int sp = Mathf.Max(1, Mathf.Clamp(late ? LatePasses : Passes, 1, 64) / rounds), vp = Mathf.Max(1, Mathf.Clamp(VolumePasses, 1, 32) / rounds);
            for (int r = 0; r < rounds; r++)
            {
                if (MaximumStrain >= 0f) { System.Array.Clear(_lambda, 0, m); MaximumDistances(s.Positions, _mass, s.Distance.Items, m, _lambda, MaximumStrain, sp); }
                if (MinVolumeShare >= 0f) Uninvert(s, scale, vp, r == 0, r == rounds - 1);
            }
        }

        void Uninvert(SoftBodyState s, float scale, int passes, bool count, bool last)
        {
            var vol = s.Volume.Items;
            int vc = s.Volume.Count;
            Vec3[] pos = s.Positions;
            int left = 0;
            float maxMove = VolumeMaxMove * scale;
            for (int pass = 0; pass < passes; pass++)
            {
                int bad = 0;
                for (int i = 0; i < vc; i++)
                {
                    var c = vol[i];
                    if (c.RestVolume == 0f) continue;
                    Vec3 p0 = pos[c.A], e1 = pos[c.B] - p0, e2 = pos[c.C] - p0, e3 = pos[c.D] - p0;
                    Vec3 g1 = Vec3.Cross(e2, e3), g2 = Vec3.Cross(e3, e1), g3 = Vec3.Cross(e1, e2);
                    Vec3 g0 = -(g1 + g2 + g3);
                    float sign = c.RestVolume > 0f ? 1f : -1f;
                    float C = sign * Vec3.Dot(e1, g1) - 6f * MinVolumeShare * Mathf.Abs(c.RestVolume);
                    if (C >= 0f) continue;
                    bad++;
                    float w0 = _volMass[c.A], w1 = _volMass[c.B], w2 = _volMass[c.C], w3 = _volMass[c.D];
                    float sum = w0 * g0.LengthSq + w1 * g1.LengthSq + w2 * g2.LengthSq + w3 * g3.LengthSq;
                    if (!(sum > 1e-30f)) continue;
                    float dl = -C / sum * sign;
                    // No corner moves more than maxMove this pass (the whole correction scaled down together).
                    float most = Mathf.Max(Mathf.Max(g0.Length * w0, g1.Length * w1), Mathf.Max(g2.Length * w2, g3.Length * w3)) * Mathf.Abs(dl);
                    if (most > maxMove) dl *= maxMove / most;
                    pos[c.A] += g0 * (dl * w0);
                    pos[c.B] += g1 * (dl * w1);
                    pos[c.C] += g2 * (dl * w2);
                    pos[c.D] += g3 * (dl * w3);
                }
                if (pass == 0 && count) _turned += bad;
                left = bad;
                if (bad == 0) break;
            }
            if (last) _left = Mathf.Max(_left, left);
        }

        int _lateTurned, _lateLeft;

        /// <summary>After the late rules, on what is drawn: the strain limit and the volume correction again (every particle may move), then the static boundary once more for the body, so it has the last word on clipping.</summary>
        void LateUpdate()
        {
            if (!LateVolume || MinVolumeShare < 0f || Surgeon == null || Body == null) return;
            SoftBodyObject body = Body();
            if (body == null || body.State == null || body.ExternallyStepped || body.IsRigid) return;
            SoftBodyState s = body.State;
            int n = s.ParticleCount;
            if (_volMass.Length < n || _before.Length < n) return;
            long cost = FrameCost.Begin();
            // What is drawn: every particle moves here, grasped and bed ones too (their holds draw them back in the next
            // step; kept, a grasped particle the boundary had put 18 mm off its neighbours stayed so, run m4, step 12).
            System.Array.Copy(s.InvMass, _volMass, n);
            System.Array.Copy(s.InvMass, _mass, n);
            Vec3[] pos = s.Positions;
            System.Array.Copy(pos, _before, n);
            int turned = _turned, left = _left;
            // The strain limit with it (the late moves stretched an edge 18.3 mm as drawn, run s3j, step 10).
            int m = s.Distance.Count;
            if (_lambda.Length < m) _lambda = new float[s.Distance.Capacity];
            Project(s, body.WorldToSimScale, m, true);
            _lateTurned += _turned - turned; _turned = turned;
            _lateLeft = Mathf.Max(_lateLeft, _left); _left = left;
            bool moved = false;
            for (int i = 0; i < n && !moved; i++) if (pos[i] != _before[i]) moved = true;
            if (moved)
            {
                body.NotifyPositionsMoved();
                LapStaticBoundary boundary = Surgeon.Boundary;
                if (boundary != null && boundary.isActiveAndEnabled)
                {
                    if (FollowMost > 0f)
                    {
                        if (_kept.Length < n) { _kept = new Vec3[s.Positions.Length]; _pre = new Vec3[s.Positions.Length]; }
                        System.Array.Copy(pos, _kept, n);
                    }
                    boundary.KeepAgain(body);
                    if (FollowMost > 0f) Follow(body, s, boundary, n, m);
                }
                var layered = body.GetComponent<LayeredTissueRenderer>();
                if (layered != null) layered.Refresh();
            }
            FrameCost.End("Strain limit late", cost);
        }

        /// <summary>
        /// The boundary has the last word after the late pass, and where it put out a particle the late pass had drawn
        /// back in, the edges round it were left stretched (recorded run m10v, step 10: an edge 10.94 mm over rest as
        /// drawn, 6.05 mm after the step). Here the particles it put out by at most FollowMost stay where it put them,
        /// the late pass runs once more, and each particle that pass moves keeps its new place only where the boundary
        /// would leave it; else it goes back. No new place in the anatomy, so the boundary need not look again.
        /// </summary>
        void Follow(SoftBodyObject body, SoftBodyState s, LapStaticBoundary boundary, int n, int m)
        {
            Vec3[] pos = s.Positions;
            float most = FollowMost * body.WorldToSimScale, most2 = most * most;
            System.Array.Copy(s.InvMass, _volMass, n);
            System.Array.Copy(s.InvMass, _mass, n);
            int held = 0;
            for (int i = 0; i < n; i++)
            {
                if (pos[i] == _kept[i]) continue;
                float d2 = (pos[i] - _kept[i]).LengthSq;
                if (d2 <= most2) { _mass[i] = 0f; _volMass[i] = 0f; held++; }
            }
            if (held == 0) return;
            System.Array.Copy(pos, _pre, n);
            float extBefore = WorstExtension(s);
            int invBefore = Inverted(s);
            int turned = _turned, left = _left;
            Project(s, body.WorldToSimScale, m, true);
            _lateTurned += _turned - turned; _turned = turned;
            _lateLeft = Mathf.Max(_lateLeft, _left); _left = left;
            Matrix4x4 toWorld = body.SimToWorld;
            float toWorldScale = 1f / Mathf.Max(1e-9f, body.WorldToSimScale);
            int movedHere = 0, back = 0;
            for (int i = 0; i < n; i++)
            {
                if (pos[i] == _pre[i]) continue;
                Vector3 w = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[i]));
                float step = (pos[i] - _pre[i]).Length * toWorldScale;
                if (boundary.Deeper(body, i, w, step)) { pos[i] = _pre[i]; back++; }
                else movedHere++;
            }
            // Kept only when it leaves the body no more stretched and no more turned over than the boundary left it (held
            // particles up to 1 cm and the late pass again, with the moves into the anatomy taken back, turned over 1,066
            // elements at step 12, run m12): else all of it is taken back.
            float extAfter = WorstExtension(s);
            int invAfter = Inverted(s);
            if (extAfter > extBefore || invAfter > invBefore) { System.Array.Copy(_pre, pos, n); _followRejected++; }
            else { _followFrames++; _followHeld += held; _followMoved += movedHere; _followBack += back; if (extBefore - extAfter > _followMostGain) _followMostGain = extBefore - extAfter; }
        }

        /// <summary>Volume elements turned over now (signed volume of the other sign than at rest, or flat), as the census counts them.</summary>
        static int Inverted(SoftBodyState s)
        {
            int count = 0;
            var items = s.Volume.Items;
            Vec3[] p = s.Positions;
            for (int i = 0; i < s.Volume.Count; i++)
            {
                var c = items[i];
                if (c.RestVolume == 0f) continue;
                float sixV = Vec3.Dot(p[c.B] - p[c.A], Vec3.Cross(p[c.C] - p[c.A], p[c.D] - p[c.A]));
                if (sixV == 0f || (sixV > 0f) != (c.RestVolume > 0f)) count++;
            }
            return count;
        }

        static float WorstExtension(SoftBodyState s)
        {
            float most = 0f;
            var items = s.Distance.Items;
            Vec3[] p = s.Positions;
            for (int i = 0; i < s.Distance.Count; i++)
            {
                var c = items[i];
                if (c.Type == DistanceConstraintType.Bend || c.RestLength <= ConstraintKernels.MinLength) continue;
                float e = Vec3.Distance(p[c.A], p[c.B]) - c.RestLength;
                if (e > most) most = e;
            }
            return most;
        }

        void Flush()
        {
            if (_phase >= 0 && _steps > 0)
                Debug.Log(new StringBuilder("[Surgeo] Strain limit, step ").Append(_phase).Append(": ").Append(_steps).Append(" steps; particles moved ").Append(_moved)
                    .Append(" (the most ").Append(_mostMove.ToString("0.0")).Append(" mm); longest extension after the solver ").Append(_mostBefore.ToString("0.0"))
                    .Append(" mm, after the limit ").Append(_mostAfter.ToString("0.0")).Append(" mm").Append(MinVolumeShare >= 0f ? "; volume elements turned back " + _turned + " (still under " + (MinVolumeShare * 100f).ToString("0") + " % after the passes, the most in one step: " + _left + ")" + (LateVolume ? "; after the late rules turned back " + _lateTurned + " (the most left " + _lateLeft + ")" : "") + (FollowMost > 0f ? "; after the boundary's last look, frames with particles it put out by at most " + (FollowMost * 1000f).ToString("0") + " mm " + _followFrames + " kept (held there " + _followHeld + ", their neighbours moved after them " + _followMoved + ", moves taken back as the boundary would not leave them " + _followBack + ", the longest extension the most shortened " + (_followMostGain * 1000f).ToString("0.00") + " mm), all taken back as they left the body more stretched or more turned over " + _followRejected : "") : "").Append('.').ToString());
            _steps = 0; _moved = 0; _turned = 0; _left = 0; _lateTurned = 0; _lateLeft = 0; _followFrames = 0; _followHeld = 0; _followMoved = 0; _followBack = 0; _followRejected = 0; _followMostGain = 0f; _mostBefore = 0f; _mostAfter = 0f; _mostMove = 0f;
        }

        void OnDisable() => Flush();
    }
}

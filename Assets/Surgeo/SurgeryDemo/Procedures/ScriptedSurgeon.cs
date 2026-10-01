using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Plays a simplified open appendectomy on the full body patient with visible instruments: skin incision, the
    /// wound held open by two retractors, the external oblique split, the terminal ileum moved aside, the appendix
    /// grasped, divided at its base and put in a kidney dish. Everything the tissue does is the soft body simulation:
    /// the cuts are blade sweeps through the skin, muscle and appendix bodies, the retractors and the forceps hold
    /// particles with attachment constraints that move with the instrument, and the divided appendix falls into the
    /// dish under gravity. What is scripted is the path of the instruments, like a recording of a surgeon's hands.
    /// The other organs are static meshes: they do not move and the appendix does not collide with them.
    ///
    /// Keys (desktop): P starts, pauses and resumes; Backspace resets the patient and the instruments. The plan
    /// (incision line, grasp point, cut point) is in the patient root's local space and is filled in by the scene
    /// builder from the anatomy.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Scripted Surgeon")]
    public class ScriptedSurgeon : MonoBehaviour, ISurgeoScriptedRun
    {
        [Header("Scene")]
        public AppendectomyProcedure Procedure;
        [Tooltip("Patient root: every plan point below is in its local space.")]
        public Transform Patient;
        public SoftBodyObject Skin;
        public SoftBodyObject Muscle;
        public SoftBodyObject Appendix;
        public SoftBodyObject[] Ileum = Array.Empty<SoftBodyObject>();
        public SoftBodyRestSupport AppendixSupport;

        [Header("Instruments (visual only; each has a reference child)")]
        public Transform Scalpel;
        public Transform ScalpelTip;
        public Transform Forceps;
        public Transform ForcepsJaws;
        public Transform ForcepsJawA, ForcepsJawB;
        public Transform RetractorCranial, RetractorCranialBlade;
        public Transform RetractorCaudal, RetractorCaudalBlade;
        public Transform IleumRetractor, IleumRetractorBlade;
        [Tooltip("Point above the kidney dish where the appendix is let go.")]
        public Transform DishDrop;

        [Header("Plan (patient local space, metres)")]
        public Vector3 IncisionStart;
        public Vector3 IncisionEnd;
        [Tooltip("Outward skin normal at the incision (unit).")]
        public Vector3 SkinNormal = Vector3.forward;
        [Tooltip("Depth below the skin surface that the muscle sweep reaches.")]
        public float MuscleDepth = 0.018f;
        [Tooltip("Share of the skin incision that the muscle split takes (centred).")]
        [Range(0.3f, 1f)] public float MuscleSplitShare = 0.8f;
        [Tooltip("How far each retractor pulls its wound edge.")]
        public float WoundHalfOpening = 0.016f;
        public Vector3 IleumPushPoint;
        public Vector3 IleumPushDirection = Vector3.right;
        public float IleumPushDistance = 0.02f;
        public float IleumGrabRadius = 0.012f;
        public Vector3 AppendixGraspPoint;
        public float AppendixGrabRadius = 0.006f;
        public float AppendixLiftHeight = 0.012f;
        public Vector3 AppendixCutPoint;
        [Tooltip("Direction of the appendix at the cut (unit, towards the tip).")]
        public Vector3 AppendixAxis = Vector3.right;
        [Tooltip("Half size of the cut across the appendix (blade reach and travel either side of its centre).")]
        public float AppendixCutHalfSize = 0.013f;

        [Header("Playback")]
        [Tooltip("1 = real time plan (about 50 s).")]
        public float Speed = 1f;
        [Tooltip("Desktop camera to direct during the run (each step flies to a view of the work); moving the view by hand stops it.")]
        public DesktopViewController Director;
        public bool DirectCamera = true;
        public bool AutoStart = false;
        [Tooltip("Hidden from the start of the script until the next reset (the simulated hands), so they stay out of the pictures.")]
        public GameObject[] HideDuringRun = Array.Empty<GameObject>();
        [Tooltip("Attachment compliance of the instrument holds (m/N).")]
        public float HoldCompliance = 1e-6f;

        public string Phase { get; private set; } = "Ready";
        public int PhaseIndex { get; private set; }
        public bool Paused { get; private set; }
        public bool ScriptedRunActive => _running;
        public bool ScriptedRunFinished { get; private set; }
        public string StatusLine => "phase " + PhaseIndex + " " + Phase + (Procedure != null ? "; " + Procedure.Status() : "");
        public event Action<string> Milestone;

        public static readonly string[] PhaseTitles =
        {
            "Ready (P to start)", "Skin incision", "Skin edges retracted", "External oblique split", "Terminal ileum moved aside",
            "Appendix grasped", "Appendix divided at the base", "Appendix out, in the dish", "Done"
        };

        private struct Hold
        {
            public SoftBodyObject Body;
            public int Owner;
            public Transform Point;
            public Vector3 Last;
        }

        private readonly List<Hold> _holds = new List<Hold>();
        private readonly List<int> _scratch = new List<int>(256);
        private readonly Dictionary<Transform, Pose> _restPoses = new Dictionary<Transform, Pose>();
        private readonly WaitForFixedUpdate _wait = new WaitForFixedUpdate();
        private Coroutine _run;
        private bool _running;
        private int _ownerCranial, _ownerCaudal, _ownerIleum, _ownerForceps;
        private Quaternion _jawARest, _jawBRest;

        private void Awake()
        {
            foreach (Transform t in Instruments()) if (t != null) _restPoses[t] = new Pose(t.position, t.rotation);
            if (ForcepsJawA != null) _jawARest = ForcepsJawA.localRotation;
            if (ForcepsJawB != null) _jawBRest = ForcepsJawB.localRotation;
            _ownerCranial = GrabOwnerIds.Next();
            _ownerCaudal = GrabOwnerIds.Next();
            _ownerIleum = GrabOwnerIds.Next();
            _ownerForceps = GrabOwnerIds.Next();
        }

        private void Start()
        {
            // -surgeo-no-director keeps the desktop camera where the person (or -surgeo-view) put it.
            if (SurgeoCommandLine.Has("-surgeo-no-director")) DirectCamera = false;
            if (AutoStart) BeginScriptedRun();
        }

        private IEnumerable<Transform> Instruments()
        {
            yield return Scalpel; yield return Forceps; yield return RetractorCranial; yield return RetractorCaudal; yield return IleumRetractor;
        }

        private void Update()
        {
            if (SurgeoInput.KeyDown(SurgeoKey.P))
            {
                if (!_running) BeginScriptedRun();
                else Paused = !Paused;
            }
            if (SurgeoInput.KeyDown(SurgeoKey.Backspace)) ResetScene();
        }

        // ------------------------------------------------------------------ control

        public void BeginScriptedRun()
        {
            ResetScene();
            if (Director != null) Director.ReleaseToScript();
            ScriptedRunFinished = false;
            _run = StartCoroutine(Run());
        }

        /// <summary>Stops the script, lets go of everything, rebuilds the patient and puts the instruments back.</summary>
        public void ResetScene()
        {
            if (_run != null) StopCoroutine(_run);
            _run = null;
            _running = false;
            Paused = false;
            ReleaseAll();
            if (Procedure != null) Procedure.Restart();
            foreach (var kv in _restPoses) kv.Key.SetPositionAndRotation(kv.Value.position, kv.Value.rotation);
            SetJaws(0f);
            SetHidden(false);
            Phase = PhaseTitles[0];
            PhaseIndex = 0;
        }

        private void ReleaseAll()
        {
            foreach (Hold h in _holds) if (h.Body != null) h.Body.RemoveAttachments(h.Owner);
            _holds.Clear();
        }

        /// <summary>For the log: particles of a body more than 30 mm from their rest position (a strip hanging down shows here).</summary>
        private static string DropReport(SoftBodyObject body)
        {
            if (body == null || body.State == null) return "no body";
            SoftBodyState st = body.State;
            Matrix4x4 m = body.SimToWorld;
            var support = body.GetComponent<SoftBodyRestSupport>();
            int far = 0, farEdge = 0, farSupported = 0;
            float worst = 0f;
            for (int i = 0; i < st.ParticleCount; i++)
            {
                float d = Vector3.Distance(m.MultiplyPoint3x4(CoreConvert.ToVector3(st.Positions[i])), m.MultiplyPoint3x4(CoreConvert.ToVector3(st.RestPositions[i])));
                worst = Mathf.Max(worst, d);
                if (d <= 0.03f) continue;
                far++;
                if ((st.Flags[i] & ParticleFlags.Boundary) != 0) farEdge++;
                if (support != null && support.IsSupported(i)) farSupported++;
            }
            string s = body.name + ": " + far + " particles over 30 mm from rest (" + farEdge + " edge, " + farSupported + " supported), worst " + (worst * 1000f).ToString("0") + " mm";
            if (support != null) s += ", " + support.EdgeOnlyCount + " edge-only and " + support.LooseParticleCount + " loose particles supported";
            return s;
        }

        /// <summary>For the log: how many pieces a cut body is in, their sizes and how many loose particles its rest support took over.</summary>
        private static string PieceReport(SoftBodyObject body)
        {
            if (body == null || body.State == null) return "no body";
            var labels = new int[body.State.ParticleCount];
            int count = SoftBodyPieces.Label(body.State, labels);
            int[] sizes = SoftBodyPieces.Sizes(labels, count, body.State.ParticleCount);
            var sb = new System.Text.StringBuilder();
            sb.Append(body.name).Append(" in ").Append(count).Append(count == 1 ? " piece" : " pieces");
            if (count > 1)
            {
                sb.Append(" (");
                for (int k = 0; k < count && k < 8; k++) sb.Append(k > 0 ? ", " : "").Append(sizes[k]);
                if (count > 8) sb.Append(", ...");
                sb.Append(" particles)");
            }
            var support = body.GetComponent<SoftBodyRestSupport>();
            if (support != null) sb.Append(", ").Append(support.LooseParticleCount).Append(" loose particles supported");
            return sb.ToString();
        }

        private void SetHidden(bool hidden)
        {
            if (HideDuringRun == null) return;
            foreach (GameObject go in HideDuringRun) if (go != null) go.SetActive(!hidden);
        }

        // ------------------------------------------------------------------ geometry helpers

        private Vector3 W(Vector3 local) => Patient != null ? Patient.TransformPoint(local) : local;
        private Vector3 D(Vector3 local) => (Patient != null ? Patient.TransformDirection(local) : local).normalized;

        private static Vector3 Ortho(Vector3 v, Vector3 against) => (v - Vector3.Dot(v, against) * against).normalized;

        /// <summary>The instrument pose that puts its reference child at the world point with the rotation.</summary>
        private static Pose PoseFor(Transform instrument, Transform reference, Vector3 point, Quaternion rotation)
        {
            Vector3 offset = reference != null && reference != instrument ? instrument.InverseTransformPoint(reference.position) : Vector3.zero;
            return new Pose(point - rotation * Vector3.Scale(offset, instrument.lossyScale), rotation);
        }

        private static float Smooth(float t) => t * t * (3f - 2f * t);

        /// <summary>Moves the instrument so that its reference goes to the point, over seconds (scaled by Speed), dragging its holds.</summary>
        private IEnumerator Move(Transform instrument, Transform reference, Vector3 point, Quaternion rotation, float seconds)
        {
            if (instrument == null) yield break;
            Pose from = new Pose(instrument.position, instrument.rotation);
            Pose to = PoseFor(instrument, reference, point, rotation);
            float duration = Mathf.Max(0.02f, seconds / Mathf.Max(0.05f, Speed));
            float t = 0f;
            while (t < duration)
            {
                while (Paused) yield return _wait;
                t += Time.fixedDeltaTime;
                float s = Smooth(Mathf.Clamp01(t / duration));
                instrument.SetPositionAndRotation(Vector3.Lerp(from.position, to.position, s), Quaternion.Slerp(from.rotation, to.rotation, s));
                FollowHolds();
                yield return _wait;
            }
        }

        private IEnumerator MoveTwo(Transform a, Transform ra, Vector3 pa, Quaternion qa, Transform b, Transform rb, Vector3 pb, Quaternion qb, float seconds)
        {
            Pose fa = new Pose(a.position, a.rotation), fb = new Pose(b.position, b.rotation);
            Pose ta = PoseFor(a, ra, pa, qa), tb = PoseFor(b, rb, pb, qb);
            float duration = Mathf.Max(0.02f, seconds / Mathf.Max(0.05f, Speed));
            float t = 0f;
            while (t < duration)
            {
                while (Paused) yield return _wait;
                t += Time.fixedDeltaTime;
                float s = Smooth(Mathf.Clamp01(t / duration));
                a.SetPositionAndRotation(Vector3.Lerp(fa.position, ta.position, s), Quaternion.Slerp(fa.rotation, ta.rotation, s));
                b.SetPositionAndRotation(Vector3.Lerp(fb.position, tb.position, s), Quaternion.Slerp(fb.rotation, tb.rotation, s));
                FollowHolds();
                yield return _wait;
            }
        }

        private IEnumerator Wait(float seconds)
        {
            float duration = seconds / Mathf.Max(0.05f, Speed);
            float t = 0f;
            while (t < duration)
            {
                while (Paused) yield return _wait;
                t += Time.fixedDeltaTime;
                yield return _wait;
            }
        }

        private IEnumerator Home(Transform instrument, float seconds)
        {
            if (instrument == null || !_restPoses.TryGetValue(instrument, out Pose rest)) yield break;
            yield return Move(instrument, instrument, rest.position, rest.rotation, seconds);
        }

        private void FollowHolds()
        {
            for (int i = 0; i < _holds.Count; i++)
            {
                Hold h = _holds[i];
                if (h.Body == null || h.Point == null) continue;
                Vector3 now = h.Point.position;
                Vector3 delta = now - h.Last;
                if (delta.sqrMagnitude < 1e-12f) continue;
                h.Body.MoveAttachments(h.Owner, w => w + delta);
                h.Last = now;
                _holds[i] = h;
            }
        }

        /// <summary>Attaches the given particles at their current world positions and lets them follow the reference point.</summary>
        private int Grab(SoftBodyObject body, IList<int> particles, int owner, Transform point)
        {
            if (body == null || particles == null || particles.Count == 0) return 0;
            foreach (int p in particles) body.AddAttachment(p, body.GetParticleWorldPosition(p), HoldCompliance, 1f, owner, 0f);
            _holds.Add(new Hold { Body = body, Owner = owner, Point = point, Last = point.position });
            return particles.Count;
        }

        private void LetGo(int owner)
        {
            for (int i = _holds.Count - 1; i >= 0; i--)
            {
                if (_holds[i].Owner != owner) continue;
                if (_holds[i].Body != null) _holds[i].Body.RemoveAttachments(owner);
                _holds.RemoveAt(i);
            }
        }

        /// <summary>Particles of the body on one side of the incision: perpendicular distance in [min, max] on that side, along the middle share of the line.</summary>
        private List<int> EdgeBand(SoftBodyObject body, Vector3 start, Vector3 end, Vector3 perp, float side, float min, float max, float share)
        {
            var result = new List<int>();
            if (body == null || body.State == null) return result;
            Vector3 dir = (end - start);
            float length = dir.magnitude;
            dir /= Mathf.Max(1e-6f, length);
            var seen = new HashSet<int>();
            float margin = (1f - share) * 0.5f;
            for (float a = margin; a <= 1f - margin + 1e-4f; a += 0.004f / Mathf.Max(0.01f, length))
            {
                Vector3 c = start + dir * (length * a) + perp * (side * (min + max) * 0.5f);
                _scratch.Clear();
                body.FindParticlesNear(c, (max - min) * 0.5f + 0.004f, _scratch);
                foreach (int p in _scratch)
                {
                    if (seen.Contains(p)) continue;
                    Vector3 w = body.GetParticleWorldPosition(p);
                    float along = Vector3.Dot(w - start, dir) / length;
                    float across = Vector3.Dot(w - start, perp) * side;
                    if (along < margin || along > 1f - margin || across < min || across > max) continue;
                    seen.Add(p);
                    result.Add(p);
                }
            }
            return result;
        }

        private void SetJaws(float open)
        {
            if (ForcepsJawA != null) ForcepsJawA.localRotation = _jawARest * Quaternion.Euler(0f, 0f, 14f * open);
            if (ForcepsJawB != null) ForcepsJawB.localRotation = _jawBRest * Quaternion.Euler(0f, 0f, -14f * open);
        }

        private IEnumerator Jaws(float from, float to, float seconds)
        {
            float duration = Mathf.Max(0.02f, seconds / Mathf.Max(0.05f, Speed));
            for (float t = 0f; t < duration; t += Time.fixedDeltaTime)
            {
                while (Paused) yield return _wait;
                SetJaws(Mathf.Lerp(from, to, Smooth(t / duration)));
                yield return _wait;
            }
            SetJaws(to);
        }

        private void Enter(int index)
        {
            PhaseIndex = index;
            Phase = PhaseTitles[Mathf.Clamp(index, 0, PhaseTitles.Length - 1)];
            Debug.Log("[Surgeo] Scripted surgeon: " + Phase);
        }

        /// <summary>Flies the desktop camera to look at the point (yaw and pitch in degrees, distance in metres).</summary>
        private void Look(Vector3 pivot, float yaw, float pitch, float distance, float seconds = 1.2f)
        {
            if (!DirectCamera || Director == null) return;
            Director.FlyTo(new DesktopViewController.View { Name = Phase, Pivot = pivot, Yaw = yaw, Pitch = pitch, Distance = distance }, seconds / Mathf.Max(0.05f, Speed));
        }

        private void Done(string milestone)
        {
            string status = Procedure != null ? Procedure.Status() : "";
            Debug.Log("[Surgeo] Scripted surgeon finished '" + Phase + "' (" + milestone + "): " + status + "; " + DropReport(Skin) + "; " + DropReport(Muscle));
            Milestone?.Invoke(milestone);
        }

        /// <summary>One cut through one body along a straight blade path, in steps (each step is one blade sweep).</summary>
        private IEnumerator Slice(CuttableObject target, Transform instrument, Transform tip, Quaternion rotation, Vector3 from, Vector3 to, Vector3 edgeTop, Vector3 edgeBottom, Vector3 bladeNormal, int steps, float seconds, Action<bool, CutResult> each)
        {
            float perStep = seconds / Mathf.Max(0.05f, Speed) / steps;
            for (int i = 0; i < steps; i++)
            {
                while (Paused) yield return _wait;
                Vector3 p0 = Vector3.Lerp(from, to, (float)i / steps), p1 = Vector3.Lerp(from, to, (float)(i + 1) / steps);
                var sweep = new BladeSweep(
                    CoreConvert.ToVec3(p0 + edgeTop), CoreConvert.ToVec3(p0 + edgeBottom),
                    CoreConvert.ToVec3(p1 + edgeTop), CoreConvert.ToVec3(p1 + edgeBottom),
                    CoreConvert.ToVec3(bladeNormal), 0.3f, 5f, 7331);
                CutResult r = null;
                bool did = target != null && target.TryCut(in sweep, 5f, out r);
                each?.Invoke(did, r);
                Pose pose = PoseFor(instrument, tip, p1, rotation);
                instrument.SetPositionAndRotation(pose.position, pose.rotation);
                FollowHolds();
                for (float t = 0f; t < perStep; t += Time.fixedDeltaTime) yield return _wait;
            }
        }

        // ------------------------------------------------------------------ the procedure

        private IEnumerator Run()
        {
            _running = true;
            SetHidden(true);
            yield return Wait(0.6f);

            Vector3 n = D(SkinNormal);
            Vector3 start = W(IncisionStart), end = W(IncisionEnd);
            Vector3 dir = (end - start).normalized;
            Vector3 perp = Vector3.Cross(n, dir).normalized; // in the skin plane, across the incision
            Vector3 mid = (start + end) * 0.5f;
            CuttableObject skinCut = Skin != null ? Skin.GetComponent<CuttableObject>() : null;
            CuttableObject muscleCut = Muscle != null ? Muscle.GetComponent<CuttableObject>() : null;
            CuttableObject appendixCut = Appendix != null ? Appendix.GetComponent<CuttableObject>() : null;

            // Scalpel held like a pen: blade forward along the cut, tip down into the tissue.
            Vector3 scalpelForward = (dir * 0.55f - n * 0.85f).normalized;
            Quaternion scalpelRot = Quaternion.LookRotation(scalpelForward, Vector3.Cross(scalpelForward, perp));

            // The camera looks from the surgeon's side (the patient's right) unless the person takes over.
            float yaw = SurgeonYaw(mid);

            // 1. Skin incision.
            Enter(1);
            Look(mid, yaw + 10f, 58f, 0.30f);
            yield return Move(Scalpel, ScalpelTip, start + n * 0.06f, scalpelRot, 1.4f);
            yield return Move(Scalpel, ScalpelTip, start - n * 0.003f, scalpelRot, 0.6f);
            int skinSteps = 0;
            yield return Slice(skinCut, Scalpel, ScalpelTip, scalpelRot, start, end, n * 0.01f, -n * 0.012f, perp, 26, 3.2f, (did, r) => { if (did) skinSteps++; });
            Debug.Log("[Surgeo] Scripted surgeon: skin incision " + skinSteps + " of 26 blade steps cut, " + (Vector3.Distance(start, end) * 1000f).ToString("0") + " mm line; " + (Procedure != null ? Procedure.WoundPairReport() : "") + "; " + PieceReport(Skin));
            yield return Move(Scalpel, ScalpelTip, end + n * 0.06f, scalpelRot, 0.5f);
            yield return Home(Scalpel, 1.0f);
            Done("01_skin_incision");

            // 2. Retractors hold the skin edges apart (cranial side = +perp).
            Enter(2);
            Quaternion RetractorRot(float side) => Quaternion.LookRotation((-perp * side - n * 0.5f).normalized, n);
            Vector3 edgeA = mid + perp * 0.005f, edgeB = mid - perp * 0.005f;
            yield return MoveTwo(RetractorCranial, RetractorCranialBlade, edgeA + n * 0.05f, RetractorRot(1f), RetractorCaudal, RetractorCaudalBlade, edgeB + n * 0.05f, RetractorRot(-1f), 1.2f);
            yield return MoveTwo(RetractorCranial, RetractorCranialBlade, edgeA - n * 0.006f, RetractorRot(1f), RetractorCaudal, RetractorCaudalBlade, edgeB - n * 0.006f, RetractorRot(-1f), 0.6f);
            int heldA = Grab(Skin, EdgeBand(Skin, start, end, perp, 1f, 0.002f, 0.016f, 0.8f), _ownerCranial, RetractorCranialBlade);
            int heldB = Grab(Skin, EdgeBand(Skin, start, end, perp, -1f, 0.002f, 0.016f, 0.8f), _ownerCaudal, RetractorCaudalBlade);
            yield return MoveTwo(RetractorCranial, RetractorCranialBlade, edgeA + perp * WoundHalfOpening + n * 0.002f, RetractorRot(1f),
                                 RetractorCaudal, RetractorCaudalBlade, edgeB - perp * WoundHalfOpening + n * 0.002f, RetractorRot(-1f), 1.2f);
            Debug.Log("[Surgeo] Scripted surgeon: skin edges held by the retractors: " + heldA + " and " + heldB + " particles; " + (Procedure != null ? Procedure.WoundPairReport() : ""));
            yield return Wait(0.4f);
            Done("02_skin_open");

            // 3. Split the external oblique along the same line, then hold its edges open too.
            Enter(3);
            Look(mid - n * 0.01f, yaw + 12f, 66f, 0.28f);
            float shrink = (1f - MuscleSplitShare) * 0.5f;
            Vector3 mStart = Vector3.Lerp(start, end, shrink), mEnd = Vector3.Lerp(start, end, 1f - shrink);
            yield return Move(Scalpel, ScalpelTip, mStart + n * 0.05f, scalpelRot, 1.4f);
            yield return Move(Scalpel, ScalpelTip, mStart - n * (MuscleDepth * 0.6f), scalpelRot, 0.6f);
            int muscleSteps = 0;
            yield return Slice(muscleCut, Scalpel, ScalpelTip, scalpelRot, mStart, mEnd, -n * 0.001f, -n * MuscleDepth, perp, 22, 2.8f, (did, r) => { if (did) muscleSteps++; });
            Debug.Log("[Surgeo] Scripted surgeon: muscle split " + muscleSteps + " of 22 blade steps cut; " + PieceReport(Muscle));
            yield return Move(Scalpel, ScalpelTip, mEnd + n * 0.06f, scalpelRot, 0.5f);
            yield return Home(Scalpel, 1.0f);
            Vector3 deepA = RetractorCranialBlade.position - n * 0.012f, deepB = RetractorCaudalBlade.position - n * 0.012f;
            // Blades down to the muscle (the skin holds stay where they are: detach them from the moving blades first).
            var skinHolds = new List<Hold>(_holds);
            _holds.Clear();
            yield return MoveTwo(RetractorCranial, RetractorCranialBlade, deepA - perp * (WoundHalfOpening - 0.004f), RetractorRot(1f),
                                 RetractorCaudal, RetractorCaudalBlade, deepB + perp * (WoundHalfOpening - 0.004f), RetractorRot(-1f), 0.8f);
            int mA = Grab(Muscle, EdgeBand(Muscle, mStart, mEnd, perp, 1f, 0.0015f, 0.014f, 0.8f), _ownerCranial, RetractorCranialBlade);
            int mB = Grab(Muscle, EdgeBand(Muscle, mStart, mEnd, perp, -1f, 0.0015f, 0.014f, 0.8f), _ownerCaudal, RetractorCaudalBlade);
            yield return MoveTwo(RetractorCranial, RetractorCranialBlade, deepA + perp * 0.002f, RetractorRot(1f),
                                 RetractorCaudal, RetractorCaudalBlade, deepB - perp * 0.002f, RetractorRot(-1f), 1.2f);
            _holds.AddRange(skinHolds);
            for (int i = 0; i < _holds.Count; i++) { Hold h = _holds[i]; h.Last = h.Point.position; _holds[i] = h; }
            Debug.Log("[Surgeo] Scripted surgeon: muscle edges held: " + mA + " and " + mB + " particles.");
            yield return Wait(0.4f);
            Done("03_muscle_split");

            // 4. Move the terminal ileum aside with a third retractor.
            Enter(4);
            Look(mid - n * 0.045f, yaw + 15f, 80f, 0.25f);
            Vector3 push = D(IleumPushDirection);
            Vector3 ileumPoint = W(IleumPushPoint);
            Quaternion deaverRot = Quaternion.LookRotation((push * 0.5f - n).normalized, (n + push * 0.3f).normalized);
            yield return Move(IleumRetractor, IleumRetractorBlade, mid + n * 0.06f, deaverRot, 1.2f);
            yield return Move(IleumRetractor, IleumRetractorBlade, ileumPoint - push * 0.004f, deaverRot, 1.2f);
            int ileumHeld = 0;
            if (Ileum != null)
                foreach (SoftBodyObject b in Ileum)
                {
                    if (b == null || b.State == null) continue;
                    _scratch.Clear();
                    b.FindParticlesNear(ileumPoint, IleumGrabRadius, _scratch);
                    ileumHeld += Grab(b, new List<int>(_scratch), _ownerIleum, IleumRetractorBlade);
                }
            yield return Move(IleumRetractor, IleumRetractorBlade, ileumPoint - push * 0.004f + push * IleumPushDistance, deaverRot, 1.6f);
            Debug.Log("[Surgeo] Scripted surgeon: terminal ileum held at " + ileumHeld + " particles and moved " + (IleumPushDistance * 1000f).ToString("0") + " mm.");
            yield return Wait(0.4f);
            Done("04_ileum_aside");

            // 5. Grasp the appendix near its base and lift it a little.
            Enter(5);
            Vector3 grasp = W(AppendixGraspPoint);
            Quaternion forcepsRot = Quaternion.LookRotation(Ortho(-perp, n), n);
            yield return Move(Forceps, ForcepsJaws, mid + n * 0.08f, forcepsRot, 1.3f);
            yield return Jaws(0f, 1f, 0.3f);
            yield return Move(Forceps, ForcepsJaws, grasp, forcepsRot, 1.6f);
            yield return Jaws(1f, 0.15f, 0.4f);
            _scratch.Clear();
            if (Appendix != null && Appendix.State != null) Appendix.FindParticlesNear(grasp, AppendixGrabRadius, _scratch);
            int appendixHeld = Grab(Appendix, new List<int>(_scratch), _ownerForceps, ForcepsJaws);
            yield return Move(Forceps, ForcepsJaws, grasp + n * AppendixLiftHeight, forcepsRot, 1.2f);
            Debug.Log("[Surgeo] Scripted surgeon: appendix held at " + appendixHeld + " particles, lifted " + (AppendixLiftHeight * 1000f).ToString("0") + " mm.");
            yield return Wait(0.4f);
            Done("05_appendix_grasped");

            // 6. Divide the appendix at its base: a cut across it, between the anchored base and the forceps.
            Enter(6);
            Vector3 axis = D(AppendixAxis);
            Vector3 cutCenter = CurrentCentreNearPlane(Appendix, W(AppendixCutPoint), axis, 0.003f);
            Vector3 edgeDir = Ortho(n, axis);
            Vector3 travel = Vector3.Cross(edgeDir, axis).normalized;
            Vector3 cutForward = (travel * 0.35f - edgeDir * 0.9f).normalized;
            Quaternion cutRot = Quaternion.LookRotation(cutForward, Vector3.Cross(cutForward, axis));
            Vector3 cutFrom = cutCenter - travel * AppendixCutHalfSize, cutTo = cutCenter + travel * AppendixCutHalfSize;
            yield return Move(Scalpel, ScalpelTip, mid + n * 0.07f, cutRot, 1.4f);
            yield return Move(Scalpel, ScalpelTip, cutFrom, cutRot, 1.4f);
            // One sweep across the whole appendix (a volume body divides cleanly in one cut); the blade is shown
            // travelling across it and the cut is made when the blade reaches the middle.
            yield return Move(Scalpel, ScalpelTip, Vector3.Lerp(cutFrom, cutTo, 0.5f), cutRot, 0.8f);
            var divide = new BladeSweep(
                CoreConvert.ToVec3(cutFrom + edgeDir * AppendixCutHalfSize), CoreConvert.ToVec3(cutFrom - edgeDir * AppendixCutHalfSize),
                CoreConvert.ToVec3(cutTo + edgeDir * AppendixCutHalfSize), CoreConvert.ToVec3(cutTo - edgeDir * AppendixCutHalfSize),
                CoreConvert.ToVec3(axis), 0.3f, 5f, 7331);
            CutResult divideResult = null;
            bool divided = appendixCut != null && appendixCut.TryCut(in divide, 5f, out divideResult);
            if (!divided) Debug.LogWarning("[Surgeo] Scripted surgeon: the appendix cut was refused: " + (divideResult != null ? divideResult.Reason : "no cuttable"));
            // A blade that passes exactly through vertices can leave a triangle or two joining the sides; a second and
            // third pass a millimetre to either side finish the division (a surgeon's second stroke).
            int passes = 1;
            float[] offsets = { 0.001f, -0.001f };
            for (int k = 0; k < offsets.Length && Procedure != null && appendixCut != null; k++)
            {
                Procedure.ComputePieces();
                if (Procedure.AppendixPieces >= 2 && Procedure.FreePieceFraction >= Procedure.FreePieceMinFraction) break;
                Vector3 o = axis * offsets[k];
                var again = new BladeSweep(
                    CoreConvert.ToVec3(cutFrom + o + edgeDir * AppendixCutHalfSize), CoreConvert.ToVec3(cutFrom + o - edgeDir * AppendixCutHalfSize),
                    CoreConvert.ToVec3(cutTo + o + edgeDir * AppendixCutHalfSize), CoreConvert.ToVec3(cutTo + o - edgeDir * AppendixCutHalfSize),
                    CoreConvert.ToVec3(axis), 0.3f, 5f, 7331);
                if (appendixCut.TryCut(in again, 5f, out _)) passes++;
            }
            yield return Move(Scalpel, ScalpelTip, cutTo, cutRot, 0.8f);
            yield return Wait(0.3f);
            int released = 0;
            if (Procedure != null)
            {
                Procedure.ComputePieces();
                if (AppendixSupport != null && Procedure.FreePieceParticles.Count > 0)
                {
                    released = Procedure.FreePieceParticles.Count;
                    AppendixSupport.Release(new List<int>(Procedure.FreePieceParticles));
                }
                Debug.Log("[Surgeo] Scripted surgeon: appendix cut " + (divided ? "made" : "refused") + " in " + passes + " pass(es); " + Procedure.AppendixPieces + " pieces, free piece " + released + " particles (" + (Procedure.FreePieceFraction * 100f).ToString("0") + " %).");
                if (Procedure.AppendixPieces < 2 && Appendix != null && Appendix.State != null)
                {
                    Matrix4x4 w2s = Appendix.WorldToSim;
                    Vector3 simPoint = w2s.MultiplyPoint3x4(cutCenter), simAxis = w2s.MultiplyVector(axis).normalized;
                    Debug.Log("[Surgeo] Scripted surgeon: still joined across the cut plane: " + SoftBodyPieces.CrossingSummary(Appendix.State, Appendix.State.Positions, CoreConvert.ToVec3(simPoint), CoreConvert.ToVec3(simAxis), 0.0004f * Appendix.WorldToSimScale));
                }
            }
            yield return Move(Scalpel, ScalpelTip, mid + n * 0.07f, cutRot, 0.8f);
            yield return Home(Scalpel, 1.0f);
            Done("06_appendix_divided");

            // 7. Take the appendix out and let it go over the kidney dish.
            Enter(7);
            Look(mid + n * 0.04f, yaw + 10f, 45f, 0.42f, 1.0f);
            yield return Move(Forceps, ForcepsJaws, mid + n * 0.10f, forcepsRot, 1.8f);
            if (DishDrop != null)
            {
                Look(DishDrop.position - Vector3.up * 0.03f, SurgeonYaw(DishDrop.position) + 20f, 50f, 0.38f, 1.4f);
                yield return Move(Forceps, ForcepsJaws, DishDrop.position + Vector3.up * 0.05f, forcepsRot, 1.6f);
                yield return Move(Forceps, ForcepsJaws, DishDrop.position, forcepsRot, 0.6f);
            }
            yield return Jaws(0.15f, 1f, 0.3f);
            LetGo(_ownerForceps);
            yield return Wait(1.6f);
            yield return Jaws(1f, 0f, 0.2f);
            yield return Home(Forceps, 1.0f);
            Done("07_appendix_removed");

            // 8. Let the ileum go back; the retractors keep the wound open for the view.
            Enter(8);
            Look(mid, yaw + 10f, 62f, 0.34f, 1.5f);
            LetGo(_ownerIleum);
            yield return Home(IleumRetractor, 1.2f);
            yield return Wait(1.0f);
            if (Procedure != null) Procedure.Measure();
            Done("08_done");
            ScriptedRunFinished = true;
            _running = false;
            // The simulated hands come back with the next reset (Backspace), so the finished wound stays in clear view.
        }

        /// <summary>
        /// Yaw of a camera that looks at the point from the patient's right side, where the surgeon stands: the side of
        /// the table the patient's right points to (the patient root's -X, the catalog frame's right).
        /// </summary>
        private float SurgeonYaw(Vector3 point)
        {
            Vector3 right = Patient != null ? -Patient.right : Vector3.forward; // patient's right in the world
            Vector3 look = Vector3.ProjectOnPlane(-right, Vector3.up);
            return look.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(look.normalized, Vector3.up).eulerAngles.y : 180f;
        }

        /// <summary>Current centre of the particles whose rest position lies within halfWidth of the plane (point, normal); the point when there are none.</summary>
        private static Vector3 CurrentCentreNearPlane(SoftBodyObject body, Vector3 point, Vector3 normal, float halfWidth)
        {
            if (body == null || body.State == null) return point;
            SoftBodyState s = body.State;
            Matrix4x4 m = body.SimToWorld;
            Vector3 sum = Vector3.zero;
            int count = 0;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i]));
                if (Mathf.Abs(Vector3.Dot(rest - point, normal)) > halfWidth || (rest - point).sqrMagnitude > 0.02f * 0.02f) continue;
                sum += body.GetParticleWorldPosition(i);
                count++;
            }
            return count > 0 ? sum / count : point;
        }
    }
}

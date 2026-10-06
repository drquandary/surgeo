using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Plays a laparoscopic appendectomy on the full body patient with laparoscopic instruments through ports, the way
    /// it is done (three ports: umbilicus 12 mm for the scope, left lower quadrant 12 mm, suprapubic 5 mm):
    /// skin incision at the umbilicus, Veress needle, insufflation (the abdomen rises), the umbilical port, the scope in
    /// and a survey, the other two ports placed under vision (the peritoneum tents and the trocar pops through), the
    /// table tilted (the small bowel slides away), the terminal ileum moved aside, the appendix grasped and lifted, the
    /// mesoappendix divided with the vessel sealer, endoloops at the base, the appendix divided, put in a bag and taken
    /// out, the field irrigated and sucked dry, the ports out under vision, the gas out and the skin closed.
    /// Every instrument moves as a lever about its port (<see cref="LapInstrument.PlaceTip"/>); the scope follows the
    /// work (the camera assistant). What is simulated is the tissue: the appendix and the terminal ileum are soft bodies
    /// held by the graspers (attachment constraints) and cut by blade sweeps; the abdominal wall changes shape
    /// (insufflation, tenting, <see cref="MeshBlend"/> and <see cref="WallDent"/>). What is scripted is the path of the
    /// instruments, like a recording of the surgeon's hands. P starts and pauses, Backspace resets.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Lap Surgeon")]
    [DefaultExecutionOrder(100)]
    public sealed class LapSurgeon : MonoBehaviour, ISurgeoScriptedRun
    {
        public LapDirector Director;
        public DesktopViewController Room;
        public Trocar PortUmbilical, PortLeftLower, PortSuprapubic;
        public LapInstrument Scalpel, Veress, GrasperLeft, GrasperRight, Maryland, Sealer, Scissors, LoopApplier, Bag, Suction;
        public Transform VeressStylet, Loop, BagPouch, GasTubing;
        public WallDent Dent;
        [Tooltip("Skin incision marks at the ports: umbilical, left lower, suprapubic (shown when cut).")]
        public GameObject[] Incisions = Array.Empty<GameObject>();
        [Tooltip("Closed skin at the ports (shown at the end).")]
        public GameObject[] Closures = Array.Empty<GameObject>();
        [Tooltip("The port sites on the flat and on the gas filled abdomen (patient root space): the marks ride on the wall.")]
        public Vector3[] IncisionRest = Array.Empty<Vector3>(), IncisionDomed = Array.Empty<Vector3>();
        public LayeredTissueBody Appendix;
        public LayeredTissueBody Mesoappendix;
        [Tooltip("Points on the mesoappendix (rest, patient root space) where the sealer bites, from the tip of the appendix to the base.")]
        public Vector3[] MesoBiteLine = Array.Empty<Vector3>();
        public SoftBodyRestSupport AppendixSupport;
        public SoftBodyObject[] Ileum = Array.Empty<SoftBodyObject>();
        [Tooltip("Counts the appendix pieces (its wall steps are not used here).")]
        public AppendectomyProcedure Pieces;
        public LapAppendectomyProcedure Procedure;
        public ParticleSystem Smoke;

        [Header("Plan (patient root space: catalog frame)")]
        public Vector3 AppendixBase, AppendixTip, AppendixCentre, AppendixAxis = Vector3.right;
        public Vector3 IleumPoint;

        [Header("Timing")]
        public float Speed = 1f;
        public bool DirectCamera = true;
        public float HoldCompliance = 1e-6f;
        public float AppendixGrabRadius = 0.006f, IleumGrabRadius = 0.01f;

        public static readonly string[] PhaseTitles =
        {
            "Ready (P to start)", "Skin incision at the umbilicus", "Veress needle in, abdomen filled with gas (12 mmHg)", "Umbilical 12 mm port",
            "Laparoscope in, survey of the abdomen", "Left lower quadrant 12 mm port under vision", "Suprapubic 5 mm port under vision",
            "Table tilted head down, left side down: the small bowel slides away", "Terminal ileum moved aside, appendix found",
            "Appendix grasped and lifted", "Mesoappendix divided with the vessel sealer", "Endoloops at the base of the appendix",
            "Appendix divided between the loops", "Appendix in the bag, out through the left port", "Irrigation and suction",
            "Ports out under vision, gas out", "Skin closed", "Done"
        };

        public string Phase { get; private set; } = "Ready";
        public int PhaseIndex { get; private set; }
        public bool Paused { get; private set; }
        public bool ScriptedRunActive => _running;
        public bool ScriptedRunFinished { get; private set; }
        public string StatusLine => "step " + PhaseIndex + " " + Phase + (Procedure != null ? "; " + Procedure.Status() : "");
        public event Action<string> Milestone;

        struct Hold { public SoftBodyObject Body; public int Owner; public Transform Point; public Vector3 Last; }

        readonly List<Hold> _holds = new List<Hold>();
        readonly List<int> _scratch = new List<int>(256);
        readonly List<Ligature> _ties = new List<Ligature>();
        /// <summary>The endoloop's ring radius (m) on its pusher, open (the factory's ring).</summary>
        const float LoopOpenRadius = 0.012f;
        /// <summary>The waist (m, outer radius) a tied endoloop squeezes the appendix to.</summary>
        const float LoopTiedRadius = 0.0016f;
        readonly Dictionary<Transform, Pose> _rest = new Dictionary<Transform, Pose>();
        readonly WaitForFixedUpdate _wait = new WaitForFixedUpdate();
        Coroutine _run;
        bool _running;
        int _ownerLeft, _ownerRight, _ownerBag;

        // The camera assistant: where the scope looks and from how far, followed smoothly.
        bool _scopeOn;
        Vector3 _aim, _aimGoal;
        float _dist = 0.08f, _distGoal = 0.08f;

        const int DentUmbilical = 1, DentLeftLower = 2, DentSuprapubic = 3, DentVeress = 4;

        void Awake()
        {
            foreach (LapInstrument i in Instruments()) if (i != null) _rest[i.transform] = new Pose(i.transform.position, i.transform.rotation);
            _ownerLeft = GrabOwnerIds.Next();
            _ownerRight = GrabOwnerIds.Next();
            _ownerBag = GrabOwnerIds.Next();
        }

        void Start()
        {
            if (SurgeoCommandLine.Has("-surgeo-no-director")) DirectCamera = false;
            ResetScene();
        }

        IEnumerable<LapInstrument> Instruments()
        {
            yield return Scalpel; yield return Veress; yield return GrasperLeft; yield return GrasperRight; yield return Maryland;
            yield return Sealer; yield return Scissors; yield return LoopApplier; yield return Bag; yield return Suction;
        }

        void Update()
        {
            if (SurgeoInput.KeyDown(SurgeoKey.P))
            {
                if (!_running) BeginScriptedRun();
                else Paused = !Paused;
            }
            if (SurgeoInput.KeyDown(SurgeoKey.Backspace)) ResetScene();
        }

        void LateUpdate()
        {
            // The port marks ride on the wall as it rises and falls.
            float w = Director != null && Director.Insufflation != null ? Director.Insufflation.Weight : 0f;
            for (int i = 0; i < Mathf.Min(IncisionRest.Length, IncisionDomed.Length); i++)
            {
                Vector3 p = W(Vector3.Lerp(IncisionRest[i], IncisionDomed[i], w));
                if (i < Incisions.Length && Incisions[i] != null) Incisions[i].transform.position = p;
                if (i < Closures.Length && Closures[i] != null) Closures[i].transform.position = p;
            }
            if (!_scopeOn || Director == null || PortUmbilical == null) return;
            float k = 1f - Mathf.Exp(-Time.deltaTime * 2.2f * Mathf.Max(0.2f, Speed));
            _aim = Vector3.Lerp(_aim, _aimGoal, k);
            _dist = Mathf.Lerp(_dist, _distGoal, k);
            Director.AimScope(PortUmbilical.transform.position, _aim, _dist);
            if (Director.Scope != null) PortUmbilical.AlignWith(Director.Scope.forward);
        }

        // ------------------------------------------------------------------ control

        public void BeginScriptedRun()
        {
            ResetScene();
            if (Room != null) Room.ReleaseToScript();
            ScriptedRunFinished = false;
            _run = StartCoroutine(Run());
        }

        public void ResetScene()
        {
            if (_run != null) StopCoroutine(_run);
            _run = null;
            _running = false;
            Paused = false;
            ReleaseAll();
            foreach (var kv in _rest) kv.Key.SetPositionAndRotation(kv.Value.position, kv.Value.rotation);
            foreach (LapInstrument i in Instruments()) if (i != null) { i.Jaw = 0f; i.Active = false; i.Port = null; }
            foreach (Trocar t in new[] { PortUmbilical, PortLeftLower, PortSuprapubic })
                if (t != null) { t.Insertion = 0f; t.ObturatorOut = 0f; t.gameObject.SetActive(false); }
            foreach (GameObject g in Incisions) if (g != null) g.SetActive(false);
            foreach (GameObject g in Closures) if (g != null) g.SetActive(false);
            if (Dent != null) Dent.ClearAll();
            if (Director != null)
            {
                if (Director.Insufflation != null) Director.Insufflation.SetWeight(0f);
                if (Director.BowelSlide != null) Director.BowelSlide.SetWeight(0f);
                if (Director.Endoscope != null) Director.Endoscope.ExitScope();
                Director.ParkScope();
            }
            if (GasTubing != null) GasTubing.gameObject.SetActive(false);
            if (Loop != null) Loop.gameObject.SetActive(true);
            foreach (Ligature tie in _ties)
            {
                if (tie == null) continue;
                if (tie.Visual != null) Destroy(tie.Visual.gameObject);
                Destroy(tie.gameObject);
            }
            _ties.Clear();
            _scopeOn = false;
            if (Procedure != null) Procedure.Restart();
            Phase = PhaseTitles[0];
            PhaseIndex = 0;
        }

        void ReleaseAll()
        {
            foreach (Hold h in _holds) if (h.Body != null) h.Body.RemoveAttachments(h.Owner);
            _holds.Clear();
        }

        void Enter(int index)
        {
            PhaseIndex = index;
            Phase = PhaseTitles[Mathf.Clamp(index, 0, PhaseTitles.Length - 1)];
            Debug.Log("[Surgeo] Lap surgeon: " + Phase);
        }

        /// <summary>A picture of the moment (with -surgeo-step-shots) without ending the step.</summary>
        void Moment(string name)
        {
            Debug.Log("[Surgeo] Lap surgeon moment: " + name);
            Milestone?.Invoke(name);
        }

        void Done(string milestone)
        {
            if (Procedure != null) Procedure.Measure();
            Debug.Log("[Surgeo] Lap surgeon finished '" + Phase + "' (" + milestone + ")" + (Procedure != null ? ": " + Procedure.Status() : ""));
            Milestone?.Invoke(milestone);
        }

        // ------------------------------------------------------------------ geometry

        Transform Patient => Director != null ? Director.Patient : null;
        Vector3 W(Vector3 local) => Patient != null ? Patient.TransformPoint(local) : local;
        Vector3 D(Vector3 local) => (Patient != null ? Patient.TransformDirection(local) : local).normalized;
        Vector3 Anterior => D(new Vector3(0f, 0f, -1f));
        Vector3 Cranial => D(new Vector3(0f, 1f, 0f));
        Vector3 PatientLeft => D(new Vector3(1f, 0f, 0f));

        static float Smooth(float t) => t * t * (3f - 2f * t);

        IEnumerator Wait(float seconds)
        {
            float duration = seconds / Mathf.Max(0.05f, Speed);
            for (float t = 0f; t < duration; t += Time.fixedDeltaTime)
            {
                while (Paused) yield return _wait;
                yield return _wait;
            }
        }

        /// <summary>Runs f(s) with s going smoothly from 0 to 1 over seconds (physics steps), dragging the holds.</summary>
        IEnumerator Tween(float seconds, Action<float> f)
        {
            float duration = Mathf.Max(0.02f, seconds / Mathf.Max(0.05f, Speed));
            for (float t = 0f; t < duration; )
            {
                while (Paused) yield return _wait;
                t += Time.fixedDeltaTime;
                f(Smooth(Mathf.Clamp01(t / duration)));
                FollowHolds();
                yield return _wait;
            }
        }

        /// <summary>Places an instrument with its tip at the point, the shaft through the port's pivot (the port turns with it).</summary>
        void Through(LapInstrument inst, Trocar port, Vector3 tip, float roll)
        {
            if (inst == null || port == null) return;
            Vector3 pivot = port.transform.position;
            inst.PlaceTip(tip, pivot, Anterior, roll);
            port.AlignWith(tip - pivot);
            inst.Port = port;
        }

        /// <summary>The tip moves in a straight line (inside the abdomen) to the point; the instrument levers about the port.</summary>
        IEnumerator MoveTip(LapInstrument inst, Trocar port, Vector3 to, float seconds, float roll = 0f)
        {
            if (inst == null || port == null) yield break;
            Vector3 from = inst.Tip.position;
            yield return Tween(seconds, s => Through(inst, port, Vector3.Lerp(from, to, s), roll));
        }

        /// <summary>
        /// From the table into the port: lifted to above the port on its axis (the tip 12 cm out), then in along the port
        /// axis until the tip is depth past the pivot.
        /// </summary>
        IEnumerator InsertInto(LapInstrument inst, Trocar port, float depth, float seconds, float roll = 0f)
        {
            if (inst == null || port == null) yield break;
            Vector3 axis = port.transform.forward, pivot = port.transform.position;
            Vector3 outside = pivot - axis * 0.14f;
            Pose start = new Pose(inst.transform.position, inst.transform.rotation);
            Quaternion along = Quaternion.AngleAxis(roll, axis) * Quaternion.LookRotation(axis, Vector3.ProjectOnPlane(Anterior, axis).normalized);
            Vector3 tipOffset = inst.Tip.localPosition;
            Vector3 rootOutside = outside - along * tipOffset;
            yield return Tween(seconds * 0.45f, s =>
            {
                Vector3 lift = Vector3.up * 0.15f * Mathf.Sin(Mathf.PI * s);
                inst.transform.SetPositionAndRotation(Vector3.Lerp(start.position, rootOutside, s) + lift, Quaternion.Slerp(start.rotation, along, s));
            });
            yield return Tween(seconds * 0.55f, s => Through(inst, port, pivot + axis * Mathf.Lerp(-0.14f, depth, s), roll));
        }

        /// <summary>Out of the port along its axis and back to the table.</summary>
        IEnumerator Withdraw(LapInstrument inst, float seconds)
        {
            if (inst == null) yield break;
            Trocar port = inst.Port;
            if (port != null)
            {
                Vector3 axis = inst.transform.forward, pivot = port.transform.position;
                Vector3 from = inst.Tip.position;
                float d0 = Vector3.Dot(from - pivot, axis);
                yield return Tween(seconds * 0.5f, s => inst.PlaceTip(pivot + axis * Mathf.Lerp(d0, -0.14f, s), pivot, Anterior));
            }
            inst.Port = null;
            if (_rest.TryGetValue(inst.transform, out Pose rest))
            {
                Pose start = new Pose(inst.transform.position, inst.transform.rotation);
                yield return Tween(seconds * 0.5f, s =>
                {
                    Vector3 lift = Vector3.up * 0.12f * Mathf.Sin(Mathf.PI * s);
                    inst.transform.SetPositionAndRotation(Vector3.Lerp(start.position, rest.position, s) + lift, Quaternion.Slerp(start.rotation, rest.rotation, s));
                });
            }
        }

        IEnumerator Jaws(LapInstrument inst, float to, float seconds)
        {
            if (inst == null) yield break;
            float from = inst.Jaw;
            yield return Tween(seconds, s => inst.Jaw = Mathf.Lerp(from, to, s));
        }

        // ------------------------------------------------------------------ holds

        int Grab(SoftBodyObject body, Vector3 point, float radius, int owner, Transform follow)
        {
            if (body == null || body.State == null) return 0;
            _scratch.Clear();
            body.FindParticlesNear(point, radius, _scratch);
            foreach (int p in _scratch) body.AddAttachment(p, body.GetParticleWorldPosition(p), HoldCompliance, 1f, owner, 0f);
            if (_scratch.Count > 0) _holds.Add(new Hold { Body = body, Owner = owner, Point = follow, Last = follow.position });
            return _scratch.Count;
        }

        void LetGo(int owner)
        {
            for (int i = _holds.Count - 1; i >= 0; i--)
            {
                if (_holds[i].Owner != owner) continue;
                if (_holds[i].Body != null) _holds[i].Body.RemoveAttachments(owner);
                _holds.RemoveAt(i);
            }
        }

        void FollowHolds()
        {
            for (int i = 0; i < _holds.Count; i++)
            {
                Hold h = _holds[i];
                if (h.Body == null || h.Point == null) continue;
                Vector3 delta = h.Point.position - h.Last;
                if (delta.sqrMagnitude < 1e-12f) continue;
                h.Body.MoveAttachments(h.Owner, w => w + delta);
                h.Last = h.Point.position;
                _holds[i] = h;
            }
        }

        void FixedUpdate() => FollowHolds();

        // ------------------------------------------------------------------ camera

        void Look(Vector3 pivot, float yaw, float pitch, float distance, float seconds = 1.5f)
        {
            if (!DirectCamera || Room == null) return;
            if (Director != null && Director.Endoscope != null && Director.Endoscope.InScope) Director.Endoscope.ExitScope();
            Room.FlyTo(new DesktopViewController.View { Name = Phase, Pivot = pivot, Yaw = yaw, Pitch = pitch, Distance = distance }, seconds / Mathf.Max(0.05f, Speed));
        }

        /// <summary>The scope looks at the point from about distance (world), followed smoothly; snap jumps there.</summary>
        void Scope(Vector3 target, float distance, bool snap = false)
        {
            _aimGoal = target;
            _distGoal = distance;
            if (snap || !_scopeOn) { _aim = target; _dist = distance; }
            _scopeOn = true;
            if (DirectCamera && Director != null && Director.Endoscope != null && !Director.Endoscope.InScope) Director.Endoscope.EnterScope();
        }

        // ------------------------------------------------------------------ ports

        /// <summary>
        /// A trocar goes in: pushed along its axis with a twist, the wall tents in round it (skin, muscle and peritoneum
        /// move with the point) until the point goes through and the wall springs back round the cannula; then the
        /// obturator comes out.
        /// </summary>
        IEnumerator PlacePort(Trocar port, int dentId, float seconds, float tent = 0.018f, string moment = null)
        {
            if (port == null) yield break;
            port.gameObject.SetActive(true);
            port.Insertion = 0f;
            port.ObturatorOut = 0f;
            Quaternion baseRot = port.transform.rotation;
            Vector3 axis = port.transform.forward;
            Vector3 skin = port.transform.position - axis * port.PivotDepth;
            float popAt = 0.55f; // share of the push when the point goes through
            bool shot = false;
            yield return Tween(seconds, s =>
            {
                if (moment != null && !shot && s >= popAt * 0.85f) { shot = true; Moment(moment); }
                port.Insertion = s;
                port.transform.rotation = Quaternion.AngleAxis(25f * Mathf.Sin(s * Mathf.PI * 6f), axis) * baseRot;
                if (Dent != null)
                {
                    float depth = s < popAt ? tent * Smooth(s / popAt) : Mathf.Lerp(tent, 0.003f, Smooth(Mathf.Clamp01((s - popAt) / 0.08f)));
                    Dent.Set(dentId, skin, axis, s < popAt ? 0.03f : Mathf.Lerp(0.03f, port.Diameter * 1.6f, Mathf.Clamp01((s - popAt) / 0.08f)), depth, 0.05f);
                }
            });
            port.transform.rotation = baseRot;
            yield return Wait(0.3f);
            yield return Tween(0.8f, s => port.ObturatorOut = s);
        }

        IEnumerator RemovePort(Trocar port, int dentId, float seconds)
        {
            if (port == null) yield break;
            Vector3 axis = port.transform.forward;
            yield return Tween(seconds, s => port.Insertion = 1f - s);
            if (Dent != null) Dent.Clear(dentId);
            port.gameObject.SetActive(false);
        }

        // ------------------------------------------------------------------ the procedure

        IEnumerator Run()
        {
            _running = true;
            Transform root = Patient;
            Vector3 umbilicus = Director != null ? W(Director.PortUmbilical) : transform.position;
            Vector3 llq = Director != null ? W(Director.PortLeftLower) : umbilicus;
            Vector3 supra = Director != null ? W(Director.PortSuprapubic) : umbilicus;
            Vector3 appBase = W(AppendixBase), appTip = W(AppendixTip), appCentre = W(AppendixCentre);
            // Before the gas goes in the umbilicus lies on the flat abdomen.
            Vector3 umbFlat = IncisionRest.Length > 0 ? W(IncisionRest[0]) : umbilicus;

            // 1. Skin incision at the umbilicus (1.2 cm in the lower fold).
            Enter(1);
            Look(umbFlat, 0f, 58f, 0.32f, 2f);
            yield return Wait(1.0f);
            if (Scalpel != null)
            {
                Vector3 axis = D(new Vector3(0f, 0f, 1f));
                Vector3 a = umbFlat + Cranial * 0.004f - axis * 0.002f, b = umbFlat - Cranial * 0.008f + axis * 0.003f;
                Pose start = new Pose(Scalpel.transform.position, Scalpel.transform.rotation);
                Quaternion rot = Quaternion.LookRotation(axis, -Cranial) * Quaternion.Euler(-35f, 0f, 0f);
                Vector3 above = a - rot * Scalpel.Tip.localPosition - axis * 0.04f;
                yield return Tween(1.6f, s => Scalpel.transform.SetPositionAndRotation(Vector3.Lerp(start.position, above, s) + Vector3.up * 0.1f * Mathf.Sin(Mathf.PI * s), Quaternion.Slerp(start.rotation, rot, s)));
                yield return Tween(0.6f, s => Scalpel.transform.SetPositionAndRotation(Vector3.Lerp(above, a - rot * Scalpel.Tip.localPosition, s), rot));
                if (Incisions.Length > 0 && Incisions[0] != null) Incisions[0].SetActive(true);
                yield return Tween(0.5f, s => Scalpel.transform.SetPositionAndRotation(Vector3.Lerp(a, b, 0.5f * s) - rot * Scalpel.Tip.localPosition, rot));
                Moment("01a_incising");
                yield return Tween(0.5f, s => Scalpel.transform.SetPositionAndRotation(Vector3.Lerp(a, b, 0.5f + 0.5f * s) - rot * Scalpel.Tip.localPosition, rot));
                yield return Tween(0.5f, s => Scalpel.transform.SetPositionAndRotation(b - rot * Scalpel.Tip.localPosition - axis * 0.05f * s, rot));
                yield return HomeFree(Scalpel, 1.2f);
            }
            Done("01_skin_incision");

            // 2. Veress needle: through the wall towards the pelvis (two clicks: fascia, peritoneum), gas in.
            Enter(2);
            Look(umbFlat, 15f, 38f, 0.3f, 1.5f);
            if (Veress != null)
            {
                Vector3 inward = (D(new Vector3(0f, 0f, 1f)) - Cranial * 0.6f).normalized; // aimed at the pelvis
                Vector3 entry = umbFlat;
                Quaternion rot = Quaternion.LookRotation(inward, Vector3.ProjectOnPlane(Cranial, inward).normalized);
                Pose start = new Pose(Veress.transform.position, Veress.transform.rotation);
                Vector3 rootAt(float d) => entry + inward * d - rot * Veress.Tip.localPosition;
                yield return Tween(1.6f, s => Veress.transform.SetPositionAndRotation(Vector3.Lerp(start.position, rootAt(-0.05f), s) + Vector3.up * 0.1f * Mathf.Sin(Mathf.PI * s), Quaternion.Slerp(start.rotation, rot, s)));
                // Pushed in: the wall dents until each layer gives (two clicks); the stylet springs forward.
                float[] clicks = { 0.012f, 0.03f };
                float depth = -0.002f;
                foreach (float c in clicks)
                {
                    float d0 = depth;
                    yield return Tween(0.9f, s =>
                    {
                        depth = Mathf.Lerp(d0, c, s);
                        Veress.transform.SetPositionAndRotation(rootAt(depth), rot);
                        if (Dent != null) Dent.Set(DentVeress, entry, inward, 0.022f, Mathf.Max(0f, depth) * 0.45f * s, 0.05f);
                        if (VeressStylet != null) VeressStylet.localPosition = new Vector3(0f, 0f, -0.0012f);
                    });
                    if (Dent != null) Dent.Set(DentVeress, entry, inward, 0.006f, 0.001f, 0.05f);
                    if (VeressStylet != null) VeressStylet.localPosition = Vector3.zero;
                    yield return Wait(0.35f);
                }
                Moment("02a_veress_in");
                if (GasTubing != null) { GasTubing.gameObject.SetActive(true); GasTubing.SetParent(Veress.transform, false); GasTubing.localPosition = new Vector3(0f, 0.006f, 0.012f); GasTubing.localRotation = Quaternion.Euler(-90f, 0f, 0f); }
                // Insufflation: 12 mmHg, the wall rises (about 3 litres of CO2).
                Look(umbFlat + Cranial * 0.02f, 0f, 6f, 0.75f, 1.5f);
                yield return Wait(1.2f);
                if (Director != null && Director.Insufflation != null)
                {
                    MeshBlend blend = Director.Insufflation;
                    Vector3 skinRest = entry;
                    for (int half = 0; half < 2; half++)
                    {
                        float s0 = half * 0.5f;
                        yield return Tween(4.5f, u =>
                        {
                            float s = s0 + 0.5f * u;
                            blend.SetWeight(s);
                            // The needle rides on the rising wall.
                            Vector3 rise = W(Director.PortUmbilical) - skinRest;
                            Veress.transform.SetPositionAndRotation(rootAt(depth) + rise * s, rot);
                            if (Procedure != null) Procedure.Pressure = 12f * s;
                        });
                        if (half == 0) Moment("02b_abdomen_filling");
                    }
                }
                yield return Wait(0.8f);
                Look(W(Director.PortUmbilical), 0f, 45f, 0.4f, 1.2f);
                yield return Wait(0.8f);
                if (GasTubing != null) GasTubing.gameObject.SetActive(false);
                if (Dent != null) Dent.Clear(DentVeress);
                yield return HomeFree(Veress, 1.2f);
            }
            Done("02_veress_insufflation");

            // 3. The umbilical 12 mm port (twisted in; the wall tents and gives).
            Enter(3);
            umbilicus = W(Director.PortUmbilical);
            Look(umbilicus, 10f, 45f, 0.3f, 1.0f);
            yield return PlacePort(PortUmbilical, DentUmbilical, 3.2f, moment: "03a_umbilical_trocar_tenting");
            if (GasTubing != null && PortUmbilical != null) { GasTubing.gameObject.SetActive(true); GasTubing.SetParent(PortUmbilical.Body, true); }
            Done("03_umbilical_port");

            // 4. The scope in through the port and a look round (right lower quadrant, pelvis, upper abdomen).
            Enter(4);
            if (Director != null && Director.Scope != null && PortUmbilical != null)
            {
                Transform scope = Director.Scope;
                Vector3 axis = PortUmbilical.transform.forward, pivot = PortUmbilical.transform.position;
                Quaternion rot = Quaternion.LookRotation(axis, Vector3.ProjectOnPlane(Anterior, axis).normalized);
                Vector3 tipLocal = Director.Endoscope.Tip.localPosition;
                Pose start = new Pose(scope.position, scope.rotation);
                yield return Tween(1.4f, s => scope.SetPositionAndRotation(Vector3.Lerp(start.position, pivot - axis * 0.12f - rot * tipLocal, s), Quaternion.Slerp(start.rotation, rot, s)));
                // The view switches to the scope while it slides down the cannula into the abdomen.
                if (DirectCamera && Director.Endoscope != null) Director.Endoscope.EnterScope();
                yield return Tween(2.2f, s => scope.SetPositionAndRotation(pivot + axis * Mathf.Lerp(-0.12f, 0.06f, s) - rot * tipLocal, rot));
                _aim = Director.Endoscope.ViewPose().position + Director.Endoscope.ViewPose().rotation * Vector3.forward * 0.08f;
                _dist = 0.08f;
                Scope(appBase + Anterior * 0.02f, 0.11f);
                yield return Wait(2.5f);
                Scope(W(new Vector3(0f, 0.82f, -0.10f)), 0.11f);
                yield return Wait(2.5f);
                Scope(W(new Vector3(-0.04f, 1.06f, -0.14f)), 0.12f);
                yield return Wait(2.2f);
            }
            Done("04_scope_survey");

            // 5. Left lower quadrant 12 mm port under vision: the peritoneum tents and the trocar comes through.
            Enter(5);
            if (PortLeftLower != null)
            {
                Scope(PortLeftLower.transform.position + PortLeftLower.transform.forward * 0.02f, 0.09f);
                yield return Wait(1.8f);
                if (Incisions.Length > 1 && Incisions[1] != null) Incisions[1].SetActive(true);
                yield return PlacePort(PortLeftLower, DentLeftLower, 3.0f, moment: "05a_trocar_tenting_peritoneum");
            }
            Done("05_left_lower_port");

            // 6. Suprapubic 5 mm port under vision.
            Enter(6);
            if (PortSuprapubic != null)
            {
                Scope(PortSuprapubic.transform.position + PortSuprapubic.transform.forward * 0.02f, 0.09f);
                yield return Wait(1.8f);
                if (Incisions.Length > 2 && Incisions[2] != null) Incisions[2].SetActive(true);
                yield return PlacePort(PortSuprapubic, DentSuprapubic, 2.6f, moment: "06a_trocar_tenting_peritoneum");
            }
            Done("06_suprapubic_port");

            // 7. Table tilted: the small bowel slides out of the right lower quadrant.
            Enter(7);
            Scope(appBase + Anterior * 0.03f + Cranial * 0.01f, 0.12f);
            yield return Wait(1.0f);
            if (Director != null && Director.BowelSlide != null)
            {
                MeshBlend slide = Director.BowelSlide;
                yield return Tween(6f, s => slide.SetWeight(s));
            }
            yield return Wait(0.8f);
            Done("07_table_tilted");

            // 8. The left grasper (left lower port) moves the terminal ileum medially: the appendix comes into view.
            Enter(8);
            Vector3 ileum = W(IleumPoint);
            Scope(Vector3.Lerp(ileum, appBase, 0.5f) + Anterior * 0.01f, 0.09f);
            if (GrasperLeft != null && PortLeftLower != null)
            {
                yield return InsertInto(GrasperLeft, PortLeftLower, 0.06f, 2.4f);
                yield return Jaws(GrasperLeft, 1f, 0.4f);
                yield return MoveTip(GrasperLeft, PortLeftLower, ileum + Anterior * 0.004f, 2.0f);
                yield return Jaws(GrasperLeft, 0.2f, 0.4f);
                int held = 0;
                foreach (SoftBodyObject b in Ileum) held += Grab(b, GrasperLeft.Tip.position, IleumGrabRadius, _ownerLeft, GrasperLeft.Tip);
                Debug.Log("[Surgeo] Lap surgeon: terminal ileum held at " + held + " particles.");
                Moment("08a_ileum_held");
                yield return MoveTip(GrasperLeft, PortLeftLower, ileum + PatientLeft * 0.03f + Cranial * 0.015f + Anterior * 0.012f, 2.2f);
            }
            Scope(appCentre + Anterior * 0.01f, 0.08f);
            yield return Wait(1.2f);
            Done("08_appendix_found");

            // 9. The suprapubic grasper takes the appendix near its tip and lifts it towards the front wall.
            Enter(9);
            if (GrasperRight != null && PortSuprapubic != null)
            {
                yield return InsertInto(GrasperRight, PortSuprapubic, 0.05f, 2.2f);
                Vector3 grasp = Vector3.Lerp(appBase, appTip, 0.8f);
                yield return Jaws(GrasperRight, 1f, 0.4f);
                yield return MoveTip(GrasperRight, PortSuprapubic, grasp + Anterior * 0.003f, 2.0f);
                yield return Jaws(GrasperRight, 0.15f, 0.4f);
                int held = Appendix != null ? Grab(Appendix.Body, GrasperRight.Tip.position, AppendixGrabRadius, _ownerRight, GrasperRight.Tip) : 0;
                Debug.Log("[Surgeo] Lap surgeon: appendix held at " + held + " particles.");
                yield return MoveTip(GrasperRight, PortSuprapubic, grasp + Anterior * 0.025f - PatientLeft * 0.01f, 2.4f);
            }
            Scope(Vector3.Lerp(appBase, appTip, 0.5f) + Anterior * 0.015f, 0.08f);
            yield return Wait(1.2f);
            Done("09_appendix_lifted");

            // 10. Mesoappendix divided: vessel sealer bites from the tip towards the base, a quarter of the way from the
            // appendix to the root; each bite closes on the fold, seals (smoke) and cuts.
            Enter(10);
            if (Sealer != null && PortLeftLower != null)
            {
                LetGo(_ownerLeft);
                yield return Withdraw(GrasperLeft, 1.6f);
                yield return InsertInto(Sealer, PortLeftLower, 0.06f, 2.2f);
                CuttableObject mesoCut = Mesoappendix != null ? Mesoappendix.GetComponent<CuttableObject>() : null;
                int cuts = 0;
                for (int k = 0; k + 1 < MesoBiteLine.Length; k += 2)
                {
                    int k1 = Mathf.Min(k + 2, MesoBiteLine.Length - 1);
                    Vector3 p0 = CurrentNear(Mesoappendix != null ? Mesoappendix.Body : null, W(MesoBiteLine[k]), 0.003f);
                    Vector3 p1 = CurrentNear(Mesoappendix != null ? Mesoappendix.Body : null, W(MesoBiteLine[k1]), 0.003f);
                    Vector3 mid = (p0 + p1) * 0.5f;
                    Vector3 normal = SheetNormal(Mesoappendix != null ? Mesoappendix.Body : null, mid);
                    Scope(mid, 0.065f);
                    yield return Jaws(Sealer, 1f, 0.3f);
                    // The jaws over the fold (the sheet between them: the instrument's up along the sheet's normal).
                    yield return MoveTipOriented(Sealer, PortLeftLower, mid, normal, 1.2f);
                    yield return Jaws(Sealer, 0f, 0.35f);
                    Sealer.Active = true;
                    if (Smoke != null) { Smoke.transform.position = Sealer.Tip.position; Smoke.Play(); }
                    // The jaws seal: the tissue between them turns white tan over the second.
                    Vector3 c0 = p0, c1 = p1;
                    yield return Tween(1.2f, s2 => Coagulate(Mesoappendix, c0, c1, s2));
                    if (k == 0) Moment("10a_first_seal");
                    if (mesoCut != null) { int c = 0; yield return SealCut(mesoCut, Mesoappendix, p0, p1, normal, 12, n => c = n); cuts += c; }
                    Sealer.Active = false;
                    if (Smoke != null) Smoke.Stop();
                    yield return Jaws(Sealer, 0.8f, 0.3f);
                }
                Debug.Log("[Surgeo] Lap surgeon: mesoappendix cut " + cuts + " times" + (Mesoappendix != null && Mesoappendix.Model != null ? ", " + Mesoappendix.Model.Incisions.Count + " incisions" : "") + ".");
                yield return Withdraw(Sealer, 1.6f);
            }
            Done("10_mesoappendix_divided");

            // 11. Endoloops: two at the base, one 1.5 cm further out.
            Enter(11);
            if (LoopApplier != null && PortLeftLower != null && Loop != null)
            {
                float[] at = { 0.08f, 0.14f, 0.32f };
                foreach (float t in at)
                {
                    Loop.gameObject.SetActive(true);
                    Loop.SetParent(LoopApplier.transform, false);
                    Loop.localPosition = LoopApplier.Tip.localPosition + Vector3.forward * 0.012f;
                    Loop.localRotation = Quaternion.identity;
                    Loop.localScale = Vector3.one;
                    yield return InsertInto(LoopApplier, PortLeftLower, 0.03f, 2.0f);
                    Vector3 tipP = CurrentAxisPoint(1f);
                    Scope(Vector3.Lerp(tipP, CurrentAxisPoint(t), 0.5f), 0.08f);
                    // Over the tip and slid down the appendix to its place.
                    Vector3 axisW = (CurrentAxisPoint(1f) - CurrentAxisPoint(0f)).normalized;
                    yield return MoveTip(LoopApplier, PortLeftLower, tipP + axisW * 0.02f, 1.6f);
                    Vector3 place = CurrentAxisPoint(t);
                    yield return MoveTip(LoopApplier, PortLeftLower, place + axisW * 0.012f, 2.2f);
                    // Cinched: the loop closes on the appendix's surface, is tied there (a Ligature holds the band of
                    // the wall it goes round) and the knot is pushed down, squeezing the appendix to a waist.
                    Vector3 centre = place;
                    Loop.SetParent(null, true);
                    Vector3 s0 = Loop.localScale;
                    float surface = AppendixRadiusAt(place, axisW);
                    float closed = Mathf.Max(0.0015f, surface + 0.0005f) / LoopOpenRadius;
                    yield return Tween(0.9f, s =>
                    {
                        Loop.position = Vector3.Lerp(Loop.position, centre, 0.25f);
                        Loop.rotation = Quaternion.Slerp(Loop.rotation, Quaternion.LookRotation(axisW, Anterior), 0.25f);
                        Loop.localScale = s0 * Mathf.Lerp(1f, closed, s);
                    });
                    if (Procedure != null) Procedure.LoopsPlaced++;
                    Transform placed = Instantiate(Loop.gameObject, Loop.position, Loop.rotation).transform;
                    placed.localScale = Vector3.one;
                    placed.name = "Endoloop " + (Procedure != null ? Procedure.LoopsPlaced : 0);
                    Loop.gameObject.SetActive(false);
                    Transform thread = placed.Find("Loop thread"), tail = placed.Find("Loop tail");
                    if (tail != null) { tail.localPosition = new Vector3(0f, 0f, -0.004f); tail.localScale = new Vector3(1f, 1f, 0.004f); }
                    Ligature tie = Appendix != null && Appendix.Body != null
                        ? Ligature.Tie(Appendix.Body, CurrentAxisPoint(t), axisW, 0.002f, 0.012f, 0f, placed, thread != null ? thread.GetComponent<MeshFilter>() : null)
                        : null;
                    if (tie != null)
                    {
                        tie.name = placed.name + " tie";
                        _ties.Add(tie);
                        float r0 = tie.StartRadius;
                        Vector3 push = place - axisW * 0.004f;
                        StartCoroutine(MoveTip(LoopApplier, PortLeftLower, push, 1.2f));
                        yield return Tween(1.2f, s => tie.Radius = Mathf.Lerp(r0, LoopTiedRadius, s * s * (3f - 2f * s)));
                        if (_ties.Count == 1) Moment("11a_first_loop_tied");
                        Debug.Log("[Surgeo] Lap surgeon: endoloop " + placed.name + " tied on " + tie.Count + " particles, radius " + (r0 * 1000f).ToString("F1") + " mm to " + (tie.Radius * 1000f).ToString("F1") + " mm.");
                    }
                    else
                    {
                        placed.localScale = Loop.localScale;
                    }
                    // The thread is cut above the knot (the scissors' work, shown as the pusher drawing back).
                    yield return Withdraw(LoopApplier, 1.6f);
                }
            }
            Done("11_endoloops");

            // 12. Divided between the second and third loop (scissors).
            Enter(12);
            if (Scissors != null && PortLeftLower != null && Appendix != null)
            {
                yield return InsertInto(Scissors, PortLeftLower, 0.05f, 2.0f);
                Vector3 cut = CurrentAxisPoint(0.23f);
                Vector3 axisW = (CurrentAxisPoint(1f) - CurrentAxisPoint(0f)).normalized;
                Scope(cut, 0.07f);
                yield return Jaws(Scissors, 1f, 0.3f);
                yield return MoveTip(Scissors, PortLeftLower, cut, 1.4f);
                yield return CutAcross(cut, axisW, 0.009f, 24);
                yield return Jaws(Scissors, 0f, 0.4f);
                if (Pieces != null && AppendixSupport != null)
                {
                    Pieces.ComputePieces();
                    if (Pieces.FreePieceParticles.Count > 0) AppendixSupport.Release(new List<int>(Pieces.FreePieceParticles));
                    Debug.Log("[Surgeo] Lap surgeon: appendix in " + Pieces.AppendixPieces + " pieces, free piece " + Pieces.FreePieceParticles.Count + " particles.");
                }
                yield return Withdraw(Scissors, 1.6f);
            }
            Done("12_appendix_divided");

            // 13. Into the bag and out through the left lower port.
            Enter(13);
            if (Bag != null && PortLeftLower != null)
            {
                yield return InsertInto(Bag, PortLeftLower, 0.07f, 2.2f);
                if (BagPouch != null) BagPouch.gameObject.SetActive(true);
                Vector3 mouth = appCentre + Anterior * 0.02f;
                yield return MoveTip(Bag, PortLeftLower, mouth, 1.8f);
                if (GrasperRight != null && PortSuprapubic != null)
                {
                    Vector3 into = BagPouch != null ? BagPouch.position : mouth;
                    yield return MoveTip(GrasperRight, PortSuprapubic, into, 2.4f);
                    yield return Jaws(GrasperRight, 1f, 0.3f);
                    LetGo(_ownerRight);
                    yield return Wait(0.8f);
                    yield return MoveTip(GrasperRight, PortSuprapubic, into + Anterior * 0.03f, 1.0f);
                }
                // The bag closes over the appendix and comes out with the port.
                int bagged = BagSpecimen();
                Debug.Log("[Surgeo] Lap surgeon: " + bagged + " particles of the appendix in the bag.");
                if (BagPouch != null) { Vector3 s0 = BagPouch.localScale; yield return Tween(0.8f, s => BagPouch.localScale = s0 * Mathf.Lerp(1f, 0.45f, s)); }
                yield return Withdraw(Bag, 2.4f);
                if (Procedure != null) Procedure.SpecimenOut = true;
            }
            Done("13_appendix_out");

            // 14. Irrigation and suction of the right lower quadrant; the stump checked.
            Enter(14);
            if (Suction != null && PortLeftLower != null)
            {
                yield return InsertInto(Suction, PortLeftLower, 0.05f, 2.0f);
                Vector3 fossa = appBase - Anterior * 0.01f;
                Scope(fossa, 0.08f);
                yield return MoveTip(Suction, PortLeftLower, fossa, 1.6f);
                yield return Tween(3f, s => Through(Suction, PortLeftLower, fossa + PatientLeft * 0.012f * Mathf.Sin(s * 12f) + Cranial * 0.01f * Mathf.Cos(s * 9f), 0f));
                Scope(appBase, 0.06f);
                yield return Wait(1.6f);
                yield return Withdraw(Suction, 1.6f);
            }
            if (GrasperRight != null) yield return Withdraw(GrasperRight, 1.6f);
            Done("14_irrigation");

            // 15. Ports out under vision (no bleeding from the port sites), the scope out, the gas out.
            Enter(15);
            if (PortSuprapubic != null)
            {
                Scope(PortSuprapubic.transform.position + PortSuprapubic.transform.forward * 0.03f, 0.08f);
                yield return Wait(1.2f);
                yield return RemovePort(PortSuprapubic, DentSuprapubic, 1.4f);
                yield return Wait(0.6f);
            }
            if (PortLeftLower != null)
            {
                Scope(PortLeftLower.transform.position + PortLeftLower.transform.forward * 0.03f, 0.08f);
                yield return Wait(1.2f);
                yield return RemovePort(PortLeftLower, DentLeftLower, 1.4f);
                yield return Wait(0.6f);
            }
            _scopeOn = false;
            if (Director != null)
            {
                if (Director.Endoscope != null) Director.Endoscope.ExitScope();
                Director.ParkScope();
            }
            Look(umbilicus - Cranial * 0.02f, 0f, 6f, 0.75f, 1.2f);
            yield return Wait(1.0f);
            if (Director != null && Director.Insufflation != null)
            {
                MeshBlend blend = Director.Insufflation;
                Trocar u = PortUmbilical;
                yield return Tween(6f, s =>
                {
                    blend.SetWeight(1f - s);
                    if (Procedure != null) Procedure.Pressure = 12f * (1f - s);
                });
            }
            if (GasTubing != null) GasTubing.gameObject.SetActive(false);
            yield return RemovePort(PortUmbilical, DentUmbilical, 1.2f);
            Done("15_ports_out");

            // 16. Skin closed (the umbilical fascia and the skin at the three ports).
            Enter(16);
            // Close over the three port sites (the wall is flat again: the sites' rest points).
            Look(umbFlat - Cranial * 0.05f, 0f, 64f, 0.3f, 1.4f);
            yield return Wait(1.0f);
            for (int i = 0; i < Incisions.Length; i++)
            {
                if (Incisions[i] != null) Incisions[i].SetActive(false);
                if (i < Closures.Length && Closures[i] != null) Closures[i].SetActive(true);
                yield return Wait(0.8f);
            }
            if (Procedure != null) Procedure.Closed = true;
            Done("16_closed");

            Enter(17);
            yield return Wait(1.5f);
            Done("17_done");
            ScriptedRunFinished = true;
            _running = false;
        }

        /// <summary>
        /// The divided appendix (the free piece) in the bag: its particles are held packed inside the pouch (their rest
        /// shape about its centre, at 45 %) and go wherever the bag goes.
        /// </summary>
        int BagSpecimen()
        {
            if (Pieces == null || Appendix == null || Appendix.Body == null || BagPouch == null) return 0;
            Pieces.ComputePieces();
            IReadOnlyList<int> free = Pieces.FreePieceParticles;
            if (free.Count == 0) return 0;
            SoftBodyObject body = Appendix.Body;
            Matrix4x4 m = body.SimToWorld;
            Vector3 c = Vector3.zero;
            foreach (int p in free) c += m.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]));
            c /= free.Count;
            Vector3 centre = BagPouch.position + BagPouch.up * -0.02f;
            foreach (int p in free)
            {
                Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]));
                body.AddAttachment(p, centre + (rest - c) * 0.45f, 1e-5f, 1f, _ownerBag, 0f);
            }
            _holds.Add(new Hold { Body = body, Owner = _ownerBag, Point = BagPouch, Last = BagPouch.position });
            return free.Count;
        }

        /// <summary>
        /// Coagulation by the sealer's jaws on a layered body: the particles within 3.5 mm of the segment (world, now) get
        /// the amount, those out to 7 mm less (the heat spread).
        /// </summary>
        static void Coagulate(LayeredTissueBody body, Vector3 a, Vector3 b, float amount)
        {
            if (body == null || body.Body == null || body.Body.State == null) return;
            var r = body.GetComponent<LayeredTissueRenderer>();
            if (r == null) return;
            SoftBodyObject sb = body.Body;
            Vector3 ab = b - a;
            float len2 = Mathf.Max(1e-10f, ab.sqrMagnitude);
            for (int i = 0; i < sb.State.ParticleCount; i++)
            {
                Vector3 p = sb.GetParticleWorldPosition(i);
                float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / len2);
                float d = Vector3.Distance(p, a + ab * t);
                if (d > 0.007f) continue;
                float k = d < 0.0035f ? 1f : 1f - (d - 0.0035f) / 0.0035f;
                r.Coagulate(i, amount * k);
            }
        }

        /// <summary>The tip moves to the point with the instrument's up (the jaws' opening) along the given direction.</summary>
        IEnumerator MoveTipOriented(LapInstrument inst, Trocar port, Vector3 to, Vector3 up, float seconds)
        {
            if (inst == null || port == null) yield break;
            Vector3 from = inst.Tip.position;
            Vector3 pivot = port.transform.position;
            yield return Tween(seconds, s =>
            {
                Vector3 tip = Vector3.Lerp(from, to, s);
                inst.PlaceTip(tip, pivot, up, 0f);
                port.AlignWith(tip - pivot);
            });
        }

        /// <summary>Where the particles of a body whose rest position lies within radius of a point (world) are now (their mean).</summary>
        static Vector3 CurrentNear(SoftBodyObject body, Vector3 restWorld, float radius)
        {
            if (body == null || body.State == null) return restWorld;
            SoftBodyState s = body.State;
            Matrix4x4 m = body.SimToWorld;
            Vector3 sum = Vector3.zero;
            int n = 0;
            float r2 = radius * radius;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i]));
                if ((rest - restWorld).sqrMagnitude > r2) continue;
                sum += body.GetParticleWorldPosition(i);
                n++;
            }
            return n > 0 ? sum / n : restWorld;
        }

        /// <summary>The normal of a sheet body near a point (world): the best fitting plane of its particles within 8 mm.</summary>
        static Vector3 SheetNormal(SoftBodyObject body, Vector3 point)
        {
            if (body == null || body.State == null) return Vector3.up;
            var pts = new List<Vector3>();
            for (int i = 0; i < body.State.ParticleCount; i++)
            {
                Vector3 p = body.GetParticleWorldPosition(i);
                if ((p - point).sqrMagnitude < 0.008f * 0.008f) pts.Add(p);
            }
            if (pts.Count < 3) return Vector3.up;
            Vector3 c = Vector3.zero;
            foreach (Vector3 p in pts) c += p;
            c /= pts.Count;
            // Smallest axis of the covariance by power iteration on (trace I - C).
            float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
            foreach (Vector3 p in pts) { Vector3 d = p - c; xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z; yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z; }
            float tr = xx + yy + zz;
            Vector3 v = new Vector3(0.3f, 0.5f, 0.8f);
            for (int it = 0; it < 30; it++)
            {
                Vector3 w = new Vector3((tr - xx) * v.x - xy * v.y - xz * v.z, -xy * v.x + (tr - yy) * v.y - yz * v.z, -xz * v.x - yz * v.y + (tr - zz) * v.z);
                if (w.sqrMagnitude < 1e-20f) break;
                v = w.normalized;
            }
            return v;
        }

        /// <summary>
        /// The sealer's cut through a sheet between two points (world): blade sweeps along the line, the edge across the
        /// sheet (along its normal), in steps; reports how many sweeps cut.
        /// </summary>
        IEnumerator SealCut(CuttableObject target, LayeredTissueBody body, Vector3 p0, Vector3 p1, Vector3 normal, int steps, Action<int> done)
        {
            int count = 0;
            if (body != null) body.ResetBlade();
            Vector3 dir = (p1 - p0).normalized;
            for (int i = 0; i < steps; i++)
            {
                while (Paused) yield return _wait;
                Vector3 a = Vector3.Lerp(p0, p1, (float)i / steps), b = Vector3.Lerp(p0, p1, (float)(i + 1) / steps);
                var sweep = new BladeSweep(CoreConvert.ToVec3(a + normal * 0.008f), CoreConvert.ToVec3(a - normal * 0.008f), CoreConvert.ToVec3(b + normal * 0.008f), CoreConvert.ToVec3(b - normal * 0.008f), CoreConvert.ToVec3(Vector3.Cross(dir, normal).normalized), 0.3f, 5f, 7333);
                if (target.TryCut(in sweep, 5f, out CutResult r)) count++;
                yield return _wait;
            }
            if (body != null) body.ResetBlade();
            done?.Invoke(count);
        }

        /// <summary>A free (portless) instrument back to the table.</summary>
        IEnumerator HomeFree(LapInstrument inst, float seconds)
        {
            if (inst == null || !_rest.TryGetValue(inst.transform, out Pose rest)) yield break;
            Pose start = new Pose(inst.transform.position, inst.transform.rotation);
            yield return Tween(seconds, s => inst.transform.SetPositionAndRotation(Vector3.Lerp(start.position, rest.position, s) + Vector3.up * 0.1f * Mathf.Sin(Mathf.PI * s), Quaternion.Slerp(start.rotation, rest.rotation, s)));
        }

        /// <summary>
        /// The point at share t along the appendix (0 base, 1 tip) where it is now: the mean of the particles whose rest
        /// position lies within 3 mm of the plane across the rest axis there.
        /// </summary>
        /// <summary>The appendix's outer radius (m) round its current axis at the point: the farthest particles of the cross section.</summary>
        float AppendixRadiusAt(Vector3 centre, Vector3 axis)
        {
            if (Appendix == null || Appendix.Body == null || Appendix.Body.State == null) return 0.004f;
            SoftBodyObject body = Appendix.Body;
            var r = new List<float>();
            for (int i = 0; i < body.State.ParticleCount; i++)
            {
                Vector3 d = body.GetParticleWorldPosition(i) - centre;
                float along = Vector3.Dot(d, axis);
                if (Mathf.Abs(along) > 0.002f) continue;
                float radial = (d - axis * along).magnitude;
                if (radial < 0.012f) r.Add(radial);
            }
            if (r.Count == 0) return 0.004f;
            r.Sort();
            return r[Mathf.Clamp((int)(r.Count * 0.9f), 0, r.Count - 1)];
        }

        Vector3 CurrentAxisPoint(float t)
        {
            Vector3 restPoint = W(Vector3.Lerp(AppendixBase, AppendixTip, t));
            if (Appendix == null || Appendix.Body == null || Appendix.Body.State == null) return restPoint;
            SoftBodyObject body = Appendix.Body;
            SoftBodyState s = body.State;
            Matrix4x4 m = body.SimToWorld;
            Vector3 axis = (W(AppendixTip) - W(AppendixBase)).normalized;
            Vector3 sum = Vector3.zero;
            int n = 0;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i]));
                if (Mathf.Abs(Vector3.Dot(rest - restPoint, axis)) > 0.003f || (rest - restPoint).sqrMagnitude > 0.012f * 0.012f) continue;
                sum += body.GetParticleWorldPosition(i);
                n++;
            }
            return n > 0 ? sum / n : restPoint;
        }

        /// <summary>The scissors close across the appendix at the point: blade sweeps through it across its axis.</summary>
        IEnumerator CutAcross(Vector3 centre, Vector3 axis, float half, int steps)
        {
            CuttableObject target = Appendix != null ? Appendix.GetComponent<CuttableObject>() : null;
            if (target == null) yield break;
            Vector3 across = Vector3.ProjectOnPlane(Anterior, axis).normalized;
            Vector3 edge = Vector3.Cross(axis, across).normalized;
            float from = Scissors != null ? Scissors.Jaw : 1f;
            int done = 0;
            for (int pass = 0; pass < 3; pass++)
            {
                Vector3 o = axis * (pass == 0 ? 0f : pass == 1 ? 0.001f : -0.001f);
                Appendix.ResetBlade();
                for (int i = 0; i < steps; i++)
                {
                    while (Paused) yield return _wait;
                    Vector3 p0 = centre + o + across * Mathf.Lerp(half, -half, (float)i / steps), p1 = centre + o + across * Mathf.Lerp(half, -half, (float)(i + 1) / steps);
                    var sweep = new BladeSweep(CoreConvert.ToVec3(p0 + edge * half), CoreConvert.ToVec3(p0 - edge * half), CoreConvert.ToVec3(p1 + edge * half), CoreConvert.ToVec3(p1 - edge * half), CoreConvert.ToVec3(axis), 0.3f, 5f, 7332);
                    if (target.TryCut(in sweep, 5f, out CutResult r)) done++;
                    if (Scissors != null) Scissors.Jaw = Mathf.Lerp(from, 0f, (float)(i + 1) / steps);
                    yield return _wait;
                }
                Appendix.ResetBlade();
                if (Pieces != null)
                {
                    Pieces.ComputePieces();
                    if (Pieces.AppendixPieces >= 2) break;
                }
                if (Scissors != null) Scissors.Jaw = 1f;
            }
            Debug.Log("[Surgeo] Lap surgeon: scissors made " + done + " cuts across the appendix.");
        }
    }
}

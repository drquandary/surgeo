using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Plays a simplified open appendectomy on the full body patient with visible instruments: skin incision, the
    /// wound held open by two retractors, the abdominal wall split, the terminal ileum moved aside, the appendix
    /// grasped, divided at its base and put in a kidney dish. Everything the tissue does is the soft body simulation:
    /// the cuts are blade sweeps through the layered abdominal wall and the appendix wall (<see cref="LayeredTissueBody"/>),
    /// the wound retractors move the wound edges themselves (each blade's face holds its wound wall, WoundBladeContact,
    /// and its push spreads into the tissue behind, WoundSpread, driven by where the blade is), the forceps hold
    /// particles with attachment constraints that move with the instrument, and the divided appendix falls into the
    /// dish under gravity.
    /// What is scripted is the path of the instruments, like a recording of a surgeon's hands.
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
        [Tooltip("The abdominal wall at the incision (layered: skin, fat, fascia, muscle).")]
        public LayeredTissueBody Wall;
        [Tooltip("The appendix wall (a hollow organ, its base rim pinned).")]
        public LayeredTissueBody Appendix;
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
        [Tooltip("A gauze swab (Swab) and its contact face child: it blots the skin incision and is laid on the drape beside the window, where it stays.")]
        public Transform Gauze, GaugeFace;
        [Tooltip("Where the blood that leaves the wound lands (the gauze is laid on its cloth).")]
        public BloodStains Stains;
        [Tooltip("Blot the skin incision with the gauze after it is made.")]
        public bool BlotIncision = true;
        [Tooltip("How far (m) from the incision line, on the lateral side, the gauze is laid on the drape.")]
        public float GauzeRest = 0.085f;

        [Header("Plan (patient local space, metres)")]
        public Vector3 IncisionStart;
        public Vector3 IncisionEnd;
        [Tooltip("Outward skin normal at the incision (unit).")]
        public Vector3 SkinNormal = Vector3.forward;
        [Tooltip("Depth below the skin surface that the deepening strokes reach: the wall thickness at the line plus 5 mm. Used when the wall cannot be measured (the built wall's own columns are measured at the start of the run).")]
        public float WallDepth = 0.036f;
        [Tooltip("How far the deepening strokes reach below the wall's bottom (m).")]
        public float DeepenMargin = 0.005f;
        [Tooltip("How far below the skin layer the skin incision reaches (m).")]
        public float SkinMargin = 0.0015f;
        [Tooltip("Share of the skin incision that the wall split takes (centred).")]
        [Range(0.3f, 1f)] public float MuscleSplitShare = 0.8f;
        [Tooltip("How far each retractor pulls its wound edge.")]
        public float WoundHalfOpening = 0.018f;
        [Tooltip("How far (m) each skin edge is held from the line while the wall under it is split (wider stretches the tissue under the skin so far that the split does not go through).")]
        public float SkinHalfOpening = 0.012f;
        [Tooltip("How far (m) each skin edge is held from the line while the wall is split, the retractor blades in the wound with them; negative keeps SkinHalfOpening.")]
        public float SplitSkinHalfOpening = -1f;
        [Tooltip("Radius (m) of a retractor's grip on its wound edge: the particles it moves, with a share that fades out with the distance.")]
        public float RetractRadius = 0.045f;
        public Vector3 IleumPushPoint;
        public Vector3 IleumPushDirection = Vector3.right;
        public float IleumPushDistance = 0.02f;
        public float IleumGrabRadius = 0.012f;
        public Vector3 AppendixGraspPoint;
        public float AppendixGrabRadius = 0.007f;
        public float AppendixLiftHeight = 0.012f;
        public Vector3 AppendixCutPoint;
        [Tooltip("Direction of the appendix at the cut (unit, towards the tip).")]
        public Vector3 AppendixAxis = Vector3.right;
        [Tooltip("Half size of the cut across the appendix (blade reach and travel either side of its centre).")]
        public float AppendixCutHalfSize = 0.011f;
        [Tooltip("Instruments going back to the tray first rise this far (m).")]
        public float HomeLift = 0.1f;
        [Tooltip("Height above the wound (m) the free appendix is lifted to before it is carried to the dish, so it clears the drape.")]
        public float RemovalLift = 0.18f;
        [Tooltip("Angle of the retractor handles above the skin (degrees). The builder makes the blades at this angle to the handle, so they hang straight down.")]
        public float RetractorHandleAngle = 45f;
        [Tooltip("Angle of the ileum retractor's handle above the skin (degrees); it is held from the far side and pulls towards it.")]
        public float IleumRetractorHandleAngle = 45f;
        [Tooltip("Half distance (m) between the two retractor blade centres when they go down into the closed skin cut together, back to back (a little over half the steel's thickness: the plates almost touch).")]
        public float BladeEntryHalf = 0.00105f;
        [Tooltip("Height (m) above their lines from which the retractor blades go straight down into the cut while the edges open in front of them.")]
        public float BladeEntryHeight = 0.012f;
        [Tooltip("Half width (m) of the wound edge in front of each retractor blade that moves with the blade (the field fades beyond it).")]
        public float RetractorFlat = 0.014f;
        [Tooltip("How far (m) inside its wound edge (the mean position across the incision of the edge particles it moves fully) a retractor blade's centre goes: half the blade's collider thickness, the wall's collision margin and a little more. The blade follows the edge it moves, so the steel touches it without pressing into it.")]
        public float RetractorContact = 0.0025f;
        [Tooltip("As RetractorContact, for the deeper layers' edges once the wall is split: their cut faces bulge towards the line by a few millimetres beyond the mean position of the particles the grip moves fully, so the blade keeps further inside them (it then touches the bulge, not the stretched tissue across it).")]
        public float DeepContact = 0.0045f;
        [Tooltip("Time constant (s) of a retractor blade following its wound edge.")]
        public float RetractorFollow = 0.05f;
        [Tooltip("How far (m) each skin edge comes back towards the line, the blades with it, before the blades go down between the split deeper layers.")]
        public float DeepEntryHalf = 0.005f;
        [Tooltip("Share of the way down into the skin cut over which the skin edges open in front of the blades.")]
        public float SkinWedgeLead = 0.45f;
        [Tooltip("Share of the way down through the split wall over which the deeper edges open in front of the blades (small: they open as the blades start down, so no tissue gets between a blade and the line).")]
        public float DeepWedgeLead = 0.3f;
        [Tooltip("How far (m) beyond DeepContact the deeper edges open while the blades go down between them; the blades then take them the rest of the way.")]
        public float DeepWedgeMargin = 0f;
        [Tooltip("Lateral offset (m, towards the lateral end of the wound) at the skin of the forceps' line into the wound.")]
        public float ForcepsSkinOffset = -0.003f;
        [Tooltip("Lateral offset (m) at the skin of the scalpel's line into the wound when it divides the appendix.")]
        public float ScalpelSkinOffset = 0.014f;
        [Tooltip("Offset (m) across the incision, towards the side the appendix lies on, at the skin of the forceps' line into the wound.")]
        public float ForcepsSkinAcross = 0.003f;
        [Tooltip("Offset (m) across the incision, towards the side the appendix lies on, at the skin of the scalpel's line into the wound (it pivots there during the stroke).")]
        public float ScalpelSkinAcross = 0.008f;
        [Tooltip("How far (m) the retractor blades' lowest steel goes under the skin plane while only the skin is cut (the cut skin edges slope down to the bottom of the cut at the line).")]
        public float SkinBladeDepth = 0.0003f;
        [Tooltip("How far (m) the wound retractor lips go under the bottom of the wall when they take the split wall.")]
        public float RetractorLipUnder = 0.0015f;
        [Tooltip("When set, the ileum retractor holds the ileum particles near the push point; otherwise it holds the ileum in front of its blade face (IleumBlockDepth deep), so the blade never goes into it.")]
        public bool GripIleum = false;
        [Tooltip("How far (m) in front of the ileum retractor's blade face the ileum it holds reaches.")]
        public float IleumBlockDepth = 0.025f;
        [Tooltip("How far (m) the ileum block the Deaver holds reaches beyond each side edge of its blade.")]
        public float IleumBlockSide = 0.015f;
        [Tooltip("How far (m) the ileum block the Deaver holds reaches below the lower end of its blade.")]
        public float IleumBlockBelow = 0.012f;
        [Tooltip("How far (m) behind the Deaver's blade face the held ileum block starts.")]
        public float IleumBlockBehind = 0.008f;
        [Tooltip("Height (m) of the ileum retractor's blade point above the ileum point (keeps the blade end off the appendix under it).")]
        public float IleumRetractorRise = 0.007f;
        [Tooltip("When set, the wound retractors also hold the wound edge particles (they follow the blades); otherwise the blades push the edges by contact.")]
        public bool GripWoundEdges = false;
        [Tooltip("Height (m, world up) above the incision at which instruments fly between the tray and the wound, over the instruments already in it.")]
        public float SafeHeight = 0.2f;
        [Tooltip("Distance (m) along an instrument's own axis from where it starts its last straight move into the wound.")]
        public float ApproachDistance = 0.12f;
        [Tooltip("Blade steps of the stroke across the appendix.")]
        public int AppendixCutSteps = 40;

        [Header("Retraction by the blades")]
        [Tooltip("The two wound retractors move the wound edges themselves: each blade's face holds its wound wall (WoundBladeContact: no tissue inside the steel) and the push spreads into the tissue behind it (WoundSpread: a lens along the incision, even across), driven by where the blade is, so nothing moves before a blade reaches it and nothing further than the blade has gone. Off: the earlier grips (a field opens the edges, the blades follow them).")]
        public bool BladeDrivenRetraction = true;
        [Tooltip("The skin incision separates the levels of the wall above this one: 2 cuts through the skin (both of its levels) into the fat, whose next level stays joined. 0 or less leaves the depth to the blade alone.")]
        public int SkinCutLevel = 2;
        [Tooltip("How far (m) in front of a blade's steel the wound wall it holds lies (the drawn surface goes through the particles).")]
        public float BladeGap = 0.0005f;
        [Tooltip("Half width (m) along the incision of the wound edge that moves with a blade fully (a little more than the blade's half width, so the edge runs on straight past the blade's ends); from there the share falls to 0 at the ends of the incision.")]
        public float SpreadHalfWidth = 0.012f;
        [Tooltip("How far (m) above the bottom of the skin the blades' lower edges stay while only the skin is open (the fat under the cut is not cut).")]
        public float SkinTipAbove = 0.0002f;
        [Tooltip("Tissue up to this far (m) under a blade's lower edge opens with the blade; further down the opening fades out over OpenRamp (the cut opens where the blade has gone into it).")]
        public float OpenLead = 0.003f;
        public float OpenRamp = 0.003f;
        [Tooltip("How far (m) behind a blade's plate the tissue of its own side is still pushed out in front of it (the blade goes into a closed cut on the line between the faces).")]
        public float BladeInside = 0.0015f;
        [Tooltip("How far (m) past each end of a blade the tissue of its own side is still kept in front of the face's plane (the tissue past the end of a blade goes with the edge it holds, so the plate's corners do not show through it while the blade moves). Keep the blade's half width plus BladeGap plus this within SpreadHalfWidth: past that the spread moves the tissue less than the blade and the two fight.")]
        public float BladeEndReach = 0.0015f;
        [Tooltip("The blades' contacts and spreads use where each plate will be at the end of the physics step (its last step repeated): the paths place the instruments after the step, so without this the drawn plate is one step ahead of the tissue that touches it.")]
        public bool BladeLookAhead = true;
        [Tooltip("Largest step (m) of a plate that is looked ahead by (a larger one is a jump).")]
        public float BladeLookAheadMax = 0.002f;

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
            "Ready (P to start)", "Skin incision", "Skin edges retracted", "Abdominal wall split", "Terminal ileum moved aside",
            "Appendix grasped", "Appendix divided at the base", "Appendix out, in the dish", "Done"
        };

        private struct Hold
        {
            public SoftBodyObject Body;
            public int Owner;
            public Transform Point;
            public Vector3 Last;
        }

        /// <summary>A retractor's grip on a wound edge of the wall: it follows the reference point's travel since the grip.</summary>
        private struct WallGrip
        {
            public LayeredTissueBody.WoundRetraction Grip;
            public Transform Point;
            public Vector3 Start;
        }

        private readonly List<Hold> _holds = new List<Hold>();
        private readonly List<WallGrip> _wallGrips = new List<WallGrip>();
        private readonly List<int> _scratch = new List<int>(256);
        private readonly Dictionary<Transform, Pose> _restPoses = new Dictionary<Transform, Pose>();

        /// <summary>
        /// How far (m) the farthest point of an instrument's parts lies from a point of it (its origin or a reference
        /// such as the tip): an instrument turning in the air reaches at most this far below that point.
        /// </summary>
        private static float Reach(Transform instrument, Vector3 from)
        {
            float r = 0f;
            foreach (Renderer rd in instrument.GetComponentsInChildren<Renderer>())
            {
                Bounds b = rd.bounds;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 c = new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                    r = Mathf.Max(r, Vector3.Distance(c, from));
                }
            }
            return r;
        }
        private readonly WaitForFixedUpdate _wait = new WaitForFixedUpdate();
        private Coroutine _run;
        private bool _running;
        private int _ownerCranial, _ownerCaudal, _ownerIleum, _ownerForceps, _ownerCranialDeep, _ownerCaudalDeep;
        private WoundBladeContact _contactA, _contactB;
        private WoundSpread _skinA, _skinB, _deepA, _deepB;
        private bool _bladesDrive;
        private Vector3 _sideA;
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
            _ownerCranialDeep = GrabOwnerIds.Next();
            _ownerCaudalDeep = GrabOwnerIds.Next();
            _contactA = new WoundBladeContact(GrabOwnerIds.Next());
            _contactB = new WoundBladeContact(GrabOwnerIds.Next());
            _skinA = new WoundSpread(GrabOwnerIds.Next());
            _skinB = new WoundSpread(GrabOwnerIds.Next());
            _deepA = new WoundSpread(GrabOwnerIds.Next());
            _deepB = new WoundSpread(GrabOwnerIds.Next());
        }

        [Tooltip("Longest frame (s) the physics catches up on (Time.maximumDeltaTime); 0 keeps the project setting. When a fixed step costs more than its own length, the default 1/3 s lets the steps per frame grow until frames take 1/3 s; with a short limit the simulation runs slower for a moment instead.")]
        public float MaxFrameTime = 0.1f;

        private void Start()
        {
            // -surgeo-no-director keeps the desktop camera where the person (or -surgeo-view) put it.
            if (SurgeoCommandLine.Has("-surgeo-no-director")) DirectCamera = false;
            // -surgeo-surgeon-set Name=value,Name=value sets public fields of this component (checks of the choreography).
            string set = SurgeoCommandLine.RawValue("-surgeo-surgeon-set");
            if (!string.IsNullOrEmpty(set)) ApplySettings(set);
            if (MaxFrameTime > 0f) Time.maximumDeltaTime = MaxFrameTime;
            IgnoreRetractorPlates();
            if (AutoStart) BeginScriptedRun();
        }

        /// <summary>
        /// With BladeDrivenRetraction the wall does not collide with the wound retractors' plates through the ordinary
        /// collision (its particles rest a particle radius away from a collider, 3 mm here); the blades' own contact
        /// (WoundBladeContact) holds the wound walls against the steel instead. The ileum still collides with them.
        /// </summary>
        private void IgnoreRetractorPlates()
        {
            SoftBodyObject body = Wall != null ? Wall.GetComponent<SoftBodyObject>() : null;
            if (body == null) return;
            foreach (Transform point in new[] { RetractorCranialBlade, RetractorCaudalBlade })
            {
                Transform plate = Plate(point);
                Collider c = plate != null ? plate.GetComponent<Collider>() : null;
                if (c == null) continue;
                if (BladeDrivenRetraction) body.IgnoredColliders.Add(c);
                else body.IgnoredColliders.Remove(c);
            }
        }

        /// <summary>Sets public float, int and bool fields from "Name=value,Name=value" (invariant culture) and logs each.</summary>
        public void ApplySettings(string list)
        {
            foreach (string item in list.Split(','))
            {
                string[] kv = item.Split('=');
                if (kv.Length != 2) continue;
                System.Reflection.FieldInfo f = GetType().GetField(kv[0].Trim(), System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (f == null) { Debug.LogWarning("[Surgeo] Scripted surgeon: no field " + kv[0]); continue; }
                string v = kv[1].Trim();
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                if (f.FieldType == typeof(float) && float.TryParse(v, System.Globalization.NumberStyles.Float, ci, out float fv)) f.SetValue(this, fv);
                else if (f.FieldType == typeof(int) && int.TryParse(v, System.Globalization.NumberStyles.Integer, ci, out int iv)) f.SetValue(this, iv);
                else if (f.FieldType == typeof(bool) && bool.TryParse(v, out bool bv)) f.SetValue(this, bv);
                else { Debug.LogWarning("[Surgeo] Scripted surgeon: cannot set " + kv[0] + " to " + v); continue; }
                Debug.Log("[Surgeo] Scripted surgeon: " + f.Name + " = " + f.GetValue(this));
            }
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
            LetGoBlades();
            LetGoEdges();
            foreach (Hold h in _holds) if (h.Body != null) h.Body.RemoveAttachments(h.Owner);
            _holds.Clear();
            ReleaseWall();
        }

        private void ReleaseWall()
        {
            if (Wall != null) foreach (WallGrip g in _wallGrips) Wall.ReleaseRetraction(g.Grip);
            _wallGrips.Clear();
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
            // Straight up out of the wound first, then across to the tray, so the instrument does not sweep through the
            // patient or the drape on its way back. Out of the wound along the skin normal, up to the safe height (over
            // the instruments still in the wound), across, down onto the tray.
            if (_haveFrame)
            {
                float above = Vector3.Dot(instrument.position - _mid, _n);
                if (above < 0.06f) yield return Move(instrument, instrument, instrument.position + _n * (0.06f - above), instrument.rotation, seconds * 0.2f);
                float safeY = Mathf.Max(_mid.y + SafeHeight + Reach(instrument, instrument.position), rest.position.y + 0.05f);
                if (instrument.position.y < safeY) yield return Move(instrument, instrument, new Vector3(instrument.position.x, safeY, instrument.position.z), instrument.rotation, seconds * 0.2f);
                yield return Move(instrument, instrument, new Vector3(rest.position.x, safeY, rest.position.z), rest.rotation, seconds * 0.35f);
                yield return Move(instrument, instrument, rest.position, rest.rotation, seconds * 0.25f);
                yield break;
            }
            Vector3 up = instrument.position + Vector3.up * HomeLift;
            if (up.y < rest.position.y + 0.05f) up.y = rest.position.y + 0.05f;
            yield return Move(instrument, instrument, up, instrument.rotation, seconds * 0.35f);
            yield return Move(instrument, instrument, rest.position, rest.rotation, seconds * 0.65f);
        }

        private bool _haveFrame;
        private Vector3 _mid, _n;

        /// <summary>
        /// From wherever the instrument is (the tray) to a start point near the wound: straight up to the safe height
        /// (plus extra), across at that height to above the start point (turning to its rotation on the way), straight
        /// down to it. Over every instrument already in the wound, so the paths do not cross them.
        /// </summary>
        private IEnumerator Approach(Transform instrument, Transform reference, Vector3 point, Quaternion rotation, float seconds, float extra = 0f, Vector3 inward = default)
        {
            if (instrument == null) yield break;
            Vector3 r = reference != null ? reference.position : instrument.position;
            // The instrument turns on the way across: its reference point flies high enough that no part of it comes
            // under the safe height.
            float safeY = (_haveFrame ? _mid.y : point.y) + SafeHeight + extra + Reach(instrument, r);
            if (r.y < safeY) yield return Move(instrument, reference, new Vector3(r.x, safeY, r.z), instrument.rotation, seconds * 0.2f);
            // With an inward direction (the instrument's line into the wound) the last part comes down that line from the
            // safe height, so an instrument already in the wound (whose own line differs) is not crossed on the way.
            Vector3 high = new Vector3(point.x, Mathf.Max(safeY, point.y), point.z);
            if (inward.sqrMagnitude > 0.5f && inward.normalized.y < -0.3f && safeY > point.y)
            {
                Vector3 d = inward.normalized;
                high = point - d * ((safeY - point.y) / -d.y);
            }
            yield return Move(instrument, reference, high, rotation, seconds * 0.45f);
            yield return Move(instrument, reference, point, rotation, seconds * 0.35f);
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
            if (Wall != null)
            {
                foreach (WallGrip g in _wallGrips)
                    if (g.Point != null) Wall.SetRetraction(g.Grip, g.Point.position - g.Start);
                // The wound edge grips keep their offsets every step (a cut may rebuild the attachment targets).
                foreach (var kv in _edgeOffsets) Wall.SetRetraction(kv.Key, kv.Value);
            }
        }

        /// <summary>
        /// Grips the wound edge of the wall incision that lies towards a direction from the centre (world) and lets it
        /// follow the reference point.
        /// </summary>
        private int GripWall(IncisionRecord rec, Vector3 centre, Vector3 towards, int owner, Transform point)
        {
            if (!GripWoundEdges || Wall == null || Wall.Model == null || rec == null || point == null) return 0;
            LayeredTissueBody.WoundRetraction grip = Wall.GripWoundEdge(rec, SideToward(rec, centre, towards), centre, RetractRadius, owner);
            _wallGrips.Add(new WallGrip { Grip = grip, Point = point, Start = point.position });
            return grip.Count;
        }

        private readonly List<LayeredTissueBody.WoundRetraction> _edgesSkin = new List<LayeredTissueBody.WoundRetraction>();
        private readonly Dictionary<LayeredTissueBody.WoundRetraction, Vector3> _edgeOffsets = new Dictionary<LayeredTissueBody.WoundRetraction, Vector3>();

        private void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (Wall != null) foreach (var kv in _edgeOffsets) Wall.SetRetraction(kv.Key, kv.Value);
                // The blades move the wound edges: every physics step, before the soft bodies step (SoftBodyManager runs late).
                if (_bladesDrive) DriveBlades();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script ScriptedSurgeon FixedUpdate", fcStart); }
        }
        private readonly List<LayeredTissueBody.WoundRetraction> _edgesDeep = new List<LayeredTissueBody.WoundRetraction>();

        /// <summary>
        /// Holds the two wound edges of the incision near the centre (into: [towards side, other side]), each by its own
        /// side of the incision, with the whole edge in front of a blade (RetractorFlat either side of the centre along
        /// the incision) moving with it. The particles the grips in skip hold are left out.
        /// </summary>
        private (int, int) GripEdges(List<LayeredTissueBody.WoundRetraction> into, IncisionRecord rec, Vector3 centre, Vector3 towards, Vector3 along, int ownerA, int ownerB, List<LayeredTissueBody.WoundRetraction> skip)
        {
            ReleaseEdges(into);
            if (Wall == null || Wall.Model == null || rec == null) return (0, 0);
            HashSet<int> held = null;
            if (skip != null && skip.Count > 0)
            {
                held = new HashSet<int>();
                foreach (LayeredTissueBody.WoundRetraction g in skip) foreach (var h in g.Held) held.Add(h.particle);
            }
            LayeredTissueBody.WoundRetraction a = Wall.GripWoundEdge(rec, SideToward(rec, centre, towards), centre, RetractRadius, ownerA, along, RetractorFlat, held);
            LayeredTissueBody.WoundRetraction b = Wall.GripWoundEdge(rec, SideToward(rec, centre, -towards), centre, RetractRadius, ownerB, along, RetractorFlat, held);
            into.Add(a); into.Add(b);
            // The wall's rest support lets go of what the grips hold: two attachments on one particle fight, and the one
            // solved last wins (a cut reorders them), so a held edge would spring back to rest.
            var support = Wall.GetComponent<SoftBodyRestSupport>();
            if (support != null)
            {
                var ids = new List<int>(a.Count + b.Count);
                foreach (var h in a.Held) ids.Add(h.particle);
                foreach (var h in b.Held) ids.Add(h.particle);
                support.Release(ids);
            }
            return (a.Count, b.Count);
        }

        /// <summary>
        /// Moves held wound edges (one or two sets of [towards side, other side]) to a half opening over seconds, each
        /// edge towards its side, each grip from where it is held now. With blades set, the two retractor blades go
        /// along on their lines (the blade point on the incision line at its depth), each following the nearer of the
        /// edges it holds (<see cref="FollowEdges"/>), so the steel touches the edge it moves: nothing moves the wound
        /// that is not in contact with a blade.
        /// </summary>
        private IEnumerator Retract(List<LayeredTissueBody.WoundRetraction> grips, List<LayeredTissueBody.WoundRetraction> grips2, Vector3 towards, float toHalf, bool blades, Vector3 lineA, Vector3 lineB, Quaternion rotA, Quaternion rotB, float seconds)
        {
            float duration = Mathf.Max(0.02f, seconds / Mathf.Max(0.05f, Speed));
            var from = new Dictionary<LayeredTissueBody.WoundRetraction, float>();
            foreach (List<LayeredTissueBody.WoundRetraction> set in new[] { grips, grips2 })
            {
                if (set == null || set.Count != 2) continue;
                from[set[0]] = _edgeOffsets.TryGetValue(set[0], out Vector3 o0) ? Vector3.Dot(o0, towards) : 0f;
                from[set[1]] = _edgeOffsets.TryGetValue(set[1], out Vector3 o1) ? -Vector3.Dot(o1, towards) : 0f;
            }
            float t = 0f;
            while (t < duration)
            {
                while (Paused) yield return _wait;
                t += Time.fixedDeltaTime;
                float s = Smooth(Mathf.Clamp01(t / duration));
                foreach (List<LayeredTissueBody.WoundRetraction> set in new[] { grips, grips2 })
                {
                    if (set == null || set.Count != 2) continue;
                    _edgeOffsets[set[0]] = towards * Mathf.Lerp(from[set[0]], toHalf, s);
                    _edgeOffsets[set[1]] = -towards * Mathf.Lerp(from[set[1]], toHalf, s);
                }
                if (blades)
                {
                    FollowEdges(grips, grips2, towards, Time.fixedDeltaTime);
                    PlaceBlades(lineA, lineB, towards, rotA, rotB);
                }
                FollowHolds();
                yield return _wait;
            }
        }

        // Where the retractor blade centres are across the incision (m from the line, each towards its own side).
        private float _bladeA, _bladeB;

        /// <summary>
        /// Moves each blade (cranial: towards side, caudal: the other) towards the nearest of the edges it holds (the
        /// edges of grips and grips2 on its side), RetractorContact inside a skin edge and DeepContact inside a deeper
        /// edge, with the time constant RetractorFollow, never past BladeEntryHalf from the line.
        /// </summary>
        private void FollowEdges(List<LayeredTissueBody.WoundRetraction> grips, List<LayeredTissueBody.WoundRetraction> grips2, Vector3 towards, float dt)
        {
            float wantA = float.MaxValue, wantB = float.MaxValue;
            foreach (List<LayeredTissueBody.WoundRetraction> set in new[] { grips, grips2 })
            {
                if (set == null || set.Count != 2) continue;
                float contact = ContactFor(set);
                float a = EdgeAcross(set[0], _mid, towards), b = EdgeAcross(set[1], _mid, -towards);
                if (!float.IsNaN(a)) wantA = Mathf.Min(wantA, a - contact);
                if (!float.IsNaN(b)) wantB = Mathf.Min(wantB, b - contact);
            }
            float k = RetractorFollow > 1e-4f ? 1f - Mathf.Exp(-dt / RetractorFollow) : 1f;
            if (wantA < float.MaxValue) _bladeA = Mathf.Max(BladeEntryHalf, Mathf.Lerp(_bladeA, wantA, k));
            if (wantB < float.MaxValue) _bladeB = Mathf.Max(BladeEntryHalf, Mathf.Lerp(_bladeB, wantB, k));
        }

        /// <summary>How far inside a set of held edges a blade's centre stays: DeepContact for the deeper layers, RetractorContact for the skin.</summary>
        private float ContactFor(List<LayeredTissueBody.WoundRetraction> set) => ReferenceEquals(set, _edgesDeep) ? DeepContact : RetractorContact;

        /// <summary>Puts the two retractor blade points on their lines, _bladeA and _bladeB across the incision.</summary>
        private void PlaceBlades(Vector3 lineA, Vector3 lineB, Vector3 towards, Quaternion rotA, Quaternion rotB)
        {
            Pose pa = PoseFor(RetractorCranial, RetractorCranialBlade, lineA + towards * _bladeA, rotA);
            Pose pb = PoseFor(RetractorCaudal, RetractorCaudalBlade, lineB - towards * _bladeB, rotB);
            RetractorCranial.SetPositionAndRotation(pa.position, pa.rotation);
            RetractorCaudal.SetPositionAndRotation(pb.position, pb.rotation);
        }

        /// <summary>
        /// The two retractor blades go straight down their lines (from fromA, fromB to toA, toB; across the incision they
        /// stay where they are, _bladeA and _bladeB) while the held edges of grips ([towards side, other side]) open to
        /// RetractorContact (plus margin) outside the blades: the edges open in front of the blades' lower ends (in the
        /// first lead share of the way down), so the blades go down between them, as a blade pushed into a cut opens it.
        /// </summary>
        private IEnumerator WedgeIn(List<LayeredTissueBody.WoundRetraction> grips, Vector3 towards, Vector3 fromA, Vector3 toA, Vector3 fromB, Vector3 toB, Quaternion rotA, Quaternion rotB, float seconds, float lead, float margin = 0f)
        {
            float duration = Mathf.Max(0.02f, seconds / Mathf.Max(0.05f, Speed));
            float edgeFromA = 0f, edgeFromB = 0f;
            if (grips != null && grips.Count == 2)
            {
                edgeFromA = _edgeOffsets.TryGetValue(grips[0], out Vector3 o0) ? Vector3.Dot(o0, towards) : 0f;
                edgeFromB = _edgeOffsets.TryGetValue(grips[1], out Vector3 o1) ? -Vector3.Dot(o1, towards) : 0f;
            }
            float contact = ContactFor(grips);
            float edgeToA = _bladeA + contact + margin, edgeToB = _bladeB + contact + margin;
            float t = 0f;
            while (t < duration)
            {
                while (Paused) yield return _wait;
                t += Time.fixedDeltaTime;
                float s = Smooth(Mathf.Clamp01(t / duration));
                float e = Smooth(Mathf.Clamp01(t / (duration * Mathf.Clamp(lead, 0.1f, 1f))));
                if (grips != null && grips.Count == 2)
                {
                    _edgeOffsets[grips[0]] = towards * Mathf.Lerp(edgeFromA, edgeToA, e);
                    _edgeOffsets[grips[1]] = -towards * Mathf.Lerp(edgeFromB, edgeToB, e);
                }
                PlaceBlades(Vector3.Lerp(fromA, toA, s), Vector3.Lerp(fromB, toB, s), towards, rotA, rotB);
                FollowHolds();
                yield return _wait;
            }
        }

        /// <summary>Mean distance (m) across the incision, from the line through mid along towards, of the particles a grip moves fully, now; NaN when none.</summary>
        private float EdgeAcross(LayeredTissueBody.WoundRetraction g, Vector3 mid, Vector3 towards)
        {
            if (g == null || Wall == null || Wall.Body == null || Wall.Body.State == null) return float.NaN;
            SoftBodyState st = Wall.Body.State;
            Matrix4x4 toWorld = Wall.Body.SimToWorld;
            double sum = 0;
            int count = 0;
            foreach (var h in g.Held)
            {
                if (h.scale < 0.95f || h.particle >= st.ParticleCount) continue;
                sum += Vector3.Dot(toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(st.Positions[h.particle])) - mid, towards);
                count++;
            }
            return count > 0 ? (float)(sum / count) : float.NaN;
        }

        /// <summary>For the log: per grip, how many of its particles (fully moved ones) still have its attachment, and where they are across the incision (mean, mm) against where they should be.</summary>
        private string EdgeReport(List<LayeredTissueBody.WoundRetraction> grips, Vector3 mid, Vector3 perp)
        {
            if (Wall == null || Wall.Body == null || Wall.Body.State == null) return "no wall";
            SoftBodyState st = Wall.Body.State;
            Matrix4x4 toWorld = Wall.Body.SimToWorld;
            var sb = new System.Text.StringBuilder();
            foreach (LayeredTissueBody.WoundRetraction g in grips)
            {
                var owned = new HashSet<int>();
                var targets = new Dictionary<int, Vec3>();
                for (int i = 0; i < st.Attachments.Count; i++)
                    if (st.Attachments.Items[i].Owner == g.Owner) { owned.Add(st.Attachments.Items[i].Particle); targets[st.Attachments.Items[i].Particle] = st.Attachments.Items[i].Target; }
                int full = 0, attached = 0;
                double now = 0, want = 0;
                foreach (var h in g.Held)
                {
                    if (h.scale < 0.95f || h.particle >= st.ParticleCount) continue;
                    full++;
                    now += Vector3.Dot(toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(st.Positions[h.particle])) - mid, perp);
                    if (owned.Contains(h.particle)) { attached++; want += Vector3.Dot(toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(targets[h.particle])) - mid, perp); }
                }
                sb.Append(sb.Length > 0 ? " | " : "").Append("owner ").Append(g.Owner).Append(": ").Append(full).Append(" fully moved, ").Append(attached).Append(" attached, across now ")
                  .Append(full > 0 ? (now / full * 1000.0).ToString("0.0") : "-").Append(" mm, target ").Append(attached > 0 ? (want / attached * 1000.0).ToString("0.0") : "-").Append(" mm");
                // One of them in detail: its inverse mass and every attachment on it.
                foreach (var h in g.Held)
                {
                    if (h.scale < 0.95f || h.particle >= st.ParticleCount) continue;
                    sb.Append(" [particle ").Append(h.particle).Append(" of ").Append(st.ParticleCount).Append(", inverse mass ").Append(st.InvMass[h.particle].ToString("0.###")).Append(", flags ").Append(st.Flags != null && h.particle < st.Flags.Length ? st.Flags[h.particle].ToString() : "?");
                    for (int i = 0; i < st.Attachments.Count; i++)
                    {
                        var a = st.Attachments.Items[i];
                        if (a.Particle != h.particle) continue;
                        sb.Append("; attachment ").Append(i).Append(" owner ").Append(a.Owner).Append(" compliance ").Append(a.Compliance.ToString("0.####")).Append(" weight ").Append(a.Weight.ToString("0.##"))
                          .Append(" off target ").Append((Vec3.Distance(a.Target, st.Positions[h.particle]) * Wall.Body.SimToWorldScale * 1000f).ToString("0.0")).Append(" mm");
                    }
                    sb.Append(", attachments in all ").Append(st.Attachments.Count).Append(']');
                    break;
                }
            }
            return sb.ToString();
        }

        private void ReleaseEdges(List<LayeredTissueBody.WoundRetraction> grips)
        {
            if (Wall != null) foreach (LayeredTissueBody.WoundRetraction g in grips) Wall.ReleaseRetraction(g);
            foreach (LayeredTissueBody.WoundRetraction g in grips) _edgeOffsets.Remove(g);
            grips.Clear();
        }

        private void LetGoEdges()
        {
            ReleaseEdges(_edgesDeep);
            ReleaseEdges(_edgesSkin);
        }

        // ------------------------------------------------------------------ retraction by the blades

        /// <summary>The plate (the "Blade" part) of a retractor, found from its blade point.</summary>
        private static Transform Plate(Transform bladePoint) => bladePoint != null && bladePoint.parent != null ? bladePoint.parent.Find("Blade") : null;

        /// <summary>A retractor plate in the wall's simulation space (a unit cube scaled to the plate), its face towards outWorld.</summary>
        private BladeShape ShapeOf(Transform plate, Vector3 outWorld)
        {
            Matrix4x4 w2s = Wall.Body.WorldToSim;
            float k = Wall.Body.WorldToSimScale;
            Vector3 up = Vector3.Dot(plate.up, _n) < 0f ? -plate.up : plate.up;
            Vector3 thick = Vector3.Dot(plate.forward, outWorld) < 0f ? -plate.forward : plate.forward;
            Vector3 sc = plate.lossyScale;
            return new BladeShape
            {
                Centre = CoreConvert.ToVec3(w2s.MultiplyPoint3x4(plate.position)),
                Along = CoreConvert.ToVec3(w2s.MultiplyVector(plate.right).normalized),
                Up = CoreConvert.ToVec3(w2s.MultiplyVector(up).normalized),
                Out = CoreConvert.ToVec3(w2s.MultiplyVector(thick).normalized),
                HalfWidth = 0.5f * Mathf.Abs(sc.x) * k,
                HalfHeight = 0.5f * Mathf.Abs(sc.y) * k,
                HalfThickness = 0.5f * Mathf.Abs(sc.z) * k,
                Gap = BladeGap * k,
                Bevel = 0f,
                Inside = BladeInside * k,
                EndReach = BladeEndReach * k
            };
        }

        /// <summary>Half the thickness (m) of a retractor's plate.</summary>
        private static float PlateHalf(Transform bladePoint)
        {
            Transform plate = Plate(bladePoint);
            return plate != null ? 0.5f * Mathf.Abs(plate.lossyScale.z) : 0.001f;
        }

        /// <summary>How far (world m) across the incision, from its line towards outWorld, a blade's face (the plate plus BladeGap) lies.</summary>
        private float FaceAcross(Transform plate, Vector3 outWorld) => Vector3.Dot(plate.position - _mid, outWorld) + 0.5f * Mathf.Abs(plate.lossyScale.z) + BladeGap;

        /// <summary>
        /// The blades take the tissue in front of them: a spread for each side of the incision (cranial blade: the side
        /// towards perp), leaving out what the other spreads hold already; the wall's rest support lets go of it (two
        /// attachments on one particle fight); the blades' contacts on both sides (taken again: a cut changed them).
        /// </summary>
        private void TakeEdges(WoundSpread a, WoundSpread b, IncisionRecord rec, Vector3 mid, Vector3 perp, Vector3 dir)
        {
            if (Wall == null || Wall.Model == null || Wall.Body == null || Wall.Body.State == null || rec == null) return;
            SoftBodyState st = Wall.Body.State;
            Matrix4x4 w2s = Wall.Body.WorldToSim;
            float k = Wall.Body.WorldToSimScale;
            Vec3 c = CoreConvert.ToVec3(w2s.MultiplyPoint3x4(mid));
            Vec3 along = CoreConvert.ToVec3(w2s.MultiplyVector(dir).normalized);
            int sideA = SideToward(rec, mid, perp), sideB = 1 - sideA;
            Func<int, bool> held = q => _skinA.Holds(q) || _skinB.Holds(q) || _deepA.Holds(q) || _deepB.Holds(q);
            a.OpenLead = b.OpenLead = OpenLead * k;
            a.OpenRamp = b.OpenRamp = OpenRamp * k;
            a.Take(Wall.Model, st, rec, sideA, c, along, CoreConvert.ToVec3(w2s.MultiplyVector(perp).normalized), SpreadHalfWidth * k, RetractRadius * k, held);
            b.Take(Wall.Model, st, rec, sideB, c, along, CoreConvert.ToVec3(w2s.MultiplyVector(-perp).normalized), SpreadHalfWidth * k, RetractRadius * k, held);
            var support = Wall.GetComponent<SoftBodyRestSupport>();
            if (support != null)
            {
                var ids = new List<int>(a.Count + b.Count);
                foreach (var h in a.Held) ids.Add(h.particle);
                foreach (var h in b.Held) ids.Add(h.particle);
                support.Release(ids);
            }
            _sideA = perp;
            Transform pa = Plate(RetractorCranialBlade), pb = Plate(RetractorCaudalBlade);
            if (pa != null) _contactA.Shape = ShapeOf(pa, perp);
            if (pb != null) _contactB.Shape = ShapeOf(pb, -perp);
            _contactA.Engage(Wall.Model, st, rec, sideA, c, RetractRadius * k);
            _contactB.Engage(Wall.Model, st, rec, sideB, c, RetractRadius * k);
            _bladesDrive = true;
            Debug.Log("[Surgeo] Scripted surgeon: blades take the wound edges: spreads " + a.Count + " and " + b.Count + " particles (wall in front of the blades " +
                      (a.FaceStart / k * 1000f).ToString("0.0") + " and " + (b.FaceStart / k * 1000f).ToString("0.0") + " mm from the line), contacts " + _contactA.Count + " and " + _contactB.Count + " particles.");
        }

        /// <summary>
        /// Every physics step: the blades' contacts and spreads from where the blades will be at the end of the step.
        /// The paths (coroutines) place the instruments after the physics step, so a plate is drawn one step further
        /// than it was when the tissue was solved; the contacts and spreads therefore use each plate's position moved
        /// on by its last step (no look ahead after a jump of more than BladeLookAheadMax).
        /// </summary>
        private void DriveBlades()
        {
            if (Wall == null || Wall.Body == null || Wall.Body.State == null) return;
            Transform pa = Plate(RetractorCranialBlade), pb = Plate(RetractorCaudalBlade);
            if (pa == null || pb == null) return;
            SoftBodyState st = Wall.Body.State;
            float k = Wall.Body.WorldToSimScale;
            Vector3 aheadA = LookAhead(pa.position, ref _lastPlateA), aheadB = LookAhead(pb.position, ref _lastPlateB);
            BladeShape sa = ShapeOf(pa, _sideA), sb = ShapeOf(pb, -_sideA);
            Matrix4x4 w2s = Wall.Body.WorldToSim;
            sa.Centre += CoreConvert.ToVec3(w2s.MultiplyVector(aheadA));
            sb.Centre += CoreConvert.ToVec3(w2s.MultiplyVector(aheadB));
            _contactA.Shape = sa;
            _contactB.Shape = sb;
            float fa = (FaceAcross(pa, _sideA) + Vector3.Dot(aheadA, _sideA)) * k, fb = (FaceAcross(pb, -_sideA) - Vector3.Dot(aheadB, _sideA)) * k;
            Vec3 tipA = sa.Centre - sa.Up * sa.HalfHeight, tipB = sb.Centre - sb.Up * sb.HalfHeight;
            _skinA.Drive(st, fa, tipA, sa.Up);
            _deepA.Drive(st, fa, tipA, sa.Up);
            _skinB.Drive(st, fb, tipB, sb.Up);
            _deepB.Drive(st, fb, tipB, sb.Up);
            _contactA.Update(st);
            _contactB.Update(st);
        }

        private Vector3? _lastPlateA, _lastPlateB;

        /// <summary>How far (world) a plate will move in this step: as far as in the last one (none after a jump).</summary>
        private Vector3 LookAhead(Vector3 now, ref Vector3? last)
        {
            Vector3 step = last.HasValue ? now - last.Value : Vector3.zero;
            last = now;
            return BladeLookAhead && step.magnitude <= BladeLookAheadMax ? step : Vector3.zero;
        }

        /// <summary>
        /// How far (world m, along n) the highest particle of the wall within radius of a point (across n) lies above it:
        /// where a flat swab pressed on the skin there touches it.
        /// </summary>
        private float WallTopAbove(Vector3 at, Vector3 n, float radius)
        {
            if (Wall == null || Wall.Body == null || Wall.Body.State == null) return 0f;
            SoftBodyState st = Wall.Body.State;
            Matrix4x4 s2w = Wall.Body.SimToWorld;
            float best = float.MinValue, r2 = radius * radius;
            for (int i = 0; i < st.ParticleCount; i++)
            {
                Vector3 d = s2w.MultiplyPoint3x4(CoreConvert.ToVector3(st.Positions[i])) - at;
                float up = Vector3.Dot(d, n);
                if ((d - n * up).sqrMagnitude > r2) continue;
                if (up > best) best = up;
            }
            return best > float.MinValue ? best : 0f;
        }

        private void LetGoBlades()
        {
            _bladesDrive = false;
            _lastPlateA = _lastPlateB = null;
            SoftBodyState st = Wall != null && Wall.Body != null ? Wall.Body.State : null;
            foreach (WoundSpread sp in new[] { _skinA, _skinB, _deepA, _deepB }) sp?.Release(st);
            _contactA?.Release(st);
            _contactB?.Release(st);
        }

        /// <summary>
        /// Moves both wound retractors: their lines from (lineA0, lineB0) to (lineA1, lineB1) and their plates' centres
        /// across the incision from half0 to half1 (each towards its own side), over seconds. The tissue goes with them
        /// (DriveBlades every physics step).
        /// </summary>
        private IEnumerator BladesTo(Vector3 lineA0, Vector3 lineA1, Vector3 lineB0, Vector3 lineB1, float half0, float half1, Vector3 towards, Quaternion rotA, Quaternion rotB, float seconds)
        {
            float duration = Mathf.Max(0.02f, seconds / Mathf.Max(0.05f, Speed));
            for (float t = 0f; t < duration; )
            {
                while (Paused) yield return _wait;
                t += Time.fixedDeltaTime;
                float s = Smooth(Mathf.Clamp01(t / duration));
                _bladeA = _bladeB = Mathf.Lerp(half0, half1, s);
                PlaceBlades(Vector3.Lerp(lineA0, lineA1, s), Vector3.Lerp(lineB0, lineB1, s), towards, rotA, rotB);
                FollowHolds();
                yield return _wait;
            }
        }

        /// <summary>For the log: where the wound walls in front of the blades are, the blades' pushes, contacts, and inside out tetrahedra of the wall.</summary>
        private string BladeReport()
        {
            if (Wall == null || Wall.Body == null || Wall.Body.State == null) return "no wall";
            float k = Wall.Body.WorldToSimScale;
            Transform pa = Plate(RetractorCranialBlade), pb = Plate(RetractorCaudalBlade);
            string faces = pa != null && pb != null ? "faces " + (FaceAcross(pa, _sideA) * 1000f).ToString("0.0") + " and " + (FaceAcross(pb, -_sideA) * 1000f).ToString("0.0") + " mm from the line" : "no plates";
            float wa = _contactA.FaceSide(Wall.Body.State, out int na), wb = _contactB.FaceSide(Wall.Body.State, out int nb);
            return faces + "; pushes skin " + (_skinA.Push / k * 1000f).ToString("0.0") + "/" + (_skinB.Push / k * 1000f).ToString("0.0") + " mm, deep " + (_deepA.Push / k * 1000f).ToString("0.0") + "/" + (_deepB.Push / k * 1000f).ToString("0.0") +
                   " mm; contacts live " + _contactA.Live + "/" + _contactB.Live + ", pushing " + _contactA.Pushed + "/" + _contactB.Pushed + ", behind a plate " + _contactA.Behind + "/" + _contactB.Behind +
                   ", tissue in front of the plates " + na + "/" + nb + " particles, mean " + (float.IsNaN(wa) ? "-" : ((wa - _contactA.Shape.HalfThickness) / k * 1000f).ToString("0.0")) + "/" + (float.IsNaN(wb) ? "-" : ((wb - _contactB.Shape.HalfThickness) / k * 1000f).ToString("0.0")) +
                   " mm from the steel; wall " + Wall.Model.CountInvertedTets() + " tetrahedra inside out";
        }

        /// <summary>
        /// Which side of the incision (0 SideA, 1 SideB) lies towards a direction from the centre: from the rest
        /// positions of the columns on side 0 (LayeredTissueModel.CollectSideColumns), so it works before the wound gapes.
        /// </summary>
        private int SideToward(IncisionRecord rec, Vector3 centre, Vector3 towards)
        {
            LayeredTissueModel m = Wall.Model;
            Matrix4x4 toWorld = Wall.Body.SimToWorld;
            var cols = new List<int>(128);
            m.CollectSideColumns(rec, 0, CoreConvert.ToVec3(Wall.Body.WorldToSim.MultiplyPoint3x4(centre)), RetractRadius * Wall.Body.WorldToSimScale, cols);
            Vec3[] rest = Wall.Body.State.RestPositions;
            float sum = 0f;
            foreach (int c in cols) sum += Vector3.Dot(toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(rest[m.Node(c, 0)])) - centre, towards);
            return sum >= 0f ? 0 : 1;
        }

        /// <summary>
        /// The wall's rest thickness (world metres) at the columns whose top lies within radius of the line from a to b:
        /// the median and the largest. False when the wall is not built or no column is near.
        /// </summary>
        private bool WallThicknessAlong(Vector3 a, Vector3 b, float radius, out float median, out float max)
        {
            median = max = 0f;
            if (Wall == null || Wall.Model == null || Wall.Body == null || Wall.Body.State == null) return false;
            LayeredTissueModel m = Wall.Model;
            Matrix4x4 toWorld = Wall.Body.SimToWorld;
            float scale = Wall.Body.SimToWorldScale;
            Vec3[] rest = Wall.Body.State.RestPositions;
            var list = new List<float>();
            for (int c = 0; c < m.ColumnCount; c++)
            {
                Vector3 top = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(rest[m.Node(c, 0)]));
                Vector3 ab = b - a;
                float t = Mathf.Clamp01(Vector3.Dot(top - a, ab) / Mathf.Max(1e-12f, ab.sqrMagnitude));
                if ((a + ab * t - top).sqrMagnitude > radius * radius) continue;
                list.Add(m.ColumnThickness(c) * scale);
            }
            if (list.Count == 0) return false;
            list.Sort();
            median = list[list.Count / 2];
            max = list[list.Count - 1];
            return true;
        }

        /// <summary>
        /// The ileum particles in front of the ileum retractor's blade face: across within the blade's half width plus
        /// IleumBlockSide, along the push from IleumBlockBehind behind the face to IleumBlockDepth in front, and above
        /// the blade's lower end less IleumBlockBelow.
        /// </summary>
        private void IleumInFront(SoftBodyObject b, Transform bladePoint, Vector3 up, Vector3 push, List<int> result)
        {
            float halfWidth = 0.011f, below = 0.013f;
            if (bladePoint != null && bladePoint.parent != null)
            {
                Transform blade = bladePoint.parent.Find("Blade");
                if (blade != null)
                {
                    halfWidth = 0.5f * Mathf.Abs(blade.lossyScale.x);
                    below = bladePoint.localPosition.y - (blade.localPosition.y - 0.5f * Mathf.Abs(blade.localScale.y));
                }
            }
            Vector3 origin = bladePoint != null ? bladePoint.position : Vector3.zero;
            Vector3 across = Vector3.Cross(up, push).normalized;
            for (int i = 0; i < b.State.ParticleCount; i++)
            {
                Vector3 r = b.GetParticleWorldPosition(i) - origin;
                if (Mathf.Abs(Vector3.Dot(r, across)) > halfWidth + IleumBlockSide) continue;
                float a = Vector3.Dot(r, push);
                if (a < -IleumBlockBehind || a > IleumBlockDepth) continue;
                if (Vector3.Dot(r, up) < -below - IleumBlockBelow) continue;
                result.Add(i);
            }
        }

        /// <summary>A point in the wound frame for logs: (along the incision from its middle, across, depth below the skin plane) in mm.</summary>
        private static string WoundMm(Vector3 p, Vector3 mid, Vector3 dir, Vector3 perp, Vector3 n) =>
            "(" + (Vector3.Dot(p - mid, dir) * 1000f).ToString("0") + ", " + (Vector3.Dot(p - mid, perp) * 1000f).ToString("0") + ", " + (-Vector3.Dot(p - mid, n) * 1000f).ToString("0") + ")";

        /// <summary>
        /// Unit direction into the body from a point on the incision line to a deep target: the point is the incision
        /// centre moved along medial (in the skin plane) to the target's own medial offset plus lateral, so an
        /// instrument on this line passes through the middle of the opened wound (across it), whatever the slant of the
        /// skin.
        /// </summary>
        private static Vector3 AxisInto(Vector3 target, Vector3 mid, Vector3 medial, float lateral) => AxisInto(target, mid, medial, lateral, Vector3.zero, 0f, out _);

        /// <summary>As above, the skin point also moved across the incision (along across, towards the target's side when positive) and returned.</summary>
        private static Vector3 AxisInto(Vector3 target, Vector3 mid, Vector3 medial, float lateral, Vector3 across, float acrossOffset, out Vector3 skinPoint)
        {
            Vector3 s = mid + medial * (Vector3.Dot(target - mid, medial) + lateral);
            if (across.sqrMagnitude > 0f) s += across * (Mathf.Sign(Vector3.Dot(target - mid, across)) * acrossOffset);
            skinPoint = s;
            Vector3 d = target - s;
            return d.sqrMagnitude > 1e-10f ? d.normalized : -medial;
        }

        /// <summary>
        /// Distance (m) from a retractor's blade point down along the blade to the lowest point of its steel (the lip or
        /// the blade end): the blade point, the blade and the lip share the blade mount.
        /// </summary>
        private static float LipDrop(Transform bladePoint)
        {
            if (bladePoint == null || bladePoint.parent == null) return 0.005f;
            Transform mount = bladePoint.parent;
            float lowest = float.MaxValue;
            foreach (Transform t in mount)
            {
                if (t.name != "Blade" && t.name != "Lip") continue;
                lowest = Mathf.Min(lowest, t.localPosition.y - 0.5f * Mathf.Abs(t.localScale.y));
            }
            if (lowest == float.MaxValue) return 0.005f;
            return (bladePoint.localPosition.y - lowest) * Mathf.Abs(mount.lossyScale.y);
        }

        /// <summary>
        /// Depth (m, along -n) of the deepest wall particle within radius (measured across n) of a skin point, now; the
        /// fallback when the wall is not built.
        /// </summary>
        private float WallBottomBelow(Vector3 skinPoint, Vector3 n, float radius, float fallback)
        {
            if (Wall == null || Wall.Body == null || Wall.Body.State == null) return fallback;
            SoftBodyState st = Wall.Body.State;
            Matrix4x4 toWorld = Wall.Body.SimToWorld;
            float deepest = -1f;
            for (int i = 0; i < st.ParticleCount; i++)
            {
                Vector3 d = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(st.Positions[i])) - skinPoint;
                float along = Vector3.Dot(d, n);
                if ((d - n * along).sqrMagnitude > radius * radius) continue;
                deepest = Mathf.Max(deepest, -along);
            }
            return deepest > 0f ? deepest : fallback;
        }

        /// <summary>
        /// The most lateral (least along push) offset from the ileum point, along push, of the ileum particles that the
        /// ileum retractor's blade would meet on its way down: within its half width (plus 3 mm) across, and above its
        /// lower end (plus 3 mm). 0 when there is no ileum.
        /// </summary>
        private float IleumLateralEdge(Vector3 ileumPoint, Vector3 push, Vector3 across, Vector3 n, Vector3 bladeAt, Transform bladePoint)
        {
            float halfWidth = 0.011f, below = 0.013f;
            if (bladePoint != null && bladePoint.parent != null)
            {
                Transform blade = bladePoint.parent.Find("Blade");
                if (blade != null)
                {
                    halfWidth = 0.5f * Mathf.Abs(blade.lossyScale.x);
                    below = bladePoint.localPosition.y - (blade.localPosition.y - 0.5f * Mathf.Abs(blade.localScale.y));
                }
            }
            float edge = 0f;
            if (Ileum == null) return edge;
            foreach (SoftBodyObject b in Ileum)
            {
                if (b == null || b.State == null) continue;
                for (int i = 0; i < b.State.ParticleCount; i++)
                {
                    Vector3 p = b.GetParticleWorldPosition(i);
                    if (Mathf.Abs(Vector3.Dot(p - ileumPoint, across)) > halfWidth + 0.003f) continue;
                    if (Vector3.Dot(p - bladeAt, n) < -below - 0.003f) continue;
                    edge = Mathf.Min(edge, Vector3.Dot(p - ileumPoint, push));
                }
            }
            return edge;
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
            for (int i = _wallGrips.Count - 1; i >= 0; i--)
            {
                if (_wallGrips[i].Grip == null || _wallGrips[i].Grip.Owner != owner) continue;
                if (Wall != null) Wall.ReleaseRetraction(_wallGrips[i].Grip);
                _wallGrips.RemoveAt(i);
            }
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
            if (_haveFrame && SurgeoCommandLine.Has("-surgeo-close-view")) { pivot = _mid - _n * 0.01f; pitch = 72f; distance = 0.17f; }
            Director.FlyTo(new DesktopViewController.View { Name = Phase, Pivot = pivot, Yaw = yaw, Pitch = pitch, Distance = distance }, seconds / Mathf.Max(0.05f, Speed));
        }

        private void Done(string milestone)
        {
            string status = Procedure != null ? Procedure.Status() : "";
            Debug.Log("[Surgeo] Scripted surgeon finished '" + Phase + "' (" + milestone + "): " + status + "; " + DropReport(Wall != null ? Wall.Body : null) + "; " + DropReport(Appendix != null ? Appendix.Body : null));
            Milestone?.Invoke(milestone);
            string blood = BloodReport();
            if (blood.Length > 0) Debug.Log("[Surgeo] Scripted surgeon blood after '" + Phase + "': " + blood);
        }

        /// <summary>The drawn blood on the tissue and the instruments (TissueBleeding, InstrumentBlood).</summary>
        private static string BloodReport()
        {
            var sb = new System.Text.StringBuilder();
            foreach (TissueBleeding b in TissueBleeding.All) sb.Append(b.Summary()).Append("; ");
            foreach (InstrumentBlood ib in FindObjectsByType<InstrumentBlood>(FindObjectsSortMode.None)) sb.Append(ib.Summary()).Append(' ');
            foreach (BloodStains st in FindObjectsByType<BloodStains>(FindObjectsSortMode.None)) sb.Append("; stains: ").Append(st.Summary());
            foreach (Swab sw in FindObjectsByType<Swab>(FindObjectsSortMode.None)) sb.Append("; ").Append(sw.Summary());
            return sb.ToString().Trim();
        }

        /// <summary>
        /// One cut through one body along a straight blade path, in steps (each step is one blade sweep from edgeTop
        /// (the heel) to edgeBottom (the tip) at the path point). The scalpel is drawn with its tip at the path point
        /// plus tipShown.
        /// </summary>
        private IEnumerator Slice(CuttableObject target, Transform instrument, Transform tip, Quaternion rotation, Vector3 from, Vector3 to, Vector3 edgeTop, Vector3 edgeBottom, Vector3 bladeNormal, int steps, float seconds, Action<bool, CutResult> each, Vector3 tipShown = default, bool usePivot = false, Vector3 pivot = default)
        {
            float perStep = seconds / Mathf.Max(0.05f, Speed) / steps;
            // Timing for the log: the whole TryCut call (model, simulation update, drawing data) and the model's own share.
            double callMax = 0, callSum = 0, modelMax = 0;
            int slow = 0;
            var clock = new System.Diagnostics.Stopwatch();
            for (int i = 0; i < steps; i++)
            {
                while (Paused) yield return _wait;
                Vector3 p0 = Vector3.Lerp(from, to, (float)i / steps), p1 = Vector3.Lerp(from, to, (float)(i + 1) / steps);
                var sweep = new BladeSweep(
                    CoreConvert.ToVec3(p0 + edgeTop), CoreConvert.ToVec3(p0 + edgeBottom),
                    CoreConvert.ToVec3(p1 + edgeTop), CoreConvert.ToVec3(p1 + edgeBottom),
                    CoreConvert.ToVec3(bladeNormal), 0.3f, 5f, 7331);
                CutResult r = null;
                clock.Restart();
                bool did = target != null && target.TryCut(in sweep, 5f, out r);
                double ms = clock.Elapsed.TotalMilliseconds;
                callMax = Math.Max(callMax, ms);
                callSum += ms;
                if (ms > 100.0) slow++;
                if (r != null) modelMax = Math.Max(modelMax, r.Milliseconds);
                each?.Invoke(did, r);
                // With a pivot the instrument turns about that point (where it passes the skin) instead of moving sideways.
                Quaternion rot = rotation;
                if (usePivot)
                {
                    Vector3 fwd = (p1 + tipShown - pivot).normalized;
                    rot = Quaternion.LookRotation(fwd, Ortho(rotation * Vector3.up, fwd));
                }
                Pose pose = PoseFor(instrument, tip, p1 + tipShown, rot);
                instrument.SetPositionAndRotation(pose.position, pose.rotation);
                FollowHolds();
                for (float t = 0f; t < perStep; t += Time.fixedDeltaTime) yield return _wait;
            }
            Debug.Log("[Surgeo] Scripted surgeon: " + (target != null ? target.name : "nothing") + " stroke of " + steps + " blade steps: cut call mean " +
                      (callSum / Math.Max(1, steps)).ToString("0.0") + " ms, slowest " + callMax.ToString("0.0") + " ms (cut model slowest " + modelMax.ToString("0.0") +
                      " ms), " + slow + " calls over 100 ms.");
        }

        /// <summary>Moves the tip in a straight line to a point, the instrument turning about a pivot (where it passes the skin).</summary>
        private IEnumerator PivotTo(Transform instrument, Transform tip, Vector3 to, Vector3 pivot, Quaternion rotation, float seconds)
        {
            if (instrument == null) yield break;
            Vector3 from = tip != null ? tip.position : instrument.position;
            float duration = Mathf.Max(0.02f, seconds / Mathf.Max(0.05f, Speed));
            for (float t = 0f; t < duration; )
            {
                while (Paused) yield return _wait;
                t += Time.fixedDeltaTime;
                Vector3 p = Vector3.Lerp(from, to, Smooth(Mathf.Clamp01(t / duration)));
                Vector3 fwd = (p - pivot).normalized;
                Pose pose = PoseFor(instrument, tip, p, Quaternion.LookRotation(fwd, Ortho(rotation * Vector3.up, fwd)));
                instrument.SetPositionAndRotation(pose.position, pose.rotation);
                FollowHolds();
                yield return _wait;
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
            _mid = mid; _n = n; _haveFrame = true;
            CuttableObject wallCut = Wall != null ? Wall.GetComponent<CuttableObject>() : null;
            CuttableObject appendixCut = Appendix != null ? Appendix.GetComponent<CuttableObject>() : null;

            // Depths from the wall itself: the skin layer's share of the median column under the line, and the thickest
            // column under it for the strokes through the wall.
            float skinDepth = 0.004f, wallDepth = WallDepth, skinLayer = 0.0015f;
            bool cutToLevel = BladeDrivenRetraction && SkinCutLevel >= 1;
            if (WallThicknessAlong(start, end, 0.006f, out float medianThickness, out float maxThickness))
            {
                LayeredTissueModel m = Wall.Model;
                float full = m.LevelDepth[m.LevelCount - 1];
                float skinShare = full > 0f ? m.LevelDepth[AppendectomyProcedure.LayerBottomLevel(m, 0)] / full : 0.08f;
                skinLayer = medianThickness * skinShare;
                skinDepth = skinLayer + SkinMargin;
                // Through the skin into the fat: deep enough to reach SkinCutLevel in the thickest column under the line;
                // the model's level limit keeps the thinner columns from being cut deeper.
                if (cutToLevel && full > 0f) skinDepth = maxThickness * m.LevelDepth[Mathf.Min(SkinCutLevel, m.LevelCount - 1)] / full + SkinMargin;
                wallDepth = maxThickness + DeepenMargin;
            }
            Debug.Log("[Surgeo] Scripted surgeon: skin incision " + (skinDepth * 1000f).ToString("0.0") + " mm deep" + (cutToLevel ? " (to level " + SkinCutLevel + " at most)" : "") + ", skin " + (skinLayer * 1000f).ToString("0.0") + " mm, wall split " + (wallDepth * 1000f).ToString("0.0") + " mm deep.");

            // Scalpel held like a pen: blade forward along the cut, tip down into the tissue.
            Vector3 scalpelForward = (dir * 0.55f - n * 0.85f).normalized;
            Quaternion scalpelRot = Quaternion.LookRotation(scalpelForward, Vector3.Cross(scalpelForward, perp));

            // The camera looks from the surgeon's side (the patient's right) unless the person takes over.
            float yaw = SurgeonYaw(mid);

            // 1. Skin incision: one stroke along the line, the blade tip just under the skin layer.
            Enter(1);
            Look(mid, yaw + 10f, 58f, 0.30f);
            yield return Approach(Scalpel, ScalpelTip, start + n * 0.06f, scalpelRot, 1.8f);
            yield return Move(Scalpel, ScalpelTip, start - n * 0.003f, scalpelRot, 0.6f);
            int skinSteps = StrokeSteps(start, end), cutSteps = 0;
            if (Wall != null) Wall.ResetBlade();
            if (cutToLevel && Wall != null && Wall.Model != null) Wall.Model.CutLevelLimit = SkinCutLevel;
            yield return Slice(wallCut, Scalpel, ScalpelTip, scalpelRot, start, end, n * 0.01f, -n * skinDepth, perp, skinSteps, 3.2f, (did, r) => { if (did) cutSteps++; }, -n * Mathf.Min(skinDepth, cutToLevel ? 0.005f : 0.003f));
            if (Wall != null && Wall.Model != null) Wall.Model.CutLevelLimit = -1;
            if (Wall != null) Wall.ResetBlade();
            Debug.Log("[Surgeo] Scripted surgeon: skin incision " + cutSteps + " cuts in " + skinSteps + " blade steps, " + (Vector3.Distance(start, end) * 1000f).ToString("0") + " mm line; " + (Procedure != null ? Procedure.WoundReport() : ""));
            yield return Move(Scalpel, ScalpelTip, end + n * 0.06f, scalpelRot, 0.5f);
            yield return Home(Scalpel, 1.0f);
            // The incision is blotted with a gauze swab in three dabs along it (the swab soaks up the blood it touches),
            // which is then laid on the drape beside the window, on the lateral side (away from the ileum retractor), and
            // stays there.
            if (BlotIncision && Gauze != null && GaugeFace != null)
            {
                // The side of the line away from where the ileum is pushed (the Deaver's side).
                Vector3 gauzeSide = Vector3.Dot(-D(IleumPushDirection), perp) < 0f ? -perp : perp;
                Quaternion blotRot = Quaternion.LookRotation(dir, n);
                Vector3 first = Vector3.Lerp(start, end, 0.25f) + n * (WallTopAbove(Vector3.Lerp(start, end, 0.25f), n, 0.03f) + 0.0003f);
                yield return Approach(Gauze, GaugeFace, first + n * 0.012f, blotRot, 1.6f, 0f, -n);
                foreach (float u in new[] { 0.25f, 0.5f, 0.75f })
                {
                    // On the highest point of the skin under the swab (a flat pad on a curved belly).
                    Vector3 on = Vector3.Lerp(start, end, u);
                    Vector3 at = on + n * (WallTopAbove(on, n, 0.03f) + 0.0003f);
                    yield return Move(Gauze, GaugeFace, at + n * 0.006f, blotRot, 0.25f);
                    yield return Move(Gauze, GaugeFace, at, blotRot, 0.2f);
                    yield return Wait(0.35f);
                    yield return Move(Gauze, GaugeFace, at + n * 0.006f, blotRot, 0.2f);
                }
                Vector3 restAt = mid + gauzeSide * GauzeRest;
                Vector3 restN = n;
                if (Stains != null && Stains.ClothBelow(restAt + n * 0.02f, 0.08f, out Vector3 onDrape, out Vector3 drapeN)) { restAt = onDrape; restN = drapeN; }
                Quaternion restRot = Quaternion.LookRotation(Ortho(dir, restN), restN);
                yield return Approach(Gauze, GaugeFace, restAt + restN * 0.0008f, restRot, 1.4f, 0f, -restN);
                Debug.Log("[Surgeo] Scripted surgeon: incision blotted, gauze on the drape " + (Vector3.Distance(restAt, mid) * 1000f).ToString("0") + " mm from the middle of the incision" + (restN != n ? "" : " (no drape found under it: on the skin plane)") + ".");
            }
            Done("01_skin_incision");

            // 2. Retractors hold the skin edges apart (cranial side = +perp).
            Enter(2);
            // Handle from its end down to the blade: across the wound and down at RetractorHandleAngle, so the handle rises
            // out of the wound clear of the skin.
            float tanHandle = Mathf.Tan(Mathf.Clamp(RetractorHandleAngle, 10f, 80f) * Mathf.Deg2Rad);
            Quaternion RetractorRot(float side) => Quaternion.LookRotation((-perp * side - n * tanHandle).normalized, n);
            // The wound edges are held by a field that moves the whole edge in front of each blade (and fades behind and
            // beyond it), each edge by its own side of the incision (the two faces of a fresh cut lie on top of each
            // other). Nothing moves an edge that is not in contact with a blade: the two blades come down over the cut
            // back to back and go straight down into it, the edges opening in front of their lower ends as a blade
            // pushed into a cut opens it; then edges and blades go out together, each blade following its edge
            // (RetractorContact inside it), so the steel touches the edge it moves.
            float lipA = LipDrop(RetractorCranialBlade), lipB = LipDrop(RetractorCaudalBlade);
            // Blade driven: the blades' lower edges just above the bottom of the skin (the skin's whole thickness is cut).
            float skinBlade = BladeDrivenRetraction ? Mathf.Max(0.0003f, skinLayer - SkinTipAbove) : SkinBladeDepth;
            Vector3 lineA = mid + n * (lipA - skinBlade), lineB = mid + n * (lipB - skinBlade);
            IncisionRecord rec = Wall != null ? Wall.NearestIncision(mid) : null;
            _bladeA = _bladeB = BladeEntryHalf;
            Vector3 aboveA = lineA + n * BladeEntryHeight, aboveB = lineB + n * BladeEntryHeight;
            // Both come down along the skin normal at the end (their blades are parallel), so the second one does not
            // cross the first one's blade, a few millimetres away.
            yield return Approach(RetractorCranial, RetractorCranialBlade, aboveA + perp * _bladeA, RetractorRot(1f), 1.4f, 0f, -n);
            yield return Approach(RetractorCaudal, RetractorCaudalBlade, aboveB - perp * _bladeB, RetractorRot(-1f), 1.4f, 0.04f, -n);
            float plateHalf = PlateHalf(RetractorCranialBlade);
            if (BladeDrivenRetraction)
            {
                // The blades take the skin's edges, go down into the cut back to back (each opens its side of the cut
                // as it goes in) and out until each face is SkinHalfOpening from the line, the skin with them.
                TakeEdges(_skinA, _skinB, rec, mid, perp, dir);
                yield return BladesTo(aboveA, lineA, aboveB, lineB, BladeEntryHalf, BladeEntryHalf, perp, RetractorRot(1f), RetractorRot(-1f), 0.8f);
                Debug.Log("[Surgeo] Scripted surgeon: blades in the skin cut: " + BladeReport());
                yield return BladesTo(lineA, lineA, lineB, lineB, BladeEntryHalf, SkinHalfOpening - plateHalf - BladeGap, perp, RetractorRot(1f), RetractorRot(-1f), 1.4f);
                Debug.Log("[Surgeo] Scripted surgeon: skin held open by the blades: " + BladeReport() + "; " + (Procedure != null ? Procedure.WoundReport() : ""));
                yield return Wait(0.4f);
                Done("02_skin_open");
            }
            else
            {
            (int heldA, int heldB) = GripEdges(_edgesSkin, rec, mid, perp, dir, _ownerCranial, _ownerCaudal, null);
            yield return WedgeIn(_edgesSkin, perp, aboveA, lineA, aboveB, lineB, RetractorRot(1f), RetractorRot(-1f), 0.7f, SkinWedgeLead);
            yield return Retract(_edgesSkin, null, perp, SkinHalfOpening, true, lineA, lineB, RetractorRot(1f), RetractorRot(-1f), 1.0f);
            Debug.Log("[Surgeo] Scripted surgeon: skin edge grips: " + EdgeReport(_edgesSkin, mid, perp) + "; blades " + (_bladeA * 1000f).ToString("0.0") + " and " + (_bladeB * 1000f).ToString("0.0") + " mm from the line");
            Debug.Log("[Surgeo] Scripted surgeon: skin edges held by the retractors: " + heldA + " and " + heldB + " particles; " + (Procedure != null ? Procedure.WoundReport() : ""));
            yield return Wait(0.4f);
            Done("02_skin_open");
            }

            // 3. Split the wall along the same line (starting and ending inside the skin incision, so the strokes only
            // deepen it): a first stroke to about the middle of the wall, a second through it, between the retractor
            // blades, which stay in the wound and keep the skin edges apart. Then the skin edges come back towards the
            // line with the blades, the deeper layers are held as the skin edges are, the blades go down between them
            // and everything goes out together.
            Enter(3);
            Look(mid - n * 0.01f, yaw + 12f, 66f, 0.28f);
            float shrink = (1f - MuscleSplitShare) * 0.5f;
            Vector3 mStart = Vector3.Lerp(start, end, shrink), mEnd = Vector3.Lerp(start, end, 1f - shrink);
            int splitSteps = StrokeSteps(mStart, mEnd), splitCuts = 0;
            float[] depths = { Mathf.Max(skinDepth, wallDepth * 0.55f), wallDepth };
            float splitHalf = SplitSkinHalfOpening >= 0f ? Mathf.Min(SplitSkinHalfOpening, SkinHalfOpening) : SkinHalfOpening;
            if (!BladeDrivenRetraction && splitHalf < SkinHalfOpening - 1e-4f)
                yield return Retract(_edgesSkin, null, perp, splitHalf, true, lineA, lineB, RetractorRot(1f), RetractorRot(-1f), 0.6f);
            // Diagnostics for the log: per open incision point, the deepest the blade got below it and the level reached.
            var trace = new SortedDictionary<int, (float depth, float cos, int level, int cutBefore)>();
            LayeredTissueModel.DeepenTrace = (traceId, tracePoint, traceDepth, traceCos, traceLevel, traceCut) =>
            {
                if (!trace.TryGetValue(tracePoint, out var was)) was = (float.MinValue, 1f, -1, traceCut);
                trace[tracePoint] = (Mathf.Max(was.depth, traceDepth), Mathf.Min(was.cos, traceCos), Mathf.Max(was.level, traceLevel), was.cutBefore);
            };
            for (int k = 0; k < depths.Length; k++)
            {
                trace.Clear();
                if (k == 0) yield return Approach(Scalpel, ScalpelTip, mStart + n * 0.05f, scalpelRot, 1.8f);
                else yield return Move(Scalpel, ScalpelTip, mStart + n * 0.05f, scalpelRot, 0.6f);
                yield return Move(Scalpel, ScalpelTip, mStart - n * Mathf.Min(depths[k], 0.012f), scalpelRot, 0.6f);
                if (Wall != null) Wall.ResetBlade();
                yield return Slice(wallCut, Scalpel, ScalpelTip, scalpelRot, mStart, mEnd, n * 0.01f, -n * depths[k], perp, splitSteps, 2.8f, (did, r) => { if (did) splitCuts++; }, -n * Mathf.Min(depths[k], 0.012f));
                if (Wall != null) Wall.ResetBlade();
                var sbTrace = new System.Text.StringBuilder();
                foreach (var tkv in trace)
                    sbTrace.Append(' ').Append(tkv.Key).Append(':').Append((tkv.Value.depth * 1000f).ToString("0")).Append('/').Append(tkv.Value.cos.ToString("0.00")).Append('/').Append(tkv.Value.cutBefore).Append('>').Append(tkv.Value.level);
                Debug.Log("[Surgeo] Scripted surgeon: split stroke " + (k + 1) + " at " + (depths[k] * 1000f).ToString("0.0") + " mm, open points reached (point:depth mm along the column normal/cos to rest normal/level before>level reached):" + sbTrace);
                yield return Move(Scalpel, ScalpelTip, mEnd + n * 0.05f, scalpelRot, 0.5f);
            }
            LayeredTissueModel.DeepenTrace = null;
            if (BladeDrivenRetraction) Debug.Log("[Surgeo] Scripted surgeon: blades after the split: " + BladeReport());
            else Debug.Log("[Surgeo] Scripted surgeon: skin edge grips after the split: " + EdgeReport(_edgesSkin, mid, perp));
            Debug.Log("[Surgeo] Scripted surgeon: wall split " + splitCuts + " cuts in " + (splitSteps * depths.Length) + " blade steps; " + (Procedure != null ? Procedure.WoundReport() : "") + "; " + PieceReport(Wall != null ? Wall.Body : null));
            yield return Home(Scalpel, 1.0f);
            if (BladeDrivenRetraction)
            {
                // The blades come back to the line (the skin with them), take the split layers under the skin too, go down
                // between them to RetractorLipUnder under the wall (each opening its side of the split as it goes in) and
                // out until each face is WoundHalfOpening + DeepContact from the line, every layer with them.
                yield return BladesTo(lineA, lineA, lineB, lineB, SkinHalfOpening - plateHalf - BladeGap, BladeEntryHalf, perp, RetractorRot(1f), RetractorRot(-1f), 0.9f);
                ReleaseWall();
                float bottomB = WallBottomBelow(mid, n, 0.012f, wallDepth);
                rec = Wall != null ? Wall.NearestIncision(mid) : null;
                TakeEdges(_deepA, _deepB, rec, mid, perp, dir);
                yield return Wait(0.3f);
                Vector3 deepA = mid + n * (lipA - bottomB - RetractorLipUnder), deepB = mid + n * (lipB - bottomB - RetractorLipUnder);
                yield return BladesTo(lineA, deepA, lineB, deepB, BladeEntryHalf, BladeEntryHalf, perp, RetractorRot(1f), RetractorRot(-1f), 1.2f);
                Debug.Log("[Surgeo] Scripted surgeon: blades down through the split wall: " + BladeReport());
                yield return BladesTo(deepA, deepA, deepB, deepB, BladeEntryHalf, WoundHalfOpening + DeepContact - plateHalf - BladeGap, perp, RetractorRot(1f), RetractorRot(-1f), 1.6f);
                Debug.Log("[Surgeo] Scripted surgeon: wall bottom " + (bottomB * 1000f).ToString("0.0") + " mm under the incision; blades' lower edges " + (RetractorLipUnder * 1000f).ToString("0.0") + " mm under it.");
                Debug.Log("[Surgeo] Scripted surgeon: wound held open by the blades: " + BladeReport() + "; " + (Procedure != null ? Procedure.WoundReport() : ""));
                yield return Wait(0.4f);
                Done("03_muscle_split");
            }
            else
            {
            // The skin edges come back to DeepEntryHalf from the line, the blades following them. The layers under the
            // skin cut are held the same way (their own grip), the blades go straight down between them until they are
            // just under the wall (the deep edges opening in front of the blades' lower ends), then skin, deep edges and
            // blades go out together.
            yield return Retract(_edgesSkin, null, perp, Mathf.Min(DeepEntryHalf, splitHalf), true, lineA, lineB, RetractorRot(1f), RetractorRot(-1f), 0.6f);
            ReleaseWall();
            float bottom = WallBottomBelow(mid, n, 0.012f, wallDepth);
            rec = Wall != null ? Wall.NearestIncision(mid) : null;
            (int mA, int mB) = GripEdges(_edgesDeep, rec, mid, perp, dir, _ownerCranialDeep, _ownerCaudalDeep, _edgesSkin);
            Vector3 deepLineA = mid + n * (lipA - bottom - RetractorLipUnder), deepLineB = mid + n * (lipB - bottom - RetractorLipUnder);
            yield return WedgeIn(_edgesDeep, perp, lineA, deepLineA, lineB, deepLineB, RetractorRot(1f), RetractorRot(-1f), 0.9f, DeepWedgeLead, DeepWedgeMargin);
            yield return Retract(_edgesSkin, _edgesDeep, perp, WoundHalfOpening + DeepContact, true, deepLineA, deepLineB, RetractorRot(1f), RetractorRot(-1f), 1.2f);
            Debug.Log("[Surgeo] Scripted surgeon: wall bottom " + (bottom * 1000f).ToString("0.0") + " mm under the incision; lips " + (RetractorLipUnder * 1000f).ToString("0.0") + " mm under it.");
            Debug.Log("[Surgeo] Scripted surgeon: edge grips at the end of the split: skin " + EdgeReport(_edgesSkin, mid, perp) + "; deep " + EdgeReport(_edgesDeep, mid, perp) + "; blades " + (_bladeA * 1000f).ToString("0.0") + " and " + (_bladeB * 1000f).ToString("0.0") + " mm from the line");
            Debug.Log("[Surgeo] Scripted surgeon: wound edges held through the wall: " + mA + " and " + mB + " particles; " + (Procedure != null ? Procedure.WoundReport() : ""));
            yield return Wait(0.4f);
            Done("03_muscle_split");
            }

            // 4. Move the terminal ileum aside with a third retractor.
            Enter(4);
            Look(mid - n * 0.045f, yaw + 15f, 80f, 0.25f);
            Vector3 push = D(IleumPushDirection);
            Vector3 ileumPoint = W(IleumPushPoint);
            // Held from the far side: the handle rises towards the push direction, the blade hangs straight down with its
            // face across the push; it goes down beside the ileum and pushes it over by contact.
            float tanDeaver = Mathf.Tan(Mathf.Clamp(IleumRetractorHandleAngle, 10f, 80f) * Mathf.Deg2Rad);
            Vector3 deaverAt = ileumPoint - push * 0.0035f + n * IleumRetractorRise;
            // It goes down clear of every part of the ileum its blade would meet (not only the push point's height), along
            // a line from the incision line to its point (through the middle of the opened wound), then pushes.
            float lateral = IleumLateralEdge(ileumPoint, push, perp, n, deaverAt, IleumRetractorBlade);
            Vector3 deaverDown = deaverAt + push * Mathf.Min(0f, lateral + 0.0035f - 0.0050f);
            Vector3 medialSkin = Ortho(push, n);
            Vector3 deaverUp = -AxisInto(deaverDown, mid, medialSkin, 0f);
            Vector3 pushAcross = Ortho(push, deaverUp);
            Quaternion deaverRot = Quaternion.LookRotation((-pushAcross - deaverUp * tanDeaver).normalized, deaverUp);
            yield return Approach(IleumRetractor, IleumRetractorBlade, deaverDown + deaverUp * 0.07f, deaverRot, 1.6f, 0f, -deaverUp);
            yield return Move(IleumRetractor, IleumRetractorBlade, deaverDown, deaverRot, 1.2f);
            int ileumHeld = 0;
            // The ileum in front of the blade (as wide as the blade plus 4 mm, from its lower end up, up to IleumBlockDepth
            // in front of its face) moves with the blade, so the steel never goes into it; the rest follows through the
            // tissue. With GripIleum the particles near the push point are held instead (the earlier behaviour).
            if (Ileum != null)
                foreach (SoftBodyObject b in Ileum)
                {
                    if (b == null || b.State == null) continue;
                    _scratch.Clear();
                    if (GripIleum) b.FindParticlesNear(ileumPoint, IleumGrabRadius, _scratch);
                    else IleumInFront(b, IleumRetractorBlade, deaverUp, pushAcross, _scratch);
                    ileumHeld += Grab(b, new List<int>(_scratch), _ownerIleum, IleumRetractorBlade);
                }
            yield return Move(IleumRetractor, IleumRetractorBlade, deaverDown + pushAcross * (IleumPushDistance + Vector3.Dot(deaverAt - deaverDown, pushAcross)), deaverRot, 1.6f);
            Debug.Log("[Surgeo] Scripted surgeon: terminal ileum held at " + ileumHeld + " particles " + (GripIleum ? "near the push point" : "in front of the blade") + " and moved " + (IleumPushDistance * 1000f).ToString("0") + " mm.");
            yield return Wait(0.4f);
            Done("04_ileum_aside");

            // 5. Grasp the appendix near its base and lift it a little.
            Enter(5);
            Vector3 grasp = W(AppendixGraspPoint);
            // Forceps: jaws close across the incision (perp), so they pinch the appendix across its axis and stay thin
            // along the incision, where the scalpel and the ileum retractor work.
            // Along a line from the incision (a little towards its lateral end, away from the ileum retractor) to the
            // grasp point, so they pass through the middle of the opened wound.
            Vector3 medial = Ortho(D(IleumPushDirection), n);
            Vector3 forcepsUp = -AxisInto(grasp, mid, medial, -ForcepsSkinOffset, perp, ForcepsSkinAcross, out Vector3 forcepsSkin);
            Debug.Log("[Surgeo] Scripted surgeon: forceps line through the skin at " + WoundMm(forcepsSkin, mid, dir, perp, n) + " to the grasp point at " + WoundMm(grasp, mid, dir, perp, n) + " (along, across, depth mm).");
            Quaternion forcepsRot = Quaternion.LookRotation(Ortho(dir, forcepsUp), forcepsUp);
            SoftBodyObject appendixBody = Appendix != null ? Appendix.Body : null;
            yield return Approach(Forceps, ForcepsJaws, grasp + forcepsUp * ApproachDistance, forcepsRot, 1.8f, 0f, -forcepsUp);
            yield return Jaws(0f, 1f, 0.3f);
            yield return Move(Forceps, ForcepsJaws, grasp, forcepsRot, 1.6f);
            yield return Jaws(1f, 0.15f, 0.4f);
            _scratch.Clear();
            if (appendixBody != null && appendixBody.State != null) appendixBody.FindParticlesNear(grasp, AppendixGrabRadius, _scratch);
            int appendixHeld = Grab(appendixBody, new List<int>(_scratch), _ownerForceps, ForcepsJaws);
            yield return Move(Forceps, ForcepsJaws, grasp + forcepsUp * AppendixLiftHeight, forcepsRot, 1.2f);
            Debug.Log("[Surgeo] Scripted surgeon: appendix held at " + appendixHeld + " particles, lifted " + (AppendixLiftHeight * 1000f).ToString("0") + " mm.");
            yield return Wait(0.4f);
            Done("05_appendix_grasped");

            // 6. Divide the appendix at its base: one stroke across it, between the pinned base and the forceps, the
            // blade edge reaching past both sides of the tube so the stroke cuts the wall all the way round.
            Enter(6);
            Vector3 axis = D(AppendixAxis);
            Vector3 cutCenter = CurrentCentreNearPlane(appendixBody, W(AppendixCutPoint), axis, 0.003f);
            Vector3 edgeDir = Ortho(n, axis);
            Vector3 travel = Vector3.Cross(edgeDir, axis).normalized;
            // Along a line from the incision (towards its lateral end, away from the forceps) to the start of the stroke,
            // the handle not leaning along the stroke; the blade's flat side across the stroke, its edge leading.
            Vector3 cutForward = AxisInto(cutCenter - travel * AppendixCutHalfSize, mid, medial, -ScalpelSkinOffset, perp, ScalpelSkinAcross, out Vector3 scalpelSkin);
            // Local -y is the cutting edge: it leads along the travel (and the handle, 6 mm to the back of the blade, stays
            // on the side the stroke comes from).
            Quaternion cutRot = Quaternion.LookRotation(cutForward, Ortho(-travel, cutForward));
            Vector3 cutFrom = cutCenter - travel * AppendixCutHalfSize, cutTo = cutCenter + travel * AppendixCutHalfSize;
            Debug.Log("[Surgeo] Scripted surgeon: scalpel pivots at the skin at " + WoundMm(scalpelSkin, mid, dir, perp, n) + ", stroke from " + WoundMm(cutFrom, mid, dir, perp, n) + " to " + WoundMm(cutTo, mid, dir, perp, n) + " (along, across, depth mm).");
            yield return Approach(Scalpel, ScalpelTip, cutFrom - cutForward * ApproachDistance, cutRot, 1.8f, 0f, cutForward);
            yield return Move(Scalpel, ScalpelTip, cutFrom, cutRot, 1.4f);
            int divideCuts = 0, passes = 0;
            // A second stroke 1 mm to either side when a strand still joins the pieces (a surgeon's second stroke).
            float[] offsets = { 0f, 0.001f, -0.001f };
            for (int k = 0; k < offsets.Length && Appendix != null; k++)
            {
                if (k > 0 && Procedure != null)
                {
                    Procedure.ComputePieces();
                    if (Procedure.AppendixPieces >= 2 && Procedure.FreePieceFraction >= Procedure.FreePieceMinFraction) break;
                }
                Vector3 o = axis * offsets[k];
                if (k > 0) yield return PivotTo(Scalpel, ScalpelTip, cutFrom + o, scalpelSkin, cutRot, 0.4f);
                Appendix.ResetBlade();
                yield return Slice(appendixCut, Scalpel, ScalpelTip, cutRot, cutFrom + o, cutTo + o, edgeDir * AppendixCutHalfSize, -edgeDir * AppendixCutHalfSize, axis,
                                   Mathf.Max(4, AppendixCutSteps), 1.6f, (did, r) => { if (did) divideCuts++; }, default, true, scalpelSkin);
                Appendix.ResetBlade();
                passes++;
            }
            yield return Wait(0.3f);
            int released = 0;
            if (Procedure != null)
            {
                Procedure.ComputePieces();
                if (Procedure.FreePieceParticles.Count > 0)
                {
                    released = Procedure.FreePieceParticles.Count;
                    // The free piece keeps only the forceps: its rest support lets go (nothing else holds it).
                    if (AppendixSupport != null) AppendixSupport.Release(new List<int>(Procedure.FreePieceParticles));
                }
                Debug.Log("[Surgeo] Scripted surgeon: appendix stroke " + divideCuts + " cuts in " + passes + " pass(es); " + Procedure.AppendixPieces + " pieces, free piece " + released + " particles (" + (Procedure.FreePieceFraction * 100f).ToString("0") + " %); " + PieceReport(appendixBody));
            }
            // Back through the cut to the start of the stroke (turning about the pivot), then out along the line it came in
            // on: at the end of the stroke the scalpel leans towards the forceps above the wound.
            yield return PivotTo(Scalpel, ScalpelTip, cutFrom, scalpelSkin, cutRot, 0.5f);
            yield return Move(Scalpel, ScalpelTip, cutFrom - cutForward * ApproachDistance, cutRot, 0.8f);
            yield return Home(Scalpel, 1.2f);
            Done("06_appendix_divided");

            // 7. Take the appendix out and let it go over the kidney dish.
            Enter(7);
            Look(mid + n * 0.04f, yaw + 10f, 45f, 0.42f, 1.0f);
            yield return Move(Forceps, ForcepsJaws, mid + n * RemovalLift, forcepsRot, 2.4f);
            if (DishDrop != null)
            {
                Look(DishDrop.position - Vector3.up * 0.03f, SurgeonYaw(DishDrop.position) + 20f, 50f, 0.38f, 1.4f);
                // Across at the lifted height (the hanging piece clears the drape), then down into the dish.
                Vector3 over = DishDrop.position + Vector3.up * 0.05f;
                over.y = Mathf.Max(over.y, (mid + n * RemovalLift).y);
                // Slowly enough that the hanging appendix follows (its particles have a speed limit).
                yield return Move(Forceps, ForcepsJaws, over, forcepsRot, 2.2f);
                yield return Move(Forceps, ForcepsJaws, DishDrop.position + Vector3.up * 0.05f, forcepsRot, 0.9f);
                yield return Move(Forceps, ForcepsJaws, DishDrop.position, forcepsRot, 0.9f);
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

        /// <summary>Blade steps for a stroke: about one per millimetre and a half (the wall gathers a millimetre of travel per cut).</summary>
        private static int StrokeSteps(Vector3 from, Vector3 to) => Mathf.Clamp(Mathf.CeilToInt(Vector3.Distance(from, to) / 0.0015f), 8, 120);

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

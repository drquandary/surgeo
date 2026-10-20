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
    /// Plays a laparoscopic cholecystectomy on the full body patient (<see cref="LapSurgeonBase"/> for the opening, the
    /// closing and how the instruments move), with four ports (umbilicus 12 mm for the scope, epigastric 10 mm for the
    /// working hand, right subcostal 5 mm ports in the midclavicular and anterior axillary lines for the two graspers):
    /// after the opening the working ports under vision, the table tilted head up and left side down (the colon and the
    /// bowel fall away), the fundus grasped and pushed up over the liver (the liver's edge lifts), Hartmann's pouch
    /// grasped and drawn out to open Calot's triangle, the peritoneum over the triangle divided with the hook (the tissue
    /// whitens and smokes), the critical view of safety, the cystic artery clipped twice on the patient's side and once on
    /// the gall bladder's and divided, the cystic duct clipped and divided the same way (each clip squeezes the tube flat,
    /// <see cref="Ligature.TieClip"/>), the gall bladder dissected off its bed on the liver from the neck up (<see
    /// cref="TissueBed"/>), put in a bag and taken out through the epigastric port, the bed checked and the field sucked
    /// dry; then the closing. The gall bladder, the cystic duct, the cystic artery and the peritoneum over the triangle are
    /// soft bodies; what is scripted is the path of the instruments.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Lap Surgeon (cholecystectomy)")]
    [DefaultExecutionOrder(100)]
    public sealed class LapCholeSurgeon : LapSurgeonBase
    {
        public LapInstrument GrasperLateral, GrasperMedial, Hook, Maryland, ClipApplier, Scissors, Bag, Suction;
        public Transform Clip, ClipBarA, ClipBarB, BagPouch;
        public LayeredTissueBody Gallbladder, Duct, Artery, Calot;
        public TissueBed Bed;
        [Tooltip("The gall bladder's soft hold on its rest shape: let go when it comes off its bed.")]
        public SoftBodyRestSupport GallbladderSupport;
        /// <summary>The gall bladder's rest support compliance (m/N) once the fundus is held (0: unchanged). -surgeo-lap-gb-taken-support X. Not serialized: a build had saved the tried 0.5 into the scene and kept it after the default went back to 0 (run s1a).</summary>
        [System.NonSerialized] public float TakenSupportCompliance = 0f; // 0.5 measured worse (p1t: step 12 longest 46 mm, gate 25 fails)
        float _supportCompliance;
        [Tooltip("The liver bed's raw surface (a decal shown as the gall bladder comes off it).")]
        public GameObject BedDecal;
        public AppendectomyProcedure Pieces;
        public LapCholecystectomyProcedure Procedure;
        public MeshBlend LiverLift;

        [Header("Plan (patient root space: catalog frame)")]
        [Tooltip("The biliary centre line: from the junction with the common hepatic duct along the cystic duct and the gall bladder to the fundus.")]
        public Vector3[] BiliaryLine = Array.Empty<Vector3>();
        [Tooltip("Index of the neck (the first point of the gall bladder) in BiliaryLine.")]
        public int NeckIndex;
        [Tooltip("The cystic duct tube's centre line: from the junction to just inside the neck.")]
        public Vector3[] DuctLine = Array.Empty<Vector3>();
        public Vector3[] ArteryLine = Array.Empty<Vector3>();
        [Tooltip("Points on the peritoneum over Calot's triangle where the hook divides it, two lines from the neck to the junction.")]
        public Vector3[] CalotCuts = Array.Empty<Vector3>();
        public float FundusGrabRadius = 0.008f, PouchGrabRadius = 0.006f;

        public static readonly string[] PhaseTitles =
        {
            "Ready (P to start)", "Skin incision at the umbilicus", "Veress needle in, abdomen filled with gas (12 mmHg)", "Umbilical 12 mm port",
            "Laparoscope in, survey of the abdomen", "Epigastric 10 mm port under vision", "Right subcostal 5 mm ports under vision",
            "Table tilted head up, left side down: the colon and the bowel fall away", "Fundus grasped and pushed up over the liver",
            "Hartmann's pouch drawn out: Calot's triangle opened", "Peritoneum over Calot's triangle divided with the hook",
            "Critical view of safety: two structures enter the gall bladder", "Cystic artery clipped and divided", "Cystic duct clipped and divided",
            "Gall bladder dissected off the liver bed", "Gall bladder in the bag, out through the epigastric port", "Bed checked, irrigation and suction",
            "Ports out under vision, gas out", "Skin closed", "Done"
        };

        protected override string[] Titles => PhaseTitles;
        protected override LapProcedure Recogniser => Procedure;

        Trocar PortEpigastric => WorkingPorts.Length > 0 ? WorkingPorts[0] : null;
        Trocar PortMedial => WorkingPorts.Length > 1 ? WorkingPorts[1] : null;
        Trocar PortLateral => WorkingPorts.Length > 2 ? WorkingPorts[2] : null;

        readonly List<Ligature> _clips = new List<Ligature>();
        int _ownerFundus, _ownerPouch, _ownerBag;
        float _neckShare;
        DecalProjectorFade _bedFade;
        Vector3[] _calotLinked, _calotPinned;
        SoftBodyObject _calotFollow;
        float _calotRadius;
        // The duct's and the artery's anchors as built (their end in the neck follows the gall bladder).
        readonly Dictionary<SheetAnchors, (Vector3[] linked, float radius)> _tubeAnchors = new Dictionary<SheetAnchors, (Vector3[] linked, float radius)>();
        readonly List<int> _arteryFree = new List<int>();

        /// <summary>The bed decal's fade (set without a dependency on HDRP here: the decal is any component with a fadeFactor).</summary>
        sealed class DecalProjectorFade
        {
            readonly Component _c;
            readonly System.Reflection.PropertyInfo _p;
            public DecalProjectorFade(GameObject go)
            {
                if (go == null) return;
                foreach (Component c in go.GetComponents<Component>())
                {
                    var p = c.GetType().GetProperty("fadeFactor");
                    if (p != null && p.PropertyType == typeof(float)) { _c = c; _p = p; break; }
                }
            }
            public void Set(float f) { if (_c != null) _p.SetValue(_c, Mathf.Clamp01(f)); }
        }

        protected override void Awake()
        {
            base.Awake();
            // One physics step a frame at 30 fps: the 20 ms project step ran the step and every fix-up layer 1.67 times a
            // frame (one 33 ms step was 7 to 17 ms a frame faster, runs p43 and p45; checks as at 20 ms, p53).
            // -surgeo-lap-fixed-step-ms N sets another (0 keeps the project's).
            {
                float stepMs = 1000f / 30f;
                if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-fixed-step-ms"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ms)) stepMs = ms;
                if (stepMs > 0f) FixedStepSubsteps.Apply(gameObject, stepMs * 0.001f, "lap chole, -surgeo-lap-fixed-step-ms");
            }
            // "-surgeo-lap-no-physx": the engine's rigid physics not stepped (its bodies are all kinematic: the shafts and the
            // cannulas, read by the soft bodies' contacts through queries, kept in place by syncing on each query). Its
            // fixed update took 150 to 680 ms in frames where the static fields built in the background (p87, steps 15 and
            // 17; suspected: its tasks wait behind the field's jobs on the job workers).
            if (Default("-surgeo-lap-no-physx"))
            {
                Physics.simulationMode = UnityEngine.SimulationMode.Script;
#pragma warning disable CS0618
                Physics.autoSyncTransforms = true;
#pragma warning restore CS0618
                Debug.Log("[Surgeo] Lap chole: rigid physics not stepped (-surgeo-lap-no-physx), transforms synced on each query.");
            }
            // "-surgeo-lap-fixed-frame-time" (test runs): each frame is one fixed step of game time (Time.captureDeltaTime), so
            // the blends, the eases and the clocks the scripted run reads move the same every run however long frames take.
            // The script's steps are counted in frames, but the blends moved by real time (MeshBlend), so a run's anatomy
            // differed with its frame times (suspected cause of the two gall bladder outcomes, p81 to p95).
            if (SurgeoCommandLine.Has("-surgeo-lap-fixed-frame-time"))
            {
                Time.captureDeltaTime = Time.fixedDeltaTime;
                Debug.Log("[Surgeo] Lap chole: game time " + (Time.captureDeltaTime * 1000f).ToString("0.00") + " ms a frame (-surgeo-lap-fixed-frame-time).");
            }
            _ownerFundus = GrabOwnerIds.Next();
            _ownerPouch = GrabOwnerIds.Next();
            _ownerBag = GrabOwnerIds.Next();
            if (GallbladderSupport != null) { GallbladderSupport.FollowShape = true; _supportCompliance = GallbladderSupport.Compliance; } // see ResetCase
            GraspSupportRelease = 0.012f;
            // The support round a grasp lets go over 1.5 s, not at once (at once about 600 particles round the pouch's grasp
            // sprang 16 mm in one physics step to the bed the liver's lift had drawn away, run j14v, step 9).
            if (GallbladderSupport != null && !SurgeoCommandLine.Has("-surgeo-lap-support-lets-go-at-once"))
            {
                GallbladderSupport.ReleaseSeconds = 1.5f;
                Debug.Log("[Surgeo] Lap surgeon: the gall bladder's rest support lets go round a grasp over 1.5 s (-surgeo-lap-support-lets-go-at-once to drop it at once).");
            }
            // Experiment (plan step 2): the support follows 8 mm patches instead of the whole body, and lets go of nothing at a grasp.
            if (SurgeoCommandLine.Has("-surgeo-lap-gb-local-support") && GallbladderSupport != null)
            {
                GallbladderSupport.FollowLocal = true;
                GraspSupportRelease = 0f;
                Debug.Log("[Surgeo] Lap surgeon: the gall bladder's rest support follows 8 mm patches; nothing is let go at a grasp (-surgeo-lap-gb-local-support).");
            }
            // The same patches, still letting go within 12 mm of a grasp (s1c changed both at once).
            if (SurgeoCommandLine.Has("-surgeo-lap-gb-local-support-release") && GallbladderSupport != null)
            {
                GallbladderSupport.FollowLocal = true;
                Debug.Log("[Surgeo] Lap surgeon: the gall bladder's rest support follows 8 mm patches and lets go within " + (GraspSupportRelease * 1000f).ToString("0") + " mm of a grasp (-surgeo-lap-gb-local-support-release).");
            }
            if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-gb-taken-support"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ts)) TakenSupportCompliance = ts;
            // One boss per particle: no grasp or bed holds a gall bladder particle where the static boundary puts it out
            // (LapHoldGuard; -surgeo-lap-no-hold-guard to turn it off). Optional: the bed gives way past a distance
            // (-surgeo-lap-bed-yield metres).
            // With the static fields (-surgeo-lap-field) the solver puts the guarded bodies' hold targets out of them itself,
            // before the substeps (HoldTargetJob; runs hp2 to sq1 against cb2), so no guard is added; -surgeo-lap-hold-guard
            // keeps the guard. -surgeo-hold-project does it for every bound body.
            _projectHolds = (FieldOn && !SurgeoCommandLine.Has("-surgeo-lap-hold-guard")) || BurstSolverBackend.HoldProject;
            if (!SurgeoCommandLine.Has("-surgeo-lap-no-hold-guard") && !_projectHolds)
            {
                var guard = gameObject.AddComponent<LapHoldGuard>();
                guard.Surgeon = this;
                guard.Body = () => Gallbladder != null ? Gallbladder.Body : null;
                guard.BodyName = "the gall bladder";
                if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-bed-yield"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float by)) guard.Yield = by;
                // The rest support too (its targets, the gall bladder's shape moved as one, lay 2 mm in liver segment V
                // from step 4 on, s1b): every hold is guarded.
                // On by default since run j7v: the rest support held gall bladder particles 2 to 3 mm in the liver, the
                // boundary put them out once a frame and the picture showed them flicker 4 to 7 mm (steps 4 to 8);
                // -surgeo-lap-hold-guard-stiff guards the stiff holds only, as before.
                if (!SurgeoCommandLine.Has("-surgeo-lap-hold-guard-stiff")) guard.StiffCompliance = float.MaxValue;
                // One target per particle: the rest support on a bed particle takes the bed's target (s1b, step 5: a bed
                // particle 8 mm from its support target, the edges to its neighbours 8 mm over rest).
                if (SurgeoCommandLine.Has("-surgeo-lap-hold-one-target")) guard.OneTarget = true;
                // A bed whose place lies more than 5 mm deep in the anatomy (an organ pushed over it) holds its particle
                // where it is (run m8, step 12: beds put up to 40 mm out drew their particles 13 mm off their neighbours as
                // drawn). -surgeo-lap-bed-far metres (0: off).
                guard.HoldWhereFar = 0.005f;
                // -surgeo-lap-grasp-far (m; 0 off): a grasp target put out farther than this holds its particle where it is.
                if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-grasp-far"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float gf)) guard.GraspFar = gf;
                if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-bed-far"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float bf)) guard.HoldWhereFar = bf;
                // The sheet over Calot's triangle and the two tubes too: their anchors held particles deep in the anatomy the
                // boundary put out once a frame, and the picture showed them 29 mm off their place and back on it in turns
                // (jump probe, run j4v, step 10: the sheet's edge after the hook's cut).
                foreach (var (tissue, name) in new[] { (Calot, "the peritoneum over Calot's triangle"), (Duct, "the cystic duct"), (Artery, "the cystic artery") })
                {
                    if (tissue == null) continue;
                    var g = gameObject.AddComponent<LapHoldGuard>();
                    g.Surgeon = this;
                    LayeredTissueBody t = tissue;
                    g.Body = () => t != null ? t.Body : null;
                    g.BodyName = name;
                    g.HoldWhereFar = guard.HoldWhereFar;
                    g.GraspFar = guard.GraspFar;
                    g.StiffCompliance = guard.StiffCompliance;
                    // The two tubes' holds do not draw them through the wall (the cystic artery 6.2 mm behind the lining,
                    // run j33v, step 9); the sheet lies on the lining, its pins within a voxel of the wall.
                    g.PathCheck = tissue != Calot;
                }
                // The guard's answers for holds that are not grasps last the step only (LapHoldGuard.Restoring; run j15v):
                // -surgeo-lap-guard-keeps leaves them on the holds, as before.
                if (!SurgeoCommandLine.Has("-surgeo-lap-guard-keeps"))
                {
                    foreach (LapHoldGuard g in GetComponents<LapHoldGuard>()) g.Restoring = true;
                    gameObject.AddComponent<LapHoldGuardRestore>();
                    Debug.Log("[Surgeo] Lap surgeon: the hold guards give the targets of holds that are not grasps back after each step (-surgeo-lap-guard-keeps: they keep them).");
                }
            }
            else Debug.Log("[Surgeo] Lap surgeon: no hold guard (" + (_projectHolds ? "the solver puts the hold targets of the gall bladder, the sheet and the two tubes out of the static fields" : "-surgeo-lap-no-hold-guard") + ").");
            // The static boundary after every step for the gall bladder, the sheet over Calot's triangle and the two tubes (LapBoundaryStep; the gall bladder: run j8v, a bed particle flickered 1.7 mm every third frame of step 4).
            if (!SurgeoCommandLine.Has("-surgeo-lap-boundary-frame-only"))
            {
                var bs = gameObject.AddComponent<LapBoundaryStep>();
                bs.Surgeon = this;
                if (FieldOn && !Legacy) bs.enabled = false;   // as -surgeo-perf-off LapBoundaryStep
                foreach (LayeredTissueBody tissue in new[] { Gallbladder, Calot, Duct, Artery })
                {
                    if (tissue == null) continue;
                    LayeredTissueBody t = tissue;
                    bs.Bodies.Add(() => t != null ? t.Body : null);
                }
                Debug.Log("[Surgeo] Lap surgeon: the static boundary after every step for the gall bladder, the peritoneum over Calot's triangle and the cystic duct and artery (-surgeo-lap-boundary-frame-only: once a frame only).");
            }
            // No particle of the gall bladder, the sheet over Calot's triangle or the two tubes leaves a step faster than
            // 0.3 m/s (LapSpeedLimit; run j8v, step 10). -surgeo-lap-max-tissue-speed m/s (0: the default 10 m/s clamp).
            {
                var sp = gameObject.AddComponent<LapSpeedLimit>();
                if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-max-tissue-speed"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float msp)) sp.MaxSpeed = msp;
                foreach (LayeredTissueBody tissue in new[] { Gallbladder, Calot, Duct, Artery })
                {
                    if (tissue == null) continue;
                    LayeredTissueBody t = tissue;
                    sp.Bodies.Add(() => t != null ? t.Body : null);
                }
                // No particle a grasp does not hold moves more than 1 mm in a physics step (LapSpeedLimit.MaxStepMove; run
                // j16v, step 4: eight support particles went 3.5 mm out and back in two steps). -surgeo-lap-step-cap-mm (0: off).
                sp.MaxStepMove = 0.001f;
                if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-step-cap-mm"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float cap)) sp.MaxStepMove = cap / 1000f;
                // Nor does its move change by more than 0.5 mm from the step before's (run j17v, step 4: a support target flipping
                // 3.3 mm out and back drew its particle 3.4 mm off its motion under the 1 mm cap). -surgeo-lap-step-change-mm (0: off).
                sp.MaxStepChange = 0.0005f;
                if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-step-change-mm"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float chg)) sp.MaxStepChange = chg / 1000f;
                // Nor do the late passes move it more than 0.5 mm before it is drawn (run j17v, step 6: put out 4.6 mm late and
                // drawn back in by the next step). -surgeo-lap-late-cap-mm (0: off).
                sp.MaxLateMove = 0.0005f;
                if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-late-cap-mm"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float lc)) sp.MaxLateMove = lc / 1000f;
                if (sp.MaxStepMove > 0f)
                {
                    sp.Surgeon = this;
                    sp.FreeGrasps = SurgeoCommandLine.Has("-surgeo-lap-step-cap-free-grasps");
                    gameObject.AddComponent<LapStepCapBefore>().Limit = sp;
                    gameObject.AddComponent<LapStepCapAfter>().Limit = sp;
                    gameObject.AddComponent<LapStepCapLate>().Limit = sp;
                    Debug.Log("[Surgeo] Lap surgeon: no particle " + (sp.FreeGrasps ? "a grasp does not hold " : "") + "moves more than " + (sp.MaxStepMove * 1000f).ToString("0.0") + " mm in a physics step, nor by more than " + (sp.MaxStepChange * 1000f).ToString("0.0") + " mm from its move in the step before (-surgeo-lap-step-cap-mm, -surgeo-lap-step-change-mm).");
                }
                Debug.Log("[Surgeo] Lap surgeon: tissue speed limit " + (sp.MaxSpeed > 0f ? (sp.MaxSpeed * 1000f).ToString("0") + " mm/s" : "off (the default clamp)") + " for the gall bladder, the peritoneum over Calot's triangle and the cystic duct and artery.");
            }
            // The gall bladder wall stretches to at most 1.5 times its rest length after each step, and no volume element is
            // left turned inside out or under 10 % of its rest volume (LapStrainLimit; runs s3f to s3j). The values:
            // -surgeo-lap-gb-strain-limit strain, -surgeo-lap-gb-no-inversion share (negative: that part off);
            // -surgeo-lap-gb-no-strain-limit turns both off.
            float sl = 0.5f, share = 0.1f;
            if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-gb-strain-limit"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sla)) sl = sla;
            if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-gb-no-inversion"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sha)) share = sha;
            // With the static fields the same limit runs in the solver's last substep (SolverStrainLimit), before the field
            // jobs, in place of the post-step component (runs sl1 to sq1: chole clips no worse, 6 to 11 ms a frame off the
            // main thread); -surgeo-lap-strain-post-step keeps the component, -surgeo-strain-in-solver forces the solver's.
            bool strainInSolver = (FieldOn && !SurgeoCommandLine.Has("-surgeo-lap-strain-post-step")) || SurgeoCommandLine.Has("-surgeo-strain-in-solver");
            if (!SurgeoCommandLine.Has("-surgeo-lap-gb-no-strain-limit") && (sl >= 0f || share >= 0f) && strainInSolver)
            {
                _solverStrain = new SolverStrainLimit { MaximumStrain = sl, MinVolumeShare = share, GraspCompliance = HoldCompliance };
                Debug.Log("[Surgeo] Strain limit: in the solver's last substep for the gall bladder: no stretch edge past " + ((1f + sl) * 100f).ToString("0") + " % of its rest length, no volume element under " + (share * 100f).ToString("0") + " % of its rest volume; grasped particles stay (-surgeo-lap-strain-post-step: after the step instead).");
            }
            else if (!SurgeoCommandLine.Has("-surgeo-lap-gb-no-strain-limit") && (sl >= 0f || share >= 0f))
            {
                var lim = gameObject.AddComponent<LapStrainLimit>();
                lim.Surgeon = this;
                lim.Body = () => Gallbladder != null ? Gallbladder.Body : null;
                lim.BodyName = "the gall bladder";
                lim.MaximumStrain = sl;
                lim.MinVolumeShare = share;
                lim.GraspCompliance = HoldCompliance;
                // -surgeo-lap-late-moves-holds: the late pass moves the held particles too, as before run j9v.
                lim.LateHoldsStay = !SurgeoCommandLine.Has("-surgeo-lap-late-moves-holds");
                // The late pass after the boundary that follows each step too (run j14v, step 10); -surgeo-lap-no-settle-step: late only.
                var after = GetComponent<LapBoundaryStep>();
                if (after != null && !SurgeoCommandLine.Has("-surgeo-lap-no-settle-step"))
                {
                    after.Then.Add(lim);
                    Debug.Log("[Surgeo] Lap surgeon: the gall bladder's late strain limit runs after the boundary that follows each step too (-surgeo-lap-no-settle-step: late only).");
                }
            }
            else Debug.Log("[Surgeo] Lap surgeon: no strain limit for the gall bladder (-surgeo-lap-gb-no-strain-limit).");
            // One boss for the lining: the gall bladder does not meet the lining in its own step; the static boundary alone
            // keeps it out of the lining (its lining contact pushed fundus particles 16 mm that the boundary and the clearance
            // field put in the gas, and the fundus grasp drew them back, every frame: runs s3a, s3c). -surgeo-lap-gb-lining-contact
            // gives the contact back.
            _gbNoLining = !SurgeoCommandLine.Has("-surgeo-lap-gb-lining-contact");
            Debug.Log(_gbNoLining ? "[Surgeo] Lap surgeon: the gall bladder does not meet the lining in its step; the static boundary keeps it out." : "[Surgeo] Lap surgeon: the gall bladder meets the lining in its step (-surgeo-lap-gb-lining-contact).");
            // Diagnostic: which writer stretches the gall bladder's edges (StretchTrace).
            if (SurgeoCommandLine.Has("-surgeo-trace-stretch")) StretchTrace.Attach(this, () => Gallbladder != null ? Gallbladder.Body : null, "the gall bladder");
            // Diagnostic: the gall bladder's damage and stretch census, as the step leaves it and as drawn (GallbladderCensus).
            if (SurgeoCommandLine.Has("-surgeo-gb-census")) GallbladderCensus.Attach(this, () => Gallbladder != null ? Gallbladder.Body : null);
            _neckShare = ShareOf(BiliaryLine, NeckIndex);
            _bedFade = new DecalProjectorFade(BedDecal);
            SheetAnchors a = Calot != null ? Calot.GetComponent<SheetAnchors>() : null;
            if (a != null) { _calotLinked = (Vector3[])a.Linked.Clone(); _calotPinned = (Vector3[])a.Pinned.Clone(); _calotFollow = a.Follow; _calotRadius = a.Radius; }
            foreach (LayeredTissueBody tube in new[] { Duct, Artery })
            {
                SheetAnchors t = tube != null ? tube.GetComponent<SheetAnchors>() : null;
                if (t != null) _tubeAnchors[t] = ((Vector3[])t.Linked.Clone(), t.Radius);
            }
            // The anchors of the sheet and the two tubes move their targets at most 0.1 m/s: a cut finds them again from
            // where they were, not their rest places, and a link follows its partner no faster (run j9, step 10).
            // -surgeo-lap-anchor-speed m/s (0: at once).
            // 40 mm/s, under the step cap's 1 mm a step (50 mm/s): at 100 mm/s the artery's anchors could outrun its capped
            // particles (suspected for the cystic artery 3.1 to 4.6 mm behind the lining, run j32v, step 8).
            float anchorSpeed = 0.04f;
            if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-anchor-speed"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float asp)) anchorSpeed = asp;
            foreach (LayeredTissueBody tissue in new[] { Calot, Duct, Artery })
            {
                SheetAnchors t = tissue != null ? tissue.GetComponent<SheetAnchors>() : null;
                if (t != null) t.MaxTargetSpeed = anchorSpeed;
            }
            Debug.Log("[Surgeo] Lap surgeon: the anchors of the peritoneum over Calot's triangle and the cystic duct and artery move " + (anchorSpeed > 0f ? "at most " + (anchorSpeed * 1000f).ToString("0") + " mm/s" : "at once") + " (-surgeo-lap-anchor-speed).");
        }

        bool _gbNoLining;

        // The peritoneum over Calot's triangle squeezed between the lining and liver segment IV was the clipping sample that
        // kept coming back (3.0 to 4.2 mm behind the lining, runs p1v, s3a, s3c, m4): the boundary searches round it.
        protected override bool BoundarySearch => true;
        // One boss per held particle: a pin of the peritoneum over Calot's triangle put out 13 to 26 mm in a frame by the
        // boundary and drawn back in the step set its free neighbours flying at up to 1.9 m/s (run j9, step 10).
        protected override bool BoundaryHoldsDecide => true;
        // A free particle of the cut sheet put out 23 mm every other step flickered between two places (run j12, step 10).
        protected override float BoundaryMaxMove => 0.001f;

        // A static organ the clip applier pushed over the gall bladder put particles and hold targets out of its nearest
        // side, which can be its far side (the boundary moved a particle 28.9 mm out of liver segment IV, pushed 4 to 8 mm,
        // run m7; the guard put targets up to 40 mm out, run m8; with later changes to the late pass, step 12 failed again,
        // runs m11 to m13): out the way in instead.
        protected override bool BoundaryWayIn => true;

        protected override bool LiningContactFor(SoftBodyObject body) => !(_gbNoLining && Gallbladder != null && body == Gallbladder.Body);

        protected override IEnumerable<SoftBodyObject> StaticContactBodies()
        {
            if (Gallbladder != null && Gallbladder.Body != null) yield return Gallbladder.Body;
            // Not the cystic artery and duct: the thin tubes among the hilum's two sided vessels were pushed through them,
            // the artery 10 to 19 mm off its place and into segments IV and V as the contact began (c51, c59), so the
            // first clip took none of it. The static boundary keeps them out of the anatomy (the divided artery's stump
            // had gone 7 to 10 mm behind the lining, c49).
            if (SurgeoCommandLine.Has("-surgeo-lap-tube-contact"))
            {
                if (Artery != null && Artery.Body != null) yield return Artery.Body;
                if (Duct != null && Duct.Body != null) yield return Duct.Body;
            }
        }

        /// <summary>The artery and the duct go on into the hepatic artery and the common hepatic duct; the gall bladder only lies against the liver.</summary>
        protected override bool JoinedToStatic(SoftBodyObject body) => Gallbladder == null || body != Gallbladder.Body;

        /// <summary>
        /// The gall bladder's static contact is thin (0.2 mm) and pushes nothing out from behind a face: 2 mm thick and
        /// reaching 8 mm behind the organs' faces, the first contact step found 9,300 contacts up to 10.9 mm deep (the
        /// organs as the gas left them, against the wall at its bed) and turned 4,400 of its 20,250 volume elements inside
        /// out; thin and with no reach, 404 contacts, 2.1 mm, 148 (census p1n, p1q, 2026-10-14). The static boundary
        /// still keeps it from going deeper into an organ than as built.
        /// </summary>
        SolverStrainLimit _solverStrain;
        int _strainPhase = -1;
        bool _projectHolds;

        protected override void FixedUpdate()
        {
            base.FixedUpdate();
            SoftBodyObject gb = Gallbladder != null ? Gallbladder.Body : null;
            if (_projectHolds)
            {
                if (gb != null) gb.ProjectHoldTargets = true;
                if (Calot != null && Calot.Body != null) Calot.Body.ProjectHoldTargets = true;
                if (Duct != null && Duct.Body != null) Duct.Body.ProjectHoldTargets = true;
                if (Artery != null && Artery.Body != null) Artery.Body.ProjectHoldTargets = true;
            }
            if (_solverStrain == null) return;
            if (gb != null && gb.StrainLimit != _solverStrain) gb.StrainLimit = _solverStrain;
            if (PhaseIndex != _strainPhase)
            {
                if (_strainPhase >= 0 && _solverStrain.Steps > 0)
                    Debug.Log("[Surgeo] Strain limit in the solver, step " + _strainPhase + ": " + _solverStrain.Steps + " steps; volume elements turned back " + _solverStrain.Turned + " (still under the share after the passes, the most in one step: " + _solverStrain.Left + ").");
                _solverStrain.Steps = 0; _solverStrain.Turned = 0; _solverStrain.Left = 0;
                _strainPhase = PhaseIndex;
            }
        }

        protected override void TuneStaticContact(SoftBodyObject body, SoftBodySurfaceContact contact)
        {
            if (Gallbladder == null || body != Gallbladder.Body) return;
            contact.StaticThickness = 0.0002f;
            contact.StaticBackReach = 0.0001f;
        }

        /// <summary>The gall bladder is built clear of the organs; the few particles that could not be (the duodenum and the liver crowd its neck) stay out of the contact.</summary>
        protected override bool ExemptInsideAsBuilt(SoftBodyObject body) => Gallbladder != null && body == Gallbladder.Body;

        protected override void ResetCase()
        {
            if (Clip != null) Clip.gameObject.SetActive(true);
            if (BagPouch != null) BagPouch.gameObject.SetActive(false);
            foreach (Ligature c in _clips)
            {
                if (c == null) continue;
                if (c.Visual != null) Destroy(c.Visual.gameObject);
                Destroy(c.gameObject);
            }
            _clips.Clear();
            if (Bed != null) Bed.Restore();
            // The rest support goes with the body as a whole from the start: held where it lay as built, it kept the
            // gall bladder's free side in place while the bed lifted with the liver at step 8, and one edge stretched 35 mm
            // (census p1j, 2026-10-14).
            if (GallbladderSupport != null) { GallbladderSupport.FollowShape = true; GallbladderSupport.enabled = true; if (_supportCompliance > 0f) GallbladderSupport.Compliance = _supportCompliance; }
            _bedFade?.Set(0f);
            if (Calot != null && !Calot.gameObject.activeSelf) Calot.gameObject.SetActive(true);
            SheetAnchors a = Calot != null ? Calot.GetComponent<SheetAnchors>() : null;
            if (a != null && _calotLinked != null && a.Follow != _calotFollow)
            {
                a.Linked = (Vector3[])_calotLinked.Clone(); a.Pinned = (Vector3[])_calotPinned.Clone(); a.Follow = _calotFollow; a.Radius = _calotRadius;
                if (a.Sheet != null && a.Sheet.State != null) a.Setup();
            }
            foreach (var kv in _tubeAnchors)
            {
                if (kv.Key == null) continue;
                kv.Key.Linked = (Vector3[])kv.Value.linked.Clone();
                kv.Key.Radius = kv.Value.radius;
                kv.Key.LinkedIndices.Clear();
                if (kv.Key.Sheet != null && kv.Key.Sheet.State != null) kv.Key.Setup();
            }
            _arteryFree.Clear();
        }

        /// <summary>The particles of a divided tube's pieces that nothing fixes (the pieces on the gall bladder's side).</summary>
        static List<int> FreePieces(LayeredTissueBody tube)
        {
            var list = new List<int>();
            if (tube == null || tube.Model == null || tube.Body == null || tube.Body.State == null) return list;
            SoftBodyState s = tube.Body.State;
            var pieceOf = new List<int>();
            int count = tube.Model.CountPieces(pieceOf);
            if (count < 2) return list;
            var held = new bool[count];
            int n = Mathf.Min(s.ParticleCount, pieceOf.Count);
            for (int i = 0; i < n; i++)
                if ((s.Flags[i] & ParticleFlags.Pinned) != 0 || (s.InvMass != null && i < s.InvMass.Length && s.InvMass[i] <= 0f)) held[pieceOf[i]] = true;
            for (int i = 0; i < n; i++) if (!held[pieceOf[i]]) list.Add(i);
            return list;
        }

        /// <summary>
        /// The pieces of a divided tube on the gall bladder's side go with it as they are (the gall bladder keeps its
        /// end of the duct and of the artery): their rest support lets go and every particle follows the gall bladder's
        /// wall, turning with it. Before, only the last millimetres followed and the rest of the piece stayed where it
        /// lay, so the piece stretched into a strip as the gall bladder came off its bed.
        /// </summary>
        int GoWithGallbladder(LayeredTissueBody tube, List<int> particles)
        {
            if (tube == null || tube.Body == null || Gallbladder == null || Gallbladder.Body == null || particles.Count == 0) return 0;
            var support = tube.GetComponent<SoftBodyRestSupport>();
            if (support != null) support.Release(particles);
            var a = tube.GetComponent<SheetAnchors>();
            if (a == null) return 0;
            a.Follow = Gallbladder.Body;
            a.Linked = Array.Empty<Vector3>();
            a.LinkedIndices.Clear();
            a.LinkedIndices.AddRange(particles);
            // As they lie now round the gall bladder: at their rest offsets the stump snapped onto it in a frame (m17v).
            a.KeepCurrent = true;
            a.Setup();
            return a.LinkedCount;
        }

        /// <summary>A tube's anchors let go of the gall bladder (its piece goes into the bag on its own attachments).</summary>
        static void LetGoOfGallbladder(LayeredTissueBody tube)
        {
            var a = tube != null ? tube.GetComponent<SheetAnchors>() : null;
            if (a == null || a.Sheet == null || a.Sheet.State == null) return;
            a.Linked = Array.Empty<Vector3>();
            a.LinkedIndices.Clear();
            a.Setup();
        }

        // ------------------------------------------------------------------ geometry of the tubes

        static float ShareOf(Vector3[] line, int index)
        {
            float total = 0f, upTo = 0f;
            for (int i = 1; i < line.Length; i++)
            {
                float d = Vector3.Distance(line[i - 1], line[i]);
                total += d;
                if (i <= index) upTo += d;
            }
            return total > 0f ? upTo / total : 0f;
        }

        /// <summary>The rest point (patient space) and the line's direction at arc share t of a line.</summary>
        static Vector3 RestAt(Vector3[] line, float t, out Vector3 dir)
        {
            dir = Vector3.forward;
            if (line.Length == 0) return Vector3.zero;
            if (line.Length == 1) return line[0];
            var arc = new float[line.Length];
            for (int i = 1; i < line.Length; i++) arc[i] = arc[i - 1] + Vector3.Distance(line[i - 1], line[i]);
            float d = Mathf.Clamp01(t) * arc[line.Length - 1];
            for (int i = 1; i < line.Length; i++)
            {
                if (arc[i] < d && i < line.Length - 1) continue;
                dir = (line[i] - line[i - 1]).normalized;
                float span = Mathf.Max(1e-9f, arc[i] - arc[i - 1]);
                return line[i - 1] + (line[i] - line[i - 1]) * Mathf.Clamp01((d - arc[i - 1]) / span);
            }
            return line[line.Length - 1];
        }

        /// <summary>Where the tube's centre at arc share t of its line is now (world), and its current direction there.</summary>
        Vector3 TubeNow(LayeredTissueBody tube, Vector3[] line, float t, out Vector3 axis, float halfWidth = 0.0015f, float reach = 0.006f)
        {
            Vector3 rest = RestAt(line, t, out Vector3 dir);
            Vector3 restW = W(rest), dirW = D(dir);
            SoftBodyObject body = tube != null ? tube.Body : null;
            Vector3 c = TubePoint(body, restW, dirW, halfWidth, reach);
            Vector3 a = TubePoint(body, W(RestAt(line, Mathf.Max(0f, t - 0.03f), out _)), dirW, halfWidth, reach);
            Vector3 b = TubePoint(body, W(RestAt(line, Mathf.Min(1f, t + 0.03f), out _)), dirW, halfWidth, reach);
            axis = (b - a).sqrMagnitude > 1e-10f ? (b - a).normalized : dirW;
            return c;
        }

        /// <summary>Share t along the gall bladder only (0 neck, 1 fundus) as a share of the whole line.</summary>
        float GB(float t) => _neckShare + (1f - _neckShare) * Mathf.Clamp01(t);
        /// <summary>The cystic duct's centre at share t of its line (0 junction, 1 in the neck) now, and its axis.</summary>
        Vector3 DuctNow(float t, out Vector3 axis) => TubeNow(Duct, DuctLine, t, out axis, 0.0012f, 0.005f);

        // ------------------------------------------------------------------ the operation

        protected override IEnumerator Run()
        {
            Vector3 fundusRest = W(BiliaryLine.Length > 0 ? BiliaryLine[BiliaryLine.Length - 1] : Vector3.zero);

            // 1 to 4: skin incision, Veress and gas, umbilical port, scope in and survey.
            yield return OpenAbdomen();

            // 5. Epigastric 10 mm port under vision (to the right of the falciform ligament).
            Enter(5);
            yield return PlaceWorkingPort(0, 3.0f, "05a_trocar_tenting_peritoneum");
            Done("05_epigastric_port");

            // 6. The two right subcostal 5 mm ports under vision.
            Enter(6);
            yield return PlaceWorkingPort(1, 2.4f, "06a_trocar_tenting_peritoneum");
            yield return PlaceWorkingPort(2, 2.4f, null);
            Done("06_subcostal_ports");

            // 7. Table tilted head up, left side down: the transverse colon, the bowel and the stomach slide away.
            Enter(7);
            Vector3 gbMid = TubeNow(Gallbladder, BiliaryLine, GB(0.5f), out _, 0.003f, 0.016f);
            Scope(gbMid + Anterior * 0.02f, 0.11f);
            yield return Wait(1.0f);
            if (Director != null && Director.TableTilt != null)
            {
                MeshBlend tilt = Director.TableTilt;
                yield return Tween(6f, s => tilt.SetWeight(s));
            }
            yield return Wait(0.8f);
            Done("07_table_tilted");

            // 8. The lateral grasper takes the fundus and pushes it up over the liver; the liver's edge lifts with it.
            Enter(8);
            if (GrasperLateral != null && PortLateral != null && Gallbladder != null)
            {
                yield return InsertInto(GrasperLateral, PortLateral, 0.06f, 2.2f);
                Vector3 fundus = TubeNow(Gallbladder, BiliaryLine, GB(0.92f), out Vector3 fAxis, 0.003f, 0.016f);
                Scope(Vector3.Lerp(fundus, gbMid, 0.4f), 0.09f);
                // The jaws take the fundus on its surface, where the shaft reaches it from the port (they had aimed 6 mm in
                // front of its centre, inside it).
                int held = 0;
                yield return GripSurface(GrasperLateral, PortLateral, Gallbladder.Body, fundus + Anterior * 0.006f, 0.02f, FundusGrabRadius, _ownerFundus, 2.0f, (g, h) => held = h);
                Debug.Log("[Surgeo] Lap surgeon: fundus held at " + held + " particles.");
                // Taken in the jaws, the gall bladder is carried and drawn: its rest support goes much softer (held at 0.05
                // m/N, the part next to a drawn grasp stayed and the wall between stretched 27 to 37 mm, census p1s, steps
                // 10 to 15, 2026-10-14). The bed and the wall's own stiffness keep its shape.
                if (GallbladderSupport != null && TakenSupportCompliance > 0f)
                {
                    GallbladderSupport.Compliance = TakenSupportCompliance;
                    GallbladderSupport.Pin();
                    Debug.Log("[Surgeo] Lap surgeon: the gall bladder's rest support softened to " + TakenSupportCompliance + " m/N once the fundus is held.");
                }
                Moment("08a_fundus_held");
                // The liver's edge lifts first, then the fundus goes up over it, its way checked against the liver as lifted
                // (checked against the liver still down, the held fundus stopped 29 mm short of its goal, c41).
                if (LiverLift != null)
                {
                    // Over 9 s (2 s before): the cystic artery lay behind the lining only while the liver lifted, 4
                    // samples up to 4.6 mm over 2 s (run j33v, step 8), 2 up to 3.5 mm over 5 s (run j34v). Suspected:
                    // the lift outpaced what the step cap (1 mm a step) lets the tissue follow.
                    yield return LiverLift.AnimateTo(1f, 9.0f / Mathf.Max(0.05f, Speed));
                    if (Director != null && Director.Clearance != null) Director.Clearance.Invalidate();
                    yield return Wait(1.2f);
                }
                Vector3 up = GrasperLateral.Tip.position + Cranial * 0.035f + Anterior * 0.012f - PatientLeft * 0.006f;
                yield return MoveTip(GrasperLateral, PortLateral, up, 3.0f);
            }
            Done("08_fundus_retracted");

            // 9. The medial grasper takes Hartmann's pouch and draws it out and down: Calot's triangle opens.
            Enter(9);
            if (GrasperMedial != null && PortMedial != null && Gallbladder != null)
            {
                yield return InsertInto(GrasperMedial, PortMedial, 0.05f, 2.2f);
                Vector3 pouch = TubeNow(Gallbladder, BiliaryLine, GB(0.12f), out _, 0.002f, 0.012f);
                Scope(DuctNow(0.5f, out _) + Anterior * 0.004f, 0.07f);
                // On the pouch's surface where the shaft reaches it from the port (aimed 4 mm in front of its centre, the
                // jaws and the end of the shaft went into the gall bladder).
                int held = 0;
                yield return GripSurface(GrasperMedial, PortMedial, Gallbladder.Body, pouch + Anterior * 0.004f, 0.03f, PouchGrabRadius, _ownerPouch, 2.0f, (g, h) => held = h);
                Debug.Log("[Surgeo] Lap surgeon: Hartmann's pouch held at " + held + " particles.");
                Vector3 drawn = GrasperMedial.Tip.position - PatientLeft * 0.018f - Cranial * 0.012f + Anterior * 0.002f;
                yield return MoveTip(GrasperMedial, PortMedial, drawn, 2.4f);
            }
            Done("09_triangle_opened");

            // 10. The hook divides the peritoneum over the triangle, on its front, in short strokes from the neck down.
            Enter(10);
            CuttableObject calotCut = Calot != null ? Calot.GetComponent<CuttableObject>() : null;
            if (Hook != null && PortEpigastric != null && calotCut != null && CalotCuts.Length >= 2)
            {
                yield return InsertInto(Hook, PortEpigastric, 0.06f, 2.2f);
                int perLine = CalotCuts.Length / 2;
                int cuts = 0;
                for (int line = 0; line < 2; line++)
                {
                    for (int k = 0; k + 1 < perLine; k++)
                    {
                        Vector3 p0 = CurrentNear(Calot.Body, W(CalotCuts[line * perLine + k]), 0.003f);
                        Vector3 p1 = CurrentNear(Calot.Body, W(CalotCuts[line * perLine + k + 1]), 0.003f);
                        Vector3 normal = SheetNormal(Calot.Body, (p0 + p1) * 0.5f);
                        Scope((p0 + p1) * 0.5f, 0.055f);
                        // The stroke is drawn out of the sheet towards the port (2 mm at a time, up to 6 mm) until the
                        // shaft reaches both its ends clear of every soft body (straight to the sheet, the shaft crossed
                        // the gall bladder's neck and the duct for a moment, c29 and c30).
                        Vector3 toPort = Vector3.Dot(PortEpigastric.transform.position - (p0 + p1) * 0.5f, normal) >= 0f ? normal : -normal;
                        Vector3 lift = Vector3.zero;
                        for (int nudge = 0; nudge <= 3; nudge++)
                        {
                            lift = toPort * (0.002f * nudge);
                            if (ShaftClearOfAll(PortEpigastric, p0 + lift, 0.003f) && ShaftClearOfAll(PortEpigastric, p1 + lift, 0.003f)) break;
                        }
                        yield return MoveTip(Hook, PortEpigastric, p0 + lift + toPort * 0.002f, 0.9f);
                        Hook.Active = true;
                        if (Smoke != null) { Smoke.transform.position = Hook.Tip.position; Smoke.Play(); }
                        Vector3 a = p0 + lift, b = p1 + lift;
                        StartCoroutine(Tween(0.9f, s =>
                        {
                            Through(Hook, PortEpigastric, Vector3.Lerp(a, b, s), 0f);
                            if (Smoke != null) Smoke.transform.position = Hook.Tip.position;
                            Coagulate(Calot, a, Vector3.Lerp(a, b, s), s);
                        }));
                        int c = 0;
                        yield return SealCut(calotCut, Calot, p0, p1, normal, 10, n => c = n);
                        cuts += c;
                        Hook.Active = false;
                        if (Smoke != null) Smoke.Stop();
                        if (line == 0 && k == 0) Moment("10a_first_stroke");
                    }
                }
                Debug.Log("[Surgeo] Lap surgeon: peritoneum over Calot's triangle cut " + cuts + " times" + (Calot.Model != null ? ", " + Calot.Model.Incisions.Incisions.Count + " incisions" : "") + ".");
                yield return Withdraw(Hook, 1.6f);
            }
            Done("10_peritoneum_divided");

            // 11. The critical view of safety: the triangle open, two structures (duct and artery) going into the gall bladder.
            Enter(11);
            Scope(Vector3.Lerp(DuctNow(0.6f, out _), TubeNow(Artery, ArteryLine, 0.6f, out _, 0.0012f, 0.004f), 0.5f) + Anterior * 0.003f, 0.05f);
            yield return Wait(3.0f);
            Done("11_critical_view");

            // 12. The cystic artery: two clips on the patient's side, one on the gall bladder's, divided between.
            Enter(12);
            if (Artery != null && ClipApplier != null && PortEpigastric != null)
            {
                yield return InsertInto(ClipApplier, PortEpigastric, 0.05f, 2.2f);
                // The gall bladder's clip at 72 % of the artery (at 78 % the 10 mm applier's shaft went 4.7 mm into the
                // gall bladder's neck, c35); divided at 59 %, between it and the next.
                foreach (float t in new[] { 0.32f, 0.46f, 0.72f })
                {
                    yield return PlaceClip(Artery, ArteryLine, t, 0.0011f, 0.004f);
                    if (Procedure != null) Procedure.ArteryClips++;
                    if (_clips.Count == 1) Moment("12a_first_clip");
                }
                yield return Withdraw(ClipApplier, 1.6f);
                yield return Divide(Artery, ArteryLine, 0.59f, 0.004f, () => Procedure != null && Procedure.ArteryPieces >= 2);
                _arteryFree.Clear();
                _arteryFree.AddRange(FreePieces(Artery));
                int followA = GoWithGallbladder(Artery, _arteryFree);
                Debug.Log("[Surgeo] Lap surgeon: the cystic artery's piece on the gall bladder's side (" + _arteryFree.Count + " particles, " + followA + " follow it) goes with the gall bladder.");
            }
            Done("12_artery_divided");

            // 13. The cystic duct: the same, close to the gall bladder (well away from the common bile duct).
            Enter(13);
            if (Duct != null && ClipApplier != null && PortEpigastric != null)
            {
                yield return InsertInto(ClipApplier, PortEpigastric, 0.05f, 2.2f);
                // The duct's line runs into the neck: its last fifth lies inside the gall bladder's open start.
                foreach (float t in new[] { 0.30f, 0.45f, 0.72f })
                {
                    yield return PlaceClip(Duct, DuctLine, t, 0.0018f, 0.005f);
                    if (Procedure != null) Procedure.DuctClips++;
                }
                yield return Withdraw(ClipApplier, 1.6f);
                yield return Divide(Duct, DuctLine, 0.60f, 0.004f, () =>
                {
                    if (Pieces == null) return false;
                    Pieces.ComputePieces();
                    return Pieces.AppendixPieces >= 2;
                });
                if (Pieces != null) { Pieces.ComputePieces(); Debug.Log("[Surgeo] Lap surgeon: cystic duct in " + Pieces.AppendixPieces + " pieces, the stump on the gall bladder's side " + Pieces.FreePieceParticles.Count + " particles."); }
                List<int> ductFree = FreePieces(Duct);
                int followD = GoWithGallbladder(Duct, ductFree);
                Debug.Log("[Surgeo] Lap surgeon: the cystic duct's pieces on the gall bladder's side (" + ductFree.Count + " particles, " + followD + " follow it) go with the gall bladder.");
                // The peritoneum left over the divided duct is divided too, from the duct up to the hilum, so the part on
                // the gall bladder's side goes with it.
                CuttableObject sheetCut = Calot != null ? Calot.GetComponent<CuttableObject>() : null;
                if (sheetCut != null && Scissors != null)
                {
                    // Across the sheet from its edge on the duct towards its root, where the duct was divided: the
                    // points found from the sheet's rest shape, so the line follows the sheet wherever it lies now.
                    Vector3 restAt = RestAt(DuctLine, 0.60f, out Vector3 restDir);
                    Vector3 upRest = Vector3.ProjectOnPlane(new Vector3(0.15f, 1f, 0.35f), restDir).normalized;
                    Vector3 q0 = CurrentNear(Calot.Body, W(restAt + upRest * 0.0015f), 0.003f);
                    Vector3 q1 = CurrentNear(Calot.Body, W(restAt + upRest * 0.0085f), 0.003f);
                    Vector3 normal = SheetNormal(Calot.Body, (q0 + q1) * 0.5f);
                    yield return InsertInto(Scissors, PortEpigastric, 0.05f, 1.6f);
                    yield return Jaws(Scissors, 1f, 0.25f);
                    yield return MoveTip(Scissors, PortEpigastric, q0, 0.8f);
                    int cuts = 0;
                    StartCoroutine(MoveTip(Scissors, PortEpigastric, q1, 0.6f));
                    yield return SealCut(sheetCut, Calot, q0, q1, normal, 10, n => cuts = n);
                    yield return Jaws(Scissors, 0f, 0.25f);
                    yield return Withdraw(Scissors, 1.4f);
                    Debug.Log("[Surgeo] Lap surgeon: peritoneum over the duct divided (" + cuts + " cuts, from " + (Vector3.Distance(q0, q1) * 1000f).ToString("0") + " mm of line).");
                }
                // The peritoneum and fat over the triangle, divided, go with the gall bladder (dissected off with it, as
                // they are): the sheet lets go of its root and the duct and follows the gall bladder's neck.
                SheetAnchors calotAnchors = Calot != null ? Calot.GetComponent<SheetAnchors>() : null;
                if (calotAnchors != null && Gallbladder != null && Gallbladder.Body != null && Calot.Body != null && Calot.Body.State != null && Patient != null)
                {
                    SoftBodyObject sheet = Calot.Body;
                    Matrix4x4 m = sheet.SimToWorld;
                    var pts = new Vector3[sheet.State.ParticleCount];
                    for (int i = 0; i < pts.Length; i++) pts[i] = Patient.InverseTransformPoint(m.MultiplyPoint3x4(CoreConvert.ToVector3(sheet.State.RestPositions[i])));
                    calotAnchors.Follow = Gallbladder.Body;
                    calotAnchors.Pinned = System.Array.Empty<Vector3>();
                    calotAnchors.Linked = pts;
                    calotAnchors.Radius = 0.0005f;
                    // As it lies now round the gall bladder (at its rest offsets it jumped onto it, m17v).
                    calotAnchors.KeepCurrent = true;
                    calotAnchors.Setup();
                    Debug.Log("[Surgeo] Lap surgeon: the peritoneum over the triangle goes with the gall bladder (" + calotAnchors.LinkedCount + " points follow it).");
                }
            }
            Done("13_duct_divided");

            // 14. The gall bladder off its bed with the hook, from the neck to the fundus; the pouch drawn up and out.
            Enter(14);
            // The divided peritoneum over the triangle is dissected away with the specimen and stays on it, into the bag
            // and out with it (switched off here, in the middle of the picture, it vanished in one frame: m17v; it had
            // been switched off because, following the gall bladder at its rest offsets, it crumpled into a pale lump).
            if (Hook != null && PortEpigastric != null && Gallbladder != null)
            {
                yield return InsertInto(Hook, PortEpigastric, 0.06f, 2.2f);
                const int strokes = 8;
                for (int i = 0; i < strokes; i++)
                {
                    float t0 = (float)i / strokes, t1 = (float)(i + 1) / strokes;
                    Vector3 c0 = TubeNow(Gallbladder, BiliaryLine, GB(t0), out Vector3 ax0, 0.003f, 0.016f);
                    Vector3 c1 = TubeNow(Gallbladder, BiliaryLine, GB(t1), out _, 0.003f, 0.016f);
                    // The bed side of the gall bladder: towards the liver (up and back), turned round the gall bladder's
                    // axis towards the port as far as needed for the hook to reach it without its shaft through the gall
                    // bladder (straight to the bed side, the shaft went through it in every stroke, c29): the edge of the
                    // plane between the gall bladder and its bed, as the surgeon works it.
                    Vector3 bedSide = Vector3.ProjectOnPlane(Cranial * 0.6f - Anterior * 0.8f, ax0).normalized;
                    float r0 = TubeRadius(Gallbladder.Body, c0, ax0, 0.008f);
                    Vector3 toPort = Vector3.ProjectOnPlane(PortEpigastric.transform.position - c0, ax0);
                    float turn = Vector3.SignedAngle(bedSide, toPort, ax0) >= 0f ? 1f : -1f;
                    Vector3 side = bedSide;
                    bool clear = false;
                    int turned = 0;
                    // Both ways round, the smaller turn first (one way only, 4 of 8 strokes found no clear turn, c35).
                    for (int k = 0; k <= 16 && !clear; k++)
                    {
                        float angle = (k % 2 == 1 ? 1f : -1f) * turn * 15f * ((k + 1) / 2);
                        side = Quaternion.AngleAxis(angle, ax0) * bedSide;
                        Vector3 sa = c0 + side * (r0 + 0.001f), sb = c1 + side * (r0 + 0.001f);
                        // Clear of the gall bladder and of the stumps of the duct and the artery (the shaft went through
                        // the artery's stump in c30).
                        clear = ShaftClearOfAll(PortEpigastric, sa, 0.002f) && ShaftClearOfAll(PortEpigastric, sb, 0.002f);
                        turned = Mathf.RoundToInt(angle * turn);
                    }
                    Debug.Log("[Surgeo] Lap surgeon: bed stroke " + (i + 1) + ": on the rim turned " + turned + " degrees towards the port" + (clear ? "" : ", no turn clear (each point of the stroke kept clear)") + ".");
                    Vector3 a = c0 + side * (r0 + 0.001f), b = c1 + side * (r0 + 0.001f);
                    Scope((a + b) * 0.5f - bedSide * 0.01f, 0.06f);
                    yield return MoveTip(Hook, PortEpigastric, a, 0.8f);
                    Hook.Active = true;
                    if (Smoke != null) { Smoke.transform.position = a; Smoke.Play(); }
                    Vector3 aa = a, bb = b;
                    float tt0 = t0, tt1 = t1;
                    yield return Tween(1.4f, s =>
                    {
                        // Each point of the stroke clear of the soft bodies (the hook's own end may be 6 mm in the tissue).
                        Through(Hook, PortEpigastric, SoftClearGoal(Hook, PortEpigastric, Vector3.Lerp(aa, bb, s), false), 0f);
                        if (Smoke != null) Smoke.transform.position = Hook.Tip.position;
                        if (Bed != null) Bed.Release(Mathf.Lerp(tt0, tt1, s));
                        _bedFade?.Set(Mathf.Lerp(tt0, tt1, s));
                        Coagulate(Gallbladder, aa, Vector3.Lerp(aa, bb, s), 0.6f * s);
                    });
                    Hook.Active = false;
                    if (Smoke != null) Smoke.Stop();
                    // The pouch drawn further out as the gall bladder comes away.
                    if (GrasperMedial != null && PortMedial != null)
                        StartCoroutine(MoveTip(GrasperMedial, PortMedial, GrasperMedial.Tip.position - bedSide * 0.004f - Cranial * 0.002f, 0.6f));
                    if (i == strokes / 2) Moment("14a_half_off_the_bed");
                }
                if (Bed != null) Bed.Release(1f);
                _bedFade?.Set(1f);
                // Off its bed and off the duct: the graspers carry it, and it keeps its shape where they carry it (let
                // go of altogether, its wall crumpled into a ribbon).
                if (GallbladderSupport != null) GallbladderSupport.FollowShape = true;
                yield return Withdraw(Hook, 1.6f);
            }
            Done("14_off_the_bed");

            // 15. Into the bag (through the epigastric port) and out with it.
            Enter(15);
            if (Bag != null && PortEpigastric != null && Gallbladder != null)
            {
                yield return InsertInto(Bag, PortEpigastric, 0.07f, 2.2f);
                // The bag unfolds out of its introducer (it had appeared whole), at 60 % of its size (the gall bladder
                // packed at 40 % fits), with its pouch in the gas: the introducer's tip drawn up in 1 cm steps until the
                // pouch below it lies clear of the organs (the whole pouch, 9 cm deep, hung into the liver and the gall
                // bladder was packed 14 mm into segment III, c35).
                const float bagScale = 0.6f;
                if (BagPouch != null) yield return ShowGrowing(BagPouch, 0.8f, 0.12f, bagScale);
                Vector3 mouth0 = TubeNow(Gallbladder, BiliaryLine, GB(0.5f), out _, 0.003f, 0.016f) - Cranial * 0.03f + Anterior * 0.02f, mouth = mouth0;
                int lifted = 0;
                for (; lifted <= 6; lifted++)
                {
                    mouth = mouth0 + Anterior * (0.01f * lifted);
                    if (PouchInGas(PortEpigastric, mouth, bagScale, 0.05f)) break;
                }
                Debug.Log("[Surgeo] Lap surgeon: the bag's mouth " + (Mathf.Min(lifted, 6) * 10) + " mm above where it was set" + (lifted > 6 ? ", its pouch still meets the organs" : ", its pouch in the gas") + ".");
                Scope(mouth, 0.09f);
                yield return MoveTip(Bag, PortEpigastric, mouth, 1.8f);
                // The fundus is let go of first, then the pouch's grasper lowers the gall bladder 3 cm into the bag and
                // lets go (carried in while the fundus was still held, it stretched past the introducer's end and the
                // cannulas: the introducer 4 mm in it, c30).
                if (GrasperLateral != null)
                {
                    yield return Jaws(GrasperLateral, 1f, 0.3f);
                    LetGo(_ownerFundus);
                    if (PortLateral != null) yield return MoveTip(GrasperLateral, PortLateral, GrasperLateral.Tip.position + (PortLateral.transform.position - GrasperLateral.Tip.position).normalized * 0.02f, 0.6f);
                }
                if (GrasperMedial != null && PortMedial != null && BagPouch != null)
                {
                    yield return MoveTip(GrasperMedial, PortMedial, BagPoint(BagPouch, 0.03f), 2.2f);
                    yield return Jaws(GrasperMedial, 1f, 0.3f);
                    LetGo(_ownerPouch);
                    // Back 3 cm towards its port before the gall bladder is packed into the bag (packed past it, the
                    // gall bladder went through the grasper's shaft, c34).
                    yield return MoveTip(GrasperMedial, PortMedial, GrasperMedial.Tip.position + (PortMedial.transform.position - GrasperMedial.Tip.position).normalized * 0.03f, 0.6f);
                }
                int bagged = BagSpecimen();
                Debug.Log("[Surgeo] Lap surgeon: " + bagged + " particles of the gall bladder in the bag.");
                // In the bag it is on its way out (the pouch lies against the wall at the epigastric port: packed, the gall
                // bladder came 3.3 mm behind the lining there, c67).
                if (bagged > 0 && Gallbladder != null && Gallbladder.Body != null) Leaving.Add(Gallbladder.Body);
                yield return Wait(0.6f);
                // Drawn shut a little (to half, the pouch would be smaller than the gall bladder packed in it).
                if (BagPouch != null) { Vector3 s0 = BagPouch.localScale; yield return Tween(0.8f, s => BagPouch.localScale = s0 * Mathf.Lerp(1f, 0.85f, s)); }
                if (Gallbladder != null && Gallbladder.Body != null) Leaving.Add(Gallbladder.Body);
                yield return Withdraw(Bag, 2.6f);
                // The peritoneum that came off with it went out with it (switched off in the open bag, it vanished in
                // view).
                if (Calot != null) Calot.gameObject.SetActive(false);
                if (Procedure != null) Procedure.SpecimenOut = true;
                if (GrasperMedial != null) yield return Withdraw(GrasperMedial, 1.4f);
                if (GrasperLateral != null) yield return Withdraw(GrasperLateral, 1.4f);
            }
            Done("15_gallbladder_out");

            // 16. The bed checked for bleeding and bile, the subhepatic space irrigated and sucked dry.
            Enter(16);
            if (Suction != null && PortEpigastric != null)
            {
                yield return InsertInto(Suction, PortEpigastric, 0.05f, 2.0f);
                Vector3 bedPoint = W(RestAt(BiliaryLine, GB(0.5f), out _)) + Cranial * 0.006f - Anterior * 0.004f;
                Vector3 pouchFossa = W(RestAt(DuctLine, 0.6f, out _)) - Cranial * 0.02f + Anterior * 0.005f;
                Scope(bedPoint, 0.07f);
                yield return MoveTip(Suction, PortEpigastric, bedPoint - Anterior * 0.004f, 1.6f);
                yield return Wait(1.2f);
                Scope(pouchFossa, 0.08f);
                yield return MoveTip(Suction, PortEpigastric, pouchFossa, 1.4f);
                yield return Tween(2.5f, s => Through(Suction, PortEpigastric, pouchFossa + PatientLeft * 0.01f * Mathf.Sin(s * 12f) + Cranial * 0.008f * Mathf.Cos(s * 9f), 0f));
                Scope(DuctNow(0.45f, out _), 0.06f);
                yield return Wait(1.6f);
                yield return Withdraw(Suction, 1.6f);
            }
            Done("16_irrigation");

            // 17 to 19: ports out under vision, gas out, skin closed, done.
            yield return CloseAbdomen(17, 18, 19);
        }

        /// <summary>
        /// A clip on a tube (the artery or the duct) at share t of its line: the applier's jaws open, go round the tube
        /// across it, close; the clip stays (a copy of the applier's clip, tied with <see cref="Ligature.TieClip"/>) and
        /// squeezes the tube flat; the applier draws back.
        /// </summary>
        IEnumerator PlaceClip(LayeredTissueBody tube, Vector3[] line, float t, float tubeRadius, float reach)
        {
            Trocar port = PortEpigastric;
            if (tube == null || tube.Body == null || ClipApplier == null || port == null) yield break;
            Vector3 centre = TubeNow(tube, line, t, out Vector3 axis, 0.0012f, reach);
            Vector3 shaft = (centre - port.transform.position).normalized;
            Vector3 squeeze = Vector3.Cross(shaft, axis);
            if (squeeze.sqrMagnitude < 1e-6f) squeeze = Vector3.ProjectOnPlane(Anterior, axis);
            squeeze.Normalize();
            Scope(centre + Anterior * 0.003f, 0.05f);
            if (Clip != null) Clip.gameObject.SetActive(true);
            yield return Jaws(ClipApplier, 1f, 0.3f);
            // Slowly (4.0 s and 2.0 s; 1.0 s and 0.6 s before): the applier's shaft presses the lining by the hilum aside,
            // and at 1.0 s its need grew 5 mm a frame; the lining, given at up to 200 mm/s, was pushed onto the peritoneum
            // over Calot's triangle faster than the step cap (50 mm/s) lets the sheet go ahead of it, which lay 3.3 to
            // 7.1 mm behind it (runs j35v to j37v, step 12; suspected).
            yield return MoveTipOriented(ClipApplier, port, centre - shaft * 0.006f, squeeze, 4.0f);
            yield return MoveTipOriented(ClipApplier, port, centre + shaft * 0.002f, squeeze, 2.0f);
            // The clip goes on: a copy stays on the tube; the one on the applier is the next one (it reloads).
            Transform placed = null, barA = null, barB = null;
            if (Clip != null)
            {
                placed = Instantiate(Clip.gameObject, Clip.position, Clip.rotation).transform;
                placed.name = "Clip on " + tube.name + " " + (_clips.Count + 1);
                barA = placed.Find("Bar A");
                barB = placed.Find("Bar B");
                Clip.gameObject.SetActive(false);
            }
            Ligature clip = Ligature.TieClip(tube.Body, centre, axis, squeeze, 0.0012f, Mathf.Max(reach, tubeRadius * 3f), placed, barA, barB);
            clip.name = placed != null ? placed.name + " (tie)" : "Clip";
            _clips.Add(clip);
            float r0 = clip.StartRadius;
            yield return Tween(0.5f, s =>
            {
                clip.Radius = Mathf.Lerp(r0, 0.00015f, s);
                ClipApplier.Jaw = 1f - s;
            });
            Debug.Log("[Surgeo] Lap surgeon: clip on " + tube.name + " at " + (t * 100f).ToString("0") + " % (" + clip.Count + " particles, " + (r0 * 2000f).ToString("0.0") + " mm closed flat).");
            yield return Jaws(ClipApplier, 0.6f, 0.25f);
            yield return MoveTip(ClipApplier, port, centre - shaft * 0.015f, 2.0f);
            if (Clip != null) Clip.gameObject.SetActive(true);
        }

        /// <summary>Scissors through the epigastric port divide a tube at share t of its line (between its clips).</summary>
        IEnumerator Divide(LayeredTissueBody tube, Vector3[] line, float t, float half, Func<bool> through)
        {
            Trocar port = PortEpigastric;
            if (tube == null || Scissors == null || port == null) yield break;
            yield return InsertInto(Scissors, port, 0.05f, 2.0f);
            Vector3 cut = TubeNow(tube, line, t, out Vector3 axis, 0.0012f, 0.006f);
            Scope(cut + Anterior * 0.003f, 0.05f);
            yield return Jaws(Scissors, 1f, 0.3f);
            yield return MoveTip(Scissors, port, cut, 1.2f);
            yield return CutAcross(tube, Scissors, cut, axis, half, 18, through);
            yield return Jaws(Scissors, 0f, 0.3f);
            yield return Withdraw(Scissors, 1.6f);
        }

        /// <summary>
        /// The gall bladder and the stump of its duct (the duct's free piece after it is divided) in the bag: their
        /// particles are held packed inside the pouch (their rest shape about its centre, at 40 %) and go wherever the bag
        /// goes. Returns the number of particles bagged.
        /// </summary>
        int BagSpecimen()
        {
            if (Gallbladder == null || Gallbladder.Body == null || BagPouch == null) return 0;
            // In the bag it is squeezed together: its shape hold lets go.
            if (GallbladderSupport != null) GallbladderSupport.enabled = false;
            Vector3 centre = BagPoint(BagPouch, 0.03f);
            SoftBodyObject gb = Gallbladder.Body;
            var all = new List<int>(gb.State.ParticleCount);
            for (int i = 0; i < gb.State.ParticleCount; i++) all.Add(i);
            int n = Pack(gb, all, centre);
            if (Artery != null && Artery.Body != null && _arteryFree.Count > 0)
            {
                LetGoOfGallbladder(Artery);
                n += Pack(Artery.Body, _arteryFree, centre + BagPouch.up * 0.006f);
            }
            if (Pieces != null && Duct != null && Duct.Body != null)
            {
                LetGoOfGallbladder(Duct);
                List<int> ductFree = FreePieces(Duct);
                if (ductFree.Count > 0) n += Pack(Duct.Body, ductFree, centre + BagPouch.up * 0.012f);
            }
            // The peritoneum that came off with it goes in the bag too (and out with it).
            if (Calot != null && Calot.Body != null && Calot.Body.State != null && Calot.gameObject.activeInHierarchy)
            {
                LetGoOfGallbladder(Calot);
                var sheet = new List<int>(Calot.Body.State.ParticleCount);
                for (int i = 0; i < Calot.Body.State.ParticleCount; i++) sheet.Add(i);
                n += Pack(Calot.Body, sheet, centre + BagPouch.up * 0.018f);
                Leaving.Add(Calot.Body);
            }
            StartCoroutine(Firm(_ownerBag, PackFrom, PackTo, PackSeconds));
            return n;
        }

        // The bag's hold is taken up over PackSeconds, its compliance from PackFrom down to PackTo (m/N): added at once
        // at 1e-5, it pulled the gall bladder 40 % smaller into the pouch in a frame.
        const float PackFrom = 1e-2f, PackTo = 1e-5f, PackSeconds = 1.2f;

        /// <summary>The attachments of an owner on the specimen's bodies, their compliance taken from a to b (log) over the seconds given.</summary>
        IEnumerator Firm(int owner, float a, float b, float seconds)
        {
            var bodies = new List<SoftBodyObject>();
            foreach (LayeredTissueBody t in new[] { Gallbladder, Artery, Duct, Calot }) if (t != null && t.Body != null && t.Body.State != null) bodies.Add(t.Body);
            float la = Mathf.Log(a), lb = Mathf.Log(b);
            for (float t = 0f; ; t += Time.fixedDeltaTime)
            {
                float s = Mathf.Clamp01(t / Mathf.Max(0.01f, seconds));
                float c = Mathf.Exp(Mathf.Lerp(la, lb, s * s * (3f - 2f * s)));
                foreach (SoftBodyObject body in bodies)
                {
                    var items = body.State.Attachments.Items;
                    for (int i = 0; i < body.State.Attachments.Count; i++) if (items[i].Owner == owner) items[i].Compliance = c;
                }
                if (s >= 1f) yield break;
                yield return _wait;
            }
        }

        int Pack(SoftBodyObject body, IReadOnlyList<int> particles, Vector3 centre)
        {
            if (particles.Count == 0) return 0;
            Matrix4x4 m = body.SimToWorld;
            Vector3 c = Vector3.zero;
            foreach (int p in particles) c += m.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]));
            c /= particles.Count;
            foreach (int p in particles)
            {
                Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]));
                body.AddAttachment(p, centre + (rest - c) * 0.4f, PackFrom, 1f, _ownerBag, 0f);
            }
            AddHold(body, _ownerBag, BagPouch);
            return particles.Count;
        }
    }
}

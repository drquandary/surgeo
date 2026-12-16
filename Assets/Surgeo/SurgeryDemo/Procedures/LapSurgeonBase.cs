using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using InstrumentPath = Surgeo.Core.Tissue.InstrumentPath;
using InstrumentPathKind = Surgeo.Core.Tissue.InstrumentPathKind;
using InstrumentPathSettings = Surgeo.Core.Tissue.InstrumentPathSettings;

namespace Surgeo.Demo
{
    /// <summary>
    /// What every scripted laparoscopic operation shares: the ports (the camera port at the umbilicus and the working
    /// ports), the instruments on the tray, the way an instrument moves (a lever about its port, <see
    /// cref="LapInstrument.PlaceTip"/>), the holds of the graspers on soft tissue (attachment constraints that follow the
    /// jaws), the camera assistant (the scope follows the work through <see cref="LapDirector.AimScope"/>), the room
    /// camera, the steps and their pictures, and the opening and closing that are the same in every laparoscopy: skin
    /// incision at the umbilicus, Veress needle, insufflation, the camera port, the scope in and a survey, working ports
    /// placed under vision (the peritoneum tents and the trocar pops through); at the end the ports out under vision,
    /// the gas out and the skin closed. A subclass plays the operation itself (Run) and gives the step titles (Titles:
    /// index 0 is "ready", 1 to 4 the opening). P starts and pauses, Backspace resets.
    /// </summary>
    [DefaultExecutionOrder(100)]
    public abstract partial class LapSurgeonBase : MonoBehaviour, ISurgeoScriptedRun
    {
        public LapDirector Director;
        public DesktopViewController Room;
        [Tooltip("The scope's port (umbilical).")]
        public Trocar CameraPort;
        [Tooltip("The working ports, in the order they go in.")]
        public Trocar[] WorkingPorts = Array.Empty<Trocar>();
        [Tooltip("Every instrument on the tray (they go back to where they lay).")]
        public LapInstrument[] Tools = Array.Empty<LapInstrument>();
        public LapInstrument Scalpel, Veress;
        public Transform VeressStylet, GasTubing;
        public WallDent Dent;
        [Tooltip("Skin incision marks at the ports: the camera port first, then the working ports (shown when cut).")]
        public GameObject[] Incisions = Array.Empty<GameObject>();
        [Tooltip("Closed skin at the ports (shown at the end).")]
        public GameObject[] Closures = Array.Empty<GameObject>();
        [Tooltip("The port sites on the flat and on the gas filled abdomen (patient root space): the marks ride on the wall.")]
        public Vector3[] IncisionRest = Array.Empty<Vector3>(), IncisionDomed = Array.Empty<Vector3>();
        public ParticleSystem Smoke;
        [Tooltip("Points the scope looks at in the survey after it goes in (patient root space).")]
        public Vector3[] SurveyPoints = Array.Empty<Vector3>();

        [Header("Timing")]
        public float Speed = 1f;
        public bool DirectCamera = true;
        public float HoldCompliance = 1e-6f;
        [Tooltip("Gas pressure (mmHg) of the pneumoperitoneum.")]
        public float PressureMmHg = 12f;

        [Header("Instrument paths")]
        [Tooltip("Between the tray and a port an instrument keeps this far (m) above the highest port site: lifted straight up, across, straight down (it had swung its shaft through the patient).")]
        public float ClearAbove = 0.15f;
        [Tooltip("The old paths for comparison (-surgeo-lap-straight-paths): the tip straight to its goal inside, and a direct swing between the tray and the port.")]
        public bool StraightPaths;

        [Header("Cannulas")]
        [Tooltip("A working port's cannula goes in until this much of it (m) shows in the gas along its axis (Trocar.Deeper; off with -surgeo-lap-short-cannulas): at 4 cm past the pivot the subcostal cannulas ended in the wall and the instruments came out of the lining.")]
        public float CannulaShows = 0.018f;
        [Tooltip("The most a cannula goes in beyond its InsideLength (m): its valve head stays clear of the skin.")]
        public float CannulaMostDeeper = 0.03f;
        [Tooltip("How fast (m/s) a cannula slides to its depth as its axis turns with the instrument (at 20 and 60 mm/s the suprapubic grasper, drawn back to 58 mm past the pivot and turned round tissue, had its tip in the wall 18 to 19 mm past its cannula, l64, l72).")]
        public float CannulaSlide = 0.5f;
        public bool FitCannulas = true;

        [Header("Soft bodies against the static anatomy")]
        [Tooltip("The case's main soft bodies (StaticContactBodies: the gall bladder; the appendix and the ileum) collide with the static organs and the lining near them, one sided, as the blends leave them (-surgeo-lap-no-static-contact to leave it): the gall bladder had gone 9 mm into the liver and 7 to 12 mm behind the lining.")]
        public bool StaticContacts = true;
        [Tooltip("Where those soft bodies are held (their rest support, a fold's pinned root) moves with the static anatomy the blends move (BlendFollow; -surgeo-lap-no-blend-follow to leave it): held where they were built, the soft ileum sank 10 mm behind the lining and into the ascending colon as the table tilt slid the bowel past it.")]
        public bool FollowBlends = true;
        [Tooltip("A goal the shaft reaches only through a soft body is stopped 5 mm short of it (SoftClearGoal; -surgeo-lap-no-soft-goals to leave it): a working end (scissors, clips, sealer, hook, loop) may be up to 6 mm in the tissue it works on, nothing else in any.")]
        public bool SoftGoals = true;
        /// <summary>Moves inside that went round tissue, and moves with no clear way (their goal's shaft passes tissue), this run.</summary>
        public int MovesAround { get; private set; }
        public int MovesBlocked { get; private set; }
        /// <summary>Goals moved to one the shaft reaches through the gas (InstrumentPath.ClearGoal; "-surgeo-lap-clear-goals": on).</summary>
        public int GoalsShifted { get; private set; }
        public static readonly bool ClearGoals = SurgeoCommandLine.Has("-surgeo-lap-clear-goals");
        /// <summary>The organs that give way to the instruments (OrganGive), when the scene has them.</summary>
        public OrganGive Give { get; private set; }
        readonly InstrumentPathSettings _pathSettings = new InstrumentPathSettings();
        readonly List<Vec3> _way = new List<Vec3>(32);
        /// <summary>The agent's planning of the instruments' ways ("-surgeo-agent": on): <see cref="Surgeo.Core.Tissue.PivotPathPlanner"/> before the old plan.</summary>
        public static readonly bool AgentPlan = SurgeoCommandLine.Has("-surgeo-agent");
        /// <summary>The shaft's radius (m) the agent plans with ("-surgeo-agent-radius-mm", 2.5).</summary>
        public static readonly float AgentRadius = 0.001f * (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-agent-radius-mm"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float agentRadius) && agentRadius >= 0f ? agentRadius : 2.5f);
        readonly Surgeo.Core.Tissue.PivotPathPlanner _agentPath = new Surgeo.Core.Tissue.PivotPathPlanner { Settings = new Surgeo.Core.Tissue.PivotPlanSettings { AngleStep = 0.052f, DepthStep = 0.008f, Greed = 2.5f } };
        /// <summary>The agent's plans this run, their time in all and the longest (ms).</summary>
        public int AgentPlans { get; private set; }
        public double AgentMs { get; private set; }
        public double AgentWorstMs { get; private set; }

        /// <summary>Titles of the steps: 0 ready, 1 skin incision, 2 Veress and gas, 3 camera port, 4 scope and survey, then the case's.</summary>
        protected abstract string[] Titles { get; }
        /// <summary>The step recogniser (its pressure, specimen and closure are set here).</summary>
        protected abstract LapProcedure Recogniser { get; }
        /// <summary>The operation itself, after the opening and before the closing.</summary>
        protected abstract IEnumerator Run();
        /// <summary>Puts the case's own things back (loops, clips, bags).</summary>
        protected virtual void ResetCase() { }

        public string Phase { get; private set; } = "Ready";
        public int PhaseIndex { get; private set; }
        public bool Paused { get; private set; }
        public bool ScriptedRunActive => _running;
        public bool ScriptedRunFinished { get; protected set; }
        public string StatusLine => "step " + PhaseIndex + " " + Phase + (Recogniser != null ? "; " + Recogniser.Status() : "");
        public event Action<string> Milestone;

        /// <summary>A grasp: Particles, the old body's particles it took when the jaws hold the world's particles (no attachments then).</summary>
        protected struct Hold { public SoftBodyObject Body; public int Owner; public Transform Point; public Vector3 Last; public int[] Particles; }

        protected readonly List<Hold> _holds = new List<Hold>();
        protected readonly List<int> _scratch = new List<int>(256);
        protected readonly Dictionary<Transform, Pose> _rest = new Dictionary<Transform, Pose>();
        protected readonly WaitForFixedUpdate _wait = new WaitForFixedUpdate();
        Coroutine _run;
        protected bool _running;

        // The camera assistant: where the scope looks and from how far, followed smoothly.
        protected bool _scopeOn;
        protected Vector3 _aim, _aimGoal;
        protected float _dist = 0.08f, _distGoal = 0.08f;

        protected const int DentVeress = 100;
        protected static int DentOf(int port) => 1 + port; // 0 camera port, 1.. working ports

        protected virtual void Awake()
        {
            foreach (LapInstrument i in Tools) if (i != null) _rest[i.transform] = new Pose(i.transform.position, i.transform.rotation);
        }

        protected virtual void Start()
        {
            if (SurgeoCommandLine.Has("-surgeo-no-director")) DirectCamera = false;
            if (SurgeoCommandLine.Has("-surgeo-lap-straight-paths")) { StraightPaths = true; Debug.Log("[Surgeo] Lap surgeon: the old straight instrument paths (-surgeo-lap-straight-paths)."); }
            if (SurgeoCommandLine.Has("-surgeo-lap-short-cannulas") || StraightPaths) { FitCannulas = false; Debug.Log("[Surgeo] Lap surgeon: the cannulas keep their length past the pivot (-surgeo-lap-short-cannulas)."); }
            if (SurgeoCommandLine.Has("-surgeo-lap-no-soft-goals") || StraightPaths) { SoftGoals = false; Debug.Log("[Surgeo] Lap surgeon: goals behind soft tissue are kept (-surgeo-lap-no-soft-goals)."); }
            if (SurgeoCommandLine.Has("-surgeo-lap-no-blend-follow") || StraightPaths) { FollowBlends = false; Debug.Log("[Surgeo] Lap surgeon: the soft bodies are held where they were built (-surgeo-lap-no-blend-follow)."); }
            if (SurgeoCommandLine.Has("-surgeo-lap-no-embed") || StraightPaths) { EmbedJoined = false; Debug.Log("[Surgeo] Lap surgeon: the joined particles are left to the rest support (-surgeo-lap-no-embed)."); }
            if (SurgeoCommandLine.Has("-surgeo-lap-no-guard") || StraightPaths) { GuardMoves = false; Debug.Log("[Surgeo] Lap surgeon: only a move's goal is kept out of the soft bodies (-surgeo-lap-no-guard)."); }
            if (SurgeoCommandLine.Has("-surgeo-lap-no-static-contact") || StraightPaths) { StaticContacts = false; Debug.Log("[Surgeo] Lap surgeon: the soft bodies do not collide with the static anatomy (-surgeo-lap-no-static-contact)."); }
            PlanAutoAddCollect();      // -surgeo-world-auto-add: the plan's tool points, before the static skins and the world choose their organs
            Give = FindAnyObjectByType<OrganGive>();
            HookAudit();
            if (FieldLast) Debug.Log("[Surgeo] Lap surgeon: field last word on: at the end of every step, before the step caps, the field bodies are pushed out of both static fields again (-surgeo-lap-no-field-last: off).");
            if (Give != null)
            {
                if (SurgeoCommandLine.Has("-surgeo-lap-no-give") || StraightPaths) { Give.enabled = false; Debug.Log("[Surgeo] Lap surgeon: the organs do not give way to the instruments."); }
                else
                {
                    foreach (LapInstrument i in Tools) if (i != null && !Give.Tools.Contains(i)) Give.Tools.Add(i);
                    foreach (Trocar t in AllPorts()) if (t != null && !Give.Ports.Contains(t)) Give.Ports.Add(t);
                }
                if (Give.enabled && SurgeoCommandLine.Has("-surgeo-lap-no-lining-give")) { Give.GiveLining = false; Debug.Log("[Surgeo] Lap surgeon: the lining does not give way to the instruments."); }
                if (SurgeoCommandLine.Has("-surgeo-lap-give-rt-static")) { Give.DynamicRayTracing = false; Debug.Log("[Surgeo] Lap surgeon: pushed meshes keep their ray tracing mode (ray tracing sees them as built)."); }
            }
            // The soft bodies (the gall bladder, the ducts, the bowel with the appendix) are pushed off the shafts: a
            // capsule round each shaft, short of its working end. Without, the shafts went through them.
            if (SurgeoCommandLine.Has("-surgeo-lap-no-shaft-colliders") || StraightPaths) Debug.Log("[Surgeo] Lap surgeon: the shafts have no colliders (the soft bodies do not keep off them).");
            else
            {
                int n = 0;
                foreach (LapInstrument i in Tools)
                {
                    if (i == null || i.Tip == null || i.Tool == LapTool.VeressNeedle || i.Tool == LapTool.Scalpel || i.Tool == LapTool.Scope) continue;
                    // Up to where the working end starts (its round end reaches a little over the jaws' roots, the hook wire's
                    // base): the 3 to 4 mm left bare there had let the hook's shaft 2 mm into the cystic duct. 1.5 mm over the
                    // shaft: a drawn triangle between two particles held off the shaft sags towards it.
                    i.AddShaftCollider(0.1f, 0f, 0.0015f);
                    n++;
                }
                // The cannulas too (a cannula 18 mm into the gas pushed into the gall bladder as the pouch came by).
                foreach (Trocar t in AllPorts()) if (t != null) t.AddCannulaCollider();
                Debug.Log("[Surgeo] Lap surgeon: " + n + " shafts and the cannulas the soft bodies keep off.");
            }
            SolidStart();      // -surgeo-lap-tool-solid 1: the tools are solid to each other and to the static organs (LapSurgeonBase.Solid.cs)
            ActGuardStart();      // -surgeo-lap-act-guard 1: acts only at the structure, burning tools not into other particle tissue (LapSurgeonBase.ActGuard.cs)
            PressStart();      // -surgeo-lap-press-mm N: the tools may press free world tissue (LapSurgeonBase.Press.cs)
            ShaftGuardStart();      // -surgeo-lap-shaft-guard 1: the whole tool (shaft and working end) kept out of the organs; work only where the jaws went (LapSurgeonBase.ShaftGuard.cs)
            if (StaticContacts)
            {
                foreach (SoftBodyObject b in StaticContactBodies())
                {
                    if (b == null || _staticContacts.ContainsKey(b)) continue;
                    SoftBodySurfaceContact c = b.GetComponent<SoftBodySurfaceContact>();
                    if (c == null) c = b.gameObject.AddComponent<SoftBodySurfaceContact>();
                    c.StaticThickness = 0.002f;
                    c.StaticBackReach = 0.008f;
                    TuneStaticContact(b, c);
                    // Experiments (logged): -surgeo-lap-static-back-reach M, -surgeo-lap-static-thickness M.
                    if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-static-back-reach"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float br)) { c.StaticBackReach = br; Debug.Log("[Surgeo] Lap surgeon: static contact back reach " + br + " m for " + b.name + "."); }
                    if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-static-cluster"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float cl)) { c.StaticCluster = cl; Debug.Log("[Surgeo] Lap surgeon: static contact cluster " + cl + " m for " + b.name + "."); }
                    if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-static-thickness"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float th)) { c.StaticThickness = th; Debug.Log("[Surgeo] Lap surgeon: static contact thickness " + th + " m for " + b.name + "."); }
                    // 3 mm round the particles (and their step's travel): 6 mm gathered 5,200 triangles round the gall
                    // bladder, more than the cap, and the cap leaves out the farthest from its centre, its ends (c34).
                    c.Reach = 0.003f;
                    // 1.5 mm (4 mm let the mesoappendix sag 4 mm into the ascending colon before anything moved it, l33).
                    c.ActiveDistance = 0.0015f;
                    // Held at their place (EmbedJoined), the joined particles stay out of the contact altogether: let in
                    // once they moved 1.5 mm, a mesoappendix root particle was pushed out of the colon's back, 10 mm behind
                    // the lining (l48).
                    if (EmbedJoined) c.ActiveDistance = 1f;
                    c.Friction = 0.3f;
                    // 10,000 (the lifted liver round the gall bladder came to 6,500 near it, and the farthest, at its ends,
                    // were left out, c49).
                    c.MaxTriangles = 10000;
                    c.LogStatic = false;
                    _staticContacts[b] = c;
                    if (FollowBlends && Director != null)
                    {
                        var owners = new List<int>();
                        SoftBodyRestSupport rest = b.GetComponent<SoftBodyRestSupport>();
                        if (rest != null) owners.Add(rest.Owner);
                        foreach (SheetAnchors a in FindObjectsByType<SheetAnchors>(FindObjectsSortMode.None))
                            if (a != null && a.Sheet == b) owners.Add(a.PinOwner);
                        // A body in a bed (the gall bladder on the liver) goes with the bed's own lift; moved with the
                        // bowel the table tilt slid near it, it went 13 mm behind the lining (c31).
                        foreach (TissueBed bed in FindObjectsByType<TissueBed>(FindObjectsSortMode.None))
                            if (bed != null && (bed.Body == b || (bed.Layered != null && bed.Layered.Body == b))) owners.Clear();
                        if (owners.Count > 0)
                        {
                            var blends = new List<MeshBlend>();
                            if (Director.Insufflation != null) blends.Add(Director.Insufflation);
                            if (Director.TableTilt != null) blends.Add(Director.TableTilt);
                            foreach (MeshBlend m in Director.Moves) if (m != null) blends.Add(m);
                            BlendFollow follow = b.GetComponent<BlendFollow>() ?? b.gameObject.AddComponent<BlendFollow>();
                            follow.Body = b;
                            // Only with the organs it goes on into as built (found with its joined particles): with every
                            // organ it touched, the ileocaecal junction went with the bowel the tilt slid and 20 mm behind
                            // the lining (l36).
                            follow.Ready = false;
                            // Not the lining (the gas lifts it with the wall: the ileocaecal junction went 21 mm behind it,
                            // l35) and not the vessels.
                            if (Director.Clearance != null && Director.Clearance.Static.Count > 0) follow.Exclude.Add(Director.Clearance.Static[0]);
                            follow.Owners = owners;
                            follow.Blends = blends.ToArray();
                        }
                    }
                }
                Debug.Log("[Surgeo] Lap surgeon: " + _staticContacts.Count + " soft bodies collide with the static organs and the lining near them.");
            }
            if (SurgeoCommandLine.Has("-surgeo-lap-no-bed-surface") || StraightPaths) { BedOnSurface = false; Debug.Log("[Surgeo] Lap surgeon: a bed keeps its rest places and lift (-surgeo-lap-no-bed-surface)."); }
            if (BedOnSurface) BedSurfaces();
            // The static boundary that put particles back out of the static anatomy after the step is gone: the solver's
            // field jobs, hold target projection and strain limit keep the bodies out (design general-collision-design).
            if (!StraightPaths)
            {
                // A way over a soft body counts 5 mm more, not 1 m (round the hilum the free ways needed 15 to 18 mm
                // more than the shafts could be given, c67); what a push carries a surface over the field jobs put back.
                if (Give != null) Give.TissuePenalty = 0.005f;
            }
            ResetScene();
        }

        protected virtual void Update()
        {
            if (SurgeoInput.KeyDown(SurgeoKey.P))
            {
                if (!_running) BeginScriptedRun();
                else Paused = !Paused;
            }
            if (SurgeoInput.KeyDown(SurgeoKey.Backspace)) ResetScene();
            foreach (LapInstrument i in Tools) if (i != null) i.Holding = Holding(i) || (DissectWorld.TipPushMode >= 2 && WorldHolding(i));      // a tool holding world tissue has no tip capsule (-surgeo-lap-tip-colliders 2)
        }

        protected virtual void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                long c0 = FrameCost.Begin();
                FitCannulaDepths(Time.deltaTime);
                FrameCost.End("Lap surgeon: cannula depths", c0);
                c0 = FrameCost.Begin();
                RefreshStaticContacts();
                FrameCost.End("Lap surgeon: static contacts", c0);
                c0 = FrameCost.Begin();
                if (FieldOn) CountField();
                FrameCost.End("Lap surgeon: field counts", c0);
                // The port marks ride on the wall as it rises and falls.
                float w = Director != null && Director.Insufflation != null ? Director.Insufflation.Weight : 0f;
                for (int i = 0; i < Mathf.Min(IncisionRest.Length, IncisionDomed.Length); i++)
                {
                    Vector3 p = W(Vector3.Lerp(IncisionRest[i], IncisionDomed[i], w));
                    if (i < Incisions.Length && Incisions[i] != null) Incisions[i].transform.position = p;
                    if (i < Closures.Length && Closures[i] != null) Closures[i].transform.position = p;
                }
                if (!_scopeOn || Director == null || CameraPort == null) return;
                float k = 1f - Mathf.Exp(-Time.deltaTime * 2.2f * Mathf.Max(0.2f, Speed));
                PlanFollowTip();
                WorldToolCensus();
                AimJawsFollow();      // -surgeo-lap-aim-jaws 1: the aim on the closing jaws (off: returns at once)
                _aim = Vector3.Lerp(_aim, _aimGoal, k);
                _dist = Mathf.Lerp(_dist, _distGoal, k);
                Director.AimScope(CameraPort.transform.position, _aim, _dist);
                if (Director.Scope != null) CameraPort.AlignWith(Director.Scope.forward);
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapSurgeonBase LateUpdate", fcStart); }
        }

        // ------------------------------------------------------------------ control

        public void BeginScriptedRun()
        {
            ResetScene();
            if (Room != null) Room.ReleaseToScript();
            ScriptedRunFinished = false;
            _run = StartCoroutine(Timed(Play()));
        }

        /// <summary>Runs a script coroutine with its nested IEnumerators inline (as Unity would) and times each resume
        /// as "Surgeon script" (frame cost: the script runs between Update and LateUpdate).</summary>
        static IEnumerator Timed(IEnumerator root)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                long cost = FrameCost.Begin();
                bool yielded = false;
                object current = null;
                while (stack.Count > 0)
                {
                    IEnumerator top = stack.Peek();
                    bool more;
                    try { more = top.MoveNext(); }
                    catch (Exception e)
                    {
                        // w23: a NullReferenceException killed this coroutine silently; the operation never ran, the player never
                        // quit and the runner waited out its 90 minutes. Say so on one line (the runner stops on it) and quit.
                        string at = (e.StackTrace ?? "").Split('\n')[0].Trim();
                        FrameCost.End("Surgeon script", cost);
                        Debug.LogException(e); // the whole stack stays in the log, in the editor too
                        SurgeoPlayerAutomation.FailFast("[Surgeo] Plan: run died: " + e.GetType().Name + ": " + e.Message + " at " + at);
                        yield break;
                    }
                    if (!more) { stack.Pop(); continue; }
                    if (top.Current is IEnumerator nested) { stack.Push(nested); continue; }
                    current = top.Current;
                    yielded = true;
                    break;
                }
                FrameCost.End("Surgeon script", cost);
                if (yielded) yield return current;
            }
        }

        IEnumerator Play()
        {
            _running = true;
            while (LapPerfProbe.Holding) yield return null;   // -surgeo-perf-probe holds the surgeon at rest while it measures
            yield return RunOrFuzz();
            if ((DissectWorld.ReadbackWait || DissectWorld.StateLinesOn) && DissectWorld.Instance != null) DissectWorld.Instance.ChecksumLine(_checksumStep + 1000);      // the end of the run's checksum (1000 past the last step's count)
            ScriptedRunFinished = true;
            _running = false;
        }

        public void ResetScene()
        {
            if (_run != null) StopCoroutine(_run);
            _run = null;
            _running = false;
            Paused = false;
            if (Director != null) Director.ClearForcedLens();      // a clip view stopped half way must not leave the scope held
            ReleaseAll();
            foreach (var kv in _rest) kv.Key.SetPositionAndRotation(kv.Value.position, kv.Value.rotation);
            foreach (LapInstrument i in Tools) if (i != null) { i.Jaw = 0f; i.Active = false; i.Engaged = false; i.Port = null; }
            foreach (Trocar t in AllPorts())
                if (t != null) { t.Insertion = 0f; t.ObturatorOut = 0f; t.Deeper = 0f; t.gameObject.SetActive(false); }
            foreach (GameObject g in Incisions) if (g != null) g.SetActive(false);
            foreach (GameObject g in Closures) if (g != null) g.SetActive(false);
            if (Dent != null) Dent.ClearAll();
            if (Director != null)
            {
                if (Director.Insufflation != null) Director.Insufflation.SetWeight(0f);
                if (Director.TableTilt != null) Director.TableTilt.SetWeight(0f);
                foreach (MeshBlend m in Director.Moves) if (m != null) m.SetWeight(0f);
                if (Director.Endoscope != null) Director.Endoscope.ExitScope();
                Director.ParkScope();
            }
            if (GasTubing != null) GasTubing.gameObject.SetActive(false);
            if (Smoke != null) Smoke.Stop();
            _scopeOn = false;
            MovesAround = 0;
            MovesBlocked = 0;
            if (Give != null) Give.ReleaseAll();
            foreach (var kv in _fullScale) if (kv.Key != null) kv.Key.localScale = kv.Value;
            Leaving.Clear();
            LeavingHolds.Clear();
            ResetCase();
            if (Recogniser != null) Recogniser.Restart();
            Phase = Titles[0];
            PhaseIndex = 0;
        }

        /// <summary>
        /// Every placed working port's cannula goes in until CannulaShows of it lies past where its axis leaves the wall
        /// (its first point in the gas, on a surface or in an organ; from the clearance field), at most CannulaMostDeeper
        /// beyond its InsideLength and never less; it slides there at CannulaSlide as the axis turns with the instrument.
        /// A port going in or out keeps its depth.
        /// </summary>
        void FitCannulaDepths(float dt)
        {
            if (!FitCannulas) return;
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            if (clear == null) return;
            bool known = false, asked = false;
            foreach (Trocar t in WorkingPorts)
            {
                if (t == null || !t.gameObject.activeInHierarchy || t.Insertion < 0.999f) continue;
                // The field is asked for only once a port is in (asking makes it).
                if (!asked) { asked = true; known = clear.GasKnown; }
                if (!known) return;
                float end = WallEnd(clear, t.transform.position, t.transform.forward);
                float goal = Mathf.Clamp(end + CannulaShows - t.InsideLength, 0f, CannulaMostDeeper);
                t.Deeper = Mathf.MoveTowards(t.Deeper, goal, CannulaSlide * Mathf.Max(0f, dt));
                t.Apply();
            }
        }

        /// <summary>The soft bodies that collide with the static anatomy near them (the case's: the gall bladder; the appendix and the ileum).</summary>
        protected virtual IEnumerable<SoftBodyObject> StaticContactBodies() { yield break; }

        /// <summary>
        /// True for a soft body that goes on into a static organ (the soft ileum into the bowel next to it, the appendix
        /// into the caecum): its particles inside an organ as built are held back from the static contact until they
        /// move. False (all its particles meet the static anatomy always) for one that only lies against organs (the
        /// gall bladder: held back where it overlapped the liver as built, it went 12 mm into it, c35).
        /// </summary>
        protected virtual bool JoinedToStatic(SoftBodyObject body) => false;

        /// <summary>
        /// True for a body that only lies against organs but whose few particles still inside one as built (where the
        /// organs crowd it) are left out of the static contact (not embedded; the static boundary keeps them from going
        /// deeper than as built). Pushed out by the contact while its bed held them, one such particle sat 11.7 mm off
        /// both its holds and the wall around it turned inside out (census p1i, 2026-10-14).
        /// </summary>
        protected virtual bool ExemptInsideAsBuilt(SoftBodyObject body) => false;

        /// <summary>Per body changes to its static contact (after the defaults, before the experiment flags).</summary>
        protected virtual void TuneStaticContact(SoftBodyObject body, SoftBodySurfaceContact contact) { }

        readonly Dictionary<SoftBodyObject, SoftBodySurfaceContact> _staticContacts = new Dictionary<SoftBodyObject, SoftBodySurfaceContact>();
        readonly Dictionary<MeshFilter, (bool oneSided, bool flip, float reach, bool exposed)> _sideOf = new Dictionary<MeshFilter, (bool, bool, float, bool)>();
        int _contactVersion = int.MinValue;

        /// <summary>
        /// The static triangles the soft bodies collide with are made again whenever the blends (the gas, the table tilt,
        /// the organ moves) moved the meshes by 2.5 % of their way, the organ give pushed a drawn organ or the lining (at
        /// most 10 times a second), or the body moved 3 cm: the triangles within 5 cm of the body of the organs (not
        /// buried in others) and the lining, as drawn, one sided where the organ's closed mesh or the gas tells its front.
        /// </summary>
        /// <summary>
        /// The static anatomy as a distance field the soft bodies are kept out of inside the solver, in every substep
        /// (-surgeo-lap-field; the static boundary's look after each step cost about 330 ms a frame, run p1).
        /// </summary>
        [System.NonSerialized] public bool FieldOn = true;
        /// <summary>The static fields alone keep the bodies out of the static anatomy: no static triangles in the contacts (-surgeo-lap-field-only; their gather cost 10 to 13 ms a frame, p18).</summary>
        [System.NonSerialized] public bool FieldOnly = !SurgeoCommandLine.Has("-surgeo-lap-static-triangles");
        StaticDistanceField _field;
        // The lining's field apart from the organs': in one field the nearest triangle sets the sign, and behind the lining
        // the organs packed there were nearer (the cystic artery stayed 9.5 mm behind the lining, field moves 28 in step 8, p15).
        StaticDistanceField _liningField;
        Bounds _fieldBox;
        readonly List<Vector3> _fieldCorners = new List<Vector3>(1 << 16), _fieldFronts = new List<Vector3>(1 << 14);
        readonly List<Vector3> _liningCorners = new List<Vector3>(1 << 14), _liningFronts = new List<Vector3>(1 << 12);
        // Each corner's vertex, numbered over the meshes of its field (for the normals at edges and corners), and how many.
        readonly List<int> _fieldIds = new List<int>(1 << 16), _liningIds = new List<int>(1 << 14);
        int _fieldVertices, _liningVertices;
        readonly List<Vector3> _fieldVerts = new List<Vector3>(1 << 16);

        /// <summary>A static mesh's triangles in the field: their corners (vertex indices, three a triangle) and the side the gas is on.</summary>
        sealed class FieldMesh
        {
            public MeshFilter Filter;
            public int VertexCount;
            public bool Lining;
            public int Offset;
            public readonly List<int> Corners = new List<int>();
            public readonly List<int> Tri = new List<int>();
            public readonly List<sbyte> Sides = new List<sbyte>();
            /// <summary>With FieldAhead: the triangles in the field's box (null: all), chosen when the box is chosen.</summary>
            public bool[] InBox;
            /// <summary>With FieldAhead: the selection for the box being gathered (StepPending), swapped for InBox when done.</summary>
            public bool[] InBoxNext;
        }

        readonly List<FieldMesh> _fieldMeshes = new List<FieldMesh>();
        // The bodies bound to the field: every soft body drawn (as the static boundary looks at), found again every 60
        // frames (bound to the gall bladder alone, its contact's body, the cystic artery went 9.5 mm behind the lining, p14).
        readonly List<SoftBodyObject> _fieldBodies = new List<SoftBodyObject>();
        int _fieldBodiesFrame = -1000;
        int _fieldBlend = int.MinValue, _fieldFrame = -1000, _fieldBuilds;
        double _fieldGatherMs;

        /// <summary>
        /// Builds the field round the bodies (6 cm more) when they are not inside the one there is (waiting for it), builds it
        /// again in the background when the blends moved the anatomy (at most every 10 frames; the triangles and their sides
        /// as first found, at the corners' places now), and binds the bodies to it.
        /// </summary>
        /// <summary>"-surgeo-lap-field-cavity": the static field's box is the whole cavity from its first build (see RefreshField).</summary>
        static readonly bool FieldWholeCavity = SurgeoCommandLine.Has("-surgeo-lap-field-cavity");
        /// <summary>
        /// "-surgeo-lap-field-ahead": after the first field, the static triangles of the whole cavity and their sides are
        /// found a little each frame (GatherMaster, MasterBudgetMs); once found, a field for a new box round the bodies is
        /// gathered from them a little each frame (StepPending, PendingBudgetMs) when the bodies come within FieldAheadReach
        /// of the box's edge, and built in the background; a box the bodies left takes its triangles from them too. Until
        /// then the field is made as without the flag (gathering the cavity's triangles at the first build, with each box
        /// reselected from them at the blend rebuilds, put the gall bladder 0.5 mm deeper into segment V from step 8, and
        /// over 3 mm in steps 9 to 14, p81; cause not found).
        /// </summary>
        static readonly bool FieldAhead = !SurgeoCommandLine.Has("-surgeo-lap-no-field-ahead");
        /// <summary>
        /// With FieldAhead: the first fields too from the whole cavity's triangles (found from when the gas is known, before
        /// the scope is in, PendingBudgetMs a frame), gathered in slices and built in the background; till then the bodies have
        /// none, as before the scope was in. Built waiting, the first took 0.9 s in one frame at step 4 (p89, p90).
        /// </summary>
        /// <summary>The fields' triangles gathered (and the lining's moved ones found) by Burst jobs, not C# loops (TriangleGather).</summary>
        static readonly bool BurstGather = !SurgeoCommandLine.Has("-surgeo-lap-managed-gather");
        readonly TriangleGather _gather = new TriangleGather();
        /// <summary>
        /// Test runs: the fields built in the background are swapped in a fixed number of frames after they began (the organs'
        /// 120, the lining's 15) and the whole cavity's triangles are found a fixed number a frame, not by the clock, so the
        /// frame each field is used from is the same run to run. With field ahead it takes BurstGather (the pending box's
        /// gather is otherwise sliced by the clock). Runs with the same build and flags gave two counts for the gall bladder
        /// in segment V (static organ over 3 mm 0, or 5, 101 to 105, 18, 227 to 229, 282, 90 to 92 in steps 9 to 14): one
        /// penetration either side of the 3 mm gate, the drawn gall bladder at most 2.5 to 2.9 mm in segment V in steps 8 to
        /// 14 or 2.8 to 3.6 mm (p89 to p97).
        /// </summary>
        static readonly bool FieldDeterministic = SurgeoCommandLine.Has("-surgeo-lap-field-deterministic");
        static readonly string TraceSpec = SurgeoCommandLine.RawValue("-surgeo-lap-particle-trace");
        static readonly string TraceBody = TraceSpec != null && TraceSpec.LastIndexOf(':') > 0 ? TraceSpec.Substring(0, TraceSpec.LastIndexOf(':')).Replace('_', ' ') : null; // '_' for a space
        static readonly int TraceParticle = TraceBody != null && int.TryParse(TraceSpec.Substring(TraceSpec.LastIndexOf(':') + 1), out int tp) ? tp : -1;
        static readonly bool FieldFirstAhead = SurgeoCommandLine.Has("-surgeo-lap-field-first-ahead");
        /// <summary>A last push out of both static fields at the end of every step, in the solver before the step caps (SoftBodyObject.LastWordInStep; -surgeo-lap-no-field-last: off).</summary>
        static readonly bool FieldLast = !SurgeoCommandLine.Has("-surgeo-lap-no-field-last");
        /// <summary>"-surgeo-lap-field-workers N": the organs' field builds in the background on at most N job workers (0: all).</summary>
        static readonly int FieldWorkers = int.TryParse(SurgeoCommandLine.RawValue("-surgeo-lap-field-workers"), out int fw) ? Mathf.Max(0, fw) : 3;
        const float FieldAheadReach = 0.04f;
        const double MasterBudgetMs = 1.0, PendingBudgetMs = 3.0, LeftBudgetMs = 12.0;
        // How much further a new box reaches on each side the bodies came near (or left): in step 15 (the gall bladder
        // drawn out in its bag) the bodies outran the fields gathered ahead, and 5 boxes were made waiting, each 3 to 7 cm
        // wider than the last (p82).
        const float FieldAheadGrow = 0.10f;
        // True when _fieldMeshes are the whole cavity's (_master): each box chosen is then selected from them by InBox.
        bool _fieldWhole;
        int _fieldAheadBuilds, _fieldLeftBuilds;
        // The whole cavity's triangles, found a little each frame: the next static mesh (-1: not begun), the triangle in it.
        readonly List<FieldMesh> _master = new List<FieldMesh>();
        readonly List<Vector3> _masterVerts = new List<Vector3>(1 << 16);
        int _masterK = -1, _masterJ, _masterField, _masterLining, _masterFrames, _masterByWinding, _masterNoGas;
        FieldMesh _masterMesh;
        int[] _masterTris;
        Matrix4x4 _masterToWorld;
        float _masterWind;
        Bounds _masterBox;
        Vector3 _masterMiddle;
        bool _masterReady;
        double _masterMs;
        // A new box's triangles from _master, gathered a little each frame: the next mesh and triangle, and the lists.
        bool _pendingOn, _pendingLeft;
        Bounds _pendingBox;
        int _pendingMesh, _pendingTri, _pendingBlend, _pendingFrames;
        double _pendingMs;
        Matrix4x4 _pendingToWorld;
        readonly List<Vector3> _pendingVerts = new List<Vector3>(1 << 16);
        readonly List<Vector3> _pFieldCorners = new List<Vector3>(1 << 16), _pFieldFronts = new List<Vector3>(1 << 14), _pLiningCorners = new List<Vector3>(1 << 14), _pLiningFronts = new List<Vector3>(1 << 12);
        readonly List<int> _pFieldIds = new List<int>(1 << 16), _pLiningIds = new List<int>(1 << 14), _pLiningTri = new List<int>(1 << 12);
        Bounds _cavityBox;

        void RefreshField(ScopeClearance clear)
        {
            if (Time.frameCount - _fieldBodiesFrame >= 60)
            {
                _fieldBodiesFrame = Time.frameCount;
                _fieldBodies.Clear();
                foreach (SoftBodyObject s in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
                    if (s.GetComponent<MeshFilter>() != null && s.GetComponent<Renderer>() != null) _fieldBodies.Add(s);
            }
            bool any = false;
            Bounds bodies = default;
            foreach (SoftBodyObject s in _fieldBodies)
            {
                if (s == null || s.State == null || !s.isActiveAndEnabled || Leaving.Contains(s)) continue;
                if (!any) { bodies = s.WorldBounds; any = true; } else bodies.Encapsulate(s.WorldBounds);
            }
            if (!any) return;
            if (FieldBaked && RefreshBaked(clear, bodies)) return;
            // Only the part in the cavity (the lining's bounds and 2 cm): the gall bladder drawn out in its bag grew the bodies'
            // bounds past the wall, and the field was made again 11 times in step 15, each 1.1 to 1.3 s on the main thread
            // (and 0.4 s for its triangles), run p56.
            foreach (FieldMesh fm in _fieldMeshes)
            {
                if (!fm.Lining || fm.Filter == null) continue;
                Renderer lr = fm.Filter.GetComponent<Renderer>();
                if (lr == null) break;
                Bounds cavity = lr.bounds;
                cavity.Expand(2f * 0.02f);
                Vector3 lo = Vector3.Max(bodies.min, cavity.min), hi = Vector3.Min(bodies.max, cavity.max);
                if (lo.x > hi.x || lo.y > hi.y || lo.z > hi.z) return;
                bodies.SetMinMax(lo, hi);
                _cavityBox = cavity;
                break;
            }
            if (_field != null) _field.Finish(false);
            if (_liningField != null) _liningField.Finish(false);
            if (FieldFirstAhead && FieldAhead && (_field == null || !_field.Ready))
            {
                _field ??= new StaticDistanceField { BackgroundWorkers = FieldWorkers, FinishFrames = FieldDeterministic ? 120 : 0 };
                _liningField ??= new StaticDistanceField { Band = Mathf.Max(0.008f, LiningBackReach) + 0.002f, CarryInside = false, FinishFrames = FieldDeterministic ? 15 : 0 };
                if (!_masterReady) GatherMaster(clear, PendingBudgetMs);
                else if (!_pendingOn && !_field.Busy && !_liningField.Busy)
                {
                    Bounds first = bodies;
                    first.Expand(2f * 0.06f);
                    StartPending(first, BlendVersion());
                    _pendingLeft = true;
                }
                if (_pendingOn) StepPending();
                BindFields();
                return;
            }
            // A field built ahead for a new box is in use once done: its box is the one the bodies are checked against.
            if (FieldAhead && _field != null && _field.Ready && !_field.Busy) _fieldBox = _field.Box;
            int blend = BlendVersion();
            bool outside = _field == null || !_field.Ready || !_fieldBox.Contains(bodies.min) || !_fieldBox.Contains(bodies.max);
            // With FieldAhead and the cavity's triangles found, a box the bodies left is built in the background too, the old
            // fields kept till it is done (in step 15 two boxes were still made waiting, 0.9 s each, p84).
            bool background = outside && FieldAhead && _masterReady && _field != null && _field.Ready && _liningField != null && _liningField.Ready;
            if (background)
            {
                // Gathered in slices of LeftBudgetMs (all at once it took 0.16 to 0.21 s, p85), from the box the bodies left
                // (a gather already begun goes on, faster).
                if (!_pendingOn && !BuildingRound(bodies)) StartPending(AheadBox(bodies, _fieldBox), blend);
                if (_pendingOn) _pendingLeft = true;
            }
            else if (outside)
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                Bounds box = bodies;
                box.Expand(2f * 0.06f);
                // With FieldWholeCavity the box is the cavity's (the lining's bounds and 2 cm, the most the bodies are given)
                // and 6 cm: the bodies never leave it, so it is never made again, waiting, as they move (6 times in the run,
                // 0.35 to 0.68 s each and 0.36 to 0.44 s for the triangles, five of them in step 15, p76).
                if (FieldWholeCavity)
                {
                    // Before the first build the lining is the clearance's first static mesh (the field's meshes are found by it).
                    Renderer lr = clear.Static.Count > 0 && clear.Static[0] != null ? clear.Static[0].GetComponent<Renderer>() : null;
                    Bounds cav = _cavityBox.size.sqrMagnitude > 0f ? _cavityBox : lr != null ? lr.bounds : default;
                    if (_cavityBox.size.sqrMagnitude <= 0f && lr != null) cav.Expand(2f * 0.02f);
                    if (cav.size.sqrMagnitude > 0f) { box = cav; box.Expand(2f * 0.06f); box.Encapsulate(bodies); }
                }
                int byWinding = 0, liningNoGas = 0;
                // With FieldAhead and the whole cavity's triangles found: this box's from them (no search for the gas sides).
                _pendingOn = false;
                bool fromMaster = false;
                if (FieldAhead && _masterReady)
                {
                    box = AheadBox(bodies, _fieldBox);
                    UseMaster();
                    fromMaster = FieldTrianglesNow(false, box);
                    if (!fromMaster) RestartMaster();
                }
                if (!fromMaster) { (byWinding, liningNoGas) = FieldTriangles(clear, box, bodies.center); _fieldWhole = false; }
                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                _field ??= new StaticDistanceField { BackgroundWorkers = FieldWorkers, FinishFrames = FieldDeterministic ? 120 : 0 };
                _field.Build(_fieldCorners, _fieldFronts, box, _fieldIds, _fieldVertices);
                // The lining's band reaches LiningBackReach behind it (the contact's reach), and past it is gas: at 8 mm,
                // with the sign carried along the grid lines past it, the cystic artery 9.5 mm behind the lining lay in no
                // part of the field deeper than 3 mm (p17; suspected: the carried sign came from the lining's gas side).
                _liningField ??= new StaticDistanceField { Band = Mathf.Max(0.008f, LiningBackReach) + 0.002f, CarryInside = false, FinishFrames = FieldDeterministic ? 15 : 0 };
                _liningField.Build(_liningCorners, _liningFronts, box, _liningIds, _liningVertices);
                _liningSeen = LiningMeshVersion();
                KeepLining();
                _fieldBox = box;
                _fieldBlend = blend; _fieldFrame = Time.frameCount;
                Debug.Log("[Surgeo] Lap surgeon: static field " + _field.Size + " cubes of " + (_field.Cell * 1000f).ToString("0.0") + " mm from " + _field.TriangleCount +
                          " organ triangles and a lining field from " + _liningField.TriangleCount + " (lining faces with no gas near " + liningNoGas + ", with the gas against their winding " + liningAgainst + ", organ faces by winding " + byWinding + "), built in " +
                          (_field.BuildMilliseconds + _liningField.BuildMilliseconds).ToString("0") + " ms, triangles found in " + ((t1 - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0") + " ms" + (fromMaster ? " (from the whole cavity's)" : "") + ".");
            }
            else if (FieldAhead && _masterReady && !_pendingOn && !Inside(_fieldBox, bodies, FieldAheadReach) && !BuildingRound(bodies))
            {
                // Near the edge: a field round the bodies as they are now, its triangles gathered a little each frame
                // (StepPending) and built in the background.
                StartPending(AheadBox(bodies, _fieldBox), blend);
            }
            else if (FieldAhead && _masterReady && _fieldWhole && !BurstGather && blend != _fieldBlend && !_field.Busy && !_liningField.Busy && Time.frameCount - _fieldFrame >= 10)
            {
                // The blends changed (the abdomen let down in step 17): the same box's triangles gathered a little each frame
                // (StepPending) and built in the background; gathered at once they took 166 ms on the main thread, 9 times
                // in step 17 (p89). (Also before the first box from the whole cavity's triangles, the fields then from them:
                // the gall bladder's inverted elements in step 9 went from about 630 to 1161, p91.) With BurstGather they are
                // gathered at once below.
                if (!_pendingOn) { StartPending(_fieldBox, blend); _fieldBlendSliced++; }
            }
            else if (blend != _fieldBlend && !_field.Busy && !_liningField.Busy && Time.frameCount - _fieldFrame >= 10)
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                if (FieldTrianglesNow(false, FieldAhead && _fieldWhole ? _fieldBox : (Bounds?)null))
                {
                    _field.Schedule(_fieldCorners, _fieldFronts, _fieldBox, _fieldIds, _fieldVertices);
                    _liningField.Schedule(_liningCorners, _liningFronts, _fieldBox, _liningIds, _liningVertices);
                    _liningSeen = LiningMeshVersion();
                    KeepLining();
                    _fieldBlend = blend; _fieldFrame = Time.frameCount; _fieldBuilds++;
                }
                else _fieldBox = default; // a mesh changed: found again (and built, waiting) next frame
                _fieldGatherMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            if (FieldAhead && _pendingOn) StepPending();
            else if (FieldAhead && _field != null && _field.Ready && !_masterReady) GatherMaster(clear);
            // The lining alone again as its drawn mesh is written (the wall dents and the pushes off the shafts): built by
            // the blends only, the field kept the lining as it lay before a dent, 15 mm from the gall bladder that the
            // drawn, dented lining covered by 6.4 mm (p25, step 12).
            // Why the lining field was not built again, per frame (for the step's line in CountField).
            if (_liningField == null || !_liningField.Ready) _liningWhy[0]++;
            else if (_liningField.Busy) _liningWhy[1]++;
            else if (Time.frameCount - _liningFrame < LiningFieldEvery) _liningWhy[2]++;
            if (_liningField != null && _liningField.Ready && !_liningField.Busy && Time.frameCount - _liningFrame >= LiningFieldEvery)
            {
                int lv = LiningMeshVersion();
                if (lv == _liningSeen) _liningWhy[3]++;
                if (lv != _liningSeen)
                {
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    long costTris = FrameCost.Begin();
                    bool got = FieldTrianglesNow(true);
                    FrameCost.End("Lap surgeon: lining triangles", costTris);
                    if (got)
                    {
                        // Only the blocks near the triangles that moved (their old and new places).
                        long costMoved = FrameCost.Begin();
                        bool moved = MovedLining();
                        FrameCost.End("Lap surgeon: lining moved", costMoved);
                        if (moved)
                        {
                            long costBlocks = FrameCost.Begin();
                            _liningField.ScheduleBlocks(_liningCorners, _liningFronts, _liningMoved, _liningIds, _liningVertices);
                            FrameCost.End("Lap surgeon: lining blocks", costBlocks);
                            _liningBuilds++;
                            _liningCubes += _liningField.RegionCubes;
                        }
                        else _liningWhy[5]++;
                        _liningSeen = lv; _liningFrame = Time.frameCount;
                    }
                    else _liningWhy[4]++;
                    _liningGatherMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                }
            }
            BindFields();
        }

        /// <summary>
        /// "-surgeo-lap-field-baked [folder]": the static fields are composed from the anatomy's baked fields (signed by
        /// winding number, made by -surgeo-anatomy-bake; default folder anatomy_fields/scene beside the player) moved as
        /// each mesh is drawn now (<see cref="BakedAnatomy"/>), in place of built from the triangles near the bodies: no
        /// triangles gathered, no boxes ahead, no lining blocks. Made again in the background when a mesh is written.
        /// On with -surgeo-lap-field too (-surgeo-lap-field-rebuilt: the fields built from the triangles, as before). A
        /// scene whose fields are missing or of other meshes is baked in the background on its first run (written to the
        /// folder for the next) and runs on the fields built from the triangles meanwhile.
        /// </summary>
        [System.NonSerialized] public bool FieldBaked = SurgeoCommandLine.Has("-surgeo-lap-field-baked") || !SurgeoCommandLine.Has("-surgeo-lap-field-rebuilt");
        BakedAnatomy _baked;
        bool _bakedUsable;
        System.Threading.Tasks.Task _bakeTask;
        int _bakedComposes;
        double _bakedRefitMs;

        static string BakedFolder()
        {
            string f = SurgeoCommandLine.RawValue("-surgeo-lap-field-baked");
            if (string.IsNullOrEmpty(f) || f.StartsWith("-")) f = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.dataPath) ?? ".", "anatomy_fields");
            return System.IO.Path.Combine(f, UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
        }

        static readonly bool FieldWait = SurgeoCommandLine.Has("-surgeo-lap-field-wait");
        const int WorldFieldEvery = 30;
        int _fieldHeldFrames;

        bool AllSteppedElsewhere()
        {
            int n = 0;
            foreach (SoftBodyObject s in _fieldBodies)
            {
                if (s == null || s.State == null || !s.isActiveAndEnabled) continue;
                if (!s.ExternallyStepped) return false;
                n++;
            }
            if (n > 0 && _fieldHeldFrames++ == 0) Debug.Log("[Surgeo] Lap surgeon: every field body (" + n + ") is stepped by another solver; the static fields are composed in the background only, at most every " + WorldFieldEvery + " frames.");
            return n > 0;
        }

        /// <summary>
        /// The baked fields read from the folder, once. With the dissect world before the scope is in, as the run starts
        /// (read when first wanted it took 2.1 s of the frame the scope came in, run p41).
        /// </summary>
        void LoadBaked(ScopeClearance clear)
        {
            if (_baked != null) return;
            {
                _baked = new BakedAnatomy();
                string folder = BakedFolder();
                int n = _baked.Load(folder, ClipAudit.AnatomyMeshes(out string source), clear != null ? clear.MeshOf : null);
                _bakedUsable = n > 0 && _baked.Missing == 0 && _baked.Stale == 0 && _baked.HasLining;
                Debug.Log("[Surgeo] Lap surgeon: baked anatomy, " + n + " fields from " + folder + " (" + source + "), " + _baked.Missing + " meshes with none, " + _baked.Stale + " of other meshes, " +
                          (_baked.Bytes / 1048576.0).ToString("0") + " MB" + (_baked.HasLining ? "" : "; no lining field") + (_bakedUsable ? "." : "; baking them in the background for the next run, the fields built from the triangles meanwhile."));
                if (!_bakedUsable)
                {
                    // As built: the clearance's rest meshes now, before the run bends them. Half the cores a field, so
                    // the solver keeps the rest; meshes baked by an earlier run cut short are left (at 2 threads the
                    // appendectomy's run ended with 117 of 169 baked, run ab1).
                    var jobs = AnatomyFieldBaker.Gather(out _);
                    int threads = Math.Max(2, Environment.ProcessorCount / 2);
                    _bakeTask = System.Threading.Tasks.Task.Run(() => AnatomyFieldBaker.Bake(folder, jobs, threads: threads, skipBaked: true));
                }
                _field ??= new StaticDistanceField { BackgroundWorkers = FieldWorkers };
                _liningField ??= new StaticDistanceField { BackgroundWorkers = FieldWorkers };
            }
        }

        /// <summary>The fields from the baked ones; false when there are none to use (the caller builds them from the triangles).</summary>
        bool RefreshBaked(ScopeClearance clear, Bounds bodies)
        {
            LoadBaked(clear);
            if (_bakeTask != null && _bakeTask.IsCompleted)
            {
                Debug.Log(_bakeTask.IsFaulted ? "[Surgeo] Lap surgeon: the anatomy bake failed: " + _bakeTask.Exception : "[Surgeo] Lap surgeon: the anatomy is baked (" + BakedFolder() + "), for the next run.");
                _bakeTask = null;
            }
            if (!_bakedUsable) return false;
            _field.Finish(false);
            _liningField.Finish(false);
            // The box: the bodies (their part in the cavity, the lining's bounds and 2 cm) and 6 cm, in the cavity. A new
            // one when the bodies come within 2 cm of its edge (composed in the background) or leave it (waited for).
            Renderer lr = clear != null && clear.Static.Count > 0 && clear.Static[0] != null ? clear.Static[0].GetComponent<Renderer>() : null;
            Bounds cav = default;
            if (lr != null)
            {
                cav = lr.bounds;
                cav.Expand(2f * 0.02f);
                Vector3 blo = Vector3.Max(bodies.min, cav.min), bhi = Vector3.Min(bodies.max, cav.max);
                if (blo.x > bhi.x || blo.y > bhi.y || blo.z > bhi.z) { BindFields(); return true; }
                bodies.SetMinMax(blo, bhi);
            }
            bool outside = !_field.Ready || !_liningField.Ready || !_field.Box.Contains(bodies.min) || !_field.Box.Contains(bodies.max);
            bool near = !outside && !Inside(_field.Box, bodies, 0.02f);
            if (outside || near)
            {
                // A box the bodies came near the edge of grows FieldAheadGrow more on every side, as the boxes ahead do (in
                // step 4 the bodies outran a box 6 cm round them four times, 46 to 109 ms of composing each, run bk2).
                Bounds want = bodies;
                want.Expand(2f * (near || _field.Ready ? FieldAheadGrow : 0.06f));
                if (lr != null)
                {
                    Vector3 lo = Vector3.Max(want.min, cav.min), hi = Vector3.Min(want.max, cav.max);
                    if (lo.x < hi.x && lo.y < hi.y && lo.z < hi.z) want.SetMinMax(lo, hi);
                }
                // Near the cavity's edge a new box may not help: kept unless it puts the bodies 2 cm in.
                if (outside || Inside(want, bodies, 0.02f)) _fieldBox = want;
            }
            // Every body stepped by another solver (the dissect world: its particles meet the organs and the lining there):
            // the fields are only looked at (the checks, the instruments), so a box the bodies left is composed in the
            // background like any other and at most every WorldFieldEvery frames, never waited for. Waited for, the box was
            // made again in 67 frames of step 17 as the gas went out, 1.5 s each (run p34).
            // -surgeo-lap-field-wait: waited for as before.
            // The first too (composed waiting it took 0.5 s of the frame the scope came in, run p37).
            bool held = !FieldWait && AllSteppedElsewhere();
            bool first = outside && !held;
            bool newBox = _field.Box != _fieldBox;
            if (_field.Busy || _liningField.Busy) { BindFields(); return true; }
            if (held && Time.frameCount - _fieldFrame < WorldFieldEvery) { BindFields(); return true; }
            if (!first && !newBox && Time.frameCount - _fieldFrame < LiningFieldEvery) { BindFields(); return true; }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            long cost = FrameCost.Begin();
            var (organs, lining) = _baked.Refit(!_field.Ready);
            FrameCost.End("Lap surgeon: baked refit", cost);
            _bakedRefitMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (first || newBox || organs) { _baked.ScheduleInto(_field, _fieldBox, false); _bakedComposes++; }
            if (first || newBox || lining) { _baked.ScheduleInto(_liningField, _fieldBox, true); _bakedComposes++; }
            if (first)
            {
                _field.Finish(true);
                _liningField.Finish(true);
                Debug.Log("[Surgeo] Lap surgeon: baked static fields " + _field.Size + " cubes of " + (_field.Cell * 1000f).ToString("0.0") + " mm, composed in " + _field.BuildMilliseconds.ToString("0") + " and " +
                          _liningField.BuildMilliseconds.ToString("0") + " ms; most drawn off its rigid move " + (_baked.MostLeftover * 1000f).ToString("0.0") + " mm (" + _baked.MostLeftoverName + ").");
            }
            _fieldFrame = Time.frameCount;
            BindFields();
            return true;
        }

        /// <summary>
        /// Every field body leaves a step at no more than 0.3 m/s, and no
        /// particle of it moves more than 1 mm in a 20 ms step nor by more than 0.5 mm from its move in the step before
        /// (SoftBodyObject.StepMoveCap, StepChangeCap: in the solver, after the substeps and the field last word, which goes
        /// into the step with them). LapSpeedLimit's caps, made for the
        /// lap chole's tissue in a script after the step, for every surgery's bodies: in both lap surgeries no drawn jump was
        /// left, and they clipped less (run sc3 against ns1). -surgeo-step-cap-mm and -surgeo-step-change-mm set the caps;
        /// -surgeo-solver-no-step-cap: none (the field last word is still in the step).
        /// </summary>
        public static readonly bool SolverStepCap = !SurgeoCommandLine.Has("-surgeo-solver-no-step-cap");
        static readonly float StepCapMove = (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-step-cap-mm"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float scm) ? scm : 1f) / 1000f;
        static readonly float StepCapChange = (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-step-change-mm"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float scc) ? scc : 0.5f) / 1000f;
        const float StepCapSpeed = 0.3f;
        int _capPhase = -1;

        void StepCaps(SoftBodyObject s)
        {
            if (!SolverStepCap) return;
            // On its way out too: the gall bladder let go of the caps as it went into the bag was drawn with 14,982 jumps up
            // to 88 mm in step 15 (run sc1); LapSpeedLimit had capped it all along.
            s.StepMoveCap = StepCapMove;
            s.StepChangeCap = StepCapChange;
            s.MaxVelocity = StepCapSpeed;
        }

        void LogStepCaps()
        {
            if (PhaseIndex == _capPhase) return;
            if (_capPhase >= 0)
            {
                var text = new System.Text.StringBuilder();
                foreach (SoftBodyObject s in _fieldBodies)
                {
                    if (s == null || s.StepCapCut + s.LastWordMovedOrgans + s.LastWordMovedLining + s.SoftContactPushed == 0) continue;
                    text.Append(s.name).Append(' ').Append(s.StepCapCut).Append(" (").Append(s.StepCapChanged).Append(" by the change; the last word pushed ").Append(s.LastWordMovedOrgans).Append(" out of the organs, ").Append(s.LastWordMovedLining).Append(" out of the lining");
                    if (s.SoftContact) text.Append("; soft contact pushed ").Append(s.SoftContactPushed).Append(", ").Append(s.SoftContactCrossed).Append(" of them back through").Append(", ").Append(s.SoftContactJoined).Append(" left out as joined");
                    text.Append("); ");
                    s.ClearStepCapCounts();
                    s.ClearSoftContactCounts();
                }
                if (LapInstrument.Press) text.Append("instruments drawn back off the organs in ").Append(LapInstrument.PressFrames).Append(" instrument frames, the most ").Append((LapInstrument.PressMost * 1000f).ToString("0.0")).Append(" mm; ");
                if (LapInstrument.Press)
                    for (int k = 0; k < LapInstrument.PressFramesBy.Length; k++)
                    {
                        if (LapInstrument.PressFramesBy[k] == 0) continue;
                        text.Append(((LapTool)k).ToString()).Append(' ').Append(LapInstrument.PressFramesBy[k]).Append(" frames, most ").Append((LapInstrument.PressMostBy[k] * 1000f).ToString("0.0")).Append(" mm; ");
                        LapInstrument.PressFramesBy[k] = 0; LapInstrument.PressMostBy[k] = 0f;
                    }
                LapInstrument.PressFrames = 0; LapInstrument.PressMost = 0f;
                if (SoftContactWorld.On) text.Append("soft contact hash: ").Append(SoftContactWorld.BodyCount).Append(" bodies, ").Append(SoftContactWorld.TriangleCount).Append(" triangles, entries left out ").Append(SoftContactWorld.Dropped).Append("; ");
                SoftContactWorld.Dropped = 0;
                Debug.Log("[Surgeo] Solver step caps, step " + (_capPhase + 1) + ": particle moves cut to " + (StepCapMove * 1000f).ToString("0.0") + " mm a 20 ms step or to " + (StepCapChange * 1000f).ToString("0.0") + " mm from the step before's: " + (text.Length > 0 ? text.ToString() : "none."));
            }
            _capPhase = PhaseIndex;
        }

        /// <summary>
        /// How far past its as built depth a particle may lie in the organs' and the lining's fields (m; negative: kept that
        /// far out). -surgeo-field-organ-tolerance-mm and -surgeo-field-lining-tolerance-mm (default 1 mm each).
        /// </summary>
        static readonly float OrganTolerance = (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-field-organ-tolerance-mm"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float oth) ? oth : 1f) / 1000f;
        static readonly float LiningTolerance = (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-field-lining-tolerance-mm"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float lth) ? lth : 1f) / 1000f;

        void BindFields()
        {
            if (SolverStepCap) LogStepCaps();
            foreach (SoftBodyObject s in _fieldBodies)
            {
                if (s == null) continue;
                StepCaps(s);
                // The field last word in the step, before the caps (it was at 1001, before LapSpeedLimit's caps at 1005): after
                // the caps, its pushes were drawn as jumps of 3.5 to 6.7 mm in steps 10 to 14 (run sc1).
                s.LastWordInStep = FieldLast;
                // Soft against soft (design Rule 6), not for a body on its way out (a specimen in its bag, going through the wall).
                s.SoftContact = SoftContactWorld.On && !Leaving.Contains(s);
                s.StaticField ??= new StaticFieldBinding();
                s.StaticField.Field = _field;
                s.StaticField.Tolerance = OrganTolerance;
                s.StaticField.Enabled = !Leaving.Contains(s);
                s.StaticLiningField ??= new StaticFieldBinding();
                s.StaticLiningField.Field = _liningField;
                s.StaticLiningField.Tolerance = LiningTolerance;
                s.StaticLiningField.Enabled = !Leaving.Contains(s);
                // With the baked fields, a particle held by an owner on its way out (a specimen in its bag) is let go by them:
                // their lining is behind it as it goes through the wall (the old lining field counted that as gas), and the
                // appendix in its bag, pushed back in every substep, was drawn jumping 391,147 times in step 13 (run bk2).
                if (FieldBaked && _bakedUsable && LeavingParticles(s, ref _leavingMask))
                {
                    ExemptLeaving(s.StaticField);
                    ExemptLeaving(s.StaticLiningField);
                }
            }
        }

        bool[] _leavingMask;
        readonly HashSet<SoftBodyObject> _overlapLogged = new HashSet<SoftBodyObject>();

        /// <summary>
        /// Once per field body, when its bindings have their as built depths: how many particles lie deeper than 0.5 mm in the
        /// organs and behind the lining as built, how many of them are joined (held in the organ they go on into), and the
        /// deepest (design Rule 3: these are the overlaps to settle at import). Logs start with "[Surgeo] As built overlaps".
        /// </summary>
        void OverlapCensus()
        {
            if (_fieldBodies == null) return;
            foreach (SoftBodyObject b in _fieldBodies)
            {
                if (b == null || b.State == null || _overlapLogged.Contains(b)) continue;
                StaticFieldBinding o = b.StaticField, l = b.StaticLiningField;
                int n = b.State.ParticleCount;
                if (o == null || l == null || !o.Base.IsCreated || !l.Base.IsCreated || o.Count < n || l.Count < n) continue;
                _overlapLogged.Add(b);
                bool[] joined = _staticContacts.TryGetValue(b, out var c) && c != null ? c.Joined : null;
                var sb = new System.Text.StringBuilder("[Surgeo] As built overlaps, ").Append(b.name).Append(", ").Append(n).Append(" particles: ");
                foreach (var (name, f) in new[] { ("in the organs", o), ("behind the lining", l) })
                {
                    int deep = 0, deepJoined = 0, over3 = 0, over8 = 0, fixedOnes = 0;
                    float most = 0f;
                    for (int i = 0; i < n; i++)
                    {
                        float d = f.Base[i];
                        if (d <= 0.0005f || d >= 9f) continue;
                        deep++;
                        if (joined != null && i < joined.Length && joined[i]) deepJoined++;
                        if (b.State.InvMass[i] <= 0f) fixedOnes++;
                        if (d > 0.003f) over3++;
                        if (d > 0.008f) over8++;
                        most = Mathf.Max(most, d);
                    }
                    sb.Append(name).Append(' ').Append(deep).Append(" (joined ").Append(deepJoined).Append(", fixed ").Append(fixedOnes).Append(", past 3 mm ").Append(over3).Append(", past 8 mm ").Append(over8).Append(", the deepest ").Append((most * 1000f).ToString("0.0")).Append(" mm); ");
                }
                // Which fields the two bindings read (the counts above came out the same for both, run oc1).
                int deepest = -1; float dmax = 0f;
                for (int i = 0; i < n; i++) if (o.Base[i] < 9f && o.Base[i] > dmax) { dmax = o.Base[i]; deepest = i; }
                sb.Append("fields the same ").Append(ReferenceEquals(o.Field, l.Field)).Append(", Dist the same ").Append(o.Field != null && l.Field != null && o.Field.Dist.IsCreated && l.Field.Dist.IsCreated && o.Field.Dist.Equals(l.Field.Dist));
                if (deepest >= 0)
                {
                    Vector3 w = b.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(b.State.RestPositions[deepest]));
                    bool ho = o.Field.SampleAt(w, out float dov);
                    bool hl = l.Field.SampleAt(w, out float dlv);
                    sb.Append("; the deepest in the organs, particle ").Append(deepest).Append(", base organs ").Append((o.Base[deepest] * 1000f).ToString("0.0")).Append(" lining ").Append((l.Base[deepest] * 1000f).ToString("0.0"))
                      .Append(" mm; at its rest place now organs ").Append(ho ? (dov * 1000f).ToString("0.0") : "none").Append(", lining ").Append(hl ? (dlv * 1000f).ToString("0.0") : "none").Append(" mm");
                }
                Debug.Log(sb.ToString());
            }
        }

        void ExemptLeaving(StaticFieldBinding b)
        {
            if (b == null || !b.Base.IsCreated) return;
            int n = Mathf.Min(b.Count, _leavingMask.Length);
            for (int i = 0; i < n; i++) if (_leavingMask[i]) b.Base[i] = 10f;
        }

        /// <summary>
        /// The static triangles in box, each with its front toward the gas (the clearance field's side; with none there, an
        /// organ's by its winding and the lining's as the contact meets it, by LiningNoGas: left out, 25113 of the lining's
        /// faces were and the bodies went up to 9.7 mm behind it, p13).
        /// </summary>
        int liningAgainst;

        (int byWinding, int liningNoGas) FieldTriangles(ScopeClearance clear, Bounds box, Vector3 middle)
        {
            _fieldCorners.Clear(); _fieldFronts.Clear(); _liningCorners.Clear(); _liningFronts.Clear(); _fieldMeshes.Clear();
            if (BurstGather) _gather.Forget();
            _fieldIds.Clear(); _liningIds.Clear(); _liningTri.Clear(); _fieldVertices = 0; _liningVertices = 0;
            int byWinding = 0, liningNoGas = 0;
            liningAgainst = 0;
            var verts = _fieldVerts;
            for (int k = 0; k < clear.Static.Count; k++)
            {
                MeshFilter f = clear.Static[k];
                Mesh m = f != null ? f.sharedMesh : null;
                if (m == null || !m.isReadable) continue;
                m.GetVertices(verts);
                int[] t = m.triangles;
                // A closed organ's winding: outward when its signed volume is positive.
                double vol = 0;
                for (int j = 0; j + 2 < t.Length; j += 3) vol += Vector3.Dot(verts[t[j]], Vector3.Cross(verts[t[j + 1]], verts[t[j + 2]]));
                float wind = vol >= 0 ? 1f : -1f;
                Matrix4x4 toWorld = f.transform.localToWorldMatrix;
                var fm = new FieldMesh { Filter = f, VertexCount = verts.Count, Lining = k == 0, Offset = k == 0 ? _liningVertices : _fieldVertices };
                List<Vector3> corners = k == 0 ? _liningCorners : _fieldCorners, fronts = k == 0 ? _liningFronts : _fieldFronts;
                List<int> ids = k == 0 ? _liningIds : _fieldIds;
                for (int j = 0; j + 2 < t.Length; j += 3)
                {
                    Vector3 a = toWorld.MultiplyPoint3x4(verts[t[j]]), b = toWorld.MultiplyPoint3x4(verts[t[j + 1]]), c = toWorld.MultiplyPoint3x4(verts[t[j + 2]]);
                    Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)), hi = Vector3.Max(a, Vector3.Max(b, c));
                    if (hi.x < box.min.x || lo.x > box.max.x || hi.y < box.min.y || lo.y > box.max.y || hi.z < box.min.z || lo.z > box.max.z) continue;
                    Vector3 n = Vector3.Cross(b - a, c - a);
                    if (n.sqrMagnitude < 1e-20f) continue;
                    n /= n.magnitude; // not Normalize(): it returns zero when the cross product is under 1e-5, a triangle under 5 square mm (the lining field had no front at the cystic artery, p24)
                    int side = GasSide(clear, (a + b + c) * (1f / 3f), n);
                    if (k == 0)
                    {
                        // The lining by its winding (LiningNoGas 0: it faces the cavity, true of 98 % of its faces with gas
                        // near): the gas when the field is built is not the gas later (by the gas at the camera's way in,
                        // the lining field read 6.9 mm in front where the probe, by the gas then, read 6.9 mm behind: the
                        // cystic artery, p19, step 8).
                        int wound = LiningNoGas == 0 ? 1 : (Vector3.Dot(n, middle - a) >= 0f ? 1 : -1);
                        if (side == 0) liningNoGas++;
                        else if (side != wound) liningAgainst++;
                        side = wound;
                    }
                    else if (side == 0) { side = (int)wind; byWinding++; }
                    fm.Corners.Add(t[j]); fm.Corners.Add(t[j + 1]); fm.Corners.Add(t[j + 2]);
                    fm.Sides.Add((sbyte)side);
                    fm.Tri.Add(j);
                    if (k == 0) _liningTri.Add(j);
                    corners.Add(a); corners.Add(b); corners.Add(c);
                    fronts.Add(n * side);
                    ids.Add(fm.Offset + t[j]); ids.Add(fm.Offset + t[j + 1]); ids.Add(fm.Offset + t[j + 2]);
                }
                if (fm.Sides.Count > 0)
                {
                    _fieldMeshes.Add(fm);
                    if (k == 0) _liningVertices += verts.Count; else _fieldVertices += verts.Count;
                }
            }
            return (byWinding, liningNoGas);
        }

        static double MsSince(long t0) => (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        /// <summary>
        /// A new box round the bodies (6 cm more), reaching FieldAheadGrow further on each side where they came within
        /// FieldAheadReach of the old box's edge or left it (but not past the whole cavity's triangles' box), and the old box.
        /// </summary>
        Bounds AheadBox(Bounds bodies, Bounds old)
        {
            Bounds box = bodies;
            box.Expand(2f * 0.06f);
            Vector3 lo = box.min, hi = box.max;
            Vector3 olo = old.min + Vector3.one * FieldAheadReach, ohi = old.max - Vector3.one * FieldAheadReach;
            for (int a = 0; a < 3; a++)
            {
                if (bodies.min[a] < olo[a]) lo[a] = Mathf.Min(lo[a], Mathf.Max(lo[a] - FieldAheadGrow, _masterBox.min[a]));
                if (bodies.max[a] > ohi[a]) hi[a] = Mathf.Max(hi[a], Mathf.Min(hi[a] + FieldAheadGrow, _masterBox.max[a]));
            }
            box.SetMinMax(lo, hi);
            // And the old box: grown, never drawn back (in p83 the boxes grew on one side and shrank on another, and 4 were
            // still made waiting in step 15).
            if (old.size.sqrMagnitude > 0f) box.Encapsulate(old);
            return box;
        }

        /// <summary>The field's meshes become the whole cavity's (each box then selected from them by InBox).</summary>
        void UseMaster()
        {
            _fieldMeshes.Clear();
            _fieldMeshes.AddRange(_master);
            _fieldVertices = _masterField; _liningVertices = _masterLining;
            _fieldWhole = true;
        }

        /// <summary>A mesh changed: the whole cavity's triangles are found again.</summary>
        void RestartMaster()
        {
            _masterReady = false; _masterK = -1; _masterMesh = null; _pendingOn = false;
        }

        /// <summary>
        /// Finds the whole cavity's static triangles (the lining's bounds and 2 cm, the most the bodies are given, and 6 cm)
        /// and their sides, as FieldTriangles does, for at most MasterBudgetMs a frame.
        /// </summary>
        void GatherMaster(ScopeClearance clear, double budgetMs = MasterBudgetMs)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            long limit = t0 + (long)(budgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            // FieldDeterministic: a fixed number of triangles looked at a frame (about as many as a millisecond took, p92, p95).
            int seen = 0, maxSeen = (int)(700 * budgetMs);
            bool Over() => FieldDeterministic ? seen >= maxSeen : System.Diagnostics.Stopwatch.GetTimestamp() > limit;
            if (_masterK < 0)
            {
                Renderer lr = clear.Static.Count > 0 && clear.Static[0] != null ? clear.Static[0].GetComponent<Renderer>() : null;
                if (lr == null) return;
                _masterBox = lr.bounds;
                _masterBox.Expand(2f * (0.02f + 0.06f));
                if (_fieldBox.size.sqrMagnitude > 0f) _masterBox.Encapsulate(_fieldBox);
                _masterMiddle = _fieldBox.center;
                if (BurstGather) _gather.Forget();
                _master.Clear(); _masterField = 0; _masterLining = 0; _masterK = 0; _masterMesh = null; _masterMs = 0; _masterFrames = 0; _masterByWinding = 0; _masterNoGas = 0;
            }
            _masterFrames++;
            var verts = _masterVerts;
            while (_masterK < clear.Static.Count)
            {
                if (_masterMesh == null)
                {
                    MeshFilter f = clear.Static[_masterK];
                    Mesh m = f != null ? f.sharedMesh : null;
                    if (m == null || !m.isReadable) { _masterK++; continue; }
                    m.GetVertices(verts);
                    _masterTris = m.triangles;
                    double vol = 0;
                    int[] tv = _masterTris;
                    for (int j = 0; j + 2 < tv.Length; j += 3) vol += Vector3.Dot(verts[tv[j]], Vector3.Cross(verts[tv[j + 1]], verts[tv[j + 2]]));
                    _masterWind = vol >= 0 ? 1f : -1f;
                    _masterToWorld = f.transform.localToWorldMatrix;
                    _masterMesh = new FieldMesh { Filter = f, VertexCount = verts.Count, Lining = _masterK == 0, Offset = _masterK == 0 ? _masterLining : _masterField };
                    _masterJ = 0;
                }
                FieldMesh fm = _masterMesh;
                int[] t = _masterTris;
                Matrix4x4 toWorld = _masterToWorld;
                Bounds box = _masterBox;
                for (; _masterJ + 2 < t.Length; _masterJ += 3)
                {
                    if ((++seen & 255) == 0 && Over()) { _masterMs += MsSince(t0); return; }
                    int j = _masterJ;
                    Vector3 a = toWorld.MultiplyPoint3x4(verts[t[j]]), b = toWorld.MultiplyPoint3x4(verts[t[j + 1]]), c = toWorld.MultiplyPoint3x4(verts[t[j + 2]]);
                    Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)), hi = Vector3.Max(a, Vector3.Max(b, c));
                    if (hi.x < box.min.x || lo.x > box.max.x || hi.y < box.min.y || lo.y > box.max.y || hi.z < box.min.z || lo.z > box.max.z) continue;
                    Vector3 n = Vector3.Cross(b - a, c - a);
                    if (n.sqrMagnitude < 1e-20f) continue;
                    n /= n.magnitude;
                    int side = GasSide(clear, (a + b + c) * (1f / 3f), n);
                    if (fm.Lining)
                    {
                        int wound = LiningNoGas == 0 ? 1 : (Vector3.Dot(n, _masterMiddle - a) >= 0f ? 1 : -1);
                        if (side == 0) _masterNoGas++;
                        side = wound;
                    }
                    else if (side == 0) { side = (int)_masterWind; _masterByWinding++; }
                    fm.Corners.Add(t[j]); fm.Corners.Add(t[j + 1]); fm.Corners.Add(t[j + 2]);
                    fm.Sides.Add((sbyte)side);
                    fm.Tri.Add(j);
                }
                if (fm.Sides.Count > 0)
                {
                    _master.Add(fm);
                    if (fm.Lining) _masterLining += fm.VertexCount; else _masterField += fm.VertexCount;
                }
                _masterMesh = null; _masterK++;
                if (Over()) { _masterMs += MsSince(t0); return; }
            }
            _masterMs += MsSince(t0);
            _masterReady = true;
            int tris = 0;
            foreach (FieldMesh fm in _master) tris += fm.Sides.Count;
            Debug.Log("[Surgeo] Lap surgeon: the whole cavity's static triangles found for the fields ahead: " + tris + " in " + _master.Count + " meshes (organ faces by winding " + _masterByWinding + ", lining faces with no gas near " + _masterNoGas + "), " + _masterMs.ToString("0") + " ms over " + _masterFrames + " frames.");
        }

        /// <summary>
        /// Gathers the pending box's triangles from the whole cavity's, at their corners' places now, for at most
        /// PendingBudgetMs a frame; when done (and the fields are not building), the fields are built from them in the background.
        /// </summary>
        Bounds _buildingBox;
        int _fieldBlendSliced;

        /// <summary>True while the fields build in the background for a box the bodies are well inside (nothing more to start).</summary>
        bool BuildingRound(Bounds bodies) => (_field.Busy || _liningField.Busy) && Inside(_buildingBox, bodies, FieldAheadReach);

        void StartPending(Bounds box, int blend)
        {
            _pendingBox = box;
            _pendingOn = true; _pendingLeft = false; _pendingMesh = 0; _pendingTri = 0; _pendingBlend = blend; _pendingMs = 0; _pendingFrames = 0;
            _pFieldCorners.Clear(); _pFieldFronts.Clear(); _pFieldIds.Clear(); _pLiningCorners.Clear(); _pLiningFronts.Clear(); _pLiningIds.Clear(); _pLiningTri.Clear();
        }

        void StepPending()
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            long limit = t0 + (long)((_pendingLeft ? LeftBudgetMs : PendingBudgetMs) * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            _pendingFrames++;
            var verts = _pendingVerts;
            Bounds sb = _pendingBox;
            // With BurstGather all at once (no slices).
            if (BurstGather)
                for (; _pendingMesh < _master.Count; _pendingMesh++)
                {
                    FieldMesh fm = _master[_pendingMesh];
                    Mesh m = fm.Filter != null ? fm.Filter.sharedMesh : null;
                    if (m == null || !m.isReadable || m.vertexCount != fm.VertexCount) { RestartMaster(); return; }
                    if (fm.InBoxNext == null || fm.InBoxNext.Length != fm.Sides.Count) fm.InBoxNext = new bool[fm.Sides.Count];
                    _gather.Gather(m, fm.Filter.transform.localToWorldMatrix, fm.Corners, fm.Sides, fm.Tri, fm.Offset, null, sb, fm.InBoxNext,
                                   fm.Lining ? _pLiningCorners : _pFieldCorners, fm.Lining ? _pLiningFronts : _pFieldFronts, fm.Lining ? _pLiningIds : _pFieldIds, fm.Lining ? _pLiningTri : null);
                    _pendingTri = 0;
                }
            while (_pendingMesh < _master.Count)
            {
                FieldMesh fm = _master[_pendingMesh];
                if (_pendingTri == 0)
                {
                    Mesh m = fm.Filter != null ? fm.Filter.sharedMesh : null;
                    if (m == null || !m.isReadable || m.vertexCount != fm.VertexCount) { RestartMaster(); return; }
                    m.GetVertices(verts);
                    _pendingToWorld = fm.Filter.transform.localToWorldMatrix;
                    if (fm.InBoxNext == null || fm.InBoxNext.Length != fm.Sides.Count) fm.InBoxNext = new bool[fm.Sides.Count];
                }
                Matrix4x4 toWorld = _pendingToWorld;
                List<Vector3> corners = fm.Lining ? _pLiningCorners : _pFieldCorners, fronts = fm.Lining ? _pLiningFronts : _pFieldFronts;
                List<int> ids = fm.Lining ? _pLiningIds : _pFieldIds;
                for (; _pendingTri < fm.Sides.Count; _pendingTri++)
                {
                    if ((_pendingTri & 1023) == 1023 && System.Diagnostics.Stopwatch.GetTimestamp() > limit) { _pendingMs += MsSince(t0); return; }
                    int i = _pendingTri;
                    Vector3 a = toWorld.MultiplyPoint3x4(verts[fm.Corners[3 * i]]), b = toWorld.MultiplyPoint3x4(verts[fm.Corners[3 * i + 1]]), c = toWorld.MultiplyPoint3x4(verts[fm.Corners[3 * i + 2]]);
                    Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)), hi = Vector3.Max(a, Vector3.Max(b, c));
                    bool inBox = !(hi.x < sb.min.x || lo.x > sb.max.x || hi.y < sb.min.y || lo.y > sb.max.y || hi.z < sb.min.z || lo.z > sb.max.z);
                    fm.InBoxNext[i] = inBox;
                    if (!inBox) continue;
                    Vector3 n = Vector3.Cross(b - a, c - a);
                    if (n.sqrMagnitude < 1e-20f) continue;
                    n /= n.magnitude;
                    corners.Add(a); corners.Add(b); corners.Add(c);
                    fronts.Add(n * fm.Sides[i]);
                    if (fm.Lining) _pLiningTri.Add(fm.Tri[i]);
                    ids.Add(fm.Offset + fm.Corners[3 * i]); ids.Add(fm.Offset + fm.Corners[3 * i + 1]); ids.Add(fm.Offset + fm.Corners[3 * i + 2]);
                }
                _pendingMesh++; _pendingTri = 0;
            }
            if (_field.Busy || _liningField.Busy) { _pendingMs += MsSince(t0); return; }
            _fieldCorners.Clear(); _fieldCorners.AddRange(_pFieldCorners); _fieldFronts.Clear(); _fieldFronts.AddRange(_pFieldFronts); _fieldIds.Clear(); _fieldIds.AddRange(_pFieldIds);
            _liningCorners.Clear(); _liningCorners.AddRange(_pLiningCorners); _liningFronts.Clear(); _liningFronts.AddRange(_pLiningFronts); _liningIds.Clear(); _liningIds.AddRange(_pLiningIds);
            _liningTri.Clear(); _liningTri.AddRange(_pLiningTri);
            UseMaster();
            foreach (FieldMesh fm in _master) { bool[] keep = fm.InBox; fm.InBox = fm.InBoxNext; fm.InBoxNext = keep; }
            _field.Schedule(_fieldCorners, _fieldFronts, _pendingBox, _fieldIds, _fieldVertices);
            _buildingBox = _pendingBox;
            _liningField.Schedule(_liningCorners, _liningFronts, _pendingBox, _liningIds, _liningVertices);
            _liningSeen = LiningMeshVersion();
            KeepLining();
            // The blends as the gather began: a change since builds the field again.
            _fieldBlend = _pendingBlend; _fieldFrame = Time.frameCount; _fieldBuilds++; _fieldAheadBuilds++;
            _pendingOn = false;
            if (_pendingLeft) _fieldLeftBuilds++;
            _pendingMs += MsSince(t0);
            Debug.Log("[Surgeo] Lap surgeon: static field for a new box round the bodies built in the background (" + _fieldAheadBuilds + " so far, " + _fieldLeftBuilds + " after the bodies left the box, " + _fieldBlendSliced + " started as the blends changed), " + (_fieldCorners.Count / 3) + " organ triangles, " + (_liningCorners.Count / 3) + " of the lining, gathered in " + _pendingMs.ToString("0") + " ms over " + _pendingFrames + " frames.");
        }

        /// <summary>The triangles first found, at their corners' places now; false when a mesh is gone or has another vertex count.</summary>
        bool FieldTrianglesNow(bool liningOnly = false, Bounds? select = null)
        {
            if (!liningOnly) { _fieldCorners.Clear(); _fieldFronts.Clear(); _fieldIds.Clear(); }
            _liningCorners.Clear(); _liningFronts.Clear(); _liningIds.Clear(); _liningTri.Clear();
            var verts = _fieldVerts;
            foreach (FieldMesh fm in _fieldMeshes)
            {
                if (liningOnly && !fm.Lining) continue;
                List<Vector3> corners = fm.Lining ? _liningCorners : _fieldCorners, fronts = fm.Lining ? _liningFronts : _fieldFronts;
                List<int> ids = fm.Lining ? _liningIds : _fieldIds;
                Mesh m = fm.Filter != null ? fm.Filter.sharedMesh : null;
                if (m == null || !m.isReadable || m.vertexCount != fm.VertexCount) return false;
                if (!BurstGather) m.GetVertices(verts);
                Matrix4x4 toWorld = fm.Filter.transform.localToWorldMatrix;
                // A new selection (the box chosen now) is kept per triangle, so the lining's own rebuilds take the same ones.
                if (select.HasValue && (fm.InBox == null || fm.InBox.Length != fm.Sides.Count)) fm.InBox = new bool[fm.Sides.Count];
                if (BurstGather)
                {
                    _gather.Gather(m, toWorld, fm.Corners, fm.Sides, fm.Tri, fm.Offset, fm.InBox, select, select.HasValue ? fm.InBox : null, corners, fronts, ids, fm.Lining ? _liningTri : null);
                    continue;
                }
                bool[] inBox = select.HasValue ? null : fm.InBox;
                for (int i = 0; i < fm.Sides.Count; i++)
                {
                    // Out of the box (kept selection): skipped before its corners are worked out (the lining's own rebuilds
                    // went over every triangle of the whole cavity's lining, 37.6 ms a time, p90 step 17).
                    if (inBox != null && !inBox[i]) continue;
                    Vector3 a = toWorld.MultiplyPoint3x4(verts[fm.Corners[3 * i]]), b = toWorld.MultiplyPoint3x4(verts[fm.Corners[3 * i + 1]]), c = toWorld.MultiplyPoint3x4(verts[fm.Corners[3 * i + 2]]);
                    if (select.HasValue)
                    {
                        Bounds sb = select.Value;
                        Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)), hi = Vector3.Max(a, Vector3.Max(b, c));
                        fm.InBox[i] = !(hi.x < sb.min.x || lo.x > sb.max.x || hi.y < sb.min.y || lo.y > sb.max.y || hi.z < sb.min.z || lo.z > sb.max.z);
                    }
                    if (fm.InBox != null && !fm.InBox[i]) continue;
                    Vector3 n = Vector3.Cross(b - a, c - a);
                    if (n.sqrMagnitude < 1e-20f) continue;
                    n /= n.magnitude;
                    corners.Add(a); corners.Add(b); corners.Add(c);
                    fronts.Add(n * fm.Sides[i]);
                    if (fm.Lining) _liningTri.Add(fm.Tri[i]);
                    ids.Add(fm.Offset + fm.Corners[3 * i]); ids.Add(fm.Offset + fm.Corners[3 * i + 1]); ids.Add(fm.Offset + fm.Corners[3 * i + 2]);
                }
            }
            return true;
        }

        /// <summary>The static fields' values (m; negative inside an organ or behind the lining) at a world point; NaN where none.</summary>
        public (float organs, float lining) FieldAt(Vector3 w)
        {
            float o = float.NaN, l = float.NaN;
            if (_field != null && _field.SampleAt(w, out float d)) o = d;
            if (_liningField != null && _liningField.SampleAt(w, out float e)) l = e;
            return (o, l);
        }

        /// <summary>
        /// The lining triangles nearest a world point, worked out over every triangle the lining field was built from: the
        /// nearest one, its distance, the side its front puts the point on, and the triangles within 0.2 mm of that distance
        /// by side (to compare with the field's value and the probe's).
        /// </summary>
        public string LiningExplain(Vector3 w)
        {
            int n = _liningCorners.Count / 3;
            if (n == 0 || _liningFronts.Count != n) return "";
            float best = float.MaxValue; int bt = -1;
            var dists = _explainDists;
            if (dists.Length < n) dists = _explainDists = new float[n];
            for (int t = 0; t < n; t++)
            {
                Vector3 q = ClosestOnTriangle(w, _liningCorners[3 * t], _liningCorners[3 * t + 1], _liningCorners[3 * t + 2]);
                float d = (w - q).magnitude;
                dists[t] = d;
                if (d < best) { best = d; bt = t; }
            }
            int front = 0, back = 0, probeAgainst = 0, probeAlong = 0, probeNot = 0, gasAlong = 0, gasAgainst = 0, gasNone = 0;
            Vector3 sum = Vector3.zero, probeSum = Vector3.zero;
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            bool tris = _liningTri.Count == n;
            for (int t = 0; t < n; t++)
            {
                if (dists[t] > best + 0.0002f) continue;
                Vector3 a = _liningCorners[3 * t], b = _liningCorners[3 * t + 1], c = _liningCorners[3 * t + 2];
                Vector3 q = ClosestOnTriangle(w, a, b, c);
                float s = Vector3.Dot(w - q, _liningFronts[t]);
                if (s >= 0f) front++; else back++;
                sum += _liningFronts[t];
                Vector3 wn = Vector3.Cross(b - a, c - a); wn /= Mathf.Max(1e-30f, wn.magnitude);
                if (tris && _liningFront.TryGetValue(_liningTri[t], out sbyte pf)) { if (pf > 0) probeAlong++; else probeAgainst++; probeSum += wn * pf; }
                else probeNot++;
                int g = clear != null ? GasSide(clear, (a + b + c) / 3f, wn) : 0;
                if (g > 0) gasAlong++; else if (g < 0) gasAgainst++; else gasNone++;
            }
            Vector3 qb = ClosestOnTriangle(w, _liningCorners[3 * bt], _liningCorners[3 * bt + 1], _liningCorners[3 * bt + 2]);
            float sb = Vector3.Dot(w - qb, _liningFronts[bt]);
            float ss = Vector3.Dot(w - qb, sum);
            string mesh = "";
            foreach (FieldMesh fm in _fieldMeshes) if (fm.Lining && fm.Filter != null) mesh = fm.Filter.name;
            return "; over the lining field's " + n + " triangles (of " + mesh + ") the nearest is " + bt + " (" + _liningCorners[3 * bt].ToString("F4") + " " + _liningCorners[3 * bt + 1].ToString("F4") + " " + _liningCorners[3 * bt + 2].ToString("F4") + ", front " + _liningFronts[bt].ToString("F3") + ") at " + (best * 1000f).ToString("0.0") + " mm, on its " + (sb >= 0f ? "front" : "back") +
                   ", within 0.2 mm of that " + front + " put it in front and " + back + " behind (their summed fronts: " + (ss >= 0f ? "front" : "behind") + "); the surgeon's fronts for them (the probe's): along their winding " + probeAlong + ", against " + probeAgainst + ", not asked " + probeNot +
                   " (summed: " + (Vector3.Dot(w - qb, probeSum) >= 0f ? "front" : "behind") + "); the gas now along their winding " + gasAlong + ", against " + gasAgainst + ", on neither side " + gasNone;
        }

        float[] _explainDists = new float[0];

        [Tooltip("The lining field is built again from the drawn lining (its dents and pushes) at most every this many frames, in the background.")]
        public int LiningFieldEvery = 3;
        int _liningSeen = int.MinValue, _liningFrame, _liningBuilds;
        // Frames the lining field was not built again: not built yet, building, too soon, its mesh unchanged, a mesh gone or another vertex count, no triangle moved.
        readonly int[] _liningWhy = new int[6];
        long _liningCubes;
        double _liningGatherMs;
        readonly List<Vector3> _liningPrev = new List<Vector3>(1 << 14);

        void KeepLining() { _liningPrev.Clear(); _liningPrev.AddRange(_liningCorners); if (BurstGather) _gather.Keep(_liningCorners); }

        /// <summary>True when inner lies inside box by at least reach on every side.</summary>
        static bool Inside(Bounds box, Bounds inner, float reach)
        {
            Vector3 lo = box.min + Vector3.one * reach, hi = box.max - Vector3.one * reach;
            return inner.min.x >= lo.x && inner.min.y >= lo.y && inner.min.z >= lo.z && inner.max.x <= hi.x && inner.max.y <= hi.y && inner.max.z <= hi.z;
        }

        readonly List<Bounds> _liningMoved = new List<Bounds>();

        [Tooltip("A lining triangle counts as moved for the lining field when a corner moved more than this (m) since the field was last built round it (every eased vertex counted, the box round them was half the grid, p27).")]
        public float LiningMoveStep = 0.0002f;

        /// <summary>
        /// The lining triangles that moved more than LiningMoveStep since the field was last built round them: their old and
        /// new places into _liningMoved, and their kept places made the new ones. True when any (all, when the count changed).
        /// </summary>
        bool MovedLining()
        {
            _liningMoved.Clear();
            if (BurstGather)
            {
                if (_gather.Moved(_liningCorners, LiningMoveStep, _liningMoved, out bool changed)) return true;
                if (!changed) return false;
            }
            if (_liningPrev.Count != _liningCorners.Count) { _liningMoved.Add(_fieldBox); KeepLining(); return true; }
            float step2 = LiningMoveStep * LiningMoveStep;
            for (int k = 0; k < _liningCorners.Count; k += 3)
            {
                Vector3 a = _liningCorners[k], b = _liningCorners[k + 1], c = _liningCorners[k + 2];
                Vector3 pa = _liningPrev[k], pb = _liningPrev[k + 1], pc = _liningPrev[k + 2];
                if ((a - pa).sqrMagnitude <= step2 && (b - pb).sqrMagnitude <= step2 && (c - pc).sqrMagnitude <= step2) continue;
                var box = new Bounds(a, Vector3.zero);
                box.Encapsulate(b); box.Encapsulate(c); box.Encapsulate(pa); box.Encapsulate(pb); box.Encapsulate(pc);
                _liningMoved.Add(box);
                _liningPrev[k] = a; _liningPrev[k + 1] = b; _liningPrev[k + 2] = c;
            }
            return _liningMoved.Count > 0;
        }

        static string Mm(float m) => (m * 1000f).ToString("0.0");

        static readonly bool TraceShake = TraceSpec != null && TraceSpec.EndsWith(":shake", StringComparison.Ordinal);
        readonly Dictionary<SoftBodyObject, (Vec3[] prev, Vec3[] prev2, int history)> _shake = new Dictionary<SoftBodyObject, (Vec3[], Vec3[], int)>();

        void TraceShakes()
        {
            foreach (SoftBodyObject s in _fieldBodies)
            {
                if (s == null || s.State == null || !s.name.StartsWith(TraceBody, StringComparison.Ordinal)) continue;
                SoftBodyState st = s.State;
                int n = st.ParticleCount;
                if (!_shake.TryGetValue(s, out var h) || h.prev.Length != n) h = (new Vec3[n], new Vec3[n], 0);
                int worst = -1, count = 0;
                float most = 0.002f;
                for (int i = 0; i < n; i++)
                {
                    Vec3 p = st.Positions[i];
                    if (h.history >= 2)
                    {
                        Vec3 a = p - h.prev[i] - (h.prev[i] - h.prev2[i]);
                        float c = MathF.Sqrt(a.x * a.x + a.y * a.y + a.z * a.z);
                        if (c > 0.002f) count++;
                        if (c > most) { most = c; worst = i; }
                    }
                    h.prev2[i] = h.prev[i];
                    h.prev[i] = p;
                }
                h.history = Math.Min(h.history + 1, 2);
                _shake[s] = h;
                if (worst >= 0)
                {
                    // Its last two moves (world, mm): which way it goes and comes back.
                    Matrix4x4 m = s.SimToWorld;
                    Vector3 p0 = m.MultiplyPoint3x4(CoreConvert.ToVector3(h.prev[worst])), p1 = m.MultiplyPoint3x4(CoreConvert.ToVector3(h.prev2[worst]));
                    Vector3 moved = (p0 - p1) * 1000f;
                    Debug.Log("[Surgeo] Shake trace, step " + (PhaseIndex + 1) + " at " + Time.time.ToString("0.00") + " s, " + s.name + ": " + count + " particles changed motion by over 2 mm; " +
                              ExplainParticle(s, worst, "particle " + worst + " by " + Mm(most) + " mm") + "; moved (" + moved.x.ToString("0.0") + ", " + moved.y.ToString("0.0") + ", " + moved.z.ToString("0.0") + ") mm this frame.");
                }
            }
        }

        /// <summary>
        /// The particle deepest past its as built depth in the lining field (or the organs' field): both fields there (value,
        /// gradient, and the angle between the two ways out), its mass, and every hold on it (owner, compliance, how far its
        /// target lies and how deep that is in each field): what keeps a particle in that the field reads deep.
        /// </summary>
        string ExplainDeep(SoftBodyObject s, bool lining)
        {
            StaticFieldBinding fb = lining ? s.StaticLiningField : s.StaticField;
            float ex = 0f;
            int q = fb != null ? fb.Deepest(s.State, out ex) : -1;
            if (q < 0) return "none";
            return ExplainParticle(s, q, "particle " + q + (lining ? " behind the lining " : " in the organs ") + Mm(ex) + " mm past as built");
        }

        /// <summary>A particle in both fields (value, as built, gradient), its mass and every hold on it, after head.</summary>
        string ExplainParticle(SoftBodyObject s, int q, string head)
        {
            var st = s.State;
            Matrix4x4 toWorld = s.SimToWorld;
            Vector3 w = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(st.Positions[q]));
            var sb = new System.Text.StringBuilder();
            sb.Append(head).Append(" at (").Append(w.x.ToString("0.0000")).Append(", ").Append(w.y.ToString("0.0000")).Append(", ").Append(w.z.ToString("0.0000")).Append(')');
            float od = 0f, ld = 0f;
            Vector3 og = Vector3.zero, lg = Vector3.zero;
            bool oi = s.StaticField != null && s.StaticField.At(w, out od, out og);
            bool li = s.StaticLiningField != null && s.StaticLiningField.At(w, out ld, out lg);
            sb.Append("; organs ").Append(oi ? Mm(od) + " mm (as built " + Mm(-s.StaticField.BaseOf(q)) + ", gradient " + og.magnitude.ToString("0.00") + ")" : "outside");
            sb.Append(", lining ").Append(li ? Mm(ld) + " mm (as built " + Mm(-s.StaticLiningField.BaseOf(q)) + ", gradient " + lg.magnitude.ToString("0.00") + ")" : "outside");
            if (oi && li && og.sqrMagnitude > 1e-12f && lg.sqrMagnitude > 1e-12f)
                sb.Append(", ways out ").Append(Vector3.Angle(og, lg).ToString("0")).Append(" degrees apart");
            sb.Append("; inverse mass ").Append(st.InvMass[q].ToString("0.###"));
            var items = st.Attachments.Items;
            int holds = 0;
            for (int k = 0; k < st.Attachments.Count; k++)
            {
                if (items[k].Particle != q) continue;
                holds++;
                Vector3 t = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(items[k].Target));
                sb.Append("; hold o").Append(items[k].Owner).Append(' ').Append(items[k].Mode).Append(' ').Append(items[k].Compliance.ToString("0e0"))
                  .Append(" target ").Append(Mm((t - w).magnitude)).Append(" mm off");
                if (s.StaticField != null && s.StaticField.At(t, out float tod, out _)) sb.Append(", organs ").Append(Mm(tod));
                if (s.StaticLiningField != null && s.StaticLiningField.At(t, out float tld, out _)) sb.Append(", lining ").Append(Mm(tld));
            }
            if (holds == 0) sb.Append("; no holds");
            return sb.ToString();
        }

        string LiningMeshName()
        {
            int n = 0;
            string first = "none";
            foreach (FieldMesh fm in _fieldMeshes)
            {
                if (!fm.Lining) continue;
                if (n++ == 0) first = fm.Filter != null ? fm.Filter.name + " (" + (fm.Filter.sharedMesh != null ? fm.Filter.sharedMesh.name : "no mesh") + ")" : "gone";
            }
            return first + (n > 1 ? " and " + (n - 1) + " more" : "");
        }

        /// <summary>The drawn lining's mesh and its write count, as one number (changes when a dent or a push writes it).</summary>
        int LiningMeshVersion()
        {
            foreach (FieldMesh fm in _fieldMeshes)
            {
                if (!fm.Lining || fm.Filter == null) continue;
                Mesh m = fm.Filter.sharedMesh;
                return m != null ? m.GetInstanceID() * 7919 + MeshBlend.VersionOf(m) : 0;
            }
            return 0;
        }
        // Per lining field triangle, its index in the lining mesh's triangle list (the key LiningFront keeps it by).
        readonly List<int> _liningTri = new List<int>(1 << 12);

        static Vector3 ClosestOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a;
            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
            Vector3 cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return c;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
            float den = 1f / (va + vb + vc);
            return a + ab * (vb * den) + ac * (vc * den);
        }

        protected virtual void OnDestroy()
        {
            _field?.Dispose();
            _gather.Dispose();
            _field = null;
            _liningField?.Dispose();
            _baked?.Dispose();
            _liningField = null;
        }

        int _fieldFrames, _fieldMoves, _liningMoves, _fieldSeams, _liningSeams, _fieldPhase = -1;

        /// <summary>The particles the field moved out (the last physics step of each frame, summed) and its builds, logged per surgeon step.</summary>
        void CountField()
        {
            if (PhaseIndex != _fieldPhase)
            {
                if (_fieldFrames > 0) Debug.Log("[Surgeo] Static field, step " + (_fieldPhase + 1) + ": particle moves out in the last physics step of each frame " + _fieldMoves + " (of the organs) and " + _liningMoves + " (of the lining) over " + _fieldFrames +
                                                " frames (of them at a sign seam, the way out from the unsigned distance: " + _fieldSeams + " and " + _liningSeams + ")" +
                                                "; built again " + _fieldBuilds + " times (triangles " + (_fieldBuilds > 0 ? (_fieldGatherMs / _fieldBuilds).ToString("0.0") : "0") +
                                                " ms a time on the main thread, last build " + (_field != null ? _field.BuildMilliseconds.ToString("0") : "0") + " ms in the background); the lining alone built again " + _liningBuilds +
                                                " times as its drawn mesh changed (" + (_liningBuilds > 0 ? (_liningCubes / _liningBuilds).ToString() : "0") + " cubes a time; triangles " + (_liningBuilds > 0 ? (_liningGatherMs / _liningBuilds).ToString("0.0") : "0") + " ms a time on the main thread, last build " +
                                                (_liningField != null ? _liningField.BuildMilliseconds.ToString("0") : "0") + " ms in the background; frames not built: none yet " + _liningWhy[0] + ", building " + _liningWhy[1] + ", too soon " + _liningWhy[2] +
                                                ", drawn mesh unchanged " + _liningWhy[3] + ", a mesh gone or changed " + _liningWhy[4] + ", no triangle moved " + _liningWhy[5] + "; lining mesh " + LiningMeshName() + ").");
                System.Array.Clear(_liningWhy, 0, _liningWhy.Length);
                _fieldPhase = PhaseIndex; _fieldFrames = 0; _fieldMoves = 0; _liningMoves = 0; _fieldSeams = 0; _liningSeams = 0; _fieldBuilds = 0; _fieldGatherMs = 0; _liningBuilds = 0; _liningGatherMs = 0; _liningCubes = 0;
            }
            _fieldFrames++;
            // Every 30 frames: how deep the bound particles lie in each field past their as built depth (what the field
            // sees, against what the surface probe sees).
            // -surgeo-lap-particle-trace "Body name start:particle": that particle every 10 frames.
            if (TraceBody != null && _fieldFrames % 10 == 1)
                foreach (SoftBodyObject s in _fieldBodies)
                    if (s != null && s.State != null && s.name.StartsWith(TraceBody, StringComparison.Ordinal) && TraceParticle >= 0 && TraceParticle < s.State.ParticleCount)
                        Debug.Log("[Surgeo] Particle trace, step " + (PhaseIndex + 1) + " at " + Time.time.ToString("0.00") + " s, " + s.name + ": " + ExplainParticle(s, TraceParticle, "particle " + TraceParticle) + ".");
            // "Body name start:shake": every frame, the body's particle whose motion changed most from the frame before,
            // when by over 2 mm, and how many did (what the clip audit counts as a drawn jump, in the particles).
            if (TraceBody != null && TraceShake) TraceShakes();
            if (_fieldFrames % 30 == 1)
                foreach (SoftBodyObject s in _fieldBodies)
                {
                    if (s == null || s.State == null) continue;
                    float oRaw = 0f, oBase = 0f, lRaw = 0f, lBase = 0f;
                    var o = s.StaticField != null ? s.StaticField.Look(s.State, out oRaw, out oBase) : (0, 0f, 0);
                    var l = s.StaticLiningField != null ? s.StaticLiningField.Look(s.State, out lRaw, out lBase) : (0, 0f, 0);
                    if (o.Item1 > 0 || l.Item1 > 0 || _fieldFrames % 300 == 1)
                        Debug.Log("[Surgeo] Static field look, step " + (PhaseIndex + 1) + " at " + Time.time.ToString("0.0") + " s, " + s.name + ": past 3 mm deeper than as built in the organs " + o.Item1 +
                                  " (most " + (o.Item2 * 1000f).ToString("0.0") + " mm, with no mass " + o.Item3 + "), behind the lining " + l.Item1 + " (most " + (l.Item2 * 1000f).ToString("0.0") + " mm, with no mass " + l.Item3 + "); deepest whatever as built: organs " +
                                  (oRaw * 1000f).ToString("0.0") + " mm (as built " + (oBase * 1000f).ToString("0.0") + "), lining " + (lRaw * 1000f).ToString("0.0") + " mm (as built " + (lBase * 1000f).ToString("0.0") + ").");
                    if (o.Item1 > 0 || l.Item1 > 0) Debug.Log("[Surgeo] Static field deepest, step " + (PhaseIndex + 1) + ", " + s.name + ": " + ExplainDeep(s, l.Item1 > 0) + ".");
                }
            foreach (SoftBodyObject s in _fieldBodies)
            {
                if (s != null && s.StaticField != null && s.StaticField.Stats.IsCreated) _fieldMoves += s.StaticField.Stats[0];
                if (s != null && s.StaticLiningField != null && s.StaticLiningField.Stats.IsCreated) { _liningMoves += s.StaticLiningField.Stats[0]; _liningSeams += s.StaticLiningField.Stats[1]; }
                if (s != null && s.StaticField != null && s.StaticField.Stats.IsCreated) _fieldSeams += s.StaticField.Stats[1];
            }
        }

        void RefreshStaticContacts()
        {
            if (_staticContacts.Count == 0 || Director == null || Director.Clearance == null) return;
            // The joined particles as the scene is built (before the gas moves the anatomy), as soon as the bodies are ready.
            // (Found after the gas, the gall bladder's part the gas had moved the liver onto counted as joined and stayed
            // 4 mm in it, c32.)
            if ((Director.Insufflation == null || Director.Insufflation.Weight <= 0f) && Director.Clearance.Static.Count > 0)
                foreach (var kv in _staticContacts)
                    if (kv.Key != null && kv.Value != null && kv.Value.Joined == null && kv.Key.State != null)
                    {
                        var organs = new List<string>();
                        kv.Value.Joined = JoinedToStatic(kv.Key) ? JoinedAsBuilt(kv.Key, Director.Clearance, organs) : ExemptInsideAsBuilt(kv.Key) ? JoinedAsBuilt(kv.Key, Director.Clearance, organs, ExemptSkin) : new bool[kv.Key.State.ParticleCount];
                        BlendFollow follow = kv.Key.GetComponent<BlendFollow>();
                        // The joined particles are held where they are built, in the organ they go on into (the organ's
                        // blends move them with it): kept out of the contact and held only by the body's soft rest support,
                        // they sank: the soft ileum 9 mm deeper into the bowel it joins and pulled its neighbours with it (l42).
                        int embedded = EmbedJoined && JoinedToStatic(kv.Key) ? Embed(kv.Key, kv.Value.Joined, ContinuesStatic(kv.Key, organs) ? EmbedCollar : 0f) : 0;
                        if (follow != null)
                        {
                            if (embedded > 0 && _embedOwner.TryGetValue(kv.Key, out int eo) && !follow.Owners.Contains(eo)) follow.Owners.Add(eo);
                            follow.Only = organs;
                            follow.Ready = organs.Count > 0;
                            if (!follow.Ready) follow.enabled = false;
                        }
                    }
            // The whole cavity's triangles for the first fields, from when the gas is known (FieldFirstAhead).
            if (FieldOn && FieldFirstAhead && FieldAhead && !_masterReady && (_field == null || !_field.Ready) && Director.Clearance.GasKnown && (CameraPort == null || CameraPort.Insertion < 0.999f))
                GatherMaster(Director.Clearance, PendingBudgetMs);
            if (FieldOn && FieldBaked && _baked == null && !FieldWait && Director.Clearance.Static.Count > 0 && SurgeoCommandLine.Has("-surgeo-dissect-world"))
            {
                long lb0 = FrameCost.Begin();
                LoadBaked(Director.Clearance);
                FrameCost.End("Lap surgeon: baked fields read", lb0);
            }
            if (CameraPort == null || CameraPort.Insertion < 0.999f) return;
            ScopeClearance clear = Director.Clearance;
            if (!clear.GasKnown) return;
            long cf0 = FrameCost.Begin();
            if (FieldOn) RefreshField(clear);
            FrameCost.End("Lap surgeon: field refresh", cf0);
            cf0 = FrameCost.Begin();
            int v = BlendVersion();
            FrameCost.End("Lap surgeon: blend version", cf0);
            bool blends = v != _contactVersion;
            // The drawn organs and lining changed shape (the shafts push them): the soft bodies meet them as drawn, read
            // again at most 10 times a second (against the shapes as built, a pushed liver went 7 mm into the gall
            // bladder: c30, where every flagged point lay 0 mm in the liver as built).
            // Every write (OrganGive moves a pressed surface at most 3 mm a frame): read 10 times a second, a push of
            // 13 mm went past the contact's reach before it was seen (c47).
            if (!blends && OrganGive.Writes != _givesSeen) blends = true;
            if (blends) { _givesSeen = OrganGive.Writes; _givesAt = Time.time; }
            long cost = FrameCost.Begin();
            foreach (var kv in _staticContacts)
            {
                if (kv.Key == null || kv.Value == null) continue;
                // Again when the blends moved the meshes, or the body left the middle of its region by 3 cm.
                Bounds body = kv.Key.WorldBounds;
                if (!blends && _contactRegion.TryGetValue(kv.Key, out Bounds had) && (body.center - had.center).sqrMagnitude < 0.03f * 0.03f &&
                    had.Contains(body.min) && had.Contains(body.max)) continue;
                // A body still in its region keeps it when only the blends moved the meshes: the static contact then keeps
                // the same triangles and its grid (made again for every new region, 27,522 triangles for the gall bladder,
                // run p7).
                Bounds region;
                if (_contactRegion.TryGetValue(kv.Key, out Bounds kept) && (body.center - kept.center).sqrMagnitude < 0.03f * 0.03f &&
                    kept.Contains(body.min) && kept.Contains(body.max)) region = kept;
                else { region = body; region.Expand(2f * 0.05f); }
                _contactRegion[kv.Key] = region;
                if (FieldOnly && FieldOn) { if (kv.Value.StaticSurfaces == null || kv.Value.StaticSurfaces.Length > 0) kv.Value.SetStatic(new SoftBodySurfaceContact.StaticSurface[0], region); continue; }
                if (kv.Value.Joined == null) kv.Value.Joined = JoinedToStatic(kv.Key) ? JoinedAsBuilt(kv.Key, clear, null) : ExemptInsideAsBuilt(kv.Key) ? JoinedAsBuilt(kv.Key, clear, null, ExemptSkin) : new bool[kv.Key.State.ParticleCount];
                kv.Value.SetStatic(StaticNear(kv.Key, clear, kv.Value.StaticBackReach, region), region);
            }
            _contactVersion = v;
            int told = _liningSides[0] + _liningSides[2];
            if (told > 0 && !_liningLogged)
            {
                _liningLogged = true;
                Debug.Log("[Surgeo] Lap surgeon: static contact with the lining: " + _liningSides[2] + " triangles with the gas along their normal, " + _liningSides[0] + " against it, " + _liningSides[1] + " two sided (no gas near, or gas on both sides).");
            }
            FrameCost.End("Lap static contacts", cost);
        }

        readonly Dictionary<SoftBodyObject, Bounds> _contactRegion = new Dictionary<SoftBodyObject, Bounds>();

        [Tooltip("The particles of a body that lie in an organ as built (where it goes on into it) are held at their place (-surgeo-lap-no-embed to leave them to the rest support).")]
        public bool EmbedJoined = true;
        [Tooltip("Where a soft body goes on into a static part of the same organ (the soft ileum into the static ileum), the particles this far (m, at rest) round the joined ones are held too.")]
        public float EmbedCollar = 0.006f;

        /// <summary>True when the body goes on into a static part of the same organ (their names without the catalog id are the same).</summary>
        static bool ContinuesStatic(SoftBodyObject body, List<string> organs)
        {
            if (body == null || organs == null) return false;
            string Bare(string n) => System.Text.RegularExpressions.Regex.Replace(n, @"\bFJ\d+\b", "").Trim();
            string own = Bare(body.name);
            foreach (string o in organs) if (own.Length > 0 && Bare(o) == own) return true;
            return false;
        }
        readonly Dictionary<SoftBodyObject, int> _embedOwner = new Dictionary<SoftBodyObject, int>();

        /// <summary>Holds each joined particle at its rest place (stiff, under an owner of the body's own); returns how many.</summary>
        int Embed(SoftBodyObject body, bool[] joined, float collar)
        {
            if (body == null || body.State == null || joined == null) return 0;
            if (!_embedOwner.TryGetValue(body, out int owner)) _embedOwner[body] = owner = GrabOwnerIds.Next();
            // These holds tie a particle into the organ it goes on into on purpose: the solver does not put their targets out.
            if (!body.AnatomyTieOwners.Contains(owner)) body.AnatomyTieOwners.Add(owner);
            body.RemoveAttachments(owner);
            SoftBodyState s = body.State;
            Matrix4x4 m = body.SimToWorld;
            int n = 0;
            // A collar round the joined particles too (EmbedCollar): the soft tube bends a little way from the static one
            // it goes on into, not at its very end, where its wall crossed the static tube's (the soft ileum 4 to 5 mm in
            // the static one at the joint as the grasper drew it aside, l44).
            bool[] hold = joined;
            if (collar > 0f)
            {
                hold = (bool[])joined.Clone();
                Vec3[] rp = s.RestPositions ?? s.Positions;
                float c2 = collar * body.WorldToSimScale;
                c2 *= c2;
                var cells = new Dictionary<long, List<int>>();
                float cell = Mathf.Max(1e-4f, collar * body.WorldToSimScale), inv = 1f / cell;
                for (int i = 0; i < joined.Length && i < s.ParticleCount; i++)
                {
                    if (!joined[i]) continue;
                    long k = CellKey(Mathf.FloorToInt(rp[i].x * inv), Mathf.FloorToInt(rp[i].y * inv), Mathf.FloorToInt(rp[i].z * inv));
                    if (!cells.TryGetValue(k, out var list)) cells[k] = list = new List<int>(8);
                    list.Add(i);
                }
                for (int i = 0; i < s.ParticleCount && i < hold.Length; i++)
                {
                    if (hold[i]) continue;
                    int cx = Mathf.FloorToInt(rp[i].x * inv), cy = Mathf.FloorToInt(rp[i].y * inv), cz = Mathf.FloorToInt(rp[i].z * inv);
                    for (int x = cx - 1; x <= cx + 1 && !hold[i]; x++)
                        for (int y = cy - 1; y <= cy + 1 && !hold[i]; y++)
                            for (int z = cz - 1; z <= cz + 1 && !hold[i]; z++)
                            {
                                if (!cells.TryGetValue(CellKey(x, y, z), out var list)) continue;
                                foreach (int j in list) if ((rp[i] - rp[j]).LengthSq <= c2) { hold[i] = true; break; }
                            }
                }
            }
            // A joined particle in an organ no blend moves is fixed where it is built (no mass: no contact moves it either;
            // held by an attachment, the colon's contact pushed a mesoappendix root particle out of the colon's back and
            // 9 mm behind the lining, l50). In an organ a blend moves (the static ileum the tilt slides) it is held by an
            // attachment, which BlendFollow moves with the organ.
            HashSet<string> blended = BlendedOrganNames();
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            int fixedCount = 0;
            for (int i = 0; i < hold.Length && i < s.ParticleCount; i++)
            {
                if (!hold[i]) continue;
                Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions != null && i < s.RestPositions.Length ? s.RestPositions[i] : s.Positions[i]));
                string o = clear != null && joined[i] ? clear.OrganAt(rest) : "";
                if (o.Length > 0 && !blended.Contains(o) && s.RestPositions != null && i < s.RestPositions.Length)
                {
                    s.InvMass[i] = 0f;
                    s.Positions[i] = s.RestPositions[i];
                    s.PrevPositions[i] = s.RestPositions[i];
                    fixedCount++;
                }
                else body.AddAttachment(i, rest, 1e-5f, 1f, owner, 0f);
                n++;
            }
            if (n > 0) Debug.Log("[Surgeo] Lap surgeon: " + body.name + ": " + n + " joined particles held at their place in the organ they go on into (" + fixedCount + " fixed, in organs no blend moves).");
            return n;
        }

        /// <summary>The names of the static meshes the blends move (the gas, the table tilt, the organ moves).</summary>
        HashSet<string> BlendedOrganNames()
        {
            var set = new HashSet<string>();
            if (Director == null) return set;
            void Add(MeshBlend b) { if (b == null) return; foreach (MeshBlend.Entry e in b.Entries) if (e.Filter != null) set.Add(e.Filter.name); }
            Add(Director.Insufflation);
            Add(Director.TableTilt);
            foreach (MeshBlend b in Director.Moves) Add(b);
            return set;
        }

        /// <summary>The particles that lie inside a closed organ as the scene is built (where the body is joined to an organ: the appendix's base in the caecum, the ileum's ends in the bowel next to them).</summary>
        /// <summary>For an exempt body (ExemptInsideAsBuilt): its particles nearer than this (m) to a static surface as built are left out of the contact too (the contact keeps a particle about its radius and half its triangles' thickness off them).</summary>
        public float ExemptSkin = 0.0023f;
        /// <summary>Radius (m) round a grasp where the body's rest support lets go (0: it keeps holding).</summary>
        public float GraspSupportRelease = 0f;
        /// <summary>Experiment (-surgeo-lap-no-lining-contact): the soft bodies do not collide with the lining.</summary>
        public static bool NoLiningContact => SurgeoCommandLine.Has("-surgeo-lap-no-lining-contact");

        /// <summary>Whether the body meets the lining in its own step (a case may leave the lining to the static boundary alone for a body: one boss there).</summary>
        protected virtual bool LiningContactFor(SoftBodyObject body) => true;

        static bool[] JoinedAsBuilt(SoftBodyObject body, ScopeClearance clear, List<string> organs, float near = 0f)
        {
            if (body == null || body.State == null) return null;
            int n = body.State.ParticleCount, joined = 0;
            var into = new bool[n];
            // OrganAt reads the field without building it (it was read before anything had: every particle came out
            // free, the appendix's base and the ileum's ends were pushed out of the bowel they join, l35).
            clear.StaticSurfaceDistance(body.GetParticleWorldPosition(0), 0.001f);
            for (int i = 0; i < n; i++)
            {
                string o = clear.OrganAt(body.GetParticleWorldPosition(i));
                into[i] = o.Length > 0 || (near > 0f && clear.StaticSurfaceDistance(body.GetParticleWorldPosition(i), near) < near);
                if (into[i]) { joined++; if (organs != null && !organs.Contains(o)) organs.Add(o); }
            }
            Debug.Log("[Surgeo] Lap surgeon: " + body.name + ": " + joined + " of " + n + " particles lie in an organ as built" + (near > 0f ? " or within " + (near * 1000f).ToString("0.0") + " mm of one" : "") + " (held back from the static contact until they move 1.5 mm; " + (organs != null && organs.Count > 0 ? string.Join(", ", organs) : "none") + "); the rest meet it always.");
            return into;
        }
        readonly int[] _liningSides = new int[3];
        int _givesSeen = -1;
        float _givesAt = -1f;
        bool _liningLogged;

        int BlendVersion()
        {
            int Q(MeshBlend m) => m != null ? Mathf.RoundToInt(m.Weight * 40f) : 0;
            int h = Q(Director.Insufflation) * 41 + Q(Director.TableTilt);
            foreach (MeshBlend m in Director.Moves) h = h * 41 + Q(m);
            return h;
        }

        SoftBodySurfaceContact.StaticSurface[] StaticNear(SoftBodyObject body, ScopeClearance clear, float most, Bounds near)
        {
            Vector3 centre = body.WorldBounds.center;
            var list = new List<SoftBodySurfaceContact.StaticSurface>();
            for (int i = 0; i < clear.Static.Count; i++)
            {
                MeshFilter f = clear.Static[i];
                if (f == null || !f.gameObject.activeInHierarchy) continue;
                Renderer r = f.GetComponent<Renderer>();
                if (r != null && !r.bounds.Intersects(near)) continue;
                // As drawn: with the pushes off the shafts (the soft bodies are pushed with the organ, not into it).
                Mesh m = f.sharedMesh;
                if (m == null || !m.isReadable) continue;
                if (i == 0 && (NoLiningContact || !LiningContactFor(body))) continue;
                if (i == 0)
                {
                    // The lining, triangle by triangle: its front is the side the gas is on (it has no one winding:
                    // 6 of its 300 triangles in the field told a side from the field's lining, c29), else the side the
                    // body's middle is on (the body lies in the cavity: two sided where no gas was near, the lining the
                    // shafts pushed went 14 to 18 mm over the gall bladder, c36).
                    // It reaches LiningBackReach behind (the wall is thick: a particle of the ileocaecal junction that got 9 mm
                    // behind it, past the 8 mm the organs reach, stayed there, l44).
                    float liningMost = Mathf.Max(most, LiningBackReach);
                    list.Add(new SoftBodySurfaceContact.StaticSurface { Mesh = m, Transform = f.transform, OneSided = true, BackReach = liningMost, Front = (c, n) => { int g = GasSide(clear, c, n); _liningSides[g + 1]++; if (g == 0) g = LiningNoGas == 0 ? 1 : (Vector3.Dot(n, centre - c) >= 0f ? 1 : -1); return g; }, ReachAt = (c, n) => TissueBehind(clear, c, n, liningMost) });
                    continue;
                }
                var side = SideOf(f, m, clear, most, false);
                // A mesh buried in others (a vessel in the liver) has no gas beside it: the body meets the outer one first.
                if (!side.exposed) continue;
                // (Faces against another organ are kept: told by the field, 5 mm out, the liver's faces with the duodenum or a
                // portal vein a few mm in front were left out too, and the gall bladder sank into the liver there, c47.)
                list.Add(new SoftBodySurfaceContact.StaticSurface { Mesh = m, Transform = f.transform, OneSided = side.oneSided, Flip = side.flip, BackReach = side.reach, ReachAt = (c, n) => TissueBehind(clear, c, n, most) });
            }
            return list.ToArray();
        }

        /// <summary>True when the point 5 mm in front of a face lies inside another organ than its own (the face lies against that organ).</summary>
        static bool AgainstOrgan(ScopeClearance clear, Vector3 centre, Vector3 front, string own)
        {
            // In the same other organ both 3 and 6 mm in front: the organ lies right against the face (5 mm out alone took
            // faces with an organ a few millimetres off).
            Vector3 q1 = centre + front * 0.003f, q2 = centre + front * 0.006f;
            clear.StaticSurfaceDistance(q1, 0.001f);
            string o1 = clear.OrganAt(q1), o2 = clear.OrganAt(q2);
            return o1.Length > 0 && o1 != own && o1 == o2;
        }

        /// <summary>
        /// How far back (m) a one sided triangle may push a particle out: half of how deep the anatomy goes behind it
        /// (to the first gas along its back, from the clearance field, at most twice most), at most most; 0 (two sided)
        /// under 2 mm. At the liver's thin edge the far side's gas (where the gall bladder lies) is near.
        /// </summary>
        static float TissueBehind(ScopeClearance clear, Vector3 centre, Vector3 front, float most)
        {
            float vox = Mathf.Max(0.0015f, clear.Voxel), d = 1.5f * vox;
            for (; d <= 2f * most + 1e-5f; d += 0.5f * vox)
            {
                int w = clear.Where(centre - front * d);
                if (w < 0) break;
                if (w == 0) break;
            }
            float reach = Mathf.Min(most, 0.5f * d);
            return reach < 0.002f ? 0f : reach;
        }

        readonly Dictionary<int, sbyte> _liningFront = new Dictionary<int, sbyte>();

        /// <summary>
        /// The front of the lining's triangle (its first index): 1 along its winding, -1 against it; the side the gas is
        /// on when first asked, else the winding (the winding faces the gas for 98 % of the triangles that have gas near).
        /// One answer for the surface probe and the static boundary: each kept its own, asked at different times, and as
        /// the field was made again the gas side of a triangle by Calot's triangle came out the other way, so the probe
        /// read the peritoneum there 8.1 mm behind the lining and the boundary 8.1 mm in front of it (c77).
        /// </summary>
        public float LiningFront(int tri, Vector3 centre, Vector3 normal)
        {
            if (_liningFront.TryGetValue(tri, out sbyte known)) return known;
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            int g = clear != null && clear.GasKnown ? GasSide(clear, centre, normal) : 0;
            if (g == 0) g = 1;
            _liningFront[tri] = (sbyte)g;
            return g;
        }

        /// <summary>
        /// Which side of a triangle the gas is on, from the clearance field 1.5 to 6 voxels out along its normal: 1 along
        /// it, -1 against it, 0 when neither side or both (a sheet with gas on both sides, or no gas near).
        /// </summary>
        public static int GasSide(ScopeClearance clear, Vector3 centre, Vector3 normal)
        {
            float vox = Mathf.Max(0.0015f, clear.Voxel);
            for (float o = 1.5f * vox; o <= 6.01f * vox; o += 0.5f * vox)
            {
                int wf = clear.Where(centre + normal * o), wb = clear.Where(centre - normal * o);
                if (wf < 0 || wb < 0) return 0;
                bool gf = wf == 0, gb = wb == 0;
                if (gf && !gb) return 1;
                if (gb && !gf) return -1;
                if (gf) return 0;
            }
            return 0;
        }

        /// <summary>
        /// How a soft body meets a static mesh (once per mesh). An organ is one sided when its mesh is closed (at most 1 %
        /// of its edges, welded by position, used by one triangle): its winding faces out when its signed volume is
        /// positive, in when negative, and the back reach is its volume over its area (a tube's half radius, a slab's
        /// half thickness; at most StaticBackReach, and two sided under 3 mm: a particle beside a thin organ must not be
        /// pushed through it). The lining's front is the side the clearance field's lining faces (the cavity), from up
        /// to 300 of its triangles in the field. An organ whose vertices lie (90 % of them) inside another organ as built (a vessel in the
        /// liver) is left out: the body meets the outer one first. The clearance field alone could not tell the sides:
        /// the liver's surface lies within 12 mm of the lining and the other segments almost everywhere, so its samples
        /// sat on surface voxels and every liver segment came out with no side and buried (c27).
        /// </summary>
        (bool oneSided, bool flip, float reach, bool exposed) SideOf(MeshFilter f, Mesh m, ScopeClearance clear, float most, bool lining)
        {
            if (_sideOf.TryGetValue(f, out var known)) return known;
            Vector3[] v = m.vertices;
            int[] t = m.triangles;
            Matrix4x4 w = f.transform.localToWorldMatrix;
            var wv = new Vector3[v.Length];
            for (int i = 0; i < v.Length; i++) wv[i] = w.MultiplyPoint3x4(v[i]);
            // Buried: most of its vertices inside another organ as built.
            int inside = 0, looked = 0;
            for (int i = 0; i < wv.Length; i += Mathf.Max(1, wv.Length / 200))
            {
                looked++;
                string o = clear.OrganAt(wv[i]);
                if (o.Length > 0 && o != f.name) inside++;
            }
            bool exposed = lining || looked == 0 || inside < 0.9f * looked;
            bool one = false, flip = false;
            float reach = 0f;
            string why;
            if (lining)
            {
                float vox = Mathf.Max(0.0015f, clear.Voxel);
                int front = 0, back = 0, tris = t.Length / 3, tested = 0;
                // Up to 300 of its triangles in the field (most of the lining lies outside it: 4 of 300 spread over all
                // of it had told, c28).
                for (int k = 0; k < tris && tested < 300; k += Mathf.Max(1, tris / 6000))
                {
                    Vector3 a = wv[t[3 * k]], b = wv[t[3 * k + 1]], c = wv[t[3 * k + 2]];
                    Vector3 nn = Vector3.Cross(b - a, c - a);
                    if (nn.sqrMagnitude < 1e-20f) continue;
                    nn /= nn.magnitude;
                    Vector3 centre = (a + b + c) / 3f;
                    if (clear.Where(centre + nn * (1.5f * vox)) < 0 || clear.Where(centre - nn * (1.5f * vox)) < 0) continue;
                    tested++;
                    bool bf = clear.BehindLiningSide(centre + nn * (1.5f * vox)), bb = clear.BehindLiningSide(centre - nn * (1.5f * vox));
                    if (!bf && bb) front++;
                    else if (bf && !bb) back++;
                }
                int decided = front + back;
                one = decided >= 8 && Mathf.Max(front, back) >= 0.8f * decided;
                flip = one && back > front;
                reach = one ? most : 0f;
                why = "the cavity in front of " + front + " of " + tested + " of its triangles in the field, behind " + back;
            }
            else
            {
                var weld = new Dictionary<Vector3Int, int>(v.Length);
                var id = new int[wv.Length];
                for (int i = 0; i < wv.Length; i++)
                {
                    var key = new Vector3Int(Mathf.RoundToInt(wv[i].x * 1e5f), Mathf.RoundToInt(wv[i].y * 1e5f), Mathf.RoundToInt(wv[i].z * 1e5f));
                    if (!weld.TryGetValue(key, out int k)) weld[key] = k = weld.Count;
                    id[i] = k;
                }
                var edges = new Dictionary<long, int>(t.Length);
                double volume = 0.0, area = 0.0;
                for (int k = 0; k + 2 < t.Length; k += 3)
                {
                    Vector3 a = wv[t[k]], b = wv[t[k + 1]], c = wv[t[k + 2]];
                    volume += Vector3.Dot(a, Vector3.Cross(b, c)) / 6.0;
                    area += 0.5 * Vector3.Cross(b - a, c - a).magnitude;
                    for (int e = 0; e < 3; e++)
                    {
                        int p = id[t[k + e]], q = id[t[k + (e + 1) % 3]];
                        if (p == q) continue;
                        long key = p < q ? ((long)p << 32) | (uint)q : ((long)q << 32) | (uint)p;
                        edges[key] = edges.TryGetValue(key, out int used) ? used + 1 : 1;
                    }
                }
                int open = 0;
                foreach (int used in edges.Values) if (used == 1) open++;
                bool closed = edges.Count > 0 && open <= 0.01f * edges.Count;
                float half = area > 0.0 ? (float)(System.Math.Abs(volume) / area) : 0f;
                if (closed && half > 0f)
                {
                    reach = Mathf.Min(most, half);
                    one = reach >= 0.003f;
                    flip = one && volume < 0.0;
                    if (!one) reach = 0f;
                }
                why = (closed ? "closed" : "open") + " (" + open + " of " + edges.Count + " edges used once), volume " + (System.Math.Abs(volume) * 1e6).ToString("0.0") + " ml, volume over area " + (half * 1000f).ToString("0.0") + " mm";
            }
            var side = (one, flip, reach, exposed);
            _sideOf[f] = side;
            Debug.Log("[Surgeo] Lap surgeon: static contact with " + f.name + ": " + (!exposed ? "left out, buried (" + inside + " of " + looked + " vertices in another organ)" : one ? (flip ? "one sided, its winding faces in" : "one sided") + ", pushed out from " + (reach * 1000f).ToString("0.0") + " mm behind" : "two sided") + "; " + why + ".");
            return side;
        }

        /// <summary>
        /// A goal for an instrument that holds tissue, out of the static anatomy: when it lies in tissue (in an organ as
        /// built or behind the lining), the first point towards the pivot that does not, 2 mm farther out (at most 4 cm).
        /// The tissue goes with the jaws; it was drawn into the lining.
        /// </summary>
        Vector3 OutOfStatic(LapInstrument inst, Trocar port, Vector3 goal)
        {
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            if (clear == null || !clear.GasKnown || clear.Where(goal) != 2 || GhostAt(clear, goal)) return goal;
            Vector3 dir = port.transform.position - goal;
            if (dir.sqrMagnitude < 1e-10f) return goal;
            dir.Normalize();
            for (float t = 0.002f; t <= 0.04f; t += 0.002f)
            {
                Vector3 q = goal + dir * t;
                if (clear.Where(q) == 2) continue;
                Vector3 outGoal = q + dir * 0.002f;
                Debug.Log("[Surgeo] Lap surgeon: " + inst.name + " holding tissue: its goal lay " + (t * 1000f).ToString("0") + " mm in the static anatomy; taken out to the gas.");
                return outGoal;
            }
            return goal;
        }

        [Tooltip("Jaws that hold tissue stop this far (m) from the static anatomy on their way (the tissue round them is that thick).")]
        public float HeldClearance = 0.01f;

        /// <summary>How far jaws that hold tissue stop from the static anatomy (HeldClearance; a case may take less).</summary>
        protected virtual float JawsClearance => HeldClearance;

        /// <summary>
        /// The goal of jaws that hold tissue, cut short where their way from from would bring them nearer the static
        /// anatomy (the organs as built, the lining) than HeldClearance, or than they are at the start when that is less:
        /// the tissue goes with the jaws and nothing pushes it out of an organ it is drawn into (the fundus pushed 3.5 cm
        /// up went 8 mm into liver segment V and 10 mm behind the lining, c28; 8 mm off, the fundus round the jaws still
        /// met the lining the fundus grasper's shaft pushed, c34: 15 mm).
        /// </summary>
        Vector3 HeldGoal(LapInstrument inst, Vector3 from, Vector3 to)
        {
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            if (clear == null || !clear.GasKnown) return to;
            Vector3 d = to - from;
            float len = d.magnitude;
            if (len < 1e-4f) return to;
            d /= len;
            float need = Mathf.Min(JawsClearance, clear.ToolClearance(from, 0.03f, false));
            // The tissue the jaws hold goes with them, moved as they move: each of its held points (at most 200 looked at)
            // keeps HeldTissueClearance from the static anatomy (or what it has at the start, when that is less) and goes
            // into none of it. The jaws kept clear, the fundus they held went 10 mm behind the lining (c39).
            HeldPoints(inst, _heldPts);
            int stride = Mathf.Max(1, Mathf.CeilToInt(_heldPts.Count / 200f));
            _heldLook.Clear();
            for (int j = 0; j < _heldPts.Count; j += stride)
            {
                Vector3 p = _heldPts[j];
                if (clear.Where(p) == 2) continue;
                _heldLook.Add((p, Mathf.Min(HeldTissueClearance, clear.ToolClearance(p, 0.03f, false))));
            }
            Vector3 stop = HeldMarch(clear, from, to, need, out string why, out Vector3 blockedAt);
            float asked = len, got = Vector3.Dot(stop - from, d);
            if (why == null) return to;
            // Stopped early: the move slides along what stopped it (its part towards the static anatomy there taken
            // out) or turns up to 40 degrees, whichever goes farthest the way it was asked (pushed straight up, the
            // fundus stopped 28 mm short on the wall, c43).
            Vector3 best = stop;
            float bestGot = got;
            string bestHow = null;
            if (got < 0.6f * asked)
            {
                Vector3 n = StaticNormal(clear, blockedAt);
                Vector3 D = to - from;
                var tries = new List<(Vector3 goal, string how)>();
                if (n.sqrMagnitude > 0.5f && Vector3.Dot(D, n) < 0f)
                {
                    Vector3 slide = D - n * Vector3.Dot(D, n);
                    if (slide.sqrMagnitude > 1e-8f) { tries.Add((from + slide, "slid along it")); tries.Add((from + slide.normalized * asked, "slid along it, as far")); }
                    tries.Add((from + (slide + n * 0.25f * asked).normalized * asked, "slid away from it"));
                }
                Vector3 s1 = Vector3.Cross(d, Mathf.Abs(d.y) < 0.9f ? Vector3.up : Vector3.right).normalized, s2 = Vector3.Cross(d, s1);
                foreach (float ang in new[] { 20f, 40f })
                    foreach (Vector3 ax in new[] { s1, -s1, s2, -s2 })
                        tries.Add((from + Quaternion.AngleAxis(ang, ax) * D, "turned " + ang.ToString("0") + " degrees"));
                foreach (var (goal, how) in tries)
                {
                    Vector3 g = HeldMarch(clear, from, goal, need, out string w2, out _);
                    float along = Vector3.Dot(g - from, d);
                    if (along > bestGot + 0.002f) { bestGot = along; best = g; bestHow = how; }
                }
            }
            Debug.Log("[Surgeo] Lap surgeon: " + inst.name + " holding tissue: " + why + "; " + (bestHow != null ? "it " + bestHow + " and went " + (bestGot * 1000f).ToString("0") + " of the " + (asked * 1000f).ToString("0") + " mm asked." : "it went " + (got * 1000f).ToString("0") + " of the " + (asked * 1000f).ToString("0") + " mm asked."));
            return best;
        }

        /// <summary>
        /// The jaws from from towards to, 2 mm a step, until the jaws come nearer the static anatomy than need or a held
        /// point nearer than its own need (into it at all): where they stop (to when they do not), why, and where the
        /// point that stopped them would have been.
        /// </summary>
        Vector3 HeldMarch(ScopeClearance clear, Vector3 from, Vector3 to, float need, out string why, out Vector3 blockedAt)
        {
            why = null;
            blockedAt = to;
            Vector3 d = to - from;
            float len = d.magnitude;
            if (len < 1e-4f) return to;
            d /= len;
            Vector3 last = from;
            for (float s = 0.002f; s < len + 0.002f; s += 0.002f)
            {
                Vector3 q = from + d * Mathf.Min(s, len);
                float room = clear.ToolClearance(q, 0.03f, false);
                if (WorldHeld ? clear.Where(q) == 2 && !GhostAt(clear, q) : room < need - 1e-4f)
                {
                    why = "the jaws would have come " + (room * 1000f).ToString("0") + " mm from the static anatomy (they keep " + (need * 1000f).ToString("0") + " mm)";
                    blockedAt = q;
                    return last;
                }
                Vector3 delta = q - from;
                foreach (var (p, needP) in _heldLook)
                {
                    Vector3 r = p + delta;
                    float roomP = clear.Where(r) == 2 ? -1f : clear.ToolClearance(r, 0.03f, false);
                    if (WorldHeld ? roomP >= 0f || GhostAt(clear, r) : roomP >= needP - 1e-4f) continue;
                    why = "the tissue it holds would have come " + (roomP < 0f ? "into" : (roomP * 1000f).ToString("0") + " mm from") + " the static anatomy (it keeps " + (needP * 1000f).ToString("0") + " mm; " + _heldLook.Count + " held points looked at)";
                    blockedAt = r;
                    return last;
                }
                last = q;
            }
            return to;
        }

        /// <summary>The way out of the static anatomy at the point (the clearance field's distance rising, 3 mm each side; zero when flat).</summary>
        static Vector3 StaticNormal(ScopeClearance clear, Vector3 p)
        {
            const float h = 0.003f;
            float Dist(Vector3 q) => clear.Where(q) == 2 ? -clear.StaticSurfaceDistance(q, 0.03f) : clear.StaticSurfaceDistance(q, 0.03f);
            Vector3 g = new Vector3(Dist(p + Vector3.right * h) - Dist(p - Vector3.right * h), Dist(p + Vector3.up * h) - Dist(p - Vector3.up * h), Dist(p + Vector3.forward * h) - Dist(p - Vector3.forward * h));
            return g.sqrMagnitude > 1e-12f ? g.normalized : Vector3.zero;
        }

        /// <summary>Soft bodies on their way out of the patient in the retrieval bag (packed in its pouch): the surface probe leaves them out of the static anatomy (they leave through the wall with the bag).</summary>
        public readonly HashSet<SoftBodyObject> Leaving = new HashSet<SoftBodyObject>();

        /// <summary>
        /// The particles held by these owners are on their way out in the retrieval bag (the divided appendix: its stump
        /// stays): left out as the Leaving bodies are.
        /// </summary>
        public readonly List<(SoftBodyObject body, int owner)> LeavingHolds = new List<(SoftBodyObject, int)>();

        /// <summary>Marks (true) the body's particles held by a leaving owner; false when there are none (mask untouched).</summary>
        public bool LeavingParticles(SoftBodyObject body, ref bool[] mask)
        {
            if (body == null || body.State == null) return false;
            bool any = false;
            SoftBodyState s = body.State;
            foreach (var (b, owner) in LeavingHolds)
            {
                if (b != body) continue;
                if (!any)
                {
                    if (mask == null || mask.Length < s.ParticleCount) mask = new bool[s.ParticleCount + s.ParticleCount / 4];
                    else Array.Clear(mask, 0, mask.Length);
                }
                any = true;
                var items = s.Attachments.Items;
                for (int i = 0; i < s.Attachments.Count; i++) if (items[i].Owner == owner && items[i].Particle < mask.Length) mask[items[i].Particle] = true;
            }
            // With the dissect world: the particles on the pieces that went whole into the bag too (the script packs the free
            // pieces only; the duct's part at the gall bladder's neck goes out with it all the same).
            if (DissectWorld.Instance != null && DissectWorld.Instance.MarkSpecimen(body, ref mask, any)) any = true;
            return any;
        }

        [Tooltip("A body in a bed (the gall bladder on the liver) rides on the bed's organs as they are drawn (TissueBed.Surfaces; -surgeo-lap-no-bed-surface to keep the rest places and the lift).")]
        public bool BedOnSurface = true;

        /// <summary>Gives each tissue bed the static organs its bed points lie on (at least 10 of their vertices within 1 mm of a bed point).</summary>
        void BedSurfaces()
        {
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            if (clear == null) return;
            foreach (TissueBed bed in FindObjectsByType<TissueBed>(FindObjectsSortMode.None))
            {
                if (bed == null || bed.Surfaces.Count > 0 || bed.BedPoints.Length == 0) continue;
                const float cell = 0.002f, inv = 1f / cell;
                var grid = new HashSet<long>();
                var pts = new Dictionary<long, List<Vector3>>();
                Bounds box = default;
                for (int i = 0; i < bed.BedPoints.Length; i++)
                {
                    Vector3 p = bed.Space != null ? bed.Space.TransformPoint(bed.BedPoints[i]) : bed.BedPoints[i];
                    if (i == 0) box = new Bounds(p, Vector3.zero); else box.Encapsulate(p);
                    long k = CellKey(Mathf.FloorToInt(p.x * inv), Mathf.FloorToInt(p.y * inv), Mathf.FloorToInt(p.z * inv));
                    if (!pts.TryGetValue(k, out var list)) pts[k] = list = new List<Vector3>(4);
                    list.Add(p);
                }
                box.Expand(0.004f);
                var names = new List<string>();
                for (int s = 1; s < clear.Static.Count; s++)
                {
                    MeshFilter f = clear.Static[s];
                    Mesh m = f != null ? f.sharedMesh : null;
                    if (m == null || !m.isReadable || !f.gameObject.activeInHierarchy) continue;
                    Matrix4x4 tw = f.transform.localToWorldMatrix;
                    int on = 0;
                    foreach (Vector3 v in m.vertices)
                    {
                        Vector3 w = tw.MultiplyPoint3x4(v);
                        if (!box.Contains(w)) continue;
                        int cx = Mathf.FloorToInt(w.x * inv), cy = Mathf.FloorToInt(w.y * inv), cz = Mathf.FloorToInt(w.z * inv);
                        bool near = false;
                        for (int x = cx - 1; x <= cx + 1 && !near; x++)
                            for (int y = cy - 1; y <= cy + 1 && !near; y++)
                                for (int z = cz - 1; z <= cz + 1 && !near; z++)
                                {
                                    if (!pts.TryGetValue(CellKey(x, y, z), out var list)) continue;
                                    foreach (Vector3 q in list) if ((q - w).sqrMagnitude <= 1e-6f) { near = true; break; }
                                }
                        if (near && ++on >= 10) break;
                    }
                    if (on < 10) continue;
                    bed.Surfaces.Add(f);
                    names.Add(f.name);
                }
                bed.Internal = (c, n, f) => AgainstOrgan(clear, c, n, f != null ? f.name : "");
                bed.InsideOrgan = q => { clear.StaticSurfaceDistance(q, 0.001f); return clear.OrganAt(q).Length > 0; };
                Debug.Log("[Surgeo] Lap surgeon: the bed of " + bed.name + " rides on " + (names.Count > 0 ? string.Join(", ", names) : "nothing (its points lie on no static organ)") + " as drawn.");
            }
        }

        [Tooltip("How far (m) behind the lining a soft particle is still pushed out to its front (half the wall behind it at most).")]
        public float LiningBackReach = 0.014f;

        [Tooltip("Where no gas is near a lining triangle (the organs pack the back of the cavity): 0 its winding faces the cavity (true of 98 % of those with gas near), 1 the side the body's middle is on.")]
        public int LiningNoGas = 0;

        static long CellKey(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        [Tooltip("The tissue jaws hold keeps this far (m) from the static anatomy as they move it (or what it has at the start, when that is less), and goes into none of it (0: it may touch it, as the fundus slides on the liver; kept 1.5 mm off, measured in 3 mm voxels, the fundus went 8 of 28 mm, c49).")]
        public float HeldTissueClearance = 0f;
        LapInstrument _gripping;
        readonly List<Vector3> _heldPts = new List<Vector3>(512);
        readonly List<(Vector3 p, float need)> _heldLook = new List<(Vector3, float)>(256);

        /// <summary>The places (world) where the instrument's holds keep the particles they hold.</summary>
        void HeldPoints(LapInstrument inst, List<Vector3> into)
        {
            into.Clear();
            if (inst == null || inst.Tip == null) return;
            foreach (Hold h in _holds)
            {
                if (h.Body == null || h.Point == null || h.Body.State == null) continue;
                if (h.Point != inst.Tip && !h.Point.IsChildOf(inst.transform)) continue;
                SoftBodyState s = h.Body.State;
                var items = s.Attachments.Items;
                Matrix4x4 m = h.Body.SimToWorld;
                for (int i = 0; i < s.Attachments.Count; i++)
                    if (items[i].Owner == h.Owner) into.Add(m.MultiplyPoint3x4(CoreConvert.ToVector3(items[i].Target)));
                // -surgeo-lap-held-particles: jaws on the world's particles make no attachments, so the tissue they held was
                // not looked at on the way and only the jaws kept clear (the fundus 11 mm behind the lining with every grasp
                // on particles, w3graspchole, w4graspchole, w8softchole). The old body's particles they took ride on the held
                // ones: they are the held tissue.
                if (HeldParticlesLooked && h.Particles != null)
                    foreach (int p in h.Particles) into.Add(h.Body.GetParticleWorldPosition(p));
            }
        }

        static readonly bool HeldParticlesLooked = SurgeoCommandLine.Has("-surgeo-lap-held-particles");

        SoftBodyObject[] _allSoft;
        readonly Dictionary<SoftBodyObject, Vector3[]> _worldScratch = new Dictionary<SoftBodyObject, Vector3[]>();
        readonly List<SoftBodyObject> _heldScratch = new List<SoftBodyObject>(4);

        /// <summary>
        /// The goal, or, when the shaft would reach it only through a soft body (the line from the pivot crosses the
        /// body's surface before it), a point 5 mm short of where it first meets that surface. A working end (scissors,
        /// clip applier, sealer, hook, dissector) may go up to 6 mm into the tissue it works on (the crossing that
        /// near the goal); a grasper, the bag, the suction, the loop's pusher into none; the bodies the instrument holds are left out. The
        /// bag's mouth was set 2 cm in front of the appendix's rest centre, inside the lifted appendix; the hook went
        /// through the gall bladder to its bed.
        /// </summary>
        protected Vector3 SoftClearGoal(LapInstrument inst, Trocar port, Vector3 goal, bool log = true, float allowAtLeast = 0f)
        {
            if (!SoftGoals || inst == null || port == null) return goal;
            float best = SoftCrossing(inst, port, goal, out string what, out float allow);
            if (what == null) return goal;
            Vector3 pivot = port.transform.position;
            Vector3 dir = (goal - pivot).normalized;
            Vector3 first = pivot + dir * best;
            float into = Vector3.Distance(first, goal);
            if (into <= Mathf.Max(allow, allowAtLeast)) return goal;
            // Not back into the cannula and the wall (drawn back to 1 cm past the pivot, the shafts went into the wall past
            // their cannulas, l50): at least 1 cm past the cannula's end.
            Vector3 stop = pivot + dir * Mathf.Max(MinShaftDepth(port), best - 0.005f);
            if (log) Debug.Log("[Surgeo] Lap surgeon: " + inst.name + "'s goal lay " + (into * 1000f).ToString("0") + " mm past the surface of " + what + " from its port: stopped 5 mm short of it.");
            return stop;
        }

        /// <summary>How far (m) the tip lies past the first soft surface its shaft meets from the pivot (0: none; the bodies it holds are left out).</summary>
        protected float SoftInto(LapInstrument inst, Trocar port, Vector3 tip)
        {
            if (!SoftGoals || inst == null || port == null) return 0f;
            float best = SoftCrossing(inst, port, tip, out string what, out _);
            if (what == null) return 0f;
            return Mathf.Max(0f, (tip - port.transform.position).magnitude - best);
        }

        /// <summary>
        /// A guard for each step of a move: the tip as asked, or, when the shaft there would go farther into a soft body
        /// than the instrument may (and than it was at the move's start), drawn back along the shaft to 5 mm short of
        /// where the shaft first meets it. The goal of a move was kept out of the soft bodies, its way was not: the
        /// retrieval bag's introducer swept 5 mm through the gall bladder on its way to its place and pushed it 4 mm onto
        /// a cannula (c39).
        /// </summary>
        protected Func<Vector3, Vector3> SoftGuard(LapInstrument inst, Trocar port, Vector3 from)
        {
            if (!SoftGoals || !GuardMoves || inst == null || port == null) return p => p;
            float start = SoftInto(inst, port, from);
            bool squeezedAtStart = Squeezes(inst, port, from);
            float most = 0f, mostSqueeze = 0f;
            // As deep as at the start, but not deeper than a working end may go (2 mm more): a stroke that began with the
            // hook 10 to 15 mm past the surface it first met kept it there, its shaft across the cystic duct (c67).
            SoftCrossing(inst, port, from, out _, out float mayGo);
            float keepAtLeast = Mathf.Min(start + 0.0005f, mayGo + 0.002f);
            return tip =>
            {
                Vector3 kept = SoftClearGoal(inst, port, tip, false, keepAtLeast);
                float back = Vector3.Distance(kept, tip);
                if (back > most + 0.002f)
                {
                    most = back;
                    MovesGuarded++;
                    Debug.Log("[Surgeo] Lap surgeon: " + inst.name + " drawn back " + (back * 1000f).ToString("0") + " mm on its way in '" + Phase + "' (its shaft would have gone into a soft body).");
                }
                // Nor does the shaft press a soft body onto the static anatomy: drawn back along it, 2 mm at a time (at
                // most 3 cm), while a soft particle against the shaft lies within 2 mm of the static anatomy. The clip
                // applier's shaft pressed the gall bladder 12 mm into liver segment V (c43): the shaft's collider pushes
                // the soft body away, so the shaft never met its surface, and the static contact could not push it back.
                if (!squeezedAtStart && Squeezes(inst, port, kept))
                {
                    Vector3 pivot = port.transform.position, dir = (kept - pivot).normalized;
                    Vector3 q = kept;
                    float least = MinShaftDepth(port);
                    for (int k = 1; k <= 15; k++)
                    {
                        if (Vector3.Dot(kept - dir * (0.002f * k) - pivot, dir) < least) break;
                        q = kept - dir * (0.002f * k);
                        if (!Squeezes(inst, port, q)) break;
                    }
                    float sb = Vector3.Distance(q, kept);
                    if (sb > mostSqueeze + 0.002f)
                    {
                        mostSqueeze = sb;
                        MovesGuarded++;
                        Debug.Log("[Surgeo] Lap surgeon: " + inst.name + " drawn back " + (sb * 1000f).ToString("0") + " mm on its way in '" + Phase + "' (its shaft would have pressed a soft body onto the static anatomy).");
                    }
                    kept = q;
                }
                return kept;
            };
        }

        readonly List<Vector3> _squeezePts = new List<Vector3>(4096);

        /// <summary>How far (m) past its pivot a tip may be drawn back: 1 cm past the port's cannula end (1 cm past the pivot without a port).</summary>
        static float MinShaftDepth(Trocar port)
        {
            if (port == null) return 0.01f;
            return Mathf.Max(0.01f, Vector3.Dot(port.TipPosition - port.transform.position, port.transform.forward) + 0.01f);
        }

        /// <summary>
        /// True when the instrument, its tip at the point, presses a soft body onto the static anatomy: a soft particle
        /// within 1.5 mm of its shaft's collider lies within 2 mm of the static anatomy (or in it). An instrument that
        /// holds tissue is not looked at (what it presses is what it holds).
        /// </summary>
        protected bool Squeezes(LapInstrument inst, Trocar port, Vector3 tip)
        {
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            if (clear == null || !clear.GasKnown || inst == null || port == null || HoldsAnything(inst)) return false;
            Transform t = inst.transform.Find("Shaft collider");
            if (t == null || !t.TryGetComponent(out CapsuleCollider cap)) return false;
            float half = Mathf.Max(0f, cap.height * 0.5f - cap.radius);
            float z0 = cap.center.z - half, z1 = cap.center.z + half, td = inst.TipDistance;
            Vector3 pivot = port.transform.position, axis = tip - pivot;
            if (axis.sqrMagnitude < 1e-8f) return false;
            axis.Normalize();
            // The shaft in the cavity only (from 2 cm past the pivot).
            float sa = Mathf.Max(0.02f, Vector3.Dot(tip - pivot, axis) - (td - z0)), sb = Vector3.Dot(tip - pivot, axis) - (td - z1);
            if (sb <= sa) return false;
            Vector3 a = pivot + axis * sa, b = pivot + axis * sb;
            float reach = cap.radius + 0.0015f;
            Bounds box = new Bounds(a, Vector3.zero);
            box.Encapsulate(b);
            box.Expand(2f * reach);
            _squeezePts.Clear();
            if (clear.SoftIn(box, _squeezePts) == 0) return false;
            Vector3 ab = b - a;
            float l2 = ab.sqrMagnitude;
            foreach (Vector3 q in _squeezePts)
            {
                float u = Mathf.Clamp01(Vector3.Dot(q - a, ab) / l2);
                if ((q - (a + ab * u)).sqrMagnitude > reach * reach) continue;
                if (clear.ToolClearance(q, 0.004f, false) < 0.002f) return true;
            }
            return false;
        }

        [Tooltip("Each step of a move keeps the shaft out of the soft bodies (drawn back along it), not only its goal.")]
        public bool GuardMoves = true;
        public int MovesGuarded { get; private set; }

        /// <summary>Where (m from the pivot) the shaft to the goal first meets a soft body's surface (the axis and four lines along the shaft's surface), float.MaxValue when it meets none; what it meets and how far the instrument may go into it.</summary>
        float SoftCrossing(LapInstrument inst, Trocar port, Vector3 goal, out string what, out float allow)
        {
            what = null;
            allow = 0f;
            if (_allSoft == null) _allSoft = FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None);
            // The loop's pusher stays beside the appendix (the loop goes round it), not in it.
            bool working = inst.Tool == LapTool.Scissors || inst.Tool == LapTool.ClipApplier || inst.Tool == LapTool.Sealer || inst.Tool == LapTool.Hook || inst.Tool == LapTool.Dissector;
            // Jaws going to take hold reach the surface: their length past the tip, and 2 mm (held 5 mm short of it, the
            // grasper took the pouch from 7 to 12 mm away, the tissue moving with jaws that did not touch it, c43).
            // Their length and 0.5 mm: at 2 mm the shaft's end at the hinge went 1.5 to 2.5 mm into the tissue it was
            // about to take (the suprapubic grasper, l72).
            allow = working ? 0.006f : _gripping == inst ? inst.JawReach() + 0.0005f : 0f;
            HeldBy(inst, _heldScratch);
            Vector3 pivot = port.transform.position;
            Vector3 axisDir = goal - pivot;
            if (axisDir.sqrMagnitude < 1e-10f) return float.MaxValue;
            axisDir.Normalize();
            Vector3 side1 = Vector3.Cross(axisDir, Mathf.Abs(axisDir.y) < 0.9f ? Vector3.up : Vector3.right).normalized, side2 = Vector3.Cross(axisDir, side1);
            float best = float.MaxValue;
            foreach (SoftBodyObject b in _allSoft)
            {
                if (b == null || !b.isActiveAndEnabled || b.State == null || _heldScratch.Contains(b)) continue;
                Bounds box = b.WorldBounds;
                box.Expand(2f * (inst.ShaftRadius + 0.001f));
                Bounds seg = new Bounds(pivot, Vector3.zero);
                seg.Encapsulate(goal);
                if (!box.Intersects(seg)) continue;
                SoftBodyState s = b.State;
                int n = s.ParticleCount;
                if (!_worldScratch.TryGetValue(b, out Vector3[] world) || world.Length < n) _worldScratch[b] = world = new Vector3[n];
                Matrix4x4 m = b.SimToWorld;
                for (int i = 0; i < n; i++) world[i] = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.Positions[i]));
                // The axis and four lines along the shaft's surface (its radius and 1 mm out): the axis alone let the
                // shaft's side graze the gall bladder 2.5 mm deep (c35).
                for (int k = 0; k < 5; k++)
                {
                    Vector3 o = k == 0 ? Vector3.zero : (k == 1 ? side1 : k == 2 ? -side1 : k == 3 ? side2 : -side2) * (inst.ShaftRadius + 0.001f);
                    if (!SegmentCrosses(pivot + o, goal + o, world, s.Surface.RawTriangles, s.Surface.TriangleSlotCount, out Vector3 hit)) continue;
                    float t = Vector3.Dot(hit - pivot, axisDir);
                    if (t < best) { best = t; what = b.name; }
                }
            }
            return best;
        }

        /// <summary>Where a line from a pivot in the wall leaves the wall (m along it): its first point not in the wall (in the gas, on a surface, in an organ); at most 8 cm.</summary>
        public static float WallEnd(ScopeClearance clear, Vector3 pivot, Vector3 axis)
        {
            for (float t = 0.005f; t < 0.08f; t += 0.0025f)
            {
                Vector3 q = pivot + axis * t;
                if (clear.Where(q) != 2 || clear.OrganAt(q).Length > 0) return t;
            }
            return 0.08f;
        }

        protected IEnumerable<Trocar> AllPorts()
        {
            yield return CameraPort;
            foreach (Trocar t in WorkingPorts) yield return t;
        }

        protected void ReleaseAll()
        {
            foreach (Hold h in _holds) if (h.Body != null) h.Body.RemoveAttachments(h.Owner);
            _holds.Clear();
        }

        protected void Enter(int index)
        {
            PhaseIndex = index;
            Phase = Titles[Mathf.Clamp(index, 0, Titles.Length - 1)];
            Debug.Log("[Surgeo] Lap surgeon: " + Phase);
        }

        /// <summary>A picture of the moment (with -surgeo-step-shots) without ending the step.</summary>
        protected void Moment(string name)
        {
            Debug.Log("[Surgeo] Lap surgeon moment: " + name + ViewPose());
            Milestone?.Invoke(name);
        }

        int _checksumStep;      // -surgeo-world-readback-wait or -surgeo-world-state-lines: the checksum's step=, the 1-based count of Done calls (as the SELFCHECK tube, floater and shaft lines)

        protected void Done(string milestone)
        {
            if (Recogniser != null) Recogniser.Measure();
            if (Director != null && LapDirector.WorldSight) Debug.Log("[Surgeo] Scope sight in '" + Phase + "': " + Director.ReadSight() + ".");
            if (WorldTools) Debug.Log("[Surgeo] Shafts in particle tissue in '" + Phase + "': " + ReadWorldTools() + ".");
            SolidStepReport();      // -surgeo-lap-tool-solid 1: what the checks did this step and their cost
            ActGuardStepReport();      // -surgeo-lap-act-guard 1
            ShaftGuardStepReport();      // -surgeo-lap-shaft-guard 1
            PressStepReport();      // -surgeo-lap-press-mm N
            if (DissectWorld.SelfCheck && DissectWorld.Instance != null) DissectWorld.Instance.SelfCheckReport(Phase, Director != null && Director.Endoscope != null ? Director.Endoscope.Camera : null);
            if (DissectWorld.ReadbackWait || DissectWorld.StateLinesOn) { _checksumStep++; if (DissectWorld.Instance != null) DissectWorld.Instance.ChecksumLine(_checksumStep); }      // SELFCHECK checksum and state lines
            Debug.Log("[Surgeo] Lap surgeon finished '" + Phase + "' (" + milestone + ")" + (Recogniser != null ? ": " + Recogniser.Status() : "") + ViewPose());
            Milestone?.Invoke(milestone);
        }

        /// <summary>
        /// Where the picture is taken from, in the patient's catalog frame (to look at the same view offline: what lies
        /// in it, what blocks it): the scope camera's position and view direction while the scope is in.
        /// </summary>
        string ViewPose()
        {
            if (!_scopeOn || Director == null || Director.Endoscope == null || Patient == null) return "";
            Camera cam = Director.Endoscope.Camera;
            Transform t = cam != null ? cam.transform : Director.Endoscope.Tip;
            if (t == null) return "";
            Vector3 p = Patient.InverseTransformPoint(t.position), f = Patient.InverseTransformDirection(t.forward), u = Patient.InverseTransformDirection(t.up);
            return "; view from (" + p.x.ToString("F4") + ", " + p.y.ToString("F4") + ", " + p.z.ToString("F4") + ") along (" + f.x.ToString("F3") + ", " + f.y.ToString("F3") + ", " + f.z.ToString("F3") +
                   ") up (" + u.x.ToString("F3") + ", " + u.y.ToString("F3") + ", " + u.z.ToString("F3") + "), catalog";
        }

        /// <summary>Step file name: two digits and the name.</summary>
        protected static string Tag(int index, string name) => index.ToString("00") + "_" + name;

        // ------------------------------------------------------------------ geometry

        protected Transform Patient => Director != null ? Director.Patient : null;
        protected Vector3 W(Vector3 local) => Patient != null ? Patient.TransformPoint(local) : local;
        protected Vector3 D(Vector3 local) => (Patient != null ? Patient.TransformDirection(local) : local).normalized;
        protected Vector3 Anterior => D(new Vector3(0f, 0f, -1f));
        protected Vector3 Cranial => D(new Vector3(0f, 1f, 0f));
        protected Vector3 PatientLeft => D(new Vector3(1f, 0f, 0f));
        /// <summary>The umbilicus on the flat abdomen (the camera port's rest skin point), world.</summary>
        protected Vector3 UmbilicusFlat => IncisionRest.Length > 0 ? W(IncisionRest[0]) : (CameraPort != null ? CameraPort.transform.position : transform.position);

        protected static float Smooth(float t) => t * t * (3f - 2f * t);

        protected IEnumerator Wait(float seconds)
        {
            float duration = seconds / Mathf.Max(0.05f, Speed);
            for (float t = 0f; t < duration; t += Time.fixedDeltaTime)
            {
                while (Paused) yield return _wait;
                yield return _wait;
            }
        }

        /// <summary>Runs f(s) with s going smoothly from 0 to 1 over seconds (physics steps), dragging the holds.</summary>
        protected IEnumerator Tween(float seconds, Action<float> f)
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
        protected void Through(LapInstrument inst, Trocar port, Vector3 tip, float roll)
        {
            if (inst == null || port == null) return;
            if (SolidOn) { port = SolidPort(inst, port); tip = SolidGate(inst, port, tip); }      // -surgeo-lap-tool-solid 1: not into another tool's shaft or a static organ
            if (ActGuardOn) tip = ActBurnGate(inst, port, tip);      // -surgeo-lap-act-guard 1: a burning tool not into particle tissue it is not dividing
            if (ShaftGuardOn) tip = ShaftGate(inst, port, tip);      // -surgeo-lap-shaft-guard 1: the whole tool not into particle tissue or a static organ
            Vector3 pivot = port.transform.position;
            inst.PlaceTip(tip, pivot, Anterior, inst.WireHook ? _wireRoll : roll);
            port.AlignWith(inst.WireHook ? inst.transform.forward : tip - pivot);
            inst.Port = port;
            if (ShaftGuardOn) ShaftStrokeNote(inst);      // -surgeo-lap-shaft-guard 1: where the jaws went during a stroke of work
        }

        /// <summary>
        /// The tip goes to the point inside the abdomen, the instrument a lever about the port: straight when the shaft
        /// passes no tissue on the way; else drawn back along its shaft, turned in the gas and pushed in along the new
        /// line (<see cref="InstrumentPath"/>), as a surgeon does (a straight move across an organ took the shaft and the
        /// tip through it). An instrument holding tissue goes straight (the tissue goes with it).
        /// </summary>
        protected IEnumerator MoveTip(LapInstrument inst, Trocar port, Vector3 to, float seconds, float roll = 0f)
        {
            if (inst == null || port == null) yield break;
            if (SolidOn) { yield return SolidMove(inst, port, to, seconds, roll, false, Vector3.zero); yield break; }      // -surgeo-lap-tool-solid 1
            Vector3 from = inst.Tip.position;
            if (HoldsAnything(inst)) to = HeldGoal(inst, from, OutOfStatic(inst, port, to));
            to = SoftClearGoal(inst, port, to);
            List<Vector3> way = Way(inst, port, from, to);
            Func<Vector3, Vector3> guard = SoftGuard(inst, port, from);
            if (way == null) { yield return Tween(seconds, s => Through(inst, port, guard(Vector3.Lerp(from, to, s)), roll)); yield break; }
            yield return Tween(seconds * 1.3f, s => Through(inst, port, guard(Along(from, way, s)), roll));
        }

        /// <summary>As MoveTip, with the instrument's up (the jaws' opening) along the given direction.</summary>
        protected IEnumerator MoveTipOriented(LapInstrument inst, Trocar port, Vector3 to, Vector3 up, float seconds)
        {
            if (inst == null || port == null) yield break;
            if (SolidOn) { yield return SolidMove(inst, port, to, seconds, 0f, true, up); yield break; }      // -surgeo-lap-tool-solid 1
            Vector3 from = inst.Tip.position;
            Vector3 pivot = port.transform.position;
            to = SoftClearGoal(inst, port, to);
            List<Vector3> way = Way(inst, port, from, to);
            float time = way == null ? seconds : seconds * 1.3f;
            Func<Vector3, Vector3> guard = SoftGuard(inst, port, from);
            yield return Tween(time, s =>
            {
                Vector3 tip = guard(way == null ? Vector3.Lerp(from, to, s) : Along(from, way, s));
                if (ShaftGuardOn) tip = ShaftGate(inst, port, tip);      // -surgeo-lap-shaft-guard 1
                inst.PlaceTip(tip, pivot, up, 0f);
                port.AlignWith(tip - pivot);
            });
        }

        /// <summary>True when one of the holds follows this instrument (its jaws hold tissue).</summary>
        /// <summary>Adds to into the soft bodies the instrument's jaws hold now.</summary>
        public void HeldBy(LapInstrument inst, List<SoftBodyObject> into)
        {
            into.Clear();
            if (inst == null || inst.Tip == null) return;
            foreach (Hold h in _holds)
                if (h.Body != null && h.Point != null && (h.Point == inst.Tip || h.Point.IsChildOf(inst.transform)) && !into.Contains(h.Body)) into.Add(h.Body);
        }

        protected bool Holding(LapInstrument inst)
        {
            foreach (Hold h in _holds) if (h.Point != null && (h.Point == inst.Tip || h.Point.IsChildOf(inst.transform))) return true;
            return false;
        }

        /// <summary>
        /// The tip's way from from to to round tissue (the points after from), or null to go straight: the straight way is
        /// clear, the instrument holds tissue, the cavity is not known, or the old paths are asked for.
        /// </summary>
        List<Vector3> Way(LapInstrument inst, Trocar port, Vector3 from, Vector3 to)
        {
            if (inst != null) inst.MustReach = false;
            _solidFor = SolidOn ? SolidPlanFor(inst) : null;      // -surgeo-lap-tool-solid 1: ToolClear counts the other tools' shafts and the static organs
            if (StraightPaths || Director == null || Director.Clearance == null || HoldsAnything(inst)) return null;
            ScopeClearance clear = Director.Clearance;
            if (!clear.GasKnown) return null;
            long cost = FrameCost.Begin();
            Vector3 pivot = port.transform.position;
            InstrumentPathKind kind = InstrumentPathKind.Blocked;
            bool agent = false;
            if (AgentPlan)
            {
                // The agent's search (PivotPathPlanner): every pose the port allows, the wall as long as it is on this
                // line (not 6 cm, which took an organ under the port for wall), first with the shaft's thickness, then
                // as a line; what it cannot do is left to the old plan below.
                var watch = System.Diagnostics.Stopwatch.StartNew();
                float maxWall = _pathSettings.MaxWall;
                _pathSettings.MaxWall = Mathf.Min(maxWall, WallEnd(clear, pivot, (to - pivot).normalized) + 0.01f);
                _agentPath.Settings.Path = _pathSettings;
                float radius = AgentRadius;
                kind = _agentPath.Plan(CoreConvert.ToVec3(pivot), CoreConvert.ToVec3(from), CoreConvert.ToVec3(to),
                    p => ToolClear(clear, CoreConvert.ToVector3(p), radius + 0.006f) - radius, _way);
                string how = "thick";
                int samples = _agentPath.Stats.Samples;
                if (kind == InstrumentPathKind.Blocked)
                {
                    kind = _agentPath.Plan(CoreConvert.ToVec3(pivot), CoreConvert.ToVec3(from), CoreConvert.ToVec3(to),
                        p => ToolClear(clear, CoreConvert.ToVector3(p), 0.006f), _way);
                    how = "line";
                    samples += _agentPath.Stats.Samples;
                }
                _pathSettings.MaxWall = maxWall;
                agent = kind != InstrumentPathKind.Blocked;
                AgentPlans++;
                AgentMs += watch.Elapsed.TotalMilliseconds;
                AgentWorstMs = Math.Max(AgentWorstMs, watch.Elapsed.TotalMilliseconds);
                Debug.Log("[Surgeo] Lap agent: " + inst.name + " in '" + Phase + "': " + (agent ? kind + " (" + how + ")" : "no way, the old plan") + ", " + samples + " samples, " + watch.Elapsed.TotalMilliseconds.ToString("0.00") + " ms (wall " + (WallEnd(clear, pivot, (to - pivot).normalized) * 1000f).ToString("0") + " mm).");
            }
            if (!agent)
                kind = InstrumentPath.Plan(CoreConvert.ToVec3(pivot), CoreConvert.ToVec3(from), CoreConvert.ToVec3(to),
                    p => ToolClear(clear, CoreConvert.ToVector3(p), 0.004f), _pathSettings, _way);
            FrameCost.End("Instrument path", cost);
            if (kind == InstrumentPathKind.Straight) return null;
            if (kind == InstrumentPathKind.Blocked && ClearGoals && InstrumentPath.ClearGoal(CoreConvert.ToVec3(pivot), CoreConvert.ToVec3(to), p => ToolClear(clear, CoreConvert.ToVector3(p), 0.004f), _pathSettings, _pathSettings.MaxGoalShift, out Vec3 shifted))
            {
                // The goal's own line from this port passes tissue: the nearest goal whose line does not, and the way to it.
                GoalsShifted++;
                kind = InstrumentPath.Plan(CoreConvert.ToVec3(pivot), CoreConvert.ToVec3(from), shifted, p => ToolClear(clear, CoreConvert.ToVector3(p), 0.004f), _pathSettings, _way);
                Debug.Log("[Surgeo] Lap surgeon: " + inst.name + "'s goal in '" + Phase + "' moved " + ((CoreConvert.ToVector3(shifted) - to).magnitude * 1000f).ToString("0.0") + " mm to one its shaft reaches through the gas (" + kind + ").");
                if (kind == InstrumentPathKind.Straight) return new List<Vector3> { CoreConvert.ToVector3(shifted) };
            }
            if (kind == InstrumentPathKind.Blocked)
            {
                MovesBlocked++;
                inst.MustReach = true;
                InstrumentPath.PoseClear(CoreConvert.ToVec3(pivot), CoreConvert.ToVec3(to), p => ToolClear(clear, CoreConvert.ToVector3(p), 0.004f), _pathSettings, _pathSettings.TipSpare, out Vec3 at);
                Vector3 atW = CoreConvert.ToVector3(at), atC = Patient != null ? Patient.InverseTransformPoint(atW) : atW, toC = Patient != null ? Patient.InverseTransformPoint(to) : to;
                Func<Vec3, float> clearOf = p => ToolClear(clear, CoreConvert.ToVector3(p), 0.004f);
                float inTissue = InstrumentPath.BlockedLength(CoreConvert.ToVec3(pivot), CoreConvert.ToVec3(to), clearOf, _pathSettings, _pathSettings.TipSpare);
                // The other ports a straight shaft would reach the goal from through the gas (an instrument may change ports).
                var others = new System.Text.StringBuilder();
                foreach (Trocar t in AllPorts())
                {
                    if (t == null || t == port) continue;
                    Vec3 tp = CoreConvert.ToVec3(t.transform.position);
                    float b = InstrumentPath.BlockedLength(tp, CoreConvert.ToVec3(to), clearOf, _pathSettings, _pathSettings.TipSpare);
                    others.Append(others.Length > 0 ? ", " : "").Append(t.name).Append(' ').Append((b * 1000f).ToString("0")).Append(" mm");
                }
                // What the shaft passes, by organ (2 mm samples in or near tissue past the first point in the gas).
                var byOrgan = new Dictionary<string, int>();
                {
                    Vector3 dir = (to - pivot).normalized;
                    float len = Vector3.Distance(pivot, to) - _pathSettings.TipSpare;
                    bool inGas = false;
                    for (float s = 0f; s < len; s += 0.002f)
                    {
                        Vector3 q = pivot + dir * s;
                        float c = clear.ToolClearance(q, 0.004f);
                        if (!inGas) { if (c > _pathSettings.Margin) inGas = true; continue; }
                        if (c > _pathSettings.Margin) continue;
                        string organ = clear.ToolClearance(q, 0.004f, false) > _pathSettings.Margin ? "soft bodies" : clear.OrganAt(q);
                        if (organ.Length == 0) organ = clear.Where(q) == 2 ? "behind the lining" : "organ surfaces";
                        byOrgan[organ] = byOrgan.TryGetValue(organ, out int k) ? k + 1 : 1;
                    }
                }
                var passes = new System.Text.StringBuilder();
                foreach (var kv in byOrgan) passes.Append(passes.Length > 0 ? ", " : "").Append(kv.Key).Append(' ').Append(kv.Value * 2).Append(" mm");
                Debug.LogWarning("[Surgeo] Lap surgeon: it passes " + passes + ".");
                Debug.LogWarning("[Surgeo] Lap surgeon: no clear way for " + inst.name + " to its goal in '" + Phase + "' (its shaft there passes tissue " + (Vector3.Distance(atW, to) * 1000f).ToString("0") + " mm behind the tip, at " + atC.ToString("F3") + ", where " + clear.Where(atW) + (clear.OrganAt(atW).Length > 0 ? " in " + clear.OrganAt(atW) : "") + "; goal " + toC.ToString("F3") + ", catalog; " + (inTissue * 1000f).ToString("0") + " mm of its shaft in or near tissue; from the other ports: " + others + "); " + (SolidOn ? "it is not pushed through (tool-solid)." : "it goes straight."));
                if (SolidOn) _solidNoWay = true;
                return null;
            }
            MovesAround++;
            float least = float.MaxValue;
            var way = new List<Vector3>(_way.Count);
            foreach (Vec3 w in _way) { Vector3 v = CoreConvert.ToVector3(w); way.Add(v); least = Mathf.Min(least, Vector3.Distance(v, pivot)); }
            Debug.Log("[Surgeo] Lap surgeon: " + inst.name + " goes round tissue in '" + Phase + "' (drawn back to " + (least * 1000f).ToString("0") + " mm past the pivot, " + way.Count + " points).");
            return way;
        }

        /// <summary>The point at share s of the length of the way from from through the points.</summary>
        static Vector3 Along(Vector3 from, List<Vector3> way, float s)
        {
            float total = 0f;
            Vector3 a = from;
            foreach (Vector3 b in way) { total += Vector3.Distance(a, b); a = b; }
            float goal = Mathf.Clamp01(s) * total;
            a = from;
            foreach (Vector3 b in way)
            {
                float d = Vector3.Distance(a, b);
                if (goal <= d && d > 1e-7f) return Vector3.Lerp(a, b, goal / d);
                goal -= d;
                a = b;
            }
            return way.Count > 0 ? way[way.Count - 1] : from;
        }

        // ------------------------------------------------------------------ between the tray and the ports

        /// <summary>The height (world y) instruments keep above between the tray and a port: the highest port site plus ClearAbove.</summary>
        protected float ClearHeight()
        {
            float top = float.MinValue;
            foreach (Vector3 p in IncisionDomed) top = Mathf.Max(top, W(p).y);
            foreach (Vector3 p in IncisionRest) top = Mathf.Max(top, W(p).y);
            foreach (Trocar t in AllPorts()) if (t != null) top = Mathf.Max(top, t.transform.position.y);
            if (top == float.MinValue) top = transform.position.y;
            return top + ClearAbove;
        }

        /// <summary>The lowest point of an instrument at a pose: its tip or its handle (the grip reaches 6 cm below the axis).</summary>
        static float Lowest(Vector3 tipLocal, Vector3 position, Quaternion rotation) => Mathf.Min(position.y - 0.06f, (position + rotation * tipLocal).y);

        /// <summary>
        /// An instrument (its root transform, the tip at tipLocal) from where it is to the goal pose outside the body:
        /// lifted straight up until its lowest point is ClearHeight high, across at that height (turning on the way, lifted
        /// more where the turn takes a part lower), straight down to the goal. A direct swing had taken the long shaft
        /// through the patient (into the scope's picture for a moment).
        /// </summary>
        protected IEnumerator Transit(Transform t, Vector3 tipLocal, Pose goal, float seconds)
        {
            if (t == null) yield break;
            Pose start = new Pose(t.position, t.rotation);
            float h = ClearHeight();
            float rise = Mathf.Max(0f, h - Lowest(tipLocal, start.position, start.rotation));
            float fall = Mathf.Max(0f, h - Lowest(tipLocal, goal.position, goal.rotation));
            Vector3 a = start.position + Vector3.up * rise, b = goal.position + Vector3.up * fall;
            float across = Vector3.Distance(a, b) + 0.15f * Quaternion.Angle(start.rotation, goal.rotation) * Mathf.Deg2Rad;
            float total = rise + across + fall + 1e-4f;
            float tu = seconds * Mathf.Max(0.15f, rise / total), td = seconds * Mathf.Max(0.15f, fall / total), ta = Mathf.Max(0.3f * seconds, seconds - tu - td);
            if (rise > 1e-4f) yield return Tween(tu, s => t.SetPositionAndRotation(Vector3.Lerp(start.position, a, s), start.rotation));
            yield return Tween(ta, s =>
            {
                Vector3 p = Vector3.Lerp(a, b, s);
                Quaternion r = Quaternion.Slerp(start.rotation, goal.rotation, s);
                float low = Lowest(tipLocal, p, r);
                if (low < h) p += Vector3.up * (h - low);
                t.SetPositionAndRotation(p, r);
            });
            if (fall > 1e-4f) yield return Tween(td, s => t.SetPositionAndRotation(Vector3.Lerp(b, goal.position, s), goal.rotation));
            t.SetPositionAndRotation(goal.position, goal.rotation);
        }

        /// <summary>
        /// From the table into the port: up, across and down to above the port on its axis (the tip 14 cm out, <see
        /// cref="Transit"/>), then in along the port axis until the tip is depth past the pivot.
        /// </summary>
        protected IEnumerator InsertInto(LapInstrument inst, Trocar port, float depth, float seconds, float roll = 0f)
        {
            if (inst == null || port == null) yield break;
            Vector3 axis = port.transform.forward, pivot = port.transform.position;
            Vector3 outside = pivot - axis * 0.14f;
            Pose start = new Pose(inst.transform.position, inst.transform.rotation);
            Quaternion along = Quaternion.AngleAxis(roll, axis) * Quaternion.LookRotation(axis, Vector3.ProjectOnPlane(Anterior, axis).normalized);
            Vector3 tipOffset = inst.Tip.localPosition;
            Vector3 rootOutside = outside - along * tipOffset;
            if (StraightPaths)
                yield return Tween(seconds * 0.45f, s =>
                {
                    Vector3 lift = Vector3.up * 0.15f * Mathf.Sin(Mathf.PI * s);
                    inst.transform.SetPositionAndRotation(Vector3.Lerp(start.position, rootOutside, s) + lift, Quaternion.Slerp(start.rotation, along, s));
                });
            else yield return Transit(inst.transform, tipOffset, new Pose(rootOutside, along), seconds * 0.6f);
            if (StraightPaths) { yield return Tween(seconds * 0.55f, s => Through(inst, port, pivot + axis * Mathf.Lerp(-0.14f, depth, s), roll)); yield break; }
            // In along the axis, turned the same way all the way: placed through the pivot while its tip was still
            // outside, the instrument pointed out of the body (its handle 30 cm into the patient) until the tip passed it.
            inst.Port = port;
            // Not into a soft body on the port's line: stopped 5 mm short of it, past the cannula (the bag's introducer
            // went 7 cm in along the epigastric port's line through the lifted gall bladder, c34).
            float reach = Vector3.Dot(SoftClearGoal(inst, port, pivot + axis * depth, false) - pivot, axis);
            if (reach < depth) depth = Mathf.Max(reach, port.Inside + 0.01f);
            yield return Tween(seconds * 0.55f, s => inst.transform.SetPositionAndRotation(pivot + axis * ShaftDepth(inst, port, axis, SolidOn ? SolidDepth(inst, port, axis, Mathf.Lerp(-0.14f, depth, s)) : Mathf.Lerp(-0.14f, depth, s)) - along * tipOffset, along));      // ShaftDepth: -surgeo-lap-shaft-guard 1 (the depth itself when off)
        }

        /// <summary>Out of the port along its axis and back to the table (up, across and down, <see cref="Transit"/>).</summary>
        protected IEnumerator Withdraw(LapInstrument inst, float seconds)
        {
            if (inst == null) yield break;
            Trocar port = inst.Port;
            if (port != null)
            {
                Vector3 axis = inst.transform.forward, pivot = port.transform.position;
                Vector3 from = inst.Tip.position;
                float d0 = Vector3.Dot(from - pivot, axis);
                if (StraightPaths) yield return Tween(seconds * 0.5f, s => inst.PlaceTip(pivot + axis * Mathf.Lerp(d0, -0.14f, s), pivot, Anterior));
                else
                {
                    // Out along its axis, turned the same way: placed through the pivot once its tip was out, it turned
                    // round and its handle went into the patient.
                    Quaternion rot = inst.transform.rotation;
                    Vector3 tipLocal = inst.Tip.localPosition;
                    yield return Tween(seconds * 0.5f, s => inst.transform.SetPositionAndRotation(pivot + axis * Mathf.Lerp(d0, -0.14f, s) - rot * tipLocal, rot));
                }
            }
            inst.Port = null;
            if (_rest.TryGetValue(inst.transform, out Pose rest))
            {
                if (!StraightPaths) { yield return Transit(inst.transform, inst.Tip.localPosition, rest, seconds * 0.7f); yield break; }
                Pose start = new Pose(inst.transform.position, inst.transform.rotation);
                yield return Tween(seconds * 0.5f, s =>
                {
                    Vector3 lift = Vector3.up * 0.12f * Mathf.Sin(Mathf.PI * s);
                    inst.transform.SetPositionAndRotation(Vector3.Lerp(start.position, rest.position, s) + lift, Quaternion.Slerp(start.rotation, rest.rotation, s));
                });
            }
        }

        /// <summary>A free (portless) instrument back to the table.</summary>
        protected IEnumerator HomeFree(LapInstrument inst, float seconds)
        {
            if (inst == null) yield break;
            if (!_rest.TryGetValue(inst.transform, out Pose rest)) { Debug.LogWarning("[Surgeo] Lap surgeon: no place on the tray for " + inst.name + "."); yield break; }
            Pose start = new Pose(inst.transform.position, inst.transform.rotation);
            if (StraightPaths) yield return Tween(seconds, s => inst.transform.SetPositionAndRotation(Vector3.Lerp(start.position, rest.position, s) + Vector3.up * 0.1f * Mathf.Sin(Mathf.PI * s), Quaternion.Slerp(start.rotation, rest.rotation, s)));
            else yield return Transit(inst.transform, inst.Tip.localPosition, rest, seconds);
            inst.transform.SetPositionAndRotation(rest.position, rest.rotation);
            Debug.Log("[Surgeo] Lap surgeon: " + inst.name + " back on the tray at " + rest.position.ToString("F2") + ".");
        }

        // ------------------------------------------------------------------ things that open

        readonly Dictionary<Transform, Vector3> _fullScale = new Dictionary<Transform, Vector3>();

        /// <summary>Shows a thing growing to its full size (a bag unfolding out of its introducer) instead of appearing whole.</summary>
        protected IEnumerator ShowGrowing(Transform t, float seconds, float from = 0.12f, float to = 1f)
        {
            if (t == null) yield break;
            if (!_fullScale.TryGetValue(t, out Vector3 full)) _fullScale[t] = full = t.localScale;
            t.localScale = full * from;
            t.gameObject.SetActive(true);
            yield return Tween(seconds, s => t.localScale = full * Mathf.Lerp(from, to, s));
        }

        /// <summary>
        /// True when the bag's pouch (its axis from the ring down to depth, at the scale) lies in the gas with the
        /// introducer's tip at the point (the pouch hangs from the ring 3.5 cm below the tip, on the instrument's down).
        /// </summary>
        protected bool PouchInGas(Trocar port, Vector3 tip, float scale, float depth)
        {
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            if (clear == null || !clear.GasKnown || port == null) return true;
            Vector3 axis = (tip - port.transform.position).normalized;
            Vector3 up = Vector3.ProjectOnPlane(Anterior, axis);
            if (up.sqrMagnitude < 1e-8f) return true;
            Quaternion rot = Quaternion.LookRotation(axis, up.normalized);
            for (float d = 0f; d <= depth + 1e-5f; d += 0.006f)
                if (clear.Where(tip + rot * (new Vector3(0f, -0.035f - d, 0.02f) * scale)) == 2) return false;
            return true;
        }

        protected IEnumerator Jaws(LapInstrument inst, float to, float seconds)
        {
            if (inst == null) yield break;
            float from = inst.Jaw;
            yield return Tween(seconds, s => inst.Jaw = Mathf.Lerp(from, to, s));
        }

        // ------------------------------------------------------------------ holds

        /// <summary>
        /// Where jaws take hold of a soft body: of the points on its surface within reach of the point aimed at (often
        /// inside the body: a tube's centre), the nearest one the shaft reaches from the pivot without passing through
        /// the body (the segment from the pivot to 1.5 mm outside it crosses none of the surface's triangles). surface: the
        /// point; outward: the surface's normal there. False (surface = aim) when none is found. The grasps had aimed at
        /// the gall bladder's centre line 4 to 6 mm to the front: the jaws went into its lumen and the shaft after them.
        /// </summary>
        protected static bool SurfaceGrip(SoftBodyObject body, Vector3 aim, Vector3 pivot, float reach, out Vector3 surface, out Vector3 outward)
        {
            surface = aim;
            outward = (pivot - aim).sqrMagnitude > 1e-10f ? (pivot - aim).normalized : Vector3.up;
            if (body == null || body.State == null) return false;
            SoftBodyState s = body.State;
            int n = s.ParticleCount;
            int[] tris = s.Surface.RawTriangles;
            int slots = s.Surface.TriangleSlotCount;
            if (n == 0 || slots == 0) return false;
            Matrix4x4 m = body.SimToWorld;
            var world = new Vector3[n];
            var normal = new Vector3[n];
            var on = new bool[n];
            Vector3 centre = Vector3.zero;
            for (int i = 0; i < n; i++) { world[i] = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.Positions[i])); centre += world[i]; }
            centre /= n;
            // Area weighted normals at the surface's particles, turned to face out of the body (the outer surface has the
            // most area, so the sum over all triangles of normal . (triangle - centre) is positive when they face out).
            double facing = 0.0;
            for (int t = 0; t < slots; t++)
            {
                int a = tris[3 * t], b = tris[3 * t + 1], c = tris[3 * t + 2];
                if (a < 0 || b < 0 || c < 0 || a >= n || b >= n || c >= n) continue;
                Vector3 nn = Vector3.Cross(world[b] - world[a], world[c] - world[a]);
                normal[a] += nn; normal[b] += nn; normal[c] += nn;
                on[a] = on[b] = on[c] = true;
                facing += Vector3.Dot(nn, (world[a] + world[b] + world[c]) / 3f - centre);
            }
            float sign = facing >= 0.0 ? 1f : -1f;
            int facingAway = 0, blocked = 0;
            var candidates = new List<int>();
            for (int i = 0; i < n; i++) if (on[i] && (world[i] - aim).sqrMagnitude <= reach * reach) candidates.Add(i);
            candidates.Sort((x, y) => (world[x] - aim).sqrMagnitude.CompareTo((world[y] - aim).sqrMagnitude));
            int tried = 0;
            foreach (int i in candidates)
            {
                Vector3 nn = normal[i] * sign;
                if (nn.sqrMagnitude < 1e-20f) continue;
                nn.Normalize();
                Vector3 p = world[i], toPivot = pivot - p;
                // It faces the pivot (else the shaft would reach it through the body).
                if (Vector3.Dot(nn, toPivot) <= 0.05f * toPivot.magnitude) { facingAway++; continue; }
                if (++tried > 400) break;
                Vector3 q = p + nn * 0.0015f;
                if (SegmentCrosses(pivot, q, world, tris, slots, out _)) { blocked++; continue; }
                surface = p;
                outward = nn;
                return true;
            }
            // None: where the line from the pivot to the point aimed at first meets the surface (the near side of
            // whatever lies in front of it): the shaft reaches that without passing through the body.
            if (SegmentCrosses(pivot, aim, world, tris, slots, out Vector3 hit))
            {
                Debug.Log("[Surgeo] Lap surgeon: no point of " + body.name + " within " + (reach * 1000f).ToString("0") + " mm of the aim is reached from the pivot (" + candidates.Count + " near, " + facingAway + " face away, " + blocked + " behind the body): it is taken where the line to the aim first meets it, " + (Vector3.Distance(hit, aim) * 1000f).ToString("0") + " mm from the aim.");
                surface = hit;
                outward = (pivot - hit).normalized;
                return true;
            }
            return false;
        }

        /// <summary>True when the segment p0 p1 crosses one of the triangles (world corners); first: the crossing nearest p0.</summary>
        /// <summary>
        /// A point in the retrieval bag (its Bag transform, at the introducer's tip): the centre of its ring (the mouth,
        /// 3.5 cm below the tip and 2 cm on) and depth (m) further down into the pouch. The specimen had been carried to
        /// the tip itself and packed 2 to 2.5 cm below it, above the mouth: onto the introducer and outside the bag.
        /// </summary>
        protected static Vector3 BagPoint(Transform bag, float depth) => bag.TransformPoint(new Vector3(0f, -0.035f - depth, 0.02f));

        /// <summary>True when a shaft from the port's pivot to the point (less spare at its end) passes no surface of any active soft body.</summary>
        protected bool ShaftClearOfAll(Trocar port, Vector3 point, float spare)
        {
            if (_allSoft == null) _allSoft = FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None);
            foreach (SoftBodyObject b in _allSoft)
                if (b != null && b.isActiveAndEnabled && b.State != null && !ShaftClearOf(port, b, point, spare)) return false;
            return true;
        }

        /// <summary>True when a shaft from the port's pivot to the point (less spare at its end) passes no surface of the body.</summary>
        protected bool ShaftClearOf(Trocar port, SoftBodyObject body, Vector3 point, float spare)
        {
            if (port == null || body == null || body.State == null) return true;
            Vector3 pivot = port.transform.position, dir = point - pivot;
            float len = dir.magnitude;
            if (len <= spare + 1e-4f) return true;
            SoftBodyState s = body.State;
            int n = s.ParticleCount;
            if (!_worldScratch.TryGetValue(body, out Vector3[] world) || world.Length < n) _worldScratch[body] = world = new Vector3[n];
            Matrix4x4 m = body.SimToWorld;
            for (int i = 0; i < n; i++) world[i] = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.Positions[i]));
            Vector3 end = pivot + dir * ((len - spare) / len), axis = dir / len;
            // The axis and four lines along a 5 mm shaft's surface, 1 mm out.
            Vector3 side1 = Vector3.Cross(axis, Mathf.Abs(axis.y) < 0.9f ? Vector3.up : Vector3.right).normalized, side2 = Vector3.Cross(axis, side1);
            for (int k = 0; k < 5; k++)
            {
                Vector3 o = k == 0 ? Vector3.zero : (k == 1 ? side1 : k == 2 ? -side1 : k == 3 ? side2 : -side2) * 0.0035f;
                if (SegmentCrosses(pivot + o, end + o, world, s.Surface.RawTriangles, s.Surface.TriangleSlotCount, out _)) return false;
            }
            return true;
        }

        static bool SegmentCrosses(Vector3 p0, Vector3 p1, Vector3[] world, int[] tris, int slots, out Vector3 first)
        {
            Vector3 lo = Vector3.Min(p0, p1), hi = Vector3.Max(p0, p1), d = p1 - p0;
            int n = world.Length;
            float best = float.MaxValue;
            first = p1;
            for (int t = 0; t < slots; t++)
            {
                int ia = tris[3 * t], ib = tris[3 * t + 1], ic = tris[3 * t + 2];
                if (ia < 0 || ib < 0 || ic < 0 || ia >= n || ib >= n || ic >= n) continue;
                Vector3 a = world[ia], b = world[ib], c = world[ic];
                if (Mathf.Max(a.x, Mathf.Max(b.x, c.x)) < lo.x || Mathf.Min(a.x, Mathf.Min(b.x, c.x)) > hi.x) continue;
                if (Mathf.Max(a.y, Mathf.Max(b.y, c.y)) < lo.y || Mathf.Min(a.y, Mathf.Min(b.y, c.y)) > hi.y) continue;
                if (Mathf.Max(a.z, Mathf.Max(b.z, c.z)) < lo.z || Mathf.Min(a.z, Mathf.Min(b.z, c.z)) > hi.z) continue;
                // Moller and Trumbore, the segment as a ray with t in [0, 1].
                Vector3 e1 = b - a, e2 = c - a, pv = Vector3.Cross(d, e2);
                float det = Vector3.Dot(e1, pv);
                if (Mathf.Abs(det) < 1e-14f) continue;
                float inv = 1f / det;
                Vector3 tv = p0 - a;
                float u = Vector3.Dot(tv, pv) * inv;
                if (u < 0f || u > 1f) continue;
                Vector3 qv = Vector3.Cross(tv, e1);
                float v = Vector3.Dot(d, qv) * inv;
                if (v < 0f || u + v > 1f) continue;
                float tt = Vector3.Dot(e2, qv) * inv;
                if (tt >= 0f && tt <= 1f && tt < best) best = tt;
            }
            if (best == float.MaxValue) return false;
            first = p0 + d * best;
            return true;
        }

        /// <summary>
        /// The tip's goal for jaws that take hold at a point on a surface: on the line from the pivot, short of the point by
        /// how far the jaws reach past the tip less 1 mm, so the jaws' ends touch the surface instead of going into it.
        /// </summary>
        protected static Vector3 TipToGrip(LapInstrument inst, Trocar port, Vector3 surface)
        {
            if (inst == null || port == null) return surface;
            Vector3 axis = surface - port.transform.position;
            if (axis.sqrMagnitude < 1e-10f) return surface;
            axis.Normalize();
            return surface - axis * Mathf.Max(0.001f, inst.JawReach() - 0.001f);
        }

        /// <summary>
        /// The jaws take hold of the body near the point aimed at: the grip point on its surface the shaft reaches from the
        /// port (<see cref="SurfaceGrip"/>), the tip moved there with the jaws open, the jaws closed to a bite, the tissue
        /// there held. Returns the grip point (the aim when none is found: the old way, logged).
        /// </summary>
        protected IEnumerator GripSurface(LapInstrument inst, Trocar port, SoftBodyObject body, Vector3 aim, float reach, float radius, int owner, float seconds, Action<Vector3, int> done)
        {
            if (inst == null || port == null || body == null) { done?.Invoke(aim, 0); yield break; }
            bool found = SurfaceGrip(body, aim, port.transform.position, reach, out Vector3 surface, out _);
            if (!found) Debug.Log("[Surgeo] Lap surgeon: " + inst.name + " found no point of " + body.name + " it reaches from its port without passing through it; aims at " + aim.ToString("F3") + ".");
            else Debug.Log("[Surgeo] Lap surgeon: " + inst.name + " takes " + body.name + " on its surface " + (Vector3.Distance(surface, aim) * 1000f).ToString("0") + " mm from the point aimed at.");
            yield return Jaws(inst, 1f, 0.4f);
            yield return MoveTipToGrip(inst, port, found ? TipToGrip(inst, port, surface) : aim, seconds);
            yield return Jaws(inst, 0.15f, 0.4f);
            int held = Grab(body, found ? surface : inst.Tip.position, radius, owner, inst.Tip);
            done?.Invoke(found ? surface : aim, held);
        }

        /// <summary>As MoveTip, for jaws going to take hold: they may reach the surface (their length past the tip, and 2 mm).</summary>
        protected IEnumerator MoveTipToGrip(LapInstrument inst, Trocar port, Vector3 to, float seconds)
        {
            _gripping = inst;
            try { yield return MoveTip(inst, port, to, seconds); }
            finally { _gripping = null; }
        }

        /// <summary>The particles of the body within radius of the point are held and follow the transform (a grasper's tip).</summary>
        readonly HashSet<int> _stiff = new HashSet<int>();

        protected int Grab(SoftBodyObject body, Vector3 point, float radius, int owner, Transform follow)
        {
            if (body == null || body.State == null) return 0;
            _scratch.Clear();
            body.FindParticlesNear(point, radius, _scratch);
            // Not the particles a bed or a joint holds stiffly (taken by the pouch's grasper, the gall bladder's bed was
            // pulled 17 mm from its place on the liver and lay 5 mm in it, c47).
            _stiff.Clear();
            var items = body.State.Attachments.Items;
            for (int i = 0; i < body.State.Attachments.Count; i++) if (items[i].Compliance <= 1e-4f && items[i].Owner != owner) _stiff.Add(items[i].Particle);
            int before = _scratch.Count;
            _scratch.RemoveAll(p => _stiff.Contains(p));
            if (_scratch.Count < before) Debug.Log("[Surgeo] Lap surgeon: " + body.name + ": " + (before - _scratch.Count) + " of " + before + " particles near the jaws are held by its bed or a joint; the jaws take the other " + _scratch.Count + ".");
            // Too few left (all 49 round Hartmann's pouch lay in the bed's bands and the jaws took none: the pouch was
            // not drawn out, Calot's triangle stayed shut and the clip applier went for the artery through the left portal
            // vein, c51): the free particles a little farther out; at the last the ones near the jaws, bed and all.
            int least = Mathf.Max(8, before / 3);
            float reach = radius;
            for (int k = 1; k <= 2 && _scratch.Count < least; k++)
            {
                float wider = radius * (k == 1 ? 1.5f : 2.25f);
                reach = wider;
                _scratch.Clear();
                body.FindParticlesNear(point, wider, _scratch);
                _scratch.RemoveAll(p => _stiff.Contains(p));
                Debug.Log("[Surgeo] Lap surgeon: " + body.name + ": within " + (wider * 1000f).ToString("0") + " mm of the jaws " + _scratch.Count + " particles no bed or joint holds.");
            }
            if (_scratch.Count < least)
            {
                _scratch.Clear();
                body.FindParticlesNear(point, radius, _scratch);
                Debug.Log("[Surgeo] Lap surgeon: " + body.name + ": the jaws take the " + _scratch.Count + " particles near them, held by its bed or not.");
            }
            // -surgeo-dissect-world-grasp: the jaws take the world's particles of this tissue directly (the paper's picked
            // particle); the old soft body's points ride on them. Before, the hold was on those points, placed from read-back
            // positions a step or two old, and reached the particles through their blocks (grasper pulled tissue it was not
            // touching, A11).
            bool onParticles = _scratch.Count > 0 && DissectWorld.Instance != null && DissectWorld.Instance.Grasp(body, point, reach, owner, follow);
            if (!onParticles) foreach (int p in _scratch) body.AddAttachment(p, body.GetParticleWorldPosition(p), HoldCompliance, 1f, owner, 0f);
            if (_scratch.Count > 0) _holds.Add(new Hold { Body = body, Owner = owner, Point = follow, Last = follow.position, Particles = onParticles ? _scratch.ToArray() : null });
            // The rest support lets go round the jaws: held where they lay as built (0.05 m/N), the particles next to the
            // grasp stayed while the held ones went with the jaws, and the wall between them stretched 23 to 31 mm
            // (census p1r, steps 10 and 12, 2026-10-14).
            SoftBodyRestSupport support = GraspSupportRelease > 0f ? body.GetComponent<SoftBodyRestSupport>() : null;
            if (support != null && _scratch.Count > 0)
            {
                _scratch.Clear();
                body.FindParticlesNear(point, GraspSupportRelease, _scratch);
                support.Release(_scratch);
                Debug.Log("[Surgeo] Lap surgeon: " + body.name + ": the rest support lets go of " + _scratch.Count + " particles within " + (GraspSupportRelease * 1000f).ToString("0") + " mm of the jaws.");
            }
            return _scratch.Count;
        }

        protected void LetGo(int owner)
        {
            DissectWorld.Instance?.LetGo(owner);
            for (int i = _holds.Count - 1; i >= 0; i--)
            {
                if (_holds[i].Owner != owner) continue;
                if (_holds[i].Body != null) _holds[i].Body.RemoveAttachments(owner);
                _holds.RemoveAt(i);
            }
        }

        protected void AddHold(SoftBodyObject body, int owner, Transform follow) => _holds.Add(new Hold { Body = body, Owner = owner, Point = follow, Last = follow.position });

        /// <summary>
        /// Opt-in: true when another owner moves this hold's targets with its tool (a checked coupled step); the hold is
        /// then not dragged here. Its last point still follows the tool, so a hold given back moves on from where it is.
        /// </summary>
        public Func<SoftBodyObject, int, bool> ExternalHold;

        /// <summary>The holds on the body now: the owner and the transform each follows.</summary>
        public void HoldsOn(SoftBodyObject body, List<(int owner, Transform point)> into)
        {
            into.Clear();
            foreach (Hold h in _holds) if (h.Body == body && h.Body != null) into.Add((h.Owner, h.Point));
        }

        /// <summary>A hold easing in: each attachment's offset from its particle, and the share of it applied now.</summary>
        sealed class HoldEase
        {
            public SoftBodyObject Body;
            public int Owner;
            public float Start, Seconds;
            public readonly List<int> Index = new List<int>(), Particle = new List<int>();
            public readonly List<Vec3> Offset = new List<Vec3>(), Applied = new List<Vec3>();
        }

        readonly List<HoldEase> _eases = new List<HoldEase>();

        /// <summary>
        /// The owner's holds on the body start where their particles are and reach their targets over seconds
        /// (smoothstep), still following their transform: a hold set far from its particle pulled it there in one step
        /// (the appendix packed into its bag went 104 mm in one frame, run bk8, step 13).
        /// </summary>
        protected void EaseHolds(SoftBodyObject body, int owner, float seconds)
        {
            if (body == null || body.State == null || seconds <= 0f) return;
            SoftBodyState st = body.State;
            var items = st.Attachments.Items;
            var e = new HoldEase { Body = body, Owner = owner, Start = Time.time, Seconds = seconds };
            for (int i = 0; i < st.Attachments.Count; i++)
            {
                if (items[i].Owner != owner) continue;
                e.Index.Add(i); e.Particle.Add(items[i].Particle);
                e.Offset.Add(st.Positions[items[i].Particle] - items[i].Target);
                e.Applied.Add(new Vec3(0f, 0f, 0f));
            }
            if (e.Index.Count == 0) return;
            _eases.Add(e);
            StepEases();
        }

        void StepEases()
        {
            for (int k = _eases.Count - 1; k >= 0; k--)
            {
                HoldEase e = _eases[k];
                SoftBodyState st = e.Body != null ? e.Body.State : null;
                if (st == null) { _eases.RemoveAt(k); continue; }
                float s = Mathf.Clamp01((Time.time - e.Start) / e.Seconds);
                float left = 1f - s * s * (3f - 2f * s);
                var items = st.Attachments.Items;
                for (int j = 0; j < e.Index.Count; j++)
                {
                    int i = e.Index[j];
                    // Gone or moved in the list (let go of, or another owner's removed): left as it is.
                    if (i >= st.Attachments.Count || items[i].Owner != e.Owner || items[i].Particle != e.Particle[j]) continue;
                    Vec3 off = e.Offset[j] * left;
                    items[i].Target = items[i].Target - e.Applied[j] + off;
                    e.Applied[j] = off;
                }
                if (s >= 1f) _eases.RemoveAt(k);
            }
        }

        protected void FollowHolds()
        {
            for (int i = 0; i < _holds.Count; i++)
            {
                Hold h = _holds[i];
                if (h.Body == null || h.Point == null) continue;
                if (ExternalHold != null && ExternalHold(h.Body, h.Owner)) { h.Last = h.Point.position; _holds[i] = h; continue; }
                Vector3 delta = h.Point.position - h.Last;
                if (delta.sqrMagnitude < 1e-12f) continue;
                h.Body.MoveAttachments(h.Owner, w => w + delta);
                h.Last = h.Point.position;
                _holds[i] = h;
            }
        }

        protected virtual void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { FollowHolds(); StepEases(); OverlapCensus(); }
            finally { Surgeo.Runtime.FrameCost.End("Script LapSurgeonBase FixedUpdate", fcStart); }
        }

        // ------------------------------------------------------------------ camera

        protected void Look(Vector3 pivot, float yaw, float pitch, float distance, float seconds = 1.5f)
        {
            if (!DirectCamera || Room == null) return;
            if (Director != null && Director.Endoscope != null && Director.Endoscope.InScope) Director.Endoscope.ExitScope();
            Room.FlyTo(new DesktopViewController.View { Name = Phase, Pivot = pivot, Yaw = yaw, Pitch = pitch, Distance = distance }, seconds / Mathf.Max(0.05f, Speed));
        }

        /// <summary>The scope looks at the point from about distance (world), followed smoothly; snap jumps there.</summary>
        protected void Scope(Vector3 target, float distance, bool snap = false)
        {
            _aimGoal = target;
            _distGoal = distance;
            _planTarget = target;
            if (snap || !_scopeOn) { _aim = target; _dist = distance; if (Director != null) Director.ResetPose(); }
            _scopeOn = true;
            if (DirectCamera && Director != null && Director.Endoscope != null && !Director.Endoscope.InScope) Director.Endoscope.EnterScope();
        }

        // ------------------------------------------------------------------ ports

        /// <summary>
        /// A trocar goes in: pushed along its axis with a twist, the wall tents in round it (skin, muscle and peritoneum
        /// move with the point) until the point goes through and the wall springs back round the cannula; then the
        /// obturator comes out. moment: a picture just before the point goes through.
        /// </summary>
        protected IEnumerator PlacePort(Trocar port, int dentId, float seconds, float tent = 0.018f, string moment = null)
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

        protected IEnumerator RemovePort(Trocar port, int dentId, float seconds)
        {
            if (port == null) yield break;
            yield return Tween(seconds, s => port.Insertion = 1f - s);
            if (Dent != null) Dent.Clear(dentId);
            port.gameObject.SetActive(false);
        }

        // ------------------------------------------------------------------ the opening and the closing

        /// <summary>
        /// Steps 1 to 4: skin incision at the umbilicus, Veress needle (two clicks) and the gas in (the wall rises), the
        /// camera port (twisted in, the wall tents and gives), the scope in and a look round (SurveyPoints).
        /// </summary>
        protected IEnumerator OpenAbdomen()
        {
            Vector3 umbFlat = UmbilicusFlat;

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
                if (StraightPaths) yield return Tween(1.6f, s => Scalpel.transform.SetPositionAndRotation(Vector3.Lerp(start.position, above, s) + Vector3.up * 0.1f * Mathf.Sin(Mathf.PI * s), Quaternion.Slerp(start.rotation, rot, s)));
                else yield return Transit(Scalpel.transform, Scalpel.Tip.localPosition, new Pose(above, rot), 1.6f);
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
                if (StraightPaths) yield return Tween(1.6f, s => Veress.transform.SetPositionAndRotation(Vector3.Lerp(start.position, rootAt(-0.05f), s) + Vector3.up * 0.1f * Mathf.Sin(Mathf.PI * s), Quaternion.Slerp(start.rotation, rot, s)));
                else yield return Transit(Veress.transform, Veress.Tip.localPosition, new Pose(rootAt(-0.05f), rot), 1.6f);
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
                // Insufflation: the wall rises (about 3 litres of CO2). The needle's dent is let go first (the wall has given
                // round it), so the rising wall is not dented again on every step.
                if (Dent != null) Dent.Clear(DentVeress);
                Look(umbFlat + Cranial * 0.02f, 0f, 6f, 0.75f, 1.5f);
                yield return Wait(1.2f);
                if (Director != null && Director.Insufflation != null && CameraPort != null)
                {
                    MeshBlend blend = Director.Insufflation;
                    Vector3 skinRest = entry;
                    Vector3 skinDomed = IncisionDomed.Length > 0 ? W(IncisionDomed[0]) : entry;
                    for (int half = 0; half < 2; half++)
                    {
                        float s0 = half * 0.5f;
                        yield return Tween(4.5f, u =>
                        {
                            float s = s0 + 0.5f * u;
                            blend.SetWeight(s);
                            // The needle rides on the rising wall.
                            Veress.transform.SetPositionAndRotation(rootAt(depth) + (skinDomed - skinRest) * s, rot);
                            if (Recogniser != null) Recogniser.Pressure = PressureMmHg * s;
                        });
                        if (half == 0) Moment("02b_abdomen_filling");
                    }
                }
                yield return Wait(0.8f);
                if (CameraPort != null) Look(CameraPort.transform.position, 0f, 45f, 0.4f, 1.2f);
                yield return Wait(0.8f);
                if (GasTubing != null) { GasTubing.gameObject.SetActive(false); GasTubing.SetParent(transform, true); }
                if (Dent != null) Dent.Clear(DentVeress);
                yield return HomeFree(Veress, 1.2f);
            }
            Done("02_veress_insufflation");

            // 3. The camera port (twisted in; the wall tents and gives).
            Enter(3);
            if (CameraPort != null)
            {
                Look(CameraPort.transform.position, 10f, 45f, 0.3f, 1.0f);
                yield return PlacePort(CameraPort, DentOf(0), 3.2f, moment: "03a_camera_trocar_tenting");
                if (GasTubing != null)
                {
                    // The gas line on the camera port's tap (the tap stands out along the port's local x, by its head).
                    GasTubing.SetParent(CameraPort.Body, false);
                    GasTubing.localPosition = new Vector3(CameraPort.Diameter > 0.008f ? 0.037f : 0.03f, 0f, -CameraPort.PivotDepth - 0.055f);
                    GasTubing.localRotation = Quaternion.LookRotation(new Vector3(1f, 0f, -0.6f).normalized, Vector3.up);
                    GasTubing.gameObject.SetActive(true);
                }
            }
            Done("03_camera_port");

            // 4. The scope in through the port and a look round.
            Enter(4);
            if (Director != null && Director.Scope != null && CameraPort != null)
            {
                Transform scope = Director.Scope;
                Vector3 axis = CameraPort.transform.forward, pivot = CameraPort.transform.position;
                Quaternion rot = Quaternion.LookRotation(axis, Vector3.ProjectOnPlane(Anterior, axis).normalized);
                Vector3 tipLocal = Director.Endoscope.Tip.localPosition;
                Pose start = new Pose(scope.position, scope.rotation);
                if (StraightPaths) yield return Tween(1.4f, s => scope.SetPositionAndRotation(Vector3.Lerp(start.position, pivot - axis * 0.12f - rot * tipLocal, s), Quaternion.Slerp(start.rotation, rot, s)));
                else yield return Transit(scope, tipLocal, new Pose(pivot - axis * 0.12f - rot * tipLocal, rot), 1.6f);
                // The view switches to the scope while it slides down the cannula into the abdomen.
                if (DirectCamera && Director.Endoscope != null) Director.Endoscope.EnterScope();
                yield return Tween(2.2f, s => scope.SetPositionAndRotation(pivot + axis * Mathf.Lerp(-0.12f, 0.06f, s) - rot * tipLocal, rot));
                _aim = Director.Endoscope.ViewPose().position + Director.Endoscope.ViewPose().rotation * Vector3.forward * 0.08f;
                _dist = 0.08f;
                foreach (Vector3 p in SurveyPoints)
                {
                    Scope(W(p), 0.11f);
                    yield return Wait(2.4f);
                }
            }
            Done("04_scope_survey");
        }

        /// <summary>A working port placed under vision: the scope looks at the inside of the wall where it comes through.</summary>
        protected IEnumerator PlaceWorkingPort(int index, float seconds, string moment)
        {
            if (index < 0 || index >= WorkingPorts.Length || WorkingPorts[index] == null) yield break;
            Trocar port = WorkingPorts[index];
            Scope(port.transform.position + port.transform.forward * 0.02f, 0.09f);
            yield return Wait(1.8f);
            if (Incisions.Length > index + 1 && Incisions[index + 1] != null) Incisions[index + 1].SetActive(true);
            yield return PlacePort(port, DentOf(index + 1), seconds, moment: moment);
        }

        /// <summary>
        /// The closing: the working ports out under vision (no bleeding from the sites), the scope out, the gas out, the
        /// camera port out (step portsOut), the skin closed at every port (step closed), done (step done).
        /// </summary>
        protected IEnumerator CloseAbdomen(int portsOut, int closed, int done)
        {
            Enter(portsOut);
            for (int i = WorkingPorts.Length - 1; i >= 0; i--)
            {
                Trocar port = WorkingPorts[i];
                if (port == null || !port.gameObject.activeSelf) continue;
                Scope(port.transform.position + port.transform.forward * 0.03f, 0.08f);
                yield return Wait(1.2f);
                yield return RemovePort(port, DentOf(i + 1), 1.4f);
                yield return Wait(0.6f);
            }
            _scopeOn = false;
            Vector3 umbFlat = UmbilicusFlat;
            if (Director != null)
            {
                if (Director.Endoscope != null) Director.Endoscope.ExitScope();
                if (StraightPaths || Director.Scope == null || Director.Endoscope == null || Director.Endoscope.Tip == null || CameraPort == null) Director.ParkScope();
                else
                {
                    // The scope out along its port and back to the tray (it had vanished from the port at once).
                    Look(umbFlat - Cranial * 0.02f, 0f, 6f, 0.75f, 1.2f);
                    Transform scope = Director.Scope;
                    Vector3 tipLocal = Director.Endoscope.Tip.localPosition, pivot = CameraPort.transform.position, axis = scope.forward;
                    Quaternion rot = scope.rotation;
                    float d0 = Vector3.Dot(Director.Endoscope.Tip.position - pivot, axis);
                    yield return Tween(1.2f, s => scope.SetPositionAndRotation(pivot + axis * Mathf.Lerp(d0, -0.12f, s) - rot * tipLocal, rot));
                    if (Director.HasScopeRest) yield return Transit(scope, tipLocal, new Pose(Director.ScopeRestPosition, Director.ScopeRestRotation), 1.6f);
                    else Director.ParkScope();
                }
            }
            Look(umbFlat - Cranial * 0.02f, 0f, 6f, 0.75f, 1.2f);
            yield return Wait(1.0f);
            if (Director != null && Director.Insufflation != null)
            {
                MeshBlend blend = Director.Insufflation;
                if (Director.TableTilt != null && Director.TableTilt.Weight > 0f) Director.TableTilt.AnimateTo(0f, 4f / Mathf.Max(0.05f, Speed));
                foreach (MeshBlend m in Director.Moves) if (m != null && m.Weight > 0f) m.AnimateTo(0f, 3f / Mathf.Max(0.05f, Speed));
                yield return Tween(6f, s =>
                {
                    blend.SetWeight(1f - s);
                    if (Recogniser != null) Recogniser.Pressure = PressureMmHg * (1f - s);
                });
            }
            if (GasTubing != null) GasTubing.gameObject.SetActive(false);
            yield return RemovePort(CameraPort, DentOf(0), 1.2f);
            Done(Tag(portsOut, "ports_out"));

            // The skin closed at every port site (the wall is flat again: the sites' rest points).
            Enter(closed);
            Vector3 centre = Vector3.zero;
            int n = 0;
            foreach (Vector3 p in IncisionRest) { centre += W(p); n++; }
            centre = n > 0 ? centre / n : umbFlat;
            float spread = 0f;
            foreach (Vector3 p in IncisionRest) spread = Mathf.Max(spread, Vector3.Distance(W(p), centre));
            Look(centre, 0f, 64f, Mathf.Clamp(spread * 2.6f, 0.22f, 0.5f), 1.4f);
            yield return Wait(1.0f);
            for (int i = 0; i < Incisions.Length; i++)
            {
                if (Incisions[i] != null) Incisions[i].SetActive(false);
                if (i < Closures.Length && Closures[i] != null) Closures[i].SetActive(true);
                yield return Wait(0.8f);
            }
            if (Recogniser != null) Recogniser.Closed = true;
            Done(Tag(closed, "closed"));

            Enter(done);
            yield return Wait(1.5f);
            Done(Tag(done, "done"));
        }

        // ------------------------------------------------------------------ tissue helpers

        /// <summary>
        /// Coagulation by an energy device's jaws on a layered body: the particles within 3.5 mm of the segment (world,
        /// now) get the amount, those out to 7 mm less (the heat spread).
        /// </summary>
        protected static void Coagulate(LayeredTissueBody body, Vector3 a, Vector3 b, float amount)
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

        /// <summary>Where the particles of a body whose rest position lies within radius of a point (world) are now (their mean).</summary>
        protected static Vector3 CurrentNear(SoftBodyObject body, Vector3 restWorld, float radius)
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
        protected static Vector3 SheetNormal(SoftBodyObject body, Vector3 point)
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
        /// An energy device's cut through a sheet between two points (world): blade sweeps along the line, the edge across
        /// the sheet (along its normal), in steps; reports how many sweeps cut.
        /// </summary>
        protected IEnumerator SealCut(CuttableObject target, LayeredTissueBody body, Vector3 p0, Vector3 p1, Vector3 normal, int steps, Action<int> done)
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

        /// <summary>
        /// A tube body's centre point at the rest point (world): the mean of the particles whose rest position lies within
        /// halfWidth of the plane across axis there and within reach of the point.
        /// </summary>
        protected static Vector3 TubePoint(SoftBodyObject body, Vector3 restPoint, Vector3 axis, float halfWidth = 0.003f, float reach = 0.012f)
        {
            if (body == null || body.State == null) return restPoint;
            SoftBodyState s = body.State;
            Matrix4x4 m = body.SimToWorld;
            Vector3 sum = Vector3.zero;
            int n = 0;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i]));
                if (Mathf.Abs(Vector3.Dot(rest - restPoint, axis)) > halfWidth || (rest - restPoint).sqrMagnitude > reach * reach) continue;
                sum += body.GetParticleWorldPosition(i);
                n++;
            }
            return n > 0 ? sum / n : restPoint;
        }

        /// <summary>A tube body's outer radius (m) round its current axis at the point: the farthest particles of the cross section (90th percentile).</summary>
        protected static float TubeRadius(SoftBodyObject body, Vector3 centre, Vector3 axis, float fallback = 0.004f)
        {
            if (body == null || body.State == null) return fallback;
            var r = new List<float>();
            for (int i = 0; i < body.State.ParticleCount; i++)
            {
                Vector3 d = body.GetParticleWorldPosition(i) - centre;
                float along = Vector3.Dot(d, axis);
                if (Mathf.Abs(along) > 0.002f) continue;
                float radial = (d - axis * along).magnitude;
                if (radial < 0.012f) r.Add(radial);
            }
            if (r.Count == 0) return fallback;
            r.Sort();
            return r[Mathf.Clamp((int)(r.Count * 0.9f), 0, r.Count - 1)];
        }

        /// <summary>
        /// Scissors (or a blade) closing across a tube body at the point: blade sweeps through it across its axis, up to
        /// three passes until the check says it is through.
        /// </summary>
        protected IEnumerator CutAcross(LayeredTissueBody tube, LapInstrument scissors, Vector3 centre, Vector3 axis, float half, int steps, Func<bool> through)
        {
            CuttableObject target = tube != null ? tube.GetComponent<CuttableObject>() : null;
            if (target == null) yield break;
            Vector3 across = Vector3.ProjectOnPlane(Anterior, axis).normalized;
            Vector3 edge = Vector3.Cross(axis, across).normalized;
            float from = scissors != null ? scissors.Jaw : 1f;
            int done = 0;
            for (int pass = 0; pass < 3; pass++)
            {
                Vector3 o = axis * (pass == 0 ? 0f : pass == 1 ? 0.001f : -0.001f);
                tube.ResetBlade();
                for (int i = 0; i < steps; i++)
                {
                    while (Paused) yield return _wait;
                    Vector3 p0 = centre + o + across * Mathf.Lerp(half, -half, (float)i / steps), p1 = centre + o + across * Mathf.Lerp(half, -half, (float)(i + 1) / steps);
                    var sweep = new BladeSweep(CoreConvert.ToVec3(p0 + edge * half), CoreConvert.ToVec3(p0 - edge * half), CoreConvert.ToVec3(p1 + edge * half), CoreConvert.ToVec3(p1 - edge * half), CoreConvert.ToVec3(axis), 0.3f, 5f, 7332);
                    if (target.TryCut(in sweep, 5f, out CutResult r)) done++;
                    if (scissors != null) scissors.Jaw = Mathf.Lerp(from, 0f, (float)(i + 1) / steps);
                    yield return _wait;
                }
                tube.ResetBlade();
                if (through != null && through()) break;
                if (scissors != null) scissors.Jaw = 1f;
            }
            Debug.Log("[Surgeo] Lap surgeon: scissors made " + done + " cuts across " + tube.name + ".");
        }
    }
}

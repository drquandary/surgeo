using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// The hollow organ lab: a scripted test of a hollow organ wall (<see cref="LayeredTissueSpec.Shell"/>) on an
    /// appendix. The organ follows the centre line and calibre of the BodyParts3D appendix; its wall has three layers
    /// (serosa with the longitudinal muscle, circular muscle, submucosa with mucosa). Steps (each ends with a milestone,
    /// so -surgeo-demo-surgery -surgeo-step-shots saves a picture of every one):
    ///   1 seromuscular  a 25 mm cut along the top of the organ, 1.2 mm deep: through the serosa and the muscle, the
    ///                   mucosa stays whole
    ///   2 enterotomy    a second pass along the same line, 2.8 mm deep: through the wall into the lumen
    ///   3 open          the two wound edges are drawn 4 mm apart: the cut wall shows its layers, the mucosa inside
    ///   4 transection   one stroke across the organ near its base, the blade passing below it: all the way round, the
    ///                   organ falls into two pieces
    ///   5 remove        a grasper takes the free piece and lifts it away (the rest of the organ stays)
    ///   6 hold          hold still and measure
    /// A soft attachment holds every particle near where it started (Support; it stands in for the mesoappendix and the
    /// neighbouring bowel, which the model does not include); the open base is pinned. The panel shows the frame time,
    /// the physics step, the cuts, the pieces; the end of the run writes one summary line to the log ("Surgeo: hollow
    /// organ lab summary: ..."). P plays the script, Backspace rebuilds, H hides the panel.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Hollow Organ Lab")]
    public sealed class HollowOrganLab : MonoBehaviour, ISurgeoScriptedRun
    {
        public LayeredTissueBody Organ;
        [Tooltip("Scalpel root; its Base and Tip children are the ends of the cutting edge.")]
        public Transform Scalpel, ScalpelBase, ScalpelTip;
        [Tooltip("Grasper root; its Jaw child is the point that holds the tissue.")]
        public Transform Grasper, GrasperJaw;
        public DesktopViewController Director;
        public bool Visible = true;

        [Header("Organ (local space of the organ, metres)")]
        [Tooltip("Centre line of the organ from its base to its tip, and the outer radius at each point.")]
        public Vector3[] Centreline = Array.Empty<Vector3>();
        public float[] Radii = Array.Empty<float>();

        [Header("Script (metres, seconds)")]
        public float IncisionFrom = 0.35f, IncisionTo = 0.68f;
        public float SeromuscularDepth = 0.0012f;
        public float EnterotomyDepth = 0.0028f;
        [Tooltip("Where the organ is transected, as a fraction of its length from the base.")]
        public float TransectionAt = 0.16f;
        [Tooltip("Where the grasper takes the free piece, as a fraction of the length.")]
        public float GraspAt = 0.8f;
        public float GraspRadius = 0.006f;
        public Vector3 LiftBy = new Vector3(0.02f, 0.035f, -0.01f);
        public float BladeSpeed = 0.02f;
        [Tooltip("Compliance of the soft hold on every particle (m/N).")]
        public float SupportCompliance = 0.05f;

        public bool ScriptedRunActive => _running;
        public bool ScriptedRunFinished { get; private set; }
        public string StatusLine => "step " + _step + "; " + Metrics(false);
        public event Action<string> Milestone;

        private const int SupportOwner = 5201, GraspOwner = 5202;
        private bool _running, _measure;
        private string _step = "idle";
        private Coroutine _run;
        private Vector3 _scalpelHome, _grasperHome;
        private Quaternion _scalpelHomeRot, _grasperHomeRot;
        private readonly List<float> _frameMs = new List<float>(8192);
        private float _physicsMs, _physicsMaxMs, _frameSmoothed;
        private int _pieces = 1, _gcAtStart;
        private readonly List<int> _pieceOf = new List<int>();
        private GUIStyle _style;
        private string _hudText;
        private GUIContent _hudContent;
        private float _hudTime, _hudHeight;
        private int _styleHeight;

        private void Awake()
        {
            Time.fixedDeltaTime = 1f / 60f;
            Time.maximumDeltaTime = 0.05f;
        }

        private void Start()
        {
            if (Scalpel != null) { _scalpelHome = Scalpel.position; _scalpelHomeRot = Scalpel.rotation; }
            if (Grasper != null) { _grasperHome = Grasper.position; _grasperHomeRot = Grasper.rotation; }
            string arg = SurgeoCommandLine.Value("-surgeo-hud");
            if (arg == "0" || arg == "off") Visible = false;
            if (SurgeoCommandLine.Value("-surgeo-vsync") == "0")
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = -1;
            }
            StartCoroutine(SupportWhenBuilt());
        }

        private IEnumerator SupportWhenBuilt()
        {
            while (Organ == null || Organ.Model == null) yield return null;
            Support(null);
        }

        private void Update()
        {
            if (SurgeoInput.KeyDown(SurgeoKey.H)) Visible = !Visible;
            if (SurgeoInput.KeyDown(SurgeoKey.P) && !_running) BeginScriptedRun();
            if (SurgeoInput.KeyDown(SurgeoKey.Backspace)) ResetLab();
            float ms = Time.unscaledDeltaTime * 1000f;
            _frameSmoothed = _frameSmoothed <= 0f ? ms : Mathf.Lerp(_frameSmoothed, ms, 0.05f);
            if (_measure) _frameMs.Add(ms);
            if (SoftBodyManager.HasInstance)
            {
                float p = SoftBodyManager.Instance.LastStepMilliseconds;
                _physicsMs = Mathf.Lerp(_physicsMs, p, 0.05f);
                if (_measure) _physicsMaxMs = Mathf.Max(_physicsMaxMs, p);
            }
        }

        // ------------------------------------------------------------------ control

        public void BeginScriptedRun()
        {
            ResetLab();
            if (Director != null) Director.ReleaseToScript();
            ScriptedRunFinished = false;
            _run = StartCoroutine(Run());
        }

        public void ResetLab()
        {
            if (_run != null) StopCoroutine(_run);
            _run = null;
            _running = false;
            _measure = false;
            _step = "idle";
            if (Organ != null && Organ.Body != null)
            {
                Organ.Body.RemoveAttachments(GraspOwner);
                Organ.Body.RemoveAttachments(EdgeOwnerA);
                Organ.Body.RemoveAttachments(EdgeOwnerB);
                Organ.Body.RemoveAttachments(SupportOwner);
                Organ.Build();
                Support(null);
            }
            _pieces = 1;
            if (Scalpel != null) Scalpel.SetPositionAndRotation(_scalpelHome, _scalpelHomeRot);
            if (Grasper != null) Grasper.SetPositionAndRotation(_grasperHome, _grasperHomeRot);
        }

        /// <summary>
        /// A soft attachment on every particle at its place now (only the particles of the given pieces when pieces is
        /// set), standing in for the tissue around the organ.
        /// </summary>
        private void Support(HashSet<int> pieces)
        {
            SoftBodyObject body = Organ.Body;
            body.RemoveAttachments(SupportOwner);
            SoftBodyState s = body.State;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                if (pieces != null && !pieces.Contains(_pieceOf[i])) continue;
                s.AddAttachment(i, s.Positions[i], SupportCompliance, 1f, SupportOwner);
            }
            body.Solver?.Wake();
        }

        private IEnumerator Run()
        {
            _running = true;
            _frameMs.Clear();
            _physicsMaxMs = 0f;
            yield return Wait(1f);
            _measure = true;
            _gcAtStart = GC.CollectionCount(0);

            // 1 seromuscular incision along the top
            _step = "seromuscular";
            FlyTo(1, 1f);
            List<Vector3> top = TopLine(IncisionFrom, IncisionTo);
            yield return Stroke(top, SeromuscularDepth, 0.003f);
            yield return Wait(1f);
            Log("seromuscular");
            Milestone?.Invoke("1_seromuscular");

            // 2 enterotomy: the same line, through the wall
            _step = "enterotomy";
            yield return Stroke(TopLine(IncisionFrom + 0.02f, IncisionTo - 0.02f), EnterotomyDepth, 0f);
            yield return Wait(1f);
            Log("enterotomy");
            Milestone?.Invoke("2_enterotomy");

            // 3 open: the two wound edges drawn apart (stay sutures or forceps) to show the layers and the mucosa
            _step = "open";
            yield return OpenWound();
            Log("open");
            Milestone?.Invoke("3_open");
            Organ.ReleaseRetraction(_gripA);
            Organ.ReleaseRetraction(_gripB);
            yield return Wait(0.8f);

            // 3 transection across the organ near the base
            _step = "transection";
            FlyTo(2, 1f);
            yield return Wait(0.6f);
            Sample(TransectionAt, out Vector3 c, out Vector3 t, out float r);
            Vector3 side = Vector3.Cross(Vector3.up, t).normalized;
            Vector3 surface = c + Vector3.up * r;
            var across = new List<Vector3> { surface - side * (r + 0.006f), surface + side * (r + 0.006f) };
            yield return Stroke(across, 2f * r + 0.004f, 0f);
            _pieces = Organ.Model.CountPieces(_pieceOf);
            yield return Wait(1f);
            Log("transection");
            Milestone?.Invoke("4_transection");

            // 4 remove the free piece: the support lets it go, the grasper lifts it
            _step = "remove";
            FlyTo(3, 1f);
            yield return Remove();
            yield return Wait(1f);
            Log("remove");
            Milestone?.Invoke("5_remove");

            // 5 hold
            _step = "hold";
            FlyTo(0, 1f);
            yield return Wait(2f);
            _measure = false;
            Log("hold");
            Debug.Log("Surgeo: hollow organ lab summary: " + Summary());
            Milestone?.Invoke("6_hold");
            _step = "done";
            _running = false;
            ScriptedRunFinished = true;
        }

        private IEnumerator Wait(float seconds)
        {
            float end = Time.time + seconds;
            while (Time.time < end) yield return null;
        }

        private void FlyTo(int view, float seconds)
        {
            if (Director == null || Director.Views == null || view >= Director.Views.Length) return;
            if (Director.UserTookOver || SurgeoCommandLine.Has("-surgeo-no-director")) return;
            Director.FlyTo(Director.Views[view], seconds);
        }

        // ------------------------------------------------------------------ organ geometry (local space)

        private float Length()
        {
            float l = 0f;
            for (int i = 1; i < Centreline.Length; i++) l += Vector3.Distance(Centreline[i - 1], Centreline[i]);
            return l;
        }

        /// <summary>Centre, tangent and radius at a fraction of the centre line's length.</summary>
        private void Sample(float fraction, out Vector3 centre, out Vector3 tangent, out float radius)
        {
            float target = Mathf.Clamp01(fraction) * Length(), run = 0f;
            for (int i = 1; i < Centreline.Length; i++)
            {
                float seg = Vector3.Distance(Centreline[i - 1], Centreline[i]);
                if (run + seg >= target || i == Centreline.Length - 1)
                {
                    float u = seg > 1e-9f ? Mathf.Clamp01((target - run) / seg) : 0f;
                    centre = Vector3.Lerp(Centreline[i - 1], Centreline[i], u);
                    tangent = (Centreline[i] - Centreline[i - 1]).normalized;
                    radius = Mathf.Lerp(Radii[i - 1], Radii[i], u);
                    return;
                }
                run += seg;
            }
            centre = Centreline[0]; tangent = Vector3.right; radius = Radii.Length > 0 ? Radii[0] : 0.004f;
        }

        /// <summary>Points on the top of the organ (highest point of each cross section) between two fractions.</summary>
        private List<Vector3> TopLine(float from, float to)
        {
            var line = new List<Vector3>();
            for (int k = 0; k <= 24; k++)
            {
                Sample(Mathf.Lerp(from, to, k / 24f), out Vector3 c, out Vector3 t, out float r);
                // The highest point of the circle around the tangent: up with its component along the tangent removed.
                Vector3 up = Vector3.ProjectOnPlane(Vector3.up, t).normalized;
                line.Add(c + up * r);
            }
            return line;
        }

        // ------------------------------------------------------------------ scalpel

        /// <summary>
        /// Moves the scalpel along points on the organ surface (local space of the organ), the blade vertical and its tip
        /// depth below each point, and cuts every physics step. entry is a run up before the first point.
        /// </summary>
        private IEnumerator Stroke(List<Vector3> surfacePoints, float depth, float entry)
        {
            Transform organ = Organ.transform;
            Vector3 dir0 = (surfacePoints[1] - surfacePoints[0]).normalized;
            var path = new List<Vector3> { surfacePoints[0] - dir0 * entry };
            path.AddRange(surfacePoints);
            float total = 0f;
            for (int i = 1; i < path.Count; i++) total += Vector3.Distance(path[i - 1], path[i]);
            yield return MoveBlade(organ, path[0], dir0, 0.02f, -depth, 0.35f);
            Organ.ResetBlade();
            Vector3 prev = path[0], prevDir = dir0;
            float travelled = 0f;
            while (travelled < total)
            {
                yield return new WaitForFixedUpdate();
                travelled = Mathf.Min(total, travelled + BladeSpeed * Time.fixedDeltaTime);
                Vector3 p = PointAlong(path, travelled, out Vector3 dir);
                PoseBlade(organ, prev, prevDir, -depth);
                Vector3 b0 = ScalpelBase.position, t0 = ScalpelTip.position;
                PoseBlade(organ, p, dir, -depth);
                Vector3 b1 = ScalpelBase.position, t1 = ScalpelTip.position;
                var sweep = BladeSweep.FromSegments(CoreConvert.ToVec3(b0), CoreConvert.ToVec3(t0), CoreConvert.ToVec3(b1), CoreConvert.ToVec3(t1), Time.fixedDeltaTime);
                Organ.Body.ApplyCut(in sweep, out _);
                prev = p; prevDir = dir;
            }
            Organ.ResetBlade();
            yield return MoveBlade(organ, prev, prevDir, -depth, 0.03f, 0.35f);
            Scalpel.SetPositionAndRotation(_scalpelHome, _scalpelHomeRot);
        }

        private static Vector3 PointAlong(List<Vector3> path, float distance, out Vector3 dir)
        {
            for (int i = 1; i < path.Count; i++)
            {
                float seg = Vector3.Distance(path[i - 1], path[i]);
                dir = seg > 1e-9f ? (path[i] - path[i - 1]) / seg : Vector3.right;
                if (distance <= seg || i == path.Count - 1) return path[i - 1] + dir * Mathf.Min(distance, seg);
                distance -= seg;
            }
            dir = Vector3.right;
            return path[path.Count - 1];
        }

        private IEnumerator MoveBlade(Transform organ, Vector3 p, Vector3 d, float h0, float h1, float seconds)
        {
            float t = 0f;
            while (t < seconds)
            {
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
                PoseBlade(organ, p, d, Mathf.Lerp(h0, h1, Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / seconds))));
            }
        }

        /// <summary>Poses the scalpel with its edge vertical over a local point, the blade plane along the travel, the tip tipHeight above the point.</summary>
        private void PoseBlade(Transform organ, Vector3 localPoint, Vector3 localDir, float tipHeight)
        {
            if (Scalpel == null || ScalpelTip == null || ScalpelBase == null) return;
            Vector3 up = Vector3.up;
            Vector3 forward = Vector3.ProjectOnPlane(organ.TransformDirection(localDir), up).normalized;
            if (forward.sqrMagnitude < 0.5f) forward = Vector3.forward;
            Vector3 tipWorld = organ.TransformPoint(localPoint) + up * tipHeight;
            Vector3 localEdge = (ScalpelBase.localPosition - ScalpelTip.localPosition).normalized;
            Quaternion rot = Quaternion.FromToRotation(Scalpel.rotation * localEdge, up) * Scalpel.rotation;
            Vector3 side = Vector3.Cross(up, forward).normalized;
            Vector3 bladeNormal = rot * Vector3.right;
            float roll = Vector3.SignedAngle(Vector3.ProjectOnPlane(bladeNormal, up), side, up);
            rot = Quaternion.AngleAxis(roll, up) * rot;
            Scalpel.rotation = rot;
            Scalpel.position += tipWorld - ScalpelTip.position;
        }

        // ------------------------------------------------------------------ opening the wound

        [Tooltip("How far each wound edge is drawn aside when the wound is opened (m), and the radius of the hold.")]
        public float OpenDistance = 0.004f, OpenRadius = 0.008f;
        private const int EdgeOwnerA = 5203, EdgeOwnerB = 5204;
        private LayeredTissueBody.WoundRetraction _gripA, _gripB;

        private IEnumerator OpenWound()
        {
            IncisionRecord rec = Organ.Model.Incisions.Count > 0 ? Organ.Model.Incisions.Incisions[0] : null;
            if (rec == null) yield break;
            // The middle of the opening and the direction from side B to side A (world).
            Vector3 sumA = Vector3.zero, sumB = Vector3.zero;
            int n = 0;
            for (int i = 0; i < rec.Count; i++)
            {
                if (!rec.IsOpen(i)) continue;
                sumA += Organ.Body.GetParticleWorldPosition(Organ.Model.Node(rec.SideA[i], 0));
                sumB += Organ.Body.GetParticleWorldPosition(Organ.Model.Node(rec.SideB[i], 0));
                n++;
            }
            if (n == 0) yield break;
            Vector3 a = sumA / n, b = sumB / n, centre = (a + b) * 0.5f;
            Vector3 across = Vector3.ProjectOnPlane(a - b, Vector3.up);
            if (across.sqrMagnitude < 1e-12f) yield break;
            across.Normalize();
            _gripA = Organ.GripWoundEdge(rec, 0, centre, OpenRadius, EdgeOwnerA);
            _gripB = Organ.GripWoundEdge(rec, 1, centre, OpenRadius, EdgeOwnerB);
            Debug.Log("Surgeo: hollow organ lab: the edges are held by " + _gripA.Count + " and " + _gripB.Count + " particles.");
            float t = 0f, seconds = 1.2f;
            while (t < seconds)
            {
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
                float u = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / seconds));
                // Apart and a little up, as when an assistant lifts the edges.
                Organ.SetRetraction(_gripA, (across + Vector3.up * 0.4f) * OpenDistance * u);
                Organ.SetRetraction(_gripB, (-across + Vector3.up * 0.4f) * OpenDistance * u);
            }
            yield return Wait(0.8f);
        }

        // ------------------------------------------------------------------ removing the free piece

        private IEnumerator Remove()
        {
            SoftBodyObject body = Organ.Body;
            SoftBodyState s = body.State;
            _pieces = Organ.Model.CountPieces(_pieceOf);
            // The piece that holds a pinned particle (the base) keeps its support; the others are let go once the
            // grasper holds them.
            var held = new HashSet<int>();
            for (int i = 0; i < s.ParticleCount; i++) if ((s.Flags[i] & ParticleFlags.Pinned) != 0) held.Add(_pieceOf[i]);
            Sample(GraspAt, out Vector3 c, out Vector3 t, out float r);
            Vector3 up = Vector3.ProjectOnPlane(Vector3.up, t).normalized;
            Vector3 graspLocal = c + up * r;
            Vector3 graspWorld = Organ.transform.TransformPoint(graspLocal);
            if (Grasper != null)
            {
                Grasper.rotation = Quaternion.LookRotation(Vector3.down, Organ.transform.TransformDirection(t));
                yield return MoveTool(Grasper, GrasperJaw, GrasperJaw.position, graspWorld, 0.8f);
            }
            // Jaws close on the free piece's particles near the grasp point.
            Vec3 g = CoreConvert.ToVec3(body.WorldToSim.MultiplyPoint3x4(graspWorld));
            float radius = GraspRadius * body.WorldToSimScale;
            var jaw = new Dictionary<int, Vec3>();
            for (int i = 0; i < s.ParticleCount; i++)
            {
                if (held.Contains(_pieceOf[i])) continue;
                if (Vec3.Distance(s.Positions[i], g) > radius) continue;
                s.AddAttachment(i, s.Positions[i], 0f, 1f, GraspOwner);
                jaw[i] = s.Positions[i];
            }
            // The free piece's soft hold goes with it (a hand under the specimen as the grasper lifts it): without it a 6 cm
            // tube hanging from one grasp point crumples in the solver.
            var carried = new Dictionary<int, Vec3>();
            for (int i = 0; i < s.ParticleCount; i++) if (_pieceOf[i] >= 0 && !held.Contains(_pieceOf[i])) carried[i] = s.Positions[i];
            Debug.Log("Surgeo: hollow organ lab: pieces " + _pieces + ", grasper holds " + jaw.Count + " particles.");
            Vector3 jawStart = graspWorld;
            float time = 0f, seconds = 2f;
            while (time < seconds)
            {
                yield return new WaitForFixedUpdate();
                time += Time.fixedDeltaTime;
                float u = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(time / seconds));
                Vec3 offset = CoreConvert.ToVec3(body.WorldToSim.MultiplyVector(LiftBy * u));
                MoveGrasp(s, jaw, offset);
                MoveCarried(s, carried, offset);
                body.Solver?.Wake();
                if (Grasper != null) PlaceTool(Grasper, GrasperJaw, jawStart + LiftBy * u);
            }
        }

        private static void MoveCarried(SoftBodyState s, Dictionary<int, Vec3> carried, Vec3 offset)
        {
            var list = s.Attachments;
            for (int i = 0; i < list.Count; i++)
            {
                ref AttachmentConstraintData a = ref list.Items[i];
                if (a.Owner == SupportOwner && carried.TryGetValue(a.Particle, out Vec3 start)) a.Target = start + offset;
            }
        }

        private static void MoveGrasp(SoftBodyState s, Dictionary<int, Vec3> jaw, Vec3 offset)
        {
            var list = s.Attachments;
            for (int i = 0; i < list.Count; i++)
            {
                ref AttachmentConstraintData a = ref list.Items[i];
                if (a.Owner == GraspOwner && jaw.TryGetValue(a.Particle, out Vec3 start)) a.Target = start + offset;
            }
        }

        private IEnumerator MoveTool(Transform tool, Transform point, Vector3 from, Vector3 to, float seconds)
        {
            float t = 0f;
            while (t < seconds)
            {
                yield return null;
                t += Time.deltaTime;
                float u = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / seconds));
                PlaceTool(tool, point, Vector3.Lerp(from, to, u) + Vector3.up * Mathf.Sin(u * Mathf.PI) * 0.03f);
            }
            PlaceTool(tool, point, to);
        }

        private static void PlaceTool(Transform tool, Transform point, Vector3 target)
        {
            Vector3 offset = point != null ? point.position - tool.position : Vector3.zero;
            tool.position = target - offset;
        }

        // ------------------------------------------------------------------ metrics

        private void Log(string step) => Debug.Log("Surgeo: hollow organ lab " + step + ": " + Metrics(true));

        private string Metrics(bool full)
        {
            if (Organ == null || Organ.Model == null || Organ.Body == null || Organ.Body.State == null) return "no organ";
            LayeredTissueModel m = Organ.Model;
            int loops = 0, through = 0, open = 0;
            foreach (IncisionRecord rec in m.Incisions.Incisions)
            {
                if (rec.Closed) loops++;
                for (int i = 0; i < rec.Count; i++)
                {
                    if (!rec.IsOpen(i)) continue;
                    open++;
                    if (rec.Levels[i] >= m.LevelCount) through++;
                }
            }
            string line = string.Format(CultureInfo.InvariantCulture,
                "frame {0:0.0} ms, physics {1:0.00} ms, cuts {2}, last cut {3:0.00} ms, slowest cut {4:0.00} ms, particles {5}, tets {6}, incisions {7}, loops {8}, open points {9} (through the wall {10}), pieces {11}",
                _frameSmoothed, _physicsMs, Organ.CutCount, Organ.LastCut.Milliseconds, Organ.MaxCutMilliseconds, Organ.Body.State.ParticleCount,
                Organ.Body.State.Volume.Count, m.Incisions.Count, loops, open, through, _pieces);
            if (full)
            {
                string v = m.Validate();
                line += ", inverted tets " + m.CountInvertedTets() + ", model " + (v ?? "valid") + ", lift " + (LiftedDistance() * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm";
            }
            return line;
        }

        /// <summary>How far the free pieces' mean moved from where it lay (world metres; 0 with one piece).</summary>
        private float LiftedDistance()
        {
            if (_pieces < 2 || _pieceOf.Count == 0) return 0f;
            SoftBodyState s = Organ.Body.State;
            var held = new HashSet<int>();
            for (int i = 0; i < s.ParticleCount && i < _pieceOf.Count; i++) if ((s.Flags[i] & ParticleFlags.Pinned) != 0) held.Add(_pieceOf[i]);
            Vec3 now = Vec3.Zero, rest = Vec3.Zero;
            int n = 0;
            for (int i = 0; i < s.ParticleCount && i < _pieceOf.Count; i++)
            {
                if (held.Contains(_pieceOf[i])) continue;
                now += s.Positions[i]; rest += s.RestPositions[i]; n++;
            }
            if (n == 0) return 0f;
            return Vec3.Distance(now * (1f / n), rest * (1f / n)) * Organ.Body.SimToWorldScale;
        }

        private string Summary()
        {
            if (_frameMs.Count == 0) return "no frames";
            var sorted = new List<float>(_frameMs);
            sorted.Sort();
            float P(float q) => sorted[Mathf.Clamp(Mathf.RoundToInt(q * (sorted.Count - 1)), 0, sorted.Count - 1)];
            double sum = 0;
            foreach (float f in sorted) sum += f;
            float mean = (float)(sum / sorted.Count);
            int over = 0;
            foreach (float f in _frameMs) if (f > 1000f / 60f + 0.5f) over++;
            return string.Format(CultureInfo.InvariantCulture,
                "{0} frames, mean {1:0.00} ms ({2:0} fps), median {3:0.00}, p95 {4:0.00}, p99 {5:0.00}, max {6:0.00} ms, {7} frames over 16.7 ms; physics step max {8:0.00} ms; cuts {9}, mean {10:0.00} ms, slowest {11:0.00} ms; gen 0 garbage collections {12}; screen {13}x{14}, vsync {15}; {16}",
                sorted.Count, mean, 1000f / mean, P(0.5f), P(0.95f), P(0.99f), sorted[sorted.Count - 1], over, _physicsMaxMs, Organ.CutCount,
                Organ.CutCount > 0 ? Organ.TotalCutMilliseconds / Organ.CutCount : 0.0, Organ.MaxCutMilliseconds, GC.CollectionCount(0) - _gcAtStart,
                Screen.width, Screen.height, QualitySettings.vSyncCount, Metrics(true));
        }

        private void OnGUI()
        {
            if (!Visible) return;
            if (_style == null || _styleHeight != Screen.height)
            {
                _styleHeight = Screen.height;
                _style = new GUIStyle(GUI.skin.label) { fontSize = Mathf.Max(11, Mathf.RoundToInt(Screen.height / 62f)), richText = true, wordWrap = true };
                _style.normal.textColor = Color.white;
            }
            float w = _style.fontSize * 30f;
            if (_hudText == null || Time.unscaledTime - _hudTime > 0.25f)
            {
                _hudTime = Time.unscaledTime;
                _hudText = "<b>Hollow organ lab</b>  (" + _step + ")\n" + Metrics(false).Replace(", ", "\n") + "\n<size=" + (_style.fontSize - 2) + ">P play, Backspace rebuild, H hide, F1-F4 views</size>";
                _hudContent = new GUIContent(_hudText);
                _hudHeight = _style.CalcHeight(_hudContent, w) + 16f;
            }
            var box = new Rect(12f, 12f, w + 16f, _hudHeight);
            Color old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.55f);
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            GUI.color = old;
            GUI.Label(new Rect(20f, 20f, w, _hudHeight - 8f), _hudContent, _style);
        }
    }
}

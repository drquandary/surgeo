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
    /// The organ cutting lab: a scripted test of <see cref="VolumetricOrganModel"/> (tetrahedra, virtual node algorithm)
    /// on a kidney and a piece of liver (both from BodyParts3D). Steps (each ends with a milestone, so
    /// -surgeo-demo-surgery -surgeo-step-shots saves a picture of every one):
    ///   1 incision   a 30 mm cut along the kidney, 4 mm deep
    ///   2 deepen     a second stroke along the same line, 12 mm deep
    ///   3 open       the deepened incision held open (both edges drawn aside), then let go
    ///   4 cross      a cut across the incision, 8 mm deep
    ///   5 join       a cut that starts beside the incision and runs into it
    ///   6 pole       the lower pole cut off (one stroke across the kidney) and lifted away
    ///   7 halves     the kidney cut in two across its middle, where the blade line passes the renal hilum (the notch)
    ///                and so crosses the organ twice; one half is moved aside
    ///   8 liver      a 10 mm incision in the liver piece, then its end cut off and lifted away
    ///   9 hold       hold still and measure
    /// A soft attachment holds every particle near where it started (it stands in for the tissue around the organ);
    /// the pieces cut off are carried with the grasper. The panel shows the frame time, the physics step, the cuts, the
    /// pieces; the end of the run writes one summary line to the log ("Surgeo: organ cutting lab summary: ...").
    /// P plays the script, Backspace rebuilds, H hides the panel.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Organ Cutting Lab")]
    public sealed class OrganCuttingLab : MonoBehaviour, ISurgeoScriptedRun
    {
        public VolumetricOrganBody Kidney, Liver;
        public Transform Scalpel, ScalpelBase, ScalpelTip;
        public Transform Grasper, GrasperJaw;
        public DesktopViewController Director;
        public bool Visible = true;

        [Header("Script (organ local space, metres, seconds)")]
        public float BladeSpeed = 0.02f;
        public float SupportCompliance = 0.05f;
        public Vector3 LiftBy = new Vector3(0.0f, 0.04f, -0.03f);

        public bool ScriptedRunActive => _running;
        public bool ScriptedRunFinished { get; private set; }
        public string StatusLine => "step " + _step + "; " + Metrics(false);
        public event Action<string> Milestone;

        private const int SupportOwner = 5301, GraspOwner = 5302, RetractOwner = 5303;
        private bool _running, _measure;
        private string _step = "idle";
        private Coroutine _run;
        private Vector3 _scalpelHome, _grasperHome;
        private Quaternion _scalpelHomeRot, _grasperHomeRot;
        private readonly List<float> _frameMs = new List<float>(8192);
        private readonly List<bool> _frameCutting = new List<bool>(8192);
        private readonly List<string> _frameStep = new List<string>(8192);
        private bool _inStroke;
        private CuttingFrameProfiler _profile;
        private string _profilePrefix;
        private float _physicsMs, _physicsMaxMs, _frameSmoothed;
        private int _gcAtStart;
        private GUIStyle _style;
        private string _hudText;
        private GUIContent _hudContent;
        private float _hudTime, _hudHeight;
        private int _styleHeight;

        private void Awake()
        {
            _profilePrefix = SurgeoCommandLine.RawValue("-surgeo-cut-profile");
            if (!string.IsNullOrEmpty(_profilePrefix)) _profile = gameObject.AddComponent<CuttingFrameProfiler>();
            Time.fixedDeltaTime = 1f / 60f;
            Time.maximumDeltaTime = 0.05f;
            // -surgeo-serial-constraints: the single threaded constraint solve; -surgeo-managed-solver: the managed solver
            // (both for comparison with the default parallel Burst solve). Set before the organs build (their Start).
            foreach (VolumetricOrganBody organ in new[] { Kidney, Liver })
            {
                if (organ == null) continue;
                var body = organ.GetComponent<SoftBodyObject>();
                if(SurgeoCommandLine.Has("-surgeo-background-cutting")) organ.BackgroundCutting=true;
                if(SurgeoCommandLine.Has("-surgeo-sync-cutting")) organ.BackgroundCutting=false;
                if (SurgeoCommandLine.Has("-surgeo-serial-constraints")) body.ParallelConstraints = false;
                if (SurgeoCommandLine.Has("-surgeo-managed-solver")) body.Backend = SoftBodySolverBackend.Managed;
            }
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
            while (Kidney == null || Kidney.Model == null || (Liver != null && Liver.Model == null)) yield return null;
            Support(Kidney);
            if (Liver != null) Support(Liver);
            Kidney.CutGeometryCommitted+=SupportNew;
            if(Liver!=null) Liver.CutGeometryCommitted+=SupportNew;
        }

        private void Update()
        {
            if (_profile != null) _profile.Step = _step;
            if (SurgeoInput.KeyDown(SurgeoKey.H)) Visible = !Visible;
            if (SurgeoInput.KeyDown(SurgeoKey.P) && !_running) BeginScriptedRun();
            if (SurgeoInput.KeyDown(SurgeoKey.Backspace)) ResetLab();
            using (CutProfiling.Measure(CutPhase.LabChecks))
            {
                CheckFinite(Kidney);
                CheckFinite(Liver);
            }
            float ms = Time.unscaledDeltaTime * 1000f;
            _frameSmoothed = _frameSmoothed <= 0f ? ms : Mathf.Lerp(_frameSmoothed, ms, 0.05f);
            if (_measure) { _frameMs.Add(ms); _frameCutting.Add(_inStroke); _frameStep.Add(_step); }
            if (SoftBodyManager.HasInstance)
            {
                float p = SoftBodyManager.Instance.LastStepMilliseconds;
                _physicsMs = Mathf.Lerp(_physicsMs, p, 0.05f);
                if (_measure) _physicsMaxMs = Mathf.Max(_physicsMaxMs, p);
            }
        }

        private readonly HashSet<VolumetricOrganBody> _reportedNaN = new HashSet<VolumetricOrganBody>();

        /// <summary>Logs the first particle of an organ that is not finite (with what holds it), once per organ.</summary>
        private void CheckFinite(VolumetricOrganBody organ)
        {
            if (organ == null || organ.Body == null || organ.Body.State == null || _reportedNaN.Contains(organ)) return;
            SoftBodyState s = organ.Body.State;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Vec3 p = s.Positions[i];
                if (float.IsFinite(p.x) && float.IsFinite(p.y) && float.IsFinite(p.z)) continue;
                _reportedNaN.Add(organ);
                int bad = 0;
                for (int k = 0; k < s.ParticleCount; k++) if (!float.IsFinite(s.Positions[k].x)) bad++;
                int dist = 0, vol = 0, att = 0;
                for (int k = 0; k < s.Distance.Count; k++) if (s.Distance.Items[k].A == i || s.Distance.Items[k].B == i) dist++;
                for (int k = 0; k < s.Volume.Count; k++) { var v = s.Volume.Items[k]; if (v.A == i || v.B == i || v.C == i || v.D == i) vol++; }
                for (int k = 0; k < s.Attachments.Count; k++) if (s.Attachments.Items[k].Particle == i) att++;
                Debug.LogError("Surgeo: organ cutting lab: '" + organ.name + "' particle " + i + " is not finite in step " + _step + " (" + bad + " of " + s.ParticleCount +
                               " particles): rest " + s.RestPositions[i] + ", inverse mass " + s.InvMass[i] + ", flags " + s.Flags[i] + ", velocity " + s.Velocities[i] +
                               ", in " + dist + " distance, " + vol + " volume constraints and " + att + " attachments; cuts " + organ.CutCount + ", model " + (organ.Model.Validate() ?? "valid"));
                return;
            }
        }

        public void BeginScriptedRun()
        {
            ResetLab();
            if (Director != null) Director.ReleaseToScript();
            ScriptedRunFinished = false;
            _run = StartCoroutine(Run());
        }

        public void ResetLab()
        {
            if (_profile != null) _profile.CancelCapture();
            if (_run != null) StopCoroutine(_run);
            _run = null;
            _running = false;
            _measure = false;
            _step = "idle";
            foreach (VolumetricOrganBody organ in new[] { Kidney, Liver })
            {
                if (organ == null || organ.Body == null) continue;
                organ.Body.RemoveAttachments(GraspOwner);
                organ.Body.RemoveAttachments(RetractOwner);
                organ.Body.RemoveAttachments(SupportOwner);
                organ.Build();
                Support(organ);
            }
            if (Scalpel != null) Scalpel.SetPositionAndRotation(_scalpelHome, _scalpelHomeRot);
            if (Grasper != null) Grasper.SetPositionAndRotation(_grasperHome, _grasperHomeRot);
        }

        private void Support(VolumetricOrganBody organ)
        {
            SoftBodyObject body = organ.Body;
            body.RemoveAttachments(SupportOwner);
            SoftBodyState s = body.State;
            for (int i = 0; i < s.ParticleCount; i++) s.AddAttachment(i, s.Positions[i], SupportCompliance, 1f, SupportOwner);
            _supported[organ] = s.ParticleCount;
            _restKeys.Remove(organ);
            body.Solver?.Wake();
        }

        private readonly Dictionary<VolumetricOrganBody, int> _supported = new Dictionary<VolumetricOrganBody, int>();
        private readonly Dictionary<VolumetricOrganBody, HashSet<(long, long, long)>> _restKeys = new Dictionary<VolumetricOrganBody, HashSet<(long, long, long)>>();

        private static (long, long, long) RestKey(Vec3 r) => ((long)Math.Round(r.x * 1e7), (long)Math.Round(r.y * 1e7), (long)Math.Round(r.z * 1e7));

        /// <summary>
        /// Particles a cut made since the last call get the same soft support where they are now, so the tissue is held
        /// near where it started (unheld refinement particles sag and dimple the skin). Not the particles of a wound
        /// (a second particle at a place that had one): the wound's edges hang free and the incision shows as a line.
        /// </summary>
        private void SupportNew(VolumetricOrganBody organ)
        {
            using var profile = CutProfiling.Measure(CutPhase.LabSupport);
            SoftBodyState s = organ.Body.State;
            if (!_supported.TryGetValue(organ, out int from)) return;
            if (!_restKeys.TryGetValue(organ, out var keys))
            {
                keys = new HashSet<(long, long, long)>();
                for (int i = 0; i < from; i++) keys.Add(RestKey(s.RestPositions[i]));
                _restKeys[organ] = keys;
            }
            for (int i = from; i < s.ParticleCount; i++)
            {
                bool wound = !keys.Add(RestKey(s.RestPositions[i]));
                if (!wound && s.InvMass[i] > 0f) s.AddAttachment(i, s.Positions[i], SupportCompliance, 1f, SupportOwner);
            }
            _supported[organ] = s.ParticleCount;
        }

        // ------------------------------------------------------------------ the script

        private IEnumerator Run()
        {
            _running = true;
            _frameMs.Clear();
            _frameCutting.Clear();
            _frameStep.Clear();
            _physicsMaxMs = 0f;
            yield return Wait(1f);
            if (_profile != null) _profile.BeginCapture(_profilePrefix);
            _measure = true;
            _gcAtStart = GC.CollectionCount(0);
            Bounds kb = RestBounds(Kidney);
            float z1 = kb.center.z - 0.25f * kb.extents.z;
            Vector3 a1 = new Vector3(kb.center.x - 0.015f, 0f, z1), b1 = new Vector3(kb.center.x + 0.015f, 0f, z1);

            // 1 a 4 mm incision along the kidney (local x is its long axis)
            _step = "incision";
            FlyTo(1, 1f);
            yield return Stroke(Kidney, a1, b1, 0.004f, false);
            yield return Wait(0.6f);
            Log("incision");
            Milestone?.Invoke("1_incision");

            // 2 the same incision deepened to 12 mm
            _step = "deepen";
            yield return Stroke(Kidney, a1, b1, 0.012f, false);
            yield return Wait(0.6f);
            Log("deepen");
            Milestone?.Invoke("2_deepen");

            // 3 held open, then let go
            _step = "open";
            yield return OpenWound(Kidney, a1, b1, 0.012f);
            Log("open");
            Milestone?.Invoke("3_open");
            Kidney.Body.RemoveAttachments(RetractOwner);
            yield return Wait(0.8f);

            // 4 a cut across the incision
            _step = "cross";
            float xc = kb.center.x + 0.006f;
            yield return Stroke(Kidney, new Vector3(xc, 0f, z1 - 0.011f), new Vector3(xc, 0f, z1 + 0.011f), 0.008f, false);
            yield return Wait(0.6f);
            Log("cross");
            Milestone?.Invoke("4_cross");

            // 5 a cut from beside the incision into it
            _step = "join";
            float z2 = kb.center.z + 0.2f * kb.extents.z;
            yield return Stroke(Kidney, new Vector3(kb.center.x - 0.012f, 0f, z2), new Vector3(kb.center.x - 0.004f, 0f, z1), 0.006f, false);
            yield return Wait(0.6f);
            Log("join");
            Milestone?.Invoke("5_join");

            // 6 the lower pole: across the kidney (along z), through it, then lifted away
            _step = "pole";
            FlyTo(2, 1f);
            float xPole = kb.min.x + 0.2f * kb.size.x;
            yield return Stroke(Kidney, new Vector3(xPole, 0f, kb.min.z - 0.008f), new Vector3(xPole, 0f, kb.max.z + 0.008f), 0f, true);
            yield return Wait(0.6f);
            yield return LiftFree(Kidney, new Vector3(kb.min.x + 0.08f * kb.size.x, kb.max.y, kb.center.z), LiftBy);
            yield return Wait(0.6f);
            Log("pole");
            Milestone?.Invoke("6_pole");

            // 7 the kidney in two across its middle (the blade line passes the hilum notch and so the organ twice)
            _step = "halves";
            FlyTo(4, 1f);
            float xHalf = kb.center.x + 0.12f * kb.size.x;
            yield return Stroke(Kidney, new Vector3(xHalf, 0f, kb.min.z - 0.008f), new Vector3(xHalf, 0f, kb.max.z + 0.008f), 0f, true);
            yield return Wait(0.6f);
            yield return LiftFree(Kidney, new Vector3(kb.max.x - 0.12f * kb.size.x, kb.max.y, kb.center.z), new Vector3(0.03f, 0.02f, 0f));
            yield return Wait(0.6f);
            Log("halves");
            Milestone?.Invoke("7_halves");

            // 8 the liver piece: an incision, then its end cut off and lifted away
            if (Liver != null)
            {
                _step = "liver";
                FlyTo(3, 1f);
                yield return Wait(0.6f);
                Bounds lb = RestBounds(Liver);
                yield return Stroke(Liver, new Vector3(lb.center.x - 0.03f, 0f, lb.center.z), new Vector3(lb.center.x + 0.01f, 0f, lb.center.z), 0.01f, false);
                float xEnd = lb.max.x - 0.2f * lb.size.x;
                yield return Stroke(Liver, new Vector3(xEnd, 0f, lb.min.z - 0.008f), new Vector3(xEnd, 0f, lb.max.z + 0.008f), 0f, true);
                yield return Wait(0.5f);
                yield return LiftFree(Liver, new Vector3(lb.max.x - 0.08f * lb.size.x, lb.max.y, lb.center.z), LiftBy);
                yield return Wait(0.6f);
                Log("liver");
                Milestone?.Invoke("8_liver");
            }

            // 9 hold
            _step = "hold";
            FlyTo(0, 1f);
            yield return Wait(2f);
            _measure = false;
            if (_profile != null) _profile.EndCapture();
            Kidney?.WriteCutWorkerTrace(_profilePrefix);
            Liver?.WriteCutWorkerTrace(_profilePrefix);
            Log("hold");
            Debug.Log("Surgeo: organ cutting lab summary: " + Summary());
            Milestone?.Invoke("9_hold");
            _step = "done";
            _running = false;
            ScriptedRunFinished = true;
        }

        [Tooltip("How far each edge of the deep incision is drawn aside when it is held open (m).")]
        public float OpenDistance = 0.003f;

        /// <summary>
        /// Holds an incision (from local a to b, depth metres deep) open: the organ's surface particles within 5 mm of the
        /// incision line, down to 2 mm above the wound floor, are drawn to their side of the incision (the side of their copy's
        /// material) and a little up, most in the middle of the line.
        /// </summary>
        private IEnumerator OpenWound(VolumetricOrganBody organ, Vector3 a, Vector3 b, float depth)
        {
            VolumetricOrganModel m = organ.Model;
            SoftBodyObject body = organ.Body;
            SoftBodyState s = body.State;
            Matrix4x4 toSim = body.WorldToSim * organ.transform.localToWorldMatrix;
            Bounds rb = RestBounds(organ);
            Vec3 sa = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(new Vector3(a.x, rb.max.y, a.z)));
            Vec3 sb = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(new Vector3(b.x, rb.max.y, b.z)));
            Vec3 up = CoreConvert.ToVec3(toSim.MultiplyVector(Vector3.up)).Normalized;
            Vec3 along = (sb - sa).Normalized;
            Vec3 n = Vec3.Cross(along, up).Normalized;
            float scale = body.WorldToSimScale;
            float d = OpenDistance * scale, reach = 0.005f * scale, deep = depth * scale;
            var start = new Dictionary<int, Vec3>();
            var dir = new Dictionary<int, Vec3>();
            float len = Vec3.Distance(sa, sb);
            for (int i = 0; i < s.ParticleCount; i++)
            {
                if ((s.Flags[i] & ParticleFlags.Surface) == 0 && (s.Flags[i] & ParticleFlags.CutGenerated) == 0) continue;
                if (!(s.InvMass[i] > 0f)) continue;
                Vec3 r = s.RestPositions[i];
                Vec3 q = MathUtil.ClosestPointOnSegment(r, sa, sb, out float t);
                Vec3 off = r - q;
                float h = Vec3.Dot(off, up);
                if (h < -deep + 0.002f * scale) continue; // only the walls of the wound, not the tissue under its floor
                Vec3 flat = off - up * h;
                if (flat.Length > reach) continue;
                int side = m.SideOf(i, sa, n);
                if (side == 0) continue;
                // Mathf.Sin(Mathf.PI) is -8.7e-8 (float): clamped before the root, or the end particles get NaN targets.
                float w = Mathf.Sqrt(Mathf.Max(0f, Mathf.Sin(Mathf.PI * Mathf.Clamp01(t)))) * (1f - flat.Length / reach);
                start[i] = s.Positions[i];
                dir[i] = (n * side + up * 0.3f) * w;
            }
            foreach (var kv in start) s.AddAttachment(kv.Key, kv.Value, 1e-6f, 1f, RetractOwner);
            Debug.Log("Surgeo: organ cutting lab: the edges are held by " + start.Count + " particles.");
            float time = 0f, seconds = 1.2f;
            while (time < seconds)
            {
                yield return new WaitForFixedUpdate();
                time += Time.fixedDeltaTime;
                float u = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(time / seconds));
                SetRetraction(s, start, dir, d * u);
                body.Solver?.Wake();
            }
            yield return Wait(0.8f);
            // The opening: the widest distance between the two sides' held particles near the middle of the line.
            float widest = 0f;
            var sideOf = new Dictionary<int, int>();
            foreach (var kv in start) sideOf[kv.Key] = m.SideOf(kv.Key, sa, n); // SideOf searches the copies: once per particle
            foreach (var kv in start)
            {
                if (sideOf[kv.Key] <= 0) continue;
                Vec3 p = s.Positions[kv.Key];
                foreach (var kv2 in start)
                {
                    if (sideOf[kv2.Key] >= 0) continue;
                    if (Vec3.Distance(s.RestPositions[kv.Key], s.RestPositions[kv2.Key]) > 0.0015f * scale) continue;
                    widest = Mathf.Max(widest, Vec3.Distance(p, s.Positions[kv2.Key]));
                }
            }
            Debug.Log("Surgeo: organ cutting lab: opening " + (widest / scale * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm (widest between facing particles).");
        }

        private static void SetRetraction(SoftBodyState s, Dictionary<int, Vec3> start, Dictionary<int, Vec3> dir, float distance)
        {
            var list = s.Attachments;
            for (int i = 0; i < list.Count; i++)
            {
                ref AttachmentConstraintData at = ref list.Items[i];
                if (at.Owner == RetractOwner && start.TryGetValue(at.Particle, out Vec3 p0)) at.Target = p0 + dir[at.Particle] * distance;
            }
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

        /// <summary>Bounds of an organ's rest shape in its local space.</summary>
        private static Bounds RestBounds(VolumetricOrganBody organ)
        {
            SoftBodyState s = organ.Body.State;
            Matrix4x4 m = organ.transform.worldToLocalMatrix * organ.Body.SimToWorld;
            var b = new Bounds(m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[0])), Vector3.zero);
            for (int i = 1; i < s.ParticleCount; i++) b.Encapsulate(m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i])));
            return b;
        }

        /// <summary>Top of the organ over a local (x, z) point: the highest rest particle within 3 mm of it.</summary>
        private static float TopAt(VolumetricOrganBody organ, float x, float z)
        {
            SoftBodyState s = organ.Body.State;
            Matrix4x4 m = organ.transform.worldToLocalMatrix * organ.Body.SimToWorld;
            float top = float.NegativeInfinity;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Vector3 p = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i]));
                if (Mathf.Abs(p.x - x) < 0.003f && Mathf.Abs(p.z - z) < 0.003f) top = Mathf.Max(top, p.y);
            }
            return top;
        }

        // ------------------------------------------------------------------ scalpel

        /// <summary>
        /// A vertical blade from local (x, z) point a to b. depth above 0: the tip that far below the organ's top along
        /// the stroke; through: the tip below the whole organ.
        /// </summary>
        private IEnumerator Stroke(VolumetricOrganBody organ, Vector3 a, Vector3 b, float depth, bool through)
        {
            Transform t = organ.transform;
            Bounds rb = RestBounds(organ);
            var path = new List<Vector3>();
            for (int k = 0; k <= 30; k++)
            {
                Vector3 p = Vector3.Lerp(a, b, k / 30f);
                float tip;
                if (through) tip = rb.min.y - 0.008f;
                else
                {
                    float top = TopAt(organ, p.x, p.z);
                    tip = float.IsNegativeInfinity(top) ? rb.max.y + 0.01f : top - depth;
                }
                path.Add(new Vector3(p.x, tip, p.z));
            }
            // Smooth the tip line a little (the top is sampled from particles).
            for (int k = 1; k < path.Count - 1; k++) path[k] = new Vector3(path[k].x, (path[k - 1].y + 2f * path[k].y + path[k + 1].y) * 0.25f, path[k].z);
            Vector3 dir0 = (b - a).normalized;
            float reach = rb.size.y + 0.04f;
            float total = 0f;
            for (int i = 1; i < path.Count; i++) total += Vector3.Distance(path[i - 1], path[i]);
            yield return MoveBlade(t, path[0] + Vector3.up * 0.03f, path[0], dir0, 0.35f);
            organ.ResetBlade();
            yield return DrainCutting(organ);
            _inStroke = true;
            Vector3 prev = path[0], prevDir = dir0;
            float travelled = 0f;
            while (travelled < total)
            {
                yield return new WaitForFixedUpdate();
                travelled = Mathf.Min(total, travelled + BladeSpeed * Time.fixedDeltaTime);
                Vector3 p = PointAlong(path, travelled, out Vector3 dir);
                PoseBlade(t, prev, prevDir);
                Vector3 b0 = ScalpelBase.position, t0 = ScalpelTip.position;
                PoseBlade(t, p, dir);
                Vector3 b1 = ScalpelBase.position, t1 = ScalpelTip.position;
                // The cutting edge reaches up out of the organ (a scalpel held deep, or a long knife through an organ
                // thicker than the modelled blade).
                b0 = t0 + (b0 - t0).normalized * reach;
                b1 = t1 + (b1 - t1).normalized * reach;
                var sweep = BladeSweep.FromSegments(CoreConvert.ToVec3(b0), CoreConvert.ToVec3(t0), CoreConvert.ToVec3(b1), CoreConvert.ToVec3(t1), Time.fixedDeltaTime);
                if (organ.Body.ApplyCut(in sweep, out _)) CutProfiling.Count(CutCounter.AcceptedCuts);
                SupportNew(organ);
                prev = p; prevDir = dir;
            }
            organ.ResetBlade();
            yield return DrainCutting(organ);
            SupportNew(organ);
            _inStroke = false;
            yield return MoveBlade(t, prev, prev + Vector3.up * 0.04f, prevDir, 0.35f);
            Scalpel.SetPositionAndRotation(_scalpelHome, _scalpelHomeRot);
        }

        private static IEnumerator DrainCutting(VolumetricOrganBody organ)
        {
            while(organ.CuttingPending)
            {
                if(organ.CutWorkerFailed) throw new InvalidOperationException("Cut worker failed during the replay");
                yield return null;
            }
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

        private IEnumerator MoveBlade(Transform organ, Vector3 from, Vector3 to, Vector3 dir, float seconds)
        {
            float t = 0f;
            while (t < seconds)
            {
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
                PoseBlade(organ, Vector3.Lerp(from, to, Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / seconds))), dir);
            }
        }

        /// <summary>The scalpel's tip at a local point, its edge vertical, the blade plane along the travel.</summary>
        private void PoseBlade(Transform organ, Vector3 localTip, Vector3 localDir)
        {
            if (Scalpel == null || ScalpelTip == null || ScalpelBase == null) return;
            Vector3 up = Vector3.up;
            Vector3 forward = Vector3.ProjectOnPlane(organ.TransformDirection(localDir), up).normalized;
            if (forward.sqrMagnitude < 0.5f) forward = Vector3.forward;
            Vector3 tipWorld = organ.TransformPoint(localTip);
            Vector3 localEdge = (ScalpelBase.localPosition - ScalpelTip.localPosition).normalized;
            Quaternion rot = Quaternion.FromToRotation(Scalpel.rotation * localEdge, up) * Scalpel.rotation;
            Vector3 side = Vector3.Cross(up, forward).normalized;
            float roll = Vector3.SignedAngle(Vector3.ProjectOnPlane(rot * Vector3.right, up), side, up);
            rot = Quaternion.AngleAxis(roll, up) * rot;
            Scalpel.rotation = rot;
            Scalpel.position += tipWorld - ScalpelTip.position;
        }

        // ------------------------------------------------------------------ lifting a cut off piece

        /// <summary>
        /// Every piece of the organ but the largest is carried away by LiftBy (its soft hold moves with it), the grasper
        /// going with it from localGrasp.
        /// </summary>
        private IEnumerator LiftFree(VolumetricOrganBody organ, Vector3 localGrasp, Vector3 liftBy)
        {
            SoftBodyObject body = organ.Body;
            SoftBodyState s = body.State;
            var piece = new List<int>();
            int pieces = organ.Model.PieceLabels(piece);
            if (pieces < 2) { Debug.Log("Surgeo: organ cutting lab: '" + organ.name + "' is still one piece."); yield break; }
            // The piece nearest the grasp point is carried (the rest stays).
            Matrix4x4 toSim = body.WorldToSim * organ.transform.localToWorldMatrix;
            Vec3 g = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(localGrasp));
            int target = -1;
            float bestD = float.MaxValue;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                if (piece[i] < 0) continue;
                float dd = Vec3.DistanceSq(s.Positions[i], g);
                if (dd < bestD) { bestD = dd; target = piece[i]; }
            }
            Vector3 graspWorld = organ.transform.TransformPoint(localGrasp);
            if (Grasper != null)
            {
                Grasper.rotation = Quaternion.LookRotation(Vector3.down, organ.transform.right);
                yield return MoveTool(Grasper, GrasperJaw, GrasperJaw.position, graspWorld, 0.8f);
            }
            var carried = new Dictionary<int, Vec3>();
            for (int i = 0; i < s.ParticleCount; i++) if (piece[i] == target) carried[i] = s.Positions[i];
            Debug.Log("Surgeo: organ cutting lab: '" + organ.name + "' in " + pieces + " pieces; carrying " + carried.Count + " particles.");
            Vector3 jawStart = graspWorld;
            float time = 0f, seconds = 2f;
            while (time < seconds)
            {
                yield return new WaitForFixedUpdate();
                time += Time.fixedDeltaTime;
                float u = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(time / seconds));
                Vec3 offset = CoreConvert.ToVec3(body.WorldToSim.MultiplyVector(liftBy * u));
                MoveCarried(s, carried, offset);
                body.Solver?.Wake();
                if (Grasper != null) PlaceTool(Grasper, GrasperJaw, jawStart + liftBy * u);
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

        private void Log(string step)
        {
            using var profile = CutProfiling.Measure(CutPhase.LabDiagnostics);
            // End-of-run Summary still validates the final geometry. This option removes expensive
            // intermediate CountPieces/Validate scans from a clean timing replay without changing cuts.
            bool full = !SurgeoCommandLine.Has("-surgeo-profile-minimal-diagnostics");
            Debug.Log("Surgeo: organ cutting lab " + step + ": " + Metrics(full));
        }

        private string Organ(VolumetricOrganBody o, bool full)
        {
            if (o == null || o.Model == null || o.Body == null || o.Body.State == null) return "none";
            string line = string.Format(CultureInfo.InvariantCulture, "{0}: cuts {1}, last {2:0.00} ms, slowest {3:0.00} ms, tetrahedra {4}, particles {5}, draw sync {6:0.0} ms (slowest {7:0.0}), draw update {8:0.00} ms, topology upload {9:0.0} ms (slowest {10:0.0}), drawn vertices {11}",
                o.name.Split(' ')[0], o.CutCount, o.LastCut.Milliseconds, o.MaxCutMilliseconds, o.Model.Mesh.AliveTetCount, o.Body.State.ParticleCount,
                o.TissueRenderer != null ? o.TissueRenderer.LastSyncMilliseconds : 0, o.TissueRenderer != null ? o.TissueRenderer.MaxSyncMilliseconds : 0,
                o.TissueRenderer != null ? o.TissueRenderer.LastUpdateMilliseconds : 0,
                o.TissueRenderer != null ? o.TissueRenderer.LastUploadMilliseconds : 0, o.TissueRenderer != null ? o.TissueRenderer.MaxUploadMilliseconds : 0,
                o.TissueRenderer != null ? o.TissueRenderer.VertexCount : 0);
            if (full && o.CutCount > 0)
                line += string.Format(CultureInfo.InvariantCulture, ", cut parts mean refine {0:0.00} cut {1:0.00} update {2:0.00} ms",
                    o.TotalRefineMilliseconds / o.CutCount, o.TotalCutPartMilliseconds / o.CutCount, o.TotalUpdateMilliseconds / o.CutCount) +
                    (VolumetricOrganModel.AllocationCounterAvailable ?
                    string.Format(CultureInfo.InvariantCulture, ", cut managed alloc mean {0:0.0} KB, max {1:0.0} KB", o.TotalCutAllocatedBytes / (1024.0 * o.CutCount), o.MaxCutAllocatedBytes / 1024.0) :
                    ", cut managed allocation counter unavailable");
            if (full) line += ", pieces " + o.Model.CountPieces() + ", inverted " + o.Model.InvertedCopies() + ", model " + (o.Model.Validate() ?? "valid");
            return line;
        }

        private string Metrics(bool full)
        {
            return string.Format(CultureInfo.InvariantCulture, "frame {0:0.0} ms, physics {1:0.00} ms; ", _frameSmoothed, _physicsMs) + Organ(Kidney, full) + "; " + Organ(Liver, full);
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
            double cutMs = (Kidney != null ? Kidney.TotalCutMilliseconds : 0) + (Liver != null ? Liver.TotalCutMilliseconds : 0);
            int cuts = (Kidney != null ? Kidney.CutCount : 0) + (Liver != null ? Liver.CutCount : 0);
            int maxAt = 0;
            for (int i = 1; i < _frameMs.Count; i++) if (_frameMs[i] > _frameMs[maxAt]) maxAt = i;
            string Part(bool cutting)
            {
                var part = new List<float>();
                int partOver = 0;
                for (int i = 0; i < _frameMs.Count; i++) if (_frameCutting[i] == cutting) { part.Add(_frameMs[i]); if (_frameMs[i] > 1000f / 60f + 0.5f) partOver++; }
                if (part.Count == 0) return "none";
                part.Sort();
                float Q(float q) => part[Mathf.Clamp(Mathf.RoundToInt(q * (part.Count - 1)), 0, part.Count - 1)];
                return string.Format(CultureInfo.InvariantCulture, "{0} frames, median {1:0.00}, p95 {2:0.00} ms, {3} over 16.7 ms", part.Count, Q(0.5f), Q(0.95f), partOver);
            }
            return string.Format(CultureInfo.InvariantCulture,
                "{0} frames, mean {1:0.00} ms ({2:0} fps), median {3:0.00}, p95 {4:0.00}, p99 {5:0.00}, max {6:0.00} ms (frame {16}, step {17}), {7} frames over 16.7 ms; while the blade cuts: {18}; other frames: {19}; physics step max {8:0.00} ms; cuts {9}, mean {10:0.00} ms; gen 0 garbage collections {11}; screen {12}x{13}, vsync {14}; {15}",
                sorted.Count, mean, 1000f / mean, P(0.5f), P(0.95f), P(0.99f), sorted[sorted.Count - 1], over, _physicsMaxMs, cuts, cuts > 0 ? cutMs / cuts : 0.0,
                GC.CollectionCount(0) - _gcAtStart, Screen.width, Screen.height, QualitySettings.vSyncCount, Metrics(true), maxAt, _frameStep[maxAt], Part(true), Part(false));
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
                _hudText = "<b>Organ cutting lab</b>  (" + _step + ")\n" + Metrics(false).Replace("; ", "\n").Replace(", ", "\n  ") + "\n<size=" + (_style.fontSize - 2) + ">P play, Backspace rebuild, H hide, F1-F5 views</size>";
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

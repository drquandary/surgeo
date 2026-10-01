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
    /// The solid organ lab: a scripted test of <see cref="SolidTissueModel"/> on a kidney and a piece of liver (both
    /// wrapped from BodyParts3D meshes). Steps (each ends with a milestone, so -surgeo-demo-surgery -surgeo-step-shots
    /// saves a picture of every one):
    ///   1 incision      a 30 mm cut along the kidney, 5 mm deep (through the capsule into the parenchyma)
    ///   2 deep          a second cut beside it, 15 mm deep
    ///   3 pole          the lower pole cut off: one stroke across the kidney, the blade passing below it
    ///   4 lift pole     a grasper lifts the pole away (the rest of the kidney stays)
    ///   5 liver         the end of the liver piece cut off the same way, and lifted away
    ///   6 hold          hold still and measure
    /// A soft attachment holds every particle near where it started (it stands in for the tissue around the organ);
    /// the pieces cut off are carried with the grasper. The panel shows the frame time, the physics step, the cuts, the
    /// pieces; the end of the run writes one summary line to the log ("Surgeo: solid organ lab summary: ...").
    /// P plays the script, Backspace rebuilds, H hides the panel.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Solid Organ Lab")]
    public sealed class SolidOrganLab : MonoBehaviour, ISurgeoScriptedRun
    {
        public SolidTissueBody Kidney, Liver;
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
        private float _physicsMs, _physicsMaxMs, _frameSmoothed;
        private int _gcAtStart;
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
            while (Kidney == null || Kidney.Model == null || (Liver != null && Liver.Model == null)) yield return null;
            Support(Kidney);
            if (Liver != null) Support(Liver);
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
            foreach (SolidTissueBody organ in new[] { Kidney, Liver })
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

        private void Support(SolidTissueBody organ)
        {
            SoftBodyObject body = organ.Body;
            body.RemoveAttachments(SupportOwner);
            SoftBodyState s = body.State;
            for (int i = 0; i < s.ParticleCount; i++) s.AddAttachment(i, s.Positions[i], SupportCompliance, 1f, SupportOwner);
            body.Solver?.Wake();
        }

        // ------------------------------------------------------------------ the script

        private IEnumerator Run()
        {
            _running = true;
            _frameMs.Clear();
            _physicsMaxMs = 0f;
            yield return Wait(1f);
            _measure = true;
            _gcAtStart = GC.CollectionCount(0);
            Bounds kb = RestBounds(Kidney);

            // 1 a 5 mm incision along the kidney (local x is its long axis), on the side nearer the camera
            _step = "incision";
            FlyTo(1, 1f);
            float z1 = kb.center.z - 0.25f * kb.extents.z;
            yield return Stroke(Kidney, new Vector3(kb.center.x - 0.015f, 0f, z1), new Vector3(kb.center.x + 0.015f, 0f, z1), 0.005f, false);
            yield return Wait(0.8f);
            Log("incision");
            Milestone?.Invoke("1_incision");

            // 2 a 15 mm incision beside it
            _step = "deep";
            float z2 = kb.center.z + 0.2f * kb.extents.z;
            yield return Stroke(Kidney, new Vector3(kb.center.x - 0.012f, 0f, z2), new Vector3(kb.center.x + 0.012f, 0f, z2), 0.015f, false);
            yield return Wait(0.8f);
            Log("deep");
            Milestone?.Invoke("2_deep");

            // 2b the deep incision held open (an assistant draws the edges aside), then let go
            _step = "open";
            yield return OpenWound(Kidney);
            Log("open");
            Milestone?.Invoke("2b_open");
            Kidney.Body.RemoveAttachments(RetractOwner);
            yield return Wait(0.8f);

            // 3 the lower pole: across the kidney (along z), through it
            _step = "pole";
            FlyTo(2, 1f);
            float xPole = kb.min.x + 0.22f * kb.size.x;
            yield return Stroke(Kidney, new Vector3(xPole, 0f, kb.min.z - 0.008f), new Vector3(xPole, 0f, kb.max.z + 0.008f), 0f, true);
            yield return Wait(0.8f);
            Log("pole");
            Milestone?.Invoke("3_pole");

            // 4 lift the pole away
            _step = "lift pole";
            yield return LiftFree(Kidney, new Vector3(kb.min.x + 0.08f * kb.size.x, kb.max.y, kb.center.z));
            yield return Wait(0.8f);
            Log("lift pole");
            Milestone?.Invoke("4_lift_pole");

            // 5 the end of the liver piece
            if (Liver != null)
            {
                _step = "liver";
                FlyTo(3, 1f);
                yield return Wait(0.8f);
                Bounds lb = RestBounds(Liver);
                float xEnd = lb.max.x - 0.2f * lb.size.x;
                yield return Stroke(Liver, new Vector3(xEnd, 0f, lb.min.z - 0.008f), new Vector3(xEnd, 0f, lb.max.z + 0.008f), 0f, true);
                yield return Wait(0.5f);
                yield return LiftFree(Liver, new Vector3(lb.max.x - 0.08f * lb.size.x, lb.max.y, lb.center.z));
                yield return Wait(0.8f);
                Log("liver");
                Milestone?.Invoke("5_liver");
            }

            // 6 hold
            _step = "hold";
            FlyTo(0, 1f);
            yield return Wait(2f);
            _measure = false;
            Log("hold");
            Debug.Log("Surgeo: solid organ lab summary: " + Summary());
            Milestone?.Invoke("6_hold");
            _step = "done";
            _running = false;
            ScriptedRunFinished = true;
        }

        [Tooltip("How far each edge of the deep incision is drawn aside when it is held open (m).")]
        public float OpenDistance = 0.003f;

        /// <summary>
        /// Holds the last incision of the organ open: the particles along each side of the opening are drawn along the
        /// incision's side normal (side A along it, side B against it) and a little up.
        /// </summary>
        private IEnumerator OpenWound(SolidTissueBody organ)
        {
            SolidTissueModel m = organ.Model;
            if (m == null || m.Incisions.Count == 0) yield break;
            SolidIncision rec = m.Incisions[m.Incisions.Count - 1];
            SoftBodyObject body = organ.Body;
            SoftBodyState s = body.State;
            Vec3 up = CoreConvert.ToVec3(body.WorldToSim.MultiplyVector(Vector3.up)).Normalized;
            Vec3 n = rec.Normal - up * Vec3.Dot(rec.Normal, up);
            if (n.LengthSq < 1e-12f) yield break;
            n = n.Normalized;
            float d = OpenDistance * body.WorldToSimScale;
            var start = new Dictionary<int, Vec3>();
            var dir = new Dictionary<int, Vec3>();
            // Most in the middle of the opening, less toward its closed ends (a spindle shaped gape).
            int count = rec.OpeningA.Count;
            for (int i = 0; i < count; i++)
            {
                int a = rec.OpeningA[i], b = rec.OpeningB[i];
                if (a == b) continue;
                float w = Mathf.Sqrt(Mathf.Max(0f, Mathf.Sin(Mathf.PI * i / Mathf.Max(1, count - 1)))); // sin(pi) is slightly negative in float
                if (!start.ContainsKey(a)) { start[a] = s.Positions[a]; dir[a] = (n + up * 0.4f) * w; }
                if (!start.ContainsKey(b)) { start[b] = s.Positions[b]; dir[b] = (-n + up * 0.4f) * w; }
            }
            foreach (var kv in start) s.AddAttachment(kv.Key, kv.Value, 0f, 1f, RetractOwner);
            Debug.Log("Surgeo: solid organ lab: the edges are held by " + start.Count + " particles.");
            float t = 0f, seconds = 1.2f;
            while (t < seconds)
            {
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
                float u = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / seconds));
                SetRetraction(s, start, dir, d * u);
                body.Solver?.Wake();
            }
            yield return Wait(0.8f);
            float gap = m.OpeningGap(rec, out float max);
            Debug.Log("Surgeo: solid organ lab: opening median " + (gap / body.WorldToSimScale * 1000f).ToString("0.0", CultureInfo.InvariantCulture) +
                " mm, widest " + (max / body.WorldToSimScale * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm.");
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
        private static Bounds RestBounds(SolidTissueBody organ)
        {
            SoftBodyState s = organ.Body.State;
            Matrix4x4 m = organ.transform.worldToLocalMatrix * organ.Body.SimToWorld;
            var b = new Bounds(m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[0])), Vector3.zero);
            for (int i = 1; i < s.ParticleCount; i++) b.Encapsulate(m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i])));
            return b;
        }

        /// <summary>Top of the organ over a local (x, z) point: the highest rest particle within 3 mm of it.</summary>
        private static float TopAt(SolidTissueBody organ, float x, float z)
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
        private IEnumerator Stroke(SolidTissueBody organ, Vector3 a, Vector3 b, float depth, bool through)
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
                organ.Body.ApplyCut(in sweep, out _);
                prev = p; prevDir = dir;
            }
            organ.ResetBlade();
            yield return MoveBlade(t, prev, prev + Vector3.up * 0.04f, prevDir, 0.35f);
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
        private IEnumerator LiftFree(SolidTissueBody organ, Vector3 localGrasp)
        {
            SoftBodyObject body = organ.Body;
            SoftBodyState s = body.State;
            var piece = new List<int>();
            int pieces = organ.Model.CountPieces(piece);
            if (pieces < 2) { Debug.Log("Surgeo: solid organ lab: '" + organ.name + "' is still one piece."); yield break; }
            var size = new Dictionary<int, int>();
            foreach (int p in piece) if (p >= 0) size[p] = size.TryGetValue(p, out int n) ? n + 1 : 1;
            int main = -1, best = -1;
            foreach (var kv in size) if (kv.Value > best) { best = kv.Value; main = kv.Key; }
            Vector3 graspWorld = organ.transform.TransformPoint(localGrasp);
            if (Grasper != null)
            {
                Grasper.rotation = Quaternion.LookRotation(Vector3.down, organ.transform.right);
                yield return MoveTool(Grasper, GrasperJaw, GrasperJaw.position, graspWorld, 0.8f);
            }
            var carried = new Dictionary<int, Vec3>();
            for (int i = 0; i < s.ParticleCount; i++) if (piece[i] >= 0 && piece[i] != main) carried[i] = s.Positions[i];
            Debug.Log("Surgeo: solid organ lab: '" + organ.name + "' in " + pieces + " pieces; carrying " + carried.Count + " particles.");
            Vector3 jawStart = graspWorld;
            float time = 0f, seconds = 2f;
            while (time < seconds)
            {
                yield return new WaitForFixedUpdate();
                time += Time.fixedDeltaTime;
                float u = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(time / seconds));
                Vec3 offset = CoreConvert.ToVec3(body.WorldToSim.MultiplyVector(LiftBy * u));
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

        private void Log(string step) => Debug.Log("Surgeo: solid organ lab " + step + ": " + Metrics(true));

        private string Organ(SolidTissueBody o, bool full)
        {
            if (o == null || o.Model == null || o.Body == null || o.Body.State == null) return "none";
            string line = string.Format(CultureInfo.InvariantCulture, "{0}: cuts {1}, last {2:0.00} ms, slowest {3:0.00} ms, particles {4}, links {5}, incisions {6}",
                o.name.Split(' ')[0], o.CutCount, o.LastCut.Milliseconds, o.MaxCutMilliseconds, o.Body.State.ParticleCount, o.Body.State.Distance.Count, o.Model.Incisions.Count);
            if (full) line += ", pieces " + o.Model.CountPieces() + ", model " + (o.Model.Validate() ?? "valid");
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
            return string.Format(CultureInfo.InvariantCulture,
                "{0} frames, mean {1:0.00} ms ({2:0} fps), median {3:0.00}, p95 {4:0.00}, p99 {5:0.00}, max {6:0.00} ms, {7} frames over 16.7 ms; physics step max {8:0.00} ms; cuts {9}, mean {10:0.00} ms; gen 0 garbage collections {11}; screen {12}x{13}, vsync {14}; {15}",
                sorted.Count, mean, 1000f / mean, P(0.5f), P(0.95f), P(0.99f), sorted[sorted.Count - 1], over, _physicsMaxMs, cuts, cuts > 0 ? cutMs / cuts : 0.0,
                GC.CollectionCount(0) - _gcAtStart, Screen.width, Screen.height, QualitySettings.vSyncCount, Metrics(true));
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
                _hudText = "<b>Solid organ lab</b>  (" + _step + ")\n" + Metrics(false).Replace("; ", "\n").Replace(", ", "\n  ") + "\n<size=" + (_style.fontSize - 2) + ">P play, Backspace rebuild, H hide, F1-F4 views</size>";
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

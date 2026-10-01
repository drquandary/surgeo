using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// The layered cutting lab: a scripted test of the layered tissue on a patch of abdominal wall. Steps (each ends
    /// with a milestone, so -surgeo-demo-surgery -surgeo-step-shots saves a picture of every one):
    ///   1 incision   a 60 mm straight incision, the blade 9 mm deep (through the skin and the upper half of the fat)
    ///   2 gape       the pre tensioned skin pulls the wound open by itself
    ///   3 deepen     a second pass along the wound, 19 mm deep (through the fat down to the fascia, which stays)
    ///   4 retract    two retractors take the wound edges and pull each 8 mm outward
    ///   5 curved     a curved skin incision (3 mm deep) beside the first
    ///   6 hold       hold still and measure
    /// The panel shows the frame time, the physics step, the last and slowest cut, the particles and the wound gap; the
    /// end of the run writes one summary line to the log ("Surgeo: cutting lab summary: ...") with the frame time
    /// percentiles. P plays the script, Backspace rebuilds the tissue, H hides the panel.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Cutting Lab")]
    public sealed class CuttingLab : MonoBehaviour, ISurgeoScriptedRun
    {
        public LayeredTissueBody Tissue;
        [Tooltip("Scalpel root; its Base and Tip children are the ends of the cutting edge (Base above, Tip at the point).")]
        public Transform Scalpel, ScalpelBase, ScalpelTip;
        [Tooltip("Retractor roots; their Blade children are the points that grip the wound edge.")]
        public Transform RetractorA, RetractorABlade, RetractorB, RetractorBBlade;
        public DesktopViewController Director;
        public bool Visible = true;

        [Header("Script (patch local space, metres and seconds)")]
        public float IncisionLength = 0.06f;
        public float IncisionDepth = 0.010f;
        public float DeepenDepth = 0.019f;
        public float BladeSpeed = 0.025f;
        public float RetractDistance = 0.008f;
        public float RetractRadius = 0.02f;
        public float CurvedRadius = 0.022f;
        public float CurvedDepth = 0.003f;

        public bool ScriptedRunActive => _running;
        public bool ScriptedRunFinished { get; private set; }
        public string StatusLine => "step " + _step + "; " + Metrics(false);
        public event Action<string> Milestone;

        private bool _running;
        private string _step = "idle";
        private Coroutine _run;
        private Vector3 _scalpelHome, _retractorAHome, _retractorBHome;
        private Quaternion _scalpelHomeRot, _retractorAHomeRot, _retractorBHomeRot;
        private readonly List<float> _frameMs = new List<float>(8192);
        // Per measured frame: a cut happened in it (the coroutine cuts after the physics step of that frame).
        private readonly List<bool> _frameCut = new List<bool>(8192);
        private int _lastCutCount, _gcAtStart, _uploadsAtStart;
        private float _physicsMs, _physicsMaxMs, _renderMs, _frameSmoothed;
        private bool _measure;
        private const int RetractorOwnerA = 5101, RetractorOwnerB = 5102;
        private LayeredTissueBody.WoundRetraction _gripA, _gripB;
        private GUIStyle _style;
        private string _hudText;
        private GUIContent _hudContent;
        private float _hudTime, _hudHeight;
        private int _styleHeight;

        [Header("Timing")]
        [Tooltip("Physics step (s). 1/60 matches a 60 Hz display: one soft body step per frame.")]
        public float FixedStep = 1f / 60f;
        [Tooltip("Most simulated time per frame (s): a slow frame slows the simulation down instead of piling up steps.")]
        public float MaxFrameTime = 0.05f;

        private void Awake()
        {
            if (FixedStep > 0f) Time.fixedDeltaTime = FixedStep;
            if (MaxFrameTime > 0f) Time.maximumDeltaTime = MaxFrameTime;
        }

        private void Start()
        {
            if (Scalpel != null) { _scalpelHome = Scalpel.position; _scalpelHomeRot = Scalpel.rotation; }
            if (RetractorA != null) { _retractorAHome = RetractorA.position; _retractorAHomeRot = RetractorA.rotation; }
            if (RetractorB != null) { _retractorBHome = RetractorB.position; _retractorBHomeRot = RetractorB.rotation; }
            string arg = SurgeoCommandLine.Value("-surgeo-hud");
            if (arg == "0" || arg == "off") Visible = false;
            // -surgeo-vsync 0: no vertical sync and no frame cap, so the frame time shows the real cost (measurements).
            if (SurgeoCommandLine.Value("-surgeo-vsync") == "0")
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = -1;
            }
        }

        private void Update()
        {
            if (SurgeoInput.KeyDown(SurgeoKey.H)) Visible = !Visible;
            if (SurgeoInput.KeyDown(SurgeoKey.P) && !_running) BeginScriptedRun();
            if (SurgeoInput.KeyDown(SurgeoKey.Backspace)) ResetLab();
            float ms = Time.unscaledDeltaTime * 1000f;
            _frameSmoothed = _frameSmoothed <= 0f ? ms : Mathf.Lerp(_frameSmoothed, ms, 0.05f);
            int cutCount = Tissue != null ? Tissue.CutCount : 0;
            bool cutNow = cutCount != _lastCutCount;
            _lastCutCount = cutCount;
            if (_measure) { _frameMs.Add(ms); _frameCut.Add(cutNow); }
            if (SoftBodyManager.HasInstance)
            {
                float p = SoftBodyManager.Instance.LastStepMilliseconds;
                _physicsMs = Mathf.Lerp(_physicsMs, p, 0.05f);
                if (_measure) _physicsMaxMs = Mathf.Max(_physicsMaxMs, p);
            }
            if (Tissue != null && Tissue.TissueRenderer != null) _renderMs = Mathf.Lerp(_renderMs, (float)Tissue.TissueRenderer.LastUpdateMilliseconds, 0.05f);
        }

        // ------------------------------------------------------------------ control

        public void BeginScriptedRun()
        {
            ResetLab();
            if (Director != null) Director.ReleaseToScript();
            ScriptedRunFinished = false;
            _run = StartCoroutine(Run());
        }

        /// <summary>Stops the script, puts the instruments back and rebuilds the tissue.</summary>
        public void ResetLab()
        {
            if (_run != null) StopCoroutine(_run);
            _run = null;
            _running = false;
            _step = "idle";
            _measure = false;
            if (Tissue != null && Tissue.Body != null)
            {
                Tissue.Body.RemoveAttachments(RetractorOwnerA);
                Tissue.Body.RemoveAttachments(RetractorOwnerB);
                Tissue.Build();
            }
            if (Scalpel != null) Scalpel.SetPositionAndRotation(_scalpelHome, _scalpelHomeRot);
            if (RetractorA != null) RetractorA.SetPositionAndRotation(_retractorAHome, _retractorAHomeRot);
            if (RetractorB != null) RetractorB.SetPositionAndRotation(_retractorBHome, _retractorBHomeRot);
        }

        private IEnumerator Run()
        {
            _running = true;
            _frameMs.Clear();
            _frameCut.Clear();
            _physicsMaxMs = 0f;
            Transform patch = Tissue.transform;
            yield return Wait(1f);
            // -surgeo-serial-constraints: the single threaded constraint solve, for comparison with the parallel one.
            if (SurgeoCommandLine.Has("-surgeo-serial-constraints")) Tissue.Body.ParallelConstraints = false;
            _measure = true;
            _gcAtStart = GC.CollectionCount(0);
            _uploadsAtStart = NativeSoftBodyBuffers.ColoredUploads;
            NativeSoftBodyBuffers.MaxColoredUploadMilliseconds = 0;

            // 1 incision
            _step = "incision";
            FlyTo(1, 1f);
            float half = IncisionLength * 0.5f;
            yield return Stroke(patch, new Vector3(-half, 0f, 0f), new Vector3(half, 0f, 0f), IncisionDepth, BladeSpeed, null, 0.004f);
            Log("incision");
            Milestone?.Invoke("1_incision");

            // 2 gape
            _step = "gape";
            yield return Wait(1.5f);
            Log("gape");
            Milestone?.Invoke("2_gape");

            // 3 deepen
            _step = "deepen";
            // Starts and ends inside the wound (no run up), so it only deepens.
            yield return Stroke(patch, new Vector3(-half + 0.002f, 0f, 0f), new Vector3(half - 0.002f, 0f, 0f), DeepenDepth, BladeSpeed * 0.8f, null, 0f);
            yield return Wait(0.8f);
            Log("deepen");
            Milestone?.Invoke("3_deepen");

            // 4 retract
            _step = "retract";
            FlyTo(4, 1f);
            yield return Retract(patch);
            yield return Wait(1f);
            Log("retract");
            Milestone?.Invoke("4_retract");

            // 5 curved
            _step = "curved";
            var arc = new List<Vector3>();
            for (int i = 0; i <= 24; i++)
            {
                float a = Mathf.Lerp(-50f, 50f, i / 24f) * Mathf.Deg2Rad;
                arc.Add(new Vector3(Mathf.Sin(a) * CurvedRadius, 0f, 0.022f - Mathf.Cos(a) * CurvedRadius * 0.5f + CurvedRadius * 0.5f));
            }
            yield return Stroke(patch, arc[0], arc[arc.Count - 1], CurvedDepth, BladeSpeed, arc, 0.004f);
            yield return Wait(1f);
            Log("curved");
            Milestone?.Invoke("5_curved");

            // 6 hold
            _step = "hold";
            FlyTo(2, 1f);
            yield return Wait(2f);
            _measure = false;
            Log("hold");
            Debug.Log("Surgeo: cutting lab summary: " + Summary());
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

        /// <summary>
        /// Moves the scalpel along a path on the patch (local points on the surface plane y = 0 of the patch, or the
        /// polyline when given), blade tip depth below the surface, and cuts every physics step.
        /// </summary>
        private IEnumerator Stroke(Transform patch, Vector3 from, Vector3 to, float depth, float speed, List<Vector3> polyline, float entry)
        {
            if (polyline == null) polyline = new List<Vector3> { from, to };
            float length = 0f;
            for (int i = 1; i < polyline.Count; i++) length += Vector3.Distance(polyline[i - 1], polyline[i]);
            // Lower the blade into the tissue at the start (0.35 s), then travel, then lift out.
            Vector3 dir0 = (polyline[1] - polyline[0]).normalized;
            yield return MoveBlade(patch, polyline[0] - dir0 * entry, dir0, 0.02f, polyline[0] - dir0 * entry, dir0, -depth, 0.35f, false);
            Tissue.ResetBlade();
            float travelled = 0f;
            Vector3 prevPoint = polyline[0] - dir0 * entry;
            Vector3 prevDir = dir0;
            // Entry run up (entry metres) to the first path point, then along the polyline.
            var path = new List<Vector3> { prevPoint };
            path.AddRange(polyline);
            float total = length + entry;
            float t = 0f;
            while (travelled < total)
            {
                yield return new WaitForFixedUpdate();
                float step = speed * Time.fixedDeltaTime;
                travelled = Mathf.Min(total, travelled + step);
                t = travelled;
                Vector3 p = PointAlong(path, t, out Vector3 dir);
                CutStep(patch, prevPoint, prevDir, p, dir, depth);
                prevPoint = p;
                prevDir = dir;
            }
            Tissue.ResetBlade();
            yield return MoveBlade(patch, prevPoint, prevDir, -depth, prevPoint, prevDir, 0.03f, 0.35f, false);
            // Out of the way until the next stroke.
            yield return MoveTool(Scalpel, null, Scalpel.position, _scalpelHome, 0.5f);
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

        [Tooltip("Blade lean back from vertical (degrees): the edge rises from the tip towards the handle.")]
        public float BladeLean = 35f;

        /// <summary>
        /// Poses the scalpel so its edge runs from Base down to Tip and crosses the surface at the entry point (patch
        /// local); tipHeight is the height of the tip over the surface (negative: below). A leaning blade's tip runs
        /// ahead of the entry point by the depth times tan(lean), as with a real scalpel.
        /// </summary>
        private void PoseBlade(Transform patch, Vector3 localPoint, Vector3 localDir, float tipHeight)
        {
            if (Scalpel == null || ScalpelTip == null || ScalpelBase == null) return;
            Vector3 up = patch.TransformDirection(Vector3.up).normalized;
            Vector3 forward = patch.TransformDirection(localDir).normalized;
            // Blade leaning back from vertical: the edge from the tip goes up and back.
            Vector3 edgeUp = (Quaternion.AngleAxis(-BladeLean, Vector3.Cross(up, forward)) * up).normalized;
            float below = Mathf.Max(0f, -tipHeight);
            Vector3 tipWorld = patch.TransformPoint(localPoint) + forward * (below * Mathf.Tan(BladeLean * Mathf.Deg2Rad)) + up * tipHeight;
            // Scalpel root frame: its local Tip -> Base direction must map to edgeUp; build the rotation from the scalpel's own axes.
            Vector3 localEdge = (ScalpelBase.localPosition - ScalpelTip.localPosition).normalized;
            Quaternion toEdge = Quaternion.FromToRotation(Scalpel.rotation * localEdge, edgeUp);
            Quaternion rot = toEdge * Scalpel.rotation;
            // Keep the blade plane vertical along the travel: roll around the edge until the blade's side faces sideways.
            Vector3 side = Vector3.Cross(up, forward).normalized;
            Vector3 bladeNormal = rot * Vector3.right;
            float roll = Vector3.SignedAngle(Vector3.ProjectOnPlane(bladeNormal, edgeUp), Vector3.ProjectOnPlane(side, edgeUp), edgeUp);
            rot = Quaternion.AngleAxis(roll, edgeUp) * rot;
            Scalpel.rotation = rot;
            Scalpel.position += tipWorld - ScalpelTip.position;
        }

        private IEnumerator MoveBlade(Transform patch, Vector3 p0, Vector3 d0, float h0, Vector3 p1, Vector3 d1, float h1, float seconds, bool cut)
        {
            float t = 0f;
            while (t < seconds)
            {
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
                float u = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / seconds));
                PoseBlade(patch, Vector3.Lerp(p0, p1, u), Vector3.Slerp(d0, d1, u).normalized, Mathf.Lerp(h0, h1, u));
            }
        }

        private void CutStep(Transform patch, Vector3 p0, Vector3 d0, Vector3 p1, Vector3 d1, float depth)
        {
            PoseBlade(patch, p0, d0, -depth);
            Vector3 base0 = ScalpelBase.position, tip0 = ScalpelTip.position;
            PoseBlade(patch, p1, d1, -depth);
            Vector3 base1 = ScalpelBase.position, tip1 = ScalpelTip.position;
            var sweep = BladeSweep.FromSegments(CoreConvert.ToVec3(base0), CoreConvert.ToVec3(tip0), CoreConvert.ToVec3(base1), CoreConvert.ToVec3(tip1), Time.fixedDeltaTime);
            Tissue.Body.ApplyCut(in sweep, out _);
        }

        /// <summary>
        /// Retractor blades into the middle of the wound, each grips its wound edge (a smooth field that fades out over
        /// RetractRadius, see LayeredTissueBody.GripWoundEdge), then both pull RetractDistance outward and hold.
        /// </summary>
        private IEnumerator Retract(Transform patch)
        {
            IncisionRecord rec = Tissue.NearestIncision(patch.position);
            if (rec == null || RetractorA == null || RetractorB == null) yield break;
            Vector3 up = patch.TransformDirection(Vector3.up).normalized;
            Vector3 across = patch.TransformDirection(Vector3.forward).normalized; // the wound runs along local x
            Vector3 centre = patch.position;
            float gap = Tissue.WoundGap(rec, out _);
            // Blade points 10 mm down in the wound, just inside each wall.
            Vector3 aStart = centre + across * (gap * 0.5f + 0.0008f) - up * 0.010f, bStart = centre - across * (gap * 0.5f + 0.0008f) - up * 0.010f;
            // Blades hang down in the wound (their lower edge a little under the wall), handles go outward over the skin,
            // 20 degrees up (an assistant holds them). The retractor's handle runs along its local -z, the blade along -y.
            const float handleRise = 20f * Mathf.Deg2Rad;
            RetractorA.rotation = Quaternion.LookRotation(-(across * Mathf.Cos(handleRise) + up * Mathf.Sin(handleRise)), up);
            RetractorB.rotation = Quaternion.LookRotation(-(-across * Mathf.Cos(handleRise) + up * Mathf.Sin(handleRise)), up);
            yield return MoveTool(RetractorA, RetractorABlade, RetractorA.position, aStart, 0.8f);
            yield return MoveTool(RetractorB, RetractorBBlade, RetractorB.position, bStart, 0.8f);
            int sideOfA = SideAt(rec, aStart);
            _gripA = Tissue.GripWoundEdge(rec, sideOfA, centre + across * gap * 0.5f, RetractRadius, RetractorOwnerA);
            _gripB = Tissue.GripWoundEdge(rec, 1 - sideOfA, centre - across * gap * 0.5f, RetractRadius, RetractorOwnerB);
            Debug.Log("Surgeo: cutting lab: retractors hold " + _gripA.Count + " and " + _gripB.Count + " particles.");
            float t = 0f, seconds = 1.5f;
            while (t < seconds)
            {
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
                float u = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / seconds));
                Tissue.SetRetraction(_gripA, across * RetractDistance * u);
                Tissue.SetRetraction(_gripB, -across * RetractDistance * u);
                PlaceTool(RetractorA, RetractorABlade, aStart + across * RetractDistance * u);
                PlaceTool(RetractorB, RetractorBBlade, bStart - across * RetractDistance * u);
            }
        }

        /// <summary>Which side of the incision (0 SideA, 1 SideB) a world point lies on.</summary>
        private int SideAt(IncisionRecord rec, Vector3 world)
        {
            float bestA = float.MaxValue, bestB = float.MaxValue;
            for (int i = 0; i < rec.Count; i++)
            {
                if (!rec.IsOpen(i)) continue;
                bestA = Mathf.Min(bestA, (Tissue.Body.GetParticleWorldPosition(Tissue.Model.Node(rec.SideA[i], 0)) - world).sqrMagnitude);
                bestB = Mathf.Min(bestB, (Tissue.Body.GetParticleWorldPosition(Tissue.Model.Node(rec.SideB[i], 0)) - world).sqrMagnitude);
            }
            return bestA <= bestB ? 0 : 1;
        }

        private IEnumerator MoveTool(Transform tool, Transform point, Vector3 from, Vector3 to, float seconds)
        {
            Vector3 start = point != null ? point.position : tool.position;
            float t = 0f;
            while (t < seconds)
            {
                yield return null;
                t += Time.deltaTime;
                float u = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / seconds));
                // Arc over the tissue: up in the middle of the move.
                Vector3 p = Vector3.Lerp(start, to, u) + Vector3.up * Mathf.Sin(u * Mathf.PI) * 0.04f;
                PlaceTool(tool, point, p);
            }
            PlaceTool(tool, point, to);
        }

        private static void PlaceTool(Transform tool, Transform point, Vector3 target)
        {
            Vector3 offset = point != null ? point.position - tool.position : Vector3.zero;
            tool.position = target - offset;
        }

        // ------------------------------------------------------------------ metrics

        private void Log(string step) => Debug.Log("Surgeo: cutting lab " + step + ": " + Metrics(true));

        /// <summary>One line of numbers; full adds the inverted tetrahedra count (a scan over all of them, so not per frame).</summary>
        private string Metrics(bool full)
        {
            if (Tissue == null || Tissue.Model == null || Tissue.Body == null || Tissue.Body.State == null) return "no tissue";
            IncisionRecord rec = Tissue.Model.Incisions.Count > 0 ? Tissue.Model.Incisions.Incisions[0] : null;
            float gap = Tissue.WoundGap(rec, out float gapMax);
            return string.Format(CultureInfo.InvariantCulture,
                "frame {0:0.0} ms, physics {1:0.00} ms, render update {2:0.00} ms, cuts {3}, last cut {4:0.00} ms, slowest cut {5:0.00} ms, particles {6}, tets {7}, incisions {8}, gap {9:0.0} mm (max {10:0.0})",
                _frameSmoothed, _physicsMs, _renderMs, Tissue.CutCount, Tissue.LastCut.Milliseconds, Tissue.MaxCutMilliseconds, Tissue.Body.State.ParticleCount,
                Tissue.Body.State.Volume.Count, Tissue.Model.Incisions.Count, gap * 1000f, gapMax * 1000f) +
                (full ? ", inverted tets " + Tissue.Model.CountInvertedTets() : "");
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
            int over = 0, overNearCut = 0;
            const float budget = 1000f / 60f + 0.5f;
            for (int i = 0; i < _frameMs.Count; i++)
            {
                if (_frameMs[i] <= budget) continue;
                over++;
                // The cut runs in its frame; the constraint upload (colouring) runs in the next physics step.
                if (_frameCut[i] || (i > 0 && _frameCut[i - 1])) overNearCut++;
            }
            return string.Format(CultureInfo.InvariantCulture,
                "{0} frames, mean {1:0.00} ms ({2:0} fps), median {3:0.00}, p95 {4:0.00}, p99 {5:0.00}, max {6:0.00} ms, {7} frames over 16.7 ms ({17} of them in or right after a cut frame); physics step max {8:0.00} ms; cuts {9}, mean {10:0.00} ms, slowest {11:0.00} ms; constraint uploads {18}, last {19:0.00} ms (colouring jobs {23:0.00} ms), slowest {20:0.00} ms; gen 0 garbage collections {21}; constraints {22}; screen {12}x{13}, vsync {14}, fixed step {15:0.0000} s; {16}",
                sorted.Count, mean, 1000f / mean, P(0.5f), P(0.95f), P(0.99f), sorted[sorted.Count - 1], over, _physicsMaxMs, Tissue.CutCount,
                Tissue.CutCount > 0 ? Tissue.TotalCutMilliseconds / Tissue.CutCount : 0.0, Tissue.MaxCutMilliseconds, Screen.width, Screen.height,
                QualitySettings.vSyncCount, Time.fixedDeltaTime, Metrics(true), overNearCut, NativeSoftBodyBuffers.ColoredUploads - _uploadsAtStart,
                NativeSoftBodyBuffers.LastColoredUploadMilliseconds, NativeSoftBodyBuffers.MaxColoredUploadMilliseconds, GC.CollectionCount(0) - _gcAtStart, Tissue.Body.ParallelConstraints ? "parallel (colours)" : "serial", NativeSoftBodyBuffers.LastColoringJobMilliseconds);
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
            // The text is rebuilt 4 times a second, not per OnGUI call (string building would make garbage every frame).
            if (_hudText == null || Time.unscaledTime - _hudTime > 0.25f)
            {
                _hudTime = Time.unscaledTime;
                _hudText = "<b>Layered cutting lab</b>  (" + _step + ")\n" + Metrics(false).Replace(", ", "\n") + "\n<size=" + (_style.fontSize - 2) + ">P play, Backspace rebuild, H hide, F1-F4 views</size>";
                _hudContent = new GUIContent(_hudText);
                _hudHeight = _style.CalcHeight(_hudContent, w) + 16f;
            }
            float h = _hudHeight;
            var box = new Rect(12f, 12f, w + 16f, h);
            Color old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.55f);
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            GUI.color = old;
            GUI.Label(new Rect(20f, 20f, w, h - 8f), _hudContent, _style);
        }
    }
}

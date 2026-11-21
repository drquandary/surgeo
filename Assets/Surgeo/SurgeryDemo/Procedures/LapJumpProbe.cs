using System.Collections.Generic;
using System.IO;
using System.Text;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// What the picture shows jumping (with the tool probe, player flag -surgeo-lap-tool-check [folder]):
    ///   * a drawn jump: at the end of every drawn frame (after the late rules) each drawn soft body's particles are
    ///     compared with where they were drawn in the frame before: a particle whose motion changed suddenly (its velocity
    ///     differs from the frame before's by more than JumpSpeed, and by more than JumpDistance over the frame: a snap, a
    ///     flicker, a lurch) or that is drawn faster than FastSpeed counts. This is what the picture shows (a recorded run draws a frame
    ///     every 1/30 s; a quick run's frame is a third of a second, so there only a big snap counts). The per step
    ///     jumps below count fights the picture never shows (the static boundary puts a particle out once a frame, the
    ///     step pulls it back, the boundary puts it out again before it is drawn: run j3, particle 4611 of the gall
    ///     bladder 2.2 mm each way every frame of step 4): they are logged to find causes, not checked. The static meshes
    ///     the instruments push aside (OrganGive's organs and the lining, which it pushes at once when a shaft dips into
    ///     them) are measured the same way, by their drawn vertices;
    ///   * a step jump: at the start of every physics step (before the soft bodies step) each drawn soft body's particles are
    ///     compared with where they were at the start of the step before (so the step, the late rules and the static
    ///     boundary of a frame all count): a particle that moved more than JumpDistance in one step, faster than
    ///     JumpSpeed, counts (tissue that snaps, lurches or flashes; carried or pushed tissue moves a few cm a second,
    ///     well under it). Per drawn frame did not work in the quick runs: a frame there takes a third of a second and a
    ///     snap in it looked slow. A step where the body's particle count changed (a cut) is skipped for that body, and
    ///     so is the first step it is drawn;
    ///   * a pop: at the end of every drawn frame, a soft body that starts or stops being drawn while its bounds are in
    ///     the camera's view (a sheet switched off in the middle of the picture).
    /// The stretch census and the surface probe did not see either: a run with the cystic duct's stump snapping onto
    /// the gall bladder, the peritoneum over the triangle switched off in view and the gall bladder lurching at the first
    /// bed stroke passed both (recorded run m17v). Logs at the end of every step and at the end ("Jump probe step",
    /// "Jump probe total", checked by lap_gate.ps1); writes lap_jump_check.csv (one row per jump or pop).
    /// Where the jumps come from: the same limit on the move of a particle within the physics step (from this probe's
    /// look before the soft bodies step to after the manager's step, the strain limit and the census: "in the step"),
    /// within the late rules of a frame (LateUpdate from first to last: the static boundary, the late strain limit and
    /// volume correction, "late") and in what is left (scripts, a cut's new particles, "other").
    /// </summary>
    [DefaultExecutionOrder(410)]
    public sealed class LapJumpProbe : MonoBehaviour
    {
        public LapSurgeonBase Surgeon;
        public string OutputFolder;
        [Tooltip("A particle counts as a jump when it moves more than this (m) in one physics step...")]
        public float JumpDistance = 0.002f;
        [Tooltip("...and faster than this (m/s).")]
        public float JumpSpeed = 0.10f;
        [Tooltip("Drawn: anything drawn faster than this (m/s) counts too, however smooth.")]
        public float FastSpeed = 0.25f;

        sealed class Tally
        {
            public int Frames, JumpFrames, JumpVertices, Pops, DrawnFrames, DrawnJumps, DrawnVertices;
            public float DrawnMost, DrawnMostSpeed, DrawnMostAt = -1f;
            public string DrawnMostWhat = "";
            public readonly int[] Stage = new int[4];
            public readonly float[] StageMost = new float[4];
            public readonly string[] StageWhat = { "", "", "", "" };
            public float Most, MostSpeed, MostAt = -1f;
            public string MostWhat = "", Popped = "";

            public void Add(Tally t)
            {
                Frames += t.Frames; JumpFrames += t.JumpFrames; JumpVertices += t.JumpVertices; Pops += t.Pops;
                DrawnFrames += t.DrawnFrames; DrawnJumps += t.DrawnJumps; DrawnVertices += t.DrawnVertices;
                if (t.DrawnMost > DrawnMost) { DrawnMost = t.DrawnMost; DrawnMostSpeed = t.DrawnMostSpeed; DrawnMostWhat = t.DrawnMostWhat; DrawnMostAt = t.DrawnMostAt; }
                if (t.Most > Most) { Most = t.Most; MostSpeed = t.MostSpeed; MostWhat = t.MostWhat; MostAt = t.MostAt; }
                if (t.Popped.Length > 0) Popped += (Popped.Length > 0 ? "; " : "") + t.Popped;
                for (int k = 0; k < 4; k++) { Stage[k] += t.Stage[k]; if (t.StageMost[k] > StageMost[k]) { StageMost[k] = t.StageMost[k]; StageWhat[k] = t.StageWhat[k]; } }
            }

            static readonly string[] StageName = { "in the step", "late", "other", "after the step" };
            public string Stages()
            {
                var b = new StringBuilder();
                for (int k = 0; k < 4; k++)
                    b.Append((k > 0 ? ", " : "") + StageName[k] + " " + Stage[k] + " (most " + (StageMost[k] * 1000f).ToString("0.0") + " mm" + (StageWhat[k].Length > 0 ? ", " + StageWhat[k] : "") + ")");
                return b.ToString();
            }

            public string Line() =>
                DrawnFrames + " drawn frames: drawn jumps " + DrawnJumps + " (frames with a point whose drawn motion changed suddenly, or drawn too fast; " + DrawnVertices + " particles; most " +
                (DrawnMost * 1000f).ToString("0.0") + " mm at " + (DrawnMostSpeed * 1000f).ToString("0") + " mm/s" + (DrawnMostWhat.Length > 0 ? ", " + DrawnMostWhat : "") +
                (DrawnMostAt >= 0f ? " at " + DrawnMostAt.ToString("0.0") + " s" : "") + "); " +
                Frames + " steps: step jumps (not checked) " + JumpFrames + " (steps with a particle more than the limit in one step; " + JumpVertices + " particles; most " +
                (Most * 1000f).ToString("0.0") + " mm in a step at " + (MostSpeed * 1000f).ToString("0") + " mm/s" + (MostWhat.Length > 0 ? ", " + MostWhat : "") +
                (MostAt >= 0f ? " at " + MostAt.ToString("0.0") + " s" : "") + "); shown or hidden in view " + Pops + (Popped.Length > 0 ? " (" + Popped + ")" : "") +
                "; jumps by where: " + Stages();
        }

        sealed class Drawn
        {
            public SoftBodyObject Body;
            public MeshFilter Filter;
            public Renderer Renderer;
            public bool WasShown;
            public bool Known; // looked at in an earlier frame of the run
            public bool Have;  // its drawn vertices of the frame before are in Last
            public Bounds Box; // where it was last drawn (a hidden renderer's bounds say nothing)
            public int Count;
            public Vector3[] Last = new Vector3[0];
            // Snapshots for where the moves come from: after the step (StepEnd) and at the start of the late rules.
            public Vector3[] StepEnd = new Vector3[0], LateStart = new Vector3[0];
            public int StepEndCount = -1, LateStartCount = -1;
            // After the soft bodies' step and the strain limit (order 1002): the step's own moves end here, and what the
            // census and the static boundary after the step (1004) move is told apart ("after the step").
            public Vector3[] Mid = new Vector3[0];
            public int MidCount = -1;
            // Where it was drawn at the end of the frame before (after the late rules).
            public Vector3[] Seen = new Vector3[0], SeenVel = new Vector3[0];
            public int DrawnCount = -1;
            public float DrawnAt;
        }

        readonly List<Drawn> _drawn = new List<Drawn>();

        /// <summary>A static mesh the instruments push aside, by its drawn vertices (world).</summary>
        sealed class Pushed
        {
            public MeshFilter Filter;
            public Vector3[] Last = new Vector3[0], Vel = new Vector3[0];
            public Mesh LastMesh;
            public int Count = -1;
            public float At;
            // The mesh's write count and place when last read, and whether any vertex moved then: unchanged and still,
            // nothing it draws can have jumped and it is not read again (every vertex of every pushed mesh every frame was
            // most of the probe's 34 ms a frame, p18).
            public int Version = int.MinValue;
            public Matrix4x4 Matrix;
            public bool Moving = true;
        }

        readonly List<Pushed> _pushed = new List<Pushed>();
        readonly List<Vector3> _verts = new List<Vector3>();
        readonly Plane[] _planes = new Plane[6];
        Tally _step = new Tally(), _total = new Tally();
        int _phase = -1;
        string _phaseName = "";
        bool _done;
        float _nextFind;
        StreamWriter _csv;

        void Start()
        {
            gameObject.AddComponent<LapJumpProbeMidStep>().Probe = this;
            gameObject.AddComponent<LapJumpProbeAfterStep>().Probe = this;
            gameObject.AddComponent<LapJumpProbeLateBegin>().Probe = this;
            gameObject.AddComponent<LapJumpProbeLateEnd>().Probe = this;
            JumpDistance = Arg("-surgeo-lap-jump-mm", JumpDistance * 1000f) / 1000f;
            JumpSpeed = Arg("-surgeo-lap-jump-mms", JumpSpeed * 1000f) / 1000f;
            FastSpeed = Arg("-surgeo-lap-fast-mms", FastSpeed * 1000f) / 1000f;
            try
            {
                if (!string.IsNullOrEmpty(OutputFolder))
                {
                    Directory.CreateDirectory(OutputFolder);
                    _csv = new StreamWriter(Path.Combine(OutputFolder, "lap_jump_check.csv"), false, new UTF8Encoding(false));
                    _csv.WriteLine("time,step,kind,body,vertices,most_mm,speed_mms,x,y,z,particle,held,tool");
                }
            }
            catch (System.Exception e) { Debug.LogWarning("[Surgeo] Jump probe: no csv (" + e.Message + ")."); }
            Debug.Log("[Surgeo] Jump probe on: a drawn point jumps when its motion from the frame before changes by more than " + (JumpSpeed * 1000f).ToString("0") + " mm/s and " + (JumpDistance * 1000f).ToString("0.0") + " mm, or it is drawn faster than " + (FastSpeed * 1000f).ToString("0") + " mm/s (moves of more than " + (JumpDistance * 1000f).ToString("0.0") + " mm in a physics step faster than " + (JumpSpeed * 1000f).ToString("0") + " mm/s are logged, not checked). World tissues: judged once at least " + WorldMinSteps + " world steps of readback data have passed since the last judged one, and only over spans of up to " + WorldMaxSteps + " steps (a longer span only sets the velocity); a point jumps when its velocity changes by more than " + (WorldJumpSpeed * 1000f).ToString("0") + " mm/s between two judged spans and it moved more than " + (WorldJumpDistance * 1000f).ToString("0.0") + " mm in the later one, or it is drawn faster than " + (FastSpeed * 1000f).ToString("0") + " mm/s and moved more than " + (JumpDistance * 1000f).ToString("0.0") + " mm. Note: a velocity change over " + (WorldJumpSpeed * 1000f).ToString("0") + " mm/s between spans of 100 ms or more can fire on a smooth acceleration of about 1 m/s2 once the tissue moves fast (the old per-frame rule needed about 6 m/s2), so brisk retraction or extraction may count.");
        }

        static float Arg(string flag, float fallback)
        {
            string v = SurgeoCommandLine.RawValue(flag);
            return float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : fallback;
        }

        bool Running()
        {
            if (Surgeon == null || _done) return false;
            if (!Surgeon.ScriptedRunActive)
            {
                if (Surgeon.ScriptedRunFinished) Finish();
                return false;
            }
            if (Surgeon.PhaseIndex != _phase) { Flush(); _phase = Surgeon.PhaseIndex; _phaseName = Surgeon.Phase; }
            if (Time.unscaledTime >= _nextFind) { Find(); _nextFind = Time.unscaledTime + 1f; }
            return true;
        }

        static bool Shown(Drawn d) => d.Body != null && d.Filter != null && d.Renderer != null && d.Body.isActiveAndEnabled && d.Renderer.enabled && d.Renderer.gameObject.activeInHierarchy && d.Filter.sharedMesh != null;

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (!Running()) return;
                float dt = Time.fixedDeltaTime;
                if (dt <= 0f) return;
                long cost = FrameCost.Begin();
                _step.Frames++;
                bool jumped = false;
                foreach (Drawn d in _drawn)
                {
                    if (!Shown(d) || d.Body.State == null) { d.Have = false; continue; }
                    if (Measure(d, dt)) jumped = true;
                }
                if (jumped) _step.JumpFrames++;
                FrameCost.End("Jump probe", cost);
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapJumpProbe FixedUpdate", fcStart); }
        }

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (!Running()) return;
                Camera cam = ViewCamera();
                if (cam != null) GeometryUtility.CalculateFrustumPlanes(cam, _planes);
                foreach (Drawn d in _drawn)
                {
                    bool shown = Shown(d);
                    if (shown) d.Box = d.Renderer.bounds;
                    if (shown != d.WasShown && d.Known && cam != null && GeometryUtility.TestPlanesAABB(_planes, d.Box))
                    {
                        string what = (d.Body != null ? d.Body.name : "?") + (shown ? " shown" : " hidden");
                        _step.Pops++;
                        _step.Popped += (_step.Popped.Length > 0 ? ", " : "") + what + " at " + Time.time.ToString("0.0") + " s";
                        Row(shown ? "shown" : "hidden", d.Body != null ? d.Body.name : "?", 0, 0f, 0f, d.Box.center);
                    }
                    d.WasShown = shown;
                    d.Known = true;
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapJumpProbe LateUpdate", fcStart); }
        }

        /// <summary>The camera the picture is drawn from: the main camera, else the enabled camera drawn last.</summary>
        static Camera ViewCamera()
        {
            Camera cam = Camera.main;
            if (cam != null && cam.isActiveAndEnabled) return cam;
            Camera best = null;
            foreach (Camera c in Camera.allCameras) if (c.isActiveAndEnabled && c.targetTexture == null && (best == null || c.depth > best.depth)) best = c;
            return best;
        }

        bool Measure(Drawn d, float dt)
        {
            SoftBodyState st = d.Body.State;
            int n = st.ParticleCount;
            Matrix4x4 toWorld = d.Body.SimToWorld;
            bool compare = d.Have && n == d.Count;
            if (compare && d.StepEndCount == n && !_lateSinceStep) StageFromStepEnd(d, n, toWorld);
            if (d.Last.Length < n) { var grown = new Vector3[n + n / 4]; System.Array.Copy(d.Last, grown, Mathf.Min(d.Last.Length, d.Count)); d.Last = grown; }
            float most = 0f;
            int over = 0;
            Vector3 at = Vector3.zero;
            float speedLimit = JumpSpeed * dt;
            float need2 = Mathf.Max(JumpDistance * JumpDistance, speedLimit * speedLimit);
            Vec3[] pos = st.Positions;
            for (int i = 0; i < n; i++)
            {
                Vector3 w = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[i]));
                if (compare)
                {
                    float d2 = (w - d.Last[i]).sqrMagnitude;
                    if (d2 > need2) over++;
                    if (d2 > most) { most = d2; at = w; }
                }
                d.Last[i] = w;
            }
            d.Count = n;
            d.Have = true;
            if (!compare) return false;
            most = Mathf.Sqrt(most);
            if (most > _step.Most) { _step.Most = most; _step.MostSpeed = most / dt; _step.MostWhat = d.Body.name; _step.MostAt = Time.time; }
            if (over == 0) return false;
            _step.JumpVertices += over;
            Row("jump", d.Body.name, over, most, most / dt, at);
            return true;
        }

        /// <summary>Snapshot of each measured body's particles (world) into the array the selector picks; with a reference
        /// array and stage, counts the particles that moved more than the limit since it.</summary>
        void Stage(int stage, System.Func<Drawn, Vector3[]> from, System.Func<Drawn, int> fromCount, bool snapStepEnd, bool snapLate, bool snapMid = false)
        {
            float dt = Time.fixedDeltaTime;
            float need2 = Mathf.Max(JumpDistance * JumpDistance, JumpSpeed * dt * JumpSpeed * dt);
            foreach (Drawn d in _drawn)
            {
                if (!Shown(d) || d.Body.State == null || !d.Have) { if (snapStepEnd) d.StepEndCount = -1; if (snapLate) d.LateStartCount = -1; if (snapMid) d.MidCount = -1; continue; }
                SoftBodyState st = d.Body.State;
                int n = st.ParticleCount;
                Matrix4x4 toWorld = d.Body.SimToWorld;
                Vec3[] pos = st.Positions;
                Vector3[] reference = from != null ? from(d) : null;
                bool compare = reference != null && fromCount(d) == n;
                if (snapStepEnd && d.StepEnd.Length < n) d.StepEnd = new Vector3[n + n / 4];
                if (snapLate && d.LateStart.Length < n) d.LateStart = new Vector3[n + n / 4];
                if (snapMid && d.Mid.Length < n) d.Mid = new Vector3[n + n / 4];
                int over = 0, mostAt = -1;
                float most = 0f;
                bool leaving = Surgeon.LeavingParticles(d.Body, ref _leavingMask);
                for (int i = 0; i < n; i++)
                {
                    Vector3 w = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[i]));
                    if (compare && !(leaving && i < _leavingMask.Length && _leavingMask[i]))
                    {
                        float d2 = (w - reference[i]).sqrMagnitude;
                        if (d2 > need2) over++;
                        if (d2 > most) { most = d2; mostAt = i; }
                    }
                    if (snapStepEnd) d.StepEnd[i] = w;
                    if (snapLate) d.LateStart[i] = w;
                    if (snapMid) d.Mid[i] = w;
                }
                if (snapStepEnd) d.StepEndCount = n;
                if (snapLate) d.LateStartCount = n;
                if (snapMid) d.MidCount = n;
                if (stage < 0 || !compare) continue;
                most = Mathf.Sqrt(most);
                if (over > 0) { _step.Stage[stage]++; StageRow(stage, d, over, most, mostAt, toWorld); }
                if (most > _step.StageMost[stage]) { _step.StageMost[stage] = most; _step.StageWhat[stage] = d.Body.name; }
            }
        }

        bool[] _leavingMask;

        static readonly string[] StageKinds = { "in step", "late", "other", "after step" };

        /// <summary>One csv row for a stage's jump: its most moved particle and the stiffest hold on it (owner:compliance:mm
        /// from its target), so the rule that fights the physics can be named.</summary>
        void StageRow(int stage, Drawn d, int over, float most, int particle, Matrix4x4 toWorld)
        {
            if (_csv == null || particle < 0) return;
            SoftBodyState st = d.Body.State;
            Vector3 at = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(st.Positions[particle]));
            Row(StageKinds[stage], d.Body.name, over, most, most / Mathf.Max(1e-6f, Time.fixedDeltaTime), at, particle + "," + Held(st, particle, d.Body));
        }

        static string Held(SoftBodyState st, int particle, SoftBodyObject body)
        {
            if (particle < 0 || particle >= st.ParticleCount) return "none";
            string held = "none";
            float best = float.MaxValue, toMm = 1000f / Mathf.Max(1e-9f, body.WorldToSimScale);
            var att = st.Attachments.Items;
            for (int k = 0; k < st.Attachments.Count; k++)
            {
                if (att[k].Particle != particle || att[k].Compliance >= best) continue;
                best = att[k].Compliance;
                held = att[k].Owner + ":" + att[k].Compliance.ToString("0e0", System.Globalization.CultureInfo.InvariantCulture) + ":" + (att[k].Mode == AttachmentMode.Point ? (Vec3.Distance(att[k].Target, st.Positions[particle]) * toMm).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : att[k].Mode.ToString());
            }
            return held;
        }

        /// <summary>After the soft bodies' step and the strain limit (order 1002): the moves within the step itself (from the look before it, order 410).</summary>
        internal void MidStep() { if (Running()) Stage(0, d => d.Last, d => d.Count, false, false, true); }
        /// <summary>After the census and the static boundary after the step (order 1005): their moves, and the snapshot the late rules are measured from.</summary>
        internal void AfterStep() { if (Running()) { Stage(3, d => d.Mid, d => d.MidCount, true, false); _lateSinceStep = false; } }
        /// <summary>First thing in LateUpdate: the snapshot the late rules are measured from (and the moves since the last step's end, "other").</summary>
        internal void LateBegin() { if (Running()) Stage(2, d => d.StepEnd, d => d.StepEndCount, false, true); }
        /// <summary>Last thing in LateUpdate: the moves of the late rules.</summary>
        internal void LateFinish() { if (Running()) { Stage(1, d => d.LateStart, d => d.LateStartCount, false, false); _lateSinceStep = true; DrawnFrame(); } }

        /// <summary>
        /// One drawn point against the frame before: a jump when its motion changed suddenly (its velocity over this frame
        /// differs from its velocity over the frame before by more than JumpSpeed, and that difference carries it more than
        /// JumpDistance: a snap from rest, a flicker back and forth, a lurch), or when it is drawn faster than FastSpeed. A
        /// point moving on at a steady pace is not a jump (an organ pushed aside at 120 mm/s was, run j6v). The jump is
        /// measured as that sudden part (m); vel takes this frame's velocity.
        /// </summary>
        bool Judge(Vector3 w, ref Vector3 last, ref Vector3 vel, float span, out float jerk, out float speed)
        {
            Vector3 move = w - last;
            Vector3 v = move / span;
            float sudden = ((v - vel) * span).magnitude;
            float dist = move.magnitude;
            vel = v;
            speed = dist / span;
            jerk = Mathf.Max(sudden, speed > FastSpeed ? dist : 0f);
            return (sudden > JumpDistance && sudden > JumpSpeed * span) || (dist > JumpDistance && speed > FastSpeed);
        }

        /// <summary>What the picture shows: each drawn body against where it was drawn at the end of the frame before.</summary>
        void DrawnFrame()
        {
            bool jumped = false, measured = false;
            float now = Time.time;
            foreach (Drawn d in _drawn)
            {
                if (!Shown(d) || d.Body.State == null) { d.DrawnCount = -1; continue; }
                SoftBodyState st = d.Body.State;
                int n = st.ParticleCount;
                Matrix4x4 toWorld = d.Body.SimToWorld;
                Vec3[] pos = st.Positions;
                float span = now - d.DrawnAt;
                bool compare = d.DrawnCount == n && span > 0f;
                if (d.Seen.Length < n) { d.Seen = new Vector3[n + n / 4]; d.SeenVel = new Vector3[d.Seen.Length]; }
                int over = 0, mostAt = -1;
                float most = 0f, mostSpeed = 0f;
                Vector3 at = Vector3.zero;
                // The particles on their way out in the bag (the divided appendix; its stump stays) are left out, as the
                // surface probe leaves them out (the gall bladder's renderer is switched off in its closed bag instead).
                bool leaving = Surgeon.LeavingParticles(d.Body, ref _leavingMask);
                for (int i = 0; i < n; i++)
                {
                    Vector3 w = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[i]));
                    if (leaving && i < _leavingMask.Length && _leavingMask[i]) { d.Seen[i] = w; d.SeenVel[i] = Vector3.zero; continue; }
                    if (compare && Judge(w, ref d.Seen[i], ref d.SeenVel[i], span, out float jerk, out float speed))
                    {
                        over++;
                        if (jerk > most) { most = jerk; mostSpeed = speed; mostAt = i; at = w; }
                    }
                    else if (!compare) d.SeenVel[i] = Vector3.zero;
                    d.Seen[i] = w;
                }
                d.DrawnCount = n;
                d.DrawnAt = now;
                if (!compare) continue;
                measured = true;
                if (most > _step.DrawnMost) { _step.DrawnMost = most; _step.DrawnMostSpeed = mostSpeed; _step.DrawnMostWhat = d.Body.name; _step.DrawnMostAt = now; }
                if (over == 0) continue;
                jumped = true;
                _step.DrawnVertices += over;
                Row("drawn", d.Body.name, over, most, mostSpeed, at, mostAt + "," + Held(st, mostAt, d.Body));
            }
            foreach (Pushed q in _pushed)
            {
                MeshFilter f = q.Filter;
                if (f == null || f.sharedMesh == null || !f.gameObject.activeInHierarchy) { q.Count = -1; continue; }
                Renderer r = f.GetComponent<Renderer>();
                if (r == null || !r.enabled) { q.Count = -1; continue; }
                Mesh mesh = f.sharedMesh;
                if (!mesh.isReadable) continue;
                Matrix4x4 toWorld = f.transform.localToWorldMatrix;
                int version = MeshBlend.VersionOf(mesh);
                if (mesh == q.LastMesh && version == q.Version && toWorld == q.Matrix && !q.Moving && q.Count == mesh.vertexCount) { q.At = now; continue; }
                q.Version = version; q.Matrix = toWorld;
                mesh.GetVertices(_verts);
                int n = _verts.Count;
                float span = now - q.At;
                bool compare = q.Count == n && span > 0f;
                if (q.Last.Length < n) { q.Last = new Vector3[n]; q.Vel = new Vector3[n]; }
                int over = 0, mostAt = -1;
                float most = 0f, mostSpeed = 0f;
                Vector3 at = Vector3.zero;
                for (int i = 0; i < n; i++)
                {
                    Vector3 w = toWorld.MultiplyPoint3x4(_verts[i]);
                    if (compare && Judge(w, ref q.Last[i], ref q.Vel[i], span, out float jerk, out float speed))
                    {
                        over++;
                        if (jerk > most) { most = jerk; mostSpeed = speed; mostAt = i; at = w; }
                    }
                    else if (!compare) q.Vel[i] = Vector3.zero;
                    q.Last[i] = w;
                }
                bool moving = false;
                if (compare) for (int i = 0; i < n && !moving; i++) moving = q.Vel[i].sqrMagnitude > 1e-12f;
                q.Moving = moving || !compare;
                string from = q.LastMesh != null && q.LastMesh != mesh ? q.LastMesh.name : null;
                q.LastMesh = mesh;
                q.Count = n;
                q.At = now;
                if (!compare) continue;
                measured = true;
                string name = f.name + " (pushed aside)";
                if (most > _step.DrawnMost) { _step.DrawnMost = most; _step.DrawnMostSpeed = mostSpeed; _step.DrawnMostWhat = name; _step.DrawnMostAt = now; }
                if (over == 0) continue;
                jumped = true;
                _step.DrawnVertices += over;
                // The mesh drawn names who wrote it (the push's copy, a blend's, the organ as built).
                Row("drawn", name, over, most, mostSpeed, at, mostAt + ",\"vertex of " + mesh.name.Replace("\"", "'") + (from != null ? ", drawn before as " + from.Replace("\"", "'") : "") + "\"");
            }
            // option C: the tissues the world holds alone (WorldTissue), by their surface points as read back
            foreach (WorldTissue t in WorldTissue.All)
            {
                if (t == null || !t.Ready || !t.isActiveAndEnabled) continue;
                if (!_world.TryGetValue(t, out WorldDrawn wd)) _world[t] = wd = new WorldDrawn();
                int n = t.PointCount;
                // The points stand still between readbacks and then move at once: a frame with no new readback shows what
                // the frame before showed, so it is not judged. A fixed time base: a tissue is judged only once at least
                // WorldMinSteps world steps of data have passed since the last judged readback (ReadStep), over the actual
                // span between the two; readbacks that arrive sooner are skipped for judging (the points are still drawn).
                if (wd.Count == n && t.ReadSerial == wd.Serial) continue;
                wd.Serial = t.ReadSerial;
                int steps = t.ReadStep - wd.Step;
                // steps < 0: the world was rebuilt (its step count restarted): re-baseline, nothing to compare
                if (wd.Count == n && steps >= 0 && steps < WorldMinSteps) { _worldSkipped++; continue; }
                float span = steps * Time.fixedDeltaTime;
                bool compare = wd.Count == n && steps > 0;
                // a span longer than WorldMaxSteps is a gap: it only sets the velocity (the floor would grow with the span)
                bool gap = compare && steps > WorldMaxSteps;
                if (wd.Seen.Length < n) { wd.Seen = new Vector3[n]; wd.SeenVel = new Vector3[n]; }
                // the first judged span only sets the velocity (a tissue that starts to move has no velocity to change from)
                bool judge = compare && !gap && wd.Judged > 0;
                int over = 0, mostAt = -1;
                float most = 0f, mostSpeed = 0f;
                Vector3 at = Vector3.zero;
                for (int i = 0; i < n; i++)
                {
                    Vector3 w = t.PointNow(i);
                    // Points the world has taken out of play (cut away, in the bag) go where their carriers go: not drawn tissue.
                    if (t.IsGone(i)) { wd.SeenVel[i] = Vector3.zero; wd.Seen[i] = w; continue; }
                    if (compare && JudgeWorld(w, ref wd.Seen[i], ref wd.SeenVel[i], span, judge, out float jerk, out float speed))
                    {
                        over++;
                        if (jerk > most) { most = jerk; mostSpeed = speed; mostAt = i; at = w; }
                    }
                    else if (!compare) wd.SeenVel[i] = Vector3.zero;
                    wd.Seen[i] = w;
                }
                wd.Count = n; wd.At = now; wd.Step = t.ReadStep;
                if (compare) { wd.Judged++; if (judge) _spanSteps.Add(steps); else if (gap) _worldGaps++; }
                else wd.Judged = 0;
                if (!compare) continue;
                measured = true;
                string name = t.name + " (world)";
                if (most > _step.DrawnMost) { _step.DrawnMost = most; _step.DrawnMostSpeed = mostSpeed; _step.DrawnMostWhat = name; _step.DrawnMostAt = now; }
                if (!_worldStep.TryGetValue(name, out WStat ws)) _worldStep[name] = ws = new WStat();
                ws.Spans++;
                if (over == 0) continue;
                jumped = true;
                _step.DrawnVertices += over;
                ws.N++;
                if (most > ws.Worst) { ws.Worst = most; ws.Speed = mostSpeed; ws.Point = mostAt; ws.Share = LineShare(t, mostAt); }
                Row("drawn", name, over, most, mostSpeed, at, mostAt + ",world point");
            }
            if (measured) _step.DrawnFrames++;
            if (jumped) _step.DrawnJumps++;
        }

        sealed class WorldDrawn { public Vector3[] Seen = new Vector3[0], SeenVel = new Vector3[0]; public int Count = -1, Serial = -1, Step, Judged; public float At; }

        // Fixed time base and thresholds for the world tissues (physical units, independent of the first span): judged once
        // at least WorldMinSteps world steps of data lie between two readbacks; a point jumps when its velocity changes by
        // more than WorldJumpSpeed between two consecutive judged spans AND it moved more than WorldJumpDistance in the
        // later one (the old rule at a 100 ms span: 100 mm/s x 0.1 s = 10 mm), or it is drawn faster than FastSpeed and moved
        // more than JumpDistance.
        const int WorldMinSteps = 5, WorldMaxSteps = 10;
        float WorldJumpSpeed => JumpSpeed;
        float WorldJumpDistance => JumpSpeed * 0.1f;
        readonly List<int> _spanSteps = new List<int>();
        int _worldSkipped, _worldGaps;
        sealed class WStat { public int N, Spans, Point = -1; public float Worst, Speed, Share = -1f; }
        readonly Dictionary<string, WStat> _worldStep = new Dictionary<string, WStat>();

        bool JudgeWorld(Vector3 w, ref Vector3 last, ref Vector3 vel, float span, bool judge, out float jerk, out float speed)
        {
            Vector3 move = w - last;
            Vector3 v = move / span;
            float dv = (v - vel).magnitude;
            float dist = move.magnitude;
            vel = v;
            speed = dist / span;
            jerk = 0f;
            if (!judge) return false;
            float sudden = dv * span;
            jerk = Mathf.Max(sudden, speed > FastSpeed ? dist : 0f);
            return (dv > WorldJumpSpeed && dist > WorldJumpDistance) || (dist > JumpDistance && speed > FastSpeed);
        }

        /// <summary>Where along the tissue's centre line (0 to 1, by the nearest line point's length) a point's rest place lies; -1 when it has no line.</summary>
        static float LineShare(WorldTissue t, int point)
        {
            Vector3[] line = t.Line;
            if (line == null || line.Length < 2 || point < 0) return -1f;
            Vector3 r = t.RestPoint(point);
            int best = 0; float bd = float.MaxValue;
            for (int k = 0; k < line.Length; k++) { float d = (line[k] - r).sqrMagnitude; if (d < bd) { bd = d; best = k; } }
            float total = 0f, upTo = 0f;
            for (int k = 1; k < line.Length; k++) { float l = Vector3.Distance(line[k], line[k - 1]); total += l; if (k <= best) upTo += l; }
            return total > 1e-9f ? upTo / total : -1f;
        }
        readonly Dictionary<WorldTissue, WorldDrawn> _world = new Dictionary<WorldTissue, WorldDrawn>();

        bool _lateSinceStep;

        /// <summary>Moves from the end of the step before to now with no late rules between: scripts and the like ("other").</summary>
        void StageFromStepEnd(Drawn d, int n, Matrix4x4 toWorld)
        {
            float dt = Time.fixedDeltaTime;
            float need2 = Mathf.Max(JumpDistance * JumpDistance, JumpSpeed * dt * JumpSpeed * dt);
            Vec3[] pos = d.Body.State.Positions;
            int over = 0, mostAt = -1;
            float most = 0f;
            for (int i = 0; i < n; i++)
            {
                float d2 = (toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[i])) - d.StepEnd[i]).sqrMagnitude;
                if (d2 > need2) over++;
                if (d2 > most) { most = d2; mostAt = i; }
            }
            most = Mathf.Sqrt(most);
            if (over > 0) { _step.Stage[2]++; StageRow(2, d, over, most, mostAt, toWorld); }
            if (most > _step.StageMost[2]) { _step.StageMost[2] = most; _step.StageWhat[2] = d.Body.name; }
        }

        void Find()
        {
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                bool have = false;
                foreach (Drawn d in _drawn) if (d.Body == b) { have = true; break; }
                if (have) continue;
                MeshFilter f = b.GetComponent<MeshFilter>();
                Renderer r = b.GetComponent<Renderer>();
                if (f == null || r == null) continue;
                _drawn.Add(new Drawn { Body = b, Filter = f, Renderer = r });
            }
            foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsSortMode.None))
            {
                if (!g.isActiveAndEnabled) continue;
                AddPushed(g.Lining);
                foreach (MeshFilter f in g.Organs) AddPushed(f);
            }
        }

        void AddPushed(MeshFilter f)
        {
            if (f == null) return;
            foreach (Pushed q in _pushed) if (q.Filter == f) return;
            _pushed.Add(new Pushed { Filter = f });
        }

        void Row(string kind, string body, int vertices, float most, float speed, Vector3 at, string extra = ",")
        {
            if (_csv == null) return;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            _csv.WriteLine(string.Join(",", Time.time.ToString("0.000", ci), _phase.ToString(ci), kind, "\"" + body + "\"", vertices.ToString(ci),
                (most * 1000f).ToString("0.0", ci), (speed * 1000f).ToString("0", ci), at.x.ToString("0.0000", ci), at.y.ToString("0.0000", ci), at.z.ToString("0.0000", ci), extra, NearestTool(at)));
        }

        LapInstrument[] _tools;
        float _toolsAt = -1f;

        /// <summary>The instrument whose shaft (tip to port) passes nearest the point, and how near (mm), quoted: a jump next to a tool is the tool's.</summary>
        string NearestTool(Vector3 at)
        {
            if (_tools == null || Time.time - _toolsAt > 5f) { _tools = FindObjectsByType<LapInstrument>(FindObjectsSortMode.None); _toolsAt = Time.time; }
            string best = "none";
            float bestD = float.MaxValue;
            foreach (LapInstrument t in _tools)
            {
                if (t == null || t.Tip == null || !t.isActiveAndEnabled) continue;
                Vector3 a = t.Tip.position, b = t.Port != null ? t.Port.transform.position : a, ab = b - a;
                float u = ab.sqrMagnitude > 1e-12f ? Mathf.Clamp01(Vector3.Dot(at - a, ab) / ab.sqrMagnitude) : 0f;
                float d = Vector3.Distance(at, a + ab * u);
                if (d < bestD) { bestD = d; best = t.name; }
            }
            return bestD < float.MaxValue ? "\"" + best + ":" + (bestD * 1000f).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "\"" : "none";
        }

        void Flush()
        {
            if (_phase < 0) return;
            Debug.Log("[Surgeo] Jump probe step " + _phase + " '" + _phaseName + "': " + _step.Line() + ".");
            if (_worldStep.Count > 0)
            {
                var wb = new StringBuilder();
                foreach (var kv in _worldStep)
                {
                    WStat ws = kv.Value;
                    wb.Append(wb.Length > 0 ? "; " : "").Append(kv.Key).Append(": ").Append(ws.N).Append(" jumps in ").Append(ws.Spans).Append(" judged spans");
                    if (ws.N > 0) wb.Append(", worst ").Append((ws.Worst * 1000f).ToString("0.0")).Append(" mm at ").Append((ws.Speed * 1000f).ToString("0")).Append(" mm/s (point ").Append(ws.Point).Append(ws.Share >= 0f ? ", " + (ws.Share * 100f).ToString("0") + "% along its line" : ", no line").Append(")");
                }
                Debug.Log("[Surgeo] Jump probe world step " + _phase + " '" + _phaseName + "': " + wb + ".");
                _worldStep.Clear();
            }
            _total.Add(_step);
            _step = new Tally();
            _csv?.Flush();
        }

        void Finish()
        {
            if (_done) return;
            _done = true;
            Flush();
            Debug.Log("[Surgeo] Jump probe total: " + _total.Line() + ".");
            if (_spanSteps.Count > 0)
            {
                var sorted = new List<int>(_spanSteps); sorted.Sort();
                int med = sorted[sorted.Count / 2];
                float dtms = Time.fixedDeltaTime * 1000f;
                Debug.Log("[Surgeo] Jump probe world spans: jump_span_ms_median " + (med * dtms).ToString("0") + " (judged spans " + sorted.Count + ": min " + sorted[0] + " steps = " + (sorted[0] * dtms).ToString("0") + " ms, median " + med + " steps, max " + sorted[sorted.Count - 1] + " steps = " + (sorted[sorted.Count - 1] * dtms).ToString("0") + " ms); readbacks skipped as under " + WorldMinSteps + " steps from the last judged " + _worldSkipped + "; gaps (spans over " + WorldMaxSteps + " steps, velocity set only, not judged) " + _worldGaps + ".");
                if (med * dtms > 200f) Debug.LogWarning("[Surgeo] Jump probe: the median judged span is " + (med * dtms).ToString("0") + " ms (over 200 ms): the readback is too slow for the jump count to mean much.");
            }
            if (_csv != null) { _csv.Flush(); _csv.Dispose(); _csv = null; }
        }

        void OnDestroy() => Finish();
        void OnApplicationQuit() => Finish();
    }

    /// <summary>The jump probe's look after the soft bodies' step and the strain limit.</summary>
    [DefaultExecutionOrder(1002)]
    public sealed class LapJumpProbeMidStep : MonoBehaviour
    {
        public LapJumpProbe Probe;
        void FixedUpdate() { if (!SoftBodyManager.Overlap) OnSoftBodyStep(); }
        void OnEnable() { if (SoftBodyManager.Overlap) SoftBodyManager.AddAfterStep(1002, OnSoftBodyStep); }
        void OnDisable() => SoftBodyManager.RemoveAfterStep(OnSoftBodyStep);
        /// <summary>After the soft bodies' step: in FixedUpdate, or after the overlapped step's finish (SoftBodyManager.Overlap).</summary>
        void OnSoftBodyStep()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            { if (Probe != null) Probe.MidStep();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapJumpProbe FixedUpdate", fcStart); }
        }
    }

    /// <summary>The jump probe's look after the soft bodies' step, the strain limit, the census and the static boundary after the step.</summary>
    [DefaultExecutionOrder(1006)]
    public sealed class LapJumpProbeAfterStep : MonoBehaviour
    {
        public LapJumpProbe Probe;
        void FixedUpdate() { if (!SoftBodyManager.Overlap) OnSoftBodyStep(); }
        void OnEnable() { if (SoftBodyManager.Overlap) SoftBodyManager.AddAfterStep(1006, OnSoftBodyStep); }
        void OnDisable() => SoftBodyManager.RemoveAfterStep(OnSoftBodyStep);
        /// <summary>After the soft bodies' step: in FixedUpdate, or after the overlapped step's finish (SoftBodyManager.Overlap).</summary>
        void OnSoftBodyStep()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            { if (Probe != null) Probe.AfterStep();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapJumpProbe FixedUpdate", fcStart); }
        }
    }

    /// <summary>The jump probe's look before the late rules.</summary>
    [DefaultExecutionOrder(-1000)]
    public sealed class LapJumpProbeLateBegin : MonoBehaviour
    {
        public LapJumpProbe Probe;
        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            { if (Probe != null) Probe.LateBegin();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapJumpProbe LateUpdate", fcStart); }
        }
    }

    /// <summary>The jump probe's look after the late rules (the late strain limit runs at 1001).</summary>
    [DefaultExecutionOrder(1010)]
    public sealed class LapJumpProbeLateEnd : MonoBehaviour
    {
        public LapJumpProbe Probe;
        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            { if (Probe != null) Probe.LateFinish();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapJumpProbe LateUpdate", fcStart); }
        }
    }
}

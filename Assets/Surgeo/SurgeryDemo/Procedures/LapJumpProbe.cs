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
    ///   * a jump: at the start of every physics step (before the soft bodies step) each drawn soft body's particles are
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

        sealed class Tally
        {
            public int Frames, JumpFrames, JumpVertices, Pops;
            public float Most, MostSpeed, MostAt = -1f;
            public string MostWhat = "", Popped = "";

            public void Add(Tally t)
            {
                Frames += t.Frames; JumpFrames += t.JumpFrames; JumpVertices += t.JumpVertices; Pops += t.Pops;
                if (t.Most > Most) { Most = t.Most; MostSpeed = t.MostSpeed; MostWhat = t.MostWhat; MostAt = t.MostAt; }
                if (t.Popped.Length > 0) Popped += (Popped.Length > 0 ? "; " : "") + t.Popped;
            }

            public string Line() =>
                Frames + " steps: drawn surface jumps " + JumpFrames + " (steps with a particle more than the limit in one step; " + JumpVertices + " particles; most " +
                (Most * 1000f).ToString("0.0") + " mm in a step at " + (MostSpeed * 1000f).ToString("0") + " mm/s" + (MostWhat.Length > 0 ? ", " + MostWhat : "") +
                (MostAt >= 0f ? " at " + MostAt.ToString("0.0") + " s" : "") + "); shown or hidden in view " + Pops + (Popped.Length > 0 ? " (" + Popped + ")" : "");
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
        }

        readonly List<Drawn> _drawn = new List<Drawn>();
        readonly Plane[] _planes = new Plane[6];
        Tally _step = new Tally(), _total = new Tally();
        int _phase = -1;
        string _phaseName = "";
        bool _done;
        float _nextFind;
        StreamWriter _csv;

        void Start()
        {
            JumpDistance = Arg("-surgeo-lap-jump-mm", JumpDistance * 1000f) / 1000f;
            JumpSpeed = Arg("-surgeo-lap-jump-mms", JumpSpeed * 1000f) / 1000f;
            try
            {
                if (!string.IsNullOrEmpty(OutputFolder))
                {
                    Directory.CreateDirectory(OutputFolder);
                    _csv = new StreamWriter(Path.Combine(OutputFolder, "lap_jump_check.csv"), false, new UTF8Encoding(false));
                    _csv.WriteLine("time,step,kind,body,vertices,most_mm,speed_mms,x,y,z");
                }
            }
            catch (System.Exception e) { Debug.LogWarning("[Surgeo] Jump probe: no csv (" + e.Message + ")."); }
            Debug.Log("[Surgeo] Jump probe on: a drawn particle jumps when it moves more than " + (JumpDistance * 1000f).ToString("0.0") + " mm in a physics step faster than " + (JumpSpeed * 1000f).ToString("0") + " mm/s.");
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

        void LateUpdate()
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
        }

        void Row(string kind, string body, int vertices, float most, float speed, Vector3 at)
        {
            if (_csv == null) return;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            _csv.WriteLine(string.Join(",", Time.time.ToString("0.000", ci), _phase.ToString(ci), kind, "\"" + body + "\"", vertices.ToString(ci),
                (most * 1000f).ToString("0.0", ci), (speed * 1000f).ToString("0", ci), at.x.ToString("0.0000", ci), at.y.ToString("0.0000", ci), at.z.ToString("0.0000", ci)));
        }

        void Flush()
        {
            if (_phase < 0) return;
            Debug.Log("[Surgeo] Jump probe step " + _phase + " '" + _phaseName + "': " + _step.Line() + ".");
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
            if (_csv != null) { _csv.Flush(); _csv.Dispose(); _csv = null; }
        }

        void OnDestroy() => Finish();
        void OnApplicationQuit() => Finish();
    }
}

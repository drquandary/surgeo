using System.Collections;
using System.Collections.Generic;
using System.IO;
using Surgeo.Core.Deformable;
using UnityEngine;
// UnityEngine also declares a SimulationMode; the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Command line automation for builds, used to check a desktop build without anyone at the keyboard:
    ///   -surgeo-screenshot path.png   save a screenshot after the delay
    ///   -surgeo-shot-delay seconds    wait before the screenshot (default 4, lets the bodies settle and probes render)
    ///   -surgeo-quit                  quit after the screenshot
    ///   -surgeo-demo-incision         after 1.5 s, cut an 8 cm incision along the body through the middle of the drape
    ///                                 opening (a scripted scalpel, 16 blade steps) and hold the edges 1.2 cm apart
    ///                                 like two retractors, to show the cut surface and what lies under it
    ///   -surgeo-demo-surgery          after 2 s, play the scene's scripted procedure (an ISurgeoScriptedRun, the full
    ///                                 body appendectomy) to the end; the final screenshot follows it
    ///   -surgeo-step-shots folder     with -surgeo-demo-surgery: a screenshot at every step of the procedure
    ///   -surgeo-record folder         with -surgeo-demo-surgery: every frame of the procedure as a JPG (frame_00000.jpg
    ///                                 ...) for a video. The frame rate is fixed (Time.captureFramerate), so the video
    ///                                 plays at real speed however long a frame takes to save. The main camera renders
    ///                                 each frame again at the record size (no panels or HUD). frames.txt lists the step
    ///                                 the procedure was in at every frame.
    ///   -surgeo-record-meta 1         with -surgeo-record: frames_meta.tsv beside frames.txt (each frame's game time, the world's step, the
    ///                                 camera's place and facing, the instruments' tips) and a "REC frame" line in the log each second of
    ///                                 video, so a moment seen in the video maps to its step and log lines (Tools/Regress/flag.py)
    ///   -surgeo-record-fps n          frames per second of the recording (default 30)
    ///   -surgeo-record-every k        with -surgeo-fixed-fps N: the game keeps the fixed 1/N s a frame (the run plays exactly as without recording) and every
    ///                                 k-th frame is saved, so the video is N/k frames a second (30 and 3: 10 fps). Without it the record fps sets the game's frame time.
    ///   -surgeo-record-size WxH       size of the recorded frames (default 1280x720, independent of the window)
    ///   -surgeo-record-screen         record the frame the window shows (the back buffer at the end of the frame, at
    ///                                 the window's size; -surgeo-record-size is ignored) instead of rendering the camera
    ///                                 again: anything that works inside the game's own rendering is in it (for example
    ///                                 a DLSS 5 pass that runs inside the game's DLSS call), also when the window is hidden
    ///   -surgeo-dump-meshes folder    with -surgeo-screenshot: just before it, write the drawn mesh of every
    ///                                 layered tissue (positions, normals, UV2, UV3, submesh triangles) as text
    ///   -surgeo-normal-scale x        set the normal map strength (_NormalScale) of every material, for checks
    ///   -surgeo-zero-rest-normals     with -surgeo-screenshot: set the layered tissue rest normals (UV3) to zero, a check
    ///   -surgeo-hide a,b              hide the renderers whose object name contains one of these texts (case is
    ///                                 ignored), to find which object draws what in a picture
    /// Nothing happens without these arguments.
    /// </summary>
    public sealed class SurgeoPlayerAutomation : MonoBehaviour
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            if (SurgeoCommandLine.RawValue("-surgeo-screenshot") == null && !SurgeoCommandLine.Has("-surgeo-quit") && !SurgeoCommandLine.Has("-surgeo-demo-incision") && !SurgeoCommandLine.Has("-surgeo-demo-surgery") && SurgeoCommandLine.RawValue("-surgeo-hide") == null && SurgeoCommandLine.RawValue("-surgeo-normal-scale") == null) return;
            var go = new GameObject("Surgeo Player Automation") { hideFlags = HideFlags.HideInHierarchy };
            DontDestroyOnLoad(go);
            go.AddComponent<SurgeoPlayerAutomation>();
        }

        /// <summary>Exit code of a player that quit because its run could not go on (w23: nothing else ended it, and the runner waited 90 minutes).</summary>
        public const int FailFastExitCode = 3;

        /// <summary>True when the player runs without anyone at the keyboard (-surgeo-demo-surgery or -surgeo-quit); never in the editor.</summary>
        public static bool Automated => !Application.isEditor && (SurgeoCommandLine.Has("-surgeo-demo-surgery") || SurgeoCommandLine.Has("-surgeo-quit"));

        /// <summary>Logs the line as an error and, in an automated player only, quits with <see cref="FailFastExitCode"/>.
        /// The regress runner also watches the log for these lines, so a hung quit is killed too. In the editor it only logs.</summary>
        public static void FailFast(string line)
        {
            Debug.LogError(line);
            if (Automated) Application.Quit(FailFastExitCode);
        }

        // -surgeo-world-readback-wait 1 (the test mode) in a demo surgery: game time is a fixed 1/N s a frame from this
        // object's first frame (N: -surgeo-fixed-fps, 30 without), not only from the surgery's start, and the surgery starts
        // at a fixed world step (TestModeLeadIn). Before, the frames ahead of the surgery ran at the real frame rate and the
        // surgery began 2 s of that game time later, so the world had taken a load-dependent number of fixed steps by the
        // first action: run B (12-02) ended action 1 at world step 387, 383 and 382, and the runs parted from there.
        const int LeadInSteps = 60, LeadInFrameCap = 1800;
        static bool TestModeLead => DissectWorld.ReadbackWait && SurgeoCommandLine.Has("-surgeo-demo-surgery");

        void Awake()
        {
            if (TestModeLead) Time.captureFramerate = int.TryParse(SurgeoCommandLine.RawValue("-surgeo-fixed-fps"), out int f) && f >= 1 ? f : 30;
        }

        /// <summary>The test mode's lead-in: waits until the world is built and has taken LeadInSteps steps. With no world built
        /// in LeadInFrameCap frames it waits 2 s of game time, as without the test mode.</summary>
        IEnumerator TestModeLeadIn()
        {
            int frames = 0;
            while ((DissectWorld.Instance == null || !DissectWorld.Instance.Built || DissectWorld.Instance.ProbeSteps < LeadInSteps) && frames < LeadInFrameCap)
            {
                frames++;
                yield return null;
            }
            DissectWorld w = DissectWorld.Instance;
            if (w == null || !w.Built)
            {
                Debug.Log("[Surgeo] test mode lead-in: no world built in " + frames + " frames; the surgery starts 2 s of game time later, as without the test mode.");
                yield return new WaitForSeconds(2f);
                yield break;
            }
            Debug.Log("[Surgeo] test mode lead-in: the surgery starts at world step " + w.ProbeSteps + " (" + LeadInSteps + " wanted), " + frames +
                      " frames after the lead-in began, at " + Time.captureFramerate + " frames a game second.");
        }

        IEnumerator Start()
        {
            float delay = 4f;
            string d = SurgeoCommandLine.Value("-surgeo-shot-delay");
            if (d != null) float.TryParse(d, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out delay);
            float start = Time.realtimeSinceStartup;
            string ns = SurgeoCommandLine.RawValue("-surgeo-normal-scale");
            if (!string.IsNullOrEmpty(ns) && float.TryParse(ns, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float scale))
            {
                yield return null;
                int count = 0;
                var seen = new HashSet<Material>();
                foreach (Renderer r in FindObjectsByType<Renderer>(FindObjectsSortMode.None))
                    foreach (Material m in r.sharedMaterials)
                        if (m != null && seen.Add(m) && m.HasProperty("_NormalScale")) { m.SetFloat("_NormalScale", scale); count++; }
                Debug.Log("Surgeo: normal map strength " + scale + " on " + count + " materials.");
            }
            string hide = SurgeoCommandLine.RawValue("-surgeo-hide");
            if (!string.IsNullOrEmpty(hide))
            {
                yield return null; // after the bodies built their renderers
                HideRenderers(hide.Split(','));
            }
            if (SurgeoCommandLine.Has("-surgeo-demo-incision"))
            {
                yield return new WaitForSeconds(1.5f);
                yield return DemoIncision();
                yield return new WaitForSeconds(1.5f);
            }
            if (SurgeoCommandLine.Has("-surgeo-demo-surgery"))
            {
                if (TestModeLead) yield return TestModeLeadIn();
                else yield return new WaitForSeconds(2f);
                yield return DemoSurgery();
                start = Time.realtimeSinceStartup;
            }
            float left = delay - (Time.realtimeSinceStartup - start);
            if (left > 0f) yield return new WaitForSecondsRealtime(left);
            if (SurgeoCommandLine.RawValue("-surgeo-screenshot") == null && !SurgeoCommandLine.Has("-surgeo-quit")) yield break;
            if (SurgeoCommandLine.Has("-surgeo-zero-rest-normals"))
                foreach (LayeredTissueRenderer r in FindObjectsByType<LayeredTissueRenderer>(FindObjectsSortMode.None))
                {
                    // Check: without a rest normal the tissue shader maps the texture on the current surface.
                    Mesh m = r.Mesh;
                    if (m == null) continue;
                    var zero = new Vector3[m.vertexCount];
                    m.SetUVs(3, zero);
                    m.SetUVs(SoftBodyRenderer.RestZUVChannel, new Vector2[zero.Length]); // the rest normal's z is in UV1
                    Debug.Log("Surgeo: rest normals of '" + r.name + "' set to zero (" + zero.Length + " vertices).");
                }
            string dump = SurgeoCommandLine.RawValue("-surgeo-dump-meshes");
            if (!string.IsNullOrEmpty(dump)) DumpLayeredMeshes(dump);
            string path = SurgeoCommandLine.RawValue("-surgeo-screenshot");
            if (!string.IsNullOrEmpty(path))
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                yield return new WaitForEndOfFrame();
                ScreenCapture.CaptureScreenshot(path);
                Debug.Log("Surgeo: screenshot requested: " + path + " (" + Screen.width + "x" + Screen.height + ")");
                // CaptureScreenshot writes at the end of the frame; give it a few frames.
                for (int i = 0; i < 10; i++) yield return null;
            }
            if (SurgeoCommandLine.Has("-surgeo-quit")) Application.Quit();
        }

        const int DemoOwner = 4242;

        bool _recording, _recordDone;
        float _recordFps = 30f;
        long _turnLast;
        int _turnLogs;
        double _turnOver = -1.0;

        /// <summary>-surgeo-record-meta 1: one line of frames_meta.tsv for recorded frame f (game time, the world's step, the camera, the active
        /// instruments' tips), and a "REC frame" marker in the log once a second of video, so flag.py can cut the log at a moment of the video.</summary>
        static void RecordMeta(System.Text.StringBuilder meta, int f, Camera cam, int perSecond)
        {
            var ic = System.Globalization.CultureInfo.InvariantCulture;
            int ws = DissectWorld.Instance != null ? DissectWorld.Instance.ProbeSteps : -1;
            Vector3 p = cam.transform.position, d = cam.transform.forward;
            meta.Append(f).Append('\t').Append(Time.time.ToString("0.000", ic)).Append('\t').Append(ws);
            meta.Append('\t').Append(p.x.ToString("0.0000", ic)).Append('\t').Append(p.y.ToString("0.0000", ic)).Append('\t').Append(p.z.ToString("0.0000", ic));
            meta.Append('\t').Append(d.x.ToString("0.000", ic)).Append('\t').Append(d.y.ToString("0.000", ic)).Append('\t').Append(d.z.ToString("0.000", ic)).Append('\t');
            bool first = true;
            foreach (LapInstrument li in LapInstrument.All)
            {
                if (li == null || !li.isActiveAndEnabled || li.Tip == null) continue;
                Vector3 t = li.Tip.position;
                if (!first) meta.Append('|');
                meta.Append(li.name).Append('@').Append(t.x.ToString("0.0000", ic)).Append(',').Append(t.y.ToString("0.0000", ic)).Append(',').Append(t.z.ToString("0.0000", ic));
                first = false;
            }
            meta.Append('\n');
            if (f % perSecond == 0) Debug.Log("[Surgeo] REC frame " + f + " game_s " + Time.time.ToString("0.00", ic) + " world_step " + ws);
        }

        /// <summary>
        /// Saves every frame as a JPG while the scripted run plays (see -surgeo-record). Time.captureFramerate makes each
        /// frame advance the game by exactly 1 / fps, so saving does not slow the video down.
        /// </summary>
        IEnumerator Record(string folder, ISurgeoScriptedRun run)
        {
            _recordDone = false;
            Camera cam = Camera.main;
            if (cam == null)
            {
                foreach (Camera c in FindObjectsByType<Camera>(FindObjectsSortMode.None))
                    if (c.isActiveAndEnabled && (cam == null || c.depth > cam.depth)) cam = c;
            }
            if (cam == null) { Debug.LogWarning("Surgeo: record: no camera."); _recordDone = true; yield break; }
            int width = 1280, height = 720;
            string size = SurgeoCommandLine.Value("-surgeo-record-size");
            if (!string.IsNullOrEmpty(size))
            {
                string[] parts = size.ToLowerInvariant().Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h) && w >= 64 && h >= 64) { width = w; height = h; }
            }
            string fpsArg = SurgeoCommandLine.Value("-surgeo-record-fps");
            if (fpsArg != null && float.TryParse(fpsArg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float fps) && fps >= 1f) _recordFps = fps;
            Directory.CreateDirectory(folder);
            var rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { antiAliasing = 4 };
            rt.Create();
            var tex = new Texture2D(width, height, TextureFormat.RGB24, false);
            var steps = new System.Text.StringBuilder("frame\tstep\n");
            bool recMeta = SurgeoCommandLine.RawValue("-surgeo-record-meta") == "1";
            var meta = recMeta ? new System.Text.StringBuilder("frame\tgame_s\tworld_step\tcam_x\tcam_y\tcam_z\tfwd_x\tfwd_y\tfwd_z\ttips\n") : null;
            int oldCapture = Time.captureFramerate;
            // -surgeo-record-every k: the game's frame time stays the -surgeo-fixed-fps one; only every k-th frame is saved
            int every = int.TryParse(SurgeoCommandLine.RawValue("-surgeo-record-every"), out int ev) && ev >= 1 ? ev : 1;
            int simFps = int.TryParse(SurgeoCommandLine.RawValue("-surgeo-fixed-fps"), out int sf) && sf >= 1 ? sf : 30;
            if (every > 1) { _recordFps = simFps / (float)every; Time.captureFramerate = simFps; }
            else Time.captureFramerate = Mathf.RoundToInt(_recordFps);
            int simFrame = -1;
            _recording = true;
            int frame = 0;
            float started = Time.realtimeSinceStartup;
            Debug.Log("Surgeo: recording " + width + "x" + height + " at " + Time.captureFramerate + " fps to " + folder);
            bool screen = SurgeoCommandLine.Has("-surgeo-record-screen");
            if (screen) Debug.Log("Surgeo: recording the frames the window shows (back buffer, " + Screen.width + "x" + Screen.height + ").");
            while (_recording)
            {
                yield return new WaitForEndOfFrame();
                simFrame++;
                if (every > 1 && simFrame % every != 0) continue;
                RenderTexture oldActive = RenderTexture.active;
                if (screen)
                {
                    Texture2D shot = ScreenCapture.CaptureScreenshotAsTexture();
                    File.WriteAllBytes(Path.Combine(folder, "frame_" + frame.ToString("00000") + ".jpg"), shot.EncodeToJPG(92));
                    Destroy(shot);
                    string st = run.StatusLine ?? "";
                    int sc = st.IndexOf(';');
                    steps.Append(frame).Append('\t').Append(st.StartsWith("step ") && sc > 5 ? st.Substring(5, sc - 5) : st).Append('\n');
                    if (meta != null) RecordMeta(meta, frame, cam, Mathf.Max(1, Mathf.RoundToInt(_recordFps)));
                    frame++;
                    continue;
                }
                RenderTexture oldTarget = cam.targetTexture;
                cam.targetTexture = rt;
                cam.Render();
                cam.targetTexture = oldTarget;
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                tex.Apply(false);
                RenderTexture.active = oldActive;
                File.WriteAllBytes(Path.Combine(folder, "frame_" + frame.ToString("00000") + ".jpg"), tex.EncodeToJPG(92));
                string status = run.StatusLine ?? "";
                int semi = status.IndexOf(';');
                steps.Append(frame).Append('\t').Append(status.StartsWith("step ") && semi > 5 ? status.Substring(5, semi - 5) : status).Append('\n');
                if (meta != null) RecordMeta(meta, frame, cam, Mathf.Max(1, Mathf.RoundToInt(_recordFps)));
                frame++;
            }
            Time.captureFramerate = oldCapture;
            File.WriteAllText(Path.Combine(folder, "frames.txt"), steps.ToString());
            if (meta != null) File.WriteAllText(Path.Combine(folder, "frames_meta.tsv"), meta.ToString());
            rt.Release();
            Destroy(rt);
            Destroy(tex);
            Debug.Log("Surgeo: recorded " + frame + " frames (" + (frame / _recordFps).ToString("0.0") + " s of video) in " + (Time.realtimeSinceStartup - started).ToString("0.0") + " s to " + folder);
            _recordDone = true;
        }

        /// <summary>Writes the drawn mesh of every layered tissue as text: v x y z nx ny nz u2x u2y u2z u3x u3y u3z, then s submesh a b c.</summary>
        static void DumpLayeredMeshes(string folder)
        {
            Directory.CreateDirectory(folder);
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            foreach (LayeredTissueRenderer r in FindObjectsByType<LayeredTissueRenderer>(FindObjectsSortMode.None))
            {
                Mesh m = r.Mesh;
                if (m == null) continue;
                var v = new List<Vector3>(); var n = new List<Vector3>(); var u2 = new List<Vector3>(); var u3 = new List<Vector3>(); var u1 = new List<Vector2>();
                m.GetVertices(v); m.GetNormals(n); m.GetUVs(2, u2); m.GetUVs(3, u3); m.GetUVs(1, u1);
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < v.Count; i++)
                {
                    Vector3 a = v[i], b = i < n.Count ? n[i] : Vector3.zero, c = i < u2.Count ? u2[i] : Vector3.zero, d = i < u3.Count ? u3[i] : Vector3.zero;
                    Vector2 e = i < u1.Count ? u1[i] : new Vector2(float.NaN, float.NaN);
                    sb.AppendFormat(ci, "v {0} {1} {2} {3} {4} {5} {6} {7} {8} {9} {10} {11} {12} {13}\n", a.x, a.y, a.z, b.x, b.y, b.z, c.x, c.y, c.z, d.x, d.y, d.z, e.x, e.y);
                }
                for (int sm = 0; sm < m.subMeshCount; sm++)
                {
                    int[] t = m.GetTriangles(sm);
                    for (int k = 0; k + 2 < t.Length; k += 3) sb.Append("s ").Append(sm).Append(' ').Append(t[k]).Append(' ').Append(t[k + 1]).Append(' ').Append(t[k + 2]).Append('\n');
                }
                string file = Path.Combine(folder, r.gameObject.name.Replace(' ', '_').Replace('(', '_').Replace(')', '_') + ".txt");
                File.WriteAllText(file, sb.ToString());
                Matrix4x4 o2w = r.transform.localToWorldMatrix;
                Debug.Log("Surgeo: dumped " + v.Count + " vertices of '" + r.gameObject.name + "' to " + file + " (object to world " + o2w.ToString("F4").Replace("\n", " | ") + ").");
            }
        }

        /// <summary>Disables the renderers whose object name contains one of the texts, and logs them.</summary>
        static void HideRenderers(string[] texts)
        {
            var names = new List<string>();
            foreach (Renderer r in FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                foreach (string t in texts)
                {
                    string k = t.Trim();
                    if (k.Length == 0 || r.gameObject.name.IndexOf(k, System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                    r.enabled = false;
                    names.Add(r.gameObject.name);
                    break;
                }
            Debug.Log("Surgeo: hidden " + names.Count + " renderers: " + string.Join(", ", names) + ".");
        }

        /// <summary>Plays the scene's scripted procedure (see -surgeo-demo-surgery), with a screenshot per step when asked.</summary>
        IEnumerator DemoSurgery()
        {
            ISurgeoScriptedRun run = null;
            foreach (MonoBehaviour m in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
                if (m is ISurgeoScriptedRun r) { run = r; break; }
            if (run == null) { Debug.LogWarning("Surgeo: demo surgery: the scene has no scripted procedure."); yield break; }
            string folder = SurgeoCommandLine.RawValue("-surgeo-step-shots");
            var pending = new Queue<string>();
            void OnMilestone(string name) => pending.Enqueue(name);
            run.Milestone += OnMilestone;
            float start = Time.realtimeSinceStartup;
            int frames = 0;
            float worst = 0f;
            var deltas = new List<float>(8192);
            // CPU and GPU frame times (a build with frame timing stats on: SurgeoDesktopBuild -surgeo-profile-build).
            var cpuMain = new List<float>(8192); var cpuRender = new List<float>(8192); var gpu = new List<float>(8192);
            var timing = new FrameTiming[1];
            bool timings = FrameTimingManager.IsFeatureEnabled();
            FrameCostProbe.Ensure();
            if (SurgeoCommandLine.Has("-surgeo-perf-loop")) { PlayerLoopCost.Install(); Debug.Log("Surgeo: the player loop's phases and systems timed (-surgeo-perf-loop)."); }
            FrameCost.Clear();
            int hitches = 0, gcLast = System.GC.CollectionCount(0);
            float worstLogged = 0f;
            string recordFolder = SurgeoCommandLine.RawValue("-surgeo-record");
            _recording = false;
            if (!string.IsNullOrEmpty(recordFolder)) StartCoroutine(Record(recordFolder, run));
            // Game time a fixed 1/N s a frame without recording (-surgeo-fixed-fps N): the run plays as recorded and each
            // frame's wall time is what it costs to compute (real time at N frames a second needs every frame under 1/N s).
            int oldFixedCapture = Time.captureFramerate;
            if (string.IsNullOrEmpty(recordFolder) && int.TryParse(SurgeoCommandLine.RawValue("-surgeo-fixed-fps"), out int fixedFps) && fixedFps >= 1)
            {
                Time.captureFramerate = fixedFps;
                Debug.Log("Surgeo: demo surgery at a fixed " + fixedFps + " frames a game second, not recorded.");
            }
            // -surgeo-vsync 0: no vertical sync and no frame cap, so each frame's time is its real cost (with vsync the
            // frame costs came out in steps of 16.7 ms, 33.4 or 50.0, and a step near a boundary flipped between runs).
            if (SurgeoCommandLine.Value("-surgeo-vsync") == "0")
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = -1;
                Debug.Log("Surgeo: no vertical sync, no frame cap (frame costs as computed).");
            }
            // Fix-up layers switched off by type name (-surgeo-perf-off A,B,...) to measure what a frame costs without them
            // (a floor only: tissue may then go into the static anatomy).
            string offArg = SurgeoCommandLine.RawValue("-surgeo-perf-off");
            var offNames = string.IsNullOrEmpty(offArg) ? null : new HashSet<string>(offArg.Split(','));
            var offLogged = new HashSet<string>();
            void SwitchOff()
            {
                foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
                {
                    if (!mb.enabled || !offNames.Contains(mb.GetType().Name)) continue;
                    mb.enabled = false;
                    if (offLogged.Add(mb.GetType().Name + " " + mb.name)) Debug.Log("Surgeo: switched off " + mb.GetType().Name + " on " + mb.name + " (-surgeo-perf-off).");
                }
            }
            // A longer fixed step (-surgeo-fixed-step-ms N; FixedStepSubsteps raises the soft bodies' substeps with it).
            if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-fixed-step-ms"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float stepMs) && stepMs > 1f)
                FixedStepSubsteps.Apply(gameObject, stepMs * 0.001f, "-surgeo-fixed-step-ms");
            // The soft body step's phases (CutProfiling) as frame costs (-surgeo-perf-phases 1): where the solver's main
            // thread time goes. "Solver phase PhysicsStep" encloses the other solver phases.
            if (!string.IsNullOrEmpty(SurgeoCommandLine.RawValue("-surgeo-perf-phases")))
            {
                var phaseNames = new string[(int)Surgeo.Core.CutPhase.Count];
                for (int k = 0; k < phaseNames.Length; k++) phaseNames[k] = "Solver phase " + (Surgeo.Core.CutPhase)k;
                Surgeo.Core.CutProfiling.OnSample = (phase, ms) => FrameCost.Add(phaseNames[(int)phase], ms);
                Surgeo.Core.CutProfiling.Enabled = true;
            }
            // Per step: the frame times and where the time went (FrameCost), logged as each step ends.
            string stepNow = null;
            var stepDeltas = new List<float>(4096);
            // The engine's own frame timings per step (with -surgeo-profile-build): whether the main thread, the render
            // thread or the GPU sets the frame time.
            var stepCpu = new List<float>(4096); var stepRender = new List<float>(4096); var stepGpu = new List<float>(4096);
            string Median(List<float> v) { if (v.Count == 0) return "none"; var c = new List<float>(v); c.Sort(); return (c[c.Count / 2] * 1000f).ToString("0.0") + " ms"; }
            var stepCosts = new Dictionary<string, double>();
            var allCosts = new Dictionary<string, double>();
            int allFrames = 0;
            void StepReport(string step)
            {
                if (step == null || stepDeltas.Count == 0) return;
                var list = new List<KeyValuePair<string, double>>(stepCosts);
                list.Sort((x, y) => y.Value.CompareTo(x.Value));
                var sb = new System.Text.StringBuilder();
                for (int k = 0; k < list.Count && k < 40; k++) sb.Append(k > 0 ? "; " : "").Append(list[k].Key).Append(' ').Append((list[k].Value / stepDeltas.Count).ToString("0.0")).Append(" ms");
                Debug.Log("Surgeo: frame cost, step " + step + ": " + FrameStats(stepDeltas) + "; a frame on average: " + sb + ".");
                if (timings) Debug.Log("Surgeo: frame timings, step " + step + ": median CPU main thread " + Median(stepCpu) + ", CPU render thread " + Median(stepRender) + ", GPU " + Median(stepGpu) + ".");
                stepDeltas.Clear(); stepCpu.Clear(); stepRender.Clear(); stepGpu.Clear();
                stepCosts.Clear();
            }
            run.BeginScriptedRun();
            Debug.Log("Surgeo: demo surgery started.");
            // Recording renders and saves every frame again (seconds per frame with ray tracing): the run may take much longer.
            // The laparoscopic appendectomy plays about 4 minutes; 40 leave room for slow frames and the probes (a run cut
            // short leaves its last steps unchecked: at 20 the cholecystectomy with the probes stopped at step 12, c59).
            // Recorded, the cholecystectomy with the gall bladder's late rules took more than an hour (stopped at step 13
            // after 3,637 s, run m16v): 4 hours. -surgeo-demo-limit seconds sets it.
            float limit = string.IsNullOrEmpty(recordFolder) ? 2400f : 14400f;
            if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-demo-limit"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float setLimit) && setLimit > 0f) limit = setLimit;
            while (!run.ScriptedRunFinished && Time.realtimeSinceStartup - start < limit)
            {
                frames++;
                float dt = Time.unscaledDeltaTime;
                worst = Mathf.Max(worst, dt);
                if (frames > 1) deltas.Add(dt);
                // Long frames, with when they happened (the first 200, then each new worst and every 25th).
                if (timings && frames > 1)
                {
                    FrameTimingManager.CaptureFrameTimings();
                    if (FrameTimingManager.GetLatestTimings(1, timing) > 0)
                    {
                        if (timing[0].cpuMainThreadFrameTime > 0) { cpuMain.Add((float)timing[0].cpuMainThreadFrameTime * 0.001f); stepCpu.Add((float)timing[0].cpuMainThreadFrameTime * 0.001f); }
                        if (timing[0].cpuRenderThreadFrameTime > 0) { cpuRender.Add((float)timing[0].cpuRenderThreadFrameTime * 0.001f); stepRender.Add((float)timing[0].cpuRenderThreadFrameTime * 0.001f); }
                        if (timing[0].gpuFrameTime > 0) { gpu.Add((float)timing[0].gpuFrameTime * 0.001f); stepGpu.Add((float)timing[0].gpuFrameTime * 0.001f); }
                    }
                }
                int gcNow = System.GC.CollectionCount(0);
                if (frames > 1 && dt > 0.25f && (hitches++ < 200 || dt > 1.2f * worstLogged || hitches % 25 == 0))
                {
                    worstLogged = Mathf.Max(worstLogged, dt);
                    // The soft bodies with the slowest last step (step, collision gather, shapes).
                    var bodies = new List<(float ms, string line)>();
                    foreach (var b in FindObjectsByType<Surgeo.Runtime.SoftBodyObject>(FindObjectsSortMode.None))
                        bodies.Add((b.LastStepMilliseconds, b.name + " " + b.LastStepMilliseconds.ToString("0.0") + " ms (gather " + b.LastGatherMilliseconds.ToString("0.0") + " ms, " + b.LastShapeCount + " shapes)"));
                    bodies.Sort((x, y) => y.ms.CompareTo(x.ms));
                    var top = new List<string>();
                    for (int k = 0; k < Mathf.Min(3, bodies.Count); k++) top.Add(bodies[k].line);
                    Debug.Log("Surgeo: long frame " + (dt * 1000f).ToString("0") + " ms at " + (Time.realtimeSinceStartup - start).ToString("0.0") + " s of the run, " + run.StatusLine + " (garbage collections since the last frame " +
                              (gcNow - gcLast) + ", managed heap " + (System.GC.GetTotalMemory(false) / 1048576.0).ToString("0") + " MB, static fields building in the background " + StaticDistanceField.Building + "); slowest soft body steps: " + string.Join("; ", top) + "; measured costs: " + FrameCost.Report(10) + "; loop phases (ms): " + FrameCost.LoopReport(out double loopSum) + ", in all " + loopSum.ToString("0") + " ms of the frame's " + (dt * 1000f).ToString("0") +
                              (timings ? "; engine timings of the last frame read: CPU main thread " + timing[0].cpuMainThreadFrameTime.ToString("0.0") + " ms, render thread " + timing[0].cpuRenderThreadFrameTime.ToString("0.0") + " ms, GPU " + timing[0].gpuFrameTime.ToString("0.0") + " ms, main thread waiting for present " + timing[0].cpuMainThreadPresentWaitTime.ToString("0.0") + " ms" : "") + ".");
                }
                {
                    string st = run.StatusLine ?? "";
                    string key = null;
                    if (st.StartsWith("step "))
                    {
                        int e = 5;
                        while (e < st.Length && char.IsDigit(st[e])) e++;
                        if (e > 5) key = st.Substring(5, e - 5);
                    }
                    if (key != stepNow) { StepReport(stepNow); stepNow = key; }
                    if (offNames != null && frames % 30 == 0) SwitchOff();
                    if (frames > 1) { stepDeltas.Add(dt); allFrames++; }
                    FrameCost.AddTo(stepCosts);
                    FrameCost.AddTo(allCosts);
                }
                // The costs are those since this loop's last turn, the frame's time (unscaledDeltaTime) is the frame's
                // before: a long wait in a frame's first part (the after-step scripts, the surgeon's coroutines) is in the
                // turn before the long frame's line (1.6 s frames with 45 ms of costs, run p40). So each long turn too.
                {
                    long turnNow = System.Diagnostics.Stopwatch.GetTimestamp();
                    double turnMs = _turnLast != 0 ? (turnNow - _turnLast) * 1000.0 / System.Diagnostics.Stopwatch.Frequency : 0.0;
                    _turnLast = turnNow;
                    if (_turnOver < 0.0) _turnOver = double.TryParse(SurgeoCommandLine.RawValue("-surgeo-long-turn-ms"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lt) && lt > 0.0 ? lt : 250.0;
                    if (turnMs > _turnOver && _turnLogs++ < 400)
                        Debug.Log("Surgeo: long turn " + turnMs.ToString("0") + " ms at " + (Time.realtimeSinceStartup - start).ToString("0.0") + " s of the run, " + run.StatusLine + "; measured costs: " + FrameCost.Report(12) + "; loop phases (ms): " + FrameCost.LoopReport(out double turnSum) + ", in all " + turnSum.ToString("0") + " ms.");
                }
                FrameCost.Clear();
                gcLast = gcNow;
                while (pending.Count > 0)
                {
                    string name = pending.Dequeue();
                    if (!string.IsNullOrEmpty(folder))
                    {
                        Directory.CreateDirectory(folder);
                        string path = Path.Combine(folder, name + ".png");
                        yield return new WaitForEndOfFrame();
                        ScreenCapture.CaptureScreenshot(path);
                        Debug.Log("Surgeo: step screenshot " + path);
                        ShotLabels.Write(path);      // -surgeo-shot-labels 1: what the still shows, next to it (off: returns at once)
                    }
                }
                yield return null;
            }
            // Screenshots of steps that finished in the last frame.
            while (pending.Count > 0)
            {
                string name = pending.Dequeue();
                if (string.IsNullOrEmpty(folder)) continue;
                Directory.CreateDirectory(folder);
                yield return new WaitForEndOfFrame();
                string tailPath = Path.Combine(folder, name + ".png");
                ScreenCapture.CaptureScreenshot(tailPath);
                ShotLabels.Write(tailPath);
            }
            run.Milestone -= OnMilestone;
            if (_recording)
            {
                // One more second of the finished scene, then stop.
                int tail = Mathf.Max(1, Mathf.RoundToInt(_recordFps));
                for (int i = 0; i < tail; i++) yield return null;
                _recording = false;
                while (!_recordDone) yield return null;
            }
            float seconds = Time.realtimeSinceStartup - start;
            Debug.Log("Surgeo: demo surgery " + (run.ScriptedRunFinished ? "finished" : "timed out") + " after " + seconds.ToString("0.0") + " s, " + frames + " frames (mean " + (seconds * 1000f / Mathf.Max(1, frames)).ToString("0.0") + " ms, worst " + (worst * 1000f).ToString("0.0") + " ms): " + run.StatusLine);
            StepReport(stepNow);
            {
                var list = new List<KeyValuePair<string, double>>(allCosts);
                list.Sort((x, y) => y.Value.CompareTo(x.Value));
                var sb = new System.Text.StringBuilder();
                for (int k = 0; k < list.Count && k < 15; k++) sb.Append(k > 0 ? "; " : "").Append(list[k].Key).Append(' ').Append((list[k].Value / Mathf.Max(1, allFrames)).ToString("0.0")).Append(" ms");
                Debug.Log("Surgeo: frame cost, whole run, a frame on average: " + sb + ".");
            }
            Time.captureFramerate = oldFixedCapture;
            Debug.Log("Surgeo: demo surgery frame times: " + FrameStats(deltas) + ".");
            if (timings)
                Debug.Log("Surgeo: demo surgery CPU main thread: " + FrameStats(cpuMain) + "; CPU render thread: " + FrameStats(cpuRender) + "; GPU: " + FrameStats(gpu) + ".");
        }

        /// <summary>Median, 95th and 99th percentile and the share of frames over 33.3 ms of the frame times (seconds).</summary>
        public static string FrameStats(List<float> deltas)
        {
            if (deltas == null || deltas.Count == 0) return "no frames";
            var d = new List<float>(deltas);
            d.Sort();
            float P(float q) => d[Mathf.Clamp(Mathf.CeilToInt(q * d.Count) - 1, 0, d.Count - 1)] * 1000f;
            int over = 0, over100 = 0, over250 = 0;
            foreach (float x in d) { if (x > 1f / 30f) over++; if (x > 0.1f) over100++; if (x > 0.25f) over250++; }
            // The freezes counted apart: a p99 of a few hundred frames is past the worst five (p78, step 15).
            return d.Count + " frames, median " + P(0.5f).ToString("0.0") + " ms, p95 " + P(0.95f).ToString("0.0") + " ms, p99 " + P(0.99f).ToString("0.0") +
                   " ms, " + (100f * over / d.Count).ToString("0.0") + " % over 33.3 ms, " + over100 + " over 100 ms, " + over250 + " over 250 ms, the longest " + (d[d.Count - 1] * 1000f).ToString("0") + " ms";
        }

        /// <summary>The scripted incision (see -surgeo-demo-incision). Logs what it did.</summary>
        IEnumerator DemoIncision()
        {
            SoftBodyObject skin = null;
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
            {
                if (!b.IsReady || b.IsRigid || !b.Cuttable || b.Mode != SimulationMode.Surface) continue;
                if (skin == null || b.name == "Skin") skin = b;
            }
            if (skin == null) { Debug.LogWarning("Surgeo: demo incision: no cuttable surface soft body in the scene."); yield break; }
            var cuttable = skin.GetComponent<CuttableObject>();

            // Site: the first desktop view pivot (the middle of the drape opening), else the top centre of the body.
            Vector3 site;
            var view = FindFirstObjectByType<DesktopViewController>();
            if (view != null && view.Views != null && view.Views.Length > 0) site = view.Views[0].Pivot;
            else { Bounds wb = skin.WorldBounds; site = new Vector3(wb.center.x, wb.max.y, wb.center.z); }

            // Height of the skin at the site now (the body may have settled since the scene was built).
            var probe = new List<int>();
            skin.FindParticlesNear(site, 0.08f, probe);
            float bestY = float.NegativeInfinity;
            foreach (int k in probe)
            {
                Vector3 w = skin.GetParticleWorldPosition(k);
                if (new Vector2(w.x - site.x, w.z - site.z).sqrMagnitude < 0.02f * 0.02f) bestY = Mathf.Max(bestY, w.y);
            }
            if (!float.IsNegativeInfinity(bestY)) site.y = bestY;

            const float length = 0.08f, reach = 0.04f;
            const int steps = 16;
            int cut = 0;
            string reason = null;
            for (int i = 0; i < steps; i++)
            {
                float xa = site.x - length * 0.5f + length * i / steps, xb = site.x - length * 0.5f + length * (i + 1) / steps;
                var sweep = new BladeSweep(
                    CoreConvert.ToVec3(new Vector3(xa, site.y + reach, site.z)), CoreConvert.ToVec3(new Vector3(xa, site.y - reach, site.z)),
                    CoreConvert.ToVec3(new Vector3(xb, site.y + reach, site.z)), CoreConvert.ToVec3(new Vector3(xb, site.y - reach, site.z)),
                    Surgeo.Core.Vec3.UnitZ, 0.3f, 5f, DemoOwner);
                bool did = cuttable != null ? cuttable.TryCut(in sweep, 5f, out CutResult r) : skin.ApplyCut(in sweep, out r);
                if (did) cut++; else if (reason == null && r != null) reason = r.Reason;
                yield return new WaitForFixedUpdate();
            }

            // Retract: hold the skin 0.4 to 1.4 cm either side of the line 1.2 cm further out and a little up.
            var near = new List<int>();
            int held = 0;
            for (int side = -1; side <= 1; side += 2)
            {
                for (float x = site.x - length * 0.4f; x <= site.x + length * 0.4f + 1e-4f; x += 0.01f)
                {
                    near.Clear();
                    skin.FindParticlesNear(new Vector3(x, site.y, site.z + side * 0.009f), 0.015f, near);
                    foreach (int k in near)
                    {
                        Vector3 w = skin.GetParticleWorldPosition(k);
                        float dz = w.z - site.z;
                        if (dz * side < 0.004f || dz * side > 0.014f) continue;
                        skin.AddAttachment(k, w + new Vector3(0f, 0.004f, side * 0.012f), 1e-6f, 1f, DemoOwner);
                        held++;
                    }
                }
            }
            Debug.Log("Surgeo: demo incision at " + site.ToString("F3") + ": " + cut + " of " + steps + " blade steps cut" + (reason != null ? " (first refusal: " + reason + ")" : "") +
                      ", " + held + " skin particles held open, " + skin.CountSurfaceComponents() + " surface pieces.");
        }
    }
}

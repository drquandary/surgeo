using System.Collections;
using System.Reflection;
using System.Collections.Generic;
using System.Text;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// Frame-cost ablation (player flag -surgeo-perf-probe): where do the milliseconds of a frame go? Once the world has built
    /// and before the surgeon's first action, it holds the surgeon at rest and measures six phases of 300 frames (after 60
    /// settle frames each): as is; world step skipped; world splat draw off; both off; OrganGive and WallDent disabled; world
    /// substeps halved. It logs median and p95 frame ms (unscaled), and the FrameTimingManager's GPU and CPU frame times where
    /// the player has them (Player Settings, Frame Timing Stats; else "n/a"), then restores everything and releases the surgeon.
    /// Without the flag nothing is added and nothing runs.
    /// </summary>
    public sealed class LapPerfProbe : MonoBehaviour
    {
        /// <summary>True while the probe holds the surgeon (LapSurgeonBase.Play waits on it).</summary>
        public static bool Holding;

        const int Settle = 60, Measure = 300;
        const float BuildTimeout = 300f;

        sealed class Result { public string Name; public float Median, P95, Gpu = -1f, Cpu = -1f, StepsPerFrame, Base = -1f; public string Part, Tag; public bool Cost; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            if (!SurgeoCommandLine.Has("-surgeo-perf-probe")) return;
            if (!DissectWorld.On) { Debug.LogWarning("[Surgeo] Perf probe: no -surgeo-dissect-world, nothing to measure; the surgeon is not held."); return; }
            Holding = true;
            new GameObject("LapPerfProbe").AddComponent<LapPerfProbe>();
            Debug.Log("[Surgeo] Perf probe on: the surgeon is held until the world is built and six phases are measured.");
        }

        IEnumerator Start()
        {
            DontDestroyOnLoad(gameObject);
            float t0 = Time.realtimeSinceStartup;
            DissectWorld world = null;
            while (world == null || !world.Built)
            {
                if (world != null && world.ProbeFailed)
                {
                    Debug.LogWarning("[Surgeo] Perf probe: the world's build failed; surgeon released, nothing measured.");
                    Holding = false; Destroy(gameObject); yield break;
                }
                if (Time.realtimeSinceStartup - t0 > BuildTimeout)
                {
                    Debug.LogWarning("[Surgeo] Perf probe: no built world after " + BuildTimeout.ToString("0") + " s; surgeon released, nothing measured.");
                    Holding = false; Destroy(gameObject); yield break;
                }
                world = DissectWorld.Instance != null ? DissectWorld.Instance : FindAnyObjectByType<DissectWorld>();
                yield return null;
            }
            for (int i = 0; i < 60; i++) yield return null;   // the build's own hitches

            int subs = world.ProbeSubsteps;
            int vsync = QualitySettings.vSyncCount;
            QualitySettings.vSyncCount = 0;
            bool ok = false;
            var results = new List<Result>();
            var disabled = new List<Behaviour>();
            var undo = new List<System.Action>();
            try
            {
                results.Add(Phase("as is"));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }

                DissectWorld.ProbeSkipStep = true;
                results.Add(Phase("world step off"));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }

                DissectWorld.ProbeSkipStep = false; DissectWorld.ProbeHideDraw = true;
                results.Add(Phase("draw off"));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }

                DissectWorld.ProbeSkipStep = true;
                results.Add(Phase("both off"));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }

                DissectWorld.ProbeSkipStep = false; DissectWorld.ProbeHideDraw = false;
                foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsInactive.Include, FindObjectsSortMode.None)) if (g.enabled) { disabled.Add(g); g.enabled = false; }
                foreach (WallDent d in FindObjectsByType<WallDent>(FindObjectsInactive.Include, FindObjectsSortMode.None)) if (d.enabled) { disabled.Add(d); d.enabled = false; }
                results.Add(Phase("OrganGive+WallDent off"));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }
                foreach (Behaviour b in disabled) if (b != null) b.enabled = true;
                disabled.Clear();

                world.ProbeSubsteps = Mathf.Max(1, subs / 2);
                results.Add(Phase("substeps " + subs + "->" + world.ProbeSubsteps));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }
                // R2-2: the floor. Each phase has the world step and draw off, as in "both off", with one part more switched off.
                string[] floorNames = { "static splats off", "probes off", "shadows off", "half render scale", "all floor parts off" };
                int[] floorMasks = { 1, 2, 4, 16, 23 };
                for (int k = 0; k < floorNames.Length; k++)
                {
                    DissectWorld.ProbeSkipStep = true; DissectWorld.ProbeHideDraw = true;
                    results.Add(Phase("world off + " + floorNames[k]));
                    { var ap = Apply(floorMasks[k], undo); while (ap.MoveNext()) yield return ap.Current; }
                    { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }
                    RunUndo(undo);
                }
                // R2b step 1b: the shadows, world step and draw off. Every light with shadows on (inactive objects and disabled
                // lights too) is logged; then all shadows off (the reference), each live light casting alone, and through a
                // runtime HDRP volume (reflection, fail-safe) contact shadows off, screen-space shadows off, cascades cut to 1.
                var shadowed = new List<Light>(); var live = new List<Light>();
                foreach (Light l in FindObjectsByType<Light>(FindObjectsInactive.Include, FindObjectsSortMode.None)) if (l.shadows != LightShadows.None) shadowed.Add(l);
                for (int k = 0; k < shadowed.Count; k++)
                {
                    bool on = shadowed[k].isActiveAndEnabled;
                    if (on) live.Add(shadowed[k]);
                    Debug.Log("[Surgeo] Perf probe: shadow light " + k + ": " + LightInfo(shadowed[k]) + (on ? "" : " [not active and enabled: costs nothing]"));
                }
                Debug.Log("[Surgeo] Perf probe: " + shadowed.Count + " lights with shadows on, " + live.Count + " live; " + CascadeInfo() + ".");
                {
                    DissectWorld.ProbeSkipStep = true; DissectWorld.ProbeHideDraw = true;
                    Result res = Phase("world off + ALL shadows off (reference)");
                    res.Part = "all shadows off"; res.Tag = "ref"; res.Base = results[3].Median;
                    results.Add(res);
                    ShadowsOnly(shadowed, null, undo);
                    { var e = RunPhase(res, world); while (e.MoveNext()) yield return e.Current; }
                    RunUndo(undo);
                }
                float refMedian = results[results.Count - 1].Median;
                for (int k = 0; k < live.Count; k++)
                {
                    DissectWorld.ProbeSkipStep = true; DissectWorld.ProbeHideDraw = true;
                    Result res = Phase("world off + only light " + live[k].name + " casting [" + LightInfo(live[k]) + "]");
                    res.Part = "light " + k + " (" + live[k].name + ") alone costs"; res.Tag = "single"; res.Cost = true; res.Base = refMedian;
                    results.Add(res);
                    ShadowsOnly(shadowed, live[k], undo);
                    { var e = RunPhase(res, world); while (e.MoveNext()) yield return e.Current; }
                    RunUndo(undo);
                }
                string[,] vols = {
                    { "contact shadows off", "contact", "UnityEngine.Rendering.HighDefinition.ContactShadows", "enable", "false" },
                    { "screen-space shadows off", "screen", "UnityEngine.Rendering.HighDefinition.ScreenSpaceShadows", "enable", "false" },
                    { "cascades cut to 1", "cascade", "UnityEngine.Rendering.HighDefinition.HDShadowSettings", "cascadeShadowSplitCount", "1" } };
                for (int k = 0; k < vols.GetLength(0); k++)
                {
                    DissectWorld.ProbeSkipStep = true; DissectWorld.ProbeHideDraw = true;
                    object val = vols[k, 4] == "false" ? (object)false : (object)1;
                    if (!ApplyVolume(vols[k, 2], vols[k, 3], val, undo)) { RunUndo(undo); Debug.Log("[Surgeo] Perf probe: " + vols[k, 0] + ": no such HDRP volume override here (or it failed); not measured."); continue; }
                    Result res = Phase("world off + " + vols[k, 0] + " (all lights casting)");
                    res.Part = vols[k, 0]; res.Tag = vols[k, 1]; res.Base = results[3].Median;
                    results.Add(res);
                    { var e = RunPhase(res, world); while (e.MoveNext()) yield return e.Current; }
                    RunUndo(undo);
                }
                {
                    DissectWorld.ProbeSkipStep = true; DissectWorld.ProbeHideDraw = true;
                    Result res = Phase("world off + static anatomy not casting shadows");
                    res.Part = "static anatomy casting"; res.Base = results[3].Median;
                    results.Add(res);
                    var rs = new List<MeshRenderer>(); var modes = new List<UnityEngine.Rendering.ShadowCastingMode>();
                    undo.Add(() => { for (int i = 0; i < rs.Count; i++) if (rs[i] != null) rs[i].shadowCastingMode = modes[i]; });
                    foreach (StaticSplatRenderer ss in FindObjectsByType<StaticSplatRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                        foreach (MeshRenderer mr in ss.GetComponentsInChildren<MeshRenderer>(true))
                            if (mr.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off) { rs.Add(mr); modes.Add(mr.shadowCastingMode); mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; }
                    Debug.Log("[Surgeo] Perf probe: static anatomy casting off: " + rs.Count + " renderers.");
                    { var e = RunPhase(res, world); while (e.MoveNext()) yield return e.Current; }
                    RunUndo(undo);
                }
                {
                    var rs = new List<MeshRenderer>(); var modes = new List<UnityEngine.Rendering.ShadowCastingMode>();
                    foreach (MeshRenderer mr in world.GetComponentsInChildren<MeshRenderer>(true))
                        if (mr.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off) { rs.Add(mr); modes.Add(mr.shadowCastingMode); }
                    if (rs.Count == 0) Debug.Log("[Surgeo] Perf probe: world tissue casts no shadows (0 renderers); phase skipped.");
                    else
                    {
                        DissectWorld.ProbeSkipStep = true; DissectWorld.ProbeHideDraw = false;
                        Result res = Phase("world step off, draw on + world tissue not casting shadows");
                        res.Part = "world tissue casting (vs step off)"; res.Base = results[1].Median;
                        results.Add(res);
                        undo.Add(() => { for (int i = 0; i < rs.Count; i++) if (rs[i] != null) rs[i].shadowCastingMode = modes[i]; });
                        foreach (MeshRenderer mr in rs) mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                        Debug.Log("[Surgeo] Perf probe: world tissue casting off: " + rs.Count + " renderers.");
                        { var e = RunPhase(res, world); while (e.MoveNext()) yield return e.Current; }
                        RunUndo(undo);
                    }
                }
                ok = true;
            }
            finally
            {
                Holding = false;
                RunUndo(undo);
                // -surgeo-vsync 0 asks for no vertical sync for the whole run (SurgeoPlayerAutomation applies it a little
                // after start): never restore a vsync read before that
                QualitySettings.vSyncCount = SurgeoCommandLine.Value("-surgeo-vsync") == "0" ? 0 : vsync;
                if (!ok) Debug.Log("[Surgeo] Perf probe: failed: stopped after " + results.Count + " of the phases (see the exception); everything restored, surgeon released.");
                DissectWorld.ProbeSkipStep = false; DissectWorld.ProbeHideDraw = false;
                foreach (Behaviour b in disabled) if (b != null) b.enabled = true;
                if (world != null) world.ProbeSubsteps = subs;
            }
            Log(results, vsync);
            Destroy(gameObject);
        }

        void OnDestroy() { Holding = false; DissectWorld.ProbeSkipStep = false; DissectWorld.ProbeHideDraw = false; }

        string _applied = "";

        static void RunUndo(List<System.Action> undo)
        {
            for (int i = undo.Count - 1; i >= 0; i--) { try { undo[i](); } catch (System.Exception e) { Debug.LogException(e); } }
            undo.Clear();
        }

        // Switches off the floor parts in the mask (1 static organ splats, 2 jump/surface/tool probes, 4 light shadows,
        // 16 half render scale; fog is not measured, HDRP's default profile is out of reach), each with an undo.
        IEnumerator Apply(int mask, List<System.Action> undo)
        {
            var sb = new StringBuilder();
            if ((mask & 1) != 0)
            {
                // the organ's own MeshRenderer off makes the static splat renderer switch its draw object off. The component goes
                // off two frames later, but its skinning still runs (FrameAll checks _active, not enabled): draw cost only.
                var rend = new List<MeshRenderer>(); var comps = new List<StaticSplatRenderer>();
                undo.Add(() => { foreach (StaticSplatRenderer ss in comps) if (ss != null) ss.enabled = true; });
                undo.Add(() => { foreach (MeshRenderer mr in rend) if (mr != null) mr.enabled = true; });
                foreach (StaticSplatRenderer ss in FindObjectsByType<StaticSplatRenderer>(FindObjectsSortMode.None))
                {
                    var mr = ss.GetComponent<MeshRenderer>();
                    if (mr != null && mr.enabled) { rend.Add(mr); mr.enabled = false; }
                }
                yield return null; yield return null;
                foreach (StaticSplatRenderer ss in FindObjectsByType<StaticSplatRenderer>(FindObjectsSortMode.None)) if (ss.enabled) { comps.Add(ss); ss.enabled = false; }
                sb.Append("static splat organs ").Append(comps.Count).Append(", ");
            }
            if ((mask & 2) != 0)
            {
                var off = new List<Behaviour>();
                foreach (MonoBehaviour mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
                {
                    if (mb == null || mb == this || !mb.enabled) continue;
                    string n = mb.GetType().Name;
                    if (n.StartsWith("LapJumpProbe") || n.StartsWith("LapSurfaceProbe") || n.StartsWith("LapToolProbe")) { off.Add(mb); mb.enabled = false; }
                }
                undo.Add(() => { foreach (Behaviour b in off) if (b != null) b.enabled = true; });
                sb.Append("probe components ").Append(off.Count).Append(", ");
            }
            if ((mask & 4) != 0)
            {
                var lights = new List<Light>(); var was = new List<LightShadows>();
                foreach (Light l in FindObjectsByType<Light>(FindObjectsSortMode.None)) if (l.shadows != LightShadows.None) { lights.Add(l); was.Add(l.shadows); l.shadows = LightShadows.None; }
                undo.Add(() => { for (int i = 0; i < lights.Count; i++) if (lights[i] != null) lights[i].shadows = was[i]; });
                sb.Append("shadowed lights ").Append(lights.Count).Append(", ");
            }
            if ((mask & 16) != 0)
            {
                // half width and height: each enabled camera that draws to the screen draws into a half-size texture instead
                var cams = new List<Camera>(); var rts = new List<RenderTexture>();
                undo.Add(() =>
                {
                    for (int i = 0; i < cams.Count; i++) { if (cams[i] != null) cams[i].targetTexture = null; rts[i].Release(); Destroy(rts[i]); }
                });
                foreach (Camera c in Camera.allCameras)
                {
                    if (!c.isActiveAndEnabled || c.targetTexture != null || c.cameraType != CameraType.Game) continue;
                    int w = Mathf.Max(16, (c.pixelWidth > 0 ? c.pixelWidth : Screen.width) / 2), h = Mathf.Max(16, (c.pixelHeight > 0 ? c.pixelHeight : Screen.height) / 2);
                    var rt = new RenderTexture(w, h, 24, RenderTextureFormat.DefaultHDR); rt.Create();
                    cams.Add(c); rts.Add(rt); c.targetTexture = rt;
                }
                sb.Append("cameras at half size ").Append(cams.Count).Append(", ");
            }
            _applied = sb.ToString();
            Debug.Log("[Surgeo] Perf probe: world off, switched off: " + _applied.TrimEnd(',', ' ') + ".");
        }

        static Result Phase(string name) { return new Result { Name = name }; }

        IEnumerator RunPhase(Result r, DissectWorld world)
        {
            for (int i = 0; i < Settle; i++) { FrameTimingManager.CaptureFrameTimings(); yield return null; }
            var ms = new List<float>(Measure);
            double gpu = 0, cpu = 0; int gn = 0, cn = 0;
            var ft = new FrameTiming[1];
            int steps0 = world.ProbeSteps;
            for (int i = 0; i < Measure; i++)
            {
                yield return null;
                ms.Add(Time.unscaledDeltaTime * 1000f);
                FrameTimingManager.CaptureFrameTimings();
                if (FrameTimingManager.GetLatestTimings(1, ft) > 0)
                {
                    if (ft[0].gpuFrameTime > 0) { gpu += ft[0].gpuFrameTime; gn++; }
                    if (ft[0].cpuFrameTime > 0) { cpu += ft[0].cpuFrameTime; cn++; }
                }
            }
            r.StepsPerFrame = (world.ProbeSteps - steps0) / (float)Measure;
            ms.Sort();
            r.Median = ms[ms.Count / 2];
            r.P95 = ms[Mathf.Min(ms.Count - 1, (int)(ms.Count * 0.95f))];
            r.Gpu = gn > 0 ? (float)(gpu / gn) : -1f;
            r.Cpu = cn > 0 ? (float)(cpu / cn) : -1f;
            Debug.Log("[Surgeo] Perf probe phase '" + r.Name + "': median " + r.Median.ToString("0.0") + " ms, p95 " + r.P95.ToString("0.0") + " ms, GPU " + F(r.Gpu) + ", CPU " + F(r.Cpu) + ", " + r.StepsPerFrame.ToString("0.00") + " world steps a frame.");
        }

        // Every light but keep (null: all) gets shadows None; the undo is registered before anything changes.
        static void ShadowsOnly(List<Light> all, Light keep, List<System.Action> undo)
        {
            var was = new List<LightShadows>();
            foreach (Light l in all) was.Add(l != null ? l.shadows : LightShadows.None);
            undo.Add(() => { for (int i = 0; i < all.Count; i++) if (all[i] != null) all[i].shadows = was[i]; });
            foreach (Light l in all) if (l != null && l != keep) l.shadows = LightShadows.None;
        }

        static System.Type FindType(string full)
        {
            foreach (System.Reflection.Assembly a in System.AppDomain.CurrentDomain.GetAssemblies()) { System.Type t = a.GetType(full, false); if (t != null) return t; }
            return null;
        }

        const BindingFlags Pub = BindingFlags.Public | BindingFlags.Instance;
        static object GetM(object o, string n) { var t = o.GetType(); var f = t.GetField(n, Pub); if (f != null) return f.GetValue(o); var p = t.GetProperty(n, Pub); return p != null ? p.GetValue(o) : null; }
        static bool SetM(object o, string n, object v)
        {
            var t = o.GetType(); var f = t.GetField(n, Pub); if (f != null) { f.SetValue(o, v); return true; }
            var p = t.GetProperty(n, Pub); if (p != null && p.CanWrite) { p.SetValue(o, v); return true; }
            return false;
        }

        // A global volume made at run time (priority 1000) overriding one parameter of one HDRP volume component. False when the
        // type, the parameter or the profile is not there; the undo (destroy the volume) is registered first.
        bool ApplyVolume(string compType, string field, object value, List<System.Action> undo)
        {
            try
            {
                System.Type ct = FindType(compType), vt = FindType("UnityEngine.Rendering.Volume"), pt = FindType("UnityEngine.Rendering.VolumeProfile");
                if (ct == null || vt == null || pt == null) return false;
                var go = new GameObject("PerfProbe volume");
                UnityEngine.Object prof = ScriptableObject.CreateInstance(pt);
                undo.Add(() => { if (go != null) Destroy(go); if (prof != null) Destroy(prof); });
                Component vol = go.AddComponent(vt);
                SetM(vol, "isGlobal", true); SetM(vol, "priority", 1000f); SetM(vol, "weight", 1f); SetM(vol, "sharedProfile", prof);
                MethodInfo add = pt.GetMethod("Add", new[] { typeof(System.Type), typeof(bool) });
                if (add == null) return false;
                object comp = add.Invoke(prof, new object[] { ct, false });
                object param = comp != null ? GetM(comp, field) : null;
                if (param == null) return false;
                SetM(param, "overrideState", true);
                return SetM(param, "value", value);
            }
            catch (System.Exception e) { Debug.LogWarning("[Surgeo] Perf probe: volume override " + compType + "." + field + " failed: " + e.GetType().Name + " " + e.Message); return false; }
        }

        // The cascade count of the default volume stack (best effort: a scene volume can differ), and the built-in setting.
        static string CascadeInfo()
        {
            string hd = "?";
            try
            {
                object vm = FindType("UnityEngine.Rendering.VolumeManager")?.GetProperty("instance")?.GetValue(null);
                object stack = vm != null ? GetM(vm, "stack") : null;
                System.Type sm = FindType("UnityEngine.Rendering.HighDefinition.HDShadowSettings");
                object comp = stack != null && sm != null ? stack.GetType().GetMethod("GetComponent", new[] { typeof(System.Type) })?.Invoke(stack, new object[] { sm }) : null;
                object par = comp != null ? GetM(comp, "cascadeShadowSplitCount") : null;
                if (par != null) hd = GetM(par, "value")?.ToString() ?? "?";
            }
            catch (System.Exception) { }
            return "directional cascades: HDRP default stack " + hd + ", built-in setting " + QualitySettings.shadowCascades;
        }

        // name, type, angle between the light's axis and the eye camera's, shadow resolution and update mode (HDRP's light data by reflection)
        static string LightInfo(Light l)
        {
            Camera cam = null; float top = float.NegativeInfinity;
            foreach (Camera c in Camera.allCameras) if (c.isActiveAndEnabled && c.depth > top) { top = c.depth; cam = c; }
            string ang = cam != null ? Vector3.Angle(l.transform.forward, cam.transform.forward).ToString("0") + " deg" : "no camera";
            string res = "res " + l.shadowResolution, upd = "update ?";
            foreach (Component c in l.GetComponents<Component>())
            {
                if (c == null || c.GetType().Name != "HDAdditionalLightData") continue;
                System.Type t = c.GetType();
                try { upd = "update " + t.GetProperty("shadowUpdateMode")?.GetValue(c); } catch (System.Exception) { }
                try
                {
                    object sr = t.GetProperty("shadowResolution")?.GetValue(c);
                    if (sr != null)
                    {
                        System.Type st = sr.GetType();
                        object use = st.GetProperty("useOverride")?.GetValue(sr);
                        res = use is bool && (bool)use ? "res " + st.GetProperty("override")?.GetValue(sr) : "res level " + st.GetProperty("level")?.GetValue(sr);
                    }
                }
                catch (System.Exception) { }
            }
            string where = (l.transform.parent != null ? "parent " + l.transform.parent.name : "no parent") + (l.GetComponentInParent<Camera>() != null ? " (camera/scope rig)" : "") + (l.gameObject.activeInHierarchy ? "" : ", object inactive") + (l.enabled ? "" : ", light disabled");
            return l.name + ", " + l.type + (l.type == LightType.Directional ? " (" + CascadeInfo() + ")" : "") + ", " + where + ", " + ang + " off the scope axis, " + res + ", " + upd;
        }

        static string F(float v) { return v < 0f ? "n/a" : v.ToString("0.0"); }

        static void Log(List<Result> r, int vsync)
        {
            float asIs = r[0].Median, stepOff = r[1].Median, drawOff = r[2].Median, both = r[3].Median;
            var b = new StringBuilder("[Surgeo] Perf probe: PERF PROBE RUN (gates not comparable): ");
            b.Append("as is ").Append(asIs.ToString("0.0")).Append(" (p95 ").Append(r[0].P95.ToString("0.0")).Append(") ms; ");
            b.Append("world step off ").Append(stepOff.ToString("0.0")).Append("; draw off ").Append(drawOff.ToString("0.0")).Append("; both off ").Append(both.ToString("0.0"));
            b.Append("; OrganGive+WallDent off ").Append(r[4].Median.ToString("0.0")).Append("; ").Append(r[5].Name).Append(" ").Append(r[5].Median.ToString("0.0"));
            b.Append("; GPU ms per phase ");
            for (int i = 0; i < r.Count; i++) b.Append(i > 0 ? ", " : "").Append(F(r[i].Gpu));
            b.Append("; CPU ms per phase ");
            for (int i = 0; i < r.Count; i++) b.Append(i > 0 ? ", " : "").Append(F(r[i].Cpu));
            b.Append("; world steps a frame ");
            for (int i = 0; i < r.Count; i++) b.Append(i > 0 ? ", " : "").Append(r[i].StepsPerFrame.ToString("0.00"));
            b.Append("; vSync was ").Append(vsync).Append(" (forced 0 for the probe), targetFrameRate ").Append(Application.targetFrameRate).Append(", captureFramerate ").Append(Time.captureFramerate).Append(", fixedDeltaTime ").Append(Time.fixedDeltaTime.ToString("0.0000"));
            b.Append("; world step ~").Append((asIs - stepOff).ToString("0.0")).Append(" ms, draw ~").Append((asIs - drawOff).ToString("0.0")).Append(" ms, floor ").Append(both.ToString("0.0")).Append(" ms (probe frames are in this run's totals: not a timing baseline).");
            if (r.Count >= 11)
            {
                b.Append(" Floor parts (world-off floor ").Append(both.ToString("0.0")).Append(" ms): static splats (draw) ~").Append((both - r[6].Median).ToString("0.0"))
                 .Append(", probes ~").Append((both - r[7].Median).ToString("0.0")).Append(", shadows ~").Append((both - r[8].Median).ToString("0.0"))
                 .Append(", half scale ~").Append((both - r[9].Median).ToString("0.0"))
                 .Append(", all off ").Append(r[10].Median.ToString("0.0")).Append(" ms; fog not measured (HDRP default profile).");
            }
            bool any = false;
            for (int i = 11; i < r.Count; i++)
            {
                if (r[i].Part == null) continue;
                b.Append(any ? ", " : " Shadow parts (each vs its baseline, ms): ").Append(r[i].Part).Append(" ~").Append((r[i].Cost ? r[i].Median - r[i].Base : r[i].Base - r[i].Median).ToString("0.0"));
                any = true;
            }
            if (any) b.Append(".");
            Result refR = null, casc = null; float minS = float.MaxValue, maxS = float.MinValue, sumS = 0f; string maxName = ""; int nS = 0;
            for (int i = 11; i < r.Count; i++)
            {
                if (r[i].Tag == "ref") refR = r[i];
                else if (r[i].Tag == "cascade") casc = r[i];
                else if (r[i].Tag == "single") { float c = r[i].Median - r[i].Base; nS++; sumS += c; minS = Mathf.Min(minS, c); if (c > maxS) { maxS = c; maxName = r[i].Part; } }
            }
            if (refR != null)
            {
                float T = both - refR.Median;
                b.Append(" Shadows verdict: all lights cost ~").Append(T.ToString("0.0")).Append(" ms; ");
                if (casc != null && both - casc.Median >= 0.5f * T) b.Append("cascades hold it (cut to 1 saves ~").Append((both - casc.Median).ToString("0.0")).Append(").");
                else if (nS > 0 && minS >= 0.5f * T) b.Append("fixed overhead (even the cheapest single light costs ~").Append(minS.ToString("0.0")).Append(").");
                else if (nS > 0 && maxS >= 0.5f * T) b.Append("one light holds it: ").Append(maxName).Append(" ~").Append(maxS.ToString("0.0")).Append(".");
                else b.Append("spread over the lights (singles sum ~").Append(sumS.ToString("0.0")).Append(nS > 0 ? ", cheapest ~" + minS.ToString("0.0") : "").Append(casc != null ? "; cascades to 1 saves ~" + (both - casc.Median).ToString("0.0") : "; cascades not measured").Append(").");
            }
            Debug.Log(b.ToString());
        }
    }
}

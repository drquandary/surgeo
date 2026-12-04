using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// -surgeo-shot-labels 1 (off by default): organ labels for review. When a step still is saved (SurgeoPlayerAutomation's
    /// "step screenshot"), a JSON is written next to it (NN_name.labels.json) listing what is seen in it: each organ (and instrument) with its
    /// name, its projected centre in the picture (pixels, x from the left, y from the top, as in the PNG) taken from its visible part, and the
    /// share of the picture it fills. What is seen is found by rays through a 48 x 27 grid of the picture (inside the scope's round field),
    /// each marched (sphere traced) from the camera to the first tissue: the world's particles and the static organs on the paper surface
    /// (DissectWorld.ClearanceAt), the static surfaces of the clearance field (ScopeClearance, its organ names), the instruments' shafts and
    /// jaws (LapInstrument.DentCapsules). An organ's centre is its hit nearest the mean of its hits (so a crescent's label lies on it). The
    /// room view (not the scope) is not labelled: the clearance field knows only the inside of the abdomen, not the skin in front of it.
    /// Tools/Regress/label_shot.py draws the names onto a copy of the PNG. No rendering change. Off: Write returns at once.
    /// </summary>
    public static class ShotLabels
    {
        public static readonly bool On = SurgeoCommandLine.RawValue("-surgeo-shot-labels") == "1";
        const int Cols = 48, Rows = 27;
        const float Hit = 0.001f, MaxRay = 0.3f, MinStep = 0.0008f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Announce()
        {
            if (On) Debug.Log("[Surgeo] Shot labels on (-surgeo-shot-labels 1): each step still gets NN_name.labels.json (the organs seen and their centres in pixels); Tools/Regress/label_shot.py draws them.");
        }

        sealed class Seen
        {
            public string Name, Kind;
            public readonly List<Vector2> Px = new List<Vector2>();
            public readonly List<float> Depth = new List<float>();
        }

        /// <summary>The labels of the picture just captured to pngPath (call in the same frame as ScreenCapture.CaptureScreenshot).</summary>
        public static void Write(string pngPath)
        {
            if (!On || string.IsNullOrEmpty(pngPath)) return;
            try { WriteCore(pngPath); }
            catch (Exception e) { Debug.LogWarning("[Surgeo] Shot labels: " + Path.GetFileName(pngPath) + ": " + e.GetType().Name + ": " + e.Message); }
        }

        static void WriteCore(string pngPath)
        {
            float t0 = Time.realtimeSinceStartup;
            Endoscope scope = UnityEngine.Object.FindAnyObjectByType<Endoscope>();
            Camera cam = scope != null && scope.Camera != null ? scope.Camera : Camera.main;
            bool inScope = scope != null && scope.InScope && cam == scope.Camera;
            int w = Screen.width, h = Screen.height;
            string json = Path.Combine(Path.GetDirectoryName(pngPath) ?? "", Path.GetFileNameWithoutExtension(pngPath) + ".labels.json");
            var seen = new Dictionary<string, Seen>();
            int rays = 0;
            string note = "";
            if (cam == null) note = "no camera";
            else if (!inScope) note = "room view: not labelled (the clearance field knows only the inside of the abdomen)";
            else
            {
                ScopeClearance field = UnityEngine.Object.FindAnyObjectByType<ScopeClearance>();
                DissectWorld world = DissectWorld.Instance;
                if (field == null && world == null) note = "no clearance field and no particle world";
                // the instruments' capsules (world), the scope left out
                var ca = new Vector3[64]; var cb = new Vector3[64]; var cr = new float[64]; var cn = new string[64];
                int nc = 0;
                foreach (LapInstrument li in LapInstrument.All)
                {
                    if (li == null || !li.isActiveAndEnabled || li.Tool == LapTool.Scope || nc + 2 > ca.Length) continue;
                    int n0 = nc;
                    nc = li.DentCapsules(ca, cb, cr, nc);
                    for (int k = n0; k < nc; k++) cn[k] = li.name;
                }
                float maskR = 0.5f * scope.MaskDiameter * h;
                Vector2 mid = new Vector2(0.5f * w, 0.5f * h);
                for (int j = 0; j < Rows; j++)
                    for (int i = 0; i < Cols; i++)
                    {
                        float sx = (i + 0.5f) * w / Cols, sy = (j + 0.5f) * h / Rows;      // screen pixels, y up
                        if ((new Vector2(sx, sy) - mid).magnitude > maskR) continue;
                        rays++;
                        Ray ray = cam.ScreenPointToRay(new Vector3(sx, sy, 0f));
                        Vector3 dir = ray.direction.normalized;
                        float s = Mathf.Max(cam.nearClipPlane, 0.001f);
                        string what = null, kind = "tissue";
                        while (s < MaxRay)
                        {
                            Vector3 q = cam.transform.position + dir * s;
                            float d = 0.03f; string name = null; string k2 = "tissue";
                            if (world != null) { float dw = world.ClearanceAt(q, out string o); if (dw < d) { d = dw; name = o; } }
                            if (field != null) { float ds = field.Distance(q, 0.03f); if (ds < d) { d = ds; name = null; k2 = "static"; } }
                            for (int c = 0; c < nc; c++) { float dt = SegDist(q, ca[c], cb[c]) - cr[c]; if (dt < d) { d = dt; name = cn[c]; k2 = "tool"; } }
                            if (d < Hit)
                            {
                                kind = k2 == "tool" ? "tool" : "tissue";
                                if (k2 == "static" || name == null || name.StartsWith("static organ", StringComparison.Ordinal))
                                {
                                    // the field names an organ inside it only: looked for up to 2 cm further along the ray
                                    string o = null;
                                    if (field != null) for (float deeper = 0f; deeper <= 0.02f && string.IsNullOrEmpty(o); deeper += 0.003f) o = field.OrganAt(q + dir * deeper);
                                    if (!string.IsNullOrEmpty(o)) name = o;
                                    else if (name == null) name = "the wall or a soft body";
                                }
                                what = name;
                                break;
                            }
                            s += Mathf.Max(MinStep, d);
                        }
                        if (what == null) continue;
                        if (!seen.TryGetValue(what, out Seen e)) seen[what] = e = new Seen { Name = what, Kind = kind };
                        e.Px.Add(new Vector2(sx, h - sy));      // PNG pixels: y from the top
                        e.Depth.Add(s);
                    }
            }
            var list = new List<Seen>(seen.Values);
            list.Sort((a, b) => b.Px.Count.CompareTo(a.Px.Count));
            var sb = new StringBuilder();
            CultureInfo inv = CultureInfo.InvariantCulture;
            sb.Append("{\n  \"image\": ").Append(Q(Path.GetFileName(pngPath))).Append(",\n  \"width\": ").Append(w).Append(",\n  \"height\": ").Append(h)
              .Append(",\n  \"camera\": ").Append(Q(inScope ? "scope" : "room")).Append(",\n  \"grid\": [").Append(Cols).Append(", ").Append(Rows).Append("],\n  \"rays\": ").Append(rays)
              .Append(",\n  \"note\": ").Append(Q(note)).Append(",\n  \"organs\": [");
            int written = 0;
            foreach (Seen e in list)
            {
                if (e.Px.Count < 2) continue;
                Vector2 mean = Vector2.zero;
                foreach (Vector2 p in e.Px) mean += p;
                mean /= e.Px.Count;
                Vector2 best = e.Px[0]; float bd = float.MaxValue;
                foreach (Vector2 p in e.Px) { float dd = (p - mean).sqrMagnitude; if (dd < bd) { bd = dd; best = p; } }
                var depths = new List<float>(e.Depth); depths.Sort();
                sb.Append(written++ > 0 ? "," : "").Append("\n    {\"name\": ").Append(Q(e.Name)).Append(", \"kind\": ").Append(Q(e.Kind))
                  .Append(", \"x\": ").Append(best.x.ToString("0", inv)).Append(", \"y\": ").Append(best.y.ToString("0", inv))
                  .Append(", \"mean_x\": ").Append(mean.x.ToString("0", inv)).Append(", \"mean_y\": ").Append(mean.y.ToString("0", inv))
                  .Append(", \"rays\": ").Append(e.Px.Count).Append(", \"share\": ").Append((rays > 0 ? (float)e.Px.Count / rays : 0f).ToString("0.000", inv))
                  .Append(", \"depth_mm\": ").Append((depths[depths.Count / 2] * 1000f).ToString("0", inv)).Append('}');
            }
            sb.Append(written > 0 ? "\n  ]\n}\n" : "]\n}\n");
            File.WriteAllText(json, sb.ToString().Replace("\r\n", "\n"));
            Debug.Log("[Surgeo] Shot labels: " + json + ": " + written + " organs and instruments from " + rays + " rays in " + ((Time.realtimeSinceStartup - t0) * 1000f).ToString("0") + " ms" + (note.Length > 0 ? " (" + note + ")" : "") + ".");
        }

        static float SegDist(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a; float l = ab.sqrMagnitude;
            float t = l > 1e-12f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / l) : 0f;
            return (p - (a + ab * t)).magnitude;
        }

        static string Q(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 32 || c > 126) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }
    }
}

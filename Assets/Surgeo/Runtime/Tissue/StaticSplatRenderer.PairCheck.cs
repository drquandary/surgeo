using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// "-surgeo-selfcheck-static-pairs 1" (player, with -surgeo-selfcheck 1; default off): check (x), static organs inside each other.
    ///
    /// The other checks cover world-vs-static (g) and world-vs-world (h); two static organs drawn through each other (run N1: the yellow
    /// transverse mesocolon cutting through the colon in a jagged line, the tilt sliding the colon into the kidney) had no check. At every step's
    /// report: the drawn surface of each static organ with a kept depth grid (its current mesh: the blends and OrganGive included, up to 3000
    /// of its vertices) is read in every other organ's depth grid whose box it meets (StaticSplatRenderer.Depth.cs: DepthLocal takes the point
    /// back to that organ's rest pose; parts the world has are skipped). One line per step: the worst pair whose vertex is in the scope's
    /// picture (in front of the lens, inside its view, within 30 cm), its depth, the worst pair anywhere, and how many pairs pass the limit;
    /// FAIL when an in-view pair is deeper than 3 mm (the grids' 2 mm cells read to the nearest cell). Up to 5 more lines name the deepest pairs (INFO).
    /// Rest and motion apart: each pair's depth at the first report (the first step, before the tilt and the moves) is its rest overlap;
    /// the depth over it later is motion-made (rest_mm / motion_mm on the line, the worst in-view pair of each).
    /// </summary>
    public sealed partial class StaticSplatRenderer
    {
        internal static readonly bool PairCheckOn = SurgeoCommandLine.RawValue("-surgeo-selfcheck-static-pairs") == "1" || SurgeoCommandLine.RawValue("-surgeo-selfcheck-static-pairs") == "2";
        // -surgeo-selfcheck-static-pairs 2: as 1, but two pieces of one structure (the same name after the id: the atlas cuts the jejunum and the ileum
        // into pieces that nest at their joints) are counted apart (pieces_apart=N), not as organs inside each other (run N2: most of the 142 pairs)
        static readonly bool s_PairPieces = SurgeoCommandLine.RawValue("-surgeo-selfcheck-static-pairs") == "2";
        static bool PairPieces(string a, string b)
        {
            int i = a.IndexOf(' '), j = b.IndexOf(' ');
            return i > 0 && j > 0 && a != b && string.CompareOrdinal(a, i + 1, b, j + 1, int.MaxValue) == 0;
        }
        const float PairLimit = 0.003f, PairViewFar = 0.3f;
        const int PairMaxVerts = 3000;
        static Endoscope s_PairScope;
        static bool s_PairSaid;
        // the rest overlap: each pair's depth at the first report (before the tilt and the case's moves); later depth over it is motion-made
        static Dictionary<(string, string), float> s_PairRest;

        public static void StaticPairsReport(string head, string step)
        {
            if (!PairCheckOn) return;
            if (!s_PairSaid) { s_PairSaid = true; Debug.Log("[Surgeo] static-pairs: on (-surgeo-selfcheck-static-pairs 1): check (x), static organs inside each other, at every step's report."); }
            if (s_Depth.Count < 2) { Debug.Log(head + "static_pair step='" + step + "' fewer than 2 static organs kept a depth grid INFO"); return; }
            if (s_PairScope == null) s_PairScope = Object.FindFirstObjectByType<Endoscope>();
            Camera cam = s_PairScope != null ? s_PairScope.Camera : null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var worst = new Dictionary<(string, string), (float depth, bool view)>();
            var near = new List<DepthGrid>();
            var pieces = s_PairPieces ? new HashSet<(string, string)>() : null;
            foreach (DepthGrid a in s_Depth)
            {
                if (a.T == null || a.F == null || a.R == null || a.F.sharedMesh == null || !a.F.sharedMesh.isReadable) continue;
                DepthState(a);
                if (a.Whole) continue;
                Bounds ab = a.R.bounds;
                near.Clear();
                foreach (DepthGrid b in s_Depth)
                    if (b != a && b.T != null && b.R != null && b.R.bounds.Intersects(ab))
                    {
                        if (pieces != null && PairPieces(a.Name, b.Name)) { pieces.Add(string.CompareOrdinal(a.Name, b.Name) < 0 ? (a.Name, b.Name) : (b.Name, a.Name)); continue; }
                        near.Add(b);
                    }
                if (near.Count == 0) continue;
                Vector3[] v = a.F.sharedMesh.vertices;
                int stride = Mathf.Max(1, v.Length / PairMaxVerts);
                Matrix4x4 l2w = a.F.transform.localToWorldMatrix;
                for (int i = 0; i < v.Length; i += stride)
                {
                    Vector3 p = l2w.MultiplyPoint3x4(v[i]);
                    if (DepthSkip(a, p)) continue;
                    bool view = false;
                    if (cam != null)
                    {
                        Vector3 vp = cam.WorldToViewportPoint(p);
                        view = vp.z > 0f && vp.z < PairViewFar && vp.x >= 0f && vp.x <= 1f && vp.y >= 0f && vp.y <= 1f;
                    }
                    foreach (DepthGrid b in near)
                    {
                        if (!b.R.bounds.Contains(p) || DepthSkip(b, p)) continue;
                        Vector3 u = (DepthLocal(b, p) - b.Origin) / b.Cell;
                        int x = Mathf.FloorToInt(u.x), y = Mathf.FloorToInt(u.y), z = Mathf.FloorToInt(u.z);
                        if (x < 0 || y < 0 || z < 0 || x >= b.Nx || y >= b.Ny || z >= b.Nz) continue;
                        float d = b.D[x + b.Nx * y + b.Nx * b.Ny * z] * DepthUnit;
                        if (d <= 0f) continue;
                        var key = string.CompareOrdinal(a.Name, b.Name) < 0 ? (a.Name, b.Name) : (b.Name, a.Name);
                        worst.TryGetValue(key, out var w);
                        // keep the deepest; an in-view reading counts for the verdict
                        if (view && (!w.view || d > w.depth)) w = (d, true);
                        else if (!w.view && d > w.depth) w = (d, false);
                        worst[key] = w;
                    }
                }
            }
            bool first = s_PairRest == null;
            if (first) { s_PairRest = new Dictionary<(string, string), float>(); foreach (var kv in worst) s_PairRest[kv.Key] = kv.Value.depth; }
            string inPair = "none", anyPair = "none", restPair = "none", motPair = "none";
            float inD = 0f, anyD = 0f, restD = 0f, motD = 0f;
            int over = 0;
            foreach (var kv in worst)
            {
                string pn = kv.Key.Item1 + " | " + kv.Key.Item2;
                if (kv.Value.depth > anyD) { anyD = kv.Value.depth; anyPair = pn; }
                if (kv.Value.view && kv.Value.depth > inD) { inD = kv.Value.depth; inPair = pn; }
                if (kv.Value.depth > PairLimit) over++;
                s_PairRest.TryGetValue(kv.Key, out float r0);
                float rest = Mathf.Min(r0, kv.Value.depth), mot = kv.Value.depth - rest;
                if (kv.Value.view && rest > restD) { restD = rest; restPair = pn; }
                if (kv.Value.view && mot > motD) { motD = mot; motPair = pn; }
            }
            bool pass = inD <= PairLimit;
            Debug.Log(head + "static_pair step='" + step + "' pair='" + inPair + "' depth_mm=" + (inD * 1000f).ToString("0.00") + " in_view=1 worst_any_pair='" + anyPair + "' worst_any_mm=" + (anyD * 1000f).ToString("0.00") +
                      " rest_pair='" + restPair + "' rest_mm=" + (restD * 1000f).ToString("0.00") + " motion_pair='" + motPair + "' motion_mm=" + (motD * 1000f).ToString("0.00") + (first ? " baseline=this_step" : "") + " pairs_over_limit=" + over + " pairs_touching=" + worst.Count + (pieces != null ? " pieces_apart=" + pieces.Count : "") + " limit_mm=" + (PairLimit * 1000f).ToString("0.0") + " scope=" + (cam != null ? 1 : 0) + " cost_ms=" + watch.ElapsedMilliseconds + " " + (pass ? "PASS" : "FAIL"));
            var list = new List<KeyValuePair<(string, string), (float depth, bool view)>>(worst);
            list.Sort((p, q) => q.Value.depth.CompareTo(p.Value.depth));
            for (int k = 0; k < list.Count && k < 5; k++)
                Debug.Log(head + "static_pair_top step='" + step + "' pair='" + list[k].Key.Item1 + " | " + list[k].Key.Item2 + "' depth_mm=" + (list[k].Value.depth * 1000f).ToString("0.00") + " in_view=" + (list[k].Value.view ? 1 : 0) + " INFO");
        }
    }
}

using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    public sealed partial class DissectWorld : MonoBehaviour
    {
        // ---- -surgeo-world-auto-add-route MM (default 0: off; nothing unless -surgeo-world-auto-add R is on). Static organs the tools' routes,
        // the work site or the moving organs press on become world tissue (particles), so they can give way. Two more ways for a static organ
        // (an OrganGive organ, or a plain tissue mesh of 200 vertices or more) to be an auto-add candidate, on top of the tool-point rule
        // (which they never change: they only look at organs that rule did not take as candidates):
        //  (a) ROUTE: a working port's straight line from its pivot to a planned work site (every working port the action's tool fits, to the
        //      plan's targets for that action, from 40 mm in, as the tool paths) passes within MM of at least 3 of its vertices;
        //  (b) CONTACT: at least 20 of its vertices lie within MM of a vertex of the world's organs (the -more organs, the data tissues) that
        //      itself lies within -surgeo-world-auto-add-route-site S (mm, default 60) of a tool point. Solids only (tubes and bodies):
        //      sheets are -surgeo-world-auto-add-touch's.
        // The organ is cropped as the tool-point candidates are, but round its own hit vertices (those within MM of the route or the world
        // organ), not round the tool points: the world takes the part within R of them, the rest stays static. The crop's radius is stored as
        // R + ReachTag (10 m), which AddInside / AutoDist read as "round the reach points" (no other code changes: the static skins, the static
        // level set, -surgeo-world-add-hold-edge and -surgeo-world-add-root all go through AddInside / AutoDist / AddClipped). So it is held at
        // the crop's edge and where it runs into fixed anatomy exactly as the other auto-add organs. The same rules as the other candidates
        // then apply (behind the lining, enclosing the ports, name not unique, a big vessel a tool path goes through, sheets 0, the budget, the
        // body limit, the fine box). Three more, for these only: left out when a MeshBlend moves the mesh (a crop of it would not move with its
        // static remainder; a sheet is taken whole and may), when a quarter or more of its vertices lie just inside a world organ (likely the
        // same organ twice: an atlas part under a CT one), and, for the lining test, reachability is tested on the short segment from the route
        // point or world-organ vertex to the organ's vertex. Ordered after every tool-point and touch candidate (lower priority for the budget).
        // Geometry only, no names. Log prefix "[Surgeo] world auto-add route:".
        static readonly float s_ReachM = Arg("-surgeo-world-auto-add-route", 0f) * 1e-3f;
        static readonly float s_ReachSiteM = Arg("-surgeo-world-auto-add-route-site", 60f) * 1e-3f;
        public static bool ReachWanted => s_ReachM > 0f && s_AutoR > 0f && !WorksetOn;      // -surgeo-world-workset 1: off (DissectWorld.Workset.cs)
        const float ReachTag = 10f;          // m: a crop radius over this is "round the reach points" (minus the tag)
        const float ReachSkipM = 0.04f;      // m: a route is tested from 40 mm in from the pivot (the wall), as the tool paths are

        /// <summary>One straight route of a tool: from a working port's pivot to one of the plan's targets (world, at rest).</summary>
        public struct ReachRoute { public Vector3 From, To; public string What; }

        static readonly List<Vector3> s_RoutePts = new List<Vector3>();
        static readonly List<int> s_RouteOf = new List<int>();
        static readonly List<string> s_RouteWhat = new List<string>();
        static Dictionary<long, List<int>> s_RouteCells;
        static Bounds s_RouteBox; static bool s_RouteBoxOk;
        static Dictionary<long, List<Vector3>> s_ReachCells;      // the hit vertices of the reach organs taken cropped: their crop is within R of these
        static readonly HashSet<string> s_ReachNames = new HashSet<string>();      // the entries the route and contact rules added

        /// <summary>The plan side says when the switch was given but the auto-add is off (then it does nothing).</summary>
        public static void ReachWarnIfIdle()
        {
            if (s_ReachM > 0f && s_AutoR <= 0f) Debug.LogWarning("[Surgeo] world auto-add route: -surgeo-world-auto-add-route " + (s_ReachM * 1e3f).ToString("0.0") + " given but -surgeo-world-auto-add is off: nothing is added for the routes.");
        }

        /// <summary>The tools' routes (LapSurgeonBase.Reach.cs), sampled every min(2 mm, MM/2) from 40 mm in, into cells of MM.</summary>
        public static void SetReachRoutes(List<ReachRoute> routes)
        {
            s_RoutePts.Clear(); s_RouteOf.Clear(); s_RouteWhat.Clear(); s_RouteCells = new Dictionary<long, List<int>>(); s_RouteBoxOk = false;
            if (!ReachWanted || routes == null) return;
            float step = Mathf.Min(0.002f, 0.5f * s_ReachM), c = RouteCell;
            int lines = 0;
            foreach (ReachRoute r in routes)
            {
                Vector3 d = r.To - r.From; float len = d.magnitude;
                if (len <= ReachSkipM) continue;
                int id = s_RouteWhat.Count; s_RouteWhat.Add(r.What); lines++;
                int n = Mathf.Max(1, Mathf.CeilToInt((len - ReachSkipM) / step));
                for (int i = 0; i <= n; i++)
                {
                    Vector3 p = r.From + d * ((ReachSkipM + (len - ReachSkipM) * i / n) / len);
                    long k = TouchKey(p, c);
                    if (!s_RouteCells.TryGetValue(k, out List<int> l)) s_RouteCells[k] = l = new List<int>();
                    l.Add(s_RoutePts.Count); s_RoutePts.Add(p); s_RouteOf.Add(id);
                    if (!s_RouteBoxOk) { s_RouteBox = new Bounds(p, Vector3.zero); s_RouteBoxOk = true; } else s_RouteBox.Encapsulate(p);
                }
            }
            Debug.Log("[Surgeo] world auto-add route: on (-surgeo-world-auto-add-route " + (s_ReachM * 1e3f).ToString("0.0") + " mm, contact within " + (s_ReachSiteM * 1e3f).ToString("0") + " mm of the work): " + lines + " routes (every working port each tool fits, to the plan's targets), " +
                      s_RoutePts.Count + " points from " + (ReachSkipM * 1e3f).ToString("0") + " mm in, every " + (step * 1e3f).ToString("0.0") + " mm; static organs within " + (s_ReachM * 1e3f).ToString("0.0") + " mm of them, or solids against the world's organs near the work, are candidates.");
        }

        static float RouteCell => Mathf.Max(0.002f, s_ReachM);

        /// <summary>The nearest route point within MM of p; false when none.</summary>
        static bool RouteNear(Vector3 p, out float dist, out int idx)
        {
            dist = float.MaxValue; idx = -1;
            if (s_RouteCells == null || s_RouteCells.Count == 0) return false;
            float c = RouteCell, best = s_ReachM * s_ReachM;
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                if (s_RouteCells.TryGetValue(TouchKey(p + new Vector3(dx * c, dy * c, dz * c), c), out List<int> l))
                    foreach (int i in l) { float d = (s_RoutePts[i] - p).sqrMagnitude; if (d <= best) { best = d; idx = i; } }
            if (idx < 0) return false;
            dist = Mathf.Sqrt(best); return true;
        }

        /// <summary>AutoDist for a crop round the reach points (r without the tag): the distance to the nearest within r, or r + 1.</summary>
        static float ReachDist(Vector3 p, float r)
        {
            if (s_ReachCells == null) return r + 1f;
            float c = Mathf.Max(1e-3f, s_AutoR);
            int cx = Mathf.FloorToInt(p.x / c), cy = Mathf.FloorToInt(p.y / c), cz = Mathf.FloorToInt(p.z / c);
            int reach = Mathf.Max(1, Mathf.CeilToInt(r / c));
            float best = float.MaxValue;
            for (int x = -reach; x <= reach; x++) for (int y = -reach; y <= reach; y++) for (int z = -reach; z <= reach; z++)
            {
                if (!s_ReachCells.TryGetValue(AutoKey(cx + x, cy + y, cz + z), out List<Vector3> l)) continue;
                foreach (Vector3 q in l) { float d = (q - p).sqrMagnitude; if (d < best) best = d; }
            }
            return best == float.MaxValue ? r + 1f : Mathf.Sqrt(best);
        }

        /// <summary>A taken (cropped) reach organ's hit vertices join the crop points.</summary>
        static void ReachAddPoints(List<Vector3> pts)
        {
            s_ReachCells ??= new Dictionary<long, List<Vector3>>();
            float c = Mathf.Max(1e-3f, s_AutoR);
            foreach (Vector3 p in pts)
            {
                long k = AutoKey(Mathf.FloorToInt(p.x / c), Mathf.FloorToInt(p.y / c), Mathf.FloorToInt(p.z / c));
                if (!s_ReachCells.TryGetValue(k, out List<Vector3> l)) s_ReachCells[k] = l = new List<Vector3>();
                l.Add(p);
            }
        }

        /// <summary>The world's organs' vertices (with normals) at rest, in cells of MM; Site: within S of a tool point.</summary>
        sealed class ReachWorld
        {
            public readonly List<Vector3> P = new List<Vector3>(), N = new List<Vector3>();
            public readonly List<bool> Site = new List<bool>();
            public readonly Dictionary<long, List<int>> Cells = new Dictionary<long, List<int>>();
            public Bounds SiteBox; public bool SiteOk; public int Meshes, Sites;
            public readonly HashSet<MeshFilter> Moved = new HashSet<MeshFilter>();
            public readonly Dictionary<MeshFilter, string> BlendOf = new Dictionary<MeshFilter, string>();
        }

        static ReachWorld ReachWorldBuild(List<MeshFilter> allC)
        {
            var w = new ReachWorld();
            var tool = new List<Vector3>();
            if (s_AutoCells != null) foreach (var kv in s_AutoCells) tool.AddRange(kv.Value);
            Bounds tb = new Bounds(); bool tbOk = false;
            foreach (Vector3 q in tool) { if (!tbOk) { tb = new Bounds(q, Vector3.zero); tbOk = true; } else tb.Encapsulate(q); }
            if (tbOk) tb.Expand(2f * s_ReachSiteM);
            float s2 = s_ReachSiteM * s_ReachSiteM, c = RouteCell;
            var meshes = new List<MeshFilter>();
            foreach (MeshFilter wf in allC) if (wf != null && ClassOf(wf.name) > 0) meshes.Add(wf);
            foreach (WorldTissue wt in WorldTissue.All) { if (wt == null) continue; MeshFilter mf = wt.GetComponent<MeshFilter>(); if (mf != null && !meshes.Contains(mf)) meshes.Add(mf); }
            foreach (MeshFilter wf in meshes)
            {
                if (wf.sharedMesh == null || !wf.sharedMesh.isReadable) continue;
                Vector3[] v = wf.sharedMesh.vertices, nr = wf.sharedMesh.normals;
                bool hasN = nr != null && nr.Length == v.Length;
                Matrix4x4 l2w = wf.transform.localToWorldMatrix; w.Meshes++;
                for (int i = 0; i < v.Length; i++)
                {
                    Vector3 q = l2w.MultiplyPoint3x4(v[i]);
                    Vector3 n = hasN ? l2w.MultiplyVector(nr[i]).normalized : Vector3.zero;
                    bool site = false;
                    if (tbOk && tb.Contains(q)) foreach (Vector3 t in tool) if ((t - q).sqrMagnitude <= s2) { site = true; break; }
                    long k = TouchKey(q, c);
                    if (!w.Cells.TryGetValue(k, out List<int> l)) w.Cells[k] = l = new List<int>();
                    l.Add(w.P.Count); w.P.Add(q); w.N.Add(n); w.Site.Add(site);
                    if (site) { w.Sites++; if (!w.SiteOk) { w.SiteBox = new Bounds(q, Vector3.zero); w.SiteOk = true; } else w.SiteBox.Encapsulate(q); }
                }
            }
            foreach (MeshBlend bl in FindObjectsByType<MeshBlend>(FindObjectsSortMode.None))
                if (bl != null) foreach (MeshBlend.Entry e in bl.Entries) if (e.Filter != null && !w.BlendOf.ContainsKey(e.Filter)) w.BlendOf[e.Filter] = bl.Label;
            Debug.Log("[Surgeo] world auto-add route: " + w.P.Count + " vertices of " + w.Meshes + " world organs (the -more organs and the data tissues), " + w.Sites + " of them within " + (s_ReachSiteM * 1e3f).ToString("0") + " mm of a tool point (the contact rule's work site).");
            return w;
        }

        /// <summary>Whether a mesh's bounds come within MM of a route or of the world's organs near the work (else it is not looked at).</summary>
        static bool ReachBoundsNear(Bounds b, ReachWorld w)
        {
            b.Expand(2f * s_ReachM);
            return (s_RouteBoxOk && b.Intersects(s_RouteBox)) || (w != null && w.SiteOk && b.Intersects(w.SiteBox));
        }

        /// <summary>What the route and contact rules found on one mesh.</summary>
        sealed class ReachHit
        {
            public bool ByRoute, BySite;
            public int RouteN, SiteN, InsideN, CropN, Vertices;
            public float Gap = float.MaxValue;
            public Vector3 Lo = Vector3.positiveInfinity, Hi = Vector3.negativeInfinity;
            public readonly List<Vector3> Pts = new List<Vector3>(), Src = new List<Vector3>();
            public string Why = "";
            public float InsideShare => Vertices > 0 ? (float)InsideN / Vertices : 0f;
        }

        /// <summary>The route and contact rules on one mesh's world vertices; null when neither holds. Sets near3 to the crop (within R of the hits).</summary>
        static ReachHit ReachTest(Vector3[] w3, bool[] near3, float R, ReachWorld w)
        {
            var h = new ReachHit { Vertices = w3.Length };
            var rp = new List<int>(); var rs = new List<Vector3>(); var sp = new List<int>(); var ss = new List<Vector3>();
            var routes = new Dictionary<int, int>();
            float mm = s_ReachM, mm2 = mm * mm, c = RouteCell, gapR = float.MaxValue, gapS = float.MaxValue;
            for (int i = 0; i < w3.Length; i++)
            {
                Vector3 q = w3[i];
                if (RouteNear(q, out float dr, out int ri))
                {
                    rp.Add(i); rs.Add(s_RoutePts[ri]); gapR = Mathf.Min(gapR, dr);
                    int id = s_RouteOf[ri]; routes.TryGetValue(id, out int rc); routes[id] = rc + 1;
                }
                if (w == null || w.Cells.Count == 0) continue;
                int nearAny = -1, nearSite = -1; float bAny = mm2, bSite = mm2;
                for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                    if (w.Cells.TryGetValue(TouchKey(q + new Vector3(dx * c, dy * c, dz * c), c), out List<int> l))
                        foreach (int k in l)
                        {
                            float d = (w.P[k] - q).sqrMagnitude;
                            if (d <= bAny) { bAny = d; nearAny = k; }
                            if (w.Site[k] && d <= bSite) { bSite = d; nearSite = k; }
                        }
                if (nearAny >= 0 && w.N[nearAny].sqrMagnitude > 0.5f && Vector3.Dot(q - w.P[nearAny], w.N[nearAny]) < 0f) h.InsideN++;
                if (nearSite >= 0) { sp.Add(i); ss.Add(w.P[nearSite]); gapS = Mathf.Min(gapS, Mathf.Sqrt(bSite)); }
            }
            h.RouteN = rp.Count; h.SiteN = sp.Count;
            h.ByRoute = rp.Count >= 3; h.BySite = sp.Count >= 20;
            if (!h.ByRoute && !h.BySite) return null;
            if (h.ByRoute) { foreach (int i in rp) h.Pts.Add(w3[i]); h.Src.AddRange(rs); h.Gap = gapR; }
            if (h.BySite) { foreach (int i in sp) h.Pts.Add(w3[i]); h.Src.AddRange(ss); h.Gap = Mathf.Min(h.Gap, gapS); }
            // the crop: the vertices within R of the hits
            var cells = new Dictionary<long, List<Vector3>>(); float cr = Mathf.Max(1e-3f, R), r2 = R * R;
            foreach (Vector3 p in h.Pts) { long k = TouchKey(p, cr); if (!cells.TryGetValue(k, out List<Vector3> l)) cells[k] = l = new List<Vector3>(); l.Add(p); }
            for (int i = 0; i < w3.Length; i++)
            {
                bool inC = false;
                for (int dx = -1; dx <= 1 && !inC; dx++) for (int dy = -1; dy <= 1 && !inC; dy++) for (int dz = -1; dz <= 1 && !inC; dz++)
                    if (cells.TryGetValue(TouchKey(w3[i] + new Vector3(dx * cr, dy * cr, dz * cr), cr), out List<Vector3> l))
                        foreach (Vector3 p in l) if ((p - w3[i]).sqrMagnitude <= r2) { inC = true; break; }
                near3[i] = inC;
                if (!inC) continue;
                h.CropN++; h.Lo = Vector3.Min(h.Lo, w3[i]); h.Hi = Vector3.Max(h.Hi, w3[i]);
            }
            var sb = new System.Text.StringBuilder();
            if (h.ByRoute)
            {
                sb.Append("ROUTE: ").Append(rp.Count).Append(" vertices within ").Append((mm * 1e3f).ToString("0.0")).Append(" mm of ").Append(routes.Count).Append(" tool route(s) (nearest ").Append((gapR * 1e3f).ToString("0.0")).Append(" mm");
                int shown = 0;
                foreach (var kv in routes) { if (shown++ >= 2) { sb.Append(", ..."); break; } sb.Append(", '").Append(s_RouteWhat[kv.Key]).Append("' ").Append(kv.Value); }
                sb.Append(")");
            }
            if (h.BySite) sb.Append(h.ByRoute ? "; " : "").Append("CONTACT: ").Append(sp.Count).Append(" vertices within ").Append((mm * 1e3f).ToString("0.0")).Append(" mm of the world's organs near the work (nearest ").Append((gapS * 1e3f).ToString("0.0")).Append(" mm)");
            else if (sp.Count > 0) sb.Append("; ").Append(sp.Count).Append(" vertices against the world's organs near the work (under 20)");
            sb.Append("; ").Append((h.InsideShare * 100f).ToString("0")).Append(" % of its vertices just inside a world organ; crop: ").Append(h.CropN).Append(" of ").Append(w3.Length).Append(" vertices within ").Append((R * 1e3f).ToString("0")).Append(" mm of the hits (-surgeo-world-auto-add-route)");
            h.Why = sb.ToString();
            return h;
        }

        /// <summary>The lining test for a reach candidate: of its hits (at most 300, evenly spread) the share whose short segment from the route
        /// point or world-organ vertex does not cross the lining; at least 20 % keeps it.</summary>
        static bool ReachLiningOk(MeshCollider col, ReachHit h, out string note)
        {
            int stride = Mathf.Max(1, h.Pts.Count / 300), tested = 0, ok = 0;
            for (int k = 0; k < h.Pts.Count && k < h.Src.Count; k += stride)
            {
                tested++;
                Vector3 a = h.Src[k], dir = h.Pts[k] - a; float len = dir.magnitude;
                if (len < 1e-4f || !col.Raycast(new Ray(a, dir / len), out _, len)) ok++;
            }
            note = ok + " of " + tested + " route or contact points reachable";
            return tested == 0 || ok >= 0.2f * tested;
        }

        /// <summary>For a reach candidate after its shape is known: null to keep it, else why it is left out.</summary>
        static string ReachRefuse(ReachHit h, MeshFilter f, string cls, ReachWorld w)
        {
            if (!h.ByRoute && cls == "sheet") return "a sheet against the world's organs and on no route: -surgeo-world-auto-add-touch's, not this rule's";
            if (h.InsideShare >= 0.25f) return (h.InsideShare * 100f).ToString("0") + " % of its vertices lie just inside a world organ (likely the same organ twice)";
            if (cls != "sheet" && w != null && w.BlendOf.TryGetValue(f, out string bl)) return "moved by the blend '" + bl + "' (a crop of it would not move with its static remainder)";
            return null;
        }
    }
}

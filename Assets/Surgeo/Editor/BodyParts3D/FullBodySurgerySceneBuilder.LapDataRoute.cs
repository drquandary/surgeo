using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    public static partial class FullBodySurgerySceneBuilder
    {
        /// <summary>
        /// "-surgeo-data-route 1" (scene build; default off): a data case's tubes are laid OUTSIDE the anatomy, and the static vessels
        /// and ducts are taken out of the case's organs.
        ///
        /// Why (runs N1 to N6, 2026-12-09): the cholecystectomy never got past Calot's triangle. Offline on N5's build: 141 of 312 cystic
        /// duct rod vertices, 27 of 248 cystic artery rod vertices and 307 of 884 Calot slab vertices lay INSIDE the gall bladder at rest
        /// (up to 3.8 mm deep), and 188 of the artery's 248 inside the liver; the hepatic portal vein, the left and right portal veins and
        /// the common hepatic duct (static, atlas) ran up to 5.6 mm inside the gall bladder's neck. The CT patient's gall bladder (30 cm3,
        /// 82 mm long, its neck pointing medially and back) is placed on the atlas one (17 cm3) by its centre, so the atlas's cystic duct
        /// (FJ3080, 16 mm, from the common hepatic duct up to the atlas neck) and the artery's landmarks (the hepatic artery proper's top,
        /// inside the liver) fall in the CT organs. Seams and clip sites started inside the gall bladder, the pouch grasp met static
        /// vessels, the clip applier's working end met gall bladder and (pinned, lifted) liver particles.
        ///
        /// With the switch on (all data; generic, no organ names in code):
        /// (1) an organ with ClearStaticsMm (case.json) moves each static part of a vessel or duct look (Artery, Vein, Bile) that lies in
        ///     it or within ClearStaticsMm of it out to that far: each such vertex is pushed along the way out of the organ (from its
        ///     nearest surface point) to the clearance, and the push is spread over the part (each vertex takes the largest push within
        ///     3 mm of it, fading to none at 9 mm), so a vessel's cross-section moves as a whole and it bends rather than flattens.
        ///     3 rounds. New mesh assets (Routed/ID_clear); the part's blend entries (gas, tilt, moves) get the same displacement.
        /// (2) a tube with RouteRoot is laid on a line found outside: its end on EndAt's surface within RouteNeckMm of the organ's neck
        ///     (the end of its long axis, PCA of its rest vertices, nearer the root part), where a point need = radius + clearance + 0.5 mm
        ///     out along the surface's normal is clear; its root a vertex of RouteRoot whose point radius + 0.5 mm out is clear of the
        ///     organ and RouteAround. The pair: up to 150 ends, for each the 40 nearest roots at least RouteMinMm apart, cost the straight
        ///     length plus 20 x its length that is not clear. The line: points about 1 mm apart from the root to the end, relaxed 200
        ///     rounds (each point a 0.3 step to its neighbours' middle, then pushed out of whatever it is nearer than asked, at most
        ///     0.5 mm a round, then the points evened), the root part's and the organ's clearances ramping in over 4 mm from the root
        ///     and the end. When no pair is found: the old line (warning). The tube's build goes on as before (its end into EndAt, its
        ///     root pins, the sheets on it).
        /// Logs: "[Surgeo] data route: ..." (one line at the start, one per moved static part, one per routed tube with its clearances).
        /// Off: nothing here runs; the build is as before. The offline model of it: Tools/Regress/calot_route_check.py.
        /// </summary>
        static bool DataRoute => SurgeoCommandLine.RawValue("-surgeo-data-route") == "1";

        public sealed partial class LapDataCase
        {
            const float RouteFlat = 0.003f, RouteFall = 0.006f, RouteStep = 0.001f, RouteRamp = 0.004f;
            const int RouteRounds = 200, RouteEnds = 150, RouteRoots = 40;
            bool _routeSaid;

            void RouteSayOn()
            {
                if (_routeSaid) return;
                _routeSaid = true;
                Debug.Log("[Surgeo] data route: on (-surgeo-data-route 1): static vessels and ducts are moved out of the case's organs (ClearStaticsMm) and tubes with a RouteRoot are laid on lines found outside the anatomy (LapDataRoute.cs).");
            }

            /// <summary>A mesh kept clear of: its inside test, its outward facing (+1 or -1) and the extra (m) taken off its distance.</summary>
            sealed class RouteKeep
            {
                public string Name; public MeshInsideTest Test; public float Facing = 1f, Extra, Cap = 0.006f; public float AskMm;
                public float Least = float.MaxValue;      // the least surface gap met along the final line (m), for the log
            }

            static RouteKeep KeepOf(string name, Vec3[] v, int[] t, float extra, float askMm)
            {
                var test = new MeshInsideTest { Cell = 0.004f };
                test.Build(v, v.Length, t, t.Length);
                double vol = 0;
                for (int i = 0; i + 2 < t.Length; i += 3) vol += Vec3.Dot(v[t[i]], Vec3.Cross(v[t[i + 1]], v[t[i + 2]]));
                // the nearest-surface look reaches past what the clearance asks, so a far point always counts as clear
                return new RouteKeep { Name = name, Test = test, Facing = vol >= 0 ? 1f : -1f, Extra = extra, AskMm = askMm, Cap = Math.Max(0.006f, extra + askMm * 1e-3f + 0.003f) };
            }

            /// <summary>p's clearance from k (m): its distance to k's surface, negative inside, less k.Extra; away: the way out of k from p (zero when far).</summary>
            static float RouteClear(RouteKeep k, Vec3 p, out Vec3 away, float cap = 0f)
            {
                away = Vec3.Zero;
                if (cap <= 0f) cap = k.Cap;
                float d = k.Test.Nearest(p, cap, out Vec3 near, out int tri);
                if (tri < 0)
                {
                    // nothing within cap: far outside, or deep inside (then a farther look for the way out)
                    Vec3 lo = k.Test.Min, hi = k.Test.Max;
                    bool inBox = p.x >= lo.x && p.y >= lo.y && p.z >= lo.z && p.x <= hi.x && p.y <= hi.y && p.z <= hi.z;
                    if (!inBox || !k.Test.Inside(p)) return cap - k.Extra;
                    float dd = k.Test.Nearest(p, 0.06f, out Vec3 nn, out int tt);
                    if (tt >= 0) { Vec3 o = nn - p; float ol = o.Length; if (ol > 1e-7f) away = o * (1f / ol); return -dd - k.Extra; }
                    return -cap - k.Extra;
                }
                Vec3 off = p - near;
                float len = off.Length;
                Vec3 n = k.Test.TriangleNormal(tri) * k.Facing;
                float nl = n.Length;
                float s = len > 1e-7f && nl > 1e-12f ? Vec3.Dot(off, n) / (len * nl) : 0f;
                bool inside = Math.Abs(s) > 0.3f ? s < 0f : k.Test.Inside(p);
                if (len > 1e-7f) away = off * ((inside ? -1f : 1f) / len);
                else if (nl > 1e-12f) away = n * (1f / nl);
                return (inside ? -d : d) - k.Extra;
            }

            /// <summary>Per vertex, the outward unit normal (area weighted, by the mesh's facing).</summary>
            static Vec3[] RouteNormals(Vec3[] v, int[] t, float facing)
            {
                var n = new Vec3[v.Length];
                for (int i = 0; i + 2 < t.Length; i += 3)
                {
                    Vec3 f = Vec3.Cross(v[t[i + 1]] - v[t[i]], v[t[i + 2]] - v[t[i]]);
                    n[t[i]] += f; n[t[i + 1]] += f; n[t[i + 2]] += f;
                }
                for (int i = 0; i < n.Length; i++) { float l = n[i].Length; n[i] = l > 1e-20f ? n[i] * (facing / l) : Vec3.UnitY; }
                return n;
            }

            /// <summary>A static part's GameObject in this build (by part id), or null.</summary>
            static GameObject RouteStaticGo(LapContext x, BodyPartEntry part)
            {
                if (part == null || x.StaticParts == null) return null;
                foreach (var (p, go) in x.StaticParts) if (p != null && go != null && string.Equals(p.Id, part.Id, StringComparison.OrdinalIgnoreCase)) return go;
                return null;
            }

            /// <summary>
            /// A name's mesh in the catalog frame: a structure made before (its rest mesh), else a part (the CT stand-in when the catalog
            /// dropped it) as its static GameObject has it now (after (1)), else the catalog's mesh. False when none.
            /// </summary>
            bool RouteMesh(LapContext x, string name, string role, out Vec3[] v, out int[] t, out string label)
            {
                v = null; t = null; label = name;
                if (_rest.TryGetValue(name, out MeshData m) && m != null) { v = m.Positions; t = m.Triangles; return true; }
                BodyPartEntry e = StandInFor(x, name, role) ?? PositionFor(x, name, role);
                if (e?.Mesh == null) return false;
                label = e.Id + " " + e.Name;
                GameObject go = RouteStaticGo(x, e);
                MeshFilter f = go != null ? go.GetComponent<MeshFilter>() : null;
                if (f != null && f.sharedMesh != null && f.sharedMesh.isReadable && x.Root != null)
                {
                    Vector3[] mv = f.sharedMesh.vertices;
                    v = new Vec3[mv.Length];
                    for (int i = 0; i < mv.Length; i++) v[i] = CoreConvert.ToVec3(x.Root.InverseTransformPoint(f.transform.TransformPoint(mv[i])));
                    t = f.sharedMesh.triangles;
                    return true;
                }
                Vector3[] cv = e.Mesh.vertices;
                v = cv.Select(CoreConvert.ToVec3).ToArray();
                t = e.Mesh.triangles;
                return true;
            }

            // ---------------------------------------------------------------- (1) static vessels and ducts out of an organ

            /// <summary>(1): the static vessels and ducts in the organ s (or within s.ClearStaticsMm of it) moved out to that far.</summary>
            void RouteClearStatics(LapContext x, DataStructureSpec s)
            {
                if (s.ClearStaticsMm <= 0f || x.StaticParts == null || x.Root == null || !_rest.TryGetValue(s.Name, out MeshData organ) || organ == null) return;
                RouteSayOn();
                float clear = s.ClearStaticsMm * 1e-3f;
                RouteKeep k = KeepOf(s.Name, organ.Positions, organ.Triangles, 0f, s.ClearStaticsMm);
                Vec3 lo = k.Test.Min - new Vec3(clear + RouteFlat + RouteFall), hi = k.Test.Max + new Vec3(clear + RouteFlat + RouteFall);
                var blends = new List<MeshBlend> { x.Insufflation, x.Tilt };
                blends.AddRange(x.Moves.Values);
                int parts = 0, looked = 0;
                foreach (var (part, go) in x.StaticParts)
                {
                    if (part == null || go == null) continue;
                    if (part.Look != "Artery" && part.Look != "Vein" && part.Look != "Bile") continue;
                    MeshFilter f = go.GetComponent<MeshFilter>();
                    if (f == null || f.sharedMesh == null || !f.sharedMesh.isReadable) continue;
                    Mesh mesh = f.sharedMesh;
                    Vector3[] local = mesh.vertices;
                    var v = new Vec3[local.Length];
                    bool near = false;
                    for (int i = 0; i < local.Length; i++)
                    {
                        v[i] = CoreConvert.ToVec3(x.Root.InverseTransformPoint(f.transform.TransformPoint(local[i])));
                        near |= v[i].x >= lo.x && v[i].y >= lo.y && v[i].z >= lo.z && v[i].x <= hi.x && v[i].y <= hi.y && v[i].z <= hi.z;
                    }
                    if (!near) continue;
                    looked++;
                    Vec3[] was = (Vec3[])v.Clone();
                    int inBefore = 0, nearBefore = 0; float deepest = 0f;
                    for (int round = 0; round < 3; round++)
                    {
                        // the vertices that need it: in the organ, or nearer than the clearance; each its push
                        var src = new List<int>(); var push = new List<Vec3>(); var mag = new List<float>();
                        for (int i = 0; i < v.Length; i++)
                        {
                            Vec3 p = v[i];
                            if (p.x < lo.x || p.y < lo.y || p.z < lo.z || p.x > hi.x || p.y > hi.y || p.z > hi.z) continue;
                            float d = k.Test.Nearest(p, clear + 0.03f, out Vec3 q, out int tri);
                            if (tri < 0) continue;
                            bool inside = k.Test.Inside(p);
                            float sd = inside ? d : -d;     // + inside
                            if (sd <= -clear + 1e-5f) continue;
                            if (round == 0) { nearBefore++; if (inside) { inBefore++; deepest = Mathf.Max(deepest, d); } }
                            Vec3 off = p - q; float ol = off.Length;
                            Vec3 dir = ol > 1e-7f ? off * (1f / ol) : k.Test.TriangleNormal(tri).Normalized * k.Facing;
                            if (inside && ol > 1e-7f) dir = -dir;
                            src.Add(i); push.Add(dir * (sd + clear)); mag.Add(sd + clear);
                        }
                        if (src.Count == 0) break;
                        // spread: each vertex takes the largest push within RouteFlat of it, fading to none at RouteFlat + RouteFall
                        var best = new float[v.Length]; var u = new Vec3[v.Length];
                        float reach = RouteFlat + RouteFall, reach2 = reach * reach;
                        for (int a = 0; a < src.Count; a++)
                        {
                            Vec3 sp = v[src[a]];
                            for (int j = 0; j < v.Length; j++)
                            {
                                float r2 = Vec3.DistanceSq(v[j], sp);
                                if (r2 > reach2) continue;
                                float fade = Mathf.Clamp01(1f - (Mathf.Sqrt(r2) - RouteFlat) / RouteFall);
                                float w = mag[a] * fade;
                                if (w > best[j]) { best[j] = w; u[j] = push[a] * fade; }
                            }
                        }
                        for (int j = 0; j < v.Length; j++) if (best[j] > 0f) v[j] += u[j];
                    }
                    int moved = 0; float most = 0f;
                    for (int i = 0; i < v.Length; i++) { float dl = Vec3.Distance(v[i], was[i]); if (dl > 1e-6f) { moved++; most = Mathf.Max(most, dl); } }
                    if (moved == 0) continue;
                    int inAfter = 0, nearAfter = 0;
                    for (int i = 0; i < v.Length; i++)
                    {
                        float d = k.Test.Nearest(v[i], clear, out _, out int tri);
                        bool inside = (tri >= 0 || (v[i].x >= k.Test.Min.x && v[i].y >= k.Test.Min.y && v[i].z >= k.Test.Min.z && v[i].x <= k.Test.Max.x && v[i].y <= k.Test.Max.y && v[i].z <= k.Test.Max.z)) && k.Test.Inside(v[i]);
                        if (inside) inAfter++;
                        if (inside || (tri >= 0 && d < clear - 1e-4f)) nearAfter++;
                    }
                    // the new rest mesh (the part's own frame), and the same displacement on its blends' To
                    var nl = new Vector3[local.Length];
                    var delta = new Vector3[local.Length];
                    for (int i = 0; i < local.Length; i++)
                    {
                        nl[i] = f.transform.InverseTransformPoint(x.Root.TransformPoint(CoreConvert.ToVector3(v[i])));
                        delta[i] = nl[i] - local[i];
                    }
                    Mesh nm = UnityEngine.Object.Instantiate(mesh);
                    nm.vertices = nl; nm.RecalculateNormals(); nm.RecalculateBounds();
                    nm = SurgeoEditorUtil.SaveMeshAsset(nm, AssetFolder + "/Routed", part.Id + "_clear");
                    f.sharedMesh = nm;
                    MeshCollider mc = go.GetComponent<MeshCollider>();
                    if (mc != null && mc.sharedMesh == mesh) mc.sharedMesh = nm;
                    int blendEntries = 0;
                    foreach (MeshBlend b in blends)
                    {
                        if (b == null) continue;
                        for (int ei = 0; ei < b.Entries.Count; ei++)
                        {
                            MeshBlend.Entry e = b.Entries[ei];
                            if (e.Filter != f) continue;
                            bool sameTo = e.To == e.From;
                            e.From = nm;
                            if (sameTo) e.To = nm;
                            else if (e.To != null && e.To.isReadable && e.To.vertexCount == local.Length)
                            {
                                Vector3[] tv = e.To.vertices;
                                for (int i = 0; i < tv.Length; i++) tv[i] += delta[i];
                                Mesh to = UnityEngine.Object.Instantiate(e.To);
                                to.vertices = tv; to.RecalculateNormals(); to.RecalculateBounds();
                                e.To = SurgeoEditorUtil.SaveMeshAsset(to, AssetFolder + "/Routed", part.Id + "_clear_" + b.Label.Replace(' ', '_'));
                            }
                            b.Entries[ei] = e;
                            blendEntries++;
                        }
                    }
                    parts++;
                    Debug.Log("[Surgeo] data route: static " + part.Id + " " + part.Name + " out of " + s.Name + " to " + s.ClearStaticsMm.ToString("0.0") + " mm: " + inBefore + " vertices in it (deepest " + (deepest * 1000f).ToString("0.0") + " mm), " +
                              nearBefore + " within the clearance -> " + inAfter + " in it, " + nearAfter + " within it; " + moved + " of " + v.Length + " vertices moved, up to " + (most * 1000f).ToString("0.0") + " mm; " + blendEntries + " blend entries carried.");
                }
                Debug.Log("[Surgeo] data route: " + parts + " static vessels and ducts moved out of " + s.Name + " (" + looked + " near it looked at).");
            }

            // ---------------------------------------------------------------- (2) a tube's line outside

            /// <summary>(2): the tube's line from a clear root on RouteRoot to a clear point of EndAt near its neck. False (and the old line) when none.</summary>
            bool RouteLine(LapContext x, DataStructureSpec s, out BodyPartEntry e, out List<Vec3> pts, out List<float> rad, out float lineLength)
            {
                pts = null; rad = null; lineLength = 0f;
                e = s.Parts.Length > 0 ? PartFor(x, s.Parts[0], "tube '" + s.Name + "'") : null;
                RouteSayOn();
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                float r = (s.RadiusMm > 0f ? s.RadiusMm : 1f) * 1e-3f, clear = s.RouteClearMm * 1e-3f, need = r + clear;
                if (!_rest.TryGetValue(s.EndAt ?? "", out MeshData organ) || organ == null) { Debug.LogWarning("[Surgeo] data route: tube '" + s.Name + "': its EndAt '" + s.EndAt + "' is not a structure made before it; the old line."); return false; }
                if (!RouteMesh(x, s.RouteRoot, "tube '" + s.Name + "' RouteRoot", out Vec3[] rv, out int[] rt, out string rootLabel)) { Debug.LogWarning("[Surgeo] data route: tube '" + s.Name + "': RouteRoot '" + s.RouteRoot + "' not found; the old line."); return false; }
                BodyPartEntry rootPart = StandInFor(x, s.RouteRoot, "tube '" + s.Name + "' RouteRoot") ?? PositionFor(x, s.RouteRoot, "tube '" + s.Name + "' RouteRoot");
                if (e == null) e = rootPart ?? new BodyPartEntry { Id = s.Name, Name = s.Name, Look = string.IsNullOrEmpty(s.Look) ? "Artery" : s.Look };
                // the keep-outs: 0 the root part, 1 the organ, then RouteAround (each its own clearance: extra = r + its clearance - the tube's)
                var keeps = new List<RouteKeep> { KeepOf(rootLabel, rv, rt, r, s.RouteClearMm), KeepOf(s.EndAt, organ.Positions, organ.Triangles, r, s.RouteClearMm) };
                foreach (string a in s.RouteAround ?? Array.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(a)) continue;
                    string nm = a; float cm = s.RouteClearMm;
                    int colon = a.LastIndexOf(':');
                    if (colon > 0 && float.TryParse(a.Substring(colon + 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v)) { nm = a.Substring(0, colon); cm = v; }
                    if (!RouteMesh(x, nm, "tube '" + s.Name + "' RouteAround", out Vec3[] av, out int[] at, out string al)) { Debug.LogWarning("[Surgeo] data route: tube '" + s.Name + "': RouteAround '" + nm + "' not found; left out."); continue; }
                    keeps.Add(KeepOf(al, av, at, r + (cm - s.RouteClearMm) * 1e-3f, cm));
                }
                // the organ's neck: its long axis's end nearer the root part
                Vec3[] ov = organ.Positions;
                Vec3 mean = Vec3.Zero; foreach (Vec3 p in ov) mean += p; mean = mean * (1f / ov.Length);
                Vector3 axis = MainAxis(ov.Select(p => CoreConvert.ToVector3(p - mean)).ToList());
                Vec3 ax = CoreConvert.ToVec3(axis);
                var tAx = new float[ov.Length];
                float tMin = float.MaxValue, tMax = float.MinValue; int iMin = 0, iMax = 0;
                for (int i = 0; i < ov.Length; i++) { tAx[i] = Vec3.Dot(ov[i] - mean, ax); if (tAx[i] < tMin) { tMin = tAx[i]; iMin = i; } if (tAx[i] > tMax) { tMax = tAx[i]; iMax = i; } }
                Vec3 rootMid = Vec3.Zero; foreach (Vec3 p in rv) rootMid += p; rootMid = rootMid * (1f / rv.Length);
                bool neckLow = Math.Abs(Vec3.Dot(ov[iMin] - rootMid, ax)) <= Math.Abs(Vec3.Dot(ov[iMax] - rootMid, ax));
                Vec3 tip = neckLow ? ov[iMin] : ov[iMax];
                float neck = s.RouteNeckMm * 1e-3f;
                // the end's candidates: organ vertices within RouteNeckMm of the tip along the axis, their point need + 0.5 mm out clear of the root part and RouteAround
                Vec3[] on = RouteNormals(ov, organ.Triangles, keeps[1].Facing);
                var E = new List<Vec3>(); var EA = new List<Vec3>(); int nearNeck = 0;
                for (int i = 0; i < ov.Length; i++)
                {
                    if (neckLow ? tAx[i] >= tMin + neck : tAx[i] <= tMax - neck) continue;
                    nearNeck++;
                    Vec3 ea = ov[i] + on[i] * (need + 0.0005f);
                    bool ok = true;
                    for (int k = 0; k < keeps.Count && ok; k++) if (k != 1 && RouteClear(keeps[k], ea, out _) < clear) ok = false;
                    if (ok) { E.Add(ov[i]); EA.Add(ea); }
                }
                // the root's candidates: root vertices whose point r + 0.5 mm out is clear of the organ and RouteAround
                Vec3[] rn = RouteNormals(rv, rt, keeps[0].Facing);
                var R = new List<Vec3>(); var RA = new List<Vec3>();
                for (int i = 0; i < rv.Length; i++)
                {
                    Vec3 ra = rv[i] + rn[i] * (r + 0.0005f);
                    bool ok = true;
                    for (int k = 1; k < keeps.Count && ok; k++) if (RouteClear(keeps[k], ra, out _) < clear) ok = false;
                    if (ok) { R.Add(rv[i]); RA.Add(ra); }
                }
                string cands = E.Count + " end candidates within " + s.RouteNeckMm.ToString("0") + " mm of " + s.EndAt + "'s neck (of " + nearNeck + "), " + R.Count + " root candidates on " + rootLabel + " (of " + rv.Length + ")";
                if (E.Count == 0 || R.Count == 0) { Debug.LogWarning("[Surgeo] data route: tube '" + s.Name + "': " + cands + ": no line; the old line."); return false; }
                float min = s.RouteMinMm * 1e-3f;
                // the length of a straight leg a..b (its inner samples 1 mm apart) that is not clear of the organ and RouteAround
                float Blocked(Vec3 a, Vec3 b)
                {
                    float L = Vec3.Distance(a, b);
                    int n = Math.Max(2, (int)Math.Ceiling(L / RouteStep));
                    int bad = 0;
                    for (int q = 1; q < n; q++)
                    {
                        Vec3 p = a + (b - a) * ((float)q / n);
                        for (int k = 1; k < keeps.Count; k++) if (RouteClear(keeps[k], p, out _) < clear) { bad++; break; }
                    }
                    return bad * L / n;
                }
                float bestCost = float.MaxValue, bestBlocked = 0f; int bi = -1, bj = -1;
                int stride = Math.Max(1, E.Count / RouteEnds);
                var order = new List<(float, int)>(R.Count);
                for (int j = 0; j < E.Count; j += stride)
                {
                    order.Clear();
                    for (int i = 0; i < R.Count; i++) { float L = Vec3.Distance(RA[i], EA[j]); if (L >= min) order.Add((L, i)); }
                    order.Sort((p, q) => p.Item1.CompareTo(q.Item1));
                    for (int c = 0; c < order.Count && c < RouteRoots; c++)
                    {
                        int i = order[c].Item2;
                        float L = order[c].Item1;
                        if (L >= bestCost) break;
                        float b = Blocked(RA[i], EA[j]);
                        float cost = L + 20f * b;
                        if (cost < bestCost) { bestCost = cost; bestBlocked = b; bi = i; bj = j; }
                    }
                }
                if (bi < 0) { Debug.LogWarning("[Surgeo] data route: tube '" + s.Name + "': " + cands + ": no pair " + s.RouteMinMm.ToString("0") + " mm apart or more; the old line."); return false; }
                Vec3 R0 = R[bi], E0 = E[bj];
                // the line: R, RA .. EA 1 mm apart, E; relaxed
                var line = new List<Vec3> { R0 };
                {
                    float L = Vec3.Distance(RA[bi], EA[bj]);
                    int n = Math.Max(2, (int)Math.Ceiling(L / RouteStep));
                    for (int q = 0; q <= n; q++) line.Add(RA[bi] + (EA[bj] - RA[bi]) * ((float)q / n));
                }
                line.Add(E0);
                Vec3[] P = line.ToArray();
                for (int round = 0; round < RouteRounds; round++)
                {
                    for (int i = 1; i + 1 < P.Length; i++)
                    {
                        P[i] = P[i] + ((P[i - 1] + P[i + 1]) * 0.5f - P[i]) * 0.3f;
                        float worst = 0f; Vec3 way = Vec3.Zero;
                        for (int k = 0; k < keeps.Count; k++)
                        {
                            float ask = clear;
                            if (k == 0) ask *= Mathf.Clamp01((Vec3.Distance(P[i], R0) - r) / RouteRamp);
                            if (k == 1) ask *= Mathf.Clamp01((Vec3.Distance(P[i], E0) - r) / RouteRamp);
                            float c = RouteClear(keeps[k], P[i], out Vec3 away);
                            float deficit = ask + 0.0002f - c;
                            if (deficit > worst) { worst = deficit; way = away; }
                        }
                        if (worst > 0f && way.LengthSq > 0f) P[i] += way * Math.Min(0.0005f, worst);
                    }
                    // even the spacing between the two fixed ends
                    var arc = new float[P.Length];
                    for (int i = 1; i < P.Length; i++) arc[i] = arc[i - 1] + Vec3.Distance(P[i], P[i - 1]);
                    var Q = new Vec3[P.Length];
                    Q[0] = P[0]; Q[P.Length - 1] = P[P.Length - 1];
                    int seg = 0;
                    for (int i = 1; i + 1 < P.Length; i++)
                    {
                        float want = arc[P.Length - 1] * i / (P.Length - 1);
                        while (seg + 1 < P.Length - 1 && arc[seg + 1] < want) seg++;
                        float sl = arc[seg + 1] - arc[seg];
                        Q[i] = sl > 1e-9f ? Vec3.Lerp(P[seg], P[seg + 1], (want - arc[seg]) / sl) : P[seg];
                    }
                    P = Q;
                }
                // what it came to: length, the largest turn, the least gap to each keep-out away from the ramps
                float length = 0f, turn = 0f;
                for (int i = 1; i < P.Length; i++) length += Vec3.Distance(P[i], P[i - 1]);
                for (int i = 1; i + 1 < P.Length; i++)
                {
                    Vec3 a = P[i] - P[i - 1], b = P[i + 1] - P[i];
                    float la = a.Length, lb = b.Length;
                    if (la > 1e-9f && lb > 1e-9f) turn = Mathf.Max(turn, Mathf.Acos(Mathf.Clamp(Vec3.Dot(a, b) / (la * lb), -1f, 1f)) * Mathf.Rad2Deg);
                }
                int short_ = 0;
                foreach (Vec3 p in P)
                {
                    if (Vec3.Distance(p, R0) <= RouteRamp + r || Vec3.Distance(p, E0) <= RouteRamp + r) continue;
                    for (int k = 0; k < keeps.Count; k++)
                    {
                        float c = RouteClear(keeps[k], p, out _, 0.03f);
                        float gap = c + keeps[k].Extra - r;      // surface to surface
                        keeps[k].Least = Mathf.Min(keeps[k].Least, gap);
                        if (gap < keeps[k].AskMm * 1e-3f - 2e-4f) short_++;
                    }
                }
                pts = P.ToList();
                rad = P.Select(_ => r).ToList();
                lineLength = length;
                string gaps = string.Join(", ", keeps.Select(k => k.Name + " " + (k.Least == float.MaxValue ? "far" : (k.Least * 1000f).ToString("0.0")) + " (asked " + k.AskMm.ToString("0.0") + ")"));
                string msg = "[Surgeo] data route: tube '" + s.Name + "': " + cands + "; root at " + Mm(R0) + " on " + rootLabel + ", end at " + Mm(E0) + " on " + s.EndAt + " " +
                             (Math.Abs(Vec3.Dot(E0 - tip, ax)) * 1000f).ToString("0.0") + " mm from its neck's tip " + Mm(tip) + "; straight " + (Vec3.Distance(RA[bi], EA[bj]) * 1000f).ToString("0.0") + " mm (" + (bestBlocked * 1000f).ToString("0.0") +
                             " mm of it not clear), laid " + (length * 1000f).ToString("0.0") + " mm in " + P.Length + " points, largest turn " + turn.ToString("0") + " deg; least gap (surface to surface, mm, past " + ((RouteRamp + r) * 1000f).ToString("0.0") +
                             " mm of either end): " + gaps + (short_ > 0 ? "; " + short_ + " point gaps under their asked clearance" : "; every gap as asked") + "; " +
                             ((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0") + " ms.";
                if (short_ > 0) Debug.LogWarning(msg); else Debug.Log(msg);
                return true;
            }

            static string Mm(Vec3 p) => "(" + (p.x * 1000f).ToString("0.0") + ", " + (p.y * 1000f).ToString("0.0") + ", " + (p.z * 1000f).ToString("0.0") + ") mm";
        }
    }
}

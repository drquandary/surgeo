using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    public sealed partial class DissectWorld : MonoBehaviour
    {
        // ---- -surgeo-world-auto-add R (mm; 0 = off): the world's extra organs chosen from where the instruments go.
        // A static organ never moves, so anything a tool works near must be particles. The plan side (LapSurgeonBase.AutoAdd.cs) gives the points
        // the plan aims at and each tool's straight approach to them (SetAutoAddPoints, from the case's own description and anatomy: no names).
        // Every static tissue mesh of the scene's OrganGive that is not a world organ already, is not the lining, and has a vertex within R of those
        // points joins the world as a -surgeo-world-add entry would, cropped to the part within R of the points (the entry's radius is stored
        // negative: AddInside then tests the points, not the main tissue's box; the static skin keeps the rest). Nearest first, within a particle
        // budget (-surgeo-world-auto-add-budget, default 300000, estimated from the crop's box and the lattice spacing); what is left out is logged.
        // Union with -surgeo-world-add. With -surgeo-world-add-hold-edge the cropped piece is held where it was cut.
        static readonly float s_AutoR = Arg("-surgeo-world-auto-add", 0f) * 1e-3f;
        public static bool AutoAddWanted => s_AutoR > 0f;
        static bool s_AutoDone, s_AutoResolving, s_AutoReady;
        static Dictionary<long, List<Vector3>> s_AutoCells;
        static readonly Dictionary<string, float> s_AutoNearest = new Dictionary<string, float>();

        static long AutoKey(int x, int y, int z) => ((long)(x + 1048576) << 42) ^ ((long)(y + 1048576) << 21) ^ (long)(z + 1048576);

        /// <summary>The plan's tool points (world, at rest): where the instruments work and the straight paths in to there.</summary>
        public static void SetAutoAddPoints(List<Vector3> points, string how)
        {
            s_AutoCells = new Dictionary<long, List<Vector3>>();
            float c = Mathf.Max(1e-3f, s_AutoR);
            foreach (Vector3 p in points)
            {
                long k = AutoKey(Mathf.FloorToInt(p.x / c), Mathf.FloorToInt(p.y / c), Mathf.FloorToInt(p.z / c));
                if (!s_AutoCells.TryGetValue(k, out List<Vector3> l)) s_AutoCells[k] = l = new List<Vector3>();
                l.Add(p);
            }
            s_AutoReady = true; s_AutoDone = false;
            Debug.Log("[Surgeo] world auto-add: " + points.Count + " tool points (" + how + "), radius " + (s_AutoR * 1e3f).ToString("0") + " mm.");
        }

        /// <summary>The distance (m) from a point to the nearest tool point within r, or r + 1 when none.</summary>
        static float AutoDist(Vector3 p, float r)
        {
            if (s_AutoCells == null) return r + 1f;
            float c = Mathf.Max(1e-3f, s_AutoR);
            int cx = Mathf.FloorToInt(p.x / c), cy = Mathf.FloorToInt(p.y / c), cz = Mathf.FloorToInt(p.z / c);
            int reach = Mathf.Max(1, Mathf.CeilToInt(r / c));
            float best = float.MaxValue;
            for (int x = -reach; x <= reach; x++) for (int y = -reach; y <= reach; y++) for (int z = -reach; z <= reach; z++)
            {
                if (!s_AutoCells.TryGetValue(AutoKey(cx + x, cy + y, cz + z), out List<Vector3> l)) continue;
                foreach (Vector3 q in l) { float d = (q - p).sqrMagnitude; if (d < best) best = d; }
            }
            return best == float.MaxValue ? r + 1f : Mathf.Sqrt(best);
        }

        static bool AutoNear(Vector3 p, float r) => AutoDist(p, r) <= r;

        /// <summary>Adds the entries (called from AddParse with the named entries read): true when resolved. False while the plan's points or the organs are not there yet.</summary>
        static void AutoResolve(List<string> names, List<int> fine, List<float> rad)
        {
            if (!s_AutoReady) return;
            OrganGive give = null;
            foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsSortMode.None)) { give = g; break; }
            if (give == null || give.Organs == null || give.Organs.Count == 0) return;
            s_AutoResolving = true;
            try
            {
                float R = s_AutoR;
                float hCoarse = Arg("-surgeo-dissect-world", 3f) * 1e-3f; int fineDiv = (int)Arg("-surgeo-dissect-world-fine", 0f); if (fineDiv < 2) fineDiv = 0;
                int budget = (int)Arg("-surgeo-world-auto-add-budget", 300000f);
                var found = new List<KeyValuePair<float, int>>(); var cands = new List<MeshFilter>(); var est = new List<int>(); var inside = new List<int>(); var thinOf = new List<bool>(); var thick = new List<float>(); var isOpen = new List<bool>();
                // a box round all the tool points, to skip organs far from every one at once
                Bounds pb = new Bounds(); bool pbOk = false;
                foreach (var kv in s_AutoCells) foreach (Vector3 q in kv.Value) { if (!pbOk) { pb = new Bounds(q, Vector3.zero); pbOk = true; } else pb.Encapsulate(q); }
                pb.Expand(2f * R);
                // names that occur more than once among the organs cannot be told apart by an entry (it matches by exact full name)
                var nameCount = new Dictionary<string, int>();
                foreach (MeshFilter f in give.Organs) if (f != null) { string k = f.name.Replace('_', ' ').Trim().ToLowerInvariant(); nameCount.TryGetValue(k, out int c0); nameCount[k] = c0 + 1; }
                foreach (MeshFilter f in give.Organs)
                {
                    if (f == null || f.sharedMesh == null || f == give.Lining || ClassOf(f.name) > 0) continue;
                    Mesh m = f.sharedMesh;
                    if (!m.isReadable) continue;
                    MeshRenderer mr = f.GetComponent<MeshRenderer>();
                    if (mr != null && !pb.Intersects(mr.bounds)) continue;
                    Vector3[] v = m.vertices; Matrix4x4 l2w = f.transform.localToWorldMatrix;
                    float nearest = float.MaxValue; int n = 0; Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
                    var w3 = new Vector3[v.Length]; var near3 = new bool[v.Length];
                    for (int i = 0; i < v.Length; i++)
                    {
                        w3[i] = l2w.MultiplyPoint3x4(v[i]);
                        float dd = AutoDist(w3[i], R);
                        if (dd > R) continue;
                        near3[i] = true; n++; nearest = Mathf.Min(nearest, dd); lo = Vector3.Min(lo, w3[i]); hi = Vector3.Max(hi, w3[i]);
                    }
                    if (n == 0) continue;
                    // already drawn whole as a static skin (the surgeon's Start came late): the world must not build it too
                    if (f.GetComponent<StaticSplatRenderer>() != null || f.GetComponent<CtSplatOrgan>() != null)
                    { Debug.LogWarning("[Surgeo] world auto-add: '" + f.name + "' is near the tool paths but already has a static skin; left as it is."); continue; }
                    if (nameCount[f.name.Replace('_', ' ').Trim().ToLowerInvariant()] > 1)
                    { Debug.LogWarning("[Surgeo] world auto-add: '" + f.name + "' is near the tool paths but its name is not unique among the organs; left out."); continue; }
                    // thin or not, by geometry, of the WHOLE mesh (a crop of a closed organ is an open patch, whose volume depends on the origin):
                    // 2 x volume / area is a sheet's thickness (a tube's radius, a ball's two thirds of it); under two coarse spacings the coarse lattice
                    // holds fewer than about two particles across it, so the organ takes the fine lattice. A mesh with over 1 % of its edges used by
                    // one triangle only (welded by position) is open, a sheet with no inside: thin.
                    int[] tr = m.triangles; double vol = 0, area = 0;
                    var weld = new Dictionary<Vector3, int>(v.Length); var wid = new int[v.Length];
                    for (int i = 0; i < v.Length; i++) { if (!weld.TryGetValue(v[i], out int wi)) { wi = weld.Count; weld[v[i]] = wi; } wid[i] = wi; }
                    var edgeUse = new Dictionary<long, int>(tr.Length);
                    for (int t0 = 0; t0 + 2 < tr.Length; t0 += 3)
                    {
                        Vector3 a = w3[tr[t0]], b = w3[tr[t0 + 1]], c = w3[tr[t0 + 2]];
                        vol += Vector3.Dot(a, Vector3.Cross(b, c)) / 6.0;
                        area += 0.5 * Vector3.Cross(b - a, c - a).magnitude;
                        for (int e0 = 0; e0 < 3; e0++)
                        {
                            int i0 = wid[tr[t0 + e0]], i1 = wid[tr[t0 + (e0 + 1) % 3]];
                            long key = i0 < i1 ? ((long)i0 << 32) | (uint)i1 : ((long)i1 << 32) | (uint)i0;
                            edgeUse.TryGetValue(key, out int u0); edgeUse[key] = u0 + 1;
                        }
                    }
                    int boundary = 0; foreach (var ev in edgeUse) if (ev.Value == 1) boundary++;
                    bool open = edgeUse.Count > 0 && boundary > 0.01 * edgeUse.Count;
                    float thickness = area > 1e-9 ? (float)(2.0 * System.Math.Abs(vol) / area) : 0f;
                    bool thin = open || thickness < 2f * hCoarse;
                    isOpen.Add(open);
                    // particles the crop would hold: its box (the vertices inside, a spacing out) over the lattice spacing, thinner things less full
                    float sp = thin && fineDiv > 0 ? hCoarse / fineDiv : hCoarse;
                    Vector3 ext = hi - lo + Vector3.one * (2f * sp);
                    float fill = thin ? 0.15f : 0.4f;
                    int e = (int)Mathf.Min(2e9f, ext.x * ext.y * ext.z * fill / (sp * sp * sp));
                    found.Add(new KeyValuePair<float, int>(nearest, cands.Count)); cands.Add(f); est.Add(e); inside.Add(n); thinOf.Add(thin); thick.Add(thickness);
                }
                found.Sort((a, b) => a.Key.CompareTo(b.Key));
                int used = 0, taken = 0, left = 0;
                var leftOut = new System.Text.StringBuilder();
                foreach (var kv in found)
                {
                    MeshFilter f = cands[kv.Value]; int e = est[kv.Value];
                    if (MoreParts().Length + 2 + names.Count > 63 || used + e > budget)
                    {
                        left++; if (leftOut.Length < 600) leftOut.Append(' ').Append(f.name).Append(" (").Append((kv.Key * 1e3f).ToString("0")).Append(" mm, ~").Append(e).Append(");");
                        continue;
                    }
                    string nm = f.name.Replace('_', ' ').Trim();
                    names.Add(nm); fine.Add(thinOf[kv.Value] ? 1 : -1); rad.Add(R); used += e; taken++;
                    s_AutoNearest[nm] = kv.Key;
                    Debug.Log("[Surgeo] world auto-add: '" + f.name + "': nearest tool point " + (kv.Key * 1e3f).ToString("0.0") + " mm, " + inside[kv.Value] + " vertices within " + (R * 1e3f).ToString("0") + " mm, crop radius " + (R * 1e3f).ToString("0") + " mm, whole-mesh thickness " + (thick[kv.Value] * 1e3f).ToString("0.0") + " mm, " + (isOpen[kv.Value] ? "open" : "closed") + " mesh, " + (thinOf[kv.Value] ? "fine" : "coarse") + " lattice, about " + e + " particles.");
                }
                Debug.Log("[Surgeo] world auto-add: " + taken + " organs added (about " + used + " particles, budget " + budget + ")" + (left > 0 ? "; " + left + " left out for the budget or the body limit:" + leftOut : "") + ".");
                int baseCount = s_AddNames.Length;
                s_AddNames = names.ToArray(); s_AddFine = fine.ToArray(); s_AddRadius = rad.ToArray();
                s_AddAuto = new bool[names.Count];
                for (int i = baseCount; i < names.Count; i++) s_AddAuto[i] = true;
                s_AutoDone = true;
            }
            finally { s_AutoResolving = false; }
        }

        /// <summary>After the build: the auto-added organs' real particle counts, and the total extra.</summary>
        void AutoAddReport(int worldTotal)
        {
            if (!AutoAddWanted || s_AddAuto == null) return;
            int extra = 0, count = 0;
            foreach (Organ o in _organs)
            {
                if (o.Group != 2) continue;
                int i = AddIndex(o.Name);
                if (i < 0 || i >= s_AddAuto.Length || !s_AddAuto[i]) continue;
                extra += o.Nodes; count++;
                s_AutoNearest.TryGetValue(s_AddNames[i], out float nd);
                Debug.Log("[Surgeo] world auto-add: '" + o.Name + "' built: " + o.Nodes + " particles (nearest tool point " + (nd * 1e3f).ToString("0.0") + " mm, crop radius " + (s_AddRadius[i] * 1e3f).ToString("0") + " mm).");
            }
            Debug.Log("[Surgeo] world auto-add: " + count + " organs, " + extra + " extra particles in a world of " + worldTotal + ".");
        }
    }
}

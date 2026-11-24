using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    public sealed partial class OrganGive
    {
        // -surgeo-sheet-attach-mm A (default 0: off). DEVIATION D-AT, not from the paper: the paper's tissue is all particles held together by its
        // own constraints; Surgeo's static sheets are atlas meshes whose rims stop a few mm short of the organs they are joined to in the body.
        // In final2 (chole step 16, adrenal steps 8-13) the transverse mesocolon's rim hung free and lifted as a flap when the sheet was pushed (up
        // to 45 mm in the chole); in the atlas 84 % of its rim points lie within 6 mm of another organ and 99 % within 10 mm (the transverse colon and
        // its taeniae, the colon's flexures, the pancreas: where it is attached in the body). With the switch, at the start, for every organ of
        // Organs that is a SHEET (the auto-add test, DissectWorld.AutoAdd.cs: open with area fill >= 0.5, or closed with two large axes, a thickness
        // under 0.1 of the second and area fill >= 0.5):
        //   1 its rim: the vertices whose neighbours within RimR lie off to one side in the sheet's local plane (centroid shift over 0.35 RimR);
        //   2 a rim vertex within A of another organ (of Organs) is moved onto it (0.5 mm short of its nearest vertex); the sheet's vertices
        //     within AttachFade of the moved rim follow with a smooth falloff. The same local offsets go to the mesh's blend shapes (MeshBlend, the
        //     table tilt), so the level-set bake, the clearance field and the blends all see the attached sheet;
        //   3 pinned: the sheet's own pushes are scaled by 1 - pin (pin 1 on an attached rim vertex, fading to 0 over PinFade into the sheet), so a
        //     push bulges its middle and leaves the attached rim in place; the rim moves with its partner through the seams (it lies within SeamTouch
        //     of it), and the sheet's seams onto other organs are scaled by the same 1 - pin (a push of the sheet does not drag a partner off the rim).
        // Generic: sheets and partners are found by shape and distance, never by name.
        static readonly float s_AttachM = AttachArg();
        const float RimR = 0.012f, AttachFade = 0.015f, PinFade = 0.025f;
        // 1 - pin per vertex of an attached sheet (its own pushes, and its seams onto others, are scaled by it)
        readonly Dictionary<MeshFilter, float[]> _ownScale = new Dictionary<MeshFilter, float[]>();

        static float AttachArg()
        {
            string v = SurgeoCommandLine.Value("-surgeo-sheet-attach-mm");
            return v != null && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) && f > 0f ? f / 1000f : 0f;
        }

        static long AKey(Vector3 p, float cell) => Key3(Mathf.FloorToInt(p.x / cell), Mathf.FloorToInt(p.y / cell), Mathf.FloorToInt(p.z / cell));

        internal static bool IsSheet(Mesh m, Vector3[] w, out string why) => IsSheet(m.triangles, m.vertices, w, out why);

        /// <summary>The auto-add shape test on triangles and their vertices (local for the welding, w for the geometry).</summary>
        internal static bool IsSheet(int[] tr, Vector3[] local, Vector3[] w, out string why)
        {
            double vol = 0, area = 0;
            var weld = new Dictionary<Vector3, int>(w.Length);
            var wid = new int[w.Length];
            for (int i = 0; i < local.Length; i++) { if (!weld.TryGetValue(local[i], out int wi)) { wi = weld.Count; weld[local[i]] = wi; } wid[i] = wi; }
            var edgeUse = new Dictionary<long, int>(tr.Length);
            for (int t = 0; t + 2 < tr.Length; t += 3)
            {
                Vector3 a = w[tr[t]], b = w[tr[t + 1]], c = w[tr[t + 2]];
                vol += Vector3.Dot(a, Vector3.Cross(b, c)) / 6.0;
                area += 0.5 * Vector3.Cross(b - a, c - a).magnitude;
                for (int e = 0; e < 3; e++)
                {
                    int i0 = wid[tr[t + e]], i1 = wid[tr[t + (e + 1) % 3]];
                    long key = i0 < i1 ? ((long)i0 << 32) | (uint)i1 : ((long)i1 << 32) | (uint)i0;
                    edgeUse.TryGetValue(key, out int u); edgeUse[key] = u + 1;
                }
            }
            int boundary = 0;
            foreach (var ev in edgeUse) if (ev.Value == 1) boundary++;
            bool open = edgeUse.Count > 0 && boundary > 0.01 * edgeUse.Count;
            float thickness = area > 1e-9 ? (float)(2.0 * System.Math.Abs(vol) / area) : 0f;
            DissectWorld.Extents3(w, out float ex1, out float ex2, out float ex3);
            float fill = (float)(area / ((open ? 1.0 : 2.0) * System.Math.Max(1e-9, (double)ex1 * ex2)));
            why = (open ? "open" : "closed") + ", extents " + (ex1 * 1e3f).ToString("0") + " x " + (ex2 * 1e3f).ToString("0") + " x " + (ex3 * 1e3f).ToString("0") +
                  " mm, thickness " + (thickness * 1e3f).ToString("0.0") + " mm, area fill " + fill.ToString("0.00");
            if (open) return fill >= 0.5f;
            return ex2 >= 0.3f * ex1 && thickness <= 0.1f * ex2 && fill >= 0.5f;
        }

        /// <summary>The rim of a sheet: vertices whose neighbours within RimR lie off to one side in the local plane.</summary>
        internal static bool[] RimOf(Vector3[] w)
        {
            var hash = new Dictionary<long, List<int>>();
            for (int i = 0; i < w.Length; i++) { long k = AKey(w[i], RimR); if (!hash.TryGetValue(k, out var l)) hash[k] = l = new List<int>(8); l.Add(i); }
            var rim = new bool[w.Length];
            var nb = new List<Vector3>(256);
            float r2 = RimR * RimR;
            for (int i = 0; i < w.Length; i++)
            {
                Vector3 p = w[i];
                nb.Clear();
                int cx = Mathf.FloorToInt(p.x / RimR), cy = Mathf.FloorToInt(p.y / RimR), cz = Mathf.FloorToInt(p.z / RimR);
                for (int x = cx - 1; x <= cx + 1; x++)
                    for (int y = cy - 1; y <= cy + 1; y++)
                        for (int z = cz - 1; z <= cz + 1; z++)
                            if (hash.TryGetValue(Key3(x, y, z), out var l)) foreach (int j in l) if ((w[j] - p).sqrMagnitude <= r2) nb.Add(w[j]);
                if (nb.Count < 8) { rim[i] = true; continue; }
                Vector3 c = Vector3.zero;
                foreach (Vector3 q in nb) c += q;
                c /= nb.Count;
                // the local plane's normal: the cross product of the covariance's two largest axes (power iteration, the second with the first removed)
                float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
                foreach (Vector3 q in nb) { Vector3 d = q - c; xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z; yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z; }
                Vector3 a1 = Power(xx, xy, xz, yy, yz, zz, new Vector3(1f, 0.31f, 0.17f), Vector3.zero);
                Vector3 a2 = Power(xx, xy, xz, yy, yz, zz, new Vector3(0.23f, 1f, 0.41f), a1);
                Vector3 n = Vector3.Cross(a1, a2);
                if (n.sqrMagnitude < 1e-12f) continue;
                n.Normalize();
                Vector3 off = c - p;
                off -= Vector3.Dot(off, n) * n;
                rim[i] = off.magnitude > 0.35f * RimR;
            }
            return rim;
        }

        static Vector3 Power(float xx, float xy, float xz, float yy, float yz, float zz, Vector3 v, Vector3 without)
        {
            for (int it = 0; it < 24; it++)
            {
                if (without != Vector3.zero) v -= Vector3.Dot(v, without) * without;
                v = new Vector3(xx * v.x + xy * v.y + xz * v.z, xy * v.x + yy * v.y + yz * v.z, xz * v.x + yz * v.y + zz * v.z);
                float m = v.magnitude;
                if (m < 1e-20f) return Vector3.zero;
                v /= m;
            }
            if (without != Vector3.zero) { v -= Vector3.Dot(v, without) * without; v.Normalize(); }
            return v;
        }

        static Mesh Shifted(Mesh src, Vector3[] offLocal)
        {
            Mesh m = Instantiate(src);
            m.name = src.name + " (attached)";
            Vector3[] v = src.vertices;
            for (int i = 0; i < v.Length && i < offLocal.Length; i++) v[i] += offLocal[i];
            m.SetVertices(v);
            m.RecalculateBounds();
            return m;
        }

        static float Smooth(float k) { k = Mathf.Clamp01(k); return k * k * (3f - 2f * k); }

        void AttachSheets()
        {
            if (s_AttachM <= 0f) return;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            float A = s_AttachM;
            var others = new List<MeshFilter>();
            // partners: the organs only (the wall's parts lie behind the lining: a rim moved onto one would cross the lining)
            foreach (MeshFilter f in Organs) if (f != null && f.sharedMesh != null && f.sharedMesh.isReadable && !others.Contains(f)) others.Add(f);
            var world = new Dictionary<MeshFilter, Vector3[]>(others.Count);
            var box = new Dictionary<MeshFilter, Bounds>(others.Count);
            foreach (MeshFilter f in others)
            {
                Vector3[] v = f.sharedMesh.vertices;
                var w = new Vector3[v.Length];
                Transform tf = f.transform;
                for (int i = 0; i < v.Length; i++) w[i] = tf.TransformPoint(v[i]);
                world[f] = w;
                if (w.Length > 0) { var b = new Bounds(w[0], Vector3.zero); foreach (Vector3 p in w) b.Encapsulate(p); box[f] = b; }
            }
            MeshBlend[] blends = FindObjectsByType<MeshBlend>(FindObjectsSortMode.None);
            int sheets = 0, tested = 0;
            foreach (MeshFilter f in Organs)
            {
                if (f == null || !world.TryGetValue(f, out Vector3[] W) || W.Length < 16) continue;
                tested++;
                Mesh mesh = f.sharedMesh;
                if (!IsSheet(mesh, W, out string why)) continue;
                bool[] rim = RimOf(W);
                Bounds sb = box[f];
                sb.Expand(2f * A);
                // the partners' vertices near the sheet, in cells of A
                var hash = new Dictionary<long, List<(Vector3 p, int who)>>();
                var who = new List<MeshFilter>();
                foreach (MeshFilter g in others)
                {
                    if (g == f || !box.TryGetValue(g, out Bounds gb) || !gb.Intersects(sb)) continue;
                    int id = who.Count;
                    who.Add(g);
                    foreach (Vector3 p in world[g])
                    {
                        if (!sb.Contains(p)) continue;
                        long k = AKey(p, A);
                        if (!hash.TryGetValue(k, out var l)) hash[k] = l = new List<(Vector3, int)>(8);
                        l.Add((p, id));
                    }
                }
                var off = new Vector3[W.Length];
                var pinned = new List<int>();
                var byWho = new Dictionary<int, int>();
                int rims = 0;
                float most = 0f, sum = 0f;
                for (int i = 0; i < W.Length; i++)
                {
                    if (!rim[i]) continue;
                    rims++;
                    Vector3 p = W[i];
                    float best = A * A;
                    Vector3 q = p;
                    int bw = -1;
                    int cx = Mathf.FloorToInt(p.x / A), cy = Mathf.FloorToInt(p.y / A), cz = Mathf.FloorToInt(p.z / A);
                    for (int x = cx - 1; x <= cx + 1; x++)
                        for (int y = cy - 1; y <= cy + 1; y++)
                            for (int z = cz - 1; z <= cz + 1; z++)
                                if (hash.TryGetValue(Key3(x, y, z), out var l))
                                    foreach (var (o, id) in l) { float d2 = (o - p).sqrMagnitude; if (d2 < best) { best = d2; q = o; bw = id; } }
                    if (bw < 0) continue;
                    float d = Mathf.Sqrt(best);
                    if (d > 0.0005f) off[i] = (q - p) * (1f - 0.0005f / d);
                    pinned.Add(i);
                    byWho.TryGetValue(bw, out int cnt); byWho[bw] = cnt + 1;
                    most = Mathf.Max(most, off[i].magnitude);
                    sum += off[i].magnitude;
                }
                if (pinned.Count == 0) { Debug.Log("[Surgeo] Organ give: sheet attach: " + f.name + " is a sheet (" + why + "), " + rims + " rim vertices, none within " + (A * 1e3f).ToString("0") + " mm of another organ: left as it is."); continue; }
                // the rest of the sheet: the moved rim's offsets fade over AttachFade; the pin fades over PinFade
                var pinHash = new Dictionary<long, List<int>>();
                foreach (int i in pinned) { long k = AKey(W[i], PinFade); if (!pinHash.TryGetValue(k, out var l)) pinHash[k] = l = new List<int>(8); l.Add(i); }
                var isPinned = new bool[W.Length];
                foreach (int i in pinned) isPinned[i] = true;
                var own = new float[W.Length];
                for (int i = 0; i < W.Length; i++)
                {
                    if (isPinned[i]) { own[i] = 0f; continue; }
                    Vector3 p = W[i];
                    float dmin = float.MaxValue, sw = 0f;
                    Vector3 so = Vector3.zero;
                    int cx = Mathf.FloorToInt(p.x / PinFade), cy = Mathf.FloorToInt(p.y / PinFade), cz = Mathf.FloorToInt(p.z / PinFade);
                    for (int x = cx - 1; x <= cx + 1; x++)
                        for (int y = cy - 1; y <= cy + 1; y++)
                            for (int z = cz - 1; z <= cz + 1; z++)
                                if (pinHash.TryGetValue(Key3(x, y, z), out var l))
                                    foreach (int j in l)
                                    {
                                        float d = (W[j] - p).magnitude;
                                        if (d < dmin) dmin = d;
                                        if (d < AttachFade) { float wgt = (1f - d / AttachFade) * (1f - d / AttachFade); sw += wgt; so += wgt * off[j]; }
                                    }
                    if (sw > 0f) off[i] = so / sw * Smooth(1f - dmin / AttachFade);
                    own[i] = dmin < PinFade ? 1f - Smooth(1f - dmin / PinFade) : 1f;
                }
                // the new shape, and the same local offsets on the blend shapes of this mesh
                Transform tf = f.transform;
                var offL = new Vector3[W.Length];
                for (int i = 0; i < W.Length; i++) offL[i] = tf.InverseTransformVector(off[i]);
                Mesh attached = Shifted(mesh, offL);
                f.sharedMesh = attached;
                int blendShapes = 0;
                foreach (MeshBlend mb in blends)
                    for (int e = 0; e < mb.Entries.Count; e++)
                    {
                        MeshBlend.Entry en = mb.Entries[e];
                        if (en.Filter != f) continue;
                        if (en.From == mesh) en.From = attached;
                        else if (en.From != null && en.From.isReadable && en.From.vertexCount == offL.Length) en.From = Shifted(en.From, offL);
                        if (en.To == mesh) en.To = attached;
                        else if (en.To != null && en.To.isReadable && en.To.vertexCount == offL.Length) en.To = Shifted(en.To, offL);
                        mb.Entries[e] = en;
                        blendShapes++;
                    }
                _ownScale[f] = own;
                sheets++;
                var sb2 = new System.Text.StringBuilder();
                var order = new List<KeyValuePair<int, int>>(byWho);
                order.Sort((a, b) => b.Value.CompareTo(a.Value));
                for (int k = 0; k < order.Count && k < 6; k++) sb2.Append(k > 0 ? ", " : "").Append(who[order[k].Key].name).Append(' ').Append(order[k].Value);
                Debug.Log("[Surgeo] Organ give: sheet attach: " + f.name + " (" + why + "): " + pinned.Count + " of " + rims + " rim vertices attached within " + (A * 1e3f).ToString("0") +
                          " mm (moved mean " + (sum / pinned.Count * 1e3f).ToString("0.0") + " mm, most " + (most * 1e3f).ToString("0.0") + " mm; blend shapes " + blendShapes + "); to " + sb2 + ".");
            }
            Debug.Log("[Surgeo] Organ give: sheet attach: " + sheets + " sheets attached of " + tested + " organs looked at, " + watch.ElapsedMilliseconds + " ms.");
        }
    }
}

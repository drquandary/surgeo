using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Processing;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// "-surgeo-static-depenetrate 1" (scene build; default off): the organs of the cavity are taken out of each other at the build, in their
    /// rest shape and in their final shape (the organ blends' To: the table's tilt, the case's moves).
    ///
    /// Why (run N1, 2026-12-09): static organs were drawn through each other (the yellow transverse mesocolon cutting through the colon and the
    /// jejunum in a jagged line, video frames ~400-2200, stills 04/06/07). Offline on the N1 meshes, two causes:
    ///   - the atlas and CT meshes overlap at rest: transverse mesocolon in the transverse colon 8.4 cm3 (3.4 mm deep), jejunum loops in each
    ///     other up to 10.7 mm, duodenum (CT) in the transverse colon 8.1 cm3 (8.1 mm);
    ///   - the tilt slides some organs and not their neighbours: transverse colon into the right kidney (0 -> 6.7 cm3, 7.6 mm) and into the
    ///     descending colon (0.1 -> 7.6 cm3), stomach into the pancreas (0 -> 6.2 cm3, 6.0 mm), duodenum into the pancreas (0.1 -> 1.5 cm3).
    ///
    /// How, per shape (rest, then final): for every pair of organ parts whose boxes meet, one yields: in the final shape a part the blends moved
    /// yields to one they did not; otherwise the smaller (by volume) yields. The other's inside is voxelised (1.5 mm) with its depth (chamfer);
    /// the vertices of the yielding part inside it are moved out along the depth's gradient to its surface plus 0.5 mm (3 rounds). A part
    /// that only reaches 1 mm in is left. Vessels and ducts (Artery, Vein, Bile looks) take no part: they run in and along the organs.
    /// The changed meshes are new assets (the sources are not written): the filter's mesh and its blend's From for the rest shape, the
    /// blend's To for the final shape. Parts in no blend have one shape (the rest pass).
    /// </summary>
    public static partial class FullBodySurgerySceneBuilder
    {
        internal static readonly bool LapStaticDepenetrate = SurgeoCommandLine.RawValue("-surgeo-static-depenetrate") == "1";

        const float DepenVoxel = 0.0015f, DepenMargin = 0.0005f, DepenMin = 0.001f, DepenPad = 0.012f;

        sealed class DepenPart
        {
            public BodyPartEntry Part; public MeshFilter F; public GameObject Go; public int[] Tris; public bool Vessel;
            public Vector3[] Rest, Final;      // Final == Rest (same array) for a part in no blend
            public MeshBlend Blend; public int Entry = -1;
            public float Volume; public bool Moved, RestChanged, FinalChanged;
        }

        static float DepenVolume(Vector3[] v, int[] t)
        {
            double s = 0;
            for (int i = 0; i + 2 < t.Length; i += 3) s += Vector3.Dot(v[t[i]], Vector3.Cross(v[t[i + 1]], v[t[i + 2]]));
            return (float)Math.Abs(s / 6.0);
        }

        static Bounds DepenBounds(Vector3[] v)
        {
            var b = new Bounds(v[0], Vector3.zero);
            for (int i = 1; i < v.Length; i++) b.Encapsulate(v[i]);
            return b;
        }

        /// <summary>Moves A's vertices out of B (both in the same frame). Returns the vertices moved; most = the deepest found (m).</summary>
        static int DepenPush(Vector3[] a, Vector3[] b, int[] bTris, Bounds box, out float most)
        {
            most = 0f;
            box.Expand(2f * DepenPad);
            var s = VoxelSpace.Around(CoreConvert.ToVec3(box.min), CoreConvert.ToVec3(box.max), DepenVoxel, 2);
            if ((long)s.Nx * s.Ny * s.Nz > 20_000_000L) return 0;
            var inside = new bool[s.Count];
            MeshVoxels.MarkInside(EmbedVec(b), bTris, s, inside, null, 0, out _);
            var outside = new bool[inside.Length];
            bool any = false;
            for (int i = 0; i < inside.Length; i++) { outside[i] = !inside[i]; any |= inside[i]; }
            if (!any) return 0;
            // the cheap test first: a vertex of A in a voxel of B (most pairs whose boxes meet are only near each other)
            int inB = 0;
            for (int i = 0; i < a.Length; i++) { if (!box.Contains(a[i])) continue; int k = s.IndexOf(CoreConvert.ToVec3(a[i])); if (k >= 0 && inside[k]) inB++; }
            if (inB == 0) return 0;
            float[] depth = EmbedChamfer(s, outside);      // 0 outside B, the distance to its outside within it
            float e = DepenVoxel;
            float D(Vector3 p) => EmbedSample(s, depth, CoreConvert.ToVec3(p), 0f);
            // the deepest first: a pair that only touches is left alone
            for (int i = 0; i < a.Length; i++) { if (!box.Contains(a[i])) continue; most = Mathf.Max(most, D(a[i])); }
            if (most < DepenMin) return 0;
            int moved = 0;
            for (int i = 0; i < a.Length; i++)
            {
                if (!box.Contains(a[i])) continue;
                Vector3 p = a[i];
                bool m = false;
                for (int round = 0; round < 3; round++)
                {
                    float d = D(p);
                    if (d <= 0.25f * e) break;
                    Vector3 g = new Vector3(D(p + new Vector3(e, 0, 0)) - D(p - new Vector3(e, 0, 0)), D(p + new Vector3(0, e, 0)) - D(p - new Vector3(0, e, 0)), D(p + new Vector3(0, 0, e)) - D(p - new Vector3(0, 0, e)));
                    if (g.sqrMagnitude < 1e-12f) break;
                    p -= g.normalized * (d + DepenMargin);
                    m = true;
                }
                if (m) { a[i] = p; moved++; }
            }
            return moved;
        }

        static void DepenetrateStatics(List<(BodyPartEntry part, GameObject go)> staticParts, List<MeshBlend> blends, string assetFolder, List<MeshBlend> placedMoves = null)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            if (LapStaticDepenetrate) Debug.Log("[Surgeo] static-depenetrate: on (-surgeo-static-depenetrate 1): the cavity's organs are taken out of each other at the build, rest and final shapes.");
            var byFilter = new Dictionary<MeshFilter, (MeshBlend, int)>();
            foreach (MeshBlend bl in blends)
                if (bl != null) for (int i = 0; i < bl.Entries.Count; i++) if (bl.Entries[i].Filter != null && !byFilter.ContainsKey(bl.Entries[i].Filter)) byFilter[bl.Entries[i].Filter] = (bl, i);
            var parts = new List<DepenPart>();
            foreach (var (part, go) in staticParts)
            {
                if (go == null || !go.activeInHierarchy || !LapIsOrganOrMoved(part)) continue;
                bool vessel = part.Look == "Artery" || part.Look == "Vein" || part.Look == "Bile";
                if (vessel && !LapStaticContact) continue;      // the contact pass moves vessels out of a placed move's organs; the vertex passes leave them
                var f = go.GetComponent<MeshFilter>();
                if (f == null || f.sharedMesh == null || !f.sharedMesh.isReadable) continue;
                var p = new DepenPart { Part = part, F = f, Go = go, Vessel = vessel, Tris = f.sharedMesh.triangles, Rest = f.sharedMesh.vertices };
                p.Final = p.Rest;
                if (byFilter.TryGetValue(f, out var be))
                {
                    MeshBlend.Entry e = be.Item1.Entries[be.Item2];
                    if (e.To != null && e.To.isReadable && e.To.vertexCount == p.Rest.Length)
                    {
                        p.Blend = be.Item1; p.Entry = be.Item2; p.Final = e.To.vertices;
                        for (int i = 0; i < p.Rest.Length && !p.Moved; i++) p.Moved = (p.Final[i] - p.Rest[i]).sqrMagnitude > 1e-10f;
                        if (!p.Moved) p.Final = p.Rest;      // a blend that does not move it: one shape
                    }
                }
                p.Volume = DepenVolume(p.Rest, p.Tris);
                parts.Add(p);
            }
            var said = new List<(float mm, string line)>();
            int pairs = 0, verts = 0;
            for (int shape = 0; shape < 2; shape++)
            {
                if (shape == 1 && LapStaticContact) StaticContact(parts, blends, placedMoves, said);      // -surgeo-static-contact 1: rigid offsets after the blends, first
                if (!LapStaticDepenetrate) continue;
                var box = new Bounds[parts.Count];
                for (int i = 0; i < parts.Count; i++) box[i] = DepenBounds(shape == 0 ? parts[i].Rest : parts[i].Final);
                for (int i = 0; i < parts.Count; i++)
                    for (int j = i + 1; j < parts.Count; j++)
                    {
                        DepenPart a = parts[i], b = parts[j];
                        if (a.Vessel || b.Vessel) continue;
                        if (DepenPieces(a, b)) continue;      // -surgeo-static-depenetrate-both: pieces of one structure nest (DepenetrateBoth.cs)
                        if (shape == 1 && !a.Moved && !b.Moved) continue;      // the same as at rest: done there
                        Bounds bi = box[i], bj = box[j];
                        bi.Expand(0.002f);
                        if (!bi.Intersects(bj)) continue;
                        // who yields
                        DepenPart y, s;
                        if (shape == 1 && a.Moved != b.Moved) { y = a.Moved ? a : b; s = a.Moved ? b : a; }
                        else if (a.Volume <= b.Volume) { y = a; s = b; }
                        else { y = b; s = a; }
                        Vector3[] yv = shape == 0 ? y.Rest : y.Final, sv = shape == 0 ? s.Rest : s.Final;
                        Bounds over = box[parts.IndexOf(y)];
                        Bounds ob = box[parts.IndexOf(s)];
                        Vector3 lo = Vector3.Max(over.min, ob.min), hi = Vector3.Min(over.max, ob.max);
                        if (lo.x > hi.x || lo.y > hi.y || lo.z > hi.z) continue;
                        var ov = new Bounds((lo + hi) * 0.5f, hi - lo);
                        if (shape == 1 && y.Blend == null) continue;      // a part in no blend has no final shape of its own
                        int n = DepenPush(yv, sv, s.Tris, ov, out float most);
                        if (LapDepenBoth) n += DepenBoth(yv, y.Tris, sv, s.Tris, ov, ref most);      // -surgeo-static-depenetrate-both: the other's vertices in the yielder too
                        if (n == 0) continue;
                        pairs++; verts += n;
                        if (shape == 0) { y.RestChanged = true; if (y.Blend == null) y.Final = y.Rest; }
                        else y.FinalChanged = true;
                        said.Add((most * 1e3f, (shape == 0 ? "rest" : "final") + ": " + y.Part.Name + " out of " + s.Part.Name + " " + n + " vertices, was " + (most * 1e3f).ToString("0.0") + " mm in"));
                    }
            }
            DepenBothReport(said);      // -surgeo-static-depenetrate-both (nothing when off)
            string folder = assetFolder + "/Depenetrated";
            int meshes = 0;
            foreach (DepenPart p in parts)
            {
                if (!p.RestChanged && !p.FinalChanged) continue;
                Mesh rest = p.F.sharedMesh;
                if (p.RestChanged)
                {
                    Mesh m = UnityEngine.Object.Instantiate(rest);
                    m.vertices = p.Rest; m.RecalculateNormals(); m.RecalculateBounds();
                    m = SurgeoEditorUtil.SaveMeshAsset(m, folder, p.Part.Id + "_rest");
                    p.F.sharedMesh = m; rest = m; meshes++;
                }
                if (p.Blend != null && p.Entry < 0)
                {
                    // a part the contact pass gave a slide in a blend it was not in: a new entry
                    p.Blend.Entries.Add(new MeshBlend.Entry { Filter = p.F, From = rest, To = rest });
                    p.Entry = p.Blend.Entries.Count - 1;
                    MakeBlendable(p.Go);
                }
                if (p.Blend != null)
                {
                    MeshBlend.Entry e = p.Blend.Entries[p.Entry];
                    e.From = rest;
                    if (!p.Moved) e.To = rest;
                    if (p.FinalChanged)
                    {
                        Mesh m = UnityEngine.Object.Instantiate(e.To);
                        m.vertices = p.Final; m.RecalculateNormals(); m.RecalculateBounds();
                        e.To = SurgeoEditorUtil.SaveMeshAsset(m, folder, p.Part.Id + "_final_" + p.Blend.Label.Replace(' ', '_'));
                        meshes++;
                    }
                    p.Blend.Entries[p.Entry] = e;
                }
            }
            said.Sort((x, z) => z.mm.CompareTo(x.mm));
            var top = new List<string>();
            for (int i = 0; i < said.Count && i < 16; i++) top.Add(said[i].line);
            Debug.Log("[Surgeo] static-" + (LapStaticDepenetrate ? "depenetrate" : "contact") + ": " + parts.Count + " organ parts; " + pairs + " overlaps over " + (DepenMin * 1e3f).ToString("0.0") + " mm taken out (" + verts + " vertices, " + meshes + " new meshes) in " +
                      clock.ElapsedMilliseconds + " ms; deepest: " + (top.Count > 0 ? string.Join("; ", top) : "none") + ".");
        }
    }
}

using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Processing;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// "-surgeo-data-moves-embed 1" (scene build; default off; needs -surgeo-data-moves 1): a case's organ move (case.json Moves) carries
    /// what lies inside its organs, and the lining is given its shape from before the move.
    ///
    /// Why (run N1, 2026-12-09): the lining is built in the final shape (FinalMesh: the moves' To), so it hugs the LIFTED liver. Before
    /// the lift the liver at rest crossed it (3533 lining vertices inside the rest liver, 1602 deeper than 6 mm: see-through check (o)
    /// "seen past the lining ... behind it world CT_liver" from the working ports on). After the lift the parts inside the liver that
    /// the move left behind (the portal and hepatic trunks in the liver, 80 to 100 % inside it) hung below it with the lining wrapped
    /// round them: the lining drawn in front of the liver (still 09) and a surface on the hook's way to the Calot seam.
    ///
    /// 1. Embedded parts (MoveEmbedded): the static parts the case names in the move's Embedded list are carried by the move as deep as
    ///    they lie in its organs at rest: none of the shift at EmbedNoneMm inside (or outside) the organs' surface, all of it from
    ///    EmbedFullMm inside. Their parts outside the organs stay; they stretch between. They go into the move's blend (one blend a part),
    ///    so the lining is built round them where they are carried to.
    /// 2. The lining before the move (LiningBeforeMoves): the lining near the moved organs in their final place (all of the move within
    ///    LiningNearMm, none from LiningFarMm) is taken back by the move (fixed point: q = p - Shift(q) w(p)). The gas's blend then
    ///    makes the lining in that shape; each move's blend takes it on to the shape as built. Both blends hold the lining: the
    ///    world adds their moves (one d each, by vertex); the drawn mesh is written by a StackedBlend (the sum of the blends, so the
    ///    gas and the move do not overwrite each other).
    /// </summary>
    public static partial class FullBodySurgerySceneBuilder
    {
        internal static readonly bool LapMovesEmbed = SurgeoCommandLine.RawValue("-surgeo-data-moves-embed") == "1";

        const float EmbedVoxel = 0.0015f, LiningMoveVoxel = 0.002f;

        static float EmbedFade(float full, float none, float x)
        {
            if (none == full) return x <= full ? 1f : 0f;
            float t = Mathf.Clamp01((x - none) / (full - none));
            return t * t * (3f - 2f * t);
        }

        // the 13 neighbours before a voxel in index order ((x * Ny + y) * Nz + z), and their lengths in voxels
        static readonly int[,] s_ChamferBack = BuildChamferBack();
        static int[,] BuildChamferBack()
        {
            var l = new List<int[]>();
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                if (dx < 0 || (dx == 0 && dy < 0) || (dx == 0 && dy == 0 && dz < 0)) l.Add(new[] { dx, dy, dz });
            var a = new int[l.Count, 3];
            for (int i = 0; i < l.Count; i++) { a[i, 0] = l[i][0]; a[i, 1] = l[i][1]; a[i, 2] = l[i][2]; }
            return a;
        }

        /// <summary>Distance (m, chamfer 1 / sqrt 2 / sqrt 3) of every voxel from the seed voxels (0 in them).</summary>
        static float[] EmbedChamfer(VoxelSpace s, bool[] seed)
        {
            int nx = s.Nx, ny = s.Ny, nz = s.Nz;
            var d = new float[s.Count];
            for (int i = 0; i < d.Length; i++) d[i] = seed[i] ? 0f : float.MaxValue;
            int n = s_ChamferBack.GetLength(0);
            var len = new float[n];
            for (int k = 0; k < n; k++) len[k] = s.Voxel * Mathf.Sqrt(s_ChamferBack[k, 0] * s_ChamferBack[k, 0] + s_ChamferBack[k, 1] * s_ChamferBack[k, 1] + s_ChamferBack[k, 2] * s_ChamferBack[k, 2]);
            for (int pass = 0; pass < 2; pass++)
            {
                int sign = pass == 0 ? 1 : -1;
                for (int xi = 0; xi < nx; xi++) for (int yi = 0; yi < ny; yi++) for (int zi = 0; zi < nz; zi++)
                {
                    int x = pass == 0 ? xi : nx - 1 - xi, y = pass == 0 ? yi : ny - 1 - yi, z = pass == 0 ? zi : nz - 1 - zi;
                    int i = s.Index(x, y, z);
                    float best = d[i];
                    if (best == 0f) continue;
                    for (int k = 0; k < n; k++)
                    {
                        int ax = x + sign * s_ChamferBack[k, 0], ay = y + sign * s_ChamferBack[k, 1], az = z + sign * s_ChamferBack[k, 2];
                        if (!s.InRange(ax, ay, az)) continue;
                        float c = d[s.Index(ax, ay, az)];
                        if (c == float.MaxValue) continue;
                        c += len[k];
                        if (c < best) best = c;
                    }
                    d[i] = best;
                }
            }
            for (int i = 0; i < d.Length; i++) if (d[i] == float.MaxValue) d[i] = 1f;
            return d;
        }

        static Vec3[] EmbedVec(Vector3[] v)
        {
            var a = new Vec3[v.Length];
            for (int i = 0; i < v.Length; i++) a[i] = CoreConvert.ToVec3(v[i]);
            return a;
        }

        /// <summary>The voxels in or on the meshes, over their box padded by pad (m).</summary>
        static VoxelSpace EmbedVolume(List<Mesh> meshes, float voxel, float pad, out bool[] solid)
        {
            solid = null;
            Vec3 lo = new Vec3(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
            foreach (Mesh m in meshes)
            {
                Bounds b = m.bounds;
                lo = new Vec3(Mathf.Min(lo.x, b.min.x), Mathf.Min(lo.y, b.min.y), Mathf.Min(lo.z, b.min.z));
                hi = new Vec3(Mathf.Max(hi.x, b.max.x), Mathf.Max(hi.y, b.max.y), Mathf.Max(hi.z, b.max.z));
            }
            if (lo.x > hi.x) return null;
            Vec3 p = new Vec3(pad, pad, pad);
            var s = VoxelSpace.Around(lo - p, hi + p, voxel, 2);
            if ((long)s.Nx * s.Ny * s.Nz > 30_000_000L) return null;
            solid = new bool[s.Count];
            foreach (Mesh m in meshes)
            {
                Vec3[] pos = EmbedVec(m.vertices);
                int[] tris = m.triangles;
                MeshVoxels.MarkInside(pos, tris, s, solid, null, 0, out _);
                MeshVoxels.MarkSurface(pos, tris, s, solid, null, 0);
            }
            return s;
        }

        static float EmbedSample(VoxelSpace s, float[] field, Vec3 p, float outside)
        {
            if (s.IndexOf(p) < 0) return outside;
            return s.Sample(field, p);
        }

        /// <summary>
        /// The move's embedded parts (case.json Moves[].Embedded): carried by the move as deep as they lie in its organs at rest (the
        /// blend's From meshes). A part already in a blend is left as it is.
        /// </summary>
        static void MoveEmbedded(MeshBlend blend, LapOrganMove move, List<(BodyPartEntry part, GameObject go)> staticParts, HashSet<MeshFilter> movedFilters, string folder)
        {
            if (blend == null || move.Embedded == null || move.Slide == null) return;
            var rest = new List<Mesh>();
            foreach (MeshBlend.Entry e in blend.Entries) if (e.From != null) rest.Add(e.From);
            VoxelSpace s = EmbedVolume(rest, EmbedVoxel, 0.004f, out bool[] solid);
            if (s == null) { Debug.LogWarning("[Surgeo] move-embed: organ move '" + move.Label + "': no volume of its organs (none, or too big a box); nothing carried."); return; }
            var outside = new bool[solid.Length];
            for (int i = 0; i < solid.Length; i++) outside[i] = !solid[i];
            float[] depth = EmbedChamfer(s, outside);      // depth inside the organs at rest (0 outside)
            float none = Mathf.Max(0f, move.EmbedNoneMm) * 1e-3f, full = Mathf.Max(none + 1e-4f, (move.EmbedFullMm > 0f ? move.EmbedFullMm : 6f) * 1e-3f);      // 0: the data left it out
            int carried = 0;
            var said = new List<string>();
            foreach (var (part, go) in staticParts)
            {
                if (!move.Embedded(part)) continue;
                var filter = go.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;
                if (movedFilters.Contains(filter)) { said.Add(part.Name + " (in another blend: left)"); continue; }
                Mesh from = filter.sharedMesh;
                Vector3[] v = from.vertices;
                int moved = 0, deep = 0;
                float most = 0f;
                for (int i = 0; i < v.Length; i++)
                {
                    Vec3 p = CoreConvert.ToVec3(v[i]);
                    float w = EmbedFade(full, none, EmbedSample(s, depth, p, 0f));
                    if (w <= 0f) continue;
                    Vec3 sh = move.Slide.Shift(p) * w;
                    if (sh.LengthSq < 1e-10f) continue;
                    v[i] += CoreConvert.ToVector3(sh);
                    moved++;
                    if (w >= 0.999f) deep++;
                    most = Mathf.Max(most, sh.Length);
                }
                if (moved == 0) { said.Add(part.Name + " (not inside: left)"); continue; }
                Mesh to = UnityEngine.Object.Instantiate(from);
                to.vertices = v;
                to.RecalculateNormals();
                to.RecalculateBounds();
                to = SurgeoEditorUtil.SaveMeshAsset(to, folder, part.Id + "_embedded");
                blend.Entries.Add(new MeshBlend.Entry { Filter = filter, From = from, To = to });
                movedFilters.Add(filter);
                MakeBlendable(go);
                carried++;
                said.Add(part.Name + " " + moved + " of " + v.Length + " vertices (" + deep + " all the way), up to " + (most * 1e3f).ToString("0.0") + " mm");
            }
            Debug.Log("[Surgeo] move-embed: organ move '" + move.Label + "' carries " + carried + " embedded parts by their depth in its organs at rest (none at " +
                      (none * 1e3f).ToString("0.0") + " mm, all from " + (full * 1e3f).ToString("0.0") + " mm in): " + (said.Count > 0 ? string.Join("; ", said) : "none named matched") + ".");
        }

        /// <summary>
        /// The lining in its shape from before the case's moves: the gas's blend makes that shape (its From and To moved back), each move's
        /// blend takes the lining from there on to the shape as built; a StackedBlend writes the sum of the blends on the drawn mesh.
        /// </summary>
        static void LiningBeforeMoves(GameObject lining, MeshBlend insufflation, LapOrganMove[] moves, List<MeshBlend> blends, string assetFolder, List<(BodyPartEntry part, GameObject go)> staticParts = null)
        {
            if (lining == null || insufflation == null || moves == null || blends == null) return;
            var f = lining.GetComponent<MeshFilter>();
            int ie = insufflation.Entries.FindIndex(e => e.Filter == f);
            if (f == null || ie < 0) { Debug.LogWarning("[Surgeo] move-embed: the lining is not in the gas's blend; its shape before the moves is not made."); return; }
            MeshBlend.Entry ins = insufflation.Entries[ie];
            if (ins.From == null || ins.To == null) return;
            Vector3[] built = ins.To.vertices, flat = ins.From.vertices;
            if (built.Length != flat.Length) return;
            var deltas = new List<Vector3[]>();
            var used = new List<MeshBlend>();
            var total = new Vector3[built.Length];
            for (int k = 0; k < moves.Length && k < blends.Count; k++)
            {
                LapOrganMove move = moves[k];
                MeshBlend b = blends[k];
                if (b == null || move.Slide == null) continue;
                var final = new List<Mesh>();
                foreach (MeshBlend.Entry e in b.Entries) if (e.Filter != f && e.To != null) final.Add(e.To);
                float near = (move.LiningNearMm > 0f ? move.LiningNearMm : 10f) * 1e-3f, far = Mathf.Max(near + 1e-3f, (move.LiningFarMm > 0f ? move.LiningFarMm : 30f) * 1e-3f);      // 0: the data left it out
                VoxelSpace s = EmbedVolume(final, LiningMoveVoxel, far + 0.004f, out bool[] solid);
                if (s == null) { Debug.LogWarning("[Surgeo] move-embed: organ move '" + move.Label + "': no volume of its organs; the lining is not moved back for it."); continue; }
                float[] dist = EmbedChamfer(s, solid);      // distance outside the moved organs in their final place (0 in them)
                // the lining over a covered structure the move leaves where it is (the hilum's ducts and vessels outside the liver; the cystic
                // duct's and artery's roots are pinned to the lining there) stays: none of the move within 3 mm of one, all of it from 8 mm
                float[] stay = null; int stayParts = 0;
                if (staticParts != null)
                {
                    var moving = new HashSet<MeshFilter>();
                    foreach (MeshBlend.Entry e in b.Entries) if (e.Filter != null) moving.Add(e.Filter);
                    var stayMask = new bool[s.Count];
                    foreach (var (part, go) in staticParts)
                    {
                        if (go == null || !LapCovered(part)) continue;
                        var pf = go.GetComponent<MeshFilter>();
                        if (pf == null || pf.sharedMesh == null || moving.Contains(pf)) continue;
                        Bounds pb = pf.sharedMesh.bounds;
                        if (!pb.Intersects(new Bounds(CoreConvert.ToVector3((s.Origin + s.Max) * 0.5f), CoreConvert.ToVector3(s.Max - s.Origin)))) continue;
                        Vec3[] pp = EmbedVec(pf.sharedMesh.vertices); int[] pt = pf.sharedMesh.triangles;
                        MeshVoxels.MarkInside(pp, pt, s, stayMask, null, 0, out _);
                        MeshVoxels.MarkSurface(pp, pt, s, stayMask, null, 0);
                        stayParts++;
                    }
                    if (stayParts > 0) stay = EmbedChamfer(s, stayMask);
                }
                var delta = new Vector3[built.Length];
                int moved = 0, all = 0;
                float most = 0f;
                for (int i = 0; i < built.Length; i++)
                {
                    Vec3 p = CoreConvert.ToVec3(built[i]);
                    float w = EmbedFade(near, far, EmbedSample(s, dist, p, 1f));
                    if (stay != null) w *= EmbedFade(0.008f, 0.003f, EmbedSample(s, stay, p, 1f));
                    if (w <= 0f) continue;
                    Vec3 q = p;
                    for (int it = 0; it < 8; it++) q = p - move.Slide.Shift(q) * w;
                    Vector3 dv = CoreConvert.ToVector3(q - p);
                    if (dv.sqrMagnitude < 1e-10f) continue;
                    delta[i] = dv; total[i] += dv;
                    moved++;
                    if (w >= 0.999f) all++;
                    most = Mathf.Max(most, dv.magnitude);
                }
                if (moved == 0) continue;
                deltas.Add(delta); used.Add(b);
                Debug.Log("[Surgeo] move-embed: the lining before organ move '" + move.Label + "': " + moved + " of " + built.Length + " vertices taken back by the move (" + all +
                          " all of it, within " + (near * 1e3f).ToString("0") + " mm of its organs in their final place; none from " + (far * 1e3f).ToString("0") + " mm; kept still within 3 to 8 mm of " + stayParts + " covered structures the move leaves), up to " + (most * 1e3f).ToString("0.0") + " mm.");
            }
            if (used.Count == 0) { Debug.Log("[Surgeo] move-embed: the lining is not near any moved organ; left as built."); return; }
            string folder = assetFolder + "/LiningBeforeMoves";
            Mesh Shape(Mesh like, Vector3[] v, string name)
            {
                Mesh m = UnityEngine.Object.Instantiate(like);
                m.name = name;
                m.vertices = v;
                m.RecalculateNormals();
                m.RecalculateBounds();
                return SurgeoEditorUtil.SaveMeshAsset(m, folder, name);
            }
            var preFlat = new Vector3[built.Length];
            var cur = new Vector3[built.Length];
            for (int i = 0; i < built.Length; i++) { preFlat[i] = flat[i] + total[i]; cur[i] = built[i] + total[i]; }
            Mesh flatMesh = Shape(ins.From, preFlat, "PeritonealLining_Flat_BeforeMoves");
            Mesh curMesh = Shape(ins.To, cur, "PeritonealLining_BeforeMoves");
            insufflation.Entries[ie] = new MeshBlend.Entry { Filter = f, From = flatMesh, To = curMesh };
            for (int k = 0; k < used.Count; k++)
            {
                Mesh next;
                if (k == used.Count - 1) next = ins.To;      // the last move ends on the lining as built
                else
                {
                    var nv = new Vector3[cur.Length];
                    for (int i = 0; i < cur.Length; i++) nv[i] = cur[i] - deltas[k][i];
                    next = Shape(ins.To, nv, "PeritonealLining_After_" + used[k].Label.Replace(' ', '_'));
                    cur = nv;
                }
                used[k].Entries.Add(new MeshBlend.Entry { Filter = f, From = curMesh, To = next });
                curMesh = next;
            }
            var stack = lining.AddComponent<StackedBlend>();
            stack.Blends = new List<MeshBlend> { insufflation };
            stack.Blends.AddRange(used);
            Debug.Log("[Surgeo] move-embed: the lining is made before the moves by the gas's blend and taken on by " + used.Count + " move blend(s) (" + string.Join(", ", used.ConvertAll(b => b.Label)) + "); a StackedBlend writes their sum.");
        }
    }
}

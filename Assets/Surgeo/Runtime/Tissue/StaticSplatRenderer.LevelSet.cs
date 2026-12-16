using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Diagnostics;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// -surgeo-static-levelset 1 (default off): the bake of a static organ's splats by the paper's surface (PAPER2 spec section A).
    /// For one organ mesh on a regular grid of voxel size s:
    ///   1 surface voxels: a voxel is marked when its box (half size 0.5 + 0.001 voxels) overlaps a triangle, by the separating axis test
    ///     (voxelize_mesh_gs.glsl:79-104, the test :250-332);
    ///   2 fill: background seeded at the 8 grid corners, grown through the 26 neighbours into unmarked voxels, everything not background is
    ///     foreground (voxelize_mesh_cs.glsl:64-112; also true of an open mesh: the flood leaks in, the foreground is the surface voxels);
    ///   3 label +1 inside, -1 outside (dissectible_image_builder_cs.glsl:689-703);
    ///   4 redistance by the paper's upwind PDE (DissectWorld.PaperRedistanceDist: ComputeDist.h:81-113, image_redist_3d_cs.glsl:100-177);
    ///   5 outward normal = minus the central difference of the distance (image_redist_3d_cs.glsl:36-98);
    ///   6 distance in particle spacings d = dist / h;
    ///   7 band: 0 <= d < 0.5 (quad_splat_ms.glsl:459-460);
    ///   8 push: p = centre + 0.85 d rad n, rad = h / 2 (quad_splat_ms.glsl:259);
    ///   9 quad half size 0.35 rad 8 / N = 1.4 s (quad_splat_ms.glsl:208-212, :264), as SkinLevelSet.
    /// Each kept voxel becomes one StaticSplat record bound to its nearest triangle, so the draw path (SkinStatic) is unchanged.
    /// DEVIATION D-A0: the paper has no tissue without particles; these splats ride their triangle rigidly, F = identity
    /// (quad_splat_ms.glsl:259-282 with F = I). DEVIATION D-A3: -surgeo-static-levelset-passes K > 0 caps the redistance passes (the paper
    /// runs the largest image side). The grid cap raises s past 60M voxels, so s need not be h / integer (N_eff = h / s).
    /// </summary>
    public sealed partial class StaticSplatRenderer
    {
        static readonly bool s_LevelSet = SurgeoCommandLine.RawValue("-surgeo-static-levelset") == "1";
        // -surgeo-static-levelset-thin 1: thin organs (the flood leaked, or surface voxels > half the foreground) get a back: DEVIATION D-C2
        static readonly bool s_Thin = SurgeoCommandLine.RawValue("-surgeo-static-levelset-thin") is "1" or "2";
        // -surgeo-static-levelset-thin 2: on a thin organ each splat takes its nearest triangle's normal, turned to its own face of the slab:
        // DEVIATION D-C3 from the paper's central-difference normals (image_redist_3d_cs.glsl:36-98; dissectible_image_builder_cs.glsl:645).
        // The slab (both thin modes, D-C2): a sheet that is not the lining is thickened by one voxel on EACH side of the mesh (3 voxels; the mesh is the sheet's mid-surface,
        // its faces lie at most about a voxel from it). The lining (Inward) is thickened away from the cavity only, by 2 voxels (the side toward the cavity is found from the
        // geometry, not the normal's sign: the mesh's winding is not reliable), so its drawn inner face stays on the mesh and never pokes into what lies against the wall.
        // Why that much is enough: each face is its own continuous layer of overlapping quads (half size 1.4 s, spacing s), so a grazing ray cannot pass between them; the
        // normals come from the triangles, so no empty interior is needed for a gradient.
        static readonly bool s_Thin2 = SurgeoCommandLine.RawValue("-surgeo-static-levelset-thin") == "2";
        // -surgeo-static-sheet-mm T (with the thin rule): a sheet is drawn as a slab T thick (DEVIATION D-C4, below at the thin rule)
        static readonly float s_SheetM = Arg("-surgeo-static-sheet-mm", 0f) / 1000f;
        // -surgeo-static-fill 1: the organ's inside filled with interior splats (FILL1 phase 2, below after the band's splats); FillDepth deep under a thick organ's skin
        static readonly bool s_Fill = SurgeoCommandLine.RawValue("-surgeo-static-fill") == "1";
        // -surgeo-static-fill-shade 1 (with -surgeo-static-fill): the interior splats face the eye but are lit with the nearest surface normal (DissectSplat.compute SkinStatic)
        static readonly bool s_FillShade = SurgeoCommandLine.RawValue("-surgeo-static-fill-shade") == "1";
        const float FillDepth = 0.008f;
        int _fillCount;
        // -surgeo-static-lining-mm T (default 0: off; with -surgeo-static-levelset-thin): the lining (Inward) drawn as a solid wall T mm deep behind its face.
        // Found 2026-11-25 (run colonfall_adrenal, the wall's pinholes and dashes): the D-C2 thickening of the lining never happened. OrientAway took each
        // triangle's normal with Vector3.normalized, which returns zero below a length of 1e-5; the lining's cross products (2.4 mm triangles, in metres)
        // are about 5e-6, so 99.1 % of its triangles had no direction (offline copy of these steps on the lining's OBJ: 68128 of 68730), the thickening
        // added 9649 voxels instead of about 326000, and the orientation vote ran on the other 1 % and turned the main component (61836 triangles) the
        // wrong way (margin 6.5 %; 65.8 % the other way with every triangle). The lining stayed a shell one to two voxels thick: no inside, so the paper's
        // central difference normals were a ridge's noise (2.7 % within 30 degrees of the triangles; that figure was itself zero-normal noise) and every
        // parting showed the shell's other side. With the switch: (1) unit normals by the length itself (UnitOf), so the thickening and the vote see every
        // triangle; (2) the slab T deep away from the cavity (DEVIATION D-C2 as before, now with a chosen depth; the paper has no thin tissue: its steps 3
        // to 9 then run on a slab with a real inside); (3) its inside filled with interior splats as -surgeo-static-fill does for organs (FILL1 phase 2;
        // with -surgeo-static-fill-shade 1 they are lit with their face's normal turned to the eye), so a parting shows wall, not the back face.
        // T up to about 2 R voxels deep (R = the trusted band, 5 voxels at N 2: 10 mm at the lining's 1 mm voxel); deeper, the slab's middle is untrusted and made outside.
        static readonly float s_LiningM = Arg("-surgeo-static-lining-mm", 0f) / 1000f;
        /// <summary>The unit vector along c by its own length (zero only for a zero vector): Vector3.normalized returns zero below 1e-5.</summary>
        static Vector3 UnitOf(Vector3 c) { float m = c.magnitude; return m > 1e-30f ? c / m : Vector3.zero; }
        // -surgeo-static-solid 1 (with the level set): each organ's distance is merged into StaticSolid's combined field while it is live
        static readonly bool s_SolidOn = s_LevelSet && SurgeoCommandLine.RawValue("-surgeo-static-solid") == "1";
        // -surgeo-static-levelset-every 1 (with -surgeo-static-levelset 1): every plain tissue mesh in the cavity, not only OrganGive's list
        static readonly bool s_Every = s_LevelSet && SurgeoCommandLine.RawValue("-surgeo-static-levelset-every") == "1";
        internal static bool EveryOn => s_Every;
        // NOTE on -surgeo-static-levelset-every (kept, default off, unused): its selection failed in the GPU run. The lining is an open shell, so a ray from the
        // operative region escapes through its gaps and a rib or a gluteus counts as inside; and the 'near a world tissue' test found 0 (either the data
        // tissues' vertices were not there at attach, or the hash is wrong). The on-demand path below replaces it: only what the scope sees is baked.

        // -surgeo-static-levelset-ondemand 1: a plain tissue mesh that the census v2 sees in the scope view is put on the paper's surface then (at most 1 a frame: the bake is synchronous).
        static readonly bool s_OnDemand = s_LevelSet && SurgeoCommandLine.RawValue("-surgeo-static-levelset-ondemand") == "1";
        internal static bool OnDemandOn => s_OnDemand;
        static readonly Queue<MeshRenderer> s_Queue = new Queue<MeshRenderer>();
        static readonly HashSet<MeshRenderer> s_Queued = new HashSet<MeshRenderer>();

        /// <summary>Asks for an organ to be converted soon (queued; no work when the switch is off, or the organ is already queued, static or drawn by the world).</summary>
        public static void RequestConvert(MeshRenderer mr)
        {
            if (!s_OnDemand || mr == null || s_Queued.Contains(mr)) return;
            s_Queued.Add(mr); s_Queue.Enqueue(mr);
        }

        /// <summary>Converts the queued organs, at most 1 a frame (called once a frame by the attacher).</summary>
        private static void DrainOnDemand()
        {
            if (!s_OnDemand || s_Queue.Count == 0) return;
            for (int i = 0; i < 1 && s_Queue.Count > 0; i++)
            {
                MeshRenderer mr = s_Queue.Dequeue();
                ConvertNow(mr);
            }
        }

        static float NativeMB() => UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576f;
        static float ReservedMB() => UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576f;

        /// <summary>
        /// Puts one plain tissue mesh on the paper's static level set now (the Build path, the pooled buffers, the cap, the thin rule and the logs of the
        /// attach pass, around a single organ). Idempotent: nothing happens for an organ that is already static, a CT organ, a data tissue or a world organ.
        /// Returns true when the organ was converted.
        /// </summary>
        public static bool ConvertNow(MeshRenderer mr)
        {
            if (!s_LevelSet || mr == null) return false;
            MeshFilter f = mr.GetComponent<MeshFilter>();
            if (f == null || f.sharedMesh == null) return false;
            if (f.GetComponent<StaticSplatRenderer>() != null || f.GetComponent<CtSplatOrgan>() != null) return false;
            if (DissectWorld.ClaimsStatic(f.name) && !DissectWorld.AddClipped(f.name, out _)) return false;      // a world organ
            if (!IsPlainTissueMesh(mr, false, true, s_Region)) return false;      // -surgeo-static-levelset-region: the region's size floor (no 200-vertex floor)
            if (!f.sharedMesh.isReadable) { Debug.LogWarning("[Surgeo] static-levelset-ondemand: '" + f.name + "' mesh is not readable: it stays a plain mesh."); return false; }
            s_Budget = (int)Arg("-surgeo-static-splat-max", 4_000_000f);
            var watch = Stopwatch.StartNew();
            float n0 = NativeMB(), r0 = ReservedMB();
            LevelSetBegin();
            float mm = Arg("-surgeo-static-splats", 0.8f);
            var r = f.gameObject.AddComponent<StaticSplatRenderer>();
            r.SpacingWorld = mm * 1e-3f;
            r.Inward = false; r.Extra = true;
            r.SplatSize = Arg("-surgeo-static-splat-size", 1.0f);
            r.Band = Arg("-surgeo-static-splat-band", 1.5f);
            r.SmoothPasses = (int)Arg("-surgeo-static-splat-smooth", 3f);
            bool ok = r.Build();
            LevelSetRelease();
            int step = DissectWorld.Instance != null ? DissectWorld.Instance.ProbeSteps : -1;
            if (!ok) { Destroy(r); Debug.LogWarning("[Surgeo] static-levelset-ondemand: '" + f.name + "' was not converted (kept no splats or over the cap): it stays a plain mesh. Step " + step + "."); return false; }
            Debug.Log("[Surgeo] converted on demand: " + f.name + ", " + r.SplatCount + " splats, " + watch.ElapsedMilliseconds + " ms, step " + step + "; Unity native " + n0.ToString("0") + " -> " + NativeMB().ToString("0") +
                      " MB allocated, " + r0.ToString("0") + " -> " + ReservedMB().ToString("0") + " MB reserved.");
            return true;
        }

        /// <summary>Drops the pooled work arrays and the two redistance GPU buffers (no summary line: LevelSetEnd prints that for the attach pass).</summary>
        private static void LevelSetRelease()
        {
            FieldEnd();
            s_PoolSt = null; s_PoolMask = null; s_PoolPhi = null; s_PoolDist = null;
            s_RdA?.Release(); s_RdA = null; s_RdB?.Release(); s_RdB = null;
            GC.Collect();
        }

        /// <summary>Set on the organs the 'every' pass added (outside OrganGive.Organs).</summary>
        internal bool Extra;
        static int s_LsOrgans, s_LsFallback, s_LsMs; static long s_LsSplats;
        static Bounds s_LsRegion; static bool s_LsRegionKnown;

        // Collision coverage is independent of which meshes need fine splats.
        // Include the full bodies, lining and endpoints of their blend paths.
        static Bounds SolidRegion()
        {
            Bounds region = s_LsRegion;
            region.Expand(0.06f);
            if (SurgeoCommandLine.RawValue("-surgeo-solid-full-bounds") != "1") return region;
            var bodies = new HashSet<MeshFilter>();
            foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsSortMode.None))
            {
                if (g.Lining != null) bodies.Add(g.Lining);
                foreach (MeshFilter f in g.Organs)
                    if (f != null && DissectWorld.ClaimsStatic(f.name)) bodies.Add(f);
            }
            void Include(MeshFilter filter, Mesh mesh)
            {
                if (mesh == null) return;
                Bounds b = mesh.bounds;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 c = new Vector3((i & 1) == 0 ? b.min.x : b.max.x,
                        (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                    region.Encapsulate(filter.transform.TransformPoint(c));
                }
            }
            foreach (MeshFilter f in bodies) Include(f, f.sharedMesh);
            foreach (MeshBlend blend in FindObjectsByType<MeshBlend>(FindObjectsSortMode.None))
                foreach (MeshBlend.Entry e in blend.Entries)
                    if (e.Filter != null && bodies.Contains(e.Filter)) { Include(e.Filter, e.From); Include(e.Filter, e.To); }
            region.Expand(0.04f);
            return region;
        }
        // the work arrays are pooled: grown when an organ needs more, kept for the next organ, dropped at the end of the attach pass
        static byte[] s_PoolSt, s_PoolMask; static float[] s_PoolPhi, s_PoolDist;
        static long s_LsPeakBytes; static int s_LsOverCap;
        // the redistance's two GPU buffers, pooled: a released buffer is freed only at the end of the frame, and the whole attach pass is one frame
        static ComputeBuffer s_RdA, s_RdB;
        static void PoolBuf(ref ComputeBuffer b, int count)
        {
            if (b != null && b.count >= count) return;
            int cap = Mathf.Max(count, b != null ? b.count + b.count / 2 : 0);
            b?.Release();
            b = new ComputeBuffer(cap, 4);
        }

        static T[] Pool<T>(ref T[] a, long need)
        {
            if (a == null || a.LongLength < need) { a = null; a = new T[Math.Min(Math.Max(need, 1), 70_000_000L)]; }
            return a;
        }
        static void LsPeak() { long b = GC.GetTotalMemory(false); if (b > s_LsPeakBytes) s_LsPeakBytes = b; }

        /// <summary>Reset at the start of an attach pass.</summary>
        private static void LevelSetBegin()
        {
            FieldBegin();
            s_LsOrgans = 0; s_LsFallback = 0; s_LsOverCap = 0; s_LsMs = 0; s_LsSplats = 0; s_LsRegionKnown = false; s_LsPeakBytes = 0;
            Bounds b = new Bounds(); bool any = false;
            foreach (WorldTissue t in WorldTissue.All)
            {
                if (t == null) continue;
                Renderer r = t.GetComponent<Renderer>();
                if (r == null) continue;
                if (!any) { b = r.bounds; any = true; } else b.Encapsulate(r.bounds);
            }
            if (any) { b.Expand(2f * Arg("-surgeo-static-levelset-near", 60f) * 1e-3f); s_LsRegion = b; s_LsRegionKnown = true; }
            else Debug.LogWarning("[Surgeo] static-levelset: no data tissues yet, so no operative region: every organ takes N = 2.");
        }

        private static void LevelSetEnd()
        {
            FieldEnd();
            LsPeak();
            long pool = (s_PoolSt?.LongLength ?? 0) + (s_PoolMask?.LongLength ?? 0) + 4L * ((s_PoolPhi?.LongLength ?? 0) + (s_PoolDist?.LongLength ?? 0));
            Debug.Log("[Surgeo] static-levelset: " + s_LsOrgans + " organs on the paper surface, " + s_LsFallback + " organs left on the old skin, " + s_LsSplats + " splats (" +
                      (s_LsSplats * 64L / 1048576f).ToString("0") + " MB), " + s_LsMs + " ms in all; peak managed memory " + (s_LsPeakBytes >> 20) + " MB, work arrays " + (pool >> 20) + " MB (dropped now).");
            s_PoolSt = null; s_PoolMask = null; s_PoolPhi = null; s_PoolDist = null;
            s_RdA?.Release(); s_RdA = null; s_RdB?.Release(); s_RdB = null;
            GC.Collect();
            Debug.Log("[Surgeo] static-levelset: " + s_LsOverCap + " organs skipped for the total cap; bake " + (s_LsMs / 1000f).ToString("0.0") + " s; managed " + (GC.GetTotalMemory(false) >> 20) + " MB, Unity native allocated " +
                      (UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() >> 20) + " MB, reserved " + (UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() >> 20) + " MB.");
        }

        // The 'every' pass's selection (one rule for the attach and the census, via IsPlainTissueMesh): a mesh counts when
        //  (a) some of it lies on the cavity side of the lining: a ray from the operative region's centre to up to 32 of its vertices crosses no
        //      lining triangle (a temporary MeshCollider on the lining, backfaces counted, removed again), or
        //  (b) it lies within 20 mm of a world tissue's mesh vertices (dissection can expose it: kidney, adrenal, pancreas, vessels beside the operation).
        // Everything else is behind the lining: neither baked nor counted. With no lining every mesh counts. Meshes not classified (spawned later)
        // count, which is the safe side for the census.
        static readonly Dictionary<Renderer, byte> s_Cav = new Dictionary<Renderer, byte>();      // 0 left out, 1 cavity side, 2 near a world tissue
        static bool s_CavActive;

        private static void ClassifyCavity(List<MeshRenderer> cand)
        {
            s_Cav.Clear(); s_CavActive = false;
            var linings = new List<MeshFilter>();
            foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsSortMode.None)) if (g.Lining != null && g.Lining.sharedMesh != null && !linings.Contains(g.Lining)) linings.Add(g.Lining);
            if (linings.Count == 0) { Debug.Log("[Surgeo] static-levelset-every: no lining: every tissue mesh counts (" + cand.Count + ")."); return; }
            var watch = Stopwatch.StartNew();
            // the world tissues' vertices in a hash of 20 mm cells
            const float nearR = 0.02f;
            var hash = new Dictionary<long, List<Vector3>>();
            long Key(int x, int y, int z) => ((long)(x + 100000) << 40) | ((long)(y + 100000) << 20) | (long)(z + 100000);
            foreach (WorldTissue wt in WorldTissue.All)
            {
                if (wt == null) continue;
                MeshFilter wf = wt.GetComponent<MeshFilter>();
                if (wf == null || wf.sharedMesh == null) continue;
                Vector3[] wv = wf.sharedMesh.vertices; Matrix4x4 l2w = wf.transform.localToWorldMatrix;
                foreach (Vector3 lv in wv)
                {
                    Vector3 p = l2w.MultiplyPoint3x4(lv);
                    long k = Key(Mathf.FloorToInt(p.x / nearR), Mathf.FloorToInt(p.y / nearR), Mathf.FloorToInt(p.z / nearR));
                    if (!hash.TryGetValue(k, out List<Vector3> l)) hash[k] = l = new List<Vector3>(4);
                    l.Add(p);
                }
            }
            // the lining's temporary colliders
            var cols = new List<MeshCollider>();
            foreach (MeshFilter lf in linings) { var mc = lf.gameObject.AddComponent<MeshCollider>(); mc.sharedMesh = lf.sharedMesh; cols.Add(mc); }
            bool oldBack = Physics.queriesHitBackfaces; Physics.queriesHitBackfaces = true;
            Physics.SyncTransforms();
            Vector3 origin;
            if (s_LsRegionKnown) origin = s_LsRegion.center;
            else { Bounds lb = cols[0].bounds; foreach (MeshCollider c in cols) lb.Encapsulate(c.bounds); origin = lb.center; }
            int nIn = 0, nNear = 0, nOut = 0;
            var namesIn = new List<string>(); var namesNear = new List<string>(); var namesOut = new List<string>();
            var verts = new List<Vector3>();
            foreach (MeshRenderer mr in cand)
            {
                Mesh m = mr.GetComponent<MeshFilter>().sharedMesh;
                verts.Clear(); m.GetVertices(verts);
                Matrix4x4 l2w = mr.transform.localToWorldMatrix;
                byte cls = 0;
                int stride = Mathf.Max(1, verts.Count / 32);
                for (int i = 0; i < verts.Count && cls == 0; i += stride)
                {
                    Vector3 p = l2w.MultiplyPoint3x4(verts[i]);
                    Vector3 d = p - origin; float dist = d.magnitude;
                    if (dist < 1e-5f) { cls = 1; break; }
                    var ray = new Ray(origin, d / dist);
                    bool crossed = false;
                    foreach (MeshCollider c in cols) if (c.Raycast(ray, out _, dist)) { crossed = true; break; }
                    if (!crossed) cls = 1;
                }
                if (cls == 0 && hash.Count > 0)
                {
                    int stride2 = Mathf.Max(1, verts.Count / 512);
                    for (int i = 0; i < verts.Count && cls == 0; i += stride2)
                    {
                        Vector3 p = l2w.MultiplyPoint3x4(verts[i]);
                        int cx = Mathf.FloorToInt(p.x / nearR), cy = Mathf.FloorToInt(p.y / nearR), cz = Mathf.FloorToInt(p.z / nearR);
                        for (int dz = -1; dz <= 1 && cls == 0; dz++) for (int dy = -1; dy <= 1 && cls == 0; dy++) for (int dx = -1; dx <= 1 && cls == 0; dx++)
                            if (hash.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out List<Vector3> l))
                                foreach (Vector3 q in l) if ((q - p).sqrMagnitude <= nearR * nearR) { cls = 2; break; }
                    }
                }
                s_Cav[mr] = cls;
                if (cls == 1) { nIn++; if (namesIn.Count < 20) namesIn.Add(mr.name); }
                else if (cls == 2) { nNear++; if (namesNear.Count < 20) namesNear.Add(mr.name); }
                else { nOut++; if (namesOut.Count < 20) namesOut.Add(mr.name); }
            }
            Physics.queriesHitBackfaces = oldBack;
            foreach (MeshCollider c in cols) Destroy(c);
            s_CavActive = true;
            Debug.Log("[Surgeo] static-levelset-every: of " + cand.Count + " tissue meshes, " + nIn + " lie on the cavity side of the lining, " + nNear + " more lie within 20 mm of a world tissue, " + nOut +
                      " are behind the lining (left out) [" + watch.ElapsedMilliseconds + " ms]. Inside: " + string.Join(" | ", namesIn) + ". Near: " + string.Join(" | ", namesNear) + ". Left out: " + string.Join(" | ", namesOut) + ".");
        }

        // -surgeo-static-levelset-region 1 (with -surgeo-static-levelset 1; default off): the static organs that take the paper's surface are chosen at attach
        // by geometry, not by OrganGive's list (fixed at the scene build by LapIsOrgan's looks and name fragments): every plain tissue mesh (IsPlainTissueMesh,
        // the census's own rule) drawn now whose renderer bounds overlap the operative region (LevelSetBegin: the data tissues' bounds grown by
        // -surgeo-static-levelset-near on each side), and nothing whose bounds lie outside it. No rays (the 'every' pass failed that way: the lining is an open
        // shell) and no names. The linings stay as chosen (OrganGive.Lining, drawn inward). Read at run time from what the scene holds: no rebuild.
        // DEVIATION (selection only): the paper draws every tissue it has from its particles (no static organs, D-A0); the bake of each organ is unchanged.
        static readonly bool s_Region = s_LevelSet && SurgeoCommandLine.RawValue("-surgeo-static-levelset-region") == "1";

        /// <summary>
        /// -surgeo-static-levelset-region 1: the organs in targets (all but the linings) replaced by the region's choice; every chosen organ goes in extras (over the
        /// attach budget it stays a plain mesh at once, as the 'every' organs do, free for on-demand). The old choice decides nothing: it is only logged against the
        /// new one. No region: nothing changes.
        /// </summary>
        private static void RegionSelect(List<MeshFilter> targets, HashSet<MeshFilter> seen, HashSet<MeshFilter> linings, HashSet<MeshFilter> extras)
        {
            if (!s_Region) return;
            s_RegionOld = null;
            var old = new HashSet<MeshFilter>();      // what the old choice would bake (not the linings, not a CT organ or an organ already on splats)
            foreach (MeshFilter f in targets)
                if (f != null && f.sharedMesh != null && !linings.Contains(f) && !extras.Contains(f) && f.GetComponent<StaticSplatRenderer>() == null && f.GetComponent<CtSplatOrgan>() == null) old.Add(f);
            if (!s_LsRegionKnown) { Debug.LogWarning("[Surgeo] static-levelset-region: no operative region (no data tissues at attach): the old choice is kept (" + old.Count + " organs)."); return; }
            targets.RemoveAll(f => f == null || !linings.Contains(f));
            seen.Clear(); seen.UnionWith(targets); extras.Clear();
            foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsSortMode.None)) if (g.Lining != null) seen.Add(g.Lining);      // a lining is never an organ here (-surgeo-static-splat-lining decides it)
            var chosen = new HashSet<MeshFilter>();
            int world = 0, mixed = 0, unreadable = 0;
            foreach (MeshRenderer r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            {
                if (!IsPlainTissueMesh(r, false, false, true) || !s_LsRegion.Intersects(r.bounds)) continue;      // the size floor by geometry, not 200 vertices
                MeshFilter f = r.GetComponent<MeshFilter>();
                if (seen.Contains(f) || f.GetComponent<StaticSplatRenderer>() != null) continue;
                if (DissectWorld.ClaimsStatic(f.name) && !DissectWorld.AddClipped(f.name, out _)) { world++; continue; }      // a world organ: the world draws it
                if (!IsPlainTissueMesh(r, false, true, true)) { mixed++; continue; }      // one splat material per submesh: a mixed set stays a plain mesh
                if (!f.sharedMesh.isReadable) { unreadable++; continue; }
                seen.Add(f); targets.Add(f); chosen.Add(f); extras.Add(f);
            }
            // the bake order's anchor (RegionOrder): the data tissues' box before the -surgeo-static-levelset-near margin
            s_RegionCoreKnown = false;
            foreach (WorldTissue t in WorldTissue.All)
            {
                Renderer tr = t != null ? t.GetComponent<Renderer>() : null;
                if (tr == null) continue;
                if (!s_RegionCoreKnown) { s_RegionCore = tr.bounds; s_RegionCoreKnown = true; } else s_RegionCore.Encapsulate(tr.bounds);
            }
            var onlyRegion = new List<string>(); var onlyNames = new List<string>();
            foreach (MeshFilter f in chosen) if (!old.Contains(f)) onlyRegion.Add(f.name);
            foreach (MeshFilter f in old) if (!chosen.Contains(f)) onlyNames.Add(f.name);
            onlyRegion.Sort(StringComparer.Ordinal); onlyNames.Sort(StringComparer.Ordinal);
            // an organ the old choice bakes whose bounds DO overlap the region but that the region did not take is a loss: named with its reason
            var lost = new List<string>();
            foreach (MeshFilter f in old)
            {
                MeshRenderer r = f.GetComponent<MeshRenderer>();
                if (chosen.Contains(f) || r == null || !s_LsRegion.Intersects(r.bounds)) continue;
                lost.Add(f.name + " (" + (!IsPlainTissueMesh(r, false, false, true) ? "not a plain tissue mesh" : DissectWorld.ClaimsStatic(f.name) && !DissectWorld.AddClipped(f.name, out _) ? "a world organ" :
                         !IsPlainTissueMesh(r, false, true, true) ? "mixed materials" : "not readable") + ")");
            }
            lost.Sort(StringComparer.Ordinal);
            s_RegionOld = old;      // RegionAfter names those of them the budget kept off the paper surface
            Vector3 lo = s_LsRegion.min * 1000f, hi = s_LsRegion.max * 1000f;
            Debug.Log("[Surgeo] static-levelset-region: chosen=" + chosen.Count + " name_rule=" + old.Count + " only_region=" + onlyRegion.Count + " only_name_rule=" + onlyNames.Count + " lost_in_region=" + lost.Count +
                      " (region " + lo.ToString("0") + " to " + hi.ToString("0") + " mm; left out in it: " + world + " world organs, " + mixed + " mixed material sets, " + unreadable + " not readable). NOT DRAWING ONLY: the " +
                      "static-solid field (with -surgeo-static-solid 1: what particles and tools collide with), check (e)'s depth grids and the scope clearance follow this choice: " +
                      onlyRegion.Count + " organs join, " + onlyNames.Count + " leave (before the budget). Lost in the region: [" + string.Join(" | ", lost) + "]. Only by the region: [" +
                      string.Join(" | ", onlyRegion) + "]. Only by the name rule: [" + string.Join(" | ", onlyNames) + "].");
        }

        static HashSet<MeshFilter> s_RegionOld;

        /// <summary>-surgeo-static-levelset-region 1, after the attach bake: the organs the old choice bakes inside the region that are NOT on the paper surface
        /// now (cut by the budget, or the bake kept nothing), by name. They are losses against today; the old choice decides nothing, it is only compared.</summary>
        private static void RegionAfter()
        {
            if (!s_Region || s_RegionOld == null) return;
            var lostNow = new List<string>(); int outside = 0;
            foreach (MeshFilter f in s_RegionOld)
            {
                if (f == null) continue;
                Renderer r = f.GetComponent<Renderer>();
                if (r == null || !s_LsRegion.Intersects(r.bounds)) { outside++; continue; }
                StaticSplatRenderer ssr = f.GetComponent<StaticSplatRenderer>();
                if (ssr == null || !ssr.OnLevelSet) lostNow.Add(f.name);
            }
            lostNow.Sort(StringComparer.Ordinal);
            Debug.Log("[Surgeo] static-levelset-region: after the bake, " + lostNow.Count + " of the " + (s_RegionOld.Count - outside) + " organs the name rule bakes inside the region are NOT on the paper surface" +
                      " (budget " + s_Budget + "; " + outside + " more lie outside the region): [" + string.Join(" | ", lostNow) + "].");
            s_RegionOld = null;
        }

        static Bounds s_RegionCore; static bool s_RegionCoreKnown;
        static Bounds BoundsOf(MeshFilter f) { Renderer r = f.GetComponent<Renderer>(); return r != null ? r.bounds : new Bounds(f.transform.position, Vector3.zero); }
        static float BoxGapSq(Bounds a, Bounds b)
        {
            float s = 0f;
            for (int k = 0; k < 3; k++) { float g = Mathf.Max(0f, Mathf.Max(a.min[k] - b.max[k], b.min[k] - a.max[k])); s += g * g; }
            return s;
        }

        /// <summary>
        /// -surgeo-static-levelset-region 1: the bake order, by geometry only. The lining first; then the organs by the gap between their bounds and the data tissues'
        /// box (s_RegionCore), nearest first, so the attach budget cuts the farthest; then by the distance from the bounds centre to that box; then vertex count,
        /// then the bounds centre (x, y, z). No names, no lists.
        /// </summary>
        private static int RegionOrder(MeshFilter a, MeshFilter b, HashSet<MeshFilter> linings)
        {
            bool la = linings.Contains(a), lb = linings.Contains(b);
            if (la != lb) return la ? -1 : 1;
            Bounds ba = BoundsOf(a), bb = BoundsOf(b);
            int c = s_RegionCoreKnown ? BoxGapSq(ba, s_RegionCore).CompareTo(BoxGapSq(bb, s_RegionCore)) : 0;
            if (c != 0) return c;
            // many organs touch the box (gap 0: liver vessels, but also ribs, vertebrae, diaphragm): then the one whose centre lies nearest the box first
            c = s_RegionCoreKnown ? s_RegionCore.SqrDistance(ba.center).CompareTo(s_RegionCore.SqrDistance(bb.center)) : 0;
            if (c != 0) return c;
            c = (a.sharedMesh != null ? a.sharedMesh.vertexCount : 0).CompareTo(b.sharedMesh != null ? b.sharedMesh.vertexCount : 0);
            if (c != 0) return c;
            c = ba.center.x.CompareTo(bb.center.x); if (c != 0) return c;
            c = ba.center.y.CompareTo(bb.center.y); if (c != 0) return c;
            return ba.center.z.CompareTo(bb.center.z);
        }

        // set in Build when LevelSetBake took the organ (its splats, if any, are the level set's); a fallback to the old bake never sets it
        bool _lsBaked;
        /// <summary>True when this organ is drawn with the paper's level-set surface: the level-set bake kept splats and Build finished (also for an
        /// on-demand conversion, which runs the same Build). False for the old bake, no splats, or over the cap. Read by the census (-surgeo-selfcheck-static-levelset 1).</summary>
        internal bool OnLevelSet => _lsBaked && _count > 0;

        /// <summary>
        /// The ONE rule for "a plain tissue mesh in view that the paper's surface must draw": used by TryAttach ('every') and by the self-check
        /// census (DissectWorld.SelfCheck.cs), so the two cannot disagree. Enabled and active, every material Surgeo/TissueHDRP (none a _Splat copy),
        /// not a splat or shadow draw object, not under an instrument, trocar or soft body, a mesh of at least 200 vertices (a bar or a marker is
        /// not an organ), and inside the cavity when there is one.
        /// </summary>
        internal static bool IsPlainTissueMesh(MeshRenderer mr, bool useCavity, bool allMaterials) => IsPlainTissueMesh(mr, useCavity, allMaterials, false);
        // sizeFloor (-surgeo-static-levelset-region, and the census under -surgeo-selfcheck-static-levelset): a renderer bounds diagonal of at least
        // MinOrganDiagM instead of 200 vertices. The atlas bowel and small vessels are low-poly (jejunum 79-154 vertices, cystic duct 156, hepatic vessels
        // 105-184), so the vertex floor dropped real organs; the smallest atlas part is 2.7 mm across, the smallest in the two cases' regions 6 mm.
        const float MinOrganDiagM = 0.005f;
        internal static bool IsPlainTissueMesh(MeshRenderer mr, bool useCavity, bool allMaterials, bool sizeFloor)
        {
            if (mr == null || !mr.enabled || !mr.gameObject.activeInHierarchy) return false;
            if (DissectWorld.DroppedDuplicate(mr)) return false;      // -surgeo-world-drop-duplicates: a twin left out (DissectWorld.Duplicates.cs)
            string n = mr.name;
            if (n.EndsWith("(splats)") || n.EndsWith("(world splats)") || n.EndsWith("(shadow)")) return false;
            if (mr.GetComponentInParent<LapInstrument>() != null || mr.GetComponentInParent<Trocar>() != null || mr.GetComponentInParent<SoftBodyObject>() != null) return false;
            // what the world owns or will own: a data tissue (the world builds from it and draws it), a CT organ's own splat draw
            if (mr.GetComponentInParent<WorldTissue>() != null || mr.GetComponent<CtSplatOrgan>() != null) return false;
            var mf = mr.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null || (sizeFloor ? mr.bounds.size.magnitude < MinOrganDiagM : mf.sharedMesh.vertexCount < 200)) return false;
            Material[] mats = mr.sharedMaterials;
            if (mats.Length == 0) return false;
            // the census asks for ANY tissue material (a mixed organ must show as a failure, not vanish); the attach needs ALL (one splat material per submesh)
            bool anyTissue = false, allTissue = true;
            foreach (Material m in mats)
            {
                bool t = m != null && m.shader != null && m.shader.name.Contains("TissueHDRP") && !m.name.EndsWith("_Splat");
                anyTissue |= t; allTissue &= t;
            }
            if (allMaterials ? !allTissue : !anyTissue) return false;
            if (useCavity && s_CavActive && s_Cav.TryGetValue(mr, out byte cav) && cav == 0) return false;      // behind the lining
            return true;
        }

        /// <summary>The level-set bake; false (with the reason logged) leaves the old bake to run.</summary>
        private bool LevelSetBake(Vector3[] v, int[] tris, int[] triSub, List<StaticSplat>[] bySub, bool[] inWorld, out int kept)
        {
            kept = 0;
            var watch = Stopwatch.StartNew();
            int nt = tris.Length / 3;
            float bandClip = inWorld != null ? DissectWorld.BandStaticClip(name) : 0f;      // -surgeo-world-workset-band: a band crop's remainder is cut by position (DissectWorld.Band.cs); 0 when off
            float scale = Mathf.Max(1e-6f, (transform.lossyScale.x + transform.lossyScale.y + transform.lossyScale.z) / 3f);
            float hW = Arg("-surgeo-dissect-world", 3f) * 1e-3f;      // the world's lattice spacing: the paper's particle spacing here
            // DEVIATION D-E (off unless -surgeo-static-levelset-far-h F > 1): an organ the 'every' pass added, outside the operative region, takes a particle
            // spacing F times the world's (voxel, band 0.5 h and quad all scale with it; the maths of quad_splat_ms.glsl:208-212, :259, :459-460 is unchanged)
            if (Extra && !(s_LsRegionKnown && s_LsRegion.Intersects(_renderer.bounds))) hW *= Mathf.Max(1f, Arg("-surgeo-static-levelset-far-h", 1f));
            float hL = hW / scale;
            ComputeShader rcs = Resources.Load<ComputeShader>("Surgeo/DissectWorld");
            if (rcs == null || !SystemInfo.supportsComputeShaders) { Debug.LogWarning("[Surgeo] static-levelset: '" + name + "' kept no splats (no compute shader): old skin."); return false; }

            // N: the world's level-set N where the organ is in the operative region, 2 elsewhere; lowered until the expected count fits the cap
            bool near = s_LsRegionKnown && s_LsRegion.Intersects(_renderer.bounds);
            int worldN = Mathf.Clamp(Mathf.RoundToInt(Arg("-surgeo-world-levelset", 2f)), 1, 8);
            int N = near && WorksetStaticNear(v) ? worldN : 2;      // -surgeo-world-workset 1: the world's N only within reach of the data tissues (StaticSplatRenderer.Workset.cs); off: always true
            double area = 0;
            for (int t = 0; t < nt; t++) area += 0.5 * Vector3.Cross(v[tris[3 * t + 1]] - v[tris[3 * t]], v[tris[3 * t + 2]] - v[tris[3 * t]]).magnitude;
            area *= (double)scale * scale;
            int capB = (int)Arg("-surgeo-static-levelset-cap", 400000f);
            while (N > 1 && 0.5 * area * N * N * N / ((double)hW * hW) > capB) N--;
            double expect = 0.5 * area * N * N * N / ((double)hW * hW);
            if (s_Total + expect > s_Budget)
            {
                // before any voxel is made: an organ that cannot fit costs nothing
                s_LsOverCap++;
                Debug.LogWarning("[Surgeo] static-levelset: '" + name + "' would pass the total cap (about " + (long)expect + " splats, " + s_Total + " in use of " + s_Budget + "): " + (Extra ? "it stays a plain mesh." : "old skin."));
                return Extra;      // an 'every' organ stays as it is (true with no splats); an OrganGive one may still fit the old skin
            }

            Vector3 vmin = v[0], vmax = v[0];
            foreach (Vector3 p in v) { vmin = Vector3.Min(vmin, p); vmax = Vector3.Max(vmax, p); }
            float s = hL / N;
            // the voxels the PDE is trusted over: the band and a margin; 8 mm (the solid field's clamp) when the combined field is built
            int RFor(float sv) { int rr = Mathf.CeilToInt(0.55f * hL / sv) + 3; if (s_SolidOn && !Inward) rr = Mathf.Max(rr, Mathf.CeilToInt(StaticSolid.ClampM / scale / sv) + 3); return rr; }
            int R = RFor(s);
            int M = R + 3;                                        // the grid's margin: the corners are background
            int nx, ny, nz; long cells;
            bool raised = false;
            while (true)
            {
                nx = Mathf.CeilToInt((vmax.x - vmin.x) / s) + 2 * M; ny = Mathf.CeilToInt((vmax.y - vmin.y) / s) + 2 * M; nz = Mathf.CeilToInt((vmax.z - vmin.z) / s) + 2 * M;
                cells = (long)nx * ny * nz;
                if (cells <= 60_000_000L) break;
                s *= Mathf.Pow(cells / 60e6f, 1f / 3f) * 1.005f; raised = true;
                R = RFor(s); M = R + 3;
            }
            float nEff = hL / s;
            int nxy = nx * ny;
            Vector3 O = vmin - Vector3.one * (M * s);

            // where the cavity is, for the lining (Inward): the operative region's centre (the lining encloses it), else the mesh's own centre; local space
            Vector3 cavL = s_LsRegionKnown ? transform.InverseTransformPoint(s_LsRegion.center) : 0.5f * (vmin + vmax);
            Vector3[] away = Inward && s_Thin ? OrientAway(v, tris, cavL) : null;      // per triangle: the unit normal on the side away from the cavity, consistently oriented
            int passes = (int)Arg("-surgeo-static-levelset-passes", 0f);
            long surf, fg, addedBack, pockets;
            bool thickened, leaked;
            int thickK, edgeCount = -1, freeCount = 0;
            float pocketVox;
            float[] phi0 = Pool(ref s_PoolPhi, cells);
            float[] dist = Pool(ref s_PoolDist, cells);
            string cacheKey = FieldKey(v, tris, scale, hL, s, nx, ny, nz, O, R, passes, cavL);
            if (cacheKey != null)
            {
                int[] stats = LoadField(cacheKey, dist, (int)cells);
                if (stats != null)
                {
                    surf = stats[0]; fg = stats[1]; addedBack = stats[2]; pockets = stats[3];
                    thickK = stats[4]; thickened = thickK > 0; leaked = fg == surf;
                    pocketVox = BitConverter.Int32BitsToSingle(stats[5]);
                    edgeCount = stats[6]; freeCount = stats[7];
                    goto fieldReady;
                }
            }

            // 1 surface voxels (bit 1)
            byte[] st = Pool(ref s_PoolSt, cells); Array.Clear(st, 0, (int)cells);
            surf = 0;
            for (int t = 0; t < nt; t++)
            {
                Vector3 A = (v[tris[3 * t]] - O) / s, B = (v[tris[3 * t + 1]] - O) / s, C = (v[tris[3 * t + 2]] - O) / s;
                Vector3 lo = Vector3.Min(A, Vector3.Min(B, C)), hi = Vector3.Max(A, Vector3.Max(B, C));
                int i0 = Mathf.Max(0, Mathf.FloorToInt(lo.x - 0.501f)), i1 = Mathf.Min(nx - 1, Mathf.FloorToInt(hi.x + 0.501f));
                int j0 = Mathf.Max(0, Mathf.FloorToInt(lo.y - 0.501f)), j1 = Mathf.Min(ny - 1, Mathf.FloorToInt(hi.y + 0.501f));
                int k0 = Mathf.Max(0, Mathf.FloorToInt(lo.z - 0.501f)), k1 = Mathf.Min(nz - 1, Mathf.FloorToInt(hi.z + 0.501f));
                for (int k = k0; k <= k1; k++) for (int j = j0; j <= j1; j++) for (int i = i0; i <= i1; i++)
                {
                    int c = i + nx * j + nxy * k;
                    if ((st[c] & 1) != 0) continue;
                    if (!TriBox(A, B, C, new Vector3(i + 0.5f, j + 0.5f, k + 0.5f), 0.501f)) continue;
                    st[c] |= 1; surf++;
                }
            }

            // 2 fill: background from the 8 corners through unmarked voxels, 26 neighbours (bit 2); the rest is foreground
            thickened = false; addedBack = 0; thickK = 2;
        refill:
            var front = new List<int>();
            for (int cz = 0; cz < 2; cz++) for (int cy = 0; cy < 2; cy++) for (int cx = 0; cx < 2; cx++)
            {
                int c = (cx * (nx - 1)) + nx * (cy * (ny - 1)) + nxy * (cz * (nz - 1));
                if ((st[c] & 3) == 0) { st[c] |= 2; front.Add(c); }
            }
            while (front.Count > 0)
            {
                var next = new List<int>(front.Count);
                foreach (int c in front)
                {
                    int ci = c % nx, cj = (c / nx) % ny, ck = c / nxy;
                    for (int dz = -1; dz <= 1; dz++) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                    {
                        int xi = ci + dx, yj = cj + dy, zk = ck + dz;
                        if (xi < 0 || yj < 0 || zk < 0 || xi >= nx || yj >= ny || zk >= nz) continue;
                        int c2 = xi + nx * yj + nxy * zk;
                        if ((st[c2] & 3) != 0) continue;
                        st[c2] |= 2; next.Add(c2);
                    }
                }
                front = next;
            }
            fg = 0;
            for (long c = 0; c < cells; c++) if ((st[c] & 2) == 0) fg++;
            leaked = fg == surf;      // nothing inside the surface voxels: an open mesh (or one the flood entered)
            if (fg == 0) { Debug.LogWarning("[Surgeo] static-levelset: '" + name + "' kept no splats (no foreground voxels): old skin."); return false; }
            if (s_Thin && !thickened && (leaked || surf * 2 > fg))
            {
                // DEVIATION D-C2 (label only; PAPER2 spec C2): a sheet's label is a shell one to two voxels thick, a ridge after the redistance whose
                // central difference normal is noise. Every surface voxel also marks the two voxels behind it, centre - k s nT (k = 1, 2; plus for an
                // Inward renderer: seen from its back), nT the unit normal of the triangle that marked it, so the paper's steps 3 to 9 run on a slab
                // three voxels thick whose viewed face stays on the mesh. The paper has no such step.
                thickened = true;
                thickK = Inward ? 2 : 1;      // voxels per side marked: the lining 2 away from the cavity, a sheet 1 each side of the mesh
                // -surgeo-static-lining-mm T: the lining T deep (at least the 2 voxels above), marked in half-voxel steps so a slanted column has no gaps
                bool liningSlab = Inward && s_LiningM > 0f;
                if (liningSlab) thickK = Mathf.Max(2, Mathf.RoundToInt(s_LiningM / scale / s));
                long before = surf;
                // -surgeo-static-sheet-mm T (default 0: off). DEVIATION D-C4 (not from the paper): a SHEET (OrganGive.IsSheet, the auto-add shape test)
                // is drawn as a slab T thick with a rounded rim: its surface voxels are dilated by round(T / 2 / s) layers (26 neighbours) before the
                // fill, so the paper's steps 3 to 9 run on that slab. The atlas sheets are 0.8 to 1.2 mm skins (the mesentery, the mesocolon: fatty
                // sheets several mm thick in the body); drawn at that thickness every edge and fold showed as a paper flap with a saw-tooth rim
                // (final2_adrenal frames 800 and 1060, "still hollow"). Not for the lining, and only for sheets (thin vessels keep the 1 voxel rule).
                int dil = 0;
                if (!Inward && s_SheetM > 0f)
                {
                    var wv = new Vector3[v.Length];
                    for (int i = 0; i < v.Length; i++) wv[i] = transform.TransformPoint(v[i]);
                    if (OrganGive.IsSheet(tris, v, wv, out string sheetWhy)) dil = Mathf.Max(1, Mathf.RoundToInt(0.5f * s_SheetM / scale / s));
                }
                if (dil > 0)
                {
                    var frontD = new List<int>();
                    for (long c = 0; c < cells; c++) if ((st[c] & 1) != 0) frontD.Add((int)c);
                    for (int layer = 0; layer < dil; layer++)
                    {
                        var nextD = new List<int>(frontD.Count);
                        foreach (int c in frontD)
                        {
                            int ck = c / nxy, cj = (c - ck * nxy) / nx, ci = c - ck * nxy - cj * nx;
                            for (int dz = -1; dz <= 1; dz++) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                            {
                                int xi = ci + dx, yj = cj + dy, zk = ck + dz;
                                if (xi < 0 || yj < 0 || zk < 0 || xi >= nx || yj >= ny || zk >= nz) continue;
                                int c2 = xi + nx * yj + nxy * zk;
                                if ((st[c2] & 1) != 0) continue;
                                st[c2] |= 1; surf++; nextD.Add(c2);
                            }
                        }
                        frontD = nextD;
                    }
                    thickK = dil;
                    addedBack = surf - before;
                    for (long c = 0; c < cells; c++) st[c] &= 0xFD;      // the background again
                    goto refill;
                }
                // -surgeo-static-lining-edge-mm E (StaticSplatRenderer.LiningEdge.cs; off: null): the slab tapers to 2 voxels within E of the lining's free edges
                bool[] edgeThin = null;
                if (liningSlab && s_LiningEdgeM > 0f)
                {
                    edgeThin = LiningEdgeNear(v, tris, s_LiningEdgeM / scale, out int edgeTris, out int freeEdges);
                    edgeCount = edgeTris; freeCount = freeEdges;
                }
                for (int t = 0; t < nt; t++)
                {
                    Vector3 A = (v[tris[3 * t]] - O) / s, B = (v[tris[3 * t + 1]] - O) / s, C = (v[tris[3 * t + 2]] - O) / s;
                    Vector3 nT = Vector3.Cross(B - A, C - A);
                    if (nT.sqrMagnitude < 1e-20f) continue;
                    nT.Normalize();
                    // the lining: away from the cavity (OrientAway's consistent orientation); a sheet: both sides
                    if (Inward && away[t].sqrMagnitude < 0.5f) continue;
                    Vector3 lo = Vector3.Min(A, Vector3.Min(B, C)), hi = Vector3.Max(A, Vector3.Max(B, C));
                    int i0 = Mathf.Max(0, Mathf.FloorToInt(lo.x - 0.501f)), i1 = Mathf.Min(nx - 1, Mathf.FloorToInt(hi.x + 0.501f));
                    int j0 = Mathf.Max(0, Mathf.FloorToInt(lo.y - 0.501f)), j1 = Mathf.Min(ny - 1, Mathf.FloorToInt(hi.y + 0.501f));
                    int k0 = Mathf.Max(0, Mathf.FloorToInt(lo.z - 0.501f)), k1 = Mathf.Min(nz - 1, Mathf.FloorToInt(hi.z + 0.501f));
                    for (int k = k0; k <= k1; k++) for (int j = j0; j <= j1; j++) for (int i = i0; i <= i1; i++)
                    {
                        var ctr = new Vector3(i + 0.5f, j + 0.5f, k + 0.5f);
                        if (!TriBox(A, B, C, ctr, 0.501f)) continue;
                        int steps = liningSlab ? 2 * (edgeThin != null && edgeThin[t] ? Mathf.Min(2, thickK) : thickK) : thickK; float stepLen = liningSlab ? 0.5f : 1f;
                        for (int kk = 1; kk <= steps; kk++)
                            for (int sd = 0; sd < (Inward ? 1 : 2); sd++)
                            {
                                Vector3 p = Inward ? ctr + kk * stepLen * away[t] : ctr + (sd == 0 ? 1f : -1f) * kk * nT;
                                int bi = Mathf.FloorToInt(p.x), bj = Mathf.FloorToInt(p.y), bk = Mathf.FloorToInt(p.z);
                                if (bi < 0 || bj < 0 || bk < 0 || bi >= nx || bj >= ny || bk >= nz) continue;
                                int bc = bi + nx * bj + nxy * bk;
                                if ((st[bc] & 1) != 0) continue;
                                st[bc] |= 1; surf++;
                            }
                    }
                }
                addedBack = surf - before;
                for (long c = 0; c < cells; c++) st[c] &= 0xFD;      // the background again
                goto refill;
            }

            // 3 label, and the trusted mask: within R voxels of the label's boundary (a 26-neighbour dilation, one voxel a step)
            byte[] mask = Pool(ref s_PoolMask, cells); Array.Clear(mask, 0, (int)cells);
            front = new List<int>();
            for (int k = 0; k < nz; k++) for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++)
            {
                int c = i + nx * j + nxy * k;
                for (int ax = 0; ax < 3; ax++)
                {
                    int i2 = i + (ax == 0 ? 1 : 0), j2 = j + (ax == 1 ? 1 : 0), k2 = k + (ax == 2 ? 1 : 0);
                    if (i2 >= nx || j2 >= ny || k2 >= nz) continue;
                    int c2 = i2 + nx * j2 + nxy * k2;
                    if (((st[c] & 2) == 0) == ((st[c2] & 2) == 0)) continue;
                    if (mask[c] == 0) { mask[c] = 1; front.Add(c); }
                    if (mask[c2] == 0) { mask[c2] = 1; front.Add(c2); }
                }
            }
            for (int step = 0; step < R && front.Count > 0; step++)
            {
                var next = new List<int>(front.Count * 2);
                foreach (int c in front)
                {
                    int ci = c % nx, cj = (c / nx) % ny, ck = c / nxy;
                    for (int dz = -1; dz <= 1; dz++) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                    {
                        int xi = ci + dx, yj = cj + dy, zk = ck + dz;
                        if (xi < 0 || yj < 0 || zk < 0 || xi >= nx || yj >= ny || zk >= nz) continue;
                        int c2 = xi + nx * yj + nxy * zk;
                        if (mask[c2] != 0) continue;
                        mask[c2] = 1; next.Add(c2);
                    }
                }
                front = next;
            }
            front = null;

            // 4 redistance (the paper's pass count unless -surgeo-static-levelset-passes K > 0: deviation D-A3)
            for (long c = 0; c < cells; c++) phi0[c] = (st[c] & 2) == 0 ? 1f : -1f;
            RedistPooled(rcs, phi0, nx, ny, nz, passes, dist);
            LsPeak();
            const float far = 1e9f;
            for (long c = 0; c < cells; c++) dist[c] = mask[c] != 0 ? dist[c] * s : ((st[c] & 2) == 0 ? far : -far);      // voxels to local units, positive inside
            // A thin organ's inside is its own slab: the flood fill also marks the pockets between its folds as foreground (a closed sheet enclosing air), and a cell farther
            // than half the slab's thickness + 1 voxel from the drawn surface is not inside. Those cells are made outside here (a taper: dist' = 2 thr - dist, so the field stays continuous), before the depth grid and the static solid take
            // the field (a pocket there read the tools as inside the organ and would push world particles out of empty space). The splat bake is unchanged: its band is within
            // 0.5 h of the surface.
            pockets = 0; pocketVox = 0f;
            if (thickened)
            {
                float halfThick = Inward ? (thickK + 1) * 0.5f : thickK + 0.5f;
                pocketVox = halfThick + 1f;
                float thr = pocketVox * s;
                for (long c = 0; c < cells; c++)
                    if (dist[c] > thr) { dist[c] = dist[c] > 1e8f ? -far : 2f * thr - dist[c]; pockets++; }      // a taper, not a step: continuous at thr, zero at 2 thr, so no fake surface and sane gradients
            }
            if (cacheKey != null)
                SaveField(cacheKey, new[] { (int)surf, (int)fg, (int)addedBack, (int)pockets,
                          thickened ? thickK : 0, BitConverter.SingleToInt32Bits(pocketVox), edgeCount, freeCount },
                          dist, (int)cells, phi0);
        fieldReady:
            if (edgeCount >= 0)
                Debug.Log("[Surgeo] static-lining-edge (-surgeo-static-lining-edge-mm " + (s_LiningEdgeM * 1e3f).ToString("0.#") + "): '" + name + "': " + freeCount + " free edges; " + edgeCount + " of " + nt +
                              " triangles within " + (s_LiningEdgeM * 1e3f).ToString("0.#") + " mm of one thickened 2 voxels, not " + thickK + ".");
            if (s_Region && Extra && inWorld == null)
            {
                // -surgeo-static-levelset-region: the total cap on the band's voxel count (at least the kept count below) BEFORE the depth grid and the solid field
                // take the organ, so one the cap refuses leaves nothing behind and stays a plain mesh (the estimate before the voxel work runs about 1.7x low).
                // Not for an organ the world crops (inWorld set, AddClipped): most of its band lies in the world's part and is dropped later (FJ1853: 9585
                // band voxels, 0 kept), so it would be refused though it fits; it keeps today's later test after the band.
                long band = 0;
                for (long c = 0; c < cells; c++) { float bd = dist[c] / hL; if (bd >= 0f && bd < 0.5f) band++; }
                if (s_Total + band > s_Budget) { s_LsOverCap++; Debug.LogWarning("[Surgeo] static-levelset: '" + name + "' would pass the total cap after the voxel work (" + band + " band voxels, " + s_Total + " in use of " + s_Budget + "): it stays a plain mesh."); return true; }
            }
            StaticDepthKeep(O, s, nx, ny, nz, dist, scale);      // -surgeo-selfcheck: a coarse copy of the distance (StaticSplatRenderer.Depth.cs)
            float Sd(int i, int j, int k) => dist[Mathf.Clamp(i, 0, nx - 1) + nx * Mathf.Clamp(j, 0, ny - 1) + nxy * Mathf.Clamp(k, 0, nz - 1)];
            if (s_SolidOn && !Inward)
            {
                if (!s_LsRegionKnown) { if (!s_SolidWarned) { s_SolidWarned = true; Debug.LogWarning("[Surgeo] static-solid: no operative region (no data tissues at attach): no combined field."); } }
                else
                {
                    if (StaticSolid.Packed == null) StaticSolid.Ensure(SolidRegion());
                    // a radius-clipped organ (the world takes the part within clipR of the main tissue): the solid is only the remainder's own shape
                    bool cropped = DissectWorld.AddClipped(name, out float solidClipR);
                    StaticSolid.AddOrgan(name, dist, nx, ny, nz, O, s, transform, cropped ? (Func<Vector3, bool>)(pw => DissectWorld.AddInside(pw, solidClipR)) : null);
                }
            }

            // 5 to 8: the kept voxels (0 <= d < 0.5 spacings), their normals and pushed places
            // the voxel -> kept index map lives in the phi array's memory (the redistance is done with it)
            Span<int> keptIdx = MemoryMarshal.Cast<float, int>(new Span<float>(phi0, 0, (int)cells));
            keptIdx.Fill(-1);
            var kCentre = new List<Vector3>(); var kPos = new List<Vector3>(); var kN = new List<Vector3>(); var kD = new List<float>();
            float rad = 0.5f * hL;
            for (int k = 0; k < nz; k++) for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++)
            {
                float d = dist[i + nx * j + nxy * k] / hL;
                if (d < 0f || d >= 0.5f) continue;
                var g = new Vector3(Sd(i + 1, j, k) - Sd(i - 1, j, k), Sd(i, j + 1, k) - Sd(i, j - 1, k), Sd(i, j, k + 1) - Sd(i, j, k - 1));
                if (Mathf.Abs(g.x) > 1e8f || Mathf.Abs(g.y) > 1e8f || Mathf.Abs(g.z) > 1e8f) continue;
                if (SplatSurface.NormalSmoothR > 0) g = SplatSurface.SmoothGrad(dist, nx, ny, nz, i, j, k, g, s, false);      // -surgeo-levelset-normal-smooth (SplatSurface.cs)
                float gl = g.magnitude;
                if (gl < 1e-9f) continue;
                Vector3 n = -g / gl;
                Vector3 centre = O + new Vector3(i + 0.5f, j + 0.5f, k + 0.5f) * s;
                keptIdx[i + nx * j + nxy * k] = kCentre.Count;
                kCentre.Add(centre); kN.Add(n); kPos.Add(centre + 0.85f * d * rad * n); kD.Add(d);
            }
            SplatSurface.LogStatic(name);      // -surgeo-levelset-normal-smooth: a line; nothing when off
            int nk = kCentre.Count;
            if (nk == 0)
            {
                Debug.LogWarning("[Surgeo] static-levelset: '" + name + "' kept no splats (no voxel in the band 0 <= d < 0.5; " + fg + " foreground of " + surf + " surface voxels" + (leaked ? ", flood leaked" : "") + "): old skin.");
                return false;
            }
            if (s_Total + nk > s_Budget) { Debug.LogWarning("[Surgeo] static-levelset: '" + name + "' kept no splats (" + nk + " would pass the total cap " + s_Budget + "): old skin."); return false; }

            // each kept voxel to its nearest triangle: every triangle looks at the kept voxels within reach of its box
            var bestD2 = new float[nk]; var bestT = new int[nk]; var bestU = new float[nk]; var bestV = new float[nk];
            for (int q = 0; q < nk; q++) { bestD2[q] = float.MaxValue; bestT[q] = -1; }
            float reach = 0.55f * hL + 2f * s;
            for (int t = 0; t < nt; t++)
            {
                Vector3 A = v[tris[3 * t]], B = v[tris[3 * t + 1]], C = v[tris[3 * t + 2]];
                Vector3 lo = (Vector3.Min(A, Vector3.Min(B, C)) - O) / s - Vector3.one * (reach / s), hi = (Vector3.Max(A, Vector3.Max(B, C)) - O) / s + Vector3.one * (reach / s);
                int i0 = Mathf.Max(0, Mathf.FloorToInt(lo.x)), i1 = Mathf.Min(nx - 1, Mathf.FloorToInt(hi.x));
                int j0 = Mathf.Max(0, Mathf.FloorToInt(lo.y)), j1 = Mathf.Min(ny - 1, Mathf.FloorToInt(hi.y));
                int k0 = Mathf.Max(0, Mathf.FloorToInt(lo.z)), k1 = Mathf.Min(nz - 1, Mathf.FloorToInt(hi.z));
                for (int k = k0; k <= k1; k++) for (int j = j0; j <= j1; j++) for (int i = i0; i <= i1; i++)
                {
                    int q = keptIdx[i + nx * j + nxy * k];
                    if (q < 0) continue;
                    Vector3 cp = Closest(kCentre[q], A, B, C, out float wa, out float wb, out float wc);
                    float d2 = (kCentre[q] - cp).sqrMagnitude;
                    if (d2 < bestD2[q]) { bestD2[q] = d2; bestT[q] = t; bestU[q] = wb; bestV[q] = wc; }
                }
            }
            LsPeak();
            if (cells > 10_000_000L) GC.Collect();
            int unbound = 0, agree = 0, counted = 0, skippedWorld = 0, newAgree = 0; float maxFace = 0f;
            for (int q = 0; q < nk; q++)
            {
                int t = bestT[q];
                if (t < 0) { unbound++; continue; }
                if (bandClip != 0f ? DissectWorld.AddInside(transform.TransformPoint(kCentre[q]), bandClip) : (inWorld != null && inWorld[t])) { skippedWorld++; continue; }      // the world draws this part (-surgeo-world-add radius clip; a band crop: by the voxel's place)
                Vector3 baseP = v[tris[3 * t]] * (1f - bestU[q] - bestV[q]) + v[tris[3 * t + 1]] * bestU[q] + v[tris[3 * t + 2]] * bestV[q];
                Vector3 tn = Vector3.Cross(v[tris[3 * t + 1]] - v[tris[3 * t]], v[tris[3 * t + 2]] - v[tris[3 * t]]);
                Vector3 nUse = kN[q], pUse = kPos[q];
                if (tn.sqrMagnitude > 1e-20f)
                {
                    if (Inward && s_LiningM > 0f) tn = UnitOf(tn);      // -surgeo-static-lining-mm: by its length (Normalize zeroes the lining's small triangles)
                    else tn.Normalize();
                    counted++; if (Mathf.Abs(Vector3.Dot(kN[q], tn)) > 0.866f) agree++;
                    if (thickened && s_Thin2)
                    {
                        // D-C3: the nearest triangle's normal, turned to this splat's face of the slab
                        Vector3 cp = Closest(kCentre[q], v[tris[3 * t]], v[tris[3 * t + 1]], v[tris[3 * t + 2]], out _, out _, out _);
                        if (Inward)
                        {
                            // the lining: the back lies away from the cavity; the face toward the cavity keeps the mesh surface and faces the cavity
                            Vector3 bk = away[t].sqrMagnitude > 0.5f ? away[t] : tn;
                            float tdepth = Vector3.Dot(kCentre[q] - cp, bk);
                            nUse = tdepth < 0.5f * thickK * s ? -bk : bk;
                        }
                        else nUse = Vector3.Dot(kCentre[q] - cp, tn) >= 0f ? tn : -tn;      // a sheet: the face on the splat's side of the mesh
                        pUse = kCentre[q] + 0.85f * kD[q] * rad * nUse;
                        newAgree++;
                    }
                    if (thickened)
                    {
                        Vector3 cq = Closest(pUse, v[tris[3 * t]], v[tris[3 * t + 1]], v[tris[3 * t + 2]], out _, out _, out _);
                        maxFace = Mathf.Max(maxFace, (pUse - cq).magnitude);
                    }
                }
                bySub[triSub[t]].Add(new StaticSplat { Tri = t, U = bestU[q], V = bestV[q], Sub = triSub[t], Off = pUse - baseP, N = nUse, Rest = pUse });
                kept++;
            }
            // -surgeo-static-fill 1 (default off): FILL1 phase 2 (FILL1_codex_brief.md), the paper's filled volume for the organs outside the world
            // (DissectWorld's -surgeo-dissect-world-fill does it for the world's). The organ's inside is grown from its surface voxels (26
            // neighbours, through voxels with d > 0) for at most L layers (a thickened sheet: its half thickness + 1; else FillDepth); every voxel
            // reached keeps the surface splat it grew from, and on a grid of 2 voxels those deeper than the band become interior splats: bound to that
            // splat's triangle point (they follow the mesh like it), Pad = 1, turned to the eye by SkinStatic. Hidden behind the skin unless there
            // is a gap: then the inside shows tissue, not an empty shell.
            int filled = 0;
            // -surgeo-static-lining-mm: the lining's slab is filled too (with its own switch; the organs' fill stays -surgeo-static-fill's)
            if ((Inward ? s_LiningM > 0f && thickened : s_Fill) && kept > 0)
            {
                int L = thickened ? thickK + 1 : Mathf.Max(1, Mathf.CeilToInt(FillDepth / scale / s));
                var src = keptIdx;      // surface voxels hold their kept index; the grown inside takes its source's
                var frontF = new List<int>(nk);
                for (int q = 0; q < nk; q++)
                {
                    Vector3 g = (kCentre[q] - O) / s;
                    int c = Mathf.FloorToInt(g.x) + nx * Mathf.FloorToInt(g.y) + nxy * Mathf.FloorToInt(g.z);
                    if (c >= 0 && c < cells && bestT[q] >= 0) frontF.Add(c);
                }
                var fillList = new List<int>();
                for (int layer = 0; layer < L && frontF.Count > 0; layer++)
                {
                    var nextF = new List<int>(frontF.Count);
                    foreach (int c in frontF)
                    {
                        int ck = c / nxy, cj = (c - ck * nxy) / nx, ci = c - ck * nxy - cj * nx;
                        int q = src[c];
                        for (int dz = -1; dz <= 1; dz++) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                        {
                            int xi = ci + dx, yj = cj + dy, zk = ck + dz;
                            if (xi < 0 || yj < 0 || zk < 0 || xi >= nx || yj >= ny || zk >= nz) continue;
                            int c2 = xi + nx * yj + nxy * zk;
                            if (src[c2] >= 0 || dist[c2] <= 0f) continue;
                            src[c2] = q; nextF.Add(c2);
                            if ((xi & 1) == 0 && (yj & 1) == 0 && (zk & 1) == 0 && dist[c2] / hL >= 0.5f) fillList.Add(c2);
                        }
                    }
                    frontF = nextF;
                }
                if (s_Total + kept + fillList.Count > s_Budget) Debug.LogWarning("[Surgeo] static-levelset: '" + name + "' fill left out (" + fillList.Count + " interior splats would pass the total cap " + s_Budget + ").");
                else
                    foreach (int c in fillList)
                    {
                        int q = src[c], t = bestT[q];
                        if (t < 0 || (inWorld != null && inWorld[t])) continue;
                        int ck = c / nxy, cj = (c - ck * nxy) / nx, ci = c - ck * nxy - cj * nx;
                        Vector3 centre = O + new Vector3(ci + 0.5f, cj + 0.5f, ck + 0.5f) * s;
                        if (bandClip != 0f && DissectWorld.AddInside(transform.TransformPoint(centre), bandClip)) continue;      // a band crop: no remainder fill inside the world piece
                        Vector3 baseP = v[tris[3 * t]] * (1f - bestU[q] - bestV[q]) + v[tris[3 * t + 1]] * bestU[q] + v[tris[3 * t + 2]] * bestV[q];
                        bySub[triSub[t]].Add(new StaticSplat { Tri = t, U = bestU[q], V = bestV[q], Sub = triSub[t], Off = centre - baseP, Pad = 1f, N = kN[q], Rest = centre });
                        filled++;
                    }
                kept += filled;
                _fillCount = filled;
            }
            if (bandClip != 0f) DissectWorld.BandStaticLog(name, skippedWorld, kept, filled);
            if (kept == 0 && skippedWorld > 0)
            {
                // the world piece covers all of it (a radius-clipped organ inside the clip): the world draws this organ, nothing is left to bake
                Debug.Log("[Surgeo] static-levelset: '" + name + "': the static remainder is empty (" + skippedWorld + " candidates all inside the world piece); the world draws it.");
                return true;
            }
            if (kept == 0) { Debug.LogWarning("[Surgeo] static-levelset: '" + name + "' kept no splats (" + nk + " candidates, none within reach of a triangle): old skin."); return false; }
            _halfLocal = 0.35f * rad * 8f / nEff;      // = 1.4 s (quad_splat_ms.glsl:208-212, :264)
            // -surgeo-static-quad-scale K (default 1, the paper's size): DEVIATION D-Q1 from quad_splat_ms.glsl:208-212. The quads are squares
            // 2.8 s across on a one-voxel band; at a silhouette or a sheet's rim their corners stick out as saw teeth up to about 2 s long
            // (final2_adrenal, the transverse mesocolon's rim and the jejunum's outline at 20-30 mm from the lens). K < 1 shrinks them;
            // K >= 0.55 keeps 1.5 s across, still past the s * sqrt 2 a diagonal gap in the band needs.
            _halfLocal *= Mathf.Clamp(Arg("-surgeo-static-quad-scale", 1f), 0.55f, 1f);
            _levelSet = true;
            int ms = (int)watch.ElapsedMilliseconds;
            s_LsOrgans++; s_LsSplats += kept; s_LsMs += ms;
            Debug.Log("[Surgeo] static-levelset: '" + name + "': " + kept + " splats" + (filled > 0 ? " (" + filled + " of them interior fill)" : "") + " (" + (kept * 64L / 1048576f).ToString("0.0") + " MB) in " + ms + " ms; N " + N + (raised ? " (voxel raised to N_eff " + nEff.ToString("0.00") + ", grid cap)" : "") +
                      ", voxel " + (s * scale * 1e3f).ToString("0.###") + " mm, grid " + nx + " x " + ny + " x " + nz + ", passes " + (passes > 0 ? passes + " (capped, deviation D-A3)" : "paper's " + Mathf.Max(nx, Mathf.Max(ny, nz))) +
                      ", " + surf + " surface of " + fg + " foreground voxels" + (leaked ? " (flood leaked: open mesh, a shell)" : "") + (near ? ", in the operative region" : "") + (Extra ? (s_Region ? ", added by the region" : ", added by 'every'") : "") + (unbound > 0 ? ", " + unbound + " unbound" : "") +
                      (thickened ? ", pockets: " + pockets + " interior cells deeper than " + pocketVox.ToString("0.0") + " voxels reclassified as outside" : "") + (thickened ? ", thin: " + (Inward ? "the lining thickened " + thickK + " voxels AWAY from the cavity only" + (s_LiningM > 0f ? " (-surgeo-static-lining-mm " + (s_LiningM * 1e3f).ToString("0.#") + ", half-voxel steps)" : "") : "thickened " + thickK + " voxel on each side of the mesh") + " (D-C2, +" + addedBack + " voxels), drawn faces at most " + (maxFace * scale * 1e3f).ToString("0.00") + " mm (" + (maxFace / s).ToString("0.0") + " voxels) from the mesh" : "") +
                      (newAgree > 0 ? ", thin 2 (D-C3): normals from the triangles (100 % by construction); the central difference agreed in " : ", normals within 30 degrees of the nearest triangle's: ") +
                      (counted > 0 ? (100f * agree / counted).ToString("0.0") : "n/a") + " %.");
            return true;
        }

        private bool _levelSet;
        static bool s_SolidWarned;

        /// <summary>
        /// For a shell round a cavity (the lining): the unit normal of every triangle on its "away from the cavity" side, from a consistent orientation. The mesh is
        /// welded by position, the winding made consistent across shared edges (a breadth first walk over the edge graph, flipping a neighbour that disagrees), and
        /// ONE global sign chosen per connected component by an area weighted majority of the radial test sign(n . (centroid - cav)), so a gutter or a ridge where one
        /// triangle's radial test would be noise follows its neighbours. Logs per component (over 100 triangles): triangles, vote margin, triangles whose winding was
        /// inconsistent. Degenerate triangles get a zero vector.
        /// </summary>
        private Vector3[] OrientAway(Vector3[] v, int[] tris, Vector3 cav)
        {
            int nt = tris.Length / 3;
            var weld = new Dictionary<Vector3, int>(v.Length); var wid = new int[v.Length];
            for (int i = 0; i < v.Length; i++) { if (!weld.TryGetValue(v[i], out int w)) { w = weld.Count; weld[v[i]] = w; } wid[i] = w; }
            var keys = new long[3 * nt]; var slot = new int[3 * nt];
            for (int t = 0; t < nt; t++)
                for (int e = 0; e < 3; e++)
                {
                    int a = wid[tris[3 * t + e]], b = wid[tris[3 * t + (e + 1) % 3]];
                    keys[3 * t + e] = ((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b); slot[3 * t + e] = 3 * t + e;
                }
            Array.Sort(keys, slot);
            var adj = new int[3 * nt]; for (int i = 0; i < adj.Length; i++) adj[i] = -1;
            for (int i = 0; i + 1 < keys.Length; i++)
            {
                if (keys[i] != keys[i + 1]) continue;
                if (i + 2 < keys.Length && keys[i + 2] == keys[i]) { while (i + 1 < keys.Length && keys[i + 1] == keys[i]) i++; continue; }      // a non-manifold edge: not walked
                adj[slot[i]] = slot[i + 1]; adj[slot[i + 1]] = slot[i]; i++;
            }
            var nrm = new Vector3[nt]; var area = new float[nt];
            for (int t = 0; t < nt; t++)
            {
                Vector3 c = Vector3.Cross(v[tris[3 * t + 1]] - v[tris[3 * t]], v[tris[3 * t + 2]] - v[tris[3 * t]]);
                area[t] = 0.5f * c.magnitude;
                // -surgeo-static-lining-mm: by the length itself; c.normalized is zero below 1e-5, i.e. for 99 % of the lining's triangles (see s_LiningM)
                // and a sliver (smallest angle under about 0.006 degrees: |c| < 1e-4 of its longest edge squared) has no direction: its cross product is rounding noise and
                // would mark a column T deep any way, maybe into the cavity (review of 730c5303; the adrenal's lining has none under 0.6 degrees)
                float lmax2 = Mathf.Max((v[tris[3 * t + 1]] - v[tris[3 * t]]).sqrMagnitude, Mathf.Max((v[tris[3 * t + 2]] - v[tris[3 * t]]).sqrMagnitude, (v[tris[3 * t + 2]] - v[tris[3 * t + 1]]).sqrMagnitude));
                nrm[t] = s_LiningM > 0f ? (c.sqrMagnitude > 1e-8f * lmax2 * lmax2 ? UnitOf(c) : Vector3.zero) : c.sqrMagnitude > 1e-24f ? c.normalized : Vector3.zero;
            }
            var comp = new int[nt]; for (int i = 0; i < nt; i++) comp[i] = -1;
            var flip = new bool[nt]; var away = new Vector3[nt];
            var queue = new Queue<int>(); var members = new List<int>();
            int comps = 0, big = 0; long flippedAll = 0;
            for (int seed = 0; seed < nt; seed++)
            {
                if (comp[seed] >= 0) continue;
                members.Clear(); comp[seed] = comps; queue.Enqueue(seed);
                while (queue.Count > 0)
                {
                    int t = queue.Dequeue(); members.Add(t);
                    for (int e = 0; e < 3; e++)
                    {
                        int s1 = 3 * t + e, s2 = adj[s1];
                        if (s2 < 0) continue;
                        int n = s2 / 3;
                        if (comp[n] >= 0) continue;
                        bool sameDir = wid[tris[s1]] == wid[tris[s2]];      // the shared edge runs the same way in both windings: one of them must flip
                        flip[n] = sameDir ? !flip[t] : flip[t];
                        comp[n] = comps; queue.Enqueue(n);
                    }
                }
                double vote = 0, total = 0; int flips = 0;
                foreach (int t in members)
                {
                    if (flip[t]) flips++;
                    if (nrm[t] == Vector3.zero) continue;
                    Vector3 no = flip[t] ? -nrm[t] : nrm[t];
                    Vector3 cen = (v[tris[3 * t]] + v[tris[3 * t + 1]] + v[tris[3 * t + 2]]) / 3f;
                    float r = Vector3.Dot(no, cen - cav);
                    vote += area[t] * (r >= 0f ? 1.0 : -1.0); total += area[t];
                }
                float g = vote >= 0 ? 1f : -1f;
                foreach (int t in members) away[t] = nrm[t] == Vector3.zero ? Vector3.zero : g * (flip[t] ? -nrm[t] : nrm[t]);
                int inconsistent = Math.Min(flips, members.Count - flips);
                flippedAll += inconsistent;
                if (members.Count > 100)
                {
                    big++;
                    Debug.Log("[Surgeo] static-levelset: '" + name + "' lining orientation, component " + comps + ": " + members.Count + " triangles, vote margin " + (total > 0 ? (100.0 * Math.Abs(vote) / total).ToString("0.0") : "n/a") +
                              " % of the area, " + inconsistent + " triangles wound against their neighbours (the walk flipped them), global sign " + (g > 0 ? "as wound" : "reversed") + ".");
                }
                comps++;
            }
            Debug.Log("[Surgeo] static-levelset: '" + name + "' lining orientation: " + comps + " connected components (" + big + " over 100 triangles), " + flippedAll + " triangles wound against their neighbours in all.");
            return away;
        }

        // PaperRedistanceDist (DissectWorld.LevelSet.cs) with the caller's arrays: the same ping-pong of the PaperRedistance kernel,
        // phi in (+1 inside, -1 outside), the distance in voxels out; nothing is allocated on the managed side.
        private static void RedistPooled(ComputeShader cs, float[] phi, int nx, int ny, int nz, int iterations, float[] distOut)
        {
            int count = nx * ny * nz;
            int gx = (nx + 7) / 8, gy = (ny + 7) / 8, gz = (nz + 7) / 8;
            int iter = iterations > 0 ? iterations : Mathf.Max(nx, Mathf.Max(ny, nz));
            int kIt = cs.FindKernel("PaperRedistance");
            PoolBuf(ref s_RdA, count); PoolBuf(ref s_RdB, count);
            ComputeBuffer a = s_RdA, b = s_RdB;
            {
                a.SetData(phi, 0, 0, count);
                cs.SetInts("_RdDims", nx, ny, nz, 0);
                for (int i = 0; i < iter; i++)
                {
                    cs.SetBuffer(kIt, "_RdIn", a); cs.SetBuffer(kIt, "_RdOut", b);
                    cs.Dispatch(kIt, gx, gy, gz);
                    var t = a; a = b; b = t;
                }
                a.GetData(distOut, 0, 0, count);
            }
        }

        // Triangle-box overlap by the separating axis test (Akenine-Moller): the box has half size h about c; the triangle's points a, b, c.
        internal static bool TriBox(Vector3 a0, Vector3 b0, Vector3 c0, Vector3 ctr, float h)
        {
            Vector3 v0 = a0 - ctr, v1 = b0 - ctr, v2 = c0 - ctr;
            Vector3 e0 = v1 - v0, e1 = v2 - v1, e2 = v0 - v2;
            // the 9 axes e_i x box axis
            if (AxisTest(v0, v1, v2, new Vector3(0, -e0.z, e0.y), h)) return false;
            if (AxisTest(v0, v1, v2, new Vector3(e0.z, 0, -e0.x), h)) return false;
            if (AxisTest(v0, v1, v2, new Vector3(-e0.y, e0.x, 0), h)) return false;
            if (AxisTest(v0, v1, v2, new Vector3(0, -e1.z, e1.y), h)) return false;
            if (AxisTest(v0, v1, v2, new Vector3(e1.z, 0, -e1.x), h)) return false;
            if (AxisTest(v0, v1, v2, new Vector3(-e1.y, e1.x, 0), h)) return false;
            if (AxisTest(v0, v1, v2, new Vector3(0, -e2.z, e2.y), h)) return false;
            if (AxisTest(v0, v1, v2, new Vector3(e2.z, 0, -e2.x), h)) return false;
            if (AxisTest(v0, v1, v2, new Vector3(-e2.y, e2.x, 0), h)) return false;
            // the box's own axes
            if (Mathf.Min(v0.x, Mathf.Min(v1.x, v2.x)) > h || Mathf.Max(v0.x, Mathf.Max(v1.x, v2.x)) < -h) return false;
            if (Mathf.Min(v0.y, Mathf.Min(v1.y, v2.y)) > h || Mathf.Max(v0.y, Mathf.Max(v1.y, v2.y)) < -h) return false;
            if (Mathf.Min(v0.z, Mathf.Min(v1.z, v2.z)) > h || Mathf.Max(v0.z, Mathf.Max(v1.z, v2.z)) < -h) return false;
            // the triangle's plane
            Vector3 nrm = Vector3.Cross(e0, e1);
            float dd = Vector3.Dot(nrm, v0);
            float rr = h * (Mathf.Abs(nrm.x) + Mathf.Abs(nrm.y) + Mathf.Abs(nrm.z));
            return Mathf.Abs(dd) <= rr;
        }

        /// <summary>True when the axis separates the triangle from the box (the axis is not tested when it is degenerate).</summary>
        private static bool AxisTest(Vector3 v0, Vector3 v1, Vector3 v2, Vector3 ax, float h)
        {
            if (ax.sqrMagnitude < 1e-20f) return false;
            float p0 = Vector3.Dot(ax, v0), p1 = Vector3.Dot(ax, v1), p2 = Vector3.Dot(ax, v2);
            float mn = Mathf.Min(p0, Mathf.Min(p1, p2)), mx = Mathf.Max(p0, Mathf.Max(p1, p2));
            float r = h * (Mathf.Abs(ax.x) + Mathf.Abs(ax.y) + Mathf.Abs(ax.z));
            return mn > r || mx < -r;
        }
    }
}

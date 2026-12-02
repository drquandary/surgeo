using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Surgeo.Runtime
{
    public sealed partial class DissectWorld : MonoBehaviour
    {
        // ---- -surgeo-world-drop-duplicates 1 (default off): an atlas part that is the same mesh as an earlier part is left out everywhere.
        // The atlas can hold one mesh under two entries (run clipcheck_ls had the portal vein twice: both in the particle world, both baked, the
        // gall bladder's glue split between them). The same mesh: the same vertex count, world bounds within 0.1 mm, and every world vertex
        // within 0.1 mm of the other's vertex of the same index. Not a hash of the vertices rounded to 0.1 mm: that pair's two OBJ files have
        // the same faces and vertex order but positions up to 0.010 mm apart (898 of 1793 equal), and 41 of the vertices round to another
        // 0.1 mm cell, so such a hash never matched. Geometry only: no ids and no names in the rule. Earlier: a part of OrganGive.Organs
        // before one of its Wall before a plain tissue mesh (StaticSplatRenderer.IsPlainTissueMesh), then by name (ordinal), so the pick does
        // not depend on the scene's object order. Never a lining. At the scene's load (after Awake, before any Start) the dropped part leaves
        // every OrganGive's Organs and Wall and the scope clearance's list (so the world's static organs and auto-add, the static bake and the
        // static-solid field it feeds, and the clearance field never take it), and IsPlainTissueMesh answers no for it (the 'every' census,
        // the auto-add's plain scan, the self-check census). Its GameObject stays active and its renderer enabled, so a lookup by name
        // (LapSurgeonBase.NamedCentre: active renderers, their bounds) still finds it: the splenectomy names "Celiac trunk", a twin of the
        // celiac artery. It is not drawn: forceRenderingOff, out of ray tracing, no shadows (rt-clean's recipe, DissectWorld.RtCleanOriginal);
        // its colliders are off. Read at run time: no scene rebuild.
        // Deviation: the paper has no atlas (each of its organs is given once); this is scene upkeep, not the paper's method.
        static readonly bool s_DropDuplicates = Arg("-surgeo-world-drop-duplicates", 0f) > 0.5f;
        const float DuplicateTol = 1e-4f;      // 0.1 mm, for the bounds and for each vertex
        static readonly HashSet<Renderer> s_DroppedRenderers = new HashSet<Renderer>();
        static readonly HashSet<int> s_DupScenes = new HashSet<int>();      // scene handles already scanned: one run, one summary line per scene

        /// <summary>A renderer of a part -surgeo-world-drop-duplicates left out (empty, so always false, when the switch is off).</summary>
        internal static bool DroppedDuplicate(Renderer r) => s_DroppedRenderers.Count > 0 && r != null && s_DroppedRenderers.Contains(r);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void DropDuplicatesInstall()
        {
            if (!s_DropDuplicates) return;
            // the scenes loaded now are done here; a sceneLoaded for one of them (whatever Unity's order) is skipped by its handle
            SceneManager.sceneLoaded += (s, m) => { if (s_DupScenes.Add(s.handle)) DropDuplicates(); };
            for (int i = 0; i < SceneManager.sceneCount; i++) s_DupScenes.Add(SceneManager.GetSceneAt(i).handle);
            DropDuplicates();
        }

        static void DropDuplicates()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            s_DroppedRenderers.RemoveWhere(r => r == null);      // an earlier scene's
            OrganGive[] gives = FindObjectsByType<OrganGive>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            var rank = new Dictionary<MeshFilter, int>();
            var linings = new HashSet<MeshFilter>();
            foreach (OrganGive g in gives)
            {
                if (g.Lining != null) linings.Add(g.Lining);
                foreach (MeshFilter f in g.Organs) if (f != null && !rank.ContainsKey(f)) rank[f] = 0;
                foreach (MeshFilter f in g.Wall) if (f != null && !rank.ContainsKey(f)) rank[f] = 1;
            }
            foreach (MeshRenderer r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            {
                if (!StaticSplatRenderer.IsPlainTissueMesh(r, false, false)) continue;
                MeshFilter f = r.GetComponent<MeshFilter>();
                if (f != null && !rank.ContainsKey(f)) rank[f] = 2;
            }
            // by vertex count first: only the parts that share a count are read
            var byCount = new Dictionary<int, List<MeshFilter>>();
            int parts = 0, read = 0;
            foreach (var kv in rank)
            {
                MeshFilter f = kv.Key; Mesh m = f.sharedMesh;
                if (linings.Contains(f) || m == null || !f.gameObject.activeInHierarchy) continue;
                MeshRenderer mr = f.GetComponent<MeshRenderer>();
                if (mr != null && mr.isPartOfStaticBatch) continue;      // its mesh is the batch's, not its own
                parts++;
                if (!byCount.TryGetValue(m.vertexCount, out List<MeshFilter> l)) byCount[m.vertexCount] = l = new List<MeshFilter>();
                l.Add(f);
            }
            var dropped = new HashSet<MeshFilter>();
            foreach (List<MeshFilter> l in byCount.Values)
            {
                if (l.Count < 2) continue;
                l.Sort((a, b) => { int c = rank[a].CompareTo(rank[b]); return c != 0 ? c : string.CompareOrdinal(a.name, b.name); });
                var lo = new Vector3[l.Count]; var hi = new Vector3[l.Count]; var wv = new Vector3[l.Count][];
                for (int i = 0; i < l.Count; i++) { wv[i] = WorldVertices(l[i], out lo[i], out hi[i]); if (wv[i] != null) read++; }
                for (int j = 1; j < l.Count; j++)
                {
                    if (wv[j] == null) continue;
                    for (int i = 0; i < j; i++)
                    {
                        if (wv[i] == null || dropped.Contains(l[i]) || !DupNear(lo[i], lo[j]) || !DupNear(hi[i], hi[j])) continue;
                        float worst = 0f; bool same = wv[i].Length == wv[j].Length;
                        for (int k = 0; same && k < wv[j].Length; k++)
                        {
                            Vector3 dv = DupAbs(wv[i][k] - wv[j][k]);
                            worst = Mathf.Max(worst, Mathf.Max(dv.x, Mathf.Max(dv.y, dv.z)));
                            same = worst <= DuplicateTol;
                        }
                        if (!same) continue;
                        dropped.Add(l[j]);
                        Vector3 d = Vector3.Max(DupAbs(lo[i] - lo[j]), DupAbs(hi[i] - hi[j]));
                        Debug.Log("[Surgeo] world drop-duplicates: '" + l[j].name + "' left out (not in the world, the static bake, the static-solid field or drawn; still found by name): the same mesh as '" + l[i].name + "' (" + wv[j].Length + " vertices, bounds within " + (Mathf.Max(d.x, Mathf.Max(d.y, d.z)) * 1e3f).ToString("0.000") + " mm, each vertex within " + (worst * 1e3f).ToString("0.000") + " mm of its own).");
                        break;
                    }
                }
            }
            if (dropped.Count > 0)
            {
                foreach (OrganGive g in gives) { g.Organs.RemoveAll(dropped.Contains); g.Wall.RemoveAll(dropped.Contains); }
                foreach (ScopeClearance sc in FindObjectsByType<ScopeClearance>(FindObjectsInactive.Include, FindObjectsSortMode.None)) sc.Static.RemoveAll(dropped.Contains);
                foreach (MeshFilter f in dropped)
                {
                    // kept active and enabled (found by name), not drawn: rt-clean's recipe (DissectWorld.RtCleanOriginal)
                    foreach (Renderer r in f.GetComponents<Renderer>())
                    {
                        s_DroppedRenderers.Add(r);
                        r.forceRenderingOff = true;
                        r.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.Off;
                        r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    }
                    foreach (Collider c in f.GetComponents<Collider>()) c.enabled = false;
                }
            }
            Debug.Log("[Surgeo] world drop-duplicates: " + parts + " parts checked, " + read + " read (they share a vertex count), " + dropped.Count + " left out, " + watch.ElapsedMilliseconds + " ms.");
        }

        static Vector3 DupAbs(Vector3 v) => new Vector3(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
        static bool DupNear(Vector3 a, Vector3 b) => Mathf.Abs(a.x - b.x) <= DuplicateTol && Mathf.Abs(a.y - b.y) <= DuplicateTol && Mathf.Abs(a.z - b.z) <= DuplicateTol;

        /// <summary>A part's world vertices and their bounds; null when its mesh cannot be read.</summary>
        static Vector3[] WorldVertices(MeshFilter f, out Vector3 lo, out Vector3 hi)
        {
            lo = Vector3.positiveInfinity; hi = Vector3.negativeInfinity;
            Mesh m = f.sharedMesh;
            if (m == null || !m.isReadable) return null;
            Vector3[] v = m.vertices; Matrix4x4 l2w = f.transform.localToWorldMatrix;
            for (int i = 0; i < v.Length; i++) { v[i] = l2w.MultiplyPoint3x4(v[i]); lo = Vector3.Min(lo, v[i]); hi = Vector3.Max(hi, v[i]); }
            return v.Length > 0 ? v : null;
        }
    }
}

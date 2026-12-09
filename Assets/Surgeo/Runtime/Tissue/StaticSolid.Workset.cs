using UnityEngine;

namespace Surgeo.Runtime
{
    // -surgeo-world-workset 1 (default off; DissectWorld.Workset.cs): with the bowel, the colon, the stomach and the duodenum static, the table
    // tilt and a case's moves carry them by their blends, and the tools' guards and planner see them through this field. Follow() (StaticSolid.cs)
    // looks at one layer a frame in a blind round robin and re-merges at most once in 10 frames, each layer at most once in 20: with tens of
    // layers moving together the field lagged the drawn organs by about a hundred frames or more. Here the round robin skips the layers whose
    // drawn mesh has not changed (an int compare each: the blend's write count, the mesh, the follow field's version), so the next changed
    // layer is taken; one re-merge every FastGap frames, each layer at most every FastLayerGap frames; the re-merge itself is the old one
    // (Remerge: the rest band cells scattered by the drawn mesh's displacement, the combined field rebuilt over the old and new boxes). At most
    // one mesh's vertices are read a frame, as before. Off: Follow() is the old one.
    public static partial class StaticSolid
    {
        const int FastGap = 2, FastLayerGap = 6;
        static bool s_FastAnnounced;

        static void FollowFast()
        {
            if (!s_FastAnnounced)
            {
                s_FastAnnounced = true;
                Debug.Log("[Surgeo] world workset: static-solid follows moved organs: the changed layer next, one re-merge every " + FastGap + " frames, each layer at most every " + FastLayerGap + " frames (" + s_Layers.Count + " layers).");
            }
            if (Time.frameCount - s_LastRemerge < FastGap) return;
            int n = s_Layers.Count;
            for (int q = 0; q < n; q++)
            {
                Layer L = s_Layers[s_Rr++ % n];
                if (L.F == null || L.Rest == null || L.T == null) continue;
                Mesh m = L.F.sharedMesh;
                if (m == null || m.vertexCount != L.Rest.Length) continue;
                int ver = MeshBlend.VersionOf(m);
                Vector3[] fd = StaticSplatRenderer.FollowLocalOf(L.T, out int fver);
                if (m == L.M && ver == L.Ver && fver == L.FVer) continue;
                if (Time.frameCount - L.LastFrame < FastLayerGap) continue;
                L.M = m; L.Ver = ver; L.FVer = fver;
                Vector3[] cur = m.vertices;
                if (fd != null && fd.Length == cur.Length) for (int v = 0; v < cur.Length; v++) cur[v] += fd[v];
                float moved = 0f;
                for (int v = 0; v < cur.Length; v++) { float d = (cur[v] - L.Merged[v]).sqrMagnitude; if (d > moved) moved = d; }
                float scale = Mathf.Max(1e-6f, (L.T.lossyScale.x + L.T.lossyScale.y + L.T.lossyScale.z) / 3f);
                moved = Mathf.Sqrt(moved) * scale;
                if (moved < 0.001f) return;      // one mesh read a frame
                L.LastFrame = Time.frameCount; s_LastRemerge = Time.frameCount;
                Remerge(L, cur, moved);
                return;
            }
        }
    }
}

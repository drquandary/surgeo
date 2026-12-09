using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// -surgeo-static-src-upload 1 (default off): a static organ's drawn mesh that a writer changes IN PLACE (the same Mesh object, new vertex
    /// positions: StackedBlend's working mesh, WallDent's dented copy, OrganGive's work copies) is sent to the GPU before its splats are skinned,
    /// and its vertex buffer is taken again (Mesh.GetVertexBuffer: "if you modify the CPU copy of the data, this can cause the GPU vertex buffers
    /// to be re-created; you must call GetVertexBuffer again").
    /// Why (runs N2, N3, 2026-12-09): Unity sends a mesh's changed vertices to the GPU "next time the Mesh is rendered" (Mesh.UploadMeshData).
    /// SkinStatic reads the source mesh's GPU vertex buffer, but the source mesh itself is not drawn (its renderer has forceRenderingOff, the
    /// splats draw it), and the lining (Inward) has no shadows-only copy either, so nothing ever sends its in-place writes: the GPU keeps the
    /// shape the mesh had when BindSource first took its buffer (setting vertexBufferTarget makes the buffer anew from the CPU copy). Without
    /// -surgeo-data-moves-embed the gas ends on another mesh (the blend's To asset), which BindSource binds fresh, so the gassed lining was drawn
    /// (N1). With it, the lining is one StackedBlend mesh and one WallDent copy from the Veress needle on, both written only in place: the GPU
    /// kept the lining as it was before the gas. From the survey pose of N3 (step 4) that shape lies 29 mm (median) in front of the lens over
    /// 95 % of the view, in front of the bowel at 35-40 mm; the gassed shape the CPU has is over 150 mm away (offline ray cast of the scene's
    /// lining assets). The CPU readers (census, jump probe, clearance) saw the right shape, the picture did not.
    /// Also (same runs): -surgeo-shadow-proxies-off 1 turned every static organ's shadows-only copy off ("shadows-proxies-off set 107 to Off" at
    /// the build), so no static organ's source mesh is drawn at all: OrganGive's in-place pushes on them are likely not drawn either. Value 1
    /// sends every static organ's in-place writes; value 2 only the lining's (Inward), the smallest change for the lining alone.
    /// Generic: by the mesh's write count (MeshBlend.VersionOf), the round robin refresh and Inward, no names.
    /// </summary>
    public sealed partial class StaticSplatRenderer
    {
        // 1: every static organ; 2: only the sheet seen from inside (Inward: the wall's lining), the smallest change
        static readonly string s_SrcUploadMode = SurgeoCommandLine.RawValue("-surgeo-static-src-upload");
        static readonly bool s_SrcUpload = s_SrcUploadMode == "1" || s_SrcUploadMode == "2";
        static readonly bool s_SrcUploadAll = s_SrcUploadMode == "1";
        const int UpLogFirst = 3, UpMeasureEvery = 10, UpSummaryFrames = 600;

        static int s_UpCount, s_UpLogAt = -1;
        static float s_UpMostMm;
        static string s_UpMostName;

        Mesh _upMesh;
        int _upVersion = int.MinValue;
        int _upCount;
        Vector3[] _upLast;
        readonly List<Vector3> _upNow = new List<Vector3>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void SrcUploadAnnounce()
        {
            if (s_SrcUpload)
                Debug.Log("[Surgeo] static-src-upload on (-surgeo-static-src-upload " + s_SrcUploadMode + "): " + (s_SrcUploadAll ? "every static organ's" : "the lining's (the sheet seen from inside)") +
                          " drawn mesh written in place is sent to the GPU and its vertex buffer taken again before its splats are skinned (the lining drawn as it was before the gas, runs N2/N3).");
        }

        /// <summary>
        /// Called by Frame when this organ is skinned this frame: when the mesh it draws is another one, or its write count moved, or on the
        /// round robin refresh, the CPU copy is uploaded now and the buffer taken again (BindSource with the cache cleared). False: no buffer.
        /// </summary>
        bool SrcUpload(Mesh m, int version, bool refresh)
        {
            if (m == null || !m.isReadable || (!s_SrcUploadAll && !Inward)) return true;
            bool other = m != _upMesh;
            if (!other && version == _upVersion && !refresh) return true;
            bool written = !other && version != _upVersion;      // written in place since the last upload
            m.UploadMeshData(false);
            _source = null;      // BindSource takes the buffer again
            if (!BindSource()) return false;
            if (written)
            {
                // how far the vertices moved since the last measured upload (the first few in-place writes, then every UpMeasureEvery-th): at
                // least what the splats would have been off by without the upload (the GPU had kept the shape from the bind on)
                _upCount++; s_UpCount++;
                if (_upCount <= UpLogFirst || _upCount % UpMeasureEvery == 0 || _upLast == null)
                {
                    m.GetVertices(_upNow);
                    float most = 0f; int at = -1;
                    if (_upLast != null && _upLast.Length == _upNow.Count)
                        for (int i = 0; i < _upLast.Length; i++) { float d = (_upNow[i] - _upLast[i]).sqrMagnitude; if (d > most) { most = d; at = i; } }
                    float mm = Mathf.Sqrt(most) * MeshBlend.Stretch(transform) * 1e3f;
                    if (mm > s_UpMostMm) { s_UpMostMm = mm; s_UpMostName = name; }
                    if (_upCount <= UpLogFirst)
                        Debug.Log("[Surgeo] static-src-upload: '" + name + "': mesh '" + m.name + "' written in place (write " + version + "), sent to the GPU (" + _upCount + " in all)" +
                                  (at >= 0 ? "; its vertices moved up to " + mm.ToString("0.0") + " mm (vertex " + at + ") since the last measured upload" : "") + ".");
                    if (_upLast == null || _upLast.Length != _upNow.Count) _upLast = new Vector3[_upNow.Count];
                    _upNow.CopyTo(_upLast);
                }
            }
            else if (other)
            {
                // another mesh: its shape now is the baseline of the first measured writes (only while they are logged)
                _upLast = null;
                if (_upCount < UpLogFirst) { m.GetVertices(_upNow); _upLast = _upNow.ToArray(); }
            }
            _upMesh = m;
            _upVersion = version;
            if (s_UpLogAt < 0) s_UpLogAt = Time.frameCount;
            if (Time.frameCount - s_UpLogAt >= UpSummaryFrames && s_UpCount > 0)
            {
                Debug.Log("[Surgeo] static-src-upload: " + s_UpCount + " in-place writes sent to the GPU in the last " + (Time.frameCount - s_UpLogAt) + " frames; the most a mesh had moved between measured uploads: " +
                          s_UpMostMm.ToString("0.0") + " mm ('" + s_UpMostName + "').");
                s_UpCount = 0; s_UpMostMm = 0f; s_UpMostName = null; s_UpLogAt = Time.frameCount;
            }
            return true;
        }
    }
}

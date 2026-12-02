using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    public sealed partial class DissectWorld : MonoBehaviour
    {
        // ---- -surgeo-world-clip-follow-group 1 (PAPER2 spec B3c): the drawn clip follows the clip's own squeezed particle group, the
        // particles ClipPick took (DissectWorld.compute ClipPick / ClipMatch), not the mesh points near its place.
        /// <summary>The slot the last Clip call took (read right after a Clip that returned true).</summary>
        public int LastClipSlot = -1;
        readonly int[] _clipStepAt = new int[ClipMax];
        sealed class ClipRead { public AsyncGPUReadbackRequest Count, Items, Pos; public int[] Ids; public Vector3[] Pts; public bool PosPending; }
        readonly Dictionary<int, ClipRead> _clipReads = new Dictionary<int, ClipRead>();

        /// <summary>
        /// The particles clip `slot` holds, read back once (a few steps after the ClipPick that took them, so the GPU has run it).
        /// False until they are there. The ids index <see cref="TryPositions"/>' array.
        /// </summary>
        public bool ClipGroupTry(int slot, out int[] ids)
        {
            ids = null;
            if (!_built || _gClipCount == null || _gClipItems == null || slot < 0 || slot >= ClipMax || slot >= _clips) return false;
            if (_step < _clipStepAt[slot] + 4) return false;
            if (!_clipReads.TryGetValue(slot, out ClipRead cr))
            {
                cr = new ClipRead
                {
                    Count = AsyncGPUReadback.Request(_gClipCount, 4, slot * 4),
                    Items = AsyncGPUReadback.Request(_gClipItems, ClipCap * 4, slot * ClipCap * 4)
                };
                _clipReads[slot] = cr;
                return false;
            }
            if (cr.Ids == null)
            {
                if (ReadbackWait) { cr.Count.WaitForCompletion(); cr.Items.WaitForCompletion(); }      // -surgeo-world-readback-wait: always the call after the request (DissectWorld.Checksum.cs)
                if (!cr.Count.done || !cr.Items.done) return false;
                if (cr.Count.hasError || cr.Items.hasError) { _clipReads.Remove(slot); return false; }
                int n = Mathf.Min((int)cr.Count.GetData<uint>()[0], ClipCap);
                var items = cr.Items.GetData<int>();
                cr.Ids = new int[n];
                for (int i = 0; i < n; i++) cr.Ids[i] = items[i];
                Debug.Log("[Surgeo] Clip follow: clip slot " + slot + " holds " + n + " particles.");
            }
            ids = cr.Ids;
            return ids.Length > 0;
        }

        /// <summary>
        /// The places of the clip's particles (the same order as <see cref="ClipGroupTry"/>' ids) as of the last step the GPU gathered
        /// them (ClipGather, every step with -surgeo-world-clip-follow-group), read back without stalling: a request is kept going,
        /// and the newest finished one is returned. False until the group and a first reading are there.
        /// </summary>
        public bool ClipPositionsTry(int slot, out Vector3[] pts)
        {
            pts = null;
            if (!ClipGroupTry(slot, out int[] ids) || _gClipPos == null || !_clipReads.TryGetValue(slot, out ClipRead cr)) return false;
            if (ReadbackWait && cr.PosPending) cr.Pos.WaitForCompletion();      // -surgeo-world-readback-wait: the places asked for at the last call, never older
            if (cr.PosPending && cr.Pos.done)
            {
                cr.PosPending = false;
                if (!cr.Pos.hasError)
                {
                    var d = cr.Pos.GetData<Vector3>();
                    if (cr.Pts == null || cr.Pts.Length != ids.Length) cr.Pts = new Vector3[ids.Length];
                    for (int i = 0; i < ids.Length && i < d.Length; i++) cr.Pts[i] = d[i];
                }
            }
            if (!cr.PosPending) { cr.Pos = AsyncGPUReadback.Request(_gClipPos, ids.Length * 12, slot * ClipCap * 12); cr.PosPending = true; }
            pts = cr.Pts;
            return pts != null;
        }

        /// <summary>
        /// -surgeo-world-clip-snap: the tissue's own particles a clip at this place would take (ClipPick's slab rule: within half of the
        /// axis, and reach across it), from the latest position readback (pos, organ as <see cref="TryPositions"/> gives them), their count,
        /// their centroid, and about how many a clip across the whole tube there would take (slab thickness and tube cross-section over the
        /// organ's particle spacing). False when the tissue is not a live organ of the world.
        /// </summary>
        public bool ClipSlabCount(ITissue tissue, Vector3[] pos, int[] organ, Vector3 centre, Vector3 axis, float half, float reach, out int count, out Vector3 centroid, out int expected)
        {
            count = 0; centroid = centre; expected = 1;
            var wt = tissue as WorldTissue;
            int o = LiveOrgan(wt);
            if (!_built || o < 0 || pos == null || organ == null) return false;
            Vector3 ax = axis.normalized; float r2 = reach * reach; Vector3 sum = Vector3.zero;
            for (int a = 0; a < pos.Length && a < organ.Length; a++)
            {
                if (organ[a] != o) continue;
                Vector3 d = pos[a] - centre;
                float u = Vector3.Dot(d, ax);
                if (Mathf.Abs(u) > half) continue;
                if ((d - u * ax).sqrMagnitude > r2) continue;
                count++; sum += pos[a];
            }
            if (count > 0) centroid = sum / count;
            float sp = _organs[o].Fine && _fine != null ? _fine.H : _h;
            float tube = reach / 1.8f;      // the plan's clip reach is 1.8 tube radii
            expected = Mathf.Max(1, Mathf.RoundToInt((2f * half / sp + 1f) * Mathf.PI * tube * tube / (sp * sp)));
            return true;
        }

        /// <summary>Keeps only the tissue's own particles inside a box (world): what a search along the vessel needs to scan, not the whole world.</summary>
        public bool ClipPrefilter(ITissue tissue, Vector3[] pos, int[] organ, Vector3 min, Vector3 max, out Vector3[] fpos, out int[] forg)
        {
            fpos = null; forg = null;
            int o = LiveOrgan(tissue as WorldTissue);
            if (!_built || o < 0 || pos == null || organ == null) return false;
            var p = new List<Vector3>(); var g = new List<int>();
            for (int a = 0; a < pos.Length && a < organ.Length; a++)
            {
                if (organ[a] != o) continue;
                Vector3 q = pos[a];
                if (q.x < min.x || q.y < min.y || q.z < min.z || q.x > max.x || q.y > max.y || q.z > max.z) continue;
                p.Add(q); g.Add(o);
            }
            fpos = p.ToArray(); forg = g.ToArray();
            return true;
        }

        // ---- -surgeo-world-clip-open-pick 1: the clip takes what lies between its open jaws (ClipPick's _ClipOpen), not only its closed slab.
        public static readonly bool ClipOpenOn = Arg("-surgeo-world-clip-open-pick", 0f) > 0.5f;
        /// <summary>Half the jaws' open gap (m; -surgeo-world-clip-open-gap mm, default 10) and half their length (-surgeo-world-clip-open-len mm, default 8).</summary>
        public static readonly float ClipOpenGapHalf = Arg("-surgeo-world-clip-open-gap", 10f) * 0.5e-3f, ClipOpenLenHalf = Arg("-surgeo-world-clip-open-len", 8f) * 0.5e-3f;

        /// <summary>ClipPick's rule with the open jaws (same as ClipSlabCount's, plus the open span along the closing way and the jaws' length): the count it will find.</summary>
        Vector4 _nextClipOpen;
        /// <summary>The next clip request gathers what lies in the open jaws too (half gap along the closing way, half length): set just before Clip, used once.</summary>
        public void ClipOpenNext(float gapHalf, float lenHalf) { _nextClipOpen = new Vector4(gapHalf, lenHalf, 0f, 0f); }

        public int ClipOpenCount(ITissue tissue, Vector3[] pos, int[] organ, Vector3 centre, Vector3 axis, Vector3 squeeze, float half, float reach, float gapHalf, float lenHalf)
        {
            var wt = tissue as WorldTissue;
            int o = LiveOrgan(wt);
            if (!_built || o < 0 || pos == null || organ == null) return 0;
            Vector3 ax = axis.normalized, sq = Vector3.ProjectOnPlane(squeeze, ax).normalized;
            float r2 = reach * reach; int n = 0;
            for (int a = 0; a < pos.Length && a < organ.Length; a++)
            {
                if (organ[a] != o) continue;
                Vector3 d = pos[a] - centre;
                float u = Vector3.Dot(d, ax);
                if (Mathf.Abs(u) > half) continue;
                float w = Vector3.Dot(d, sq);
                Vector3 v = d - u * ax - w * sq;
                bool inBall = v.sqrMagnitude + w * w <= r2;
                bool inOpen = gapHalf > 0f && Mathf.Abs(w) <= gapHalf && v.magnitude <= lenHalf;
                if (inBall || inOpen) n++;
            }
            return n;
        }
    }
}

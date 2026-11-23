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
        sealed class ClipRead { public AsyncGPUReadbackRequest Count, Items; public int[] Ids; }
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
    }
}

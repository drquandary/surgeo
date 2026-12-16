using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    public sealed partial class DissectWorld : MonoBehaviour
    {
        // ---- the held set read back (asked only by -surgeo-lap-grasp-verify 1, LapSurgeonBase.GraspVerify.cs): which particles a
        // grasper's hold slots really hold. GraspOrgan returns true when it queues a hold and Holding() reads the slot flag only;
        // the particles HoldPick took are on the GPU (_Held: per particle the slot holding it, -1 for none). Nothing is read until
        // asked; then one non-stalling request at a time (with -surgeo-world-readback-wait, taken at once).
        AsyncGPUReadbackRequest _heldRead;
        bool _heldReading;
        int _heldReadStep = -1, _heldCopyStep = -1;
        int[] _heldCopy;

        void CollectHeldRead()
        {
            if (!_heldReading) return;
            if (ReadbackWait) _heldRead.WaitForCompletion();
            if (!_heldRead.done) return;
            _heldReading = false;
            if (_heldRead.hasError) return;
            var d = _heldRead.GetData<int>();
            if (_heldCopy == null || _heldCopy.Length != d.Length) _heldCopy = new int[d.Length];
            d.CopyTo(_heldCopy);
            _heldCopyStep = _heldReadStep;
        }

        /// <summary>The world's physics step count (for HeldTry's "since").</summary>
        public int StepNow => _step;

        /// <summary>
        /// The particles held by the hold slots of `owner` (indices into <see cref="TryPositions"/>' array), from a reading of the
        /// GPU's held set asked at or after physics step `since`. False until such a reading is there (call again later: the first
        /// call asks for it). An empty list is a real answer: the slots are on and hold nothing.
        /// </summary>
        public bool HeldTry(int owner, int since, out List<int> ids)
        {
            ids = null;
            if (!_built || _gHeld == null) return false;
            // A future physics step cannot arrive while this call blocks the player.
            if (since > _step) return false;
            CollectHeldRead();
            if (!_heldReading && (_heldCopyStep < since || _heldCopyStep < _step - 1))
            {
                _heldRead = AsyncGPUReadback.Request(_gHeld);
                _heldReading = true;
                _heldReadStep = _step;
                if (ReadbackWait) CollectHeldRead(); // retry errors on a later poll only
            }
            if (_heldCopy == null || _heldCopyStep < since) return false;
            var mine = new bool[HoldCount];
            for (int k = 0; k < HoldCount; k++) mine[k] = _holdSlots[k].On && _holdSlots[k].Owner == owner;
            ids = new List<int>();
            int m = Mathf.Min(_heldCopy.Length, _nodes);
            for (int i = 0; i < m; i++)
            {
                int s = _heldCopy[i];
                if (s >= 0 && s < HoldCount && mine[s]) ids.Add(i);
            }
            return true;
        }
    }
}

using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    // In-process diagnostic rewind at a procedure boundary. No solver math changes.
    // Supports data tissues and sheet join releases. Excludes blade sweeps, clips,
    // specimen handling, moving blend weights and replacement of solver resources.
    public sealed partial class DissectWorld
    {
        sealed class WorldCheckpoint
        {
            public readonly List<Func<bool>> Valid = new List<Func<bool>>();
            public readonly List<Action> Restore = new List<Action>();
            public readonly List<Action> Verify = new List<Action>();
            public long Bytes;
            public readonly Dictionary<int, Vector3[]> Samples = new Dictionary<int, Vector3[]>();
            public Hash128 Digest;
            public int Step;
            public int Count;

            public void Buffer<T>(string name, Func<ComputeBuffer> get) where T : unmanaged
            {
                ComputeBuffer b = get();
                if (b == null) { Valid.Add(() => get() == null); return; }
                if (!b.IsValid() || b.stride != System.Runtime.InteropServices.Marshal.SizeOf<T>())
                    throw new InvalidOperationException("Invalid buffer " + name);
                Bytes += (long)b.stride * b.count;
                if (Bytes > 512L * 1024 * 1024) throw new InvalidOperationException("Solver checkpoint exceeds memory budget");
                var state = new T[b.count];
                b.GetData(state);
                Hash128 expected = Hash128.Compute(state);
                Digest.Append(expected.ToString());
                Count++;
                Valid.Add(() => ReferenceEquals(b, get()) && b.IsValid() && b.count == state.Length);
                Restore.Add(() => b.SetData(state));
                Verify.Add(() =>
                {
                    var read = new T[state.Length];
                    b.GetData(read);
                    if (!Hash128.Compute(read).Equals(expected))
                        throw new InvalidOperationException("GPU restore mismatch in " + name);
                });
            }

            public void ArrayState<T>(Func<T[]> get)
            {
                T[] target = get();
                Valid.Add(() => ReferenceEquals(target, get()));
                if (target == null) return;
                T[] copy = (T[])target.Clone();
                Restore.Add(() => Array.Copy(copy, target, target.Length));
            }

            public void Items<T>(List<T> list)
            {
                T[] copy = list.ToArray();
                Restore.Add(() => { list.Clear(); list.AddRange(copy); });
            }
        }

        WorldCheckpoint _checkpoint;
        // Compare the same solver steps on each trial, independently of the
        // rolling frame-cost report. Only synchronous diagnostic players opt in.
        void ReplaySample()
        {
            if (_checkpoint == null || !ReadbackWait) return;
            int age = _step - _checkpoint.Step;
            if (age <= 0 || age > 2048 || (age & (age - 1)) != 0) return;
            if (_sumX == null || _sumX.Length != _nodes) _sumX = new Vector3[_nodes];
            _gX.GetData(_sumX, 0, 0, _nodes);
            if (age <= 128)
            {
                if (!_checkpoint.Samples.TryGetValue(age, out Vector3[] control))
                    _checkpoint.Samples[age] = (Vector3[])_sumX.Clone();
                else
                {
                    float max = 0f; int above = 0, at = -1;
                    for (int i = 0; i < _nodes; i++)
                    {
                        float d = (_sumX[i] - control[i]).sqrMagnitude;
                        if (d > max) { max = d; at = i; }
                        if (d > 1e-8f) above++;
                    }
                    Debug.Log("[Surgeo] Replay delta age=" + age + " max_mm=" + Mathf.Sqrt(max)*1000f + " particle=" + at + " over_0.1mm=" + above);
                }
            }
            Debug.Log("[Surgeo] Replay sample age=" + age + " sim=" + _step +
                      " applied=" + _applied + " hash=" + Hash128.Compute(_sumX));
        }

        public void ReleaseCheckpoint() => _checkpoint = null;

        string CheckpointProblem()
        {
            // _readbackFailed is also set by CheckReadbackAlive on success. Check the actual payload.
            if (!_built || _failed || !_dataMode || _gX == null || _step < 1 || _readbacksEver == 0)
                return "requires a running data world";
            if (CutsPending || _cutSweeps != 0 || _embDirty || _regOnDirty || _regParentDirty.Count != 0 ||
                _dirtyNodes.Count != 0 || _dirtyInfo.Count != 0 || _dirtyRegions.Count != 0 || _dirtySplats.Count != 0)
                return "blade cut or pending topology edits";
            if (_clips != 0 || _clipReqs.Count != 0 || _clipReads.Count != 0 || _holdReqs.Count != 0 ||
                _bagCount != 0 || _bagSlot >= 0 || _specimenGone || _bagNew || _leavingForced)
                return "clip, pending grasp, bag or extraction";
            if ((_others != null && _others.Busy) || (_lining != null && _lining.Busy))
                return "distance field update pending";
            foreach (BodyRef br in _bodies)
                if (br.Data == null || !br.Data.Built || !br.Data.Read || br.Data.SkinCut)
                    return "requires uncut data tissue with a live readback";
            return null;
        }

        public bool CanRestoreCheckpoint(out string reason)
        {
            reason = _checkpoint == null ? "no world checkpoint" : CheckpointProblem();
            if (reason != null) return false;
            foreach (var test in _checkpoint.Valid)
                if (!test()) { reason = "world layout, field, blend or tool identity changed"; return false; }
            return true;
        }

        void CheckpointDrain()
        {
            // Outstanding requests cannot outlive this boundary. Apply the newest
            // completed output so the captured tissue state matches the live GPU.
            AsyncGPUReadback.WaitAllRequests();
            foreach (Pending p in _pending)
                if (!p.Stats.done || p.Stats.hasError || (p.HasOut && (!p.Out.done || p.Out.hasError)))
                    throw new InvalidOperationException("solver readback failed");
            ApplyReadback();
            if (_posReading && (!_posRead.done || _posRead.hasError))
                throw new InvalidOperationException("position readback failed");
            CollectPositionReadback();
            _heldReading = false; // the synchronous held buffer below supersedes it
            _diagReading = false;
            _pairReading = false;
        }

        public bool TryCaptureCheckpoint(out string reason)
        {
            ReleaseCheckpoint();
            reason = CheckpointProblem();
            if (reason != null) return false;
            try
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                CheckpointDrain();
                var c = new WorldCheckpoint { Step = _step };
                CaptureWorldCpu(c);
                // Kernels clear their grid, scan, stats and pair scratch every step.
                // The following state survives between dispatches. Static read-only
                // rest layouts are shared with this same world instance.
                c.Buffer<Vector3>("X", () => _gX);
                c.Buffer<Vector3>("Prev", () => _gPrev);
                c.Buffer<Vector3>("V", () => _gV);
                c.Buffer<Vector3>("Dx", () => _gDx);
                c.Buffer<Vector3>("Dp", () => _gDp);
                c.Buffer<Vector3>("Out", () => _gOut);
                c.Buffer<float3x3>("NodeF", () => _gNodeF);
                c.Buffer<Vector3>("NodeAff", () => _gNodeAff);
                c.Buffer<int>("Info", () => _gInfo);
                c.Buffer<int>("NodeReg", () => _gNodeReg);
                c.Buffer<int>("RegNodes", () => _gRegNodes);
                c.Buffer<int>("RegOn", () => _gRegOn);
                c.Buffer<int>("RegParent", () => _gRegParent);
                c.Buffer<Vector3>("RegRestMean", () => _gRegRestMean);
                c.Buffer<float>("RegMass", () => _gRegMass);
                c.Buffer<float3x3>("RegInvAqq", () => _gRegInvAqq);
                c.Buffer<Vector3>("RegXMean", () => _gRegXMean);
                c.Buffer<float3x3>("RegF", () => _gRegF);
                c.Buffer<Vector4>("RegQ", () => _gRegQ);
                c.Buffer<int>("Held", () => _gHeld);
                c.Buffer<Vector3>("HeldOff", () => _gHeldOff);
                c.Buffer<Vector4>("HoldPose", () => _gHoldPose);
                c.Buffer<Vector4>("Carry", () => _gCarry);      // -surgeo-dissect-world-grasp-spread: the carried particles (null until the first step binds it)
                c.Buffer<Vector3>("Drive", () => _gDrive);
                c.Buffer<Vector3>("Fall", () => _gFall);
                c.Buffer<float>("GasBase", () => _gGasBase);
                c.Buffer<uint>("Solid", () => _gSolid);
                c.Buffer<float>("SolidBase", () => _gSolidBase);
                _checkpoint = c;
                Debug.Log("[Surgeo] World checkpoint captured sim=" + c.Step + " buffers=" + c.Count +
                          " gpu_bytes=" + c.Bytes + " hash=" + c.Digest + " ms=" + timer.ElapsedMilliseconds);
                return true;
            }
            catch (Exception e) { reason = e.Message; return false; }
        }

        // On error the caller must abort the replay, never continue from a partial restore.
        public bool TryRestoreCheckpoint(out string reason)
        {
            if (!CanRestoreCheckpoint(out reason)) return false;
            try
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                CheckpointDrain();
                var c = _checkpoint;
                foreach (var restore in c.Restore) restore();
                foreach (var verify in c.Verify) verify();
                Debug.Log("[Surgeo] World checkpoint restored sim=" + _step + " buffers=" + c.Count +
                          " verified=" + c.Verify.Count + " hash=" + c.Digest + " ms=" + timer.ElapsedMilliseconds);
                return true;
            }
            catch (Exception e) { ReleaseCheckpoint(); reason = e.Message; return false; }
        }

        void CaptureWorldCpu(WorldCheckpoint c)
        {
            int nodes = _nodes, points = _points, regions = _regions, spare = _regSpareNext, edits = _splatEdits;
            int other = _othersVersion, lining = _liningVersion, fieldAge = Time.frameCount - _fieldFrame;
            long fieldHash = _fieldHash;
            float[] weights = (float[])_driveW.Clone();
            c.Valid.Add(() => nodes == _nodes && points == _points && regions == _regions && spare == _regSpareNext &&
                edits == _splatEdits && other == _othersVersion && lining == _liningVersion && fieldHash == _fieldHash &&
                _driveW.Length == weights.Length && Array.TrueForAll(_holdSlots, h => !h.On || h.Follow != null));
            for (int i = 0; i < weights.Length; i++)
            {
                int k = i;
                c.Valid.Add(() => weights[k] == _driveW[k]);
            }
            foreach (var h in _holdSlots)
                if (h.On && h.Follow != null) c.Valid.Add(() => h.Follow != null);
            c.ArrayState(() => _info);
            c.ArrayState(() => _nodeRegA);
            c.ArrayState(() => _regNodesA);
            c.ArrayState(() => _regRestMeanA);
            c.ArrayState(() => _regMassA);
            c.ArrayState(() => _regInvAqqA);
            c.ArrayState(() => _regOn);
            c.ArrayState(() => _holdSlots);
            c.ArrayState(() => _holdPose);
            c.ArrayState(() => _posX[0]);
            c.ArrayState(() => _posX[1]);
            c.ArrayState(() => _posOrgan[0]);
            c.ArrayState(() => _posOrgan[1]);
            foreach (BodyRef br in _bodies)
            {
                var tissue = br.Data;
                int serial = tissue.ReadSerial, readStep = tissue.ReadStep;
                c.Valid.Add(() => tissue != null && br.Data == tissue);
                c.ArrayState(() => tissue.Current);
                c.Restore.Add(() => { tissue.Read = true; tissue.ReadSerial = serial; tissue.ReadStep = readStep; });
            }
            int[] held = new int[_gHeld.count];
            _gHeld.GetData(held);
            // The capture boundary and the restored boundary must expose the same held readback age.
            _heldCopy = (int[])held.Clone(); _heldCopyStep = _heldReadStep = c.Step;
            int posStep = _posStep, posVersion = _posVersion, applied = _applied;
            float elapsed = Time.unscaledTime - _posAsked, dt = _dt;
            long solidHits = _solidHits; int solidSteps = _solidSteps;
            int picks = _holdPicks, drops = _holdDrops, loose = _cutLoose, checkedAt = _looseChecked, broken = _glueBroken;
            int solidVer = _solidVer, reseed = _solidReseedSteps;
            Vector4 min = _solidReseedMin, max = _solidReseedMax;
            Vector3 sightA = _sightA, sightB = _sightB;
            float sightR = _sightR, ease = _sightEase;
            bool sight = _sightOn;
            var poses = new Dictionary<int, (float4 a, float4 b)>(_shapePose);
            int capsStep = _prCapsStep, prevCaps = _prCapsPrevStep, shaftsStep = _prShaftsStep, prevShafts = _prShaftsPrevStep;
            c.Items(_tcCaps);
            c.Items(_prCapsPrev);
            c.Items(_prShaftsNow);
            c.Items(_prShaftsPrev);
            c.Restore.Add(() =>
            {
                _solidHits = solidHits; _solidSteps = solidSteps;
                _step = c.Step; _applied = applied; _dt = dt;
                _posVersion = posVersion; _posStep = posStep; _posAsked = Time.unscaledTime - elapsed;
                _hashVersion = -1;
                _heldCopy = (int[])held.Clone(); _heldCopyStep = _heldReadStep = c.Step;
                _holdPicks = picks; _holdDrops = drops; _cutLoose = loose; _looseChecked = checkedAt; _glueBroken = broken;
                _fieldFrame = Time.frameCount - fieldAge;
                _solidVer = solidVer; _solidReseedSteps = reseed; _solidReseedMin = min; _solidReseedMax = max;
                _sightOn = sight; _sightA = sightA; _sightB = sightB; _sightR = sightR; _sightEase = ease;
                _shapePose.Clear(); _shapePoseNext.Clear();
                foreach (var kv in poses) _shapePose.Add(kv.Key, kv.Value);
                _prCapsStep = capsStep; _prCapsPrevStep = prevCaps; _prShaftsStep = shaftsStep; _prShaftsPrevStep = prevShafts;
                // A diagnostic job from the future must not be joined to the restored readback.
                _tcJobVersion = -1; _tcLastStarted = -1; _tcSnapStep = -1;
                _pcVersion = -1; _scVersion = -1; _scAskedStep = -100000;
            });
        }
    }
}

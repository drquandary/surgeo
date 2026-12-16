using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    // Same-player diagnostics only. A trial never resumes the rest of a procedure.
    public abstract partial class LapSurgeonBase
    {
        int _replayStep, _replayCount, _replayTrial, _replayStrokes, _replayLimit;
        float _replayOffset;
        bool _replaySnapshotFailed, _replayEnvironment;
        DissectWorld _replayWorld;
        List<Action> _replayRestore;
        bool ReplayStrokeLimitReached => _replayTrial > 0 && _replayLimit > 0 && _replayStrokes >= _replayLimit;

        static bool ReplayAbort(string why)
        {
            Debug.LogError("[Surgeo] Replay: ABORT " + why);
            Debug.LogWarning("[Surgeo] Plan: partial run stopped after replay error.");
            return false;
        }

        bool ReplayConfigure(ProcedureScript script, int stopAfter)
        {
            _replayStep = _replayTrial = _replayLimit = 0;
            _replayOffset = -1f;
            _replayCount = 2;
            const string prefix = "-surgeo-lap-replay-";
            if (!SurgeoCommandLine.Has(prefix + "step"))
            {
                if (SurgeoCommandLine.Has(prefix + "count") || SurgeoCommandLine.Has(prefix + "strokes") || SurgeoCommandLine.Has(prefix + "offset-mm"))
                    return ReplayAbort("missing replay step");
                return true;
            }
            if (!int.TryParse(SurgeoCommandLine.RawValue(prefix + "step"), out _replayStep) ||
                _replayStep < PlanFirstStep || _replayStep - PlanFirstStep >= script.Steps.Length ||
                (stopAfter > 0 && stopAfter < _replayStep)) return ReplayAbort("invalid or unreachable replay step");
            if (SurgeoCommandLine.Has(prefix + "count") &&
                (!int.TryParse(SurgeoCommandLine.RawValue(prefix + "count"), out _replayCount) || _replayCount < 2 || _replayCount > 10))
                return ReplayAbort("expected 2 to 10 trials");
            if (SurgeoCommandLine.Has(prefix + "strokes") &&
                (!int.TryParse(SurgeoCommandLine.RawValue(prefix + "strokes"), out _replayLimit) || _replayLimit < 1))
                return ReplayAbort("expected a positive stroke count");
            if (SurgeoCommandLine.Has(prefix + "offset-mm"))
            {
                if (!float.TryParse(SurgeoCommandLine.RawValue(prefix + "offset-mm"), NumberStyles.Float, CultureInfo.InvariantCulture, out float mm)
                    || !(mm >= 0f && mm <= 1000f * Mathf.Max(0f, ShaftReachTol - 0.0005f) + 0.00001f))
                    return ReplayAbort("invalid replay offset or greater than guarded reach");
                _replayOffset = mm * 0.001f;
            }
            if (!SnapshotOn || !DissectWorld.ReadbackWait || !ShaftGuardOn || !SolidOn)
                return ReplayAbort("requires snapshots, world readback wait, shaft guard and tool solid");
            Debug.Log("[Surgeo] Replay: configured step=" + _replayStep + " count=" + _replayCount + " strokeLimit=" + _replayLimit);
            return true;
        }

        bool ReplayBegin(ProcedureScriptStep step, int index, int trial)
        {
            try
            {
                _replayTrial = trial;
                _replayStrokes = 0;
                _replaySnapshotFailed = false;
                if (trial == 1)
                {
                    if (_planFailed.Count != 0 || _worldCuts.Count != 0 || _worldClips.Count != 0 || _worldBagOwner != 0 ||
                        _worldSweepsPending || _worldCutTimedOut || _holds.Count != 0 || _eases.Count != 0 || _sgStroke != null)
                        return ReplayAbort("requires a successful pre-cut step boundary with only world holds");
                    bool found = false;
                    foreach (var action in step.Actions)
                    {
                        if (action.Verb != "divide_sheet" || string.IsNullOrEmpty(action.Line) || !action.Line.StartsWith("seam_", StringComparison.Ordinal))
                            return ReplayAbort("only join-line sheet actions are supported");
                        var s = PlanFindOf(action.Structure);
                        if (s == null || !(s.World is WorldTissue sheet)) return ReplayAbort("missing world sheet");
                        if (!s.Lines.TryGetValue(action.Line, out Vector3[] line) || line.Length < 2)
                        {
                            // PlanWorld passes a missing seam only when the sheet does not touch its partner.
                            if (sheet.Touches == null || Array.IndexOf(sheet.Touches, action.Line.Substring(5)) < 0) continue;
                            return ReplayAbort("missing seam on a touched tissue");
                        }
                        if (WorldLineKind(s, action.Line) != "join") return ReplayAbort("unsupported join topology");
                        found = true;
                    }
                    if (!found) return ReplayAbort("no join lines to replay");
                    var w = DissectWorld.Instance;
                    if (w == null) return ReplayAbort("no world");
                    if (!w.TryCaptureCheckpoint(out string reason)) return ReplayAbort(reason);
                    _replayWorld = w;
                    if (!ReplayEnvironment.TryCapture(out reason)) return ReplayAbort(reason);
                    _replayEnvironment = true;
                    ReplayCapturePlanner();
                }
                else
                {
                    var w = DissectWorld.Instance;
                    if (w == null || w != _replayWorld || _replayRestore == null) return ReplayAbort("changed world");
                    if (!w.CanRestoreCheckpoint(out string reason)) return ReplayAbort(reason);
                    foreach (Action restore in _replayRestore) restore();
                    if (!ReplayEnvironment.TryRestore(out reason) || !w.TryRestoreCheckpoint(out reason)) return ReplayAbort(reason);
                    Physics.SyncTransforms();
                }
                Debug.Log("[Surgeo] Replay: begin step=" + index + " trial=" + trial);
                Debug.Log("[Surgeo] Replay: seamOffsetMm=" + SnapF(SeamOffsetEff * 1000f));
                SnapshotWrite(index, step.Title, trial == 1 ? "start" : "replay_" + trial.ToString("00") + "_start");
                return true;
            }
            catch (Exception e) { return ReplayAbort(e.ToString()); }
        }

        void ReplayEnd(int index, int trial)
        {
            Debug.Log("[Surgeo] Replay: strokes=" + _replayStrokes + " limit=" + _replayLimit);
            Debug.Log("[Surgeo] Replay: end step=" + index + " trial=" + trial + " failures=" + _planFailed.Count);
        }

        void ReplayRelease()
        {
            _replayTrial = 0;
            _replayRestore = null;
            if (_replayEnvironment) ReplayEnvironment.Release();
            _replayEnvironment = false;
            if (_replayWorld != null) _replayWorld.ReleaseCheckpoint();
            _replayWorld = null;
        }

        void ReplayCapturePlanner()
        {
            var ops = _replayRestore = new List<Action>();
            var transforms = new HashSet<Transform>();
            void SaveTree(Transform root)
            {
                if (root == null) return;
                foreach (var t in root.GetComponentsInChildren<Transform>(true))
                {
                    if (!transforms.Add(t)) continue;
                    var parent = t.parent;
                    var pos = t.localPosition;
                    var rot = t.localRotation;
                    var scale = t.localScale;
                    bool active = t.gameObject.activeSelf;
                    ops.Add(() =>
                    {
                        if (t == null || t.parent != parent) throw new InvalidOperationException("changed tool or scope hierarchy");
                        t.SetLocalPositionAndRotation(pos, rot);
                        t.localScale = scale;
                        if (t.gameObject.activeSelf != active) t.gameObject.SetActive(active);
                    });
                }
            }
            void SavePort(Trocar port)
            {
                if (port == null) return;
                SaveTree(port.transform);
                var state = (port.Deeper, port.Insertion, port.ObturatorOut);
                ops.Add(() => (port.Deeper, port.Insertion, port.ObturatorOut) = state);
                // The wide port may have been entirely inactive before its first use.
                // Apply() also moves the hidden body and obturator. Preserve them exactly.
                foreach (var col in port.GetComponentsInChildren<CapsuleCollider>(true))
                {
                    var capsule = (col.enabled, col.center, col.height, col.radius);
                    ops.Add(() => (col.enabled, col.center, col.height, col.radius) = capsule);
                }
            }
            foreach (var tool in Tools)
            {
                if (tool == null) continue;
                SaveTree(tool.transform);
                var state = (tool.Port, tool.Jaw, tool.Active, tool.Holding, tool.Engaged, tool.MustReach);
                ops.Add(() => (tool.Port, tool.Jaw, tool.Active, tool.Holding, tool.Engaged, tool.MustReach) = state);
            }
            foreach (var wound in Incisions) if (wound != null) SaveTree(wound.transform);
            foreach (var closure in Closures) if (closure != null) SaveTree(closure.transform);
            var rest = (Vector3[])IncisionRest.Clone();
            var domed = (Vector3[])IncisionDomed.Clone();
            ops.Add(() => { rest.CopyTo(IncisionRest, 0); domed.CopyTo(IncisionDomed, 0); });
            SavePort(CameraPort);
            foreach (var port in WorkingPorts) SavePort(port);
            if (Director != null)
            {
                SaveTree(Director.Scope);
                ops.Add(Director.CaptureReplayView());
            }
            // Keep keys and ordering. Held vertex lists are immutable for a join-only step.
            void Map<K,V>(Dictionary<K,V> map, Func<V,V> copy = null)
            {
                var entries = new List<KeyValuePair<K,V>>(map.Count);
                foreach (var pair in map)
                    entries.Add(new KeyValuePair<K,V>(pair.Key, copy == null ? pair.Value : copy(pair.Value)));
                ops.Add(() =>
                {
                    map.Clear();
                    foreach (var pair in entries) map.Add(pair.Key, copy == null ? pair.Value : copy(pair.Value));
                });
            }
            void Set<T>(HashSet<T> set)
            {
                var entries = new List<T>(set);
                ops.Add(() => { set.Clear(); set.UnionWith(entries); });
            }
            Set(_planDivided); Set(_planClosed); Set(_gvBroken); Set(_seamOffsetSaid);
            Map(_worldThroughSeen); Map(_worldHeld); Map(_planOwners); Map(_fullScale);
            Map(_exposeDir); Map(_exposeExtra); Map(_exposeTravel); Map(_exposeGrip);
            Map(_gvGrip); Map(_gvCap); Map(_searchLastDir); Map(_searchStuck);
            Map(_portSiteHome); Map(_portSiteWall); Map(_portSiteMoves); Map(_solidSwap);
            Map(_sgTrack, v => new SgTrack { Last=v.Last, HasLast=v.HasLast, By=v.By, Stopped=v.Stopped });
            Map(_actTrack, v => new ActTrack { Last=v.Last, HasLast=v.HasLast, By=v.By, Stopped=v.Stopped });
            Map(_solidTrack, v => new SolidTrack { Last=v.Last, HasLast=v.HasLast, By=v.By, Stopped=v.Stopped, StoppedInMove=v.StoppedInMove });
            var scope = (_scopeOn, _aim, _aimGoal, _dist, _distGoal);
            var jaws = (_jawsTool, _jawsPort, _jawsOn, _jawsPoint, _jawsLens, _jawsRepicked, _jawsWhat);
            var jawAge = Time.time - _jawsSince;
            var plan = (_planTool, _planTarget, _portSiteAct, _searchClear, _gvExposureLost, _gripping);
            var targets = (_actTargetOrgan, _actTargetTool, _actTargetName, _sgTargetOrgan, _sgTargetTool, _solidFor, _solidNoWay);
            var snap = (_snapSettled, _snapSpeed, _snapSettleWait);
            float wireRoll = _wireRoll;
            var random = UnityEngine.Random.state;
            ops.Add(() =>
            {
                (_scopeOn, _aim, _aimGoal, _dist, _distGoal) = scope;
                (_jawsTool, _jawsPort, _jawsOn, _jawsPoint, _jawsLens, _jawsRepicked, _jawsWhat) = jaws;
                _jawsSince = Time.time - jawAge;
                (_planTool, _planTarget, _portSiteAct, _searchClear, _gvExposureLost, _gripping) = plan;
                (_actTargetOrgan, _actTargetTool, _actTargetName, _sgTargetOrgan, _sgTargetTool, _solidFor, _solidNoWay) = targets;
                (_snapSettled, _snapSpeed, _snapSettleWait) = snap;
                _planFailed.Clear(); _solidReach.Clear(); _sgStroke = null;
                if (Smoke != null) Smoke.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                _wireRoll = wireRoll;
                UnityEngine.Random.state = random;
            });
        }
    }
}

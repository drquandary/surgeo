using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    // Same-scene diagnostic replay. A changed object graph invalidates the checkpoint.
    // Only the pre-cut join experiment calls this, never normal surgery.
    public static class ReplayEnvironment
    {
        static List<Action> restore;
        public static void Release() => restore = null;

        public static bool TryCapture(out string reason)
        {
            reason = null;
            if (restore != null) { reason = "environment checkpoint already active"; return false; }
            try
            {
                AsyncGPUReadback.WaitAllRequests();
                var actions = new List<Action>();
                StaticSolid.SaveReplay(actions);
                StaticSplatRenderer.SaveReplay(actions);
                foreach (var inst in UnityEngine.Object.FindObjectsByType<LapInstrument>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    inst.SaveReplay(actions);
                foreach (var give in UnityEngine.Object.FindObjectsByType<OrganGive>(FindObjectsSortMode.None))
                    give.SaveReplay(actions);
                foreach (var wall in UnityEngine.Object.FindObjectsByType<WallDent>(FindObjectsSortMode.None))
                    wall.SaveReplay(actions);
                restore = actions;
                Debug.Log("[Surgeo] Replay environment captured, operations=" + actions.Count);
                return true;
            }
            catch (Exception ex) { reason = "environment capture: " + ex; return false; }
        }

        public static bool TryRestore(out string reason)
        {
            reason = null;
            if (restore == null) { reason = "no environment checkpoint"; return false; }
            try
            {
                AsyncGPUReadback.WaitAllRequests();
                foreach (var action in restore) action();
                Debug.Log("[Surgeo] Replay environment restored, operations=" + restore.Count);
                return true;
            }
            catch (Exception ex) { reason = "environment restore: " + ex; Release(); return false; }
        }

        internal static T[] Copy<T>(T[] values) => values == null ? null : (T[])values.Clone();

        internal static void Save<T>(List<Action> actions, ICollection<T> collection)
        {
            var items = new List<T>(collection);
            actions.Add(() =>
            {
                collection.Clear();
                foreach (var item in items) collection.Add(item);
            });
        }
    }

    public static partial class StaticSolid
    {
        internal static void SaveReplay(List<Action> actions)
        {
            if (!Active) throw new InvalidOperationException("no static collision field");
            int version = Version, rr = s_Rr, last = s_LastRemerge, frame = Time.frameCount;
            var min = s_BoxMin; var max = s_BoxMax;
            var low = ReplayEnvironment.Copy(s_SlabMin); var high = ReplayEnvironment.Copy(s_SlabMax);
            var live = Packed; var grid = ReplayEnvironment.Copy(live);
            int count = s_Layers.Count;
            actions.Add(() =>
            {
                if (Packed != live || s_Layers.Count != count) throw new InvalidOperationException("collision grid replaced");
                Array.Copy(grid, live, live.Length);
                Array.Copy(low, s_SlabMin, low.Length); Array.Copy(high, s_SlabMax, high.Length);
                s_BoxMin = min; s_BoxMax = max; Version = version;
                s_Rr = rr; s_LastRemerge = last + (Time.frameCount - frame);
            });
            // Remerge replaces (never mutates) the placed arrays and merged vertices.
            foreach (var layer in s_Layers)
            {
                var data = (layer.Merged, layer.M, layer.Ver, layer.FVer, layer.PlacedIdx, layer.PlacedVal,
                            layer.PlacedMin, layer.PlacedMax, layer.LastFrame);
                actions.Add(() =>
                {
                    if (!s_Layers.Contains(layer)) throw new InvalidOperationException("layer replaced");
                    (layer.Merged, layer.M, layer.Ver, layer.FVer, layer.PlacedIdx, layer.PlacedVal,
                     layer.PlacedMin, layer.PlacedMax, layer.LastFrame) = data;
                    layer.LastFrame += Time.frameCount - frame;
                });
            }
        }
    }

    public sealed partial class StaticSplatRenderer
    {
        internal static void SaveReplay(List<Action> actions)
        {
            if (s_FWaiting != 0) throw new InvalidOperationException("pending follow readback");
            var x = ReplayEnvironment.Copy(s_FX); var d = ReplayEnvironment.Copy(s_FD);
            int version = s_FVersion, asked = s_FAskedAt, frame = Time.frameCount, count = s_FollowBy.Count;
            bool okX = s_FOkX, okD = s_FOkD;
            actions.Add(() =>
            {
                if (s_FWaiting != 0 || count != s_FollowBy.Count) throw new InvalidOperationException("follow bindings changed");
                s_FX = ReplayEnvironment.Copy(x); s_FD = ReplayEnvironment.Copy(d);
                s_FVersion = version; s_FAskedAt = asked + Time.frameCount - frame;
                s_FOkX = okX; s_FOkD = okD;
            });
            foreach (var entry in s_FollowBy)
            {
                var r = entry.Value;
                if (r == null || !r._followOn) continue;
                var u = ReplayEnvironment.Copy(r._fU); var u2 = ReplayEnvironment.Copy(r._fU2);
                var local = ReplayEnvironment.Copy(r._fLocal);
                var state = (r._fLocalVer, r._followVersion, r._fQuiet, r._fSettled);
                actions.Add(() =>
                {
                    if (r == null || !r._followOn || !s_FollowBy.TryGetValue(entry.Key, out var current) || current != r)
                        throw new InvalidOperationException("follow mesh replaced");
                    (r._fLocalVer, r._followVersion, r._fQuiet, r._fSettled) = state;
                    Array.Copy(u, r._fU, u.Length); Array.Copy(u2, r._fU2, u2.Length);
                    Array.Copy(local, r._fLocal, local.Length);
                    r._followDisp.SetData(local);
                });
            }
        }
    }

    public sealed partial class LapInstrument
    {
        internal void SaveReplay(List<Action> actions)
        {
            var state = (_want, _placed, _appliedRetract, _placedAt, _placedRot, Retract, _restA, _restB, _haveRest);
            actions.Add(() =>
            {
                if (this == null) throw new InvalidOperationException("instrument replaced");
                (_want, _placed, _appliedRetract, _placedAt, _placedRot, Retract, _restA, _restB, _haveRest) = state;
            });
        }
    }

    public sealed partial class OrganGive
    {
        internal void SaveReplay(List<Action> actions)
        {
            var state = (_liningOut, _liningOutKnown, _liningBasis, _liningVersion, _liningVersion2,
                         _liningShownCount, _liningOn, _sightOn, _sightA, _sightB, _sightR, _dt);
            actions.Add(() =>
            {
                if (this == null) throw new InvalidOperationException("organ giver replaced");
                foreach (var f in new List<MeshFilter>(_pushed.Keys)) Release(f, true);
                (_liningOut, _liningOutKnown, _liningBasis, _liningVersion, _liningVersion2,
                 _liningShownCount, _liningOn, _sightOn, _sightA, _sightB, _sightR, _dt) = state;
                if (Clearance != null) Clearance.Invalidate();
            });
            ReplayEnvironment.Save(actions, _pushed);
            ReplayEnvironment.Save(actions, _clearPose);
            ReplayEnvironment.Save(actions, _liningContacts);
            ReplayEnvironment.Save(actions, _liningClear);
            ReplayEnvironment.Save(actions, _lined);
            ReplayEnvironment.Save(actions, _seamWeights);
            var contacts = new HashSet<Contact>(_liningContacts.Values);
            int frame = Time.frameCount;
            foreach (var p in _pushed.Values)
            {
                foreach (var c in p.Contacts.Values) contacts.Add(c);
                ReplayEnvironment.Save(actions, p.Contacts);
                ReplayEnvironment.Save(actions, p.Touched);
                ReplayEnvironment.Save(actions, p.TouchedSet);
                ReplayEnvironment.Save(actions, p.Seams);
                ReplayEnvironment.Save(actions, p.Off);
                var current = ReplayEnvironment.Copy(p.Current); var shown = ReplayEnvironment.Copy(p.Shown);
                var vel = ReplayEnvironment.Copy(p.ShownVel); var mark = ReplayEnvironment.Copy(p.Mark);
                var saved = (p.Basis, p.ShownCount, p.ShownLining, p.Changed, p.SeamDirty, p.Easing,
                             p.EasedAll, p.AppliedFrame, p.Lined, p.IsLining, p.IsWall);
                var mesh = p.Work; var vertices = mesh.vertices; var bounds = mesh.bounds;
                var mode = p.Renderer != null ? p.Renderer.rayTracingMode : p.Mode;
                actions.Add(() =>
                {
                    if (p.Filter == null || mesh == null || p.Work != mesh) throw new InvalidOperationException("pushed mesh replaced");
                    (p.Basis, p.ShownCount, p.ShownLining, p.Changed, p.SeamDirty, p.Easing,
                     p.EasedAll, p.AppliedFrame, p.Lined, p.IsLining, p.IsWall) = saved;
                    p.AppliedFrame += Time.frameCount - frame;
                    p.Current = ReplayEnvironment.Copy(current); p.Shown = ReplayEnvironment.Copy(shown);
                    p.ShownVel = ReplayEnvironment.Copy(vel); p.Mark = ReplayEnvironment.Copy(mark);
                    p.Filter.sharedMesh = mesh; mesh.SetVertices(vertices); mesh.bounds = bounds;
                    if (p.Renderer != null) p.Renderer.rayTracingMode = mode;
                    MeshBlend.Wrote(mesh);
                });
            }
            foreach (var c in contacts)
            {
                var data = (c.Push, c.TargetDir, c.From, c.To, c.LastA, c.LastB, c.LiningOut, c.Target, c.Need, c.LastNeed,
                            c.Seen, c.Pressing, c.Ahead, c.LoggedHits, c.ShownPush, c.ShownFrom, c.ShownTo, c.ShownAhead);
                actions.Add(() => (c.Push, c.TargetDir, c.From, c.To, c.LastA, c.LastB, c.LiningOut, c.Target, c.Need, c.LastNeed,
                                   c.Seen, c.Pressing, c.Ahead, c.LoggedHits, c.ShownPush, c.ShownFrom, c.ShownTo, c.ShownAhead) = data);
            }
        }
    }

    public sealed partial class WallDent
    {
        internal void SaveReplay(List<Action> actions)
        {
            int count = _work.Count, version = Version;
            bool dirty = _dirty;
            actions.Add(() =>
            {
                if (this == null || _work.Count != count) throw new InvalidOperationException("wall mesh count changed");
                Version = version;
                _dirty = dirty;
            });
            ReplayEnvironment.Save(actions, _easing);
            ReplayEnvironment.Save(actions, _dents);
            ReplayEnvironment.Save(actions, _want);
            ReplayEnvironment.Save(actions, _clearing);
            ReplayEnvironment.Save(actions, _dirtyOne);
            foreach (var w in _work)
            {
                var v = ReplayEnvironment.Copy(w.V); var n = ReplayEnvironment.Copy(w.N);
                var off = ReplayEnvironment.Copy(w.ShownOff); var vel = ReplayEnvironment.Copy(w.ShownVel);
                var copy = w.Copy; var bounds = copy.bounds;
                bool valid = w.DentValid, easing = w.Easing;
                ReplayEnvironment.Save(actions, w.Touched);
                ReplayEnvironment.Save(actions, w.TouchedSet);
                ReplayEnvironment.Save(actions, w.DentIndex);
                ReplayEnvironment.Save(actions, w.DentMove);
                ReplayEnvironment.Save(actions, w.Moving);
                ReplayEnvironment.Save(actions, w.MovingSet);
                actions.Add(() =>
                {
                    if (copy == null || w.Copy != copy || !_work.Contains(w)) throw new InvalidOperationException("wall mesh replaced");
                    w.DentValid = valid; w.Easing = easing;
                    w.V = ReplayEnvironment.Copy(v); w.N = ReplayEnvironment.Copy(n);
                    w.ShownOff = ReplayEnvironment.Copy(off); w.ShownVel = ReplayEnvironment.Copy(vel);
                    copy.SetVertices(v);
                    if (n != null && n.Length == v.Length) copy.SetNormals(n);
                    copy.bounds = bounds;
                    MeshBlend.Wrote(copy);
                });
            }
        }
    }
}

using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // Self-checks printed as pass/fail lines (-surgeo-selfcheck 1), so a run's summary does not rest on pictures alone. Generic: no
    // case, organ or id is named here. Each line starts "[Surgeo] SELFCHECK <kind> step='<step>'" and ends PASS or FAIL;
    // Tools/Regress/selfcheck_summary.py reads them back from the player log.
    //   census: organ renderers inside the scope's frustum (plus a margin) that are NOT drawn by the level-set path: drawn by a
    //           StaticSplatRenderer, by the world's old mesh skin, or as the plain mesh. PASS when none.
    //   clip:   for each clip placed, its drawn place against the particles it squeezed (the ClipPick slab rule, taken from the
    //           first positions after the request) and against the nearest particle of its tissue: FAIL over 1 mm either way.
    //   tip:    per instrument, the deepest a tip or jaw capsule (TipCapsule) lay in particles since the last report: FAIL over 1 mm.
    //           An instrument that holds or is active has no capsule (a grasped or clipped particle is meant to be inside its tool).
    //   bag:    the particles in the bag now (the specimen's final check is read from the bag log lines by the summary script).
    public sealed partial class DissectWorld
    {
        public static readonly bool SelfCheck = SurgeoCommandLine.RawValue("-surgeo-selfcheck") == "1";
        const float SelfCheckLimit = 0.001f;

        sealed class ScClip
        {
            public string Name; public int Organ; public Vector3 At, Axis, Squeeze; public float Half, Reach;
            public Transform Mark; public int[] Group; public int Version;
        }
        readonly List<ScClip> _scClips = new List<ScClip>();
        readonly Dictionary<string, float> _scTip = new Dictionary<string, float>();
        int _scVersion = -1;

        void SelfCheckNoteClip(int organ, string name, Vector3 centre, Vector3 axis, Vector3 squeeze, float half, float reach)
        {
            if (!SelfCheck) return;
            _scClips.Add(new ScClip { Name = name, Organ = organ, At = centre, Axis = axis, Squeeze = squeeze, Half = half, Reach = reach, Version = _posVersion });
        }

        /// <summary>The clip just placed (its model drawn): the latest request without one belongs to it.</summary>
        public void SelfCheckClipPlaced(Transform mark)
        {
            if (!SelfCheck || mark == null) return;
            for (int i = _scClips.Count - 1; i >= 0; i--) if (_scClips[i].Mark == null) { _scClips[i].Mark = mark; return; }
        }

        /// <summary>Each step (PositionsUpkeep): keeps the positions read back, picks each clip's group, and the tips' depth in particles.</summary>
        void SelfCheckTick()
        {
            if (!SelfCheck || !_built) return;
            _posAsked = Time.unscaledTime;
            if (_posVersion <= 0 || _posVersion == _scVersion) return;
            _scVersion = _posVersion;
            Vector3[] x = _posX[_posVersion & 1]; int[] og = _posOrgan[_posVersion & 1];
            if (x == null || og == null) return;
            foreach (ScClip c in _scClips)
            {
                if (c.Group != null || _posVersion <= c.Version) continue;
                // ClipPick's rule (DissectWorld.compute): the organ's particles in a slab Half either side of the centre along the axis, within Reach
                Vector3 ax = c.Axis.normalized, sq = Vector3.ProjectOnPlane(c.Squeeze, ax).normalized;
                var list = new List<int>(64);
                for (int a = 0; a < _nodes && list.Count < ClipCap; a++)
                {
                    if (og[a] != c.Organ) continue;
                    Vector3 d = x[a] - c.At;
                    float u = Vector3.Dot(d, ax);
                    if (Mathf.Abs(u) > c.Half) continue;
                    float w = Vector3.Dot(d, sq);
                    Vector3 v = d - u * ax - w * sq;
                    if (v.sqrMagnitude + w * w > c.Reach * c.Reach) continue;
                    list.Add(a);
                }
                c.Group = list.ToArray();
            }
            foreach (LapInstrument li in LapInstrument.All)
            {
                if (li == null || !li.isActiveAndEnabled || !li.TipCapsule(out Vector3 p0, out Vector3 p1, out float r)) continue;
                Vector3 lo = Vector3.Min(p0, p1) - Vector3.one * (r + 0.01f), hi = Vector3.Max(p0, p1) + Vector3.one * (r + 0.01f);
                Vector3 seg = p1 - p0; float sl = Mathf.Max(1e-8f, seg.sqrMagnitude);
                float deepest = 0f;
                for (int a = 0; a < _nodes; a++)
                {
                    if (og[a] < 0) continue;
                    Vector3 q = x[a];
                    if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) continue;
                    float t = Mathf.Clamp01(Vector3.Dot(q - p0, seg) / sl);
                    float dist = (q - (p0 + seg * t)).magnitude;
                    float pr = (_info[a] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                    deepest = Mathf.Max(deepest, r + pr - dist);
                }
                _scTip.TryGetValue(li.name, out float was);
                _scTip[li.name] = Mathf.Max(was, deepest);
            }
        }

        /// <summary>The lines for the step that has just finished (Done), to the log.</summary>
        public void SelfCheckReport(string step, Camera cam)
        {
            if (!SelfCheck || !_built) return;
            string head = "[Surgeo] SELFCHECK ";
            // (a) organs in view not drawn the paper's way
            var names = new SortedSet<string>();
            if (cam != null)
            {
                Plane[] planes = GeometryUtility.CalculateFrustumPlanes(cam);
                bool InView(Renderer rr) { if (rr == null) return false; Bounds b = rr.bounds; b.Expand(0.02f); return GeometryUtility.TestPlanesAABB(planes, b); }
                var worldOrgan = new HashSet<Renderer>();
                foreach (Organ o in _organs)
                {
                    if (o.Renderer != null) worldOrgan.Add(o.Renderer);
                    if (o.Lining || o.Draw == null || !o.Draw.activeInHierarchy || !InView(o.Renderer)) continue;
                    if (!_ls.ContainsKey(o)) names.Add("worldskin:" + o.Name);
                }
                var statics = new HashSet<Renderer>();
                foreach (StaticSplatRenderer ssr in UnityEngine.Object.FindObjectsByType<StaticSplatRenderer>(FindObjectsSortMode.None))
                {
                    var mr = ssr.GetComponent<MeshRenderer>();
                    if (mr != null) statics.Add(mr);
                    if (ssr.isActiveAndEnabled && InView(mr) && !worldOrgan.Contains(mr)) names.Add("static:" + ssr.name);
                }
                foreach (MeshRenderer mr in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
                {
                    if (!mr.enabled || mr.forceRenderingOff || !mr.gameObject.activeInHierarchy || worldOrgan.Contains(mr) || statics.Contains(mr)) continue;
                    string n = mr.name;
                    if (n.EndsWith("(splats)") || n.EndsWith("(world splats)") || n.EndsWith("(shadow)")) continue;
                    if (mr.GetComponentInParent<LapInstrument>() != null) continue;
                    bool tissue = false;
                    foreach (Material m in mr.sharedMaterials) if (m != null && m.shader != null && m.shader.name.Contains("TissueHDRP")) { tissue = true; break; }
                    if (tissue && InView(mr)) names.Add("oldmesh:" + n);
                }
            }
            var sbn = new System.Text.StringBuilder();
            int shown = 0;
            foreach (string n in names) { if (shown++ >= 12) { sbn.Append(" ..."); break; } sbn.Append(sbn.Length > 0 ? " | " : "").Append(n); }
            Debug.Log(head + "census step='" + step + "' not_levelset=" + names.Count + (names.Count > 0 ? " [" + sbn + "]" : "") + (cam == null ? " (no scope camera)" : "") + " " + (names.Count == 0 && cam != null ? "PASS" : "FAIL"));
            // (b) clips
            Vector3[] x = _posVersion > 0 ? _posX[_posVersion & 1] : null; int[] og = _posVersion > 0 ? _posOrgan[_posVersion & 1] : null;
            foreach (ScClip c in _scClips)
            {
                if (c.Mark == null || x == null) continue;
                Vector3 p = c.Mark.position;
                int n = c.Group != null ? c.Group.Length : 0;
                float dGroup = float.MaxValue, dNear = float.MaxValue;
                if (n > 0) foreach (int a in c.Group) dGroup = Mathf.Min(dGroup, (x[a] - p).magnitude);
                for (int a = 0; a < _nodes; a++) if (og[a] == c.Organ) dNear = Mathf.Min(dNear, (x[a] - p).magnitude);
                bool pass = n > 0 && dGroup <= SelfCheckLimit && dNear <= SelfCheckLimit;
                Debug.Log(head + "clip step='" + step + "' clip='" + c.Mark.name + "' tissue='" + c.Name + "' squeezed=" + n + " d_squeezed_mm=" + (n > 0 ? (dGroup * 1000f).ToString("0.00") : "none") + " d_nearest_particle_mm=" + (dNear < float.MaxValue ? (dNear * 1000f).ToString("0.00") : "none") + " " + (pass ? "PASS" : "FAIL"));
            }
            // (d) instruments
            foreach (var kv in _scTip) Debug.Log(head + "tip step='" + step + "' tool='" + kv.Key + "' deepest_mm=" + (kv.Value * 1000f).ToString("0.00") + " " + (kv.Value <= SelfCheckLimit ? "PASS" : "FAIL"));
            _scTip.Clear();
            // (c) the bag, now
            Debug.Log(head + "bag step='" + step + "' bagged_particles=" + BaggedNow + " INFO");
        }
    }
}

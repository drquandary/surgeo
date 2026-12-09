using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A mesh that more than one MeshBlend moves (the lining with -surgeo-data-moves-embed 1: the gas's blend, then a case move's blend that
    /// takes it from its shape before the move to the shape as built). The blends do not write this filter (MeshBlend.Apply leaves it to
    /// this component); this writes the sum: the first blend's From plus every blend's weight times its (To - From), as the world adds the
    /// blends' moves of its particles. Written when a weight changes (LateUpdate, before WallDent). The written mesh is always the same
    /// Mesh object, so the wall dent that holds the lining (needle and port dents, OrganGive's push) is told each new shape
    /// (WallDent.BaseRewritten): it saw only another mesh put on the filter, and drew its dents over the lining's shape before the gas for
    /// the whole of run N2 (the scope saw a smooth orange sheet lying on the bowel; the lining wrapped the hilum at 51 % of still 09).
    /// Made by the scene builder only (FullBodySurgerySceneBuilder.MoveEmbed.cs); without it nothing changes.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Stacked Blend")]
    [DefaultExecutionOrder(200)]
    public sealed class StackedBlend : MonoBehaviour
    {
        public List<MeshBlend> Blends = new List<MeshBlend>();

        static readonly Dictionary<MeshFilter, StackedBlend> s_Owned = new Dictionary<MeshFilter, StackedBlend>();

        /// <summary>True when a StackedBlend writes this filter (MeshBlend.Apply then leaves it).</summary>
        public static bool Owns(MeshFilter f) => s_Owned.Count > 0 && f != null && s_Owned.TryGetValue(f, out StackedBlend s) && s != null && s.isActiveAndEnabled;

        MeshFilter _f;
        Mesh _work;
        Vector3[] _base, _baseN, _v, _n;
        readonly List<Vector3[]> _d = new List<Vector3[]>(), _dn = new List<Vector3[]>();
        readonly List<MeshBlend> _used = new List<MeshBlend>();
        float[] _applied;
        Bounds _bounds;
        bool _logged;
        WallDent _dent;
        bool _dentLooked;
        int _rebased, _rebasedTold, _quiet;

        void OnEnable()
        {
            _f = GetComponent<MeshFilter>();
            if (_f == null) return;
            s_Owned[_f] = this;
            Write(true);
        }

        void OnDisable()
        {
            if (_f != null && s_Owned.TryGetValue(_f, out StackedBlend s) && s == this) s_Owned.Remove(_f);
        }

        void OnDestroy()
        {
            if (_work != null) { Destroy(_work); _work = null; }
        }

        bool Prepare()
        {
            if (_base != null) return true;
            _used.Clear(); _d.Clear(); _dn.Clear();
            Mesh first = null;
            foreach (MeshBlend b in Blends)
            {
                if (b == null) continue;
                foreach (MeshBlend.Entry e in b.Entries)
                {
                    if (e.Filter != _f || e.From == null || e.To == null || !e.From.isReadable || !e.To.isReadable) continue;
                    Vector3[] fv = e.From.vertices, tv = e.To.vertices;
                    if (fv.Length != tv.Length || (first != null && fv.Length != first.vertexCount)) { Debug.LogWarning("[Surgeo] stacked-blend: '" + name + "' in blend '" + b.Label + "': other vertices than the first blend's; left out."); continue; }
                    Vector3[] fn = e.From.normals, tn = e.To.normals;
                    if (first == null)
                    {
                        first = e.From;
                        _base = fv; _baseN = fn != null && fn.Length == fv.Length ? fn : null;
                        _bounds = e.From.bounds;
                    }
                    var d = new Vector3[fv.Length];
                    for (int i = 0; i < d.Length; i++) d[i] = tv[i] - fv[i];
                    Vector3[] dn = null;
                    if (_baseN != null && fn != null && tn != null && fn.Length == fv.Length && tn.Length == fv.Length)
                    {
                        dn = new Vector3[fv.Length];
                        for (int i = 0; i < dn.Length; i++) dn[i] = tn[i] - fn[i];
                    }
                    _bounds.Encapsulate(e.From.bounds); _bounds.Encapsulate(e.To.bounds);
                    _used.Add(b); _d.Add(d); _dn.Add(dn);
                    break;
                }
            }
            if (first == null) { Debug.LogWarning("[Surgeo] stacked-blend: '" + name + "': no readable blend entry moves it; it is left to its blends."); enabled = false; return false; }
            _work = Instantiate(first);
            _work.name = first.name + " (stacked)";
            _work.MarkDynamic();
            _v = new Vector3[_base.Length];
            _n = _baseN != null ? new Vector3[_base.Length] : null;
            _applied = new float[_used.Count];
            for (int k = 0; k < _applied.Length; k++) _applied[k] = -1f;
            if (!_logged)
            {
                _logged = true;
                var labels = new List<string>();
                foreach (MeshBlend b in _used) labels.Add(b.Label);
                Debug.Log("[Surgeo] stacked-blend: '" + name + "' is written as the sum of " + _used.Count + " blends (" + string.Join(", ", labels) + "), " + _base.Length + " vertices.");
            }
            return true;
        }

        void LateUpdate()
        {
            Write(false);
            // one line a move (the gas, a case move) once its weights have stood still a second: how often the wall dent was told
            if (_rebased == _rebasedTold) return;
            if (++_quiet < 30) return;
            Debug.Log("[Surgeo] stacked-blend: '" + name + "': the wall dent on it took the new shape " + (_rebased - _rebasedTold) + " times (" + _rebased + " in all; weights now " + WeightsText() + ").");
            _rebasedTold = _rebased;
        }

        string WeightsText()
        {
            var parts = new List<string>();
            foreach (MeshBlend b in _used) if (b != null) parts.Add(b.Label + " " + b.Weight.ToString("0.00"));
            return string.Join(", ", parts);
        }

        /// <summary>The wall dent that works on this filter, if any (found once).</summary>
        WallDent Dent()
        {
            if (_dentLooked) return _dent;
            _dentLooked = true;
            foreach (WallDent d in FindObjectsByType<WallDent>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (d != null && d.Targets.Contains(_f)) { _dent = d; break; }
            Debug.Log("[Surgeo] stacked-blend: '" + name + "': " + (_dent != null ? "the wall dent '" + _dent.name + "' works on it: it is told each new shape (its dents and pushes are drawn on the shape now, not the one they began on)." : "no wall dent works on it."));
            return _dent;
        }

        void Write(bool force)
        {
            if (_f == null || !Prepare()) return;
            bool changed = force;
            for (int k = 0; k < _used.Count; k++) if (_used[k] != null && !Mathf.Approximately(_used[k].Weight, _applied[k])) changed = true;
            if (!changed) return;
            System.Array.Copy(_base, _v, _base.Length);
            if (_n != null) System.Array.Copy(_baseN, _n, _baseN.Length);
            for (int k = 0; k < _used.Count; k++)
            {
                float w = _used[k] != null ? Mathf.Clamp01(_used[k].Weight) : 0f;
                _applied[k] = w;
                if (w <= 0f) continue;
                Vector3[] d = _d[k], dn = _dn[k];
                for (int i = 0; i < _v.Length; i++) _v[i] += d[i] * w;
                if (_n != null && dn != null) for (int i = 0; i < _n.Length; i++) _n[i] += dn[i] * w;
            }
            _work.SetVertices(_v);
            if (_n != null)
            {
                for (int i = 0; i < _n.Length; i++) _n[i] = _n[i].normalized;
                _work.SetNormals(_n);
            }
            _work.bounds = _bounds;
            MeshBlend.Wrote(_work);
            if (_f.sharedMesh != _work) _f.sharedMesh = _work;
            WallDent dent = Application.isPlaying && !force ? Dent() : null;      // not at OnEnable (scene load: no dent yet, the wall dent maybe not found yet)
            if (dent != null && dent.BaseRewritten(_f, _work)) { _rebased++; _quiet = 0; }
        }
    }
}

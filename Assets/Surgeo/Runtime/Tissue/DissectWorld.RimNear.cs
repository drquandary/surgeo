using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    // -surgeo-dissect-world-rim-near-mm D (default 0: off): the rims pinned on the wall (a data tissue's root pins, an old body's
    // SheetAnchors with nothing to follow) go with the lining's blend only where the lining is within D mm of them (its nearest vertex as
    // built, as before). Farther, a rim goes with the nearest vertex within D mm of the blend's OTHER static meshes (the structure the
    // root goes on into: the vessel or duct it leaves), and with nothing when none is that near (the blend leaves that place where it is).
    //
    // Why: before, each rim went with the lining's NEAREST vertex wherever it was. With the scene's -surgeo-lining-uncover-mm the lining
    // is no longer wrapped round the covered structures near the case's tissues, so the nearest lining vertex to a root may lie 10 to
    // 20 mm away, on a part of the lining a move carries far (liver_lift takes the lining near the lifted liver up to 35 mm); a rim
    // following it would be dragged off its root. Off, nothing here runs.
    public sealed partial class DissectWorld
    {
        static readonly float RimNearM = Mathf.Max(0f, Arg("-surgeo-dissect-world-rim-near-mm", 0f)) * 0.001f;

        int _rimNearParent, _rimNearStay;
        readonly Dictionary<MeshFilter, (Vector3[] from, Vector3[] to, Bounds box)> _rimNearCache = new Dictionary<MeshFilter, (Vector3[], Vector3[], Bounds)>();      // per blend (cleared by RimNearNote)

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RimNearAnnounce()
        {
            if (RimNearM > 0f)
                Debug.Log("[Surgeo] rim-near on (-surgeo-dissect-world-rim-near-mm " + (RimNearM * 1000f).ToString("0.#") + "): a rim pinned on the wall goes with the lining's blend only where the lining is within " +
                          (RimNearM * 1000f).ToString("0.#") + " mm of it; else with the nearest vertex of the blend's other static meshes within that (the structure it goes on into), else it stays.");
        }

        /// <summary>A rim's move in the blend when the lining is not near it: the blend's move at the nearest vertex of its other entries within RimNearM, else none.</summary>
        Vector3 RimNearMove(MeshBlend bl, MeshFilter lining, Vector3 p)
        {
            float best = RimNearM * RimNearM;
            Vector3 move = Vector3.zero;
            bool found = false;
            foreach (MeshBlend.Entry e in bl.Entries)
            {
                if (e.Filter == null || e.Filter == lining || e.From == null || e.To == null) continue;
                {
                    // the mesh's box first (its local bounds' corners in the world), so a far mesh's vertices are never read
                    Bounds lb = e.From.bounds; Matrix4x4 lm = e.Filter.transform.localToWorldMatrix;
                    var wb = new Bounds(lm.MultiplyPoint3x4(lb.min), Vector3.zero);
                    for (int k = 1; k < 8; k++) wb.Encapsulate(lm.MultiplyPoint3x4(new Vector3((k & 1) == 0 ? lb.min.x : lb.max.x, (k & 2) == 0 ? lb.min.y : lb.max.y, (k & 4) == 0 ? lb.min.z : lb.max.z)));
                    if (wb.SqrDistance(p) > best) continue;
                }
                if (!_rimNearCache.TryGetValue(e.Filter, out var c))
                {
                    c = (null, null, default);
                    if (e.From.isReadable && e.To.isReadable)
                    {
                        Vector3[] f = e.From.vertices, t = e.To.vertices;
                        if (f.Length == t.Length && f.Length > 0)
                        {
                            Matrix4x4 m = e.Filter.transform.localToWorldMatrix;
                            var fw = new Vector3[f.Length]; var dw = new Vector3[f.Length];
                            var box = new Bounds(m.MultiplyPoint3x4(f[0]), Vector3.zero);
                            for (int v = 0; v < f.Length; v++) { fw[v] = m.MultiplyPoint3x4(f[v]); dw[v] = m.MultiplyVector(t[v] - f[v]); box.Encapsulate(fw[v]); }
                            c = (fw, dw, box);
                        }
                    }
                    _rimNearCache[e.Filter] = c;
                }
                if (c.from == null || c.box.SqrDistance(p) > best) continue;
                for (int v = 0; v < c.from.Length; v++)
                {
                    float dd = (c.from[v] - p).sqrMagnitude;
                    if (dd < best) { best = dd; move = c.to[v]; found = true; }
                }
            }
            if (found) _rimNearParent++; else _rimNearStay++;
            return move;
        }

        /// <summary>For the "rims pinned on the wall" line, per blend: how the rims went (and the counts reset); "" when off.</summary>
        string RimNearNote()
        {
            if (RimNearM <= 0f) return "";
            string s = "; rim-near " + (RimNearM * 1000f).ToString("0.#") + " mm: " + (_rimNearParent + _rimNearStay) + " rim particles had no lining that near (" + _rimNearParent + " go with a static part of the blend, " + _rimNearStay + " stay)";
            _rimNearParent = _rimNearStay = 0;
            _rimNearCache.Clear();
            return s;
        }
    }
}

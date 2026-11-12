using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // The CT patient's own tissue colours on the dissect world's splats (-surgeo-dissect-world-ct CASE): each splat takes
    // the colour of the CT tissue at its rest place (the surface ones, the tissue just inside; the insides and the faces a
    // cut bares, the tissue where they are), drawn as a tint of the organ's material (_SurgeoSplat 2 with _SurgeoTint).
    // Kept in its own file: the solver file only calls CtBuild, CtBind, CtSkinParams, CtFlush, CtDraw and CtRelease.
    public sealed partial class DissectWorld
    {
        readonly Dictionary<Organ, CtWorldColours> _ct = new Dictionary<Organ, CtWorldColours>();
        uint[] _splatColA;
        ComputeBuffer _gSplatCol;

        /// <summary>After the splats are made: each CT organ's volume fitted on its mesh, and every splat's colour.</summary>
        void CtBuild()
        {
            _ct.Clear();
            int n = _splatsA != null ? _splatsA.Length : 0;
            _splatColA = new uint[Mathf.Max(1, n)];
            for (int i = 0; i < _splatColA.Length; i++) _splatColA[i] = 0xFFFFFFFFu;
            if (CtWorldColours.On)
            {
                int coloured = 0, organs = 0;
                foreach (Organ o in _organs)
                {
                    if (o.Lining || o.V == null || o.SplatCount == 0) continue;
                    var local = new Vector3[o.V.Length];
                    for (int v = 0; v < local.Length; v++) local[v] = o.ToLocal.MultiplyPoint3x4(o.V[v]);
                    Color baseC = Color.white;
                    Material m0 = o.Renderer != null && o.Renderer.sharedMaterials.Length > 0 ? o.Renderer.sharedMaterials[0] : null;
                    if (m0 != null && m0.HasProperty("_BaseColor")) baseC = m0.GetColor("_BaseColor");
                    CtWorldColours c = CtWorldColours.For(o.Name, local, baseC);
                    if (c == null) continue;
                    _ct[o] = c; organs++;
                    for (int i = o.SplatFirst, e = o.SplatFirst + o.SplatCount; i < e; i++) { CtColour(o, c, i); coloured++; }
                }
                Debug.Log("[Surgeo] Dissect world CT: " + organs + " organs take the CT's colours (" + coloured + " splats).");
            }
            _gSplatCol = new ComputeBuffer(_splatColA.Length, 4);
            _gSplatCol.SetData(_splatColA);
        }

        void CtColour(Organ o, CtWorldColours c, int i)
        {
            WSplat s = _splatsA[i];
            // every splat gets its colour (run cw4b: splats whose first particle slots were empty kept a plain white, which
            // the tint's gain blew out into white patches on the gall bladder)
            bool spare = o.SpareCount > 0 && i >= o.SpareFirst && i < o.SpareFirst + o.SpareCount;
            bool surface = !spare;      // the insides too (run cw3: inside splats poking through the skin showed bile and vessels as patches); only the faces a cut bares show the tissue there
            _splatColA[i] = c.ColourAt(o.ToLocal.MultiplyPoint3x4(s.Rest), o.ToLocal.MultiplyVector(s.N), surface);
        }

        void CtBind(CommandBuffer cmd, ComputeShader cs)
        {
            if (_gSplatCol != null) cmd.SetComputeBufferParam(cs, _kSkin, "_SplatCol", _gSplatCol);
        }

        void CtSkinParams(CommandBuffer cmd, ComputeShader cs, Organ o)
        {
            cmd.SetComputeIntParam(cs, "_UseCol", _ct.ContainsKey(o) ? 1 : 0);
        }

        /// <summary>The colours of splats a cut changed (the faces it bares take the tissue where they lie).</summary>
        void CtFlush(int first, int count)
        {
            if (_ct.Count == 0 || _gSplatCol == null) return;
            for (int i = first; i < first + count; i++)
            {
                Organ o = OrganOfSplat(i);
                if (o != null && _ct.TryGetValue(o, out CtWorldColours c)) CtColour(o, c, i);
            }
            _gSplatCol.SetData(_splatColA, first, first, count);
        }

        Organ OrganOfSplat(int i)
        {
            foreach (Organ o in _organs) if (i >= o.SplatFirst && i < o.SplatFirst + o.SplatCount) return o;
            return null;
        }

        void CtDraw(Organ o, MeshRenderer mr)
        {
            if (!_ct.TryGetValue(o, out CtWorldColours c)) return;
            var block = new MaterialPropertyBlock();
            if (mr.HasPropertyBlock()) mr.GetPropertyBlock(block);
            block.SetFloat("_SurgeoSplat", 2f);
            block.SetVector("_SurgeoTint", new Vector4(1f, c.Gain, 0f, 0f));
            mr.SetPropertyBlock(block);
        }

        void CtRelease()
        {
            _gSplatCol?.Release(); _gSplatCol = null; _ct.Clear();
        }
    }
}

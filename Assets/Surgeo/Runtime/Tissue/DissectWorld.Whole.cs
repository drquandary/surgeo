using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // -surgeo-dissect-world-whole W (default 0: off, the solver is as it was).
    //
    // The paper's component shape term, which the port left out. In the paper every connected piece of tissue has one best
    // fit of its own (xpbd_3d_component_shape_update_cs.glsl: A = Apq Aqq^-1, F = beta A + (1 - beta) R about the piece's
    // mean), and that fit's place for a particle is one more goal among its blocks' (the component part of
    // xpbd_3d_lsm_compact_skinning_update_cs.glsl: g_e += a_c (Fc (rest - r_mean) + x_mean), w_sum += a_c). Its demos run
    // it at a_c 0.01 to 0.1, and bone at 10000 times that.
    //
    // Why it matters here (the pull bench, 2026-12-17): with blocks alone a pull is passed on only from block to block.
    // Held at 30 particles and drawn 57 mm, the gall bladder gave way round the hold: 64 % of the move 2.5 mm from the
    // hold, 9 % at 20 to 40 mm, 1 % beyond, and the liver it lies on moved 6 mm. That is the answer a soft solid gives
    // to a small grip, at rest, whatever the passes; freeing the liver's pins did not change it. The whole-piece fit is
    // the part of the method that lets a pull reach across an organ and brings a piece back to its shape when let go.
    //
    // Which organs, by rule (no names): a tissue the surgeon works on that lies on the coarse lattice (a solid organ)
    // takes W. A thin tissue on the fine lattice (a vessel, a duct, a fold) takes none: those are divided, and a piece
    // here is still a whole organ, since the paper's pieces after a cut (its connected components) are not ported. For
    // the same reason an organ that is cut loses the term from that step, and the log says so. A static organ's free
    // particles in the world take -surgeo-dissect-world-whole-static (default 0).
    //
    // -surgeo-dissect-world-whole-beta B: the fit's share of stretch (default: the blocks' beta).
    public sealed partial class DissectWorld
    {
        static readonly float WholeW = Mathf.Max(0f, Arg("-surgeo-dissect-world-whole", 0f));
        static readonly float WholeStaticW = Mathf.Max(0f, Arg("-surgeo-dissect-world-whole-static", 0f));
        static readonly string WholeBetaRaw = SurgeoCommandLine.RawValue("-surgeo-dissect-world-whole-beta");
        /// <summary>True when the whole-piece term is asked for.</summary>
        public static bool WholeAsked => WholeW > 0f || WholeStaticW > 0f;

        ComputeBuffer _gWholeRest, _gWholeAcc, _gWholeFit;
        int _kWholeSum = -1, _kWholeFit = -1, _wholeOrgans, _wholeLive;
        Vector4[] _wholeRest;
        bool _wholeBuilt;

        float WholeBeta()
        {
            if (!string.IsNullOrEmpty(WholeBetaRaw) && float.TryParse(WholeBetaRaw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float b))
                return Mathf.Clamp01(b);
            return _beta;
        }

        // Each organ's rest mean, inverse rest moment, particle count and weight, from the particles as built.
        void WholeBuild(int nodes)
        {
            _wholeBuilt = true;
            int oc = WholeAsked ? Mathf.Max(1, _organs.Count) : 1;
            _wholeOrgans = oc; _wholeLive = 0;
            _wholeRest = new Vector4[oc * 4];
            var fit = new Vector4[oc * 4];
            for (int o = 0; o < oc; o++)
            {
                fit[o * 4 + 0] = new Vector4(1f, 0f, 0f, 0f); fit[o * 4 + 1] = new Vector4(0f, 1f, 0f, 0f); fit[o * 4 + 2] = new Vector4(0f, 0f, 1f, 0f);
                fit[o * 4 + 3] = new Vector4(0f, 0f, 0f, 1f);
            }
            var how = new StringBuilder();
            if (WholeAsked && _info != null && _rest != null)
            {
                int n = Mathf.Min(nodes, Mathf.Min(_info.Length, _rest.Length));
                var count = new int[oc]; var mean = new double[oc * 3]; var mom = new double[oc * 9]; var far = new double[oc];
                for (int a = 0; a < n; a++)
                {
                    int o = (_info[a] >> 16) & 0xFFF;
                    if (o >= oc) continue;
                    count[o]++; mean[o * 3] += _rest[a].x; mean[o * 3 + 1] += _rest[a].y; mean[o * 3 + 2] += _rest[a].z;
                }
                for (int o = 0; o < oc; o++) if (count[o] > 0) { mean[o * 3] /= count[o]; mean[o * 3 + 1] /= count[o]; mean[o * 3 + 2] /= count[o]; }
                for (int a = 0; a < n; a++)
                {
                    int o = (_info[a] >> 16) & 0xFFF;
                    if (o >= oc) continue;
                    double dx = _rest[a].x - mean[o * 3], dy = _rest[a].y - mean[o * 3 + 1], dz = _rest[a].z - mean[o * 3 + 2];
                    mom[o * 9 + 0] += dx * dx; mom[o * 9 + 1] += dx * dy; mom[o * 9 + 2] += dx * dz;
                    mom[o * 9 + 4] += dy * dy; mom[o * 9 + 5] += dy * dz; mom[o * 9 + 8] += dz * dz;
                    far[o] = System.Math.Max(far[o], System.Math.Max(System.Math.Abs(dx), System.Math.Max(System.Math.Abs(dy), System.Math.Abs(dz))));
                }
                for (int o = 0; o < oc; o++)
                {
                    Organ org = _organs[o];
                    float w = org.Lining || org.Fine ? 0f : org.IsTissue ? WholeW : WholeStaticW;
                    if (w <= 0f || count[o] < 64) continue;
                    double a00 = mom[o * 9], a01 = mom[o * 9 + 1], a02 = mom[o * 9 + 2], a11 = mom[o * 9 + 4], a12 = mom[o * 9 + 5], a22 = mom[o * 9 + 8];
                    double c00 = a11 * a22 - a12 * a12, c01 = a02 * a12 - a01 * a22, c02 = a01 * a12 - a02 * a11;
                    double det = a00 * c00 + a01 * c01 + a02 * c02;
                    double scale = a00 + a11 + a22;
                    if (!(det > 1e-9 * scale * scale * scale))
                    {
                        how.Append(" '").Append(org.Name).Append("' none (its rest shape is flat: no fit);");
                        continue;
                    }
                    double c11 = a00 * a22 - a02 * a02, c12 = a01 * a02 - a00 * a12, c22 = a00 * a11 - a01 * a01;
                    // the inverse is symmetric: its columns
                    _wholeRest[o * 4 + 0] = new Vector4((float)(c00 / det), (float)(c01 / det), (float)(c02 / det), (float)mean[o * 3]);
                    _wholeRest[o * 4 + 1] = new Vector4((float)(c01 / det), (float)(c11 / det), (float)(c12 / det), (float)mean[o * 3 + 1]);
                    _wholeRest[o * 4 + 2] = new Vector4((float)(c02 / det), (float)(c12 / det), (float)(c22 / det), (float)mean[o * 3 + 2]);
                    // fixed point: a move is kept under 0.25 m (WholeSum), so the sums stay under 2^30
                    double su = 1073741824.0 / (count[o] * 0.25), sm = 1073741824.0 / (count[o] * 0.25 * System.Math.Max(1e-3, far[o]));
                    _wholeRest[o * 4 + 3] = new Vector4(count[o], w, (float)su, (float)sm);
                    fit[o * 4 + 0].w = (float)mean[o * 3]; fit[o * 4 + 1].w = (float)mean[o * 3 + 1]; fit[o * 4 + 2].w = (float)mean[o * 3 + 2];
                    _wholeLive++;
                    how.Append(" '").Append(org.Name).Append("' ").Append(count[o]).Append(" particles at ").Append(w.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
                }
            }
            _gWholeRest?.Release(); _gWholeAcc?.Release(); _gWholeFit?.Release();
            _gWholeRest = new ComputeBuffer(oc * 4, 16); _gWholeRest.SetData(_wholeRest);
            _gWholeAcc = new ComputeBuffer(oc * 12, 4); _gWholeAcc.SetData(new int[oc * 12]);
            _gWholeFit = new ComputeBuffer(oc * 4, 16); _gWholeFit.SetData(fit);
            if (_kWholeSum < 0) { _kWholeSum = _cs.FindKernel("WholeSum"); _kWholeFit = _cs.FindKernel("WholeFit"); }
            if (WholeAsked)
                Debug.Log("[Surgeo] Dissect world: whole-piece term (the paper's component shape; -surgeo-dissect-world-whole " + WholeW.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                    + ", static " + WholeStaticW.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + ", beta " + WholeBeta().ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                    + "): " + _wholeLive + " organs take it:" + (how.Length > 0 ? how.ToString() : " none.") + " Thin tissues on the fine lattice and the lining take none.");
        }

        // The buffers are bound every step, on or off (Goal names them); off, they are one organ of zeros and Goal skips them.
        void WholeBind(CommandBuffer cmd, ComputeShader cs, int nodes)
        {
            if (!_wholeBuilt || _gWholeRest == null) WholeBuild(nodes);
            cmd.SetComputeIntParam(cs, "_WholeOn", _wholeLive > 0 ? 1 : 0);
            cmd.SetComputeIntParam(cs, "_WholeOrgans", _wholeOrgans);
            cmd.SetComputeFloatParam(cs, "_WholeBeta", WholeBeta());
            cmd.SetComputeBufferParam(cs, _kGoal, "_WholeRest", _gWholeRest); cmd.SetComputeBufferParam(cs, _kGoal, "_WholeFitRead", _gWholeFit);
            cmd.SetComputeBufferParam(cs, _kWholeSum, "_WholeRest", _gWholeRest); cmd.SetComputeBufferParam(cs, _kWholeSum, "_WholeAcc", _gWholeAcc);
            cmd.SetComputeBufferParam(cs, _kWholeSum, "_X", _gX); cmd.SetComputeBufferParam(cs, _kWholeSum, "_Rest", _gRest); cmd.SetComputeBufferParam(cs, _kWholeSum, "_Info", _gInfo);
            cmd.SetComputeBufferParam(cs, _kWholeFit, "_WholeRest", _gWholeRest); cmd.SetComputeBufferParam(cs, _kWholeFit, "_WholeAcc", _gWholeAcc);
            cmd.SetComputeBufferParam(cs, _kWholeFit, "_WholeFitOut", _gWholeFit);
        }

        // Before a pass of Goal over all particles: the pieces' sums and fits for the places as they are now.
        void WholeDispatch(CommandBuffer cmd, ComputeShader cs, int nodeGroups)
        {
            if (_wholeLive <= 0) return;
            cmd.DispatchCompute(cs, _kWholeSum, nodeGroups, 1, 1);
            cmd.DispatchCompute(cs, _kWholeFit, _wholeOrgans, 1, 1);
        }

        // A blade has cut this organ: one fit can no longer stand for it (two pieces would be drawn to one shape), and the
        // pieces are not told apart yet, so the organ goes on without the term. Said in the log, once.
        void WholeNoteCut(int organ)
        {
            if (_wholeLive <= 0 || _wholeRest == null || organ < 0 || organ >= _wholeOrgans || _wholeRest[organ * 4 + 3].y <= 0f) return;
            _wholeRest[organ * 4 + 3].y = 0f; _wholeLive--;
            if (_gWholeRest != null) _gWholeRest.SetData(_wholeRest);
            Debug.Log("[Surgeo] Dissect world: whole-piece term off for '" + _organs[organ].Name + "' from step " + _step
                + ": it has been cut, and its pieces are not told apart yet (the paper's connected components are not ported). " + _wholeLive + " organs still take it.");
        }

        void WholeRelease()
        {
            _gWholeRest?.Release(); _gWholeRest = null; _gWholeAcc?.Release(); _gWholeAcc = null; _gWholeFit?.Release(); _gWholeFit = null;
            _wholeBuilt = false; _wholeLive = 0;
        }
    }
}

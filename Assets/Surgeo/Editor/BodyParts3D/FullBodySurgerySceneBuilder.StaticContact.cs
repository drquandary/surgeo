using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Processing;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// "-surgeo-static-contact 1" (scene build; default off): after the organ blends are made, the overlap a blend's MOTION makes between a
    /// part it moves and a part it does not is taken out by a rigid offset of one of them, applied to the blend's endpoints (review PI_CLIP.md
    /// 2.3 / 3.3). Overlap there at rest is not counted (each vertex's depth at rest is its baseline); -surgeo-static-depenetrate takes that.
    ///
    ///  * Who moves: a case move (the liver lift: a placed, kinematic move; the world liver's particles are held on it and give to nothing,
    ///    DissectWorld.FollowMoves.cs) pushes: the part it runs into takes a rigid offset and joins that move's blend (From its rest, To its
    ///    rest plus the offset), so it gives way as the move plays. N1: the lifted liver in the static oesophagus and portal trunks (log 1988,
    ///    2267). The table's tilt (a slide) gives: the slid part's To takes the offset (N1: the colon into the right kidney 7.6 mm, the
    ///    stomach into the pancreas 6.0 mm).
    ///  * The offset: up to 5 rounds, the deepest motion-made vertex (its depth in the other in the final shape less its depth at rest, over
    ///    1 mm) is moved out along the other's depth gradient by that depth plus 0.5 mm; at most 25 mm in all.
    ///  * Contact-connected neighbours: a part that took an offset from a case move carries the parts it then runs into (that were not in it
    ///    by more at rest) with the same offset, one ring (a common slide), so it is not pushed into its own neighbour.
    ///  * Vessels and ducts take part only as parts a case move pushes; parts a blend already moves are not given a second motion.
    /// The new shapes go to the blends' entries as new mesh assets (FullBodySurgerySceneBuilder.StaticDepenetrate.cs writes them); the lining
    /// is built after this, from the blends' final shapes; StaticSolid re-merges a moved static organ from its blended mesh at run time.
    /// </summary>
    public static partial class FullBodySurgerySceneBuilder
    {
        internal static readonly bool LapStaticContact = SurgeoCommandLine.RawValue("-surgeo-static-contact") == "1";
        const float ContactMax = 0.025f, ContactPad = 0.03f;

        sealed class DepenField { public VoxelSpace S; public float[] Fin, Rest; }

        /// <summary>The strong part's depth (chamfer, 0 outside) in its final and its rest shape over the box; null when no vertex of y lies in it.</summary>
        static DepenField ContactField(DepenPart strong, Vector3[] yFinal, Bounds box)
        {
            box.Expand(2f * ContactPad);
            var s = VoxelSpace.Around(CoreConvert.ToVec3(box.min), CoreConvert.ToVec3(box.max), DepenVoxel, 2);
            if ((long)s.Nx * s.Ny * s.Nz > 20_000_000L) return null;
            var inFin = new bool[s.Count];
            MeshVoxels.MarkInside(EmbedVec(strong.Final), strong.Tris, s, inFin, null, 0, out _);
            int hit = 0;
            foreach (Vector3 v in yFinal) { int k = s.IndexOf(CoreConvert.ToVec3(v)); if (k >= 0 && inFin[k]) hit++; }
            if (hit == 0) return null;
            var outFin = new bool[s.Count];
            for (int i = 0; i < outFin.Length; i++) outFin[i] = !inFin[i];
            var f = new DepenField { S = s, Fin = EmbedChamfer(s, outFin) };
            if (ReferenceEquals(strong.Final, strong.Rest)) f.Rest = f.Fin;
            else
            {
                var inRest = new bool[s.Count];
                MeshVoxels.MarkInside(EmbedVec(strong.Rest), strong.Tris, s, inRest, null, 0, out _);
                for (int i = 0; i < inRest.Length; i++) inRest[i] = !inRest[i];
                f.Rest = EmbedChamfer(s, inRest);
            }
            return f;
        }

        /// <summary>The rigid offset that takes y's motion-made overlap with the field's part out; most: the deepest such overlap before (m).</summary>
        static Vector3 ContactOffset(DepenField f, Vector3[] yRest, Vector3[] yFinal, out float most, out float left)
        {
            Vector3 t = Vector3.zero; most = 0f; left = 0f;
            float e = DepenVoxel;
            float Df(Vector3 p) => EmbedSample(f.S, f.Fin, CoreConvert.ToVec3(p), 0f);
            var baseD = new float[yRest.Length];
            for (int i = 0; i < yRest.Length; i++) baseD[i] = EmbedSample(f.S, f.Rest, CoreConvert.ToVec3(yRest[i]), 0f);
            for (int round = 0; round < 5; round++)
            {
                int worst = -1; float wx = DepenMin;
                for (int i = 0; i < yFinal.Length; i++)
                {
                    float x = Df(yFinal[i] + t) - baseD[i];
                    if (x > wx) { wx = x; worst = i; }
                }
                if (round == 0) most = worst >= 0 ? wx : 0f;
                left = worst >= 0 ? wx : 0f;
                if (worst < 0) break;
                Vector3 p = yFinal[worst] + t;
                Vector3 g = new Vector3(Df(p + new Vector3(e, 0, 0)) - Df(p - new Vector3(e, 0, 0)), Df(p + new Vector3(0, e, 0)) - Df(p - new Vector3(0, e, 0)), Df(p + new Vector3(0, 0, e)) - Df(p - new Vector3(0, 0, e)));
                if (g.sqrMagnitude < 1e-12f) break;
                t -= g.normalized * (wx + DepenMargin);
                if (t.magnitude > ContactMax) { t = t.normalized * ContactMax; break; }
            }
            return t;
        }

        static void StaticContact(List<DepenPart> parts, List<MeshBlend> blends, List<MeshBlend> placedMoves, List<(float mm, string line)> said)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Debug.Log("[Surgeo] static-contact: on (-surgeo-static-contact 1): the overlap a blend's motion makes is taken out by rigid offsets on the blends' endpoints (a case move pushes, the tilt gives).");
            int given = 0, carried = 0;
            var lines = new List<string>();
            foreach (MeshBlend b in blends)
            {
                if (b == null) continue;
                bool placed = placedMoves != null && placedMoves.Contains(b);
                var movers = parts.FindAll(p => p.Blend == b && p.Moved && !p.Vessel);
                if (movers.Count == 0) continue;
                foreach (DepenPart m in movers)
                {
                    Bounds mb = DepenBounds(m.Final);
                    foreach (DepenPart s in parts)
                    {
                        if (s == m || s.Moved) continue;      // a part a blend moves gets no second motion
                        if (s.Vessel && !placed) continue;
                        Bounds sb = DepenBounds(s.Final);
                        Bounds grown = mb; grown.Expand(0.002f);
                        if (!grown.Intersects(sb)) continue;
                        Vector3 lo = Vector3.Max(mb.min, sb.min), hi = Vector3.Min(mb.max, sb.max);
                        var ov = new Bounds((lo + hi) * 0.5f, Vector3.Max(hi - lo, Vector3.zero));
                        if (placed)
                        {
                            // the move pushes: s takes the offset and joins its blend
                            DepenField f = ContactField(m, s.Final, ov);
                            if (f == null) continue;
                            Vector3 t = ContactOffset(f, s.Rest, s.Final, out float most, out float left);
                            if (t.sqrMagnitude < 1e-10f) continue;
                            var nv = new Vector3[s.Rest.Length];
                            for (int i = 0; i < nv.Length; i++) nv[i] = s.Rest[i] + t;
                            Vector3[] before = s.Final;
                            s.Final = nv; s.Blend = b; s.Entry = -1; s.Moved = true; s.FinalChanged = true;
                            given++;
                            said.Add((most * 1e3f, "contact: " + s.Part.Name + " gives way to " + m.Part.Name + " in '" + b.Label + "' by " + (t.magnitude * 1e3f).ToString("0.0") + " mm (was " + (most * 1e3f).ToString("0.0") + " mm in by the motion, " + (left * 1e3f).ToString("0.0") + " left)"));
                            // one ring of contact-connected neighbours: carried with the same offset when s now runs into them
                            foreach (DepenPart n in parts)
                            {
                                if (n == s || n == m || n.Moved || n.Vessel) continue;
                                Bounds nb = DepenBounds(n.Rest);
                                Bounds sg = DepenBounds(s.Final); sg.Expand(0.002f);
                                if (!sg.Intersects(nb)) continue;
                                Vector3 lo2 = Vector3.Max(sg.min, nb.min), hi2 = Vector3.Min(sg.max, nb.max);
                                var ov2 = new Bounds((lo2 + hi2) * 0.5f, Vector3.Max(hi2 - lo2, Vector3.zero));
                                // s as the strong part: its final shape (moved) against its rest (before)
                                var sTmp = new DepenPart { Final = s.Final, Rest = before, Tris = s.Tris };
                                DepenField f2 = ContactField(sTmp, n.Rest, ov2);
                                if (f2 == null) continue;
                                ContactOffset(f2, n.Rest, n.Rest, out float nm, out _);
                                if (nm <= DepenMin) continue;
                                var cv = new Vector3[n.Rest.Length];
                                for (int i = 0; i < cv.Length; i++) cv[i] = n.Rest[i] + t;
                                n.Final = cv; n.Blend = b; n.Entry = -1; n.Moved = true; n.FinalChanged = true;
                                carried++;
                                said.Add((nm * 1e3f, "contact: " + n.Part.Name + " slides with " + s.Part.Name + " (" + (t.magnitude * 1e3f).ToString("0.0") + " mm, it would be " + (nm * 1e3f).ToString("0.0") + " mm in)"));
                            }
                        }
                        else
                        {
                            // the slide gives: m's final shape takes the offset out of s
                            DepenField f = ContactField(s, m.Final, ov);
                            if (f == null) continue;
                            Vector3 t = ContactOffset(f, m.Rest, m.Final, out float most, out float left);
                            if (t.sqrMagnitude < 1e-10f) continue;
                            for (int i = 0; i < m.Final.Length; i++) m.Final[i] += t;
                            m.FinalChanged = true;
                            mb = DepenBounds(m.Final);
                            given++;
                            said.Add((most * 1e3f, "contact: " + m.Part.Name + " ('" + b.Label + "') gives way to " + s.Part.Name + " by " + (t.magnitude * 1e3f).ToString("0.0") + " mm (was " + (most * 1e3f).ToString("0.0") + " mm in by the motion, " + (left * 1e3f).ToString("0.0") + " left)"));
                        }
                    }
                }
            }
            Debug.Log("[Surgeo] static-contact: " + given + " rigid offsets, " + carried + " neighbours carried with them, in " + clock.ElapsedMilliseconds + " ms (the pairs are in the static-depenetrate/contact line's list).");
        }
    }
}

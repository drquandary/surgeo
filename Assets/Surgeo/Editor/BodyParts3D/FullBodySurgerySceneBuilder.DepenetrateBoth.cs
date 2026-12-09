using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Processing;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// "-surgeo-static-depenetrate-both 1" (scene build; default off; with -surgeo-static-depenetrate 1): the overlap clean-up looks both ways,
    /// and leaves the pieces of one structure nested.
    ///
    /// Why (run N2, 2026-12-09): the player drew the depenetrated meshes (the scene's MeshFilters and blends point at the Depenetrated assets),
    /// yet check (x) read the same pairs as deep as before. Offline on N2's own meshes: DepenPush moves only the YIELDING part's vertices out of
    /// the other; the other's vertices inside the yielder are never looked at. After the pass the yielder has no vertex in the other, but the
    /// other still lies inside the yielder (its surface was wrapped round the other's end or tip):
    ///   - pieces of one tube (the atlas cuts the jejunum and ileum into pieces of the same name that nest at their joints): FJ2610 in FJ2609
    ///     26 vertices, 8.5 mm deep before, 36 vertices, 9.5 mm after (FJ2609 in FJ2610: 29, 9.7 mm before, 0 after); the same for
    ///     FJ2608/FJ2609, FJ2618/FJ2619, FJ2579/FJ2580. The push flares the yielding piece's end round the other's: a lump at every joint.
    ///   - the tilt's stomach over the pancreas: no stomach vertex in the pancreas after the pass, 782 pancreas vertices inside the stomach's
    ///     final shape, up to 7.7 mm (check (x): 12.75 mm, motion-made, from the tilt on). The pancreas's tip went through the stomach's wall;
    ///     the wall's vertices were moved round the tip, the tip stayed in. The stomach WAS handled: its final shape took a rigid contact offset
    ///     of 9.8 mm (median of final - tilt) and 447 vertices were moved by the final pass, but the contact offset too measures only the
    ///     slid part's vertices in the other; the summary line names only the 16 deepest entries (all over 10.3 mm), so it was not listed.
    ///   Offline port of this pass on the same meshes: stomach/pancreas 782 pancreas vertices 7.7 mm in -> 537 at 1.6 mm (1378 stomach
    ///   vertices moved, at most 9.9 mm); FJ2618/FJ2619 51 at 8.6 mm -> 17 at 3.8 mm (nested pieces do not come apart: hence rule 1).
    ///
    /// 1. Pieces of one structure (the same part name, two ids) are not pushed apart (their nesting at the joint is the tube's continuity).
    /// 2. After the yielder's vertices are moved out of the other (DepenPush), the other's vertices still inside the yielder push the yielder's
    ///    surface near them back along the yielder's depth gradient, by their depth plus 0.5 mm (a smooth fall-off to BackReach, or 1.5 times
    ///    the depth); then the yielder's vertices are moved out of the other again; up to 3 rounds. The yielder alone changes, as before.
    /// </summary>
    public static partial class FullBodySurgerySceneBuilder
    {
        internal static readonly bool LapDepenBoth = SurgeoCommandLine.RawValue("-surgeo-static-depenetrate-both") == "1";
        const float DepenBackReach = 0.006f;
        static readonly List<string> s_DepenPiecesSaid = new List<string>();
        static int s_DepenPieces, s_DepenBackPairs, s_DepenBackVerts;
        static float s_DepenBackMost;

        /// <summary>True when the two are pieces of one structure (the same name, other ids) and the switch is on: left as they nest.</summary>
        static bool DepenPieces(DepenPart a, DepenPart b)
        {
            if (!LapDepenBoth || a.Part == null || b.Part == null || string.IsNullOrEmpty(a.Part.Name)) return false;
            if (a.Part.Name != b.Part.Name || a.Part.Id == b.Part.Id) return false;
            s_DepenPieces++;
            if (s_DepenPiecesSaid.Count < 12) s_DepenPiecesSaid.Add(a.Part.Id + "/" + b.Part.Id + " " + a.Part.Name);
            return true;
        }

        /// <summary>The other's vertices inside the yielder push the yielder's surface near them back. Returns the yielder's vertices moved.</summary>
        static int DepenPushBack(Vector3[] y, int[] yTris, Vector3[] s, Bounds box, out float most)
        {
            most = 0f;
            Bounds b = box; b.Expand(2f * DepenPad);
            var sp = VoxelSpace.Around(CoreConvert.ToVec3(b.min), CoreConvert.ToVec3(b.max), DepenVoxel, 2);
            if ((long)sp.Nx * sp.Ny * sp.Nz > 20_000_000L) return 0;
            var inside = new bool[sp.Count];
            MeshVoxels.MarkInside(EmbedVec(y), yTris, sp, inside, null, 0, out _);
            var hits = new List<int>();
            for (int i = 0; i < s.Length; i++) { if (!box.Contains(s[i])) continue; int k = sp.IndexOf(CoreConvert.ToVec3(s[i])); if (k >= 0 && inside[k]) hits.Add(i); }
            if (hits.Count == 0) return 0;
            var outside = new bool[inside.Length];
            for (int i = 0; i < inside.Length; i++) outside[i] = !inside[i];
            float[] depth = EmbedChamfer(sp, outside);      // 0 outside the yielder, the distance to its outside within it
            float e = DepenVoxel;
            float D(Vector3 p) => EmbedSample(sp, depth, CoreConvert.ToVec3(p), 0f);
            var push = new Vector3[y.Length];
            foreach (int i in hits)
            {
                Vector3 p = s[i];
                float d = D(p);
                if (d <= 0.25f * e) continue;
                Vector3 g = new Vector3(D(p + new Vector3(e, 0, 0)) - D(p - new Vector3(e, 0, 0)), D(p + new Vector3(0, e, 0)) - D(p - new Vector3(0, e, 0)), D(p + new Vector3(0, 0, e)) - D(p - new Vector3(0, 0, e)));
                if (g.sqrMagnitude < 1e-12f) continue;
                most = Mathf.Max(most, d);
                Vector3 t = g.normalized * (d + DepenMargin);      // the yielder's surface nearest p goes past p, deeper into the yielder's old place
                float reach = Mathf.Max(DepenBackReach, 1.5f * d), r2max = reach * reach;
                for (int j = 0; j < y.Length; j++)
                {
                    float r2 = (y[j] - p).sqrMagnitude;
                    if (r2 >= r2max) continue;
                    float w = 1f - r2 / r2max; w *= w;
                    Vector3 tj = t * w;
                    if (tj.sqrMagnitude > push[j].sqrMagnitude) push[j] = tj;
                }
            }
            if (most < DepenMin) return 0;
            int moved = 0;
            for (int j = 0; j < y.Length; j++) if (push[j].sqrMagnitude > 1e-12f) { y[j] += push[j]; moved++; }
            return moved;
        }

        /// <summary>Up to 3 rounds: the yielder off the other's vertices inside it, then its vertices out of the other again. Returns the vertex moves.</summary>
        static int DepenBoth(Vector3[] y, int[] yTris, Vector3[] s, int[] sTris, Bounds box, ref float most)
        {
            int n = 0;
            bool counted = false;
            for (int round = 0; round < 3; round++)
            {
                int back = DepenPushBack(y, yTris, s, box, out float mb);
                if (back == 0) break;
                if (!counted) { counted = true; s_DepenBackPairs++; }
                s_DepenBackVerts += back;
                s_DepenBackMost = Mathf.Max(s_DepenBackMost, mb);
                most = Mathf.Max(most, mb);
                n += back + DepenPush(y, s, sTris, box, out _);
            }
            return n;
        }

        static void DepenBothReport(List<(float mm, string line)> said)
        {
            if (!LapDepenBoth) return;
            // the summary line names the 16 deepest only (N2: the stomach's contact offset off the pancreas, about 10 mm, was not among them)
            var contact = new List<string>();
            foreach (var (mm, line) in said) if (line.StartsWith("contact:")) contact.Add(line);
            Debug.Log("[Surgeo] static-depenetrate-both: all " + contact.Count + " contact moves: " + (contact.Count > 0 ? string.Join("; ", contact) : "none") + ".");
            Debug.Log("[Surgeo] static-depenetrate-both: on (-surgeo-static-depenetrate-both 1): " + s_DepenPieces + " pairs of pieces of one structure left nested (" +
                      (s_DepenPiecesSaid.Count > 0 ? string.Join("; ", s_DepenPiecesSaid) : "none") + (s_DepenPieces > s_DepenPiecesSaid.Count ? "; ..." : "") + "); " + s_DepenBackPairs +
                      " pairs where the other part's vertices were still inside the yielding part after its vertices left: " + s_DepenBackVerts + " vertex moves of the yielder's surface off them, the deepest " +
                      (s_DepenBackMost * 1e3f).ToString("0.0") + " mm.");
            s_DepenPieces = s_DepenBackPairs = s_DepenBackVerts = 0; s_DepenBackMost = 0f; s_DepenPiecesSaid.Clear();
        }
    }
}

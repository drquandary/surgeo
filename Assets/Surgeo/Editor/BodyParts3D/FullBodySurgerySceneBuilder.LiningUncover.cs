using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core.Processing;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// "-surgeo-lining-uncover-mm R" (scene build; default 0: off): the lining of the cavity does not wrap the covered structures
    /// within R mm of the case's soft bodies (a data case: its data tissues).
    ///
    /// Why (run N4, 2026-12-09, still 09): the static lining (Parietal peritoneum) lay over the operative area at 41 % of the view, over
    /// the cystic duct and artery, the common hepatic duct and the case's own dissectible peritoneum over Calot's triangle (0 % seen,
    /// buried under it). In BuildLining the covered structures (LapCovered: the vessels and ducts of the hilum; LapCoveredSheet) count as
    /// WALL, so the lining is built round them, grown by its cover (4 mm) and its gaps closed (7 mm): a tube of lining round each vessel,
    /// and the case's soft bodies near their roots lie inside it (the cavity opens round the soft bodies, SoftOpensWall, but not where
    /// the nearest wall is a vessel, KeepCover). In a case whose own tissues ARE the surgical layer over those structures (the world's
    /// dissectible peritoneum over Calot's triangle) the static lining must not wrap them a second time.
    ///
    /// With the switch: before the lining is built, the voxels of the covered structures (parts that would be organs but for the cover
    /// rules) within R mm of any soft body's voxels are made ORGAN voxels instead of wall: the cavity then meets them as organs, and the
    /// lining's existing organ rules apply there (its boundary on an organ is left out, cut along a smooth line, its free edges sunk
    /// into the organ: the same way it meets the liver or the stomach). The parts of those structures farther than R stay wall and keep
    /// their lining; the body wall and every other wall part keep theirs, so no hole to outside the cavity opens (a voxel left out is
    /// an organ's, and the organ is drawn there). The cover over the parts it touches is not kept round the soft bodies (KeepCover is
    /// false for them), so the cavity opens round the soft bodies there as it does elsewhere.
    ///
    /// The crumbly look (still 09, 07, 13): the wrap is a thin surface-nets shell round vessels a few mm across (2.5 mm voxels, a 4 mm
    /// cover, gaps under 14 mm closed), full of small folds, free edges and pieces whose side is unsure (the level-set bake's
    /// orientation vote for the lining's small components was 20 to 43 % in N4); the lining's level-set surface is then thickened 6 mm
    /// AWAY from the cavity (-surgeo-static-lining-mm 6), which on a wrap that is thinner than that turns the folds and free edges into
    /// lumps, and the bake's pocket rule (interior cells deeper than 4.5 voxels reclassified as outside) opens holes in the thick lumps:
    /// splat clusters with gaps between them. Leaving the wrap out over the operative area removes that surface there.
    ///
    /// The roots of the duct and artery were pinned to the lining there ("rims pinned on the wall"); see DissectWorld.RimNear.cs
    /// ("-surgeo-dissect-world-rim-near-mm") for keeping them on their static parents when the lining near them is gone.
    /// Logs one line: "[Surgeo] lining-uncover: ...".
    /// </summary>
    public static partial class FullBodySurgerySceneBuilder
    {
        static readonly float s_LiningUncoverM = LiningUncoverArg();

        static float LiningUncoverArg()
        {
            string v = SurgeoCommandLine.RawValue("-surgeo-lining-uncover-mm");
            if (string.IsNullOrEmpty(v)) return 0f;
            return float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float mm) && mm > 0f ? mm * 0.001f : 0f;
        }

        /// <summary>
        /// The covered structures' wall voxels within s_LiningUncoverM of the soft bodies' voxels made organ voxels (label -1). covered(k):
        /// part k is a covered structure (an organ but for the cover rules). Returns the parts touched (null when off or nothing was).
        /// </summary>
        static HashSet<int> LiningUncover(VoxelSpace s, bool[] wall, bool[] organ, int[] label, bool[] softVox, List<(BodyPartEntry part, GameObject go)> parts, Func<int, bool> covered)
        {
            if (s_LiningUncoverM <= 0f) return null;
            bool any = false;
            for (int i = 0; i < softVox.Length && !any; i++) any = softVox[i];
            if (!any) { Debug.Log("[Surgeo] lining-uncover (-surgeo-lining-uncover-mm " + (s_LiningUncoverM * 1000f).ToString("0") + "): no soft body in the lining's box; nothing left out."); return null; }
            float[] d2 = GapFill.DistanceSquared(softVox, s.Nx, s.Ny, s.Nz);
            float lim = s_LiningUncoverM / s.Voxel, lim2 = lim * lim;
            var touched = new HashSet<int>();
            var perPart = new Dictionary<int, int>();
            var isCovered = new Dictionary<int, bool>();
            int made = 0;
            for (int i = 0; i < wall.Length; i++)
            {
                if (!wall[i] || d2[i] > lim2) continue;
                int k = label[i];
                if (k < 0 || k >= parts.Count) continue;
                if (!isCovered.TryGetValue(k, out bool c)) isCovered[k] = c = covered(k);
                if (!c) continue;
                wall[i] = false; organ[i] = true; label[i] = -1;
                made++;
                touched.Add(k);
                perPart.TryGetValue(k, out int n); perPart[k] = n + 1;
            }
            var said = new List<string>();
            foreach (var kv in perPart) said.Add(parts[kv.Key].part.Name + " " + kv.Value);
            said.Sort(StringComparer.Ordinal);
            Debug.Log("[Surgeo] lining-uncover (-surgeo-lining-uncover-mm " + (s_LiningUncoverM * 1000f).ToString("0") + "): " + made + " voxels of " + touched.Count +
                      " covered structures within " + (s_LiningUncoverM * 1000f).ToString("0") + " mm of the case's soft bodies are organ voxels for the lining (not wrapped; the body wall and the rest of each structure keep their lining): " +
                      (said.Count > 0 ? string.Join(", ", said) : "none") + ".");
            return touched.Count > 0 ? touched : null;
        }
    }
}

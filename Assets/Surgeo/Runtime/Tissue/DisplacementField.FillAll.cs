using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// "-surgeo-depth-field-fill 1" (player; default off): the block field of displacements fills every block, not only those within 6
    /// passes (24 mm) of a block with keys.
    ///
    /// Why (run N1, 2026-12-09): the depth checks take a query point back to the rest pose of a static organ by this field (keys: the
    /// mesh's current positions). The table's tilt moved the transverse colon 45 mm; blocks more than 24 mm from its moved mesh kept a
    /// displacement of 0, so a point where the colon WAS read the rest grid there directly: a phantom colon (25 cm3 of it, up to 12 mm
    /// deep) where no colon is drawn. Grasper 2's shaft passed through it: (e)/(s)/(r) "12.75 mm in static FJ2572" on every step from 8,
    /// while the shaft-guard and tool-solid (StaticSolid, the drawn mesh) found the way clear (843 poses, 0 stops). The same for the
    /// stomach and the hook. Filled further, the phantom goes (offline on the N1 meshes: phantom voxels more than 5 mm off the moved
    /// colon 3014 -> 1, the moved colon's inside still read as inside).
    ///
    /// The fill goes on as the 6 passes do (each empty block takes the mean of its filled neighbours), ring by ring from the filled ones,
    /// until no block is empty: the same values the passes would give with no limit, in time linear in the blocks. StaticSolid.Remerge
    /// shares the field (keys: rest positions); it gets the fill too.
    /// </summary>
    internal sealed partial class DisplacementField
    {
        internal static readonly bool FillAll = SurgeoCommandLine.RawValue("-surgeo-depth-field-fill") == "1";
        static bool s_Said;

        static void FillRest(Vector3[] d, bool[] have, int bx, int by, int bz)
        {
            if (!s_Said)
            {
                s_Said = true;
                Debug.Log("[Surgeo] depth-field-fill: on (-surgeo-depth-field-fill 1): the displacement fields of the static organs' depth checks and re-merges fill every block, not only 6 blocks (24 mm) round the mesh.");
            }
            int n = bx * by * bz;
            // the ring: empty blocks next to a filled one
            var ring = new List<int>();
            var queued = new bool[n];
            void Queue(int x, int y, int z)
            {
                for (int ez = -1; ez <= 1; ez++) for (int ey = -1; ey <= 1; ey++) for (int ex = -1; ex <= 1; ex++)
                {
                    int xx = x + ex, yy = y + ey, zz = z + ez;
                    if (xx < 0 || yy < 0 || zz < 0 || xx >= bx || yy >= by || zz >= bz) continue;
                    int i2 = xx + bx * (yy + by * zz);
                    if (have[i2] || queued[i2]) continue;
                    queued[i2] = true; ring.Add(i2);
                }
            }
            bool any = false;
            for (int z = 0; z < bz; z++) for (int y = 0; y < by; y++) for (int x = 0; x < bx; x++)
            {
                int i = x + bx * (y + by * z);
                if (!have[i]) continue;
                any = true;
                Queue(x, y, z);
            }
            if (!any) return;
            var vals = new List<Vector3>();
            while (ring.Count > 0)
            {
                // every block of the ring from the blocks filled before it (as one pass), then they count as filled
                vals.Clear();
                foreach (int i in ring)
                {
                    int x = i % bx, y = (i / bx) % by, z = i / (bx * by);
                    Vector3 a = Vector3.zero; int c = 0;
                    for (int ez = -1; ez <= 1; ez++) for (int ey = -1; ey <= 1; ey++) for (int ex = -1; ex <= 1; ex++)
                    {
                        int xx = x + ex, yy = y + ey, zz = z + ez;
                        if (xx < 0 || yy < 0 || zz < 0 || xx >= bx || yy >= by || zz >= bz) continue;
                        int i2 = xx + bx * (yy + by * zz);
                        if (have[i2]) { a += d[i2]; c++; }
                    }
                    vals.Add(c > 0 ? a / c : Vector3.zero);
                }
                for (int r = 0; r < ring.Count; r++) { d[ring[r]] = vals[r]; have[ring[r]] = true; }
                var next = ring;
                ring = new List<int>();
                foreach (int i in next) Queue(i % bx, (i / bx) % by, i / (bx * by));
            }
        }
    }
}

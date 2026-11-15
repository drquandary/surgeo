# How Surgeo work lands without regressions (proposal, 2026-11-14)

1. **One main line.** `main` (today's `surgeo-full`) is the single source of truth, pushed to the private GitHub repo.
   Every thread starts its branch from the latest `main`, in its own worktree on D: (not E:, not C:).
2. **Small merges, often.** A thread merges back into `main` when one fix is proven, not after days of drift.
   Before merging it merges `main` into its branch first, so conflicts are settled on the branch.
3. **The gate before every merge.** `Tools/Regress/regress.ps1 TAG chole,ct,app build` on the branch. It must PASS:
   no number worse than `baseline.json` (clipping, jumps, gall bladder census, frame cost per step, filled organs,
   holes in view). If a number got better, rerun with `accept` (or `python regress.py ... --accept`) so the better
   number becomes the new floor. A fix that comes undone later then fails the gate the same day.
   Cost: about 40 minutes a scene with a build, 20 without.
4. **Flags live in the repo.** Runs take their flags from `Tools/Regress/args_world.txt`, not from loose files in
   SurgeoTest. Changing a default means changing that file in the same commit.
5. **One defect list.** `Docs/OPEN-DEFECTS.md` is updated in the same commit as the fix (status and run tag).
   Nothing is "fixed" until the gate's numbers show it in the combined build.
6. **PC sharing.** Every script holds `C:\Users\jeffr\SurgeoTest\pc_busy_<thread>.txt` only while a Unity build or
   player runs, deletes it in a `finally` block, and waits while any other `pc_busy_*.txt`, Surgeo.exe or batch
   Unity runs.

Recommended order for the open items (visible first, real time judged on each):
A6 table tilt moves the particle bowel, then A1 small bowel and omentum into the world as solid particles (also fixes A5),
A2 gall bladder neck and stretch, A3 dark wedge, A7/A8 jumps and organs inside organs, A4/B3 mesoappendix,
B2 CT body GPU cost, then C1 diagnostic laparoscopy runs.

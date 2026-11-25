"""Pass/fail lines for a run's summary, read from the player log's "[Surgeo] SELFCHECK" lines (-surgeo-selfcheck 1).

Shared by the chain scripts (see paper2_chain.py):
    import selfcheck_summary
    lines += selfcheck_summary.summary_lines(glob.glob(d + "/lprobe_*.log"))

Checks (generic; each per step in the log, one verdict here):
  (a) organs in the scope frustum not drawn by the level-set path: every step must read 0.
  (b) each placed clip: how far its drawn pivot has drifted from its squeezed group's centroid since it was placed (the pivot is off the
      vessel by design): at most 1 mm; an empty group fails.
  (c) the specimen is in the bag by the end: the last "particles of X and what is joined to it in the bag" line must count > 0
      and no "still held ... none bagged" note may follow.
  (d) each instrument: the deepest tip/jaw capsule penetration into particles, at most 1 mm.
"""
import re
import sys

LIMIT_MM = 1.0
KV = re.compile(r"(\w+)=('[^']*'|\S+)")


CONV = []      # the attacher's "converted on demand" lines of the last parse: (name, splats, ms)


def _kv(line):
    return {k: v.strip("'") for k, v in KV.findall(line)}


def parse(paths):
    rows = []
    bag_now = []
    CONV.clear()
    for p in paths:
        try:
            f = open(p, encoding="utf-8", errors="replace")
        except OSError:
            continue
        with f:
            for ln in f:
                if "SELFCHECK" in ln:
                    m = re.search(r"SELFCHECK (\w+) (.*)$", ln.rstrip())
                    if m:
                        d = _kv(m.group(2))
                        d["kind"] = m.group(1)
                        d["verdict"] = "PASS" if m.group(2).endswith("PASS") else ("FAIL" if m.group(2).endswith("FAIL") else "INFO")
                        d["raw"] = m.group(2)
                        rows.append(d)
                m = re.search(r"converted on demand: (.+?), (\d+) splats, (\d+) ms, step (\d+)", ln)
                if m:
                    CONV.append((m.group(1), int(m.group(2)), int(m.group(3))))
                m = re.search(r"Plan \(world\): (\d+) particles of (.+?) and what is joined to it in the bag", ln)
                if m:
                    bag_now.append((int(m.group(1)), m.group(2), "none bagged" in ln))
                if "the specimen is still held" in ln or "not bagged" in ln:
                    bag_now.append((0, ln.strip()[:120], True))
                m = re.search(r"Plan: NOT DONE: bag with (.+?) on (.+?): (.*)$", ln)
                if m:
                    bag_now.append((0, "%s: %s" % (m.group(2), m.group(3)[:100]), True))
                if re.search(r"Plan: bag with .+? on .+? done", ln) and not (bag_now and bag_now[-1][2]):
                    bag_now.append((1, "(a bag action that did not use the world's bag: no particle count)", False))
    return rows, bag_now


LINING = re.compile(r"static-levelset: '([^']*lining[^']*)': (\d+) splats(?: \((\d+) of them interior fill\))?.*?, (\d+) surface of (\d+) foreground voxels.*?"
                    r"the lining thickened (\d+) voxels AWAY from the cavity only( \(-surgeo-static-lining-mm [^)]*\))? \(D-C2, \+(\d+) voxels\).*?(?::|agreed in) ([\d.]+|n/a) %")
ORIENT = re.compile(r"static-levelset: '[^']*lining[^']*' lining orientation, component (\d+): (\d+) triangles, vote margin ([\d.]+) %")


def lining_lines(paths):
    """(w) the wall's lining as a solid slab (-surgeo-static-lining-mm): read from its static-levelset bake line. PASS when the thickening added at
    least as many voxels as the surface had (a slab, not a shell), the drawn normals agree with the triangles' in 70 % or more, the inside is filled,
    and every orientation component over 1000 triangles had a vote margin of 20 % or more (else the slab may grow into the cavity)."""
    out, bake, orient = [], None, []
    for p in paths:
        try:
            f = open(p, encoding="utf-8", errors="replace")
        except OSError:
            continue
        with f:
            for ln in f:
                m = LINING.search(ln)
                if m:
                    bake = m
                m = ORIENT.search(ln)
                if m:
                    orient.append((int(m.group(1)), int(m.group(2)), float(m.group(3))))
    if bake is None:
        return out
    splats, fill, surf, k, switch, added, agree = int(bake.group(2)), int(bake.group(3) or 0), int(bake.group(4)), int(bake.group(6)), bake.group(7), int(bake.group(8)), bake.group(9)
    base = max(1, surf - added)
    agree_v = float(agree) if agree != "n/a" else 0.0
    big = [o for o in orient if o[1] > 1000]
    margin = min((o[2] for o in big), default=0.0)
    text = "  (w) wall lining: %d splats (%d interior fill), thickened %d voxels away: +%d voxels on %d surface (x%.2f), normals agree %s %%, orientation margin min %.1f %% over %d big components" % (
        splats, fill, k, added, base, added / base, agree, margin, len(big))
    if not switch:
        out.append(text + ": INFO (-surgeo-static-lining-mm off)")
    else:
        ok = added >= base and agree_v >= 70.0 and fill > 0 and margin >= 20.0
        out.append(text + ": " + ("PASS" if ok else "FAIL"))
    return out


GAS = re.compile(r"\[Surgeo\] Scope clearance: gas ([\d.]+) l")


def gas_lines(paths):
    """(v) the scope clearance grid's gas: every build at most 5 l (the cavity is 2 to 3 l; 20 l and more is the outside of the body: the
    lining's side turned, and the probe, the scope's free pose and the plan's lining costs read the cavity as tissue)."""
    vals = []
    for p in paths:
        try:
            f = open(p, encoding="utf-8", errors="replace")
        except OSError:
            continue
        with f:
            for ln in f:
                m = GAS.search(ln)
                if m:
                    vals.append(float(m.group(1)))
    if not vals:
        return []
    big = [v for v in vals if v > 5.0]
    return ["  (v) scope clearance gas: %d builds, %s l%s: %s" % (len(vals), " ".join("%.2f" % v for v in vals[:12]), " ..." if len(vals) > 12 else "",
                                                               "PASS" if not big else "FAIL (%d over 5 l: the lining's side turned)" % len(big))]


def summary_lines(paths):
    rows, bag_now = parse(paths)
    out = ["", "self-checks (-surgeo-selfcheck 1):"]
    out += lining_lines(paths)
    out += gas_lines(paths)
    if not rows:
        out.append("  no SELFCHECK lines in the player log (switch off, or the player never reached a step end)")
    # (a)
    cen = [r for r in rows if r["kind"] == "census"]
    bad = [r for r in cen if r["verdict"] != "PASS"]      # the player already fails a census it could not trust (suspect, unavailable, self_test=none)
    names = {}
    for r in bad:
        m = re.search(r"\[(.*)\]", r["raw"])
        for n in (m.group(1).split(" | ") if m else []):
            names[n] = names.get(n, 0) + 1
    out.append("  (a) organs in view not on the level-set path: %s  (%d of %d steps fail)" % ("PASS" if cen and not bad else "FAIL", len(bad), len(cen)))
    for n, c in sorted(names.items(), key=lambda t: -t[1])[:60]:
        out.append("        %3d steps  %s" % (c, n))
    seen_steps = [r for r in cen if "seen_plain_mesh" in r]
    if seen_steps:
        def num(r, k):
            try:
                return float(r.get(k, "0"))
            except ValueError:
                return 0.0
        tot_seen = sum(num(r, "seen_plain_mesh") for r in seen_steps)
        conv = sum(num(r, "converted_on_demand") for r in seen_steps)
        fr = [num(r, "converted_after_frames") for r in seen_steps if r.get("converted_after_frames", "n/a") != "n/a"]
        info = sum(num(r, "frustum_only_plain") for r in seen_steps) / len(seen_steps)
        out.append("      depth-tested census: %d plain-mesh sightings over %d steps, %d converted on demand%s; the old frustum-only count averaged %.0f meshes a step (info)"
                   % (tot_seen, len(seen_steps), conv, " (mean %.0f frames from seen to converted)" % (sum(fr) / len(fr)) if fr else "", info))
    if CONV:
        out.append("      converted on demand (attacher log): %d meshes, %d splats, %.1f s in all" % (len(CONV), sum(c[1] for c in CONV), sum(c[2] for c in CONV) / 1000.0))
    suspect = [r for r in cen if r.get("depth_test") == "suspect"]
    if suspect:
        out.append("      DEPTH TEST SUSPECT at %d steps: the self-test found neither pixel mapping putting known surfaces on the depth buffer (both under 10 %%); the seen counts cannot be trusted" % len(suspect))
    unavailable = [r for r in cen if r.get("depth_test") == "unavailable"]
    if unavailable:
        out.append("      the depth test gave no answer at %d steps (the scope camera did not render, or the pass or compute is missing)" % len(unavailable))
    # (b)
    clips = {}
    for r in rows:
        if r["kind"] == "clip":
            k = r.get("clip", "?")
            clips.setdefault(k, []).append(r)
    cb = False
    for k, rs in clips.items():
        def mm(key):
            vals = []
            for r in rs:
                try:
                    vals.append(float(r[key]))
                except (KeyError, ValueError):
                    if r.get(key) != "n/a":      # n/a: no turn to tell (a group with nearly equal spreads), not a failure
                        vals.append(float("inf"))
            return max(vals) if vals else float("inf")
        reasons = {}
        for r in rs:
            if r["verdict"] != "PASS":
                reasons[r.get("reason", "?")] = reasons.get(r.get("reason", "?"), 0) + 1
        fails = sum(1 for r in rs if r["verdict"] != "PASS")
        ok = fails == 0
        cb = cb or not ok
        spec = any(r.get("with_specimen") == "1" for r in rs)
        out.append("  (b) clip %s: squeezed %s, pivot to nearest squeezed particle at placement %s mm, worst now %s mm, %d of %d steps fail%s%s (info: PCA drift worst %s mm, turn worst %s deg): %s"
                   % (k, rs[0].get("squeezed", "?"), rs[0].get("d_nearest_squeezed_at_placement_mm", "n/a"),
                      "%.2f" % mm("d_nearest_squeezed_mm") if mm("d_nearest_squeezed_mm") != float("inf") else "n/a", fails, len(rs),
                      " [" + ", ".join("%s x%d" % kv for kv in sorted(reasons.items())) + "]" if reasons else "",
                      ", with the specimen from some step" if spec else "",
                      "%.1f" % mm("drift_mm") if mm("drift_mm") != float("inf") else "n/a", "%.0f" % mm("turn_deg") if mm("turn_deg") != float("inf") else "n/a",
                      "PASS" if ok else "FAIL"))
    if not clips:
        out.append("  (b) no clip placed or no clip lines: FAIL" if rows else "  (b) n/a")
    # (c)
    if bag_now:
        last = bag_now[-1]
        ok = last[0] > 0 and not last[2]
        out.append("  (c) specimen in the bag by the end: %s (last bag line: %d particles of %s%s)" % ("PASS" if ok else "FAIL", last[0], last[1], "; the case's bag action was NOT DONE" if last[2] else ""))
    else:
        out.append("  (c) specimen in the bag by the end: FAIL (no bag line in the log)")
    # (e)
    st = {}
    for r in rows:
        if r["kind"] == "static" and "deepest_mm" in r:
            try:
                v = float(r["deepest_mm"])
            except ValueError:
                continue
            key = (r.get("tool", "?"), r.get("organ", "?"))
            st[key] = max(st.get(key, 0.0), v)
    worst_by_tool = {}
    for (t, o), v in st.items():
        if v >= worst_by_tool.get(t, (-1.0, ""))[0]:
            worst_by_tool[t] = (v, o)
    for t, (v, o) in sorted(worst_by_tool.items()):
        out.append("  (e) %s deepest in a static organ %.2f mm (%s; limit %.1f): %s" % (t, v, o, LIMIT_MM, "PASS" if v <= LIMIT_MM else "FAIL"))
    if not worst_by_tool:
        out.append("  (e) no static-organ depth lines (the paper surface for static organs is off, or no depth grid was kept): n/a")
    # (f) lens clearance, (g) particles in static organs, (h) organs in each other: the motion checks, sampled every 10 steps
    lens = [r for r in rows if r["kind"] == "lens" and "worst_mm" in r]
    if lens:
        def fl(r, k):
            try:
                return float(r.get(k, "0"))
            except ValueError:
                return 0.0
        worst = min(lens, key=lambda r: fl(r, "worst_mm"))
        under = sum(int(fl(r, "samples_under_2mm")) for r in lens)
        meds = sorted(fl(r, "median_mm") for r in lens)
        u15 = sum(int(fl(r, "samples_under_15mm")) for r in lens)
        shares = [fl({"v": r.get("share_under_15mm", "0%").rstrip("%")}, "v") for r in lens]
        share = sum(shares) / len(shares) if shares else 0.0
        out.append("  (f) scope lens clearance: worst %.1f mm (%s, step %s), median of the step medians %s mm, %d samples under 2 mm and %d under 15 mm (%.0f %% of the samples on average, info) over %d steps: %s"
                   % (fl(worst, "worst_mm"), worst.get("organ", "?"), worst.get("step", "?"), ("%.1f" % meds[len(meds) // 2]) if meds[len(meds) // 2] < 29.9 else ">= 30 (not measured beyond)", under, u15, share, len(lens), "PASS" if fl(worst, "worst_mm") >= 2.0 else "FAIL"))
    else:
        out.append("  (f) no lens samples (the scope was never in view, or -surgeo-selfcheck was off): n/a")
    so = {}
    for r in rows:
        # the log names it world_organ= (DissectWorld.MotionChecks.cs); keyed on organ= only, (g) read PASS whatever the log said
        on = r.get("world_organ", r.get("organ"))
        if r["kind"] == "static_overlap" and on is not None:
            try:
                so[on] = max(so.get(on, 0.0), float(r.get("worst_depth_mm", "0")))
            except ValueError:
                pass
    if so:
        for o, v in sorted(so.items(), key=lambda t: -t[1])[:8]:
            out.append("  (g) world particles inside static organ %s: worst %.2f mm: FAIL" % (o, v))
    elif any(r["kind"] == "static_overlap" for r in rows):
        out.append("  (g) world particles inside static organs: none deeper than 1 mm: PASS")
    pr = {}
    for r in rows:
        if r["kind"] == "organ_pair" and "pair" in r:
            try:
                c, d = int(r.get("worst_pairs", "0")), float(r.get("worst_depth_mm", "0"))
            except ValueError:
                continue
            o = pr.get(r["pair"], (0, 0.0))
            pr[r["pair"]] = (max(o[0], c), max(o[1], d))
    for k, (c, d) in sorted(pr.items(), key=lambda t: -t[1][0])[:8]:
        out.append("  (h) organs %s: worst %d pairs of particles under half a spacing, deepest %.2f mm: %s" % (k, c, d, "PASS" if c <= 25 else "FAIL"))
    if not pr and any(r["kind"] == "organ_pair" for r in rows):
        out.append("  (h) world organs inside each other: no pair under half a spacing: PASS")
    # (d)
    tools = {}
    for r in rows:
        if r["kind"] == "tip":
            try:
                v = float(r.get("deepest_mm", "0"))
            except ValueError:
                v = 0.0
            t = r.get("tool", "?")
            tools[t] = max(tools.get(t, 0.0), v)
    for t, v in sorted(tools.items()):
        out.append("  (d) %s deepest tip/jaw penetration %.2f mm (limit %.1f): %s" % (t, v, LIMIT_MM, "PASS" if v <= LIMIT_MM else "FAIL"))
    if not tools:
        out.append("  (d) no tip capsule was ever in the world (-surgeo-lap-tip-colliders off, or no tool in view): n/a")
    return out


if __name__ == "__main__":
    print("\n".join(summary_lines(sys.argv[1:])))

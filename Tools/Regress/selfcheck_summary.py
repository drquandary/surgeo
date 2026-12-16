"""Pass/fail lines for a run's summary, read from the player log's "[Surgeo] SELFCHECK" lines (-surgeo-selfcheck 1).

Shared by the chain scripts (see paper2_chain.py):
    import selfcheck_summary
    lines += selfcheck_summary.summary_lines(glob.glob(d + "/lprobe_*.log"))

Checks (generic; each per step in the log, one verdict here):
  (a) organs in the scope frustum not drawn by the level-set path: every step must read 0.
  (b) each placed clip: how far its drawn pivot has drifted from its squeezed group's centroid since it was placed (the pivot is off the
      vessel by design): at most 1 mm; an empty group fails. With -surgeo-selfcheck-tools 1 a clip whose pivot at placement lies more than
      the tube's radius + 2 mm from what it squeezes fails too (placed_off_tissue: closed where the applier stopped short, run K1).
  (c) the specimen is in the bag by the end: the world's own count (the last "SELFCHECK bag ... bagged_particles=N" line, else the
      last "particles of X and what is joined to it in the bag" line) must be > 0 and no "still held ... none bagged" or NOT DONE
      note may be the last bag line. A bag action with no world count FAILS (it used to pass as "1 particles").
  (d) each instrument: the deepest tip/jaw capsule penetration into particles, at most 1 mm.
  (t) tubes, (u) loose groups, (s) shafts (-surgeo-selfcheck-pieces 1; lines in TONIGHT_1130.md section 5): the player's verdicts.
      The checksum lines are counted as info (bench.py compares them between runs). The census's static_levelset=M (from
      -surgeo-selfcheck-static-levelset 1) is shown on the (a) line; (a)'s verdict stays the player's.
  (p) the procedure completes: every action of the plan ("Plan: playing ...: M actions") ends with a "done in" line.
  (k) tool against tool, (r) tools in organs, (n) moves with no clear way, (w) clips and cuts in view (-surgeo-selfcheck-tools 1,
      DissectWorld.ToolChecks.cs): the player's verdicts per step (kinds tool_pair, tool_in_organ, no_clear_way, action_view); the
      tools_cost lines are shown as info. Not the "(w) wall lining" line above, which is information about the lining's bake.
  (o) what the scope sees through gaps (-surgeo-selfcheck-holes 1, DissectWorld.SeeThrough.cs): the player's verdict per step (kind
      see_through: samples of the scope's image that show nothing, the outside of the cavity past the lining, or something past a static
      surface or world tissue that should cover it); an unavailable line FAILS.
  (i) holes and seams in the pictures (hole_image_check.py, offline): the run's scope stills and a sample of its video frames, beside the
      log (shots_*/, video/); a still that fails, or 10 % of the sampled frames, fails it. Marked-up pictures in <run>/holecheck/.
      Both are required when the run's flags hold -surgeo-selfcheck-holes 1 (or see_through lines are in the log); (i) only when stills
      were saved beside the log.
The last line is always "GATE: PASS" or "GATE: FAIL (letters)": (a) to (h) and (p) are required, and (t), (u), (s) when the run's flags
hold -surgeo-selfcheck-pieces 1 (or their lines are in the log), and (k), (r), (n) when they hold -surgeo-selfcheck-tools 1 (or their lines
are in the log); (w) then too when the procedure attempts a clip or there are action_view lines. (b), (c), (t) are required only when the procedure in the log attempts
a clip, a bag step, or has tube tissue (the planner's own lines; else "n/a (the procedure ...)"). A required check with no lines, or one
that reads n/a, fails ("x n/a"). (b) shows each group's size ("holds N particles", "[few particles]" under 8; the verdict is the player's).
  python selfcheck_summary.py [--flags "the run's flags"] LOG...      python selfcheck_summary.py --selftest   (selfcheck_fixtures/)
"""
import re
import sys

LIMIT_MM = 1.0
# (e) reads StaticSplatRenderer.StaticDepthAt (DissectWorld.SelfCheck.cs:205): a grid of signed bytes in 0.25 mm units (StaticSplatRenderer.Depth.cs:78, :94),
# so 127 units = 31.75 mm is its clamp (cells outside the bake's trusted band hold it too), plus the tool's radius. Not StaticSolid's 8 mm clamp
# (StaticSolid.cs:18), which (e) never reads: 8.00 mm in (e) is a measured depth.
DEPTH_CLAMP_MM = 31.75
KV = re.compile(r"(\w+)=('[^']*'|\S+)")
GATE_LETTERS = "abcdefghptuskrnwoi"
TOOL_KINDS = ("tool_pair", "tool_in_organ", "no_clear_way", "action_view")
PAIR_LIMIT_MM = 0.5      # (k): the C# limit (DissectWorld.ToolChecks.cs TcPairLimit); the verdict is the player's
FEW_PARTICLES = 8      # a (b) group under this is tagged "[few particles]"; the verdict is unchanged (the SELFCHECK clip line has no "need" count)


CONV = []      # the attacher's "converted on demand" lines of the last parse: (name, splats, ms)
VERDICTS = {}  # letter -> [True PASS, False FAIL, None n/a] of the last summary_lines (the self-test reads it)
# What the procedure in the log attempted, from the planner's own lines (LapSurgeonBase.Plan.cs): "Plan: playing ...: N steps, M actions",
# "Plan: <verb> ... done in X s.", "Plan: NOT DONE: <verb> with <tool> on <structure>: <why>", "Anatomy: '<name>' (tube) is ...".
PLAN = {}


def _kv(line):
    return {k: v.strip("'") for k, v in KV.findall(line)}


def parse(paths):
    rows = []
    bag_now = []
    CONV.clear()
    PLAN.clear()
    PLAN.update(actions=None, done=0, verbs=set(), notdone=[], tubes=set())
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
                # a bag action done with no bag line before it: no count (None). It no longer stands in for one: it used to append a count of 1,
                # which also replaced the world's own count read just before it (clipcheck_ls: 5791 particles, then "1 particles")
                if re.search(r"Plan: bag with .+? on .+? done", ln) and not bag_now:
                    bag_now.append((None, "(a bag action that did not use the world's bag: no particle count)", False))
                m = re.search(r"\] Plan: playing .*: (\d+) steps, (\d+) actions", ln)
                if m:
                    PLAN["actions"] = int(m.group(2))
                m = re.search(r"\] Plan: ([a-z_]+) .*done in [\d.]+ s\.\s*$", ln)
                if m:
                    PLAN["done"] += 1
                    PLAN["verbs"].add(m.group(1))
                m = re.search(r"\] Plan: NOT DONE: ([a-z_]+)(?: with \S+)?(?: on (\S+?))?: (.*)$", ln.rstrip())
                if m:
                    PLAN["verbs"].add(m.group(1))
                    PLAN["notdone"].append((m.group(1), m.group(2) or "?", m.group(3)[:120]))
                m = re.search(r"\] Anatomy: '([^']*)' \(tube\)", ln)
                if m:
                    PLAN["tubes"].add(m.group(1))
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


def pieces_on(flags):
    """True when the run's flags (a string or a list) set -surgeo-selfcheck-pieces to anything but 0 (any occurrence: the safe side)."""
    f = flags.split() if isinstance(flags, str) else list(flags or [])
    return any(x == "-surgeo-selfcheck-pieces" and i + 1 < len(f) and f[i + 1] not in ("0", "0.0") for i, x in enumerate(f))


def tools_on(flags):
    """True when the run's flags (a string or a list) set -surgeo-selfcheck-tools to anything but 0."""
    f = flags.split() if isinstance(flags, str) else list(flags or [])
    return any(x == "-surgeo-selfcheck-tools" and i + 1 < len(f) and f[i + 1] not in ("0", "0.0") for i, x in enumerate(f))


def holes_on(flags):
    """True when the run's flags (a string or a list) set -surgeo-selfcheck-holes to anything but 0."""
    f = flags.split() if isinstance(flags, str) else list(flags or [])
    return any(x == "-surgeo-selfcheck-holes" and i + 1 < len(f) and f[i + 1] not in ("0", "0.0") for i, x in enumerate(f))


def see_through_lines(rows, mark, on, off):
    """(o): -surgeo-selfcheck-holes 1 (DissectWorld.SeeThrough.cs). One line a step; a FAIL (or an unavailable line) fails it."""
    st = [r for r in rows if r["kind"] == "see_through"]
    if not st:
        mark("o", None)
        return ["  (o) what the scope sees through gaps: " + ("no see_through lines: n/a" if on else off)]

    def num(r, k):
        try:
            return float(r.get(k, "0"))
        except ValueError:
            return 0.0
    judged = [r for r in st if r["verdict"] != "INFO"]
    fails = [r for r in judged if r["verdict"] != "PASS"]
    unav = [r for r in st if "unavailable" in r["raw"]]
    meas = [r for r in judged if "unavailable" not in r["raw"]]
    for r in judged:
        mark("o", r["verdict"] == "PASS")
    if not judged:
        mark("o", None)
    w = max(meas, key=lambda r: num(r, "bad")) if meas else None
    out = ["  (o) what the scope sees through gaps (nothing drawn, the outside of the cavity past the lining, past a static surface or world tissue that "
           "should cover it): %d of %d steps fail%s%s%s: %s" % (
               len(fails), len(judged), "; %d steps unavailable (the depth could not be read)" % len(unav) if unav else "",
               "; %d steps not tested (the lens out of the abdomen or no sample)" % (len(st) - len(judged)) if len(st) > len(judged) else "",
               ("; worst step '%s': %d of %d samples (%s) - nothing drawn %d, outside the cavity %d%s, past a static surface %d, past world tissue %d, seams %d "
                "(cracks %d), limit %d%s" % (w.get("step", "?"), int(num(w, "bad")), int(num(w, "samples")), w.get("bad_share", "?"), int(num(w, "open")),
                                             int(num(w, "outside_cavity")), " (%d of them on world tissue)" % int(num(w, "outside_cavity_on_world")) if num(w, "outside_cavity_on_world") else "",
                                             int(num(w, "through_static")), int(num(w, "through_world")), int(num(w, "seams")),
                                             int(num(w, "cracks")), int(num(w, "limit")), "; the lining's side was not known" if w.get("lining") == "unknown" else "")) if w else "",
               "FAIL" if fails or not judged else "PASS")]
    for r in [r for r in fails if "unavailable" not in r["raw"]][:4]:
        if r.get("worst"):
            out.append("        step '%s': %s" % (r.get("step", "?"), r["worst"]))
    if unav:
        m = re.search(r"unavailable \((.*?)\) samples", unav[0]["raw"])
        out.append("        unavailable at step '%s': %s" % (unav[0].get("step", "?"), m.group(1) if m else unav[0]["raw"][:160]))
    cost = [num(r, "cost_ms") for r in meas]
    if cost:
        out.append("      see-through cost: mean %.0f ms, worst %.0f ms a step end (info)" % (sum(cost) / len(cost), max(cost)))
    return out


def image_lines(paths, mark):
    """(i): hole_image_check.py over the stills and video frames beside the log. (lines, required): required only when stills were saved there."""
    import glob as _glob
    import os as _os
    run = next((_os.path.dirname(_os.path.abspath(p)) for p in paths if _os.path.exists(p)), None)
    if run is None or not _glob.glob(_os.path.join(run, "shots_*")):
        mark("i", None)
        return ["  (i) holes and seams in the pictures: n/a (no stills saved beside the log)"], False
    sys.path.insert(0, _os.path.dirname(_os.path.abspath(__file__)))
    import hole_image_check
    lines, ok = hole_image_check.check_run(run)
    mark("i", ok)
    return lines, True


def tool_lines(rows, mark, on, off, need_clip):
    """(k), (r), (n), (w): -surgeo-selfcheck-tools 1. One verdict per tool pair, tool, tool, action and tool; a step's FAIL fails it."""
    out = []

    def num(r, k):
        try:
            return float(r.get(k, "0"))
        except ValueError:
            return float("inf")
    # (k)
    kr = [r for r in rows if r["kind"] == "tool_pair"]
    pairs = {}
    for r in kr:
        if r.get("tools", "none") != "none":
            pairs.setdefault(r["tools"], []).append(r)
    for k, rs in sorted(pairs.items()):
        fails = [r for r in rs if r["verdict"] != "PASS"]
        w = max(rs, key=lambda r: num(r, "overlap_mm"))
        mark("k", not fails)
        out.append("  (k) tools %s: worst overlap %s mm (%s; limit %.1f), closest gap %s mm, %d of %d steps fail: %s" % (
            k, w.get("overlap_mm", "?"), w.get("parts", "?"), PAIR_LIMIT_MM, w.get("closest_gap_mm", "?"), len(fails), len(rs), "FAIL" if fails else "PASS"))
    if kr and not pairs:
        bad = [r for r in kr if r["verdict"] != "PASS"]
        out.append("  (k) tool against tool: no two tools in the body together: %s" % ("FAIL" if bad else "PASS"))
        mark("k", not bad)
    if not kr:
        out.append("  (k) tool against tool: " + ("no tool_pair lines: n/a" if on else off))
        mark("k", None)
    # (r)
    rr = [r for r in rows if r["kind"] == "tool_in_organ"]
    tools = {}
    for r in rr:
        if r.get("tool", "none") != "none":
            tools.setdefault(r["tool"], []).append(r)
    for t, rs in sorted(tools.items()):
        fails = [r for r in rs if r["verdict"] != "PASS"]
        w = max(rs, key=lambda r: num(r, "depth_mm"))
        mark("r", not fails)
        out.append("  (r) %s in an organ: worst %s mm (%s, %s, its %s; limit %.1f), %d of %d steps fail: %s" % (
            t, w.get("depth_mm", "?"), w.get("organ", "?"), w.get("how", "?"), w.get("part", "?"), LIMIT_MM, len(fails), len(rs), "FAIL" if fails else "PASS"))
    if rr and not tools:
        bad = [r for r in rr if r["verdict"] != "PASS"]
        out.append("  (r) tools in organs: no tool in the body: %s" % ("FAIL" if bad else "PASS"))
        mark("r", not bad)
    if not rr:
        out.append("  (r) tools in organs: " + ("no tool_in_organ lines: n/a" if on else off))
        mark("r", None)
    # (n)
    nr = [r for r in rows if r["kind"] == "no_clear_way"]
    tools = {}
    for r in nr:
        if r.get("tool", "none") != "none":
            tools.setdefault(r["tool"], []).append(r)
    for t, rs in sorted(tools.items()):
        fails = [r for r in rs if r["verdict"] != "PASS"]
        moves = sum(int(num(r, "blocked_moves")) for r in rs if num(r, "blocked_moves") != float("inf"))
        if moves == 0 and not fails:
            mark("n", True)
            continue      # never sent with no clear way: one summary line below
        w = max(rs, key=lambda r: num(r, "depth_mm"))
        mark("n", not fails)
        out.append("  (n) %s sent %d times to a goal with no clear way: worst %s mm in %s (%s), %d of %d steps fail: %s" % (
            t, moves, w.get("depth_mm", "?"), w.get("organ", "?"), w.get("how", "?"), len(fails), len(rs), "FAIL" if fails else "PASS"))
    if nr and not any(l.startswith("  (n) ") for l in out):
        bad = [r for r in nr if r["verdict"] != "PASS"]
        out.append("  (n) moves with no clear way: none of the tools in the body was sent to a goal with no clear way: %s" % ("FAIL" if bad else "PASS"))
        mark("n", not bad)
    if not nr:
        out.append("  (n) moves with no clear way: " + ("no no_clear_way lines: n/a" if on else off))
        mark("n", None)
    # (w)
    wr = [r for r in rows if r["kind"] == "action_view"]
    acts = {}
    for r in wr:
        acts.setdefault((r.get("action", "?"), r.get("tool", "?")), []).append(r)
    for (a, t), rs in sorted(acts.items()):
        fails = [r for r in rs if r["verdict"] != "PASS"]
        tot = lambda k: sum(int(num(r, k)) for r in rs if num(r, k) != float("inf"))
        by = {}
        for r in fails:
            by[r.get("most_by", "?")] = by.get(r.get("most_by", "?"), 0) + 1
        mark("w", not fails)
        if t == "none":      # no tool within 40 mm of the act: it was made where no jaws were (counted off screen)
            t = "no tool (made where no jaws were)"
        out.append("  (w) %s by %s: %d actions, %d tested, %d off screen, %d hidden%s, %d of %d steps fail: %s" % (
            a, t, tot("actions"), tot("tested"), tot("off_screen"), tot("hidden"),
            " (most by " + max(by.items(), key=lambda kv: kv[1])[0] + ")" if by else "", len(fails), len(rs), "FAIL" if fails else "PASS"))
    if not wr:
        out.append("  (w) clips and cuts in view: " + (("no action_view lines: n/a" if need_clip else "n/a (no clip or cut in the log)") if on else off))
        mark("w", None)
    cost = [r for r in rows if r["kind"] == "tools_cost"]
    if cost:
        mean = [num(r, "mean_us") for r in cost if num(r, "mean_us") != float("inf")]
        out.append("      tool checks' cost: mean of the step means %.0f us, worst step mean %.0f us, worst single step %.0f us, worst view test %.0f us (info)" % (
            sum(mean) / max(1, len(mean)), max(mean or [0.0]), max(num(r, "max_us") for r in cost), max(num(r, "view_max_us") for r in cost)))
    return out


def summary_lines(paths, flags=None):
    rows, bag_now = parse(paths)
    out = ["", "self-checks (-surgeo-selfcheck 1):"]
    VERDICTS.clear()

    def mark(letter, ok):
        VERDICTS.setdefault(letter, []).append(ok)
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
    # -surgeo-selfcheck-static-levelset 1 adds static_levelset=M (statics in view on the paper's surface but not simulated, no longer in the names):
    # shown so the count is never hidden; the verdict stays the player's
    sl = [int(r["static_levelset"]) for r in cen if r.get("static_levelset", "").isdigit()]
    out.append("  (a) organs in view not on the level-set path: %s  (%d of %d steps fail%s)" % ("PASS" if cen and not bad else "FAIL", len(bad), len(cen),
               "; up to %d static organs in view have the paper's surface but are not simulated" % max(sl) if sl else ""))
    mark("a", (not bad) if cen else None)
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
        # A clip verdict line starts "step=". The information lines "SELFCHECK clip own: ..." (-surgeo-selfcheck-clip-own) and
        # "SELFCHECK clip why ..." (-surgeo-selfcheck-clip-why) share the word "clip" and are not verdicts: counted, they made a
        # phantom "clip ?" that failed every step and a "?" fail on the clip they name (runs H1 to I2, 12-03).
        if r["kind"] == "clip" and r["raw"].startswith("step="):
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
        mark("b", ok)
        cb = cb or not ok
        spec = any(r.get("with_specimen") == "1" for r in rs)
        sq = rs[0].get("squeezed", "?")
        # -surgeo-selfcheck-tools 1 adds placed_limit_mm (the tube's radius + 2 mm): a clip put on farther than that from what it squeezes
        # fails with reason placed_off_tissue (run K1: clips closed where the applier stopped, 18 to 112 mm off the tube)
        lim = rs[0].get("placed_limit_mm")
        out.append("  (b) clip %s: holds %s particles%s, pivot to nearest squeezed particle at placement %s mm%s, worst now %s mm, %d of %d steps fail%s%s (info: PCA drift worst %s mm, turn worst %s deg): %s"
                   % (k, sq, " [few particles]" if sq.isdigit() and int(sq) < FEW_PARTICLES else "", rs[0].get("d_nearest_squeezed_at_placement_mm", "n/a"),
                      " (limit %s mm: the tube's radius + 2)" % lim if lim else "",
                      "%.2f" % mm("d_nearest_squeezed_mm") if mm("d_nearest_squeezed_mm") != float("inf") else "n/a", fails, len(rs),
                      " [" + ", ".join("%s x%d" % kv for kv in sorted(reasons.items())) + "]" if reasons else "",
                      ", with the specimen from some step" if spec else "",
                      "%.1f" % mm("drift_mm") if mm("drift_mm") != float("inf") else "n/a", "%.0f" % mm("turn_deg") if mm("turn_deg") != float("inf") else "n/a",
                      "PASS" if ok else "FAIL"))
    # A clip the plan tried and the world refused (T6 -surgeo-world-clip-recount: "Plan: NOT DONE: clip with ... the world took no clip at P %")
    # leaves no clip line: attempted, not placed, so (b) fails and says why.
    for verb, on, why in PLAN["notdone"]:
        if verb == "clip":
            out.append("  (b) a clip on %s was attempted and not placed (%s): FAIL" % (on, why))
            mark("b", False)
    need_b = "clip" in PLAN["verbs"] or bool(clips)      # required only when the procedure in the log attempts a clip
    if not clips:
        if need_b:
            out.append("  (b) a clip step was attempted and there are no clip lines: FAIL")
            mark("b", False)
        else:
            out.append("  (b) n/a (the procedure places no clip)")
            mark("b", None)
    # (c) the world's own count: the last SELFCHECK bag line (DissectWorld.SelfCheck.cs:501, the world's bagged particles at a step end), else the
    # last "Plan (world): N particles ... in the bag" line. No count is a FAIL. Required only when the procedure attempts a bag step.
    wb = [r for r in rows if r["kind"] == "bag" and r.get("bagged_particles", "").isdigit()]
    need_c = "bag" in PLAN["verbs"] or bool(bag_now)
    if not need_c:
        out.append("  (c) specimen in the bag: n/a (the procedure has no bag step)")
        mark("c", None)
    elif bag_now or wb:
        last = bag_now[-1] if bag_now else (None, "(no bag action line)", False)
        n = int(wb[-1]["bagged_particles"]) if wb else last[0]
        ok = n is not None and n > 0 and not last[2]
        mark("c", ok)
        out.append("  (c) specimen in the bag by the end: %s (the world's count: %s; last bag line: %s particles of %s%s)" % ("PASS" if ok else "FAIL", "none" if n is None else n, "no count" if last[0] is None else last[0], last[1], "; the case's bag action was NOT DONE" if last[2] else ""))
    else:
        mark("c", False)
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
        depth = ("at the clamp (%.2f mm or more)" % DEPTH_CLAMP_MM) if v >= DEPTH_CLAMP_MM else "%.2f mm" % v
        out.append("  (e) %s deepest in a static organ %s (%s; limit %.1f): %s" % (t, depth, o, LIMIT_MM, "PASS" if v <= LIMIT_MM else "FAIL"))
        mark("e", v <= LIMIT_MM)
    if worst_by_tool:
        out.append("      (e) depths are measured (0.25 mm grid + the tool's radius), to the DRAWN surface: a point near an organ whose mesh moved since the bake is"
                   " taken back to its rest-pose grid by the mesh's displacement (4 mm blocks, rebuilt at most every 10 frames); a mesh whose vertex count"
                   " changed is read at its rest pose (StaticSplatRenderer.Depth.cs:40-56)")
    if not worst_by_tool:
        out.append("  (e) no static-organ depth lines (the paper surface for static organs is off, or no depth grid was kept): n/a")
        mark("e", None)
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
        mark("f", fl(worst, "worst_mm") >= 2.0)
    else:
        out.append("  (f) no lens samples (the scope was never in view, or -surgeo-selfcheck was off): n/a")
        mark("f", None)
    so = {}
    for r in rows:
        # the log names it world_organ= (DissectWorld.MotionChecks.cs); keyed on organ= only, (g) read PASS whatever the log said
        on = r.get("world_organ", r.get("organ"))
        if r["kind"] == "static_overlap" and on is not None:
            try:
                key = (on, r.get("static_organ"))
                so[key] = max(so.get(key, 0.0), float(r.get("worst_depth_mm", "0")))
            except ValueError:
                pass
    if so:
        # The line names the WORLD organ whose particles are inside; the static organ is not in it (MotionChecks.cs:198 measures one combined
        # field, StaticSolid, which keeps no organ ids). A static_organ= key is printed if the C# ever adds one.
        for (o, s), v in sorted(so.items(), key=lambda t: -t[1])[:8]:
            out.append("  (g) world organ %s inside %s: worst %.2f mm: FAIL" % (o, "static organ " + s if s else "a static organ (not named in the log)", v))
        mark("g", False)
    elif any(r["kind"] == "static_overlap" and r["verdict"] == "PASS" for r in rows):
        out.append("  (g) world particles inside static organs: none deeper than 1 mm: PASS")
        mark("g", True)
    elif any(r["kind"] == "static_overlap" for r in rows):
        out.append("  (g) world particles inside static organs: n/a (the lines read INFO: -surgeo-static-solid is off)")
        mark("g", None)
    else:
        out.append("  (g) no static_overlap lines: n/a")
        mark("g", None)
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
    for k, (c, d) in pr.items():
        mark("h", c <= 25)
    if not pr and any(r["kind"] == "organ_pair" for r in rows):
        out.append("  (h) world organs inside each other: no pair under half a spacing: PASS")
        mark("h", True)
    elif not pr:
        out.append("  (h) no organ_pair lines: n/a")
        mark("h", None)
    # (x) static organs inside each other (-surgeo-selfcheck-static-pairs 1, StaticSplatRenderer.PairCheck.cs): the player's PASS|FAIL per step
    sp = [r for r in rows if r["kind"] == "static_pair"]
    if sp:
        bad_sp = [r for r in sp if r["verdict"] == "FAIL"]
        def spd(r, k):
            try:
                return float(r.get(k, "0"))
            except ValueError:
                return 0.0
        w = max(sp, key=lambda r: spd(r, "depth_mm"))
        wa = max(sp, key=lambda r: spd(r, "worst_any_mm"))
        out.append("  (x) static organs inside each other, in view: worst %s %.2f mm (step '%s'); anywhere: %s %.2f mm; %d of %d steps fail: %s" % (
            w.get("pair", "?"), spd(w, "depth_mm"), w.get("step", "?"), wa.get("worst_any_pair", "?"), spd(wa, "worst_any_mm"), len(bad_sp), len(sp), "FAIL" if bad_sp else "PASS"))
        wr = max(sp, key=lambda r: spd(r, "rest_mm"))
        wm = max(sp, key=lambda r: spd(r, "motion_mm"))
        out.append("      (x) of it at rest (first step's overlap): worst %s %.2f mm; made by motion (the blends, the world): worst %s %.2f mm (step '%s')" % (
            wr.get("rest_pair", "?"), spd(wr, "rest_mm"), wm.get("motion_pair", "?"), spd(wm, "motion_mm"), wm.get("step", "?")))
        mark("x", not bad_sp)
    else:
        out.append("  (x) no static_pair lines (-surgeo-selfcheck-static-pairs off): n/a")
        mark("x", None)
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
        mark("d", v <= LIMIT_MM)
    if not tools:
        out.append("  (d) no tip capsule was ever in the world (-surgeo-lap-tip-colliders off, or no tool in view): n/a")
        mark("d", None)
    # (p) the procedure completes (need 6): every action of "Plan: playing ...: M actions" ends with a "done in" line. Since (b), (c) and (t) are
    # required only for what the procedure attempted, this is what stops a run cut before its clip or bag step from passing.
    if PLAN["actions"] is not None:
        ok = PLAN["done"] >= PLAN["actions"]
        # A clip, tie or cut the plan noted NOT DONE (the world refused it, or -surgeo-lap-act-guard found the jaws off the
        # structure) is work the operation did not do: the procedure is not complete even if every action "ended".
        work_notdone = [v for v, _, _ in PLAN["notdone"] if v in ("clip", "ligate", "divide", "divide_sheet", "dissect_off")]
        if work_notdone:
            ok = False
        mark("p", ok)
        # Plan.cs logs timing after failure handling too. Failure notes may
        # repeat for an action, so do not infer successes by subtraction.
        out.append("  (p) procedure: %d of %d planned actions attempted%s: %s" % (PLAN["done"], PLAN["actions"], ", %d NOT DONE notes (%s)" % (
            len(PLAN["notdone"]), ", ".join(sorted({v for v, _, _ in PLAN["notdone"]}))) if PLAN["notdone"] else "", "PASS" if ok else "FAIL"))
    else:
        out.append("  (p) procedure: no \"Plan: playing\" line (no planned procedure in the log): n/a")
        mark("p", None)
    # (t) tubes, (u) loose groups, (s) shafts: -surgeo-selfcheck-pieces 1 (TONIGHT_1130.md section 5); the player's PASS|FAIL is the verdict
    pieces = pieces_on(flags) or any(r["kind"] in ("tube", "floater", "shaft") for r in rows)
    off = "n/a (switch off)" if flags is not None else "n/a (switch off: no lines, and no flags given)"

    def num(r, k):
        try:
            return float(r.get(k, "0"))
        except ValueError:
            return float("inf")
    tubes = {}
    for r in rows:
        if r["kind"] == "tube":
            tubes.setdefault(r.get("name", "?"), []).append(r)
    for k, rs in sorted(tubes.items()):
        fails = [r for r in rs if r["verdict"] != "PASS"]
        mark("t", not fails)
        # small= / small_particles= (newchecks after review C): pieces under the size rule that are not cut slivers; FAIL also over 1 % of the tube
        out.append("  (t) tube %s: %d of %d steps fail%s: %s" % (k, len(fails), len(rs), " (first at step %s: %s pieces, expected %s%s)" % (
            fails[0].get("step", "?"), fails[0].get("pieces", "?"), fails[0].get("expected", "?"),
            ", %s small pieces of %s particles" % (fails[0]["small"], fails[0].get("small_particles", "?")) if "small" in fails[0] else "") if fails else "", "FAIL" if fails else "PASS"))
    need_t = bool(PLAN["tubes"]) or bool(tubes)      # tube tissue in the case's anatomy ("Anatomy: '<name>' (tube)"), or tube lines
    if not tubes:
        out.append("  (t) tubes in one piece until divided: " + (("no tube lines: n/a" if need_t else "n/a (no tube tissue in the procedure)") if pieces else off))
        mark("t", None)
    fl = [r for r in rows if r["kind"] == "floater"]
    if fl:
        fails = [r for r in fl if r["verdict"] != "PASS"]
        w = max(fl, key=lambda r: num(r, "particles"))
        mark("u", not fails)
        # held_by=distance near_held=N (newchecks after review C): groups kept attached only by the hold's distance rule; info, not the verdict
        nh = [int(r["near_held"]) for r in fl if r.get("near_held", "").isdigit()]
        out.append("  (u) loose groups (no path to a pinned, glued, held or bagged particle): worst at step %s: %s groups, %s particles, largest %s; %d of %d steps fail%s: %s"
                   % (w.get("step", "?"), w.get("loose", "?"), w.get("particles", "?"), w.get("largest", "?"), len(fails), len(fl),
                      "; up to %d groups attached only by the hold's distance rule (info)" % max(nh) if nh else "", "FAIL" if fails else "PASS"))
    else:
        out.append("  (u) loose groups: " + ("no floater lines: n/a" if pieces else off))
        mark("u", None)
    sh = {}
    for r in rows:
        if r["kind"] == "shaft":
            sh.setdefault(r.get("tool", "?"), []).append(r)
    for t, rs in sorted(sh.items()):
        fails = [r for r in rs if r["verdict"] != "PASS"]
        w = max(rs, key=lambda r: num(r, "depth"))
        mark("s", not fails)
        out.append("  (s) %s shaft deepest %s mm into %s, %d of %d steps fail: %s" % (t, w.get("depth", "?"), w.get("into", "?"), len(fails), len(rs), "FAIL" if fails else "PASS"))
    if not sh:
        out.append("  (s) instrument shafts in tissue: " + ("no shaft lines: n/a" if pieces else off))
        mark("s", None)
    # (k), (r), (n), (w): -surgeo-selfcheck-tools 1
    tools = tools_on(flags) or any(r["kind"] in TOOL_KINDS for r in rows)
    need_w = tools and ("clip" in PLAN["verbs"] or any(r["kind"] == "action_view" for r in rows))
    out += tool_lines(rows, mark, tools, off, "clip" in PLAN["verbs"])
    # (o) see-through (-surgeo-selfcheck-holes 1, DissectWorld.SeeThrough.cs) and (i) the pictures (hole_image_check.py, offline)
    holes = holes_on(flags) or any(r["kind"] == "see_through" for r in rows)
    out += see_through_lines(rows, mark, holes, off)
    need_i = False
    if holes:
        il, need_i = image_lines(paths, mark)
        out += il
    else:
        out.append("  (i) holes and seams in the pictures: " + off)
        mark("i", None)
    ck = [r for r in rows if r["kind"] == "checksum"]
    if ck:      # bench.py compares the lines themselves between runs; the end-of-run line has step = last procedure step + 1000
        out.append("  checksum: %d lines, %s (info)" % (len(ck), "with the end-of-run line" if any(num(r, "step") >= 1000 for r in ck) else "no end-of-run line"))
    # the verdict line: always printed, always last
    bad = []
    for x in GATE_LETTERS:
        if (x in "tus" and not pieces) or (x == "b" and not need_b) or (x == "c" and not need_c) or (x == "t" and not need_t) \
                or (x in "krn" and not tools) or (x == "w" and not need_w) or (x == "o" and not holes) or (x == "i" and not need_i):
            continue
        v = VERDICTS.get(x, [])
        if False in v:
            bad.append(x)
        elif True not in v:
            bad.append(x + " n/a")
    out.append("GATE: PASS" if not bad else "GATE: FAIL (%s)" % ", ".join(bad))
    return out


# --selftest. The real_* fixtures are stored player logs (D:/SurgeoArchive/regress/TAG/lprobe_*.log) trimmed to the lines this file reads
# (SELFCHECK, converted on demand, the bag lines, the lining bake, the scope gas); real_wall_adrenal and real_fast10_adrenal keep only the
# first 8 names of each census list (size; the census verdict is unchanged). The handmade_* fixtures are written by hand where no stored run
# gives the case: no stored run passes (a), (e) or (g), and none has the (t), (u), (s) lines yet (their C# is new).
# Each entry: file, flags, expected verdict per letter (True PASS, False FAIL, None n/a).
FIXTURES = [
    ("real_clipcheck_ls.log", None, {"a": False, "b": False, "c": True, "d": True, "e": False, "f": False, "g": False, "h": False}),
    ("real_fillshade_ls.log", None, {"b": False, "c": True, "f": True, "h": False}),      # clip 3 empty group, clip 6 torn; the lens kept 4.5 mm
    ("real_final2_ls.log", None, {"b": True, "c": True, "d": True, "g": False}),          # 6 of 6 clips held
    ("real_wall_adrenal.log", None, {"b": True, "c": True, "d": False, "g": False, "h": False}),   # hook 4.39 mm in particles
    ("real_fast3_ls.log", None, {"h": True}),                                            # no organ pair over 25
    ("real_fast10_adrenal.log", None, {"c": False, "p": True}),                          # bag NOT DONE (31 joins would tear), world count 0; 20 of 20 done
    ("real_fast9_adrenal.log", None, {"p": False, "c": None}),                           # cut at the time limit: 15 of 20 actions, no bag step reached
    ("handmade_all_pass.log", "-surgeo-selfcheck 1 -surgeo-selfcheck-pieces 1", {x: True for x in GATE_LETTERS if x != "i"}),   # (i): no stills beside it, n/a and not required
    ("handmade_b_no_clip_step.log", "-surgeo-selfcheck-pieces 1", {"b": None, "t": None, "c": True, "p": True}),   # no clip step, no tube tissue
    ("handmade_b_clip_refused.log", None, {"b": False}),                                 # T6: "the world took no clip at 60 %"
    ("handmade_b_attempted_no_lines.log", None, {"b": False}),                           # a clip step, no clip lines
    ("handmade_pieces_fail.log", "-surgeo-selfcheck-pieces 1", {"t": False, "u": False, "s": False}),
    ("handmade_c_bag_done_no_count.log", None, {"c": False}),                            # "done" with no world count: was "1 particles", PASS
    ("handmade_e_clamp.log", None, {"e": False}),
    ("handmade_g_info_only.log", None, {"g": None}),                                     # INFO lines only: was PASS
    ("handmade_a_static_levelset.log", None, {"a": False}),                              # census with static_levelset=M, one step failing
    ("handmade_tools_fail.log", None, {"k": False, "r": False, "n": False, "w": False}),  # run I5's faults: shafts crossed, a shaft in the liver, a clip out of sight
    ("handmade_b_placed_off.log", None, {"b": False, "w": False}),                       # run K1: a clip closed 22 mm off the tube, one by no tool
    ("handmade_o_see_through.log", None, {"o": False}),                                  # run L1's still 09 as the player would see it: the lining's slits; one step unavailable
]
# (i) is tested on drawn scope pictures (hole_image_check._synthetic) written to a temporary run folder with a copy of a fixture log (selftest).


def selftest():
    import os
    d = os.path.join(os.path.dirname(os.path.abspath(__file__)), "selfcheck_fixtures")
    bad, seen = [], {x: set() for x in GATE_LETTERS}

    def run(name, flags=None):
        return summary_lines([os.path.join(d, name)], flags) if flags is not None else summary_lines([os.path.join(d, name)])

    def got(x):
        v = VERDICTS.get(x, [])
        return False if False in v else (True if True in v else None)
    for name, flags, want in FIXTURES:
        if not os.path.exists(os.path.join(d, name)) or os.path.getsize(os.path.join(d, name)) > 200 * 1024:
            bad.append("%s: missing or over 200 KB" % name)
            continue
        out = run(name, flags)
        if not out[-1].startswith("GATE: "):
            bad.append("%s: the last line is not the GATE line" % name)
        for x, w in want.items():
            if got(x) != w:
                bad.append("%s: (%s) gave %s, expected %s" % (name, x, got(x), w))
            if w is not None:
                seen[x].add(w)
    # (i): a temporary run folder with drawn scope stills (a slit: FAIL; plain and highlights: PASS), the (o) fixture's log beside them
    import shutil
    import tempfile
    for kinds, want_i in ((("plain", "slit"), False), (("plain", "highlight"), True)):
        tmp = tempfile.mkdtemp(prefix="holecheck_selftest_")
        try:
            os.makedirs(os.path.join(tmp, "shots_t"))
            sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
            import hole_image_check
            for k, kind in enumerate(kinds):
                hole_image_check._synthetic(kind).save(os.path.join(tmp, "shots_t", "%02d_%s.png" % (4 + k, kind)))
            shutil.copy(os.path.join(d, "handmade_all_pass.log"), os.path.join(tmp, "lprobe_t.log"))
            out = summary_lines([os.path.join(tmp, "lprobe_t.log")], "-surgeo-selfcheck 1 -surgeo-selfcheck-pieces 1 -surgeo-selfcheck-holes 1")
            if got("i") != want_i or not any(l.startswith("  (i) holes and seams in the pictures (") for l in out) \
                    or out[-1] != ("GATE: PASS" if want_i else "GATE: FAIL (i)"):
                bad.append("(i) drawn stills %s: (i) gave %s, expected %s; %s" % ("+".join(kinds), got("i"), want_i, out[-1]))
            seen["i"].add(want_i)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)
    for x in GATE_LETTERS:      # every check has been shown to fail and to pass
        if seen[x] != {True, False}:
            bad.append("(%s) lacks a %s fixture" % (x, " and a ".join(sorted({"failing", "passing"} - {("passing" if v else "failing") for v in seen[x]}))))
    # the GATE line
    if run("handmade_all_pass.log", "-surgeo-selfcheck-pieces 1")[-1] != "GATE: PASS":
        bad.append("all-pass fixture: GATE not PASS")
    out = run("real_final2_ls.log", "-surgeo-selfcheck 1 -surgeo-selfcheck-pieces 1")
    if out[-1] != "GATE: FAIL (a, e, f, g, h, t n/a, u n/a, s n/a)":
        bad.append("switch on, no piece lines: %s" % out[-1])
    out = run("real_final2_ls.log", "-surgeo-selfcheck 1")
    if out[-1] != "GATE: FAIL (a, e, f, g, h)" or not any(l.startswith("  (t) ") and l.endswith("n/a (switch off)") for l in out):
        bad.append("switch off: (t) must read n/a (switch off) and not gate: %s" % out[-1])
    if run("real_final2_ls.log")[-1] != "GATE: FAIL (a, e, f, g, h)":      # the chain scripts' call, no flags
        bad.append("no flags: %s" % run("real_final2_ls.log")[-1])
    out = summary_lines([os.path.join(d, "no_such.log")])
    if out[-1] != "GATE: FAIL (a n/a, d n/a, e n/a, f n/a, g n/a, h n/a, p n/a)":
        bad.append("no log: %s" % out[-1])
    # required only when attempted: no clip step / no tube tissue do not gate; a refused or line-less clip step does; a cut run fails (p)
    out = run("handmade_b_no_clip_step.log", "-surgeo-selfcheck-pieces 1")
    if out[-1] != "GATE: PASS" or "  (b) n/a (the procedure places no clip)" not in out or "  (t) tubes in one piece until divided: n/a (no tube tissue in the procedure)" not in out:
        bad.append("no clip step / no tube tissue must not gate: %s" % out[-1])
    out = run("handmade_b_clip_refused.log")
    if "  (b) a clip on duct was attempted and not placed (the world took no clip at 60 %): FAIL" not in out or out[-1] != "GATE: FAIL (a n/a, b, d n/a, e n/a, f n/a, g n/a, h n/a, p)" \
            or not any(l.startswith("  (b) clip Clip on duct 1: holds 5 particles [few particles],") and l.endswith(": PASS") for l in out):
        bad.append("(b) refused clip: %s" % out[-1])
    if "  (b) a clip step was attempted and there are no clip lines: FAIL" not in run("handmade_b_attempted_no_lines.log"):
        bad.append("(b) attempted, no lines")
    out = run("real_fast9_adrenal.log")
    if "  (p) procedure: 15 of 20 planned actions attempted: FAIL" not in out or "c" in out[-1].replace("GATE: FAIL (", "").rstrip(")").split(", "):
        bad.append("(p) cut run: %s" % out[-1])
    if not any(l.startswith("  (b) clip Clip on cystic_artery 3: holds 1 particles [few particles],") and l.endswith(": PASS") for l in run("real_final2_ls.log")):
        bad.append("(b) final2_ls clip 3 must show holds 1 [few particles], verdict unchanged")
    # T10 after review C: tube small= / small_particles=, floater held_by= / near_held= (old lines without them still parse; the verdict is the player's)
    out = run("handmade_pieces_fail.log", "-surgeo-selfcheck-pieces 1")
    if "  (t) tube Artery (vessel): 1 of 2 steps fail (first at step 2: 2 pieces, expected 2, 1 small pieces of 40 particles): FAIL" not in out \
            or "  (t) tube Duct (vessel): 1 of 2 steps fail (first at step 2: 5 pieces, expected 1, 3 small pieces of 12 particles): FAIL" not in out \
            or "  (t) tube Vein (vessel): 0 of 1 steps fail: PASS" not in out \
            or not any(l.startswith("  (u) ") and "up to 2 groups attached only by the hold's distance rule (info)" in l and l.endswith(": FAIL") for l in out) \
            or "  (s) Scissors 1 shaft deepest 0.00 mm into none, 0 of 1 steps fail: PASS" not in out:
        bad.append("T10 review C keys")
    if not any(l.startswith("  (u) ") and "up to 1 groups attached only" in l and l.endswith(": PASS") for l in run("handmade_all_pass.log")):
        bad.append("near_held must not change the (u) verdict")
    # the fixed lines read as they should
    out = run("handmade_e_clamp.log")
    if not any("Grasper 1 deepest in a static organ at the clamp (31.75 mm or more)" in l for l in out) or not any("Hook 1 deepest in a static organ 8.00 mm" in l for l in out):
        bad.append("(e) clamp label")
    out = run("real_wall_adrenal.log")
    if not any(l.startswith("  (g) world organ FJ2572 Transverse colon inside a static organ") for l in out) or any("inside static organ FJ2572" in l for l in out):
        bad.append("(g) must name the world organ as the world organ")
    out = run("handmade_c_bag_done_no_count.log")
    if not any(l.startswith("  (c) specimen in the bag by the end: FAIL (the world's count: none") for l in out):
        bad.append("(c) no count must FAIL")
    if not any(l.startswith("  (c) specimen in the bag by the end: PASS (the world's count: 5791;") for l in run("real_clipcheck_ls.log")):
        bad.append("(c) must read the world's 5791")
    if "  checksum: 3 lines, with the end-of-run line (info)" not in run("handmade_all_pass.log"):
        bad.append("checksum count")
    # the census's static_levelset key (-surgeo-selfcheck-static-levelset 1): parsed with and without the bracketed names, shown, verdict unchanged
    out = run("handmade_a_static_levelset.log")
    if got("a") is not False or not any(l.startswith("  (a) organs in view not on the level-set path: FAIL  (1 of 2 steps fail; up to 14 static organs in view have the paper's surface but are not simulated)") for l in out) \
            or not any(l.endswith("1 steps  static:Static organ D") for l in out):
        bad.append("(a) static_levelset key")
    if not any("; up to 14 static organs in view" in l for l in run("handmade_all_pass.log")) or any("static organs in view have" in l for l in run("real_final2_ls.log")):
        bad.append("(a) static_levelset shown only when the key is there")
    # (k), (r), (n), (w): -surgeo-selfcheck-tools 1. Off and no lines: not gated; on and no lines: n/a fails; the I5-like fixture fails all four
    out = run("real_final2_ls.log", "-surgeo-selfcheck 1 -surgeo-selfcheck-tools 1")
    if out[-1] != "GATE: FAIL (a, e, f, g, h, k n/a, r n/a, n n/a, w n/a)":
        bad.append("tools switch on, no tool lines: %s" % out[-1])
    out = run("handmade_tools_fail.log")
    if not out[-1].endswith("k, r, n, w)")             or "  (k) tools Clip applier 1 | Grasper 2: worst overlap 3.10 mm (shaft x shaft; limit 0.5), closest gap -3.10 mm, 1 of 1 steps fail: FAIL" not in out             or "  (r) Clip applier 1 in an organ: worst 24.00 mm (Liver, particles round it, its shaft; limit 1.0), 1 of 1 steps fail: FAIL" not in out             or "  (r) Grasper 2 in an organ: worst 3.25 mm (Parenchyma of pancreas, static as built, its working end; limit 1.0), 1 of 1 steps fail: FAIL" not in out             or "  (n) Clip applier 1 sent 3 times to a goal with no clear way: worst 24.00 mm in Liver (particles round the shaft), 1 of 1 steps fail: FAIL" not in out             or "  (w) clip by Clip applier 1: 3 actions, 3 tested, 0 off screen, 2 hidden (most by world Gall bladder (14 particles on the line)), 1 of 1 steps fail: FAIL" not in out             or "  (w) cut by Scissors 1: 12 actions, 1 tested, 0 off screen, 0 hidden, 0 of 1 steps fail: PASS" not in out:
        bad.append("tools fail fixture: %s" % out[-1])
    # (b) placed_off_tissue and (w) by no tool (-surgeo-selfcheck-tools 1, run K1)
    out = run("handmade_b_placed_off.log")
    if not any(l.startswith("  (b) clip Clip on artery 1: holds 67 particles, pivot to nearest squeezed particle at placement 22.32 mm (limit 2.90 mm: the tube's radius + 2),")
               and "[placed_off_tissue x1]" in l and l.endswith(": FAIL") for l in out)             or not any(l.startswith("  (b) clip Clip on artery 2: holds 70 particles, pivot to nearest squeezed particle at placement 0.80 mm (limit 2.90 mm") and l.endswith(": PASS") for l in out)             or not any(l.startswith("  (w) clip by no tool (made where no jaws were): 1 actions, 1 tested, 1 off screen, 0 hidden (most by no tool at the clip:") and l.endswith(": FAIL") for l in out):
        bad.append("(b) placed off / (w) by no tool")
    out = run("handmade_all_pass.log")
    if "  (n) Clip applier 1 sent 1 times to a goal with no clear way: worst 0.40 mm in Organ A (particles in the shaft), 0 of 1 steps fail: PASS" not in out             or "  (k) tool against tool: no two tools in the body together: PASS" in out or not any(l.startswith("      tool checks' cost:") for l in out):
        bad.append("tools all-pass lines")
    # (o): the player's verdict, an unavailable step fails, INFO steps are not tested; off and no lines: not gated
    out = run("handmade_o_see_through.log")
    if out[-1] != "GATE: FAIL (a n/a, d n/a, e n/a, f n/a, g n/a, h n/a, o)" \
            or not any(l.startswith("  (o) what the scope sees through gaps") and "2 of 3 steps fail; 1 steps unavailable" in l and "1 steps not tested" in l
                       and "worst step 'Peritoneum over the triangle': 32 of 1700 samples (1.88%) - nothing drawn 1, outside the cavity 21 (2 of them on world tissue), past a static surface 4, past world tissue 6, seams 3" in l
                       and l.endswith(": FAIL") for l in out) \
            or not any(l.startswith("        step 'Peritoneum over the triangle': at 28 % across") for l in out) \
            or "  (i) holes and seams in the pictures: n/a (no stills saved beside the log)" not in out:
        bad.append("(o) see-through fixture: %s" % out[-1])
    if not any(l.startswith("  (o) what the scope sees through gaps") and l.endswith(": PASS") for l in run("handmade_all_pass.log")):
        bad.append("(o) all-pass")
    out = run("real_final2_ls.log", "-surgeo-selfcheck 1 -surgeo-selfcheck-holes 1")
    if out[-1] != "GATE: FAIL (a, e, f, g, h, o n/a)":
        bad.append("holes switch on, no see_through lines: %s" % out[-1])
    print("selftest FAIL: " + "; ".join(bad) if bad else "selftest OK (%d fixtures; every check of %s fails on one and passes on one)" % (len(FIXTURES), ", ".join(GATE_LETTERS)))
    return 1 if bad else 0


if __name__ == "__main__":
    if "--selftest" in sys.argv:
        sys.exit(selftest())
    args, flags = sys.argv[1:], None
    if "--flags" in args:
        i = args.index("--flags")
        flags, args = (args[i + 1] if i + 1 < len(args) else ""), args[:i] + args[i + 2:]
    print("\n".join(summary_lines(args, flags)))

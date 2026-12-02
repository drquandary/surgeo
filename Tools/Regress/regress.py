"""Surgeo regression check: reads one case's timing log, probe log and step stills, writes metrics,
and compares them with the locked baseline so a fix that once landed can't quietly come undone.

    python regress.py CASE TAG LPERF_LOG LPROBE_LOG SHOTS_DIR [--accept]

Exit code 0 = no regression against baseline.json, 1 = regression (or a run that did not finish),
2 = no baseline yet for this case (run again with --accept to lock one in).

The check is a ratchet, not the absolute no-clipping gate (lap_gate.ps1, which every scene still fails):
each number may only stay level or get better. When a fix makes a number better, run with --accept so the
better number becomes the new floor. Real time is checked the same way, per step (the sim must stay real time).
"""
import json, os, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
BASE = os.environ.get("REGRESS_BASELINE") or os.path.join(HERE, "baseline.json")  # REGRESS_BASELINE: test with a temp copy

# metric -> (direction, absolute slack, relative slack). "low" = lower is better.
# Slack covers run-to-run noise measured on the PC (e.g. drawn jumps vary ~20 % between identical runs).
RULES = {
    "finished":              ("high", 0, 0),
    "steps_done":            ("high", 0, 0),
    "inside_splats":         ("high", 0, 0.10),   # organs filled through (hollow organs come back if this drops)
    "world_particles":       ("high", 0, 0.05),
    "shaft_in_soft":         ("low", 5, 0.20),
    "cannula_in_soft":       ("low", 5, 0.20),
    "soft_in_static":        ("low", 20, 0.20),
    "behind_lining":         ("low", 20, 0.20),
    "jaws_most_mm":          ("low", 1.0, 0),
    # the appendectomy's endoloop path runs through 85 mm of organs to its goal (step 11): 6 to 16 mm left in the shaft
    # in identical builds (waves 2-4, 2026-11-19); the cholecystectomy's is 0
    "organ_in_shaft_mm":     ("low", 4.0, 0),
    "lining_in_shaft_mm":    ("low", 1.0, 0),
    "cavity_outside_port":   ("low", 0, 0),
    "wall_past_cannula":     ("low", 0, 0),
    "drawn_jumps":           ("low", 30, 0.25),
    "shown_hidden":          ("low", 1, 0),
    # over the whole run: bimodal from the bag step (29-32 or 39-48 mm in ten runs of one build, waves 1-4, 2026-11-19),
    # so only a jump past that spread counts; gb_stretch_attached_mm is the guarded one
    "gb_stretch_mm":         ("low", 10.0, 0),
    "gb_inverted":           ("low", 50, 0.20),
    # the stretch while the gall bladder is still attached (steps before the bag, 15): from step 16 the census measures
    # the specimen packed in its bag, which dominated gb_stretch_mm (w0: 13.4 mm attached, 30.5 mm in the bag)
    "gb_stretch_attached_mm": ("low", 1.5, 0),
    "hole_px_max":           ("low", 1500, 0.25),  # pure-black pixels inside the scope circle (holes, dark wedge)
    "hole_shots":            ("low", 1, 0),        # stills with a hole over 2,000 px
    # the particle world's own overlap of two organs (the solver's stats, mean over 150 steps; the worst window of the
    # run): what "organs inside organs" is in the paper's method. The surface probe's soft_in_static measures the old
    # soft bodies against the static organs' meshes as built, which the world's organs have left (the tilt slides them).
    "world_overlap_half":    ("low", 20, 0.25),    # pairs past half a particle's radius
    "world_overlap_one":     ("low", 3, 0.25),     # pairs past a whole radius
    "world_deepest_mm":      ("low", 0.25, 0),     # deepest overlap ever (mm)
    # the appendectomy's specimen: the free piece the scissors cut off (particles of the old appendix body). The old
    # default cut off the appendix (3,760); with the paper's grid and the old hold points it cut a 20-52 particle
    # sliver or nothing (w2grid, w4app, w6appplan), which no other number showed
    "app_free_piece":        ("high", 0, 0.30),
    # a procedure played from a description (-surgeo-agent-plan): the generic checks (Phase 4c), any surgery
    "plan_not_done":         ("low", 0, 0),        # actions the runner could not do (no port, not in the scene, ...)
    "plan_not_through":      ("low", 0, 0),        # structures divided but still in one piece
    "plan_unclosed":         ("low", 0, 0),        # divided without their clips or ties
    "plan_collateral":       ("low", 0, 0),        # structures cut that the description never set out to cut
    # the specimen check and splat census lines (the last check of the run; the worst census of the run)
    "specimen_pinned_bagged": ("low", 0, 0),
    "specimen_glue_left":    ("low", 0, 0),
    "specimen_riders_both":  ("low", 0, 0),
    "specimen_stump_held":   ("high", 0, 0.2),
    # the bag's joins torn between bagged and staying tissue (0 when every join was divided first), and the specimen
    # actually bagged (0 when a held specimen was kept in the patient: it must not read as a better run)
    "specimen_torn":         ("low", 0, 0),
    "specimen_bagged":       ("high", 0, 0.2),
    "splat_unbound_most":    ("low", 50, 0.25),
    "splat_spare_share_most": ("low", 0.1, 0),
    "splat_both_sides_most": ("low", 20, 0.25),
    "frame_median_worst_ms": ("low", 4.0, 0),
    "frame_over_100":        ("low", 10, 0.30),
    "frame_over_250":        ("low", 2, 0),
    "frame_longest_ms":      ("low", 150, 0.30),
}

TEAR_ALLOWANCE = 10   # blocks a bag may part from staying tissue (the plan's bag check allows the same)

BAG_CRUMBS_MAX = 5    # pinned cut debris pieces the bag may take away with the specimen (a safety net: the builder should leave none)

def crumb_gate(cur):
    if cur.get("bag_crumbs", 0) > BAG_CRUMBS_MAX:
        return "bag crumbs: %d pieces of cut debris taken away with the specimen, allowed %d" % (cur["bag_crumbs"], BAG_CRUMBS_MAX)
    return None

def torn_gate(cur):
    """Gate, not a ratchet: a specimen that left by tearing more than the allowance is a false success. None when fine."""
    if "specimen_torn" not in cur: return None
    if cur["specimen_torn"] > TEAR_ALLOWANCE:
        return "specimen torn out: %d blocks torn, allowed %d" % (cur["specimen_torn"], TEAR_ALLOWANCE)
    return None

def readback_gate(cur):
    """Gate: a built dissect world must have applied at least one GPU readback. None when fine or when no world was built."""
    if "world_particles" not in cur and "world_readbacks" not in cur: return None
    if cur.get("world_readbacks", 0) < 1:
        return "dissect world built but applied %d GPU readbacks (floor 1): the tissue never read back" % cur.get("world_readbacks", 0)
    return None

BUILT_PIECES_TARGET = 0   # extra pieces over all tubes at the build: a tube is one rod
READBACK_LAG_MAX = 8      # steps the state may lag the solver, mean of the periodic lines over the run

def pieces_gate(cur):
    """Gate: a tube built in more than one piece of 50 particles or more (the plan's 'built pieces' error lines). None when fine."""
    n = cur.get("built_pieces_extra")
    if n is not None and n > BUILT_PIECES_TARGET:
        return "tubes built in pieces: %d extra pieces of at least 50 particles over the tubes (target %d)" % (n, BUILT_PIECES_TARGET)
    return None

def lag_gate(cur):
    """Gate: the state read back must not run far behind the solver. world_readback_lag is the mean over the run of the
    periodic lines' 'state N steps behind' (each a mean over 150 steps): the median over the run without its first and last
    window, set only when at least 3 windows remain (else not gated). None when fine or not gated."""
    v = cur.get("world_readback_lag")
    if v is not None and v > READBACK_LAG_MAX:
        return "the world's state ran %.1f steps behind the solver (mean over the run, allowed %d)" % (v, READBACK_LAG_MAX)
    return None

def read(path):
    if not path or not os.path.exists(path):
        return ""
    with open(path, "rb") as f:
        b = f.read()
    if b[:2] in (b"\xff\xfe", b"\xfe\xff"):
        return b.decode("utf-16", "replace")
    return b.decode("utf-8", "replace")

def last(pattern, text):
    m = None
    for m in re.finditer(pattern, text):
        pass
    return m

def count(line, label):
    m = re.search(re.escape(label) + r" (\d+)", line)
    return int(m.group(1)) if m else None

def most(line, label):
    m = re.search(re.escape(label) + r" \d+ \([^)]*?most ([\d.]+) mm", line)
    return float(m.group(1)) if m else None

def probe_metrics(t):
    out = {}
    out["finished"] = 1 if "demo surgery finished" in t else 0
    steps = [int(s) for s in re.findall(r"frame cost, step (\d+):", t)]
    lap_steps = [int(s) for s in re.findall(r"Jump probe step (\d+) ", t)]
    out["steps_done"] = max(steps + lap_steps + [0])
    m = last(r"Dissect world: the organs' insides: (\d+) splats", t)
    if m: out["inside_splats"] = int(m.group(1))
    m = last(r"Dissect world: built in \d+ ms: (\d+) particles", t)
    if m: out["world_particles"] = int(m.group(1))
    m = last(r"Dissect world: readbacks applied (\d+)", t)
    if m: out["world_readbacks"] = int(m.group(1))
    elif "world_particles" in out: out["world_readbacks"] = 0   # a world was built and never logged a readback
    # a tube's extra pieces at the build (LapSurgeonBase.PlanWorld WorldPiecesOnce): one error line per tube, N pieces of >= 50 particles
    tubes = {}
    for mm in re.finditer(r"Dissect world: built pieces: '([^']*)' \(tube\) is (\d+) pieces", t): tubes[mm.group(1)] = int(mm.group(2))
    if tubes or "world_particles" in out: out["built_pieces_extra"] = sum(max(0, n - 1) for n in tubes.values())
    lags = [float(x) for x in re.findall(r"Dissect world: step \d+, \d+ particles, .*?, state ([\d.]+) steps behind", t)]
    # the first window (the build) and the last (the close) read far above the steady middle: dropped; the median of the rest,
    # gated only with at least 3 left. Stall windows ("mean over 0 steps") are kept: they are what this gate is for.
    if lags:
        mid = sorted(lags[1:-1])
        out["world_readback_lag_windows"] = len(mid)
        if len(mid) >= 3: out["world_readback_lag"] = round(mid[len(mid) // 2] if len(mid) % 2 else 0.5 * (mid[len(mid) // 2 - 1] + mid[len(mid) // 2]), 2)
    m = last(r"Surface probe total: (.*)", t)
    if m:
        s = m.group(1)
        out["shaft_in_soft"] = count(s, "a shaft in a soft body's drawn surface")
        out["cannula_in_soft"] = count(s, "a cannula in a soft body")
        out["soft_in_static"] = count(s, "a soft body drawn inside a static organ, more than 3 mm,")
        out["behind_lining"] = count(s, "behind the lining, more than 3 mm,")
        # counted apart by the probe (not gated): once the clearance grid's gas leaked out of the body at the gas out
        if "gas leaked out of the body" in s: out["behind_lining_gas_lost"] = count(s, "behind the lining with the clearance grid's gas leaked out of the body, not counted,")
        # info, not gated: samples with any exempt point over 3 mm, i.e. world points lying more than 3.5 mm behind the lining at rest (the tissue's own volume in the cavity reference)
        if "more than 3.5 mm behind it at rest" in s: out["behind_lining_unreferenced"] = count(s, "behind the lining at world points lying more than 3.5 mm behind it at rest (the tissue's own volume in the cavity reference), not counted,")
        mx = re.search(r"exempt points ([\d.]+) mm", s)
        if mx and "behind_lining_unreferenced" in out: out["behind_lining_exempt_worst_mm"] = float(mx.group(1))   # info: a real drag through the wall shows here
        out["jaws_most_mm"] = most(s, "jaws in soft tissue they do not hold")
    m = last(r"Tool probe total: (.*)", t)
    if m:
        s = m.group(1)
        out["organ_in_shaft_mm"] = most(s, "tissue left in a shaft after the push")
        out["lining_in_shaft_mm"] = most(s, "lining left in a shaft")
        out["cavity_outside_port"] = count(s, "in the cavity outside a port")
        out["wall_past_cannula"] = count(s, "in the wall past its cannula")
    m = last(r"Jump probe total: (.*)", t)
    if m:
        s = m.group(1)
        out["drawn_jumps"] = count(s, "drawn jumps")
        out["shown_hidden"] = count(s, "shown or hidden in view")
    # info, not gated: the median span (ms) the jump probe judged world tissues over; a long span (over 200 ms) means the jump count says little
    mj = last(r"Jump probe world spans: jump_span_ms_median (\d+)", t)
    if mj: out["jump_span_ms_median"] = int(mj.group(1))
    ov = re.findall(r"overlapping at the end of a step \(mean over \d+ steps\): past [\d.]+ mm ([\d.]+), past [\d.]+ mm ([\d.]+), past [\d.]+ mm ([\d.]+), past [\d.]+ mm ([\d.]+); deepest [\d.]+ mm \(ever ([\d.]+) mm", t)
    if ov:
        out["world_overlap_half"] = round(max(float(o[1]) for o in ov), 1)
        out["world_overlap_one"] = round(max(float(o[2]) for o in ov), 1)
        out["world_deepest_mm"] = max(float(o[4]) for o in ov)
    cen = re.findall(r"Gall bladder census only, step \d+ at [\d.]+ s.*?not slivers \(rest volume at least 10 % of the median\) (\d+).*?longest extension ([\d.]+) mm", t)
    if cen:
        out["gb_inverted"] = max(int(a) for a, _ in cen)
        out["gb_stretch_mm"] = max(float(b) for _, b in cen)
    cen2 = re.findall(r"Gall bladder census only, step (\d+) at [\d.]+ s.*?longest extension ([\d.]+) mm", t)
    att = [float(b) for st, b in cen2 if int(st) < 15]
    if att:
        out["gb_stretch_attached_mm"] = max(att)
    m = last(r"Lap surgeon: appendix in (\d+) pieces, free piece (\d+) particles", t)
    if m: out["app_free_piece"] = int(m.group(2))
    m = last(r"Plan check total: \d+ structures, actions not done (\d+), divided but not through (\d+), divided unclosed (\d+), cut by mistake (\d+)", t)
    if m:
        out["plan_not_done"], out["plan_not_through"], out["plan_unclosed"], out["plan_collateral"] = (int(g) for g in m.groups())
    m = last(r"\[Surgeo\] Specimen check: bagged (\d+); pinned bagged (\d+); glue left (\d+); stump held (\d+); riders both sides (\d+)", t)
    mt = last(r"\[Surgeo\] Specimen check: .*?; torn (\d+)", t)
    if mt: out["specimen_torn"] = int(mt.group(1))
    mc = [int(v) for v in re.findall(r"\[Surgeo\] Dissect world: bag crumbs: (\d+) pieces", t)]
    if mc: out["bag_crumbs"] = max(mc)
    mj = last(r"\[Surgeo\] Specimen check: .*?; torn \d+ \(torn by tissue: .*?; joins (\d+)\)", t)
    if mj: out["specimen_joins"] = int(mj.group(1))
    if m:
        (out["specimen_bagged"], out["specimen_pinned_bagged"], out["specimen_glue_left"],
         out["specimen_stump_held"], out["specimen_riders_both"]) = (int(g) for g in m.groups())
    cen3 = re.findall(r"\[Surgeo\] Splat census: unbound (\d+); spare used (\d+) of (\d+); both sides (\d+)", t)
    if cen3:
        out["splat_unbound_most"] = max(int(c[0]) for c in cen3)
        out["splat_spare_share_most"] = round(max(int(c[1]) / int(c[2]) if int(c[2]) else 0.0 for c in cen3), 4)
        out["splat_both_sides_most"] = max(int(c[3]) for c in cen3)
    return {k: v for k, v in out.items() if v is not None}

def perf_metrics(t):
    out, per_step = {}, {}
    for m in re.finditer(r"frame cost, step (\d+): (\d+) frames, median ([\d.]+) ms, p95 ([\d.]+) ms, p99 ([\d.]+) ms, [\d.]+ % over 33.3 ms, (\d+) over 100 ms, (\d+) over 250 ms, the longest (\d+) ms", t):
        st = int(m.group(1))
        per_step[st] = float(m.group(3))
        out["frame_over_100"] = out.get("frame_over_100", 0) + int(m.group(6))
        out["frame_over_250"] = out.get("frame_over_250", 0) + int(m.group(7))
        out["frame_longest_ms"] = max(out.get("frame_longest_ms", 0), int(m.group(8)))
    if per_step:
        out["frame_median_worst_ms"] = max(per_step.values())
        out["steps_over_33ms"] = sorted(s for s, v in per_step.items() if v > 33.5)
    out["perf_finished"] = 1 if "demo surgery finished" in t else 0
    return out, per_step

def hole_metrics(shots):
    """Pure black inside the scope circle = camera clear colour through a hole (dark wedge, holes in organs/lining)."""
    if not shots or not os.path.isdir(shots):
        return {}, {}
    try:
        import numpy as np
        from PIL import Image
    except ImportError:
        return {}, {}
    per = {}
    names = [n for n in sorted(os.listdir(shots)) if n.lower().endswith((".png", ".jpg")) and re.match(r"\d+", n)]
    nums = [int(re.match(r"\d+", n).group(0)) for n in names]
    lo, hi = (min(nums) + 3, max(nums) - 2) if nums else (0, 0)
    for name in names:
        n = int(re.match(r"\d+", name).group(0))
        if n < lo or n > hi:   # skin, ports in, closing: the scope is outside the cavity
            continue
        im = np.asarray(Image.open(os.path.join(shots, name)).convert("RGB")).astype(np.int16)
        h, w, _ = im.shape
        cx, cy, r = w * 639 / 1280, h * 360 / 720, h * 397 / 720 * 0.96
        yy, xx = np.mgrid[0:h, 0:w]
        inside = (xx - cx) ** 2 + (yy - cy) ** 2 < r * r
        black = (im.max(axis=2) <= 4) & inside
        # if the whole circle is near black the scope is outside the body (skin steps): skip
        if inside.sum() and black.sum() > 0.6 * inside.sum():
            continue
        per[name] = int(black.sum())
    if not per:
        return {}, {}
    return {"hole_px_max": max(per.values()), "hole_shots": sum(1 for v in per.values() if v > 2000)}, per

def compare(case, cur, base, strict=False):
    regress, better = [], []
    for k, (way, ab, rel) in RULES.items():
        if k not in cur or k not in base:
            if strict and k in base:      # --strict-missing: a metric the baseline has and this run lacks fails
                regress.append(f"{k}: missing in this run (baseline {base[k]})")
            continue
        c, b = cur[k], base[k]
        slack = max(ab, abs(b) * rel)
        if way == "low":
            if c > b + slack: regress.append(f"{k}: {c} (baseline {b}, allowed up to {b + slack:g})")
            elif c < b - slack: better.append(f"{k}: {c} (baseline {b})")
        else:
            if c < b - slack: regress.append(f"{k}: {c} (baseline {b}, allowed down to {b - slack:g})")
            elif c > b + slack: better.append(f"{k}: {c} (baseline {b})")
    return regress, better

def selftest():
    NL = chr(10)
    log = NL.join(["noise",
           "[Surgeo] Specimen check: bagged 5; pinned bagged 9; glue left 9; stump held 9; riders both sides 9",
           "[Surgeo] Splat census: unbound 10; spare used 2 of 8; both sides 3",
           "[Surgeo] Splat census: unbound 40; spare used 6 of 8; both sides 1",
           "[Surgeo] Splat census: unbound 25; spare used 1 of 8; both sides 7",
           "[Surgeo] Specimen check: bagged 120; pinned bagged 1; glue left 2; stump held 3; riders both sides 4; torn 6", ""])
    got = probe_metrics(log)
    want = {"specimen_bagged": 120, "specimen_pinned_bagged": 1, "specimen_glue_left": 2, "specimen_stump_held": 3,
            "specimen_riders_both": 4, "specimen_torn": 6, "splat_unbound_most": 40, "splat_spare_share_most": 0.75, "splat_both_sides_most": 7}
    bad = [f"{k}: got {got.get(k)} want {v}" for k, v in want.items() if got.get(k) != v]
    # the torn gate: at most 10 blocks; the tail "(torn by tissue: ...; joins J)" is read when present, and an old line without it is gated the same
    tl = lambda n, j: probe_metrics("[Surgeo] Specimen check: bagged 5; pinned bagged 0; glue left 0; stump held 0; riders both sides 0; torn %d (torn by tissue: sheet %d; joins %d)" % (n, n, j))
    for n, j, fail in ((10, 40, False), (11, 40, True), (11, 3000, True), (0, 0, False)):
        if bool(torn_gate(tl(n, j))) != fail: bad.append("torn gate: torn %d of %d joins: expected %s" % (n, j, "fail" if fail else "pass"))
    if tl(7, 99).get("specimen_joins") != 99: bad.append("specimen_joins not read")
    if torn_gate(probe_metrics("[Surgeo] Specimen check: bagged 5; pinned bagged 0; glue left 0; stump held 0; riders both sides 0; torn 11")) is None: bad.append("torn gate: an old line without the tail is gated on 10")
    cl = lambda n: probe_metrics("[Surgeo] Dissect world: bag crumbs: %d pieces, 33 particles, taken away." % n)
    if cl(3).get("bag_crumbs") != 3 or crumb_gate(cl(5)) or not crumb_gate(cl(6)): bad.append("bag crumbs metric or gate")
    if "bag_crumbs" in probe_metrics("nothing"): bad.append("bag_crumbs appeared without the line")
    old = probe_metrics("Dissect world: built in 5 ms: 100 particles")
    if any(k.startswith(("specimen_", "splat_")) for k in old): bad.append("metrics appeared without the lines: %s" % old)
    if old.get("world_particles") != 100: bad.append("existing metric changed")
    rb = lambda *ls: readback_gate(probe_metrics(NL.join(ls)))
    B = "Dissect world: built in 5 ms: 100 particles"
    if rb(B, "[Surgeo] Dissect world: readbacks applied 0 (whole run, step 150).", "[Surgeo] Dissect world: readbacks applied 140 (whole run, step 300).") is not None: bad.append("readback gate: last value 140 must pass")
    if rb(B, "[Surgeo] Dissect world: readbacks applied 5 (whole run, step 150).", "[Surgeo] Dissect world: readbacks applied 0 (whole run, step 300).") is None: bad.append("readback gate: last value 0 must fail")
    if rb(B) is None: bad.append("readback gate: world built with no line must fail")
    if rb("noise") is not None: bad.append("readback gate: no world must not be gated")
    if probe_metrics(B + NL + "[Surgeo] Dissect world: readbacks applied 7 (whole run, step 9, final).").get("world_readbacks") != 7: bad.append("world_readbacks not read")
    # built pieces: extra pieces summed over the tubes (a tube of N pieces adds N - 1), gated at 0
    PL = "[Surgeo] Dissect world: built pieces: '%s' (tube) is %d pieces of >= 50 particles (sizes 3457, 1466)"
    one = probe_metrics(B + NL + PL % ("Splenic artery", 2))
    if one.get("built_pieces_extra") != 1 or pieces_gate(one) is None: bad.append("built pieces: one tube in 2 pieces must read 1 and fail")
    two = probe_metrics(B + NL + PL % ("Splenic artery", 2) + NL + PL % ("Cystic duct", 3))
    if two.get("built_pieces_extra") != 3: bad.append("built pieces: 2 + 3 pieces must sum to 3 extra, got %s" % two.get("built_pieces_extra"))
    zero = probe_metrics(B)
    if zero.get("built_pieces_extra") != 0 or pieces_gate(zero) is not None: bad.append("built pieces: a built world with no error line must read 0 and pass")
    if "built_pieces_extra" in probe_metrics("noise") or pieces_gate(probe_metrics("noise")) is not None: bad.append("built pieces: no world must not be gated")
    # readback lag: mean of the periodic lines' 'state N steps behind', gated at 8
    LG = "[Surgeo] Dissect world: step %d, 1000 particles, main thread 1.0 ms a step (apply 0.1 ms), GPU 1.00 ms, state %s steps behind, 3 instrument shapes, 0 holds; x"
    lo = probe_metrics(B + NL + NL.join(LG % (150 * (i + 1), v) for i, v in enumerate(("24.0", "4.6", "4.4", "4.8", "30.0"))))
    if lo.get("world_readback_lag") != 4.6 or lag_gate(lo) is not None: bad.append("readback lag: short run, high first/last, steady middle must pass at 4.6, got %s" % lo.get("world_readback_lag"))
    st = probe_metrics(B + NL + NL.join(LG % (150 * (i + 1), v) for i, v in enumerate(("20.0", "40.0", "55.0", "60.0", "58.0"))))
    if st.get("world_readback_lag") != 55.0 or lag_gate(st) is None: bad.append("readback lag: stall windows must fail, got %s" % st.get("world_readback_lag"))
    few = probe_metrics(B + NL + NL.join(LG % (150 * (i + 1), v) for i, v in enumerate(("20.0", "50.0", "50.0", "9.0"))))
    if "world_readback_lag" in few or lag_gate(few) is not None: bad.append("readback lag: fewer than 3 middle windows must not be gated")
    if "world_readback_lag" in probe_metrics(B) or lag_gate(probe_metrics(B)) is not None: bad.append("readback lag: no periodic line must not be gated")
    # behind_lining_unreferenced: parsed as info beside behind_lining, never gated
    SP = "[Surgeo] Surface probe total: 5 samples: a soft body drawn inside a static organ, more than 3 mm, 0 (most 0.0 mm); behind the lining, more than 3 mm, 4 (most 5.0 mm, x); readings deeper than the organ can hold, not counted, 0; behind the lining with the clearance grid's gas leaked out of the body, not counted, 0; behind the lining at world points lying more than 3.5 mm behind it at rest (the tissue's own volume in the cavity reference), not counted, 2165; worst excursion beyond its rest baseline at those exempt points 21.5 mm (x)."
    sp = probe_metrics(SP)
    if sp.get("behind_lining_unreferenced") != 2165 or sp.get("behind_lining") != 4 or "behind_lining_unreferenced" in RULES: bad.append("behind_lining_unreferenced: got %s / behind_lining %s" % (sp.get("behind_lining_unreferenced"), sp.get("behind_lining")))
    if sp.get("behind_lining_exempt_worst_mm") != 21.5 or "behind_lining_exempt_worst_mm" in RULES: bad.append("behind_lining_exempt_worst_mm: got %s" % sp.get("behind_lining_exempt_worst_mm"))
    if "behind_lining_unreferenced" in probe_metrics("[Surgeo] Surface probe total: 5 samples: behind the lining, more than 3 mm, 4 (most 5.0 mm, x)."): bad.append("behind_lining_unreferenced appeared without the text")
    JS = "[Surgeo] Jump probe world spans: jump_span_ms_median 100 (judged spans 40: min 5 steps = 100 ms, median 5 steps, max 10 steps = 200 ms); readbacks skipped as under 5 steps from the last judged 12; gaps (spans over 10 steps, velocity set only, not judged) 3."
    js = probe_metrics("noise" + NL + JS)
    if js.get("jump_span_ms_median") != 100 or "jump_span_ms_median" in RULES: bad.append("jump_span_ms_median: got %s" % js.get("jump_span_ms_median"))
    if "jump_span_ms_median" in probe_metrics("noise"): bad.append("jump_span_ms_median appeared without the line")
    k0 = next(iter(RULES))      # --strict-missing: a metric the baseline has and the run lacks fails only with the switch
    if compare("x", {}, {k0: 1})[0] or not compare("x", {}, {k0: 1}, strict=True)[0] or compare("x", {k0: 1}, {}, strict=True)[0]: bad.append("--strict-missing")
    print("selftest FAIL: " + "; ".join(bad) if bad else "selftest OK (%d metrics checked)" % len(want))
    sys.exit(1 if bad else 0)

def main():
    if "--selftest" in sys.argv: selftest()
    a = [x for x in sys.argv[1:] if not x.startswith("--")]
    accept = "--accept" in sys.argv
    # --rebase=KEY,KEY: with --accept, take this run's value for these metrics even where it is worse (only when the way
    # they are measured changed, e.g. the timing run without vsync from 2026-11-19: the fs1+fs2 frame costs were rounded
    # up to 16.7 ms steps)
    rebase = set()
    for x in sys.argv[1:]:
        if x.startswith("--rebase="): rebase |= {k for k in x.split("=", 1)[1].split(",") if k}
    case, tag, lperf, lprobe, shots = (a + [None] * 5)[:5]
    cur = probe_metrics(read(lprobe))
    perf, per_step = perf_metrics(read(lperf))
    cur.update({k: v for k, v in perf.items() if k not in ("perf_finished", "steps_over_33ms")})
    holes, per_shot = hole_metrics(shots)
    cur.update(holes)
    base_all = json.load(open(BASE)) if os.path.exists(BASE) else {}
    base = base_all.get(case, {}).get("metrics")
    lines = [f"# Regression check {case} {tag}", ""]
    hard = []
    if not cur.get("finished"): hard.append("the probe run did not finish")
    if not perf.get("perf_finished"): hard.append("the timing run did not finish")
    for g in (torn_gate(cur), crumb_gate(cur)):
        if g: hard.append(g)
    for gate in (pieces_gate, lag_gate):
        g = gate(cur)
        if g: hard.append(g)
    g = readback_gate(cur)
    if g and cur.get("finished") and perf.get("perf_finished"): hard.append(g)   # a run that did not finish already has its own failure
    probe_run = "Perf probe on:" in read(lperf) or "Perf probe on:" in read(lprobe)   # -surgeo-perf-probe: its frames are in the run's totals
    if probe_run: lines.append("PERF PROBE RUN (info): -surgeo-perf-probe was on, so the timing and gate numbers of this run are not comparable and are not to be baselined.")
    if perf.get("steps_over_33ms"):
        lines.append(f"Real time (info): steps with a median frame over 33.3 ms: {perf['steps_over_33ms']}")
    if base is None:
        code = 2
        lines.append("No baseline for this case yet. Run with --accept to lock this run in as the floor.")
        regress, better = [], []
    else:
        regress, better = compare(case, cur, base, strict="--strict-missing" in sys.argv)
        code = 1 if (regress or hard) else 0
    lines.append("RESULT: " + ("PASS (nothing got worse)" if code == 0 else "NO BASELINE" if code == 2 else "FAIL"))
    for h in hard: lines.append("- " + h)
    if regress: lines += ["", "Got worse:"] + ["- " + r for r in regress]
    if better: lines += ["", "Got better (run with --accept to lock in):"] + ["- " + r for r in better]
    lines += ["", "Metrics:", "```", json.dumps(cur, indent=1), "```", "", "Frame median per step (ms): " + json.dumps(per_step), "", "Black pixels in the scope circle per still: " + json.dumps(per_shot)]
    rep = "\n".join(lines)
    print(rep)
    outdir = os.environ.get("REGRESS_OUT", HERE)
    with open(os.path.join(outdir, f"regress_{case}_{tag}.md"), "w", encoding="utf-8") as f:
        f.write(rep)
    if accept:
        if probe_run:
            print("not accepted: a perf-probe run"); sys.exit(1)
        if hard:
            print("not accepted: " + "; ".join(hard)); sys.exit(1)
        if base is not None:
            # ratchet: keep the better of old and new per metric, never loosen
            for k, (way, _, _) in RULES.items():
                if k in base and k in cur and k not in rebase:
                    cur[k] = min(cur[k], base[k]) if way == "low" else max(cur[k], base[k])
        base_all[case] = {"tag": tag, "metrics": cur}
        if rebase:
            base_all[case]["rebased"] = sorted(rebase)
        json.dump(base_all, open(BASE, "w"), indent=1)
        print(f"baseline for {case} set from {tag}")
        code = 0
    sys.exit(code)

if __name__ == "__main__":
    main()

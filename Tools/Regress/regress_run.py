"""Surgeo regression run, in Python (same steps and outputs as regress.ps1, which stays; this one needs no PowerShell).

    python regress_run.py TAG [cases] [build|nobuild|scene|player|playeronly|buildonly] [accept] [--extra "FLAGS"] [--project DIR]
                          [--frames N] [--no-probe] [--no-perf] [--busy NAME]

  cases    comma list of chole, ct, app (default chole,ct,app)
  build    regenerate each scene from its builder, bake splat materials, build the player (default)
  nobuild  run the players already built
  scene    regenerate the scenes and bake only (no player build, no runs)
  player   build the players from the scenes as they are, then run
  playeronly  build a player from the current scene without running the simulation
  buildonly  scene, bake and player build for every case, no runs (then edit sources freely and run with nobuild)
  accept   lock better numbers into baseline.json (never loosens)
  --extra  flags added to every player run (for A/B tests of a new switch)
  --project  the Unity project (default: the tree this script is in)
  --builds   player folder root (default D:\\SurgeoBuilds\\<tree name>_<case>, one per worktree so trees don't collide)
  --limit    stop each run after N seconds of wall clock (default 30000 = the whole operation; -surgeo-demo-limit
             counts seconds, not frames: the old warm-up "1500" played the whole operation)
  --quick    bench mode: no warm-up, no timing run; the probe run only (stills, probes), cut at --limit
  --no-perf / --no-probe  skip the timing run / the probe run
  --ram-min  GB of free physical memory a run needs (default 16; 0 = off): under it, nothing is launched, the ten
             largest processes are listed and the exit code is 4 (pcutil.ram_check; it never kills anything)

Per case: a short warm-up run, one timing run (no probes, no recording: the real frame cost) and one probe run (tool,
surface and jump probes, gall bladder census, a still per step). regress.py turns them into numbers and fails if any
number got worse than baseline.json. Output: D:\\SurgeoArchive\\regress\\TAG\\ (logs, stills, regress_<case>_TAG.md,
summary.txt). PC sharing: waits while any other pc_busy_*.txt, Surgeo.exe or batch Unity exists; holds
C:\\Users\\jeffr\\SurgeoTest\\pc_busy_<busy>.txt while it runs and deletes it at the end.
"""
import argparse, datetime, os, subprocess, sys, time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import pcutil  # noqa: E402


def world_flags():
    with open(os.path.join(HERE, "args_world.txt"), encoding="utf-8") as f:
        return f.read().strip().split(" ")


def without(lst, flag, takes_value):
    if flag not in lst:
        return lst
    i = lst.index(flag)
    return lst[:i] + lst[i + (2 if takes_value else 1):]


def cases():
    world = world_flags()
    app = without(without(world, "-surgeo-dissect-world-vessels", False), "-surgeo-dissect-world-bodies", True)
    return {
        "chole": dict(scene="Assets/Surgeo/Scenes/FullBodyLapCholecystectomy.unity",
                      build=["-surgeo-lap-case", "cholecystectomy"], census=True,
                      extra=world + ["-surgeo-dissect-world-more", "Stomach+Duodenum;Transverse_colon+Ascending_colon;jejunum*+ileum*"]),
        "ct": dict(scene="Assets/Surgeo/Scenes/FullBodyLapCholecystectomy_CT_s1086_body.unity",
                   build=["-surgeo-lap-case", "cholecystectomy", "-surgeo-patient", "SampleModels/CtPatients/s1086_body"],
                   census=True,
                   extra=world + ["-surgeo-agent", "-surgeo-dissect-world-ct", "s1086_body",
                                  "-surgeo-dissect-world-organs", "Liver_(CT",
                                  "-surgeo-dissect-world-more",
                                  "Stomach_(CT*+Duodenum_(CT*;Colon_(CT*;Small_bowel_(CT*;Pancreas_(CT*;Spleen_(CT*;"
                                  "Right_kidney_(CT*;Left_kidney_(CT*"]),
        "app": dict(scene="Assets/Surgeo/Scenes/FullBodyLapAppendectomy.unity",
                    build=["-surgeo-lap-case", "appendectomy"], census=False,
                    extra=app + ["-surgeo-lap-case", "appendectomy", "-surgeo-dissect-world-main", "Appendix",
                                 "-surgeo-dissect-world-organs", "Ascending colon",
                                 "-surgeo-dissect-world-more",
                                 "Distal_part_of_ileum;Middle_part_of_ileum;Proximal_part_of_ileum;jejunum*;Transverse_colon;Rectum",
                                 "-surgeo-dissect-world-bodies", "Mesoappendix;Distal_part_of_ileum;Ileocecal_junction",
                                 "-surgeo-dissect-world-coarse-bodies", "Distal_part_of_ileum;Ileocecal_junction",
                                 # grasps on the world's particles (v3): better on every gate number (w4graspapp), and
                                 # with the paper's grid the old hold points left the appendix uncut (w4app: a 20
                                 # particle sliver)
                                 "-surgeo-dissect-world-grasp"]),
    }


def merge_flags(base, extra):
    """The case's flags with extra's: a flag the case already has takes extra's value (a flag with no value is kept or
    added); others are added. Values are single tokens (use _ for spaces: the solver's name lists read it as one)."""
    out = list(base)
    i = 0
    while i < len(extra):
        f = extra[i]
        has_val = i + 1 < len(extra) and not extra[i + 1].startswith("-")
        v = extra[i + 1] if has_val else None
        if f in out:
            j = out.index(f)
            took = j + 1 < len(out) and not out[j + 1].startswith("-")
            if v is not None:
                if took:
                    out[j + 1] = v
                else:
                    out.insert(j + 1, v)
        else:
            out.append(f)
            if v is not None:
                out.append(v)
        i += 2 if has_val else 1
    return out


def patient_case(name):
    """ct:PATIENT -- the cholecystectomy on a CT patient built by Tools/Patient/build_patient.py
    (SampleModels/CtPatients/PATIENT): its CT organs replace the atlas's; liver, stomach and duodenum in the world."""
    if not name.startswith("ct:"):
        return None
    pat = name[3:]
    return dict(scene="Assets/Surgeo/Scenes/FullBodyLapCholecystectomy_CT_%s.unity" % pat,
                build=["-surgeo-lap-case", "cholecystectomy", "-surgeo-patient", "SampleModels/CtPatients/" + pat], census=True,
                extra=world_flags() + ["-surgeo-dissect-world-organs", "Liver_(CT",
                                       "-surgeo-dissect-world-more", "Stomach_(CT*+Duodenum_(CT*;Transverse_colon+Ascending_colon"])


def derived_path(scene, project):
    """Where the scene build writes its world flags: Assets/Surgeo/Scenes/WorldArgs~/NAME.world.args (a folder ending in ~
    is not imported by Unity)."""
    rel = os.path.splitext(scene)[0].replace("/", os.sep)
    return os.path.join(project, os.path.dirname(rel), "WorldArgs~", os.path.basename(rel) + ".world.args")


def derived_world(scene, project):
    """The flags the scene build derived for the scene's world (clean mode: -surgeo-dissect-world-organs, -more and, when it
    differs from args_world.txt's, -fine; lines starting with # are notes), or None when there is none."""
    path = derived_path(scene, project)
    if not os.path.exists(path):
        return None
    with open(path, encoding="utf-8") as f:
        return [t for ln in f.read().splitlines() if not ln.lstrip().startswith("#") for t in ln.split()]


def derived_coarse(scene, project):
    """The coarse spacing (mm) the derived divisor was worked out for (the file's first note), or None."""
    path = derived_path(scene, project)
    if not os.path.exists(path):
        return None
    with open(path, encoding="utf-8") as f:
        for ln in f:
            if ln.startswith("# coarse spacing"):
                try:
                    return float(ln.rsplit(":", 1)[1])
                except ValueError:
                    return None
    return None


def data_case(name, project=None, derived=True):
    """data:CASE[@PATIENT] -- a surgery made from data only: Tools/Harness/cases/CASE/case.json (with anatomy.json and
    procedure.json), built by LapDataCase and played by LapDataSurgeon; @PATIENT: on a CT patient
    (SampleModels/CtPatients/PATIENT, from Tools/Patient/build_patient.py), its organs in place of the atlas's. The case
    file's "World" ("WorldCt" on a patient) adds its dissect world flags (main body, organs, bodies, more) to the shared
    ones (without the cholecystectomy's hilum vessels and bodies). When the scene was built in clean mode its
    .world.args (project/Assets/Surgeo/Scenes/WorldArgs~) is merged over them: the builder derived it from the tissues (the world's
    organs, the other bodies, the fine divisor), and its flags win flag by flag, args_world's -fine included."""
    if not name.startswith("data:"):
        return None
    key, _, pat = name[5:].partition("@")
    rel = "Tools/Harness/cases/%s/case.json" % key
    import json
    with open(os.path.join(HERE, "..", "..", rel), encoding="utf-8") as f:
        cf = json.load(f)
    world = without(without(world_flags(), "-surgeo-dissect-world-vessels", False), "-surgeo-dissect-world-bodies", True)
    scene = "Assets/Surgeo/Scenes/FullBodyLapData_%s%s.unity" % (cf.get("Key") or key, "_CT_" + pat if pat else "")
    got = derived_world(scene, project or os.path.join(HERE, "..", "..")) if derived else None
    flags = [t for t in ((cf.get("WorldCt") if pat else None) or cf.get("World") or "").split(" ") if t]
    if got is not None:
        # the derived flags win flag by flag; the case's own others (-main, -bodies, ...) and the shared ones stay
        flags = merge_flags(flags, got)
        world = merge_flags(world, flags)      # one entry per flag: the derived -fine replaces args_world's
        flags = []
    coarse = derived_coarse(scene, project or os.path.join(HERE, "..", "..")) if got is not None else None
    # "WorldWorkset" ("WorldWorksetCt" on a patient): the case's operative world flags, merged over these only when the run has
    # -surgeo-world-workset 1 (workset_flags; DissectWorld.Workset.cs)
    ws = ((cf.get("WorldWorksetCt") if pat else None) or cf.get("WorldWorkset") or "").split()
    return dict(scene=scene, coarse=coarse, source="derived " + derived_path(scene, project or os.path.join(HERE, "..", "..")) if got is not None else "case.json World" + ("Ct" if pat and cf.get("WorldCt") else ""),
                build=["-surgeo-lap-case", "data:" + rel] + (["-surgeo-patient", "SampleModels/CtPatients/" + pat] if pat else []),
                census=False, extra=world + flags, workset=ws)


def workset_flags(k, extra):
    """-surgeo-world-workset 1 in the run's flags (default off): the case file's "WorldWorkset" flags (organ names in data, e.g. the
    cholecystectomy's "-surgeo-dissect-world-more none") win flag by flag over the derived and case world flags; returns (flags, note).
    Off, or a case with no such key: the flags unchanged and no note."""
    ws = k.get("workset") or []
    on = "-surgeo-world-workset" in extra and extra.index("-surgeo-world-workset") + 1 < len(extra) \
        and extra[extra.index("-surgeo-world-workset") + 1] == "1"
    if not on:
        return extra, None
    if not ws:
        return extra, "-surgeo-world-workset 1 but the case file has no WorldWorkset: the world flags are the case's own"
    return merge_flags(extra, ws), "world workset (-surgeo-world-workset 1) from the case file: " + " ".join(ws)


def selftest_data_case():
    """python regress_run.py --selftest-data-case: a .world.args beside a (fake) scenes folder is merged over the case file's
    World flags (derived wins per flag, case-only flags stay, its -fine replaces args_world's), its absence keeps them
    alone, and a build without clean mode ignores it."""
    import tempfile
    ok = True

    def check(what, cond):
        nonlocal ok
        print(("  ok   " if cond else "  FAIL ") + what)
        ok = ok and cond

    def has(extra, flag, value=None):
        return flag in extra and (value is None or extra[extra.index(flag) + 1] == value)

    with tempfile.TemporaryDirectory() as proj:
        scenes = os.path.join(proj, "Assets", "Surgeo", "Scenes", "WorldArgs~")
        os.makedirs(scenes)
        k = data_case("data:splenectomy", proj)
        check("no file: source is the case file", k["source"].startswith("case.json"))
        check("no file: the case file's main body", has(k["extra"], "-surgeo-dissect-world-main", "Spleen"))
        check("no file: the case file's bodies", has(k["extra"], "-surgeo-dissect-world-bodies"))
        check("no file: args_world's fine divisor", has(k["extra"], "-surgeo-dissect-world-fine", "4") and k["extra"].count("-surgeo-dissect-world-fine") == 1)
        with open(os.path.join(scenes, "FullBodyLapData_splenectomy.world.args"), "w", encoding="utf-8") as f:
            f.write("# coarse spacing (mm) the divisor was derived for: 2\n-surgeo-dissect-world-organs none\n-surgeo-dissect-world-more Stomach;Colon\n-surgeo-dissect-world-fine 3\n")
        k = data_case("data:splenectomy", proj)
        check("file: its organs", has(k["extra"], "-surgeo-dissect-world-organs", "none"))
        check("file: its more", has(k["extra"], "-surgeo-dissect-world-more", "Stomach;Colon"))
        check("file: the case's own flags survive (merged, not replaced)", has(k["extra"], "-surgeo-dissect-world-main", "Spleen") and has(k["extra"], "-surgeo-dissect-world-bodies"))
        check("file: derived wins per flag, once each", k["extra"].count("-surgeo-dissect-world-more") == 1 and k["extra"].count("-surgeo-dissect-world-organs") == 1)
        check("source reported", k["source"].startswith("derived "))
        check("the coarse spacing note is read, not taken as a flag", k["coarse"] == 2.0 and "#" not in " ".join(k["extra"]))
        check("file: its fine divisor replaces args_world's, once", has(k["extra"], "-surgeo-dissect-world-fine", "3") and k["extra"].count("-surgeo-dissect-world-fine") == 1)
        check("file: the shared flags stay", has(k["extra"], "-surgeo-dissect-world", "2"))
        k = data_case("data:splenectomy", proj, derived=False)
        check("file ignored (scene not built in clean mode): the case file's World", has(k["extra"], "-surgeo-dissect-world-main", "Spleen"))
        k = data_case("data:splenectomy@p1", proj)
        check("a patient's scene has its own file name: no file, WorldCt", has(k["extra"], "-surgeo-dissect-world-more") and "Stomach_(CT*" in " ".join(k["extra"]))
        with open(os.path.join(scenes, "FullBodyLapData_splenectomy_CT_p1.world.args"), "w", encoding="utf-8") as f:
            f.write("-surgeo-dissect-world-organs Liver_(CT -surgeo-dissect-world-more Stomach_(CT*")
        k = data_case("data:splenectomy@p1", proj)
        check("a patient's file: its CT bed (no star), its more over WorldCt's, no fine override", has(k["extra"], "-surgeo-dissect-world-organs", "Liver_(CT") and has(k["extra"], "-surgeo-dissect-world-more", "Stomach_(CT*") and has(k["extra"], "-surgeo-dissect-world-fine", "4"))
        check("a patient's organs carry no star", all("*" not in k["extra"][k["extra"].index("-surgeo-dissect-world-organs") + 1] for _ in [0]))
        # -surgeo-world-workset: the case file's WorldWorkset flags win only when the run has the switch
        k = data_case("data:cholecystectomy", proj)
        base = merge_flags(k["extra"], ["-surgeo-dissect-world-more", "Stomach+Duodenum"])
        same, note = workset_flags(k, base)
        check("workset off: the flags unchanged, no note", same == base and note is None)
        on, note = workset_flags(k, merge_flags(base, ["-surgeo-world-workset", "1"]))
        check("workset on: the case's operative list wins, once", has(on, "-surgeo-dissect-world-more", "none") and on.count("-surgeo-dissect-world-more") == 1 and note is not None)
        same0, _ = workset_flags(k, merge_flags(base, ["-surgeo-world-workset", "0"]))
        check("workset 0: unchanged", has(same0, "-surgeo-dissect-world-more", "Stomach+Duodenum"))
        k = data_case("data:splenectomy", proj)
        e2, note = workset_flags(k, merge_flags(k["extra"], ["-surgeo-world-workset", "1"]))
        check("workset on, a case without the key: unchanged, noted", e2 == merge_flags(k["extra"], ["-surgeo-world-workset", "1"]) and note is not None)
    print("selftest-data-case: " + ("passed" if ok else "FAILED"))
    return 0 if ok else 1


FAIL_FAST_MARKERS = ("[Surgeo] Plan: run died:", "[Surgeo] Dissect world: clean scene without a world:")


class LogTail:
    """Follows a growing player log and reports the first fail-fast line (w23: the surgeon's coroutine died on a
    NullReferenceException and the runner waited the full 90 minutes for a player that never quit)."""

    def __init__(self, path):
        self.path = path
        self.pos = 0                              # player() removes an older log of the same name before it starts
        self.carry = ""

    def poll(self):
        """Returns the whole fail-fast line seen in what was appended since the last call, or None."""
        try:
            size = os.path.getsize(self.path)
            if size < self.pos:
                self.pos = 0; self.carry = ""     # the player truncated its log when it started
            if size == self.pos:
                return None
            with open(self.path, "rb") as f:
                f.seek(self.pos)
                data = f.read(size - self.pos)
            self.pos += len(data)
        except OSError:
            return None
        text = self.carry + data.decode("utf-8", "replace")
        for line in text.splitlines():
            for m in FAIL_FAST_MARKERS:
                if m in line:
                    # the MCP harness prints in cp1252: a split multibyte char or an odd exception text must not end go()
                    return line[line.index(m):].strip().encode("ascii", "backslashreplace").decode()
        # a line may be cut in two reads: keep the last unfinished one
        self.carry = text.rsplit(chr(10), 1)[1] if chr(10) in text else text
        self.carry = self.carry[-600:]
        return None


def selftest_failfast():
    """python regress_run.py --selftest-failfast: LogTail finds the fail-fast lines in a fake, growing log."""
    import tempfile
    ok = True

    def check(what, cond):
        nonlocal ok
        print(("  ok   " if cond else "  FAIL ") + what)
        ok = ok and bool(cond)
    with tempfile.TemporaryDirectory() as d:
        lg = os.path.join(d, "player.log")
        t = LogTail(lg)
        check("no file yet: nothing", t.poll() is None)
        with open(lg, "w", encoding="utf-8") as f:
            f.write("Surgeo: step 1\n[Surgeo] Dissect world: build failed, the scene stays as it was: x\n")
        check("the old 'build failed' line alone is not a stop", t.poll() is None)
        with open(lg, "a", encoding="utf-8") as f:
            f.write("[Surgeo] Plan: run di")
        check("half a line: nothing yet", t.poll() is None)
        with open(lg, "a", encoding="utf-8") as f:
            f.write("ed: NullReferenceException: Object reference not set at X.Y() in a.cs:1\nmore\n")
        r = t.poll()
        check("a line cut over two reads is found", r is not None and r.startswith("[Surgeo] Plan: run died: NullReferenceException"))
        with open(lg, "w", encoding="utf-8") as f:
            f.write("fresh log\n")
        check("a truncated log starts over", t.poll() is None)
        with open(lg, "a", encoding="utf-8") as f:
            f.write("UnityEngine.Debug:LogError\n[Surgeo] Dissect world: clean scene without a world: build failed: E: m\n")
        r = t.poll()
        check("the world line is found", r is not None and r.startswith("[Surgeo] Dissect world: clean scene without a world:"))
        t2 = LogTail(lg)
        check("a new tail reads from the start", t2.poll() is not None)
        with open(lg, "w", encoding="utf-8") as f:
            f.write("[Surgeo] Plan: run died: E: caf" + chr(233) + " " + chr(10003) + " at X" + chr(10))
        r = LogTail(lg).poll()
        check("a non-cp1252 line comes back ascii-safe", r is not None and r.isascii() and "run died" in r)
    print("selftest-failfast: " + ("passed" if ok else "FAILED"))
    return 0 if ok else 1


class Run:
    def __init__(self, a):
        self.a = a
        self.project = os.path.abspath(a.project or os.path.join(HERE, "..", ".."))
        self.tree = os.path.basename(self.project.rstrip("\\/"))
        self.od = os.path.join(r"D:\SurgeoArchive\regress", a.tag)
        os.makedirs(self.od, exist_ok=True)
        self.sum = os.path.join(self.od, "summary.txt")
        self.busy = os.path.join(pcutil.TEST, "pc_busy_%s.txt" % a.busy)

    def log(self, s, new=False):
        with open(self.sum, "w" if new else "a", encoding="utf-8") as f:
            f.write(s + "\n")
        print(s, flush=True)

    def unity(self, log, args):
        a = [pcutil.UNITY, "-batchmode", "-projectPath", self.project, "-logFile", log, "-buildTarget", "Win64"] + args
        p = subprocess.Popen(a)
        try:
            rc = p.wait(timeout=self.a.unity_timeout)
        except subprocess.TimeoutExpired:
            # a batch Unity that hangs (w0, 2026-11-19: "IL Post Processor runner cannot be established" while the PC's
            # disk stalled) would hold the chain forever: it and the helpers it started are stopped by exact id
            kids = [c for c, pp, _ in pcutil.processes() if pp == p.pid]
            for c in kids:
                pcutil.kill(c)
            pcutil.kill(p.pid)
            self.log("  Unity timed out after %d s: stopped it and %d helpers" % (self.a.unity_timeout, len(kids)))
            rc = "timeout"
        for c in pcutil.named("UnityCrashHandler64.exe"):
            if ('"%d"' % p.pid) in (pcutil.cmdline(c) or ""):
                pcutil.kill(c)
        return rc

    def player(self, exe, log, more, limit):
        a = ["-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "720", "-surgeo-hud", "0",
             "-surgeo-demo-surgery", "-surgeo-fixed-fps", "30", "-surgeo-demo-limit", str(limit), "-surgeo-quit",
             "-logFile", log] + more
        self.log("  args: " + subprocess.list2cmdline(a))
        try:
            os.remove(log)                        # this run's own log (a rerun's older one would hold old marker lines)
        except OSError:
            pass
        p = subprocess.Popen([exe] + a)
        tail = LogTail(log)
        died = None
        min_headroom = outside_first = None
        peak_system = peak_player = outside_growth = 0.0
        deadline = time.time() + 5400
        rc = None
        while rc is None:
            try:
                rc = p.wait(timeout=2)
            except subprocess.TimeoutExpired:
                if died is None:
                    if self.a.commit_reserve > 0:
                        _, _, used, limit = pcutil.memory()
                        headroom = limit - used
                        min_headroom = headroom if min_headroom is None else min(headroom, min_headroom)
                        peak_system = max(peak_system, used)
                        counters = pcutil.process_memory(p.pid)
                        if counters is not None:
                            private = counters[1] / (1024 ** 3)
                            peak_player = max(peak_player, private)
                            if outside_first is None:
                                outside_first = used - private
                            outside_growth = max(outside_growth, used - private - outside_first)
                        if headroom < self.a.commit_reserve:
                            died = "low commit headroom (%.2f GB), stopping only this diagnostic player" % (limit - used)
                            self.log("  " + died)
                            p.terminate()
                            rc = p.wait(timeout=20)
                            break
                    died = tail.poll()
                    if died:
                        # the player quits itself on these lines; give it 20 s, then stop this exact process (never by name)
                        self.log("  player reported: " + died)
                        try:
                            rc = p.wait(timeout=20)
                        except subprocess.TimeoutExpired:
                            pcutil.kill(p.pid); rc = "killed after fail-fast"
                        break
                if time.time() > deadline:
                    pcutil.kill(p.pid); rc = "timeout (90 min)"
        if min_headroom is not None:
            msg = "  sampled commit GiB (2s): min free %.2f, peak system %.2f" % (min_headroom, peak_system)
            if outside_first is not None:
                msg += ", peak player %.2f, max growth outside player %.2f" % (peak_player, outside_growth)
            self.log(msg)
        if died is None and isinstance(rc, int):
            died = tail.poll()                    # a line written just before it quit
            if died is None and rc == 3:          # SurgeoPlayerAutomation.FailFastExitCode: it quit on purpose
                died = "player exit 3 (fail-fast), no marker line in " + log
        self.log("  player exit %s %s" % (rc, datetime.datetime.now()))
        return died

    @staticmethod
    def has(path, *pats):
        if not os.path.exists(path):
            return False
        with open(path, "rb") as f:
            t = f.read().decode("utf-8", "replace")
        return any(p in t for p in pats)

    def go(self):
        a = self.a
        names = a.cases.split(",")
        cfg = cases()
        self.log("regress %s cases %s %s waiting %s (project %s)" % (a.tag, ",".join(names), a.mode,
                                                                    datetime.datetime.now(), self.project), new=True)
        pcutil.wait_free(own=os.path.basename(self.busy))
        # RAM preflight (RECOVERY_PLAN 0.1), once the GPU is free and before the lock and any launch: on by default (a
        # deviation from "every change default-off": it changes no simulation result); it reads, it never kills
        if pcutil.ram_check(a.ram_min, self.log):
            self.log("refused by the RAM preflight: exit %d (--ram-min GB sets the limit, 0 turns it off)" % pcutil.RAM_EXIT)
            return pcutil.RAM_EXIT
        with open(self.busy, "w", encoding="utf-8") as f:
            f.write("regress_run.py %s (%s) %s started %s\n" % (a.tag, ",".join(names), self.project,
                                                              datetime.datetime.now()))
        worst = 0
        try:
            for c in names:
                cn = c.replace(":", "_")      # file names (a ':' on NTFS is a stream, not a name)
                k = cfg.get(c) or patient_case(c) or data_case(c)
                if not k:
                    self.log("unknown case " + c); worst = 1; continue
                out = os.path.join(a.builds or r"D:\SurgeoBuilds", "%s_%s" % (self.tree, c.replace(":", "_")))
                self.log("== %s %s" % (c, datetime.datetime.now()))
                if a.mode in ("build", "scene", "buildonly"):
                    lg = os.path.join(self.od, "unity_scene_%s.log" % cn)
                    e = self.unity(lg, ["-quit", "-executeMethod",
                                        "Surgeo.Editor.BodyParts3D.FullBodySurgerySceneBuilder.BuildLapFromCommandLine"]
                                   + k["build"] + (a.scene_extra.split() if a.scene_extra else []))
                    self.log("  scene exit %s %s" % (e, datetime.datetime.now()))
                    if c.startswith("data:") and "-surgeo-world-clean" in (a.scene_extra or "").split()                             and derived_world(k["scene"], self.project) is None:
                        # the builder deletes the old .world.args at the start and writes it only once derived
                        self.log("  FAIL: clean scene build wrote no fresh .world.args for " + k["scene"] + " (see " + lg + ")")
                        worst = 1; continue
                    if self.has(lg, "error CS"):
                        self.log("  FAIL: compile errors"); worst = 1; break
                    e = self.unity(os.path.join(self.od, "unity_mats_%s.log" % cn),
                                   ["-quit", "-executeMethod",
                                    "Surgeo.Editor.Tissue.DissectSplatMaterials.BakeFromCommandLine",
                                    "-surgeo-scene", k["scene"]])
                    self.log("  mats exit %s %s" % (e, datetime.datetime.now()))
                    if a.mode == "scene":
                        continue
                if a.mode in ("build", "player", "playeronly", "buildonly"):
                    lg = os.path.join(self.od, "unity_build_%s.log" % cn)
                    e = self.unity(lg, ["-quit", "-executeMethod",
                                        "Surgeo.Editor.Rendering.SurgeoDesktopBuild.BuildFromCommandLine",
                                        "-surgeo-build-path", out, "-surgeo-scene", k["scene"]])
                    if e != 0 or self.has(lg, "error CS", "Build Finished, Result: Failure"):
                        self.log("  FAIL: player build (exit %s)" % e); worst = 1; continue
                    self.log("  build done %s" % datetime.datetime.now())
                    if a.mode in ("buildonly", "playeronly"):
                        continue
                exe = os.path.join(out, "Surgeo.exe")
                if not os.path.exists(exe):
                    self.log("  FAIL: no player " + exe); worst = 1; continue
                if c.startswith("data:"):
                    # the scene build has derived its world's flags by now (clean mode); a scene built here without clean
                    # mode has none of its own, whatever an earlier build left beside it
                    built = a.mode in ("build", "scene", "buildonly")
                    k = data_case(c, self.project, derived=(not built) or "-surgeo-world-clean" in (a.scene_extra or "").split())
                    self.log("  world flags from: " + k["source"])
                extra = merge_flags(k["extra"], a.extra.split() if a.extra else [])
                extra, wsnote = workset_flags(k, extra)
                if wsnote:
                    self.log("  " + wsnote)
                if k.get("coarse") and "-surgeo-dissect-world" in extra:
                    run_h = extra[extra.index("-surgeo-dissect-world") + 1]
                    try:
                        if abs(float(run_h) - k["coarse"]) > 1e-6:
                            self.log("  WARN: the run's -surgeo-dissect-world is %s mm but the derived fine divisor was worked out for %g mm" % (run_h, k["coarse"]))
                    except ValueError:
                        pass
                # warm-up: the first run after a build is much slower in the early steps (2 minutes cover them)
                if not a.quick:
                    died = self.player(exe, os.path.join(self.od, "lwarm_%s.log" % cn), extra, 120)
                    if died:
                        self.log("  FAIL: warm-up run died: " + died); worst = 1; continue
                lperf = os.path.join(self.od, "lperf_%s.log" % cn)
                lprobe = os.path.join(self.od, "lprobe_%s.log" % cn)
                shots = os.path.join(self.od, "shots_%s" % cn)
                if not a.no_perf and not a.quick:
                    # no vsync in the timing run: real frame costs, not 16.7 ms steps (--vsync keeps it, as before)
                    died = self.player(exe, lperf, extra + ([] if a.vsync else ["-surgeo-vsync", "0"]), a.limit)
                    if died:
                        self.log("  FAIL: timing run died: " + died); worst = 1; continue
                if not a.no_probe:
                    os.makedirs(shots, exist_ok=True)
                    more = ["-surgeo-lap-tool-check", os.path.join(self.od, "probe_%s" % cn), "-surgeo-step-shots", shots] \
                        + (["-surgeo-gb-census"] if k["census"] else [])
                    pex = [x.replace("{case}", cn) for x in a.probe_extra.split()] if a.probe_extra else []
                    died = self.player(exe, lprobe, more + merge_flags(extra, pex) if pex else more + extra, a.limit)
                    if died:
                        self.log("  FAIL: probe run died: " + died); worst = 1; continue
                env = dict(os.environ, REGRESS_OUT=self.od)
                pa = [sys.executable, os.path.join(HERE, "regress.py"), cn, a.tag, lperf, lprobe, shots] \
                    + (["--accept"] if a.accept else [])
                rc = subprocess.run(pa, env=env, stdout=subprocess.DEVNULL).returncode
                self.log("  regress.py exit %d (0 pass, 1 FAIL, 2 no baseline): %s" %
                         (rc, os.path.join(self.od, "regress_%s_%s.md" % (cn, a.tag))))
                worst = max(worst, rc)
        finally:
            try:
                os.remove(self.busy)
            except OSError:
                pass
            self.log("done %s, worst exit %d" % (datetime.datetime.now(), worst))
        return worst


def main():
    if "--selftest-data-case" in sys.argv:
        sys.exit(selftest_data_case())
    if "--selftest-failfast" in sys.argv:
        sys.exit(selftest_failfast())
    ap = argparse.ArgumentParser()
    ap.add_argument("tag")
    ap.add_argument("cases", nargs="?", default="chole,ct,app")
    ap.add_argument("mode", nargs="?", default="build", choices=["build", "nobuild", "scene", "player", "playeronly", "buildonly"])
    ap.add_argument("accept", nargs="?", default="")
    ap.add_argument("--extra", default="")
    ap.add_argument("--probe-extra", default="")      # flags for the probe run only (e.g. -surgeo-record, which the warm and timing runs must not write)
    ap.add_argument("--scene-extra", dest="scene_extra", default="", help="more flags for the scene's build (build, scene, buildonly)")
    ap.add_argument("--project", default="")
    ap.add_argument("--builds", default="")
    ap.add_argument("--limit", "--frames", dest="limit", type=int, default=30000)
    ap.add_argument("--quick", action="store_true")
    ap.add_argument("--vsync", action="store_true", help="timing run with vsync on (as the fs1/fs2 baseline was)")
    ap.add_argument("--no-perf", action="store_true")
    ap.add_argument("--no-probe", action="store_true")
    ap.add_argument("--busy", default="world")
    ap.add_argument("--unity-timeout", dest="unity_timeout", type=int, default=3600, help="seconds a batch Unity step may take")
    ap.add_argument("--commit-reserve", type=float, default=0,
                    help="stop this player if available commit falls below this many GiB (default disabled)")
    ap.add_argument("--ram-min", dest="ram_min", type=float, default=pcutil.RAM_MIN_GB,
                    help="GB of free physical memory needed to start (default %(default)s; 0 turns the check off); under it exit " + str(pcutil.RAM_EXIT))
    # "--extra -flag" would read as an option to argparse (a value starting with "-" and holding no space): glue it
    argv = list(sys.argv[1:])
    for flag in ("--extra", "--scene-extra"):
        for i in range(len(argv) - 1):
            if argv[i] == flag:
                argv[i:i + 2] = [flag + "=" + argv[i + 1]]
                break
    a = ap.parse_args(argv)
    a.accept = a.accept == "accept"
    sys.exit(Run(a).go())


if __name__ == "__main__":
    main()

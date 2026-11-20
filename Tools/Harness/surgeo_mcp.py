"""Surgeo MCP server: Claude Code drives the surgical sim on the 4090 PC through these tools (the harness; no model
call inside the game). Start: registered in the repo's .mcp.json (stdio).

Tools
  status              the PC: who holds the GPU (pc_busy_*.txt), players and batch Unity running, recent runs
  cases               scenes the runner knows, built players, CT patients
  verbs               the procedure verbs (what a procedure file may say)
  inventory           a case's structures, tools and effects (inventory.json, from a dump run)
  dump_inventory      start a short player run that writes a case's inventory.json and its own procedure.json
  validate_procedure  check a procedure file against a case's inventory with the sim's own Validate (offline)
  compile_check       compile the C# without Unity and every kernel of the solver's compute shaders
  regress             start the regression check (build and/or runs, gate against baseline.json), detached
  run_procedure       play a procedure file on a case's built player (probes and a still per step), detached
  run_status          a run's summary, whether it still runs, and its log's last lines
  gate                a regression report (regress_<case>_<tag>.md)
  compare             runs side by side: metrics table and per-step pictures of their stills
  stills              the stills a run took per step (paths: read them to see the picture)
  stop                stop a run this server started (by its exact process id)

Runs go one at a time on the GPU: every run waits for the PC to be free and holds C:\\Users\\jeffr\\SurgeoTest\\
pc_busy_<name>.txt while it runs. Output: D:\\SurgeoArchive\\regress\\<tag>\\ (regress) and D:\\SurgeoArchive\\plays\\
<tag>\\ (run_procedure).
"""
import datetime, glob, json, os, subprocess, sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
REGRESS = os.path.join(ROOT, "Tools", "Regress")
sys.path.insert(0, REGRESS)
import pcutil  # noqa: E402
import regress_run  # noqa: E402

from mcp.server.fastmcp import FastMCP  # noqa: E402

ARCHIVE = r"D:\SurgeoArchive"
BUILDS = r"D:\SurgeoBuilds"
PLAYS = os.path.join(ARCHIVE, "plays")
REG = os.path.join(ARCHIVE, "regress")
PROCCHECK = os.path.join(HERE, "bin", "ProcCheck.dll")
TREE = os.path.basename(ROOT.rstrip("\\/"))
DETACHED = 0x00000008 | 0x00000200 | 0x08000000

mcp = FastMCP("surgeo")


def _detach(log, cmd):
    os.makedirs(os.path.dirname(log), exist_ok=True)
    with open(log, "ab") as f:
        p = subprocess.Popen(cmd, stdout=f, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, creationflags=DETACHED, close_fds=True)
    return p.pid


def _alive(pid):
    try:
        return any(p == int(pid) for p, _, _ in pcutil.processes())
    except (TypeError, ValueError):
        return False


def _tail(path, n=40):
    if not os.path.exists(path):
        return ""
    with open(path, "rb") as f:
        f.seek(0, 2); size = f.tell(); f.seek(max(0, size - 64 * 1024))
        t = f.read().decode("utf-8", "replace")
    return "\n".join(t.splitlines()[-n:])


def _player(case, tree=TREE):
    return os.path.join(BUILDS, "%s_%s" % (tree, case.replace(":", "_")), "Surgeo.exe")      # as regress_run names them (':' is a stream on NTFS)


@mcp.tool()
def status() -> dict:
    """Who holds the PC's GPU now, what Surgeo/Unity processes run, and the latest regression and procedure runs."""
    locks = {}
    for f in glob.glob(os.path.join(pcutil.TEST, "pc_busy_*.txt")):
        try:
            locks[os.path.basename(f)] = open(f, encoding="utf-8", errors="replace").read().strip()[:300]
        except OSError:
            locks[os.path.basename(f)] = "?"
    procs = []
    for pid, _, exe in pcutil.processes():
        if exe.lower() in ("surgeo.exe", "unity.exe"):
            c = pcutil.cmdline(pid) or ""
            if exe.lower() == "unity.exe" and "-batchmode" not in c and "Hub" not in (pcutil.image(pid) or ""):
                continue
            procs.append({"pid": pid, "exe": exe, "cmd": c[:300]})
    runs = []
    for base in (REG, PLAYS):
        for d in sorted(glob.glob(os.path.join(base, "*")), key=os.path.getmtime, reverse=True)[:6]:
            if os.path.isdir(d):
                runs.append({"tag": os.path.basename(d), "kind": os.path.basename(base), "changed": datetime.datetime.fromtimestamp(os.path.getmtime(d)).isoformat(timespec="minutes"),
                             "summary_tail": _tail(os.path.join(d, "summary.txt"), 4)})
    return {"busy": pcutil.busy() or "free", "locks": locks, "processes": procs, "recent_runs": runs, "tree": ROOT}


@mcp.tool()
def cases() -> dict:
    """The cases the runner knows (scene, flags), which have a built player, and the CT patients in this tree."""
    out = {}
    for name, k in regress_run.cases().items():
        exe = _player(name)
        out[name] = {"scene": k["scene"], "player": exe if os.path.exists(exe) else None,
                     "player_built": datetime.datetime.fromtimestamp(os.path.getmtime(exe)).isoformat(timespec="minutes") if os.path.exists(exe) else None}
    pats = [os.path.basename(p) for p in glob.glob(os.path.join(ROOT, "SampleModels", "CtPatients", "*")) if os.path.isdir(p)]
    # surgeries made from data (Tools/Harness/cases/NAME/case.json): data:NAME, or data:NAME@PATIENT on a CT patient
    data = sorted(os.path.basename(os.path.dirname(p)) for p in glob.glob(os.path.join(ROOT, "Tools", "Harness", "cases", "*", "case.json")))
    for d in data:
        exe = _player("data:" + d)
        out["data:" + d] = {"scene": regress_run.data_case("data:" + d)["scene"], "player": exe if os.path.exists(exe) else None}
    return {"cases": out, "ct_patients": pats, "data_cases": data,
            "note": "ct:PATIENT plays the cholecystectomy on a CT patient; data:CASE@PATIENT a data case on one"}


def _case(case: str) -> dict:
    """A case the runner knows: chole, ct, app, ct:PATIENT, data:CASE or data:CASE@PATIENT."""
    return regress_run.cases().get(case) or regress_run.patient_case(case) or regress_run.data_case(case)


@mcp.tool()
def verbs() -> list:
    """The verbs a procedure file may use: verb, the kind of structure it needs, the tool kind, what it does."""
    r = subprocess.run(["dotnet", PROCCHECK, "verbs"], capture_output=True, text=True)
    return json.loads(r.stdout) if r.returncode == 0 else [{"error": r.stdout + r.stderr}]


def _inv_path(case):
    return os.path.join(PLAYS, "inventory_" + case, "inventory.json")


@mcp.tool()
def inventory(case: str) -> dict:
    """A case's inventory: its named structures (kind, lines, what frees it), tools (kind, mm) and effects. Needs a
    dump_inventory run first (once per case and build)."""
    p = _inv_path(case)
    if not os.path.exists(p):
        return {"error": "no inventory for %s yet: call dump_inventory('%s') and wait for it" % (case, case)}
    out = {"inventory": json.load(open(p, encoding="utf-8-sig"))}
    own = os.path.join(os.path.dirname(p), "procedure.json")
    if os.path.exists(own):
        out["case_own_procedure"] = json.load(open(own, encoding="utf-8-sig"))
    return out


@mcp.tool()
def dump_inventory(case: str, anatomy_json: str = "") -> dict:
    """Start a short run of the case's player that writes its inventory.json and its own procedure.json (the input a
    procedure writer needs). anatomy_json: an AnatomySpec (structures bound to the scene's soft bodies by name; see the
    surgeo-procedure skill) to use instead of the case's own binding. Detached; waits for the PC. Check with
    run_status('inventory_<case>')."""
    exe = _player(case)
    if not os.path.exists(exe):
        return {"error": "no player for %s: run regress(tag, '%s', 'buildonly') first" % (case, case)}
    k = _case(case)
    tag = "inventory_" + case
    od = os.path.join(PLAYS, tag)
    os.makedirs(od, exist_ok=True)
    args = k["extra"] + ["-surgeo-agent", "-surgeo-agent-plan", "-surgeo-agent-plan-dump", od]
    if anatomy_json:
        af = os.path.join(od, "anatomy.json")
        with open(af, "w", encoding="utf-8") as f:
            f.write(anatomy_json)
        args += ["-surgeo-agent-anatomy", af]
    pid = _detach(os.path.join(od, "console.log"), [sys.executable, "-u", os.path.join(HERE, "play.py"), od, exe, "900", "busy_play"] + args)
    return {"started": tag, "pid": pid, "out": od}


@mcp.tool()
def validate_procedure(procedure_json: str, case: str) -> dict:
    """Check a procedure (the JSON text of a ProcedureScript: Name, Steps[Title, Actions[Verb, Tool, Structure, Share,
    Shares, Line, Move, Strokes, Effect, Distance, Seconds...]]) against the case's inventory, with the sim's own
    Validate. Returns playable and the list of problems."""
    inv = _inv_path(case)
    if not os.path.exists(inv):
        return {"error": "no inventory for %s yet: call dump_inventory('%s')" % (case, case)}
    os.makedirs(PLAYS, exist_ok=True)
    tmp = os.path.join(PLAYS, "_validate_%s.json" % case)
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(procedure_json)
    r = subprocess.run(["dotnet", PROCCHECK, "validate", tmp, inv], capture_output=True, text=True)
    try:
        return json.loads(r.stdout)
    except ValueError:
        return {"error": r.stdout + r.stderr}


@mcp.tool()
def compile_check(project: str = "") -> dict:
    """Compile the Surgeo C# (Core, Runtime, HDRP, SurgeryDemo, Editor) with Unity's Roslyn and every kernel of the
    solver's compute shaders with fxc, without Unity (about 20 s). project: a tree (default this one)."""
    proj = project or ROOT
    lib = os.path.join(proj, "Library")
    if not os.path.isdir(os.path.join(lib, "ScriptAssemblies")):
        cands = [d for d in glob.glob(r"D:\SurgeoWork\*\Library") if os.path.isdir(os.path.join(d, "ScriptAssemblies"))]
        lib = cands[0] if cands else lib
    c = subprocess.run([sys.executable, os.path.join(REGRESS, "csc_check.py"), "--project", proj, "--library", lib],
                       capture_output=True, text=True, errors="replace")
    shaders = [os.path.join(proj, "Assets", "Surgeo", "Resources", "Surgeo", n) for n in ("DissectWorld.compute",)]
    h = subprocess.run([sys.executable, os.path.join(REGRESS, "hlsl_check.py")] + shaders, capture_output=True, text=True, errors="replace")
    return {"csharp_ok": c.returncode == 0, "csharp": c.stdout[-6000:], "shaders_ok": h.returncode == 0,
            "shaders": "\n".join(l for l in h.stdout.splitlines() if not l.endswith(": ok"))[-4000:] or "all kernels ok"}


@mcp.tool()
def regress(tag: str, cases: str = "chole,ct,app", mode: str = "build", extra: str = "", accept: bool = False,
            frames: int = 30000, no_perf: bool = False, quick: bool = False) -> dict:
    """Start the regression check, detached: per case build (mode build: scene, materials, player; buildonly: no
    runs; nobuild: run the players as built), a warm-up, a timing run and a probe run, then regress.py against
    baseline.json. extra: flags added to every run (A/B test a switch). accept: lock better numbers in. frames:
    wall-clock seconds a run may take. quick: bench mode (probe run only, no warm-up or timing run). Takes 15 to
    40 minutes a case (quick: about 7). Follow with run_status(tag) and gate(tag, case)."""
    args = [sys.executable, "-u", os.path.join(REGRESS, "regress_run.py"), tag, cases, mode] + (["accept"] if accept else [""]) \
        + ["--project", ROOT, "--limit", str(frames)] + (["--extra", extra] if extra else []) + (["--no-perf"] if no_perf else []) + (["--quick"] if quick else [])
    log = os.path.join(REG, tag, "console.log")
    pid = _detach(log, args)
    with open(os.path.join(REG, tag, "pid.txt"), "w") as f:
        f.write(str(pid))
    return {"started": tag, "pid": pid, "summary": os.path.join(REG, tag, "summary.txt")}


@mcp.tool()
def run_procedure(case: str, procedure_json: str, tag: str, extra: str = "", frames: int = 30000, anatomy_json: str = "") -> dict:
    """Play a procedure file on the case's built player (no recording): tool and surface probes, a still per step,
    the log. Validate it first (validate_procedure). Detached; waits for the PC. Then run_status(tag) and
    stills(tag)."""
    exe = _player(case)
    if not os.path.exists(exe):
        return {"error": "no player for %s: run regress(tag, '%s', 'buildonly') first" % (case, case)}
    od = os.path.join(PLAYS, tag)
    os.makedirs(od, exist_ok=True)
    pf = os.path.join(od, "procedure.json")
    with open(pf, "w", encoding="utf-8") as f:
        f.write(procedure_json)
    k = _case(case)
    shots = os.path.join(od, "shots")
    os.makedirs(shots, exist_ok=True)
    args = k["extra"] + ["-surgeo-agent", "-surgeo-agent-plan", "-surgeo-agent-plan-file", pf,
                         "-surgeo-lap-tool-check", os.path.join(od, "probe"), "-surgeo-step-shots", shots] + (extra.split() if extra else [])
    if anatomy_json:
        af = os.path.join(od, "anatomy.json")
        with open(af, "w", encoding="utf-8") as f:
            f.write(anatomy_json)
        args += ["-surgeo-agent-anatomy", af]
    pid = _detach(os.path.join(od, "console.log"), [sys.executable, "-u", os.path.join(HERE, "play.py"), od, exe, str(frames), "busy_play"] + args)
    with open(os.path.join(od, "pid.txt"), "w") as f:
        f.write(str(pid))
    return {"started": tag, "pid": pid, "out": od}


def _run_dir(tag):
    for base in (REG, PLAYS):
        d = os.path.join(base, tag)
        if os.path.isdir(d):
            return d
    return None


@mcp.tool()
def run_status(tag: str) -> dict:
    """A run's summary, whether its process still runs, the player log's last lines and any 'NOT DONE' plan steps."""
    d = _run_dir(tag)
    if not d:
        return {"error": "no run " + tag}
    pid = open(os.path.join(d, "pid.txt")).read().strip() if os.path.exists(os.path.join(d, "pid.txt")) else None
    logs = sorted(glob.glob(os.path.join(d, "l*.log")) + glob.glob(os.path.join(d, "player.log")), key=os.path.getmtime)
    last = logs[-1] if logs else None
    notdone = []
    if last:
        with open(last, "rb") as f:
            for line in f.read().decode("utf-8", "replace").splitlines():
                if "Plan: NOT DONE" in line or "not playable" in line:
                    notdone.append(line.strip()[:300])
    return {"dir": d, "running": _alive(pid) if pid else None, "summary": _tail(os.path.join(d, "summary.txt"), 40),
            "log": last, "log_tail": _tail(last, 25) if last else "", "plan_not_done": notdone[:40]}


@mcp.tool()
def gate(tag: str, case: str) -> str:
    """The regression report of one case of a regress run: each number against the baseline, PASS or FAIL."""
    p = os.path.join(REG, tag, "regress_%s_%s.md" % (case, tag))
    return open(p, encoding="utf-8", errors="replace").read() if os.path.exists(p) else "no report yet: " + p


@mcp.tool()
def compare(case: str, tags: str, steps: str = "") -> dict:
    """Regression runs side by side: one metrics table (baseline first, the best of each row in bold) and, per step,
    one picture of the runs' stills (read the .jpg files). tags: comma list, e.g. "w0,w1grasp". steps: e.g. "09,11,13"."""
    out = os.path.join(REG, "compare")
    r = subprocess.run([sys.executable, os.path.join(REGRESS, "compare_runs.py"), case] + tags.split(",") + (["--steps", steps] if steps else []) + ["--out", out],
                       capture_output=True, text=True, errors="replace")
    pics = sorted(glob.glob(os.path.join(out, "compare_%s_*.jpg" % case)), key=os.path.getmtime, reverse=True)
    return {"table": r.stdout[-8000:], "error": r.stderr[-2000:], "pictures": pics[:20]}


@mcp.tool()
def stills(tag: str, case: str = "") -> list:
    """The stills a run took (one a step), in order: read them (they are PNG files) to see the picture."""
    d = _run_dir(tag)
    if not d:
        return []
    pats = [os.path.join(d, "shots_%s" % case, "*.png")] if case else [os.path.join(d, "shots", "*.png"), os.path.join(d, "shots_*", "*.png")]
    out = []
    for p in pats:
        out += sorted(glob.glob(p))
    return out


@mcp.tool()
def stop(tag: str) -> dict:
    """Stop a run this server started: its runner process and the player or batch Unity it started (exact ids only)."""
    d = _run_dir(tag)
    if not d or not os.path.exists(os.path.join(d, "pid.txt")):
        return {"error": "no pid for " + tag}
    pid = int(open(os.path.join(d, "pid.txt")).read().strip())
    killed = []
    kids = {p for p, pp, _ in pcutil.processes() if pp == pid}
    for k in kids:
        for g, gp, _ in pcutil.processes():
            if gp == k and pcutil.kill(g):
                killed.append(g)
        if pcutil.kill(k):
            killed.append(k)
    if pcutil.kill(pid):
        killed.append(pid)
    return {"stopped": killed}


if __name__ == "__main__":
    mcp.run()

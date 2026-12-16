#!/usr/bin/env python3
"""The frozen scene: refuse a run whose scene, its assets or its case files differ from a manifest of hashes.

    python -I Tools/Regress/frozen_check.py [--manifest Tools/Harness/cases/cholecystectomy/frozen_N7.json] [--project DIR]
                                            [--flags "PLAYER FLAGS" | --flags-file FILE] [--plan FILE]
    python -I Tools/Regress/frozen_check.py --write --run-dir D:/SurgeoArchive/regress/rootN7 [--project DIR] [--manifest OUT]

The manifest (--write makes it from the project as it is now; do that only right after the run it names) holds the sha256 of:
  * the built scene (.unity and .meta), its derived world flags (Scenes/WorldArgs~/NAME.world.args), and every asset file the scene
    names by guid under Assets (meshes, materials, textures: the generated folder and the patient's parts);
  * every file under Assets/Surgeo/Generated/<scene> and Generated/Rendering/Rooms/<scene> (what the scene build wrote);
  * the case's files (Tools/Harness/cases/<case>/*.json: case.json, anatomy.json, the procedures the run used);
and, as text, the run's scene-build flags and player flags (from its unity_scene log and summary.txt "args:" line).

Check (the default): every file is hashed again; FAIL (exit 1) and each differing, missing or new file under the scene's
generated folders when any differs. --flags/--flags-file: the next run's player flags must hold every flag of the frozen run's
with the same value (flags only it has are listed, not refused; the per-run output paths -logFile, -surgeo-lap-tool-check,
-surgeo-step-shots, -surgeo-record are left out). --plan: a description file (procedure_authored.json) must play the same steps
and actions (verb, tool, structure, in order) as the frozen run's description (an authored description adds poses only).
Exit 0 "frozen: ok"; 1 FAIL; 2 when it could not check (no manifest, no project).
"""
import argparse
import datetime
import hashlib
import json
import os
import re
import shlex
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
DEFAULT_MANIFEST = os.path.join(ROOT, "Tools", "Harness", "cases", "cholecystectomy", "frozen_N7.json")
DEFAULT_PROJECT = os.environ.get("SURGEO_WORLD_PROJECT", r"D:\SurgeoWork\Surgeo-world")
RUN_PATHS = {"-logFile", "-surgeo-lap-tool-check", "-surgeo-step-shots", "-surgeo-record"}


def sha(path):
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for b in iter(lambda: fh.read(1 << 20), b""):
            h.update(b)
    return h.hexdigest()


def rel(project, p):
    return os.path.relpath(p, project).replace("\\", "/")


def guid_index(project):
    """guid -> asset path (rel) for every .meta under Assets."""
    out = {}
    rx = re.compile(r"^guid: ([0-9a-f]{32})", re.M)
    for dp, _, fns in os.walk(os.path.join(project, "Assets")):
        for fn in fns:
            if not fn.endswith(".meta"):
                continue
            p = os.path.join(dp, fn)
            with open(p, encoding="utf-8", errors="ignore") as fh:
                m = rx.search(fh.read(400))
            if m:
                out[m.group(1)] = rel(project, p[:-5])
    return out


def scene_files(project, scene_rel):
    """The files the frozen scene stands on (rel paths)."""
    name = os.path.splitext(os.path.basename(scene_rel))[0]
    files = {scene_rel, scene_rel + ".meta"}
    wa = os.path.join(os.path.dirname(scene_rel), "WorldArgs~", name + ".world.args").replace("\\", "/")
    if os.path.exists(os.path.join(project, wa)):
        files.add(wa)
    with open(os.path.join(project, scene_rel), encoding="utf-8", errors="ignore") as fh:
        guids = set(re.findall(r"guid: ([0-9a-f]{32})", fh.read()))
    idx = guid_index(project)
    for g in guids:
        p = idx.get(g)
        if p and not p.endswith(".cs") and os.path.isfile(os.path.join(project, p)):
            files.add(p)
            if os.path.isfile(os.path.join(project, p + ".meta")):
                files.add(p + ".meta")
    for d in generated_dirs(scene_rel):
        full = os.path.join(project, d)
        for dp, _, fns in os.walk(full):
            for fn in fns:
                files.add(rel(project, os.path.join(dp, fn)))
    return files


def generated_dirs(scene_rel):
    name = os.path.splitext(os.path.basename(scene_rel))[0]
    return ["Assets/Surgeo/Generated/" + name, "Assets/Surgeo/Generated/Rendering/Rooms/" + name]


def parse_flags(text):
    """Flag -> value (None for a bare flag), in order; the per-run output paths left out."""
    toks = shlex.split(text, posix=True)
    out, i = {}, 0
    while i < len(toks):
        t = toks[i]
        if t.startswith("-") and not re.match(r"^-\d", t):
            v = None
            if i + 1 < len(toks) and not (toks[i + 1].startswith("-") and not re.match(r"^-\d", toks[i + 1])):
                v = toks[i + 1]
                i += 1
            if t not in RUN_PATHS:
                out[t] = v
        i += 1
    return out


def plan_actions(path):
    with open(path, encoding="utf-8") as fh:
        d = json.load(fh)
    return [[(a.get("Verb", ""), a.get("Tool", ""), a.get("Structure", "")) for a in s.get("Actions", [])] for s in d.get("Steps", [])]


def write(a):
    project = a.project
    run = a.run_dir
    scene_log = [f for f in os.listdir(run) if f.startswith("unity_scene_") and f.endswith(".log")]
    if not scene_log:
        print("cannot write: no unity_scene_*.log in " + run)
        return 2
    with open(os.path.join(run, scene_log[0]), encoding="utf-8", errors="ignore") as fh:
        head = fh.read(200000)
    m = re.search(r"COMMAND LINE ARGUMENTS:\s*\n(.*?)\nSuccessfully changed project path", head, re.S)
    build_line = " ".join(l.strip() for l in m.group(1).splitlines()) if m else ""
    m = re.search(r"Surgeo: scene saved to (Assets/\S+\.unity)", head) or re.search(r"saved to (Assets/\S+\.unity)", open(os.path.join(run, scene_log[0]), encoding="utf-8", errors="ignore").read())
    if not m:
        print("cannot write: the scene log names no saved scene")
        return 2
    scene_rel = m.group(1)
    with open(os.path.join(run, "summary.txt"), encoding="utf-8", errors="ignore") as fh:
        summ = fh.read()
    m = re.search(r"^\s*args: (.*)$", summ, re.M)
    player = m.group(1).strip() if m else ""
    m = re.search(r"-surgeo-agent-plan-file (\S+)", player)
    plan = m.group(1) if m else None
    case_dir = "Tools/Harness/cases/cholecystectomy"
    m = re.search(r"-surgeo-lap-case data:(\S+?)/case\.json", build_line)
    if m:
        case_dir = m.group(1)
    files = scene_files(project, scene_rel)
    for fn in sorted(os.listdir(os.path.join(project, case_dir))):
        if fn.endswith(".json") and not fn.startswith("frozen_"):
            files.add(case_dir + "/" + fn)
    rec = {}
    for f in sorted(files):
        p = os.path.join(project, f)
        rec[f] = {"sha256": sha(p), "bytes": os.path.getsize(p)}
    man = {
        "name": os.path.splitext(os.path.basename(a.manifest))[0],
        "written": datetime.datetime.now().isoformat(timespec="seconds"),
        "project": project.replace("\\", "/"),
        "run": run.replace("\\", "/"),
        "scene": scene_rel,
        "case_dir": case_dir,
        "plan": rel(project, plan) if plan and os.path.isabs(plan) and plan.replace("\\", "/").startswith(project.replace("\\", "/")) else plan,
        "scene_build_line": build_line,
        "player_flags": player,
        "generated_dirs": generated_dirs(scene_rel),
        "files": rec,
    }
    os.makedirs(os.path.dirname(os.path.abspath(a.manifest)), exist_ok=True)
    with open(a.manifest, "w", encoding="utf-8", newline="\n") as fh:
        json.dump(man, fh, indent=1, sort_keys=False)
        fh.write("\n")
    total = sum(v["bytes"] for v in rec.values())
    print("frozen: wrote %s: %d files (%.1f MB), scene %s, plan %s" % (a.manifest, len(rec), total / 1e6, scene_rel, man["plan"]))
    return 0


def check(a):
    if not os.path.exists(a.manifest):
        print("cannot check: no manifest " + a.manifest)
        return 2
    with open(a.manifest, encoding="utf-8") as fh:
        man = json.load(fh)
    project = a.project or man["project"]
    if not os.path.isdir(project):
        print("cannot check: no project " + project)
        return 2
    fails, notes = [], []
    def verify_file(item):
        f, r = item
        p = os.path.join(project, f)
        if not os.path.exists(p):
            return "missing: " + f
        if os.path.getsize(p) != r["bytes"] or sha(p) != r["sha256"]:
            return "changed: " + f
        return None

    items = man["files"].items()
    if getattr(a, "jobs", 1) == 1:
        fails.extend(filter(None, map(verify_file, items)))
    else:
        from concurrent.futures import ThreadPoolExecutor
        with ThreadPoolExecutor(max_workers=a.jobs) as pool:
            fails.extend(filter(None, pool.map(verify_file, items)))
    known = set(man["files"])
    for d in man.get("generated_dirs", []):
        for dp, _, fns in os.walk(os.path.join(project, d)):
            for fn in fns:
                rp = rel(project, os.path.join(dp, fn))
                if rp not in known:
                    fails.append("new: " + rp)
    print("frozen: %d files of %s hashed against %s (%s)" % (len(man["files"]), project, os.path.basename(a.manifest), man.get("run", "")))
    flags = a.flags
    if a.flags_file:
        with open(a.flags_file, encoding="utf-8") as fh:
            flags = fh.read()
    if flags is not None:
        old, new = parse_flags(man["player_flags"]), parse_flags(flags)
        plan_flag = "-surgeo-agent-plan-file"
        for k, v in old.items():
            if k == plan_flag:
                continue          # the description may change (--plan checks it plays the same actions)
            if k not in new:
                fails.append("player flag missing: %s%s" % (k, "" if v is None else " " + v))
            elif new[k] != v:
                fails.append("player flag changed: %s %s -> %s" % (k, v, new[k]))
        added = [k + ("" if new[k] is None else " " + new[k]) for k in new if k not in old]
        notes.append("player flags: %d of the frozen run's kept, %d added: %s" % (len(old), len(added), " ".join(added) if added else "none"))
    if a.plan:
        frozen_plan = man.get("plan")
        fp = frozen_plan if frozen_plan and os.path.isabs(frozen_plan) else os.path.join(project, frozen_plan or "")
        if not frozen_plan or not os.path.exists(fp):
            fails.append("the frozen run's description %s is not there to compare with" % frozen_plan)
        else:
            want, got = plan_actions(fp), plan_actions(a.plan)
            if want != got:
                for i in range(max(len(want), len(got))):
                    w = want[i] if i < len(want) else None
                    g = got[i] if i < len(got) else None
                    if w != g:
                        fails.append("description step %d differs: frozen %s, %s %s" % (i + 1, w, os.path.basename(a.plan), g))
            else:
                notes.append("description %s plays the frozen run's %d steps and actions" % (os.path.basename(a.plan), len(want)))
    for n in notes:
        print("  " + n)
    if fails:
        for f in fails[:60]:
            print("  FAIL " + f)
        if len(fails) > 60:
            print("  ... and %d more" % (len(fails) - 60))
        print("frozen: FAIL (%d)" % len(fails))
        return 1
    print("frozen: ok")
    return 0


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--jobs", type=int, default=1, choices=range(1, 17), help="concurrent file checks, same SHA-256 comparison")
    ap.add_argument("--manifest", default=DEFAULT_MANIFEST)
    ap.add_argument("--project", default=None)
    ap.add_argument("--write", action="store_true")
    ap.add_argument("--run-dir", default=None)
    ap.add_argument("--flags", default=None)
    ap.add_argument("--flags-file", default=None)
    ap.add_argument("--plan", default=None)
    a = ap.parse_args()
    if a.write:
        if not a.run_dir:
            print("--write needs --run-dir")
            return 2
        a.project = a.project or DEFAULT_PROJECT
        return write(a)
    return check(a)


if __name__ == "__main__":
    sys.exit(main())

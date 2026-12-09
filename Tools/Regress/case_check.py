#!/usr/bin/env python3
"""Surgeo case checker: reads a data-made surgery (case.json, anatomy.json, procedure.json in
Tools/Harness/cases/CASE/) and reports every problem the Unity run would otherwise hit minutes in.

    python Tools/Regress/case_check.py CASE [--clean] [--patient NAME]
    python Tools/Regress/case_check.py --selftest

CASE is a case name (under Tools/Harness/cases) or a folder. Exit 0 and "ok" when no error; exit 1 and every
problem listed otherwise. Warnings (W) are printed but do not fail. The C# is the source of truth and is read, not
copied: the fields of the data classes, the verb table, and the `case "..."` labels of PlanAct / PlanActWorld.
"""
import json
import math
import os
import re
import sys

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
CASES = os.path.join(ROOT, "Tools", "Harness", "cases")
FIXTURES = os.path.join(ROOT, "Tools", "Regress", "case_check_fixtures")
SRC = {
    "builder": os.path.join(ROOT, "Assets/Surgeo/Editor/BodyParts3D/FullBodySurgerySceneBuilder.LapData.cs"),
    "anatomy": os.path.join(ROOT, "Assets/Surgeo/SurgeryDemo/Procedures/LapSurgeonBase.Anatomy.cs"),
    "script": os.path.join(ROOT, "Assets/Surgeo/Core/Tissue/ProcedureScript.cs"),
    "plan": os.path.join(ROOT, "Assets/Surgeo/SurgeryDemo/Procedures/LapSurgeonBase.Plan.cs"),
    "planworld": os.path.join(ROOT, "Assets/Surgeo/SurgeryDemo/Procedures/LapSurgeonBase.PlanWorld.cs"),
}
CATALOG_TSV = os.path.join(ROOT, "Assets/Surgeo/Generated/BodyParts3D/BodyPartCatalog.tsv")
ARGS_WORLD = os.path.join(ROOT, "Tools/Regress/args_world.txt")

# Read by the harness (Tools/Regress/regress_run.py), not by Unity's JsonUtility: not unknown, just not C#.
HARNESS_CASE_FIELDS = {"PortsNote", "World", "WorldCt", "WorldWorkset", "WorldWorksetCt", "WorldWorksetNote"}
CELL_LIMIT = 40_000_000
CELL_WARN = 10_000_000


# ---------------------------------------------------------------- reading the C#

def read(path):
    with open(path, encoding="utf-8") as fh:
        return fh.read()


def read_src(key):
    """A C# source; "builder" is every FullBodySurgerySceneBuilder.LapData*.cs (the data builder is split in files)."""
    if key != "builder":
        return read(SRC[key])
    d = os.path.dirname(SRC["builder"])
    files = sorted(f for f in os.listdir(d) if re.match(r"FullBodySurgerySceneBuilder\.LapData\w*\.cs$", f))
    if not files:
        raise OSError("no FullBodySurgerySceneBuilder.LapData*.cs in " + d)
    return "\n".join(read(os.path.join(d, f)) for f in files)


def class_fields(text):
    """{class name: {public instance field name: C# type}} for the data classes in a C# file."""
    out = {}
    cls = None
    depth = 0
    for line in text.splitlines():
        m = re.match(r"\s*public\s+(?:sealed\s+)?class\s+(\w+)", line)
        if m and cls is None:
            cls = m.group(1)
            out[cls] = {}
            depth = 0
        if cls is None:
            continue
        depth += line.count("{") - line.count("}")
        line = re.sub(r"\([^)]*\)", "", line)
        fm = re.match(r"\s*public\s+(?!static|sealed|abstract|override|class|const|readonly|void)([\w\[\]<>?.]+)\s+([^()]*?);\s*(//.*)?$", line)
        if fm:
            decl = re.sub(r"\{[^}]*\}", "", fm.group(2))
            for part in decl.split(","):
                nm = re.match(r"\s*(\w+)\s*(=|$)", part)
                if nm:
                    out[cls][nm.group(1)] = fm.group(1)
        if depth <= 0 and "}" in line and cls is not None and out[cls]:
            cls = None
    return out


def verb_table(text):
    """{verb: (target kinds, tool kinds)} from ProcedureScript.Verbs."""
    t = {}
    for m in re.finditer(r'\(\s*"(\w+)"\s*,\s*"([^"]*)"\s*,\s*"([^"]*)"\s*,\s*"', text):
        t[m.group(1)] = (set(filter(None, m.group(2).split("|"))), set(filter(None, m.group(3).split("|"))))
    return t


def case_labels(text, method):
    """The `case "x":` labels inside a method's body (brace matched)."""
    i = text.find(method)
    if i < 0:
        return None
    j = text.find("{", i)
    d, k = 0, j
    while k < len(text):
        if text[k] == "{":
            d += 1
        elif text[k] == "}":
            d -= 1
            if d == 0:
                break
        k += 1
    return set(re.findall(r'case\s+"(\w+)"\s*:', text[j:k]))


def builder_tool_names(text):
    """{kind: display name} from the data builder's `case "kind": set.Lay(...Named(kind, "Display")...)` table."""
    lay = {}
    for m in re.finditer(r'case "(\w+)":[^;]*?Named\(kind,\s*"([^"]+)"\)', text):
        lay[m.group(1)] = m.group(2)
    return lay


def other_instrument_names():
    """The scalpel's and the Veress needle's names, which every tray lays."""
    names = []
    try:
        tx = read(os.path.join(os.path.dirname(SRC["builder"]), "FullBodySurgerySceneBuilder.Laparoscopy.cs"))
        for f in ("Scalpel", "Veress"):
            m = re.search(r'LapInstrumentFactory\.%s\("([^"]+)"' % f, tx)
            if m:
                names.append(m.group(1))
    except OSError:
        pass
    return names


def typename_ok(v, ty, fields):
    """None when the JSON value v fits the C# type ty (JsonUtility's reading), else what was expected."""
    num = lambda q: isinstance(q, (int, float)) and not isinstance(q, bool)
    if ty in ("float", "double"):
        return None if num(v) else "a number"
    if ty in ("int", "long"):
        return None if isinstance(v, int) and not isinstance(v, bool) else "an integer"
    if ty == "bool":
        return None if isinstance(v, bool) else "true or false"
    if ty == "string":
        return None if isinstance(v, str) else "a string"
    if ty.endswith("[]"):
        if not isinstance(v, list):
            return "a list"
        for q in v:
            bad = typename_ok(q, ty[:-2], fields)
            if bad:
                return "a list of " + bad
        return None
    if ty in fields:
        return None if isinstance(v, dict) else "an object"
    return None


def type_pass(obj, cls, fields, where, rep):
    """Wrong JSON types against the C# field types, recursively (a bad type is an error, never a traceback)."""
    if cls not in fields:
        return
    if not isinstance(obj, dict):
        rep.e("%s: expected an object" % where)
        return
    for k, v in obj.items():
        ty = fields[cls].get(k)
        if ty is None:
            continue
        bad = typename_ok(v, ty, fields)
        if bad:
            extra = "; exactly one target is allowed, a single string" if (cls, k) == ("DataCaseFile", "Target") else ""
            rep.e("%s: field '%s' should be %s, got %s%s" % (where, k, bad, json.dumps(v)[:40], extra))
            continue
        base = ty[:-2] if ty.endswith("[]") else ty
        if base in fields:
            for n, q in enumerate(v if isinstance(v, list) else [v]):
                type_pass(q, base, fields, "%s %s[%d]" % (where, k, n), rep)


# ---------------------------------------------------------------- the catalog (bounding boxes, mm)

CAT_NAMES = {}
BED_TOUCH_MM = 3.0      # the builder's BedReach: a Bed part's surface within this of the tissue's


def parts_box(cat, pids):
    """The union box (mm) of catalog parts, or None when none is in the catalog."""
    boxes = [cat[str(p).lower()] for p in (pids or []) if cat is not None and str(p).lower() in cat]
    if not boxes:
        return None
    return ([min(b[0][i] for b in boxes) for i in range(3)], [max(b[1][i] for b in boxes) for i in range(3)])


def box_gap_mm(a, b):
    """The distance between two boxes (0 when they overlap)."""
    return math.sqrt(sum(max(0.0, a[0][i] - b[1][i], b[0][i] - a[1][i]) ** 2 for i in range(3)))


def load_catalog():
    if not os.path.exists(CATALOG_TSV):
        return None
    cat = {}
    with open(CATALOG_TSV, encoding="utf-8") as fh:
        head = fh.readline().rstrip("\n").split("\t")
        col = {n: i for i, n in enumerate(head)}
        for line in fh:
            v = line.rstrip("\n").split("\t")
            try:
                lo = [float(v[col[k]]) for k in ("min_x_mm", "min_y_mm", "min_z_mm")]
                hi = [float(v[col[k]]) for k in ("max_x_mm", "max_y_mm", "max_z_mm")]
            except (ValueError, KeyError, IndexError):
                continue
            cat[v[col["id"]].lower()] = (lo, hi)
            if "name" in col:
                CAT_NAMES[v[col["id"]].lower()] = v[col["name"]]
    return cat


# ---------------------------------------------------------------- CT patients (the C# resolver, offline)

# CtAnatomyMap.Rules (Assets/Surgeo/Core/Anatomy/CtPatientCase.cs): layer, ids, look, new
_SMALL = ["FJ%d" % i for i in range(2574, 2629)] + ["FJ3396"]
CT_RULES = {r[0]: r for r in [
    ("liver", None, "Liver", False), ("gallbladder", ["FJ2817"], None, False), ("stomach", ["FJ2564"], None, False),
    ("duodenum", ["FJ2573"], None, False), ("pancreas", ["FJ1895"], None, False), ("spleen", ["FJ2561"], None, False),
    ("kidney_left", ["FJ3145"], None, False), ("kidney_right", ["FJ3147"], None, False),
    ("adrenal_gland_left", ["FJ3129"], None, False), ("adrenal_gland_right", ["FJ3130"], None, False),
    ("colon", "FJ2565 FJ2566 FJ2567 FJ2571 FJ2572 FJ2568 FJ2569 FJ2570 FJ3398".split(), None, False),
    ("small_bowel", _SMALL, None, False), ("skin", ["FJ2810"], None, False),
    ("trunk_wall", None, "Muscle", True), ("thorax", None, "Muscle", True), ("skeleton", None, "Bone", True),
    ("aorta", None, "Artery", True), ("vena_cava", None, "Vein", True), ("urinary_bladder", None, "Gland", True),
    ("prostate", None, "Gland", True)]}


def _inside_liver(name, look):
    if look not in ("Artery", "Vein", "Bile"):
        return False
    n = (name or "").lower()
    if "hepatic vein" in n:
        return True
    return any(w in n for w in ("hepatic", "portal", "biliary", "caudate", "lobe")) and \
        any(w in n for w in ("segment", "tributary", "biliary tree", "branch", "sector"))


def patient_dir(patient):
    for base in (ROOT, os.path.join(ROOT, "..", "Surgeo-world")):
        d = os.path.join(base, "SampleModels", "CtPatients", patient)
        if os.path.exists(os.path.join(d, "surgeo_patient.tsv")):
            return d
    return None


def patient_dropped(patient):
    """{atlas id: ("rule", CT part id) | ("liver"|"torso", None)} for the ids the patient's catalog drops, replaying
    CtAnatomyMap.Plan and CtPatientCatalogBuilder.Build; None when the patient's files are not found."""
    import struct
    d = patient_dir(patient)
    if d is None or not os.path.exists(CATALOG_TSV):
        return None
    with open(CATALOG_TSV, encoding="utf-8") as fh:
        head = fh.readline().rstrip("\n").split("\t")
        col = {n: i for i, n in enumerate(head)}
        rows = []
        for line in fh:
            v = line.rstrip("\n").split("\t")
            if len(v) > col["look"]:
                rows.append({"id": v[col["id"]].upper(), "name": v[col["name"]], "look": v[col["look"]], "v": v, "col": col})
    lines = [l.rstrip("\r\n").split("\t") for l in open(os.path.join(d, "surgeo_patient.tsv"), encoding="utf-8")]
    hdr = {l[0][2:].strip(): l[1:] for l in lines if l and l[0].startswith("#")}
    layers = [l[0] for l in lines if l and not l[0].startswith("#") and l[0] != "layer" and len(l) > 8 and l[8] == "1"]
    taken, plan = set(), []
    for lay in layers:
        rule = CT_RULES.get(lay)
        if rule is None:
            continue
        _, ids, look, new = rule
        if new:
            plan.append(dict(layer=lay, pid="CT_" + lay, removed=[], new=True))
            continue
        m = [r for r in rows if r["id"] not in taken and (r["look"] == look if look else r["id"] in ids)]
        if not m:
            continue
        taken.update(r["id"] for r in m)
        plan.append(dict(layer=lay, pid=m[0]["id"] if len(m) == 1 else "CT_" + lay, removed=[] if len(m) == 1 else [r["id"] for r in m], new=False))
    dropped = {x: ("rule", p["pid"]) for p in plan for x in p["removed"]}
    if any(p["pid"] == "CT_liver" for p in plan):
        for r in rows:
            if _inside_liver(r["name"], r["look"]) and r["id"] not in dropped:
                dropped[r["id"]] = ("liver", None)
    kept_ids = {p["pid"] for p in plan if not p["removed"] and not p["new"]}
    if "torso" in hdr and os.path.exists(os.path.join(d, hdr["torso"][0])):
        f = open(os.path.join(d, hdr["torso"][0]), "rb")
        if f.read(4) == b"CTMK":
            nx, ny, nz = struct.unpack("<3i", f.read(12))
            o = struct.unpack("<3f", f.read(12))
            h = struct.unpack("<f", f.read(4))[0]
            vox = f.read(nx * ny * nz)
            kn = hdr.get("keep_near")
            by = {r["id"]: r for r in rows}

            def cen(r):
                v, c = r["v"], r["col"]
                try:
                    return [(float(v[c["min_" + a + "_mm"]]) + float(v[c["max_" + a + "_mm"]])) / 2 for a in "xyz"]
                except (ValueError, KeyError, IndexError):
                    return None
            nc = cen(by[kn[0].upper()]) if kn and kn[0].upper() in by else None
            for r in rows:
                if r["id"] in dropped or r["id"] in kept_ids or r["look"] in ("Skin", "Hair"):
                    continue
                c = cen(r)
                if c is None:
                    continue
                i, j, k = [int(round((c[t] - o[t]) / h)) for t in range(3)]
                if not (0 <= i < nx and 0 <= j < ny and 0 <= k < nz) or vox[i + nx * (j + ny * k)] == 0:
                    continue
                hil = nc is not None and r["look"] in ("Bile", "Artery", "Vein") and sum((c[t] - nc[t]) ** 2 for t in range(3)) ** .5 <= float(kn[1])
                if not hil:
                    dropped[r["id"]] = ("torso", None)
    return dropped


def patient_problem(dropped, pid, standin):
    """Why an atlas id has no part on the patient (None when it has one): strict = the part is made soft, so a
    dropped id has none; standin = a multi-part rule's CT part stands in for it."""
    why = dropped.get(str(pid).upper())
    if why is None:
        return None
    if why[0] == "rule":
        return None if standin else "replaced by the CT part %s (several parts became one; no stand-in for a part the case makes soft)" % why[1]
    return "left out by the patient's catalog (%s)" % ("a vessel or duct inside the CT liver" if why[0] == "liver" else "inside the CT body, not a hilum part kept")


# ---------------------------------------------------------------- the checker

class Report:
    def __init__(self):
        self.errors, self.warnings, self.notes = [], [], []

    def e(self, m):
        self.errors.append(m)

    def w(self, m):
        self.warnings.append(m)

    def n(self, m):
        self.notes.append(m)


def load_json(path, rep, what):
    if not os.path.exists(path):
        return None
    try:
        return json.loads(read(path))
    except (ValueError, OSError) as ex:
        rep.e("%s: does not parse: %s" % (what, ex))
        return False


def unknown(obj, cls, fields, where, rep, extra=()):
    if not isinstance(obj, dict):
        rep.e("%s: expected an object" % where)
        return
    if cls not in fields:
        return
    for k in obj:
        if k not in fields[cls] and k not in extra:
            rep.w("%s: unknown field '%s' (JsonUtility ignores it silently)" % (where, k))


def world_args():
    """(spacing mm, fine divisor) from args_world.txt."""
    try:
        t = read(ARGS_WORLD)
    except OSError:
        return None, None
    h = re.search(r"-surgeo-dissect-world\s+([\d.]+)", t)
    f = re.search(r"-surgeo-dissect-world-fine\s+(\d+)", t)
    return (float(h.group(1)) if h else None), (int(f.group(1)) if f else 0)


def split_landmark(spec):
    at = spec.find("@")
    if at > 0:
        return spec[:at], spec[at + 1:]
    return spec, ""


def check(case_dir, clean, patient=None):
    rep = Report()
    fields = {}
    for key in ("builder", "anatomy", "script"):
        try:
            fields.update(class_fields(read_src(key)))
        except OSError as ex:
            rep.w("C#: cannot read the %s source: %s (field checks skipped)" % (key, ex))
    for cls in ("DataCaseFile", "DataTiltSpec", "DataPortSpec", "DataStructureSpec", "DataShotSpec", "AnatomySpec", "AnatomyEntry", "AnatomyTool", "ProcedureScript", "ProcedureScriptStep", "ProcedureAction"):
        if not fields.get(cls):
            rep.w("C#: class %s (or its fields) not found; its fields are not checked (did the C# move?)" % cls)
    try:
        verbs = verb_table(read(SRC["script"]))
    except OSError:
        verbs = {}
    try:
        plan_verbs = case_labels(read(SRC["plan"]), "IEnumerator PlanAct(")
        # the switch moved into PlanActWorldBody (PlanActWorld wraps it, marking the tool engaged); older trees: PlanActWorld
        world_verbs = case_labels(read(SRC["planworld"]), "IEnumerator PlanActWorldBody(") or case_labels(read(SRC["planworld"]), "IEnumerator PlanActWorld(")
    except OSError:
        plan_verbs = world_verbs = None
    if not verbs:
        rep.w("C#: the verb table (ProcedureScript.Verbs) was not found; verbs are not checked")
    if not plan_verbs:
        rep.w("C#: the case labels of PlanAct were not found; verb support is not checked")
        plan_verbs = None
    if not world_verbs:
        rep.w("C#: the case labels of PlanActWorld were not found; clean-path verb support is not checked")
        world_verbs = None
    try:
        lay_names = builder_tool_names(read_src("builder"))
    except OSError:
        lay_names = {}
    if not lay_names:
        rep.w("C#: the data builder's instrument table (Named(kind, \"...\")) was not found; tool kinds and names are not checked")

    case = load_json(os.path.join(case_dir, "case.json"), rep, "case.json")
    anat = load_json(os.path.join(case_dir, "anatomy.json"), rep, "anatomy.json")
    proc = load_json(os.path.join(case_dir, "procedure.json"), rep, "procedure.json")
    if anat is None:
        rep.e("anatomy.json is missing")
    if proc is None:
        rep.e("procedure.json is missing")
    if case is None:
        rep.w("case.json is missing: the case's structures, tools and lattice are not checked (anatomy binds to a scene made some other way)")
    if case is False or anat is False or proc is False:
        return rep
    if anat is None or proc is None:
        return rep

    # ---- 1. field names
    if case is not None:
        unknown(case, "DataCaseFile", fields, "case.json", rep, HARNESS_CASE_FIELDS)
        if isinstance(case.get("Tilt"), dict):
            unknown(case["Tilt"], "DataTiltSpec", fields, "case.json Tilt", rep)
        for i, p in enumerate(case.get("Ports", []) or []):
            unknown(p, "DataPortSpec", fields, "case.json Ports[%d]" % i, rep)
        for s in case.get("Structures", []) or []:
            unknown(s, "DataStructureSpec", fields, "case.json structure '%s'" % s.get("Name", "?") if isinstance(s, dict) else "case.json structure", rep)
        for i, s in enumerate(case.get("Shots", []) or []):
            unknown(s, "DataShotSpec", fields, "case.json Shots[%d]" % i, rep)
        for k in ("World", "WorldCt"):
            if k in case and not (isinstance(case[k], str) and "-surgeo-" in case[k]):
                rep.w("case.json %s: not a string of -surgeo- flags" % k)
    unknown(anat, "AnatomySpec", fields, "anatomy.json", rep)
    for e in anat.get("Structures", []) or []:
        unknown(e, "AnatomyEntry", fields, "anatomy.json structure '%s'" % (e.get("Name", "?") if isinstance(e, dict) else "?"), rep)
    for t in anat.get("Tools", []) or []:
        unknown(t, "AnatomyTool", fields, "anatomy.json tool '%s'" % (t.get("Name", "?") if isinstance(t, dict) else "?"), rep)
    unknown(proc, "ProcedureScript", fields, "procedure.json", rep)
    for si, st in enumerate(proc.get("Steps", []) or []):
        unknown(st, "ProcedureScriptStep", fields, "procedure.json step %d" % (si + 1), rep)
        for ai, a in enumerate((st.get("Actions", []) or []) if isinstance(st, dict) else []):
            unknown(a, "ProcedureAction", fields, "procedure.json step %d action %d" % (si + 1, ai + 1), rep)

    before = len(rep.errors)
    if case is not None:
        type_pass(case, "DataCaseFile", fields, "case.json", rep)
    type_pass(anat, "AnatomySpec", fields, "anatomy.json", rep)
    type_pass(proc, "ProcedureScript", fields, "procedure.json", rep)
    if len(rep.errors) > before:
        rep.n("wrong JSON types found: fix them first, the other checks were skipped")
        return rep

    a_structs = [s for s in (anat.get("Structures") or []) if isinstance(s, dict)]
    a_by = {s.get("Name", ""): s for s in a_structs}
    effects = set(anat.get("Effects") or [])

    # ---- the case: structures, target, names
    cat = load_catalog()
    c_structs = [s for s in ((case or {}).get("Structures") or []) if isinstance(s, dict)]
    c_names = [s.get("Name", "") for s in c_structs]
    c_by = {s.get("Name", ""): s for s in c_structs}
    part_ok = (lambda pid: True) if cat is None else (lambda pid: pid.lower() in cat)
    patient_gone = patient_dropped(patient) if (patient and case is not None) else None
    if patient and case is not None and patient_gone is None:
        rep.w("--patient %s: its surgeo_patient.tsv or the catalog TSV was not found; dropped parts and stand-ins are not checked" % patient)
    if case is not None:
        if cat is None:
            rep.w("BodyParts3D catalog TSV not found at %s: part ids and the lattice size are not checked" % os.path.relpath(CATALOG_TSV, ROOT))
        if patient:
            rep.w("--patient %s: CT patient catalogs (Generated/Patients/%s) replace organ parts; the BodyParts3D catalog is used for part ids and boxes" % (patient, patient))
        for n in set(c_names):
            if c_names.count(n) > 1:
                rep.e("case.json: structure '%s' is declared %d times" % (n, c_names.count(n)))
        # a Bed part whose bounding box does not reach the tissue's cannot be glued to it: the case's Bed against the target's parts
        tgt = c_by.get(case.get("Target", "")) if isinstance(case.get("Target", ""), str) else None
        if tgt is not None:
            tbox = parts_box(cat, tgt.get("Parts"))
            for bid in (case.get("Bed") or []):
                bbox = parts_box(cat, [bid]) if re.match(r"FJ\d", str(bid), re.I) else None
                if tbox and bbox and box_gap_mm(tbox, bbox) > BED_TOUCH_MM:
                    rep.e("case.json Bed '%s': its bounding box is %.0f mm from the target '%s' (more than %.0f mm): it cannot be glued to it" % (bid, box_gap_mm(tbox, bbox), tgt.get("Name"), BED_TOUCH_MM))
        for bid in (case.get("Bed") or []):
            if patient_gone is not None and re.match(r"FJ\d", str(bid), re.I):
                why = patient_problem(patient_gone, bid, standin=True)
                if why:
                    rep.e("case.json Bed '%s' on patient %s: %s" % (bid, patient, why))
        for s in c_structs:
            if s.get("Builder", "organ") not in ("organ", "tube", "sheet"):
                rep.e("case.json: structure '%s': Builder '%s' is not organ, tube or sheet" % (s.get("Name"), s.get("Builder")))
        # 2. exactly one target (a list is a type error, reported above)
        target = case.get("Target", "")
        if not target:
            rep.e("case.json: no Target")
        elif target not in c_by:
            rep.e("case.json: Target '%s' is not a structure of the case" % target)
        elif c_by[target].get("Builder", "organ") != "organ":
            rep.w("case.json: Target '%s' has Builder '%s', not organ; the C# falls back to the first organ as the main tissue" % (target, c_by[target].get("Builder")))
        if "Targets" in case:
            rep.e("case.json: 'Targets' (more than one target) is not a field; exactly one Target")

        for i, s in enumerate(c_structs):
            nm, b = s.get("Name", ""), s.get("Builder", "organ")
            where = "case.json structure '%s'" % nm
            if s.get("CutAcross") and b != "sheet":
                rep.e("%s: CutAcross is for a sheet only (this is a %s)" % (where, b))
            for pid in s.get("Parts", []) or []:
                if not part_ok(pid):
                    rep.e("%s: part '%s' is not in the BodyParts3D catalog" % (where, pid))
            if patient_gone is not None and (s.get("Parts") or []):
                pid = s["Parts"][0]
                why = patient_problem(patient_gone, pid, standin=(b == "sheet"))
                if why:
                    rep.e("%s: part '%s' on patient %s: %s" % (where, pid, patient, why))
            if b == "organ" and not s.get("Parts"):
                rep.e("%s: an organ with no Parts" % where)
            sbox = parts_box(cat, s.get("Parts"))
            for bid in (s.get("Bed") or []):
                if sbox and re.match(r"FJ\d", str(bid), re.I):
                    bbox = parts_box(cat, [bid])
                    if bbox and box_gap_mm(sbox, bbox) > BED_TOUCH_MM:
                        rep.e("%s: Bed '%s': its bounding box is %.0f mm from the structure's (more than %.0f mm): it cannot be glued to it" % (where, bid, box_gap_mm(sbox, bbox), BED_TOUCH_MM))
            for bid in (s.get("Bed") or []):
                # as the C# finds a Bed entry: an atlas id, a part's name, or (not an id) a word its name contains
                bs = str(bid)
                is_id = bool(re.match(r"FJ\d", bs, re.I))
                if is_id:
                    if not part_ok(bs):
                        rep.e("%s: Bed '%s' is not in the BodyParts3D catalog" % (where, bs))
                    elif patient_gone is not None:
                        why = patient_problem(patient_gone, bs, standin=True)
                        if why:
                            rep.e("%s: Bed '%s' on patient %s: %s" % (where, bs, patient, why))
                elif bs in c_names:
                    rep.e("%s: Bed '%s' is a structure of the case; a Bed names static parts (the structures hold to each other through their EndAt and Of)" % (where, bs))
                elif cat is not None and CAT_NAMES and not any(bs.lower() in nm.lower() for nm in CAT_NAMES.values()):
                    rep.e("%s: Bed '%s' names no part of the BodyParts3D catalog" % (where, bs))
            ea = s.get("EndAt", "")
            if ea:
                if ea in c_names and c_names.index(ea) > i:
                    rep.w("%s: EndAt '%s' is built after it (the tube does not follow it)" % (where, ea))
                elif ea not in c_names and not part_ok(ea):
                    rep.e("%s: EndAt '%s' is neither a structure nor a catalog part" % (where, ea))
                elif ea not in c_names and patient_gone is not None:
                    why = patient_problem(patient_gone, ea, standin=True)
                    if why:
                        rep.e("%s: EndAt '%s' on patient %s: %s" % (where, ea, patient, why))
            if b == "tube":
                path = s.get("Path") or []
                if len(path) >= 2:
                    for mark in path:
                        pid, how = split_landmark(mark)
                        if how and not (how in ("top", "bottom") or (how.startswith("nearest:") and len(how) > 8)):
                            rep.e("%s: landmark '%s': '%s' is not top, bottom or nearest:REF" % (where, mark, how))
                            continue
                        if how == "" and pid in c_names:
                            if c_names.index(pid) >= i and not (cat and pid.lower() in cat):
                                rep.e("%s: landmark '%s' names a structure built at or after it (its centre is not known; the tube is not built)" % (where, mark))
                        elif not part_ok(pid):
                            rep.e("%s: landmark '%s': '%s' is not a catalog part%s" % (where, mark, pid, " (a structure's name takes no @ form)" if pid in c_names else ""))
                        if how.startswith("nearest:"):
                            ref = how[8:]
                            if not (ref in c_names or part_ok(ref)):
                                rep.e("%s: landmark '%s': reference '%s' is neither a part nor a structure" % (where, mark, ref))
                elif len(path) == 1:
                    rep.e("%s: Path has 1 landmark; it needs 2 or more (or leave it out and give Parts)" % where)
                if len(path) < 2 and not s.get("Parts"):
                    rep.e("%s: a tube with neither Parts nor a Path of 2+ landmarks (no line, and in clean mode no pinned root)" % where)
                if not s.get("EndAt"):
                    rep.w("%s: a tube with no EndAt (its line starts at the end farthest from the default point, and it follows nothing)" % where)
                if s.get("From", 0) >= s.get("To", 1):
                    rep.e("%s: From %s is not below To %s" % (where, s.get("From", 0), s.get("To", 1)))
            if b == "sheet":
                of = s.get("Of", "")
                if not of:
                    rep.e("%s: a sheet with no Of (the structure on its near side)%s" % (where, "; clean mode needs it" if clean else ""))
                elif of not in c_names:
                    rep.e("%s: Of '%s' is not a structure of the case" % (where, of))
                elif c_names.index(of) >= i:
                    rep.e("%s: Of '%s' is built at or after the sheet (the sheet is not built)" % (where, of))
                if not s.get("Parts"):
                    rep.e("%s: a sheet with no Parts (the part on its far side)" % where)

        # shots
        for sh in case.get("Shots", []) or []:
            at = sh.get("At", "")
            if at and at not in c_names and not part_ok(at):
                rep.e("case.json shot '%s': At '%s' is neither a structure nor a part" % (sh.get("Name"), at))

        # tilt / tools
        tools_laid = list(case.get("Tools") or [])
        lay = lay_names
        for k in tools_laid:
            if lay and k not in lay:
                rep.e("case.json: Tools has '%s', no instrument of that kind (the builder lays: %s)" % (k, ", ".join(sorted(lay))))

        # anatomy structures bind to the case's structures: clean mode by name (or by Body in a world tissue's name),
        # the old path by Body in a soft body's name ("Pretty(Name) FJ..", "(vessel wall)", "(fold)")
        def pretty(n):
            n = n.replace("_", " ").strip()
            return n[:1].upper() + n[1:]

        def body_names(s, is_clean):
            b, nm = s.get("Builder", "organ"), pretty(s.get("Name", ""))
            if b == "organ":
                return [nm + " " + (s.get("Parts") or [""])[0]]
            if b == "tube":
                return [nm + (" (vessel)" if is_clean else " (vessel wall)")]
            return [nm + " (fold)"]

        def body_binds(entry, is_clean):
            body = entry.get("Body", "")
            return bool(body) and any(body.lower() in n.lower() for s in c_structs for n in body_names(s, is_clean))

        for nm, e in a_by.items():
            if clean:
                if nm not in c_by:
                    if body_binds(e, True):
                        rep.w("anatomy.json: structure '%s' matches no case structure by name; its Body '%s' binds instead" % (nm, e.get("Body")))
                    else:
                        rep.e("anatomy.json: structure '%s' matches no case structure by name and its Body '%s' is in no world tissue's name" % (nm, e.get("Body")))
            elif not body_binds(e, False):
                rep.e("anatomy.json: structure '%s': Body '%s' is a substring of no soft body's name (%s); the old path binds nothing" % (nm, e.get("Body"), ", ".join(n for s in c_structs for n in body_names(s, False))))
            if nm in c_by and e.get("Kind", "organ") != c_by[nm].get("Builder", "organ"):
                rep.e("anatomy.json: '%s' is a %s but the case builds it as a %s" % (nm, e.get("Kind", "organ"), c_by[nm].get("Builder", "organ")))
        for nm in c_names:
            if nm not in a_by and nm != "":
                rep.w("case.json: structure '%s' is not in the anatomy (no procedure can name it)" % nm)

    # ---- tools: names and kinds as the binder makes them
    tools = {}  # name -> kind
    if anat.get("Tools"):
        laid = None
        if case is not None and lay_names:
            # the instruments the data builder lays, by their names, as the binder searches them (Object a substring)
            laid, cnt = other_instrument_names(), {}
            for k in tools_laid:
                if k in lay_names:
                    cnt[k] = cnt.get(k, 0) + 1
                    laid.append("%s %d" % (lay_names[k], cnt[k]))
        for tl in anat["Tools"]:
            if isinstance(tl, dict) and tl.get("Name"):
                tools[tl["Name"]] = tl.get("Kind", "")
                ob = tl.get("Object", "")
                if laid is not None and not any(ob.lower() in n.lower() for n in laid):
                    rep.w("anatomy.json tool '%s': Object '%s' matches no instrument the case lays (%s); the tool falls back to kind order" % (tl["Name"], ob, ", ".join(laid)))
    elif case is not None:
        # an instrument is counted by its ToolKind: a maryland is a Dissector, which counts as "grasper"
        count = {}
        for k in tools_laid:
            kind = {"maryland": "grasper"}.get(k, k)
            count[kind] = count.get(kind, 0) + 1
            tools["%s_%d" % (kind, count[kind])] = kind
    else:
        rep.n("tools not checked (no anatomy Tools and no case.json to lay them out)")
    check_tools = bool(tools)

    # ---- 3-5. the procedure
    sup_world = world_verbs or set()
    sup_plan = plan_verbs or set()
    steps = proc.get("Steps") or []
    if not steps:
        rep.e("procedure.json: no steps")
    divided, closures = set(), {}
    holding = set()
    for si, st in enumerate(steps):
        if not isinstance(st, dict) or not st.get("Actions"):
            rep.e("procedure.json step %d: no actions" % (si + 1))
            continue
        for ai, x in enumerate(st["Actions"]):
            if not isinstance(x, dict):
                rep.e("procedure.json step %d action %d: empty" % (si + 1, ai + 1))
                continue
            verb = x.get("Verb", "")
            where = "procedure.json step %d action %d (%s)" % (si + 1, ai + 1, verb)
            if verbs and verb not in verbs:
                rep.e("%s: unknown verb '%s' (ProcedureScript.Verbs: %s)" % (where, verb, ", ".join(sorted(verbs))))
                continue
            tkinds, toolkinds = verbs.get(verb, (set(), set()))
            # verbs the runner supports
            if plan_verbs is not None:
                no_struct = verb in ("effect", "retract", "release")
                if no_struct or not clean:
                    ok = verb in sup_plan
                    which = "PlanAct"
                else:
                    ok = verb in sup_world or verb in ("effect", "retract", "release")
                    which = "PlanActWorld"
                if not ok:
                    rep.e("%s: the verb is not handled by %s%s" % (where, which, " (clean path: the world's tissue)" if which == "PlanActWorld" else ""))
            # structure
            sname = x.get("Structure", "")
            st_entry = None
            if tkinds:
                st_entry = a_by.get(sname)
                if not sname or st_entry is None:
                    rep.e("%s: structure '%s' is not in the anatomy" % (where, sname))
                elif st_entry.get("Kind", "organ") not in tkinds:
                    rep.e("%s: '%s' is a %s, the verb needs %s" % (where, sname, st_entry.get("Kind", "organ"), "|".join(sorted(tkinds))))
            elif sname and sname not in a_by:
                rep.e("%s: structure '%s' is not in the anatomy" % (where, sname))
            # tool
            tname = x.get("Tool", "")
            tool_kind = None
            if toolkinds:
                if not tname:
                    rep.e("%s: the verb needs a Tool" % where)
                elif check_tools:
                    if tname not in tools:
                        rep.e("%s: tool '%s' is not laid out by the case (tools: %s)" % (where, tname, ", ".join(sorted(tools))))
                    else:
                        tool_kind = tools[tname]
                        if tool_kind not in toolkinds:
                            rep.e("%s: tool '%s' is a %s, the verb needs %s" % (where, tname, tool_kind, "|".join(sorted(toolkinds))))
            elif tname and check_tools and tname not in tools:
                rep.e("%s: tool '%s' is not laid out by the case" % (where, tname))

            def share(v, name):
                if not isinstance(v, (int, float)) or v < 0 or v > 1 or (isinstance(v, float) and math.isnan(v)):
                    rep.e("%s: %s %s outside 0..1" % (where, name, v))

            # line / frees / order
            if verb == "divide_sheet" and st_entry is not None:
                n = int(st_entry.get("SheetLines", 2))
                line = x.get("Line", "")
                valid = ["line_%d" % k for k in range(1, max(1, min(n, 6)) + 1)]
                # clean mode's sheet builder adds seam_<structure>: a line where the sheet meets that tissue (WorldTissue seams);
                # which tissues it touches is measured at the build, so any structure of the case other than the sheet is accepted
                is_seam = line.startswith("seam_")
                if is_seam:
                    other = line[len("seam_"):]
                    if not clean: rep.e("%s: '%s' has no line '%s' (seam lines exist in clean mode only)" % (where, sname, line))
                    elif other not in c_by or other == sname: rep.e("%s: seam line '%s' names no structure of the case%s" % (where, line, " other than the sheet" if other == sname else ""))
                    elif c_names.index(other) > c_names.index(sname): rep.e("%s: seam line '%s': '%s' comes after the sheet '%s' in case.json (the builder sees only the tissues built before the sheet)" % (where, line, other, sname))
                    else: valid.append(line)
                if line not in valid and not is_seam:
                    rep.e("%s: '%s' has no line '%s' (it has %s; SheetLines %d)" % (where, sname, line, ", ".join(valid), n))
                divided.add(sname)
            elif verb in ("clip", "ligate"):
                sh = x.get("Shares") or []
                if not sh:
                    rep.e("%s: no Shares" % where)
                for v in sh:
                    share(v, "a share")
                if st_entry is not None:
                    closures.setdefault(sname, []).extend(sh)
            elif verb == "divide" and st_entry is not None:
                share(x.get("Share", 0), "Share")
                lst = closures.get(sname, [])
                if st_entry.get("NeedsClosure"):
                    sv = x.get("Share", 0)
                    if not lst:
                        rep.e("%s: '%s' (NeedsClosure) is divided before any clip or ligate of it" % (where, sname))
                    elif not (any(t < sv for t in lst) and any(t > sv for t in lst)):
                        rep.e("%s: '%s' divided at %s without a clip or tie on each side" % (where, sname, sv))
                divided.add(sname)
            elif verb == "staple" and st_entry is not None:
                share(x.get("Share", 0), "Share")
                sv = x.get("Share", 0)
                closures.setdefault(sname, []).extend([max(0.0, sv - 0.01), min(1.0, sv + 0.01)])   # its own two rows
                divided.add(sname)
            elif verb == "grasp":
                share(x.get("Share", 0), "Share")
                if tname:
                    if tname in holding:
                        rep.e("%s: '%s' already holds something" % (where, tname))
                    holding.add(tname)
            elif verb == "retract":
                mv = x.get("Move") or []
                if len(mv) != 3:
                    rep.e("%s: Move needs 3 numbers" % where)
                elif math.sqrt(sum(v * v for v in mv)) > 60:
                    rep.e("%s: a retraction over 60 mm" % where)
                if tname and tname not in holding:
                    rep.e("%s: '%s' holds nothing" % (where, tname))
            elif verb == "release":
                if tname and tname not in holding:
                    rep.e("%s: '%s' holds nothing" % (where, tname))
                holding.discard(tname)
            elif verb == "dissect_off":
                share(x.get("Share", 0), "Share")
                share(x.get("ShareTo", 1), "ShareTo")
                if not (1 <= int(x.get("Strokes", 8)) <= 40):
                    rep.e("%s: Strokes %s outside 1..40" % (where, x.get("Strokes")))
            elif verb == "suction":
                share(x.get("Share", 0), "Share")
            elif verb == "look":
                share(x.get("Share", 0), "Share")
                d = x.get("Distance", 0)
                if d < 30 or d > 200:
                    rep.e("%s: Distance %s mm outside 30..200" % (where, d))
            elif verb == "effect":
                if x.get("Effect") not in effects:
                    rep.e("%s: no effect '%s' in the anatomy (Effects: %s)" % (where, x.get("Effect"), ", ".join(sorted(effects)) or "none"))
            elif verb == "bag" and st_entry is not None:
                for f in st_entry.get("Frees") or []:
                    if f not in divided:
                        rep.e("%s: '%s' is bagged while still attached by '%s' (not yet divided)" % (where, sname, f))
    for t in sorted(holding):
        rep.e("procedure.json: at the end '%s' still holds tissue (no release)" % t)

    # anatomy: Frees names, NeedsClosure kinds, sheet lines
    for s in a_structs:
        nm = s.get("Name", "")
        for f in s.get("Frees") or []:
            if f not in a_by:
                rep.e("anatomy.json: '%s' Frees '%s', which is not an anatomy structure" % (nm, f))
        if s.get("Kind") not in ("organ", "tube", "sheet"):
            rep.e("anatomy.json: '%s': Kind '%s' is not organ, tube or sheet" % (nm, s.get("Kind")))
        if s.get("Kind") == "sheet" and not (1 <= int(s.get("SheetLines", 2)) <= 6):
            rep.w("anatomy.json: '%s': SheetLines %s is clamped to 1..6" % (nm, s.get("SheetLines")))
        for key in ("FromNear", "AcrossFrom"):
            ref = s.get(key, "")
            if ref and "@" in ref:
                base = ref.split("@")[0]
                names = [q.get("Name") for q in a_structs]
                if base not in names:
                    rep.e("anatomy.json: '%s' %s '%s': no structure '%s'" % (nm, key, ref, base))
                elif names.index(base) > names.index(nm):
                    rep.e("anatomy.json: '%s' %s '%s': '%s' is bound after it (it must come before)" % (nm, key, ref, base))
                try:
                    float(ref.split("@", 1)[1])
                except ValueError:
                    rep.e("anatomy.json: '%s' %s '%s': the share after @ is not a number" % (nm, key, ref))

    # ---- 7. lattice size
    if case is not None and cat is not None:
        lattice(case, c_structs, cat, rep, patient)
    return rep


def box_of(ids, cat):
    lo = [math.inf] * 3
    hi = [-math.inf] * 3
    n = 0
    for pid in ids:
        b = cat.get(pid.lower())
        if not b:
            continue
        n += 1
        for k in range(3):
            lo[k] = min(lo[k], b[0][k])
            hi[k] = max(hi[k], b[1][k])
    return (lo, hi) if n else None


def lattice(case, structs, cat, rep, patient):
    h, div = world_args()
    if h is None:
        rep.w("lattice: no -surgeo-dissect-world spacing in Tools/Regress/args_world.txt; size not estimated")
        return
    allp, thin = [], []
    for s in structs:
        ids = list(s.get("Parts") or [])
        for mark in s.get("Path") or []:
            pid = split_landmark(mark)[0]
            if pid.lower() in cat:
                ids.append(pid)
        allp += ids
        if s.get("Builder") in ("tube", "sheet"):
            thin += ids
    bx = box_of(allp, cat)
    if bx is None:
        rep.w("lattice: none of the case's parts is in the catalog; size not estimated")
        return
    ext = [bx[1][k] - bx[0][k] for k in range(3)]
    # DissectWorld: origin lo - 2h, n = ceil(extent / h) + 3 per axis (extent measured from the origin: + 2h)
    nc = [math.ceil((e + 2 * h) / h) + 3 for e in ext]
    cells = nc[0] * nc[1] * nc[2]
    msg = "lattice: parts box %.0f x %.0f x %.0f mm; coarse h=%g mm: %d x %d x %d = %.1f million cells" % (ext[0], ext[1], ext[2], h, nc[0], nc[1], nc[2], cells / 1e6)
    fcells = 0
    if div and div >= 2:
        tb = box_of(thin, cat)
        if tb:
            hf = h / div
            te = [tb[1][k] - tb[0][k] for k in range(3)]
            nf = [math.ceil((e + 3 * hf) / hf) + 4 for e in te]
            fcells = nf[0] * nf[1] * nf[2]
            msg += "; fine (divisor %d, h=%g mm) over the tubes and sheets (%.0f x %.0f x %.0f mm): %.1f million cells" % (div, hf, te[0], te[1], te[2], fcells / 1e6)
    msg += " (the case's parts only: the World flags' 'more' organs add to the coarse box)"
    worst = max(cells, fcells)
    if worst > CELL_LIMIT:
        rep.e(msg + " - over %d million; raise the spacing or lower the fine divisor" % (CELL_LIMIT // 1_000_000))
    elif worst > CELL_WARN:
        rep.w(msg)
    else:
        rep.n(msg)


def resolve_case(arg):
    if os.path.isdir(arg):
        return arg
    p = os.path.join(CASES, arg)
    return p


def run(case, clean, patient=None, quiet=False):
    d = resolve_case(case)
    if not os.path.isdir(d):
        print("no such case folder: %s" % d)
        return 1, ""
    try:
        rep = check(d, clean, patient)
    except Exception as ex:  # a malformed case must be a report, not a traceback
        rep = Report()
        rep.e("internal error while checking (%s: %s); the case is malformed in a way not yet handled" % (type(ex).__name__, ex))
    out = []
    for m in rep.errors:
        out.append("E: " + m)
    for m in rep.warnings:
        out.append("W: " + m)
    for m in rep.notes:
        out.append("i: " + m)
    out.append("ok" if not rep.errors else "FAILED: %d error(s), %d warning(s)" % (len(rep.errors), len(rep.warnings)))
    text = "\n".join(out)
    if not quiet:
        print(text)
    return (1 if rep.errors else 0), text


def selftest():
    bad = 0
    # (case, clean, expected): None = ok; a string = must fail with it. The old path cannot bind the cholecystectomy's
    # calot_peritoneum (its Body is "Peritoneum over Calot", the fold is "Calot peritoneum (fold)").
    runs = [("splenectomy", False, None), ("splenectomy", True, None), ("cholecystectomy", True, None),
            ("cholecystectomy", False, "Peritoneum over Calot")]
    for case, clean, want in runs:
        rc, text = run(case, clean, quiet=True)
        ok = (rc == 0 and want is None) or (rc == 1 and want is not None and want in text)
        if "C#:" in text:
            ok = False
            text += "\n(the checker could not find parts of the C#: the checks have gone silent)"
        if not ok:
            bad += 1
        print("%s %s%s: exit %d%s" % ("pass" if ok else "FAIL", case, " --clean" if clean else "", rc, "" if want is None else ", expects '%s'" % want))
        if not ok:
            print("    " + text.replace("\n", "\n    "))
    if os.path.isdir(FIXTURES):
        for name in sorted(os.listdir(FIXTURES)):
            d = os.path.join(FIXTURES, name)
            ef = os.path.join(d, "EXPECT.txt")
            if not os.path.isdir(d) or not os.path.exists(ef):
                continue
            want = read(ef).strip().splitlines()
            clean = want[0].strip() == "clean"
            needles = [w for w in want[1:] if w.strip()]
            rc, text = run(d, clean, quiet=True)
            miss = [n for n in needles if n not in text]
            ok = rc == 1 and not miss
            if not ok:
                bad += 1
            print("%s fixture %s: exit %d, expects %s" % ("pass" if ok else "FAIL", name, rc, needles))
            if not ok:
                print("    " + text.replace("\n", "\n    "))
    else:
        print("FAIL: no fixtures at %s" % FIXTURES)
        bad += 1
    print("selftest: %s" % ("ok" if not bad else "%d failed" % bad))
    return 1 if bad else 0


def main(argv):
    if "--selftest" in argv:
        return selftest()
    clean = "--clean" in argv
    patient = None
    rest = []
    it = iter(argv)
    for a in it:
        if a == "--patient":
            patient = next(it, None)
        elif a.startswith("--"):
            if a not in ("--clean",):
                print("unknown option " + a)
                return 2
        else:
            rest.append(a)
    if len(rest) != 1:
        print(__doc__)
        return 2
    return run(rest[0], clean, patient)[0]


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

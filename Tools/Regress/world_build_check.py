#!/usr/bin/env python3
"""Offline check of what a clean scene's world makes at build (option C), before anyone starts Unity.

    python -I Tools/Regress/world_build_check.py <scene-or-case> [--patient P] [--json] [--project DIR]
                                                 [--divide TUBE:SHARE]... [--as-scene]
    python -I Tools/Regress/world_build_check.py --selftest

<scene-or-case>: a case name (appendectomy, cholecystectomy, splenectomy), a scene name (FullBodyLapData_appendectomy)
or a .unity path. The project is the one that holds the built scene and its World/*.asset meshes (--project, else
$SURGEO_WORLD_PROJECT, else this repo, else a sibling Surgeo-world).

It reads the scene's YAML (the WorldTissue fields, the transforms, the static organs in OrganGive.Organs), the tissue and
organ mesh assets (Unity text serialisation: m_IndexBuffer and _typelessdata hex), the scene's .world.args merged over
Tools/Regress/args_world.txt the way regress_run does, and re-runs the world's build on them with numpy:
the coarse and fine lattice fills (first come: tubes, sheets, then organ index), the blocks (4x4x4 at stride 2), the
glue (blocks shared with static organs, WorldTissue.Bed and GlueReach), the J2 joins between data tissues
(WorldTissue.JoinedTo / Touches), the bridges, the pins.

Every rule cites the C# it models (DissectWorld.cs TryBuild unless said otherwise). Where a rule is approximated the
comment says so.

A scene built before J1/J2 has no Kind, Bed, BedSet, JoinedTo or GlueReach in its WorldTissue data. By default those are
derived the way the builder writes them (FullBodySurgerySceneBuilder.LapDataClean.cs, from the case's case.json: Kind =
the structure's Builder, Bed from FindBedParts, JoinedTo from EndAt / Of / seams, GlueReach for a Root free tube). With
--as-scene the scene's own fields are used as saved (a scene without BedSet then glues to everything it touches and
joins wherever tissues touch, as the world does for it).

Not modelled: the union fill's cell owner between two parts of one class is decided layer by layer, not by the C# queue; thin static
vessels (-surgeo-dissect-world-vessels, which data cases strip) are not in the glue; the glue released at the cut (regAlt) and
everything after the build. Offline experiments (the reviewers' scripts) differ from the C# in three ways the hidden flags
--origin, --raw-frame and --vertex-free-only replay: their lattice origin and frame, and the main body's vertex cells taken only
where free (the C# takes them unconditionally), which is what makes the appendix's glue 6 blocks here and 13 to 24 there.

Exit 0 and "ok"; 2 when it could not check (missing scene or asset, parse error, a pc_busy lock naming the project, World assets newer than the scene); 1 and every failure: a tube in more than one piece (>= 50 particles); a data join outside its
declared junction; an undeclared join between data tissues; a fused sheet; glue on a tube's specimen side past its
divide (only with --divide TUBE:SHARE; the share counts from the tube's anchor: its EndAt end when that is a static
organ (the appendix's base), else its first line point).
"""
import argparse
import json
import math
import os
import re
import sys
import time

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
CASES = os.path.join(ROOT, "Tools", "Harness", "cases")
ARGS_WORLD = os.path.join(HERE, "args_world.txt")
SCRIPT_TISSUE = "e9fb62692500449d833c9bc846f92803"     # WorldTissue.cs.meta
SCRIPT_GIVE = "d62164127fe775449a6b0fee3e649e2c"       # OrganGive.cs.meta
NR = 12                     # DissectWorld.cs, NR: blocks a particle can be in: 8 of its own lattice, 4 more
EXTRA = NR - 8
FOFF = 1 << 40              # a fine node's id is FOFF + its cell's linear index; a coarse node's its cell's
MIN_PIECE = 50              # a tube's pieces under this many particles are not counted

# The sheet join reach, ONE place: WorldTissue.SheetJoinReach(fineH) = 1.5 mm + fineH / 2. A sheet's particle joins a tissue where it
# lies within it of the tissue's rest-mesh SURFACE (point to triangle; DissectWorld.cs SurfaceGrid, JoinOk).
SHEET_JOIN_BASE = 0.0015


def sheet_join_reach(fine_h):
    return SHEET_JOIN_BASE + 0.5 * fine_h


# builder constants (FullBodySurgerySceneBuilder.LapDataClean.cs)
WORLD_INTO = 0.002          # :46
FINE_H = 0.0005             # :48
SEAM_SHIFT = 0.0015         # :50
WORLD_REACH = 0.04          # (builder)


# ================================================================== reading Unity text assets

DOC_RE = re.compile(r"^--- !u!(\d+) &(\d+)", re.M)
FLOAT = r"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?"


def split_docs(text):
    ms = list(DOC_RE.finditer(text))
    docs = {}
    for i, m in enumerate(ms):
        end = ms[i + 1].start() if i + 1 < len(ms) else len(text)
        docs[int(m.group(2))] = (int(m.group(1)), text[m.end():end])
    return docs


def fileid(text, key):
    m = re.search(r"^\s*%s: \{fileID: (-?\d+)" % key, text, re.M)
    return int(m.group(1)) if m else 0


def vec_of(text, key, n=3):
    m = re.search(r"^\s*%s: \{(.*?)\}" % key, text, re.M)
    names = "xyzw"[:n]
    return [float(re.search(r"%s: (%s)" % (c, FLOAT), m.group(1)).group(1)) for c in names]


def yaml_fields(text):
    """The top-level fields of a MonoBehaviour document: key -> scalar string, or list of item strings."""
    out = {}
    key = None
    for ln in text.splitlines():
        m = re.match(r"^  ([A-Za-z_][A-Za-z0-9_]*):\s?(.*)$", ln)
        if m:
            key = m.group(1)
            v = m.group(2).strip()
            out[key] = [] if v in ("", "[]") else v
            continue
        m = re.match(r"^  - (.*)$", ln)
        if m and key is not None:
            if not isinstance(out[key], list):
                out[key] = []
            out[key].append(m.group(1).strip())
    return out


def int_list(v):
    """An int array field: Unity writes it as the little-endian int32 hex of its bytes (an empty one as nothing)."""
    if isinstance(v, list):
        return [int(x) for x in v]
    v = v.strip()
    return np.frombuffer(bytes.fromhex(v), "<i4").tolist() if v else []


def vec_list(items):
    if not items:
        return np.zeros((0, 3))
    rx = re.compile(r"x: (%s), y: (%s), z: (%s)" % (FLOAT, FLOAT, FLOAT))
    return np.array([[float(g) for g in rx.search(s).groups()] for s in items], float)


def quat_matrix(q):
    x, y, z, w = q
    return np.array([[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
                     [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
                     [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]])


def load_mesh(path, cache={}):
    """(V float32 (n, 3), tris int64 (m, 3)) of a Unity text-serialised Mesh asset (triangle submeshes only, as the world reads it)."""
    if path in cache:
        return cache[path]
    with open(path, encoding="utf-8") as fh:
        t = fh.read()
    n = int(re.search(r"m_VertexCount: (\d+)", t).group(1))
    vd = bytes.fromhex(re.search(r"_typelessdata: ([0-9a-f]*)", t).group(1))
    chans = re.findall(r"- stream: (\d+)\n\s+offset: (\d+)\n\s+format: (\d+)\n\s+dimension: (\d+)", t)
    if not chans or chans[0][:4] != ("0", "0", "0", "3") or any(c[0] != "0" and c[3] != "0" for c in chans):
        raise ValueError("%s: vertex layout not position-first in one stream" % path)
    stride = len(vd) // n
    V = np.frombuffer(vd, "<f4").reshape(n, stride // 4)[:, :3].copy()
    ib = bytes.fromhex(re.search(r"m_IndexBuffer: ([0-9a-f]*)", t).group(1))
    fmt = int(re.search(r"m_IndexFormat: (\d)", t).group(1))
    idx = np.frombuffer(ib, "<u2" if fmt == 0 else "<u4").astype(np.int64)
    isz = 2 if fmt == 0 else 4
    head = t[t.index("m_SubMeshes:"):t.index("m_Shapes:")]
    subs = re.findall(r"firstByte: (\d+)\n\s+indexCount: (\d+)\n\s+topology: (\d+)\n\s+baseVertex: (\d+)", head)
    tris = []
    for fb, ic, tp, bv in subs:
        if int(tp) != 0:
            continue
        a = int(fb) // isz
        tris.append(idx[a:a + int(ic)].reshape(-1, 3) + int(bv))
    T = np.concatenate(tris) if tris else np.zeros((0, 3), np.int64)
    cache[path] = (V, T)
    return V, T


def guid_paths(project, wanted):
    """guid -> mesh asset path for the wanted guids (scans the .asset.meta files under Assets)."""
    out = {}
    rx = re.compile(r"^guid: ([0-9a-f]{32})", re.M)
    for dp, _, fns in os.walk(os.path.join(project, "Assets")):
        for fn in fns:
            if not fn.endswith(".asset.meta"):
                continue
            p = os.path.join(dp, fn)
            with open(p, encoding="utf-8", errors="ignore") as fh:
                m = rx.search(fh.read(300))
            if m and m.group(1) in wanted:
                out[m.group(1)] = p[:-5]
    return out


def load_unity_scene(path, project, raw=False):
    """The scene's data tissues (WorldTissue + mesh in world space) and static organs (OrganGive.Organs) as plain dicts."""
    with open(path, encoding="utf-8") as fh:
        docs = split_docs(fh.read())
    gos, trs, mfs, tis, gives = {}, {}, {}, [], []
    for i, (cl, tx) in docs.items():
        if cl == 1:
            gos[i] = dict(name=re.search(r"^  m_Name: (.*)$", tx, re.M).group(1).strip(),
                          active=re.search(r"m_IsActive: (\d)", tx).group(1) == "1")
        elif cl == 4:
            trs[i] = dict(go=fileid(tx, "m_GameObject"), father=fileid(tx, "m_Father"), pos=vec_of(tx, "m_LocalPosition"),
                          rot=vec_of(tx, "m_LocalRotation", 4), scale=vec_of(tx, "m_LocalScale"))
        elif cl == 33:
            m = re.search(r"m_Mesh: \{fileID: (-?\d+)(?:, guid: ([0-9a-f]+))?", tx)
            mfs[i] = dict(go=fileid(tx, "m_GameObject"), guid=m.group(2) if m else None)
        elif cl == 114:
            if SCRIPT_TISSUE in tx[:600]:
                tis.append(dict(go=fileid(tx, "m_GameObject"), f=yaml_fields(tx), enabled=re.search(r"m_Enabled: (\d)", tx).group(1) == "1"))
            elif SCRIPT_GIVE in tx[:600]:
                gives.append(yaml_fields(tx))
    go_tr = {t["go"]: i for i, t in trs.items()}
    go_mf = {m["go"]: i for i, m in mfs.items()}
    mat_cache = {}

    def world(tid):
        if tid in mat_cache:
            return mat_cache[tid]
        t = trs[tid]
        m = np.eye(4)
        m[:3, :3] = quat_matrix(t["rot"]) * np.array(t["scale"])[None, :]
        m[:3, 3] = t["pos"]
        if t["father"] in trs:
            m = world(t["father"]) @ m
        mat_cache[tid] = m
        return m

    def active(goid):
        tid = go_tr.get(goid)
        while True:
            if not gos[goid]["active"]:
                return False
            f = trs[tid]["father"] if tid else 0
            if f not in trs:
                return True
            tid = f
            goid = trs[tid]["go"]

    def mesh_of(mfid):
        g = mfs[mfid]["guid"]
        return g

    # the guids we need
    need = set()
    for t in tis:
        if t["go"] in go_mf:
            need.add(mfs[go_mf[t["go"]]]["guid"])
    ng = gives[0] if gives else {}
    give_ids = [int(re.search(r"fileID: (-?\d+)", s).group(1)) for s in ng.get("Organs", [])]
    for i in give_ids:
        if i in mfs:
            need.add(mfs[i]["guid"])
    lining_id = 0
    if isinstance(ng.get("Lining"), str):
        mm = re.search(r"fileID: (-?\d+)", ng["Lining"])
        lining_id = int(mm.group(1)) if mm else 0
    if lining_id in mfs:
        need.add(mfs[lining_id]["guid"])
    paths = guid_paths(project, need)

    def verts(mfid):
        g = mfs[mfid]["guid"]
        V, T = load_mesh(paths[g])
        if raw:         # validation only: the assets' own frame (an offline experiment that ignored the scene's transforms)
            return V, T
        M = world(go_tr[mfs[mfid]["go"]])
        W = (V.astype(np.float64) @ M[:3, :3].T + M[:3, 3]).astype(np.float32)
        if np.linalg.det(M[:3, :3]) < 0:
            T = T[:, ::-1]
        return W, T

    tissues = []
    for t in tis:
        f = t["f"]
        if t["go"] not in go_mf or not t["enabled"] or not active(t["go"]):
            continue
        V, T = verts(go_mf[t["go"]])
        num = lambda k, d=0.0: float(f[k]) if k in f and not isinstance(f[k], list) else d
        tissues.append(dict(
            name=gos[t["go"]]["name"], tissue=f.get("TissueName", ""), main=num("Main") > 0, fine=num("Fine") > 0,
            kind=f.get("Kind", "") if not isinstance(f.get("Kind", ""), list) else "",
            bed=list(f.get("Bed", [])), bed_set=num("BedSet") > 0, glue_reach=num("GlueReach"),
            joined_to=list(f.get("JoinedTo", [])), pinned=vec_list(f.get("Pinned", [])), pin_radius=num("PinRadius", 0.003),
            line=vec_list(f.get("Line", [])), touches=list(f.get("Touches", [])),
            seam_names=list(f.get("SeamNames", [])), seam_flat=vec_list(f.get("SeamFlat", [])),
            seam_counts=int_list(f.get("SeamCounts", [])), line_counts=int_list(f.get("LineCounts", [])),
            lines_flat=vec_list(f.get("LinesFlat", [])), seam_kinds=list(f.get("SeamKinds", [])), narrow=num("Narrow") > 0, line_kinds=list(f.get("LineKinds", [])),
            V=V, T=T))
    statics = []
    for i in give_ids:
        if i not in mfs or mfs[i]["go"] not in go_tr:
            continue
        nm = gos[mfs[i]["go"]]["name"]
        statics.append(dict(name=nm, mf=i))
    for s in statics:
        s["loader"] = (lambda mfid: (lambda: verts(mfid)))(s.pop("mf"))
    lining = None
    if lining_id in mfs and mfs[lining_id]["go"] in go_tr:
        lining = dict(name=gos[mfs[lining_id]["go"]]["name"], loader=(lambda mfid: (lambda: verts(mfid)))(lining_id))
    return dict(tissues=tissues, statics=statics, lining=lining)


# ================================================================== flags (the world's command line)

def parse_flags(tokens):
    """[(flag, value or None)] from a token list (a value is a token that does not start with '-')."""
    out = []
    i = 0
    while i < len(tokens):
        t = tokens[i]
        if t.startswith("-"):
            if i + 1 < len(tokens) and not tokens[i + 1].startswith("-"):
                out.append((t, tokens[i + 1]))
                i += 2
                continue
            out.append((t, None))
        i += 1
    return out


def merge_flags(*lists):
    d = {}
    for l in lists:
        for f, v in l:
            d[f] = v
    return d


def read_args(project, scene_name, case_key, patient):
    """args_world.txt (data cases: without -vessels and -bodies), the case's World flags, then the scene's derived .world.args on top
    (regress_run.data_case, Tools/Regress/regress_run.py)."""
    with open(ARGS_WORLD, encoding="utf-8") as fh:
        base = parse_flags(fh.read().strip().split())
    base = [(f, v) for f, v in base if f not in ("-surgeo-dissect-world-vessels", "-surgeo-dissect-world-bodies")]
    case_flags = []
    cj = load_case(case_key)
    if cj:
        case_flags = parse_flags([t for t in ((cj.get("WorldCt") if patient else None) or cj.get("World") or "").split(" ") if t])
    derived = []
    dp = os.path.join(project, "Assets", "Surgeo", "Scenes", "WorldArgs~", scene_name + ".world.args")
    src = "args_world.txt"
    if os.path.exists(dp):
        with open(dp, encoding="utf-8") as fh:
            derived = parse_flags([t for ln in fh.read().splitlines() if not ln.lstrip().startswith("#") for t in ln.split()])
        src = "args_world.txt + " + os.path.basename(dp)
    return merge_flags(base, case_flags, derived), src


def load_case(key):
    if not key:
        return None
    p = os.path.join(CASES, key, "case.json")
    if not os.path.exists(p):
        return None
    with open(p, encoding="utf-8") as fh:
        return json.load(fh)


class Args:
    def __init__(self, d):
        self.d = d

    def has(self, f):
        return f in self.d

    def raw(self, f):
        v = self.d.get(f)
        return v if v else ""

    def num(self, f, fb):
        try:
            v = float(self.raw(f))
            return v if v > 0 else fb
        except ValueError:
            return fb


# ================================================================== static organs: class, bed matching (DissectWorld.cs OrganParts..BedMatches)

def bare(name):
    """DissectWorld.Bare: the part's name without its FJ id."""
    if len(name) > 3 and name[0] == "F" and name[1] == "J" and name[2].isdigit():
        sp = name.find(" ")
        if sp > 0:
            return name[sp + 1:].strip()
    return name.strip()


def organ_parts(args):
    s = args.raw("-surgeo-dissect-world-organs")
    s = "Hepatovenous segment;Caudate lobe of liver" if not s else s.replace("_", " ")
    return [] if s.strip().lower() == "none" else s.split(";")


def more_parts(args):
    s = args.raw("-surgeo-dissect-world-more")
    if not s:
        s = "Stomach+Duodenum;Transverse colon+Ascending colon"
    s = s.replace("_", " ")
    out = []
    if s.strip().lower() != "none":
        for e in s.split(";"):
            names = [n.replace("_", " ").strip() for n in e.split("+")]
            names = [n for n in names if n]
            if names:
                out.append(names)
    return out


THIN_VESSELS = ["Common hepatic duct", "Right hepatic duct", "Left hepatic duct", "Hepatic artery proper", "Common hepatic artery",
                "Trunk of right hepatic artery", "Trunk of left hepatic artery", "Trunk of gastroduodenal artery"]
WIDE_VESSELS = ["Hepatic portal vein", "Pre-hepatic portal vein", "Trunk of right portal vein", "Trunk of left portal vein"]


def class_of(name, args):
    """DissectWorld.ClassOf: 1 the liver (data tissues are class 1 too), 2 and up the others, 0 not in the world."""
    vessels = args.has("-surgeo-dissect-world-vessels")
    if any(p.strip() and p.strip().lower() in name.lower() for p in organ_parts(args)):
        return 1
    b = bare(name)
    if vessels and any(b.lower() == v.lower() for v in WIDE_VESSELS + THIN_VESSELS):
        return 1
    more = more_parts(args)
    for c, parts in enumerate(more[:60]):
        for part in parts:
            if part.endswith("*"):
                if part.rstrip("*").strip().lower() in b.lower():
                    return c + 2
            elif b.lower() == part.lower():
                return c + 2
    return 0


def bed_name(n):
    return (n or "").replace("_", " ").strip().rstrip("*").strip()


def ct_key(n):
    i = n.lower().find("(ct")
    return (n[:i] if i > 0 else n).strip()


def bed_matches(organ_name, entry):
    """DissectWorld.BedMatches: an FJ id equals the organ's leading token; a name equals the organ's name (a CT part's up to "(CT")."""
    on, en = (organ_name or "").strip(), (entry or "").strip()
    if not en:
        return False
    sp = on.find(" ")
    lead, rest = (on[:sp], on[sp + 1:]) if sp > 0 else (on, on)
    if (" " not in en and "_" not in en) or en.lower().startswith("ct_"):
        if lead.lower() == en.lower():
            return True
    rk, ek = ct_key(bed_name(rest)), ct_key(bed_name(en))
    return len(ek) > 0 and rk.lower() == ek.lower()


def catalog_looks(project):
    p = os.path.join(project, "Assets", "Surgeo", "Generated", "BodyParts3D", "BodyPartCatalog.tsv")
    if not os.path.exists(p):
        p = os.path.join(ROOT, "Assets", "Surgeo", "Generated", "BodyParts3D", "BodyPartCatalog.tsv")
    out = {}
    if os.path.exists(p):
        with open(p, encoding="utf-8") as fh:
            hdr = fh.readline().rstrip("\n").split("\t")
            ii, li = hdr.index("id"), hdr.index("look")
            for ln in fh:
                c = ln.rstrip("\n").split("\t")
                out[c[ii]] = c[li]
    return out


def derive_tissue_fields(tissues, statics, case, project, notes):
    """What the builder writes (LapDataClean.cs, the per-tissue bed loop) for a scene that predates it: Kind, Bed, BedSet, JoinedTo, GlueReach."""
    specs = {s["Name"]: s for s in (case or {}).get("Structures", [])}
    names = {t["tissue"] for t in tissues}
    looks = catalog_looks(project)
    sv_bounds = None
    allv = np.vstack([t["V"] for t in tissues]).astype(np.float64)
    lo, hi = allv.min(0), allv.max(0)

    def liver_near(sname, bounds):
        mn, mx = bounds
        gap = np.maximum(0, np.maximum(mn - hi, lo - mx))
        return float(np.linalg.norm(gap)) <= WORLD_REACH

    liver_statics = []
    for s in statics:
        fid = s["name"].split(" ")[0]
        if looks.get(fid) == "Liver" or "Hepatovenous segment" in s["name"] or "Caudate lobe" in s["name"]:
            V = s["loader"]()[0].astype(np.float64)
            if liver_near(s["name"], (V.min(0), V.max(0))):
                liver_statics.append(s["name"])

    def find_bed(entry):
        res = [s["name"] for s in statics if s["name"].split(" ")[0].lower() == entry.lower() or bare(s["name"]).lower() == entry.lower()]
        is_id = len(entry) > 2 and entry[:2].upper() == "FJ" and entry[2].isdigit()
        if not res and not is_id:
            res = [s["name"] for s in statics if entry.lower() in bare(s["name"]).lower()]
        return res

    for t in tissues:
        sp = specs.get(t["tissue"])
        if sp is None:
            continue
        builder = sp.get("Builder", "")
        if not t["kind"]:
            t["kind"] = builder
        t["derived"] = True
        explicit = [e for e in (sp.get("Bed") or []) if e and e.strip()]
        named = list(explicit)
        if builder == "tube":
            if sp.get("EndAt") and sp["EndAt"] not in names:
                named.append(sp["EndAt"])
        elif builder == "sheet":
            named.extend(sp.get("Parts") or [])
            if sp.get("Of") and sp["Of"] not in names:
                named.append(sp["Of"])
        tbed = []
        for nm in named:
            hit = find_bed(nm)
            if not hit and nm in explicit:
                notes.append("Bed '%s' of '%s' resolves to no static organ of the scene" % (nm, t["tissue"]))
            for q in hit:
                if q not in tbed:
                    tbed.append(q)
        if any(looks.get(q.split(" ")[0]) == "Liver" or "Hepatovenous" in q or "Caudate" in q for q in tbed):
            for q in liver_statics:
                if q not in tbed:
                    tbed.append(q)
        if t.get("main") and (case or {}).get("Bed"):
            # the main organ's explicit Bed: the case's own list (resolved, exactly as listed), as the builder should write it
            cb = []
            for nm in case["Bed"]:
                for q in find_bed(nm):
                    if q not in cb:
                        cb.append(q)
            # no liver rule here: the world takes the list as given (a segment within reach that the case does not name is not its bed)
            for q in cb:
                if q not in tbed:
                    tbed.append(q)
        t["bed"] = [q.split(" ")[0] for q in tbed]
        t["bed_set"] = True
        jt = []
        if builder == "tube" and sp.get("EndAt") and sp["EndAt"] in names:
            jt.append(sp["EndAt"])
        if builder == "sheet":
            if sp.get("Of") and sp["Of"] in names:
                jt.append(sp["Of"])
            for sn in t["seam_names"]:
                other = sn[5:] if sn.startswith("seam_") else sn
                if other in names and other not in jt:
                    jt.append(other)
        t["joined_to"] = jt
        t["glue_reach"] = (WORLD_INTO + 0.001) if (builder == "tube" and str(sp.get("Root", "")).lower() == "free"
                                                   and not explicit and t["bed"]) else 0.0
        t["end_at_static"] = builder == "tube" and bool(sp.get("EndAt")) and sp["EndAt"] not in names
    return specs


# ================================================================== lattice geometry (DissectWorld.cs MarkNear, Voxelize)

def to_cells(V, origin, h):
    """(V - origin) / h in float32, as the world computes it, widened."""
    return ((V.astype(np.float32) - np.float32(origin)) / np.float32(h)).astype(np.float64)


def voxelize(s, T, dims):
    """DissectWorld.Voxelize: inside votes from a closed surface, along each axis the cells between an odd and the next even
    crossing of the grid line a hair off the lattice. Returns (votes int16 over the mesh's box, box low corner); same arithmetic
    as the C#, the crossings sorted per line and paired."""
    s = np.asarray(s, np.float64)
    dims = np.asarray(dims)
    lo = np.maximum(0, np.floor(s.min(0)).astype(int) - 2)
    hi = np.minimum(dims - 1, np.ceil(s.max(0)).astype(int) + 2)
    size = hi - lo + 1
    votes = np.zeros(tuple(size), np.int16)
    P0, P1, P2 = s[T[:, 0]], s[T[:, 1]], s[T[:, 2]]
    for axis in range(3):
        b, c = (axis + 1) % 3, (axis + 2) % 3
        nb, nc, na = dims[b], dims[c], dims[axis]
        ab0, ac0, bb0, bc0, cb0, cc0 = P0[:, b], P0[:, c], P1[:, b], P1[:, c], P2[:, b], P2[:, c]
        det = (bb0 - ab0) * (cc0 - ac0) - (cb0 - ab0) * (bc0 - ac0)
        ok = np.abs(det) >= 1e-12
        ib0 = np.maximum(0, np.ceil(np.minimum(ab0, np.minimum(bb0, cb0)) - 1)).astype(np.int64)
        ib1 = np.minimum(nb - 1, np.floor(np.maximum(ab0, np.maximum(bb0, cb0)))).astype(np.int64)
        ic0 = np.maximum(0, np.ceil(np.minimum(ac0, np.minimum(bc0, cc0)) - 1)).astype(np.int64)
        ic1 = np.minimum(nc - 1, np.floor(np.maximum(ac0, np.maximum(bc0, cc0)))).astype(np.int64)
        wb = np.maximum(0, ib1 - ib0 + 1)
        cnt = wb * np.maximum(0, ic1 - ic0 + 1)
        cnt[~ok] = 0
        keys, tas = [], []
        order = np.flatnonzero(cnt)
        start = 0
        while start < len(order):
            csum = np.cumsum(cnt[order[start:]])
            stop = start + max(1, int(np.searchsorted(csum, 3_000_000, side="right")))
            ti = order[start:stop]
            start = stop
            cn = cnt[ti]
            rep = np.repeat(ti, cn)
            off = np.arange(len(rep)) - np.repeat(np.cumsum(cn) - cn, cn)
            w = wb[rep]
            ib = ib0[rep] + off % w
            ic = ic0[rep] + off // w
            pb, pc = ib + 0.00037, ic + 0.00061
            d = det[rep]
            u = ((pb - ab0[rep]) * (cc0[rep] - ac0[rep]) - (cb0[rep] - ab0[rep]) * (pc - ac0[rep])) / d
            ww = ((bb0[rep] - ab0[rep]) * (pc - ac0[rep]) - (pb - ab0[rep]) * (bc0[rep] - ac0[rep])) / d
            hit = (u >= 0) & (ww >= 0) & (u + ww <= 1)
            r_ = rep[hit]
            ta = P0[r_, axis] + u[hit] * (P1[r_, axis] - P0[r_, axis]) + ww[hit] * (P2[r_, axis] - P0[r_, axis])
            keys.append((ib[hit] - lo[b]) + size[b] * (ic[hit] - lo[c]))
            tas.append(ta)
        if not keys:
            continue
        K = np.concatenate(keys)
        TA = np.concatenate(tas)
        o = np.lexsort((TA, K))
        K, TA = K[o], TA[o]
        first = np.r_[True, K[1:] != K[:-1]]
        gstart = np.flatnonzero(first)
        gid = np.cumsum(first) - 1
        rank = np.arange(len(K)) - gstart[gid]
        gcnt = np.diff(np.r_[gstart, len(K)])
        sel = np.flatnonzero((rank % 2 == 0) & (rank + 1 < gcnt[gid]))
        a0 = np.maximum(0, np.ceil(TA[sel])).astype(np.int64)
        a1 = np.minimum(na - 1, np.floor(TA[sel + 1])).astype(np.int64)
        good = a1 >= a0
        sel, a0, a1 = sel[good], a0[good] - lo[axis], a1[good] - lo[axis]
        kb = K[sel] % size[b]
        kc = K[sel] // size[b]
        shp = (size[b], size[c], size[axis] + 1)
        flat0 = (kb * size[c] + kc) * shp[2] + a0
        flat1 = (kb * size[c] + kc) * shp[2] + a1 + 1
        D = (np.bincount(flat0, minlength=int(np.prod(shp))) - np.bincount(flat1, minlength=int(np.prod(shp)))).reshape(shp)
        run = np.cumsum(D, axis=2)[:, :, :size[axis]]
        pos = {b: 0, c: 1, axis: 2}
        votes += np.transpose(run, (pos[0], pos[1], pos[2])).astype(np.int16)
    return votes, lo


def closest_on_tri(p, a, b, c):
    """DissectWorld.ClosestOnTriangle, vectorised: the closest point of triangle abc to each row of p."""
    with np.errstate(all="ignore"):
        ab, ac, ap = b - a, c - a, p - a
        d1, d2 = (ab * ap).sum(1), (ac * ap).sum(1)
        res = np.empty_like(p)
        done = np.zeros(len(p), bool)

        def put(mask, val):
            m = mask & ~done
            res[m] = val[m]
            done[m] = True

        put((d1 <= 0) & (d2 <= 0), a)
        bp = p - b
        d3, d4 = (ab * bp).sum(1), (ac * bp).sum(1)
        put((d3 >= 0) & (d4 <= d3), b)
        vc = d1 * d4 - d3 * d2
        put((vc <= 0) & (d1 >= 0) & (d3 <= 0), a + ab * (d1 / (d1 - d3))[:, None])
        cp = p - c
        d5, d6 = (ab * cp).sum(1), (ac * cp).sum(1)
        put((d6 >= 0) & (d5 <= d6), c)
        vb = d5 * d2 - d1 * d6
        put((vb <= 0) & (d2 >= 0) & (d6 <= 0), a + ac * (d2 / (d2 - d6))[:, None])
        va = d3 * d6 - d5 * d4
        put((va <= 0) & ((d4 - d3) >= 0) & ((d5 - d6) >= 0), b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)))[:, None])
        den = va + vb + vc
        tiny = np.abs(den) < 1e-20
        put(tiny, a)
        put(np.ones(len(p), bool), a + ab * (vb / den)[:, None] + ac * (vc / den)[:, None])
    return res


def near_cells(s, T, reach, dims, owner):
    """The cells (N, 3) free in owner within reach (in cells) of a triangle  (: only free cells are taken,
    and the result is a set, so the order of the triangles does not matter)."""
    s = np.asarray(s, np.float64)
    dims = np.asarray(dims)
    A, B, C = s[T[:, 0]], s[T[:, 1]], s[T[:, 2]]
    lo = np.minimum(A, np.minimum(B, C))
    hi = np.maximum(A, np.maximum(B, C))
    i0 = np.maximum(0, np.ceil(lo - reach)).astype(np.int64)
    i1 = np.minimum(dims - 1, np.floor(hi + reach)).astype(np.int64)
    ext = np.maximum(0, i1 - i0 + 1)
    cnt = ext[:, 0] * ext[:, 1] * ext[:, 2]
    found = []
    order = np.flatnonzero(cnt)
    start = 0
    while start < len(order):
        csum = np.cumsum(cnt[order[start:]])
        stop = start + max(1, int(np.searchsorted(csum, 1_500_000, side="right")))
        ti = order[start:stop]
        start = stop
        cn = cnt[ti]
        rep = np.repeat(ti, cn)
        off = np.arange(len(rep)) - np.repeat(np.cumsum(cn) - cn, cn)
        ex, ey = ext[rep, 0], ext[rep, 1]
        ci = i0[rep, 0] + off % ex
        cj = i0[rep, 1] + (off // ex) % ey
        ck = i0[rep, 2] + off // (ex * ey)
        free = owner[ci, cj, ck] == 0
        rep, ci, cj, ck = rep[free], ci[free], cj[free], ck[free]
        p = np.stack([ci, cj, ck], 1).astype(np.float64)
        q = closest_on_tri(p, A[rep], B[rep], C[rep])
        hit = ((q - p) ** 2).sum(1) <= reach * reach
        found.append(np.stack([ci[hit], cj[hit], ck[hit]], 1))
    return np.concatenate(found) if found else np.zeros((0, 3), np.int64)


def vertex_cells(s, dims):
    """The cell nearest each vertex (Mathf.RoundToInt rounds half to even, as np.rint does), clamped into the lattice."""
    return np.clip(np.rint(s).astype(np.int64), 0, np.asarray(dims) - 1)


def f32_ceil_dims(hi, origin, h, add):
    return [int(math.ceil(float((np.float32(hi[k]) - np.float32(origin[k])) / np.float32(h)))) + add for k in range(3)]


# ================================================================== the world's build

class Organ:
    pass


def build_world(scene, args, case, opts, notes):
    """Runs the world's build on the scene's tissues and returns everything the checks and the report read."""
    t0 = time.time()
    res = dict(timing={})
    h = args.num("-surgeo-dissect-world", 3.0) * 1e-3
    fdiv = int(args.num("-surgeo-dissect-world-fine", 0.0))
    fdiv = fdiv if fdiv >= 2 else 0
    hf = h / fdiv if fdiv else h
    vessels = args.has("-surgeo-dissect-world-vessels")
    if vessels:
        notes.append("-surgeo-dissect-world-vessels is on: thin static vessels on the fine lattice are modelled only in the fill and the lattice's box, not in the glue")
    # ---- the organs: data tissues (main first, then by name), then the claimed static organs
    data = sorted(scene["tissues"], key=lambda t: (0 if t["main"] else 1, t["name"]))
    organs = []
    for t in data:
        o = Organ()
        o.name, o.data, o.group, o.cls = t["name"], t, 1, 1
        o.V, o.T = t["V"], t["T"]
        o.fine = fdiv > 0 and t["fine"]
        o.kind = t["kind"]
        o.lining = False
        organs.append(o)
    B = len(organs)
    for s in scene["statics"]:
        cl = class_of(s["name"], args)
        if cl <= 0:
            continue
        o = Organ()
        o.name, o.data, o.group, o.cls = s["name"], None, 2, cl
        o.V, o.T = s["loader"]()
        if len(o.T) == 0:
            continue
        b = bare(o.name)
        o.fine = fdiv > 0 and vessels and any(b.lower() == v.lower() for v in THIN_VESSELS)
        o.kind = ""
        o.lining = False
        organs.append(o)
    if B == 0:
        raise SystemExit("no data tissue in the scene")
    if len(organs) <= B:
        raise SystemExit("no static organ matched (%s)" % ";".join(organ_parts(args)))
    # the wall's lining as coarse particles: a shell of cells on the lining, in a class of its own (top + 1)
    lining_on = args.has("-surgeo-dissect-world-lining") and scene.get("lining") is not None and not getattr(opts, "no_lining", False)
    lo_ = None
    if lining_on:
        lo_ = Organ()
        lo_.name, lo_.data, lo_.group, lo_.cls = scene["lining"]["name"], None, 3, max(o.cls for o in organs) + 1
        lo_.V, lo_.T = scene["lining"]["loader"]()
        lo_.fine, lo_.kind, lo_.lining = False, "", True
        organs.append(lo_)
    elif args.has("-surgeo-dissect-world-lining"):
        notes.append("the lining is on in the run's flags but the scene's OrganGive has no Lining mesh: not modelled")
    NO = len(organs)
    cls_of = np.zeros(NO + 1, np.int64)
    for i, o in enumerate(organs):
        cls_of[i + 1] = o.cls
    # ---- one lattice for all
    allv = np.vstack([o.V for o in organs if not o.lining])
    lo32, hi32 = allv.min(0), allv.max(0)
    origin = (lo32 - np.float32(2 * h)).astype(np.float32)
    if getattr(opts, "origin", None) is not None:       # validation only: the coarse lattice's origin of an offline experiment
        origin = np.asarray(opts.origin, np.float32)
    dims = f32_ceil_dims(hi32, origin, h, 3)
    cells = int(np.prod(dims, dtype=np.int64))
    if cells > 40_000_000:
        raise SystemExit("the lattice would have %d cells; raise the spacing" % cells)
    res["coarse"] = dict(spacing_mm=h * 1e3, dims=dims, origin=[float(x) for x in origin])
    owner = np.zeros(dims, np.int16)
    S = {}   # coarse cell coordinates per organ

    def cs(i):
        if i not in S:
            S[i] = to_cells(organs[i].V, origin, h)
        return S[i]

    # statics: first come
    for oi in range(B, NO):
        if organs[oi].fine or organs[oi].lining:
            continue
        votes, lo = voxelize(cs(oi), organs[oi].T, dims)
        sl = tuple(slice(lo[k], lo[k] + votes.shape[k]) for k in range(3))
        sub = owner[sl]
        m = (votes >= 2) & (sub == 0)
        sub[m] = oi + 1
    # a class of several parts is also filled as one; layered growth (the C# grows from a queue, the layers differ only
    # in which neighbouring part wins a cell between two parts of one class, i.e. the owner among class-mates)
    for cl in range(1, int(cls_of.max()) + 1):
        parts = [oi for oi in range(B, NO) if organs[oi].cls == cl and not organs[oi].fine and not organs[oi].lining]
        if len(parts) < 2:
            continue
        vs, ts, base = [], [], 0
        for oi in parts:
            vs.append(cs(oi))
            ts.append(organs[oi].T + base)
            base += len(organs[oi].V)
        votes, lo = voxelize(np.vstack(vs), np.vstack(ts), dims)
        sl = tuple(slice(lo[k], lo[k] + votes.shape[k]) for k in range(3))
        sub = owner[sl]
        cand = (votes >= 2) & (sub == 0)
        front = (sub > B) & (cls_of[sub] == cl)
        while front.any():
            newf = np.zeros_like(front)
            for ax in range(3):
                for sg in (1, -1):
                    src = [slice(None)] * 3
                    dst = [slice(None)] * 3
                    if sg == 1:
                        src[ax], dst[ax] = slice(0, -1), slice(1, None)
                    else:
                        src[ax], dst[ax] = slice(1, None), slice(0, -1)
                    src, dst = tuple(src), tuple(dst)
                    take = np.zeros_like(front)
                    take[dst] = front[src] & cand[dst]
                    if take.any():
                        o_src = np.zeros_like(sub)
                        o_src[dst] = sub[src]
                        sub[take] = o_src[take]
                        cand &= ~take
                        newf |= take
            front = newf
    # the main body, then every other solid data tissue, then each solid data tissue's own vertices' cells
    if not organs[0].fine:
        votes, lo = voxelize(cs(0), organs[0].T, dims)
        sl = tuple(slice(lo[k], lo[k] + votes.shape[k]) for k in range(3))
        owner[sl][votes >= 2] = 1
    for bi in range(1, B):
        if organs[bi].fine:
            continue
        votes, lo = voxelize(cs(bi), organs[bi].T, dims)
        sl = tuple(slice(lo[k], lo[k] + votes.shape[k]) for k in range(3))
        sub = owner[sl]
        m = (votes >= 2) & ((sub == 0) | (sub > B))
        sub[m] = bi + 1
    for bi in range(B):
        if organs[bi].fine:
            continue
        g = vertex_cells(cs(bi), dims)
        cur = owner[g[:, 0], g[:, 1], g[:, 2]]
        if bi == 0 and not getattr(opts, "vertex_free_only", False):       # validation: the offline experiments gave the main body's vertex cells only where free
            m = np.ones(len(g), bool)
        elif getattr(opts, "vertex_free_only", False):
            m = cur == 0
        else:
            m = (cur == 0) | (cur > B)
        owner[g[m, 0], g[m, 1], g[m, 2]] = bi + 1
    if lo_ is not None:
        li = NO - 1
        nc_ = near_cells(cs(li), lo_.T, 0.6, dims, owner)
        owner[nc_[:, 0], nc_[:, 1], nc_[:, 2]] = li + 1
        res["lining_cells"] = int(len(nc_))
        notes.append("the lining is modelled whenever the flag is on and the scene's OrganGive names a Lining mesh (the MeshBlend condition of the source is not checked)")
    res["timing"]["coarse_fill_s"] = round(time.time() - t0, 2)
    # ---- the fine lattice: tubes first, then sheets, then by organ index (the fill is first come)
    fowner = None
    fdims = None
    forigin = None
    fine_idx = [i for i, o in enumerate(organs) if o.fine]
    fill_order = []
    if fine_idx:
        fv = np.vstack([organs[i].V for i in fine_idx])
        flo, fhi = fv.min(0), fv.max(0)
        forigin = (flo - np.float32(3 * hf)).astype(np.float32)
        fdims = f32_ceil_dims(fhi, forigin, hf, 4)
        fcells = int(np.prod(fdims, dtype=np.int64))
        if fcells > 40_000_000:
            raise SystemExit("the fine lattice would have %d cells; lower -surgeo-dissect-world-fine" % fcells)
        fowner = np.zeros(fdims, np.int16)

        def rank(i):
            kd = organs[i].kind if organs[i].data is not None else ""
            return 0 if kd == "tube" else 1 if kd == "sheet" else 2

        fill_order = sorted(fine_idx, key=lambda i: (rank(i), i))
        fill_info = []
        for bi in fill_order:
            sf = to_cells(organs[bi].V, forigin, hf)
            before = int((fowner == bi + 1).sum())
            votes, lo = voxelize(sf, organs[bi].T, fdims)
            sl = tuple(slice(lo[k], lo[k] + votes.shape[k]) for k in range(3))
            sub = fowner[sl]
            inside = votes >= 2
            alone = int(inside.sum())
            taken = int((inside & (sub != 0)).sum())
            sub[inside & (sub == 0)] = bi + 1
            nc_ = near_cells(sf, organs[bi].T, 0.6, fdims, fowner)
            fowner[nc_[:, 0], nc_[:, 1], nc_[:, 2]] = bi + 1
            g = vertex_cells(sf, fdims)
            m = fowner[g[:, 0], g[:, 1], g[:, 2]] == 0
            fowner[g[m, 0], g[m, 1], g[m, 2]] = bi + 1
            fill_info.append((organs[bi].name, alone, taken, int((fowner == bi + 1).sum())))
        res["fill"] = [dict(tissue=n, rank=("tube", "sheet", "organ")[rank(i)], fill_cells=a, taken_before=tk, cells=c)
                       for (n, a, tk, c), i in zip(fill_info, fill_order)]
        res["fine"] = dict(spacing_mm=hf * 1e3, dims=fdims, origin=[float(x) for x in forigin])
    res["timing"]["fill_s"] = round(time.time() - t0, 2)
    W = World(organs, B, h, hf, origin, dims, owner, cls_of, forigin, fdims, fowner, args, opts, notes)
    W.analyse(res)
    res["timing"]["total_s"] = round(time.time() - t0, 2)
    res["organs"] = organs
    res["B"] = B
    res["world"] = W
    return res


class World:
    """The world's blocks over the two lattices, and the rules that act on them."""

    def __init__(self, organs, B, h, hf, origin, dims, owner, cls_of, forigin, fdims, fowner, args, opts, notes):
        self.organs, self.B, self.h, self.hf = organs, B, h, hf
        self.origin, self.dims, self.owner, self.cls_of = origin, dims, owner, cls_of
        self.forigin, self.fdims, self.fowner = forigin, fdims, fowner
        self.args, self.opts, self.notes = args, opts, notes
        self.NO = len(organs)

    # ------------------------------------------------------------ node helpers
    def cpos(self, ijk):
        return (self.origin.astype(np.float32) + np.asarray(ijk).astype(np.float32) * np.float32(self.h)).astype(np.float64)

    def fpos(self, ijk):
        return (self.forigin.astype(np.float32) + np.asarray(ijk).astype(np.float32) * np.float32(self.hf)).astype(np.float64)

    def analyse(self, res):
        B, organs = self.B, self.organs
        data = [o.data for o in organs[:B]]
        # ---------------- J2 setup
        j2on = all(d["bed_set"] for d in data)
        names = {d["tissue"]: i for i, d in enumerate(data)}
        joined = [set() for _ in range(B)]
        touch = [set() for _ in range(B)]
        explicit = False
        has_end = [False] * B
        tube_end = np.zeros((B, 3))
        tube_line = [None] * B
        line_arc = [None] * B
        end_reach = np.zeros(B)
        for i, d in enumerate(data):
            for jn in d["joined_to"]:
                if jn in names and names[jn] != i:
                    joined[i].add(names[jn])
                    explicit = True
            for tn in d["touches"]:
                if tn in names:
                    touch[i].add(names[tn])
            if d["kind"] == "tube" and len(d["line"]) >= 2:
                ln = d["line"]
                tube_line[i] = ln
                has_end[i] = True
                tube_end[i] = ln[-1]
                arc = np.r_[0.0, np.cumsum(np.linalg.norm(np.diff(ln, axis=0), axis=1))]
                line_arc[i] = arc / arc[-1] if arc[-1] > 1e-9 else arc
                end_reach[i] = (d["glue_reach"] if d["glue_reach"] > 0 else 0.003) + 0.5 * self.h
        self.j2on, self.explicit, self.joined, self.touch = j2on, explicit, joined, touch
        self.has_end, self.tube_end, self.end_reach = has_end, tube_end, end_reach
        self.tube_line, self.line_arc = tube_line, line_arc
        self.sheet_reach = sheet_join_reach(self.hf)
        self._surf = {}
        self._memo = {}
        self.data = data
        # all data particles' positions and organs (coarse and fine) for the end distances and the pieces
        cown = self.owner
        cidx = np.argwhere((cown > 0) & (cown <= B))
        self.cd_ijk = cidx
        self.cd_org = cown[cidx[:, 0], cidx[:, 1], cidx[:, 2]].astype(np.int64) - 1
        self.cd_pos = self.cpos(cidx)
        if self.fowner is not None:
            fidx = np.argwhere(self.fowner > 0)
            self.f_ijk = fidx
            self.f_org = self.fowner[fidx[:, 0], fidx[:, 1], fidx[:, 2]].astype(np.int64) - 1
            self.f_pos = self.fpos(fidx)
        else:
            self.f_ijk = np.zeros((0, 3), np.int64)
            self.f_org = np.zeros(0, np.int64)
            self.f_pos = np.zeros((0, 3))
        self.f_lin = (self.f_ijk[:, 0] + self.fdims[0] * (self.f_ijk[:, 1] + self.fdims[1] * self.f_ijk[:, 2])).astype(np.int64) if self.fowner is not None else np.zeros(0, np.int64)
        self.fid_of = None
        if self.fowner is not None:
            self.fnode = -np.ones(self.fdims, np.int64)
            self.fnode[self.f_ijk[:, 0], self.f_ijk[:, 1], self.f_ijk[:, 2]] = np.arange(len(self.f_ijk))
        # endD[d][ob]: the least squared distance of any data particle of ob to tube d's end
        fdata = self.f_org < B
        allpos = np.vstack([self.cd_pos, self.f_pos[fdata]])
        allorg = np.r_[self.cd_org, self.f_org[fdata]]
        self.end_d = np.full((B, B), np.inf)
        for d in range(B):
            if has_end[d]:
                d2 = ((allpos - tube_end[d]) ** 2).sum(1)
                np.minimum.at(self.end_d[d], allorg, d2)
        self.pair_kept, self.pair_drop, self.pair_share, self.kept_nodes = {}, {}, {}, []
        self.glue = {}          # (data organ, static organ) -> set of block keys
        self.glue_nodes = {}    # (data organ, static organ) -> fine node ids glued
        self.left_out = {}
        self.used = {}          # extra slots used per node id
        self.bridge_blocks = 0
        self.static_bridge_blocks = 0
        self.fine_split = 0
        self.mixed_blocks = self.mixed_nodes = 0
        self.rec_mixed, self.rec_bridges, self.rec_fine_groups = {}, [], {}
        self.fine_pair_split, self.fine_pair_regions = 0, {}
        self.slot_drops = dict(mixed=0, bridge_fixed=0, bridge_extra=0)
        self.bed_ok = [None] * self.NO
        self.coarse_bed = [None] * self.NO       # a coarse tissue's explicit Bed: glued to those parts only, whatever their class
        self.bed_reach = np.zeros(self.NO)
        self._bed_setup()
        self._fine_blocks(res)
        self._coarse_glue()
        if self.fowner is not None:
            self._mixed_blocks()
        self._report_pieces(res)
        self._report_glue_joins(res)
        self._pins(res)
        self._fused(res)

    # ------------------------------------------------------------ bed
    def _bed_setup(self):
        B = self.B
        for oi in range(B):
            d = self.data[oi]
            thin = d["kind"] in ("tube", "sheet")
            given = len(d["bed"]) > 0
            if not thin and not given:
                # a data organ that is not the main tissue and declares no Bed glues to nothing (it only collides)
                if d["bed_set"] and not d.get("main") and not self.organs[oi].fine and d["kind"] == "organ":
                    self.coarse_bed[oi] = np.zeros(self.NO, bool)
                continue
            if not d["bed_set"]:
                continue
            ok = np.zeros(self.NO, bool)
            if given:
                for si in range(B, self.NO):
                    if any(bed_matches(self.organs[si].name, e) for e in d["bed"]):
                        ok[si] = True
            if not self.organs[oi].fine:
                if given:
                    self.coarse_bed[oi] = ok
                continue
            self.bed_ok[oi] = ok
            self.bed_reach[oi] = max(0.0, d["glue_reach"])

    # ------------------------------------------------------------ J2 rules
    def organ_kind(self, x):
        return self.data[x]["kind"] == "organ"

    def declared(self, d, e):
        if not self.j2on or d == e:
            return True
        if self.explicit:
            return e in self.joined[d] or d in self.joined[e] or (self.organ_kind(d) and self.organ_kind(e))
        return self.decl_end(d, e) or self.decl_end(e, d) or e in self.touch[d] or d in self.touch[e] or (self.organ_kind(d) and self.organ_kind(e))

    def decl_end(self, d, e):
        return d != e and self.has_end[d] and self.end_d[d][e] <= self.end_reach[d] ** 2

    def join_ok_vec(self, pts, d, e, npos, norg):
        """JoinOk for each point (rows of pts) of tissue d against tissue e, with the block's particles (npos, norg)."""
        n = len(pts)
        if not self.j2on or d == e or d >= self.B or e >= self.B:
            return np.ones(n, bool)
        sr2 = self.sheet_reach ** 2
        near_e = None
        is_sheet = lambda x: self.data[x]["kind"] == "sheet"

        def near_nodes():
            nonlocal near_e
            if near_e is None:
                m = norg == e
                if not m.any():
                    near_e = np.zeros(n, bool)
                else:
                    dd = ((pts[:, None, :] - npos[m][None, :, :]) ** 2).sum(2)
                    near_e = (dd <= sr2).any(1)
            return near_e

        def near_end(x):
            return ((pts - self.tube_end[x]) ** 2).sum(1) <= self.end_reach[x] ** 2

        def sheet_test(sheet_is_d):
            """A sheet's join (JoinOk): d is the sheet: its particle against e's surface; e is the sheet: the sheet's particles of the
            block against d's surface."""
            if sheet_is_d:
                return self.near_surface(e, pts)
            m = norg == e
            hit = bool(m.any() and self.near_surface(d, npos[m]).any())
            return np.full(n, hit)

        ok = np.zeros(n, bool)
        if self.explicit:
            for x0, y0 in ((d, e), (e, d)):
                if y0 not in self.joined[x0]:
                    continue
                ok |= near_end(x0) if self.has_end[x0] else sheet_test(x0 == d)
        else:
            if self.decl_end(d, e):
                ok |= near_end(d)
            if self.decl_end(e, d):
                ok |= near_end(e)
            if e in self.touch[d] or d in self.touch[e]:
                if is_sheet(d) and not is_sheet(e):
                    ok |= sheet_test(True)
                elif is_sheet(e) and not is_sheet(d):
                    ok |= sheet_test(False)
                else:
                    ok |= near_nodes()
        if self.organ_kind(d) and self.organ_kind(e):
            ok[:] = True
        return ok

    def share_along(self, d, pt):
        ln = self.tube_line[d]
        k = int(np.argmin(((ln - pt) ** 2).sum(1)))
        return float(self.line_arc[d][k])

    def record_pair(self, d, e, blk, kept, node_id=None, node_pos=None):
        B = self.B
        if d >= B or e >= B or d == e:
            return
        key = (min(d, e), max(d, e))
        (self.pair_kept if kept else self.pair_drop).setdefault(key, set()).add(blk)
        if kept and node_pos is not None and self.tube_line[d] is not None:
            sh = self.share_along(d, node_pos)
            old = self.pair_share.get((d, e))
            self.pair_share[(d, e)] = (sh, sh) if old is None else (min(old[0], sh), max(old[1], sh))
        if kept and node_pos is not None:
            self.kept_nodes.append((d, e, node_pos))

    # ------------------------------------------------------------ the fine lattice's blocks
    def _fine_blocks(self, res):
        self.fine_bid = None
        if self.fowner is None:
            return
        ijk = self.f_ijk
        nf = len(ijk)
        q = np.arange(8)
        bx = (ijk[:, 0:1] & ~1) - 2 * (q[None, :] & 1)
        by = (ijk[:, 1:2] & ~1) - 2 * ((q[None, :] >> 1) & 1)
        bz = (ijk[:, 2:3] & ~1) - 2 * ((q[None, :] >> 2) & 1)
        key = ((bx + 4) << 42) | ((by + 4) << 21) | (bz + 4)
        uk, inv = np.unique(key.ravel(), return_inverse=True)
        self.fine_bid = inv.reshape(nf, 8)
        self.fine_blocks_n = len(uk)
        self.fine_bkey = uk
        B = self.B
        if not self.j2on:
            res["j2"] = "off (the scene predates BedSet; data tissues join wherever they touch)"
        # blocks that hold two data tissues
        order = np.argsort(inv, kind="stable")
        node_of = np.repeat(np.arange(nf), 8)[order]
        bsorted = inv[order]
        org = self.f_org[node_of]
        isd = org < B
        first = np.r_[True, bsorted[1:] != bsorted[:-1]]
        gstart = np.flatnonzero(first)
        big = 1 << 30
        omin = np.minimum.reduceat(np.where(isd, org, big), gstart)
        omax = np.maximum.reduceat(np.where(isd, org, -1), gstart)
        multi = np.flatnonzero((omin != omax) & (omax >= 0) & (omin < big))
        gend = np.r_[gstart[1:], len(bsorted)]
        # the blocks' cell origins decode from the key
        for g in multi:
            nodes = node_of[gstart[g]:gend[g]]
            bkey = int(uk[bsorted[gstart[g]]])
            bxy = ((bkey >> 42) - 4, ((bkey >> 21) & ((1 << 21) - 1)) - 4, (bkey & ((1 << 21) - 1)) - 4)
            # q order inside the block: x fastest
            rel = ijk[nodes] - np.array(bxy)
            qo = np.argsort(rel[:, 0] + 4 * rel[:, 1] + 16 * rel[:, 2], kind="stable")
            nodes = nodes[qo]
            self._fine_block_joins(int(g), nodes, int(bsorted[gstart[g]]))

    def _fine_block_joins(self, blk, nodes, bid=None):
        B = self.B
        norg = self.f_org[nodes]
        npos = self.f_pos[nodes]
        forgs = []
        for o in norg:
            if o < B and o not in forgs:
                forgs.append(int(o))
        if len(forgs) < 2:
            return
        label = list(range(len(forgs)))
        okm = set()
        for i in range(len(forgs)):
            for j in range(i + 1, len(forgs)):
                d, e = forgs[i], forgs[j]
                okp = False
                if self.declared(d, e):
                    for ob, oth in ((d, e), (e, d)):
                        m = norg == ob
                        if not m.any():
                            continue
                        ok = self.join_ok_vec(npos[m], ob, oth, npos, norg)
                        for p in npos[m][ok]:
                            okp = True
                            self.record_pair(ob, oth, ("f", blk), True, node_pos=p)
                if okp:
                    okm.add((i, j))
                    fr, to = label[j], label[i]
                    label = [to if x == fr else x for x in label]
                else:
                    self.record_pair(d, e, ("f", blk), False)
        seen_l = []
        for l in label:
            if l not in seen_l:
                seen_l.append(l)
        # one region per group of joined tissues whose join graph is complete; where it is not (A-S, B-S joined, A-B not) one per joined
        # pair (not transitive); a tissue of several pairs is in each (DissectWorld.cs, the fine-block split)
        specs, by_pair = [], False
        for lab in seen_l:
            mem = [i for i, l in enumerate(label) if l == lab]
            edges = sum(1 for i in mem for j in mem if i < j and (i, j) in okm)
            if len(mem) <= 2 or edges == len(mem) * (len(mem) - 1) // 2:
                specs.append(mem)
            else:
                by_pair = True
                for i in mem:
                    for j in mem:
                        if i < j and (i, j) in okm:
                            specs.append([i, j])
                            k = (min(forgs[i], forgs[j]), max(forgs[i], forgs[j]))
                            self.fine_pair_regions[k] = self.fine_pair_regions.get(k, 0) + 1
        if len(specs) >= 2:
            self.fine_split += 1
            if by_pair:
                self.fine_pair_split += 1
            groups = [[] for _ in specs]
            for nd, o, pt in zip(nodes, norg, npos):
                if int(o) not in forgs:
                    continue
                ti = forgs.index(int(o))
                best, bg = None, 0
                for gi, sp in enumerate(specs):
                    if ti not in sp:
                        continue
                    dd = 0.0
                    if by_pair and len(sp) == 2:
                        other = forgs[sp[0] if sp[1] == ti else sp[1]]
                        m = norg == other
                        dd = float(((npos[m] - pt) ** 2).sum(1).min()) if m.any() else 0.0
                    if best is None or dd < best:
                        best, bg = dd, gi
                groups[bg].append(int(nd))       # one region per particle: its base slot, no spare slot taken
            self.rec_fine_groups[bid] = groups

    # ------------------------------------------------------------ coarse glue: blocks that hold a data tissue and a static organ
    def _cube(self, bs):
        """(owner values (nb, 64), cell coords) of the coarse blocks with origins bs (nb, 3), q order (x fastest)."""
        qx = np.arange(64) & 3
        qy = (np.arange(64) >> 2) & 3
        qz = np.arange(64) >> 4
        I = bs[:, 0:1] + qx[None, :]
        J = bs[:, 1:2] + qy[None, :]
        K = bs[:, 2:3] + qz[None, :]
        nx, ny, nz = self.dims
        valid = (I >= 0) & (J >= 0) & (K >= 0) & (I < nx) & (J < ny) & (K < nz)
        own = np.zeros(I.shape, np.int64)
        own[valid] = self.owner[I[valid], J[valid], K[valid]]
        return own, I, J, K

    def _blocks_of(self, ijk):
        q = np.arange(8)
        bx = (ijk[:, 0:1] & ~1) - 2 * (q[None, :] & 1)
        by = (ijk[:, 1:2] & ~1) - 2 * ((q[None, :] >> 1) & 1)
        bz = (ijk[:, 2:3] & ~1) - 2 * ((q[None, :] >> 2) & 1)
        key = np.unique((((bx + 4) << 42) | ((by + 4) << 21) | (bz + 4)).ravel())
        return np.stack([(key >> 42) - 4, ((key >> 21) & ((1 << 21) - 1)) - 4, (key & ((1 << 21) - 1)) - 4], 1)

    def _coarse_glue(self):
        B = self.B
        cd = self.cd_ijk[self.cd_org >= 0]
        if len(cd) == 0:
            return
        bs = self._blocks_of(cd)
        for s in range(0, len(bs), 200000):
            chunk = bs[s:s + 200000]
            own, I, J, K = self._cube(chunk)
            cl = self.cls_of[own]
            c1 = (own > 0) & (cl == 1)
            has_d = ((own > 0) & (own <= B) & c1).any(1)
            has_s = ((own > B) & c1).any(1)
            for r in np.flatnonzero(has_d & has_s):
                row = own[r][c1[r]]
                dorg = sorted(set(int(x) - 1 for x in row if x <= B))
                sorg = sorted(set(int(x) - 1 for x in row if x > B))
                key = tuple(int(x) for x in chunk[r])
                for d in dorg:
                    cb = self.coarse_bed[d]
                    for so in sorg:
                        if cb is not None and not cb[so]:
                            continue        # a coarse tissue with an explicit Bed shares no block with a part it does not list
                        self.glue.setdefault((d, so), set()).add(key)

    # ------------------------------------------------------------ mixed blocks
    def _mixed_blocks(self):
        B, h, hf = self.B, self.h, self.hf
        organs = self.organs
        f_ijk, f_pos, f_org = self.f_ijk, self.f_pos, self.f_org
        # candidate blocks: those whose cube (origin + b h - 0.25 h, 3.5 h wide) can hold a fine particle
        g = (f_pos - self.origin.astype(np.float64)) / h
        cand = set()
        base = 2 * np.ceil((g - 3.75) / 2).astype(np.int64)
        for dx in (0, 2, 4):
            for dy in (0, 2, 4):
                for dz in (0, 2, 4):
                    b = base + np.array([dx, dy, dz])
                    ok = (b <= g + 0.75).all(1)
                    for row in np.unique(b[ok], axis=0):
                        cand.add((int(row[0]), int(row[1]), int(row[2])))
        if not cand:
            return
        bs = np.array(sorted(cand), np.int64)
        own, I, J, K = self._cube(bs)
        cl = self.cls_of[own]
        nz = own > 0
        # the first class in q order decides the block's region: the region keeps nodes of that class only
        firstcol = np.where(nz.any(1), np.argmax(nz, axis=1), 0)
        firstcls = np.where(nz.any(1), cl[np.arange(len(bs)), firstcol], -1)
        reg = nz & (cl == firstcls[:, None])
        free = 64 - reg.sum(1)
        # J3: a Narrow sheet is taken into the blocks of its Bed whatever their class (DissectWorld.cs, the mixed stage)
        any_narrow = any(self.organs[oi].fine and self.data[oi].get("narrow") and self.bed_ok[oi] is not None for oi in range(self.B))
        keep = ((firstcls == 1) | ((firstcls > 1) & any_narrow)) & (free > 0)
        # C# block order: a block first appears with the lowest node (by linear cell index) of its cube, at that node's q
        lin = I + self.dims[0] * (J + self.dims[1] * K)
        linm = np.where(nz, lin, np.iinfo(np.int64).max)
        amin = linm.min(1)
        argm = linm.argmin(1)
        ni = I[np.arange(len(bs)), argm]
        nj = J[np.arange(len(bs)), argm]
        nk = K[np.arange(len(bs)), argm]
        # bx = (i & ~1) - 2 qx  =>  qx = ((i & ~1) - bx) / 2 ; bx is at most (i&~1), so qx in {0, 1}
        qi = ((ni & ~1) - bs[:, 0]) // 2
        qj = ((nj & ~1) - bs[:, 1]) // 2
        qk = ((nk & ~1) - bs[:, 2]) // 2
        qq = qi + 2 * qj + 4 * qk
        ordk = amin.astype(object) * 8 + qq.astype(object)
        idxs = [r for r in np.argsort(np.array([int(x) for x in ordk], dtype=object), kind="stable") if keep[r]]
        fo = self.forigin.astype(np.float32)
        fdims = self.fdims
        bed_ok, bed_reach = self.bed_ok, self.bed_reach
        used = self.used
        co32 = self.origin.astype(np.float32)
        for r in idxs:
            b = bs[r]
            lo3 = co32 + b.astype(np.float32) * np.float32(h) - np.float32(0.25 * h)
            hi3 = lo3 + np.float32(3.5 * h)
            i0 = [max(0, int(math.ceil(float((lo3[k] - fo[k]) / np.float32(hf))))) for k in range(3)]
            i1 = [min(fdims[k] - 1, int(math.floor(float((hi3[k] - fo[k]) / np.float32(hf))))) for k in range(3)]
            if any(i0[k] > i1[k] for k in range(3)):
                continue
            sub = self.fnode[i0[0]:i1[0] + 1, i0[1]:i1[1] + 1, i0[2]:i1[2] + 1]
            inc = sub.transpose(2, 1, 0).reshape(-1)           # k outermost, i fastest, as the C# loops
            inc = inc[inc >= 0]
            if len(inc) == 0:
                continue
            blk = tuple(int(x) for x in b)
            # the region's coarse nodes
            rm = reg[r]
            rcell = np.stack([I[r][rm], J[r][rm], K[r][rm]], 1)
            rown = own[r][rm] - 1                              # organ index
            rpos = self.cpos(rcell)
            rid = (rcell[:, 0] + self.dims[0] * (rcell[:, 1] + self.dims[1] * rcell[:, 2])).astype(np.int64)
            isdata = rown < B
            stat_here = []
            for o in rown[~isdata]:
                if int(o) not in stat_here:
                    stat_here.append(int(o))
            data_orgs = []
            for o in rown[isdata]:
                if int(o) not in data_orgs:
                    data_orgs.append(int(o))
            dpos = rpos[isdata]
            dorg_arr = rown[isdata]
            did = rid[isdata]
            spos = rpos[~isdata]
            sorg = rown[~isdata]
            sid = rid[~isdata]
            fpos = f_pos[inc]
            forg = f_org[inc]
            m = len(inc)
            passed = np.ones(m, bool)
            # Bed and GlueReach
            if len(stat_here):
                for o in np.unique(forg):
                    ok = bed_ok[o]
                    if ok is None:
                        continue
                    sel = forg == o
                    p = any(ok[so] for so in stat_here)
                    if not p:
                        passed[sel] = False
                        continue
                    reach = bed_reach[o]
                    if reach > 0:
                        lim = (reach + 0.5 * h) ** 2
                        bed_nodes = np.array([ok[so] for so in sorg], bool)
                        if not bed_nodes.any():
                            passed[sel] = False
                            continue
                        dd = ((fpos[sel][:, None, :] - spos[bed_nodes][None, :, :]) ** 2).sum(2)
                        passed[np.flatnonzero(sel)[~(dd <= lim).any(1)]] = False
            skip_node = np.zeros(m, bool)
            if int(firstcls[r]) != 1:
                # another class: only a Narrow sheet with a Bed, and only where it passed its Bed (the rest is neither joined nor held back)
                for o in np.unique(forg):
                    if o >= self.B or not self.data[o].get("narrow") or bed_ok[o] is None:
                        skip_node[forg == o] = True
                skip_node |= ~passed
            stat_ok = passed.copy()
            # J2: a join with a data tissue of this block it is not declared to, or not near the junction of
            databad = np.zeros(m, bool)
            masks = np.zeros(m, np.int64)
            for ei, e in enumerate(data_orgs):
                for o in np.unique(forg):
                    sel = forg == o
                    if o == e:
                        masks[sel] |= 1 << ei
                        continue
                    ok = self.join_ok_vec(fpos[sel], int(o), e, dpos, dorg_arr)
                    masks[np.flatnonzero(sel)[ok]] |= 1 << ei
                    if not ok.all():
                        databad[np.flatnonzero(sel)[~ok]] = True
                        self.record_pair(int(o), e, blk, False)
            in_cube = passed & ~databad & ~skip_node
            held = np.flatnonzero(~in_cube & ~skip_node)
            if len(held):
                for hx in held:
                    if stat_ok[hx]:
                        continue
                    do = int(forg[hx])
                    for so in stat_here:
                        if bed_ok[do] is None or (bed_ok[do][so] and bed_reach[do] <= 0):
                            continue
                        self.left_out.setdefault((do, so), set()).add(blk)
                held_orgs = []
                for hx in held:
                    if int(forg[hx]) not in held_orgs:
                        held_orgs.append(int(forg[hx]))
                for d0 in held_orgs:
                    # (1) the data tissues of the block the held-back tissue passed its join test for still hold the nodes that passed, without the static organ
                    for ei, e in enumerate(data_orgs):
                        if e == d0:
                            continue
                        enodes = [(int(did[k]), dpos[k]) for k in range(len(did)) if dorg_arr[k] == e]
                        pas = [int(inc[hx]) for hx in held if forg[hx] == d0 and (masks[hx] >> ei) & 1]
                        if not pas or not enodes:
                            continue
                        got = self._make_bridge([n for n, _ in enodes], [FOFF + p for p in pas])
                        if got is not None:
                            self.bridge_blocks += 1
                            for sa in got[1]:
                                self.record_pair(d0, e, blk, True, node_pos=f_pos[sa - FOFF] if sa >= FOFF else None)
                    # (2) the nodes that passed their Bed but failed a data join keep their static glue
                    okn = [int(inc[hx]) for hx in held if stat_ok[hx] and forg[hx] == d0]
                    if okn and len(sid):
                        bn = [int(sid[k]) for k in range(len(sid)) if bed_ok[d0] is None or bed_ok[d0][sorg[k]]]
                        got = self._make_bridge(bn, [FOFF + p for p in okn])
                        if got is not None:
                            self.static_bridge_blocks += 1
                            nx_, ny_ = self.dims[0], self.dims[1]
                            sset = {int(self.owner[x % nx_, (x // nx_) % ny_, x // (nx_ * ny_)]) - 1 for x in got[0]}
                            for so in sset:
                                self.glue.setdefault((d0, so), set()).add(("sb", blk))
                                self.glue_nodes.setdefault((d0, so), []).extend(x - FOFF for x in got[1])
            ic = inc[in_cube]
            if len(ic) == 0:
                continue
            cap = min(int(free[r]), 16)
            every = (len(ic) + cap - 1) // cap
            took = []
            for s0 in range(0, len(ic), every):
                a = int(ic[s0])
                if used.get(FOFF + a, 0) >= EXTRA:
                    self.slot_drops["mixed"] += 1
                    continue
                if len(took) + int(reg[r].sum()) >= 64:
                    break
                used[FOFF + a] = used.get(FOFF + a, 0) + 1
                took.append(a)
                self.mixed_nodes += 1
            if took:
                self.rec_mixed[blk] = (list(took), int(firstcls[r]))
                self.mixed_blocks += 1
                for a in took:
                    d1 = int(f_org[a])
                    for e1 in data_orgs:
                        if e1 != d1:
                            self.record_pair(d1, e1, blk, True, node_pos=f_pos[a])
                    for so in stat_here:
                        self.glue.setdefault((d1, so), set()).add(blk)
                        self.glue_nodes.setdefault((d1, so), []).append(a)
                # a data tissue's block with coarse data and the static organ is glue already (the coarse pass)

    def _make_bridge(self, fixed, extra):
        """MakeBridge: one more region of the fixed nodes (up to 48, those with a free slot) and an even sample of extra."""
        used = self.used
        bn = []
        for x in fixed:
            if len(bn) >= 48:
                break
            if used.get(x, 0) < EXTRA or getattr(self.opts, "unlimited_fixed_slots", False):
                bn.append(x)
            else:
                self.slot_drops["bridge_fixed"] += 1
        if not bn or not extra:
            return None
        bcap = min(64 - len(bn), 16)
        if bcap <= 0:
            return None
        every = (len(extra) + bcap - 1) // bcap
        sampled = []
        for s0 in range(0, len(extra), every):
            if len(bn) + len(sampled) >= 64:
                break
            x = extra[s0]
            if used.get(x, 0) >= EXTRA:
                self.slot_drops["bridge_extra"] += 1
                continue
            sampled.append(x)
        if not sampled:
            return None
        for x in bn + sampled:
            used[x] = used.get(x, 0) + 1
        self.rec_bridges.append((list(bn), list(sampled)))
        return bn, sampled

    # ------------------------------------------------------------ pieces (DissectWorld.Data.cs PieceSizes)
    @staticmethod
    def _components(bids):
        """Connected components of nodes (rows of bids: the blocks each is in); returns the sizes, largest first."""
        n = len(bids)
        if n == 0:
            return []
        parent = list(range(n))

        def find(x):
            while parent[x] != x:
                parent[x] = parent[parent[x]]
                x = parent[x]
            return x

        flat = bids.ravel()
        nodes = np.repeat(np.arange(n), bids.shape[1])
        o = np.argsort(flat, kind="stable")
        fs, ns = flat[o], nodes[o]
        same = np.flatnonzero(fs[1:] == fs[:-1])
        for t in same.tolist():
            a, b = find(int(ns[t])), find(int(ns[t + 1]))
            if a != b:
                parent[a] = b
        roots = np.array([find(i) for i in range(n)])
        return sorted(np.unique(roots, return_counts=True)[1].tolist(), reverse=True)

    def _report_pieces(self, res):
        B = self.B
        out = {}
        for oi in range(B):
            o = self.organs[oi]
            if o.fine:
                m = self.f_org == oi
                bids = self.fine_bid[m]
            else:
                m = self.cd_org == oi
                bs = self.cd_ijk[m]
                q = np.arange(8)
                bx = (bs[:, 0:1] & ~1) - 2 * (q[None, :] & 1)
                by = (bs[:, 1:2] & ~1) - 2 * ((q[None, :] >> 1) & 1)
                bz = (bs[:, 2:3] & ~1) - 2 * ((q[None, :] >> 2) & 1)
                bids = (((bx + 4) << 42) | ((by + 4) << 21) | (bz + 4))
            sizes = self._components(bids)
            out[o.name] = dict(particles=int(m.sum()), pieces=sizes, big=[s for s in sizes if s >= MIN_PIECE])
        res["pieces"] = out

    # ------------------------------------------------------------ glue and joins report
    def _report_glue_joins(self, res):
        B, organs = self.B, self.organs
        glue = []
        for (d, so), blocks in sorted(self.glue.items()):
            rec = dict(tissue=organs[d].name, static=organs[so].name, blocks=len(blocks))
            nodes = self.glue_nodes.get((d, so))
            if nodes and self.tube_line[d] is not None:
                p = self.f_pos[np.array(sorted(set(nodes)), np.int64)]
                arc = np.array([self.share_along(d, x) for x in p])
                rec["arc_share"] = [float(arc.min()), float(arc.max())]
                rec["arc_nodes"] = arc.tolist()
            glue.append(rec)
        res["glue"] = glue
        res["left_out"] = [dict(tissue=organs[d].name, static=organs[so].name, blocks=len(b)) for (d, so), b in sorted(self.left_out.items())]
        joins = []
        keys = sorted(set(self.pair_kept) | set(self.pair_drop))
        for k in keys:
            d, e = k
            rec = dict(a=organs[d].name, b=organs[e].name, kept=len(self.pair_kept.get(k, ())), dropped=len(self.pair_drop.get(k, ())),
                       declared=self._declared_independent(d, e), shares={})
            for x, y in ((d, e), (e, d)):
                if (x, y) in self.pair_share:
                    rec["shares"][organs[x].name] = list(self.pair_share[(x, y)])
            joins.append(rec)
        for rec, k in zip(joins, keys):
            rec["sheet_free_side_joined"] = self._free_side_joined(k)
            rec["seam_kind"] = self._seam_kind(k)
            rec["sheet_narrow"] = any(self.data[q]["kind"] == "sheet" and self.data[q].get("narrow") for q in k)
        res["joins"] = joins
        res["bridges"] = dict(held_back=self.bridge_blocks, static=self.static_bridge_blocks, mixed_blocks=self.mixed_blocks,
                              mixed_nodes=self.mixed_nodes, fine_blocks_split=self.fine_split, j2on=self.j2on, explicit_joins=self.explicit)
        res["fine_pair_split"] = self.fine_pair_split
        res["slot_use"] = dict(self.slot_drops, full=int(sum(1 for v in self.used.values() if v >= EXTRA)), used=len(self.used))
        # independent re-check of every kept join: the pair is named by one side (or both are organs) and the node lies at the junction
        bad_out, bad_undecl = [], []
        seen = set()
        for d, e, p in self.kept_nodes:
            key = (d, e, tuple(np.round(p, 6)))
            if key in seen:
                continue
            seen.add(key)
            if not self._declared_independent(d, e):
                bad_undecl.append((organs[d].name, organs[e].name))
                continue
            if not self._near_junction(d, e, p):
                bad_out.append((organs[d].name, organs[e].name, p))
        res["undeclared_joins"] = sorted(set(bad_undecl))
        res["joins_outside_junction"] = [dict(a=a, b=b, at=[float(x) for x in p]) for a, b, p in bad_out[:20]]
        res["joins_outside_junction_n"] = len(bad_out)

    def _seam_kind(self, key):
        """For a pair with a sheet: how the sheet's seam with the other tissue was placed (the builder's SeamKinds: "free-side", or
        "far-edge" for a sheet lying wholly on the tissue, the seam along the far pinned edge); "none" when the sheet has no such seam
        (the bag must tear its whole contact); None when the pair has no sheet."""
        out = None
        for d, e in (key, key[::-1]):
            td = self.data[d]
            if td["kind"] != "sheet":
                continue
            want = "seam_" + self.data[e]["tissue"]
            names = td["seam_names"]
            kinds = td.get("seam_kinds") or []
            if want in names:
                i = names.index(want)
                out = kinds[i] if i < len(kinds) else "free-side"
            else:
                out = "none"
        return out

    def _free_side_joined(self, key):
        """For a pair with a sheet: the sheet's joined particles (kept join nodes) on the free side of the sheet's seam with the other
        tissue, i.e. away from that tissue (the strip the cut frees must not stay held to it). Must be 0. None when no sheet or seam."""
        out = None
        for d, e in (key, key[::-1]):
            td = self.data[d]
            if td["kind"] != "sheet":
                continue
            names = td["seam_names"]
            want = "seam_" + self.data[e]["tissue"]
            if want not in names:
                continue
            i0 = sum(td["seam_counts"][:names.index(want)])
            seam = td["seam_flat"][i0:i0 + td["seam_counts"][names.index(want)]]
            if len(seam) < 2:
                continue
            org = self.organs[e]
            pos = self.f_pos[self.f_org == e] if org.fine and self.fowner is not None else self.cd_pos[self.cd_org == e]
            if len(pos) == 0:
                continue
            pos = pos[::max(1, len(pos) // 20000)]
            tang = np.gradient(seam, axis=0)
            tang /= np.maximum(np.linalg.norm(tang, axis=1, keepdims=True), 1e-12)
            toward = np.zeros_like(seam)
            for s0 in range(0, len(seam), 64):
                dd = ((seam[s0:s0 + 64, None, :] - pos[None, :, :]) ** 2).sum(2)
                v = pos[dd.argmin(1)] - seam[s0:s0 + 64]
                v -= (v * tang[s0:s0 + 64]).sum(1, keepdims=True) * tang[s0:s0 + 64]
                toward[s0:s0 + 64] = v / np.maximum(np.linalg.norm(v, axis=1, keepdims=True), 1e-12)
            seen = set()
            n_free = 0
            for dd_, ee_, p in self.kept_nodes:
                if dd_ != d or ee_ != e:
                    continue
                kk = tuple(np.round(p, 6))
                if kk in seen:
                    continue
                seen.add(kk)
                j = int(np.argmin(((seam - p) ** 2).sum(1)))
                if float(((p - seam[j]) * toward[j]).sum()) < -0.5 * self.hf:
                    n_free += 1
            out = (out or 0) + n_free
        return out

    def _declared_independent(self, d, e):
        if self.organ_kind(d) and self.organ_kind(e):
            return True
        if self.explicit:
            return e in self.joined[d] or d in self.joined[e]
        # no tissue names its junction (a scene without JoinedTo): the world infers it from a tube's end and a sheet's touches
        return self.decl_end(d, e) or self.decl_end(e, d) or e in self.touch[d] or d in self.touch[e]

    def _near_junction(self, d, e, p):
        """Whether a kept join's node (of d, against e) lies at the junction one of them names: within a tube end's reach of that
        end (GlueReach, 3 mm, + half the lattice), or within the sheet reach (2.5 mm + half a lattice) of the other tissue's particles."""
        if self.organ_kind(d) and self.organ_kind(e):
            return True
        for x, y in ((d, e), (e, d)):
            named = (y in self.joined[x]) if self.explicit else True
            if not named:
                continue
            if self.has_end[x]:
                if float(((p - self.tube_end[x]) ** 2).sum()) <= self.end_reach[x] ** 2:
                    return True
            elif x == d and self.near_surface(e, p[None, :])[0]:
                return True
            elif x == e and self._near_tissue(e, p, self.sheet_reach + 2 * self.h):
                return True
        return False

    def near_surface(self, e, pts):
        """Each point's distance to tissue e's rest-mesh surface <= the sheet join reach (SurfaceGrid.Within): a hash grid of triangles."""
        if e not in self._surf:
            V, T = self.organs[e].V.astype(np.float64), self.organs[e].T
            r = self.sheet_reach
            cell = max(0.004, 2 * r)
            A, B_, C = V[T[:, 0]], V[T[:, 1]], V[T[:, 2]]
            lo = np.floor((np.minimum(A, np.minimum(B_, C)) - r) / cell).astype(np.int64)
            hi = np.floor((np.maximum(A, np.maximum(B_, C)) + r) / cell).astype(np.int64)
            grid = {}
            for i in range(len(T)):
                for x in range(lo[i, 0], hi[i, 0] + 1):
                    for y in range(lo[i, 1], hi[i, 1] + 1):
                        for z in range(lo[i, 2], hi[i, 2] + 1):
                            grid.setdefault((x, y, z), []).append(i)
            self._surf[e] = (A, B_, C, cell, {k: np.array(v) for k, v in grid.items()})
        A, B_, C, cell, grid = self._surf[e]
        pts = np.asarray(pts, np.float64)
        out = np.zeros(len(pts), bool)
        keys = np.floor(pts / cell).astype(np.int64)
        memo = self._memo.setdefault(e, {})
        for i in range(len(pts)):
            mk = pts[i].tobytes()
            if mk in memo:
                out[i] = memo[mk]
                continue
            tr = grid.get((int(keys[i, 0]), int(keys[i, 1]), int(keys[i, 2])))
            if tr is not None:
                q = closest_on_tri(np.repeat(pts[i:i + 1], len(tr), 0), A[tr], B_[tr], C[tr])
                out[i] = float(((q - pts[i]) ** 2).sum(1).min()) <= self.sheet_reach ** 2
            memo[mk] = bool(out[i])
        return out

    def _near_tissue(self, e, p, r):
        """Whether a particle of tissue e lies within r (m) of the point p (a window of the lattice e lives on)."""
        if self.organs[e].fine and self.fowner is not None:
            o, hh, lat, ow, dims = self.forigin.astype(np.float64), self.hf, self.fpos, self.fowner, self.fdims
        else:
            o, hh, lat, ow, dims = self.origin.astype(np.float64), self.h, self.cpos, self.owner, self.dims
        c = np.rint((p - o) / hh).astype(int)
        w = int(math.ceil(r / hh)) + 1
        lo = np.maximum(0, c - w)
        hi = np.minimum(np.array(dims) - 1, c + w)
        if np.any(hi < lo):
            return False
        sub = ow[lo[0]:hi[0] + 1, lo[1]:hi[1] + 1, lo[2]:hi[2] + 1]
        cells = np.argwhere(sub == e + 1)
        if len(cells) == 0:
            return False
        return float((((lat(cells + lo) - p) ** 2).sum(1)).min()) <= r * r

    # ------------------------------------------------------------ pins
    def _pins(self, res):
        out = {}
        for oi in range(self.B):
            d = self.data[oi]
            pts = d["pinned"]
            if len(pts) == 0:
                continue
            o = self.organs[oi]
            spc = self.hf if (o.fine and self.fowner is not None) else self.h
            reach = max(d["pin_radius"] + spc, 3 * spc)
            if o.fine:
                pos = self.f_pos[self.f_org == oi]
            else:
                pos = self.cd_pos[self.cd_org == oi]
            dd = ((pts[:, None, :] - pos[None, :, :]) ** 2).sum(2) if len(pos) * len(pts) < 5e7 else None
            if dd is None:
                near = np.array([((pos - p) ** 2).sum(1).min() for p in pts])
                pinned_nodes = int(sum((((pos - p) ** 2).sum(1) <= reach ** 2).sum() for p in pts))   # upper bound (overlap counted twice)
                kept = int((near <= reach ** 2).sum())
            else:
                inr = dd <= reach ** 2
                kept = int(inr.any(1).sum())
                pinned_nodes = int(inr.any(0).sum())
            rec = dict(points=len(pts), kept=kept, dropped=len(pts) - kept, pinned_particles=pinned_nodes, reach_mm=reach * 1e3)
            # a pin on the specimen's side of a seam (LapDataClean.cs, dropPin in BuildSheetClean): within the builder's drop reach of a seam line
            if d["seam_names"] and len(d["seam_flat"]):
                pin_reach = max(d["pin_radius"] + FINE_H, 3 * FINE_H) + FINE_H + SEAM_SHIFT
                drop = pin_reach + 2 * FINE_H
                near_seam = 0
                for p in pts:
                    if float(np.min(np.linalg.norm(d["seam_flat"] - p, axis=1))) < drop:
                        near_seam += 1
                rec["pins_within_seam_drop_reach"] = near_seam
            out[o.name] = rec
        res["pins"] = out

    # ------------------------------------------------------------ fused sheet (LapDataClean.cs FusedPoints)
    def _fused(self, res):
        out = {}
        for oi in range(self.B):
            d = self.data[oi]
            if d["kind"] != "sheet":
                continue
            V = self.organs[oi].V.astype(np.float64)
            rows = len(d["line_counts"])
            r = self._slab_grid(V, rows)
            if r is None:
                out[d["tissue"]] = dict(checked=False, why="the slab's vertex count matches no rows x cols grid")
                continue
            grid, rows, cols, thick = r
            fused_n, closest = fused_points(grid, rows, cols, thick)
            out[d["tissue"]] = dict(checked=True, rows=rows, cols=cols, thickness_mm=thick * 1e3, fused_points=fused_n,
                                    closest_mm=closest * 1e3 if closest is not None else None)
        res["fused"] = out

    @staticmethod
    def _slab_grid(V, rows):
        """The grid of a slab from its mesh (Slab(), LapDataClean.cs): the first rows*cols vertices are the grid plus half the
        thickness along the normals, the next rows*cols minus it, then the rim's middle levels. The grid is the mean of the pair."""
        nv = len(V)
        for levels in (3, 2, 4, 1, 5, 6):
            # nv = 2 r c + (levels - 1) (2 (r - 1) + 2 (c - 1))
            den = 2 * rows + 2 * (levels - 1)
            num = nv - (levels - 1) * (2 * (rows - 1) - 2)
            if den > 0 and num > 0 and num % den == 0:
                cols = num // den
                n = rows * cols
                if cols >= 2 and 2 * n <= nv:
                    top, bot = V[:n], V[n:2 * n]
                    grid = 0.5 * (top + bot)
                    thick = float(np.median(np.linalg.norm(top - bot, axis=1)))
                    return grid, rows, cols, thick
        return None


def fused_points(P, rows, cols, thick):
    """FusedPoints (LapDataClean.cs, T2a): pairs of grid points nearer in space than thickness + 1 mm yet more than 2 x (thickness +
    1 mm) apart along the surface, the surface distance being the shortest path over the grid's points with both diagonals of every
    cell. Returns (the number of such pairs, the closest such distance in m or None)."""
    import heapq
    import time as _t
    t_end = _t.time() + 12.0      # a time budget: a badly fused sheet has thousands of pairs; the count is then a lower bound
    apart_in = thick + 0.001
    apart_along = 2.0 * apart_in
    n = len(P)
    Pc = P - P.mean(0)
    sq = (Pc * Pc).sum(1)
    pairs_a, pairs_b = [], []
    for s0 in range(0, n, 1024):
        s1 = min(n, s0 + 1024)
        d2 = sq[s0:s1, None] + sq[None, :] - 2.0 * (Pc[s0:s1] @ Pc.T)
        ia, ib = np.nonzero(d2 < apart_in * apart_in)
        ia = ia + s0
        keep = ib > ia
        pairs_a.append(ia[keep])
        pairs_b.append(ib[keep])
    ia = np.concatenate(pairs_a) if pairs_a else np.zeros(0, int)
    ib = np.concatenate(pairs_b) if pairs_b else np.zeros(0, int)
    if len(ia) == 0:
        return 0, None
    # a path along rows and columns only is a valid path, so a pair already near along it is not fused (cheap prune)
    Pg = P.reshape(rows, cols, 3)
    arc_row = np.zeros((rows, cols))
    arc_col = np.zeros((rows, cols))
    arc_row[:, 1:] = np.cumsum(np.linalg.norm(np.diff(Pg, axis=1), axis=2), axis=1)
    arc_col[1:, :] = np.cumsum(np.linalg.norm(np.diff(Pg, axis=0), axis=2), axis=0)
    ra, ca = ia // cols, ia % cols
    rb, cb = ib // cols, ib % cols
    lpath = np.sqrt((arc_col[ra, ca] - arc_col[rb, ca]) ** 2 + (arc_row[rb, ca] - arc_row[rb, cb]) ** 2)
    cand = lpath > apart_along
    ia, ib = ia[cand], ib[cand]
    if len(ia) == 0:
        return 0, None
    nbr = [(-1, -1), (-1, 0), (-1, 1), (0, -1), (0, 1), (1, -1), (1, 0), (1, 1)]
    count, closest = 0, None
    order = np.argsort(ia, kind="stable")
    ia, ib = ia[order], ib[order]
    starts = np.flatnonzero(np.r_[True, ia[1:] != ia[:-1]])
    ends = np.r_[starts[1:], len(ia)]
    for s, e in zip(starts, ends):
        if _t.time() > t_end and count > 0:
            break
        a = int(ia[s])
        want = set(int(x) for x in ib[s:e])
        dist = {a: 0.0}
        heap = [(0.0, a)]
        reached = set()
        while heap:
            d, u = heapq.heappop(heap)
            if d > dist.get(u, 1e9):
                continue
            if u in want:
                reached.add(u)
            ur, uc = divmod(u, cols)
            for dr, dc in nbr:
                vr, vc = ur + dr, uc + dc
                if 0 <= vr < rows and 0 <= vc < cols:
                    v = vr * cols + vc
                    nd = d + float(np.linalg.norm(P[v] - P[u]))
                    if nd <= apart_along and nd < dist.get(v, 1e9):
                        dist[v] = nd
                        heapq.heappush(heap, (nd, v))
        for bnode in want - reached:
            count += 1
            dd = float(np.linalg.norm(P[a] - P[bnode]))
            closest = dd if closest is None else min(closest, dd)
    return count, closest


# ================================================================== the bag dry run (offline, at rest)
#
# After the build: the case's procedure.json cuts applied to the block model, then the bag's own marking (BagTissue's flood,
# DataBagStays, TakeCrumbs) and its test (BagTears / BlockTears) counted per pair. Movement is NOT simulated: every position is a
# rest position, the cuts are made where the plan would aim at rest, and blocks keep the members the build gave them.

BAG_ALLOWED = 10        # LapSurgeonBase.PlanWorld.cs, case "bag": const int allowed
CRUMB_MAX = 50          # DissectWorld.Data.cs CrumbMax
PIN_ROOT = 1 << 0


def _mt_cross(p, d, a, b, c):
    """DissectWorld.CrossTri, vectorised: does the segment p -> p + d cross triangle abc, t strictly inside (0, 1). p, d: (..., 3)."""
    e1, e2 = b - a, c - a
    h = np.cross(d, e2)
    det = (e1 * h).sum(-1)
    ok = np.abs(det) >= 1e-14
    inv = np.where(ok, 1.0 / np.where(ok, det, 1.0), 0.0)
    sv = p - a
    u = (sv * h).sum(-1) * inv
    qv = np.cross(sv, e1)
    v = (d * qv).sum(-1) * inv
    t = (e2 * qv).sum(-1) * inv
    return ok & (u >= 0) & (u <= 1) & (v >= 0) & (u + v <= 1) & (t > 0) & (t < 1)


def _tri_dist(p, a, b, c):
    """Distance from each row of p (n, 3) to triangle abc."""
    q = closest_on_tri(p, np.broadcast_to(a, p.shape).copy(), np.broadcast_to(b, p.shape).copy(), np.broadcast_to(c, p.shape).copy())
    return np.linalg.norm(q - p, axis=1)


def _groups(lab):
    """The index arrays of each label >= 0 in lab."""
    idx = np.flatnonzero(lab >= 0)
    if len(idx) == 0:
        return []
    o = np.argsort(lab[idx], kind="stable")
    ls = lab[idx][o]
    cuts = np.flatnonzero(ls[1:] != ls[:-1]) + 1
    return np.split(idx[o], cuts)


class Regs:
    """The world's blocks (regions) as arrays, rebuilt from the build simulation: every fine block (the J2 splits applied), the coarse
    blocks around the coarse data particles and those that took fine particles (the mixed stage), the bridges, and for each region that
    holds a data particle and another the two alt parts of the glue (off until released). Nodes: fine particles first, then the
    coarse ones the regions hold."""

    def __init__(self, W):
        self.W = W
        B = W.B
        nf = len(W.f_ijk)
        self.nf = nf
        nx, ny, nz = W.dims
        # ---- the coarse regions
        blocks1 = set()
        if len(W.cd_ijk):
            blocks1 = set(map(tuple, W._blocks_of(W.cd_ijk).tolist()))
        for blk, (took, fc) in W.rec_mixed.items():
            if fc == 1:
                blocks1.add(blk)
        specs = [(b, 1) for b in sorted(blocks1)] + [(b, fc) for b, (took, fc) in sorted(W.rec_mixed.items()) if fc != 1]
        if specs:
            bs = np.array([s[0] for s in specs], np.int64)
            cls = np.array([s[1] for s in specs], np.int64)
            own, I, J, K = W._cube(bs)
            mask = (own > 0) & (W.cls_of[own] == cls[:, None])
            lin = I + nx * (J + ny * K)
        else:
            bs = np.zeros((0, 3), np.int64)
            own = np.zeros((0, 64), np.int64)
            mask = np.zeros((0, 64), bool)
            lin = np.zeros((0, 64), np.int64)
        c_lin = np.unique(lin[mask]) if mask.any() else np.zeros(0, np.int64)
        nc = len(c_lin)
        self.c_lin = c_lin
        ci = np.stack([c_lin % nx, (c_lin // nx) % ny, c_lin // (nx * ny)], 1) if nc else np.zeros((0, 3), np.int64)
        N = nf + nc
        self.N = N
        self.org = np.r_[W.f_org, W.owner[ci[:, 0], ci[:, 1], ci[:, 2]].astype(np.int64) - 1] if nc else W.f_org.copy()
        self.pos = np.vstack([W.f_pos, W.cpos(ci)]) if nc else W.f_pos.copy()
        self.isdata = self.org < B
        # ---- rows
        rows = []           # list of arrays (64,) int32
        kinds, blk_keys, lat = [], [], []
        # fine blocks
        if nf:
            bid = W.fine_bid                              # (nf, 8)
            nb = W.fine_blocks_n
            pairs_b = bid.ravel()
            pairs_n = np.repeat(np.arange(nf), 8)
            o = np.argsort(pairs_b, kind="stable")
            pb, pn = pairs_b[o], pairs_n[o]
            first = np.r_[True, pb[1:] != pb[:-1]]
            gstart = np.flatnonzero(first)
            rank = np.arange(len(pb)) - np.repeat(gstart, np.diff(np.r_[gstart, len(pb)]))
            F = -np.ones((nb, 64), np.int32)
            F[pb, rank] = pn
            uk = W.fine_bkey
            fb_xyz = np.stack([(uk >> 42) - 4, ((uk >> 21) & ((1 << 21) - 1)) - 4, (uk & ((1 << 21) - 1)) - 4], 1)
            extra_rows = []
            for g, groups in W.rec_fine_groups.items():
                row = F[g]
                orig = row.copy()
                g0 = set(int(x) for x in groups[0])
                for q in range(64):
                    # the first region stays as the block; the others' particles leave its row
                    if orig[q] >= 0 and int(orig[q]) not in g0 and any(int(orig[q]) in set(int(x) for x in grp) for grp in groups[1:]):
                        row[q] = -1
                for grp in groups[1:]:
                    gs = set(int(x) for x in grp)
                    new = -np.ones(64, np.int32)
                    k = 0
                    for q in range(64):
                        if orig[q] >= 0 and int(orig[q]) in gs:
                            new[k] = orig[q]
                            k += 1
                    extra_rows.append((new, g))
            self.R_fine = nb
            rows_f = F
        else:
            rows_f = np.zeros((0, 64), np.int32)
            fb_xyz = np.zeros((0, 3), np.int64)
            extra_rows = []
        # coarse regions: ids from the unique list
        if len(bs):
            cid = np.where(mask, nf + np.searchsorted(c_lin, np.where(mask, lin, 0)), -1).astype(np.int32)
            idx = np.argsort(~mask, axis=1, kind="stable")
            rows_c = np.take_along_axis(cid, idx, 1)
        else:
            rows_c = np.zeros((0, 64), np.int32)
        spec_of = {s[0]: i for i, s in enumerate(specs) if s[1] == 1}
        spec_other = {s[0]: i for i, s in enumerate(specs) if s[1] != 1}
        # mixed additions
        for blk, (took, fc) in W.rec_mixed.items():
            ri = spec_of.get(blk) if fc == 1 else spec_other.get(blk)
            if ri is None:
                continue
            row = rows_c[ri]
            free = np.flatnonzero(row < 0)
            for a, q in zip(took, free):
                row[q] = a
        # bridges
        rows_b = []
        for fixed, sampled in W.rec_bridges:
            ids = []
            for x in list(fixed) + list(sampled):
                if x >= FOFF:
                    ids.append(int(x - FOFF))
                else:
                    k = int(np.searchsorted(c_lin, x))
                    if k < nc and c_lin[k] == x:
                        ids.append(nf + k)
            ids = ids[:64]
            r = -np.ones(64, np.int32)
            r[:len(ids)] = ids
            rows_b.append(r)
        parts = [rows_f]
        kind = [np.zeros(len(rows_f), np.int8)]
        bkey = [np.concatenate([fb_xyz, np.zeros((len(fb_xyz), 1), np.int64)], 1) if len(fb_xyz) else np.zeros((0, 4), np.int64)]
        if extra_rows:
            parts.append(np.array([e[0] for e in extra_rows], np.int32))
            kind.append(np.zeros(len(extra_rows), np.int8))
            bkey.append(np.array([list(fb_xyz[e[1]]) + [0] for e in extra_rows], np.int64))
        parts.append(rows_c)
        kind.append(np.ones(len(rows_c), np.int8))
        bkey.append(np.concatenate([bs, cls[:, None]], 1) if len(bs) else np.zeros((0, 4), np.int64))
        if rows_b:
            parts.append(np.array(rows_b, np.int32))
            kind.append(np.full(len(rows_b), 2, np.int8))
            bkey.append(np.zeros((len(rows_b), 4), np.int64))
        REG = np.vstack(parts).astype(np.int32)
        KIND = np.concatenate(kind)
        BKEY = np.vstack(bkey)
        # ---- the glue: a region holding a data particle and a non-data one gets two alt parts (data, other), off until released
        R0 = len(REG)
        v = REG >= 0
        safe = np.where(v, REG, 0)
        hasd = (v & self.isdata[safe]).any(1)
        hasn = (v & ~self.isdata[safe]).any(1)
        cross = np.flatnonzero(hasd & hasn)
        alt = -np.ones((R0, 2), np.int32)
        a0 = np.where((v & self.isdata[safe])[cross], REG[cross], -1)
        a1 = np.where((v & ~self.isdata[safe])[cross], REG[cross], -1)
        REG = np.vstack([REG, a0, a1]).astype(np.int32)
        alt[cross, 0] = R0 + np.arange(len(cross))
        alt[cross, 1] = R0 + len(cross) + np.arange(len(cross))
        self.ALT = np.vstack([alt, -np.ones((2 * len(cross), 2), np.int32)])
        self.REG = REG
        self.R = len(REG)
        self.ON = np.r_[np.ones(R0, np.int8), np.zeros(2 * len(cross), np.int8)]
        self.IS_ALT = np.r_[np.zeros(R0, bool), np.ones(2 * len(cross), bool)]
        self.KIND = np.r_[KIND, KIND[cross], KIND[cross]]          # an alt part is the same block
        self.BKEY = np.vstack([BKEY, BKEY[cross], BKEY[cross]])
        self.PARENT = np.r_[np.arange(R0), cross, cross]
        self.cross = cross
        # ---- per node
        base = REG[:R0]
        vb = base >= 0
        self.ncount = np.bincount(base[vb], minlength=N).astype(np.int32)
        pr, pq = np.nonzero(vb)
        pn_ = base[pr, pq]
        o = np.argsort(pn_, kind="stable")
        pn_s, pr_s = pn_[o], pr[o]
        first = np.r_[True, pn_s[1:] != pn_s[:-1]]
        gs = np.flatnonzero(first)
        rk = np.arange(len(pn_s)) - np.repeat(gs, np.diff(np.r_[gs, len(pn_s)]))
        keep = rk < NR
        self.NODEREG = -np.ones((N, NR), np.int32)
        self.NODEREG[pn_s[keep], rk[keep]] = pr_s[keep]
        self.in_extra = np.zeros(N, bool)
        ex = (self.KIND[:R0] >= 1)
        m = vb & ex[:, None]
        self.in_extra[base[m]] = True
        self.loose = np.zeros(N, bool)
        self.loose[self.ncount == 0] = True        # a particle in no region at the build (none expected)
        self.pinned = np.zeros(N, bool)
        for oi in range(B):
            d = W.data[oi]
            if len(d["pinned"]) == 0:
                continue
            spc = W.hf if W.organs[oi].fine else W.h
            reach = max(d["pin_radius"] + spc, 3 * spc)
            sel = np.flatnonzero((self.org == oi))
            for p in d["pinned"]:
                self.pinned[sel[((self.pos[sel] - p) ** 2).sum(1) <= reach * reach]] = True
        self.onodes = {oi: np.flatnonzero(self.org == oi) for oi in range(B)}
        self.quads = {}     # organ -> [(label, B0, T0, B1, T1)]

    # ---------------------------------------------------------------- the graph
    def components(self, keep):
        """Labels (N,) of the connected components of the kept, non-loose nodes through the regions that are on (an alt that is on counts as its
        own region); -1 for the rest. FloodCore's walk: a block off is walked through its part of the node's group."""
        N = self.N
        usable = keep & ~self.loose
        rows = np.flatnonzero(self.ON == 1)
        M = self.REG[rows]
        safe = np.where(M >= 0, M, 0)
        valid = (M >= 0) & usable[safe]
        ri, qi = np.nonzero(valid)
        pn = M[ri, qi].astype(np.int64)
        cnt = np.bincount(ri, minlength=len(rows))
        okr = cnt[ri] >= 2
        pn, ri = pn[okr], ri[okr]
        L = np.where(usable, np.arange(N), -1)
        if len(pn) == 0:
            return L
        rfirst = np.r_[True, ri[1:] != ri[:-1]]
        rstarts = np.flatnonzero(rfirst)
        rcounts = np.diff(np.r_[rstarts, len(ri)])
        order = np.argsort(pn, kind="stable")
        pns = pn[order]
        nfirst = np.r_[True, pns[1:] != pns[:-1]]
        nstarts = np.flatnonzero(nfirst)
        nodes_u = pns[nstarts]
        lab = np.arange(N)
        while True:
            rl = lab[pn]
            rmin = np.minimum.reduceat(rl, rstarts)
            per = np.repeat(rmin, rcounts)
            nm = np.minimum.reduceat(per[order], nstarts)
            new = lab.copy()
            new[nodes_u] = np.minimum(lab[nodes_u], nm)
            new = new[new]
            new = new[new]
            if np.array_equal(new, lab):
                break
            lab = new
        return np.where(usable, lab, -1)

    def pieces(self, organ):
        """TissuePieces: sizes (largest first) of the organ's pieces joined through its own blocks."""
        keep = np.zeros(self.N, bool)
        keep[self.onodes[organ]] = True
        lab = self.components(keep)
        l = lab[lab >= 0]
        return sorted(np.unique(l, return_counts=True)[1].tolist(), reverse=True) if len(l) else []

    # ---------------------------------------------------------------- the cut (ApplySweep)
    def sweep(self, organ, B0, T0, B1, T1, hc, hf, fine_reach):
        """One quad through a tissue: members of that tissue whose segment from their block's centroid crosses the quad leave the block."""
        P = self.pos
        c = (B0 + T0 + B1 + T1) * 0.25
        rad = math.sqrt(max(((x - c) ** 2).sum() for x in (B0, T0, B1, T1)))
        n = np.cross(T1 - B0, T0 - B1)
        nl = float(np.linalg.norm(n))
        nodes = self.onodes[organ]
        nodes = nodes[~self.loose[nodes]]
        if len(nodes) == 0:
            return 0
        reach = rad + 7 * hc
        if nl > 1e-12:
            n = n / nl
            slab = max(abs(float(np.dot(x - c, n))) for x in (B0, T0, B1, T1)) + 5.5 * hc
        else:
            slab = float("inf")
        d = P[nodes] - c
        r2 = np.full(len(nodes), reach * reach)
        sb = np.full(len(nodes), slab)
        if fine_reach and nl > 1e-12:
            fn = (nodes < self.nf) & ~self.in_extra[nodes]
            r2[fn] = (rad + 7 * hf) ** 2
            sb[fn] = slab - 5.5 * hc + 5.5 * hf
        near = ((d * d).sum(1) <= r2) & (np.abs(d @ n) <= sb if nl > 1e-12 else True)
        near_nodes = nodes[near]
        if len(near_nodes) == 0:
            return 0
        cand = np.unique(self.NODEREG[near_nodes].ravel())
        cand = cand[cand >= 0]
        altc = self.ALT[cand].ravel()
        cand = np.unique(np.r_[cand, altc[altc >= 0]])
        M = self.REG[cand]
        valid = M >= 0
        safe = np.where(valid, M, 0)
        cnt = valid.sum(1)
        X = P[safe]
        xm = (X * valid[..., None]).sum(1) / np.maximum(cnt, 1)[:, None]
        seg = X - xm[:, None, :]
        pp = np.broadcast_to(xm[:, None, :], seg.shape)
        cr = _mt_cross(pp, seg, B0, T0, T1) | _mt_cross(pp, seg, B0, T1, B1)
        rem = valid & (self.org[safe] == organ) & cr & (cnt >= 2)[:, None]
        if not rem.any():
            return 0
        rr, qq = np.nonzero(rem)
        nodes_rem = M[rr, qq]
        self.REG[cand[rr], qq] = -1
        nonalt = ~self.IS_ALT[cand[rr]]
        np.subtract.at(self.ncount, nodes_rem[nonalt], 1)
        touched = np.unique(nodes_rem)
        self.loose[touched[self.ncount[touched] <= 0]] = True
        return int(len(rr))

    # ---------------------------------------------------------------- the glue and the joins
    def glue_along(self, organ, A, Bp, radius, exclusive, release):
        """ReleaseGlueAlong / ReleaseBedOwn: cross regions still on that hold the tissue's particles and whose centre of them lies within
        radius of the segment A-B are let go (the region off, its alts on). Returns the blocks (let go)."""
        ab = Bp - A
        broke = 0
        for r in self.cross:
            if self.ON[r] == 0:
                continue
            m = self.REG[r]
            mm = m[m >= 0]
            o = self.org[mm]
            if exclusive and ((o != organ) & self.isdata[mm]).any():
                continue
            mine = mm[o == organ]
            if len(mine) == 0:
                continue
            ctr = self.pos[mine].mean(0)
            u = min(1.0, max(0.0, float(np.dot(ctr - A, ab)) / max(1e-12, float(np.dot(ab, ab)))))
            if float(((A + ab * u - ctr) ** 2).sum()) <= radius * radius:
                broke += 1
                if release:
                    self.ON[r] = 0
                    for part in range(2):
                        al = self.ALT[r, part]
                        if al >= 0:
                            self.ON[al] = 1
        return broke

    def glue_left(self, organ):
        n = 0
        for r in self.cross:
            if self.ON[r] == 0:
                continue
            m = self.REG[r]
            if (self.org[m[m >= 0]] == organ).any():
                n += 1
        return n

    def joins_along(self, sheet, other, line, radius, release):
        """ReleaseJoinsAlong: in each region (counted by its data part when the glue is off) that holds the sheet's particles and the other's,
        whose centre of the sheet's lies within radius of the line, the sheet's particles leave the region and its alts."""
        broke = 0
        sn = self.onodes[sheet]
        sn = sn[~self.loose[sn]]
        regs = np.unique(self.NODEREG[sn].ravel())
        regs = regs[regs >= 0]
        for r in regs:
            e = r if self.ON[r] else (self.ALT[r, 0] if self.ALT[r, 0] >= 0 and self.ON[self.ALT[r, 0]] else -1)
            if e < 0:
                continue
            m = self.REG[e]
            mm = m[m >= 0]
            o = self.org[mm]
            mine = mm[(o == sheet) & ~self.loose[mm]]
            if len(mine) == 0 or not (o == other).any():
                continue
            ctr = self.pos[mine].mean(0)
            hit = False
            for k in range(len(line) - 1):
                ab = line[k + 1] - line[k]
                u = min(1.0, max(0.0, float(np.dot(ctr - line[k], ab)) / max(1e-12, float(np.dot(ab, ab)))))
                if float(((line[k] + ab * u - ctr) ** 2).sum()) <= radius * radius:
                    hit = True
                    break
            if not hit:
                continue
            broke += 1
            if release:
                for rr in [r] + [int(a) for a in self.ALT[r] if a >= 0]:
                    row = self.REG[rr]
                    sel = (row >= 0) & (self.org[np.where(row >= 0, row, 0)] == sheet)
                    gone = row[sel]
                    row[sel] = -1
                    if not self.IS_ALT[rr]:
                        np.subtract.at(self.ncount, gone, 1)
                    self.loose[gone[self.ncount[gone] <= 0]] = True
        return broke

    # ---------------------------------------------------------------- the bag
    def glued_mask(self):
        g = np.zeros(self.N, bool)
        for r in self.cross:
            if self.ON[r] == 0:
                continue
            m = self.REG[r]
            mm = m[m >= 0]
            if (~self.isdata[mm]).any():
                g[mm[self.isdata[mm]]] = True
        return g

    def bag(self, target):
        """BagTissue's marking then DataBagStays and TakeCrumbs, on a scratch copy; returns (bagged mask, crumb pieces, crumb particles)."""
        N = self.N
        data = self.isdata
        usable = data & ~self.loose & ~self.pinned
        lab = self.components(usable)
        seeds = self.onodes[target]
        seeds = seeds[usable[seeds]]
        spec_labels = np.unique(lab[seeds])
        bagged = np.isin(lab, spec_labels) & (lab >= 0)
        bagged_orgs = sorted(set(int(o) for o in np.unique(self.org[bagged])))
        # DataBagStays: nothing pinned goes out; a piece of a bagged tissue joined to a pinned particle or held by glue stays
        glued = self.glued_mask()
        for ob in bagged_orgs:
            keep = np.zeros(N, bool)
            keep[self.onodes[ob]] = True
            pl = self.components(keep)
            for mem in _groups(pl):
                if (self.pinned[mem] | glued[mem]).any():
                    bagged[mem] = False
        # TakeCrumbs: a small pinned staying piece of a bagged tissue that shares a block with the specimen goes with it
        crumbs_p = crumbs_n = 0
        for ob in bagged_orgs:
            keep = np.zeros(N, bool)
            sel = self.onodes[ob]
            keep[sel[~bagged[sel]]] = True
            pl = self.components(keep)
            for mem in _groups(pl):
                if len(mem) >= CRUMB_MAX or not self.pinned[mem].any():
                    continue
                if self._touches_bagged(mem, bagged):
                    bagged[mem] = True
                    crumbs_p += 1
                    crumbs_n += len(mem)
        return bagged, crumbs_p, crumbs_n

    def _touches_bagged(self, mem, bagged):
        regs = np.unique(self.NODEREG[mem].ravel())
        regs = regs[regs >= 0]
        for r in regs:
            if not self.ON[r]:
                continue
            m = self.REG[r]
            mm = m[m >= 0]
            if (bagged[mm] & self.isdata[mm]).any():
                return True
        return False

    def tears(self, bagged):
        """BagTears: the regions (on) that hold a bagged data particle and a staying one of data (BlockTears), with their members."""
        nb = np.flatnonzero(bagged & ~self.loose)
        regs = np.unique(self.NODEREG[nb].ravel())
        regs = regs[regs >= 0]
        cand = set(int(r) for r in regs)
        for r in list(cand):
            for a in self.ALT[r]:
                if a >= 0:
                    cand.add(int(a))
        out, joins = [], 0
        for r in sorted(cand):
            if not self.ON[r]:
                continue
            m = self.REG[r]
            mm = m[m >= 0]
            mm = mm[~self.loose[mm]]
            b_data = bagged[mm] & self.isdata[mm]
            stay = ~bagged[mm]
            if b_data.any() and stay.any():
                joins += 1
            if b_data.any() and (stay & self.isdata[mm]).any():
                out.append((r, mm))
        return out, joins


class DryRun:
    """The procedure's cuts, in order, then the bag."""

    def __init__(self, W, case_key, opts, notes):
        self.W, self.opts, self.notes = W, opts, notes
        self.case_key = case_key
        self.regs = Regs(W)
        self.log = []
        self.anat = {}
        p = os.path.join(CASES, case_key or "", "anatomy.json")
        if case_key and os.path.exists(p):
            with open(p, encoding="utf-8") as fh:
                self.anat = {s["Name"]: s for s in json.load(fh).get("Structures", [])}
        self.by_name = {d["tissue"]: i for i, d in enumerate(W.data)}
        self.fine_reach = W.args.has("-surgeo-dissect-world-cut-fine-reach")
        self.divided = set()
        self.normal_fell, self.last_normal = False, None

    # ------------------------------------------------------------ geometry at rest
    def line_pt(self, oi, arc):
        ln = self.W.data[oi]["line"]
        seg = np.linalg.norm(np.diff(ln, axis=0), axis=1)
        cum = np.r_[0.0, np.cumsum(seg)]
        s = arc * cum[-1]
        k = int(min(len(seg) - 1, max(0, np.searchsorted(cum, s, side="right") - 1)))
        t = (s - cum[k]) / max(seg[k], 1e-12)
        p = ln[k] + (ln[k + 1] - ln[k]) * min(1.0, max(0.0, t))
        ax = ln[k + 1] - ln[k]
        return p, ax / max(np.linalg.norm(ax), 1e-12)

    def plan_arc(self, oi, share):
        d = self.W.data[oi]
        end_static = d.get("end_at_static", not d["joined_to"])
        return 1.0 - share if end_static else share

    def mesh_radius(self, oi, at, axis, fallback):
        V = self.W.organs[oi].V.astype(np.float64)
        dv = V - at
        al = dv @ axis
        m = np.abs(al) <= 0.0015
        off = np.linalg.norm(dv[m] - al[m, None] * axis, axis=1)
        off = off[off <= 0.012]
        return float(off.mean()) if len(off) else fallback

    def half_width(self, oi, c, axis, fallback):
        """WorldHalfWidth: the nearest cluster of the mesh vertices' offsets from the axis (within 1.5 mm along it)."""
        V = self.W.organs[oi].V.astype(np.float64)
        dv = V - c
        al = dv @ axis
        m = np.abs(al) <= 0.0015
        if not m.any():
            return fallback
        offs = np.sort(np.linalg.norm(dv[m] - al[m, None] * axis, axis=1))
        best = offs[0]
        for k in range(1, len(offs)):
            if offs[k] - offs[k - 1] >= 0.005:
                break
            best = offs[k]
        return float(best)

    def baseline(self, oi):
        sizes = self.regs.pieces(oi)
        total = sum(sizes)
        need = max(20, int(math.ceil(0.03 * total)))
        return need, sum(1 for s in sizes if s >= need), total

    def through(self, oi, base):
        need, big0, _ = base
        sizes = self.regs.pieces(oi)
        big = sum(1 for s in sizes if s >= need)
        return big > big0, "%d pieces of at least %d particles (before %d)" % (big, need, big0)

    def cut(self, oi, B0, T0, B1, T1, label):
        W = self.W
        self.regs.quads.setdefault(oi, []).append((label, B0, T0, B1, T1))
        return self.regs.sweep(oi, B0, T0, B1, T1, W.h, W.hf, self.fine_reach)

    # ------------------------------------------------------------ the steps
    def run(self, notes):
        p = os.path.join(CASES, self.case_key or "", "procedure.json")
        if not self.case_key or not os.path.exists(p):
            raise CannotCheck("no procedure.json for the case")
        with open(p, encoding="utf-8") as fh:
            steps = json.load(fh).get("Steps", [])
        res = dict(steps=[], tears=None)
        for st in steps:
            for a in st.get("Actions", []):
                v = a.get("Verb")
                s = a.get("Structure")
                if v == "divide" and s in self.by_name:
                    res["steps"].append(self.divide_tube(a))
                elif v == "divide_sheet" and s in self.by_name:
                    res["steps"].append(self.divide_sheet(a))
                elif v == "dissect_off" and s in self.by_name:
                    res["steps"].append(self.dissect_off(a))
                elif v == "bag" and s in self.by_name:
                    res.update(self.bag_step(a))
        if res["tears"] is None:
            res["steps"].append("no bag step in the procedure: nothing to count")
        return res

    def divide_tube(self, a):
        W = self.W
        s = a["Structure"]
        oi = self.by_name[s]
        arc = self.plan_arc(oi, float(a.get("Share", 0.5)))
        at, axis = self.line_pt(oi, arc)
        spec = self.anat.get(s, {})
        cut_half = float(spec.get("CutHalfMm", 4)) * 1e-3
        steps = max(3, min(12, int(spec.get("CutSteps", 24)) // 3))
        r = self.mesh_radius(oi, at, axis, 0.003)
        v = np.cross(axis, [0.31, 0.57, 0.77])
        v /= np.linalg.norm(v)
        u = np.cross(axis, v)
        base = self.baseline(oi)
        msg = ""
        thr = False
        for rnd in range(3):
            half = (r + cut_half) * (1 + 0.5 * rnd)
            n = self.cut(oi, at - u * half - v * half, at - u * half + v * half, at + u * half - v * half, at + u * half + v * half, "%s divide" % s)
            for sh in range(len(W.data)):
                d = W.data[sh]
                if d["kind"] != "sheet" or s not in d["touches"]:
                    continue
                P = W.organs[sh].V.astype(np.float64) - at
                if ((np.abs(P @ axis) <= 0.003) & (np.abs(P @ u) <= half) & (np.abs(P @ v) <= half)).any():
                    self.cut(sh, at - u * half - v * half, at - u * half + v * half, at + u * half - v * half, at + u * half + v * half, "%s divide (touching sheet)" % s)
            thr, msg = self.through(oi, base)
            if thr:
                break
        if thr:
            self.divided.add(s)
        return "divide %s at plan share %.2f (line %.2f), radius %.1f mm, round %d, %s: %s" % (s, a.get("Share", 0.5), arc, r * 1e3, rnd + 1, msg, "through" if thr else "NOT through")

    def seam_points(self, oi, name):
        d = self.W.data[oi]
        if name.startswith("seam_"):
            if name not in d["seam_names"]:
                return None
            k = d["seam_names"].index(name)
            i0 = sum(d["seam_counts"][:k])
            return d["seam_flat"][i0:i0 + d["seam_counts"][k]]
        if name.startswith("line_"):
            cnt = d["line_counts"]
            if not cnt:
                return None
            n = int(self.anat.get(d["tissue"], {}).get("SheetLines", 3))
            kk = int(name[5:])
            rows = len(cnt)
            lf = d.get("lines_flat")
            if lf is None or not len(lf):
                return None
            picks = [min(rows - 1, max(0, int(round(k2 / (n + 1.0) * (rows - 1))))) for k2 in range(1, n + 1)]
            lines = [lf[sum(cnt[:r2]):sum(cnt[:r2]) + cnt[r2]] for r2 in picks]
            af = self.anat.get(d["tissue"], {}).get("AcrossFrom")
            if af and "@" in af:
                nm, _, sh = af.partition("@")
                if nm in self.by_name and len(self.W.data[self.by_name[nm]]["line"]) >= 2:
                    ap_, _ = self.line_pt(self.by_name[nm], self.plan_arc(self.by_name[nm], float(sh or 0)))
                    lines.sort(key=lambda l: float(((l[0] + l[-1]) * 0.5 - ap_) @ ((l[0] + l[-1]) * 0.5 - ap_)))
            return lines[min(kk, len(lines)) - 1]
        return None

    def line_kind(self, oi, name):
        d = self.W.data[oi]
        if name.startswith("seam_"):
            k = None
            if name in d["seam_names"]:
                i = d["seam_names"].index(name)
                kinds = d.get("seam_kinds") or []
                k = kinds[i] if i < len(kinds) else None
            return k if k in ("glue", "join") else None
        return "glue" if d.get("narrow") else None

    # WorldNormal / WorldNormalFit / WorldSnapAlong / WorldThickness (LapSurgeonBase.PlanWorld.cs), on the sheet's mesh vertices
    PORT_FALLBACK = np.array([0.0, 0.0, -1.0])      # the plan uses the port's place, then Anterior; the catalog frame's anterior is -z

    def _fit(self, V, at, radius):
        m = ((V - at) ** 2).sum(1) <= radius * radius
        pts = V[m]
        if len(pts) < 3:
            return None
        Q = pts - pts.mean(0)
        w, vec = np.linalg.eigh(Q.T @ Q)               # ascending: the smallest axis is the normal
        lmax, lmid = w[2], w[1]
        if not (lmax > 1e-12 and lmid > 0.01 * lmax):
            return None
        return vec[:, 0]

    def sheet_normal(self, oi, at, stroke):
        """WorldNormal: fit within 8 mm, then 16 and 32 mm; a fit lying along the stroke (|n x dir|^2 < 0.09) is rejected; else the last
        normal, else the plane of the stroke towards the port (here the anterior direction). Sets self.normal_fell."""
        V = self.W.organs[oi].V.astype(np.float64)
        dr = stroke / max(np.linalg.norm(stroke), 1e-12)
        for widen in (1, 2, 4):
            n = self._fit(V, at, 0.008 * widen)
            if n is not None and float((np.cross(n, dr) ** 2).sum()) >= 0.09:
                self.normal_fell = False
                self.last_normal = n
                return n
        self.normal_fell = True
        if self.last_normal is not None and float((np.cross(self.last_normal, dr) ** 2).sum()) > 0.09:
            return self.last_normal
        f = self.PORT_FALLBACK - dr * float(self.PORT_FALLBACK @ dr)
        if float(f @ f) < 1e-8:
            f = np.array([1.0, 0, 0]) - dr * dr[0]
        self.last_normal = f / np.linalg.norm(f)
        return self.last_normal

    def snap_along(self, oi, p, n, opposite):
        """WorldSnapAlong: the point moved along the normal onto the nearest surface point within 3 mm of the normal's line (the opposite
        face on the second and third passes when one lies within 7 mm of the first)."""
        V = self.W.organs[oi].V.astype(np.float64)
        d = V - p
        al = d @ n
        ok = (((d - al[:, None] * n) ** 2).sum(1) <= 0.003 ** 2) & (np.abs(al) <= 0.015)
        if not ok.any():
            return p
        a_ok = al[ok]
        best = a_ok[np.argmin(np.abs(a_ok))]
        if opposite:
            sign = 1.0 if best >= 0 else -1.0
            cand = a_ok[(a_ok * sign < 0) & (np.abs(a_ok - best) <= 0.007)]
            if len(cand):
                return p + n * cand[np.argmin(np.abs(cand))]
        return p + n * best

    def thickness(self, oi, at, n):
        """WorldThickness: the spread of the points within 6 mm along the normal (2.5 mm when fewer than 4), and its middle."""
        V = self.W.organs[oi].V.astype(np.float64)
        m = ((V - at) ** 2).sum(1) <= 0.006 ** 2
        if m.sum() < 4:
            return 0.0025, 0.0
        d = (V[m] - at) @ n
        return float(min(0.006, max(0.001, d.max() - d.min()))), float(0.5 * (d.max() + d.min()))

    def divide_sheet(self, a):
        W = self.W
        s, line = a["Structure"], a.get("Line")
        oi = self.by_name[s]
        pts = self.seam_points(oi, line or "")
        if pts is None or len(pts) < 2:
            return "divide_sheet %s along '%s': no such line in the scene (the plan would fail or pass it)" % (s, line)
        kind = self.line_kind(oi, line)
        if kind is not None:
            return self.release_line(oi, line, pts, kind)
        base = self.baseline(oi)
        spacing = float(np.linalg.norm(np.diff(pts, axis=0), axis=1).mean())
        # past the line's ends by two point spacings, 2.5 mm at most for a seam line (already 1.5 mm past the rim), 4 mm for another
        ext = min(2 * spacing, 0.0025 if line.startswith("seam_") else 0.004)
        thr, msg, nq = False, "", 0
        self.last_normal = None
        for pas in range(3):
            side = (0.0, 0.0015, -0.0015)[pas]
            bsp = []
            for k in range(len(pts)):
                pw = pts[k]
                dk = pts[min(k + 1, len(pts) - 1)] - pts[max(k - 1, 0)]
                if float(dk @ dk) < 1e-10:
                    bsp.append(pw)
                    continue
                nk = self.sheet_normal(oi, pw, dk)
                bsp.append(pw if self.normal_fell else self.snap_along(oi, pw, nk, pas > 0))
            for k in range(len(pts) - 1):
                p0, p1 = bsp[k].copy(), bsp[k + 1].copy()
                if float(((p1 - p0) ** 2).sum()) < 1e-10:
                    continue
                n = self.sheet_normal(oi, (p0 + p1) / 2, p1 - p0)
                thick, mid = 0.0025, 0.0
                if not self.normal_fell:
                    thick, mid = self.thickness(oi, (p0 + p1) / 2, n)
                    if pas > 0:
                        mid = 0.0
                p0, p1 = p0 + n * mid, p1 + n * mid
                hd = thick + 0.001
                if side != 0.0:
                    acr = np.cross(n, p1 - p0)
                    acr /= max(np.linalg.norm(acr), 1e-12)
                    p0, p1 = p0 + acr * side, p1 + acr * side
                sd = (p1 - p0) / np.linalg.norm(p1 - p0)
                if k == 0:
                    p0 = p0 - sd * ext
                if k + 2 == len(pts):
                    p1 = p1 + sd * ext
                if k > 0:
                    p0 = p0 - sd * 0.0005
                if k + 2 < len(pts):
                    p1 = p1 + sd * 0.0005
                for q in range(2):
                    qa, qb = p0 + (p1 - p0) * (q * 0.5), p0 + (p1 - p0) * ((q + 1) * 0.5)
                    if q > 0:
                        qa = qa - sd * 0.0005
                    if q < 1:
                        qb = qb + sd * 0.0005
                    self.cut(oi, qa - n * hd, qa + n * hd, qb - n * hd, qb + n * hd, "%s %s" % (s, line))
                    nq += 1
            thr, msg = self.through(oi, base)
            if thr:
                break
        if thr:
            self.divided.add(s)
        return "divide_sheet %s along '%s' (free cut, %d quads, pass %d): %s: %s" % (s, line, nq, pas + 1, msg, "through" if thr else "NOT through")

    def release_line(self, oi, line, pts, kind):
        W = self.W
        s = W.data[oi]["tissue"]
        radius = 0.0
        for k in range(0, len(pts), max(1, len(pts) // 8)):
            dr = pts[min(k + 1, len(pts) - 1)] - pts[max(k - 1, 0)]
            if np.linalg.norm(dr) < 1e-9:
                continue
            radius = max(radius, self.half_width(oi, pts[k], dr / np.linalg.norm(dr), 0.003))
        radius += 0.001
        if kind == "join":
            other = self.by_name.get(line[5:])
            if other is None:
                return "divide_sheet %s along '%s': names no world tissue" % (s, line)
            b = self.regs.joins_along(oi, other, pts, radius, True)
            return "divide_sheet %s along '%s' (join line, radius %.1f mm): %d joins to %s let go" % (s, line, radius * 1e3, b, line[5:])
        b = 0
        for k in range(len(pts) - 1):
            b += self.regs.glue_along(oi, pts[k], pts[k + 1], radius, True, True)
        return "divide_sheet %s along '%s' (glue line, radius %.1f mm): %d glue blocks let go" % (s, line, radius * 1e3, b)

    def dissect_off(self, a):
        W = self.W
        s = a["Structure"]
        oi = self.by_name[s]
        ln = W.data[oi]["line"]
        sh0, sh1 = float(a.get("Share", 0)), float(a.get("ShareTo", 1))
        if len(ln) < 2:
            # an organ's structure line is not saved in the scene: a pass over the whole line (Share 0 to 1) lets go of all its glue
            if min(sh0, sh1) <= 0.001 and max(sh0, sh1) >= 0.999:
                before = self.regs.glue_left(oi)
                P = W.organs[oi].V.astype(np.float64)
                c = P.mean(0)
                broke = self.regs.glue_along(oi, c, c + np.array([0.0, 0.0, 1e-6]), 10.0, False, True)
                return "dissect_off %s (whole line; its line is not in the scene, so all its glue is let go): %d glue blocks let go, %d left of %d" % (s, broke, self.regs.glue_left(oi), before)
            return "dissect_off %s: no line in the scene and a part of the line only: not modelled" % s
        sh0, sh1 = float(a.get("Share", 0)), float(a.get("ShareTo", 1))
        n = max(1, min(40, int(a.get("Strokes", 8))))
        before = self.regs.glue_left(oi)
        broke = 0
        for i in range(n):
            t0, t1 = sh0 + (sh1 - sh0) * i / n, sh0 + (sh1 - sh0) * (i + 1) / n
            ra, d0 = self.line_pt(oi, t0)
            rb, d1 = self.line_pt(oi, t1)
            hw = max(self.half_width(oi, ra, d0, 0.008), self.half_width(oi, rb, d1, 0.008))
            broke += self.regs.glue_along(oi, ra, rb, hw + 0.008, False, True)
        return "dissect_off %s (%d strokes): %d glue blocks let go, %d left of %d" % (s, n, broke, self.regs.glue_left(oi), before)

    # ------------------------------------------------------------ the bag
    def bag_step(self, a):
        W, R = self.W, self.regs
        s = a["Structure"]
        oi = self.by_name[s]
        bagged, cp, cn = R.bag(oi)
        torn, joins = R.tears(bagged)
        by_stay, by_pair, blocks = {}, {}, []
        for r, mm in torn:
            spec = sorted({W.data[int(o)]["tissue"] for o in R.org[mm[bagged[mm] & R.isdata[mm]]]})
            stay = sorted({W.data[int(o)]["tissue"] for o in R.org[mm[~bagged[mm] & R.isdata[mm]]]})
            for t in stay:
                by_stay[t] = by_stay.get(t, 0) + 1
                for sp in spec:
                    by_pair[(t, sp)] = by_pair.get((t, sp), 0) + 1
            if len(blocks) < getattr(self.opts, "bag_detail", 12):
                blocks.append(self.block_detail(r, mm, bagged, spec, stay))
        return dict(tears=len(torn), joins=joins, allowed=BAG_ALLOWED, by_tissue=by_stay,
                    by_pair=[dict(stays=k[0], specimen=k[1], blocks=v) for k, v in sorted(by_pair.items(), key=lambda kv: -kv[1])],
                    crumbs=dict(pieces=cp, particles=cn), blocks=blocks, bagged=int(bagged.sum()))

    def block_detail(self, r, mm, bagged, spec, stay):
        """What the planner asked for each torn block: lattice, the sheet's particles' distance from the nearest seam quad's plane and side,
        the other tissue's particles' distance from the sheet's surface, and whether any seam quad passes through the block."""
        W, R = self.W, self.regs
        kind = int(R.KIND[r])
        lat = ("fine", "coarse", "bridge")[kind]
        P = R.pos[mm]
        org = R.org[mm]
        det = dict(region=int(r), lattice=lat, specimen=spec, staying=stay, members=len(mm),
                   centre=[round(float(x), 4) for x in P.mean(0)])
        sheets = [int(o) for o in np.unique(org) if o < W.B and W.data[int(o)]["kind"] == "sheet"]
        det["sheets"] = []
        for sh in sheets:
            sp = P[org == sh]
            quads = R.quads.get(sh, [])
            rec = dict(sheet=W.data[sh]["tissue"], particles=int(len(sp)), staying=bool(not bagged[mm[org == sh]].all()),
                       specimen_side=int(bagged[mm[org == sh]].sum()))
            if quads:
                best = None
                for lab, B0, T0, B1, T1 in quads:
                    n = np.cross(T1 - B0, T0 - B1)
                    nl = np.linalg.norm(n)
                    if nl < 1e-12:
                        continue
                    n = n / nl
                    c = (B0 + T0 + B1 + T1) / 4
                    dist = np.minimum(_tri_dist(sp, B0, T0, T1), _tri_dist(sp, B0, T1, B1))
                    sg = (sp - c) @ n
                    if best is None:
                        best = [dist.copy(), sg.copy(), [lab] * len(sp)]
                    else:
                        better = dist < best[0]
                        best[0] = np.where(better, dist, best[0])
                        best[1] = np.where(better, sg, best[1])
                        best[2] = [lab if b else o for b, o, lab in zip(better, best[2], [lab] * len(sp))]
                rec["nearest_quad_mm"] = [round(float(best[0].min() * 1e3), 2), round(float(np.median(best[0]) * 1e3), 2), round(float(best[0].max() * 1e3), 2)]
                rec["plane_dist_mm"] = [round(float(best[1].min() * 1e3), 2), round(float(best[1].max() * 1e3), 2)]
                rec["sides"] = dict(positive=int((best[1] > 0).sum()), negative=int((best[1] <= 0).sum()))
                rec["nearest_seam"] = sorted(set(best[2]))
            else:
                rec["nearest_quad_mm"] = None
            # the other tissues' particles: their distance from this sheet's surface
            V, T = W.organs[sh].V.astype(np.float64), W.organs[sh].T
            others = {}
            for o in np.unique(org):
                if int(o) == sh or int(o) >= W.B:
                    continue
                op = P[org == o]
                dmin = np.full(len(op), np.inf)
                sel = np.flatnonzero((np.abs(V - op.mean(0)) < 0.02).all(1))
                tri = T[np.isin(T[:, 0], sel) | np.isin(T[:, 1], sel) | np.isin(T[:, 2], sel)]
                if len(tri) == 0:
                    sel = np.argsort(np.linalg.norm(V - op.mean(0), axis=1))[:300]
                    tri = T[np.isin(T[:, 0], sel) | np.isin(T[:, 1], sel) | np.isin(T[:, 2], sel)]
                for t in tri[:600]:
                    dmin = np.minimum(dmin, _tri_dist(op, V[t[0]], V[t[1]], V[t[2]]))
                others[W.data[int(o)]["tissue"]] = [round(float(dmin.min() * 1e3), 2), round(float(np.median(dmin) * 1e3), 2), round(float(dmin.max() * 1e3), 2)]
            rec["other_tissues_from_sheet_surface_mm"] = others
            det["sheets"].append(rec)
        # does any seam quad of any sheet pass through the block's extent
        if kind == 2:
            lo, hi = P.min(0) - 0.0005, P.max(0) + 0.0005
        else:
            bx, by, bz, cl = (int(x) for x in R.BKEY[r])
            if kind == 0:
                sp, o0 = W.hf, W.forigin.astype(np.float64)
            else:
                sp, o0 = W.h, W.origin.astype(np.float64)
            lo = o0 + np.array([bx, by, bz]) * sp - 0.5 * sp
            hi = lo + 4 * sp
        through = []
        for sh, quads in R.quads.items():
            for lab, B0, T0, B1, T1 in quads:
                uu, vv = np.meshgrid(np.linspace(0, 1, 14), np.linspace(0, 1, 14))
                pts = (B0[None, None] * ((1 - uu) * (1 - vv))[..., None] + T0[None, None] * ((1 - uu) * vv)[..., None]
                       + B1[None, None] * (uu * (1 - vv))[..., None] + T1[None, None] * (uu * vv)[..., None]).reshape(-1, 3)
                if ((pts >= lo) & (pts <= hi)).all(1).any():
                    through.append(lab)
        det["seam_quads_through_block"] = sorted(set(through))
        return det


# ================================================================== checks

def run_checks(res, opts):
    fails = []
    organs, B = res["organs"], res["B"]
    for name, p in res["pieces"].items():
        o = next(x for x in organs[:B] if x.name == name)
        if o.data["kind"] == "tube" and len(p["big"]) > 1:
            fails.append("tube '%s' is in %d pieces of >= %d particles: %s" % (o.data["tissue"], len(p["big"]), MIN_PIECE, p["big"][:6]))
    for a, b in res["undeclared_joins"]:
        fails.append("undeclared join between data tissues '%s' and '%s' (kept blocks shared, neither names the other)" % (a, b))
    if res["joins_outside_junction_n"]:
        j = res["joins_outside_junction"][0]
        fails.append("%d join nodes outside their declared junction, e.g. '%s' against '%s' at %s" % (res["joins_outside_junction_n"], j["a"], j["b"], [round(x, 4) for x in j["at"]]))
    for j in (res["joins"] if getattr(opts, "free_side_fails", False) else []):
        if j.get("sheet_free_side_joined"):
            fails.append("%d joined particles of the sheet in '%s' + '%s' lie on the free side of its seam (the strip would stay held)" % (j["sheet_free_side_joined"], j["a"], j["b"]))
    bg = res.get("bag")
    if getattr(opts, "bag_fails", False) and bg and bg.get("tears") is not None and bg["tears"] > bg["allowed"]:
        fails.append("the bag would tear %d blocks between the specimen and tissue that stays (allowed %d): %s" % (
            bg["tears"], bg["allowed"], ", ".join("%s by %d" % kv for kv in sorted(bg["by_tissue"].items(), key=lambda kv: -kv[1]))))
    for oi in range(B):
        d = organs[oi].data
        if d is not None and d["kind"] == "sheet" and d.get("narrow") and len(d["pinned"]) == 0:
            tot = sum(g["blocks"] for g in res["glue"] if g["tissue"] == organs[oi].name)
            if tot == 0:
                fails.append("narrow sheet '%s' floats: no pins and no glue to its far part (its Bed)" % d["tissue"])
    res["bed_zero"] = []
    for oi in range(B):
        d = organs[oi].data
        if d is None or organs[oi].fine or not d["bed"] or not d.get("bed_set", True):
            continue
        parts = []
        for pat in d["bed"]:
            blocks = sum(g["blocks"] for g in res["glue"] if g["tissue"] == organs[oi].name and bed_matches(g["static"], pat))
            inworld = any(bed_matches(organs[si].name, pat) for si in range(B, len(organs)))
            parts.append((pat, blocks, inworld))
        why = lambda inworld: "it is in the world but does not touch the tissue" if inworld else "no static organ of the world is named so (add it to -organs; a Bed part must be a mesh of the scene's OrganGive)"
        if sum(b for _, b, _ in parts) == 0:
            # a declared bed with no glue at all: nothing to release, nothing for the bag to tear (a false pass)
            fails.append("'%s' declares a Bed (%s) but is glued to none of it: %s" % (d["tissue"], ", ".join(p for p, _, _ in parts), "; ".join("%s: %s" % (p, why(w)) for p, _, w in parts)))
        else:
            # some parts of a declared list (the liver's other segments) may lie off the organ: reported, not a failure
            res["bed_zero"] += ["'%s' Bed part %s: 0 glue blocks (%s)" % (d["tissue"], p, why(w)) for p, b, w in parts if b == 0]
    for t, f in res["fused"].items():
        if getattr(opts, "fused_fails", False) and f.get("checked") and f["fused_points"] > 0:
            fails.append("sheet '%s' is fused: %d points far apart along the surface lie %.2f mm apart in space" % (t, f["fused_points"], f["closest_mm"]))
    for spec in opts.divide:
        tube, _, sh = spec.partition(":")
        share = float(sh)
        o = next((x for x in organs[:B] if x.data["tissue"] == tube), None)
        if o is None or o.data["kind"] != "tube":
            fails.append("--divide %s: no such tube" % spec)
            continue
        end_static = o.data.get("end_at_static", not o.data["joined_to"])
        past = 0
        for g in res["glue"]:
            if g["tissue"] == o.name and "arc_nodes" in g:
                arc = np.array(g["arc_nodes"])
                anchor = (1 - arc) if end_static else arc
                past += int((anchor > share).sum())
        if past:
            fails.append("tube '%s': %d glued particles on its specimen side, past the divide at %.2f (share from its %s)" % (tube, past, share, "EndAt end" if end_static else "first line point"))
    return fails


def report(res, scene_name, args_src, notes, fails, opts):
    organs, B = res["organs"], res["B"]
    L = []
    L.append("world build check: %s (%s)" % (scene_name, args_src))
    c = res["coarse"]
    L.append("coarse lattice %.1f mm, %s cells; %s" % (c["spacing_mm"], "x".join(map(str, c["dims"])),
             ("fine %.2f mm, %s" % (res["fine"]["spacing_mm"], "x".join(map(str, res["fine"]["dims"]))) if "fine" in res else "no fine lattice")))
    if "lining_cells" in res:
        L.append("the wall's lining: %d coarse cells (class of its own; a block whose first cell is the lining's is no glue block)" % res["lining_cells"])
    for n in notes:
        L.append("note: " + n)
    L.append("fine fill order (tube, sheet, organ; then index):")
    for f in res.get("fill", []):
        L.append("  %-28s %-5s fill %6d, %5d already taken, %6d cells" % (f["tissue"], f["rank"], f["fill_cells"], f["taken_before"], f["cells"]))
    L.append("pieces per tissue (on its own blocks; pieces under %d particles in brackets):" % MIN_PIECE)
    for name, p in res["pieces"].items():
        small = [s for s in p["pieces"] if s < MIN_PIECE]
        L.append("  %-28s %6d particles, %d piece(s) >= %d: %s%s" % (name, p["particles"], len(p["big"]), MIN_PIECE, p["big"][:6],
                 ("  [%d small: %s]" % (len(small), small[:6])) if small else ""))
    L.append("joins between data tissues (blocks kept / dropped as contact only; share = arc from the tube's first line point, as the world logs it):")
    if not res["joins"]:
        L.append("  none")
    for j in res.get("joins", []):
        sh = "; ".join("%s at %.2f..%.2f (from its end %.2f..%.2f)" % (k, v[0], v[1], 1 - v[1], 1 - v[0]) for k, v in j["shares"].items())
        fs = j.get("sheet_free_side_joined")
        L.append("  %s + %s: %d kept, %d dropped (%s)%s%s" % (j["a"], j["b"], j["kept"], j["dropped"], "declared" if j["declared"] else "NOT declared", ("; " + sh) if sh else "",
                 (("; sheet seam: %s%s" % (j["seam_kind"], (" (NARROW sheet: no pins, glued to its Bed%s)" % ("; dividing its seam releases these %d kept joins" % j["kept"] if j["seam_kind"] == "join" else "")) if j.get("sheet_narrow") else "")) if j.get("seam_kind") else "") +
                 (("; sheet particles joined on the free side of its seam: %d" % fs) if fs is not None else "")))
    L.append("glue (blocks that hold a data tissue and a static organ):")
    if not res["glue"]:
        L.append("  none")
    for g in res["glue"]:
        s = ""
        if "arc_share" in g:
            a = g["arc_share"]
            s = "; fine particles at share %.2f..%.2f from the line start, %.2f..%.2f from its end" % (a[0], a[1], 1 - a[1], 1 - a[0])
        L.append("  %-26s -> %-34s %4d blocks%s" % (g["tissue"], g["static"], g["blocks"], s))
    for z in res.get("bed_zero", []):
        L.append("  note: " + z)
    if res["left_out"]:
        L.append("  left out (touching, not in the Bed): " + ", ".join("%s->%s %d" % (x["tissue"], x["static"], x["blocks"]) for x in res["left_out"]))
    b = res["bridges"]
    L.append("blocks: mixed %d (%d particles taken), held-back bridges %d, static bridges %d, fine blocks split %d (by pair, not transitive: %d); J2 %s, joins %s"
             % (b["mixed_blocks"], b["mixed_nodes"], b["held_back"], b["static"], b["fine_blocks_split"], res.get("fine_pair_split", 0), "on" if b["j2on"] else "off",
                "named (JoinedTo)" if b["explicit_joins"] else "inferred"))
    su = res.get("slot_use")
    if su:
        L.append("spare slots (4 a particle, after its 8 base blocks): %d particles use any, %d use all 4; dropped for want of one: mixed stage %d, bridge fixed %d, bridge sampled %d%s" % (
            su["used"], su["full"], su["mixed"], su["bridge_fixed"], su["bridge_extra"], "  <-- particles ran out" if su["mixed"] or su["bridge_fixed"] or su["bridge_extra"] else ""))
    L.append("pins:")
    for n, p in res["pins"].items():
        L.append("  %-28s %d points: %d kept (a particle within %.1f mm), %d dropped; %d particles pinned%s" % (
            n, p["points"], p["kept"], p["reach_mm"], p["dropped"], p["pinned_particles"],
            ("; %d within the seam drop reach" % p["pins_within_seam_drop_reach"]) if "pins_within_seam_drop_reach" in p else ""))
    if not res["pins"]:
        L.append("  none")
    L.append("sheets:")
    for t, f in res["fused"].items():
        L.append("  %-28s %s" % (t, ("grid %dx%d, %d fused points%s" % (f["rows"], f["cols"], f["fused_points"], (" (closest %.2f mm)" % f["closest_mm"]) if f["closest_mm"] else "")) if f.get("checked") else f["why"]))
    bg = res.get("bag")
    if bg:
        L.append("bag dry run (REST POSITIONS ONLY: nothing moves; the cuts are where the plan aims at rest, %.0f s):" % bg.get("seconds", 0))
        for s in bg["steps"]:
            L.append("  " + s)
        if bg.get("tears") is not None:
            L.append("  bagged %d particles; crumbs %d pieces (%d particles); blocks joining the specimen to anything that stays: %d" % (
                bg["bagged"], bg["crumbs"]["pieces"], bg["crumbs"]["particles"], bg["joins"]))
            L.append("  TEARS: %d blocks (allowed %d)" % (bg["tears"], bg["allowed"]))
            for pr in bg["by_pair"]:
                L.append("    stays %-26s specimen %-26s %3d blocks" % (pr["stays"], pr["specimen"], pr["blocks"]))
            for i, b in enumerate(bg["blocks"][:getattr(opts, "bag_detail", 12)]):
                L.append("    block %d: %s lattice, %d members, at %s; specimen %s, stays %s; a seam quad passes through its extent: %s" % (
                    i + 1, b["lattice"], b["members"], b["centre"], "+".join(b["specimen"]), "+".join(b["staying"]),
                    ", ".join(b["seam_quads_through_block"]) or "none"))
                for sh in b["sheets"]:
                    L.append("       sheet %s: %d particles (%d on the specimen side); nearest cut quad %s mm (min/median/max), plane distance %s mm, sides %s %s" % (
                        sh["sheet"], sh["particles"], sh["specimen_side"], sh.get("nearest_quad_mm"), sh.get("plane_dist_mm"), sh.get("sides"), sh.get("nearest_seam", "")))
                    for o, dd in sh["other_tissues_from_sheet_surface_mm"].items():
                        L.append("         %s particles from the sheet's surface (min/median/max): %s mm" % (o, dd))
    if res.get("bag_error"):
        L.append("bag dry run error: " + res["bag_error"])
    L.append("time %.1f s (coarse fill %.1f s, fills %.1f s)" % (res["timing"]["total_s"], res["timing"]["coarse_fill_s"], res["timing"]["fill_s"]))
    if fails:
        L.append("FAIL")
        for f in fails:
            L.append("  - " + f)
    else:
        L.append("ok")
    return "\n".join(L)


def jsonable(res, scene_name, args_src, notes, fails):
    out = {k: v for k, v in res.items() if k not in ("organs", "B", "world", "bag_error")}
    out["scene"] = scene_name
    out["args"] = args_src
    out["notes"] = notes
    out["failures"] = fails
    out["ok"] = not fails
    for g in out["glue"]:
        g.pop("arc_nodes", None)
    return out


# ================================================================== driver

def procedure_divides(key):
    """TUBE:SHARE for each divide step of the case's procedure.json (the share counts from the tube's anchor)."""
    p = os.path.join(CASES, key or "", "procedure.json")
    if not key or not os.path.exists(p):
        return []
    out = []
    with open(p, encoding="utf-8") as fh:
        for st in json.load(fh).get("Steps", []):
            for a in st.get("Actions", []):
                if a.get("Verb") == "divide" and "Share" in a and a.get("Structure"):
                    out.append("%s:%s" % (a["Structure"], a["Share"]))
    return out


class CannotCheck(Exception):
    """The scene or its assets cannot be read now (exit 2, not a check failure)."""


def preflight(project, path, ignore_lock=False):
    if not os.path.exists(path):
        raise CannotCheck("scene not found: " + path)
    import glob
    name = os.path.basename(os.path.normpath(project)).lower()
    for f in ([] if ignore_lock else glob.glob(os.path.join(r"C:\Users\jeffr\SurgeoTest", "pc_busy_*.txt"))):
        try:
            with open(f, encoding="utf-8", errors="ignore") as fh:
                if name in fh.read().lower():
                    raise CannotCheck("a build or run is in progress on this project (%s)" % f)
        except OSError:
            pass
    st = os.path.getmtime(path)
    wd = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(path))), "Generated", os.path.splitext(os.path.basename(path))[0], "World")
    newer = [fn for fn in (os.listdir(wd) if os.path.isdir(wd) else []) if fn.endswith(".asset") and os.path.getmtime(os.path.join(wd, fn)) > st + 2]
    if newer:
        raise CannotCheck("World assets newer than the scene (a rebuild in progress?): " + ", ".join(newer[:4]))


def find_project(scene_name, opts):
    cands = [opts.project, os.environ.get("SURGEO_WORLD_PROJECT"), ROOT, os.path.join(os.path.dirname(ROOT), "Surgeo-world")]
    for c in cands:
        if c and os.path.exists(os.path.join(c, "Assets", "Surgeo", "Scenes", scene_name + ".unity")):
            return os.path.abspath(c)
    raise SystemExit("scene %s.unity not found under any of: %s" % (scene_name, [c for c in cands if c]))


def check_scene(target, opts):
    notes = []
    if target.endswith(".unity"):
        scene_name = os.path.basename(target)[:-6]
    elif target.startswith("FullBodyLapData_"):
        scene_name = target
    else:
        scene_name = "FullBodyLapData_%s%s" % (target, ("_CT_" + opts.patient) if opts.patient else "")
    m = re.match(r"FullBodyLapData_([A-Za-z0-9_]+?)(?:_CT_(.*))?$", scene_name)
    case_key, patient = (m.group(1), m.group(2)) if m else (None, None)
    project = find_project(scene_name, opts) if not target.endswith(".unity") else opts.project or os.path.abspath(os.path.join(os.path.dirname(target), "..", ".."))
    path = target if target.endswith(".unity") else os.path.join(project, "Assets", "Surgeo", "Scenes", scene_name + ".unity")
    preflight(project, path, getattr(opts, "ignore_lock", False))
    case = load_case(case_key)
    flags, src = read_args(project, scene_name, case_key, patient)
    args = Args(flags)
    scene = load_unity_scene(path, project, getattr(opts, "raw_frame", False))
    stale = [t["tissue"] for t in scene["tissues"] if not t["bed_set"]]
    if stale and not opts.as_scene:
        derive_tissue_fields(scene["tissues"], scene["statics"], case, project, notes)
        notes.append("the scene predates Kind/Bed/BedSet/JoinedTo/GlueReach (%s): derived as the builder writes them from case.json (--as-scene reads the scene as saved)" % ", ".join(stale))
    elif stale:
        notes.append("--as-scene: BedSet is false for %s; the world glues them to everything they touch and joins wherever tissues touch" % ", ".join(stale))
    if getattr(opts, "main_bed", False) and (case or {}).get("Bed"):
        # a scene built before the builder wrote the case's Bed into the main tissue: set it as the builder now does (the list as given, no liver rule)
        for t in scene["tissues"]:
            if t["main"]:
                ids = [x for x in case["Bed"]]
                t["bed"] = list(dict.fromkeys(list(t["bed"]) + ids))
                t["bed_set"] = True
                notes.append("--main-bed: the main tissue '%s' gets the case's Bed %s as its explicit Bed" % (t["tissue"], ", ".join(ids)))
    res = build_world(scene, args, case, opts, notes)
    if not opts.divide:
        opts.divide = procedure_divides(case_key)
        if opts.divide:
            notes.append("divides from procedure.json: " + ", ".join(opts.divide))
    if not getattr(opts, "no_bag", False):
        t1 = time.time()
        try:
            dr = DryRun(res["world"], case_key, opts, notes)
            res["bag"] = dr.run(notes)
            res["bag"]["seconds"] = round(time.time() - t1, 1)
        except CannotCheck:
            raise
        except Exception as e:
            import traceback
            notes.append("the bag dry run could not run: %s" % e)
            res["bag_error"] = traceback.format_exc()
    fails = run_checks(res, opts)
    return res, scene_name, src, notes, fails


# ================================================================== selftest

def _cyl(p0, p1, r, n_ring=16, n_len=None, hh=0.0005):
    """A closed cylinder mesh from p0 to p1 (V float32, T int64)."""
    p0, p1 = np.asarray(p0, float), np.asarray(p1, float)
    ax = p1 - p0
    L = np.linalg.norm(ax)
    ax /= L
    u = np.cross(ax, [0.31, 0.57, 0.77])
    u /= np.linalg.norm(u)
    v = np.cross(ax, u)
    n_len = n_len or max(2, int(L / (2 * hh)))
    V = []
    for i in range(n_len + 1):
        c = p0 + ax * (L * i / n_len)
        for k in range(n_ring):
            a = 2 * math.pi * k / n_ring
            V.append(c + r * (math.cos(a) * u + math.sin(a) * v))
    T = []
    for i in range(n_len):
        for k in range(n_ring):
            a, b = i * n_ring + k, i * n_ring + (k + 1) % n_ring
            c, d = a + n_ring, b + n_ring
            T += [[a, c, b], [b, c, d]]
    c0, c1 = len(V), len(V) + 1
    V.append(p0)
    V.append(p1)
    for k in range(n_ring):
        T.append([c0, k, (k + 1) % n_ring])
        a = n_len * n_ring + k
        T.append([c1, n_len * n_ring + (k + 1) % n_ring, a])
    return np.array(V, np.float32), np.array(T, np.int64)


def _box(lo, hi, step):
    """A closed box mesh from lo to hi, each face on a grid of about step."""
    lo, hi = np.asarray(lo, float), np.asarray(hi, float)
    n = np.maximum(1, np.ceil((hi - lo) / step).astype(int))
    V, T = [], []
    for ax in range(3):
        b, c = (ax + 1) % 3, (ax + 2) % 3
        for side in (0, 1):
            base = len(V)
            for i in range(n[b] + 1):
                for j in range(n[c] + 1):
                    p = np.zeros(3)
                    p[ax] = hi[ax] if side else lo[ax]
                    p[b] = lo[b] + (hi[b] - lo[b]) * i / n[b]
                    p[c] = lo[c] + (hi[c] - lo[c]) * j / n[c]
                    V.append(p)
            for i in range(n[b]):
                for j in range(n[c]):
                    a = base + i * (n[c] + 1) + j
                    b_, c_, d = a + 1, a + n[c] + 1, a + n[c] + 2
                    tri = [[a, b_, d], [a, d, c_]]
                    if side == (ax != 1):
                        tri = [[a, d, b_], [a, c_, d]]
                    T += tri
    return np.array(V, np.float32), np.array(T, np.int64)


def _tissue(name, kind, V, T, **kw):
    d = dict(name=name, tissue=name, main=False, fine=kind in ("tube", "sheet"), kind=kind, bed=[], bed_set=True, glue_reach=0.0,
             joined_to=[], pinned=np.zeros((0, 3)), pin_radius=0.003, line=np.zeros((0, 3)), touches=[], seam_names=[],
             seam_flat=np.zeros((0, 3)), seam_counts=[], line_counts=[], seam_kinds=[], narrow=False, line_kinds=[], V=V, T=T)
    d.update(kw)
    return d


def selftest():
    """A tiny synthetic case, in memory (no Unity files): a static organ box S, a main organ box O, tubes of 22 mm and 16 mm, a folded and
    a flat sheet grid. Checks the rules the world's checks rest on, and that each failure the checker reports does fail."""
    ok = True

    def check(name, cond, detail=""):
        nonlocal ok
        print("  %-70s %s%s" % (name, "ok" if cond else "FAIL", (" (" + detail + ")") if detail else ""))
        ok = ok and bool(cond)

    class O:
        divide = []
        patient = None
        project = None
        as_scene = False
        fused_fails = True

    def run(tissues, statics, divide=(), more="none"):
        args = Args(merge_flags(parse_flags(("-surgeo-dissect-world 2 -surgeo-dissect-world-fine 4 -surgeo-dissect-world-organs STAT -surgeo-dissect-world-more " + more).split())))
        sc = dict(tissues=tissues, statics=[dict(name=n, loader=(lambda v=v: v)) for n, v in statics])
        res = build_world(sc, args, None, O, [])
        O.divide = list(divide)
        return res, run_checks(res, O)

    def joins_of(res, a, b):
        return [x for x in res["joins"] if {x["a"], x["b"]} == {a, b}]

    # ---- A: a tube lying along a static organ's end, glued only near its EndAt (GlueReach), far from the main organ
    print("selftest A: a Root-free tube attached at one end to a static organ")
    stat = ("FJ1 STAT organ", _box([0, 0, 0], [0.010, 0.020, 0.020], 0.004))
    org = _tissue("organ", "organ", *_box([0.0, 0.040, 0.0], [0.020, 0.060, 0.020], 0.004), main=True, fine=False)
    tv, tt = _cyl([0.008, 0.010, 0.010], [0.030, 0.010, 0.010], 0.0025)
    line = np.stack([np.linspace(0.030, 0.008, 12), np.full(12, 0.01), np.full(12, 0.01)], 1)       # the line runs tip to base; its end is at the static organ
    tube = _tissue("tube", "tube", tv, tt, line=line, bed=["FJ1"], glue_reach=0.003, end_at_static=True)
    res, fails = run([org, tube], [stat])
    p = res["pieces"]["tube"]
    check("the tube is one piece", len(p["big"]) == 1 and p["big"][0] > 300, str(p["big"][:3]))
    check("the fill lists the tube as a tube", res["fill"][0]["rank"] == "tube")
    g = [x for x in res["glue"] if x["tissue"] == "tube"]
    check("the tube is glued to its Bed organ", bool(g) and g[0]["blocks"] > 0, str([(x["static"], x["blocks"]) for x in g]))
    fe = (1 - np.array(g[0]["arc_nodes"])) if g and "arc_nodes" in g[0] else np.array([1.0])
    check("the glue lies within 4 mm + a cell of the end (share from the end < 0.30)", fe.max() < 0.30, "max %.2f" % fe.max())
    check("no failure without a divide", not fails, "; ".join(fails))
    check("a divide at 0.45 from the end: no glue past it", not run([org, tube], [stat], ["tube:0.45"])[1])
    check("a divide at 0.02 from the end: the glue past it fails", any("past the divide" in f for f in run([org, tube], [stat], ["tube:0.02"])[1]))
    nobed = _tissue("tube", "tube", tv, tt, line=line, bed=[], glue_reach=0.0)
    res2, _ = run([org, nobed], [stat])
    check("a tube with no Bed only collides: no glue", not [x for x in res2["glue"] if x["tissue"] == "tube"])

    # ---- B: a tube that ends in an organ, declared; and the same one not declared
    print("selftest B: a tube ending in an organ (declared, then not)")
    org = _tissue("organ", "organ", *_box([0.020, 0.0, 0.0], [0.036, 0.020, 0.020], 0.004), main=True, fine=False)
    tv, tt = _cyl([0.034, 0.010, 0.010], [0.050, 0.010, 0.010], 0.0025)
    line = np.stack([np.linspace(0.050, 0.034, 9), np.full(9, 0.01), np.full(9, 0.01)], 1)       # first point at the free end, last at the organ
    for declared in (True, False):
        tube = _tissue("tube", "tube", tv, tt, line=line, joined_to=["organ"] if declared else [], glue_reach=0.0)
        other = _tissue("far", "organ", *_box([0.0, 0.040, 0.0], [0.010, 0.050, 0.010], 0.004), fine=False, joined_to=["organ"])
        res, fails = run([org, tube, other], [stat])
        j = joins_of(res, "tube", "organ")
        kept = j[0]["kept"] if j else 0
        if declared:
            sh = j[0]["shares"].get("tube", [0, 0]) if j else [0, 0]
            check("declared: kept near the end", kept > 0 and sh[0] >= 1 - 0.0075 / 0.016, "kept %d, share from %.2f" % (kept, sh[0]))
            check("declared: nothing to fail", not fails, "; ".join(fails))
        else:
            check("not declared: nothing kept, the pair only collides", kept == 0, "kept %d" % kept)
    # ---- G: the bag dry run on a small cut: a pinned tube joined to the organ, bagged undivided, then divided and bagged
    print("selftest bag: the offline bag, undivided and divided")
    org = _tissue("organ", "organ", *_box([0.020, 0.0, 0.0], [0.036, 0.020, 0.020], 0.004), main=True, fine=False)
    tv, tt = _cyl([0.034, 0.010, 0.010], [0.050, 0.010, 0.010], 0.0025)
    line = np.stack([np.linspace(0.050, 0.034, 9), np.full(9, 0.01), np.full(9, 0.01)], 1)
    tube = _tissue("tube", "tube", tv, tt, line=line, joined_to=["organ"], pinned=np.array([[0.0505, 0.01, 0.01]]), pin_radius=0.003)
    args = Args(merge_flags(parse_flags("-surgeo-dissect-world 2 -surgeo-dissect-world-fine 4 -surgeo-dissect-world-organs STAT -surgeo-dissect-world-more none".split())))
    sc = dict(tissues=[org, tube], statics=[dict(name=n, loader=(lambda v=v: v)) for n, v in [stat]])
    res = build_world(sc, args, None, O, [])
    dr = DryRun(res["world"], None, O, [])
    undivided = dr.bag_step({"Structure": "organ"})
    check("bagged undivided: the pinned tube stays and shares blocks with the specimen", undivided["tears"] > 0, "%d tears" % undivided["tears"])
    check("the tears are by the tube", set(undivided["by_tissue"]) == {"tube"}, str(undivided["by_tissue"]))
    dr = DryRun(res["world"], None, O, [])
    msg = dr.divide_tube({"Structure": "tube", "Share": 0.5})
    check("a divide at half way parts the tube into two pieces", "through" in msg and "NOT" not in msg, msg)
    divided = dr.bag_step({"Structure": "organ"})
    check("bagged after the divide: nothing torn (the root piece shares no block with the specimen)", divided["tears"] == 0, "%d tears" % divided["tears"])
    check("the tube's far half and the organ went into the bag", divided["bagged"] > undivided["bagged"])
    print("selftest C: the failures the checker reports")
    fake = dict(organs=res["organs"], B=res["B"], pieces={"tube": dict(big=[400, 90])}, undeclared_joins=[("a", "b")], joins_outside_junction_n=2,
                joins_outside_junction=[dict(a="a", b="b", at=[0.0, 0.0, 0.0])], fused={"sheet": dict(checked=True, fused_points=3, closest_mm=1.0)}, glue=[])
    f = run_checks(fake, O)
    check("two pieces of a tube fail", any("2 pieces" in x for x in f))
    check("an undeclared join fails", any("undeclared join" in x for x in f))
    check("a join outside its junction fails", any("outside their declared junction" in x for x in f))
    check("a fused sheet fails", any("is fused" in x for x in f))
    fake["pieces"] = {"tube": dict(pieces=[400, 20], big=[400])}
    check("a 20-particle crumb beside the tube is not a piece", not any("pieces" in x for x in run_checks(dict(fake, undeclared_joins=[], joins_outside_junction_n=0, fused={}), O)))

    # ---- D: the sheet rules
    print("selftest D: a fused and a flat sheet")
    rows, cols, thick = 4, 12, 0.0025
    flat = np.array([[0.001 * c, 0.002 * r, 0.0] for r in range(rows) for c in range(cols)])
    fold = flat.copy()
    for c in range(cols):
        fold[3 * cols + c] = [0.001 * c, 0.0004, 0.0]                  # the last row folds back onto the first
    nf, cf = fused_points(flat, rows, cols, thick)
    nd, cd = fused_points(fold, rows, cols, thick)
    check("a flat grid has no fused points", nf == 0, str(nf))
    shear = np.array([[0.001 * c + 0.0015 * r, 0.001 * r, 0.0] for r in range(rows) for c in range(cols)])
    check("a sheared flat grid has none (the diagonals shorten the path)", fused_points(shear, rows, cols, thick)[0] == 0)
    check("a grid folded onto itself does", nd > 0 and cd < 0.0035, "%d, closest %.2f mm" % (nd, (cd or 0) * 1e3))
    n = rows * cols
    nrm = np.tile([0, 0, 1.0], (n, 1))
    V = np.vstack([fold + nrm * thick / 2, fold - nrm * thick / 2, np.zeros((2 * (2 * (rows - 1) + 2 * (cols - 1)), 3))])
    g = World._slab_grid(V, rows)
    check("the slab's grid and thickness are recovered from its vertices", g is not None and g[2] == cols and np.allclose(g[0], fold, atol=1e-9) and abs(g[3] - thick) < 1e-9)

    # ---- E: geometry
    print("selftest E: components and the voxel fill")
    bids = np.array([[0, 1], [1, 2], [5, 6], [6, 7]] + [[9, 10]] * 60)
    check("components: a 60-node piece and two of 2", World._components(bids) == [60, 2, 2], str(World._components(bids)))
    bv, bt = _box([0.001, 0.001, 0.001], [0.011, 0.011, 0.011], 0.002)
    votes, lo = voxelize(to_cells(bv, np.array([0, 0, 0], np.float32), 0.001), bt, [20, 20, 20])
    check("a 10 mm box on a 1 mm lattice fills 10^3 to 11^3 cells", 1000 <= int((votes >= 2).sum()) <= 1331, str(int((votes >= 2).sum())))

    # ---- F: a Narrow sheet glued to its far part of another class (J3)
    print("selftest F: a Narrow sheet on a class-2 organ")
    stom = ("FJ2 STOMACH organ", _box([0.0, 0.0, 0.0], [0.014, 0.012, 0.014], 0.004))
    sv, st_ = _box([0.002, 0.0105, 0.002], [0.012, 0.0125, 0.012], 0.002)
    main = _tissue("organ", "organ", *_box([0.0, 0.040, 0.0], [0.020, 0.060, 0.020], 0.004), main=True, fine=False)
    for narrow, bed in ((True, ["FJ2"]), (False, ["FJ2"]), (True, [])):
        sheet = _tissue("sheet", "sheet", sv, st_, narrow=narrow, bed=bed)
        res, fails = run([main, sheet], [stat, stom], more="STOMACH*")
        g = [x for x in res["glue"] if x["tissue"] == "sheet" and "STOMACH" in x["static"]]
        tag = "narrow=%s Bed=%s" % (narrow, bed)
        if narrow and bed:
            check(tag + ": glued to the class-2 organ", bool(g) and g[0]["blocks"] > 0, str([(x["static"], x["blocks"]) for x in g]))
            check(tag + ": nothing to fail", not fails, "; ".join(fails))
        elif not narrow:
            check(tag + ": a class-2 organ gets no glue", not g)
        else:
            check(tag + ": no glue, and it floats", not g and any("floats" in x for x in fails), "; ".join(fails))

    # ---- G: an organ's explicit Bed is glued to those parts only
    print("selftest G: an organ with an explicit Bed beside two class-1 parts")
    sa = ("FJ1 STAT a", _box([0.0, 0.0, 0.0], [0.010, 0.020, 0.020], 0.004))
    sb = ("FJ3 STAT b", _box([0.030, 0.0, 0.0], [0.040, 0.020, 0.020], 0.004))
    for bed in (["FJ1"], [], ["FJ1", "FJ9"]):
        org = _tissue("organ", "organ", *_box([0.010, 0.0, 0.0], [0.030, 0.020, 0.020], 0.004), main=True, fine=False, bed=bed)
        res, fails = run([org], [sa, sb])
        gs = {x["static"] for x in res["glue"] if x["tissue"] == "organ"}
        if bed == ["FJ1"]:
            check("Bed FJ1: glued to FJ1 only", gs == {"FJ1 STAT a"}, str(gs))
            check("Bed FJ1: nothing to fail", not fails, "; ".join(fails))
        elif not bed:
            check("no Bed: glued to everything it touches in class 1", gs == {"FJ1 STAT a", "FJ3 STAT b"}, str(gs))
        else:
            check("Bed FJ1 + FJ9: FJ9 is a note, not a failure", not fails and any("FJ9" in z for z in res["bed_zero"]), "; ".join(fails))
    nm = _tissue("other", "organ", *_box([0.010, 0.0, 0.0], [0.030, 0.020, 0.020], 0.004), fine=False)
    mn = _tissue("organ", "organ", *_box([0.0, 0.040, 0.0], [0.020, 0.060, 0.020], 0.004), main=True, fine=False)
    res, fails = run([mn, nm], [sa, sb])
    check("a non-main organ with no Bed glues to nothing", not [x for x in res["glue"] if x["tissue"] == "other"], str(res["glue"]))
    org = _tissue("organ", "organ", *_box([0.010, 0.0, 0.0], [0.030, 0.020, 0.020], 0.004), main=True, fine=False, bed=["FJ9"])
    res, fails = run([org], [sa, sb])
    check("a Bed that gives no glue at all fails naming the part", any("FJ9" in x and "none of it" in x for x in fails), "; ".join(fails))

    # ---- H: two tubes that share fine blocks through a sheet joined to both (J2c): the join is not transitive
    print("selftest H: tube A and tube B joined to a sheet S, not to each other")
    main = _tissue("organ", "organ", *_box([0.0, 0.040, 0.0], [0.020, 0.060, 0.020], 0.004), main=True, fine=False)
    av, at_ = _cyl([0.004, 0.0100, 0.010], [0.024, 0.0100, 0.010], 0.0012)
    bv, bt_ = _cyl([0.004, 0.0112, 0.010], [0.024, 0.0112, 0.010], 0.0012)
    sv, st2 = _box([0.004, 0.0085, 0.0112], [0.024, 0.0127, 0.0126], 0.001)
    lineA = np.stack([np.linspace(0.024, 0.004, 9), np.full(9, 0.0100), np.full(9, 0.010)], 1)
    lineB = np.stack([np.linspace(0.024, 0.004, 9), np.full(9, 0.0112), np.full(9, 0.010)], 1)
    ta = _tissue("A", "tube", av, at_, line=lineA)
    tb = _tissue("B", "tube", bv, bt_, line=lineB)
    ts = _tissue("S", "sheet", sv, st2, joined_to=["A", "B"], touches=["A", "B"])
    res, fails = run([main, ta, tb, ts], [stat])
    W = res["world"] if "world" in res else None
    check("the blocks holding A, B and S are split by pair", res["bridges"]["fine_blocks_split"] > 0 and res.get("fine_pair_split", 0) > 0, "split %s, by pair %s" % (res["bridges"]["fine_blocks_split"], res.get("fine_pair_split")))
    print("selftest %s" % ("ok" if ok else "FAILED"))
    return 0 if ok else 1


def main():
    ap = argparse.ArgumentParser(description="Offline check of what a clean scene's world makes at build.")
    ap.add_argument("target", nargs="?", help="a case name, a scene name or a .unity path")
    ap.add_argument("--patient", help="a CT patient's id (scene FullBodyLapData_<case>_CT_<patient>)")
    ap.add_argument("--project", help="the Unity project that holds the built scene")
    ap.add_argument("--json", action="store_true", help="the result as JSON on stdout")
    ap.add_argument("--divide", action="append", default=[], metavar="TUBE:SHARE", help="a procedure's divide share on a tube: glue on its specimen side past it fails")
    ap.add_argument("--as-scene", action="store_true", help="use the scene's WorldTissue fields as saved (do not derive Bed/JoinedTo/Kind)")
    ap.add_argument("--fused-fails", action="store_true", help="a fused sheet is a failure (default: reported only)")
    ap.add_argument("--ignore-lock", action="store_true", help="check although a pc_busy lock names the project (reads only; assets still must not be newer than the scene)")
    ap.add_argument("--free-side-fails", action="store_true", help="joined sheet particles on the free side of its seam are a failure (default: reported; the side rule is mine, see the report)")
    ap.add_argument("--bag-fails", dest="bag_fails", action="store_true", help="more bag tears than the allowance (10) fail the run (default: reported only)")
    ap.add_argument("--no-bag", dest="no_bag", action="store_true", help="skip the offline bag dry run")
    ap.add_argument("--bag-detail", dest="bag_detail", type=int, default=12, help="how many torn blocks to describe (default 12; 0 none)")
    ap.add_argument("--no-lining", action="store_true", help="leave the wall's lining out of the coarse lattice (the offline experiments did)")
    ap.add_argument("--main-bed", dest="main_bed", action="store_true", help="give the main tissue the case's Bed as its explicit Bed (for a scene built before the builder wrote it)")
    ap.add_argument("--selftest", action="store_true")
    # validation hooks: they replay the offline experiments' simplifications (their lattice origin and frame, the main body's vertex
    # cells only where free, no slot limit on a bridge's fixed particles); see the notes at the top of the report of the appendectomy
    ap.add_argument("--origin", type=lambda s: [float(x) for x in s.split(",")], help=argparse.SUPPRESS)
    ap.add_argument("--raw-frame", dest="raw_frame", action="store_true", help=argparse.SUPPRESS)
    ap.add_argument("--vertex-free-only", dest="vertex_free_only", action="store_true", help=argparse.SUPPRESS)
    ap.add_argument("--unlimited-fixed-slots", dest="unlimited_fixed_slots", action="store_true", help=argparse.SUPPRESS)
    o = ap.parse_args()
    if o.selftest:
        return selftest()
    if not o.target:
        ap.error("a scene or case is required")
    try:
        res, scene_name, src, notes, fails = check_scene(o.target, o)
    except (CannotCheck, SystemExit, Exception) as e:
        if isinstance(e, SystemExit) and not e.code:
            raise
        print("world_build_check: could not check: %s" % (e if str(e) else repr(e)), file=sys.stderr)
        return 2
    if o.json:
        print(json.dumps(jsonable(res, scene_name, src, notes, fails), indent=1))
    else:
        print(report(res, scene_name, src, notes, fails, o))
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())

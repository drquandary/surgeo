#!/usr/bin/env python3
"""Offline check of authored tool poses (-surgeo-lap-authored 1) on the frozen scene, before a GPU run.

    python -I Tools/Regress/authored_check.py [--authored Tools/Harness/cases/cholecystectomy/procedure_authored.json]
                                             [--manifest .../frozen_N7.json] [--project DIR] [--snapshots DIR]
                                             [--n7-log D:/SurgeoArchive/regress/rootN7/lprobe_data_cholecystectomy@s1233.log]
                                             [--only authored|n7] [--search TOOL] [--json OUT]
    python -I Tools/Regress/authored_check.py --selftest

What it models (every rule names the C# it stands for):
  * the scene: the frozen scene's YAML (Tools/Regress/world_build_check.py's readers): the patient frame (LapSurgeonBase.cs
    Anterior/Cranial/PatientLeft from the "BodyParts3D Patient" transform), the working ports (Trocar: pivot = its transform,
    Inside = InsideLength + Deeper), the instruments (LapInstrument: ShaftRadius, JawOpenDegrees, the Tip's and the jaws'
    hinge's local z, the jaws' reach from their meshes), the data tissues (WorldTissue rest meshes, world as built), the static
    organs (OrganGive.Organs) and the lining (OrganGive.Lining) with the scene's mesh blends applied at weight 1 in the order
    the run plays them (Insufflation, Table tilt, the description's effects: liver_lift): MeshBlend.Entries' To meshes.
    The organs the world holds as particles (-surgeo-dissect-world-organs / -more of the frozen run's flags, world_build_check
    class_of) are "particle" organs: the tools may press them (the press and the shaft-guard's 1 mm) but not cross them.
  * the data tissues at the time of a grasp (without --snapshots): their rest points carried by the liver lift (the move of the
    nearest lifted vertex, fading to none at 80 mm, fitted to N7's logged gaps; APPROXIMATION) and, after a
    retraction, the held patch moved with the jaws and the rest of the tissue with a 25 mm Gaussian fall-off (APPROXIMATION).
    With --snapshots DIR (the run's -surgeo-world-snapshot-dir): the step's start snapshot instead (exact: the data tissues'
    surface points, the particles by organ, the static meshes in their pose, the other tools).
  * a tool pose (LapInstrument.PlaceTip): the shaft through the port's pivot to the tip, its up the patient's anterior turned by
    the roll; the shaft capsule from the cannula's inner end (pivot + Inside) to 3 mm short of the jaws' hinge, radius ShaftRadius
    (DissectWorld.PieceChecks ShaftCapsule); the closed working end hinge -> tip + reach, radius 1.3 x ShaftRadius + 0.5 mm
    (LapInstrument.TipCapsule); open jaws two 1.5 mm capsules from the hinge at +-JawOpenDegrees in the up plane (ApplyJaws).
  * the authored sequence (LapSurgeonBase.Authored.cs AuthoredGrasp): straight in along the line from the pivot to the first
    approach point (closed jaws, InsertInto), the jaws open, straight moves through the approach points to the working pose
    (anchor now + Offset), the jaws close; the grip: the target's surface points within the grasp's reach (4 mm,
    -surgeo-dissect-world-grasp; ExposeGraspReach) of the tip, at least MinPoints (3); the retract: the jaws (closed) through
    the Way's points (or the action's Move), the held patch (the target's points within 8 mm of the jaws) moved with them.
Checks (FAIL on any): the grip; every pose (10 a move) against the static organs (0.5 mm in: tool-solid's SolidEnter), the
particle organs and other data tissues (1.0 mm: the shaft-guard), the target (the shaft 1.0 mm; the open jaws only on the last
move), the lining (the shaft past its cannula and the jaws on the gas side, 0.5 mm), the other tools' capsules at their poses of
that time (no overlap past 0.5 mm); a free port: not one another tool holds then, nor one a later tool of the description fits
alone (PlanKeepFree: the clip applier's 10 mm port); room for the pull: every pose of the retract clear and the held patch never
inside a static or particle organ nor within 2 mm behind the lining (HeldMarch's margin), over the whole way asked.
--n7-log: N7's own grasp poses (its port lines, "hold ... takes the particles ... of (x, y, z)" and the description's Move) checked
the same way: they must FAIL. Exit 0 "authored_check: ok" when every authored grasp PASSes and (with the log) every N7 one FAILs;
1 otherwise; 2 when it could not check. --search TOOL prints the best anchor/port/offset candidates for that grasp (an author's aid).
"""
import argparse
import hashlib
import json
import math
import os
import pickle
import re
import sys
import tempfile

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, HERE)
import world_build_check as wbc  # noqa: E402

try:
    import open3d as o3d
    from scipy.spatial import cKDTree
except ImportError:  # pragma: no cover
    print("needs open3d and scipy")
    sys.exit(2)

CASE_DIR = os.path.join(ROOT, "Tools", "Harness", "cases", "cholecystectomy")
DEFAULT_AUTHORED = os.path.join(CASE_DIR, "procedure_authored.json")
DEFAULT_MANIFEST = os.path.join(CASE_DIR, "frozen_N7.json")
DEFAULT_N7_LOG = r"D:\SurgeoArchive\regress\rootN7\lprobe_data_cholecystectomy@s1233.log"
SCRIPT_TROCAR_KEYS = ("InsideLength:", "PivotDepth:")
SCRIPT_TOOL_KEYS = ("ShaftRadius:", "JawOpenDegrees:")

STATIC_IN = 0.0005        # tool-solid: a pose may go this far into a static organ or another tool (SolidEnter)
PARTICLE_IN = 0.0010      # shaft-guard: the shaft (and here the jaws) this far into particle tissue
LINING_IN = 0.0005        # the lining as a static surface: the working end and the jaws
LINING_SHAFT_IN = 0.003   # the shaft may press the wall this far: the run does not guard the lining at all (StaticSolid leaves
                          # it out, the shaft-guard skips lining particles); the abdominal wall gives under a shaft
HELD_LINING = 0.002       # HeldMarch: the held tissue keeps this from the static anatomy and the wall
GRIP_REACH = 0.004        # -surgeo-dissect-world-grasp (4 mm, ExposeGraspReach)
GRIP_MIN = 3              # ExposeGripMin / -surgeo-lap-grasp-verify-points
HELD_PATCH = 0.008        # the target's points within this of the jaws move with them (the hold's 4 mm plus the tissue round it)
JAW_R = 0.0015            # an open jaw's half thickness
SPARE = 0.003             # the shaft capsule ends this short of the hinge (ShaftSpare)
CARRY_FADE = 0.080        # the liver lift carries the data tissues within this of the liver (fitted to N7's logged gaps: grasper 1 11.1 mm)
DRAG_SIGMA = 0.025        # a held patch drags the rest of its tissue with this Gaussian fall-off
POSES_PER_MOVE = 10
SERVO_PRE = 0.005         # -surgeo-lap-grasp-servo (LapSurgeonBase.GraspServo.cs): the pre-grasp point out along the live normal
SERVO_AIM = -0.00025      # the creep's aim (the close window is -0.5..0 mm)
SERVO_FACE = 0.25         # the target's normal at least this toward the port
SERVO_PIN = 0.010         # the target at least this from the tissue's pins
SERVO_PATCH, SERVO_SIDE = 0.004, 0.015
START_OFFSETS = (0.0, 0.005, -0.005)
SERVO = True              # --no-servo: the authored grasp as without -surgeo-lap-grasp-servo (straight to the working pose)   # NVIDIA's qualification: each target from 3 start offsets, used only if all pass
MOVES_IN_ORDER = ("Insufflation", "Table tilt")     # the scene's own blends, at weight 1 by the time of the exposure


# ====================================================================== the scene

def _scene_hash(project, scene_rel):
    p = os.path.join(project, scene_rel)
    st = os.stat(p)
    return hashlib.sha1(("%s|%d|%d|v4" % (p, st.st_size, int(st.st_mtime))).encode()).hexdigest()[:16]


def load_scene(project, scene_rel, effects, flags):
    """The frozen scene as plain arrays (cached in the temp folder by the scene file's size and time)."""
    key = _scene_hash(project, scene_rel) + "_" + hashlib.sha1(("|".join(effects)).encode()).hexdigest()[:8]
    cache = os.path.join(tempfile.gettempdir(), "authored_check_%s.pkl" % key)
    if os.path.exists(cache):
        with open(cache, "rb") as fh:
            return pickle.load(fh)
    path = os.path.join(project, scene_rel)
    with open(path, encoding="utf-8") as fh:
        docs = wbc.split_docs(fh.read())
    gos, trs, mfs, monos = {}, {}, {}, {}
    for i, (cl, tx) in docs.items():
        if cl == 1:
            gos[i] = re.search(r"^  m_Name: (.*)$", tx, re.M).group(1).strip()
        elif cl == 4:
            trs[i] = dict(go=wbc.fileid(tx, "m_GameObject"), father=wbc.fileid(tx, "m_Father"), pos=wbc.vec_of(tx, "m_LocalPosition"),
                          rot=wbc.vec_of(tx, "m_LocalRotation", 4), scale=wbc.vec_of(tx, "m_LocalScale"))
        elif cl == 33:
            m = re.search(r"m_Mesh: \{fileID: (-?\d+)(?:, guid: ([0-9a-f]+))?", tx)
            mfs[i] = dict(go=wbc.fileid(tx, "m_GameObject"), guid=m.group(2) if m else None)
        elif cl == 114:
            monos[i] = tx
    go_tr = {t["go"]: i for i, t in trs.items()}
    go_mf = {m["go"]: i for i, m in mfs.items()}
    cache_m = {}

    def world(tid):
        if tid in cache_m:
            return cache_m[tid]
        t = trs[tid]
        m = np.eye(4)
        m[:3, :3] = wbc.quat_matrix(t["rot"]) * np.array(t["scale"])[None, :]
        m[:3, 3] = t["pos"]
        if t["father"] in trs:
            m = world(t["father"]) @ m
        cache_m[tid] = m
        return m

    def tr_of_go(goid):
        return go_tr.get(goid)

    # the patient frame
    pat = [g for g, n in gos.items() if n == "BodyParts3D Patient"]
    M = world(go_tr[pat[0]]) if pat else np.eye(4)
    R = M[:3, :3] / np.linalg.norm(M[:3, :3], axis=0)[None, :]
    axes = dict(left=R[:, 0], cranial=R[:, 1], anterior=-R[:, 2])
    # blends
    blends = []
    for i, tx in monos.items():
        if "\n  Entries:" not in tx or "\n  Label: " not in tx:
            continue
        label = re.search(r"^  Label: (.*)$", tx, re.M).group(1).strip()
        ents = re.findall(r"- Filter: \{fileID: (-?\d+)\}\s*\n\s+From: \{fileID: -?\d+(?:, guid: ([0-9a-f]+))?.*\n\s+To: \{fileID: -?\d+(?:, guid: ([0-9a-f]+))?", tx)
        blends.append((label, [(int(f), a, b) for f, a, b in ents]))
    # ports and tools
    ports, tools = {}, {}
    for i, tx in monos.items():
        f = wbc.yaml_fields(tx)
        goid = wbc.fileid(tx, "m_GameObject")
        if all(k in tx for k in SCRIPT_TROCAR_KEYS) and "Label" in f:
            tid = tr_of_go(goid)
            W = world(tid)
            ports[f["Label"]] = dict(pivot=W[:3, 3].copy(), inside=float(f.get("InsideLength", 0.04)) + float(f.get("Deeper", 0) or 0),
                                     diameter=float(f.get("Diameter", 0.012)), forward=W[:3, 2] / np.linalg.norm(W[:3, 2]))
        elif all(k in tx for k in SCRIPT_TOOL_KEYS):
            tid = tr_of_go(goid)
            name = gos.get(goid, "?")
            tip = int(re.search(r"Tip: \{fileID: (-?\d+)", tx).group(1))
            ja = int(re.search(r"JawA: \{fileID: (-?\d+)", tx).group(1))
            tip_z = trs[tip]["pos"][2] if tip in trs else 0.35
            hinge_z = tip_z - 0.004
            reach = 0.0
            if ja in trs and trs[ja]["father"] in trs and trs[ja]["father"] != tid:
                hinge_z = trs[trs[ja]["father"]]["pos"][2]
                # the jaws' reach past the tip along the shaft (LapInstrument.JawReach, closed)
                Wroot_inv = np.linalg.inv(world(tid))
                stack = [ja]
                while stack:
                    t_id = stack.pop()
                    g = trs[t_id]["go"]
                    if g in go_mf and mfs[go_mf[g]]["guid"]:
                        try:
                            pths = wbc.guid_paths(project, {mfs[go_mf[g]]["guid"]})
                            V, _ = wbc.load_mesh(pths[mfs[go_mf[g]]["guid"]])
                            L = (Wroot_inv @ world(t_id))
                            Z = V.astype(float) @ L[:3, :3].T + L[:3, 3]
                            reach = max(reach, float(Z[:, 2].max()) - tip_z)
                        except Exception:
                            pass
                    stack.extend(c for c, t in trs.items() if t["father"] == t_id)
            elif tid is not None and re.search(r"^  Tool: (\d+)", tx, re.M) and int(re.search(r"^  Tool: (\d+)", tx, re.M).group(1)) == 11:
                hinge_z = tip_z - 0.009
            tools[name] = dict(kind=int(re.search(r"^  Tool: (\d+)", tx, re.M).group(1)), r=float(f["ShaftRadius"]),
                               open_deg=float(f["JawOpenDegrees"]), tip_z=tip_z, hinge_z=hinge_z, reach=max(0.0, reach))
    sc = wbc.load_unity_scene(path, project)
    tissues = {}
    for t in sc["tissues"]:
        tissues[t["tissue"]] = dict(object=t["name"], kind=t["kind"], V=np.asarray(t["V"], float), T=np.asarray(t["T"], np.int64),
                                    line=np.asarray(t["line"], float), pinned=np.asarray(t["pinned"], float))
    # the static organs and the lining, their filters' blends applied
    give = None
    for i, tx in monos.items():
        if wbc.SCRIPT_GIVE in tx[:600]:
            give = wbc.yaml_fields(tx)
    organ_ids = [int(re.search(r"fileID: (-?\d+)", s).group(1)) for s in (give or {}).get("Organs", [])]
    lining_id = int(re.search(r"fileID: (-?\d+)", give["Lining"]).group(1)) if give and isinstance(give.get("Lining"), str) else 0
    order = list(MOVES_IN_ORDER) + list(effects)
    to_guid, move_label = {}, {}
    for label in order:
        for lb, ents in blends:
            if lb == label:
                for fid, _, tg in ents:
                    if tg:
                        to_guid[fid] = tg
                        move_label[fid] = label
    want = set(to_guid.values()) | {mfs[i]["guid"] for i in organ_ids + [lining_id] if i in mfs and mfs[i]["guid"]}
    paths = wbc.guid_paths(project, want)
    args = wbc.Args(dict(flags))

    def mesh(fid, moved):
        g = to_guid.get(fid) if moved and fid in to_guid else mfs[fid]["guid"]
        V, T = wbc.load_mesh(paths[g])
        W = world(go_tr[mfs[fid]["go"]])
        Vw = V.astype(np.float64) @ W[:3, :3].T + W[:3, 3]
        if np.linalg.det(W[:3, :3]) < 0:
            T = T[:, ::-1]
        return Vw, np.asarray(T, np.int64)

    statics = []
    for fid in organ_ids:
        if fid not in mfs or mfs[fid]["go"] not in go_tr:
            continue
        name = gos[mfs[fid]["go"]]
        V, T = mesh(fid, True)
        V0, _ = mesh(fid, False)
        statics.append(dict(name=name, V=V, T=T, V0=V0, particle=wbc.class_of(name, args) > 0, moved=fid in to_guid, move=move_label.get(fid)))
    lining = None
    if lining_id in mfs:
        V, T = mesh(lining_id, True)
        lining = dict(name=gos[mfs[lining_id]["go"]], V=V, T=T)
    out = dict(axes=axes, ports=ports, tools=tools, tissues=tissues, statics=statics, lining=lining, effects=list(effects))
    with open(cache, "wb") as fh:
        pickle.dump(out, fh)
    return out


# ====================================================================== geometry

class Surface:
    """A triangle mesh with a signed distance (+ inside) and the closest point's face normal."""

    def __init__(self, name, V, T, kind):
        self.name, self.kind = name, kind
        self.V = np.asarray(V, np.float64)
        self.T = np.asarray(T, np.int64)
        self.lo, self.hi = self.V.min(0), self.V.max(0)
        self._sc = None

    def scene(self):
        if self._sc is None:
            self._sc = o3d.t.geometry.RaycastingScene()
            self._sc.add_triangles(o3d.core.Tensor(self.V.astype(np.float32)), o3d.core.Tensor(self.T.astype(np.uint32)))
        return self._sc

    def near(self, lo, hi, pad):
        return np.all(self.lo - pad <= hi) and np.all(lo <= self.hi + pad)

    def inside_depth(self, P):
        """+ inside (m), - outside (the distance)."""
        P = o3d.core.Tensor(np.asarray(P, np.float32).reshape(-1, 3))
        return -self.scene().compute_signed_distance(P).numpy().astype(np.float64)

    def distance(self, P):
        P = o3d.core.Tensor(np.asarray(P, np.float32).reshape(-1, 3))
        return self.scene().compute_distance(P).numpy().astype(np.float64)

    def side(self, P):
        """(distance, + on the side the face normals point to)."""
        r = self.scene().compute_closest_points(o3d.core.Tensor(np.asarray(P, np.float32).reshape(-1, 3)))
        C = r["points"].numpy().astype(np.float64)
        f = r["primitive_ids"].numpy().astype(np.int64)
        a, b, c = self.V[self.T[f, 0]], self.V[self.T[f, 1]], self.V[self.T[f, 2]]
        n = np.cross(b - a, c - a)
        d = np.linalg.norm(P - C, axis=1)
        s = np.sign(np.einsum("ij,ij->i", P - C, n))
        return d, s


class Cloud:
    """Particles of one organ (snapshot mode): depth of a ball is r + pr - the distance to the nearest particle."""

    def __init__(self, name, X, pr):
        self.name, self.kind, self.pr = name, "particles", pr
        self.X = np.asarray(X, np.float64)
        self.lo, self.hi = self.X.min(0), self.X.max(0)
        self.tree = cKDTree(self.X)

    def near(self, lo, hi, pad):
        return np.all(self.lo - pad <= hi) and np.all(lo <= self.hi + pad)

    def inside_depth(self, P):
        d, _ = self.tree.query(np.asarray(P).reshape(-1, 3))
        return self.pr - d


def capsule_points(p0, p1, step=0.001):
    n = max(2, int(math.ceil(np.linalg.norm(p1 - p0) / step)) + 1)
    u = np.linspace(0.0, 1.0, n)[:, None]
    return p0[None, :] * (1 - u) + p1[None, :] * u


def seg_seg_dist(p1, q1, p2, q2):
    d1, d2, r = q1 - p1, q2 - p2, p1 - p2
    a, e, f = d1 @ d1, d2 @ d2, d2 @ r
    if a <= 1e-12 and e <= 1e-12:
        return float(np.linalg.norm(r))
    if a <= 1e-12:
        s, t = 0.0, min(max(f / e, 0.0), 1.0)
    else:
        c = d1 @ r
        if e <= 1e-12:
            t, s = 0.0, min(max(-c / a, 0.0), 1.0)
        else:
            b = d1 @ d2
            den = a * e - b * b
            s = min(max((b * f - c * e) / den, 0.0), 1.0) if den > 1e-12 else 0.0
            t = (b * s + f) / e
            if t < 0:
                t, s = 0.0, min(max(-c / a, 0.0), 1.0)
            elif t > 1:
                t, s = 1.0, min(max((b - c) / a, 0.0), 1.0)
    return float(np.linalg.norm((p1 + d1 * s) - (p2 + d2 * t)))


def unit(v):
    n = np.linalg.norm(v)
    return v / n if n > 1e-12 else v


def servo_normal(rest, now, vi):
    """LapSurgeonBase.GraspServo.cs ServoNormal: the live place of surface point vi and its outward normal (the plane of the points
    within 4 mm of it at rest, turned away from the centre of those within 15 mm)."""
    d = np.linalg.norm(rest - rest[vi], axis=1)
    p = now[vi]
    side = now[d <= SERVO_SIDE].mean(0)
    q = now[d <= SERVO_PATCH]
    if len(q) >= 3:
        w, v = np.linalg.eigh(np.cov((q - q.mean(0)).T))
        n = v[:, 0]
    else:
        n = p - side
    n = unit(n)
    if n @ (p - side) < 0:
        n = -n
    return p, n


def tool_capsules(g, pivot, inside, tip, jaw, anterior, roll_deg):
    """[(role, p0, p1, r)] of a tool pose (LapInstrument.PlaceTip, TipCapsule, ApplyJaws)."""
    axis = unit(tip - pivot)
    up = anterior - axis * (anterior @ axis)
    up = unit(up) if np.linalg.norm(up) > 1e-6 else unit(np.cross(axis, [1.0, 0, 0]))
    if abs(roll_deg) > 1e-6:
        a = math.radians(roll_deg)
        up = up * math.cos(a) + np.cross(axis, up) * math.sin(a)
    hinge = tip - axis * (g["tip_z"] - g["hinge_z"])
    caps = []
    s0 = inside
    s1 = (hinge - pivot) @ axis - SPARE
    if s1 > s0 + 0.001:
        caps.append(("shaft", pivot + axis * s0, pivot + axis * s1, g["r"]))
    end = tip + axis * max(0.002, g["reach"])
    if jaw < 0.05:
        caps.append(("end", hinge, end, g["r"] * 1.3 + 0.0005))
    else:
        L = np.linalg.norm(end - hinge)
        ang = math.radians(g["open_deg"] * jaw)
        for sgn in (1.0, -1.0):
            caps.append(("jaw", hinge, hinge + L * (math.cos(ang) * axis + sgn * math.sin(ang) * up), JAW_R))
        caps.append(("end", hinge, hinge + axis * 0.002, g["r"]))
    return caps


# ====================================================================== the world at a moment

class World:
    def __init__(self, scene, snapshot=None):
        self.scene = scene
        self.axes = scene["axes"]
        self.surfaces = []          # (Surface|Cloud, class): class 'static', 'particle', 'lining', 'tissue:<name>'
        self.tissue_now = {k: v["V"].copy() for k, v in scene["tissues"].items()}
        self.snapshot = snapshot
        self.other_tools = []       # (name, [(role, p0, p1, r)])
        if snapshot is None:
            for s in scene["statics"]:
                self.surfaces.append((Surface(s["name"], s["V"], s["T"], "particle" if s["particle"] else "static"), "particle" if s["particle"] else "static"))
            if scene["lining"] is not None:
                self.lining = Surface(scene["lining"]["name"], scene["lining"]["V"], scene["lining"]["T"], "lining")
            self._carry_with_lift()
        else:
            self._from_snapshot(snapshot)
        self._tissue_surfaces = {}

    def _carry_with_lift(self):
        """The data tissues carried by the moved particle organs they lie on (the liver lift): the move of the nearest moved
        vertex, fading to none at CARRY_FADE (APPROXIMATION of the glue and the follow-moves)."""
        moved = [s for s in self.scene["statics"] if s["moved"] and s["particle"] and len(s["V"]) == len(s["V0"])]
        if not moved:
            return
        V0 = np.concatenate([s["V0"] for s in moved])
        D = np.concatenate([s["V"] - s["V0"] for s in moved])
        keep = np.linalg.norm(D, axis=1) > 1e-5
        if not keep.any():
            return
        tree = cKDTree(V0[keep])
        D = D[keep]
        for k, P in self.tissue_now.items():
            d, i = tree.query(P)
            w = np.clip(1.0 - d / CARRY_FADE, 0.0, 1.0)[:, None]
            self.tissue_now[k] = P + D[i] * w

    def _from_snapshot(self, snap):
        meta, base = snap["meta"], snap["dir"]
        root = os.path.dirname(base)
        self.axes = dict(left=np.array(meta["frame_axes"]["left"]), cranial=np.array(meta["frame_axes"]["cranial"]), anterior=np.array(meta["frame_axes"]["anterior"]))
        # The static inventory includes meshes whose active owner is the
        # particle world. Do not collide with both the obsolete mesh and its cloud.
        active = set(meta.get("organs", [])) if meta["particles"] > 0 else set()
        for st in meta["statics"]:
            if st["name"] in active and not st.get("lining"):
                continue
            V = np.fromfile(os.path.join(root, st["file"]), "<f4").reshape(-1, 3).astype(np.float64)
            T = np.fromfile(os.path.join(root, st["tris"]), "<i4").reshape(-1, 3).astype(np.int64)
            if st.get("lining"):
                self.lining = Surface(st["name"], V, T, "lining")
            else:
                self.surfaces.append((Surface(st["name"], V, T, "static"), "static"))
        n = meta["particles"]
        if n > 0:
            X = np.fromfile(os.path.join(base, "particles.f32"), "<f4").reshape(-1, 3).astype(np.float64)
            og = np.fromfile(os.path.join(base, "organ.i32"), "<i4")
            data_organs = {t["organ"] for t in meta["tissues"]}
            for o, name in enumerate(meta["organs"]):
                if o in data_organs:
                    continue
                sel = og == o
                if sel.sum() > 0:
                    self.surfaces.append((Cloud(name, X[sel], 0.001), "particle"))
        for t in meta["tissues"]:
            self.tissue_now[t["name"]] = np.fromfile(os.path.join(base, t["file"]), "<f4").reshape(-1, 3).astype(np.float64)
        for tl in meta["tools"]:
            if tl.get("shaft") and tl.get("port"):
                caps = [("shaft", np.array(tl["shaft"][0]), np.array(tl["shaft"][1]), tl["shaft_radius"])]
                if tl.get("working_end"):
                    we = tl["working_end"]
                    caps.append(("end", np.array(we[0]), np.array(we[1]), we[2]))
                elif tl.get("tip"):
                    caps.append(("end", np.array(tl["shaft"][1]), np.array(tl["tip"]), tl["shaft_radius"] * 1.3 + 0.0005))
                self.other_tools.append((tl["name"], caps))

    def tissue_surface(self, name):
        """A data tissue's surface now (its rest mesh's triangles on the points now)."""
        T = self.scene["tissues"][name]["T"]
        return Surface(name, self.tissue_now[name], T, "sheet" if self.scene["tissues"][name]["kind"] == "sheet" else "tissue")

    def mm(self, v):
        v = np.asarray(v, float)
        return (self.axes["left"] * v[0] + self.axes["cranial"] * v[1] + self.axes["anterior"] * v[2]) * 0.001

    def anchor_now(self, name, rest_pt, radius):
        """ITissue.Now: the rest point plus the mean move of the tissue's points within radius of it at rest."""
        R = self.scene["tissues"][name]["V"]
        N = self.tissue_now[name]
        sel = np.linalg.norm(R - rest_pt, axis=1) <= radius
        if not sel.any():
            i = int(np.argmin(np.linalg.norm(R - rest_pt, axis=1)))
            return rest_pt + (N[i] - R[i])
        return rest_pt + (N[sel] - R[sel]).mean(0)

    # ------------------------------------------------------------------ depth of capsules
    def depths(self, caps, target, final, skip_target_end=False, pivot=None):
        """Worst depth (m) per obstacle and its limit: [(what, depth, limit, role)] for those over their limit, and the worst of each.
        The lining is an open, not orientable sheet here (it meets the organs it lines): a capsule may not come nearer it than its
        radius less LINING_IN, except where the tool crosses the wall at its port: along the line from the pivot, until the first
        closest pass and on until the line is 3 mm clear of the sheet again (the port's track through the wall; at a thick wall
        the cannula's inner end lies in it and the jaws come out through it)."""
        over, worst = [], {}
        tsurf = {}
        zone_end, axis = -1.0, None
        if pivot is not None:
            far = max((q for c in caps for q in (c[1], c[2])), key=lambda q: np.linalg.norm(q - pivot))
            axis = unit(far - pivot)
            Q = capsule_points(pivot, far)
            dq = self.lining.distance(Q)
            near_wall = np.where(dq < 0.002)[0]
            if len(near_wall):
                k = int(near_wall[0])
                while k + 1 < len(dq) and dq[k + 1] <= dq[k]:
                    k += 1
                while k < len(dq) and dq[k] < 0.003 + LINING_IN:
                    k += 1
                zone_end = float((Q[min(k, len(Q) - 1)] - pivot) @ axis)
        for role, p0, p1, r in caps:
            P = capsule_points(p0, p1)
            lo, hi = P.min(0), P.max(0)
            for surf, cls in self.surfaces:
                if not surf.near(lo, hi, r + 0.002):
                    continue
                d = float((surf.inside_depth(P) + r).max())
                lim = STATIC_IN if cls == "static" else PARTICLE_IN
                self._note(over, worst, surf.name + (" (static)" if cls == "static" else " (particles)"), d, lim, role)
            for name in self.tissue_now:
                if name not in tsurf:
                    tsurf[name] = self._tsurf(name)
                s = tsurf[name]
                if not s.near(lo, hi, r + 0.002):
                    continue
                if name == target and role != "shaft" and skip_target_end:
                    continue
                dd = s.distance(P) if s.kind == "sheet" else -s.inside_depth(P)
                d = float((r - dd).max()) if s.kind == "sheet" else float((s.inside_depth(P) + r).max())
                self._note(over, worst, name + (" (target)" if name == target else " (data tissue)"), d, PARTICLE_IN, role)
            # the lining as a sheet; the crossing at the port is not counted
            Pl = P if axis is None else P[(P - pivot) @ axis > zone_end]
            d = float((r - self.lining.distance(Pl)).max()) if len(Pl) else -1.0
            self._note(over, worst, "the lining", d, LINING_SHAFT_IN if role == "shaft" else LINING_IN, role)
            for oname, ocaps in self.other_tools:
                for _, q0, q1, rr in ocaps:
                    gap = seg_seg_dist(p0, p1, q0, q1)
                    self._note(over, worst, oname, r + rr - gap, STATIC_IN, role)
        return over, worst

    def _tsurf(self, name):
        if name not in self._tissue_surfaces or self._tissue_surfaces[name][0] is not self.tissue_now[name]:
            self._tissue_surfaces[name] = (self.tissue_now[name], self.tissue_surface(name))
        return self._tissue_surfaces[name][1]

    @staticmethod
    def _note(over, worst, what, d, lim, role):
        if d > worst.get(what, (-1.0,))[0]:
            worst[what] = (d, lim, role)
        if d > lim:
            over.append((what, d, lim, role))

    def held_base(self, pts):
        """Where the held patch starts: per point its depth in each nearby organ and its distance to the lining."""
        lo, hi = pts.min(0), pts.max(0)
        organs = [(surf, surf.inside_depth(pts)) for surf, cls in self.surfaces if surf.near(lo, hi, 0.06)]
        return dict(organs=organs, lining=self.lining.distance(pts))

    def held_room(self, pts, base):
        """The held patch's worst violation as it moves (m; > 0 is a violation), (what, amount): a point deeper in an organ than it
        started (0.5 mm slack), or nearer the lining than HELD_LINING and nearer than it started (HeldMarch's margin; points that
        start against the lining, where it meets the organ they lie on, may stay there but not go nearer)."""
        worst = ("", -1.0)
        for surf, d0 in base["organs"]:
            d = surf.inside_depth(pts)
            v = np.where(d > 0, d - np.maximum(d0, 0.0) - 0.0005, d)
            if float(v.max()) > worst[1]:
                worst = (surf.name, float(v.max()))
        dl = self.lining.distance(pts)
        v = np.minimum(HELD_LINING - dl, base["lining"] - dl - 0.0005)
        if float(v.max()) > worst[1]:
            worst = ("the lining (2 mm kept)", float(v.max()))
        return worst


# ====================================================================== the checks of one grasp

def keep_free_ports(scene, steps, at_flat, tool_name, tool_map):
    """PlanKeepFree: the ports a grasp must leave free: each later tool (before this grasper's release) that fits one port only."""
    flat = [a for s in steps for a in s["Actions"]]
    keep = set()
    for y in flat[at_flat + 1:]:
        if y.get("Verb") == "release" and y.get("Tool") == tool_name:
            break
        tn = y.get("Tool")
        if not tn or tn == tool_name or tn not in tool_map:
            continue
        g = scene["tools"].get(tool_map[tn])
        if g is None:
            continue
        fits = [lb for lb, p in scene["ports"].items() if lb in WORKING_PORTS(scene) and p["diameter"] - 2 * g["r"] >= -0.0006]
        if len(fits) == 1:
            keep.add(fits[0])
    return keep


def WORKING_PORTS(scene):
    return [lb for lb in scene["ports"] if "camera" not in lb.lower()]


def check_grasp(world, spec, out):
    """One grasp (spec: tool, g, port, anchor_rest | tip, offset, roll, approach, way, target, min_points, label, keep_free, taken).
    Fills out (a dict) and returns PASS (bool)."""
    sc = world.scene
    g = spec["g"]
    port = sc["ports"][spec["port"]]
    pivot, inside = port["pivot"], port["inside"]
    ant = world.axes["anterior"]
    roll = spec.get("roll", 0.0)
    target = spec["target"]
    fails = []
    out.update(tool=spec["tool"], port=spec["port"], target=target, label=spec["label"])
    # the port
    if spec["port"] in spec.get("taken", {}):
        fails.append("port %s is held by %s then" % (spec["port"], spec["taken"][spec["port"]]))
    if spec["port"] in spec.get("keep_free", set()):
        fails.append("port %s must stay free for a later tool that fits it alone" % spec["port"])
    if port["diameter"] - 2 * g["r"] < -0.0006:
        fails.append("%s does not fit %s" % (spec["tool"], spec["port"]))
    # the working pose (the anchor followed) and the approach
    if "tip" in spec:
        work = np.asarray(spec["tip"], float)
    else:
        work = world.anchor_now(target, spec["anchor_rest"], spec.get("radius", 0.004)) + world.mm(spec.get("offset", [0, 0, 0]))
    app = [work + world.mm(p) for p in spec.get("approach", [])]
    servo = spec.get("servo") and spec.get("vertex") is not None
    if servo:
        # the closed loop's last approach: the pre-grasp point 5 mm out along the live normal, the creep in along it to the close
        rest_all = world.scene["tissues"][target]["V"]
        sp, sn = servo_normal(rest_all, world.tissue_now[target], spec["vertex"])
        facing = float(sn @ unit(pivot - sp))
        pins = world.scene["tissues"][target].get("pinned", np.zeros((0, 3)))
        pin = float(np.linalg.norm(pins - rest_all[spec["vertex"]], axis=1).min()) if len(pins) else 1.0
        if facing < SERVO_FACE:
            now = world.tissue_now[target]
            best = -np.inf
            anchor = spec["vertex"]
            d = np.linalg.norm(now - now[anchor], axis=1)
            for vi in np.flatnonzero((d <= SERVO_PATCH) &
                    (np.linalg.norm(rest_all - rest_all[anchor], axis=1) <= SERVO_PATCH)):
                if vi == anchor: continue
                cp, cn = servo_normal(rest_all, now, vi)
                dot = float(cn @ unit(pivot - cp))
                clearance = float(np.linalg.norm(pins - rest_all[vi], axis=1).min()) if len(pins) else 1.0
                score = dot - 80 * d[vi]
                if dot >= SERVO_FACE and clearance >= SERVO_PIN and score > best:
                    best, sp, sn, facing, pin = score, cp, cn, dot, clearance
                    out["local_anchor"] = int(vi)
        out["facing"], out["pin_mm"] = round(facing, 2), round(pin * 1000, 1)
        if facing < SERVO_FACE:
            fails.append("servo: the target faces away from the port (normal %.2f toward it, at least %.2f)" % (facing, SERVO_FACE))
        if pin < SERVO_PIN:
            fails.append("servo: the target is %.1f mm from a pin (at least %.0f)" % (pin * 1000, SERVO_PIN * 1000))
        pre = sp + sn * SERVO_PRE
        work = sp + sn * SERVO_AIM
        app = app + [pre]
    if spec.get("start_offset"):
        # a start offset: the first approach point moved across the line from the pivot
        f0 = app[0] if app else work
        ax = unit(f0 - pivot)
        u = unit(np.cross(ax, ant))
        if app:
            app[0] = app[0] + u * spec["start_offset"]
    out["work"] = work.round(4).tolist()
    stages = []
    first = app[0] if app else work
    # insertion: straight in along the line from the pivot (closed jaws): the poses along it
    ins = [pivot + (first - pivot) * u for u in np.linspace(0.25, 1.0, 4)]
    stages.append(("insertion", [(t, 0.0) for t in ins], False))
    pts = [first] + app[1:] + [work]
    for k in range(len(pts) - 1):
        a, b = pts[k], pts[k + 1]
        last = k == len(pts) - 2
        stages.append(("move to %s" % (("the close (servo creep)" if servo else "the working pose") if last else ("the pre-grasp point" if servo and k == len(pts) - 3 else "approach point %d" % (k + 2))),
                       [(a + (b - a) * u, 1.0) for u in np.linspace(1.0 / POSES_PER_MOVE, 1.0, POSES_PER_MOVE)], last))
    if not app:
        stages[-1] = ("straight in to the working pose", stages[-1][1], True)
    worst_all = {}
    if spec.get("pull_only"):
        stages = []
    for name, poses, last in stages:
        for tip, jaw in poses:
            if np.linalg.norm(tip - pivot) <= inside + 0.002:
                continue
            caps = tool_capsules(g, pivot, inside, tip, jaw, ant, roll)
            over, worst = world.depths(caps, target, last, skip_target_end=last, pivot=pivot)
            for w, v in worst.items():
                if v[0] > worst_all.get(w, (-1,))[0]:
                    worst_all[w] = v
            if over:
                o = max(over, key=lambda z: z[1] - z[2])
                fails.append("%s: the %s %.1f mm into %s (limit %.1f)" % (name, o[3], o[1] * 1000, o[0], o[2] * 1000))
                break
    # closed on the tissue: the grip
    now = world.tissue_now[target]
    d = np.linalg.norm(now - work, axis=1)
    grip = int((d <= GRIP_REACH).sum())
    out["grip_points"] = grip
    out["gap_mm"] = round(float(d.min()) * 1000, 1)
    need = spec.get("min_points", GRIP_MIN)
    if grip < need:
        fails.append("grip: %d surface points of %s within %.1f mm of the closed jaws (at least %d), the jaws %.1f mm from its surface" % (grip, target, GRIP_REACH * 1000, need, d.min() * 1000))
    caps = tool_capsules(g, pivot, inside, work, 0.0, ant, roll)
    over, worst = world.depths(caps, target, True, skip_target_end=True, pivot=pivot)
    if over:
        o = max(over, key=lambda z: z[1] - z[2])
        fails.append("closed: the %s %.1f mm into %s (limit %.1f)" % (o[3], o[1] * 1000, o[0], o[2] * 1000))
    # the retraction: the jaws along the way, the held patch with them
    held = now[d <= HELD_PATCH]
    way = [work + world.mm(p) for p in spec.get("way", [])]
    asked = float(np.linalg.norm(way[-1] - work)) if way else 0.0
    room = 0.0
    if way and grip >= 1:
        hbase = world.held_base(held)
        pts = [work] + way
        total = sum(np.linalg.norm(pts[k + 1] - pts[k]) for k in range(len(pts) - 1))
        went, stop = 0.0, None
        for k in range(len(pts) - 1):
            a, b = pts[k], pts[k + 1]
            seg = float(np.linalg.norm(b - a))
            for u in np.linspace(1.0 / POSES_PER_MOVE, 1.0, POSES_PER_MOVE):
                tip = a + (b - a) * u
                caps = tool_capsules(g, pivot, inside, tip, 0.0, ant, roll)
                over, _ = world.depths(caps, target, True, skip_target_end=True, pivot=pivot)
                hw = world.held_room(held + (tip - work), hbase)
                if over or hw[1] > 0.0:
                    if over:
                        o = max(over, key=lambda z: z[1] - z[2])
                        stop = "the %s %.1f mm into %s" % (o[3], o[1] * 1000, o[0])
                    else:
                        stop = "the held tissue %.1f mm into %s" % (hw[1] * 1000, hw[0])
                    break
                went = sum(np.linalg.norm(pts[j + 1] - pts[j]) for j in range(k)) + seg * u
            if stop:
                break
        room = went
        out["pull_mm"] = [round(went * 1000, 1), round(total * 1000, 1)]
        if stop:
            fails.append("pull: room for %.1f of %.1f mm (%s)" % (went * 1000, total * 1000, stop))
    out["worst"] = {k: round(v[0] * 1000, 1) for k, v in sorted(worst_all.items(), key=lambda kv: -kv[1][0])[:6]}
    out["fails"] = fails
    out["pass"] = not fails
    out["final_caps"] = tool_capsules(g, pivot, inside, (way[-1] if way and room >= asked - 1e-4 else work), 0.0, ant, roll)
    out["moved_by"] = (way[-1] - work) if way else np.zeros(3)
    out["work_np"] = work
    return not fails


def drag_tissue(world, target, at, move):
    """After a retraction (APPROXIMATION without snapshots): the held patch moves with the jaws, the rest with a Gaussian fall-off."""
    P = world.tissue_now[target]
    d = np.linalg.norm(P - at, axis=1)
    w = np.exp(-0.5 * (np.maximum(0.0, d - HELD_PATCH) / DRAG_SIGMA) ** 2)[:, None]
    world.tissue_now[target] = P + move[None, :] * w


# ====================================================================== the descriptions

def read_description(path):
    with open(path, encoding="utf-8") as fh:
        return json.load(fh)


def default_tool_map(scene):
    """grasper_1 -> 'Atraumatic grasper 1' and so on: the case's tool names by kind and number (anatomy.json binds them so)."""
    kinds = {"grasper": "Atraumatic grasper", "hook": "L hook electrode", "clip_applier": "Clip applier 10 mm", "scissors": "Laparoscopic scissors",
             "bag": "Retrieval bag", "suction": "Suction irrigation"}
    out = {}
    for k, v in kinds.items():
        for n in range(1, 4):
            nm = "%s %d" % (v, n)
            if nm in scene["tools"]:
                out["%s_%d" % (k, n)] = nm
    return out


def specs_from_authored(scene, desc, tool_map):
    """The authored grasps in order, each with its retract and the ports held at its time."""
    flat = [a for s in desc["Steps"] for a in s["Actions"]]
    specs, held = [], {}
    for i, a in enumerate(flat):
        v = a.get("Verb")
        if v == "release" and a.get("Tool") in tool_map:
            held = {p: t for p, t in held.items() if t != tool_map[a["Tool"]]}
        if v != "grasp" or "Pose" not in a:
            continue
        p = a["Pose"]
        tn = tool_map[a["Tool"]]
        tissue = scene["tissues"][a["Structure"]]
        if p.get("Vertex", -1) >= 0:
            vi = int(p["Vertex"])
        else:
            want = np.asarray(p["Rest"], float)
            vi = int(np.argmin(np.linalg.norm(tissue["V"] - want, axis=1)))
        rest = tissue["V"][vi]
        way = None
        for b in flat[i + 1:]:
            if b.get("Verb") == "retract" and b.get("Tool") == a["Tool"]:
                bp = b.get("Pose", {})
                if bp.get("Way"):
                    way = [w["At"] for w in bp["Way"]]
                else:
                    way = [b["Move"]]
                break
            if b.get("Verb") == "grasp":
                break
        snapshot_key = next((step["Title"], "grasp_%02d" % j) for step in desc["Steps"]
                            for j, action in enumerate(step["Actions"]) if action is a)
        specs.append(dict(snapshot_key=snapshot_key, tool=tn, desc_tool=a["Tool"], g=scene["tools"][tn], port=p["Port"], anchor_rest=rest, vertex=vi, servo=SERVO, radius=p.get("Radius", 4.0) * 0.001,
                          offset=p.get("Offset", [0, 0, 0]), roll=p.get("Roll", 0.0), approach=[w["At"] for w in p.get("Approach", [])],
                          way=way or [], target=a["Structure"], min_points=p.get("MinPoints", 0) or GRIP_MIN,
                          label="authored %s %s on %s from %s" % (a["Verb"], a["Tool"], a["Structure"], p["Port"]),
                          keep_free=keep_free_ports(scene, desc["Steps"], i, a["Tool"], tool_map), taken=dict(held), qualify=True))
        held[p["Port"]] = tn
    return specs


def specs_from_n7(scene, log, desc, tool_map):
    """N7's own grasps: the port each grasper was in when its hold was taken and the hold's point, with the description's Move."""
    with open(log, encoding="utf-8", errors="ignore") as fh:
        text = fh.read()
    inv = {v: k for k, v in tool_map.items()}
    port_of = {}
    specs, held = [], {}
    pending = None
    flat = [a for s in desc["Steps"] for a in s["Actions"]]
    for ln in text.splitlines():
        m = re.search(r"Plan: port for (.+?): (.+? port \d+ mm) \(", ln)
        if m:
            port_of[m.group(1)] = m.group(2)
            continue
        m = re.search(r"Lap tool-solid: (.+?) changes port in .*from (.+? port \d+ mm) its shaft", ln)
        if m:
            port_of[m.group(1)] = m.group(2)
            continue
        m = re.search(r"Lap expose: (.+?) grasp try \d+ of \d+ on (\S+): .*taken", ln)
        if m:
            pending = (m.group(1), m.group(2))
            continue
        m = re.search(r"Dissect world: hold \d+ \(owner \d+, Tip\) takes the particles of .* of \((-?[\d.]+), (-?[\d.]+), (-?[\d.]+)\)", ln)
        if m and pending is not None:
            tn, target = pending
            tip = np.array([float(m.group(i)) for i in (1, 2, 3)])
            dt = inv.get(tn)
            move = None
            for a in flat:
                if a.get("Verb") == "retract" and a.get("Tool") == dt:
                    move = a["Move"]
            specs.append(dict(tool=tn, desc_tool=dt, g=scene["tools"][tn], port=port_of.get(tn), tip=tip, offset=[0, 0, 0], roll=0.0, approach=[],
                              way=[move] if move else [], target=target, min_points=GRIP_MIN, label="N7 grasp %s on %s from %s" % (dt, target, port_of.get(tn)),
                              keep_free=keep_free_ports(scene, desc["Steps"], flat.index(next(a for a in flat if a.get("Verb") == "grasp" and a.get("Tool") == dt)), dt, tool_map),
                              taken=dict(held)))
            held[port_of.get(tn)] = tn
            pending = None
    return specs


def run_specs(scene, specs, snapshots=None, verbose=True):
    world = None if snapshots else World(scene)
    results = []
    for k, spec in enumerate(specs):
        if snapshots:
            world = World(scene, spec["snapshot"])
        out = {}
        check_grasp(world, spec, out)
        if spec.get("qualify"):
            # NVIDIA's qualification: the same target from the other start offsets; it counts only if every one passes
            for so in START_OFFSETS[1:]:
                o2 = {}
                sp2 = dict(spec)
                sp2["start_offset"] = so
                check_grasp(world, sp2, o2)
                out.setdefault("offsets", []).append((round(so * 1000, 1), o2["pass"], o2["fails"][:2]))
                if not o2["pass"]:
                    out["pass"] = False
                    out["fails"] = out["fails"] + ["start offset %+.0f mm: %s" % (so * 1000, "; ".join(o2["fails"][:2]))]
        results.append(out)
        if verbose:
            print_result(out)
        # the next grasp sees this one's tool where its retract left it, and (without snapshots) its tissue dragged
        world.other_tools.append((spec["tool"], out["final_caps"]))
        if not snapshots and out.get("grip_points", 0) >= 1 and np.linalg.norm(out["moved_by"]) > 0:
            drag_tissue(world, spec["target"], out["work_np"], out["moved_by"] if out.get("pull_mm") and out["pull_mm"][0] >= out["pull_mm"][1] - 0.1 else out["moved_by"] * (out["pull_mm"][0] / max(1e-6, out["pull_mm"][1]) if out.get("pull_mm") else 0.0))
    return results


def print_result(o):
    print("  %s: %s" % (o["label"], "PASS" if o["pass"] else "FAIL"))
    print("    working pose %s; grip %d surface points (the jaws %.1f mm from the surface); pull %s" % (
        o["work"], o.get("grip_points", 0), o.get("gap_mm", -1), ("%.1f of %.1f mm" % tuple(o["pull_mm"])) if o.get("pull_mm") else "none asked"))
    if "facing" in o:
        print("    servo: the target's normal %.2f toward the port, %s" % (o["facing"], "no pins on the tissue" if o["pin_mm"] >= 999 else "%.1f mm from a pin" % o["pin_mm"]))
    if "offsets" in o:
        print("    start offsets 0, " + ", ".join("%+.0f mm %s" % (so, "PASS" if ok else "FAIL") for so, ok, _ in o["offsets"]))
    print("    deepest: " + ", ".join("%s %.1f mm" % (k, v) for k, v in o["worst"].items()))
    for f in o["fails"]:
        print("    FAIL " + f)


def load_snapshot(d, k):
    """The k-th grasp's step-start snapshot in d (the folders NN_*_start in order of their step number)."""
    if not d or not os.path.isdir(d):
        return None
    starts = sorted(x for x in os.listdir(d) if x.endswith("_start") and os.path.exists(os.path.join(d, x, "meta.json")))
    if not starts:
        return None
    if k >= len(starts):
        return None
    sel = starts[k]
    with open(os.path.join(d, sel, "meta.json"), encoding="utf-8") as fh:
        meta = json.load(fh)
    return dict(meta=meta, dir=os.path.join(d, sel))


# ====================================================================== search (an author's aid)

def search(scene, desc, tool_map, which, effects, n_out=8, share_from=None, share=None, only_port=None, band=0.08):
    """For the description's grasp by tool `which`: candidate anchors on its target near its Share, from each free working port,
    approached straight along the port's line (a stand-off point 25 mm back), scored by the checks. Prints the best as Pose JSON."""
    flat = [a for s in desc["Steps"] for a in s["Actions"]]
    specs = specs_from_authored(scene, desc, tool_map)
    world = World(scene)
    # earlier authored grasps first (their tools and the tissue they moved)
    gi = next(i for i, a in enumerate(flat) if a.get("Verb") == "grasp" and a.get("Tool") == which)
    a = flat[gi]
    for spec in specs:
        if spec["desc_tool"] == which:
            break
        out = {}
        check_grasp(world, spec, out)
        world.other_tools.append((spec["tool"], out["final_caps"]))
        drag_tissue(world, spec["target"], out["work_np"], out["moved_by"])
    target = a["Structure"]
    tis = scene["tissues"][target]
    line = tis["line"]
    share = a.get("Share", 0.5) if share is None else share
    R = tis["V"]
    if len(line) >= 2:
        seg = np.linalg.norm(np.diff(line, axis=0), axis=1)
        arc = np.concatenate([[0], np.cumsum(seg)])
        s = share * arc[-1]
        j = min(len(seg) - 1, int(np.searchsorted(arc, s, side="right") - 1))
        c_rest = line[j] + (line[j + 1] - line[j]) * ((s - arc[j]) / max(1e-9, seg[j]))
        near = np.where(np.linalg.norm(R - c_rest, axis=1) <= 0.020)[0]
    elif share_from:
        # no centre line: the share as the rank of the distance from another data tissue (0 next to it, 1 the far end)
        dd, _ = cKDTree(scene["tissues"][share_from]["V"]).query(R)
        u = (dd - dd.min()) / max(1e-9, dd.max() - dd.min())
        near = np.where(np.abs(u - share) <= band)[0]
    else:
        print("search: %s has no centre line; give --share-from TISSUE" % target)
        return []
    rng = np.random.default_rng(1)
    if len(near) > 160:
        near = rng.choice(near, 160, replace=False)
    tn = tool_map[which]
    move = None
    for b in flat[gi + 1:]:
        if b.get("Verb") == "retract" and b.get("Tool") == which:
            move = b["Move"]
            break
    held = {}
    for sp in specs:
        if sp["desc_tool"] == which:
            break
        held[sp["port"]] = sp["tool"]
    keep = keep_free_ports(scene, desc["Steps"], gi, which, tool_map)
    cands = []
    N = world.tissue_now[target]
    # outward normals of the target's rest mesh (area weighted)
    T = tis["T"]
    fn = np.cross(R[T[:, 1]] - R[T[:, 0]], R[T[:, 2]] - R[T[:, 0]])
    vn = np.zeros_like(R)
    for c in range(3):
        np.add.at(vn, T[:, c], fn)
    cen = R.mean(0)
    flip = 1.0 if np.einsum("ij,ij->i", vn, R - cen).sum() >= 0 else -1.0
    vn = flip * vn / np.maximum(1e-12, np.linalg.norm(vn, axis=1))[:, None]
    for port in WORKING_PORTS(scene):
        if port in held or port in keep or (only_port and port != only_port):
            continue
        pv = scene["ports"][port]["pivot"]
        for vi in near:
            anchor = world.anchor_now(target, R[vi], 0.004)
            to_port = unit(pv - anchor)
            if vn[vi] @ to_port < 0.2:
                continue      # the surface faces away from the port
            for depth, back in ((0.0005, 0.0), (0.0015, 0.0), (0.0005, 0.008), (0.0005, 0.015)):
                tip = anchor - to_port * depth
                off = np.array([(tip - anchor) @ world.axes[k] for k in ("left", "cranial", "anterior")]) * 1000
                # the stand-off 25 mm back toward the port, or that moved posterior (away from the wall) for the way in
                standoff = (anchor + to_port * 0.025) - world.axes["anterior"] * back
                app = np.array([(standoff - tip) @ world.axes[k] for k in ("left", "cranial", "anterior")]) * 1000
                spec = dict(tool=tn, desc_tool=which, g=scene["tools"][tn], port=port, anchor_rest=R[vi], vertex=int(vi), servo=SERVO, radius=0.004, offset=off.round(1).tolist(),
                            roll=0.0, approach=[app.round(1).tolist()], way=[move] if move else [], target=target, min_points=GRIP_MIN,
                            label="candidate vertex %d from %s" % (vi, port), keep_free=keep, taken=held)
                out = {}
                check_grasp(world, spec, out)
                score = len(out["fails"]) * 100 - out.get("grip_points", 0) + (0 if out.get("pull_mm") is None else (out["pull_mm"][1] - out["pull_mm"][0]))
                cands.append((score, int(vi), port, spec, out))
    cands.sort(key=lambda z: z[0])
    # the pull: for the best grasps that fail on nothing but the pull, other ways of about the asked length, kept within 60 deg
    # of the asked direction (one straight move, or a first move then the rest)
    if move:
        L = float(np.linalg.norm(move))
        m0 = unit(np.asarray(move, float))
        dirs = []
        for l in (-1.0, -0.5, 0.0, 0.5):
            for c in (1.0, 0.5, 0.0, -0.5):
                for an in (-1.0, -0.5, 0.0, 0.5, 1.0):
                    d = unit(np.array([l, c, an]))
                    if np.linalg.norm(d) > 0 and d @ m0 >= 0.5:
                        dirs.append(d)
        ways = [[(d * L * f).round(1).tolist()] for d in dirs for f in (1.0, 0.7)]
        firsts = sorted(dirs, key=lambda d: -(d @ m0))[:10]
        for d1 in firsts:
            for d2 in dirs:
                if d1 @ d2 < 0.95:
                    a1 = d1 * 0.4 * L
                    ways.append([a1.round(1).tolist(), (a1 + d2 * 0.6 * L).round(1).tolist()])
        tried = 0
        best = []
        for score, vi, port, spec, out in cands:
            if tried >= 6:
                break
            if any(not f.startswith("pull:") for f in out["fails"]):
                continue
            tried += 1
            for wy in ways:
                sp = dict(spec)
                sp["way"] = wy
                sp["pull_only"] = True
                o = {}
                check_grasp(world, sp, o)
                if o["pass"]:
                    end = np.asarray(wy[-1], float)
                    best.append((-(end @ m0) - o.get("grip_points", 0) * 0.01, vi, port, sp, o))
        best.sort(key=lambda z: z[0])
        print("search %s: %d passing grasp + pull pairs (the pull nearest the asked direction first)" % (which, len(best)))
        for sc_, vi, port, sp, o in best[:n_out]:
            pose = {"Port": port, "Vertex": vi, "Radius": 4, "Offset": sp["offset"], "Roll": 0, "Approach": [{"At": sp["approach"][0]}]}
            print("  vertex %d port %s grip %d pull %s way %s" % (vi, port, o.get("grip_points", 0), o.get("pull_mm"), sp["way"]))
            print("    " + json.dumps(pose))
    print("search %s (%s on %s at share %.2f): %d candidates" % (which, tn, target, share, len(cands)))
    for score, vi, port, spec, out in cands[:n_out]:
        pose = {"Port": port, "Vertex": vi, "Radius": 4, "Offset": spec["offset"], "Roll": 0, "Approach": [{"At": spec["approach"][0]}]}
        print("  score %.1f vertex %d port %s grip %d pull %s fails %s" % (score, vi, port, out.get("grip_points", 0), out.get("pull_mm"), out["fails"][:2]))
        print("    " + json.dumps(pose))
    return cands


# ====================================================================== main

def manifest_flags(manifest):
    with open(manifest, encoding="utf-8") as fh:
        man = json.load(fh)
    toks = man["player_flags"].split()
    flags, i = {}, 0
    while i < len(toks):
        t = toks[i]
        if t.startswith("-"):
            v = toks[i + 1] if i + 1 < len(toks) and not toks[i + 1].startswith("-") else ""
            flags[t] = v
            i += 2 if v else 1
        else:
            i += 1
    return man, flags


def effects_before_exposure(desc):
    """The description's effects before its first grasp (liver_lift), in order (the table tilt is the scene's own blend)."""
    out = []
    for s in desc["Steps"]:
        for a in s["Actions"]:
            if a.get("Verb") == "grasp":
                return out
            if a.get("Verb") == "effect" and a.get("Effect") not in ("table_tilt",):
                out.append(a["Effect"])
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--authored", default=DEFAULT_AUTHORED)
    ap.add_argument("--manifest", default=DEFAULT_MANIFEST)
    ap.add_argument("--project", default=None)
    ap.add_argument("--snapshots", default=None)
    ap.add_argument("--n7-log", default=DEFAULT_N7_LOG)
    ap.add_argument("--only", choices=["authored", "n7"], default=None)
    ap.add_argument("--search", default=None)
    ap.add_argument("--share-from", default=None, help="with --search on a tissue without a centre line: shares measured from this tissue")
    ap.add_argument("--share", type=float, default=None, help="with --search: this share instead of the description's")
    ap.add_argument("--band", type=float, default=0.08, help="with --search and --share-from: the share's half width")
    ap.add_argument("--port", default=None, help="with --search: this port only")
    ap.add_argument("--json", default=None)
    ap.add_argument("--selftest", action="store_true")
    ap.add_argument("--no-servo", action="store_true", help="model the authored grasp without -surgeo-lap-grasp-servo 1")
    ap.add_argument("--unsettled-ok", action="store_true", help="with --snapshots: use start snapshots that did not settle (-surgeo-world-snapshot-settle)")
    a = ap.parse_args()
    global SERVO
    SERVO = not a.no_servo
    if a.selftest:
        return selftest()
    if a.snapshots:
        # NVIDIA's qualification runs on a settled state only (grasp_qualification.py): the start snapshots must say so
        if not os.path.isdir(a.snapshots):
            print("cannot check: no snapshot folder " + a.snapshots)
            return 2
    if not os.path.exists(a.manifest):
        print("cannot check: no manifest " + a.manifest)
        return 2
    man, flags = manifest_flags(a.manifest)
    project = a.project or man["project"]
    desc = read_description(a.authored)
    effects = effects_before_exposure(desc)
    try:
        scene = load_scene(project, man["scene"], effects, flags)
    except (OSError, KeyError, ValueError) as e:
        print("cannot check: " + str(e))
        return 2
    tmap = default_tool_map(scene)
    if a.search:
        search(scene, desc, tmap, a.search, effects, share_from=a.share_from, share=a.share, only_port=a.port, band=a.band)
        return 0
    ok = True
    report = {}
    if a.only in (None, "authored"):
        specs = specs_from_authored(scene, desc, tmap)
        print("authored_check: %d authored grasps in %s (%s)" % (len(specs), os.path.basename(a.authored), "snapshots " + a.snapshots if a.snapshots else "rest meshes + moves " + ", ".join(list(MOVES_IN_ORDER) + effects)))
        if not specs:
            print("  FAIL no authored grasp (no action with a Pose)")
            ok = False
        if a.snapshots:
            records = {}
            for name in sorted(os.listdir(a.snapshots)):
                base = os.path.join(a.snapshots, name)
                mp = os.path.join(base, "meta.json")
                if not os.path.isfile(mp): continue
                with open(mp, encoding="utf-8") as f:
                    meta = json.load(f)
                key = (meta["title"], meta["phase"])
                if key in records:
                    print("cannot check: ambiguous snapshot", key)
                    return 2
                records[key] = dict(meta=meta, dir=base)
            for spec in specs:
                key = spec["snapshot_key"]
                snap = records.get(key)
                # Legacy start frames may precede an organ move: diagnostic only.
                if not snap and a.unsettled_ok:
                    snap = records.get((key[0], "start"))
                    if snap: ok = False
                if not snap or (not snap["meta"].get("settled") and not a.unsettled_ok):
                    print("cannot check: missing or unsettled grasp snapshot", key)
                    return 2
                if not snap["meta"].get("settled") or snap["meta"].get("phase") == "start":
                    print("DIAGNOSTIC ONLY: missing settled pre-grasp evidence", key)
                    ok = False
                spec["snapshot"] = snap
        res = run_specs(scene, specs, a.snapshots)
        report["authored"] = [{k: v for k, v in r.items() if k not in ("final_caps", "moved_by", "work_np")} for r in res]
        if not all(r["pass"] for r in res):
            ok = False
    if a.only in (None, "n7") and a.n7_log and os.path.exists(a.n7_log):
        with open(os.path.join(project, man["plan"]) if not os.path.isabs(man["plan"]) else man["plan"], encoding="utf-8") as fh:
            n7desc = json.load(fh)
        specs = specs_from_n7(scene, a.n7_log, n7desc, tmap)
        print("authored_check: N7's %d grasps from %s (they must FAIL)" % (len(specs), os.path.basename(a.n7_log)))
        res = run_specs(scene, specs)
        report["n7"] = [{k: v for k, v in r.items() if k not in ("final_caps", "moved_by", "work_np")} for r in res]
        if not specs or any(r["pass"] for r in res):
            print("  FAIL: an N7 grasp passes (the check cannot tell N7's empty grasps from good ones)")
            ok = False
    if a.json:
        with open(a.json, "w", encoding="utf-8") as fh:
            json.dump(report, fh, indent=1, default=lambda o: o.tolist() if hasattr(o, "tolist") else str(o))
    print("authored_check: " + ("ok" if ok else "FAIL"))
    return 0 if ok else 1


# ====================================================================== self-test

def selftest():
    """A synthetic scene: a ball of tissue under a flat lining, a static block above it to one side, two ports. A grasp straight down
    onto the ball passes; one from the port beyond the block fails on the static organ; one 15 mm off the ball fails on the grip; a pull into the block
    fails on the room; snapshot mode reads a written snapshot to the same verdicts."""
    def ball(c, r, n=12):
        V, T = [], []
        for i in range(n + 1):
            th = math.pi * i / n
            for j in range(2 * n):
                ph = math.pi * j / n
                V.append(c + r * np.array([math.sin(th) * math.cos(ph), math.sin(th) * math.sin(ph), math.cos(th)]))
        for i in range(n):
            for j in range(2 * n):
                a, b = i * 2 * n + j, i * 2 * n + (j + 1) % (2 * n)
                c2, d = (i + 1) * 2 * n + j, (i + 1) * 2 * n + (j + 1) % (2 * n)
                T += [[a, c2, b], [b, c2, d]]
        return np.array(V), np.array(T)

    def box(lo, hi):
        lo, hi = np.array(lo, float), np.array(hi, float)
        V = np.array([[x, y, z] for x in (lo[0], hi[0]) for y in (lo[1], hi[1]) for z in (lo[2], hi[2])])
        T = np.array([[0, 1, 3], [0, 3, 2], [4, 6, 7], [4, 7, 5], [0, 4, 5], [0, 5, 1], [2, 3, 7], [2, 7, 6], [0, 2, 6], [0, 6, 4], [1, 5, 7], [1, 7, 3]])
        return V, T

    Vb, Tb = ball(np.array([0.0, 0.0, 0.0]), 0.02, 24)
    Vs, Ts = box([0.005, -0.02, 0.03], [0.05, 0.02, 0.06])
    Vl, Tl = box([-0.2, -0.2, -0.2], [0.2, 0.2, 0.12])
    Tl = Tl[:, ::-1]      # faces in
    scene = dict(axes=dict(left=np.array([1.0, 0, 0]), cranial=np.array([0, 1.0, 0]), anterior=np.array([0, 0, 1.0])),
                 ports={"P1": dict(pivot=np.array([0.0, 0.0, 0.12]), inside=0.02, diameter=0.005, forward=np.array([0, 0, -1.0])),
                        "P2": dict(pivot=np.array([0.045, 0.0, 0.12]), inside=0.02, diameter=0.005, forward=np.array([0, 0, -1.0]))},
                 tools={"G": dict(kind=1, r=0.0025, open_deg=26, tip_z=0.439, hinge_z=0.43, reach=0.001)},
                 tissues={"blob": dict(object="blob", kind="organ", V=Vb, T=Tb, line=np.array([[0, -0.02, 0], [0, 0.02, 0]]), pinned=np.zeros((0, 3)))},
                 statics=[dict(name="block", V=Vs, T=Ts, V0=Vs, particle=False, moved=False)], lining=dict(name="lining", V=Vl, T=Tl), effects=[])
    top = int(np.argmax(Vb[:, 2]))
    base = dict(tool="G", desc_tool="g1", g=scene["tools"]["G"], anchor_rest=Vb[top], radius=0.004, offset=[0, 0, -0.5], roll=0.0, approach=[[0, 0, 25]],
                target="blob", min_points=3, keep_free=set(), taken={})
    cases = [("straight down onto the ball, pulled up and away", dict(port="P1", way=[[-15, 0, 15]]), True, ""),
             ("from the port beyond the block", dict(port="P2"), False, "block"),
             ("15 mm off the ball", dict(port="P1", offset=[0, 0, 15], way=[]), False, "grip"),
             ("pulled into the block", dict(port="P1", way=[[20, 0, 25]]), False, "pull"),
             ("in a taken port", dict(port="P1", taken={"P1": "other"}, way=[]), False, "held by"),
             ("servo creep onto the top, pulled up and away", dict(port="P1", vertex=4 * 48 + 24, servo=True, way=[[-15, 0, 15]]), True, ""),
             ("servo on the far side (faces away)", dict(port="P1", vertex=int(np.argmin(Vb[:, 2])), servo=True, approach=[], way=[]), False, "faces away")]
    bad = 0
    for snap_mode in (False, True):
        world = World(scene)
        if snap_mode:
            d = tempfile.mkdtemp(prefix="authored_selftest_")
            os.makedirs(os.path.join(d, "statics"))
            sdir = os.path.join(d, "06_x_start")
            os.makedirs(sdir)
            Vb.astype("<f4").tofile(os.path.join(sdir, "tissue_0.f32"))
            for k, (V, T) in enumerate([(Vl, Tl), (Vs, Ts)]):
                V.astype("<f4").tofile(os.path.join(d, "statics", "%d_v0.f32" % k))
                T.astype("<i4").tofile(os.path.join(d, "statics", "%d.i32" % k))
            meta = dict(step=6, title="x", phase="start", frame_axes=dict(left=[1, 0, 0], cranial=[0, 1, 0], anterior=[0, 0, 1]), particles=0, organs=["blob"],
                        tissues=[dict(name="blob", organ=0, points=len(Vb), file="tissue_0.f32")], tools=[],
                        statics=[dict(name="lining", lining=True, file="statics/0_v0.f32", tris="statics/0.i32"), dict(name="block", lining=False, file="statics/1_v0.f32", tris="statics/1.i32")])
            with open(os.path.join(sdir, "meta.json"), "w") as fh:
                json.dump(meta, fh)
            world = World(scene, load_snapshot(d, 0))
        for name, over, want, why in cases:
            spec = dict(base)
            spec.update(over)
            spec["label"] = name
            out = {}
            got = check_grasp(world, spec, out)
            okc = got == want and (want or any(why in f for f in out["fails"]))
            print("selftest %s %s: %s (wanted %s)%s" % ("snapshot" if snap_mode else "rest", name, "PASS" if got else "FAIL", "PASS" if want else "FAIL " + why,
                                                     "" if okc else "  <-- WRONG: " + "; ".join(out["fails"])))
            bad += 0 if okc else 1
    print("selftest: " + ("ok" if bad == 0 else "%d wrong" % bad))
    return 0 if bad == 0 else 1


if __name__ == "__main__":
    sys.exit(main())

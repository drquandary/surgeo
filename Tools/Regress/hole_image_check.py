"""Holes and seams in what the scope shows, read from a run's saved pictures (offline; the player-side check is (o), DissectWorld.SeeThrough.cs).

Looks inside the scope's round image of each step still (shots_*/NN_*.png, the scope ones: black corners round a lit disc,
and "camera": "scope" in the .labels.json beside a still) and of a sample of the video frames (video/frame_NNNNN.jpg), and finds places where the picture shows
something through a gap:
  slit     a small region whose colour is off its surroundings toward pale, blue or purple (less red: the share of red in R+G+B at least
           0.07 under the ring round it), flat inside (brightness spread at most 5.5) and cut off sharply at its edge (the largest one-pixel
           step across the edge at least 0.35 of the region's contrast). Wall slits (run L1 still 09: the lining's white slits, the purple
           veins behind it, the white rod) are of this kind.
  opening  a flat, dark, grey region (the clear colour: nothing drawn there; brightness under 80, saturation under 0.25, spread under 4)
           of 60 pixels or more, enclosed by tissue (not at the disc's rim, its ring 5 to 7 pixels out 70 % or more coloured tissue) and not part of an
           instrument (instruments are large, dark, grey and shaded: spread 4 or more).
Left out on purpose: specular highlights (brighter than the ring in every channel and either under 60 pixels, or peaked: spread 8 or more
or the top 2 % at 225 or more, under 600 pixels), dark marks of the same hue (vessels drawn on tissue, shadows: more red, not less),
anything on an instrument or along its edge.
Every picture is first scaled to 720 rows, so the pixel counts below are 720-row pixels (a 1280 x 720 still's disc is about 385000).

A picture FAILS when its slits and openings cover HOLE_PX (600) pixels or more, or its largest region is LARGEST_PX (300) or more, or its
openings cover OPENING_PX (150) or more. The run fails when any scope still fails, or VIDEO_SHARE (10 %) or more of the sampled scope
video frames fail. Calibration (2026-12-09, see the report): the adrenal runs with the lining slab (wall_adrenal: worst 509 / 270,
camwall_adrenal: 0) pass; run L1's still 09 (1357 px, largest 395), K4's 09 (1544 / 359) and F1's 09 (an opening of 1673) fail.
Known misses: large lit sheets of another colour (the mesentery's yellow between bowel loops, L1 still 04) are not slits; the
player-side check (o) is the one that tells a gap by depth. Known false hits: soft pale blotches of the wall's own texture and small
sharp highlight flecks can count as slits (a few hundred pixels a still).

  python hole_image_check.py RUN_DIR [--video-every 40] [--out DIR] [--no-video]     (marked-up PNGs of failing pictures in DIR,
                                                                                       default RUN_DIR/holecheck)
  python hole_image_check.py --image PICTURE [--out DIR]                              (one picture: its numbers and a marked-up PNG)
  python hole_image_check.py --selftest
PIL and numpy; scipy.ndimage when it is installed (faster), else the plain numpy/python versions below (same results).
"""
import glob
import json
import os
import sys
from collections import deque

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

try:
    from scipy import ndimage as _ndi
except ImportError:      # pragma: no cover - the fallback is exercised by --selftest with HAVE_SCIPY forced off
    _ndi = None
HAVE_SCIPY = _ndi is not None

ROWS = 720
T_RESIDUAL = 24.0        # colour distance (RGB) from the local median for a pixel to be a candidate
MIN_AREA = 15
REDC_MAX = -0.07         # red share under the ring's by at least this
ISTD_MAX = 5.5
CRISP_MIN = 0.35
HOLE_PX, LARGEST_PX, OPENING_PX = 600, 300, 150
VIDEO_SHARE = 0.10
EIGHT = np.ones((3, 3), bool)


# ---- the few image operations, with scipy or without
def _dilate(m, it=1):
    if HAVE_SCIPY:
        return _ndi.binary_dilation(m, structure=EIGHT, iterations=it)
    for _ in range(it):
        p = np.pad(m, 1)
        o = np.zeros_like(m)
        for dy in range(3):
            for dx in range(3):
                o |= p[dy:dy + m.shape[0], dx:dx + m.shape[1]]
        m = o
    return m


def _erode(m):
    if HAVE_SCIPY:
        return _ndi.binary_erosion(m, structure=EIGHT)
    p = np.pad(m, 1)
    o = np.ones_like(m)
    for dy in range(3):
        for dx in range(3):
            o &= p[dy:dy + m.shape[0], dx:dx + m.shape[1]]
    return o


def _label(m):
    """8-connected labels 1..n in scan order of each region's first pixel (as scipy.ndimage.label)."""
    if HAVE_SCIPY:
        return _ndi.label(m, structure=EIGHT)
    H, W = m.shape
    lab = np.zeros((H, W), np.int32)
    n = 0
    ys, xs = np.nonzero(m)
    for y0, x0 in zip(ys.tolist(), xs.tolist()):
        if lab[y0, x0]:
            continue
        n += 1
        lab[y0, x0] = n
        q = deque([(y0, x0)])
        while q:
            y, x = q.popleft()
            for yy in (y - 1, y, y + 1):
                if yy < 0 or yy >= H:
                    continue
                for xx in (x - 1, x, x + 1):
                    if 0 <= xx < W and m[yy, xx] and not lab[yy, xx]:
                        lab[yy, xx] = n
                        q.append((yy, xx))
    return lab, n


def _objects(lab, n):
    """Bounding slices of labels 1..n (None for an empty label)."""
    if HAVE_SCIPY:
        return _ndi.find_objects(lab, n)
    out = [None] * n
    ys, xs = np.nonzero(lab)
    if len(ys) == 0:
        return out
    l = lab[ys, xs] - 1
    y0 = np.full(n, 1 << 30); y1 = np.full(n, -1); x0 = np.full(n, 1 << 30); x1 = np.full(n, -1)
    np.minimum.at(y0, l, ys); np.maximum.at(y1, l, ys); np.minimum.at(x0, l, xs); np.maximum.at(x1, l, xs)
    for i in range(n):
        if y1[i] >= 0:
            out[i] = (slice(int(y0[i]), int(y1[i]) + 1), slice(int(x0[i]), int(x1[i]) + 1))
    return out


def _box(x, k):
    p = k // 2
    c = np.pad(x, ((p + 1, p), (p + 1, p)), mode="edge").cumsum(0).cumsum(1)
    return (c[k:, k:] - c[:-k, k:] - c[k:, :-k] + c[:-k, :-k]) / (k * k)


# ---- one picture
def load(path):
    im = Image.open(path).convert("RGB")
    if im.size[1] != ROWS:
        im = im.resize((max(1, round(im.size[0] * ROWS / im.size[1])), ROWS), Image.BILINEAR)
    return im


def is_scope_view(path, im=None):
    """True for the scope's round image: the four corners are black round a lit disc, and its .labels.json (when there is one) says "scope"."""
    lj = os.path.splitext(path)[0] + ".labels.json"
    if os.path.exists(lj):
        try:
            if json.load(open(lj, encoding="utf-8")).get("camera") != "scope":
                return False
        except (OSError, ValueError):
            pass
    a = np.asarray(im if im is not None else load(path)).astype(np.float32).mean(2)
    k = max(8, a.shape[0] // 12)
    corners = np.concatenate([a[:k, :k].ravel(), a[:k, -k:].ravel(), a[-k:, :k].ravel(), a[-k:, -k:].ravel()])
    on = a > 8
    if float((corners < 8).mean()) < 0.95 or float(on.mean()) < 0.2:
        return False
    # the lit part is a disc: 90 % of it inside the circle of its own area round its centre, and that circle 90 % lit
    yy, xx = np.mgrid[0:a.shape[0], 0:a.shape[1]]
    cy, cx, r = yy[on].mean(), xx[on].mean(), np.sqrt(on.sum() / np.pi)
    circ = (yy - cy) ** 2 + (xx - cx) ** 2 < r * r
    return float((on & circ).sum()) >= 0.9 * on.sum() and float((on & circ).sum()) >= 0.9 * circ.sum()


def analyse(im, disc=True):
    """The slits and openings of one picture (PIL RGB, 720 rows). disc=False: the whole picture less a 10 pixel border is looked at
    (a crop from inside the disc). Returns (regions, inner mask); each region a dict with kind, x, y, area, colour, ring colour, and its mask."""
    a = np.asarray(im).astype(np.float32)
    H, W = a.shape[:2]
    lum = a.mean(2)
    yy, xx = np.mgrid[0:H, 0:W]
    if disc:
        on = lum > 8
        if on.sum() < 1000:
            return [], np.zeros((H, W), bool)
        cy, cx = yy[on].mean(), xx[on].mean()
        r = np.sqrt(on.sum() / np.pi)
        inner = (yy - cy) ** 2 + (xx - cx) ** 2 < (r - 10) ** 2
    else:
        inner = np.zeros((H, W), bool)
        inner[10:H - 10, 10:W - 10] = True
    fill = a.copy()
    fill[~inner] = a[inner].mean(0)
    q = Image.fromarray(fill.astype(np.uint8)).resize((max(1, W // 4), max(1, H // 4)), Image.BOX).filter(ImageFilter.MedianFilter(9)).resize((W, H), Image.BILINEAR)
    res = a - np.asarray(q).astype(np.float32)      # against the local median (a window of about 36 pixels)
    con = np.sqrt((res ** 2).sum(2))
    mxc = a.max(2)
    sat_px = (mxc - a.min(2)) / np.maximum(mxc, 1.0)
    # instruments: large, dark, grey, shaded regions, grown by 6 pixels
    tl, tn = _label(inner & (sat_px < 0.3) & (lum < 110))
    tool = np.zeros((H, W), bool)
    if tn:
        idx = tl.ravel()
        cnt = np.bincount(idx, minlength=tn + 1)[1:]
        s1 = np.bincount(idx, weights=lum.ravel(), minlength=tn + 1)[1:]
        s2 = np.bincount(idx, weights=(lum * lum).ravel(), minlength=tn + 1)[1:]
        sd = np.sqrt(np.maximum(s2 / np.maximum(cnt, 1) - (s1 / np.maximum(cnt, 1)) ** 2, 0))
        big = np.nonzero((cnt >= 1500) & (sd >= 4.0))[0] + 1
        if len(big):
            tool = _dilate(np.isin(tl, big), 6)
    out = []
    # openings: flat dark grey, not an instrument
    s7 = np.sqrt(np.maximum(_box(lum * lum, 7) - _box(lum, 7) ** 2, 0))
    ol, on_ = _label(inner & (sat_px < 0.25) & (lum < 80) & (s7 < 2.5))
    for i, sl in enumerate(_objects(ol, on_), 1):
        if sl is None:
            continue
        m = ol[sl] == i
        A = int(m.sum())
        if A < 60 or tool[sl][m].mean() > 0.3 or lum[sl][m].std() >= 4.0:
            continue
        # enclosed by tissue: not at the disc's rim (an instrument coming in), and its ring 70 % or more coloured tissue (not an instrument's own shade)
        # (the region stops about 3 pixels short of its edge, where the 7 x 7 spread rises: the ring is 5 to 7 pixels out)
        y0, y1 = max(0, sl[0].start - 9), min(H, sl[0].stop + 9)
        x0, x1 = max(0, sl[1].start - 9), min(W, sl[1].stop + 9)
        mm = ol[y0:y1, x0:x1] == i
        d1 = _dilate(mm, 4)
        ring = _dilate(d1, 3) & ~d1
        if (ring & ~inner[y0:y1, x0:x1]).any():
            continue
        tissue = (sat_px[y0:y1, x0:x1] >= 0.3) & (lum[y0:y1, x0:x1] >= 60)
        if tissue[ring].mean() < 0.7:
            continue
        ys, xs = np.nonzero(m)
        out.append(dict(kind="opening", x=int(xs.mean() + sl[1].start), y=int(ys.mean() + sl[0].start), area=A,
                        colour=a[sl][m].mean(0).round().astype(int).tolist(), ring=None, y0=sl[0].start, x0=sl[1].start, mask=m))
    # slits: brighter-than-median and darker-than-median candidates labelled apart (a pale rod beside a purple vein are two regions)
    cand = inner & (con > T_RESIDUAL)
    up = res.mean(2) > 0
    l1, n1 = _label(cand & up)
    l2, n2 = _label(cand & ~up)
    for lab, n in ((l1, n1), (l2, n2)):
        for i, sl in enumerate(_objects(lab, n), 1):
            if sl is None:
                continue
            y0, y1 = max(0, sl[0].start - 7), min(H, sl[0].stop + 7)
            x0, x1 = max(0, sl[1].start - 7), min(W, sl[1].stop + 7)
            m = lab[y0:y1, x0:x1] == i
            A = int(m.sum())
            if A < MIN_AREA:
                continue
            d2 = _dilate(m, 2)
            ring = _dilate(d2, 4) & ~d2 & inner[y0:y1, x0:x1] & ~cand[y0:y1, x0:x1]
            if ring.sum() < 6 or tool[y0:y1, x0:x1][m].mean() > 0.3:
                continue
            sub = a[y0:y1, x0:x1]
            c = sub[m]
            mc, rc = c.mean(0), sub[ring].mean(0)
            dl = mc - rc
            cl = c.mean(1)
            istd, top = float(cl.std()), float(np.percentile(cl, 98))
            sat = (mc.max() - mc.min()) / max(1.0, mc.max())
            if mc.mean() < 80 and sat < 0.25:
                continue      # dark and grey: the openings test
            bright = dl.min() >= 10 and cl.mean() >= rc.mean() + 20
            if bright and (A < 60 or ((istd >= 8 or top >= 225) and A < 600)):
                continue      # a specular highlight
            redc = mc[0] / max(1.0, mc.sum()) - rc[0] / max(1.0, rc.sum())
            if redc > REDC_MAX or istd > ISTD_MAX:
                continue
            steps = []
            for dy, dx in ((0, 1), (0, -1), (1, 0), (-1, 0)):
                sh = np.roll(np.roll(sub, dy, 0), dx, 1)
                e = m & ~np.roll(np.roll(m, dy, 0), dx, 1)
                if e.any():
                    steps.append(np.where(e[..., None], np.abs(sub - sh), 0).sum(2))
            st = np.max(np.stack(steps), 0)
            bnd = m & ~_erode(m) & (st > 0)
            crisp = float(np.median(st[bnd]) / max(1.0, np.abs(dl).sum())) if bnd.any() else 0.0
            if crisp < CRISP_MIN:
                continue
            ys, xs = np.nonzero(m)
            out.append(dict(kind="slit", x=int(xs.mean() + x0), y=int(ys.mean() + y0), area=A, colour=mc.round().astype(int).tolist(),
                            ring=rc.round().astype(int).tolist(), redc=round(float(redc), 3), crisp=round(crisp, 2), y0=y0, x0=x0, mask=m))
    out.sort(key=lambda r: -r["area"])
    return out, inner


def verdict(regions):
    px = sum(r["area"] for r in regions)
    big = max([r["area"] for r in regions] or [0])
    op = sum(r["area"] for r in regions if r["kind"] == "opening")
    return dict(hole_px=px, largest=big, opening_px=op, regions=len(regions), fail=px >= HOLE_PX or big >= LARGEST_PX or op >= OPENING_PX)


def near_organ(path, x, y, scale):
    """The labelled organ nearest a point (the still's .labels.json; its pixel units), or ''."""
    lj = os.path.splitext(path)[0] + ".labels.json"
    try:
        d = json.load(open(lj, encoding="utf-8"))
    except (OSError, ValueError):
        return ""
    best, bd = "", 1e18
    for o in d.get("organs", []):
        if o.get("kind") != "tissue":
            continue
        dd = (o.get("mean_x", o.get("x", 0)) - x / scale) ** 2 + (o.get("mean_y", o.get("y", 0)) - y / scale) ** 2
        if dd < bd:
            best, bd = o.get("name", ""), dd
    return best


def mark_up(im, regions, out_png, title=""):
    ov = np.asarray(im).copy()
    for r in regions:
        sub = ov[r["y0"]:r["y0"] + r["mask"].shape[0], r["x0"]:r["x0"] + r["mask"].shape[1]]
        sub[r["mask"]] = (0, 255, 0) if r["kind"] == "slit" else (0, 128, 255)
    im2 = Image.fromarray(ov)
    d = ImageDraw.Draw(im2)
    for r in regions:
        rad = 10 + int(np.sqrt(r["area"]))
        d.ellipse((r["x"] - rad, r["y"] - rad, r["x"] + rad, r["y"] + rad), outline=(255, 255, 0), width=2)
    if title:
        d.text((8, 8), title, fill=(255, 255, 0))
    im2.save(out_png)


def check_picture(path, out_dir=None, disc=True):
    im = load(path)
    regions, _ = analyse(im, disc)
    v = verdict(regions)
    scale = ROWS / float(Image.open(path).size[1])
    v["worst"] = [(r["kind"], r["area"], r["x"], r["y"], near_organ(path, r["x"], r["y"], scale)) for r in regions[:3]]
    if out_dir and (v["fail"] or regions):
        os.makedirs(out_dir, exist_ok=True)
        v["marked"] = os.path.join(out_dir, os.path.splitext(os.path.basename(path))[0] + "_holes.png")
        mark_up(im, regions, v["marked"], "%s: %d px in %d regions, largest %d, openings %d: %s" % (
            os.path.basename(path), v["hole_px"], v["regions"], v["largest"], v["opening_px"], "FAIL" if v["fail"] else "PASS"))
    return v


def _where(w):
    return ", ".join("%s %d px at (%d, %d)%s" % (k, a, x, y, " near " + o if o else "") for k, a, x, y, o in w)


def check_run(run_dir, video_every=40, out_dir=None, video=True):
    """Lines for the summary and the verdict: (lines, ok or None when there is no scope picture)."""
    out_dir = out_dir or os.path.join(run_dir, "holecheck")
    lines, stills, bad = [], [], []
    for f in sorted(glob.glob(os.path.join(run_dir, "shots_*", "*.png"))):
        b = os.path.basename(f)
        if b.endswith("_labels.png") or b.endswith("_holes.png") or not is_scope_view(f):
            continue
        v = check_picture(f, out_dir)
        stills.append((b, v))
        if v["fail"]:
            bad.append((b, v))
    frames = sorted(glob.glob(os.path.join(run_dir, "video", "frame_*.jpg")))[::max(1, video_every)] if video else []
    vt, vbad = 0, []
    for f in frames:
        im = load(f)
        if not is_scope_view(f, im):
            continue
        vt += 1
        regions, _ = analyse(im)
        v = verdict(regions)
        if v["fail"]:
            vbad.append((os.path.basename(f), v))
            if len(vbad) <= 12:
                os.makedirs(out_dir, exist_ok=True)
                mark_up(im, regions, os.path.join(out_dir, os.path.basename(f)[:-4] + "_holes.png"), "%s: %d px, largest %d, openings %d: FAIL" % (
                    os.path.basename(f), v["hole_px"], v["largest"], v["opening_px"]))
    if not stills and not vt:
        return ["  (i) holes and seams in the pictures: no scope still or video frame: n/a"], None
    ok = not bad and (vt == 0 or len(vbad) < VIDEO_SHARE * vt)
    worst = max(stills, key=lambda s: s[1]["hole_px"]) if stills else None
    lines.append("  (i) holes and seams in the pictures (slits of another colour with sharp edges, and flat dark openings, inside the scope's image): "
                 "%d of %d scope stills fail, %d of %d sampled video frames fail (every %d); limits per picture %d px, largest %d px, openings %d px "
                 "(720-row pixels); marked-up pictures in %s: %s" % (len(bad), len(stills), len(vbad), vt, video_every, HOLE_PX, LARGEST_PX, OPENING_PX,
                                                                      out_dir, "PASS" if ok else "FAIL"))
    for b, v in sorted(bad, key=lambda s: -s[1]["hole_px"])[:8]:
        lines.append("        still %s: %d px in %d regions, largest %d, openings %d; worst: %s" % (b, v["hole_px"], v["regions"], v["largest"], v["opening_px"], _where(v["worst"])))
    if worst and not bad:
        b, v = worst
        lines.append("        worst still %s: %d px in %d regions, largest %d (under the limits)%s" % (b, v["hole_px"], v["regions"], v["largest"], "; " + _where(v["worst"]) if v["worst"] else ""))
    if vbad:
        lines.append("        video frames failing: %s" % ", ".join("%s (%d px, largest %d)" % (b[6:-4], v["hole_px"], v["largest"]) for b, v in vbad[:12]) + (" ..." if len(vbad) > 12 else ""))
    return lines, ok


# ---- --selftest: drawn pictures (no files) and the real crops in selfcheck_fixtures/holes_*.png
def _synthetic(kind, seed=1):
    """A 1280 x 720 scope picture: an orange shaded disc with soft texture; kind adds a pale sharp slit, a soft highlight cluster, a black
    opening, or an instrument (a shaded grey bar)."""
    rng = np.random.RandomState(seed)
    H, W = 720, 1280
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    shade = 0.75 + 0.25 * np.cos((xx - 640) / 500.0) * np.cos((yy - 360) / 400.0)
    base = np.stack([170 * shade, 80 * shade, 55 * shade], 2) + rng.normal(0, 1.2, (H, W, 1))
    a = base.copy()
    if kind == "slit":      # a pale wedge 70 x 8 and a purple sliver 40 x 5, sharp edged (run L1 still 09)
        a[400:408, 500:570] = (176, 124, 100)
        for k in range(30):
            a[300 + k, 600 + k // 3:612 - k // 4] = (176, 124, 100)
        a[450:455, 700:740] = (100, 56, 66)
        a[200:212, 760:800] = (180, 126, 102)
    if kind == "highlight":      # round soft specular spots
        for cy, cx in ((300, 500), (310, 530), (320, 560), (500, 700), (505, 720)):
            d2 = (yy - cy) ** 2 + (xx - cx) ** 2
            a += (np.exp(-d2 / 30.0) * 80.0)[..., None] * np.array([0.6, 1.0, 1.1])
    if kind == "opening":
        a[250:300, 560:660] = (40, 36, 36)
    if kind == "tool":      # a shaded grey shaft
        for y in range(330, 390):
            a[y, 300:900] = 30 + 40 * np.sin((y - 330) / 60.0 * np.pi)
    a = np.clip(a, 0, 255)
    a[(yy - 360) ** 2 + (xx - 640) ** 2 > 400 ** 2] = 1
    return Image.fromarray(a.astype(np.uint8))


SELF_FIXTURES = [      # real crops from inside the disc (disc=False), file, expected fail
    ("holes_L1_09_lining_slits.png", True),      # run L1 still 09: the lining's slits and the veins behind it
    ("holes_F1_09_opening.png", True),           # run F1 still 09: the black opening above the gall bladder
    ("holes_wall_adrenal_13_clean.png", False),  # run wall_adrenal still 13 (lining slab on): clean lining and bowel
    ("holes_L1_04_highlights.png", False),       # run L1 still 04: the clumped highlights on a bowel loop
]


def selftest():
    global HAVE_SCIPY
    bad = []
    want = {"plain": False, "slit": True, "highlight": False, "opening": True, "tool": False}
    for k, w in want.items():
        regions, _ = analyse(_synthetic(k))
        v = verdict(regions)
        if v["fail"] != w:
            bad.append("synthetic %s: fail=%s (%d px, largest %d, openings %d), expected %s" % (k, v["fail"], v["hole_px"], v["largest"], v["opening_px"], w))
    if not _synthetic("plain") or not is_scope_view("no_such.png", _synthetic("plain")):
        bad.append("the disc test does not see a synthetic scope picture")
    d = os.path.join(os.path.dirname(os.path.abspath(__file__)), "selfcheck_fixtures")
    for name, w in SELF_FIXTURES:
        p = os.path.join(d, name)
        if not os.path.exists(p) or os.path.getsize(p) > 200 * 1024:
            bad.append("%s: missing or over 200 KB" % name)
            continue
        regions, _ = analyse(Image.open(p).convert("RGB"), disc=False)
        v = verdict(regions)
        if v["fail"] != w:
            bad.append("%s: fail=%s (%d px, largest %d, openings %d), expected %s" % (name, v["fail"], v["hole_px"], v["largest"], v["opening_px"], w))
    # the plain numpy path gives the same regions as scipy
    if HAVE_SCIPY:
        im = _synthetic("slit")
        r1 = [(r["kind"], r["area"], r["x"], r["y"]) for r in analyse(im)[0]]
        HAVE_SCIPY = False
        try:
            r2 = [(r["kind"], r["area"], r["x"], r["y"]) for r in analyse(im)[0]]
        finally:
            HAVE_SCIPY = True
        if r1 != r2:
            bad.append("numpy path differs from scipy: %s vs %s" % (r2[:4], r1[:4]))
    print("hole_image_check selftest FAIL: " + "; ".join(bad) if bad else "hole_image_check selftest OK (%d drawn pictures, %d real crops)" % (len(want), len(SELF_FIXTURES)))
    return 1 if bad else 0


if __name__ == "__main__":
    args = sys.argv[1:]
    if "--selftest" in args:
        sys.exit(selftest())

    def opt(k, default=None):
        if k in args:
            i = args.index(k)
            v = args[i + 1]
            del args[i:i + 2]
            return v
        return default
    out = opt("--out")
    every = int(opt("--video-every", "40"))
    img = opt("--image")
    novideo = "--no-video" in args
    if novideo:
        args.remove("--no-video")
    if img:
        v = check_picture(img, out or os.path.join(os.path.dirname(os.path.abspath(img)), "holecheck"), disc=is_scope_view(img))
        print("%s: %d px in %d regions, largest %d, openings %d: %s; worst: %s%s" % (os.path.basename(img), v["hole_px"], v["regions"], v["largest"],
              v["opening_px"], "FAIL" if v["fail"] else "PASS", _where(v["worst"]), "; marked " + v["marked"] if "marked" in v else ""))
        sys.exit(0)
    for r in args:
        lines, ok = check_run(r, every, out, not novideo)
        print("\n".join(lines))

"""Scores scope frames (round field, black ring) against the bands of 27 real laparoscopic frames.

The real measurements (tissue_real.json, from the instasurg harness: the same measurement code, the real field
cropped to the round field) give per-criterion bands (outward rounded min..max over the real frames). A sim frame is
measured inside the round field: the disc at the image centre with radius 0.92 times the field radius (the field
radius found from the black ring: the largest radius whose ring is still mostly lit), and the spectral terms on the
square inscribed in that disc.

    python3 lapscore.py tissue_real.json frame.png [frame.png ...]
"""
import json, sys
import numpy as np
from PIL import Image
from scipy import ndimage

SPEC_T = 0.92
FMAX = 350


def hue_hist(px, bins=36):
    mx = px.max(axis=1); mn = px.min(axis=1); d = mx - mn
    sat = np.where(mx > 1e-6, d / np.maximum(mx, 1e-6), 0.0)
    r, g, b = px[:, 0], px[:, 1], px[:, 2]
    h = np.zeros_like(mx); nz = d > 1e-6
    i = (mx == r) & nz; h[i] = ((g[i] - b[i]) / d[i]) % 6
    i = (mx == g) & nz; h[i] = (b[i] - r[i]) / d[i] + 2
    i = (mx == b) & nz; h[i] = (r[i] - g[i]) / d[i] + 4
    h = (h / 6.0 + 0.25) % 1.0
    hist, _ = np.histogram(h, bins=bins, range=(0, 1), weights=sat)
    t = hist.sum()
    return (hist / t if t > 0 else hist), sat


def radial(sq_rgb, w_equiv):
    lum = 0.2126 * sq_rgb[..., 0] + 0.7152 * sq_rgb[..., 1] + 0.0722 * sq_rgb[..., 2]
    s = lum.shape[0] // 2 * 2
    sq = lum[:s, :s]
    sq = sq - sq.mean()
    F = np.fft.fftshift(np.fft.fft2(sq * np.outer(np.hanning(s), np.hanning(s))))
    P = np.abs(F) ** 2
    yy, xx = np.mgrid[0:s, 0:s]
    k = np.sqrt((xx - s // 2) ** 2 + (yy - s // 2) ** 2).astype(int)
    prof = np.bincount(k.ravel(), P.ravel()) / np.maximum(np.bincount(k.ravel()), 1)
    return np.arange(len(prof)) * (w_equiv / s), prof


def field(img):
    h, w, _ = img.shape
    cy, cx = h / 2.0, w / 2.0
    yy, xx = np.mgrid[0:h, 0:w]
    rr = np.sqrt((yy + 0.5 - cy) ** 2 + (xx + 0.5 - cx) ** 2)
    lit = img.max(axis=2) > 24 / 255.0
    R = 0.0
    for r in np.arange(0.2 * h, 0.75 * w, 2.0):
        ring = (rr >= r) & (rr < r + 2) & (yy > 1) & (yy < h - 2)
        if ring.sum() == 0: break
        if lit[ring].mean() > 0.6: R = r
        else: break
    return rr, R, cy, cx


def measure(path):
    img = np.asarray(Image.open(path).convert("RGB"), dtype=np.float32) / 255.0
    rr, R, cy, cx = field(img)
    mask = rr < 0.92 * R
    px = img[mask]
    hh, sat = hue_hist(px)
    nw = px.min(axis=1) > SPEC_T
    nw2 = np.zeros(mask.shape, bool); nw2[mask] = nw
    lab, n = ndimage.label(nw2, structure=np.ones((3, 3)))
    sizes = np.bincount(lab.ravel())[1:] if n else np.array([])
    lum = 0.2126 * px[:, 0] + 0.7152 * px[:, 1] + 0.0722 * px[:, 2]
    # Square inscribed in the disc; the real frames' frequency axis is in cycles per field width (the crop width,
    # about the field diameter), so this one is too.
    half = int(0.92 * R / np.sqrt(2))
    sq = img[int(cy) - half:int(cy) + half, int(cx) - half:int(cx) + half]
    f, p = radial(sq, 2 * R)

    def bp(lo, hi):
        s = (f >= lo) & (f < hi); return float(p[s].sum())
    tot = bp(8, FMAX)
    s = (f >= 16) & (f < 128) & (p > 0)
    return {
        "hue_hist": hh.tolist(), "spec_frac": float(nw.mean()), "spec_n": int(nw.sum()),
        "spec_cc_big_frac": float(sizes[sizes >= 4].sum() / max(sizes.sum(), 1)) if n else 0.0,
        "sat_mean": float(sat.mean()), "sat_colored_frac": float((sat > 0.20).mean()),
        "lum_mean": float(lum.mean()), "fine_frac": bp(64, 256) / tot if tot > 0 else 0.0,
        "beyond_frac": bp(256, FMAX) / tot if tot > 0 else 0.0,
        "slope_beta": float(np.polyfit(np.log10(f[s]), np.log10(p[s]), 1)[0]) if s.sum() > 3 else 0.0,
        "field_radius_frac": float(R / img.shape[0]),
    }


CRITERIA = [("hue_r_pooled", 4), ("spec_frac", 5), ("spec_cc_big_frac", 4), ("sat_mean", 4), ("sat_colored_frac", 4),
            ("lum_mean", 4), ("fine_frac", 4), ("beyond_frac", 5), ("slope_beta", 3)]


def band(v, dec):
    v = np.asarray(v, float); q = 10 ** dec
    return float(np.floor(v.min() * q) / q), float(np.ceil(v.max() * q) / q)


def bands(rows):
    H = np.array([r["hue_hist"] for r in rows]); n = len(rows)
    loo = [np.corrcoef(H[j], (H.sum(0) - H[j]) / (n - 1))[0, 1] for j in range(n)]
    out = {"hue_r_pooled": band(loo, 4)}
    for key, dec in CRITERIA[1:]:
        vals = [r[key] for r in rows if key != "spec_cc_big_frac" or r["spec_n"] >= 20]
        out[key] = band(vals, dec)
    med = {key: float(np.median([r[key] for r in rows])) for key, _ in CRITERIA[1:]}
    med["hue_r_pooled"] = float(np.median(loo))
    return out, H.mean(0), med


def main():
    rows = json.load(open(sys.argv[1]))
    B, pooled, med = bands(rows)
    print("criterion".ljust(18), "real band".ljust(22), "real median")
    for key, _ in CRITERIA:
        print(key.ljust(18), ("%.4f..%.4f" % B[key]).ljust(22), "%.4f" % med[key])
    for path in sys.argv[2:]:
        m = measure(path)
        m["hue_r_pooled"] = float(np.corrcoef(m["hue_hist"], pooled)[0, 1])
        ins = 0; tot = 0; parts = []
        for key, _ in CRITERIA:
            lo, hi = B[key]
            if key == "spec_cc_big_frac" and m["spec_n"] < 20:
                parts.append("%s=n/a" % key); continue
            ok = lo <= m[key] <= hi
            tot += 1; ins += ok
            parts.append("%s=%.4f%s" % (key, m[key], "" if ok else ("(LOW)" if m[key] < lo else "(HIGH)")))
        print("%s  IN %d/%d  field r=%.2fH  %s" % (path.split("/")[-1], ins, tot, m["field_radius_frac"], "  ".join(parts)))


if __name__ == "__main__":
    main()

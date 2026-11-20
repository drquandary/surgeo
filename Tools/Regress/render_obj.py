"""Software render of OBJ objects from a logged scope view (catalog frame), z-buffered, flat shaded, one colour per object.
usage: render_obj.py OUT.png FOV EYE(x,y,z) ALONG UP file.obj[:objname=rgb ...] ..."""
import sys, numpy as np
from PIL import Image
out, fov = sys.argv[1], float(sys.argv[2])
eye = np.array([float(v) for v in sys.argv[3].split(",")]); fwd = np.array([float(v) for v in sys.argv[4].split(",")]); up = np.array([float(v) for v in sys.argv[5].split(",")])
fwd /= np.linalg.norm(fwd); right = np.cross(up, fwd); right /= np.linalg.norm(right); up = np.cross(fwd, right)
W, H = 960, 540
f = 0.5 * H / np.tan(np.radians(fov) / 2)
img = np.zeros((H, W, 3)); zb = np.full((H, W), np.inf)
def load(path):
    objs = {}; cur = "all"; vs = []
    for line in open(path):
        if line.startswith("o ") or line.startswith("g "): cur = line.split(None, 1)[1].strip(); objs.setdefault(cur, [])
        elif line.startswith("v "): vs.append([float(t) for t in line.split()[1:4]])
        elif line.startswith("f "):
            idx = [int(t.split("/")[0]) for t in line.split()[1:]]
            for k in range(1, len(idx) - 1): objs.setdefault(cur, []).append((idx[0] - 1, idx[k] - 1, idx[k + 1] - 1))
    return np.array(vs), objs
spec = sys.argv[6:]
cols = {}
for s in spec:
    path, _, rest = s.partition(":")
    V, objs = load(path)
    want = dict(kv.split("=") for kv in rest.split(";")) if rest else {"*": "200,120,90"}
    for name, tris in objs.items():
        c = want.get(name, want.get("*"))
        if c is None or not tris: continue
        col = np.array([float(t) for t in c.split(",")]) / 255
        T = np.array(tris)
        cen = V[T].mean(1)
        keep = (np.linalg.norm(cen - eye, axis=1) < 0.16) & (((cen - eye) @ fwd) > 0.005)
        T = T[keep]
        P = V - eye
        cx, cy, cz = P @ right, P @ up, P @ fwd
        for a, b, d in T:
            zs = cz[[a, b, d]]
            if (zs < 0.005).any(): continue
            xs = W / 2 + f * cx[[a, b, d]] / zs; ys = H / 2 - f * cy[[a, b, d]] / zs
            x0, x1 = int(max(0, np.floor(xs.min()))), int(min(W - 1, np.ceil(xs.max()))); y0, y1 = int(max(0, np.floor(ys.min()))), int(min(H - 1, np.ceil(ys.max())))
            if x0 > x1 or y0 > y1: continue
            n = np.cross(V[b] - V[a], V[d] - V[a]); nn = np.linalg.norm(n)
            if nn == 0: continue
            n /= nn; shade = 0.25 + 0.75 * abs(n @ fwd)
            gx, gy = np.meshgrid(np.arange(x0, x1 + 1) + 0.5, np.arange(y0, y1 + 1) + 0.5)
            det = (ys[1] - ys[2]) * (xs[0] - xs[2]) + (xs[2] - xs[1]) * (ys[0] - ys[2])
            if abs(det) < 1e-9: continue
            l0 = ((ys[1] - ys[2]) * (gx - xs[2]) + (xs[2] - xs[1]) * (gy - ys[2])) / det
            l1 = ((ys[2] - ys[0]) * (gx - xs[2]) + (xs[0] - xs[2]) * (gy - ys[2])) / det
            l2 = 1 - l0 - l1
            m = (l0 >= 0) & (l1 >= 0) & (l2 >= 0)
            if not m.any(): continue
            z = 1 / (l0 / zs[0] + l1 / zs[1] + l2 / zs[2])
            sub = zb[y0:y1 + 1, x0:x1 + 1]
            w = m & (z < sub)
            sub[w] = z[w]
            img[y0:y1 + 1, x0:x1 + 1][w] = col * shade
Image.fromarray((np.clip(img, 0, 1) * 255).astype(np.uint8)).save(out)
print("ok", out)

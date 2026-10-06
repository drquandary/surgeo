"""Contact sheet of pictures: sheet.py out.jpg cols width img...  (each picture scaled to width, its name under it)."""
import sys
from PIL import Image, ImageDraw
out, cols, w = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
ims = []
for p in sys.argv[4:]:
    im = Image.open(p).convert("RGB")
    h = int(im.height * w / im.width)
    im = im.resize((w, h))
    ims.append((p.split("/")[-1], im))
if not ims: sys.exit(0)
h = max(i.height for _, i in ims) + 16
rows = (len(ims) + cols - 1) // cols
S = Image.new("RGB", (cols * w, rows * h), (30, 30, 30))
d = ImageDraw.Draw(S)
for k, (n, im) in enumerate(ims):
    x, y = (k % cols) * w, (k // cols) * h
    S.paste(im, (x, y))
    d.text((x + 3, y + im.height + 2), n[:40], fill=(230, 230, 230))
S.save(out, quality=85)

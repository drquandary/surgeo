"""Compare regression runs side by side: their metrics in one table and the stills of each step in one picture.

    python compare_runs.py CASE TAG1 TAG2 [TAG3 ...] [--out DIR] [--steps 08,09,11,13]

Reads D:\\SurgeoArchive\\regress\\TAG\\regress_CASE_TAG.md (the metrics regress.py wrote) and shots_CASE\\*.png. Writes
compare_CASE_TAG1_TAG2....md (a table, the baseline column first, the best value of each row marked) and one
compare_CASE_STEP.jpg per step: the runs' stills side by side, labelled.
"""
import argparse, glob, json, os, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
REG = r"D:\SurgeoArchive\regress"
sys.path.insert(0, HERE)
import regress  # noqa: E402


def metrics(case, tag):
    p = os.path.join(REG, tag, "regress_%s_%s.md" % (case, tag))
    if not os.path.exists(p):
        return None
    t = open(p, encoding="utf-8", errors="replace").read()
    m = re.search(r"Metrics:\s*```\s*(\{.*?\})\s*```", t, re.S)
    return json.loads(m.group(1)) if m else None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("case")
    ap.add_argument("tags", nargs="+")
    ap.add_argument("--out", default=os.path.join(REG, "compare"))
    ap.add_argument("--steps", default="")
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)
    base = json.load(open(regress.BASE)).get(a.case, {}).get("metrics", {})
    runs = [(t, metrics(a.case, t)) for t in a.tags]
    keys = list(regress.RULES.keys())
    lines = ["# %s: %s" % (a.case, " vs ".join(a.tags)), "", "| metric | baseline | " + " | ".join(a.tags) + " |",
             "|---|---|" + "---|" * len(a.tags)]
    for k in keys:
        vals = [m.get(k) if m else None for _, m in runs]
        if all(v is None for v in vals) and k not in base:
            continue
        way = regress.RULES[k][0]
        nums = [v for v in vals if isinstance(v, (int, float))]
        best = (min(nums) if way == "low" else max(nums)) if nums else None
        cells = [("**%s**" % v if v == best and len(nums) > 1 else str(v)) if v is not None else "-" for v in vals]
        lines.append("| %s (%s) | %s | %s |" % (k, way, base.get(k, "-"), " | ".join(cells)))
    rep = os.path.join(a.out, "compare_%s_%s.md" % (a.case, "_".join(a.tags)))
    open(rep, "w", encoding="utf-8").write("\n".join(lines) + "\n")
    print("\n".join(lines))
    try:
        from PIL import Image, ImageDraw
    except ImportError:
        return
    shots = {t: {os.path.basename(p): p for p in glob.glob(os.path.join(REG, t, "shots_%s" % a.case, "*.png"))} for t in a.tags}
    names = sorted(set().union(*[set(s) for s in shots.values()]))
    want = [s.strip() for s in a.steps.split(",") if s.strip()]
    for n in names:
        if want and not any(n.startswith(w) for w in want):
            continue
        ims = []
        for t in a.tags:
            p = shots[t].get(n)
            im = Image.open(p).convert("RGB") if p else Image.new("RGB", (1280, 720), (40, 40, 40))
            im = im.crop((240, 0, 1040, 720)).resize((480, 432))
            ImageDraw.Draw(im).text((8, 8), t, fill=(255, 255, 0))
            ims.append(im)
        sheet = Image.new("RGB", (480 * len(ims), 432))
        for i, im in enumerate(ims):
            sheet.paste(im, (480 * i, 0))
        sheet.save(os.path.join(a.out, "compare_%s_%s.jpg" % (a.case, os.path.splitext(n)[0])), quality=88)
    print("stills: %s" % a.out)


if __name__ == "__main__":
    main()

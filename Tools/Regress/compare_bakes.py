"""Compare the same static grid bakes in two recorded player logs."""

import argparse
import re
import sys
from pathlib import Path


BAKE_RE = re.compile(r"static-levelset: '(.+?)': (.+?) in (\d+) ms; (.+ grid .+)")
CACHE_RE = re.compile(r"\bstatic-cache:\s*(.*)$")
CACHE_VALUE_RE = re.compile(r"([A-Za-z_]\w*)=(-?\d+)")
CACHE_FIELDS = (
    "hits",
    "misses",
    "writes",
    "verified",
    "errors",
    "read_bytes",
    "written_bytes",
    "cache_ms",
)


class BakeRun(dict):
    """Organ bakes keyed by name, with an optional static-cache summary."""

    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self.cache = {}


def parse(folder):
    logs = list(Path(folder).glob("lprobe_*.log"))
    if len(logs) != 1:
        raise ValueError("Expected one player log")

    bakes = BakeRun()
    for line in logs[0].read_text(errors="replace").splitlines():
        match = BAKE_RE.search(line)
        if match:
            name, stats, ms, grid = match.groups()
            if name in bakes:
                raise ValueError("Duplicate bake " + name)
            bakes[name] = (int(ms), stats, grid)

        cache_match = CACHE_RE.search(line)
        if cache_match:
            values = {
                key: int(value)
                for key, value in CACHE_VALUE_RE.findall(cache_match.group(1))
            }
            bakes.cache.update(values)

    return bakes


def print_cache(label, run):
    cache = getattr(run, "cache", {})
    fields = [f"{key}={cache[key]}" for key in CACHE_FIELDS if key in cache]
    if fields:
        print(f"cache {label}: " + " ".join(fields))


def compare(first, second, require_all=True):
    common = first.keys() & second.keys()
    if not common:
        raise ValueError("No common surface bakes")

    missing = sorted(first.keys() - second.keys())
    extra = sorted(second.keys() - first.keys())
    diff = sorted(k for k in common if first[k][1:] != second[k][1:])
    a, b = (sum(run[k][0] for k in common) for run in (first, second))

    print(
        f"{len(common)} shared organs out of {len(first)} and {len(second)}; "
        f"{len(diff)} changed summaries"
    )
    if missing:
        print("Missing from second run:", *missing, sep="\n")
    if extra:
        print(f"Extra organs in second run: {len(extra)}")

    print(
        f"Time in shared bakes: {a / 1000:.3f} -> {b / 1000:.3f} s. "
        f"Difference {(a - b) / 1000:.3f} s."
    )

    if b:
        speedup = f"{a / b:.2f}x"
    elif a:
        speedup = "inf"
    else:
        speedup = "n/a"
    print(f"speedup: {speedup}; time saved: {(a - b) / 1000:.3f} s")

    print_cache("first", first)
    print_cache("second", second)

    if diff:
        print("Changed:", *diff, sep="\n")

    failed = bool(diff) or (require_all and bool(missing))
    return int(failed)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("first", help="folder containing the first player log")
    parser.add_argument("second", help="folder containing the second player log")
    parser.add_argument(
        "--allow-missing",
        "--allow-missing-surfaces",
        action="store_true",
        dest="allow_missing",
        help="allow first-run organs to be absent from the second run",
    )
    args = parser.parse_args(argv)

    try:
        first = parse(args.first)
        second = parse(args.second)
        return compare(
            first,
            second,
            require_all=not args.allow_missing,
        )
    except (OSError, ValueError) as exc:
        print(f"Error: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())

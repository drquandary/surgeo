import re
import sys
from pathlib import Path

CATEGORIES = (
    "static-solid: particles projected",
    "Dissect world: far from rest at step",
    "Lap expose search:",
    "Hook trace",
    "Hook path:",
    "Lap shaft-guard:",
    "Plan (world):",
)
NUM = r"[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?"
NUMBER_RE = re.compile(NUM)
CLOCK_RE = re.compile(r"\b\d{1,2}:\d{2}:\d{2}(?:\.\d+)?\b")
TIME_LABEL_RE = re.compile(
    r"(?i)\b(?:[a-z0-9_]+_)?(?:time|timestamp|elapsed|duration|dt|t)"
    rf"(?:_(?:ms|us|ns|s))?\s*[:=]\s*(?:{CLOCK_RE.pattern}|{NUM})"
)
TIME_UNIT_RE = re.compile(
    rf"(?i){NUM}\s*(?:ns|us|ms|msecs?|secs?|seconds?|s)\b(?!\s*[:=])"
)
BEGIN_RE = re.compile(r"\[Surgeo\]\s+Replay:\s+begin\s+step=9\s+trial=([12])(?=\s|$)")
END_RE = re.compile(
    r"\[Surgeo\]\s+Replay:\s+end\s+step=9\s+trial=([12])\s+failures=\d+(?=\s|$)"
)


def observations(line, category):
    text = TIME_LABEL_RE.sub(" ", line.split(category, 1)[1])
    text = CLOCK_RE.sub(" ", text)
    text = TIME_UNIT_RE.sub(" ", text)
    return [float(token) for token in NUMBER_RE.findall(text)]


def read_blocks(path):
    blocks = {1: {}, 2: {}}
    complete = set()
    active = None
    with path.open("r", encoding="utf-8", errors="replace") as stream:
        for line_number, line in enumerate(stream, 1):
            match = BEGIN_RE.search(line)
            if match:
                trial = int(match.group(1))
                if active is not None or trial in complete:
                    raise ValueError("overlapping or duplicate replay block")
                active = trial
                blocks[trial] = {category: [] for category in CATEGORIES}
                continue
            match = END_RE.search(line)
            if match:
                trial = int(match.group(1))
                if active != trial:
                    raise ValueError(f"unexpected replay end at line {line_number}")
                complete.add(trial)
                active = None
                continue
            if active is not None:
                for category in CATEGORIES:
                    if category in line:
                        blocks[active][category].append(
                            (line_number, observations(line, category))
                        )
    if active is not None or complete != {1, 2}:
        missing = ", ".join(str(trial) for trial in (1, 2) if trial not in complete)
        raise ValueError(f"incomplete replay block(s), missing trial(s): {missing}")
    return blocks


def first_difference(left, right):
    for index, (left_event, right_event) in enumerate(zip(left, right), 1):
        left_line, left_values = left_event
        right_line, right_values = right_event
        for value_index, (left_value, right_value) in enumerate(
            zip(left_values, right_values), 1
        ):
            if left_value != right_value:
                return f"event {index}, value {value_index}, lines {left_line}/{right_line}: {left_value:.17g} != {right_value:.17g}"
        if len(left_values) != len(right_values):
            return f"event {index}, value {min(len(left_values), len(right_values)) + 1}, lines {left_line}/{right_line}: {tuple(left_values)} != {tuple(right_values)}"
    if len(left) != len(right):
        index = min(len(left), len(right))
        if index < len(left):
            line, values = left[index]
            return f"event {index + 1}, lines {line}/-: {tuple(values)} != <missing>"
        line, values = right[index]
        return f"event {index + 1}, lines -/{line}: <missing> != {tuple(values)}"
    return None


def compare_samples(path):
    sample_re = re.compile(
        r"\[Surgeo\]\s+Replay sample\s+age=(\d+)\s+sim=\S+\s+applied=([+-]?\d+)\s+hash=(\S+)"
    )
    samples = {1: {}, 2: {}}
    active = None
    with path.open("r", encoding="utf-8", errors="replace") as stream:
        for line_number, line in enumerate(stream, 1):
            begin = BEGIN_RE.search(line)
            if begin:
                active = int(begin.group(1))
            elif END_RE.search(line):
                active = None
            elif active is not None:
                match = sample_re.search(line)
                if not match:
                    continue
                age = int(match.group(1))
                if age in samples[active]:
                    raise ValueError(
                        f"duplicate replay sample age={age} trial={active} line={line_number}"
                    )
                samples[active][age] = (
                    line_number,
                    int(match.group(2)),
                    match.group(3),
                )
    ages = set(samples[1]) | set(samples[2])
    for age in sorted(ages):
        if age not in samples[1] or age not in samples[2]:
            trial = 1 if age in samples[1] else 2
            other = 3 - trial
            raise ValueError(
                f"sample age={age} trial={trial} line={samples[trial][age][0]} lacks trial {other} counterpart"
            )
    if not ages:
        return "Replay samples | no samples"
    reports = []
    for label, index in (("hash", 2), ("applied", 1)):
        found = None
        for age in sorted(ages):
            left, right = samples[1][age], samples[2][age]
            if left[index] != right[index]:
                found = f"first different {label} age={age}, lines {left[0]}/{right[0]}: {left[index]} != {right[index]}"
                break
        reports.append(f"Replay samples | {found or 'no differing ' + label}")
    return "\n".join(reports)


def main():
    if len(sys.argv) != 2:
        print("usage: python replay_trace.py RUN_FOLDER", file=sys.stderr)
        return 2
    folder = Path(sys.argv[1])
    try:
        logs = sorted(path for path in folder.glob("lprobe_*.log") if path.is_file())
        if len(logs) != 1:
            raise ValueError(
                f"expected one lprobe_*.log in {folder}, found {len(logs)}"
            )
        blocks = read_blocks(logs[0])
        print(compare_samples(logs[0]))
    except (OSError, ValueError) as error:
        print(f"error: {error}", file=sys.stderr)
        return 1
    print(f"log: {logs[0]}")
    for category in CATEGORIES:
        left, right = blocks[1][category], blocks[2][category]
        result = f"{category} | events trial1={len(left)} trial2={len(right)}"
        if category.startswith("Dissect world:") and [v[:1] for _, v in left] != [
            v[:1] for _, v in right
        ]:
            print(result + " | different solver steps, cannot compare by event index")
            continue
        if category.startswith("static-solid:") and len(left) != len(right):
            print(
                result + " | different rolling windows, cannot compare by event index"
            )
            continue
        difference = first_difference(left, right)
        print(
            result
            + (
                " | first difference " + difference
                if difference
                else " | no differing numeric observations"
            )
        )
    return 0


if __name__ == "__main__":
    sys.exit(main())

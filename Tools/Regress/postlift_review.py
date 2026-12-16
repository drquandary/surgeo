"""Summarize the player log and fail closed on missing or blocked evidence."""

from pathlib import Path
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
import selfcheck_summary


def main(out):
    summary = (out / "summary.txt").read_text(errors="replace")
    logs = list(out.glob("lprobe_*.log"))
    if len(logs) != 1 or "args: " not in summary:
        raise ValueError("Expected one player log and recorded launch flags")
    flags = summary.split("args: ")[-1].splitlines()[0].split()
    log = logs[0].read_text(errors="replace").splitlines()
    if "-surgeo-lap-connected-strokes" in flags:
        import contact_report
        motion = contact_report.format_report(contact_report.parse_lines(log), str(logs[0]))
        (out / "contact_report.txt").write_text(motion + "\n", encoding="utf-8")
        for line in motion.splitlines():
            if line.startswith(("Complete strokes:", "WARNING:")):
                print(line, flush=True)
    events = [
        line
        for line in log
        if "Plan: NOT DONE" in line
        or "Exception:" in line
        or ("Lap grasp-verify:" in line and "held tissue (" in line)
    ]
    complete = "worst exit" in summary and "player exit 0 " in summary
    stops = [line for line in log if "Plan: partial run stopped" in line]
    replay = "-surgeo-lap-replay-step" in flags
    requested = "-surgeo-lap-stop-after-step" in flags or replay
    if replay or "-surgeo-static-cache-dir" in flags:
        from checkpoint_check import review

        try:
            review(out, log, flags, complete)
        except (OSError, KeyError, ValueError, IndexError) as exc:
            print("Diagnostic verification failed", exc, flush=True)
            partial = True
            requested = True
    partial = bool(stops) or requested
    header = (
        stops[-1]
        if stops
        else (
            "Player finished" if complete and not partial else "Partial or abnormal run"
        )
    )
    print(header, *events, sep="\n", flush=True)
    if not complete:
        return 2
    lines = list(selfcheck_summary.summary_lines([str(logs[0])], flags))
    (out / "fast_summary.txt").write_text(
        "\n".join([header, *events, *lines]) + "\n", encoding="utf-8"
    )
    with (out / "snapshot_check.txt").open("w") as f:
        code = subprocess.call(
            [
                sys.executable,
                "-I",
                str(Path(__file__).with_name("authored_check.py")),
                "--authored",
                flags[flags.index("-surgeo-agent-plan-file") + 1],
                "--snapshots",
                str(out / "snap"),
                "--only",
                "authored",
            ],
            stdout=f,
            stderr=subprocess.STDOUT,
        )
    return code or int(
        partial
        or len(events) != 2
        or any("the retraction holds." not in line for line in events)
        or any("FAIL" in line for line in lines)
        or "worst exit 0" not in summary
    )


if __name__ == "__main__":
    sys.exit(main(Path(sys.argv[1])))

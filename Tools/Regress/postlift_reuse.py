"""Guard explicit reuse of a postlift diagnostic player. No Unity process is started."""

from datetime import datetime
from pathlib import Path
import os
import re
import sys

CASE = "data:cholecystectomy@s1233"


def guard(project, archive, builds, tag):
    if not re.fullmatch(r"[a-zA-Z0-9_-]+", tag):
        raise ValueError("Invalid build tag")
    summary = (archive / tag / "summary.txt").read_text(errors="replace")
    first = summary.splitlines()[0]
    build_only = first.startswith(f"regress {tag} cases {CASE} playeronly waiting ")
    if not (
        build_only or first.startswith(f"regress {tag} cases {CASE} player waiting ")
    ) or not first.endswith(f"(project {project})"):
        raise ValueError("Expected a player build for this project and case")
    finished = re.findall(r"^  build done (.+)$", summary, re.M)
    success = "worst exit 0" if build_only else "  player exit 0 "
    if len(finished) != 1 or success not in summary:
        raise ValueError("No single successful player build")
    cutoff = datetime.fromisoformat(finished[0]).timestamp()
    folder = builds / tag / (project.name + "_" + CASE.replace(":", "_"))
    managed = folder / "Surgeo_Data" / "Managed"
    for f in (
        folder / "Surgeo.exe",
        managed / "Surgeo.SurgeryDemo.dll",
        managed / "Surgeo.Runtime.dll",
        managed / "Surgeo.Core.dll",
    ):
        if f.stat().st_size == 0 or f.stat().st_mtime > cutoff + 0.001:
            raise ValueError(f"Missing or modified player artifact: {f}")

    def fail(e):
        raise e

    count = 0
    for directory in ("Assets", "Packages", "ProjectSettings"):
        for parent, _, names in os.walk(project / directory, onerror=fail):
            for name in names:
                file = Path(parent) / name
                if file.stat().st_mtime > cutoff + 0.001:
                    raise ValueError(f"Rebuild required, newer input: {file}")
                count += 1
    print(
        f"Reusing archived {tag} player for settings tests only. Checked {count} project file timestamps."
    )
    print(
        "Timestamps cannot detect deletions or preserved dates. Rebuild for source or asset edits."
    )
    return folder


if __name__ == "__main__":
    try:
        folder = guard(
            Path.cwd(),
            Path("D:/SurgeoArchive/regress"),
            Path("D:/SurgeoBuilds"),
            sys.argv[1],
        )
        checks = [
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-stop-after-step"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-replay-step"),
            ("Surgeo.Runtime.dll", "-surgeo-static-cache-dir"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-hook-path"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-pose-audit"),
            ("Surgeo.Runtime.dll", "-surgeo-lap-hook-wire"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-connected-strokes"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-contact-phase"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-contact-tracking"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-contact-sites"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-contact-bend"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-contact-detour"),
            ("Surgeo.Runtime.dll", "-surgeo-wire-shaft-give"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-contact-retry"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-contact-replan"),
            ("Surgeo.SurgeryDemo.dll", "-surgeo-lap-drawn-guard"),
            ("Surgeo.Runtime.dll", "-surgeo-give-sight-mm"),
        ]
        for requested, (name, flag) in zip(sys.argv[2:], checks):
            dll = folder / "Surgeo_Data" / "Managed" / name
            if int(requested) and flag.encode("utf-16le") not in dll.read_bytes():
                sys.exit(f"Rebuild required for {flag}")
    except (ValueError, OSError) as e:
        sys.exit(str(e))

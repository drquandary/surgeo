"""No GPU or project edits. Check the diagnostic shortcuts against known failures."""

import contextlib
import hashlib
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parent))
import frozen_check
import postlift_reuse


class SpeedChecks(unittest.TestCase):
    def test_parallel_hashes_match_serial(self):
        with tempfile.TemporaryDirectory() as d:
            base = Path(d)
            manifest = base / "manifest.json"
            (base / "generated").mkdir()
            record = dict(sha256=hashlib.sha256(b"ok").hexdigest(), bytes=2)
            files = {"generated/" + k: record for k in ("good", "changed", "missing")}
            manifest.write_text(
                json.dumps(dict(project=d, files=files, generated_dirs=["generated"]))
            )
            for k, v in (("good", "ok"), ("changed", "no"), ("new", "ok")):
                (base / "generated" / k).write_text(v)
            logs = []
            for jobs in (1, 6):
                with contextlib.redirect_stdout(io.StringIO()) as captured:
                    code = frozen_check.check(
                        SimpleNamespace(
                            manifest=str(manifest),
                            project=d,
                            flags=None,
                            flags_file=None,
                            plan=None,
                            jobs=jobs,
                        )
                    )
                self.assertEqual(1, code)
                logs.append(captured.getvalue())
            self.assertEqual(logs[0], logs[1])
            self.assertIn("FAIL (3)", logs[0])

    def test_reuse_checks(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            project = root / "test"
            for name in ("Assets", "Packages", "ProjectSettings"):
                (project / name).mkdir(parents=True)
            report = root / "runs" / "a"
            report.mkdir(parents=True)
            case = postlift_reuse.CASE
            summary = report / "summary.txt"
            summary.write_text(
                f"regress a cases {case} playeronly waiting 2000 (project {project})\n  build done 2099-01-01 00:00:00\ndone, worst exit 0\n"
            )
            player = root / "builds" / "a" / ("test_" + case.replace(":", "_"))
            managed = player / "Surgeo_Data" / "Managed"
            managed.mkdir(parents=True)
            for f in (
                player / "Surgeo.exe",
                managed / "Surgeo.Core.dll",
                managed / "Surgeo.Runtime.dll",
                managed / "Surgeo.SurgeryDemo.dll",
            ):
                f.write_bytes(b"fixture")

            def check():
                return postlift_reuse.guard(
                    project, root / "runs", root / "builds", "a"
                )

            self.assertEqual(check(), player)
            summary.write_text(summary.read_text().replace("2099", "2000"))
            with self.assertRaises(ValueError):
                check()
            summary.write_text(
                summary.read_text()
                .replace("worst exit 0", "worst exit 1")
                .replace("2000", "2099")
            )
            with self.assertRaises(ValueError):
                check()


if __name__ == "__main__":
    unittest.main()

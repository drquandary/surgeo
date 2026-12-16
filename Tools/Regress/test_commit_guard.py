"""Exercise the diagnostic commit guard without launching Unity."""

from pathlib import Path
import subprocess
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
import regress_run as rr


class CommitGuardTests(unittest.TestCase):
    def run_player(self, readings, sizes):
        run = SimpleNamespace(a=SimpleNamespace(commit_reserve=1.5), log=Mock())
        player = Mock(pid=123)
        player.wait.side_effect = [
            subprocess.TimeoutExpired("test", 2) for _ in readings
        ] + [0]
        with (
            patch.object(rr.subprocess, "Popen", return_value=player),
            patch.object(rr.os, "remove"),
            patch.object(rr, "LogTail") as tail,
            patch.object(rr.pcutil, "memory", side_effect=readings),
            patch.object(rr.pcutil, "process_memory", side_effect=sizes),
        ):
            tail.return_value.poll.return_value = None
            error = rr.Run.player(run, "fake", "fake.log", [], 10)
        return player, error, " ".join(c.args[0] for c in run.log.call_args_list)

    def test_external_growth(self):
        player, error, message = self.run_player(
            [(9, 32, 50, 62), (8, 32, 56, 62)], [(0, 2 << 30), (0, 6 << 30)]
        )
        player.terminate.assert_not_called()
        self.assertIsNone(error)
        self.assertIn("min free 6.00", message)
        self.assertIn("peak player 6.00", message)
        self.assertIn("max growth outside player 2.00", message)

    def test_stop_with_no_process_counters(self):
        player, error, message = self.run_player([(9, 32, 61, 62)], [None])
        player.terminate.assert_called_once()
        self.assertIn("low commit", error)
        self.assertIn("min free 1.00", message)


if __name__ == "__main__":
    unittest.main()

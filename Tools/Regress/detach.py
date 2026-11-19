"""Start a command detached from this shell (it outlives the session that started it), output to a log file.

    python detach.py LOG -- COMMAND [ARGS...]

Prints the new process id. Used to start long regression runs from Claude Code or the Surgeo MCP server.
"""
import subprocess, sys


def main():
    if len(sys.argv) < 4 or sys.argv[2] != "--":
        print(__doc__); sys.exit(2)
    log = sys.argv[1]
    cmd = sys.argv[3:]
    flags = 0x00000008 | 0x00000200 | 0x08000000   # DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW
    with open(log, "ab") as f:
        p = subprocess.Popen(cmd, stdout=f, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, creationflags=flags,
                             close_fds=True)
    print(p.pid)


if __name__ == "__main__":
    main()

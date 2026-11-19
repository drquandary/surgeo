"""Compile every kernel of a compute shader with the Windows SDK's fxc (cs_5_0, as Unity does for D3D11), without
starting Unity. Catches syntax and type errors in .compute files before a build.

    python hlsl_check.py PATH.compute [PATH2.compute ...]

Exit 1 if any kernel fails. Shaders that #include Unity's own .hlsl/.cginc files are not supported (DissectWorld,
CtSplat and the like include nothing).
"""
import glob, os, re, subprocess, sys

FXC = sorted(glob.glob(r"C:\Program Files (x86)\Windows Kits\10\bin\10.*\x64\fxc.exe"))


def main():
    if not FXC:
        print("no fxc.exe (Windows SDK) found"); sys.exit(2)
    bad = 0
    for path in sys.argv[1:]:
        src = open(path, encoding="utf-8").read()
        kernels = re.findall(r"^\s*#pragma\s+kernel\s+(\w+)", src, re.M)
        for k in kernels:
            r = subprocess.run([FXC[-1], "/nologo", "/T", "cs_5_0", "/E", k, "/Fo", os.devnull, path],
                               capture_output=True, text=True, errors="replace")
            errs = [l for l in (r.stdout + r.stderr).splitlines() if "error" in l.lower()]
            print("%s %s: %s" % (os.path.basename(path), k, "ok" if r.returncode == 0 else "FAIL"))
            for e in errs[:20]:
                print("  " + e)
            if r.returncode != 0:
                bad = 1
    sys.exit(bad)


if __name__ == "__main__":
    main()

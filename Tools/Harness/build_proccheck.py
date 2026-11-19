"""Build ProcCheck.dll (offline procedure validator) with Unity's Roslyn against the .NET 8 runtime; no .NET SDK needed.

    python build_proccheck.py [OUTDIR]     (default: Tools/Harness/bin)

Compiles ProcCheck/ProcCheck.cs with the sim's Assets/Surgeo/Core/Tissue/ProcedureScript.cs, and writes
ProcCheck.runtimeconfig.json so `dotnet ProcCheck.dll ...` runs it.
"""
import glob, json, os, subprocess, sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
ED = r"C:\Program Files\Unity\Hub\Editor\6000.0.80f1\Editor\Data"


def runtime():
    best = None
    for d in glob.glob(r"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\8.*"):
        v = tuple(int(x) for x in os.path.basename(d).split("."))
        if best is None or v > best[0]:
            best = (v, d)
    return best


def main():
    out = sys.argv[1] if len(sys.argv) > 1 else os.path.join(HERE, "bin")
    os.makedirs(out, exist_ok=True)
    rt = runtime()
    if not rt:
        print("no .NET 8 runtime in C:\\Program Files\\dotnet"); sys.exit(2)
    ver, rdir = rt
    refs = [p for p in glob.glob(os.path.join(rdir, "*.dll"))
            if os.path.basename(p).startswith(("System.", "netstandard", "mscorlib", "Microsoft.Win32.Primitives")) and "Native" not in os.path.basename(p)]
    src = [os.path.join(HERE, "ProcCheck", "ProcCheck.cs"), os.path.join(ROOT, "Assets", "Surgeo", "Core", "Tissue", "ProcedureScript.cs")]
    dll = os.path.join(out, "ProcCheck.dll")
    rsp = os.path.join(out, "ProcCheck.rsp")
    with open(rsp, "w", encoding="utf-8") as f:
        f.write("\n".join(["-nologo", "-target:exe", "-langversion:9.0", "-nostdlib", "-out:" + dll]
                          + ['-r:"%s"' % r for r in refs] + ['"%s"' % s for s in src]))
    r = subprocess.run([os.path.join(ED, "NetCoreRuntime", "dotnet.exe"), os.path.join(ED, "DotNetSdkRoslyn", "csc.dll"), "@" + rsp],
                       capture_output=True, text=True, errors="replace")
    print(r.stdout[-3000:])
    if r.returncode != 0:
        sys.exit(1)
    with open(os.path.join(out, "ProcCheck.runtimeconfig.json"), "w", encoding="utf-8") as f:
        json.dump({"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "%d.%d.0" % ver[:2]}}}, f, indent=2)
    print("built " + dll)


if __name__ == "__main__":
    main()

"""Compile the Surgeo assemblies with Unity's own Roslyn, without starting Unity (about 20 to 60 s).

    python csc_check.py [--project DIR] [--library DIR] [--out DIR] [--asm Core,Runtime,SurgeryDemo,Editor]

Compiles each listed assembly from the tree's sources, in order, each against Unity's engine DLLs, the package
assemblies in a Library\\ScriptAssemblies (the tree's own, or --library from another tree of the same project), and the
Surgeo assemblies compiled just before it. Prints the errors (paths relative to Assets\\Surgeo) and exits 1 if any.
The player build is what counts; this only catches compile errors before a build.
"""
import argparse, glob, json, os, subprocess, sys, tempfile

ED = r"C:\Program Files\Unity\Hub\Editor\6000.0.80f1\Editor\Data"
DEFINES = ["UNITY_6000_0_OR_NEWER", "UNITY_6000_0", "UNITY_2023_1_OR_NEWER", "UNITY_2022_3_OR_NEWER",
           "UNITY_2021_3_OR_NEWER", "UNITY_STANDALONE_WIN", "UNITY_STANDALONE", "ENABLE_INPUT_SYSTEM",
           "ENABLE_LEGACY_INPUT_MANAGER", "UNITY_64", "PLATFORM_STANDALONE_WIN", "PLATFORM_STANDALONE",
           "UNITY_PIPELINE_HDRP", "USING_HDRP", "ENABLE_VR", "ENABLE_XR_MODULE"]
NOWARN = "CS0436,CS1701,CS1702,CS0649,CS0414,CS0169,CS0618,CS0219,CS0168,CS0162,CS0414,CS0067,CS8321"
ASM = {"Core": "Core/Surgeo.Core.asmdef", "Runtime": "Runtime/Surgeo.Runtime.asmdef",
       "HDRP": "Runtime/Rendering/HDRP/Surgeo.Runtime.HDRP.asmdef", "SurgeryDemo": "SurgeryDemo/Surgeo.SurgeryDemo.asmdef",
       "Editor": "Editor/Surgeo.Editor.asmdef"}


def sources(root, asm_dir, other_dirs):
    """The .cs files under asm_dir, less those under a nested asmdef's folder."""
    out = []
    for dp, dn, fn in os.walk(asm_dir):
        if any(os.path.normcase(dp).startswith(os.path.normcase(o)) for o in other_dirs):
            continue
        out += [os.path.join(dp, f) for f in fn if f.endswith(".cs")]
    return out


def main():
    ap = argparse.ArgumentParser()
    here = os.path.dirname(os.path.abspath(__file__))
    ap.add_argument("--project", default=os.path.abspath(os.path.join(here, "..", "..")))
    ap.add_argument("--library", default="")
    ap.add_argument("--out", default=tempfile.gettempdir())
    ap.add_argument("--asm", default="Core,Runtime,HDRP,SurgeryDemo,Editor")
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)   # each worker passes its own --out (the default temp files collide)
    surgeo = os.path.join(a.project, "Assets", "Surgeo")
    lib = a.library or os.path.join(a.project, "Library")
    sa = os.path.join(lib, "ScriptAssemblies")
    if not os.path.isdir(sa):
        print("no " + sa + " (pass --library from a tree that has been opened in Unity)"); sys.exit(2)
    asm_dirs = {k: os.path.normpath(os.path.dirname(os.path.join(surgeo, v))) for k, v in ASM.items()}
    engine = glob.glob(os.path.join(ED, "Managed", "UnityEngine", "*.dll"))
    std = [os.path.join(ED, "NetStandard", "ref", "2.1.0", "netstandard.dll")] + \
        glob.glob(os.path.join(ED, "NetStandard", "compat", "2.1.0", "shims", "netstandard", "*.dll"))
    pkgs = [p for p in glob.glob(os.path.join(sa, "*.dll")) if not os.path.basename(p).startswith("Surgeo.")]
    built = {}
    bad = 0
    for name in a.asm.split(","):
        rel = ASM[name]
        with open(os.path.join(surgeo, rel), encoding="utf-8-sig") as f:
            ad = json.load(f)
        full = ad["name"]
        editor = name == "Editor"
        plat = ad.get("includePlatforms") or []
        refs = std + [e for e in engine if editor or "UnityEditor" not in os.path.basename(e)]
        refs += [p for p in pkgs if editor or not any(t in os.path.basename(p) for t in ("Editor", "Tests", "TestRunner", "CodeGen"))]
        if editor:
            refs += glob.glob(os.path.join(ED, "Managed", "*.dll"))
        refs += [built[r] for r in ad.get("references", []) if r in built]
        refs += [os.path.join(sa, r + ".dll") for r in ad.get("references", []) if r.startswith("Surgeo.") and r not in built
                 and os.path.exists(os.path.join(sa, r + ".dll"))]
        nested = [d for k, d in asm_dirs.items() if k != name and d.startswith(asm_dirs[name] + os.sep)]
        src = sources(surgeo, asm_dirs[name], nested)
        out = os.path.join(a.out, "csccheck_" + full + ".dll")
        defs = DEFINES + (["UNITY_EDITOR", "UNITY_EDITOR_WIN"] if editor else [])
        rsp = os.path.join(a.out, "csccheck_" + full + ".rsp")
        lines = ["-nologo", "-target:library", "-langversion:9.0", "-nowarn:" + NOWARN, "-out:" + out,
                 "-define:" + ";".join(defs)] + (["-unsafe"] if ad.get("allowUnsafeCode") else [])
        seen = set()
        for r in refs:
            k = os.path.basename(r).lower()
            if k in seen:
                continue
            seen.add(k); lines.append('-r:"%s"' % r)
        lines += ['"%s"' % s for s in src]
        with open(rsp, "w", encoding="utf-8") as f:
            f.write("\n".join(lines))
        r = subprocess.run([os.path.join(ED, "NetCoreRuntime", "dotnet.exe"), os.path.join(ED, "DotNetSdkRoslyn", "csc.dll"),
                            "@" + rsp], capture_output=True, text=True, encoding="utf-8", errors="replace")
        errs = [l.replace(surgeo + os.sep, "") for l in r.stdout.splitlines() if ": error " in l]
        print("%s: %d files, exit %d, %d errors" % (full, len(src), r.returncode, len(errs)))
        for e in errs[:40]:
            print("  " + e)
        if r.returncode != 0:
            bad = 1
            if not errs:
                print(r.stdout[-2000:])
        built[full] = out
    sys.exit(bad)


if __name__ == "__main__":
    main()

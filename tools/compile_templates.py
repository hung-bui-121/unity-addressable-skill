#!/usr/bin/env python3
"""Type-check the skill's C# templates without opening a Unity project.

Compiles, from source and in this order:
    UniTask  ->  Unity.ResourceManager  ->  Unity.Addressables  ->  UniTask.Addressables  ->  templates
using the Roslyn compiler that ships inside a Unity Editor install, against that Editor's UnityEngine
module assemblies. Nothing is executed: this proves the templates bind against a given
Addressables + UniTask pair, not that they behave correctly. Runtime behaviour still needs a project,
a content build and "Use Existing Build" play mode (see templates/README.md).

You supply the two packages as unpacked source:

    Addressables  the folder that contains package.json and Runtime/. Either a project's
                  Library/PackageCache/com.unity.addressables@<ver>/, or the registry tarball
                  https://download.packages.unity.com/com.unity.addressables/-/com.unity.addressables-<ver>.tgz
                  (unpacks to package/).
    UniTask       the folder that contains UniTask.asmdef and External/ — in the GitHub repo that is
                  src/UniTask/Assets/Plugins/UniTask/Runtime; in a UPM install it is
                  Library/PackageCache/com.cysharp.unitask@<ver>/Runtime.

Example (one line):

    python tools/compile_templates.py --addressables D:/pkg/addr-2.11.2/package --unitask D:/pkg/UniTask-2.5.11/src/UniTask/Assets/Plugins/UniTask/Runtime

Repeat with each Addressables version you care about. Exit code 0 = zero compile errors.

Known limits
  * Dependencies are compiled without ENABLE_PROFILER (Addressables' profiler code needs
    com.unity.profiling.core, which is not referenced here). The templates are compiled with
    ENABLE_PROFILER + DEVELOPMENT_BUILD by default; pass --no-profiler for the release-shaped variant.
  * Only UnityEngine module assemblies are referenced: sources that use another package
    (UnityEngine.UI, TextMeshPro, ...) will not bind.
  * Scripting defines are approximated for a Windows standalone Mono player on the Editor version found.
"""
import argparse
import glob
import os
import re
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_TEMPLATES = os.path.join(os.path.dirname(HERE), "unity-async-addressables-engineer", "templates")

NOWARN = ("CS0618,CS0649,CS0414,CS0169,CS0067,CS1591,CS0436,CS0108,CS0219,CS0162,CS0168,"
          "CS8632,CS1701,CS1702")


def find_unity_data(explicit):
    """Return (<Editor>/Data folder, version string such as '6000.3.22f1')."""
    candidates = []
    if explicit:
        candidates.append(explicit)
    else:
        roots = [os.path.join(os.environ.get("ProgramFiles", r"C:\Program Files"), "Unity", "Hub", "Editor"),
                 "/Applications/Unity/Hub/Editor",
                 os.path.expanduser("~/Unity/Hub/Editor")]
        for root in roots:
            for d in sorted(glob.glob(os.path.join(root, "*")), key=version_key, reverse=True):
                candidates += [os.path.join(d, "Editor", "Data"),
                               os.path.join(d, "Unity.app", "Contents")]
    for data in candidates:
        if os.path.isfile(os.path.join(data, "DotNetSdkRoslyn", "csc.dll")):
            m = re.search(r"(\d{4}\.\d+\.\d+[abfp]\d+)", data.replace("\\", "/"))
            return data, (m.group(1) if m else "")
    sys.exit("No Unity Editor with DotNetSdkRoslyn/csc.dll found. Pass --unity-data <Editor>/Data "
             "(macOS: <Editor>/Unity.app/Contents).")


def version_key(path):
    return [int(n) for n in re.findall(r"\d+", os.path.basename(path))[:3]] or [0]


def unity_defines(version):
    """UNITY_x_y_OR_NEWER ladder up to the Editor that provides the reference assemblies."""
    m = re.match(r"(\d+)\.(\d+)", version or "")
    major, minor = (int(m.group(1)), int(m.group(2))) if m else (6000, 0)
    d = ["UNITY_5_3_OR_NEWER", "UNITY_5_4_OR_NEWER", "UNITY_5_5_OR_NEWER", "UNITY_5_6_OR_NEWER"]
    for year, minors in ((2017, 4), (2018, 4), (2019, 4), (2020, 3), (2021, 3), (2022, 3), (2023, 2)):
        for mi in range(1, minors + 1):
            if (year, mi) <= (major, minor):
                d.append(f"UNITY_{year}_{mi}_OR_NEWER")
    if major >= 6000:
        d.append("UNITY_6000")
        d += [f"UNITY_{major}_{mi}_OR_NEWER" for mi in range(0, minor + 1)]
    d += ["UNITY_STANDALONE", "UNITY_STANDALONE_WIN", "ENABLE_MONO", "NET_STANDARD_2_0", "NET_STANDARD",
          "NET_STANDARD_2_1", "NETSTANDARD", "NETSTANDARD2_1", "CSHARP_7_OR_LATER", "CSHARP_7_3_OR_NEWER",
          "ENABLE_UNITYWEBREQUEST", "ENABLE_CACHING", "UNITY_ASSERTIONS"]
    return d


def base_refs(data):
    refs = sorted(glob.glob(os.path.join(data, "Managed", "UnityEngine", "UnityEngine*.dll")))
    refs.append(os.path.join(data, "NetStandard", "ref", "2.1.0", "netstandard.dll"))
    for sub in ("netstandard", "netfx"):
        refs += sorted(glob.glob(os.path.join(data, "NetStandard", "compat", "2.1.0", "shims", sub, "*.dll")))
    missing = [r for r in refs if not os.path.isfile(r)]
    if missing or len(refs) < 10:
        sys.exit(f"Reference assemblies not found under {data} (looked for Managed/UnityEngine and NetStandard).")
    return refs


def cs_files(root, exclude=()):
    out = []
    for dirpath, _, names in os.walk(root):
        rel = os.path.relpath(dirpath, root).replace("\\", "/")
        if any(rel == e or rel.startswith(e + "/") for e in exclude):
            continue
        out += [os.path.join(dirpath, n) for n in names if n.endswith(".cs")]
    return sorted(out)


class Compiler:
    def __init__(self, data, outdir, lang):
        self.dotnet = os.path.join(data, "NetCoreRuntime", "dotnet.exe" if os.name == "nt" else "dotnet")
        self.csc = os.path.join(data, "DotNetSdkRoslyn", "csc.dll")
        self.outdir = outdir
        self.lang = lang
        os.makedirs(outdir, exist_ok=True)

    def build(self, name, sources, refs, defines, unsafe=False, show=200):
        if not sources:
            sys.exit(f"[{name}] no .cs files found — check the path you passed.")
        out = os.path.join(self.outdir, name + ".dll")
        rsp = os.path.join(self.outdir, name + ".rsp")
        with open(rsp, "w", encoding="utf-8") as f:
            f.write("-nologo -target:library -nostdlib+ -noconfig -deterministic -debug- -optimize+\n")
            f.write(f"-langversion:{self.lang} -nowarn:{NOWARN}\n")
            if unsafe:
                f.write("-unsafe+\n")
            f.write(f'-out:"{out}"\n')
            f.write("-define:" + ";".join(defines) + "\n")
            for r in refs:
                f.write(f'-r:"{r}"\n')
            for s in sources:
                f.write(f'"{s}"\n')
        p = subprocess.run([self.dotnet, self.csc, "@" + rsp], capture_output=True, text=True)
        lines = [l for l in (p.stdout + p.stderr).splitlines() if l.strip()]
        errors = [l for l in lines if ": error " in l]
        warnings = [l for l in lines if ": warning " in l]
        print(f"[{name}] exit={p.returncode} errors={len(errors)} warnings={len(warnings)}")
        for l in (errors + warnings)[:show]:
            print("   ", l)
        if p.returncode and not errors:
            for l in lines[:20]:
                print("   ", l)
        return out, p.returncode


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0],
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--addressables", required=True, help="unpacked com.unity.addressables (contains Runtime/)")
    ap.add_argument("--unitask", required=True, help="UniTask Runtime folder (contains External/Addressables)")
    ap.add_argument("--templates", default=DEFAULT_TEMPLATES, help="folder of .cs files to check")
    ap.add_argument("--extra", nargs="*", default=[], help="additional .cs files compiled with the templates")
    ap.add_argument("--unity-data", help="<Editor>/Data (default: newest Unity Hub install)")
    ap.add_argument("--out", help="output folder for the intermediate assemblies (default: a temp folder)")
    ap.add_argument("--langversion", default="9.0", help="C# language version (default 9.0)")
    ap.add_argument("--no-profiler", action="store_true",
                    help="compile the templates without ENABLE_PROFILER / DEVELOPMENT_BUILD")
    args = ap.parse_args()

    data, version = find_unity_data(args.unity_data)
    runtime = os.path.join(args.addressables, "Runtime")
    ut_addr = os.path.join(args.unitask, "External", "Addressables")
    for path, what in ((runtime, "--addressables/Runtime"), (ut_addr, "--unitask/External/Addressables")):
        if not os.path.isdir(path):
            sys.exit(f"Not found: {path}  ({what})")

    import tempfile
    outdir = args.out or tempfile.mkdtemp(prefix="skill-templates-")
    print(f"Unity reference assemblies: {version or data}")
    print(f"Addressables: {args.addressables}")
    print(f"UniTask:      {args.unitask}")

    refs = base_refs(data)
    base = unity_defines(version)
    cc = Compiler(data, outdir, args.langversion)

    ut, rc = cc.build("UniTask", cs_files(args.unitask, exclude=("External", "Linq")), refs, base, unsafe=True)
    if rc: sys.exit(1)
    rm, rc = cc.build("Unity.ResourceManager", cs_files(os.path.join(runtime, "ResourceManager")), refs, base,
                      unsafe=True)
    if rc: sys.exit(1)
    ad, rc = cc.build("Unity.Addressables", cs_files(runtime, exclude=("ResourceManager",)), refs + [rm], base,
                      unsafe=True)
    if rc: sys.exit(1)
    uta, rc = cc.build("UniTask.Addressables", cs_files(ut_addr), refs + [ut, rm, ad],
                       base + ["UNITASK_ADDRESSABLE_SUPPORT"])
    if rc: sys.exit(1)

    defines = base + ([] if args.no_profiler else ["ENABLE_PROFILER", "DEVELOPMENT_BUILD"])
    sources = sorted(glob.glob(os.path.join(args.templates, "*.cs"))) + list(args.extra)
    _, rc = cc.build("Templates", sources, refs + [ut, rm, ad, uta], defines)
    print("PASS" if rc == 0 else "FAIL")
    sys.exit(1 if rc else 0)


if __name__ == "__main__":
    main()

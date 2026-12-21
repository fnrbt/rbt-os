#!/usr/bin/env python3
"""Empirical lab probe for language toolchains & Packages/1 closure fit.

Runs real checks against toolchains installed on this host (never fabricates
results for missing tools):
  1. Toolchain inventory (dotnet, python3/uv/pip, go, rustc/cargo, erl/erlc,
     java/javac, node/npm, clang/gcc, wasm-ld).
  2. Real Python pure-wheel zipimport test in an isolated read-only env
     (`python3 -I -S`, PYTHONDONTWRITEBYTECODE=1, read-only .whl & HOME),
     plus CPython stdlib native `.so` audit and zipimport `.so` limitation test.
  3. Real .NET 10 runtime directory audit (managed PE/CLR `.dll` vs native
     `.so`), offline immutable AssemblyLoadContext closure load test with
     DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1, and NativeAOT ILCompiler check.
  4. Real Node.js / npm probe (if installed): read-only module load & cache/
     lifecycle script behavior (`node-gyp` / `postinstall`).
  5. Real `user/dotnet-pal` GCC build + ELF W^X / symbol / dynamic-section
     audit cross-checked against `os/pal_probe.fs` (all 13 RBT_SYS_* syscalls).
  6. Static audit of `user/libc/runtime.c` and `user/libc/build.sh` for
     Linux syscall assumptions and .NET NativeAOT runtime gaps.
"""

from __future__ import annotations

import hashlib
import os
import re
import shutil
import stat
import struct
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent


def run(cmd: list[str], env: dict[str, str] | None = None, cwd: Path | None = None, timeout: int = 30) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        cmd,
        env=env,
        cwd=str(cwd) if cwd else None,
        text=True,
        capture_output=True,
        timeout=timeout,
    )


def banner(title: str) -> None:
    print(f"\n=== {title} ===")


def probe_inventory() -> dict[str, str | None]:
    banner("1. Local Toolchain Inventory")
    tools = [
        "dotnet", "python3", "uv", "pip", "pip3",
        "go", "rustc", "cargo", "erl", "erlc",
        "java", "javac", "node", "npm",
        "clang", "gcc", "ld", "nm", "readelf", "wasm-ld",
    ]
    found: dict[str, str | None] = {}
    for t in tools:
        p = shutil.which(t)
        found[t] = p
        print(f"  {t:8s}: {p if p else 'MISSING'}")
    return found


def has_clr_header(path: Path) -> bool:
    """Return True if file is a PE/PE32+ image with non-zero CLR directory (#14)."""
    try:
        data = path.read_bytes()
    except OSError:
        return False
    if len(data) < 0x180 or data[:2] != b"MZ":
        return False
    pe_off = struct.unpack_from("<I", data, 0x3C)[0]
    if pe_off + 0x18 + 2 > len(data) or data[pe_off:pe_off + 4] != b"PE\x00\x00":
        return False
    opt_off = pe_off + 24
    magic = struct.unpack_from("<H", data, opt_off)[0]
    if magic == 0x020B:
        dd_off = opt_off + 112
    elif magic == 0x010B:
        dd_off = opt_off + 96
    else:
        return False
    if dd_off + 15 * 8 > len(data):
        return False
    clr_rva, clr_size = struct.unpack_from("<II", data, dd_off + 14 * 8)
    return clr_rva != 0 and clr_size != 0


def probe_python(work: Path) -> bool:
    banner("2. Python Pure-Wheel zipimport & Native .so Audit")
    py = shutil.which("python3")
    if not py:
        print("  SKIP: python3 not installed")
        return True

    ver = run([py, "--version"]).stdout.strip()
    print(f"  version: {ver}")

    # Audit CPython stdlib native extension modules (.so).
    audit_code = (
        "import os, sys, sysconfig, glob\n"
        "stdlib = sysconfig.get_path('stdlib')\n"
        "plat = sysconfig.get_path('platstdlib')\n"
        "dyn = os.path.join(plat, 'lib-dynload')\n"
        "so_files = sorted(glob.glob(os.path.join(dyn, '*.so'))) if os.path.isdir(dyn) else []\n"
        "py_files = [f for r, _, fs in os.walk(stdlib) for f in fs if f.endswith('.py')]\n"
        "print(f'stdlib={stdlib}')\n"
        "print(f'lib_dynload_count={len(so_files)}')\n"
        "print(f'stdlib_py_count={len(py_files)}')\n"
        "print(f'sample_so={\", \".join(os.path.basename(x) for x in so_files[:5])}')\n"
    )
    res = run([py, "-I", "-c", audit_code])
    if res.returncode != 0:
        print(f"  FAIL stdlib audit: {res.stderr.strip()}")
        return False
    for line in res.stdout.strip().splitlines():
        print(f"  {line}")

    # Build a real pure-Python wheel (PEP 427) inside work/ro_pkgs.
    ro_home = work / "py_ro_home"
    ro_pkgs = work / "py_ro_pkgs"
    ro_home.mkdir()
    ro_pkgs.mkdir()
    whl_path = ro_pkgs / "rbt_demo-1.0.0-py3-none-any.whl"
    members: dict[str, bytes] = {
        "rbt_demo/__init__.py": b"VERSION = '1.0.0'\n",
        "rbt_demo/mathx.py": b"def add_mul(a, b, c):\n    return (a + b) * c\n",
        "rbt_demo-1.0.0.dist-info/WHEEL": b"Wheel-Version: 1.0\nGenerator: rbt-lab\nRoot-Is-Purelib: true\nTag: py3-none-any\n",
        "rbt_demo-1.0.0.dist-info/METADATA": b"Metadata-Version: 2.1\nName: rbt-demo\nVersion: 1.0.0\n",
    }
    record_lines = []
    with zipfile.ZipFile(whl_path, "w", compression=zipfile.ZIP_STORED) as zf:
        for name, data in sorted(members.items()):
            zf.writestr(name, data)
            digest = hashlib.sha256(data).hexdigest()
            record_lines.append(f"{name},sha256={digest},{len(data)}")
        record_lines.append("rbt_demo-1.0.0.dist-info/RECORD,,")
        zf.writestr("rbt_demo-1.0.0.dist-info/RECORD", ("\n".join(record_lines) + "\n").encode("ascii"))

    # Also build a fake C-extension wheel containing a .so entry.
    native_whl = ro_pkgs / "rbt_cext-1.0.0-cp314-x86_64.whl"
    with zipfile.ZipFile(native_whl, "w", compression=zipfile.ZIP_STORED) as zf:
        zf.writestr("rbt_cext/__init__.py", b"from . import _fast\n")
        zf.writestr("rbt_cext/_fast.cpython-314-x86_64-linux-gnu.so", b"\x7fELF\x02\x01\x01\x00")
        zf.writestr("rbt_cext-1.0.0.dist-info/WHEEL", b"Wheel-Version: 1.0\nRoot-Is-Purelib: false\n")

    # Lock down files & directories read-only before running isolated Python.
    os.chmod(whl_path, 0o444)
    os.chmod(native_whl, 0o444)
    os.chmod(ro_pkgs, 0o555)
    os.chmod(ro_home, 0o555)

    try:
        iso_env = {
            "PATH": os.environ.get("PATH", "/usr/bin:/bin"),
            "HOME": str(ro_home),
            "PYTHONDONTWRITEBYTECODE": "1",
            "PYTHONNOUSERSITE": "1",
            "PYTHONSAFEPATH": "1",
            "TMPDIR": str(ro_home),  # intentionally non-writable
        }
        test_code = (
            "import sys, zipimport\n"
            f"whl = {str(whl_path)!r}\n"
            f"nwhl = {str(native_whl)!r}\n"
            "sys.path.insert(0, whl)\n"
            "import rbt_demo, rbt_demo.mathx\n"
            "assert rbt_demo.VERSION == '1.0.0'\n"
            "assert rbt_demo.mathx.add_mul(2, 3, 7) == 35\n"
            "loader = rbt_demo.mathx.__loader__\n"
            "assert isinstance(loader, zipimport.zipimporter)\n"
            "assert loader.get_source('rbt_demo.mathx').startswith('def add_mul')\n"
            "print('pure_wheel_zipimport=PASS (PEP 451 __loader__.get_source)')\n"
            "sys.path.insert(0, nwhl)\n"
            "try:\n"
            "    import rbt_cext\n"
            "    print('cext_zipimport=UNEXPECTED_PASS')\n"
            "except ImportError as e:\n"
            "    print(f'cext_zipimport=FAIL_AS_EXPECTED ({type(e).__name__}: {e})')\n"
        )
        run_res = run([py, "-I", "-S", "-c", test_code], env=iso_env)
        if run_res.returncode != 0:
            print(f"  FAIL isolated zipimport: {run_res.stderr.strip()}")
            return False
        for line in run_res.stdout.strip().splitlines():
            print(f"  {line}")
        if "pure_wheel_zipimport=PASS" not in run_res.stdout:
            return False
        # Confirm read-only HOME stayed completely empty (zero mutable cache writes).
        leftover = list(ro_home.iterdir())
        print(f"  ro_home_writes={len(leftover)}")
        return len(leftover) == 0
    finally:
        os.chmod(ro_home, 0o755)
        os.chmod(ro_pkgs, 0o755)
        os.chmod(whl_path, 0o644)
        os.chmod(native_whl, 0o644)


def probe_dotnet(work: Path) -> bool:
    banner("3. .NET Runtime, TPA Closure & NativeAOT Audit")
    dotnet = shutil.which("dotnet")
    if not dotnet:
        print("  SKIP: dotnet not installed")
        return True

    ver = run([dotnet, "--version"]).stdout.strip()
    print(f"  sdk_version: {ver}")

    # Inspect Microsoft.NETCore.App shared runtime directory.
    rt_root = Path("/usr/lib/dotnet/shared/Microsoft.NETCore.App")
    if not rt_root.is_dir():
        print("  WARN: /usr/lib/dotnet/shared/Microsoft.NETCore.App not found")
        return True
    rt_dirs = sorted([d for d in rt_root.iterdir() if d.is_dir()])
    if not rt_dirs:
        print("  WARN: no Microsoft.NETCore.App version dir found")
        return True
    rt_dir = rt_dirs[-1]
    dlls = sorted(rt_dir.glob("*.dll"))
    sos = sorted(rt_dir.glob("*.so*"))
    clr_dlls = [d for d in dlls if has_clr_header(d)]
    non_clr_dlls = [d for d in dlls if not has_clr_header(d)]
    print(f"  runtime_dir: {rt_dir}")
    print(f"  managed_clr_dlls={len(clr_dlls)}, non_clr_dlls={len(non_clr_dlls)}, native_so_files={len(sos)}")
    print(f"  sample_native_so={', '.join(s.name for s in sos[:8])}")

    # Check if NativeAOT ILCompiler & runtime archives are cached locally.
    nuget_cache = Path.home() / ".nuget" / "packages"
    ilc_hits = sorted(nuget_cache.glob("runtime.*.microsoft.dotnet.ilcompiler/*")) if nuget_cache.is_dir() else []
    aot_rt_hits = sorted(nuget_cache.glob("microsoft.netcore.app.runtime.nativeaot.*/*")) if nuget_cache.is_dir() else []
    print(f"  local_ilcompiler_cached={len(ilc_hits) > 0} ({len(ilc_hits)} package(s))")
    for h in ilc_hits[:4]:
        print(f"    - {h}")
    if aot_rt_hits:
        native_dir = aot_rt_hits[-1] / "runtimes" / "linux-x64" / "native"
        if native_dir.is_dir():
            a_files = sorted(f.name for f in native_dir.glob("*.a"))
            print(f"  nativeaot_static_archives={len(a_files)} ({', '.join(a_files[:6])})")
            gc_a = native_dir / "libRuntime.WorkstationGC.a"
            if gc_a.is_file() and shutil.which("nm"):
                nm_res = run(["nm", "-u", str(gc_a)])
                syms = sorted({
                    ln.split()[1]
                    for ln in nm_res.stdout.splitlines()
                    if len(ln.split()) == 2 and ln.split()[0] == "U"
                })
                key_pat = re.compile(r"^(mmap64|munmap|mprotect|pthread_(?:create|self|mutex_|cond_|rwlock_|key_create|setspecific|sigmask|kill)|sigaction|clock_gettime|getrandom|dlopen|dlsym|syscall|sched_yield|opendir|readdir64|closedir|read|write|close|malloc|free|calloc|realloc|abort|__errno_location|getenv)$")
                key_syms = [s for s in syms if key_pat.search(s)]
                print(f"  nativeaot_gc_undef_total={len(syms)}, key_os_syms={len(key_syms)}")
                print(f"  nativeaot_key_os_sample={', '.join(key_syms[:16])}")

    # Test strict read-only DOTNET_CLI_HOME on `dotnet fsi` (CLI host), then compile
    # a tiny standalone managed DLL via `fsc.dll` and run it via `dotnet exec`
    # under strictly read-only HOME/DOTNET_CLI_HOME/NUGET_PACKAGES/BUNDLE_DIR.
    ro_home = work / "dotnet_ro_home"
    ro_home.mkdir()
    os.chmod(ro_home, 0o555)
    try:
        base_env = {
            "PATH": os.environ.get("PATH", "/usr/bin:/bin"),
            "HOME": str(ro_home),
            "DOTNET_CLI_HOME": str(ro_home),
            "NUGET_PACKAGES": str(ro_home),
            "DOTNET_BUNDLE_EXTRACT_BASE_DIR": str(ro_home),
            "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT": "1",
            "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_NOLOGO": "1",
            "DOTNET_EnableDiagnostics": "0",
            "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "1",
        }
        # Probe A: `dotnet fsi` under strict read-only HOME/DOTNET_CLI_HOME (documents CLI cache/mutex need).
        fsx = work / "cli_ro.fsx"
        fsx.write_text("printfn \"ok\"\n", encoding="utf-8")
        ro_res = run([dotnet, "fsi", "--exec", str(fsx)], env=base_env, timeout=60)
        cli_err = ro_res.stderr + ro_res.stdout
        if ro_res.returncode != 0 and "UnauthorizedAccessException" in cli_err:
            print("  dotnet_fsi_cli_ro_home=FAIL_AS_EXPECTED (needs writable DOTNET_CLI_HOME/.dotnet)")
        elif ro_res.returncode != 0 and "NuGet-Migrations" in cli_err:
            print("  dotnet_fsi_cli_ro_home=FAIL_AS_EXPECTED (needs NuGet-Migrations named mutex)")
        else:
            print(f"  dotnet_fsi_cli_ro_home=RC_{ro_res.returncode}")

        # Probe B: run a tiny C# or F# managed console DLL via `dotnet exec` (runtime muxer only, zero NuGet CLI).
        sdk_ver = run([dotnet, "--version"]).stdout.strip()
        fsc_dll = Path(f"/usr/lib/dotnet/sdk/{sdk_ver}/FSharp/fsc.dll")
        if not fsc_dll.is_file():
            print(f"  WARN: {fsc_dll} missing; skipping runtime muxer ALC check")
            return True
        app_src = work / "AlcProbe.fs"
        app_dll = work / "AlcProbe.dll"
        app_rc = work / "AlcProbe.runtimeconfig.json"
        app_src.write_text(
            "open System\n"
            "open System.IO\n"
            "open System.Runtime.Loader\n"
            "open System.Globalization\n"
            "[<EntryPoint>]\n"
            "let main _ =\n"
            "    let inv = CultureInfo.CurrentCulture.Name = \"\"\n"
            "    let tpa = string (AppContext.GetData(\"TRUSTED_PLATFORM_ASSEMBLIES\"))\n"
            "    let entries = tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)\n"
            "    let hasCore = entries |> Array.exists (fun p -> Path.GetFileName(p) = \"System.Private.CoreLib.dll\")\n"
            "    let hasMissing = entries |> Array.exists (fun p -> not (File.Exists(p)))\n"
            "    let alc = new AssemblyLoadContext(\"rbt-closure-probe\", isCollectible = true)\n"
            "    let sampleDll = entries |> Array.find (fun p -> Path.GetFileName(p) = \"System.Console.dll\")\n"
            "    use fs = new FileStream(sampleDll, FileMode.Open, FileAccess.Read, FileShare.Read)\n"
            "    let loaded = alc.LoadFromStream(fs)\n"
            "    printfn \"globalization_invariant=%b\" inv\n"
            "    printfn \"tpa_count=%d\" entries.Length\n"
            "    printfn \"tpa_has_corelib=%b\" hasCore\n"
            "    printfn \"tpa_any_missing=%b\" hasMissing\n"
            "    printfn \"alc_stream_load=%s\" (loaded.GetName().Name)\n"
            "    alc.Unload()\n"
            "    0\n",
            encoding="utf-8",
        )
        rt_major_minor = ".".join(rt_dir.name.split(".")[:3])
        app_rc.write_text(
            '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"'
            + rt_major_minor
            + '"}}}\n',
            encoding="utf-8",
        )
        # Reference managed CLR DLLs from the installed runtime dir directly (100% offline, zero NuGet).
        fscore_dll = fsc_dll.parent / "FSharp.Core.dll"
        refs = [f"-r:{p}" for p in clr_dlls]
        refs.append(f"-r:{fscore_dll}")
        comp_env = dict(base_env)
        comp = run(
            [dotnet, str(fsc_dll), "--nologo", "--noframework", "--targetprofile:netcore", "--target:exe", f"--out:{app_dll}"]
            + refs
            + [str(app_src)],
            env=comp_env,
            timeout=60,
        )
        if comp.returncode != 0:
            print(f"  FAIL offline fsc.dll compile (rc={comp.returncode}): {(comp.stderr + comp.stdout).strip()[:400]}")
            return False
        shutil.copy2(fscore_dll, work / "FSharp.Core.dll")
        run_res = run([dotnet, "exec", str(app_dll)], env=base_env, timeout=30)
        if run_res.returncode != 0:
            print(f"  FAIL offline dotnet exec (rc={run_res.returncode}): {(run_res.stderr + run_res.stdout).strip()[:400]}")
            return False
        for line in run_res.stdout.strip().splitlines():
            print(f"  {line}")
        leftover = list(ro_home.iterdir())
        print(f"  dotnet_exec_ro_home_writes={len(leftover)}")
        return (
            "globalization_invariant=true" in run_res.stdout
            and "tpa_has_corelib=true" in run_res.stdout
            and "tpa_any_missing=false" in run_res.stdout
            and "alc_stream_load=System.Console" in run_res.stdout
            and len(leftover) == 0
        )
    finally:
        os.chmod(ro_home, 0o755)


def probe_node(work: Path) -> bool:
    banner("4. Node.js / npm Probe")
    node = shutil.which("node")
    if not node:
        print("  SKIP: node not installed")
        return True
    ver = run([node, "--version"]).stdout.strip()
    print(f"  node_version: {ver}")

    # Test whether experimental policy sandbox flag still exists in this Node version.
    pol = run([node, "--experimental-policy=/nonexistent", "-e", "0"])
    has_policy_flag = "bad option" not in (pol.stderr or "").lower()
    print(f"  supports_experimental_policy={has_policy_flag}")

    # Test read-only NODE_PATH module load with read-only HOME.
    ro_home = work / "node_ro_home"
    ro_mod = work / "node_ro_mod"
    ro_home.mkdir()
    ro_mod.mkdir()
    mod_file = ro_mod / "rbt_pkg.js"
    mod_file.write_text("module.exports = { val: 7 * 6 };\n", encoding="utf-8")
    os.chmod(mod_file, 0o444)
    os.chmod(ro_mod, 0o555)
    os.chmod(ro_home, 0o555)
    try:
        env = {
            "PATH": os.environ.get("PATH", "/usr/bin:/bin"),
            "HOME": str(ro_home),
            "NODE_PATH": str(ro_mod),
        }
        res = run([node, "--permission", f"--allow-fs-read={ro_mod}", "-e", "console.log(require('rbt_pkg').val)"], env=env)
        if res.returncode == 0 and res.stdout.strip() == "42":
            print("  node_permission_ro_load=PASS (value=42)")
        else:
            res2 = run([node, "-e", "console.log(require('rbt_pkg').val)"], env=env)
            print(f"  node_permission_ro_load=UNAVAILABLE (fallback={res2.stdout.strip()})")
        leftover = list(ro_home.iterdir())
        print(f"  ro_home_writes={len(leftover)}")
    finally:
        os.chmod(ro_home, 0o755)
        os.chmod(ro_mod, 0o755)
        os.chmod(mod_file, 0o644)

    npm = shutil.which("npm")
    if npm:
        nver = run([npm, "--version"]).stdout.strip()
        print(f"  npm_version: {nver}")
        help_res = run([npm, "install", "--help"])
        has_ignore = "--ignore-scripts" in (help_res.stdout or "")
        print(f"  npm_supports_ignore_scripts={has_ignore}")
    return True


def parse_syscall_map(path: Path, pattern: str) -> dict[str, int]:
    text = path.read_text(encoding="utf-8")
    out: dict[str, int] = {}
    for m in re.finditer(pattern, text):
        name, val = m.group(1), int(m.group(2), 16)
        out[name] = val
    return out


def probe_pal_and_libc(work: Path) -> bool:
    banner("5. user/dotnet-pal ELF Audit vs os/pal_probe.fs")
    pal_h = REPO_ROOT / "user" / "dotnet-pal" / "rbt_pal.h"
    pal_fs = REPO_ROOT / "os" / "pal_probe.fs"
    build_sh = REPO_ROOT / "user" / "dotnet-pal" / "build_gcc.sh"

    h_sys = parse_syscall_map(pal_h, r"#define\s+RBT_(SYS_[A-Z_]+)\s+(0x[0-9A-Fa-f]+)L")
    fs_raw = parse_syscall_map(pal_fs, r"let\s+private\s+(sys[A-Za-z]+)\s*=\s*(0x[0-9A-Fa-f]+)L")
    fs_by_val = {v: k for k, v in fs_raw.items()}
    print(f"  rbt_pal.h syscalls={len(h_sys)}, pal_probe.fs syscalls={len(fs_raw)}")
    mismatches = []
    for name, val in sorted(h_sys.items(), key=lambda kv: kv[1]):
        if val not in fs_by_val:
            mismatches.append((name, hex(val)))
    print(f"  syscall_abi_matches={len(mismatches) == 0} (mismatches={mismatches})")
    if mismatches:
        return False

    elf_ok = True
    if shutil.which("gcc") and shutil.which("ld") and shutil.which("readelf") and shutil.which("nm"):
        elf_out = work / "test_pal_guest.elf"
        b = run(["bash", str(build_sh), str(elf_out)])
        if b.returncode != 0:
            print(f"  FAIL build_gcc.sh: {b.stderr.strip()}")
            return False
        size = elf_out.stat().st_size
        print(f"  built_elf: {size} bytes")
        hdr = run(["readelf", "-h", "-l", "-d", str(elf_out)]).stdout
        is_et_exec = "EXEC (Executable file)" in hdr
        is_x86_64 = "Advanced Micro Devices X86-64" in hdr
        has_interp = "INTERP" in hdr
        has_dynamic = "There is no dynamic section" not in hdr
        rwx_hits = [ln.strip() for ln in hdr.splitlines() if "LOAD" in ln and "RWE" in ln]
        undef = [ln.strip() for ln in run(["nm", "-u", str(elf_out)]).stdout.splitlines() if ln.strip()]
        print(f"  ET_EXEC={is_et_exec}, x86_64={is_x86_64}, PT_INTERP={has_interp}, PT_DYNAMIC={has_dynamic}")
        print(f"  rwx_segments={len(rwx_hits)}, undefined_symbols={len(undef)}")
        if undef:
            print(f"  undef_list={undef}")
        elf_ok = is_et_exec and is_x86_64 and not has_interp and not has_dynamic and not rwx_hits and not undef
    else:
        print("  SKIP ELF build (gcc/ld/readelf/nm missing)")

    banner("6. user/libc Static Audit for .NET NativeAOT / Capability ABI")
    libc_c = (REPO_ROOT / "user" / "libc" / "runtime.c").read_text(encoding="utf-8")
    libc_sh = (REPO_ROOT / "user" / "libc" / "build.sh").read_text(encoding="utf-8")
    has_linux_exit = bool(re.search(r'"a"\s*\(\s*60L\s*\)', libc_c))
    arena_m = re.search(r"static unsigned char heap\[([^\]]+)\]", libc_c)
    arena_expr = arena_m.group(1) if arena_m else "unknown"
    has_pthread = "thread/" in libc_sh or "pthread" in libc_c
    has_network = "network/" in libc_sh
    has_linux_dir = "linux/" in libc_sh
    has_signal = "signal/" in libc_sh
    has_malloc = "void *malloc(" in libc_c
    has_errno = "__errno_location" in libc_c
    has_rbt_pal_inc = "rbt_pal.h" in libc_c
    print(f"  user/libc uses_rbt_pal_h={has_rbt_pal_inc}")
    print(f"  user/libc abort_uses_linux_sys_exit_60={has_linux_exit}")
    print(f"  user/libc static_heap_arena={arena_expr}")
    print(f"  user/libc includes_linux_dir={has_linux_dir}, network={has_network}, signal={has_signal}, pthread={has_pthread}")
    print(f"  user/libc provides_malloc={has_malloc}, errno_location={has_errno}")
    return elf_ok


def main() -> int:
    with tempfile.TemporaryDirectory(prefix="rbt-pkg-lab-") as tmp:
        work = Path(tmp)
        probe_inventory()
        ok_py = probe_python(work)
        ok_dn = probe_dotnet(work)
        ok_node = probe_node(work)
        ok_pal = probe_pal_and_libc(work)
        all_ok = ok_py and ok_dn and ok_node and ok_pal
        banner("Summary")
        print(f"  python={ok_py} dotnet={ok_dn} node={ok_node} pal_and_libc={ok_pal}")
        print(f"  RESULT: {'PASS' if all_ok else 'FAIL'}")
        return 0 if all_ok else 1


if __name__ == "__main__":
    sys.exit(main())

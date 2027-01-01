#!/usr/bin/env bash
# Build unified canonical Pure-F# `rbt_nt.dll` + ALL code-free RO PE facades
# directly inside `rbt-os/user/environments/nt/`.
# Usage: bash user/environments/nt/build_rbt_nt.sh [OUT_DIR]
set -euo pipefail
unset CDPATH

export TMPDIR="${TMPDIR:-/srv/rbt/dev/tmp}"
mkdir -p "$TMPDIR"

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
ROOT=$(cd -- "$HERE/../../.." && pwd -P)
OUT="${1:-$TMPDIR/rbt_nt_out}"
WORK="$TMPDIR/rbt_nt_build_work"
LOCK="${OS_BUILD_LOCK:-/srv/rbt/dev/locks/os-build.lock}"
mkdir -p "$(dirname "$LOCK")"

if [[ -z "${RBTC:-}" ]]; then
    if [[ -x /home/rbt-dev/.cache/rbt/b/builds/rbtc/790030608fb100a3f3f3/out/rbtc ]]; then
        RBTC=/home/rbt-dev/.cache/rbt/b/builds/rbtc/790030608fb100a3f3f3/out/rbtc
    else
        RBTC="$(B_ROOT="$ROOT" "$ROOT/tools/build/b" path rbtc)"
    fi
fi
PEFILE_WHL="${PEFILE_WHL:-/home/rbt-dev/.cache/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727/pefile.whl}"

rm -rf -- "$OUT" "$WORK"
mkdir -p "$WORK/fragment" "$WORK/imports" "$OUT"

echo "=== [1/4] Generating host-PAL import library ==="
cat > "$WORK/imports/rbt_host_pal.def" <<'EOF'
LIBRARY rbt_host_pal.dll
EXPORTS
CloseHandle
CoTaskMemAlloc
CreateEventW
CreateFileW
CreateThread
EnterCriticalSection
GetCurrentThreadId
GetFileSizeEx
GetLastError
GetModuleHandleW
GetProcAddress
GetProcessHeap
GetSystemTimeAsFileTime
GetTickCount
HeapAlloc
HeapFree
InitializeCriticalSection
LeaveCriticalSection
LocalAlloc
LocalFree
QueryPerformanceCounter
QueryPerformanceFrequency
ReadFile
ResetEvent
SetEvent
SetLastError
Sleep
SwitchToThread
VirtualAlloc
VirtualFree
VirtualProtect
WaitForMultipleObjectsEx
WaitForSingleObject
EOF
x86_64-w64-mingw32-dlltool -m i386:x86-64 -D rbt_host_pal.dll \
    -d "$WORK/imports/rbt_host_pal.def" -l "$WORK/imports/rbt_host_pal.lib"

echo "=== [2/4] Resolving folded pure-F# source list ==="
python3 - "$ROOT" "$HERE/rbt_nt_sources.txt" "$WORK/sources.abs.txt" <<'PYEOF'
import pathlib, sys
root = pathlib.Path(sys.argv[1]).resolve()
src_list = pathlib.Path(sys.argv[2]).read_text("utf-8").splitlines()
abs_paths = []
for line in src_list:
    line = line.strip()
    if not line or line.startswith("#"):
        continue
    p = (root / line).resolve()
    if not p.is_file():
        sys.exit(f"Missing pure-F# source: {p}")
    abs_paths.append(str(p))
pathlib.Path(sys.argv[3]).write_text("\n".join(abs_paths) + "\n", "utf-8")
print(f"  Pure-F# source files: {len(abs_paths)}")
PYEOF

echo "=== [3/4] Compiling ALL pure-F# sources into managed.obj ==="
DOTNET_PROCESSOR_COUNT=2 JOBS=2 B_JOBS=2 /usr/bin/flock --close "$LOCK" \
    "$RBTC" --shared --target x86_64-windows --define RBT --define RBT_NT --emit-obj \
    --sources-from "$WORK/sources.abs.txt" \
    -o "$WORK/managed.obj"
ls -lh "$WORK/managed.obj"

echo "=== [4/4] Generating fragment & linking canonical rbt_nt.dll + code-free RO facades ==="
python3 "$HERE/rbt_nt_gen_fragment.py" "$WORK/fragment"
echo "$WORK/imports/rbt_host_pal.lib" > "$WORK/fragment/imports.txt"

DOTNET_PROCESSOR_COUNT=2 JOBS=2 B_JOBS=2 /usr/bin/flock --close "$LOCK" \
    env PYTHONPATH="$PEFILE_WHL:$HERE" \
    /usr/bin/python3 -B "$HERE/rbt_nt_link.py" "$OUT" --reuse "$WORK/managed.obj" "$WORK/fragment"

PYTHONPATH="$PEFILE_WHL" python3 - "$OUT" <<'PYEOF'
import hashlib, pathlib, pefile, sys
out = pathlib.Path(sys.argv[1])
rbt = out / "rbt_nt.dll"
data = rbt.read_bytes()
sha = hashlib.sha256(data).hexdigest()
pe = pefile.PE(data=data, fast_load=True)
pe.parse_data_directories(directories=[0, 1])
EXECUTE, WRITE, CODE = 0x20000000, 0x80000000, 0x20000020
wx = [s.Name.rstrip(b"\0").decode() for s in pe.sections if (s.Characteristics & EXECUTE) and (s.Characteristics & WRITE)]
assert not wx, f"W^X violation: {wx}"
exps = [s.name.decode() for s in pe.DIRECTORY_ENTRY_EXPORT.symbols]
assert len(exps) == len(set(exps)), "Duplicate exports!"
assert not any(s.forwarder for s in pe.DIRECTORY_ENTRY_EXPORT.symbols), "rbt_nt.dll has forwarder!"
imps = {t.dll.decode().lower(): [i.name.decode() for i in t.imports] for t in getattr(pe, "DIRECTORY_ENTRY_IMPORT", ())}
assert set(imps.keys()) == {"rbt_host_pal.dll"}, f"Unexpected imports: {imps.keys()}"
print(f"CANONICAL PURE-F# rbt_nt.dll: {len(data):,} bytes, {len(exps)} exports (0 dupes), W^X CLEAN, SHA-256={sha}")
pe.close()

facades = sorted(p.name for p in list(out.glob("*.dll")) + list(out.glob("*.drv")) if p.name != "rbt_nt.dll")
tot_exp = 0
for f in facades:
    fp = pefile.PE(str(out / f), fast_load=True)
    fp.parse_data_directories(directories=[0, 1])
    bad = [s.Name.rstrip(b"\0").decode() for s in fp.sections if s.Characteristics & (CODE | WRITE)]
    assert not bad, f"{f}: non-code-free/non-RO sections: {bad}"
    assert fp.OPTIONAL_HEADER.AddressOfEntryPoint == 0, f"{f}: non-zero entry"
    for s in fp.DIRECTORY_ENTRY_EXPORT.symbols:
        assert s.forwarder, f"{f}!{s.name}: not a forwarder"
        fwd = s.forwarder.decode().lower()
        assert fwd.startswith("rbt_nt."), f"{f}!{s.name}: unexpected forward {fwd}"
        assert "ros_" not in fwd and "ntoskrnl" not in fwd and "win32k" not in fwd
    tot_exp += len(fp.DIRECTORY_ENTRY_EXPORT.symbols)
    fp.close()
print(f"VERIFIED ALL {len(facades)} CODE-FREE RO PE FACADES: {tot_exp} exports, 0 code, 0 RW, 0 ros_*/ntoskrnl/win32k!")
PYEOF

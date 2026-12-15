#!/bin/bash
# fsc reproducibility: the same sources built twice in the same cwd/TMPDIR
# and once from a different cwd and TMPDIR (all separate processes, so
# per-process string-hash seeds differ too) must give byte-identical images. Covers the multi-file
# OS build (--emit-pe) and a single .fsx (Win32 image).
# Usage (from the repo root): harness/fsc/repro.sh [fsc]
set -u
R=$PWD
FSC=${1:-$R/bin/Debug/net10.0/fsc}
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" fscrepro.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
# OS source list: scripts/os_files.sh (os/files.txt) when present, else the
# legacy OS_FILES array in the harness script
if [ -f "$R/scripts/os_files.sh" ]; then FILES=$(cd "$R" && bash scripts/os_files.sh)
elif [ -f "$R/os/files.txt" ]; then FILES=$(sed -e 's/#.*//' "$R/os/files.txt" | grep -v '^[[:space:]]*$')
else FILES=$(sed -n '/^OS_FILES=(/,/^)/p' "$R/scripts/run_fake_gpu_vfio_user.sh" | grep -v 'OS_FILES=(\|^)'); fi
[ -n "$FILES" ] || { echo "FAIL: no OS file list"; exit 2; }
ABS=$(for f in $FILES; do echo "$R/$f"; done)
mkdir -p "$W/a" "$W/b/deeper/longer_directory_name"
run() {  # run <cwd> <out> args...
    local d=$1 o=$2; shift 2
    (cd "$d" && TMPDIR="$d" timeout 1200 $FSC "$@" > "$o.log" 2>&1) || { echo "FAIL: build in $d"; tail -5 "$o.log"; exit 1; }
}
rc=0
same() {  # same <what> <file1> <file2>
    if cmp -s "$2" "$3"; then echo "ok $1 identical ($(stat -c %s "$2") bytes)"
    else echo "FAIL $1 differs: $(cmp -l "$2" "$3" | wc -l) bytes"; rc=1; fi
}
run "$W/a" "$W/a/os" --emit-pe "$W/a/os.efi" $ABS
cp "$W/a/os.efi" "$W/a/os1.efi"
run "$W/a" "$W/a/os" --emit-pe "$W/a/os.efi" $ABS
run "$W/b/deeper/longer_directory_name" "$W/b/os" --emit-pe "$W/b/os.efi" $ABS
same "os.efi (same dir, two runs)" "$W/a/os1.efi" "$W/a/os.efi"
same "os.efi (different cwd/TMPDIR)" "$W/a/os.efi" "$W/b/os.efi"
run "$W/a" "$W/a/w" --emit-win32 "$W/a/w.exe" "$R/compiler/tests/test_gc_simple.fsx"
run "$W/b/deeper/longer_directory_name" "$W/b/w" --emit-win32 "$W/b/w.exe" "$R/compiler/tests/test_gc_simple.fsx"
same "fsx win32 (different cwd/TMPDIR)" "$W/a/w.exe" "$W/b/w.exe"
exit $rc

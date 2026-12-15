#!/usr/bin/env bash
# Claimed test for os/files.txt (single source of the OS source list):
#  1. the list parses, is non-empty and every listed file exists;
#  2. no script keeps its own copy of the list (all read scripts/os_files.sh),
#     and the consumers' derived lists equal os/files.txt;
#  3. while os/files.txt still holds exactly the pre-files.txt list (PRE below,
#     = OS_FILES of scripts/run_fake_gpu_vfio_user.sh before the switch), the
#     EFI built from os/files.txt is byte-identical to one built from PRE with
#     the same fsc in the same tree and cwd. Once tracks add entries this
#     step reports the difference and only checks that the build succeeds.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
PRE=(os/base.fs os/pci.fs os/page.fs os/virtio.fs os/scsi.fs os/ipc.fs
     os/proc.fs os/gpu_drv.fs fakegpu/regs/intel_regs.fs os/font.fs os/gfx.fs
     os/gpu_virtio.fs os/intel_vbt.fs os/gpu_intel.fs os/gpu_amd.fs
     os/net.fs os/udp.fs os/tcp.fs os/xhci.fs os/blk.fs os/fat32.fs os/jfs.fs
     os/vfs.fs os/vmx.fs os/ap.fs os/user_blobs.fs os/usermode.fs os/kernel.fs)
mapfile -t L < <(bash scripts/os_files.sh)
((${#L[@]} > 0)) || { echo "FAIL: empty os/files.txt"; exit 1; }
for f in "${L[@]}"; do [[ -f "$f" ]] || { echo "FAIL: listed file missing: $f"; exit 1; }; done
echo "list: ${#L[@]} files, all present"
copies=""
for f in scripts/*.sh os/*.sh fakehid/osdev/*.sh; do
    [[ -f "$f" && "$f" != scripts/check_os_files.sh ]] || continue   # (this test holds the PRE fixture)
    if grep -q 'os/xhci\.fs' "$f" && grep -q 'os/tcp\.fs' "$f"; then copies="$copies $f"; fi
done
[[ -z "$copies" ]] || { echo "FAIL: scripts still carry their own OS file list: $copies"; exit 1; }
echo "no script keeps a private copy of the list"
want="${L[*]}"
got1=$(ROOT="$ROOT" bash -c 'mapfile -t OS_FILES < <(bash "$ROOT/scripts/os_files.sh"); echo "${OS_FILES[*]}"')
got2=$(OS_FILES="$(bash "$ROOT/scripts/os_files.sh" | tr '\n' ' ')"; echo $OS_FILES)
[[ "$got1" == "$want" && "$got2" == "$want" ]] || { echo "FAIL: consumer-derived list differs"; exit 1; }
echo "consumer-derived lists equal os/files.txt"
FSC="${B_PIN_FSC:-$ROOT/bin/Debug/net10.0/fsc}"
W="$(mktemp -d "${TMPDIR:-$ROOT/.cache}/osfiles.XXXXXX")"
trap 'rm -rf "$W"' EXIT
SLOT=()   # host-wide build slot when this tree's b has one
if [[ -x "$ROOT/tools/build/b" ]] && "$ROOT/tools/build/b" slot -- true >/dev/null 2>&1; then SLOT=("$ROOT/tools/build/b" slot --); fi
# Both builds use the same cwd, TMPDIR and output path (then move the
# result): the compiler's output is not yet independent of those (K).
build() { # out list...
    local out=$1; shift; mkdir -p "$W/t" "$W/o"
    TMPDIR="$W/t" "${SLOT[@]}" "$FSC" --emit-pe "$W/o/BOOTX64.EFI" "$@" >"$out.log" 2>&1 || { tail -20 "$out.log"; echo "FAIL: build"; exit 1; }
    mv "$W/o/BOOTX64.EFI" "$out"
}
build "$W/list.efi" "${L[@]}"
echo "EFI from os/files.txt: $(stat -c %s "$W/list.efi") bytes"
if [[ "$want" == "${PRE[*]}" ]]; then
    build "$W/pre.efi" "${PRE[@]}"
    if cmp -s "$W/list.efi" "$W/pre.efi"; then
        echo "EFI byte-identical to the build from the pre-files.txt OS_FILES list (same fsc, same tree)"
    else
        # Is the compiler itself deterministic? Rebuild PRE and compare.
        build "$W/pre2.efi" "${PRE[@]}"
        if cmp -s "$W/pre.efi" "$W/pre2.efi"; then
            echo "FAIL: EFI from os/files.txt differs from the pre-files.txt list build (compiler is deterministic)"; exit 1
        fi
        echo "NOTE: two identical builds of the PRE list differ ($(cmp -l "$W/pre.efi" "$W/pre2.efi" | wc -l) bytes): fsc output is not deterministic (track K); identity relies on the list equality checked above"
    fi
else
    echo "os/files.txt has changed since the switch (${#L[@]} vs ${#PRE[@]} entries): identity step skipped"
fi
echo PASS

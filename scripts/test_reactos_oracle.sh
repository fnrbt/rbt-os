#!/usr/bin/env bash
# WORKDIR=/absolute/scratch bash scripts/test_reactos_oracle.sh
# Stock x86 debug LiveCD. Its filename names 57f2460, but its kernel reports
# 0.4.15-dev-1776-gd23dbdd; treat this as a separately pinned oracle.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
: "${WORKDIR:?set WORKDIR to an absolute, empty scratch directory}"
case "$WORKDIR" in /*) ;; *) echo 'WORKDIR must be absolute' >&2; exit 2;; esac
mkdir -p "$WORKDIR"
if [[ -n $(ls -A "$WORKDIR") ]]; then echo 'WORKDIR must be empty' >&2; exit 2; fi
seconds=${ORACLE_SECONDS:-240}
[[ $seconds =~ ^[0-9]+$ && $seconds -ge 30 ]] || { echo 'ORACLE_SECONDS must be an integer >= 30' >&2; exit 2; }
accel=${ORACLE_ACCEL:-tcg}
case $accel in tcg) slot=();; kvm) slot=(--kvm);; *) echo 'ORACLE_ACCEL must be tcg or kvm' >&2; exit 2;; esac
# Send Enter at this time for the stock language dialog and again 30s later
# for Run Live CD. Set to 0 to disable, or adjust for slower hosts.
advance=${ORACLE_ADVANCE_AT:-120}
[[ $advance =~ ^[0-9]+$ && $advance -le $seconds ]] || { echo 'invalid ORACLE_ADVANCE_AT' >&2; exit 2; }
if [[ -n ${ROS_ORACLE_ISO:-} ]]; then
    : "${ROS_ORACLE_SHA256:?set ROS_ORACLE_SHA256 to the expected ISO SHA-256}"
    : "${ROS_ORACLE_ARCH:?set ROS_ORACLE_ARCH to x86 or x64}"
    : "${ROS_ORACLE_PROVENANCE:?describe the source and revision in ROS_ORACLE_PROVENANCE}"
    iso=$(realpath -- "$ROS_ORACLE_ISO")
    expected=$ROS_ORACLE_SHA256
    arch=$ROS_ORACLE_ARCH
    printf 'Supplied provenance (not independently verified): %s\n' "$ROS_ORACLE_PROVENANCE" > "$WORKDIR/provenance.txt"
else
    name=reactos-livecd-0.4.17-dev-1470-g57f2460-x86-gcc-lin-dbg
    url=https://iso.reactos.org/livecd/$name.7z
    archive=$WORKDIR/$name.7z
    iso=$WORKDIR/$name.iso
    curl -fL --retry 2 -o "$archive" "$url"
    echo "e6c859df6b9d13601a96c5cb3222fde8857ab77982ee4a2af2327d7259b1e402  $archive" | sha256sum -c -
    7z e -y -o"$WORKDIR" "$archive" "$name.iso" >/dev/null
    expected=bdbdad1ec81220ff8e8c55c12b3db7630376bd42f7c7f4bb435f86dedeaa9e80
    arch=x86
    printf 'Official image: %s\nArchive SHA-256: %s\nKernel reports commit d23dbdda4cf1d30a7d518cc1c01bb4daebc33b7f, despite the archive name.\n' "$url" e6c859df6b9d13601a96c5cb3222fde8857ab77982ee4a2af2327d7259b1e402 > "$WORKDIR/provenance.txt"
fi
case $arch in x86) qemu=qemu-system-i386;; x64) qemu=qemu-system-x86_64;; *) echo 'ROS_ORACLE_ARCH must be x86 or x64' >&2; exit 2;; esac
[[ $expected =~ ^[[:xdigit:]]{64}$ ]] || { echo 'invalid ISO SHA-256' >&2; exit 2; }
actual=$(sha256sum -- "$iso")
[[ ${actual%% *} == "${expected,,}" ]] || { echo 'ISO SHA-256 mismatch' >&2; exit 1; }
printf 'ISO: %s\nISO SHA-256: %s\nExpected kernel architecture: %s\n' "$iso" "$expected" "$arch" >> "$WORKDIR/provenance.txt"
# Extract only the kernel to inspect its PE machine field, never modify the ISO.
kernel=$WORKDIR/.ntoskrnl.exe
trap 'rm -f "$kernel"' EXIT
7z e -so "$iso" reactos/system32/ntoskrnl.exe > "$kernel"
python3 - "$kernel" "$arch" <<'PY'
import struct, sys
with open(sys.argv[1], 'rb') as f:
    header = f.read(64)
    if len(header) != 64 or header[:2] != b'MZ':
        sys.exit('ISO kernel is not a PE executable')
    f.seek(struct.unpack_from('<I', header, 60)[0])
    pe = f.read(6)
    if len(pe) != 6 or pe[:4] != b'PE\x00\x00':
        sys.exit('ISO kernel has an invalid PE header')
    machine = struct.unpack_from('<H', pe, 4)[0]
    if machine != {'x86': 0x14c, 'x64': 0x8664}[sys.argv[2]]:
        sys.exit('ISO kernel architecture mismatch')
PY
rm -f "$kernel"
trap - EXIT
"$ROOT/tools/build/b" vm hold --pid "$BASHPID" "${slot[@]}" --weight 2 --mem 512 --max "$((seconds + 30))" --tag reactos-oracle
exec python3 -IB "$ROOT/user/nt/oracle/desktop.py" "$WORKDIR" "$seconds" "${QEMU_BIN:-$qemu}" "$accel" "$iso" "$advance" "${expected,,}"

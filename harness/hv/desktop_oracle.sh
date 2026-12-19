#!/usr/bin/env bash
# Stock-QEMU oracle: real pinned Linux, GPU and input devices, headless QMP.
set -euo pipefail
: "${B_PIN_DIR:?run through tools/build/b run}" "${VMLINUZ:?}" "${B_STORE:?}"
repo=$(cd "$(dirname "$0")/../.." && pwd)
out=${DESKTOP_DIR:?set DESKTOP_DIR to an absolute persistent output directory}
mkdir -p "$out"
bash "$repo/harness/hv/mkdesktop.sh" "$out/desktop.cpio.gz"
# Use a short socket path: QEMU's UNIX socket names are limited to 107 bytes.
sock=${B_SOCK_DIR:?}/desktop-qmp
rm -f "$sock" "$out/serial.log" "$out/screen.ppm"
export B_VM_MEM=1024
"$repo/tools/build/b" vm --kvm --weight 1 --tag desktop-oracle -- \
    python3 -I "$repo/harness/hv/desktop_oracle.py" "$sock" "$out" "$VMLINUZ" "$out/desktop.cpio.gz"

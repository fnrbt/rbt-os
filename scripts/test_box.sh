#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
export WORKDIR=${WORKDIR:-$PWD/fakegpu/runs/box-$$}
mkdir -p "$WORKDIR"
if [[ -z ${OS_KVM_BOX:-} ]]; then
    export OS_KVM_BOX=$WORKDIR/blend.rbx
    bash user/boxes/build.sh "$OS_KVM_BOX" ../rbt-renderer/PixelRaster.fs user/boxes/Blend.fs
fi
export OS_EFI=${OS_EFI:-${B_PIN_EFI:-$(tools/build/b path efi)}}
export OS_KVM_WHERE=local OS_KVM_HELLO='[BOX] PASS local + IPC blend'
bash scripts/os_kvm.sh
grep -aF '[CAP] PASS' "$WORKDIR/serial.log"
grep -aqF '[CAP] PASS moving GC' "$WORKDIR/serial.log"
grep -aF '[WASM] PASS linear memory' "$WORKDIR/serial.log"
if [[ -n ${OS_KVM_BOX_WASM:-} ]]; then grep -aF '[WASM] PASS local and direct fold' "$WORKDIR/serial.log"; fi
grep -aF '[BOX] PASS' "$WORKDIR/serial.log"

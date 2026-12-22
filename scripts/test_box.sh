#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
export WORKDIR=${WORKDIR:-$PWD/models/gpu/runs/box-$$}
mkdir -p "$WORKDIR"
if [[ -z ${OS_KVM_BOX:-} ]]; then
    export OS_KVM_BOX=$WORKDIR/blend.rbx
    bash user/boxes/build.sh "$OS_KVM_BOX" ../rbt-renderer/PixelRaster.fs user/boxes/Blend.fs
fi
export OS_EFI=${OS_EFI:-${B_PIN_EFI:-$(tools/build/b path efi)}}
export OS_KVM_WHERE=local OS_KVM_HELLO='[BOX] PASS local + IPC blend'
bash scripts/os_kvm.sh
grep -aF '[CAP] system live buffers/pages/holders' "$WORKDIR/serial.log"
for proof in \
    'instance quotas, frame escrow, foreign refund and spawn rollback' \
    'blocked writer wake, scoped grant discard and abandoned handoff' \
    'discovery, delegation, denial' \
    'moving GC' \
    'pipeline cancellation, stale tickets' \
    'nested transitive override, pinned bindings, live revocation and direct delegation' \
    'child death under pressure, lost finish/cancel, cycles=8 reclaimed-pages=4096 grants=24'
do
    grep -aF "[CAP] PASS $proof" "$WORKDIR/serial.log"
done
grep -aF '[WASM] PASS linear memory' "$WORKDIR/serial.log"
if [[ -n ${OS_KVM_BOX_WASM:-} ]]; then grep -aF '[WASM] PASS local and direct fold' "$WORKDIR/serial.log"; fi
grep -aF '[BOX] PASS' "$WORKDIR/serial.log"

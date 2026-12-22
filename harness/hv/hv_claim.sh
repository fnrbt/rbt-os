#!/usr/bin/env bash
# Run the claimed guest test on nested KVM, using the enclosing gate's pins
# or a new b run. HV_REMOTE selects the pool; local is the default.
#   hv_claim.sh test     built-in test guest
#   hv_claim.sh linux    Linux boot/reboot, shell and virtio checks
set -eu
export MODE=${1:-test} ACCEL=kvm
case $MODE in
    test) export TIMEOUT=${TIMEOUT:-120} ;;
    linux) export TIMEOUT=${TIMEOUT:-360} ;;
    *) echo "FAIL: unknown mode $MODE" >&2; exit 2 ;;
esac
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
cd "$ROOT"
export WORKDIR=${WORKDIR:-$ROOT/models/gpu/runs/hv-claim-$MODE-$$}
export B_VM_MEM=${MEMORY:-2048} B_KVM=1
remote=${HV_REMOTE:-local}
pins='qemu efi nonative'
if [[ -n ${B_PINNED:-}${B_PIN_DIR:-}${B_PIN_EFI:-}${B_PIN_EFI_COMPILER:-} ]]; then
    if [[ ${B_PIN_EFI_COMPILER:-} != rbt || ! -s ${B_PIN_EFI:-} ]]; then
        echo 'FAIL: expected a native RBT EFI pin' >&2
        exit 2
    fi
    export EFI=$B_PIN_EFI
    if [[ $remote == local || -n ${B_REMOTE_RUN:-} ]]; then
        exec bash harness/hv/hv_run.sh
    fi
    pins='qemu nonative'  # ship the enclosing gate's EFI, not a second build
else
    unset EFI             # a claim always uses the composed tree's EFI
fi
export B_PINS=$pins B_REMOTE=''
if [[ $remote != local ]]; then
    if [[ -z ${B_REMOTE_MEM:-} && $B_VM_MEM =~ ^(size=)?([0-9]+)([MmGg]?)$ ]]; then
        mib=$((10#${BASH_REMATCH[2]}))
        [[ ${BASH_REMATCH[3]} != [Gg] ]] || mib=$((mib * 1024))
        B_REMOTE_MEM=$((mib + 1024))
    fi
    export B_REMOTE=$remote B_REMOTE_MEM=${B_REMOTE_MEM:-3072}
    for var in EFI OVMF KERNEL INITRD BUSYBOX; do
        if [[ -n ${!var:-} ]]; then
            absolute=$(realpath -- "${!var}")
            printf -v "$var" '%s' "$absolute"
            export "$var"
            B_REMOTE_SHIP="${B_REMOTE_SHIP:+$B_REMOTE_SHIP }${!var}"
        fi
    done
    export B_REMOTE_SHIP
fi
exec tools/build/b run bash harness/hv/hv_run.sh

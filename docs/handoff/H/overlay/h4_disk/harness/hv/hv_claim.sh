#!/usr/bin/env bash
# Track H claimed test: run harness/hv/hv_run.sh under `b run` with the
# composed tree's pinned EFI + QEMU, on KVM (nested SVM). Default host: the
# local KVM slots by default (our OS = L1, guest = L2); HV_REMOTE=<pool> selects a remote b pool.
#   hv_claim.sh test     built-in test guest
#   hv_claim.sh linux    Ubuntu bzImage + busybox initramfs: shell, virtio
#                        console/blk/net, ping, halt
set -u
MODE=${1:-test}
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
cd "$ROOT"
T=${TMPDIR:-$ROOT/fakegpu/runs}/hv-claim-$$
mkdir -p "$T"
# the OS image: the enclosing pinned run's (gate/selftest) or this tree's build;
# copied next to the run so a remote job can ship it
EFI_SRC=${B_PIN_EFI:-}
[[ -s $EFI_SRC ]] || EFI_SRC=$(tools/build/b path efi)
[[ -s $EFI_SRC ]] || { echo "FAIL: no EFI"; exit 1; }
cp "$EFI_SRC" "$T/BOOTX64.EFI"
SHIP="$T/BOOTX64.EFI"
ENVS=(EFI=$T/BOOTX64.EFI MODE=$MODE DISK=${DISK:-} HV_DIRECT=1 ACCEL=kvm WORKDIR=$T/w TIMEOUT=${TIMEOUT:-$([[ $MODE == linux ]] && echo 360 || echo 120)})
if [[ $MODE == linux ]]; then
    K=${KERNEL:-$(ls "$ROOT"/fakegpu/runs/.kernel/vmlinuz-* 2>/dev/null | head -1)}
    [[ -r $K ]] || { echo "FAIL: no readable guest kernel"; exit 1; }
    HV_TEST_SCRIPT=$ROOT/harness/hv/hvtest_virtio.sh bash harness/hv/mkinitrd.sh "$T/hv.cpio.gz" || exit 1
    SHIP="$SHIP $T/hv.cpio.gz $K"
    ENVS+=(INITRD=$T/hv.cpio.gz KERNEL=$K)
fi
if [[ ${HV_REMOTE:-local} == local ]]; then
    env "${ENVS[@]}" B_KVM=1 B_PINS=qemu B_VM_MEM=2048 tools/build/b run bash harness/hv/hv_run.sh
else
    env "${ENVS[@]}" B_REMOTE=${HV_REMOTE:-local} B_REMOTE_MEM=3072 B_REMOTE_SHIP="$SHIP" B_PINS=qemu \
        tools/build/b run bash harness/hv/hv_run.sh
fi
rc=$?
rm -rf "$T"
exit $rc

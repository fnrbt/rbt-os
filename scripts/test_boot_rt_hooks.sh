#!/bin/bash
# Boot the pinned native OS under local KVM. Check the BSP's runtime identity
# before dispatch and check that a spawned worker finds its own process block.
set -eu -o pipefail
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
export B_REMOTE=''
if [[ -z ${B_PIN_DIR:-} ]]; then
    cd "$R"
    exec env B_PINS='qemu efi nonative' "$R/tools/build/b" run bash scripts/test_boot_rt_hooks.sh
fi
[[ ${B_PIN_EFI_COMPILER:-} = rbt && -s ${B_PIN_EFI:-} ]] \
    || { echo "FAIL: require a pinned RBT EFI"; exit 1; }
mkdir -p "$R/.cache"
W=$(mktemp -d "$R/.cache/boot-rthooks.XXXXXX")
trap 'rm -rf "$W"' EXIT
rc=0
SMP="${SMP:-1}" WORKDIR="$W/run" OS_EFI="$B_PIN_EFI" OS_KVM_WHERE=local \
    OS_KVM_READY='[RBT] Ready.' OS_KVM_HELLO='[RBT] dispatch' \
    OS_KVM_ALIVE='^\[RT\] proc block ok[[:space:]]*$' bash "$R/scripts/os_kvm.sh" || rc=$?
LOG="$W/run/serial.log"
if (( rc != 0 )); then
    if [[ -s $LOG ]]; then tail -40 "$LOG"; fi
    echo "FAIL: native OS boot (os_kvm status $rc)"
    exit 1
fi
if ! tr -d '\r' < "$LOG" | awk '
    $0 == "[RT] BSP: selfPid=0 procBlock ok" && !dispatch { bsp = 1 }
    $0 == "[RBT] dispatch" && bsp { dispatch = 1 }
    $0 == "[RT] proc block ok" && dispatch { worker = 1 }
    /^\[RT\] proc block MISMATCH|\[PANIC\]|KERNEL PANIC|\*\*\* system halted/ { failed = 1 }
    END { exit !(worker && !failed) }'; then
    grep -aE '^\[(RT|RBT|PANIC)\]' "$LOG" || true
    echo "FAIL: expected BSP PID 0 and consistent spawned process block after native dispatch"
    exit 1
fi
echo "PASS: native boot, BSP selfPid=0, and spawned process block"

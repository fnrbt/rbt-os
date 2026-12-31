#!/usr/bin/env bash
# Usage: scripts/arm64_virt.sh [build|test]
# build: write .cache/arm64-virt/Image. test (default): build it, then have arm64_devices.py, which
# owns QEMU and its lock, check that one image on two QEMU virt configurations.
# Environment: RBT_COMPILER_DIR (rbt-compiler checkout), RBTC (rbtc.dll), QEMU_SYSTEM_AARCH64,
# ARM64_VIRT_OUT (output directory instead of .cache/arm64-virt).
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
# Absolute, because the build steps run in $out.
out=$(realpath -m "${ARM64_VIRT_OUT:-$root/.cache/arm64-virt}")
compiler=$(realpath -m "${RBT_COMPILER_DIR:-$root/../rbt-compiler}")
rbtc=$(realpath -m "${RBTC:-$compiler/rbtc/bin/Release/net10.0/rbtc.dll}")
qemu=${QEMU_SYSTEM_AARCH64:-qemu-system-aarch64}

fail() { echo "FAIL: $*" >&2; exit 1; }

# step NAME COMMAND...: run COMMAND in $out, logging to NAME.log; show the log on failure.
step() {
    local log=$out/$1.log; shift
    (cd "$out" && "$@") > "$log" 2>&1 || { cat "$log" >&2; fail "$* (log: $log)"; }
}

build() {
    [[ -f $rbtc ]] || fail "no compiler at $rbtc (set RBT_COMPILER_DIR or RBTC)"
    mkdir -p "$out"

    # raw.fs is written against the intrinsic stubs in rbt_prelude.fs.
    local base=("$root"/os/{rbt_prelude,rc_attrs,units,raw,addr}.fs)
    # FSharp.Core must come first, or fsi fails to load Asm.dll (FileLoadException).
    local bin; bin=$(dirname "$rbtc")
    local fsi=(dotnet fsi --reference:"$bin/FSharp.Core.dll" --reference:"$bin/Asm.dll")

    # The noalloc kernel: boot.S includes arm_boot.bin.
    step rbtc-virt dotnet "$rbtc" --target aarch64-none -o "$out/virt.rbo" \
        --entry virtBoot --arg 0 --arg 0 "${base[@]}" \
        "$root"/os/{ipc_scalar,page_scalar,mem}.fs \
        "$root"/lib/driver/Device.fs "$root"/lib/protocols/{VirtioGpuWire,VnetWire}.fs \
        "$root"/drivers/virtio/SplitRing.fs \
        "$root"/os/arm64/{abi,platform,FdtRanges,mmu_granule,hal,pages,memory,user_layout,user_image,userspace,endpoint,grant,simple_fb,apple_soc,interrupt,virt,smp,virtio,pcie,io,network,display,desktop}.fs
    step link-virt "${fsi[@]}" "$root/tools/osimg/arm64.fsx" \
        "$out/virt.rbo" "$out/arm_boot.bin" "$out/boot.S"

    # The managed user programs: client and service, each compiled and linked on its own at the same fixed
    # address. The kernel image includes both binaries through user_image.S, not their objects.
    local role
    for role in client service; do
        step "rbtc-user-$role" dotnet "$rbtc" --target aarch64-none --kernel -o "$out/user_${role}.rbo" \
            --entry main "${base[@]}" "$root"/os/arm64/{user_task,user_managed,"user_${role}"}.fs
        step "link-user-$role" "${fsi[@]}" "$compiler/tools/arm64/kernel-link.fsx" \
            "$out/user_${role}.rbo" "$out/user_${role}.S"
        step "clang-user_${role}.o" clang --target=aarch64-none-elf -c -I"$out" \
            -o "$out/user_${role}.o" "$out/user_${role}.S"
        step "lld-user-$role" ld.lld --oformat=binary -T "$root/os/arm64/user_managed.ld" \
            -Map="$out/user_${role}.map" -o "$out/user_${role}.bin" "$out/user_${role}.o"
    done
    step link-user-image "${fsi[@]}" "$root/tools/osimg/arm64.fsx" --user \
        "$out/user_client.rbo" "$out/user_client.bin" \
        "$out/user_service.rbo" "$out/user_service.bin" "$out/user_image.S"

    # The managed payload.
    step rbtc-managed dotnet "$rbtc" --target aarch64-none --kernel -o "$out/managed.rbo" \
        --entry main "${base[@]}" "$root/os/arm64/managed.fs"
    step link-managed "${fsi[@]}" "$compiler/tools/arm64/kernel-link.fsx" \
        "$out/managed.rbo" "$out/managed.S"

    local src obj objects=()
    for src in "$root"/os/arm64/{virt,memory,userspace,user_task,interrupt,smp}.S \
        "$out"/{boot,user_image,managed}.S; do
        obj=$(basename "$src" .S).o
        step "clang-$obj" clang --target=aarch64-none-elf -c -I"$out" -o "$out/$obj" "$src"
        objects+=("$out/$obj")
    done
    local ldscript="$root/os/arm64/virt.ld"
    local imgname="Image"
    if [[ "${ARM64_PROFILE:-virt}" == "apple" ]]; then
        ldscript="$root/os/arm64/apple.ld"
        imgname="Image.apple"
    fi
    step lld ld.lld --oformat=binary -T "$ldscript" --entry=_start \
        -Map="$out/${imgname}.map" -o "$out/$imgname" "${objects[@]}"
    echo "built $out/$imgname"
}

# check MEMORY CPUS: keep the host proof in devices-MEMORY-CPUS.log, and the workdir only on failure.
check() {
    local workdir; workdir=$(mktemp -d "$out/devices-$1-$2.XXXXXX")
    python3 "$root/scripts/arm64_devices.py" "$qemu" "$out/Image" "$1" "$2" "$workdir" \
        | tee "$out/devices-$1-$2.log" || fail "$1, $2 CPUs (left in $workdir)"
    rm -rf "$workdir"
}

mode=${1:-test}
[[ $# -le 1 && ( $mode == build || $mode == test ) ]] || { echo "usage: $0 [build|test]" >&2; exit 2; }
[[ $mode == build ]] || command -v "$qemu" > /dev/null || fail "no $qemu (set QEMU_SYSTEM_AARCH64)"
build
[[ $mode == test ]] || exit 0

check 256M 2
check 384M 4

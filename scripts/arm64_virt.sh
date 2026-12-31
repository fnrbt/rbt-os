#!/usr/bin/env bash
# Usage: scripts/arm64_virt.sh [build|test]
# build: write .cache/arm64-virt/Image (real unified ARM64 kernel + shared gpu_comp + OsPanel + DesktopHome + actors).
# test (default): build it, then have arm64_devices.py check that one image on QEMU virt configurations.
# Environment: RBT_COMPILER_DIR (rbt-compiler checkout), RBTC (rbtc.dll), QEMU_SYSTEM_AARCH64,
# ARM64_VIRT_OUT (output directory instead of .cache/arm64-virt),
# ARM64_MANIFEST (default: os/files_desktop_arm64.txt), ARM64_PROFILE (virt|apple).
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
out=$(realpath -m "${ARM64_VIRT_OUT:-$root/.cache/arm64-virt}")
compiler=$(realpath -m "${RBT_COMPILER_DIR:-$root/../rbt-compiler}")
rbtc=$(realpath -m "${RBTC:-$compiler/rbtc/bin/Release/net10.0/rbtc.dll}")
manifest="${ARM64_MANIFEST:-$root/os/files_desktop_arm64.txt}"
qemu=${QEMU_SYSTEM_AARCH64:-qemu-system-aarch64}

fail() { echo "FAIL: $*" >&2; exit 1; }

step() {
    local log=$out/$1.log; shift
    (cd "$out" && "$@") > "$log" 2>&1 || { cat "$log" >&2; fail "$* (log: $log)"; }
}

expand_manifest() {
    local cdir="$out/contracts"
    mkdir -p "$cdir"
    bash "$root/scripts/os_files.sh" --compile "$cdir" "$1" | while IFS= read -r p; do
        if [[ "$p" == /* ]]; then printf '%s\n' "$p"
        else printf '%s\n' "$(realpath -m "$root/$p")"; fi
    done
}

expand_plain_list() {
    sed -e 's/#.*//' "$1" | tr -s ' \t' '\n\n' | sed '/^$/d' | while IFS= read -r p; do
        printf '%s\n' "$(realpath -m "$root/$p")"
    done
}

build() {
    [[ -f $rbtc ]] || fail "no compiler at $rbtc (set RBT_COMPILER_DIR or RBTC)"
    [[ -f $manifest ]] || fail "no ARM64 manifest at $manifest"
    mkdir -p "$out"

    local base=("$root"/os/{rbt_prelude,rc_attrs,units,raw,addr}.fs)
    local bin; bin=$(dirname "$rbtc")
    local fsi=(dotnet fsi --reference:"$bin/FSharp.Core.dll" --reference:"$bin/Asm.dll")

    # 1. Early EL1/MMU/GIC/SMP/EL0/Apple-SoC/PCIe no-alloc boot core (boot.S includes arm_boot.bin).
    step rbtc-virt dotnet "$rbtc" --target aarch64-none -o "$out/virt.rbo" \
        --entry virtBoot --arg 0 --arg 0 "${base[@]}" \
        "$root"/os/arch/arm64/{abi,platform,FdtRanges,hal,hw,libm}.fs \
        "$root"/os/{ipc_scalar,page_scalar,mem}.fs \
        "$root"/os/arch/arm64/mmu_granule.fs \
        "$root"/lib/driver/Device.fs "$root"/lib/protocols/{VirtioGpuWire,VnetWire}.fs \
        "$root"/drivers/virtio/SplitRing.fs \
        "$root"/os/arch/arm64/{pages,memory,user_layout,user_image,userspace,endpoint,grant,simple_fb,apple_soc,interrupt,virt,smp,virtio,pcie,io,network,display}.fs
    step link-virt "${fsi[@]}" "$root/tools/osimg/arm64.fsx" \
        "$out/virt.rbo" "$out/arm_boot.bin" "$out/boot.S"

    # 2. Managed Ring-3 EL0 user programs (client & service), compiled independently at fixed EL0 VA.
    local role
    for role in client service; do
        step "rbtc-user-$role" dotnet "$rbtc" --target aarch64-none --kernel -o "$out/user_${role}.rbo" \
            --entry main "${base[@]}" "$root"/os/arch/arm64/{user_task,user_managed,"user_${role}"}.fs
        step "link-user-$role" "${fsi[@]}" "$compiler/tools/arm64/kernel-link.fsx" \
            "$out/user_${role}.rbo" "$out/user_${role}.S"
        step "clang-user_${role}.o" clang --target=aarch64-none-elf -c -I"$out" \
            -o "$out/user_${role}.o" "$out/user_${role}.S"
        step "lld-user-$role" ld.lld --oformat=binary -T "$root/os/arch/arm64/user_managed.ld" \
            -Map="$out/user_${role}.map" -o "$out/user_${role}.bin" "$out/user_${role}.o"
    done
    step link-user-image "${fsi[@]}" "$root/tools/osimg/arm64.fsx" --user \
        "$out/user_client.rbo" "$out/user_client.bin" \
        "$out/user_service.rbo" "$out/user_service.bin" "$out/user_image.S"

    # 3. Expand shared Rbt.Contracts protocol sources (identical to x86_64 tools/build/b).
    mkdir -p "$out/contracts"
    mapfile -t contract_sources < <(B_ROOT="$root" "$root/tools/build/b" contract-sources "$out/contracts" | while IFS= read -r p; do if [[ "$p" == /* ]]; then printf '%s\n' "$p"; else printf '%s\n' "$(realpath -m "$root/$p")"; fi; done)

    # 4. Compile private ARM64 desktop actors (compositor=2, native-window=3, driver-virtio-gpu=4, driver-vnet=11, machines=15).
    local actor_args=()
    compile_actor() {
        local name=$1 id=$2; shift 2
        if [[ "${ARM64_REUSE_ACTORS:-0}" == "1" && -s "$out/actor_${id}.rbo" ]]; then
            echo "reusing cached ARM64 actor $name (id=$id)"
        else
            echo "compiling ARM64 actor $name (id=$id)..."
            step "rbtc-actor-$name" dotnet "$rbtc" --target aarch64-none --kernel --entry main \
                -o "$out/actor_${id}.rbo" "${contract_sources[@]}" "$@" "$root/lib/actor/Entry.fs"
        fi
        actor_args+=(--actor "$id" "$out/actor_${id}.rbo")
    }

    compile_actor compositor 2 \
        "$(realpath -m "$root/../rbt-composit/src/ScenePolicy.fs")" \
        "$(realpath -m "$root/../rbt-composit/src/Desktop/Server.fs")" \
        "$root/user/compositor/SurfaceLease.fs" "$root/user/compositor/FrameFlow.fs" \
        "$root/user/compositor/Seat.fs" "$root/user/compositor/Delivery.fs" \
        "$root/user/compositor/DrawProgram.fs" \
        "$(realpath -m "$root/../rbt-composit/src/ResizeGeometry.fs")" \
        "$root/user/compositor/WindowManager.fs" "$root/user/compositor/EventLoop.fs" \
        "$root/user/compositor/Server.fs" "$root/user/compositor/Actor.fs"

    mapfile -t depth_sources < <(expand_plain_list "$root/user/apps/depth.txt")
    compile_actor native-window 3 \
        "$(realpath -m "$root/../rbt-renderer/PixelRaster.fs")" \
        "$root/lib/graphics/Window.fs" "${depth_sources[@]}"

    compile_actor driver-virtio-gpu 4 \
        "$root/drivers/graphics/gpu_virtio.fs" "$root/drivers/graphics/VirtioActor.fs"

    compile_actor driver-vnet 11 \
        "$root/drivers/network/VnetActor.fs"

    mapfile -t machines_sources < <(expand_plain_list "$root/user/apps/machines.txt")
    compile_actor machines 15 \
        "$(realpath -m "$root/../rbt-renderer/PixelRaster.fs")" \
        "$root/lib/graphics/Window.fs" "${machines_sources[@]}"

    # 5. Compile the REAL Unified Shared RBT-OS Kernel + Compositor + Desktop (os/kernel.fs!).
    if [[ "${ARM64_REUSE_UNIFIED:-0}" == "1" && -s "$out/managed.rbo" ]]; then
        echo "reusing cached unified ARM64 kernel ($out/managed.rbo)"
    else
        mapfile -t unified_sources < <(expand_manifest "$manifest")
        echo "compiling unified ARM64 kernel (${#unified_sources[@]} files from $(basename "$manifest"))..."
        step rbtc-unified dotnet "$rbtc" --target aarch64-none --kernel --entry kernelMain \
            --define ADDR64 --define RBT --define ARM64 --preempt-poll \
            -o "$out/managed.rbo" "$root/os/rbt_prelude.fs" "${unified_sources[@]}"
    fi

    step link-unified "${fsi[@]}" "$root/tools/osimg/arm64_kernel_link.fsx" \
        "${actor_args[@]}" "$out/managed.rbo" "$out/managed.S"

    # 6. Assemble EL1/EL0 vectors + linked objects into a single bootable ARM64 Linux Image.
    local src obj objects=()
    for src in "$root"/os/arch/arm64/{virt,memory,userspace,user_task,interrupt,smp,el2_hv}.S \
        "$out"/{boot,user_image,managed}.S; do
        obj=$(basename "$src" .S).o
        step "clang-$obj" clang --target=aarch64-none-elf -c -I"$out" -o "$out/$obj" "$src"
        objects+=("$out/$obj")
    done
    local ldscript="$root/os/arch/arm64/virt.ld"
    local imgname="Image"
    if [[ "${ARM64_PROFILE:-virt}" == "apple" ]]; then
        ldscript="$root/os/arch/arm64/apple.ld"
        imgname="Image.apple"
    fi
    step lld ld.lld --oformat=binary -T "$ldscript" --entry=_start \
        -Map="$out/${imgname}.map" -o "$out/$imgname" "${objects[@]}"
    echo "built $out/$imgname ($(stat -c %s "$out/$imgname") bytes)"
}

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

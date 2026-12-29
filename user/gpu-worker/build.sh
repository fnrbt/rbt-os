#!/usr/bin/env bash
set -euo pipefail
if [[ $# != 1 || $1 != /* ]]; then
    echo "usage: $0 /absolute/output.elf" >&2
    exit 2
fi
# Opt-in draw telemetry for QA images. GpuWorker.fsproj reads it from the environment.
case ${RBT_GPU_QA:-0} in
    0|1) ;;
    *) echo "RBT_GPU_QA must be 0 or 1" >&2; exit 2 ;;
esac
export RBT_GPU_QA=${RBT_GPU_QA:-0}
cd "$(dirname "$0")"
root=$(cd ../.. && pwd)
sysroot=${RBT_MUSL_SYSROOT:-"$root/.cache/rbt-musl-sysroot"}
if [[ ! -f $sysroot/lib/librbt_musl.a ]]; then
    ../libc/build_musl_sysroot.sh "$sysroot"
fi

# Refresh the PAL and bridge against the checkout, including the musl errno ABI.
obj=obj/ring3
mkdir -p "$obj" "$(dirname "$1")"
flags=(-std=c11 -O2 -ffreestanding -fno-builtin -fno-pie -mcmodel=large -mno-red-zone
       -fno-stack-protector -fno-asynchronous-unwind-tables -DRBT_PAL_USE_LIBC_ERRNO
       -isystem "$sysroot/include")
objects=()
for src in worker.c ../dotnet-pal/rbt_pal.c ../libc/rbt_{musl_crt0,musl_bridge,posix,posix_pal_adapter,posix_net,posix_sig,posix_global,dl,dl_pal,musl_dl}.c; do
    object="$obj/$(basename "$src" .c).o"
    gcc "${flags[@]}" -c "$src" -o "$object"
    objects+=("$object")
done

dotnet msbuild GpuWorker.fsproj -restore -t:WorkerObjects -p:Configuration=Release -p:NuGetAudit=false
mapfile -t native < obj/worker.objects
# The image is linked at a high address. The binutils on VST relaxes GOTPCREL loads to
# 32-bit absolute operands, which cannot hold such an address: keep the GOT loads.
ld -static -nostdlib --no-relax --gc-sections --eh-frame-hdr -z noexecstack \
   -T "$root/tools/rbt-posix-sdk/rbt-posix.ld" -o "$obj/GpuWorker.elf" \
   "${objects[@]}" --start-group "${native[@]}" "$sysroot/lib/librbt_musl.a" \
   "$(gcc -print-libgcc-file-name)" --end-group
strip -o "$1" "$obj/GpuWorker.elf"

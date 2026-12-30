#!/usr/bin/env bash
# Environment, all absolute paths:
#   GpuSrc            rbt-gpu/src            (default: the sibling checkout)
#   ArtifactsPath     every obj and bin file (default: obj/artifacts here)
#   RBT_MUSL_SYSROOT  an existing sysroot    (default: .cache/rbt-musl-sysroot)
# Nothing is downloaded or installed: a missing sysroot or package is an error.
set -euo pipefail
if [[ $# != 1 || $1 != /* ]]; then
    echo "usage: $0 /absolute/output.elf" >&2
    exit 2
fi
cd "$(dirname "$0")"
root=$(cd ../.. && pwd)
sysroot=${RBT_MUSL_SYSROOT:-"$root/.cache/rbt-musl-sysroot"}
gpu=${GpuSrc:-"$root/../rbt-gpu/src"}
artifacts=${ArtifactsPath:-"$PWD/obj/artifacts"}
for path in "$sysroot" "$gpu" "$artifacts"; do
    if [[ $path != /* ]]; then
        echo "not an absolute path: $path" >&2
        exit 2
    fi
done
if [[ ! -f $sysroot/lib/librbt_musl.a ]]; then
    echo "no musl sysroot at $sysroot: set RBT_MUSL_SYSROOT, or run user/libc/build_musl_sysroot.sh" >&2
    exit 1
fi
if [[ ! -f $gpu/VirglWorker/Rbt.Gpu.VirglWorker.fsproj ]]; then
    echo "no VirglWorker project in $gpu: set GpuSrc" >&2
    exit 1
fi

# Refresh the PAL and bridge against the checkout, including the musl errno ABI.
obj=$artifacts/ring3
mkdir -p "$obj/no-packages" "$(dirname "$1")"
flags=(-std=c11 -O2 -ffreestanding -fno-builtin -fno-pie -mcmodel=large -mno-red-zone
       -fno-stack-protector -fno-asynchronous-unwind-tables -DRBT_PAL_USE_LIBC_ERRNO
       -isystem "$sysroot/include")
objects=()
for src in worker.c ../dotnet-pal/rbt_pal.c ../libc/rbt_{musl_crt0,musl_bridge,posix,posix_pal_adapter,posix_net,posix_sig,posix_global,dl,dl_pal,musl_dl}.c; do
    object="$obj/$(basename "$src" .c).o"
    gcc "${flags[@]}" -c "$src" -o "$object"
    objects+=("$object")
done

# As a global property, ArtifactsPath also keeps the GPU projects' output out of their
# checkout. The empty package source limits restore to packages that are already cached.
rm -f "$obj/worker.objects"
dotnet msbuild VirglWorker.fsproj -restore -t:WorkerObjects -p:Configuration=Release -p:NuGetAudit=false \
    -p:GpuSrc="$gpu" -p:ArtifactsPath="$artifacts" -p:RestoreSources="$obj/no-packages" \
    -p:WorkerObjectList="$obj/worker.objects"
mapfile -t native < "$obj/worker.objects"
# The image is linked at a high address. The binutils on VST relaxes GOTPCREL loads to
# 32-bit absolute operands, which cannot hold such an address: keep the GOT loads.
ld -static -nostdlib --no-relax --gc-sections --eh-frame-hdr -z noexecstack \
   -T "$root/tools/rbt-posix-sdk/rbt-posix.ld" -o "$obj/VirglWorker.elf" \
   "${objects[@]}" --start-group "${native[@]}" "$sysroot/lib/librbt_musl.a" \
   "$(gcc -print-libgcc-file-name)" --end-group
strip -o "$1" "$obj/VirglWorker.elf"

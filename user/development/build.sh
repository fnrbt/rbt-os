#!/usr/bin/env bash
# Usage: bash user/development/build.sh OUTDIR [path/to/runtimes/linux-musl-x64]
# The RBT musl sysroot and local rbt-posix-sdk image must already be built.
# Boot with -fw_cfg name=opt/fsc/dotnet-app,file=OUTDIR/coreclr-host.elf
#           -fw_cfg name=opt/fsc/dotnet-app-pkg,file=OUTDIR/rbtc.rpk1
#           -fw_cfg name=opt/fsc/dotnet-app-title,string=rbtc
# To persist Main.fs and Main.rbo, attach a provisioned FSCROOT-JFS disk
# and add -fw_cfg name=opt/fsc/development-jfs,string=1. Otherwise storage
# is temporary. In Development use Ctrl+S to save, F6 to build, F5 to run.
set -euo pipefail
cd "$(dirname "$0")/../.."
output=${1:?supply output directory}
runtime=${2:-"$HOME/.nuget/packages/microsoft.netcore.app.runtime.linux-musl-x64/10.0.16/runtimes/linux-musl-x64"}
compiler=$(dirname "$(tools/build/b path rbtc)")
sdk=$(dirname "$(realpath "$(command -v dotnet)")")/sdk/$(dotnet --version)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
shopt -s nullglob
# Exclude framework features not in the freestanding F# compiler's surface.
# Do not pack an SDK, project builders, NuGet caches or satellite assemblies.
framework=()
for dll in "$runtime"/lib/net10.0/*.dll; do
    case ${dll##*/} in
        Microsoft.VisualBasic*|System.Data.*|System.Linq.AsyncEnumerable.dll|System.Linq.Parallel.dll) continue;;
    esac
    framework+=("$dll")
done
# Rebuild just the assembler from the same pin. The kernel saves FXSAVE state,
# not AVX, so CoreCLR's managed intrinsic policy is not the CPU's scalar ISA.
git -C "${B_RBT_DIR:-../rbt-compiler}" archive "$(cat "$compiler/RBT_COMMIT")" \
    Directory.Build.props compiler/Asm | tar -C "$work" -xf -
patch -s -d "$work" -p1 < user/development/asm-cpuid.patch
dotnet build "$work/compiler/Asm/Asm.fsproj" -c Release --nologo -p:NuGetAudit=false -o "$work/asm"
assemblies=("${framework[@]}" "$work/asm/Asm.dll")
for dll in "$compiler"/*.dll; do
    if [[ ${dll##*/} != Asm.dll ]]; then assemblies+=("$dll"); fi
done
files=("${assemblies[@]}" "$runtime"/native/{libcoreclr,libclrjit,libSystem.Native,libSystem.IO.Compression.Native}.so)
refs=()
for lib in "${assemblies[@]}"; do refs+=("-r:$lib"); done
printf '%s\n' "${framework[@]}" "$compiler/FSharp.Core.dll" | sed 's|.*/||' > "$work/references.txt"
dotnet "$sdk/FSharp/fsc.dll" --nologo --noframework --targetprofile:netcore --target:exe --optimize+ \
    "${refs[@]}" --out:"$work/app.dll" user/development/Worker.fs
if [[ ${RBT_WORKER_TEST:-0} == 1 ]]; then
    # The differential test runs in an isolated temporary directory with
    # exactly the same compiler, source payload and assembly list as the RPK.
    for dll in "${assemblies[@]}"; do ln -sf "$(realpath "$dll")" "$work/"; done
    python3 scripts/test_development.py "$work" "$compiler/rbtc.runtimeconfig.json"
fi
python3 user/coreclr-host/pack_rpk1.py -o "$work/worker.rpk1" "${files[@]}" "$work/app.dll" "$work/references.txt"
if (( $(stat -c %s "$work/worker.rpk1") > 100663296 )); then
    echo 'Compiler package exceeds the 96 MiB PAL limit' >&2
    exit 1
fi
# These must be musl-targeted: the Linux host's GCC archives can pull glibc
# dependencies into the ring-3 runtime. The container only supplies archives.
if [[ -z ${LIBSTDCPP_A:-} || -z ${LIBGCC_EH_A:-} || -z ${LIBGCC_A:-} ]]; then
    podman run --rm --pull=never --network=none "${RBT_SDK_IMAGE:-localhost/rbt-posix-sdk:latest}" sh -ec '
        mkdir /tmp/abi
        for lib in libstdc++.a libgcc_eh.a libgcc.a; do
            cp "$(gcc -print-file-name="$lib")" /tmp/abi/
        done
        tar -C /tmp/abi -cf - libstdc++.a libgcc_eh.a libgcc.a
    ' | tar -C "$work" -xf - libstdc++.a libgcc_eh.a libgcc.a
    export LIBSTDCPP_A="$work/libstdc++.a" LIBGCC_EH_A="$work/libgcc_eh.a" LIBGCC_A="$work/libgcc.a"
fi
LINK_CXX_ABI=1 DOTNET_NATIVE="$runtime/native" bash user/coreclr-host/build.sh "$work/coreclr-host.elf"
mkdir -p "$output"
mv "$work/worker.rpk1" "$output/rbtc.rpk1"
mv "$work/coreclr-host.elf" "$output/coreclr-host.elf"

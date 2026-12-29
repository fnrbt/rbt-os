#!/usr/bin/env bash
# Reproducible build script for the minimal ring-3 CoreCLR host (coreclr-host.elf)
# and optional RPK1 runtime asset bundle.
#
# Usage:
#   ./user/coreclr-host/build.sh [OUT_ELF] [--pack-rpk1 OUT_RPK1]
#
# Requires:
#   - rbt-musl sysroot at .cache/rbt-musl-sysroot (or RBT_MUSL_SYSROOT=...)
#   - gcc, ld, python3
#
# C++ ABI / unwinding note:
#   libcoreclr.so (28 missing strong symbols) and libclrjit.so (22 missing
#   strong symbols) require libstdc++ / libgcc_eh symbols not present in
#   librbt_musl.a. This script detects local libstdc++.a and libgcc_eh.a.
#   NOTE: On Debian/Ubuntu hosts, GCC's libstdc++.a is compiled against glibc
#   rather than musl; for production ring-3 images prefer a musl-targeted
#   libstdc++.a / libc++.a + libunwind.a sysroot (override LIBSTDCPP_A /
#   LIBGCC_EH_A).
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
repo_root=$(cd "$here/../.." && pwd)
sysroot=${RBT_MUSL_SYSROOT:-"$repo_root/.cache/rbt-musl-sysroot"}
ldscript=${RBT_LDSCRIPT:-"$repo_root/tools/rbt-posix-sdk/rbt-posix.ld"}

out_elf="$here/coreclr-host.elf"
out_rpk1=""

while [[ $# -gt 0 ]]; do
    case "$1" in
        --pack-rpk1)
            out_rpk1="$2"
            shift 2
            ;;
        --help|-h)
            sed -n '2,18p' "$0"
            exit 0
            ;;
        *)
            out_elf="$1"
            shift
            ;;
    esac
done

for tool in gcc ld python3; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo "error: required tool '$tool' not found" >&2
        exit 1
    fi
done

if [[ ! -f "$sysroot/lib/librbt_musl.a" ]]; then
    echo "error: librbt_musl.a not found at $sysroot/lib/librbt_musl.a" >&2
    exit 1
fi
if [[ ! -f "$ldscript" ]]; then
    echo "error: linker script not found: $ldscript" >&2
    exit 1
fi

libstdcpp_a=${LIBSTDCPP_A:-$(gcc --print-file-name=libstdc++.a)}
libgcc_eh_a=${LIBGCC_EH_A:-$(gcc --print-file-name=libgcc_eh.a)}
libgcc_a=${LIBGCC_A:-$(gcc --print-file-name=libgcc.a)}

echo "coreclr-host build config:"
echo "  sysroot:     $sysroot"
echo "  ldscript:    $ldscript"
echo "  libstdc++.a: $libstdcpp_a"
echo "  libgcc_eh.a: $libgcc_eh_a"
echo "  libgcc.a:    $libgcc_a"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

cflags=(
    -std=c11
    -O2
    -Wall
    -Wextra
    -Werror
    -ffreestanding
    -fno-pic
    -fno-pie
    -mcmodel=large
    -mno-red-zone
    -fno-stack-protector
    -nostdinc
    -isystem "$sysroot/include"
    -isystem "$(gcc -print-file-name=include)"
)

gcc "${cflags[@]}" -c "$here/coreclr_host.c" -o "$tmp/coreclr_host.o"

# Optional host-exported C++ ABI/EH archives (set LINK_CXX_ABI=1 when supplying
# musl-targeted libstdc++.a / libgcc_eh.a; defaults to 0 to avoid silently
# pulling glibc-compiled objects into a musl ring-3 ELF).
extra_libs=()
if [[ "${LINK_CXX_ABI:-0}" == "1" ]]; then
    for lib in "$libstdcpp_a" "$libgcc_eh_a" "$libgcc_a"; do
        if [[ -f "$lib" ]]; then
            extra_libs+=("$lib")
        else
            echo "warning: LINK_CXX_ABI=1 requested but archive missing: $lib" >&2
        fi
    done
fi

dotnet_native=${DOTNET_NATIVE:-"$HOME/.nuget/packages/microsoft.netcore.app.runtime.linux-musl-x64/10.0.16/runtimes/linux-musl-x64/native"}
# Static linkers cannot see imports of a later dlopen. Reference the actual
# runtime's imports to retain archive members and publish them to rbt_dl.
sym_args=(--lib "$tmp/coreclr_host.o" --lib "$sysroot/lib/librbt_musl.a")
if [[ ${LINK_CXX_ABI:-0} == 1 ]]; then sym_args+=(--require-imports); fi
for lib in "${extra_libs[@]}"; do sym_args+=(--lib "$lib"); done
for so in "$dotnet_native"/{libcoreclr,libclrjit,libSystem.Native,libSystem.IO.Compression.Native}.so; do
    sym_args+=(--so "$so")
done
python3 "$here/gen_host_syms.py" "${sym_args[@]}" -o "$tmp/host_syms.c"
gcc "${cflags[@]}" -c "$tmp/host_syms.c" -o "$tmp/host_syms.o"

ld -static --eh-frame-hdr -z max-page-size=4096 -T "$ldscript" \
    -o "$tmp/coreclr-host.elf" \
    "$sysroot/lib/crt0.o" "$tmp/coreclr_host.o" "$tmp/host_syms.o" \
    --start-group \
    "$sysroot/lib/librbt_musl.a" \
    "${extra_libs[@]}" \
    --end-group

install -m 0755 "$tmp/coreclr-host.elf" "$out_elf"
echo "built $out_elf"

if [[ -n "$out_rpk1" ]]; then
    skia_native=${SKIA_NATIVE:-"$HOME/.nuget/packages/skiasharp.nativeassets.linux.nodependencies/2.88.9/runtimes/linux-musl-x64/native"}
    hb_native=${HB_NATIVE:-"$HOME/.nuget/packages/harfbuzzsharp.nativeassets.linux/8.3.1.1/runtimes/linux-musl-x64/native"}

    assets=(
        "libcoreclr.so=$dotnet_native/libcoreclr.so"
        "libclrjit.so=$dotnet_native/libclrjit.so"
        "libSystem.Native.so=$dotnet_native/libSystem.Native.so"
    )
    if [[ -f "$skia_native/libSkiaSharp.so" ]]; then
        assets+=("libSkiaSharp.so=$skia_native/libSkiaSharp.so")
    fi
    if [[ -f "$hb_native/libHarfBuzzSharp.so" ]]; then
        assets+=("libHarfBuzzSharp.so=$hb_native/libHarfBuzzSharp.so")
    fi
    python3 "$here/pack_rpk1.py" -o "$out_rpk1" "${assets[@]}"
fi

#!/usr/bin/env bash
# Build freestanding x86-64 C# NativeAOT ring-3 guest (dotnet_aot_guest.elf)
# using locally cached Microsoft.DotNet.ILCompiler 10.0.16 (ilc) in NoStdLib mode,
# linked against user/dotnet-pal/rbt_pal.c + crt_shim.c + user/dotnet-pal/pal.ld.
#
# Strict W^X ET_EXEC output:
#   0x8000010000  PT_LOAD RX (PF_R | PF_X): .text, ilc __managedcode, .rodata
#   0x8000020000  PT_LOAD RW (PF_R | PF_W): .data, ilc __modules, .bss
# Zero RWE segments, zero PT_INTERP, zero PT_DYNAMIC, zero libc/GLIBC symbols.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
pal_dir="$here/../dotnet-pal"
out=${1:-"$here/dotnet_aot_guest.elf"}

ilc_ver=${ILC_VERSION:-10.0.16}
ilc=${ILC:-"$HOME/.nuget/packages/runtime.linux-x64.microsoft.dotnet.ilcompiler/${ilc_ver}/tools/ilc"}
csc=${CSC:-/usr/lib/dotnet/sdk/10.0.116/Roslyn/bincore/csc}

if [[ ! -x "$csc" ]]; then
    # Fallback: discover any installed dotnet SDK Roslyn csc.
    csc=$(find /usr/lib/dotnet/sdk -path '*/Roslyn/bincore/csc' -type f 2>/dev/null | sort -V | tail -n 1 || true)
fi
if [[ ! -x "$csc" ]]; then
    echo "error: Roslyn csc not found (set CSC=...)" >&2
    exit 1
fi
if [[ ! -x "$ilc" ]]; then
    echo "error: ilc not found at $ilc (set ILC=...)" >&2
    exit 1
fi
for tool in gcc ld objcopy readelf nm; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo "error: required tool '$tool' not found" >&2
        exit 1
    fi
done

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

# 1. Compile minimal NoStdLib C# assembly with Roslyn csc.
"$csc" \
    /nologo \
    /nostdlib \
    /noconfig \
    /unsafe \
    /nullable:enable \
    /langversion:latest \
    /target:library \
    /optimize+ \
    /nowarn:CS8021 \
    /out:"$tmp/dotnet_aot_guest.dll" \
    "$here/MiniCore.cs" \
    "$here/Pal.cs" \
    "$here/Program.cs"

# 2. AOT-compile IL -> native x86-64 ELF object via ilc (minimal NoStdLib mode).
"$ilc" \
    "$tmp/dotnet_aot_guest.dll" \
    -o "$tmp/dotnet_aot_ilc.o" \
    --systemmodule:dotnet_aot_guest \
    --targetos:linux \
    --targetarch:x64 \
    --instruction-set:x86-64 \
    --reflectiondata:none \
    --nopreinitstatics \
    --noscan \
    --directpinvoke:rbt_pal \
    --export-unmanaged-entrypoints \
    --nativelib \
    -O

# 3. Map ilc sections into the standard RX/RW sections expected by pal.ld.
objcopy \
    --rename-section __managedcode=.text.managed \
    --rename-section .dotnet_eh_table=.rodata.dotnet_eh \
    --rename-section __modules=.data.dotnet_modules \
    "$tmp/dotnet_aot_ilc.o" \
    "$tmp/dotnet_aot_ilc_mapped.o"

# 4. Compile freestanding C PAL wrappers and CRT shim (matching dotnet-pal/build_gcc.sh).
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
    -fno-asynchronous-unwind-tables
    -U__linux__
    -U__unix__
)
gcc "${cflags[@]}" -c "$pal_dir/rbt_pal.c" -o "$tmp/rbt_pal.o"
gcc "${cflags[@]}" -c "$here/crt_shim.c" -o "$tmp/crt_shim.o"

# 5. Link into strict W^X ET_EXEC ELF64 with user/dotnet-pal/pal.ld.
ld -static -z max-page-size=4096 -T "$pal_dir/pal.ld" \
    -o "$tmp/dotnet_aot_guest.elf" \
    "$tmp/crt_shim.o" \
    "$tmp/dotnet_aot_ilc_mapped.o" \
    "$tmp/rbt_pal.o"

install -m 0755 "$tmp/dotnet_aot_guest.elf" "$out"

# 6. Static W^X & zero-libc sanity checks on the produced ELF.
hdr=$(readelf -h -lW -d "$out")
if ! grep -q "EXEC (Executable file)" <<<"$hdr"; then
    echo "error: output is not ET_EXEC" >&2
    exit 1
fi
if grep -q "INTERP" <<<"$hdr"; then
    echo "error: unexpected PT_INTERP segment" >&2
    exit 1
fi
if ! grep -q "There is no dynamic section" <<<"$hdr"; then
    echo "error: unexpected PT_DYNAMIC section" >&2
    exit 1
fi
if grep -E "LOAD.*RWE" <<<"$hdr" >/dev/null; then
    echo "error: forbidden RWE PT_LOAD segment detected" >&2
    exit 1
fi
undef=$(nm -u "$out")
if [[ -n "$undef" ]]; then
    echo "error: unresolved symbols in $out:" >&2
    echo "$undef" >&2
    exit 1
fi
if nm "$out" | grep -qi "GLIBC"; then
    echo "error: forbidden GLIBC symbol detected" >&2
    exit 1
fi
if ! nm "$out" | grep -q "dotnet_aot_main"; then
    echo "error: missing compiled C# entry symbol dotnet_aot_main" >&2
    exit 1
fi
if ! nm "$out" | grep -q "dotnet_aot_guest_RbtOs_DotNetAot_Program__"; then
    echo "error: missing ilc-compiled C# Program methods" >&2
    exit 1
fi

echo "Built $out ($(wc -c < "$out") bytes) - W^X RX/RW only, zero PT_INTERP, zero GLIBC, ilc C# verified."

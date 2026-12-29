#!/usr/bin/env bash
# Build the UEFI x64 boot selector. OUT.efi must not exist; it is never replaced.
set -euo pipefail
[[ $# == 1 && -n $1 ]] || { echo 'Usage: build.sh OUT.efi' >&2; exit 2; }
D=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
out_dir=$(cd -- "$(dirname -- "$1")" && pwd)
out=$out_dir/$(basename -- "$1")
CLANG=${CLANG:-clang}
LLD_LINK=${LLD_LINK:-lld-link}
ZIG=${ZIG:-zig}

[[ ! -e $out && ! -L $out ]] || { echo "FAIL: output already exists: $out" >&2; exit 1; }
for tool in "$CLANG" "$LLD_LINK" "$ZIG"; do
    command -v "$tool" >/dev/null || { echo "FAIL: missing tool: $tool" >&2; exit 1; }
done
zig_version=$("$ZIG" version)
[[ $zig_version == 0.13.* ]] || { echo "FAIL: Zig 0.13 required, found $zig_version" >&2; exit 1; }

# Scratch shares the output filesystem so publishing can be an atomic hard link.
W=$(mktemp -d "$out_dir/.boot-selector.XXXXXXXX")
trap 'rm -rf -- "$W"' EXIT
export TMPDIR=$W
cd "$W"

"$CLANG" --target=x86_64-pc-windows-msvc -std=c11 -ffreestanding -nostdlibinc \
    -Os -Wall -Wextra -fno-stack-protector -mno-stack-arg-probe -mno-red-zone \
    -fno-asynchronous-unwind-tables -c "$D/selector.c" -o "$W/selector.obj"

"$ZIG" build-obj "$D/hash.zig" -target x86_64-uefi-msvc -mcpu=baseline \
    -O ReleaseSmall -fstrip -fsingle-threaded -fno-stack-check -fno-stack-protector \
    --cache-dir "$W/zig-cache" --global-cache-dir "$W/zig-global-cache" \
    -femit-bin="$W/hash.obj"

"$LLD_LINK" /nologo /machine:x64 /subsystem:efi_application /entry:efi_main \
    /nodefaultlib /timestamp:0 "/out:$W/selector.efi" "$W/selector.obj" "$W/hash.obj"
[[ -s $W/selector.efi ]] || { echo 'FAIL: linker produced no image' >&2; exit 1; }

# link(2) fails if the name appeared meanwhile, so this cannot clobber.
ln -T -- "$W/selector.efi" "$out"

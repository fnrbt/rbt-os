#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
work=$(mktemp -d "$PWD/.build.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work PYTHONDONTWRITEBYTECODE=1
flags=(-ffreestanding -fno-stack-protector -fno-asynchronous-unwind-tables -mno-red-zone -O2 -Wall -Wextra -Werror)
clang -target x86_64-linux-gnu "${flags[@]}" -fPIC -nostdlib -shared -fuse-ld=lld \
    -Wl,--build-id=none,-Bsymbolic-functions,-z,now,--hash-style=sysv -o "$work/client.so" client.c
clang -target x86_64-pc-windows-msvc "${flags[@]}" -c client.c -o "$work/client.obj"
printf 'LIBRARY port.dll\nEXPORTS\n emit\n' > "$work/port.def"
llvm-dlltool -m i386:x86-64 -d "$work/port.def" -l "$work/port.lib"
lld-link /dll /noentry /nodefaultlib /fixed /base:0x8000000000 /timestamp:0 \
    /out:"$work/client.dll" "$work/client.obj" "$work/port.lib"
for abi in SYSV WIN64; do
    clang -target x86_64-linux-gnu -D"$abi" -c bridge.S -o "$work/$abi.o"
    llvm-objcopy -O binary -j .text "$work/$abi.o" "$work/$abi.bin"
done
python3 package.py "$work/client.so" "$work/client.dll" "$work/SYSV.bin" "$work/WIN64.bin" > "$work/images.fs"
case ${1:-} in
    --check)
        python3 test_elf.py "$work/client.so"
        python3 test_pe.py "$work/client.dll"
        cmp "$work/images.fs" ../../harness/probes/component_images.fs ;;
    '') mv "$work/images.fs" ../../harness/probes/component_images.fs ;;
    *) echo 'usage: build.sh [--check]' >&2; exit 2 ;;
esac

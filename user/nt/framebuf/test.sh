#!/usr/bin/env bash
set -euo pipefail
[[ $# == 1 && $1 = /* ]] || { echo 'usage: test.sh ABSOLUTE_OUTPUT_DIR' >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
pin=57f246028d7c0d0c4d31742f81d1becc991ff727
cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/$pin}
out=$cache/out
src=$cache/src
cross=$cache/tools/usr/bin/x86_64-w64-mingw32
mkdir -p "$1"
work=$(mktemp -d "$1/.framebuf.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work PYTHONPATH="$cache/pefile.whl"

flags=(-std=gnu11 -O2 -Wall -Wextra -Werror -ffreestanding -fno-stack-protector
       -mno-red-zone -nostdinc -fms-extensions -D_AMD64_ -D_M_AMD64 -D_M_X64
       -D_WIN64 -D__REACTOS__ -DDBG=0 -D_WIN32_WINNT=0x502 -DWINVER=0x502
       -DD3D_UMD_INTERFACE_VERSION=0x000C -DDXGKDDI_INTERFACE_VERSION=0x1052
       -isystem "$src/sdk/lib/pseh/include")
for dir in "$src/sdk/include"{,/crt,/ddk,/ndk,/psdk,/reactos,/vcruntime,/dxsdk} \
           "$out/sdk/include"{,/psdk,/ddk,/dxsdk,/reactos/mc}; do
    flags+=(-isystem "$dir")
done
for unit in host device test; do
    "$cross-gcc" "${flags[@]}" -c "$here/$unit.c" -o "$work/$unit.obj"
done
"$cross-ar" rcs "$work/framebuf-device.a" "$work/host.obj" "$work/device.obj"
"$cross-gcc" -nostdlib -Wl,--subsystem,native,--entry,framebuf_test,--image-base,0x8004000000 \
    "$work/test.obj" "$work/host.obj" "$out/sdk/lib/crt/liblibcntpr.a" -o "$work/framebuf-test.exe"
"${CC:-cc}" -fPIC -shared -x c -o "$work/entry.so" - <<'EOF'
int invoke(void *test, void *enable, void *producer, void *consumer, void *other)
{
    typedef int (__attribute__((ms_abi)) *Test)(void *, void *, void *, void *);
    return ((Test)test)(enable, producer, consumer, other);
}
EOF
python3 -s -B "$here/test_pe.py" "$out" "$work"
mv "$work/framebuf-device.a" "$1/framebuf-device.a"

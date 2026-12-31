#!/usr/bin/env bash
# Run SDK consumers natively against the compiled D3D11 and DXGI DLLs.
# Windows stay hidden: PE code that makes a system call is killed.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: check.sh ABSOLUTE_CLIENT_OUTPUT' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: D3D11 consumer tests NOT RUN: they need native x86-64 Linux' >&2
    exit 77
fi
dlls=$1
for name in user32 d3d11 dxgi; do
    [[ -f $dlls/$name.dll ]] || { echo "missing $dlls/$name.dll: run build-client.sh with --d3d11" >&2; exit 2; }
done
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"

# As in build-client.sh, only Zig's MinGW headers are used.
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
cc=(clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -fno-unwind-tables
    -fno-asynchronous-unwind-tables -O2 -ffunction-sections -fdata-sections -fms-extensions -fwrapv
    -std=c23 -Wall -Wextra -Werror -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601
    -I. -I"$work" -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any")

python3 - ../../../../../rbt-gpu/tests/DxbcFixtures.fsx "$work/shaders.inc" <<'EOF'
import base64, re, sys

source = open(sys.argv[1], encoding='utf-8').read()
with open(sys.argv[2], 'w', encoding='ascii') as out:
    for name in ('colorVertex', 'colorPixel'):
        found = re.findall(rf'^let {name} = Convert\.FromBase64String "([A-Za-z0-9+/=]+)"\s*$', source, re.M)
        if len(found) != 1:
            sys.exit(f'{sys.argv[1]}: expected one {name} fixture')
        blob = base64.b64decode(found[0], validate=True)
        print(f'static const BYTE {name}[] = {{{",".join(map(str, blob))}}};', file=out)
EOF

# These import libraries name the public SDK entries. pe.py binds them to the DLLs' real exports.
printf 'LIBRARY d3d11.dll\nEXPORTS\n    D3D11CreateDevice\n' > "$work/d3d11.def"
printf 'LIBRARY dxgi.dll\nEXPORTS\n    CreateDXGIFactory1\n    CreateDXGIFactory2\n' > "$work/dxgi.def"
printf 'LIBRARY user32.dll\nEXPORTS\n    RegisterClassW\n    CreateWindowExW\n    DefWindowProcW\n    DestroyWindow\n' > "$work/user32.def"
for name in d3d11 dxgi user32; do
    llvm-dlltool -m i386:x86-64 -D "$name.dll" -d "$work/$name.def" -l "$work/$name.lib"
done
clang -O2 -Wall -Wextra -Werror run.c -o "$work/run"

failed=0
for name in dxgi d3d11 angle_d3d11_test; do
    "${cc[@]}" -c "$name.c" -o "$work/$name.obj"
    lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0 \
        /entry:TestMain /base:0x8000000000 /out:"$work/$name.exe" "$work/$name.obj" \
        "$work/d3d11.lib" "$work/dxgi.lib" "$work/user32.lib"
    python3 -s -B image.py "$work/$name.exe" "$dlls" "$work/$name.image"
    status=0
    "$work/run" "$work/$name.image" "$name.c" || status=$?
    if [[ $status != 0 ]]; then
        failed=1
        case $status in
            1|2) ;; # run already explained these.
            159) echo "$name.c: killed by SIGSYS (a system call from PE code)" >&2 ;;
            *) echo "$name.c: exited with status $status (139 is a memory fault)" >&2 ;;
        esac
    fi
done
exit "$failed"

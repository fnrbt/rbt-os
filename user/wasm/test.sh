#!/usr/bin/env bash
# CLANG and WASM_LD may point at an isolated LLVM toolchain. RBTC is
# inherited by the existing box builder. No C library or WASI SDK required.
set -euo pipefail
if (( $# > 2 )) || [[ ${1:-} == --* && ( $# != 1 || ( $1 != --generate && $1 != --app && $1 != --image && $1 != --qr ) ) ]]; then
    echo 'usage: test.sh [FOLD.rbx [BLEND.rbx]] | --generate | --app | --image | --qr' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
ld=$(command -v "${WASM_LD:-wasm-ld}") || { echo 'set WASM_LD to wasm-ld' >&2; exit 1; }
compile() {
    local entry=$1 stack=0; shift
    if [[ $entry == qr ]]; then stack=64512; fi
    "${CLANG:-clang}" --target=wasm32 -ffreestanding -nostdlib -O2 -fuse-ld="$ld" \
        -Wl,--no-entry,--strip-all,--stack-first,-z,stack-size="$stack",--export="$entry" \
        "$@" "$here/$entry.c" -o "$work/$entry.wasm"
}
# Address zero is the first byte of Wasm memory, not a null dereference.
linear() {
    compile "$1" -fno-delete-null-pointer-checks -Wl,--initial-memory=65536,--max-memory=65536
}
if [[ ${1:-} != --app && ${1:-} != --image ]]; then
    # Leave room for the library tables above the C stack. The guest
    # allocator grows memory for the QR working set, up to two pages.
    compile qr -Oz -flto -mbulk-memory -Wl,--initial-memory=65536,--max-memory=131072 \
        "$here/qrcodegen/qrcodegen.c"
    if [[ ${1:-} != --generate ]]; then
        RBTC="${RBTC:-$(cd "$here/../.." && tools/build/b path rbtc)}" node "$here/test-qr.mjs" "$work"
        if [[ ${1:-} == --qr ]]; then exit; fi
    fi
fi
if [[ ${1:-} != --app ]]; then linear dither; fi
if [[ ${1:-} == --image ]]; then
    node "$here/test-image.mjs" "$work"
    exit
fi
compile lights
linear history
compile lamp
if [[ ${1:-} == --app ]]; then
    node "$here/test-app.mjs" "$work"
    exit
fi
linear composite
if [[ ${1:-} == --generate ]]; then
    # Unlike the scalar RBX ABI, these modules are linked with explicit hosts.
    node "$here/lower.mjs" --linear "$work/composite.wasm" > "$work/WasmMemory.fs"
    node "$here/lower.mjs" --linear --kernel History "$work/history.wasm" > "$work/WasmHistory.fs"
    node "$here/lower.mjs" --page --kernel Dither "$work/dither.wasm" > "$work/WasmDither.fs"
    node "$here/lower.mjs" --program --kernel Qr "$work/qr.wasm" > "$work/WasmQr.fs"
    for entry in lights lamp; do
        node "$here/lower.mjs" --kernel "${entry^}" "$work/$entry.wasm" > "$work/Wasm${entry^}.fs"
    done
    for source in "$work"/Wasm*.fs; do
        dest="$here/../boxes/${source##*/}"
        [[ -f $dest ]] && cmp -s "$source" "$dest" || cp "$source" "$dest"
    done
    exit
fi
fold=${1:-$here/../../.cache/import/fold.rbx}
blend=${2:-$(dirname "$fold")/wasm-blend.rbx}
if [[ $fold == "$blend" || $fold -ef $blend ]]; then echo 'expected distinct output paths' >&2; exit 2; fi
compile fold
compile blend
node "$here/test.mjs" "$work"
node "$here/test-image.mjs" "$work"
node "$here/test-app.mjs" "$work"
mkdir -p "$(dirname "$fold")" "$(dirname "$blend")"
bash "$here/build.sh" "$fold" "$work/fold.wasm"
bash "$here/build.sh" "$blend" "$work/blend.wasm"
echo "Packaged $fold and $blend"
# Reuse the renderer probe, with fold still in the optional sample slot.
printf 'OS_KVM_BOX=%q OS_KVM_BOX_WASM=%q bash scripts/test_box.sh\n' "$blend" "$fold"

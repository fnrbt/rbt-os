#!/usr/bin/env bash
set -euo pipefail

if [[ $(uname -sm) != 'Linux x86_64' ]]; then
    echo 'Rbt.Crypto requires Linux x64 (SysV ABI).' >&2
    exit 1
fi

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
compiler=${B_RBT_DIR:-"$root/../rbt-compiler"}
read -r pin _ < "$root/tools/build/rbt.pin"
if [[ ! $pin =~ ^[0-9a-f]{7,40}$ ]]; then
    echo 'Invalid compiler commit in tools/build/rbt.pin' >&2
    exit 1
fi

out=$1
mkdir -p "$(dirname "$out")"
work=$(mktemp -d "$out.XXXXXXXX")
trap 'rm -rf "$work"' EXIT

# Load the OS assembler and routine builders, not CryptoPack or the compiler frontend.
loads=()
for src in Crypto{Asm,Hash,Aes,Chacha,Ec,}.fs; do
    git -C "$compiler" show "$pin:compiler/Crypto/$src" > "$work/$src"
    loads+=("--load:$src")
done
(
    cd "$work"
    dotnet fsi --quiet "${loads[@]}" --exec "$here/emit.fsx"
    as --64 -o crypto.o crypto.s
    ld -shared -soname librbtcrypto.so -z separate-code -z noexecstack -z relro -z now \
        -o librbtcrypto.so crypto.o
)
mv "$work/librbtcrypto.so" "$out"

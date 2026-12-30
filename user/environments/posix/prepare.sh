#!/usr/bin/env bash
# Usage: bash prepare.sh OUT
# Builds the musl string leaves named by exports.tsv into OUT/musl.o.
set -euo pipefail
export LC_ALL=C

die() { echo "prepare.sh: $*" >&2; exit 1; }

[[ $# == 1 && $1 == /* && -d $1 ]] || die "usage: bash prepare.sh OUT (absolute existing directory)"
out=$(realpath "$1")
[[ $out != / ]] || die "OUT must not be the filesystem root"
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
repo=$(cd "$here/../../.." && pwd)

version=1.2.5
archive=musl_$version.orig.tar.gz
url=https://deb.debian.org/debian/pool/main/m/musl/$archive
sha=a9a118bbe84d8764da0ea0d28b3ab3fae8477fc7e4085d90102b8596fc7c75e4
prefix=rbtx_musl_

names=$(awk -F'\t' 'NF != 5 || $2 !~ /^[a-z]+$/ { exit 1 } { print $2 }' "$here/exports.tsv") ||
    die "malformed exports.tsv"
mapfile -t leaves <<<"$names"
[[ ${#leaves[@]} == 5 ]] || die "exports.tsv must name exactly five leaves"

work=$(mktemp -d "$out/musl.XXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR="$work"
src=$work/src
mkdir "$src" "$work/obj"

if [[ -n ${MUSL_TARBALL:-} ]]; then
    [[ $MUSL_TARBALL == /* ]] || die "MUSL_TARBALL must be absolute"
    tarball=$MUSL_TARBALL
elif [[ -f $repo/.cache/media-guest/archives/$archive ]]; then
    tarball=$repo/.cache/media-guest/archives/$archive
else
    tarball=$out/$archive
    curl -fsSL -o "$tarball" "$url"
fi
[[ -f $tarball ]] || die "missing $tarball"
actual=$(sha256sum <"$tarball")
[[ ${actual%% *} == "$sha" ]] || die "SHA256 mismatch: $tarball"
tar -xzf "$tarball" -C "$src" --strip-components=1 --no-same-owner

make -s -C "$src" ARCH=x86_64 obj/include/bits/alltypes.h

objects=()
for leaf in "${leaves[@]}"; do
    clang --target=x86_64-linux-musl -O2 -ffreestanding -fPIC -fvisibility=hidden \
        -fno-builtin -fno-stack-protector -mno-red-zone -fno-asynchronous-unwind-tables \
        -nostdinc -isystem "$src/arch/x86_64" -isystem "$src/arch/generic" \
        -isystem "$src/obj/include" -isystem "$src/include" \
        -c "$src/src/string/$leaf.c" -o "$work/obj/$leaf.o"
    objects+=("$work/obj/$leaf.o")
done
ld -r -o "$work/combined.o" "${objects[@]}"
objcopy --remove-section=.llvm_addrsig --prefix-symbols="$prefix" "$work/combined.o" "$work/musl.o"

# Every non-local symbol must be one of the defined leaf functions.
undefined=$(nm -u "$work/musl.o")
[[ -z $undefined ]] || die "undefined symbols: $undefined"
readelf -sW "$work/musl.o" >"$work/symbols"
symbols=$(awk '$1 ~ /^[0-9]+:$/ && $5 != "LOCAL" { print $4, $5, $8 }' "$work/symbols" | sort)
expected=$(printf "FUNC GLOBAL $prefix%s\n" "${leaves[@]}" | sort)
[[ $symbols == "$expected" ]] || die "unexpected global symbols: $symbols"

# Columns after joining "[ N]": index, name, type, address, offset, size, entsize, flags.
readelf -SW "$work/musl.o" | sed 's/\[ */[/' >"$work/sections"
bad=$(awk '$1 ~ /^\[[0-9]+\]$/ && $1 != "[0]" &&
    ($2 ~ /^\.(preinit|init|fini|ctors|dtors|tdata|tbss)/ || $8 ~ /T/ ||
     ($8 ~ /W/ && $6 !~ /^0+$/)) { print $2 }' "$work/sections")
[[ -z $bad ]] || die "forbidden sections: $bad"

objdump -d --no-show-raw-insn "$work/musl.o" >"$work/disassembly"
if grep -P '\t(syscall|sysenter|int +\$0x80)|%fs:' "$work/disassembly" >&2; then
    die "forbidden syscall or TLS instruction"
fi

cp "$src/COPYRIGHT" "$out/musl.COPYRIGHT"
{
    printf 'version\t%s\nurl\t%s\nsha256\t%s\n' "$version" "$url" "$sha"
    for leaf in "${leaves[@]}"; do
        printf 'leaf\t%s\tsrc/string/%s.c\t%s\n' "$leaf" "$leaf" "$prefix$leaf"
    done
} >"$out/musl.provenance.tsv"
mv "$work/musl.o" "$out/musl.o"
printf '%s\n' "$out/musl.o" >>"$out/objects.txt"

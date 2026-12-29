#!/usr/bin/env bash
# Package OUT/librbtx_posix.so.1 as one versioned veneer DSO per ELF stem, then
# link and run a freestanding consumer. Usage: bash elf/run.sh OUT
set -euo pipefail
export LC_ALL=C # stable readelf text and sort order

out=${1:?usage: run.sh OUT}
here=$(dirname "$(realpath "${BASH_SOURCE[0]}")")
map=$(dirname "$here")/exports.tsv
canonical=librbtx_posix.so.1
cd "$out"

ldflags=(-z now -z noexecstack --hash-style=both --enable-new-dtags -rpath '$ORIGIN' -L.)

# check FILE TAG EXPECTED: compare all values of a dynamic tag, then print them.
check() {
  local actual
  actual=$(readelf -dW "$1" | sed -nE "s/.*\($2\).*\[(.*)\].*/\1/p" | sort | paste -sd' ')
  [[ $actual == "$3" ]] || {
    printf '%s: %s is [%s], expected [%s]\n' "$1" "$2" "$actual" "$3" >&2
    exit 1
  }
  printf '%-22s %-8s %s\n' "$1" "$2" "$actual"
}

declare -A veneers globals
while IFS=$'\t' read -r stem _ public impl _; do
  veneers[$stem]+="
.globl $public
.type $public, @function
$public:
	jmp $impl@PLT
.size $public, . - $public
"
  globals[$stem]+=" $public;"
done <"$map"
stems=("${!veneers[@]}")

for stem in "${stems[@]}"; do
  lib=lib$stem.so
  printf '.text\n%s' "${veneers[$stem]}" >"$stem.s"
  printf '%s { global:%s local: *; };\n' "$stem" "${globals[$stem]}" >"$stem.map"
  as --64 -o "$stem.o" "$stem.s"
  ld -shared -z defs "${ldflags[@]}" -soname "$lib.1" --version-script "$stem.map" \
    -o "$lib.1" "$stem.o" "-l:$canonical"
  ln -sfn "$lib.1" "$lib"
  check "$lib.1" SONAME "$lib.1"
  check "$lib.1" NEEDED "$canonical"
  check "$lib.1" RUNPATH '$ORIGIN'
done

as --64 -o linked.o "$here/linked.S"
# GNU ld 2.42 merges linked.S's version-specific rbtx_kind references into one
# incorrect reference; ld.lld keeps all three.
ld.lld --dynamic-linker /lib64/ld-linux-x86-64.so.2 "${ldflags[@]}" -rpath-link . \
  -o linked linked.o --as-needed "${stems[@]/#/-l}"

# Exact match: every veneer is needed, and the canonical library is not.
check linked NEEDED "$(printf 'lib%s.so.1\n' "${stems[@]}" | sort | paste -sd' ')"
check linked RUNPATH '$ORIGIN'
readelf --dyn-syms -W linked | grep -F 'rbtx_kind@'

./linked
echo 'linked: ok'
python3 -E -B "$here/probe.py" "$map"

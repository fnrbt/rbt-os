#!/usr/bin/env bash
# Usage: bash publish.sh OUT
#   OUT: fresh absolute directory holding
#     exports.tsv   filename, public, impl, version, ordinal; tab-separated, no header
#     rbt_posix.o   PIC ET_REL with the F# runtime and every implementation
#     objects.txt   absolute paths of native .o/.a inputs, one per line
# Links those inputs into two SysV x86_64 forms. Use one per application, never both.
# Dynamic: librbt_posix.so.1 plus facades. Applications must hold the root:
#   ld    ... -L OUT @OUT/rbt-posix-root.rsp -l:libEGL.so.1 ...
#   clang ... -L OUT -Wl,@OUT/rbt-posix-root.rsp -l:libEGL.so.1 ...
# Static: one object with the public names, rbt_env_* and optional rbt_bind_heap:
#   ld -static ... --whole-archive OUT/librbt_posix_env.a --no-whole-archive ...
set -euo pipefail
export LC_ALL=C

die() { printf 'publish.sh: %s\n' "$*" >&2; exit 1; }

[[ $# -eq 1 && $1 == /* && -d $1 ]] || die 'usage: publish.sh OUT (absolute directory)'
out=$(realpath -- "$1")
[[ $out != / ]] || die 'OUT must not be the filesystem root'
cd -- "$out"

root=librbt_posix.so.1
static=librbt_posix_env
lld=(ld.lld -m elf_x86_64 --no-dependent-libraries --fatal-warnings)
version=RBT_POSIX_1.0
target=x86_64-unknown-linux-gnu
declare -A links=(
  [libc.musl-x86_64.so.1]=libc.so
  [libEGL.so.1]=libEGL.so
  [libGLESv2.so.2]=libGLESv2.so
  [libvulkan.so.1]=libvulkan.so
)
for file in exports.tsv rbt_posix.o objects.txt; do
  [[ -f $file ]] || die "missing $file"
done
readelf -hW rbt_posix.o | grep -E '^ *Type: +REL ' > /dev/null || die 'rbt_posix.o is not ET_REL'
mapfile -t objects < objects.txt
for file in "${objects[@]}"; do
  [[ $file == /*.[oa] && -f $file ]] || die "objects.txt: not an absolute .o/.a file: $file"
done
inputs=(rbt_posix.o "${objects[@]}")

tmp=$(mktemp -d "$out/.publish.XXXXXX")
trap 'rm -rf -- "$tmp"' EXIT
export TMPDIR="$tmp"

awk -F '\t' -v version="$version" -v files="${!links[*]}" '
  function fail(why) { print "exports.tsv:" NR ": " why > "/dev/stderr"; bad = 1 }
  BEGIN { n = split(files, a, " "); for (i = 1; i <= n; i++) known[a[i]]; id = "^[A-Za-z_][A-Za-z0-9_]*$" }
  NF != 5         { fail("expected 5 fields"); next }
  !($1 in known)  { fail("unexpected filename: " $1) }
  $2 !~ id        { fail("invalid public name: " $2) }
  $3 !~ id        { fail("invalid implementation name: " $3) }
  $2 ~ /^rbt_(env_|bind_heap$)/ || $3 ~ /^rbt_(env_|bind_heap$)/ { fail("loader-private name: " $2 " " $3) }
  $4 != version   { fail("expected version " version) }
  $5 != "-"       { fail("expected ordinal -") }
  seen[$1, $2]++  { fail("duplicate export: " $1 " " $2) }
  END { if (!NR) fail("empty manifest"); exit bad }
' exports.tsv || die 'invalid manifest'

# Print the identity tags of a dynamic section, sorted.
tags() {
  readelf -dW "$1" |
    sed -nE 's/.*\((NEEDED|SONAME|RPATH|RUNPATH)\).*\[(.*)\]$/\1 \2/p' | sort
}

# Exports come from rbt_posix.o itself, never from a native input.
nm -g --defined-only rbt_posix.o > "$tmp/root.defs"
awk '
  NR == FNR { impl[$3]; next }
  $2 == "T" && (($3 in impl) || $3 ~ /^rbt_(env_|bind_heap$)/) { print $3; delete impl[$3] }
  END {
    for (name in impl) { print "not a T symbol in rbt_posix.o: " name > "/dev/stderr"; bad = 1 }
    exit bad
  }
' exports.tsv "$tmp/root.defs" > "$tmp/root.exports" || die 'missing implementations'
{
  printf '{\n  global:\n'
  sed 's/.*/    &;/' "$tmp/root.exports"
  printf '  local: *;\n};\n'
} > "$tmp/root.ver"
"${lld[@]}" -shared -soname "$root" --no-undefined -z text -z now -z relro \
  -z separate-code -z noexecstack -z max-page-size=4096 -Bsymbolic-functions \
  --hash-style=both --no-undefined-version --version-script "$tmp/root.ver" \
  -o "$tmp/$root" "${inputs[@]}"

# The root is self-contained and exports exactly root.exports.
printf 'SONAME %s\n' "$root" > "$tmp/root.want"
tags "$tmp/$root" > "$tmp/root.tags"
diff -u "$tmp/root.want" "$tmp/root.tags" >&2 || die "$root dynamic tags differ"
readelf -dW "$tmp/$root" > "$tmp/root.dyn"
if grep TEXTREL "$tmp/root.dyn" >&2; then die "$root has text relocations"; fi
nm -D --undefined-only "$tmp/$root" > "$tmp/root.undef"
[[ ! -s $tmp/root.undef ]] || { cat "$tmp/root.undef" >&2; die "$root has undefined symbols"; }
nm -D --defined-only "$tmp/$root" > "$tmp/root.syms"
awk -v root="$root" '
  function fail(why) { print why > "/dev/stderr"; bad = 1 }
  FILENAME == ARGV[1] { pub[$2]; next }
  FILENAME == ARGV[2] { want[$1]; next }
  {
    name = $NF; sub(/@.*/, "", name)
    if (name in pub || name ~ /^rbtx_musl_/) { fail("forbidden root export: " name); next }
    if ($2 == "A" && name == root) next # base version node
    if (!(name in want)) { fail("unapproved root export: " name); next }
    if ($2 !~ /^[TWi]$/) fail("root export is not a function: " name)
    have[name]
  }
  END { for (name in want) if (!(name in have)) fail("missing root export: " name); exit bad }
' exports.tsv "$tmp/root.exports" "$tmp/root.syms" || die "$root export audit failed"

built=() veneers=()
for file in "${!links[@]}"; do
  work=$tmp/$file
  awk -v file="$file" '$1 == file' exports.tsv > "$work.map"
  [[ -s $work.map ]] || continue

  # Variadic musttail forwards every GPR, SSE and stack argument untouched.
  awk -v target="$target" '
    BEGIN { printf "target triple = \"%s\"\n", target }
    !seen[$3]++ { printf "declare void @%s(...)\n", $3 }
    { printf "define void @%s(...) {\n  musttail call void (...) @%s(...)\n  ret void\n}\n", $2, $3 }
  ' "$work.map" > "$work.ll"
  awk -v version="$version" '
    BEGIN { print version " {\n  global:" }
    { print "    " $2 ";" }
    END { print "  local: *;\n};" }
  ' "$work.map" > "$work.ver"
  clang --target="$target" -x ir -O2 -fPIC -ffreestanding -fno-builtin -c "$work.ll" -o "$work.o"

  # Each veneer must be exactly one jump to its implementation, then padding.
  objdump -dr --no-show-raw-insn "$work.o" > "$work.dis"
  awk '
    function fail(why) { print why ": " $0 > "/dev/stderr"; bad = 1 }
    NR == FNR { want[$2] = $3; n++; next }
    /^$/ || /file format elf64-x86-64$/ || /^Disassembly of section \.text:$/ { next }
    /^[0-9a-f]+ <.*>:$/ {
      if (cur != "" && state != 3) fail("incomplete veneer " cur)
      cur = $2; gsub(/[<>:]/, "", cur)
      if (!(cur in want) || seen[cur]++) fail("unexpected function")
      count++; state = 1; next
    }
    /^\t+[0-9a-f]+: R_X86_64_/ {
      if (state != 2 || $2 != "R_X86_64_PLT32" || $3 != want[cur] "-0x4") fail("bad relocation in " cur)
      state = 3; next
    }
    /^ *[0-9a-f]+:\t/ {
      ins = $0; sub(/^ *[0-9a-f]+:\t/, "", ins)
      if (state == 1 && ins ~ /^jmpq? /) { state = 2; next }
      if (state == 3 && ins ~ /^((data16|cs) )*(nop[wl]?( .*)?|xchg +%ax,%ax) *$/) next
      fail("bad instruction in " cur); next
    }
    { fail("unrecognized disassembly") }
    END { if (count != n || state != 3) fail("incomplete veneers"); exit bad }
  ' "$work.map" "$work.dis" || die "$file veneer audit failed"

  ld -m elf_x86_64 -shared -z defs -z now -z noexecstack --hash-style=both \
    --enable-new-dtags -rpath '$ORIGIN' -soname "$file" \
    --version-script "$work.ver" -o "$work" "$work.o" -L "$tmp" "-l:$root"

  printf '%s\n' "NEEDED $root" 'RUNPATH $ORIGIN' "SONAME $file" > "$work.want"
  tags "$work" > "$work.got"
  diff -u "$work.want" "$work.got" >&2 || die "$file dynamic tags differ"

  awk -v version="$version" '{ print "T " $2 "@@" version }' "$work.map" | sort > "$work.want"
  nm -D --defined-only "$work" |
    awk -v version="$version" '$2 == "A" && index($3, version) == 1 { next } { print $2, $3 }' |
    sort > "$work.got"
  diff -u "$work.want" "$work.got" >&2 || die "$file exports differ"

  awk '{ print $3 }' "$work.map" | sort -u > "$work.want"
  nm -D --undefined-only "$work" | awk '{ sub(/@.*/, "", $NF); print $NF }' | sort > "$work.got"
  diff -u "$work.want" "$work.got" >&2 || die "$file imports differ"
  built+=("$file") veneers+=("$work.o")
done

# Link the core without veneers first: a strong veneer would silently override
# a weak native definition of the same name.
"${lld[@]}" -r -o "$tmp/core.o" "${inputs[@]}"
nm -g --defined-only "$tmp/core.o" > "$tmp/core.defs"
awk '
  function fail(why) { print why > "/dev/stderr"; bad = 1 }
  FILENAME == ARGV[1] { if ($2 in pub) fail("public name in two facades: " $2); pub[$2]; print $2; next }
  FILENAME == ARGV[2] { if ($1 ~ /^rbt_(env_|bind_heap$)/) print $1; next }
  $3 in pub { fail("public name already defined: " $3) }
  $2 == "C" { fail("common symbol cannot be made local: " $3) }
  END { exit bad }
' exports.tsv "$tmp/root.exports" "$tmp/core.defs" | sort > "$tmp/static.keep" ||
  die 'static name audit failed'
"${lld[@]}" -r -o "$tmp/static.o" "$tmp/core.o" "${veneers[@]}"
objcopy --remove-section=.llvm_addrsig --keep-global-symbols="$tmp/static.keep" \
  "$tmp/static.o" "$tmp/$static.o"
nm -u "$tmp/$static.o" > "$tmp/static.undef"
[[ ! -s $tmp/static.undef ]] || { cat "$tmp/static.undef" >&2; die "$static.o has undefined symbols"; }
sed 's/^/T /' "$tmp/static.keep" > "$tmp/static.want"
nm -g --defined-only "$tmp/$static.o" | awk '{ print $2, $3 }' | sort > "$tmp/static.got"
diff -u "$tmp/static.want" "$tmp/static.got" >&2 || die "$static.o globals differ"
ar rcsD "$tmp/$static.a" "$tmp/$static.o"

printf '%s\n' --push-state --no-as-needed "-l:$root" --pop-state > "$tmp/root.rsp"

# Publish only after both forms pass; ln without -f never replaces a file.
for dest in "$root" "$static.a" rbt-posix-root.rsp "${built[@]}" "${links[@]}"; do
  [[ ! -e $dest && ! -L $dest ]] || die "refusing to replace $dest"
done
ln -T -- "$tmp/$root" "$root"
ln -T -- "$tmp/$static.a" "$static.a"
for file in "${built[@]}"; do
  ln -T -- "$tmp/$file" "$file"
  ln -sT -- "$file" "${links[$file]}"
done
ln -T -- "$tmp/root.rsp" rbt-posix-root.rsp
printf 'published %s\n' "$root" "$static.a" "${built[@]}"

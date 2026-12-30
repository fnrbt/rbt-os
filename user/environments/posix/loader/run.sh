#!/usr/bin/env bash
# Gate the opt-in POSIX runtime images through the production RBT loader policy.
# Usage: RBTC=/absolute/rbtc bash run.sh /absolute/OUT [--libc-only]
#        RBTC=/absolute/rbtc bash run.sh /absolute/OUT --apps /absolute/SHA256SUMS APP.so ENTRY [APP.so ENTRY ...]
# The default requires the full EGL/GLES set; --libc-only gates a reduced libc stage.
# --apps links the selected applications, one process each, without entering them.
# SHA256SUMS holds sha256sum lines named basename(OUT)/FILE. It pins this private
# fixture only; it grants no authority to anything else.
set -euo pipefail
umask 077
ulimit -c 0
export LC_ALL=C
unset LD_LIBRARY_PATH LD_PRELOAD LD_AUDIT

die() { printf 'posix-loader: %s\n' "$*" >&2; exit 1; }

usage='usage: RBTC=/absolute/rbtc bash run.sh /absolute/OUT [--libc-only | --apps /absolute/SHA256SUMS APP.so ENTRY [APP.so ENTRY ...]]'
[[ ${1-} == /* ]] || die "$usage"
case $#:${2-} in
  1:) profile=full ;;
  2:--libc-only) profile=libc ;;
  *)
    [[ ${2-} == --apps ]] && (( $# >= 5 && $# % 2 == 1 )) || die "$usage"
    profile=apps
    ;;
esac
[[ ${RBTC-} == /* && -f $RBTC && -x $RBTC ]] || die "RBTC must name an absolute executable; $usage"
export RBTC
[[ $(uname -sm) == 'Linux x86_64' ]] || die 'requires x86-64 Linux'
echo "posix-loader: profile $profile"
out=${1%/}
here=$(cd -- "${BASH_SOURCE[0]%/*}" && pwd -P)
libc=$here/../../../libc

# trusted PATH FORBIDDEN_MODE_BITS: ours, not a symlink, no forbidden bits.
trusted() {
  local uid mode
  [[ ! -L $1 ]] || die "symlink rejected: $1"
  read -r uid mode < <(stat -c '%u %a' -- "$1") || die "cannot stat: $1"
  [[ $uid == "$EUID" ]] || die "not owned by current user: $1"
  (( (8#$mode & $2) == 0 )) || die "unsafe mode $mode: $1"
}

[[ -d $out ]] || die "not a directory: $out"
trusted "$out" 8#077

root=librbt_posix.so.1
required=(exports.tsv "$root" libc.musl-x86_64.so.1)
[[ $profile == libc ]] || required+=(libEGL.so.1 libGLESv2.so.2)
declare -A digests=() entries=()
apps=()
if [[ $profile == apps ]]; then
  required+=(libvulkan.so.1)
  manifest=$3
  shift 3
  [[ $manifest == /* && -f $manifest && -r $manifest ]] || die "manifest must be an absolute readable file: $manifest"
  trusted "$manifest" 8#022
  [[ ${out##*/} =~ ^[A-Za-z0-9_][A-Za-z0-9._-]*$ ]] || die "unsafe directory name: $out"
  # Manifest names are only lookup keys; none is ever opened.
  while IFS= read -r line; do
    [[ $line =~ ^([0-9a-f]{64})\ \ ([^[:space:]]+)$ ]] || die "malformed manifest line: $line"
    path=${BASH_REMATCH[2]}
    [[ -z ${digests[$path]-} ]] || die "duplicate manifest entry: $path"
    digests[$path]=${BASH_REMATCH[1]}
  done <"$manifest"

  while (( $# )); do
    app=$1 entry=$2
    shift 2
    [[ $app =~ ^[A-Za-z0-9_][A-Za-z0-9._+-]*\.so$ ]] || die "unsafe application name: $app"
    [[ $entry =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] || die "$app: entry is not a C identifier: $entry"
    [[ -z ${entries[$app]-} ]] || die "duplicate application: $app"
    for name in "${required[@]}"; do
      [[ ${app%%.*} != "${name%%.*}" && ! $out/$app -ef $out/$name ]] || die "$app: aliases $name"
    done
    entries[$app]=$entry
    apps+=("$app")
  done
  required+=("${apps[@]}")
else
  required+=(matrix.so)
fi

image() {
  local digest
  [[ -f $out/$1 && -r $out/$1 ]] || die "missing or unreadable: $out/$1"
  trusted "$out/$1" 8#022
  [[ $profile == apps ]] || return 0
  digest=$(sha256sum <"$out/$1") || die "cannot hash: $out/$1"
  [[ $digest == "${digests[${out##*/}/$1]-}  -" ]] || die "digest mismatch or not in manifest: $out/$1"
}
for name in "${required[@]}"; do
  image "$name"
done
if [[ $profile == libc ]]; then
  awk -F '\t' '$1 != "libc.musl-x86_64.so.1" { bad = 1 } END { exit bad || !NR }' \
    "$out/exports.tsv" || die '--libc-only requires exports.tsv to declare libc entries only'
elif awk -F '\t' '$1 == "libvulkan.so.1" { found = 1 } END { exit !found }' "$out/exports.tsv"; then
  image libvulkan.so.1
elif [[ -e $out/libvulkan.so.1 || -L $out/libvulkan.so.1 ]]; then
  die 'libvulkan.so.1 is present but not declared in exports.tsv'
fi

private=$(mktemp -d /srv/rbt/dev/env-posix-loader.XXXXXXXX)
trap 'rm -rf -- "$private"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
export TMPDIR=$private

# preflight APP ENTRY: static, fail-closed link policy, before anything opens APP.
# Each undefined symbol's version index names its provider, which must be the one
# owner exports.tsv declares; DT_NEEDED must be exactly those owners and root.
# Writes APP.plan: `function NAME` rows (ENTRY first), then `SLOT KIND NAME` rows.
preflight() {
  local app=$1 entry=$2 dump=$private/$1 view
  for view in version-info dyn-syms relocs dynamic; do
    readelf --wide "--$view" "$out/$app" >"$dump.$view" || die "$app: readelf --$view failed"
  done
  awk -v app="$app" -v entry="$entry" -v root="$root" -v version=RBT_POSIX_1.0 '
    function reject(why) {
      print "posix-loader: " app ": " why >"/dev/stderr"
      bad = 1
      exit 1
    }
    view == "exports" {
      if (NF != 5) reject("invalid exports.tsv row: " $0)
      declared[$2]++
      if ($4 == version) owner[$2] = $1
      next
    }
    view == "versions" {
      if ($2 == "Version:" && $4 == "File:") file = $5
      else if ($2 == "Name:") {
        if (NF != 7 || $3 != version || $5 != "none" || file == "") reject("unexpected version need: " $0)
        provider["(" $7 ")"] = file
      }
      next
    }
    view == "symbols" {
      if ($1 !~ /^[0-9]+:$/ || $1 == "0:") next
      if ($7 == "UND") {
        split($8, part, "@")
        name = part[1]
        if (NF != 9 || $8 != name "@" version || !($9 in provider) ||
            declared[name] != 1 || owner[name] != provider[$9] || imported[name]++)
          reject("undeclared, ambiguous or mismatched import: " $0)
        expected[owner[name]] = 1
      } else if (NF == 8 && $4 == "FUNC" && $5 == "GLOBAL" && $6 == "DEFAULT" && $7 ~ /^[0-9]+$/) {
        sub(/@@.*/, "", $8)
        defined[$8]++
      }
      next
    }
    view == "relocs" {
      if (!NF || $1 == "Relocation" || $1 == "Offset") next
      split($5, part, "@")
      name = part[1]
      if (NF != 7 || $1 !~ /^[0-9a-f]+$/ || $3 !~ /^R_X86_64_(GLOB_DAT|JUMP_SLOT)$/ ||
          $5 != name "@" version || !(name in imported) || $6 != "+" || $7 != "0" || slots[$1]++)
        reject("unexpected relocation: " $0)
      bound[name] = 1
      rows = rows $1 "\t" substr($3, 10) "\t" name "\n"
      next
    }
    $2 ~ /^\((PREINIT|INIT|FINI|RELR|AUXILIARY|FILTER)/ { reject("forbidden dynamic tag: " $0) }
    $2 == "(SONAME)" && $NF != "[" app "]" { reject("SONAME differs from file name: " $0) }
    $2 == "(NEEDED)" {
      name = substr($NF, 2, length($NF) - 2)
      if (needed[name]++) reject("duplicate DT_NEEDED: " name)
    }
    END {
      if (bad) exit 1
      if (rows == "") reject("no import relocations")
      if (defined[entry] != 1) reject("entry is not one defined global default function: " entry)
      for (name in imported) if (!(name in bound)) reject("import without a slot: " name)
      expected[root] = 1
      for (name in needed) if (!(name in expected)) reject("unexpected DT_NEEDED: " name)
      for (name in expected) if (!(name in needed)) reject("missing DT_NEEDED: " name)
      print "function\t" entry
      if (defined["mat4_identity"] == 1 && defined["mat4_transpose"] == 1)
        print "function\tmat4_identity\nfunction\tmat4_transpose"
      printf "%s", rows
    }' \
    FS='\t' view=exports "$out/exports.tsv" \
    FS=' ' view=versions "$dump.version-info" \
    view=symbols "$dump.dyn-syms" view=relocs "$dump.relocs" view=dynamic "$dump.dynamic" \
    >"$dump.plan" || die "$app: preflight failed"
}
for app in "${apps[@]}"; do
  preflight "$app" "${entries[$app]}"
done

# The shared native launcher, linked beside the loader it calls.
bash "$here/build.sh" "$private" --host
[[ -f $private/activation.o ]] || die 'build.sh did not produce activation.o'
trusted "$private/activation.o" 8#022

cat >"$private/loader.map" <<'MAP'
{
  global:
    rbt_dl_init;
    rbt_dl_error;
    rbt_dl_open;
    rbt_dl_close;
    rbt_dl_sym;
    rbt_dl_iterate_phdr;
    rbt_musl_compute_so_slot_plan;
    rbt_posix_bind_root;
  local: *;
};
MAP

# activation.o's hidden reference (needed for direct PC32) would hide the public
# rbt_dl_sym that FSI imports; route it through a link-private alias instead.
objcopy --redefine-sym rbt_dl_sym=rbt_posix_private_lookup \
  "$private/activation.o" "$private/activation-local.o"

# Unmodified production sources; gc-sections drops unrelated PAL code and imports.
cc -O2 -std=c11 -fPIC -shared -ffunction-sections -fdata-sections \
  -nostdlib -ffreestanding -fno-stack-protector \
  -Wl,--gc-sections,-z,defs,-z,noexecstack "-Wl,--version-script=$private/loader.map" \
  -Wl,--defsym,rbt_posix_private_lookup=rbt_dl_sym \
  "$libc/rbt_dl.c" "$libc/rbt_musl_dl.c" "$private/activation-local.o" -o "$private/loader.so"

# check MODE EXPECTED_STATUS LABEL [MARKER]: each call is a fresh process.
# $input is the memcpy slot offset, or the application's preflight plan.
check() {
  local mode=$1 expected=$2 log=$private/$3.log marker=${4-} status=0
  dotnet fsi --exec "$here/Posix.fsx" "$private/loader.so" "$out" "$input" "$mode" "$profile" \
    >"$log" 2>&1 || status=$?
  if [[ $status != "$expected" ]] ||
     { [[ -n $marker ]] && ! grep -Fxq -- "$marker" "$log"; }; then
    cat -- "$log" >&2
    die "$3: status $status, expected $expected${marker:+ with line $marker}"
  fi
  printf -- '--- %s: status %s%s\n' "$3" "$status" "${marker:+ after $marker}"
  cat -- "$log"
}

if [[ $profile == apps ]]; then
  for app in "${apps[@]}"; do
    input=$private/$app.plan
    check "$app" 0 "$app"
  done
  echo "PASS: POSIX application imports, profile apps (${#apps[@]} isolated native launches, 0 guest claims)"
  exit 0
fi

input=$(readelf -rW "$out/matrix.so" | awk '
  $3 == "R_X86_64_JUMP_SLOT" && $5 == "memcpy@RBT_POSIX_1.0" { n++; value = $1 }
  END { if (n != 1) exit 1; print value }') ||
  die 'expected exactly one memcpy@RBT_POSIX_1.0 JUMP_SLOT in matrix.so'
[[ $input =~ ^[0-9a-fA-F]+$ ]] || die "invalid relocation offset: $input"

check normal 0 normal
check unbound 132 unbound-SIGILL ACTIVATING-UNBOUND
check native 0 native
check denied 0 denied

echo "PASS: POSIX runtime images, profile $profile (normal, unbound SIGILL, native launcher, unsafe TLS denied)"

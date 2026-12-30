#!/usr/bin/env bash
# Gate the opt-in POSIX runtime images through the production RBT loader policy.
# Usage: RBTC=/absolute/rbtc bash run.sh /absolute/OUT [--libc-only]
# The default requires the full EGL/GLES set; --libc-only gates a reduced libc stage.
set -euo pipefail
umask 077
ulimit -c 0
export LC_ALL=C
unset LD_LIBRARY_PATH LD_PRELOAD LD_AUDIT

die() { printf 'posix-loader: %s\n' "$*" >&2; exit 1; }

usage='usage: RBTC=/absolute/rbtc bash run.sh /absolute/OUT [--libc-only]'
[[ ${1-} == /* ]] || die "$usage"
case $#:${2-} in
  1:) profile=full ;;
  2:--libc-only) profile=libc ;;
  *) die "$usage" ;;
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
image() {
  [[ -f $out/$1 && -r $out/$1 ]] || die "missing or unreadable: $out/$1"
  trusted "$out/$1" 8#022
}
required=(exports.tsv librbt_posix.so.1 libc.musl-x86_64.so.1 matrix.so)
[[ $profile == libc ]] || required+=(libEGL.so.1 libGLESv2.so.2)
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

offset=$(readelf -rW "$out/matrix.so" | awk '
  $3 == "R_X86_64_JUMP_SLOT" && $5 == "memcpy@RBT_POSIX_1.0" { n++; value = $1 }
  END { if (n != 1) exit 1; print value }') ||
  die 'expected exactly one memcpy@RBT_POSIX_1.0 JUMP_SLOT in matrix.so'
[[ $offset =~ ^[0-9a-fA-F]+$ ]] || die "invalid relocation offset: $offset"

# check MODE EXPECTED_STATUS LABEL [MARKER]: each call is a fresh process.
check() {
  local mode=$1 expected=$2 log=$private/$3.log marker=${4-} status=0
  dotnet fsi --exec "$here/Posix.fsx" "$private/loader.so" "$out" "$offset" "$mode" "$profile" \
    >"$log" 2>&1 || status=$?
  if [[ $status != "$expected" ]] ||
     { [[ -n $marker ]] && ! grep -Fxq -- "$marker" "$log"; }; then
    cat -- "$log" >&2
    die "$3: status $status, expected $expected${marker:+ with line $marker}"
  fi
  printf -- '--- %s: status %s%s\n' "$3" "$status" "${marker:+ after $marker}"
  cat -- "$log"
}

check normal 0 normal
check unbound 132 unbound-SIGILL ACTIVATING-UNBOUND
check native 0 native
check denied 0 denied

echo "PASS: POSIX runtime images, profile $profile (normal, unbound SIGILL, native launcher, unsafe TLS denied)"

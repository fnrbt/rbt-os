#!/bin/bash
# Usage: bash stage.sh /absolute/scratch-dir
# Compile sibling probe.c and stage it with its library closure as
# <scratch>/root plus <scratch>/root.sha256 (Ubuntu x86_64, trusted local libs).
set -euo pipefail

export PATH=/usr/bin:/bin LC_ALL=C
unset CDPATH CPATH C_INCLUDE_PATH LIBRARY_PATH LD_LIBRARY_PATH LD_RUN_PATH \
  LD_PRELOAD GCC_EXEC_PREFIX COMPILER_PATH DEPENDENCIES_OUTPUT \
  SUNPRO_DEPENDENCIES PKG_CONFIG_PATH PKG_CONFIG_LIBDIR PKG_CONFIG_SYSROOT_DIR
umask 022

libdir=/usr/lib/x86_64-linux-gnu
loader=ld-linux-x86-64.so.2

die() { printf 'stage.sh: %s\n' "$*" >&2; exit 1; }

[[ $# -eq 1 && $1 == /* ]] || die 'usage: stage.sh /absolute/scratch-dir'
out=${1%/}
[[ -d $out && ! -L $out ]] || die "not a real directory: $1"
[[ $(stat -c '%u %a' -- "$out") == "$EUID 700" ]] ||
  die "must be owned by uid $EUID with mode 0700: $out"
for p in "$out/root" "$out/root.sha256"; do
  [[ ! -e $p && ! -L $p ]] || die "already exists: $p"
done

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
[[ -f $here/probe.c && ! -L $here/probe.c ]] || die "missing regular file: $here/probe.c"
[[ $(gcc -dumpmachine) == x86_64-linux-gnu ]] || die 'gcc does not target x86_64-linux-gnu'

work=
trap '[[ -z $work ]] || rm -rf -- "$work"' EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
work=$(mktemp -d -- "$out/.stage.XXXXXXXX")
export TMPDIR=$work
root=$work/root
install -d -m 0755 "$root" "$root/lib" "$root/lib/x86_64-linux-gnu" "$root/lib64" \
  "$root/usr" "$root/usr/lib" "$root$libdir" "$root$libdir/dri" "$root$libdir/gbm"

# Compile. -U first: Ubuntu's gcc predefines _FORTIFY_SOURCE.
cflags=$(pkg-config --cflags libdrm gbm egl)
libs=$(pkg-config --libs libdrm gbm egl)
read -ra cflags_a <<<"$cflags"
read -ra libs_a <<<"$libs"
gcc -std=c11 -O2 -Wall -Wextra -Werror -fPIE -pie \
  -U_FORTIFY_SOURCE -D_FORTIFY_SOURCE=3 -fstack-protector-strong \
  -fstack-clash-protection -fcf-protection=full "-ffile-prefix-map=$here=." \
  "${cflags_a[@]}" -o "$root/probe" "$here/probe.c" \
  -Wl,-z,relro,-z,now,-z,noexecstack "${libs_a[@]}" -l:libGLESv2.so.2
chmod 0755 "$root/probe"
headers=$(readelf -lW "$root/probe")
[[ $headers == *"interpreter: /lib64/$loader]"* ]] || die 'unexpected ELF interpreter'

# copy_lib SRC DST MODE: dereference, requiring the target to stay in $libdir.
copy_lib() {
  local real
  real=$(realpath -e -- "$1") || die "missing library: $1"
  [[ $real == "$libdir"/* && -f $real ]] || die "library resolves outside $libdir: $1"
  install -m "$3" -T -- "$real" "$2"
}

declare -A seen=()
queue=()

# need NAME: queue a library once; the loader is staged separately.
need() {
  [[ $1 =~ ^[A-Za-z0-9_][A-Za-z0-9._+~-]*$ ]] || die "unsafe library name: $1"
  [[ $1 != "$loader" && -z ${seen[$1]:-} ]] || return 0
  seen[$1]=1
  queue+=("$1")
}

# scan ELF: queue its DT_NEEDED entries.
scan() {
  local names name
  names=$(readelf -dW "$1" |
    sed -n 's/^.*(NEEDED)[[:space:]]*Shared library: \[\(.*\)\]$/\1/p') ||
    die "readelf failed: $1"
  [[ -n $names ]] || return 0
  while IFS= read -r name; do need "$name"; done <<<"$names"
}

copy_lib "/lib64/$loader" "$root/lib64/$loader" 0755
for m in dri/virtio_gpu_dri.so gbm/dri_gbm.so; do
  copy_lib "$libdir/$m" "$root$libdir/$m" 0644
  scan "$root$libdir/$m"
done
scan "$root/probe"
need libEGL_mesa.so.0
for ((i = 0; i < ${#queue[@]}; i++)); do
  dst=$root/lib/x86_64-linux-gnu/${queue[i]}
  copy_lib "$libdir/${queue[i]}" "$dst" 0644
  scan "$dst"
done
install -m 0644 -T /usr/share/glvnd/egl_vendor.d/50_mesa.json "$root/lib/mesa.json"

odd=$(find "$root" ! -type f ! -type d)
[[ -z $odd ]] || die "unexpected non-regular entry: $odd"
find "$root" -exec touch -d @0 {} +
(cd -- "$root" && find . -type f -printf '%P\0' | sort -z | xargs -0 sha256sum --) \
  >"$work/root.sha256"

# Publish by same-filesystem rename, never replacing; undo if only half succeeds.
trap '' HUP INT TERM
mv -nT -- "$root" "$out/root" || die "cannot publish $out/root"
[[ ! -e $root ]] || die "already exists: $out/root"
if ! mv -nT -- "$work/root.sha256" "$out/root.sha256" || [[ -e $work/root.sha256 ]]; then
  mv -T -- "$out/root" "$root"
  die "cannot publish $out/root.sha256"
fi
printf 'staged %s (%d libraries)\n' "$out/root" "${#queue[@]}"

#!/usr/bin/env bash
# Build igt-gpu-tools (IGT) without root and produce an overlay tree that can
# be dropped into a minimal busybox initrd root.
#
# usage: build.sh WORK OUT
#   WORK  scratch dir: downloads, private sysroot, venv, source, build tree.
#         TMPDIR is forced to WORK/tmp (nothing touches /tmp).
#   OUT   guest-root overlay (recreated on every run from the staged install).
#
# Host requirements (Ubuntu 26.04 "resolute", x86_64): gcc, ninja, flex,
# bison, git, python3 (with venv), apt-get, dpkg-deb, pkg-config, plus the
# host -dev packages glib-2.0, pixman-1, zlib, json-c (already present).
# Everything else comes from pinned .debs downloaded with `apt-get download`
# (no root) and extracted into WORK/sysroot.
#
# Idempotent: every step is skipped when its stamp/output already exists.
# Result is dynamically linked: Ubuntu ships no static libudev, so a static
# IGT is not feasible; instead OUT carries the full shared-lib closure plus
# the dynamic loader, all taken from the pinned debs (not from the host).
set -euo pipefail

[ $# -eq 2 ] || { echo "usage: $0 WORK OUT" >&2; exit 2; }
mkdir -p "$1" "$2"
WORK=$(cd "$1" && pwd)
OUT=$(cd "$2" && pwd)

IGT_TAG=v2.6
IGT_COMMIT=916c79cfb7675ca01607dcd821f8c49d4f633a6f
IGT_URL=https://gitlab.freedesktop.org/drm/igt-gpu-tools.git
MESON_VERSION=1.10.1

# Build-time -dev packages (headers, .pc, .so symlinks).
DEV_DEBS=(
  libdrm-dev=2.4.134-3~ubuntu0.26.04.1
  libpciaccess-dev=0.18.1-1ubuntu4.1
  libkmod-dev=34.2-2ubuntu2
  libdw-dev=0.194-4
  libcairo2-dev=1.18.4-3
  libpci-dev=1:3.14.0-1build2
  libudev-dev=259.9-0ubuntu0.1
  libunwind-dev=1.8.3-0ubuntu1
  libpng-dev=1.6.57-1ubuntu0.1
  libfreetype-dev=2.14.2+dfsg-1ubuntu0.2
  libfontconfig-dev=2.17.1-3ubuntu1
  libxrender-dev=1:0.9.12-1ubuntu0.26.04.1
  libxcb-render0-dev=1.17.0-2ubuntu1
  libxcb-shm0-dev=1.17.0-2ubuntu1
  libbz2-dev=1.0.8-6ubuntu0.1
  libexpat1-dev=2.7.4-1ubuntu0.5
  libjansson-dev=2.14-2build4
)
# Runtime packages: the complete shared-library closure shipped to the guest
# (glibc included, so OUT never contains a host-only library).
RT_DEBS=(
  libc6=2.43-2ubuntu2.8
  libgcc-s1=16-20260322-1ubuntu1.1
  libatomic1=16-20260322-1ubuntu1.1
  libdrm2=2.4.134-3~ubuntu0.26.04.1
  libdrm-common=2.4.134-3~ubuntu0.26.04.1
  libdrm-intel1=2.4.134-3~ubuntu0.26.04.1
  libdrm-amdgpu1=2.4.134-3~ubuntu0.26.04.1
  libdrm-nouveau2=2.4.134-3~ubuntu0.26.04.1
  libdrm-radeon1=2.4.134-3~ubuntu0.26.04.1
  libpciaccess0=0.18.1-1ubuntu4.1
  libkmod2=34.2-2ubuntu2
  libdw1t64=0.194-4
  libelf1t64=0.194-4
  libcairo2=1.18.4-3
  libpci3=1:3.14.0-1build2
  libudev1=259.9-0ubuntu0.1
  libunwind8=1.8.3-0ubuntu1
  libpng16-16t64=1.6.57-1ubuntu0.1
  libfreetype6=2.14.2+dfsg-1ubuntu0.2
  libfontconfig1=2.17.1-3ubuntu1
  libxrender1=1:0.9.12-1ubuntu0.26.04.1
  libxcb-render0=1.17.0-2ubuntu1
  libxcb-shm0=1.17.0-2ubuntu1
  libxcb1=1.17.0-2ubuntu1
  libx11-6=2:1.8.13-1ubuntu0.1
  libxext6=2:1.3.4-1build3
  libxau6=1:1.0.11-1build2
  libxdmcp6=1:1.1.5-2
  libpixman-1-0=0.46.4-1
  libglib2.0-0t64=2.88.0-1ubuntu0.1
  zlib1g=1:1.3.dfsg+really1.3.1-1ubuntu3.2
  libzstd1=1.5.7+dfsg-3ubuntu0.1
  liblzma5=5.8.3-1ubuntu0.1
  libbz2-1.0=1.0.8-6ubuntu0.1
  libexpat1=2.7.4-1ubuntu0.5
  libbrotli1=1.2.0-3ubuntu0.1
  libpcre2-8-0=10.46-1ubuntu0.1
  libffi8=3.5.2-4
  libbsd0=0.12.2-2build2
  libmd0=1.1.0-2build4
  libcap2=1:2.75-10ubuntu2
  libjson-c5=0.18+ds-3
  libjansson4=2.14-2build4
  libssl3t64=3.5.5-1ubuntu3.8
)

export TMPDIR=$WORK/tmp
export XDG_CACHE_HOME=$WORK/cache PIP_CACHE_DIR=$WORK/cache/pip
unset DISPLAY
mkdir -p "$TMPDIR" "$WORK/debs" "$WORK/src" "$XDG_CACHE_HOME"
SYS=$WORK/sysroot
SRC=$WORK/src/igt-$IGT_TAG
BLD=$WORK/build
STAGE=$WORK/stage
VENV=$WORK/venv
ML=lib/x86_64-linux-gnu
log() { printf '\n=== %s\n' "$*"; }

# 1. meson in a private venv --------------------------------------------------
if [ ! -x "$VENV/bin/meson" ] || [ "$("$VENV/bin/meson" --version)" != "$MESON_VERSION" ]; then
  log "venv + meson $MESON_VERSION"
  python3 -m venv "$VENV"
  "$VENV/bin/pip" install -q "meson==$MESON_VERSION"
fi
export PATH=$VENV/bin:$PATH

# 2. pinned debs, each downloaded into its own fresh directory, extracted ----
mkdir -p "$SYS"
for spec in "${DEV_DEBS[@]}" "${RT_DEBS[@]}"; do
  pkg=${spec%%=*}
  ddir=$WORK/debs/$pkg
  stamp=$SYS/.stamp.$pkg.$(printf %s "${spec#*=}" | tr ':~+' '___')
  [ -e "$stamp" ] && continue
  log "deb $spec"
  rm -rf "$ddir"; mkdir -p "$ddir"
  (cd "$ddir" && apt-get download -q "$spec")
  dpkg-deb -x "$ddir"/*.deb "$SYS"
  touch "$stamp"
done

# Point .pc files at the sysroot (only those that still say /usr).
for pc in "$SYS"/usr/lib/x86_64-linux-gnu/pkgconfig/*.pc "$SYS"/usr/share/pkgconfig/*.pc; do
  [ -e "$pc" ] || continue
  sed -i -E "s#^(prefix|exec_prefix|libdir|includedir|sharedlibdir|pc_sysrootdir)=/usr#\1=$SYS/usr#" "$pc"
done
# Absolute symlinks inside the sysroot (e.g. libfoo.so -> /lib/...) would
# escape to the host; rewrite them to point inside the sysroot.
find "$SYS" -type l -lname '/*' | while read -r l; do
  t=$(readlink "$l"); case $t in "$SYS"/*) continue ;; esac; ln -sfn "$SYS$t" "$l"
done

# 3. source ------------------------------------------------------------------
if [ ! -d "$SRC/.git" ]; then
  log "clone IGT $IGT_TAG"
  git clone -q -c advice.detachedHead=false --depth 1 --branch "$IGT_TAG" "$IGT_URL" "$SRC"
fi
got=$(git -C "$SRC" rev-parse HEAD)
[ "$got" = "$IGT_COMMIT" ] || { echo "IGT commit mismatch: $got" >&2; exit 1; }

# 4. configure ---------------------------------------------------------------
export PKG_CONFIG_PATH=$SYS/usr/lib/x86_64-linux-gnu/pkgconfig:$SYS/usr/share/pkgconfig
SYSLIBS=$SYS/usr/lib/x86_64-linux-gnu
# Some IGT helper libs include libdrm/pciaccess headers without declaring the
# dependency, so put the sysroot include dirs on the global CFLAGS too.
export CFLAGS="-O2 -g1 -I$SYS/usr/include -I$SYS/usr/include/libdrm"
export LDFLAGS="-L$SYSLIBS -Wl,-rpath-link=$SYSLIBS"
if [ ! -f "$BLD/build.ninja" ]; then
  rm -rf "$BLD"
  log "meson setup"
  meson setup "$BLD" "$SRC" \
    --prefix=/usr --libdir=lib/x86_64-linux-gnu --libexecdir=libexec \
    --buildtype=plain \
    -Dtests=enabled -Dxe_driver=enabled -Drunner=enabled \
    -Dlibdrm_drivers=intel,amdgpu,nouveau -Dlibunwind=enabled \
    -Ddocs=disabled -Dman=disabled -Dsphinx=disabled -Dtestplan=disabled \
    -Doverlay=disabled -Dchamelium=disabled -Dvalgrind=disabled \
    -Doping=disabled -Dvmtb=disabled -Duse_rpath=false
fi

# 5. build + staged install ---------------------------------------------------
log "ninja"
ninja -C "$BLD"
log "install to stage"
rm -rf "$STAGE"
DESTDIR=$STAGE meson install -C "$BLD" --no-rebuild --quiet

# 6. assemble OUT --------------------------------------------------------------
log "assemble $OUT"
rm -rf "$OUT"; mkdir -p "$OUT/$ML" "$OUT/lib64" "$OUT/usr/libexec" "$OUT/usr/share" "$OUT/usr/bin"
cp -a "$STAGE/usr/libexec/igt-gpu-tools" "$OUT/usr/libexec/"
cp -a "$STAGE/usr/share/igt-gpu-tools" "$OUT/usr/share/"
cp -a "$STAGE/usr/bin/." "$OUT/usr/bin/"
cp -a "$STAGE/usr/$ML"/*.so.* "$OUT/$ML/"
[ -d "$SYS/usr/share/libdrm" ] && cp -a "$SYS/usr/share/libdrm" "$OUT/usr/share/"

elves() { find "$OUT" -type f -exec sh -c 'for f; do head -c4 "$f" | grep -q ELF && echo "$f"; done; true' _ {} + ; }

# Debug info stays in the build tree; ship stripped copies.
elves | xargs strip --strip-debug

cp -L "$SYSLIBS/ld-linux-x86-64.so.2" "$OUT/lib64/ld-linux-x86-64.so.2"
# Closure: follow DT_NEEDED to a fixed point, resolving only from the sysroot.
# libgcc_s is dlopen()ed by glibc (pthread_cancel/backtrace): ship it too.
cp -L "$SYSLIBS/libgcc_s.so.1" "$OUT/$ML/"
while :; do
  added=0
  for n in $(elves | xargs readelf -d 2>/dev/null | sed -nE 's/.*\(NEEDED\).*\[(.*)\]/\1/p' | sort -u); do
    [ -e "$OUT/$ML/$n" ] && continue
    [ "$n" = ld-linux-x86-64.so.2 ] && continue
    if [ -e "$SYSLIBS/$n" ]; then cp -L "$SYSLIBS/$n" "$OUT/$ML/$n"; added=1
    else echo "MISSING: $n is not in the sysroot (add its runtime deb to RT_DEBS)" >&2; exit 1; fi
  done
  [ $added = 1 ] || break
done
ln -sfn ../../lib64/ld-linux-x86-64.so.2 "$OUT/$ML/ld-linux-x86-64.so.2"

# 7. verify: every ELF must resolve entirely inside OUT --------------------------
log "verify closure"
bad=0
while read -r f; do
  out=$("$OUT/lib64/ld-linux-x86-64.so.2" --list --library-path "$OUT/$ML" "$f" 2>&1 || true)
  if echo "$out" | grep -E 'not found|cannot open|=> /' | grep -v "=> $OUT/"; then
    echo "  ^ in $f" >&2; bad=1
  fi
done < <(elves | grep -v "/lib64/ld-linux")
[ $bad = 0 ] || { echo "closure verification FAILED" >&2; exit 1; }
"$OUT/lib64/ld-linux-x86-64.so.2" --library-path "$OUT/$ML" \
  "$OUT/usr/libexec/igt-gpu-tools/kms_addfb_basic" --list-subtests > /dev/null
echo "closure OK"

# 8. manifest ----------------------------------------------------------------
TESTS=$(cd "$OUT/usr/libexec/igt-gpu-tools" && find . -type f -perm -u+x | sed 's#^\./##' | sort)
{
  echo "igt-gpu-tools $IGT_TAG ($IGT_COMMIT)"
  echo "built by build.sh on $(date -u +%Y-%m-%dT%H:%MZ), Ubuntu 26.04 debs (pinned in build.sh)"
  echo "linkage: dynamic (full closure in /lib/x86_64-linux-gnu, loader /lib64/ld-linux-x86-64.so.2)"
  echo
  echo "runtime environment:"
  echo "  no env vars required: binaries use the standard loader path and libs are"
  echo "  in /lib/x86_64-linux-gnu (make sure /lib is not a symlink that hides them)."
  echo "  data dir compiled in: /usr/share/igt-gpu-tools (override: IGT_DATA_PATH=<dir>)"
  echo "  optional: IGT_DEVICE=drm:/dev/dri/card0, IGT_FORCE_DRIVER=<drv>, IGT_LOG_LEVEL=debug"
  echo "  needs mounted: /proc, /sys, /dev (devtmpfs), debugfs at /sys/kernel/debug for CRC tests"
  echo
  echo "tests ($(echo "$TESTS" | wc -l)), in /usr/libexec/igt-gpu-tools:"
  echo "$TESTS" | sed 's/^/  /'
} > "$OUT/usr/libexec/igt-gpu-tools/MANIFEST.txt"
cp "$OUT/usr/libexec/igt-gpu-tools/MANIFEST.txt" "$OUT/MANIFEST.txt"   # top-level copy (b igt component checks it)

log "done: $(du -sh "$OUT" | cut -f1) in $OUT"

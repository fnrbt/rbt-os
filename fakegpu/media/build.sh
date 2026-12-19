#!/usr/bin/env bash
# Build the guest media userspace for the fakegpu VAAPI encode tests (track G7)
# without root: Intel's iHD VAAPI driver (intel-media-driver) + libva from
# pinned Ubuntu debs, and a minimal ffmpeg built from a pinned release tarball
# (VAAPI h264 encoder, native h264 decoder, lavfi testsrc2, trace_headers bsf).
#
# usage: build.sh WORK OUT
#   WORK  scratch dir: downloads, sysroot, ffmpeg source + build. TMPDIR=WORK/tmp.
#   OUT   guest-root overlay (recreated on every run): usr/bin/ffmpeg,
#         usr/bin/ffprobe, usr/lib/x86_64-linux-gnu/dri/iHD_drv_video.so, the
#         shared-library closure and the loader, all from the pinned debs.
# The same OUT/usr/bin/ffmpeg also runs on the host (through OUT's loader and
# libraries) for the decode / PSNR / header checks, so the host verdict does
# not depend on the host's ffmpeg version.
# Idempotent: each step is skipped when its stamp/output exists.
set -euo pipefail

[ $# -eq 2 ] || { echo "usage: $0 WORK OUT" >&2; exit 2; }
mkdir -p "$1" "$2"
WORK=$(cd "$1" && pwd)
OUT=$(cd "$2" && pwd)

FFMPEG_VERSION=8.0.1
FFMPEG_SHA256=05ee0b03119b45c0bdb4df654b96802e909e0a752f72e4fe3794f487229e5a41
FFMPEG_URL=https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz

# Build-time: headers, .pc and .so links only.
DEV_DEBS=(
  libva-dev=2.23.0-1ubuntu1.1
  libdrm-dev=2.4.134-3~ubuntu0.26.04.1
)
# Runtime closure shipped to the guest (glibc included).
RT_DEBS=(
  libc6=2.43-2ubuntu2.8
  libgcc-s1=16-20260322-1ubuntu1.1
  libstdc++6=16-20260322-1ubuntu1.1
  libdrm2=2.4.134-3~ubuntu0.26.04.1
  libdrm-common=2.4.134-3~ubuntu0.26.04.1
  libva2=2.23.0-1ubuntu1.1
  libva-drm2=2.23.0-1ubuntu1.1
  libigdgmm12=22.9.0+ds1-1
  intel-media-va-driver=26.1.2+dfsg1-1
)

export TMPDIR=$WORK/tmp
unset DISPLAY
mkdir -p "$TMPDIR" "$WORK/debs" "$WORK/src"
SYS=$WORK/sysroot
ML=lib/x86_64-linux-gnu
log() { printf '\n=== %s\n' "$*"; }

# 1. pinned debs, each downloaded into its own fresh directory, extracted ----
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
for pc in "$SYS"/usr/lib/x86_64-linux-gnu/pkgconfig/*.pc; do
  [ -e "$pc" ] || continue
  sed -i -E "s#^(prefix|exec_prefix|libdir|includedir)=/usr#\1=$SYS/usr#" "$pc"
done
find "$SYS" -type l -lname '/*' | while read -r l; do
  t=$(readlink "$l"); case $t in "$SYS"/*) continue ;; esac; ln -sfn "$SYS$t" "$l"
done

# 2. ffmpeg source (pinned tarball) -------------------------------------------
SRC=$WORK/src/ffmpeg-$FFMPEG_VERSION
if [ ! -d "$SRC" ]; then
  log "ffmpeg $FFMPEG_VERSION"
  mkdir -p "$WORK/dl/ffmpeg"
  tb=$WORK/dl/ffmpeg/ffmpeg-$FFMPEG_VERSION.tar.xz
  [ -s "$tb" ] || curl -fsSL -o "$tb" "$FFMPEG_URL"
  echo "$FFMPEG_SHA256  $tb" | sha256sum -c - >/dev/null || { echo "ffmpeg tarball sha256 mismatch" >&2; exit 1; }
  tar -C "$WORK/src" -xf "$tb"
fi

# 3. configure + build (minimal: VAAPI encode, native decode, checks) ---------
BLD=$WORK/build-ffmpeg
export PKG_CONFIG_PATH=$SYS/usr/lib/x86_64-linux-gnu/pkgconfig
export PKG_CONFIG_LIBDIR=$PKG_CONFIG_PATH
if [ ! -f "$BLD/ffbuild/config.mak" ]; then
  rm -rf "$BLD"; mkdir -p "$BLD"
  log "ffmpeg configure"
  (cd "$BLD" && "$SRC/configure" --prefix=/usr --disable-doc --disable-debug \
    --disable-autodetect --disable-x86asm --disable-everything --disable-network --disable-shared --enable-static \
    --disable-ffplay --enable-ffmpeg --enable-ffprobe \
    --enable-vaapi --enable-libdrm \
    --extra-cflags="-I$SYS/usr/include -I$SYS/usr/include/libdrm" \
    --extra-ldflags="-L$SYS/usr/$ML -Wl,-rpath-link=$SYS/usr/$ML" \
    --enable-encoder=h264_vaapi,rawvideo,wrapped_avframe \
    --enable-decoder=h264,rawvideo,wrapped_avframe \
    --enable-hwaccel=h264_vaapi \
    --enable-parser=h264 \
    --enable-demuxer=h264,rawvideo,lavfi \
    --enable-muxer=h264,rawvideo,null,framemd5 \
    --enable-protocol=file,pipe \
    --enable-indev=lavfi \
    --enable-filter=testsrc2,testsrc,format,hwupload,hwdownload,scale,scale_vaapi,null,psnr,ssim,showinfo,split,trim,setpts,buffer,buffersink,color,drawbox,overlay,nullsrc \
    --enable-bsf=h264_metadata,trace_headers,h264_mp4toannexb,null \
    --enable-swscale --enable-avfilter) >"$WORK/configure.log" 2>&1 || { tail -30 "$WORK/configure.log"; exit 1; }
fi
log "ffmpeg make"
make -C "$BLD" -j"$(nproc)" >"$WORK/make.log" 2>&1 || { tail -40 "$WORK/make.log"; exit 1; }

# vaprobe (vainfo without X11/Wayland)
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
gcc -O2 -Wall -I"$SYS/usr/include" -o "$WORK/vaprobe" "$HERE/vaprobe.c" \
  -L"$SYS/usr/$ML" -Wl,-rpath-link="$SYS/usr/$ML" -lva -lva-drm

# 4. assemble OUT ---------------------------------------------------------------
log "assemble $OUT"
rm -rf "$OUT"; mkdir -p "$OUT/$ML/dri" "$OUT/lib64" "$OUT/usr/bin"
cp "$BLD/ffmpeg" "$BLD/ffprobe" "$WORK/vaprobe" "$OUT/usr/bin/"
strip --strip-debug "$OUT/usr/bin/ffmpeg" "$OUT/usr/bin/ffprobe"
cp -L "$SYS/usr/$ML/dri/iHD_drv_video.so" "$OUT/$ML/dri/"
cp -L "$SYS/usr/$ML/ld-linux-x86-64.so.2" "$OUT/lib64/ld-linux-x86-64.so.2"
cp -L "$SYS/usr/$ML/libgcc_s.so.1" "$OUT/$ML/"
# DT_NEEDED closure from the sysroot only.
while :; do
  added=0
  for f in "$OUT/usr/bin/"* "$OUT/$ML"/*.so* "$OUT/$ML/dri"/*.so; do
    for n in $(readelf -d "$f" 2>/dev/null | sed -n 's/.*(NEEDED).*\[\(.*\)\]/\1/p'); do
      [ -e "$OUT/$ML/$n" ] && continue
      [ "$n" = ld-linux-x86-64.so.2 ] && continue
      src=""
      for d in "$SYS/usr/$ML" "$SYS/$ML"; do [ -e "$d/$n" ] && { src=$d/$n; break; }; done
      [ -n "$src" ] || { echo "missing $n (needed by $f)" >&2; exit 1; }
      cp -L "$src" "$OUT/$ML/$n"; added=1
    done
  done
  [ $added = 0 ] && break
done
# The VAAPI encode test runs ffmpeg with LIBVA_DRIVERS_PATH; record what we ship.
{
  echo "ffmpeg $FFMPEG_VERSION sha256=$FFMPEG_SHA256"
  printf '%s\n' "${RT_DEBS[@]}" "${DEV_DEBS[@]}"
  (cd "$OUT" && find . -type f | LC_ALL=C sort | xargs sha256sum)
} >"$OUT/MEDIA_PINS.txt"
echo "OK $OUT"

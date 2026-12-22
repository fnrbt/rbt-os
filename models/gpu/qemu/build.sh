#!/usr/bin/env bash
# Build QEMU (pinned release, see qemu-version.sh) with the fsc-intel-gpu
# device, from scratch:  fetch -> verify -> extract to src/ -> copy the ABI
# header -> apply patches/ -> configure (x86_64-softmmu) -> build -> install
# to prefix/.  Also builds the stub models to prefix/lib/models/gpu/.
#
# prefix/ is a symlink to prefixes/<stamp>/ and is switched atomically
# (rename of a symlink) only after the new tree is completely installed, so
# runs of other agents that use prefix/bin/qemu-system-x86_64 never see a
# half-installed or missing binary.  The newest 3 trees are kept.
#
# Env:
#   JOBS=N          parallel build jobs (default: nproc)
#   KEEP_SRC=1      reuse an existing src/ + build/ (incremental rebuild; the
#                   device file is re-copied from the patch, nothing re-fetched)
#   FAKEGPU_ABI_H   ABI header to use (default models/gpu/Native/fakegpu_model.h,
#                   falling back to models/gpu/qemu/abi/fakegpu_model.h)
set -euo pipefail

Q="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$Q/../../.." && pwd)"
source "$Q/qemu-version.sh"

export TMPDIR="${TMPDIR_TRACKQ:-/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackQ}"
mkdir -p "$TMPDIR"
JOBS="${JOBS:-$(nproc)}"
[[ "$JOBS" =~ ^[0-9]+$ ]] || { echo "[build.sh] JOBS=$JOBS is not a number" >&2; exit 2; }
SRC="$Q/src"
BUILD="$Q/build"
PREFIX="$Q/prefix"          # symlink -> prefixes/<stamp> (configure --prefix)
PREFIXES="$Q/prefixes"
STAMP="$(date +%Y%m%d-%H%M%S)-$$"
DL="$Q/dl"

log() { echo "[build.sh] $*"; }
t0=$(date +%s)

# ---- ABI header
ABI_H="${FAKEGPU_ABI_H:-}"
if [[ -z "$ABI_H" ]]; then
    if [[ -r "$ROOT/models/gpu/Native/fakegpu_model.h" ]]; then
        ABI_H="$ROOT/models/gpu/Native/fakegpu_model.h"
    else
        ABI_H="$Q/abi/fakegpu_model.h"
        log "models/gpu/Native/fakegpu_model.h not found; using fallback copy $ABI_H"
    fi
fi
if ! cmp -s "$ABI_H" "$Q/abi/fakegpu_model.h"; then
    log "WARNING: $ABI_H differs from the agreed ABI copy in $Q/abi/fakegpu_model.h:"
    diff -u "$Q/abi/fakegpu_model.h" "$ABI_H" || true
fi

# ---- fetch + verify
mkdir -p "$DL"
if [[ ! -r "$DL/$QEMU_TARBALL" ]] || ! echo "$QEMU_SHA256  $DL/$QEMU_TARBALL" | sha256sum -c --quiet - 2>/dev/null; then
    log "fetching $QEMU_URL"
    rm -f "$DL/$QEMU_TARBALL.part"
    curl -fL --retry 3 -o "$DL/$QEMU_TARBALL.part" "$QEMU_URL"
    curl -fsSL -o "$DL/$QEMU_TARBALL.sig" "$QEMU_URL.sig" || true
    mv "$DL/$QEMU_TARBALL.part" "$DL/$QEMU_TARBALL"
fi
echo "$QEMU_SHA256  $DL/$QEMU_TARBALL" | sha256sum -c --quiet - || { log "sha256 mismatch for $QEMU_TARBALL"; exit 1; }
if [[ -r "$DL/$QEMU_TARBALL.sig" ]] && command -v gpg >/dev/null; then
    if gpg --list-keys "$QEMU_SIGNING_KEY" >/dev/null 2>&1; then
        gpg --verify "$DL/$QEMU_TARBALL.sig" "$DL/$QEMU_TARBALL" 2>&1 | grep -q "Good signature" \
            && log "gpg signature OK" || { log "gpg signature check FAILED"; exit 1; }
    else
        log "gpg key $QEMU_SIGNING_KEY not in keyring; relying on pinned sha256"
    fi
fi

# ---- extract + patch
if [[ "${KEEP_SRC:-0}" != "1" || ! -d "$SRC" ]]; then
    log "extracting qemu-$QEMU_VERSION to $SRC (from scratch)"
    rm -rf "$SRC" "$BUILD"      # never the live prefix: see the swap below
    mkdir -p "$SRC"
    tar -xJf "$DL/$QEMU_TARBALL" -C "$SRC" --strip-components=1
    for p in "$Q"/patches/*.patch; do
        log "applying $(basename "$p")"
        patch -d "$SRC" -p1 --forward --quiet <"$p"
    done
else
    log "KEEP_SRC=1: refreshing device sources only"
    cp "$Q/device/fsc_intel_gpu.c" "$SRC/hw/display/fsc_intel_gpu.c"
    cp "$Q"/device/i386/* "$SRC/hw/i386/"
    (cd "$Q/device/tree" && find . -type f) | while read -r rel; do cp "$Q/device/tree/$rel" "$SRC/$rel"; done
fi
cp "$ABI_H" "$SRC/hw/display/fakegpu_model.h"
cp "$Q/abi/fsc_pci_model.h" "$SRC/hw/display/fsc_pci_model.h"
cp "$Q/abi/fsc_usb_model.h" "$SRC/hw/display/fsc_usb_model.h"

# ---- configure
if [[ ! -f "$BUILD/build.ninja" ]]; then
    mkdir -p "$BUILD"
    log "configuring"
    (cd "$BUILD" && "$SRC/configure" \
        --prefix="$PREFIX" \
        --target-list=x86_64-softmmu \
        --enable-kvm \
        --enable-slirp \
        --disable-docs \
        --disable-tools \
        --disable-guest-agent \
        --disable-gtk --disable-sdl --disable-opengl --disable-spice \
        --disable-virglrenderer --disable-xen --disable-curses \
        --disable-werror) >"$BUILD/../configure.log" 2>&1 || {
            tail -40 "$Q/configure.log"; exit 1; }
fi

# ---- build + install
log "building with $JOBS jobs"
make -C "$BUILD" -j"$JOBS" >"$Q/make.log" 2>&1 || { grep -E "error|Error" "$Q/make.log" | head -40; tail -20 "$Q/make.log"; exit 1; }
# install into a staging tree (DESTDIR), then move it to prefixes/<stamp>
mkdir -p "$PREFIXES"
DEST="$PREFIXES/.dest-$STAMP"
NEW="$PREFIXES/$STAMP"
rm -rf "$DEST"
make -C "$BUILD" install DESTDIR="$DEST" >>"$Q/make.log" 2>&1
mv "$DEST$PREFIX" "$NEW"
rm -rf "$DEST"

# ---- stub models
mkdir -p "$NEW/lib/fakegpu"
gcc -O2 -g -Wall -Wextra -fPIC -shared -fvisibility=hidden \
    -I"$(dirname "$ABI_H")" -o "$NEW/lib/models/gpu/stub_model.so" "$Q/stub/stub_model.c"
gcc -O2 -g -Wall -Wextra -fPIC -shared -fvisibility=hidden \
    -I"$Q/abi" -o "$NEW/lib/models/gpu/stub_msix_model.so" "$Q/stub/stub_msix_model.c"
gcc -O2 -g -Wall -Wextra -fPIC -shared -fvisibility=hidden \
    -I"$Q/abi" -o "$NEW/lib/models/gpu/stub_platform_model.so" "$Q/stub/stub_platform_model.c"

# ---- record/replay helper (QEMU's main() re-execs through it under FSC_RR/RR)
mkdir -p "$NEW/libexec"
install -m 0755 "$Q/device/rr/fsc-rr" "$NEW/libexec/fsc-rr"

# ---- check the new tree, then switch prefix -> it atomically
"$NEW/bin/qemu-system-x86_64" --version | head -1 >/dev/null
for dev in fsc-pci-model fsc-intel-gpu fsc-usb-model; do
    "$NEW/bin/qemu-system-x86_64" -device help 2>/dev/null | grep -qF "\"$dev\"" \
        || { log "$dev missing from -device help (new tree $NEW left unswitched)"; exit 1; }
done
ln -sfn "prefixes/$STAMP" "$Q/.prefix-new-$$"
if [[ -L "$PREFIX" || ! -e "$PREFIX" ]]; then
    mv -T "$Q/.prefix-new-$$" "$PREFIX"                 # rename(2): atomic
else
    # first switch from a plain directory: exchange it atomically with the
    # symlink (renameat2 RENAME_EXCHANGE), then retire the old directory
    mv --exchange -T "$Q/.prefix-new-$$" "$PREFIX"
    mv -T "$Q/.prefix-new-$$" "$PREFIXES/legacy-$STAMP"
fi
log "prefix -> prefixes/$STAMP"
# keep the newest 3 trees (running QEMUs keep their already-open files)
ls -1dt "$PREFIXES"/[0-9l]* 2>/dev/null | tail -n +4 | xargs -r rm -rf

t1=$(date +%s)
log "done in $((t1 - t0)) s: $("$PREFIX/bin/qemu-system-x86_64" --version | head -1)"
log "prefix size $(du -shL "$PREFIX" | cut -f1), build dir $(du -sh "$BUILD" | cut -f1)"

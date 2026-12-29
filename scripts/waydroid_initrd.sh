#!/usr/bin/env bash
set -euo pipefail

# Build the reproducible initramfs for the Android 13 Waydroid Component VM.
#
# Usage: bash scripts/waydroid_initrd.sh --arch x86_64|aarch64 --app-dir PATH
#            --modules-dir PATH --output FILE [--bridge-dir PATH | --virgl]
#        bash scripts/waydroid_initrd.sh --arch x86_64 --mesa-probe PROBE_DIR
#            --modules-dir PATH --output FILE
#
# --virgl and --mesa-probe are for a VM with a delegated renderer. Both need the
# nine modules of `waydroid_kernel.py --virgl`, and both are x86_64 only.
# --virgl replaces Android's software graphics properties with virgl.prop. It runs
# only the system image's Calculator, so --app-dir must not contain an app.apk.
# --mesa-probe packages no Android: only a launcher and the Linux tree PROBE_DIR,
# verified against PROBE_DIR.sha256 (see scripts/waydroid_initrd_probe.py).
#
# CC is one compiler path (default: cc, or ARCH-linux-gnu-gcc when crossing).
# CFLAGS is split on whitespace only; it is never globbed or evaluated.
# Nothing built here is executed. The output is private to the caller (0600).

export LC_ALL=C SOURCE_DATE_EPOCH=0
unset GZIP
umask 077

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

die() {
    printf 'waydroid_initrd: %s\n' "$*" >&2
    exit 1
}

usage() {
    die "$1
usage: bash scripts/waydroid_initrd.sh --arch x86_64|aarch64 --app-dir PATH --modules-dir PATH --output FILE [--bridge-dir PATH | --virgl]
       bash scripts/waydroid_initrd.sh --arch x86_64 --mesa-probe PROBE_DIR --modules-dir PATH --output FILE
--bridge-dir and --virgl are valid only with --arch x86_64"
}

# Print the absolute path of a readable directory that is not itself a symlink.
resolve_dir() {
    local label="$1" path="$2"
    while [[ $path == ?*/ ]]; do path="${path%/}"; done
    [[ -d $path && ! -L $path ]] || die "$label is not a plain directory: $path"
    [[ -r $path && -x $path ]] || die "$label is not readable: $path"
    realpath -e -- "$path"
}

require_plain_file() {
    [[ -f $1 && ! -L $1 ]] || die "not a plain file: $1"
    [[ -s $1 ]] || die "empty file: $1"
}

# check_elf FILE TYPES: little-endian ELF64 for ARCH whose e_type is in TYPES.
check_elf() {
    local file="$1" types="$2" header
    header="$(od -An -v -tx1 -N20 -- "$file" | tr -d ' \n')"
    [[ ${#header} == 40 && ${header:0:12} == 7f454c460201 ]] ||
        die "${file##*/}: not a little-endian ELF64 file"
    [[ ${header:36:4} == "$ELF_MACHINE" ]] ||
        die "${file##*/}: ELF machine does not match $ARCH"
    [[ " $types " == *" ${header:32:4} "* ]] ||
        die "${file##*/}: unexpected ELF type"
}

# Accept only files, directories and symlinks, none setuid or setgid. The find
# commands do not follow symlinks.
check_bridge_tree() {
    local tree="$1" bad
    [[ -d $tree && ! -L $tree ]] || die "not a plain bridge directory: $tree"
    bad="$(find "$tree" ! -type f ! -type d ! -type l -print -quit)"
    [[ -z $bad ]] || die "special file in bridge: $bad"
    bad="$(find "$tree" -perm /6000 -print -quit)"
    [[ -z $bad ]] || die "setuid or setgid entry in bridge: $bad"
}

# Replace the staged software graphics properties with the release virgl.prop.
# The exact result is checked, so nothing can select a software fallback.
stage_virgl() {
    local prop="$STAGE/rbt/waydroid.prop" name keys found expected
    for name in virgl.prop virgl-check; do
        require_plain_file "$APP_DIR/$name"
        require_plain_file "$RELEASE_APP/$name"
        # Compare the copy, in case the source changes.
        install -m 0400 -- "$APP_DIR/$name" "$WORK/$name"
        cmp -- "$RELEASE_APP/$name" "$WORK/$name" >&2 ||
            die "$name differs from the release file"
    done
    mv -- "$WORK/virgl-check" "$STAGE/rbt/virgl-check"

    # Android ignores whitespace before and after a property name.
    sed -i -E '/^[[:space:]]*ro\.(hardware\.(gralloc|egl)|opengles\.version)[[:space:]]*=/d' \
        -- "$prop"
    {
        printf '\n'
        cat -- "$WORK/virgl.prop"
    } >>"$prop"

    keys='ro\.hardware\.(gralloc|egl|vulkan)|ro\.opengles\.version|ro\.rbt\.virgl'
    keys+='|gralloc\.gbm\.device|debug\.hwui\.renderer|debug\.renderengine\.backend'
    found="$(sed -nE "s/^[[:space:]]*($keys)[[:space:]]*=[[:space:]]*(.*)\$/\\1=\\3/p" \
        -- "$prop" | sort)"
    expected="$(sort <<'EOF'
ro.hardware.gralloc=minigbm_gbm_mesa
gralloc.gbm.device=/dev/dri/renderD128
ro.hardware.egl=mesa
debug.hwui.renderer=skiagl
debug.renderengine.backend=skiagl
ro.rbt.virgl=1
EOF
    )"
    [[ $found == "$expected" ]] ||
        die "unexpected graphics properties for --virgl:"$'\n'"$found"
}

# build_binary SRC DST [FLAG...]: RBT_VIRGL is defined only by a FLAG, never by
# the caller's CFLAGS.
build_binary() {
    local src="$1" dst="$2" segments
    "$CC" "${USER_CFLAGS[@]}" -URBT_VIRGL "${@:3}" -std=c11 -Wall -Wextra -Werror -O2 \
        "-ffile-prefix-map=$ROOT/=" -static -s -Wl,--build-id=none \
        "$src" -o "$dst" || die "failed to compile $src"
    check_elf "$dst" "0200 0300" # ET_EXEC, or ET_DYN for static PIE
    segments="$(readelf -lW -- "$dst")" || die "cannot read segments: $dst"
    [[ $segments != *INTERP* ]] || die "${dst##*/}: has PT_INTERP, not static"
    chmod 0755 "$dst"
}

declare -A OPTS=()
while (($#)); do
    case "$1" in
        --arch | --app-dir | --modules-dir | --output | --bridge-dir | --mesa-probe | --virgl) ;;
        *) usage "unknown argument: $1" ;;
    esac
    [[ -z ${OPTS[$1]+set} ]] || usage "duplicate option: $1"
    if [[ $1 == --virgl ]]; then
        OPTS[$1]=1
        shift
        continue
    fi
    [[ $# -ge 2 && -n $2 ]] || usage "missing value for $1"
    OPTS[$1]="$2"
    shift 2
done
REQUIRED=(--arch --app-dir --modules-dir --output)
if [[ -n ${OPTS[--mesa-probe]+set} ]]; then
    [[ -z ${OPTS[--app-dir]+set} ]] || usage "--mesa-probe does not take --app-dir"
    REQUIRED=(--arch --modules-dir --output)
fi
for opt in "${REQUIRED[@]}"; do
    [[ -n ${OPTS[$opt]+set} ]] || usage "missing option: $opt"
done

ARCH="${OPTS[--arch]}"
case "$ARCH" in # e_machine bytes as stored in the file
    x86_64) ELF_MACHINE=3e00 ;;
    aarch64) ELF_MACHINE=b700 ;;
    *) usage "unsupported architecture: $ARCH" ;;
esac
if [[ -n ${OPTS[--bridge-dir]+set} && $ARCH != x86_64 ]]; then
    usage "--bridge-dir is valid only with --arch x86_64"
fi
ACCEL="" # The accelerated mode, if any: --virgl or --mesa-probe.
for opt in --virgl --mesa-probe; do
    [[ -n ${OPTS[$opt]+set} ]] || continue
    [[ -z $ACCEL ]] || usage "$ACCEL and $opt are mutually exclusive"
    [[ $ARCH == x86_64 ]] || usage "$opt is valid only with --arch x86_64"
    [[ -z ${OPTS[--bridge-dir]+set} ]] || usage "$opt does not take --bridge-dir"
    ACCEL="$opt"
done

if [[ -z ${CC:-} ]]; then
    if [[ $(uname -m) == "$ARCH" ]]; then CC=cc; else CC="$ARCH-linux-gnu-gcc"; fi
fi
# read returns nonzero at end of input because there is no NUL delimiter.
USER_CFLAGS=()
IFS=$' \t\n' read -r -d '' -a USER_CFLAGS <<<"${CFLAGS:-}" || true

TOOLS=("$CC" cpio find gzip install od python3 readelf realpath sort touch tr)
if [[ $ACCEL == --virgl ]]; then TOOLS+=(cmp sed); fi
for tool in "${TOOLS[@]}"; do
    command -v -- "$tool" >/dev/null || die "missing required tool: $tool"
done

if [[ $ACCEL == --mesa-probe ]]; then
    PROBE_DIR="$(resolve_dir --mesa-probe "${OPTS[--mesa-probe]}")"
else
    APP_DIR="$(resolve_dir --app-dir "${OPTS[--app-dir]}")"
fi
MODULES_DIR="$(resolve_dir --modules-dir "${OPTS[--modules-dir]}")"
BRIDGE_DIR=""
if [[ -n ${OPTS[--bridge-dir]+set} ]]; then
    BRIDGE_DIR="$(resolve_dir --bridge-dir "${OPTS[--bridge-dir]}")"
fi

OUTPUT="${OPTS[--output]}"
[[ $OUTPUT != */ ]] || die "output is a directory: $OUTPUT"
[[ ! -L $OUTPUT ]] || die "output is a symlink: $OUTPUT"
[[ ! -e $OUTPUT || -f $OUTPUT ]] || die "output is not a regular file: $OUTPUT"
OUTPUT_DIR="$(realpath -e -- "$(dirname -- "$OUTPUT")")" ||
    die "output parent does not exist: $OUTPUT"
OUTPUT="$OUTPUT_DIR/$(basename -- "$OUTPUT")"

GUEST_SRC="$ROOT/user/android-guest"
RELEASE_APP="$GUEST_SRC/app"
INIT_SRC="$GUEST_SRC/init.c"
SHIM_SRC="$ROOT/user/linux-guest/rbt_wl_shim.c"
MODULE_FLAGS=()
INIT_FLAGS=()
if [[ -n $ACCEL ]]; then
    MODULE_FLAGS=(--virgl)
    INIT_FLAGS=(-DRBT_VIRGL=1)
fi
require_plain_file "$GUEST_SRC/boot.h" # Shared by both launchers.
if [[ $ACCEL == --mesa-probe ]]; then
    INIT_SRC="$GUEST_SRC/mesa_init.c"
else
    require_plain_file "$SHIM_SRC"
fi
require_plain_file "$INIT_SRC"

WORK=""
OUTPUT_TMP=""
cleanup() {
    if [[ -n $OUTPUT_TMP ]]; then rm -f -- "$OUTPUT_TMP"; fi
    if [[ -n $WORK ]]; then
        # Bridge directories may have been packed without owner write.
        chmod -R u+rwX -- "$WORK"
        rm -rf -- "$WORK"
    fi
}
trap cleanup EXIT
# Work beside the output: /tmp may be too small. The compiler uses TMPDIR.
WORK="$(mktemp -d "$OUTPUT_DIR/.waydroid-initrd.XXXXXXXX")"
# A setgid output directory must not leak its bit into the archived modes.
chmod g-s -- "$WORK"
export TMPDIR="$WORK"
STAGE="$WORK/root"
mkdir "$STAGE"
mkdir -m 0755 "$STAGE/dev" "$STAGE/modules"

if [[ $ACCEL == --mesa-probe ]]; then
    mkdir -m 0755 "$STAGE/new"
    python3 -I -B "$ROOT/scripts/waydroid_initrd_probe.py" \
        "$PROBE_DIR" "$STAGE/new" >&2 || die "Mesa probe staging failed"
else
    mkdir -m 0700 "$STAGE/rbt"

    # Init overlays /mask on /system. Empty files erase the ADB daemon and its
    # service definitions. They stay readable because cpio must open them.
    MASK="$STAGE/mask"
    MASK_ADBD="$MASK/apex/com.android.adbd"
    mkdir -m 0755 "$MASK" "$MASK/apex" "$MASK_ADBD" "$MASK_ADBD/bin" \
        "$MASK_ADBD/etc" "$MASK/etc" "$MASK/etc/init" "$MASK/etc/init/hw"
    for file in "$MASK_ADBD/bin/adbd" "$MASK_ADBD/etc/init.rc" \
        "$MASK/etc/init/hw/init.usb.rc"; do
        install -m 0444 -- /dev/null "$file"
    done

    # App inputs. Anything else in --app-dir is ignored.
    for name in app rbt.rc waydroid.prop; do
        require_plain_file "$APP_DIR/$name"
    done
    install -m 0400 -- "$APP_DIR/app" "$STAGE/rbt/app"
    install -m 0444 -- "$APP_DIR/rbt.rc" "$MASK/etc/init/rbt.rc"
    install -m 0600 -- "$APP_DIR/waydroid.prop" "$STAGE/rbt/waydroid.prop"
    if [[ -e $APP_DIR/app.apk || -L $APP_DIR/app.apk ]]; then
        [[ $ACCEL != --virgl ]] ||
            die "--virgl runs only the Calculator and does not take $APP_DIR/app.apk"
        require_plain_file "$APP_DIR/app.apk"
        install -m 0400 -- "$APP_DIR/app.apk" "$STAGE/rbt/app.apk"
    fi
    if [[ $ACCEL == --virgl ]]; then stage_virgl; fi
fi

# Kernel modules, loaded by init in lexical order. The tool stages exactly its
# pinned, signed manifest and rejects anything missing, changed or extra.
python3 -I -B "$ROOT/scripts/waydroid_kernel.py" stage-modules \
    "$ARCH" "$MODULES_DIR" "$STAGE/modules" "${MODULE_FLAGS[@]}" >&2 ||
    die "kernel module staging failed"

if [[ -n $BRIDGE_DIR ]]; then
    check_bridge_tree "$BRIDGE_DIR/system"
    require_plain_file "$BRIDGE_DIR/bridge.prop"
    [[ ! -u $BRIDGE_DIR/bridge.prop && ! -g $BRIDGE_DIR/bridge.prop ]] ||
        die "setuid or setgid entry in bridge: $BRIDGE_DIR/bridge.prop"
    python3 -I -B "$ROOT/scripts/waydroid_bridge.py" verify \
        --arch x86_64 --bridge-dir "$BRIDGE_DIR" >&2 ||
        die "bridge verification failed: $BRIDGE_DIR"

    mkdir -m 0755 "$STAGE/bridge"
    # Copy modes only. Hard links become separate files, symlinks stay symlinks.
    # Check the copy too, in case the source changed after the first check.
    cp -R -P --preserve=mode -- "$BRIDGE_DIR/system" "$STAGE/bridge/system"
    check_bridge_tree "$STAGE/bridge/system"
    chmod -R go-w -- "$STAGE/bridge/system"
    {
        printf '\n'
        cat -- "$BRIDGE_DIR/bridge.prop"
    } >>"$STAGE/rbt/waydroid.prop"
fi

build_binary "$INIT_SRC" "$STAGE/init" "${INIT_FLAGS[@]}"
if [[ $ACCEL != --mesa-probe ]]; then
    chmod 0444 "$STAGE/rbt/waydroid.prop"
    build_binary "$SHIM_SRC" "$STAGE/rbt_wl_shim"
fi

find "$STAGE" -exec touch -h -c -d @0 -- {} +
OUTPUT_TMP="$(mktemp "$OUTPUT_DIR/.waydroid-initrd.XXXXXXXX")"
# Omit "." so the archive does not change the mode of the guest's rootfs.
(
    cd "$STAGE"
    find . -mindepth 1 -printf '%P\0' | sort -z |
        cpio --null --create --format=newc --owner=0:0 --reproducible --quiet |
        gzip -9 -n
) >"$OUTPUT_TMP"
mv -fT -- "$OUTPUT_TMP" "$OUTPUT"
OUTPUT_TMP=""

printf 'built %s initrd: %s\n' "$ARCH" "$OUTPUT"

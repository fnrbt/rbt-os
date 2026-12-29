#!/usr/bin/env bash
set -euo pipefail

# Packaging tests for scripts/waydroid_initrd.sh. Builds natively with CC=cc
# (static libc required) from the real app sources. Never runs guest binaries.
#
# Usage: bash scripts/waydroid_initrd_test.sh KERNEL_ROOT [VIRGL_MODULES_DIR [PROBE_DIR]]
#
# KERNEL_ROOT/{x86_64,aarch64}/modules must both hold the pinned modules staged
# by scripts/waydroid_kernel.py. They are only read; mutations use copies.
#
# The optional arguments need a native x86_64 host and are also only read.
# VIRGL_MODULES_DIR holds the nine x86_64 modules staged with --virgl, and
# enables the --virgl checks. PROBE_DIR is the approved Mesa probe tree, with
# its manifest in PROBE_DIR.sha256, and enables the --mesa-probe checks. Those
# build the large real archive once, below TMPDIR.

export LC_ALL=C
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILDER="$ROOT/scripts/waydroid_initrd.sh"
APP_SRC="$ROOT/user/android-guest/app"
SHIM_SRC="$ROOT/user/linux-guest/rbt_wl_shim.c"

fail() {
    printf 'FAIL: %s\n' "$*" >&2
    exit 1
}

case "$(uname -m)" in
    x86_64) NATIVE=x86_64 FOREIGN=aarch64 ;;
    aarch64) NATIVE=aarch64 FOREIGN=x86_64 ;;
    *) fail "unsupported host architecture" ;;
esac
for file in "$ROOT/user/android-guest/init.c" "$SHIM_SRC" \
    "$APP_SRC/app" "$APP_SRC/rbt.rc" "$APP_SRC/waydroid.prop"; do
    [[ -f $file ]] || fail "missing prerequisite: $file"
done

[[ $# -ge 1 && $# -le 3 && -n $1 && -n ${2-unset} && -n ${3-unset} ]] ||
    fail "usage: bash scripts/waydroid_initrd_test.sh KERNEL_ROOT [VIRGL_MODULES_DIR [PROBE_DIR]]"
KERNEL_ROOT="$(realpath -e -- "$1")" || fail "missing KERNEL_ROOT: $1"
MODULE_NAMES=(
    00-vsock.ko
    01-vmw_vsock_virtio_transport_common.ko
    02-vmw_vsock_virtio_transport.ko
    03-binder_linux.ko
    04-overlay.ko
    05-nfnetlink.ko
    06-nfnetlink_log.ko
)
for arch in x86_64 aarch64; do
    for name in "${MODULE_NAMES[@]}"; do
        file="$KERNEL_ROOT/$arch/modules/$name"
        [[ -f $file && ! -L $file ]] || fail "missing staged module: $file"
    done
done
MODULES="$KERNEL_ROOT/$NATIVE/modules"
FOREIGN_MODULES="$KERNEL_ROOT/$FOREIGN/modules"

VIRGL_MODULES=""
PROBE_DIR=""
VIRGL_MODULE_NAMES=("${MODULE_NAMES[@]}" 07-virtio_dma_buf.ko 08-virtio-gpu.ko)
if [[ $# -ge 2 ]]; then
    [[ $NATIVE == x86_64 ]] || fail "accelerated checks need a native x86_64 host"
    VIRGL_MODULES="$(realpath -e -- "$2")" || fail "missing VIRGL_MODULES_DIR: $2"
    for name in "${VIRGL_MODULE_NAMES[@]}"; do
        file="$VIRGL_MODULES/$name"
        [[ -f $file && ! -L $file ]] || fail "missing staged module: $file"
    done
    for name in virgl.prop virgl-check; do
        [[ -f $APP_SRC/$name ]] || fail "missing prerequisite: $APP_SRC/$name"
    done
fi
if [[ $# == 3 ]]; then
    PROBE_DIR="$(realpath -e -- "$3")" || fail "missing PROBE_DIR: $3"
    [[ -f $PROBE_DIR/probe && -f $PROBE_DIR.sha256 ]] ||
        fail "missing probe or manifest: $PROBE_DIR"
    # The producer lists plain relative paths, as seal_probe does below.
    grep -qE '^[0-9a-f]{64}  probe$' "$PROBE_DIR.sha256" ||
        fail "manifest does not list probe: $PROBE_DIR.sha256"
fi

WORK="$(mktemp -d)"
trap 'rm -rf -- "$WORK"' EXIT
WORK="$(realpath -e -- "$WORK")"
mkdir "$WORK/out" "$WORK/app"
cp -- "$APP_SRC/app" "$APP_SRC/rbt.rc" "$APP_SRC/waydroid.prop" "$WORK/app/"
GOOD="$WORK/out/good.cpio.gz"
REFERENCE="$WORK/reference.cpio.gz"

# The compiler must get a TMPDIR below the output directory. All outputs are in
# TEST_WORK, and the TMPDIR the builder inherits does not exist.
cat >"$WORK/cc" <<'EOF'
#!/bin/sh
case "$TMPDIR" in
    "$TEST_WORK"/?*) [ -d "$TMPDIR" ] && exec cc "$@" ;;
esac
echo "compiler has the wrong TMPDIR: $TMPDIR" >&2
exit 1
EOF
chmod 0755 "$WORK/cc"

build() {
    TMPDIR="$WORK.missing" TEST_WORK="$WORK" CC="$WORK/cc" CFLAGS='' \
        timeout "${BUILD_TIMEOUT:-120}" bash "$BUILDER" "$@"
}

archive_file() {
    gzip -dc -- "$1" | cpio --extract --to-stdout --quiet "$2"
}

# Reset $WORK/bad to a writable copy of the native pinned modules, or of $1.
fresh_modules() {
    rm -rf -- "$WORK/bad"
    mkdir "$WORK/bad"
    cp -- "${1:-$MODULES}"/*.ko "$WORK/bad/"
    chmod u+w "$WORK/bad"/*.ko
}

# expect_rejected LABEL MESSAGE ARGS...: the build must fail with MESSAGE, keep
# the good output intact and leave no temporary files behind. An empty MESSAGE
# accepts any diagnostic of the builder's own, and prints it for review, but not
# a timeout, a silent failure or an option that the builder does not know.
expect_rejected() {
    local label="$1" message="$2" status=0 reason=""
    shift 2
    build "$@" --output "$GOOD" >"$WORK/log" 2>&1 || status=$?
    [[ $status != 0 ]] || fail "$label: accepted"
    if [[ -z $message ]]; then
        reason="$(grep -m 1 '^waydroid_initrd: ' "$WORK/log")" || reason=""
        if [[ $status != 1 || -z $reason || $reason == *"unknown argument"* ]]; then
            cat "$WORK/log" >&2
            fail "$label: not a controlled rejection (status $status)"
        fi
        reason=" ($reason)"
    elif ! grep -qF -- "$message" "$WORK/log"; then
        cat "$WORK/log" >&2
        fail "$label: expected message: $message"
    fi
    cmp -- "$REFERENCE" "$GOOD" || fail "$label: replaced good output"
    [[ $(ls -A "$WORK/out") == good.cpio.gz ]] || fail "$label: left temporary files"
    printf 'ok: rejects %s%s\n' "$label" "$reason"
}

# Reproducibility, including different input times, modes and caller umask.
build --arch "$NATIVE" --app-dir "$WORK/app" --modules-dir "$MODULES" \
    --output "$GOOD"
[[ $(ls -A "$WORK/out") == good.cpio.gz ]] || fail "build left temporary files"
cp -- "$GOOD" "$REFERENCE"
cp -R -- "$WORK/app" "$WORK/app2"
chmod 0755 "$WORK/app2"/*
touch -d @1000000000 "$WORK/app2"/*
# This also shows that an unmodified copy of the modules is accepted.
fresh_modules
(
    umask 000
    build --arch "$NATIVE" --app-dir "$WORK/app2" --modules-dir "$WORK/bad" \
        --output "$WORK/second.cpio.gz"
)
cmp -- "$GOOD" "$WORK/second.cpio.gz" || fail "archive is not reproducible"
echo "ok: reproducible"

# Exact contents, modes and ownership. No /bridge in the baseline.
gzip -dc -- "$GOOD" |
    cpio --list --verbose --numeric-uid-gid --quiet >"$WORK/verbose"
awk '{ print $1, $3, $4, $NF }' "$WORK/verbose" >"$WORK/listing"
cat >"$WORK/expected" <<'EOF'
drwxr-xr-x 0 0 dev
-rwxr-xr-x 0 0 init
drwxr-xr-x 0 0 mask
drwxr-xr-x 0 0 mask/apex
drwxr-xr-x 0 0 mask/apex/com.android.adbd
drwxr-xr-x 0 0 mask/apex/com.android.adbd/bin
-r--r--r-- 0 0 mask/apex/com.android.adbd/bin/adbd
drwxr-xr-x 0 0 mask/apex/com.android.adbd/etc
-r--r--r-- 0 0 mask/apex/com.android.adbd/etc/init.rc
drwxr-xr-x 0 0 mask/etc
drwxr-xr-x 0 0 mask/etc/init
drwxr-xr-x 0 0 mask/etc/init/hw
-r--r--r-- 0 0 mask/etc/init/hw/init.usb.rc
-r--r--r-- 0 0 mask/etc/init/rbt.rc
drwxr-xr-x 0 0 modules
-r--r--r-- 0 0 modules/00-vsock.ko
-r--r--r-- 0 0 modules/01-vmw_vsock_virtio_transport_common.ko
-r--r--r-- 0 0 modules/02-vmw_vsock_virtio_transport.ko
-r--r--r-- 0 0 modules/03-binder_linux.ko
-r--r--r-- 0 0 modules/04-overlay.ko
-r--r--r-- 0 0 modules/05-nfnetlink.ko
-r--r--r-- 0 0 modules/06-nfnetlink_log.ko
drwx------ 0 0 rbt
-r-------- 0 0 rbt/app
-r--r--r-- 0 0 rbt/waydroid.prop
-rwxr-xr-x 0 0 rbt_wl_shim
EOF
diff -u "$WORK/expected" "$WORK/listing" || fail "unexpected archive listing"
for name in rbt/app rbt/waydroid.prop mask/etc/init/rbt.rc; do
    archive_file "$GOOD" "$name" | cmp - "$APP_SRC/${name##*/}" ||
        fail "$name differs from its source"
done
for name in "${MODULE_NAMES[@]}"; do
    archive_file "$GOOD" "modules/$name" | cmp - "$MODULES/$name" ||
        fail "modules/$name differs from its source"
done
# One link and size 0: newc also stores size 0 for all but one of a set of links.
for name in apex/com.android.adbd/bin/adbd apex/com.android.adbd/etc/init.rc \
    etc/init/hw/init.usb.rc; do
    entry="$(awk -v name="mask/$name" '$NF == name { print $1, $2, $5 }' "$WORK/verbose")"
    [[ $entry == "-r--r--r-- 1 0" ]] ||
        fail "mask/$name is not an empty, regular, non-executable file: $entry"
done
for name in init rbt_wl_shim; do
    archive_file "$GOOD" "$name" >"$WORK/binary"
    segments="$(readelf -lW "$WORK/binary")"
    [[ $segments != *INTERP* ]] || fail "$name has PT_INTERP"
done
echo "ok: contents and permissions"

# Architecture.
STAGING_FAILED="kernel module staging failed"
expect_rejected "foreign binaries from CC=cc" \
    "init: ELF machine does not match $FOREIGN" \
    --arch "$FOREIGN" --app-dir "$WORK/app" --modules-dir "$FOREIGN_MODULES"
expect_rejected "foreign modules" "$STAGING_FAILED" \
    --arch "$NATIVE" --app-dir "$WORK/app" --modules-dir "$FOREIGN_MODULES"

# Modules. Each case changes one thing in a fresh copy of the pinned modules.
bad_modules() {
    expect_rejected "$1" "$STAGING_FAILED" \
        --arch "$NATIVE" --app-dir "$WORK/app" --modules-dir "$WORK/bad"
    fresh_modules
}
fresh_modules
echo "not an ELF file" >"$WORK/bad/00-vsock.ko"
bad_modules "malformed module"
truncate -s -1 "$WORK/bad/06-nfnetlink_log.ko"
bad_modules "truncated module"
cc -std=c11 -c "$SHIM_SRC" -o "$WORK/bad/00-vsock.ko"
bad_modules "native object that is not a module"
# Flip one bit just after the ELF header; the size and signature stay the same.
byte="$(od -An -v -tu1 -j64 -N1 -- "$WORK/bad/03-binder_linux.ko")"
printf "$(printf '\\x%02x' "$((byte ^ 1))")" |
    dd of="$WORK/bad/03-binder_linux.ko" bs=1 seek=64 conv=notrunc status=none
bad_modules "mutated signed module"
ln -sf "$MODULES/04-overlay.ko" "$WORK/bad/04-overlay.ko"
bad_modules "symlink to the correct module"
gzip -n -- "$WORK/bad/04-overlay.ko"
bad_modules "compressed module"
echo x >"$WORK/bad/.hidden"
bad_modules "hidden extra entry"
cp -- "$MODULES/04-overlay.ko" "$WORK/bad/07-overlay.ko"
bad_modules "extra valid module"
rm -- "$WORK/bad/05-nfnetlink.ko"
bad_modules "missing nfnetlink"
cp -- "$MODULES/05-nfnetlink.ko" "$WORK/bad/06-nfnetlink_log.ko"
cp -- "$MODULES/06-nfnetlink_log.ko" "$WORK/bad/05-nfnetlink.ko"
bad_modules "swapped dependency contents"
mv -- "$WORK/bad/05-nfnetlink.ko" "$WORK/bad/06-nfnetlink.ko"
mv -- "$WORK/bad/06-nfnetlink_log.ko" "$WORK/bad/05-nfnetlink_log.ko"
bad_modules "wrong module order"
mv -- "$WORK/bad/00-vsock.ko" "$WORK/bad/10-vsock.ko"
bad_modules "wrong module prefix"
rm -- "$WORK/bad"/*.ko
bad_modules "empty modules directory"
ln -s "$MODULES" "$WORK/modules-link"
expect_rejected "symlink modules directory" "--modules-dir is not a plain directory" \
    --arch "$NATIVE" --app-dir "$WORK/app" --modules-dir "$WORK/modules-link/"

# App inputs. Each case starts from a fresh copy without its "app" file.
bad_app() {
    expect_rejected "$1" "$2" --arch "$NATIVE" --app-dir "$WORK/app2" \
        --modules-dir "$MODULES"
    rm -rf -- "$WORK/app2/app"
}
rm -- "$WORK/app2/app"
bad_app "missing app" "not a plain file"
ln -s "$WORK/app/app" "$WORK/app2/app"
bad_app "symlink app" "not a plain file"
: >"$WORK/app2/app"
bad_app "empty app" "empty file"
mkdir "$WORK/app2/app"
bad_app "directory app" "not a plain file"
cp -- "$WORK/app/app" "$WORK/app2/app"
ln -s missing "$WORK/app2/app.apk"
bad_app "dangling app.apk symlink" "not a plain file"

# Options and bridge. An incomplete bridge must fail verification, whether or
# not the verifier is present. Unsafe entries are rejected before it runs.
expect_rejected "duplicate option" "duplicate option: --arch" \
    --arch "$NATIVE" --arch "$NATIVE" --app-dir "$WORK/app" \
    --modules-dir "$MODULES"
mkdir "$WORK/bridge"
expect_rejected "bridge on aarch64" "--bridge-dir is valid only with --arch x86_64" \
    --arch aarch64 --app-dir "$WORK/app" \
    --modules-dir "$KERNEL_ROOT/aarch64/modules" --bridge-dir "$WORK/bridge"
bad_bridge() {
    expect_rejected "$1" "$2" --arch x86_64 --app-dir "$WORK/app" \
        --modules-dir "$KERNEL_ROOT/x86_64/modules" --bridge-dir "$WORK/bridge"
}
echo "test=1" >"$WORK/bridge/bridge.prop"
ln -s "$WORK/app" "$WORK/bridge/system"
bad_bridge "symlink bridge system" "$WORK/bridge/system"
rm -- "$WORK/bridge/system"
mkdir -p "$WORK/bridge/system/bin"
echo x >"$WORK/bridge/system/bin/tool"
bad_bridge "invalid bridge" "bridge verification failed"
for mode in 4755 2755; do
    chmod "$mode" "$WORK/bridge/system/bin/tool"
    bad_bridge "bridge file with mode $mode" "setuid or setgid"
done

check_accelerated_init() {
    local segments
    segments="$(readelf -lW "$1")"
    [[ $segments != *INTERP* ]] || fail "accelerated init has PT_INTERP"
}

# Reset $WORK/virgl-app to a private copy of all --virgl app inputs.
fresh_virgl_app() {
    rm -rf -- "$WORK/virgl-app"
    cp -R -- "$WORK/app" "$WORK/virgl-app"
    cp -- "$APP_SRC/virgl.prop" "$APP_SRC/virgl-check" "$WORK/virgl-app/"
    chmod u+w "$WORK/virgl-app"/*
}

# bad_virgl_app LABEL [MESSAGE]
bad_virgl_app() {
    expect_rejected "--virgl with $1" "${2-}" --arch x86_64 --virgl \
        --app-dir "$WORK/virgl-app" --modules-dir "$VIRGL_MODULES"
    fresh_virgl_app
}

test_virgl() {
    local archive="$WORK/virgl.cpio.gz" name
    local common=(--arch x86_64 --app-dir "$WORK/virgl-app")
    local properties=(
        ro.hardware.gralloc=minigbm_gbm_mesa
        gralloc.gbm.device=/dev/dri/renderD128
        ro.hardware.egl=mesa
        debug.hwui.renderer=skiagl
        debug.renderengine.backend=skiagl
        ro.rbt.virgl=1
    )
    fresh_virgl_app
    build "${common[@]}" --virgl --modules-dir "$VIRGL_MODULES" --output "$archive"

    # The baseline listing plus exactly two modules and the check.
    gzip -dc -- "$archive" | cpio --list --verbose --numeric-uid-gid --quiet |
        awk '{ print $1, $3, $4, $NF }' | sort >"$WORK/virgl-listing"
    {
        cat "$WORK/expected"
        echo "-r--r--r-- 0 0 modules/07-virtio_dma_buf.ko"
        echo "-r--r--r-- 0 0 modules/08-virtio-gpu.ko"
        echo "-r-------- 0 0 rbt/virgl-check"
    } | sort | diff -u - "$WORK/virgl-listing" || fail "unexpected virgl listing"
    for name in "${VIRGL_MODULE_NAMES[@]}"; do
        archive_file "$archive" "modules/$name" | cmp - "$VIRGL_MODULES/$name" ||
            fail "virgl modules/$name differs from its source"
    done
    archive_file "$archive" rbt/virgl-check | cmp - "$APP_SRC/virgl-check" ||
        fail "rbt/virgl-check differs from its source"
    archive_file "$archive" init >"$WORK/binary"
    check_accelerated_init "$WORK/binary"

    # Exact assignments: the baseline without its software graphics, plus each
    # virgl one once. So no swiftshader, GLES version or Vulkan override.
    archive_file "$archive" rbt/waydroid.prop >"$WORK/virgl-prop"
    {
        grep -vE '^[[:space:]]*(#|$)|^ro\.(hardware\.(gralloc|egl)|opengles\.version)=' \
            "$APP_SRC/waydroid.prop"
        printf '%s\n' "${properties[@]}"
    } | sort >"$WORK/expected-prop"
    grep -vE '^[[:space:]]*(#|$)' "$WORK/virgl-prop" | sort |
        diff -u "$WORK/expected-prop" - || fail "unexpected virgl properties"
    echo "ok: virgl contents, permissions and properties"

    # Nothing is accelerated without --virgl, even next to its inputs.
    build "${common[@]}" --modules-dir "$MODULES" --output "$WORK/second.cpio.gz"
    cmp -- "$REFERENCE" "$WORK/second.cpio.gz" || fail "virgl inputs changed the baseline"
    expect_rejected "baseline with GPU modules" "$STAGING_FAILED" \
        "${common[@]}" --modules-dir "$VIRGL_MODULES"

    expect_rejected "--virgl with baseline modules" "" \
        "${common[@]}" --virgl --modules-dir "$MODULES"
    fresh_modules "$VIRGL_MODULES"
    rm -- "$WORK/bad/07-virtio_dma_buf.ko"
    expect_rejected "--virgl without virtio_dma_buf" "" \
        "${common[@]}" --virgl --modules-dir "$WORK/bad"
    fresh_modules "$VIRGL_MODULES"
    truncate -s -1 "$WORK/bad/08-virtio-gpu.ko"
    expect_rejected "--virgl with truncated virtio-gpu" "" \
        "${common[@]}" --virgl --modules-dir "$WORK/bad"

    for name in virgl.prop virgl-check; do
        rm -- "$WORK/virgl-app/$name"
        bad_virgl_app "missing $name"
        ln -sf "$APP_SRC/$name" "$WORK/virgl-app/$name"
        bad_virgl_app "symlink $name"
        echo "# changed" >>"$WORK/virgl-app/$name"
        bad_virgl_app "tampered $name"
    done
    echo "ro.opengles.version=196610" >>"$WORK/virgl-app/virgl.prop"
    bad_virgl_app "GLES version override"
    sed -i 's/^ro\.hardware\.egl=.*/ro.hardware.egl=swiftshader/' "$WORK/virgl-app/virgl.prop"
    bad_virgl_app "swiftshader"
    # Only the system image's Calculator is supported, so any app.apk is an error.
    echo x >"$WORK/virgl-app/app.apk"
    bad_virgl_app "an app.apk" "does not take $WORK/virgl-app/app.apk"
    ln -s missing "$WORK/virgl-app/app.apk"
    bad_virgl_app "a dangling app.apk symlink" "does not take $WORK/virgl-app/app.apk"

    expect_rejected "--virgl without --app-dir" "" \
        --arch x86_64 --virgl --modules-dir "$VIRGL_MODULES"
    expect_rejected "duplicate --virgl" "" \
        "${common[@]}" --virgl --virgl --modules-dir "$VIRGL_MODULES"
    expect_rejected "--virgl on aarch64" "" --arch aarch64 --virgl \
        --app-dir "$WORK/virgl-app" --modules-dir "$VIRGL_MODULES"
    # Naming the option shows that the bridge contents were not the reason.
    expect_rejected "--virgl with a bridge" "--bridge-dir" "${common[@]}" --virgl \
        --modules-dir "$VIRGL_MODULES" --bridge-dir "$WORK/bridge"
    expect_rejected "--virgl with --mesa-probe" "" "${common[@]}" --virgl \
        --modules-dir "$VIRGL_MODULES" --mesa-probe "${PROBE_DIR:-$WORK/app}"
}

# seal_probe PATH...: list files of the tiny tree in its manifest.
seal_probe() {
    (cd "$WORK/probe" && sha256sum -- "$@") >"$WORK/probe.sha256"
}

# Reset the tiny tree. It is only ever an invalid input, and never executed.
fresh_probe() {
    rm -rf -- "$WORK/probe" "$WORK/probe.sha256"
    mkdir -p "$WORK/probe/lib"
    cp -L -- /bin/true "$WORK/probe/probe"
    chmod 0755 "$WORK/probe/probe"
    seal_probe probe
}

bad_probe() {
    expect_rejected "probe with $1" "" --arch x86_64 \
        --modules-dir "$VIRGL_MODULES" --mesa-probe "$WORK/probe"
    fresh_probe
}

test_mesa_probe() {
    local archive="$WORK/mesa.cpio" tree="$WORK/mesa" name mode bad
    local common=(--modules-dir "$VIRGL_MODULES" --mesa-probe "$PROBE_DIR")

    # The only full build of the real tree. Decompress it once.
    BUILD_TIMEOUT=90 build --arch x86_64 "${common[@]}" --output "$archive.gz"
    gzip -dc -- "$archive.gz" >"$archive"
    rm -- "$archive.gz"
    cpio --list --verbose --numeric-uid-gid --quiet <"$archive" |
        awk '{ print $1, $3, $4, $NF }' >"$WORK/mesa-listing"
    bad="$(awk '$2 != 0 || $3 != 0 || $1 ~ /^[^d-]|[sS]/ ||
        ($4 ~ /^modules\// && $1 != "-r--r--r--")' "$WORK/mesa-listing")"
    [[ -z $bad ]] || fail "unexpected owner, type or mode in probe archive: $bad"
    if grep -E ' (rbt|bridge|mask|rbt_wl_shim)(/|$)' "$WORK/mesa-listing"; then
        fail "Android content in probe archive"
    fi
    # Init, the modules and the approved tree are the only files.
    {
        echo init
        printf 'modules/%s\n' "${VIRGL_MODULE_NAMES[@]}"
        find "$PROBE_DIR" -type f -printf 'new/%P\n'
    } | sort >"$WORK/mesa-expected"
    awk '$1 ~ /^-/ { print $4 }' "$WORK/mesa-listing" | sort |
        diff -u "$WORK/mesa-expected" - || fail "unexpected files in probe archive"
    mkdir "$tree"
    (cd "$tree" && cpio --extract --make-directories --quiet \
        init 'modules/*' new/probe <"$archive")
    rm -- "$archive"
    for name in "${VIRGL_MODULE_NAMES[@]}"; do
        cmp -- "$tree/modules/$name" "$VIRGL_MODULES/$name" ||
            fail "probe modules/$name differs from its source"
    done
    cmp -- "$tree/new/probe" "$PROBE_DIR/probe" || fail "new/probe differs from its source"
    check_accelerated_init "$tree/init"
    echo "ok: probe contents and permissions"

    # Options, with the approved tree so that only the options are wrong.
    expect_rejected "--mesa-probe with --app-dir" "" \
        --arch x86_64 "${common[@]}" --app-dir "$WORK/app"
    expect_rejected "--mesa-probe with --virgl" "" --arch x86_64 "${common[@]}" --virgl
    expect_rejected "duplicate --mesa-probe" "" \
        --arch x86_64 "${common[@]}" --mesa-probe "$PROBE_DIR"
    expect_rejected "--mesa-probe on aarch64" "" --arch aarch64 "${common[@]}"
    expect_rejected "--mesa-probe with a bridge" "--bridge-dir" \
        --arch x86_64 "${common[@]}" --bridge-dir "$WORK/bridge"
    expect_rejected "--mesa-probe with baseline modules" "" \
        --arch x86_64 --modules-dir "$MODULES" --mesa-probe "$PROBE_DIR"

    # Manifest and tree. Except where noted, the manifest matches the tree.
    fresh_probe
    rm -- "$WORK/probe.sha256"
    bad_probe "no manifest"
    echo x >"$WORK/probe/lib/gone.so"
    seal_probe probe lib/gone.so
    rm -- "$WORK/probe/lib/gone.so"
    bad_probe "a missing file"
    echo x >>"$WORK/probe/probe"
    bad_probe "a changed file"
    echo x >"$WORK/probe/lib/extra.so"
    bad_probe "an unlisted file"
    seal_probe probe probe
    bad_probe "a duplicate manifest entry"
    ln -s ../probe "$WORK/probe/lib/link.so"
    seal_probe probe lib/link.so
    bad_probe "a symlink"
    echo x >"$WORK/outside"
    seal_probe probe ../outside
    bad_probe "a path outside the tree"
    seal_probe lib/../probe
    bad_probe "a path that is not canonical"
    mkdir "$WORK/probe/etc"
    echo x >"$WORK/probe/etc/config"
    seal_probe probe etc/config
    bad_probe "a file outside the library directories"
    for mode in 4755 2755; do
        chmod "$mode" "$WORK/probe/probe"
        bad_probe "mode $mode"
    done
    # Only e_machine changes, to EM_AARCH64.
    printf '\xb7\x00' |
        dd of="$WORK/probe/probe" bs=1 seek=18 conv=notrunc status=none
    seal_probe probe
    bad_probe "a foreign ELF machine"
    cat "$MODULES/00-vsock.ko" >"$WORK/probe/probe"
    seal_probe probe
    bad_probe "a relocatable ELF file"
    echo "not an ELF file" >"$WORK/probe/probe"
    seal_probe probe
    bad_probe "a file that is not ELF"
}

if [[ -n $VIRGL_MODULES ]]; then test_virgl; fi
if [[ -n $PROBE_DIR ]]; then test_mesa_probe; fi

echo "PASS: waydroid initrd packaging"

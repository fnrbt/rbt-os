#!/usr/bin/env bash
set -euo pipefail

# Packaging tests for scripts/waydroid_initrd.sh. Builds natively with CC=cc
# (static libc required) from the real app sources. Never runs guest binaries.
#
# Usage: bash scripts/waydroid_initrd_test.sh KERNEL_ROOT
#
# KERNEL_ROOT/{x86_64,aarch64}/modules must both hold the pinned modules staged
# by scripts/waydroid_kernel.py. They are only read; mutations use copies.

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

[[ $# == 1 && -n $1 ]] || fail "usage: bash scripts/waydroid_initrd_test.sh KERNEL_ROOT"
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
        timeout 120 bash "$BUILDER" "$@"
}

archive_file() {
    gzip -dc -- "$1" | cpio --extract --to-stdout --quiet "$2"
}

# Reset $WORK/bad to a writable copy of the native pinned modules.
fresh_modules() {
    rm -rf -- "$WORK/bad"
    mkdir "$WORK/bad"
    cp -- "$MODULES"/*.ko "$WORK/bad/"
    chmod u+w "$WORK/bad"/*.ko
}

# expect_rejected LABEL MESSAGE ARGS...: the build must fail with MESSAGE, keep
# the good output intact and leave no temporary files behind.
expect_rejected() {
    local label="$1" message="$2"
    shift 2
    if build "$@" --output "$GOOD" >"$WORK/log" 2>&1; then
        fail "$label: accepted"
    fi
    if ! grep -qF -- "$message" "$WORK/log"; then
        cat "$WORK/log" >&2
        fail "$label: expected message: $message"
    fi
    cmp -- "$REFERENCE" "$GOOD" || fail "$label: replaced good output"
    [[ $(ls -A "$WORK/out") == good.cpio.gz ]] || fail "$label: left temporary files"
    printf 'ok: rejects %s\n' "$label"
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

echo "PASS: waydroid initrd packaging"

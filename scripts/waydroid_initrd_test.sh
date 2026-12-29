#!/usr/bin/env bash
set -euo pipefail

# Packaging tests for scripts/waydroid_initrd.sh. Builds natively with CC=cc
# (static libc required) from the real app sources. Never runs guest binaries.
#
# Usage: bash scripts/waydroid_initrd_test.sh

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

WORK="$(mktemp -d)"
trap 'rm -rf -- "$WORK"' EXIT
WORK="$(realpath -e -- "$WORK")"
mkdir "$WORK/out" "$WORK/modules" "$WORK/app"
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

# reject LABEL MESSAGE ARGS...: the build must fail with MESSAGE, keep the good
# output intact and leave no temporary files behind.
reject() {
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
build --arch "$NATIVE" --app-dir "$WORK/app" --modules-dir "$WORK/modules" \
    --output "$GOOD"
[[ $(ls -A "$WORK/out") == good.cpio.gz ]] || fail "build left temporary files"
cp -- "$GOOD" "$REFERENCE"
cp -R -- "$WORK/app" "$WORK/app2"
chmod 0755 "$WORK/app2"/*
touch -d @1000000000 "$WORK/app2"/*
(
    umask 000
    build --arch "$NATIVE" --app-dir "$WORK/app2" --modules-dir "$WORK/modules" \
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
reject "foreign binaries from CC=cc" "init: ELF machine does not match $FOREIGN" \
    --arch "$FOREIGN" --app-dir "$WORK/app" --modules-dir "$WORK/modules"
mkdir "$WORK/bad"
cc -std=c11 -c "$SHIM_SRC" -o "$WORK/bad/01-object.ko"
reject "foreign module" "01-object.ko: ELF machine does not match $FOREIGN" \
    --arch "$FOREIGN" --app-dir "$WORK/app" --modules-dir "$WORK/bad"
reject "native object that is not a module" "01-object.ko: not a kernel module" \
    --arch "$NATIVE" --app-dir "$WORK/app" --modules-dir "$WORK/bad"

# Modules.
bad_modules() {
    reject "$1" "$2" --arch "$NATIVE" --app-dir "$WORK/app" --modules-dir "$WORK/bad"
    rm -rf -- "$WORK/bad"
    mkdir "$WORK/bad"
}
rm -- "$WORK/bad/01-object.ko"
echo "not an ELF file" >"$WORK/bad/01-text.ko"
bad_modules "malformed module" "01-text.ko: not a little-endian ELF64 file"
ln -s "$SHIM_SRC" "$WORK/bad/01-link.ko"
bad_modules "symlink module" "not a plain file"
echo x >"$WORK/bad/01-packed.ko.xz"
bad_modules "compressed module" "unexpected entry in --modules-dir"
echo x >"$WORK/bad/.hidden"
bad_modules "hidden entry" "unexpected entry in --modules-dir"
ln -s "$WORK/modules" "$WORK/modules-link"
reject "symlink modules directory" "--modules-dir is not a plain directory" \
    --arch "$NATIVE" --app-dir "$WORK/app" --modules-dir "$WORK/modules-link/"

# App inputs. Each case starts from a fresh copy without its "app" file.
bad_app() {
    reject "$1" "$2" --arch "$NATIVE" --app-dir "$WORK/app2" \
        --modules-dir "$WORK/modules"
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
reject "duplicate option" "duplicate option: --arch" \
    --arch "$NATIVE" --arch "$NATIVE" --app-dir "$WORK/app" \
    --modules-dir "$WORK/modules"
mkdir "$WORK/bridge"
reject "bridge on aarch64" "--bridge-dir is valid only with --arch x86_64" \
    --arch aarch64 --app-dir "$WORK/app" --modules-dir "$WORK/modules" \
    --bridge-dir "$WORK/bridge"
bad_bridge() {
    reject "$1" "$2" --arch x86_64 --app-dir "$WORK/app" \
        --modules-dir "$WORK/modules" --bridge-dir "$WORK/bridge"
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

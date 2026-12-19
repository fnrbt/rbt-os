#!/usr/bin/env bash
# Build a busybox initrd for a real-hardware trace guest (see README.md).
#   mk_initrd.sh OUT.cpio.gz PROFILE [KVER]
# PROFILE is a file in guest/ (e.g. guest/iwlwifi.profile) that sets
#   MODS   paths under $MOD_DIR/kernel (without .ko.zst), load order
#   FW     files under $FW_DIR (.zst is decompressed)
#   BINS   extra host binaries (their shared libraries are copied too)
#   GUEST  guest sequence script (in guest/), run as /bin/seq.sh by /init
set -euo pipefail
OUT="$1"; PROFILE="$2"
H="$(cd "$(dirname "$0")" && pwd)"
if [[ -n ${3:-} && -n ${B_PIN_DIR:-} && $3 != "${KVER:-}" ]]; then
    echo "kernel $3 differs from pinned kernel ${KVER:-}; set KVER before tools/build/b run" >&2
    exit 2
fi
KVER="${3:-${KVER:-$(uname -r)}}"
source "$H/../../scripts/hostfiles.sh"
_hf BUSYBOX /usr/bin/busybox
MODS=(); FW=(); BINS=(); GUEST=""
# shellcheck source=/dev/null
source "$PROFILE"
I="$(mktemp -d "${TMPDIR:-$H}/initrd.XXXXXX")"
trap 'rm -rf "$I"' EXIT
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,etc,lib/firmware,var/run}
cp "$BUSYBOX" "$I/bin/busybox"; ln -s busybox "$I/bin/sh"
for b in "${BINS[@]}"; do
    p="$(command -v "$b" || true)"; [[ -n "$p" ]] || { echo "missing binary $b" >&2; exit 2; }
    cp "$p" "$I/bin/"
    for lib in $(ldd "$p" | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
        mkdir -p "$I$(dirname "$lib")"; cp -L "$lib" "$I$lib"
    done
done
n=0
for m in "${MODS[@]}"; do
    f="$MOD_DIR/kernel/$m.ko.zst"
    [[ -r "$f" ]] || { echo "missing module $f" >&2; exit 2; }
    n=$((n + 1)); zstd -q -d -c "$f" >"$I/mods/$(printf %02d $n)-$(basename "$m").ko"
done
for f in "${FW[@]}"; do
    src="$FW_DIR/$f"; dst="$I/lib/firmware/$(basename "${f%.zst}")"
    if [[ "$f" == *.zst ]]; then zstd -q -d -c "$src" >"$dst"; else cp "$src" "$dst"; fi
done
cp "$H/guest/$GUEST" "$I/bin/seq.sh"
cat >"$I/init" <<'INIT'
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp; mount -t tmpfs tmpfs /var/run
# phase markers go to the serial port: the host timestamps them in the same
# trace stream as the device accesses (QEMU serial_write events)
# (also into dmesg, so guest printk times can be aligned with the trace clock)
mark() { echo "@@HWT $*" >/dev/ttyS0; echo "@@HWT $*" >/dev/kmsg; }
. /bin/seq.sh
mark end
echo "@@HWT dmesg-begin" >/dev/ttyS0
dmesg >/dev/ttyS0
echo "@@HWT dmesg-end" >/dev/ttyS0
sync; poweroff -f
INIT
chmod +x "$I/init" "$I/bin/seq.sh"
(cd "$I" && find . | cpio -o -H newc 2>/dev/null | gzip -1) >"$OUT"
echo "initrd $OUT ($(du -h "$OUT" | cut -f1)), $n modules"

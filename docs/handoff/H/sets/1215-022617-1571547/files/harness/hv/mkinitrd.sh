#!/usr/bin/env bash
# Track H: busybox initramfs for the VMM's Linux guest (newc cpio, gzip).
# Usage: mkinitrd.sh OUT.cpio.gz   (needs a static /usr/bin/busybox)
# /init prints HVLINUX-INIT-OK, dumps dmesg between markers, runs an
# interactive shell on the console (fed by opt/fsc/hv/input), then halts.
set -euo pipefail
OUT=$1
BB=${BUSYBOX:-/usr/bin/busybox}
file -L "$BB" | grep -q "statically linked" || { echo "mkinitrd: $BB is not static" >&2; exit 1; }
python3 -I - "$OUT" "$BB" <<'PY'
import sys, gzip, os, stat
out, bb = sys.argv[1], sys.argv[2]
init = r'''#!/bin/busybox sh
/bin/busybox --install -s /bin
export PATH=/bin
mount -t proc proc /proc
mount -t sysfs sys /sys
mount -t devtmpfs dev /dev 2>/dev/null
echo HVLINUX-INIT-OK
echo "HV-UNAME $(uname -r) cpus=$(grep -c ^processor /proc/cpuinfo)"
[ -x /hvtest.sh ] && /hvtest.sh
echo HV-DMESG-BEGIN
dmesg
echo HV-DMESG-END
if grep -q hvreboot /proc/cmdline && grep -q hvboot=1 /proc/cmdline; then echo HV-REBOOTING; reboot -f; fi
setsid sh -c 'exec sh -i </dev/ttyS0 >/dev/ttyS0 2>&1'
echo HV-SHELL-DONE
halt -f
'''
ents = []
ino = [1000]
def add(name, mode, data=b"", rdev=(0, 0)):
    ino[0] += 1
    ents.append((name, mode, data, rdev, ino[0]))
for d in ["bin", "dev", "proc", "sys", "tmp", "etc"]:
    add(d, stat.S_IFDIR | 0o755)
add("dev/console", stat.S_IFCHR | 0o600, rdev=(5, 1))
add("dev/ttyS0", stat.S_IFCHR | 0o600, rdev=(4, 64))
add("bin/busybox", stat.S_IFREG | 0o755, open(bb, "rb").read())
add("bin/sh", stat.S_IFLNK | 0o777, b"busybox")
add("init", stat.S_IFREG | 0o755, init.encode())
extra = os.environ.get("HV_TEST_SCRIPT")
if extra:
    add("hvtest.sh", stat.S_IFREG | 0o755, open(extra, "rb").read())
buf = bytearray()
def rec(name, mode, data, rdev, ino):
    nb = name.encode() + b"\0"
    hdr = "070701%08X%08X%08X%08X%08X%08X%08X%08X%08X%08X%08X%08X%08X" % (
        ino, mode, 0, 0, 1, 0, len(data), 0, 0, rdev[0], rdev[1], len(nb), 0)
    buf.extend(hdr.encode()); buf.extend(nb)
    while len(buf) % 4: buf.append(0)
    buf.extend(data)
    while len(buf) % 4: buf.append(0)
for e in ents: rec(*e)
rec("TRAILER!!!", 0, b"", (0, 0), 0)
with gzip.open(out, "wb", compresslevel=6) as f: f.write(buf)
PY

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
# hvboot=N (set by the VMM), hvreboot[=R]: reboot until boot R (default 2),
# hvsoak=S: S seconds of block/net/console I/O on the last boot
B=$(sed -n 's/.*hvboot=\([0-9]*\).*/\1/p' /proc/cmdline)
R=$(sed -n 's/.*hvreboot=\([0-9]*\).*/\1/p' /proc/cmdline)
[ -z "$R" ] && grep -q hvreboot /proc/cmdline && R=2
S=$(sed -n 's/.*hvsoak=\([0-9]*\).*/\1/p' /proc/cmdline)
if [ "${B:-1}" = 1 ]; then
  echo HV-DMESG-BEGIN
  dmesg
  echo HV-DMESG-END
fi
if [ -n "$R" ] && [ "${B:-1}" -lt "$R" ]; then echo "HV-REBOOTING from boot $B"; reboot -f; fi
hvsoak() {
  end=$(( $(cut -d. -f1 /proc/uptime) + $1 )); n=0; bad=0
  while [ $(cut -d. -f1 /proc/uptime) -lt $end ]; do
    n=$((n+1)); o=$((n % 32 * 64))
    dd if=/dev/urandom of=/tmp/s bs=4096 count=64 2>/dev/null
    dd if=/tmp/s of=/dev/vda bs=4096 seek=$o count=64 conv=fsync 2>/dev/null
    echo 3 > /proc/sys/vm/drop_caches
    dd if=/dev/vda of=/tmp/t bs=4096 skip=$o count=64 2>/dev/null
    cmp -s /tmp/s /tmp/t || bad=$((bad+1))
    ping -c 5 -i 0.2 -W 2 10.0.100.1 >/dev/null 2>&1 || bad=$((bad+1))
    echo "soak $n" > /dev/hvc0
    [ $((n % 20)) = 0 ] && echo "HV-SOAK-PROGRESS n=$n bad=$bad"
  done
  if [ $bad = 0 ]; then echo "HV-SOAK-OK n=$n"; else echo "HV-SOAK-FAIL n=$n bad=$bad"; fi
}
[ -n "$S" ] && hvsoak "$S"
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

#!/usr/bin/env bash
# Track H: busybox initramfs for the VMM's Linux guest (newc cpio, gzip).
# Usage: mkinitrd.sh OUT.cpio.gz   (needs a static busybox)
# /init reports online CPUs, runs the optional HV_TEST_SCRIPT,
# then reboots or runs an interactive shell on ttyS0 and halts.
# hvserial=ack enables the printk drain handshake used by hv_run.sh.
# HV_INIT_SCRIPT selects an independent init, used by the managed harness.
set -euo pipefail
OUT=$1
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
source "$ROOT/scripts/hostfiles.sh"
_hf BUSYBOX /usr/bin/busybox
file -Lb "$BUSYBOX" | grep -q "statically linked" || { echo "mkinitrd: $BUSYBOX is not static" >&2; exit 1; }
python3 -I - "$OUT" "$BUSYBOX" <<'PY'
import sys, gzip, os, stat
out, bb = sys.argv[1], sys.argv[2]
init = r'''#!/bin/busybox sh
fail() {
  echo "HV-INIT-FAIL $*"
  halt -f
  exit 1
}
/bin/busybox --install -s /bin || fail busybox
export PATH=/bin
mount -t proc proc /proc || fail proc
mount -t sysfs sys /sys || fail sysfs
mount -t devtmpfs dev /dev || fail devtmpfs
dmesg -n 8 || fail loglevel

# hvboot=N: current boot; hvreboot[=R]: last boot (bare option means 2);
# hvsoak=S: S seconds of block/net/console I/O on the last boot.
B=1 R=1 S= ACK=0
for opt in $(cat /proc/cmdline); do
  case "$opt" in
    hvboot=*) B=${opt#*=} ;;
    hvreboot) R=2 ;;
    hvreboot=*) R=${opt#*=} ;;
    hvsoak=*) S=${opt#*=} ;;
    hvserial=ack) ACK=1 ;;
  esac
done
# A tty write can be split into several 8250 FIFO refills, with the running
# printk console inserting an entire kernel record between two refills.
# Send userspace output through that same console, one printk record per
# line. Disable devkmsg's producer rate limit, not any kernel log output.
[ "$(cat /proc/sys/kernel/printk_devkmsg)" = on ] ||
  echo on >/proc/sys/kernel/printk_devkmsg || fail devkmsg
console_sync() {
  # /dev/kmsg commits records ahead of the serial consumer. The VMM
  # injects an empty line only after it has printed the sync record.
  printf '<6>HV-INIT: %s [hv-sync]\n' "$1" >/dev/kmsg || return 1
  IFS= read -r ack <&3 && [ -z "$ack" ]
}
console_drain() {
  if [ "$ACK" = 1 ]; then console_sync HV-CONSOLE-DRAIN || fail console-drain; fi
}
log_output() {
  count=0
  limit=${1:-0}
  while IFS= read -r line || [ -n "$line" ]; do
    printf '<6>HV-INIT: %s\n' "$line" || return 1
    if [ "$limit" -gt 0 ]; then
      count=$((count + 1))
      if [ "$count" -eq "$limit" ]; then
        console_sync HV-REPLAY-CHECKPOINT || return 1
        count=0
      fi
    fi
  done >/dev/kmsg
}
run_guest() {
  online=$(cat /sys/devices/system/cpu/online) || fail online-cpus
  echo HVLINUX-INIT-OK
  echo "HV-UNAME $(uname -r) cpus=$(grep -c ^processor /proc/cpuinfo)"
  echo "HV-ONLINE boot=$B cpulist=$online"
  if [ -x /pci-probe ]; then /pci-probe || fail pci-root; fi
  if [ -x /hvtest.sh ]; then
    set --
    if [ "$B" -ge "$R" ] && [ -n "$S" ]; then set -- "$S"; fi
    HV_BOOT=$B /hvtest.sh "$@" || fail virtio
  fi
  if [ -x /hv-msix ]; then /hv-msix || fail msix; fi
  if [ -x /hvtest-disk.sh ]; then /hvtest-disk.sh "$B" || fail persistent-disk; fi
  if [ -x /edu ]; then
    if [ "$B" = 1 ] && [ -x /wake ]; then
      # BME is already on. Check that the first DMA, intentional fault and
      # subsequent recovery all still work after the machine has gone idle.
      echo 'HV-COST id=0 idle-start'
      sleep 3
      echo 'HV-COST id=0 idle-end'
      wake=$(/wake) || fail 'timer wake'
      echo "HV-WAKE id=0 $wake"
    fi
    /edu || fail edu
  fi
}
replay_dmesg() {
  echo HV-DMESG-BEGIN
  cat /tmp/hv-dmesg || return 1
  echo HV-DMESG-END
}
run_shell() {
  echo HV-SHELL-START
  # Give the shell its own controlling terminal and a complete prompt record.
  prompt=$(printf '# \n.')
  PS1=${prompt%.} setsid sh -c 'exec sh -i </dev/ttyS0' || fail shell
  echo HV-SHELL-DONE
}
open_serial() {
  exec 3<>/dev/ttyS0
  stty -echo <&3 || fail tty
}
set -o pipefail
# Do not repeatedly reconfigure the receiver while printk is draining the
# boot backlog. Give ownership to the interactive shell only after that.
open_serial
# Snapshot the kernel log before the first prompt so replay cannot publish
# its own records or replay an earlier input request.
if [ "$B" = 1 ]; then dmesg >/tmp/hv-dmesg || fail dmesg; fi
# Clear the boot backlog before I/O tests: their serial start markers must
# be visible before their out-of-band virtio-console traffic arrives.
console_drain
run_guest 2>&1 | log_output || fail console
if [ "$B" = 1 ]; then
  # Give the guest console lock a chance to release between bursts. A
  # large replay can otherwise keep IRQs off for an entire watchdog period.
  replay_dmesg | log_output "$((ACK * 64))" || fail dmesg-replay
fi
if [ "$B" -lt "$R" ]; then
  printf '<6>HV-INIT: HV-REBOOTING from boot %s\n' "$B" >/dev/kmsg || fail console
  console_drain
  reboot -f
  fail reboot
fi
console_drain
exec 3>&-
run_shell 2>&1 | log_output || fail console
# Closing the shell's session hangs up its tty; open a fresh receiver for
# the final acknowledgment.
if [ "$ACK" = 1 ]; then
  open_serial
  console_drain
fi
halt -f
fail halt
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
if custom_init := os.environ.get("HV_INIT_SCRIPT"):
    with open(custom_init, "rb") as f:
        init = f.read()
else:
    init = init.encode()
add("init", stat.S_IFREG | 0o755, init)
if modules := os.environ.get("HV_MODULE_DIR"):
    with open(os.path.join(modules, "load"), "rb") as f:
        order = f.read()
    add("load", stat.S_IFREG | 0o644, order)
    for module in order.decode().splitlines():
        with open(os.path.join(modules, module), "rb") as f:
            add(module, stat.S_IFREG | 0o644, f.read())
for var, name in [("HV_TEST_SCRIPT", "hvtest.sh"), ("HV_DISK_TEST_SCRIPT", "hvtest-disk.sh"),
                  ("HV_EDU_PROBE", "edu"), ("HV_EGRESS_PEER", "hv-egress-peer"),
                  ("HV_PCI_PROBE", "pci-probe"), ("HV_MSI_PROBE", "hv-msix"),
                  ("HV_RESET_PROBE", "pci-reset"), ("HV_WAKE_PROBE", "wake"),
                  ("HV_AGENT13_BIN", "agent13"), ("HV_AGENT13_APP", "agent13-app"),
                  ("HV_LIFECYCLE_SCRIPT", "hv-lifecycle.sh")]:
    if extra := os.environ.get(var):
        with open(extra, "rb") as f:
            add(name, stat.S_IFREG | 0o755, f.read())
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

#!/bin/busybox sh
# The same initramfs boots on both machines. The NIC selects the identity;
# the disk must independently contain that identity before any write.
set -eu
/bin/busybox --install -s /bin
export PATH=/bin
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs dev /dev
fail() { printf '<3>HV-MANAGED-FAIL %s\n' "$*" >/dev/kmsg; while :; do sleep 60; done; }
dmesg -n 8
echo on >/proc/sys/kernel/printk_devkmsg
id= iface=
for tries in $(seq 1 30); do
  for path in /sys/class/net/*; do
    [ -f "$path/address" ] || continue
    case "$(cat "$path/address")" in
      52:54:00:12:34:56) id=0; iface=${path##*/} ;;
      52:54:00:12:34:57) id=1; iface=${path##*/} ;;
    esac
  done
  [ -n "$id" ] && [ -b /dev/vda ] && break
  sleep 1
done
[ -n "$id" ] && [ -b /dev/vda ] || fail 'NIC or disk missing'
[ "$(grep -c '^processor' /proc/cpuinfo)" = 2 ] || fail 'expected two CPUs'
read_disk() {
  dd if=/dev/vda of=/tmp/read bs=512 skip=8 count=1 iflag=direct status=none || return 1
  tr -d '\000' </tmp/read
}
current=$(read_disk) || fail 'disk read'
set -- $current
[ "$#" = 3 ] && [ "$1" = FSC-MANAGED ] || fail 'wrong disk format'
if [ "$2" != "$id" ]; then
  case " $(cat /proc/cmdline) " in
    *' hvcow=1 '*)
      [ "$2" = base ] && [ "$3" = 0 ] || fail "foreign COW signature id=$id value=$current"
      ;;
    *) fail "foreign disk signature id=$id value=$current" ;;
  esac
fi
case "$3" in ''|*[!0-9]*) fail 'invalid disk counter' ;; esac
seqno=$3
# Exercise the assigned network only; an on-link route ensures that the
# other guest's address would be reached if the backends were bridged.
subnet=$((100 + id)); peer=$((101 - id))
if [ -x /hvtest.sh ] && [ "$seqno" = 0 ]; then
  /hvtest.sh || fail 'parallel TCP test'
else
  ip link set "$iface" up || fail 'network link'
  ip addr add "10.0.$subnet.2/24" dev "$iface" || fail 'network address'
fi
ip route add "10.0.$peer.2/32" dev "$iface" || fail 'network route'
agent13=0
alpine=0
xorg=0
boot=0
for opt in $(cat /proc/cmdline); do
  case "$opt" in
    hvagent13=1) agent13=1 ;;
    hvalpine=1) alpine=1 ;;
    hvmanagedx=1) xorg=1 ;;
    hvboot=*) boot=${opt#*=} ;;
    hvnetprobe=1)
      ping -q -I "$iface" -c 2 -W 2 "10.0.$subnet.1" >/dev/null || fail 'assigned gateway unreachable'
      ;;
    hvpower=1)
      if [ "$id" = 1 ]; then
        button=
        for e in /sys/class/input/event*; do
          [ -r "$e/device/name" ] || continue
          if [ "$(cat "$e/device/name")" = 'Power Button' ]; then button=/dev/input/${e##*/}; break; fi
        done
        [ -c "$button" ] || fail 'ACPI power button missing'
        (
          while :; do
            # Read exactly one x86-64 input_event from the same open evdev fd.
            set -- $(dd bs=24 count=1 status=none | od -An -tu2 -j16 -N8)
            [ "$#" = 4 ] || exit 1
            if [ "$1:$2:$3:$4" = 1:116:1:0 ]; then touch /tmp/power; exit 0; fi
          done
        ) <"$button" &
      fi
      ;;
  esac
done
if [ "$xorg" = 1 ]; then
  case "$id:$boot" in 0:1|0:2|1:1) ;; *) fail 'unexpected Xorg guest or boot number' ;; esac
  # Keep the recovered guest alive for a new application transaction before
  # its first disk heartbeat allows the manager to destroy it.
  if [ "$boot" = 2 ]; then : >/run/desktop-held; fi
  ( /usr/bin/managed-x-start "$id" "$boot" || fail 'desktop session exited' ) &
fi
agent_pid=
if [ "$agent13" = 1 ]; then
  [ -x /agent13 ] && [ -x /agent13-app ] || fail 'agent13 payload missing'
  mkdir -p /run
  if [ "$xorg" = 1 ]; then
    until [ -e /run/desktop-ready ]; do sleep 0.2; done
  fi
  left=30
  while [ ! -c /dev/hvc0 ] && [ "$left" -gt 0 ]; do sleep 1; left=$((left - 1)); done
  [ -c /dev/hvc0 ] || fail 'agent13 hvc0 missing'
  /agent13 "$id" &
  agent_pid=$!
  if [ -x /usr/bin/agent13-oracle ]; then
    ( /usr/bin/agent13-oracle "$id" || fail 'desktop transfer oracle' ) &
  fi
fi
IFS= read -r boot_id </proc/sys/kernel/random/boot_id || fail 'Linux boot identity'
printf '<6>HV-MANAGED-READY id=%s cpus=2 counter=%s boot-id=%s\n' "$id" "$seqno" "$boot_id" >/dev/kmsg
[ ! -x /hv-lifecycle.sh ] || . /hv-lifecycle.sh
(
  if [ "$xorg" = 1 ]; then
    until [ -e /run/desktop-ready ]; do sleep 0.2; done
  fi
  while :; do
    printf '<6>HV-NET-PROBE id=%s\n' "$id" >/dev/kmsg
    if ping -c 2 -W 1 "10.0.$peer.2" >/dev/null 2>&1; then
      fail 'peer network reachable'
    fi
    printf '<6>HV-NET-ISOLATED id=%s\n' "$id" >/dev/kmsg
    sleep 1
  done
) &
# Each framebuffer gets a different full-frame color; the harness compares
# the native compositor scanout while both guests are alive and after teardown.
graphics=0
for opt in $(cat /proc/cmdline); do [ "$opt" != hvgraphics=1 ] || graphics=1; done
if [ "$graphics" = 1 ]; then
  while read -r mod; do
    grep -q "^${mod%.ko} " /proc/modules || insmod "/$mod" || fail "load $mod"
  done </load
  left=30
  while [ ! -c /dev/fb0 ] && [ "$left" -gt 0 ]; do sleep 1; left=$((left - 1)); done
  [ -c /dev/fb0 ] || fail 'framebuffer missing'
  [ "$(cat /sys/class/graphics/fb0/virtual_size)" = 400,300 ] || fail 'framebuffer size'
  [ "$(cat /sys/class/graphics/fb0/bits_per_pixel)" = 32 ] || fail 'framebuffer depth'
  [ "$(cat /sys/class/graphics/fb0/stride)" = 1600 ] || fail 'framebuffer stride'
  if [ "$id" = 0 ]; then b=39 g=67 r=233; else b=122 g=194 r=77; fi
  if [ "$alpine" = 1 ]; then
    mkdir /alpine
    mount -t ext4 /dev/vda1 /alpine || fail 'Alpine root'
    previous=$(chroot /alpine /bin/sh -ec '
      read release </etc/alpine-release
      case "$release" in 3.21.*) ;; *) exit 1 ;; esac
      file=/var/lib/fsc/desktop
      n=0
      if test -e "$file"; then
        read owner n <"$file"
        test "$owner" = "$1"
      fi
      echo "$1 $((n+1))" >"$file"
      echo "$n"
    ' sh "$id") || fail 'Alpine private state'
    printf '<6>HV-ALPINE guest=%s previous=%s\n' "$id" "$previous" >/dev/kmsg
    set -- chroot /alpine /bin/busybox awk
  else
    set -- awk
  fi
  "$@" -v b="$b" -v g="$g" -v r="$r" -v alpine="$alpine" -v count="${previous:-0}" 'BEGIN {
    p = sprintf("%c%c%c%c", b, g, r, 255)
    ink = sprintf("%c%c%c%c", 252, 250, 248, 255)
    for (x = 0; x < 400; x++) row = row p
    for (y = 0; y < 300; y++) {
      if (alpine && y >= 130 && y < 170) {
        line = ""
        for (x = 0; x < 400; x++)
          line = line ((x >= 30 && x < 30+30*(count+1) && x%30 < 20) ? ink : p)
        printf "%s", line
      } else printf "%s", row
    }
  }' >/tmp/frame || fail 'frame renderer'
  if [ "$alpine" = 1 ]; then umount /alpine || fail 'Alpine flush'; fi
  [ "$(wc -c </tmp/frame)" = 480000 ] || fail 'frame construction'
  # The text console's blinking cursor also writes to the DRM shadow.
  # Hide it before taking ownership of every pixel in the test frame.
  printf '\033[?25l' >/dev/tty1 || fail 'hide framebuffer cursor'
  dd if=/tmp/frame of=/dev/fb0 bs=480000 count=1 status=none || fail 'frame write'
  head -c 480000 /dev/fb0 | cmp - /tmp/frame || fail 'frame readback'
  printf '<6>HV-FB-WRITTEN id=%s\n' "$id" >/dev/kmsg
fi
while :; do
  if [ "$xorg" = 1 ]; then
    while [ -e /run/desktop-held ]; do sleep 0.2; done
  fi
  # Check the previous durable value before overwriting it. Readback alone
  # would miss a sibling write between heartbeats, including while paused.
  actual=$(read_disk) || fail 'disk pre-write read'
  [ "$actual" = "$current" ] || fail "disk changed id=$id expected=$current actual=$actual"
  # Keep both integer execution and durable block I/O in the heartbeat path.
  n=0; x=1
  while [ "$n" -lt 1000 ]; do x=$(( (x * 33 + n) % 65521 )); n=$((n + 1)); done
  seqno=$((seqno + 1))
  current="FSC-MANAGED $id $seqno"
  printf '%s\n' "$current" >/tmp/marker
  dd if=/tmp/marker of=/tmp/sector bs=512 count=1 conv=sync status=none || fail 'sector encode'
  dd if=/tmp/sector of=/dev/vda bs=512 seek=8 count=1 oflag=direct conv=notrunc,fsync status=none || fail 'disk write'
  actual=$(read_disk) || fail 'disk verify read'
  [ "$actual" = "$current" ] || fail 'disk verify mismatch'
  printf '<6>HV-HEARTBEAT %s\n' "$seqno" >/dev/kmsg
  if [ "$xorg" = 1 ]; then sleep 1; else sleep 0.5; fi
  if [ -n "$agent_pid" ]; then kill -0 "$agent_pid" 2>/dev/null || fail 'agent13 exited'; fi
  if [ -e /tmp/power ]; then
    if [ -n "$agent_pid" ]; then
      kill -TERM "$agent_pid" && wait "$agent_pid" || fail 'agent13 shutdown'
    fi
    printf '<6>HV-POWER-OFF\n' >/dev/kmsg
    sync
    poweroff -f
    fail 'poweroff returned'
  fi
done

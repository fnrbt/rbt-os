#!/bin/busybox sh
# Guest-side checks for the VMM's virtio devices (run by /init).
# Direct I/O makes the read reach the backend rather than the guest page cache.
blk_roundtrip() {
  local w="/tmp/${4}w" r="/tmp/${4}r"
  dd if=/dev/urandom of="$w" bs="$1" count="$2" iflag=fullblock status=none &&
    [ "$(wc -c <"$w")" -eq "$(($1 * $2))" ] &&
    dd if="$w" of=/dev/vda bs="$1" count="$2" seek="$3" oflag=direct conv=notrunc,fsync status=none &&
    dd if=/dev/vda of="$r" bs="$1" count="$2" skip="$3" iflag=direct status=none &&
    cmp -s "$w" "$r"
}

net_roundtrip() {
  ping -q -I eth0 -c "$1" -i "$2" -s "${3:-56}" -w 8 -W 2 "$gateway" >/tmp/ping 2>&1 &&
    grep -q "^$1 packets transmitted, $1 packets received," /tmp/ping
}

pci_bindings() (
  quiet=${1:-}
  irq=intx
  case " $(cat /proc/cmdline) " in
    *" pci=nomsi "*) ;;
    *) irq=msix ;;
  esac
  for pair in 01:1043 02:1042 03:1041; do
    bdf=0000:00:${pair%:*}.0
    p=/sys/bus/pci/devices/$bdf
    driver=$(readlink "$p/driver")
    device=$(cat "$p/device")
    if [ "${driver##*/}" != virtio-pci ] || [ "$device" != "0x${pair#*:}" ]; then
      echo "HV-VIRTIO-PCI-FAIL $bdf driver=${driver##*/} device=$device"
      return 1
    fi
    set -- "$p"/msi_irqs/*
    if [ "$irq" = msix ]; then
      [ -e "$1" ] && [ "$(cat "$1")" = msix ] || {
        echo "HV-VIRTIO-PCI-FAIL $bdf missing MSI-X"
        return 1
      }
    elif [ -e "$1" ]; then
      echo "HV-VIRTIO-PCI-FAIL $bdf unexpectedly uses MSI with pci=nomsi"
      return 1
    fi
    if [ "$quiet" != quiet ]; then echo "HV-VIRTIO-PCI $bdf device=$device irq=$irq"; fi
  done
)

pci_command_byte() {
  printf "\\$(printf '%03o' "$2")" | dd of="$1" bs=1 seek=4 conv=notrunc status=none
}

pci_dma_fence() {
  cfg=/sys/bus/pci/devices/0000:00:02.0/config
  cmd=$(od -An -j4 -N1 -tu1 "$cfg")
  [ -n "$cmd" ] && [ "$((cmd & 4))" -ne 0 ] || return 1
  pci_command_byte "$cfg" "$((cmd & ~4))" || return 1

  # This request must reach the block driver but not complete until the PCI
  # command is restored. Another function must still make progress meanwhile.
  dd if=/dev/vda of=/tmp/fenced bs=512 count=1 iflag=direct status=none &
  reader=$!
  tries=0
  inflight=0
  while [ "$tries" -lt 20 ]; do
    read -r inflight writes </sys/block/vda/inflight || break
    [ "$inflight" -eq 0 ] || break
    tries=$((tries + 1))
    sleep 0.05
  done
  blocked=0
  if [ "$inflight" -gt 0 ] && net_roundtrip 1 0.2 && [ ! -s /tmp/fenced ]; then
    read -r inflight writes </sys/block/vda/inflight && [ "$inflight" -gt 0 ] && blocked=1
  fi

  pci_command_byte "$cfg" "$cmd" &&
    wait "$reader" &&
    [ "$blocked" -eq 1 ] &&
    cmp -s /tmp/w /tmp/fenced
}

virtio_checks() {
  for d in /sys/bus/virtio/devices/virtio*; do
    [ -e "$d" ] || continue
    driver=$(readlink "$d/driver")
    echo "HV-VIRTIO ${d##*/} id=$(cat "$d/device") drv=${driver##*/}"
  done
  if [ ! -b /dev/vda ]; then echo HV-BLK-MISSING; return 1; fi
  echo "HV-BLK size=$(cat /sys/block/vda/size)"
  if blk_roundtrip 512 1 0; then echo HV-BLK-RW-OK; else echo HV-BLK-RW-FAIL; return 1; fi
  if [ ! -c /dev/hvc0 ]; then echo HV-HVC-MISSING; return 1; fi
  if echo "HVC-HELLO-FROM-GUEST boot=${HV_BOOT:-1}" >/dev/hvc0; then
    echo HV-HVC-WRITE-OK
  else
    echo HV-HVC-WRITE-FAIL
    return 1
  fi
  if [ ! -d /sys/class/net/eth0 ]; then echo HV-NET-MISSING; return 1; fi
  if ip link set lo up && ip link set eth0 up && ip addr add 10.0.100.2/24 dev eth0 &&
     net_roundtrip 3 0.2; then
    echo HV-PING-OK
  else
    echo HV-PING-FAIL
    [ ! -f /tmp/ping ] || cat /tmp/ping
    return 1
  fi
}

# The first sector still holds the random per-boot block test data. Check it
# from the BSP with the AP offline, then from a task bound to the restarted AP.
hotplug_io() {
  taskset "$1" dd if=/dev/vda of=/tmp/r bs=512 skip="$marker" count=1 iflag=direct status=none &&
    cmp -s /tmp/w /tmp/r || return 1
  disk=
  if [ -x /hvtest-disk.sh ]; then
    taskset "$1" /hvtest-disk.sh "$HV_BOOT" "$2" || return 1
    disk=" disk-boot=$HV_BOOT"
  fi
  echo "HV-HOTPLUG-$2 cpu=$cpu direct-read=ok$disk"
}

cpu_hotplug() (
  cpu=$1
  online=/sys/devices/system/cpu/cpu$cpu/online
  echo 0 >"$online" && [ "$(cat "$online")" = 0 ] &&
    hotplug_io 1 OFFLINE || return 1
  echo 1 >"$online" && [ "$(cat "$online")" = 1 ] &&
    hotplug_io "$(printf '%x' "$((1 << cpu))")" ONLINE
)

# Keep the disk busy across AP and network queue changes. Keep the final
# random payload for a fresh direct read through the reprobed driver.
pci_load() (
  n=0
  while [ ! -e /tmp/load-stop ]; do
    blk_roundtrip 4096 32 "$scratch" pci- || return 1
    n=$((n + 1))
    : >/tmp/load-ready
  done
  [ "$n" -ge 2 ] || return 1
  echo "HV-PCI-LOAD round=$round passes=$n bytes=131072"
)

wait_for_load() {
  while [ ! -e /tmp/load-ready ]; do
    kill -0 "$loader" 2>/dev/null || return 1
    sleep 0.01
  done
}

pci_live_io() {
  wait_for_load || return 1
  if [ -n "$ap" ]; then cpu_hotplug "$ap" || return 1; fi
  for stage in rx tx restore; do
    taskset "$mask" /pci-reset "$stage" && net_roundtrip 1 0.2 || return 1
    # Require another verified block completion with both rings shrunk.
    if [ "$stage" = tx ]; then
      rm -f /tmp/load-ready && wait_for_load || return 1
    fi
  done
}

# Use the last AP (just restarted when hvhotplug is set) for queue changes,
# FLR and post-rescan I/O. Never detach a disk still held by the load worker.
pci_reset_io() (
  cpu=$(( $(grep -c '^processor' /proc/cpuinfo) - 1 ))
  mask=$(printf '%x' "$((1 << cpu))")
  rm -f /tmp/load-ready /tmp/load-stop
  pci_load &
  loader=$!
  live=0
  pci_live_io && live=1
  : >/tmp/load-stop
  wait "$loader" && [ "$live" = 1 ] || return 1
  disk=$(readlink -f /sys/block/vda/device) || return 1
  p=${disk%/*}
  bdf=${p##*/}
  [ "$(cat "$p/device")" = 0x1042 ] &&
    echo "$bdf" >"$p/driver/unbind" &&
    [ ! -e /dev/vda ] || return 1
  # Linux waits for FLR completion. Require sibling RX progress inside that
  # syscall as well as every full-sized echo reply before the disk returns.
  net_roundtrip 32 0.01 1200 &
  sender=$!
  removed=0
  (cd "$p" && taskset "$mask" /pci-reset flr) &&
    echo 1 >"$p/remove" && [ ! -d "$p" ] && removed=1
  wait "$sender" && [ "$removed" = 1 ] &&
    net_roundtrip 1 0.2 &&
    echo 1 >/sys/bus/pci/rescan || return 1
  tries=0
  while [ ! -b /dev/vda ] && [ "$tries" -lt 40 ]; do
    sleep 0.05
    tries=$((tries + 1))
  done
  if [ "$pci" = 1 ]; then pci_bindings quiet || return 1; fi
  driver=$(readlink "$p/driver")
  [ "${driver##*/}" = virtio-pci ] &&
    taskset "$mask" dd if=/dev/vda of=/tmp/rescanned bs=4096 count=32 skip="$scratch" iflag=direct status=none &&
    cmp -s /tmp/pci-w /tmp/rescanned &&
    taskset "$mask" dd if=/dev/vda of=/tmp/rescanned bs=512 skip="$marker" count=1 iflag=direct status=none &&
    cmp -s /tmp/w /tmp/rescanned &&
    net_roundtrip 1 0.2 || return 1
  echo "HV-PCI-RESET-OK round=$round cpu=$cpu rescan=$bdf direct-read=ok ping=ok"
)

uptime_cs() {
  awk '{split($1, t, "."); print t[1]*100+t[2]}' /proc/uptime
}

hvsoak() (
  # Busy CPUs that do not need emulated I/O exits must still take timer IRQs.
  workers=
  trap 'for pid in $workers; do kill "$pid" 2>/dev/null || :; done; wait' EXIT
  target=$1
  cpus=$(awk '$1 == "LOC:" {for (i = 2; $i ~ /^[0-9]+$/; i++) n++} END {print n+0}' /proc/interrupts)
  if [ "$cpus" -eq 0 ]; then echo "HV-SOAK-FAIL no local timers"; return 1; fi
  awk '$1 == "LOC:" {print}' /proc/interrupts >/tmp/hv-local-ticks
  cpu=0
  while [ "$cpu" -lt "$cpus" ]; do
    taskset "$(printf '%x' "$((1 << cpu))")" awk 'BEGIN { while (1) {} }' &
    workers="$workers $!"
    cpu=$((cpu + 1))
  done
  start=$(uptime_cs)
  echo "HV-SOAK-BEGIN secs=$target"
  n=0; elapsed=0
  # Rotate 256 KiB ranges across the disk. Each pass must transfer every byte,
  # receive every ping reply and write a serial-numbered virtio console line.
  # Leave the first range to the per-boot check and the persistent marker.
  ranges=$(( $(cat /sys/block/vda/size) / 512 - 1 ))
  if [ "$ranges" -le 0 ]; then echo HV-SOAK-FAIL; return 1; fi
  while [ "$elapsed" -lt "$((100 * target))" ]; do
    n=$((n+1))
    if ! blk_roundtrip 4096 64 "$((((n - 1) % ranges + 1) * 64))" ||
       ! net_roundtrip 5 0.2 || ! echo "soak $n" >/dev/hvc0; then
      echo "HV-SOAK-FAIL n=$n"
      [ ! -f /tmp/ping ] || cat /tmp/ping
      return 1
    fi
    next=$(( $(uptime_cs) - start ))
    # A recovered stall must not turn into a passing soak just by consuming
    # the test duration. Allow the 8s ping deadline plus 7s for block/console.
    if [ "$((next - elapsed))" -gt 1500 ]; then
      echo "HV-SOAK-FAIL n=$n stalled_cs=$((next - elapsed))"
      return 1
    fi
    elapsed=$next
    [ $((n % 20)) -ne 0 ] || echo "HV-SOAK-PROGRESS n=$n bad=0"
  done
  for pid in $workers; do
    if ! kill -0 "$pid"; then echo "HV-SOAK-FAIL worker exited"; return 1; fi
  done
  if ! awk -v cpus="$cpus" '
      NR == 1 { for (i = 2; i <= cpus + 1; i++) before[i] = $i; next }
      $1 == "LOC:" {
        found = 1
        for (i = 2; i <= cpus + 1; i++) if ($i <= before[i]) exit 1
      }
      END { if (!found) exit 1 }
    ' /tmp/hv-local-ticks /proc/interrupts; then
    echo "HV-SOAK-FAIL local timer stalled"
    return 1
  fi
  echo "HV-SOAK-TIMERS cpus=$cpus"
  echo "HV-SOAK-OK n=$n elapsed_cs=$elapsed"
)

# Ordinary scratch sectors 128..383 are above the per-boot markers and
# below the soak ranges. Managed disks instead reserve 128 KiB at 7 MiB.
gateway=10.0.100.1 marker=0 scratch=16
if [ "${1:-}" = managed ]; then
  gateway=10.0.$((100 + $2)).1 marker=8 scratch=1792
  pci=0 ap=1 round=1
  dd if=/dev/vda of=/tmp/w bs=512 skip="$marker" count=1 iflag=direct status=none &&
    pci_reset_io || exit 1
  digest=$(sha256sum /tmp/pci-w) || exit 1
  echo "HV-PCI-DATA sha256=${digest%% *}"
  exit 0
fi

# On x86-64, Normal follows DMA32. Allocations in Normal prove that Linux
# used the e820 RAM above 4 GiB, not only that it parsed the range.
case " $(cat /proc/cmdline) " in
  *" hvramhigh=1 "*)
    if awk '$1 == "pgalloc_normal" && $2 > 0 { ok = 1 } END { exit !ok }' /proc/vmstat; then
      echo HV-HIGH-RAM-OK
    else
      echo HV-HIGH-RAM-FAIL
      exit 1
    fi ;;
esac
pci=0
case " $(cat /proc/cmdline) " in
  *" hvpci=1 "*) pci=1; pci_bindings || exit 1 ;;
esac
virtio_checks || exit 1
if [ "$pci" -eq 1 ]; then
  if pci_dma_fence; then
    echo HV-PCI-DMA-FENCE-OK
  else
    echo HV-PCI-DMA-FENCE-FAIL
    exit 1
  fi
fi
ap= rounds=1
for opt in $(cat /proc/cmdline); do
  case "$opt" in
    hvhotplug=*) ap=${opt#*=} ;;
    hvpcireset=*) rounds=${opt#*=} ;;
  esac
done
if [ -x /pci-reset ]; then
  round=1
  while [ "$round" -le "$rounds" ]; do
    pci_reset_io || { echo "HV-PCI-RESET-FAIL round=$round"; exit 1; }
    round=$((round + 1))
  done
  # Compare the last random payload against the raw image outside Linux.
  if [ -x /hvtest-disk.sh ] || [ "$pci" = 0 ]; then
    digest=$(sha256sum /tmp/pci-w) || exit 1
    echo "HV-PCI-DATA sha256=${digest%% *}"
  fi
elif [ -n "$ap" ]; then
  cpu_hotplug "$ap" || { echo HV-HOTPLUG-FAIL; exit 1; }
fi
if [ -n "${1:-}" ]; then hvsoak "$1"; fi

#!/usr/bin/env bash
# Compositor test (track J; gpu_drv.fs GPU_SURF_*, gfx.fs demo client).
# Boots the OS on the laptop seed with the compositor demo client switched on
# (fw_cfg opt/fsc/compdemo), runs accept_os.sh against the compositor golden
# (pixel-exact, 0 HWLINT, Linux reverse check), then checks every surface
# op's reply and the buf accounting: the GPU proc released exactly the bufs
# it no longer shows (replaced, destroyed, stale-sid hand-off) and holds
# the rest; no buf payload was copied.
set -uo pipefail
ROOT="${ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
export WORKDIR="${WORKDIR:-$ROOT/fakegpu/runs/compositor-$(date +%m%d-%H%M%S)-$$}"
export SEED_STATE="${SEED_STATE:-$ROOT/fakegpu/harness/reference/seed_laptop_edp_1920x1080.json}"
export GOLDEN="${GOLDEN:-$ROOT/fakegpu/harness/reference/os_compositor_laptop_edp_1920x1080.png}"
export FW_CFG="name=opt/fsc/compdemo,string=1"
export DONE_RE='compositor client done|KERNEL PANIC|\*\*\* system halted'
export DONE_GRACE="${DONE_GRACE:-3}"
export TIMEOUT="${TIMEOUT:-120}"
source "$(dirname "${BASH_SOURCE[0]}")/../scripts/timescale.sh" && ts_scale TIMEOUT   # load factor (b run B_TIME_SCALE)
"$ROOT/fakegpu/harness/accept_os.sh"
rc=$?
LOG="$WORKDIR/fsc-fakegpu-vfio-qemu.log"
fails=0
for want in \
    'compositor client: create A 320x200 at 120,140 -> 0' \
    'compositor client: present A blue -> 1' \
    'compositor client: present A green (replaces blue) -> 1' \
    'compositor client: create B 260x160 at 300,220 -> 1' \
    'compositor client: present B orange (over A) -> 1' \
    'compositor client: move A to 160,180 -> 1' \
    'compositor client: destroy B -> 1' \
    'compositor client: present to a stale sid -> 0' \
    'compositor client done: composes=6 bufs released by the GPU proc=3' \
    '\[BUF\] live=2 .* copied=0 bad=0 oob=0'; do
    grep -aq -- "$want" "$LOG" 2>/dev/null || { echo "FAIL: compositor log: missing /$want/"; fails=$((fails + 1)); }
done
if [[ $rc -eq 0 && $fails -eq 0 ]]; then echo "COMPOSITOR: PASS"; exit 0; fi
echo "COMPOSITOR: FAIL (accept_os rc=$rc, $fails log problem(s); workdir $WORKDIR)"
exit 1

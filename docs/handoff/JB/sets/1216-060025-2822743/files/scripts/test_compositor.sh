#!/usr/bin/env bash
# Compositor test (track J; gpu_drv.fs GPU_SURF_* / GPU_CONNECT, gfx.fs demo).
# Boots the OS on the laptop seed with the compositor demo switched on
# (fw_cfg opt/fsc/compdemo) and runs accept_os.sh against the compositor golden
# (pixel-exact, 0 HWLINT, Linux reverse check).  Then it checks the demo log:
#   - two clients, each on its own ring pair; client B exits without cleanup
#     and the GPU proc reaps it (its surface goes, its bufs are released);
#   - surface ownership: B cannot touch A's surface;
#   - buf accounting: exactly the bufs no longer shown were released, the
#     rest are held, nothing was copied;
#   - the kernel console is a surface the GPU proc draws from the log ring;
#   - putc hammer: 3 procs print 200 lines each while the clients present;
#     every line reaches the log (console drops, if the ring laps the GPU
#     proc, are reported; nothing but the GPU proc draws);
#   - latency: a probe proc's worst wait while all this runs stays under
#     LAT_MAX_US (default 20000; T's rule: no GPU-proc step longer than ~1 ms).
set -uo pipefail
ROOT="${ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
export WORKDIR="${WORKDIR:-$ROOT/fakegpu/runs/compositor-$(date +%m%d-%H%M%S)-$$}"
export SEED_STATE="${SEED_STATE:-$ROOT/fakegpu/harness/reference/seed_laptop_edp_1920x1080.json}"
export GOLDEN="${GOLDEN:-$ROOT/fakegpu/harness/reference/os_compositor_laptop_edp_1920x1080.png}"
export FW_CFG="name=opt/fsc/compdemo,string=1"
export DONE_RE='compositor client done|KERNEL PANIC|\*\*\* system halted'
export DONE_GRACE="${DONE_GRACE:-3}"
export TIMEOUT="${TIMEOUT:-200}"
LAT_MAX_US="${LAT_MAX_US:-20000}"
"$ROOT/fakegpu/harness/accept_os.sh"
rc=$?
LOG="$WORKDIR/fsc-fakegpu-vfio-qemu.log"
fails=0
for want in \
    '\[GPU-P\] console is surface 0 ' \
    'compositor client: A connect -> 0' \
    'compositor client: A create 320x200 at 120,140 -> 1' \
    'compositor client: A present blue -> 1' \
    'compositor client: A present green (replaces blue) -> 1' \
    'compositor client: B connect -> 1' \
    'compositor client: B create 260x160 at 300,220 -> 2' \
    'compositor client: B present orange (over A) -> 1' \
    "compositor client: B destroy A's surface (not its own) -> 0" \
    'compositor client: B present to a stale sid -> 0' \
    '\[GPU-P\] client 1 (pid [0-9]*) gone: surfaces destroyed, bufs released' \
    'compositor client: B reaped by the GPU proc -> 1' \
    'compositor client: A move to 160,180 -> 1' \
    'compositor client done: composes=[0-9]* bufs released by the GPU proc=3 clients connected=2 reaped=1' \
    'console: rendered by the GPU proc bytes=[0-9]* queued=[0-9]* drops=[0-9]*' \
    'putc hammer: procs done=3 of 3' \
    '\[BUF\] live=[0-9]* .* copied=0 bad=0 oob=0'; do
    grep -aq -- "$want" "$LOG" 2>/dev/null || { echo "FAIL: compositor log: missing /$want/"; fails=$((fails + 1)); }
done
# Not anchored at ^: another proc's raw putc (the ring-3 demo's A/B/C) can land
# just before a line until line-atomic logging lands; count distinct intact lines.
ham=$(tr -d '\r' < "$LOG" 2>/dev/null | grep -aoE '\[HAM\] proc [0-2] line [0-9]+$' | sort -u | wc -l)
if [[ "$ham" != 600 ]]; then echo "FAIL: putc hammer: $ham of 600 lines in the log"; fails=$((fails + 1))
else echo "putc hammer: 600 of 600 lines; $(grep -ao 'drops=[0-9]*' "$LOG" | tail -n 1) on the console"; fi
lat=$(grep -ao 'latency probe: worst wait=[0-9]*us' "$LOG" 2>/dev/null | tail -n 1 | sed 's/.*=//; s/us//')
if [[ -z "$lat" ]]; then echo "FAIL: no latency probe line"; fails=$((fails + 1))
elif (( lat > LAT_MAX_US )); then echo "FAIL: latency: worst wait ${lat}us > ${LAT_MAX_US}us"; fails=$((fails + 1))
else echo "latency: worst wait ${lat}us (limit ${LAT_MAX_US}us)"; fi
if [[ $rc -eq 0 && $fails -eq 0 ]]; then echo "COMPOSITOR: PASS"; exit 0; fi
echo "COMPOSITOR: FAIL (accept_os rc=$rc, $fails problem(s); workdir $WORKDIR)"
exit 1

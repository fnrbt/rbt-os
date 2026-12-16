#!/usr/bin/env bash
# test_os_gk.sh [adl-s|adl-p]: compositor GPU kernels (track G4) on the
# emulated Intel GT, end to end.
#  - accept_os.sh boots our OS (display takeover + demo scene + golden) with
#    fw_cfg opt/fsc/gktest: the GK-T self-test proc loads os/gkp_comp.fs into
#    J3's GT owner proc and runs every kernel over random surfaces / rects /
#    formats / linear+X tiling, comparing the whole destination BO against the
#    CPU reference os/gk_ref.fs (bit-exact; scale within +-1).
#  - HW_LINT=1: any HWLINT line fails (accept_os.sh).
#  - Reverse check: Linux i915 takes over the state the OS left (strict).
# Then: [GK-T] done with fail=0 and >= GK_MIN_PASS passes, and the model log
# shows rcs0 work.  Env: WORKDIR, GK_MIN_PASS (default 144 = 12 kernels x 12).
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
plat="${1:-adl-s}"
case "$plat" in
    adl-s) seed=seed_gop_1024x768.json ;;
    adl-p) seed=seed_laptop_edp_1920x1080.json ;;
    *) echo "usage: $0 [adl-s|adl-p]"; exit 2 ;;
esac
export WORKDIR="${WORKDIR:-$ROOT/fakegpu/runs/gk-$plat-$(date +%m%d-%H%M%S)-$$}"
mkdir -p "$WORKDIR"
export SEED_STATE="$ROOT/fakegpu/harness/reference/$seed"
export FW_CFG="name=opt/fsc/gktest,string=1"
export DONE_RE='\[GK-T\] done pass=|KERNEL PANIC|\*\*\* system halted'
export TIMEOUT="${TIMEOUT:-900}"
"$ROOT/fakegpu/harness/accept_os.sh" >"$WORKDIR/accept_os.out" 2>&1
arc=$?
grep -E '^(RESULT|FAIL|  linux)' "$WORKDIR/accept_os.out"
QLOG="$WORKDIR/fsc-fakegpu-vfio-qemu.log"
BLOG="$WORKDIR/fsc-fakegpu-vfio-backend.log"
grep -a '\[GK-T\]' "$QLOG" 2>/dev/null | tr -d '\r' >"$WORKDIR/gk.txt"
bad=0
(( arc == 0 )) || { echo "accept_os.sh failed (rc=$arc): takeover/golden/HWLINT/Linux reverse check"; bad=1; }
pass=$(sed -n 's/.*\[GK-T\] done pass=\([0-9]*\) fail=\([0-9]*\).*/\1/p' "$WORKDIR/gk.txt" | tail -1)
fail=$(sed -n 's/.*\[GK-T\] done pass=\([0-9]*\) fail=\([0-9]*\).*/\2/p' "$WORKDIR/gk.txt" | tail -1)
grep -a 'FAIL' "$WORKDIR/gk.txt" | head -10
grep -a 'max |diff|' "$WORKDIR/gk.txt"
[[ -n "$pass" ]] || { echo "GK-T self-test did not finish"; bad=1; }
(( ${fail:-1} == 0 )) || bad=1
(( ${pass:-0} >= ${GK_MIN_PASS:-144} )) || { echo "only ${pass:-0} kernel cases passed (want >= ${GK_MIN_PASS:-144})"; bad=1; }
cat "$BLOG" "$QLOG" 2>/dev/null | grep -aq "rcs0 ELSP load" || { echo "model log: no rcs0 activity"; bad=1; }
echo "rc=$bad" >"$WORKDIR/result-gk.txt"
if (( bad )); then echo "RESULT: FAIL gk $plat (pass=${pass:-0} fail=${fail:-?})"; exit 1; fi
echo "RESULT: PASS gk $plat: $pass kernel cases bit-exact vs CPU reference, HWLINT 0, Linux reverse strict PASS"

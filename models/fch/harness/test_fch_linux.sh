#!/usr/bin/env bash
# Claimed test (track AP): AMD FCH model judged by Linux, real DSDT interrupt
# layout ("separate": GPIO Level/ActiveLow, each AMDI0010 Edge/ActiveHigh on
# its own line).  Picasso profile (I2C2/I2C3) on q35, Cezanne profile
# (I2C0..2) on pc.  Each run: pinctrl-amd + i2c_designware + i2c-hid bound,
# per-device IRQ lines with the right trigger, 146 gesture frames reproduced,
# two controller unbind/bind cycles, clean dmesg, no model HWLINT.  On q35
# the PMC is on as well (AMD root complex, amd_pmc, two s2idle cycles; see
# test_fch_pmc.sh for Cezanne's SMU logging path).
set -u
ROOT=${ROOT:-$(pwd)}
rc=0
for run in picasso:q35 cezanne:pc; do
    prof=${run%%:*}; mach=${run##*:}
    W="$ROOT/models/gpu/runs/test-fch-$prof-$mach-$$"
    mkdir -p "${W%/*}"
    WORKDIR=$W bash "$ROOT/harness/multi/multi.sh" --require-all --mode linux --machine "$mach" "amdfch:$prof" > "$W.out" 2>&1
    r=$?
    echo "== $prof on $mach: $(grep -E 'amdfch' "$W.out" | grep -E 'PASS|FAIL|SKIP' | tail -1)"
    [ -f "$W/linux/amdfch/verdict.txt" ] && grep -E '^[a-z0-9-]+ +FAIL' "$W/linux/amdfch/verdict.txt" | cut -c1-300
    if [ $r != 0 ]; then rc=1; tail -5 "$W.out"; else rm -rf "$W" "$W.out"; fi
done
[ $rc = 0 ] && echo "PASS: fakefch AMD FCH (picasso q35 + cezanne pc, separate IRQ lines)"
exit $rc

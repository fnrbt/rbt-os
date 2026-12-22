#!/usr/bin/env bash
# Claimed test (track AP): amd_pmc on the Cezanne profile, judged by Linux.
# q35 (the alternate root complex identity, QEMU ABI draft 10), I2C0/I2C1
# (q35 has 3 free GSIs for separate lines), Zen guest CPU.  Checks: 00:00.0
# is 1022:1630; amd_pmc binds AMDI0006 through SMN; SMU 64.45.0 over the
# mailbox; two s2idle cycles (RTC wake) with the S0i3 residency reported in
# smu_fw_info and s0ix_stats, and suspend_stats when FADT enables those
# counters; LPS0 _DSM and SMU hint order; STB markers; clean dmesg; no
# model HWLINT. The touchpad
# checks of test_fch_linux.sh run too.
set -u
ROOT=${ROOT:-$(pwd)}
W="$ROOT/models/gpu/runs/test-fch-pmc-cezanne-$$"
mkdir -p "${W%/*}"
WORKDIR=$W bash "$ROOT/harness/multi/multi.sh" --require-all --mode linux --machine q35 "amdfch:cezanne,i2c=2,pmc" > "$W.out" 2>&1
rc=$?
echo "== cezanne+pmc on q35: $(grep -E 'amdfch' "$W.out" | grep -E 'PASS|FAIL|SKIP' | tail -1)"
[ -f "$W/linux/amdfch/verdict.txt" ] && grep -E '^(pmc-[a-z0-9-]+|[a-z0-9-]+ +FAIL)' "$W/linux/amdfch/verdict.txt" | cut -c1-300
if [ $rc != 0 ]; then tail -5 "$W.out"; else rm -rf "$W" "$W.out"; fi
[ $rc = 0 ] && echo "PASS: fakefch amd_pmc (cezanne, q35)"
exit $rc

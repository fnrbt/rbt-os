#!/usr/bin/env bash
# I226 OS gate (claimed wave test): builds the OS EFI from os/files.txt (igc
# driver + netdev + ndtest client; falls back to adding the igc files after
# os/tcp.fs and the igcBoot hook when an older list lacks them), then runs
# `multi.sh --mode os nic` on q35 and pc (-smp 1). Exit 0 = both PASS.
# --smp4: instead boot q35 and pc at -smp 4 (os_smp.sh: same checks plus the
# driver's TSO/RSS loopback self-test).
set -uo pipefail
SMP4=0; [[ "${1:-}" == --smp4 ]] && SMP4=1
ROOT=$(cd "$(dirname "$0")/../../.." && pwd)
cd "$ROOT"
OUT=$ROOT/fakenic/runs/os-gate$( (( SMP4 )) && echo -smp4)-$(date +%m%d-%H%M%S)-$$
mkdir -p "$OUT/tmp"
FSC=${FSC:-$ROOT/bin/Debug/net10.0/fsc}
SRC=${IGC_SRC:-$ROOT}   # dir holding os/igc.fs (dev: an overlay)
if [[ -r os/files.txt ]]; then
    mapfile -t F < <(grep -vE '^\s*(#|$)' os/files.txt)
else
    mapfile -t F < <(sed -n '/^OS_FILES=(/,/^)/p' scripts/run_fake_gpu_vfio_user.sh | sed '1d;$d' | tr -s ' \t' '\n' | grep .)
fi
A=()
have=0; for f in "${F[@]}"; do [[ $f == os/igc.fs ]] && have=1; done
for f in "${F[@]}"; do
    if [[ $f == os/kernel.fs ]] && ! grep -q '^igcBoot ()' os/kernel.fs; then
        python3 -I - os/kernel.fs "$OUT/kernel.fs" <<'PY'
import sys
s = open(sys.argv[1]).read()
k = "// --- Spawn the ring-3 isolated proc"
assert s.count(k) == 1, "kernel.fs hook anchor not found"
s = s.replace(k, "// --- Intel I225/I226 NIC (os/igc.fs) ---\nigcBoot ()\n\n" + k)
open(sys.argv[2], "w").write(s)
PY
        A+=("$OUT/kernel.fs")
    else
        A+=("$ROOT/$f")
    fi
    if [[ $f == os/tcp.fs && $have == 0 ]]; then
        A+=("$ROOT/fakenic/regs/igc_regs.fs" "$SRC/os/igc.fs")
    fi
done
# The tree's own list already builds the igc driver: use the build service's
# EFI (the gate's pin B_PIN_EFI, else `b path efi`, cached per content key)
# instead of a second private compile that queues behind every OS build.
PIN=""
if [[ $have == 1 && -z "${IGC_SRC:-}" ]] && grep -q '^igcBoot ()' os/kernel.fs; then
    PIN=${B_PIN_EFI:-}
    [[ -s "$PIN" ]] || PIN=$("$ROOT/tools/build/b" path efi 2> "$OUT/build.log" | tail -1)
fi
if [[ -s "$PIN" ]]; then
    echo "os_gate: using the build service's EFI ($PIN)"
    cp "$PIN" "$OUT/BOOTX64.EFI"
else
    echo "os_gate: building EFI ($FSC, ${#A[@]} files)"
    B=(); [[ -x "$ROOT/tools/build/b" ]] && B=("$ROOT/tools/build/b" slot --)   # host-wide build slot
    TMPDIR=$OUT/tmp "${B[@]}" "$FSC" --emit-pe "$OUT/BOOTX64.EFI" "${A[@]}" > "$OUT/build.log" 2>&1 || { tail -20 "$OUT/build.log"; echo "rc=1" > "$OUT/result.txt"; exit 1; }
fi
rc=0
for m in q35 pc; do
    if (( SMP4 )); then
        EFI=$OUT/BOOTX64.EFI MACHINE=$m SMP=4 WORK=$OUT/$m-smp4 bash fakenic/multi/nic/os_smp.sh > "$OUT/$m-smp4.log" 2>&1 || rc=1
        tail -12 "$OUT/$m-smp4.log"
        continue
    fi
    OS_EFI=$OUT/BOOTX64.EFI WORKDIR=$OUT/$m harness/multi/multi.sh --mode os --machine "$m" nic > "$OUT/$m.log" 2>&1
    r=$?
    tail -1 "$OUT/$m.log"
    grep -aE '\[I226\] link|\[ND[0-9]+:igc\] (dhcp lease|ping summary|tcp bulk|driver rx|TEST)|\[ND\] (summary|ALL PASS|FAIL)' "$OUT/$m/os/serial.log" 2>/dev/null
    (( r == 0 )) || rc=1
done
echo "rc=$rc" > "$OUT/result.txt"
# retention: a PASS keeps logs only
(( rc == 0 )) && rm -rf "$OUT/BOOTX64.EFI" "$OUT/tmp" "$OUT"/*/os/esp
exit $rc

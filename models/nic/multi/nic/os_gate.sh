#!/usr/bin/env bash
# I226 OS gate (claimed wave test): builds the OS EFI from os/files.txt (igc
# driver + netdev + ndtest client; falls back to adding the igc files after
# services/network/tcp.fs and the igcBoot hook when an older list lacks them), then runs
# `multi.sh --mode os nic` on q35 and pc (-smp 1). Exit 0 = both PASS.
# --smp4: instead boot q35 and pc at -smp 4 (os_smp.sh: same checks plus the
# driver's TSO/RSS loopback self-test).
set -uo pipefail
SMP4=0; [[ "${1:-}" == --smp4 ]] && SMP4=1
ROOT=$(cd "$(dirname "$0")/../../../.." && pwd)
cd "$ROOT"
OUT=$ROOT/models/nic/runs/os-gate$( (( SMP4 )) && echo -smp4)-$(date +%m%d-%H%M%S)-$$
mkdir -p "$OUT"
build_efi() {
    local list f have_igc=0 have_regs=0 hook=0 driver=drivers/network/igc.fs kernel=os/kernel.fs image
    local args=(path efi)
    list=$(bash scripts/os_files.sh) || return 1
    local -a files
    mapfile -t files <<<"$list"
    for f in "${files[@]}"; do
        case $f in
            drivers/network/igc.fs) have_igc=1 ;;
            models/nic/regs/igc_regs.fs) have_regs=1 ;;
        esac
    done
    grep -q '^igcBoot ()' os/kernel.fs && hook=1
    if [[ -n "${IGC_SRC:-}" ]]; then
        driver="${OUT#$ROOT/}/igc.fs"
        cp -- "$IGC_SRC/drivers/network/igc.fs" "$driver" || return 1
    fi
    if (( ! hook )); then
        kernel="${OUT#$ROOT/}/kernel.fs"
        python3 -I - os/kernel.fs "$kernel" <<'PY' || return 1
import sys
s = open(sys.argv[1]).read()
k = "// --- Spawn the ring-3 isolated proc"
assert s.count(k) == 1, "kernel.fs hook anchor not found"
s = s.replace(k, "// --- Intel I225/I226 NIC (drivers/network/igc.fs) ---\nigcBoot ()\n\n" + k)
open(sys.argv[2], "w").write(s)
PY
    fi
    if (( ! have_igc || ! hook )) || [[ -n "${IGC_SRC:-}" ]]; then
        for f in "${files[@]}"; do
            case $f in
                drivers/network/igc.fs) printf '%s\n' "$driver" ;;
                os/kernel.fs) printf '%s\n' "$kernel" ;;
                services/network/tcp.fs)
                    printf '%s\n' "$f"
                    if (( ! have_igc && ! have_regs )); then
                        printf '%s\n' models/nic/regs/igc_regs.fs "$driver"
                    fi ;;
                models/nic/regs/igc_regs.fs)
                    printf '%s\n' "$f"
                    if (( ! have_igc )); then printf '%s\n' "$driver"; fi ;;
                *) printf '%s\n' "$f" ;;
            esac
        done >"$OUT/files.txt" || return 1
        args+=(--files-from "$OUT/files.txt")
    elif [[ -n "${B_PIN_EFI:-}${B_PIN_EFI_COMPILER:-}" ]]; then
        [[ ${B_PIN_EFI_COMPILER:-} = rbt && -s ${B_PIN_EFI:-} ]] || {
            echo "Expected a pinned RBT EFI (B_PIN_EFI=${B_PIN_EFI:-unset}, B_PIN_EFI_COMPILER=${B_PIN_EFI_COMPILER:-unset})" >&2
            return 1
        }
        image=$B_PIN_EFI
    fi
    if [[ -z ${image:-} ]]; then
        image=$(tools/build/b "${args[@]}") || return 1
    fi
    cp "$image" "$OUT/BOOTX64.EFI" || return 1
    echo "os_gate: using RBT EFI ($image)"
}
if ! build_efi 2>"$OUT/build.log"; then
    tail -20 "$OUT/build.log" >&2
    echo "rc=1" >"$OUT/result.txt"
    exit 1
fi
rc=0
for m in q35 pc; do
    if (( SMP4 )); then
        EFI=$OUT/BOOTX64.EFI MACHINE=$m SMP=4 WORK=$OUT/$m-smp4 bash models/nic/multi/nic/os_smp.sh > "$OUT/$m-smp4.log" 2>&1 || rc=1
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
(( rc == 0 )) && rm -rf "$OUT"/{BOOTX64.EFI,files.txt,igc.fs,kernel.fs} "$OUT"/*/os/esp
exit $rc

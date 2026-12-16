#!/usr/bin/env bash
# SMP yield stress (regression test for the AP yield_ dispatch race, track M).
# Builds the OS with two extra procs that each call yield_ 200000 times
# (inserted after bootAPs), boots it headless on q35 -smp 4 and fails on any
# KERNEL PANIC within the run time. Each stress proc prints its count (and
# CPU, TSC per yield) every 10000 yields; both must reach MINN (20000) and
# they must have run on >= 2 CPUs. Exit 0 = no panic and progress.
# Env: SECS (60), SMP (4), MACHINE (q35), FSC, QEMU, SMPYS_OS (os/ source dir).
set -uo pipefail
R=${SMPYS_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}
source "$(dirname "${BASH_SOURCE[0]}")/hostfiles.sh"   # pinned OVMF (b run)
SECS=${SECS:-60}; N=${SMP:-4}; M=${MACHINE:-q35}
W=${SMPYS_DIR:-$R/.cache/smp_yield_stress/$$}
rm -rf "$W"; mkdir -p "$W/os" "$W/tmp" "$W/esp/EFI/BOOT"
trap 'rm -rf "$W/os" "$W/tmp" "$W/esp"' EXIT
export TMPDIR=$W/tmp
cp "${SMPYS_OS:-$R/os}"/*.fs "$W/os/"
python3 -I - "$W/os/kernel.fs" <<'PY'
import sys; p=sys.argv[1]; s=open(p).read()
k='bootAPs ()\n'
assert k in s, "anchor bootAPs () missing"
add = '''let mutable ysi = 0
while ysi < 2 do
    let k = ysi
    let _ = spawn (fun () ->
        let mutable j = 0
        let mutable t0 = cpuRdtsc ()
        while j < 200000 do
            yield_ ()
            j <- j + 1
            if j - (j / 10000) * 10000 = 0 then
                let t1 = cpuRdtsc ()
                putS "[YS] p="
                putd k
                putS " n="
                putd j
                putS " cpu="
                putd (getLapicId ())
                putS " tsc/yield="
                putd ((t1 - t0) / 10000)
                nl ()
                t0 <- t1
        putS "[YS] done\\n")
    ysi <- ysi + 1
'''
s=s.replace(k,k+add,1); open(p,'w').write(s)
PY
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
if [ -x "$R/scripts/os_files.sh" ] || [ -f "$R/scripts/os_files.sh" ]; then
    mapfile -t FILES < <(cd "$R" && bash "$R/scripts/os_files.sh")
elif [ -f "$R/os/files.txt" ]; then
    mapfile -t FILES < <(grep -vE '^\s*(#|$)' "$R/os/files.txt")
else
    mapfile -t FILES < <(sed -n '/^OS_FILES=(/,/^)/p' "$R/scripts/run_fake_gpu_vfio_user.sh" | grep -v '^OS_FILES=(\|^)' | tr ' ' '\n' | grep '\.fs$')
fi
(( ${#FILES[@]} > 0 )) || { echo "SMPYS FAIL no OS file list"; exit 1; }
ARGS=()
for f in "${FILES[@]}"; do case $f in os/*) ARGS+=("$W/$f");; *) ARGS+=("$R/$f");; esac; done
"$R/tools/build/b" slot -- "$FSC" --emit-pe "$W/esp/EFI/BOOT/BOOTX64.EFI" "${ARGS[@]}" > "$W/build.log" 2>&1 \
    || { tail -20 "$W/build.log"; echo "SMPYS FAIL build"; exit 1; }
Q=${QEMU:-$("$R/tools/build/b" path qemu | tail -1)}
DISK=(-drive if=none,id=esp,format=raw,file=fat:rw:$W/esp -device ide-hd,drive=esp,bus=ide.5)
[[ $M = pc ]] && DISK=(-drive format=raw,file=fat:rw:$W/esp)
: > "$W/serial.log"
rm -f "$W/vm.started"
# b vm may queue for a slot; the wrapper records B_VM_STARTED (slot granted)
# so the boot clock below starts then, not while queued.
"$R/tools/build/b" vm --weight "$N" --max $((SECS + 720)) -- bash -c 'echo "$B_VM_STARTED" > "$0"; shift 0; exec "$@"' "$W/vm.started" "$Q" -machine "$M" -m 1024 -smp "$N" \
    -vga none -net none -display none -serial "file:$W/serial.log" -no-reboot \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE" "${DISK[@]}" \
    2>"$W/qemu.stderr" & QP=$!
until [ -s "$W/vm.started" ] || ! kill -0 $QP 2>/dev/null; do sleep 2; done
# the clock starts once the APs are scheduling
t0=$SECONDS
until grep -aq '\[AP\] sched start' "$W/serial.log" || ! kill -0 $QP 2>/dev/null || (( SECONDS - t0 > 600 )); do sleep 2; done
t1=$SECONDS
until grep -aq 'PANIC:' "$W/serial.log" || ! kill -0 $QP 2>/dev/null || (( SECONDS - t1 > SECS )); do sleep 2; done
alive=0; kill -0 $QP 2>/dev/null && alive=1
kill $QP 2>/dev/null; wait $QP 2>/dev/null
aps=$(grep -ac '\[AP\] sched start' "$W/serial.log")
if grep -aq 'PANIC:' "$W/serial.log"; then
    grep -a -A8 'KERNEL PANIC' "$W/serial.log" | cut -c1-160
    echo "SMPYS FAIL panic after $((SECONDS - t1))s (aps=$aps) log=$W/serial.log"; exit 1
fi
MINN=${MINN:-20000}
prog_ok=1
for k in 0 1; do
    n=$(grep -aoE "\[YS\] p=$k n=[0-9]+" "$W/serial.log" | grep -oE '[0-9]+$' | sort -n | tail -1)
    echo "proc $k reached ${n:-0} yields"
    (( ${n:-0} >= MINN )) || prog_ok=0
done
cpus=$(grep -aoE '\[YS\] p=[01] n=[0-9]+ cpu=[0-9]+' "$W/serial.log" | grep -oE 'cpu=[0-9]+' | sort -u | wc -l)
echo "stress procs ran on $cpus distinct CPU(s); tsc/yield samples: $(grep -aoE 'tsc/yield=[0-9]+' "$W/serial.log" | head -4 | tr '\n' ' ')"
(( N > 1 && cpus < 2 )) && prog_ok=0
if (( prog_ok == 0 )); then tail -5 "$W/serial.log"; echo "SMPYS FAIL progress (min $MINN yields each, >=2 CPUs) log=$W/serial.log"; exit 1; fi
if (( aps < N - 1 || alive == 0 )); then
    tail -5 "$W/serial.log"; echo "SMPYS FAIL aps=$aps alive=$alive log=$W/serial.log"; exit 1
fi
echo "SMPYS PASS smp=$N ${SECS}s no panic (aps=$aps, done=$(grep -ac '\[YS\] done' "$W/serial.log"))"
rm -rf "$W"

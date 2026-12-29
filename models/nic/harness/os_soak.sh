#!/usr/bin/env bash
# fsc OS I226 soak: boot an OS EFI (drivers/network/igc.fs driver + harness/probes/ndtest.fs client) on the
# emulated I226, run back-to-back 1 MiB TCP connections both ways for SOAK_S
# guest seconds while the host flaps the link (QEMU set_link) every FLAP_EVERY
# seconds for FLAP_DOWN seconds, then verify every connection's data on the
# peer side (sha256 of the expected stream) and the guest's own verdict.
#   OS_EFI=... [MACHINE=q35|pc] [SMP=1] [SOAK_S=300] [FLAP_EVERY=60] [FLAP_DOWN=3]
#   [MSIX=0 -> model --no-msix] [IRQMAX=0|1|2 -> driver's highest irq mode:
#   0 = INTx via the ACPI _PRT, 1 = MSI, 2 = MSI-X] [WORKDIR=...]   models/nic/harness/os_soak.sh
set -uo pipefail
ROOT=${FSC_ROOT:-$(cd "$(dirname "$0")/../../.." && pwd)}
M=${MACHINE:-q35}; N=${SMP:-1}; SOAK=${SOAK_S:-300}
EVERY=${FLAP_EVERY:-60}; DOWN=${FLAP_DOWN:-3}
W=${WORKDIR:-$ROOT/models/nic/runs/os-soak-$M-smp$N-$(date +%m%d-%H%M%S)}
: "${OS_EFI:?set OS_EFI to an EFI built with drivers/network/igc.fs + services/network/netdev.fs + harness/probes/ndtest.fs}"
rm -rf "$W"; mkdir -p "$W/esp/EFI/BOOT"
cp "$OS_EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
Q=${QEMU:-$(cd "$ROOT" && tools/build/b path qemu 2>/dev/null | tail -1)}
[[ -x "$Q" ]] || Q=$ROOT/.cache/b/builds/qemu/current/prefix/bin/qemu-system-x86_64
SO=${MODEL_SO:-$(cd "$ROOT" && B_NATIVE=${B_NATIVE:-source} tools/build/b path native:models/nic/Native 2>/dev/null | tail -1)}
IRQ=(); [[ -n ${IRQMAX:-} ]] && IRQ=(-fw_cfg "name=opt/fsc/igc_irq,string=$IRQMAX")
# FAULT=1: the driver drops one interrupt unmask (watchdog self-test: expect
# "[I226] warn: lost interrupt" and TEST FAIL)
[[ -n ${FAULT:-} ]] && IRQ+=(-fw_cfg "name=opt/fsc/igc_fault,string=$FAULT")
ARGS=--hw-lint; [[ ${MSIX:-1} == 0 ]] && ARGS="--hw-lint --no-msix"
PORT=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])')
python3 -I "$ROOT/models/nic/harness/bulk_peer.py" "$PORT" "$W/bulk_peer.log" & PEER=$!
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF (b run)
MS="$(sock_dir "$W")/mon.sock"   # 108-byte socket path limit
FW=(-drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE")
DISK=(-drive if=none,id=esp,format=raw,file=fat:rw:$W/esp -device ide-hd,drive=esp,bus=ide.5)
[[ $M == pc ]] && DISK=(-drive format=raw,file=fat:rw:$W/esp)
# host-wide VM slot (weight = -smp), held until this shell exits
[[ -x "$ROOT/tools/build/b" ]] && "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --weight "$N" --max "$((SOAK + 600))" --tag "os_soak $W" || true
"$Q" -machine "$M" -m 1024 -smp "$N" -vga none -net none -display none \
   -serial "file:$W/serial.log" -monitor "unix:$MS,server=on,wait=off" -no-reboot "${FW[@]}" "${DISK[@]}" \
   -netdev user,id=n0 -device "fsc-pci-model,model=$SO,netdev=n0,mac=52:54:00:12:34:05,log=$W/model.log,addr=05.0,args=$ARGS" \
   -fw_cfg "name=opt/fsc/nd_port_igc,string=$PORT" -fw_cfg "name=opt/fsc/nd_soak,string=$SOAK" "${IRQ[@]}" 2>"$W/qemu.stderr" & QP=$!
mon() { python3 -I -c 'import socket,sys,time
s=socket.socket(socket.AF_UNIX); s.connect(sys.argv[1]); s.sendall((sys.argv[2]+"\n").encode()); time.sleep(0.3); s.close()' "$MS" "$1" 2>/dev/null; }
t0=$SECONDS; started=; flaps=0; next=0
done_re='\[ND\] (ALL PASS|FAIL)|KERNEL PANIC'
while kill -0 $QP 2>/dev/null; do
    grep -aqE "$done_re" "$W/serial.log" 2>/dev/null && break
    if [[ -z $started ]] && grep -aqE '\[ND[0-9]+:igc\] soak start' "$W/serial.log" 2>/dev/null; then
        started=$SECONDS; next=$((SECONDS + EVERY))
    fi
    if [[ -n $started ]] && (( SECONDS >= next )) && (( SECONDS - started < SOAK - EVERY / 2 )); then
        mon "set_link n0 off"; echo "$((SECONDS - t0))s link off" >> "$W/flaps.log"
        sleep "$DOWN"
        mon "set_link n0 on"; echo "$((SECONDS - t0))s link on" >> "$W/flaps.log"
        flaps=$((flaps + 1)); next=$((SECONDS + EVERY))
    fi
    (( SECONDS - t0 > SOAK + ${TMO_EXTRA:-240} )) && { echo "timeout" >> "$W/flaps.log"; break; }
    sleep 1
done
sleep 2; mon quit; sleep 1; kill $QP 2>/dev/null; wait $QP 2>/dev/null; kill $PEER 2>/dev/null
el=$((SECONDS - t0))
# verify: every peer connection got exactly the expected stream
python3 -I - "$W/bulk_peer.log" > "$W/peer-check.txt" <<'PY'
import hashlib, re, sys
memo = {}
def exp(n):
    if n not in memo:
        memo[n] = hashlib.sha256(bytes(((((i * 0x7E3779B1) >> 16) ^ (i >> 8)) & 0xFF) for i in range(n))).hexdigest()
    return memo[n]
ok = bad = err = 0
for l in open(sys.argv[1]):
    m = re.match(r"conn (\d+) len (\d+) recv_sha ([0-9a-f]+)", l)
    if m:
        if exp(int(m.group(2))) == m.group(3): ok += 1
        else: bad += 1; print("BAD", l.strip())
    elif " error " in l: err += 1; print("ERR", l.strip())
print(f"peer conns_ok={ok} bad={bad} errors={err}")
PY
grep -aE '\[I226\] (FAIL|warn|link)|\[ND[0-9]+:igc\] (soak|TEST|FAIL|warn|driver rx)' "$W/serial.log" | sort | uniq -c | sort -rn | head -12
tail -1 "$W/peer-check.txt"; cat "$W/flaps.log" 2>/dev/null | tr '\n' ' '; echo
tail -1 "$W/model.log"
v=FAIL
if grep -aqE '\[ND[0-9]+:igc\] TEST PASS' "$W/serial.log" && grep -q 'bad=0 errors=0' "$W/peer-check.txt" \
   && ! grep -aq 'KERNEL PANIC' "$W/serial.log" && ! grep -q 'lint=[1-9]' "$W/model.log"; then
    sd=$(grep -aoE 'soak done secs=[0-9]+ conns=[0-9]+ fails=0' "$W/serial.log")
    [[ -n $sd ]] && (( flaps >= 1 || EVERY >= SOAK )) && v=PASS
fi
echo "OS-SOAK $v machine=$M smp=$N soak=${SOAK}s flaps=$flaps host=${el}s $W"
echo "rc=$([[ $v == PASS ]] && echo 0 || echo 1)" > "$W/result.txt"
[[ $v == PASS ]] && rm -rf "$W/esp"
[[ $v == PASS ]]

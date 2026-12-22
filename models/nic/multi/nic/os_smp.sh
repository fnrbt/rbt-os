#!/usr/bin/env bash
# Boot an OS EFI with the emulated I226 at -smp N (multi.sh pins -smp 1) and
# judge the igc driver + netdev test client the way the nic hook does, plus
# the driver's TSO/RSS loopback self-test.  Used by os_gate.sh --smp4.
# Env: EFI (required), MACHINE (q35|pc, default q35), SMP (default 4),
#      WORK (run dir), TMO (seconds from VM start, default 180).
# Exit 0 = PASS.  WORK/result.txt records rc=N.
set -uo pipefail
ROOT=$(cd "$(dirname "$0")/../../../.." && pwd)
M=${MACHINE:-q35}; N=${SMP:-4}
W=${WORK:-$ROOT/models/nic/runs/os-smp-$M-$N-$(date +%m%d-%H%M%S)-$$}
rm -rf "$W"; mkdir -p "$W/esp/EFI/BOOT"
cp "$EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI" || { echo "os_smp: no EFI"; echo "rc=1" > "$W/result.txt"; exit 1; }
B=$ROOT/tools/build/b
Q=${QEMU:-$(cd "$ROOT" && "$B" path qemu 2>/dev/null | tail -1)}
SO=${MODEL_SO:-$(cd "$ROOT" && "$B" path native:models/nic/Native 2>/dev/null | tail -1)}
[[ -x "$Q" && -f "$SO" ]] || { echo "os_smp: qemu ($Q) or model ($SO) missing"; echo "rc=1" > "$W/result.txt"; exit 1; }
source "$ROOT/scripts/hostfiles.sh"
install -m 600 "$OVMF_VARS" "$W/vars.fd" || exit 1
PORT=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])')
python3 -I "$ROOT/models/nic/harness/bulk_peer.py" "$PORT" "$W/bulk_peer.log" & PEER=$!
FW=(-drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE" -drive if=pflash,format=raw,file="$W/vars.fd")
DISK=(-drive if=none,id=esp,format=raw,file=fat:rw:$W/esp -device ide-hd,drive=esp,bus=ide.5)
[[ $M = pc ]] && DISK=(-drive format=raw,file=fat:rw:$W/esp)
"$B" vm hold --pid $BASHPID --weight "$N" --max 900 --tag "igc os_smp $M $N" || true
"$Q" -machine "$M" -m 1024 -smp "$N" -vga none -net none -display none \
   -serial "file:$W/serial.log" -no-reboot "${FW[@]}" "${DISK[@]}" \
   -netdev user,id=n0 \
   -device "fsc-pci-model,model=$SO,netdev=n0,mac=52:54:00:12:34:05,log=$W/model.log,addr=05.0,args=--hw-lint" \
   -fw_cfg "name=opt/fsc/nd_port_igc,string=$PORT" -fw_cfg "name=opt/fsc/igc_selftest,string=1" \
   2> "$W/qemu.stderr" & QP=$!
t0=$SECONDS
until grep -aqE '\[ND\] (ALL PASS|FAIL)|KERNEL PANIC' "$W/serial.log" 2>/dev/null || (( SECONDS - t0 > ${TMO:-180} )); do
    if ! kill -0 "$QP" 2>/dev/null; then
        tail -10 "$W/qemu.stderr"
        break
    fi
    sleep 2
done
sleep 2; kill $QP 2>/dev/null; wait $QP 2>/dev/null; kill $PEER 2>/dev/null; wait $PEER 2>/dev/null
L=$W/serial.clean
tr -d '\r' < "$W/serial.log" > "$L"
fail=0
chk() { grep -aqE "$1" "$L" || { echo "FAIL: $2"; fail=1; }; }
chk '\[I226\] selftest tso ok segs=28 bytes=40000 rxq=4' "TSO/RSS loopback self-test"
chk '\[I226\] irq msix vectors=5 rxq=4' "not 4 RSS queues on MSI-X"
chk '\[I226\] link up 2500 Mbps full' "no 2500/full link"
chk '\[ND[0-9]+:igc\] ping summary 4/4' "ping"
chk '\[ND[0-9]+:igc\] driver rx=.* lost=0$' "driver stats / lost interrupts"
chk '\[ND[0-9]+:igc\] TEST PASS' "no TEST PASS"
chk '\[ND\] ALL PASS' "no ND ALL PASS (stall?)"
grep -aqE '\[I226\] (FAIL|warn)|\[ND[0-9]+:igc\] (FAIL|warn)|KERNEL PANIC' "$L" && { echo "FAIL: FAIL/warn/panic in the log"; fail=1; }
if [[ ! -s "$W/model.log" ]]; then echo "FAIL: no model log"; fail=1
elif grep -aq 'HWLINT' "$W/model.log"; then echo "FAIL: model HWLINT"; fail=1; fi
n=$(grep -aoE 'tcp bulk sent=[0-9]+' "$L" | grep -oE '[0-9]+$' | tail -1)
exp=$(python3 -I -c "import hashlib,sys;n=int(sys.argv[1]);print(hashlib.sha256(bytes(((((i*0x7E3779B1)>>16)^(i>>8))&0xFF) for i in range(n))).hexdigest())" "${n:-0}")
got=$(grep -oE 'recv_sha [0-9a-f]+' "$W/bulk_peer.log" 2>/dev/null | awk '{print $2}' | tail -1)
[[ -n "$n" && "$got" == "$exp" ]] || { echo "FAIL: peer sha ${got:-none}, expected $exp (sent=${n:-none})"; fail=1; }
grep -aE '\[I226\] (selftest|irq)|\[ND[0-9]+:igc\] (tcp bulk|driver rx|TEST)|\[ND\] (ALL|FAIL)' "$L"
echo "os_smp $M -smp $N: $( (( fail == 0 )) && echo PASS || echo FAIL ) $(tail -1 "$W/model.log" 2>/dev/null)"
echo "rc=$fail" > "$W/result.txt"
(( fail == 0 )) && rm -rf "$W/esp"
exit $fail

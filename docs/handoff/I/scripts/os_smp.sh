#!/usr/bin/env bash
# Boot the overlay EFI with the I226 model at -smp N (multi.sh pins -smp 1), wait for the
# test verdict, then verify the peer's sha. Env: SMP (4), MACHINE (q35), EFI.
set -uo pipefail
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackI
R=/home/dave/Dev/fsc
M=${MACHINE:-q35}; N=${SMP:-4}
W=$R/fakenic/runs/ossmp-$M-$N${RUN_TAG:+-$RUN_TAG}
rm -rf $W; mkdir -p $W/esp/EFI/BOOT
cp ${EFI:-$S/efi/BOOTX64.EFI} $W/esp/EFI/BOOT/BOOTX64.EFI
Q=${QEMU:-$(cd $R && tools/build/b path qemu 2>/dev/null | tail -1)}; [[ -x "$Q" ]] || Q=$(ls -t $R/.cache/b/builds/qemu/*/prefix/bin/qemu-system-x86_64 | head -1)
SO=$(cd $R && B_NATIVE=source tools/build/b path native:fakenic/Native 2>/dev/null | tail -1)
PORT=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])')
python3 -I $R/fakenic/harness/bulk_peer.py $PORT $W/bulk_peer.log & PEER=$!
FW=(-drive if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd)
DISK=(-drive if=none,id=esp,format=raw,file=fat:rw:$W/esp -device ide-hd,drive=esp,bus=ide.5)
[[ $M = pc ]] && DISK=(-drive format=raw,file=fat:rw:$W/esp)
[[ -x $R/tools/build/b ]] && $R/tools/build/b vm hold --pid $BASHPID --weight $N --max 900 --tag "os_smp $W" || true
$Q -machine $M -m 1024 -smp $N -vga none -net none -display none \
   -serial file:$W/serial.log -monitor unix:$W/mon.sock,server,nowait -no-reboot "${FW[@]}" \
   "${DISK[@]}" \
   -netdev user,id=n0 -device "fsc-pci-model,model=$SO,netdev=n0,mac=52:54:00:12:34:05,log=$W/model.log,addr=05.0,args=--hw-lint${MODEL_ARGS:+ $MODEL_ARGS}" \
   -fw_cfg name=opt/fsc/igc_port,string=$PORT -fw_cfg name=opt/fsc/nd_port_igc,string=$PORT ${FAULT:+-fw_cfg name=opt/fsc/igc_fault,string=$FAULT} ${SELFTEST:+-fw_cfg name=opt/fsc/igc_selftest,string=1} ${IRQMAX:+-fw_cfg name=opt/fsc/igc_irq,string=$IRQMAX} 2>$W/qemu.stderr & QP=$!
t0=$SECONDS
until grep -aqE '\[I226\] TEST (PASS|FAIL)|\[I226\] FAIL|\[ND\] (ALL PASS|FAIL)|KERNEL PANIC' $W/serial.log 2>/dev/null || (( SECONDS - t0 > ${TMO:-150} )); do sleep 2; done
if [[ -n "${MONDUMP:-}" ]] && ! grep -aqE '\[ND\] (ALL PASS|FAIL)' $W/serial.log; then
  python3 -I $S/mondump.py $W/mon.sock $W/mondump.txt $N
fi
sleep 2; kill $QP 2>/dev/null; wait $QP 2>/dev/null; kill $PEER 2>/dev/null
el=$((SECONDS - t0))
grep -aE "I226\]|ND[0-9]*:igc\]|\[ND\] " $W/serial.log | grep -v "ping 10" 
n=$(grep -aoE 'tcp bulk sent=[0-9]+' $W/serial.log | grep -oE '[0-9]+$')
exp=$(python3 -I -c "import hashlib,sys;n=int(sys.argv[1]);print(hashlib.sha256(bytes(((((i*0x7E3779B1)>>16)^(i>>8))&0xFF) for i in range(n))).hexdigest())" ${n:-0})
got=$(grep -oE 'recv_sha [0-9a-f]+' $W/bulk_peer.log | awk '{print $2}' | tail -1)
v=FAIL; [[ -n "$n" && "$got" == "$exp" ]] && grep -aqE '\[(I226|ND[0-9]+:igc)\] TEST PASS' $W/serial.log && v=PASS
echo "OSSMP $M smp=$N $v ${el}s sha_ok=$([[ "$got" == "$exp" ]] && echo 1 || echo 0) $(tail -1 $W/model.log)"
echo "rc=$([[ $v = PASS ]] && echo 0 || echo 1)" > $W/result.txt

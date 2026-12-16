#!/bin/bash
# boot an OS EFI under TCG with an AMD CPU model; print [CPU]/[TSC] lines
# usage: os_tcg_amd.sh EFI WORKDIR CPUMODEL [TIMEOUT]
EFI=$1; W=$2; CPU=$3; T=${4:-240}
ROOT=/home/dave/Dev/fsc
/home/dave/Dev/fsc/tools/build/b vm hold --pid $$ --mem 1024 --max $T --tag "AP os tcg $CPU" || true
mkdir -p $W/esp/EFI/BOOT; cp $EFI $W/esp/EFI/BOOT/BOOTX64.EFI; : > $W/serial.log
$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64 -accel tcg -cpu $CPU -machine q35 -m 1024 -smp 1 \
  -drive if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd \
  -drive format=raw,file=fat:rw:$W/esp -display none -vga none -monitor none -no-reboot -net none \
  -serial file:$W/serial.log 2>$W/qemu-stderr.log &
QP=$!
for i in $(seq $T); do grep -aq "\[fsc\] Ready\.\|PANIC" $W/serial.log && break; kill -0 $QP 2>/dev/null || break; sleep 1; done
sleep 3; kill $QP 2>/dev/null; wait $QP 2>/dev/null; rm -rf $W/esp
grep -a "\[CPU\]\|\[TSC\]\|Ready\.\|PANIC" $W/serial.log

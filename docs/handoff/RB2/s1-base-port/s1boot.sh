#!/bin/bash
# usage: s1boot.sh RUNDIR RBO... : build osimg (scratch tree), link RBOs (+ minirt unless RT=none), boot OVMF headless,
# look for the S1 banner on COM1.
set -u
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRB2
W=$1; shift
ROOT=/home/dave/Dev/fsc
TIMEOUT=${TIMEOUT:-60}
mkdir -p "$W"
fail() { echo "FAIL: $*"; exit 1; }
if [[ ! -f $S/osimg/art/bin/osimg/release/osimg.dll || -n ${REBUILD:-} ]]; then
  (cd $S/osimg/tree && dotnet build tools/osimg/osimg.fsproj -c Release --artifacts-path $S/osimg/art -nodeReuse:false > $W/osimg-build.log 2>&1) \
    || { grep -E "error" $W/osimg-build.log | sort -u | head; fail "osimg build"; }
fi
OSIMG=(dotnet $S/osimg/art/bin/osimg/release/osimg.dll)
MODS=("$@")
if [[ ${RT:-minirt} = minirt ]]; then "${OSIMG[@]}" gen-minirt $W/minirt.rbo > /dev/null || fail gen-minirt; MODS+=($W/minirt.rbo); fi
EFI=$W/esp/EFI/BOOT/BOOTX64.EFI; mkdir -p $(dirname $EFI)
"${OSIMG[@]}" link -o $EFI --map $W/s1.map "${MODS[@]}" || fail "osimg link"
QEMU=$($ROOT/tools/build/b path qemu 2>/dev/null | tail -1)
[[ -x $QEMU ]] || QEMU=$(command -v qemu-system-x86_64)
OVMF=/usr/share/OVMF/OVMF_CODE_4M.fd
$ROOT/tools/build/b vm hold --pid "$BASHPID" --mem 512 --max "$TIMEOUT" --tag "rb2-s1" || true
LOG=$W/serial.log; : > $LOG
"$QEMU" -machine q35 -m 256 -smp 1 -drive "if=pflash,format=raw,readonly=on,file=$OVMF" \
  -drive "format=raw,file=fat:rw:$W/esp" -display none -vga none -monitor none -no-reboot -net none \
  -serial "file:$LOG" 2> $W/qemu-stderr.log &
QP=$!
for ((i = 0; i < TIMEOUT * 2; i++)); do
  grep -aq "${EXPECT:-\[S1\] rbt kernel up}" $LOG && { sleep 1; break; }
  kill -0 $QP 2> /dev/null || break
  sleep 0.5
done
kill $QP 2> /dev/null; wait $QP 2> /dev/null
echo "--- COM1:"; tail -c 1500 $LOG | tr -d '\r'
grep -aq "${EXPECT:-\[S1\] rbt kernel up}" $LOG && echo "PASS: S1 banner on COM1" || fail "no banner (run dir $W)"

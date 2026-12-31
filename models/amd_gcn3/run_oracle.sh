#!/usr/bin/env bash
# Linux oracle probe for the fakeamdgcn3 AMD Radeon R9 M395X (1002:6938, gfx802 Tonga) model.
# Boots a busybox initrd guest attached to `fsc-pci-model` loading
# models/amd_gcn3/Native/out/libfakeamdgcn3.so, executes oracle_guest.sh, and judges
# serial.log + dmesg with oracle_verdict.py.
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../.." && pwd)"
export TMPDIR="${TMPDIR:-/srv/rbt/dev/tmp}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

source "$ROOT/scripts/hostfiles.sh"
NAME="${NAME:-amdgcn3-$$}"
MACHINE="${MACHINE:-q35}"
SMP="${SMP:-2}"
ICOUNT="${ICOUNT-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=""
TESTS="${TESTS:-pci bars mmio}"
TIMEOUT="${TIMEOUT:-300}"
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
MODEL_SO="${MODEL_SO:-$H/Native/out/libfakeamdgcn3.so}"
QEMU="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
W="${WORKDIR:-$H/runs/$NAME}"
mkdir -p "$W" && find "$W" -mindepth 1 -maxdepth 1 ! -name 'pins.*' -exec rm -rf {} +
W="$(cd "$W" && pwd)"
LOG="$W/serial.log"
MON="$(sock_dir "$W")/monitor.sock"

DEVPROPS="model=$W/model.so,log=$W/model.log,addr=05.0,id=gpu0"
FW=()
if [[ "$MACHINE" = q35 ]]; then
    FW=(-bios "$OVMF_FD")
fi
ARGS="${MODEL_ARGS:-}"
if [[ -n "$ARGS" ]]; then
    DEVPROPS="$DEVPROPS,args=$ARGS"
fi
ICARGS=(); [[ -n "$ICOUNT" ]] && ICARGS=(-icount "$ICOUNT")
KC="${VMLINUZ:-/boot/vmlinuz-$KVER}"

CMD=("$QEMU" -machine "$MACHINE" -accel tcg "${ICARGS[@]}" "${FW[@]}" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=7 log_buf_len=8M panic=-1 rdinit=/init ${APPEND:-}"
     -device "fsc-pci-model,$DEVPROPS"
     -smp "$SMP" -m 1024 -vga none -display none -serial stdio -no-reboot
     -monitor "unix:$MON,server=on,wait=off")

if [[ "${DRY_RUN:-0}" = 1 ]]; then
    printf '%q ' "${CMD[@]}"; echo
    exit 0
fi

[[ -r "$KC" ]] || { echo "unreadable Linux kernel: $KC" >&2; exit 3; }
[[ -r "$MODEL_SO" ]] || { echo "model .so missing: $MODEL_SO (run dotnet publish models/amd_gcn3/Native)" >&2; exit 3; }
cp "$MODEL_SO" "$W/model.so"

I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,run,etc}
cp "${BUSYBOX:-/usr/bin/busybox}" "$I/bin/busybox"
ln -s busybox "$I/bin/sh"
cp "$H/oracle_guest.sh" "$I/bin/oracle_guest.sh"
cat >"$I/init" <<EOF
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
mount -t tmpfs tmpfs /tmp; mount -t tmpfs tmpfs /run
echo "[amd_gcn3] start \$(uname -r)"
TESTS="$TESTS" sh /bin/oracle_guest.sh
echo "[probe] dmesg-begin"
dmesg -r
echo "[probe] dmesg-end"
sleep 1
echo b >/proc/sysrq-trigger
sleep 30
EOF
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz")
rm -rf "$I"

printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
start=$(date +%s.%N)
: >"$LOG"
"$ROOT/tools/build/b" vm --max "$TIMEOUT" --tag "fakeamdgcn3 $NAME" -- "${CMD[@]}" </dev/null >"$LOG" 2>"$W/qemu.stderr"
qrc=$?
end=$(date +%s.%N)
elapsed=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')
echo "workdir=$W machine=$MACHINE smp=$SMP icount=${ICOUNT:-off} qemu_rc=$qrc elapsed=${elapsed}s"
python3 -I "$H/oracle_verdict.py" "$W" --tests "$TESTS" --json "$W/verdict.json" | tee "$W/verdict.txt"
rc=${PIPESTATUS[0]}
echo "RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME, ${elapsed}s)"
echo "rc=$rc elapsed=$elapsed" >"$W/result.txt"
rm -f "$W/initrd.cpio.gz" "$W/model.so" "$MON"
exit $rc

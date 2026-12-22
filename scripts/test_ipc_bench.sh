#!/usr/bin/env bash
# Boot the native RBT EFI under KVM on two guest cores; measurements are report-only.
# B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_ipc_bench.sh
# Or supply OS_EFI and QEMU_BIN. --check-log validates an existing native log.
set -euo pipefail
export LC_ALL=C

check_log() {
    awk '
        { sub(/\r$/, "") }
        /PANIC:|KERNEL PANIC|\[PANIC\]|\*\*\* system halted/ {bad=1}
        $0 == "[IPC-BENCH] PASS" { if (n != 6 || ++pass != 1) bad=1; next }
        /\[IPC-BENCH\]/ {
            i=n++
            phase=i%3
            mode=(phase==0 ? "word" : phase==1 ? "grant" : "copy")
            checksum=(phase==0 ? "0x00000820" : "0x67609973")
            if (i>=6 || pass || NF!=9 || $1!="[IPC-BENCH]" || $2!=mode ||
                $3!="from=0" || $4!=(i<3 ? "to=0" : "to=1") || $5!="roundtrips=64" ||
                $6!=(phase==0 ? "payload_bytes=4" : "payload_bytes=4096") ||
                $7!~/^elapsed_tsc_ticks=[0-9]+$/ || $8!~/^elapsed_ns=[0-9]+$/ ||
                $9!=("checksum=" checksum)) bad=1
            else rows[i]=$0
        }
        END {
            if (bad || n!=6 || pass!=1) exit 1
            for (i=0; i<n; i++) print rows[i]
            print "[IPC-BENCH] PASS"
        }' "$1"
}

fail() { echo "FAIL: $*" >&2; exit 1; }
if [[ $# == 2 && $1 == --check-log ]]; then
    check_log "$2" || fail "invalid native IPC witness: $2"
    exit 0
fi
[[ $# == 0 ]] || fail "usage: $0 [--check-log SERIAL_LOG]"

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
if [[ -z ${OS_EFI:-} && ${B_PIN_EFI_COMPILER:-} != rbt ]]; then
    fail 'require a native RBT EFI pin or OS_EFI'
fi
efi=${OS_EFI:-${B_PIN_EFI:-}}
[[ -s $efi ]] || fail "native EFI missing: $efi"
[[ -r /dev/kvm && -w /dev/kvm ]] || fail 'KVM required for IPC samples (/dev/kvm not accessible)'
qemu=${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
limit=${TIMEOUT:-90}
[[ $limit =~ ^[1-9][0-9]*$ ]] || fail 'TIMEOUT must be a positive integer (seconds)'
scratch=${WORKDIR:-$root/.cache}
mkdir -p "$scratch"
work=$(mktemp -d "$(realpath "$scratch")/ipc-bench.XXXXXX")
source "$root/scripts/hostfiles.sh"
mkdir -p "$work/esp/EFI/BOOT"
cp "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
"$root/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 2 --mem 1024 --max "$limit" --tag ipc-bench

log=$work/serial.log
exec {serial}< <(exec "$qemu" -enable-kvm -cpu host -machine q35 -m 1024 -smp 2,sockets=1,cores=2,threads=1 \
    -display none -vga none -monitor none -no-reboot -net none -serial stdio \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$work/esp" \
    -fw_cfg name=opt/fsc/ipc-bench,string=1 2>"$work/qemu.log")
pid=$!
stop_vm() { kill "$pid" 2>/dev/null || :; wait "$pid" 2>/dev/null || :; }
trap stop_vm EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
: > "$log"
end=$((SECONDS + limit))
while (( (remaining = end - SECONDS) > 0 )) && IFS= read -r -t "$remaining" -u "$serial" line; do
    line=${line//$'\r'/}
    printf '%s\n' "$line" >> "$log"
    case "$line" in
        *'KERNEL PANIC'*|*'PANIC:'*|*'[PANIC]'*|*'*** system halted'*|'[IPC-BENCH] PASS') break ;;
    esac
done
if ! check_log "$log"; then
    tail -40 "$log" "$work/qemu.log" >&2
    fail "native IPC witness (logs: $work)"
fi
printf 'Native RBT IPC witness: %s\n' "$log"

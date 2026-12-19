#!/usr/bin/env bash
set -euo pipefail
R=$(cd "$(dirname "$0")/.." && pwd)
source "$R/scripts/hostfiles.sh"
source "$R/scripts/rbt_stress_efi.sh"
: "${ACPI_PORT_DIR:?set ACPI_PORT_DIR to a private evidence directory}"
W=$ACPI_PORT_DIR
mkdir -p "$W/tmp" "$W/esp/EFI/BOOT"
trap 'rm -rf "$W/src" "$W/tmp" "$W/esp"' EXIT
export TMPDIR=$W/tmp
rbt_stress_efi "$R" "$W" "$R/os" scripts/rbt_acpi_ports_check.fs \
    '        let ports = [| rtlProvider; igcProvider; buttonsProvider; ecProvider; consoleProvider |]' \
    '        let ports = RbtAcpiPortsCheck.extend ports' >"$W/build.log" 2>&1 \
    || { tail -30 "$W/build.log"; exit 1; }
Q=${QEMU_BIN:-$("$R/tools/build/b" path qemu | tail -1)}
: > "$W/serial.log"
rm -f "$W/vm.started"
"$R/tools/build/b" vm --weight 1 --max 165 -- bash -c 'printf "%s\n" "$B_VM_STARTED" > "$0"; exec "${@:1}"' "$W/vm.started" \
    "$Q" -machine q35 -m 1024 -smp 1 -vga none -net none -display none \
    -serial "file:$W/serial.log" -no-reboot \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE" \
    -drive if=none,id=esp,format=raw,file=fat:rw:$W/esp -device ide-hd,drive=esp,bus=ide.5 \
    2>"$W/qemu.stderr" &
qp=$!
while [[ ! -s $W/vm.started ]] && kill -0 "$qp" 2>/dev/null; do sleep 1; done
t0=$SECONDS
while kill -0 "$qp" 2>/dev/null && (( SECONDS - t0 < 90 )); do
    if grep -aqE "$stress_panic" "$W/serial.log"; then break; fi
    if grep -aqF '[ACPI-PORT] PASS' "$W/serial.log" && grep -aqF '[KEYS] platform buttons:' "$W/serial.log"; then break; fi
    sleep 1
done
kill "$qp" 2>/dev/null || true
wait "$qp" 2>/dev/null || true
if grep -aqE "$stress_panic" "$W/serial.log" ||
   ! grep -aqF '[acpi] service ready' "$W/serial.log" ||
   ! grep -aqF '[KEYS] platform buttons:' "$W/serial.log" ||
   ! grep -aqF '[ACPI-PORT] PASS absent independent foreign denied abandoned' "$W/serial.log"; then
    echo "ACPI port check failed; see $W/serial.log and $W/qemu.stderr" >&2
    exit 1
fi
grep -aF '[ACPI-PORT] PASS' "$W/serial.log"

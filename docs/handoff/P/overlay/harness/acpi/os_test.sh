#!/bin/bash
# harness/acpi/os_test.sh [q35|pc ...]: boot the OS with the ACPI service
# (os/acpi_*.fs) and compare its namespace device list with Linux's
# /sys/bus/acpi (multi hook harness/multi/devices/acpi: path, _HID, _STA).
# Until the files are in the OS build list, this builds a private EFI: the
# list (os/files.txt, else OS_FILES of scripts/run_fake_gpu_vfio_user.sh) plus
# os/acpi_client.fs after os/proc.fs and the service files before
# os/kernel.fs, with a kernel.fs copy that calls acpiStart () if needed.
# ACPI_DEVS="acpi ec": the multi devices for the comparison (default "acpi
# nvme"); with track T's ec model the battery/AC lines are checked too.
set -u
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
cd "$ROOT"
W=${WORKDIR:-$ROOT/fakegpu/runs/acpi-os-$$}
mkdir -p "$W"
machines=("$@"); [ ${#machines[@]} -gt 0 ] || machines=(q35 pc)
if [ -f os/files.txt ]; then
    mapfile -t base < <(sed 's/#.*//' os/files.txt | tr -s ' \t' '\n' | grep .)
else
    mapfile -t base < <(sed -n '/^OS_FILES=(/,/^)/p' scripts/run_fake_gpu_vfio_user.sh | sed '1d;$d' | tr -s ' \t' '\n' | grep .)
fi
svc=(os/acpi_plat_os.fs os/acpi_obj.fs os/acpi_field.fs os/acpi_aml.fs os/acpi_res.fs os/acpi_init.fs os/acpi_dump.fs os/acpi_svc.fs)
has() { local x; for x in "${base[@]}"; do [ "$x" = "$1" ] && return 0; done; return 1; }
files=()
for f in "${base[@]}"; do
    if [ "$f" = os/kernel.fs ]; then
        for s in "${svc[@]}"; do has "$s" || files+=("$s"); done
        if grep -q '^acpiStart ()' os/kernel.fs && [ -z "${ACPI_POWEROFF_TEST:-}" ]; then files+=(os/kernel.fs)
        else
            hook="acpiStart ()"
            grep -q '^acpiStart ()' os/kernel.fs && hook=""
            # ACPI_POWEROFF_TEST=1: quiesce clients + poweroff through the service
            [ -n "${ACPI_POWEROFF_TEST:-}" ] && hook="$hook
$(cat "$ROOT/harness/acpi/poweroff_hook.fs")"
            awk -v h="$hook" '/^\/\/ --- PS\/2 keyboard/ && !d { print h "\n"; d = 1 } { print }' os/kernel.fs > "$W/kernel.fs"
            grep -q 'acpiStart ()' "$W/kernel.fs" || { echo "acpi os_test: no hook point in os/kernel.fs"; exit 1; }
            files+=("$W/kernel.fs")
        fi
    else
        files+=("$f")
        if [ "$f" = os/proc.fs ] && ! has os/acpi_client.fs; then files+=(os/acpi_client.fs); fi
    fi
done
printf '%s\n' "${files[@]}" > "$W/files.txt"
FSC=${FSC:-$(tools/build/b path fsc 2>/dev/null | tail -1)}
[ -x "$FSC" ] || { echo "acpi os_test: no fsc"; exit 1; }
mkdir -p "$W/tmp"
if ! TMPDIR="$W/tmp" tools/build/b slot --pe -- "$FSC" --emit-pe "$W/BOOTX64.EFI" "${files[@]}" > "$W/efi-build.log" 2>&1 \
   || [ ! -s "$W/BOOTX64.EFI" ]; then
    echo "acpi os_test: EFI build failed (see $W/efi-build.log)"; tail -5 "$W/efi-build.log"; exit 1
fi
rm -rf "$W/tmp"
rc=0
for m in "${machines[@]}"; do
    if [ -n "${ACPI_POWEROFF_TEST:-}" ]; then
        # the OS must power itself off via _PTS/_S5 + PM1 (QEMU exits)
        OS_EFI="$W/BOOTX64.EFI" WORKDIR="$W/multi-$m" harness/multi/multi.sh --mode os --machine "$m" acpi > "$W/multi-$m.log" 2>&1
        L="$W/multi-$m/os/serial.log"
        # order: test-ok acks, test-stuck times out, then S5 + the PM1 write
        seq=$(grep -aoE 'quiesce test-ok: done|quiesce test-stuck: no ack within 300 ms|\[acpi\] S5 prepared|\[PWR\] poweroff s5=' "$L" | tr '\n' '|')
        if [ "$seq" = 'quiesce test-ok: done|quiesce test-stuck: no ack within 300 ms|[acpi] S5 prepared|[PWR] poweroff s5=|' ] \
           && ! grep -aq 'poweroff failed' "$L" && ! grep -aq 'KERNEL PANIC' "$L"; then
            echo "$m: quiesce + poweroff PASS ($(grep -ao '\[acpi\] S5 prepared.*' "$L" | head -n 1))"
        else echo "$m: quiesce + poweroff FAIL: $seq (see $L)"; rc=1; fi
        continue
    fi
    OS_EFI="$W/BOOTX64.EFI" WORKDIR="$W/multi-$m" harness/multi/multi.sh --mode both --machine "$m" ${ACPI_DEVS:-acpi nvme} > "$W/multi-$m.log" 2>&1 || rc=1
    grep -E '^(linux|os) +[a-z]|^MULTI' "$W/multi-$m.log" | sed "s/^/$m: /"
    grep -a '\[acpi\] INTx' "$W/multi-$m/os/serial.log" 2>/dev/null | sed "s/^/$m: /"
done
rm -f "$W/BOOTX64.EFI"
echo "rc=$rc" > "$W/result.txt"
exit $rc

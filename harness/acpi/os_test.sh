#!/bin/bash
# harness/acpi/os_test.sh [q35|pc ...]: compare the RBT OS ACPI service
# with Linux (namespace, thermal zones, GPEs, and a power button event).
# ACPI_DEVS="acpi ec" also checks battery/AC via the EC model; the default
# is "acpi nvme". ACPI_POWEROFF_TEST=1 boots only the OS, with a quiesce hook,
# and requires a guest-requested QEMU shutdown.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
W=${WORKDIR:-$ROOT/models/gpu/runs/acpi-os-$$}
mkdir -p "$W"
W=$(cd "$W" && pwd -P)
machines=("$@")
if (( ${#machines[@]} == 0 )); then machines=(q35 pc); fi
for m in "${machines[@]}"; do
    case "$m" in q35|pc) ;; *) echo "acpi os_test: unknown machine '$m'" >&2; exit 2 ;; esac
done

cd "$ROOT"
if [[ -z ${B_PINNED:-} ]]; then
    WORKDIR="$W" B_PINS="rbtc osimg so qemu efi" B_EFI_COMPILER=rbt \
        exec tools/build/b run harness/acpi/os_test.sh "${machines[@]}"
fi
if [[ ${B_PIN_EFI_COMPILER:-} != rbt ]]; then
    echo "acpi os_test: requires an RBT EFI pin from tools/build/b run" >&2
    exit 1
fi

efi_args=()
mode=both
early_stop=${OS_EARLY_STOP:-1}
if [[ -n ${ACPI_POWEROFF_TEST:-} ]]; then
    mode=os
    early_stop=0
    devs=(acpi)
    # b stages every source from a repo-relative path. Keep the generated
    # kernel under the repo even when WORKDIR is elsewhere.
    src=$(mktemp -d models/gpu/runs/acpi-efi-XXXXXXXX)
    trap 'rm -f "$src/kernel.fs"; rmdir "$src"' EXIT
    if ! awk -v hook=harness/acpi/poweroff_hook.fs '
        { print }
        $0 == "acpiStart ()" {
            points++
            while ((status = getline line < hook) > 0) print line
            if (status < 0) exit 1
            close(hook)
        }
        END { if (points != 1) exit 1 }
    ' os/kernel.fs > "$src/kernel.fs"; then
        echo "acpi os_test: could not insert the poweroff hook at acpiStart ()" >&2
        exit 1
    fi
    awk -v kernel="$src/kernel.fs" '
        $1 == "os/kernel.fs" { print kernel; kernels++; next }
        { print }
        END { if (kernels != 1) exit 1 }
    ' os/files.txt > "$W/files.txt"
    cp "$src/kernel.fs" "$W/kernel.fs"
    efi_args=(--files-from "$W/files.txt")
else
    read -r -a devs <<< "${ACPI_DEVS:-acpi nvme}"
    if [[ " ${devs[*]} " != *" acpi "* ]]; then
        echo "acpi os_test: ACPI_DEVS must include acpi" >&2
        exit 2
    fi
fi
if ! efi=$(B_EFI_COMPILER=rbt tools/build/b path efi "${efi_args[@]}" 2> "$W/efi-build.log") || [[ ! -s $efi ]]; then
    echo "acpi os_test: EFI build failed (see $W/efi-build.log)" >&2
    tail -5 "$W/efi-build.log" >&2
    exit 1
fi
echo "$efi" > "$W/efi-path.txt"

rc=0
for m in "${machines[@]}"; do
    OS_EFI="$efi" OS_EARLY_STOP="$early_stop" WORKDIR="$W/multi-$m" \
        harness/multi/multi.sh --mode "$mode" --require-all --machine "$m" "${devs[@]}" > "$W/multi-$m.log" 2>&1 || rc=1
    grep -E '^(linux|os) +[a-z]|^MULTI' "$W/multi-$m.log" | sed "s/^/$m: /" || true
    if [[ $mode == both ]]; then
        grep -a '\[acpi\] INTx' "$W/multi-$m/os/serial.log" 2>/dev/null | sed "s/^/$m: /" || true
    fi
done
echo "rc=$rc" > "$W/result.txt"
exit "$rc"

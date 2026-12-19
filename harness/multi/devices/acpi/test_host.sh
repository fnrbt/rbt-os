#!/usr/bin/env bash
set -uo pipefail
run=$(mktemp -d) || exit 1
trap 'rm -rf "$run"' EXIT
mkdir -p "$run/os/acpi" "$run/linux/acpi" "$run/hooks/acpi"
export DEV=acpi DEV_DIR="$run/os/acpi" SERIAL_LOG="$run/os/serial.log" DEV_HOOK_DIR="$run/hooks/acpi"
source "$(dirname "$0")/host.sh" || exit 1
printf '%s\n' '@ADEV DEV0 ABC0001 15' '[acpi] service ready' '[acpi] event: fixed power button' > "$SERIAL_LOG"
expect() {
    local label=$1 want=$2 rc
    shift 2
    "$@" >"$run/$label.log" 2>&1; rc=$?
    if [[ $rc != "$want" ]]; then echo "$label: expected $want got $rc"; cat "$run/$label.log"; exit 1; fi
    echo "$label: rc=$rc"
}
printf 'linux/acpi\tFAIL\tguest missing\n' > "$run/linux/results.tsv"
export MULTI_MODE=both
expect linux_failed 1 dev_os_check
rm -f "$run/linux/results.tsv"
sleep() { :; }
expect linux_unfinished 1 dev_os_check
unset -f sleep
printf 'linux/acpi\tPASS\tok\n' > "$run/linux/results.tsv"
: > "$run/linux/acpi/linux-devs.txt"
expect empty_listing 1 dev_os_check
printf 'DEV0 ABC0001 15\n' > "$run/linux/acpi/linux-devs.txt"
rm -f "$run/linux/acpi/linux-tz.txt" "$run/linux/acpi/linux-ps.txt" "$run/linux/acpi/linux-gpes.txt"
expect missing_evidence 1 dev_os_check
cp "$SERIAL_LOG" "$run/serial.saved"
: > "$SERIAL_LOG"
expect missing_evidence_without_os 1 dev_os_check
cp "$run/serial.saved" "$SERIAL_LOG"
: > "$run/linux/acpi/linux-tz.txt"; : > "$run/linux/acpi/linux-ps.txt"; : > "$run/linux/acpi/linux-gpes.txt"
expect matching 0 dev_os_check
printf 'DEV0 DIFFERENT 15\n' > "$run/linux/acpi/linux-devs.txt"
expect mismatch 1 dev_os_check
export MULTI_MODE=os
expect os_only_ignores_stale_linux 0 dev_os_check

#!/bin/bash
# Claim (RB7/RB8): the boot steps that read the UEFI memory map through rt_boot.fs
# (bootMemDesc* accessors) still work: the AP trampoline page check (ap.fs apUefiTypeAt)
# and the ACPI RSDP lookup (pci.fs). Boots the OS under KVM (scripts/os_kvm.sh) and checks
# the serial log for those lines; the boot's own pass/fail is NOT the verdict here, since
# later boot stages may fail for unrelated, known reasons (baseline L ring-3 #GP, 2026-12-16).
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
W="$R/.cache/boot-memmap-$$"; mkdir -p "$W"; trap 'rm -rf "$W"' EXIT
SMP=${SMP:-1} WORKDIR="$W/run" bash "$R/scripts/os_kvm.sh" > "$W/os_kvm.out" 2>&1
echo "os_kvm rc=$? (informational): $(tail -1 "$W/os_kvm.out" | cut -c1-160)"
LOG="$W/run/serial.log"
[ -s "$LOG" ] || { echo "FAIL: no serial log"; cat "$W/os_kvm.out" | tail -5; exit 1; }
fail=0
if grep -a -q '^\[SMP\] trampoline=0x0000[0-9a-f]\{4\} uefi-type=7' "$LOG"; then echo "PASS: trampoline page checked in the memory map: $(grep -a -m1 'SMP\] trampoline' "$LOG")"
else echo "FAIL: no '[SMP] trampoline=... uefi-type=7' line"; fail=1; fi
if grep -a -q '^\[ACPI\] rsdp=0x0*[1-9a-f]' "$LOG"; then echo "PASS: ACPI RSDP found: $(grep -a -m1 'ACPI\] rsdp' "$LOG" | cut -c1-60)"
else echo "FAIL: no ACPI RSDP"; fail=1; fi
if grep -a -q '^\[PAGE\] [0-9]* free pages' "$LOG"; then echo "PASS: $(grep -a -m1 '^\[PAGE\]' "$LOG")"
else echo "FAIL: page allocator did not report"; fail=1; fi
[ $fail -eq 0 ] && echo "PASS: test_boot_memmap" || { echo "FAIL: test_boot_memmap"; exit 1; }

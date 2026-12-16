#!/bin/bash
# Claim (RB8 pci.fs port): PCI config access still enumerates the os_kvm machine (q35) exactly:
# boots under KVM (scripts/os_kvm.sh) and compares the serial log's [PCI] scan block and the ECAM
# line with the expected ones. The boot's own verdict is informational only (later stages may fail
# for known, unrelated reasons: baseline L ring-3 #GP, 2026-12-16).
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
W="$R/.cache/boot-pci-$$"; mkdir -p "$W"; trap 'rm -rf "$W"' EXIT
SMP=${SMP:-1} WORKDIR="$W/run" bash "$R/scripts/os_kvm.sh" > "$W/os_kvm.out" 2>&1
echo "os_kvm rc=$? (informational): $(tail -1 "$W/os_kvm.out" | cut -c1-160)"
LOG="$W/run/serial.log"
[ -s "$LOG" ] || { echo "FAIL: no serial log"; tail -5 "$W/os_kvm.out"; exit 1; }
want='[PCI] Bus scan:
  8086:29c0 cl=06.00 dev=0:0.0
  8086:2918 cl=06.01 dev=0:31.0
  8086:2922 cl=01.06 dev=0:31.2
  8086:2930 cl=0c.05 dev=0:31.3
[PCI] Scan done'
got=$(tr -d '\r' < "$LOG" | sed -n '/^\[PCI\] Bus scan:/,/^\[PCI\] Scan done/p')
fail=0
if [ "$got" = "$want" ]; then echo "PASS: PCI scan block"; else echo "FAIL: PCI scan block"; echo "--- want"; echo "$want"; echo "--- got"; echo "$got"; fail=1; fi
if grep -a -q '^\[ACPI\] .*ecam=0x00000000e0000000 buses=0-255' "$LOG"; then echo "PASS: ECAM from MCFG"; else echo "FAIL: ECAM line"; grep -a 'ecam=' "$LOG" | head -2; fail=1; fi
[ $fail -eq 0 ] && echo "PASS: test_boot_pci" || { echo "FAIL: test_boot_pci"; exit 1; }

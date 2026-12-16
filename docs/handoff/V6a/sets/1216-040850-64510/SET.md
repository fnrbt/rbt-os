# Wave set V6a/1216-040850-64510

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:08:50
- base baseline: 470ab75238b84a7a
- --after: P V6
- files: 1 changed

## Description

V6a (track V, after P and V6): os/acpi_svc.fs uses the boot PCI table (pci_enum.fs). findParentBridge looks the bridge up with pciBridgeToBus instead of scanning buses; logRoutes logs INTx routes for every function on every bus (bridged ones through routeIrq swizzle), line "[acpi] INTx BB:d.f" with the bus in 2 hex digits (bus-0 lines unchanged), the route computed before the line is printed. Based on P/1216-025317 acpi_svc.fs (P agreed). REMOVES P:findParentBridge bus scan and the bus-0 logRoutes loop (replaced by the PCI table; P agreed). selftest PASS selftest-V6a-1216-033811 (acpi os_test q35 pc + pci bridge test).

## Claims (tests)

    bash harness/acpi/os_test.sh q35 pc
    bash scripts/test_os_pci_bridge.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

# Wave set V6/1216-043551-530184

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 04:35:51
- base baseline: ad9f53c5ce699508
- --after: (none)
- files: 12 changed

## Description

V6 (track V, coordinator task): PCI device table for all buses + find API; drivers no longer scan bus 0 only. New os/pci_enum.fs (after page.fs, before every driver and acpi_client.fs): pciEnumInit () right after pageInit in kernel.fs builds a table of every present function in pageAlloc'd pages (64 B entries, ints only, no GC heap), sorted by bus/dev/fn so bus-0 devices keep the old scan order. Pass 1 follows firmware-configured bridges breadth-first (plus any other root bus the ECAM window decodes, as the old pciScan listed); pass 2 numbers unconfigured or broken bridges depth-first from the highest bus in use, Linux pci_scan_bridge style (secondary = max+1, subordinate 0xFF while scanning, then the max found below; bus numbers only, no memory windows). Boot line "[PCI] table: N functions, buses 0-M, bridges numbered K". Find API: pciFindClass cls sub prog start (-1 = any), pciFindId vid did start, pciFindIds ids start (vid | did<<16, did 0xFFFF = any), pciIndexOf, pciBridgeToBus, accessors pciBusOf/DevOf/FnOf/VendorOf/DeviceOf/ClassOf/RevOf/HdrOf/SubsysOf/SecBusOf/SubBusOf/ParentOf, pciEntRead32. Converted (owners agreed): virtio.fs virtioBlkFind + bgaFind, scsi.fs virtioScsiFind (M), gpu.fs vgpuFind + gpu_drv.fs gpuDetect / gpuDetectIvshmemFake / gpuDetectFakeDisplay (J, J2: TryBind*At take a bus; gpuPciBus is the real bus; same priority + tie order), xhci.fs xhciPciScan (M; L and W: no overlap), lpss_i2c.fs lpssFind (T: Intel functions on any bus, ACPI devfn only on bus 0, i2cBus set), bdev.fs pciForEach (V). The boot "[PCI] Bus scan" listing comes from the table (pciTablePrint, same lines). Not in this set: os/net.fs (N2's set 5 replaces virtio-net with vnet.fs, N2 converts it after this lands), os/acpi_svc.fs (follow-up --after P), igc.fs (already scans all ECAM buses). q35 and pc boots with nvme + virtio-scsi + virtio-net + xhci + std VGA: PCI listing, driver and INTx lines identical to the baseline EFI. Test knob fw_cfg opt/fsc/pci_unconfig clears the root bridges' bus numbers before the walk. Claim scripts/test_os_pci_bridge.sh: q35 with nvme behind pcie-root-port (bus 1) and qemu-xhci + usb-kbd behind pcie-root-port -> pcie-pci-bridge (bus 3): table reaches bus 3, NVMe and xHCI listed there, xHCI driver starts and enumerates the keyboard; same with pci_unconfig (OS numbers all 3 bridges). [STOR] nvme=1 is also checked when the storage stack is built in.
REMOVES pci:pciScanSlot/pciScanBus/pciScan (the walk is pciEnumInit, the listing pciTablePrint).
REMOVES V:bdev.fs pciForEach's own all-bus loop (now iterates the table, same semantics).
REMOVES T:lpss_i2c.fs lpssFind's bus-0 dev/fn loop (lpssCheckFn d f), replaced by the table walk (T agreed).
REMOVES gpu_drv:gpuDetect's bus-0 dev/fn loop (let mutable dev = 0 ...), replaced by the table walk (J agreed). test_os_pci_bridge.sh: no EFI fallback (missing B_PIN_EFI = FAIL: EFI BUILD FAILED, rc 2) and prints the tested EFI's sha256 + build time. selftest PASS selftest-V6-1216-030015.

## Claims (tests)

    bash scripts/test_os_pci_bridge.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

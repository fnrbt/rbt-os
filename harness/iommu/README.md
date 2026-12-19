# Q35 IOMMU tests

Run both models from the repository root on a KVM-capable host with stock
QEMU on `PATH` (verified with 10.2.1). The build service pins the Linux kernel,
its NVMe modules, and static BusyBox; the run uses no native FSC image or
custom QEMU devices. `QEMU_BIN` selects the stock executable explicitly.

```sh
export WORKDIR="$PWD/.cache/iommu-oracle"
mkdir -p "$WORKDIR"
export B_PINS=nonative B_SNAPSHOT=harness/iommu
export QEMU_BIN=/usr/bin/qemu-system-x86_64
tools/build/b run harness/iommu/run.sh intel
tools/build/b run harness/iommu/run.sh intel-ir
tools/build/b run harness/iommu/run.sh amd
tools/build/b run harness/iommu/run.sh intel dual
tools/build/b run harness/iommu/run.sh amd dual
tools/build/b run harness/iommu/run.sh amd-ir
```

Each run starts its own `q35,accel=kvm` VM using `-cpu host -smp 1 -m 512`.
The default device is NVMe at `0000:00:06.0`; `ahci` selects the chipset
AHCI controller at `0000:00:1f.2`, and `dual` attaches both. Each controller
gets its own fresh raw scratch disk. All boots pass
`iommu.passthrough=0 iommu.strict=1` to Linux.

| Run | QEMU IOMMU device | Additional Linux option | ACPI table |
| --- | --- | --- | --- |
| Intel | `intel-iommu,caching-mode=on,intremap=off` | `intel_iommu=on` | DMAR |
| Intel IRQ remapping | `intel-iommu,caching-mode=on,intremap=on` | `intel_iommu=on` | DMAR |
| AMD | `amd-iommu,dma-remap=on,intremap=off` | — | IVRS |
| AMD IRQ remapping | `amd-iommu,dma-remap=on,intremap=on` | — | IVRS |

The guest uses `O_DIRECT` for a 4 KiB write and read at LBA 2048 on each
disk. The readback and host scratch bytes must match, and the verifier
correlates each QEMU translation with a Linux DMA map. Dual runs must show
two distinct strict-DMA IOMMU groups and no translation faults.
The NVMe-only `intel-ir` and `amd-ir` runs use a split interrupt controller
and require Linux IRQ remapping plus an increasing remapped interrupt count
during I/O. `amd-ir` also checks QEMU's MSI rewrite for the NVMe requester.

Each run prints the directory holding `command.txt` (exact QEMU invocation,
version and kernel hash), `serial.log` (ACPI, Linux domain and tracefs DMA map
evidence), `qemu.trace` (NVMe commands and translations), and `result.txt`
(the verdict and translated addresses). The scratch image and initramfs are
removed after a pass.

## FSC dual-controller test

```sh
B_PINS='efi nonative' B_SNAPSHOT=scripts/storage \
  tools/build/b run scripts/storage/test_iommu_dual.sh vtd amdvi
```

On a dedicated Q35 boot, `opt/fsc/iommu` selects NVMe and `opt/fsc/iommu-ahci`
selects AHCI. Setting both selects independent DMA domains on one VT-d or
AMD-Vi unit. The headless test leaves interrupt remapping off and adds
`opt/fsc/iommu-test` with disposable `FSCTEST-RAW` partitions on both disks.
It verifies that each controller can still use a shared IOVA while a
revocation in the other domain causes a write fault, and that both disks
subsequently complete translated writes, flushes, and byte-exact reads.
The host checks the QEMU translation/fault trace and all disk bytes.

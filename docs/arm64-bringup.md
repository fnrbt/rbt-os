# ARM64 Bringup & Hardware Abstraction Roadmap

Status of RBT-OS's AArch64 (`arm64`) kernel and userspace bringup, plus the bare-metal HAL seams planned for Apple Silicon (M1–M3), Snapdragon/ACPI platforms, and small ARM64 SoCs.

---

## 1. Verified Today: Dual-Image ARM64 Bringup on Apple M1 HVF

RBT-OS boots a freestanding AArch64 kernel (`Image`, 245,776 B) compiled by `rbtc` and runs **two distinct EL0 user images** (`user_client.bin` and `user_service.bin`, 40,968 B each) under QEMU 11.2.0 (`qemu-system-aarch64`) accelerated by Apple Silicon Hypervisor.framework (`com.apple.security.hypervisor` on Apple M1).

### Verified Configurations

| Configuration | RAM / Pages | vCPUs | Secondary CPUs Brought Up (`SMP`) | Result |
| --- | --- | ---: | --- | --- |
| **`ram256`** | `256 MiB` (`0x40000000`, `0x10000` 4 KiB pages) | 2 | `1` AP online | **PASS** |
| **`ram384`** | `384 MiB` (`0x40000000`, `0x18000` 4 KiB pages) | 4 | `3` APs online | **PASS** |

### Exercised Kernel & Capability Invariants (Both Runs)
Serial telemetry (`ram256/serial.log`, `ram384/serial.log`) verifies end-to-end execution across all bringup stages:
- **Early boot & memory (`MEM`):** PL011 UART (`0x09000000`), physical page allocator initialized cleanly across both 256 MiB and 384 MiB layouts.
- **Interrupts & timers (`IRQ`):** ARM architectural timer + GIC interrupt delivery and acknowledgment.
- **Hardware EL0 isolation & fault checks (`EL0`, `ABT`):** separate EL0 page tables (`TTBR0_EL1`), user/kernel boundary enforcement, and data-abort trap verification on unmapped, read-only, kernel, and MMIO addresses.
- **Capability IPC & revocable page grants (`IPC`, `GRANT`):** cross-process IPC lanes, explicit shared-page grants, and immediate fault enforcement after grant revocation.
- **Dual managed EL0 images, restart & deterministic reclamation (`MEL0`, `IMGS`, `MIPC`, `REAP`):**
  - Verifies two distinct EL0 binaries (`user_client.bin` and `user_service.bin`, confirmed by independent `IMGS` digests) running RBT-compiled managed code in separate EL0 address spaces and communicating over capability IPC.
  - Restarts the EL0 role pair cleanly and verifies `REAP` reclaims 100% of allocated pages back to the exact free-page baseline (`0xee7c` on `ram256`, `0x16e7b` on `ram384`).
- **Multi-core SMP, moving GC & context switch (`SMP`, `GC`, `SWITCH`):** secondary vCPU bringup, moving garbage collection under live EL0 workloads, and cross-task switching.
- **Paravirtual VirtIO devices (`BLK`, `NET`, `GPU`):** VirtIO-Block probe, VirtIO-Net MAC discovery (`52:54:00:12:34:56`), and VirtIO-GPU scanout initialization (`640x480`, `0x1e00280`).

---

## 2. Bare-Metal HAL Seams Roadmap *(Planned / In Progress)*

The QEMU `virt` bringup assumes a 4 KiB translation granule, GIC, PL011 UART, and VirtIO MMIO/PCI. Moving cleanly to bare-metal ARM64 hardware requires isolating four platform HAL seams without leaking hardware specifics into the capability core:

| HAL Seam | Current (`virt` HVF) | Apple Silicon (M1–M3) *(Planned)* | Snapdragon / UEFI ARM64 *(Planned)* | Small ARM64 SoCs / SBCs *(Planned)* |
| --- | --- | --- | --- | --- |
| **Boot & Discovery** | Direct `Image` + FDT (`virt`) | `m1n1` chainload + Apple DeviceTree (ADT) | UEFI (`BOOTAA64.EFI`) + ACPI (`MADT`, `MCFG`, `IORT`) | U-Boot / UEFI + standard FDT |
| **MMU Page Granule** | 4 KiB (`TCR_EL1` 4K) | **16 KiB** granule (native Apple silicon performance & DART alignment) | 4 KiB (optional 64 KiB) | 4 KiB |
| **Interrupt Controller** | GICv2 / GICv3 (`IRQ`) | **Apple AIC / AICv2 + FIQ** (timer & IPI delivered via FIQ, no GIC) | **GICv3 + ITS** (MSI-X for PCIe) | GICv2 / GICv3 |
| **IOMMU / DMA Grants** | Direct VirtIO DMA | **Apple DART** (per-stream 16 KiB page tables backing `DeviceCapGrant`) | **ARM SMMUv3** (per-StreamID tables matching x86 VT-d / AMD-Vi) | SMMU or bounded bounce/DMA-window grant |
| **Core I/O Drivers** | VirtIO-Blk/Net/GPU | ANS2 NVMe, Apple PCIe, USB3/xHCI, DCP display (as loadable `.rbo` actors) | PCIe NVMe, xHCI, Adreno/GOP display (loadable `.rbo` actors) | SDHCI/eMMC, USB/Eth, simple-framebuffer |

### Capability Continuity on ARM64
Just as on x86-64 (see [trusted-code-and-loading.md](trusted-code-and-loading.md#8-minimal-bootx64efi-boot-boundary-and-loadable-rbo-hardware-drivers)), bare-metal ARM64 drivers will ship as **capability-attenuated loadable `.rbo` actors** fetched via `PackageRead` (role 16) and bound to a single device's MMIO window, interrupt vector budget, and DART/SMMUv3 DMA page quota — never as monolithic kernel code with ambient physical memory access.

---

## 3. Known Gaps Before ARM64 Desktop Parity
- **AArch64 `rbtc` user-environment parity:** `librbt_c.so.1` and `rbt_nt.dll` currently target x86-64; AArch64 shared-library codegen (`SharedRuntime.fs` using `TPIDR_EL0` TLS) and SMP ring-3 syscalls (`0x63`–`0x66`) remain to be ported.
- **ARM64 hypervisor (`EL2`):** HVF QEMU `virt` currently boots RBT-OS at `EL1`; native `EL2` guest virtualization (Linux/Waydroid VMs on ARM64) requires bare-metal `EL2` or nested virtualization support.
- **16 KiB granule page-allocator abstraction:** kernel page-size assumptions (`4096` bytes) must be parameterized behind a compile-time HAL granule constant before bare-metal Apple Silicon bringup.

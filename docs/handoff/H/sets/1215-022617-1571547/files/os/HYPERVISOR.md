# Hypervisor (track H)

Runs unmodified Linux guests inside the OS. One VMM proc per guest, with
AMD SVM and Intel VMX behind one vCPU interface. Devices are emulated by the
VMM proc itself (platform devices) or by separate backend procs reached only
through rings (virtio). It is off by default; enable with
`-fw_cfg name=opt/fsc/hv,string=test` (built-in test guest) or `string=linux`
(Linux from fw_cfg `opt/fsc/hv/kernel`, `opt/fsc/hv/initrd`, optional
`opt/fsc/hv/cmdline` and `opt/fsc/hv/input`).

## Files

| file | contents |
|---|---|
| `os/vmx.fs` | vCPU layer: raw SVM/VMX stubs (generated from `scripts/hv_stubs.S` by `scripts/hv_stubs.sh`), per-CPU enable, VMCB/VMCS init, NPT/EPT, register accessors, event injection, exit decode, `hvVcpuRun` |
| `os/hv_dev.fs` | platform devices, as state in the VM block: x2APIC/LAPIC (TSC-deadline, one-shot, periodic), IOAPIC, PIT, 16550 UART, CMOS, PIC masks, MMIO instruction decode, guest page walk |
| `os/hv_virtio.fs` | virtio-mmio transport (in the VMM), virtqueue view for backends, virtio-console and virtio-blk backend procs |
| `os/hv_vmm.fs` | VM creation (guest RAM, NPT/EPT), Linux boot protocol, MP table, CPUID/MSR policy, port I/O and MMIO dispatch, the run loop, `hvBoot` |
| `harness/hv/hv_run.sh`, `harness/hv/mkinitrd.sh` | boot test (test or linux mode) and busybox initramfs builder |

## Architecture

* **VMM proc** (native ring-0, `spawnWith`): owns the VM block (page
  allocator), guest RAM (one contiguous page-allocator block, never a GC heap),
  the NPT/EPT root, and one vCPU block per vCPU (VMCB or VMCS, xsave areas,
  MSR/IO permission maps, stub page). It runs `vmRunLoop`: run the vCPU with a
  bounded quantum, handle the exit, inject pending interrupts, repeat. It yields
  to the scheduler after every quantum (2 ms) and blocks in `sync (Recv ring)`
  with a timeout up to the next guest timer deadline when the guest halts.
* **Bounding a run**: on VMX, the preemption timer. On SVM, the host LAPIC
  one-shot (vector 48, the scheduler's own timer) is armed before VMRUN and
  stopped after it. With the INTR intercept, any host interrupt (timer, wake
  IPI, device MSI) causes a #VMEXIT; the VMM re-checks and resumes or yields.
  L confirmed this is compatible with the hybrid scheduler.
* **Lazy per-CPU VMX/SVM enable**, plus VMCLEAR before every yield on VMX, so
  a vCPU proc can migrate between CPUs (VMLAUNCH after a migration). On SVM,
  VMSAVE/VMLOAD carry host FS/GS/TR/syscall MSRs.
* **Devices**:
  * Hot-path devices (LAPIC, IOAPIC, PIT, UART) live in the VMM proc as data in
    the VM block, with no hooks or closures.
  * virtio devices: the VMM emulates only the virtio-mmio register file. A queue
    becoming ready sends a setup message (msgAlloc: queue geometry plus the
    guest RAM base and size) to the backend proc's ring, and a doorbell sends a
    small `NOTIFY|q` code.
  * The backend walks the virtqueue in guest RAM, bounds-checking every
    descriptor against the guest RAM size. It completes requests, then posts
    `IRQ|slot` to the VMM ring, which wakes the VMM. The VMM sets the
    interrupt status and pulses the IOAPIC pin.
  * Backends set `VRING_USED_F_NO_NOTIFY` while draining and re-check after
    clearing it, so doorbells are the only hot-path exits and a busy queue
    costs one exit.
  * No process calls code belonging to another.
* **Transport**: virtio-mmio at GPA 0xD0000000 + 4 KiB × slot. It is announced
  to Linux with `virtio_mmio.device=4K@addr:irq`, so the guest needs no ACPI,
  DT or PCI. Slots: 0 is console (IRQ 5), 1 is blk (IRQ 6).
* **Guest platform**:
  * x2APIC enabled from reset, MP table (`acpi=off`), KVM CPUID signature with
    kvmclock (system time plus wall clock), TSC-deadline timer, PIT on IRQ0 →
    IOAPIC pin 2, 16550 at 0x3F8 (IRQ4), CMOS RTC.
  * `pci=off`, i8042 absent.
  * 0xCF9, port 0x92 and 0x64/0xFE reset the guest; halting with IF=0 is power
    off.
  * Unknown MSRs raise #GP and are logged with the RIP. Known-harmless MSRs are
    kept as sticky values.
* **Boot**:
  * Linux 64-bit boot protocol (≥2.12): the bzImage setup header is copied into
    `boot_params` at 0x10000. The protected-mode kernel loads at 16 MiB and is
    entered at +0x200 in long mode. RSI holds boot_params.
  * Our own GDT (CS 0x10, DS 0x18) and identity page tables cover the first
    4 GiB.
  * e820 entries, cmdline at 0x20000, initrd near the top of RAM.
* **Console**: guest serial output is relayed line by line as `[G<vm>] ...`, and
  hvc0 (virtio-console) as `[H<vm>] ...`. Scripted input
  (`opt/fsc/hv/input`) is fed into the UART RX FIFO once the guest prints a
  shell prompt.

## Status and verdict matrix

| item | SVM | VMX |
|---|---|---|
| test guest: long mode, CPUID, port I/O serial | PASS (mdai, nested KVM) | written, untested |
| x2APIC TSC-deadline timer interrupt delivery | PASS | written, untested |
| IOAPIC MMIO trap and decode (NPF/EPT violation) | PASS | written, untested |
| Linux boot to busybox shell | in progress | untested |
| virtio-mmio console, blk | written | untested |
| virtio-net, SMP guests, reboot | not yet | not yet |

The VMX path cannot be exercised here: there is no Intel host, and TCG has no
VMX. The VMX code mirrors the SVM code through the same accessors. Untested
VMX-specific pieces:
* true-ctls negotiation
* the VMCS host state
* EPT violation decode
* MSR load/store areas
* CR0/CR4 guest-host masks and shadows
* IDT-vectoring re-injection
* the preemption timer
* VMCLEAR/migration

## Future: live driver oracle

Goal: use Linux as the judge of our drivers and of real hardware behaviour.

1. **Passthrough with an MMIO trace.** Give a real PCI function (for example
   the Intel iGPU) to a Linux guest. The VMM leaves its BARs unmapped in the
   NPT/EPT (or maps them read-only), so every access exits. The VMM decodes the
   access (the decoder in `hv_dev.fs` already handles mov/movzx forms), performs
   it on the real BAR, and logs `(rip, gpa, size, value, r/w)`. This is the
   mmiotrace format, so traces can be diffed against our own driver's
   accesses. PCI config space is emulated (shadowing BAR sizing, MSI/MSI-X
   capability writes) and logged too.
   * Cost: one exit per access, about 1-2 µs nested, 0.3-1 µs bare metal. That
     is fine for init sequences. For runtime it is too slow, so the plan is
     trapping 4 KiB pages selectively: map hot pages (for example the GGTT
     aperture and doorbell pages) directly and trap only the register pages of
     interest.
   * The MMIO path is keyed on GPA ranges in one function (`hvMmioRead/Write`)
     inside the VMM proc. Adding a passthrough range plus a log ring to a
     logger proc is a local change.
2. **Handing over a configured device.** Our driver initializes a device, then
   the device is given to a Linux guest, and Linux's acceptance is the verdict:
   probe succeeds, no WARN or error state in dmesg, and the display or link
   comes up. The fakegpu harness already does this with an emulated GPU. This
   would do it with silicon.
3. **IOMMU** (VT-d / AMD-Vi) is required before any real DMA-capable device is
   given to a guest. The device must see guest-physical addresses, so an IOMMU
   domain mirrors the NPT/EPT (or shares it, with AMD-Vi v2 / VT-d nested
   translation). Without an IOMMU, the guest can DMA anywhere in host memory,
   which is unacceptable even for testing. Work items:
   * DMAR/IVRS parsing
   * context/device tables
   * domain page tables built from the guest RAM block
   * fault logging (a natural oracle too: a DMA fault is a driver bug)
4. **Interrupts**: MSI/MSI-X from the passed-through device must reach the
   guest.
   * Simple route: the host takes the MSI on a dedicated vector, its ISR sets a
     WaitFlag the VMM waits on, and the VMM injects into the guest LAPIC. This
     costs about 1 exit per interrupt.
   * Faster route: interrupt remapping plus posted interrupts (VT-d PI / AMD
     AVIC/GA-log), with no exit on delivery. It needs vAPIC/AVIC support in the
     vCPU layer. That's a later optimization, not needed for an oracle.
5. **Risks**:
   * A misbehaving device or guest can hang the host bus (MMIO to a powered-down
     function), so start with devices that tolerate FLR or reset.
   * iGPU passthrough needs the OpRegion/VBT and stolen memory mapped into the
     guest and is sensitive to ordering.
   * Without an IOMMU, DMA isolation is absent.
   * Trap granularity is 4 KiB, so registers sharing a page with hot ones cannot
     be traced cheaply.
   * Nested virtualization (our usual test setup) adds latency, and QEMU's
     vIOMMU differs from hardware.

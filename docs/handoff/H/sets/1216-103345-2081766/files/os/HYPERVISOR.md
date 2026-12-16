# Hypervisor (track H)

Runs unmodified Linux guests inside the OS, with AMD SVM and Intel VMX behind
one vCPU interface. Each guest is a VMM proc plus one proc per vCPU plus one
proc per virtio backend. They talk only through rings. It is off by default;
enable it with
`-fw_cfg name=opt/fsc/hv,string=test` (built-in test guest) or `string=linux`
(Linux from fw_cfg `opt/fsc/hv/kernel`, `opt/fsc/hv/initrd`, optional
`opt/fsc/hv/cmdline`, `opt/fsc/hv/input` scripted console input,
`opt/fsc/hv/smp` vCPU count 1..8, `opt/fsc/hv/boots` most guest boots before
teardown, default 4).

## Files

| file | contents |
|---|---|
| `os/vmx.fs` | vCPU layer: raw SVM/VMX stubs (generated from `scripts/hv_stubs.S` by `scripts/hv_stubs.sh`), per-CPU enable, VMCB/VMCS init, NPT/EPT build and free, register accessors, event injection, exit decode, `hvVcpuRun`, `hvVcpuLoad`/`hvVcpuPut` |
| `os/hv_dev.fs` | device models as data in a VM block: x2APIC/LAPIC (TSC-deadline, one-shot, periodic), IOAPIC, PIT, 16550 UART, CMOS, PIC masks, MMIO instruction decode, guest page walk; the ring message codes (`HVM_*`) |
| `os/hv_virtio.fs` | virtio-mmio transport (VMM side), virtqueue view for backends, the console / blk / net backend procs |
| `os/hv_vmm.fs` | VM creation (guest RAM, NPT/EPT), Linux boot protocol, MP table, CPUID/MSR policy, the vCPU proc, the VMM proc, teardown, `hvBoot` |
| `harness/hv/hv_run.sh`, `mkinitrd.sh`, `hvtest_virtio.sh`, `hv_claim.sh` | boot test (test or linux mode, reboot / SMP / soak options), busybox initramfs builder, guest-side virtio checks, claimed-test wrapper (`b run` on the mdai pool) |

## Proc layout

```
                 down: HVM_IRQ/INIT/SIPI/PARK/START/EXIT, replies
           +-------------------------------------------+
           v                                           |
   vCPU proc 0 .. N-1  --- up: requests, HVM_EOI/   VMM proc  --- VIO NOTIFY|q, RESET, EXIT,
   (VMRUN / VMLAUNCH,      POWER/IPI/CRASH/         (platform    setup msgs ------------> backend procs
    own LAPIC + timer,     PARKED/GONE  ---------->  devices,                               (console, blk,
    CPUID, MSRs, MMIO                                virtio-mmio  <--- VIO IRQ|slot, GONE --  net)
    decode)                                          transport,
                                                     boot, power)
```

* **Rings**. Each ring has one writer and one reader. Every vCPU proc has a
  down ring (VMM to vCPU) and an up ring (vCPU to VMM). Every backend has a
  down ring and an up ring. The VMM proc sleeps on a `Choose` over all its up
  rings, with a timeout at the next PIT / input deadline. Ring values are
  32-bit. A value at or above 0x100000 is a `msgAlloc` handle; anything
  smaller is a code (kind in bits 16..19).
* **Shared memory**: guest RAM only (one contiguous page-allocator block,
  never a GC heap), plus the NPT/EPT tree the VMM built for it, which the
  hardware reads. A vCPU proc gets its parameters in a message (RAM address
  and size, NPT root, TSC Hz, ring addresses). It keeps its own VM-block copy
  (`VM_ROLE = 1`), which holds its LAPIC, MSR sticky table and decode scratch.
  It allocates its own vCPU block: VMCB or VMCS, xsave areas, permission maps
  and a stub page.
* **No proc calls another's code.** Hook tables (none) would be per proc. ISRs
  are not involved: a host interrupt during guest execution is a #VMEXIT in
  the vCPU proc.

### Message kinds

| ring | message | meaning |
|---|---|---|
| vCPU down | `HVM_IRQ \| vec \| level<<8` | IOAPIC delivery or a peer's fixed IPI: set IRR (and TMR) |
| vCPU down | `HVM_INIT`, `HVM_SIPI \| vec` | forwarded INIT / SIPI |
| vCPU down | `HVM_START \| mode` | reset the vCPU and run: vCPU 0 enters the loaded image, APs wait for SIPI |
| vCPU down | `HVM_PARK` | leave the guest, report exits (`HVR_STATS` request) and `HVM_PARKED` |
| vCPU down | `HVM_EXIT` | free the vCPU block and private VM block, report `HVM_GONE`, exit |
| vCPU down | request handle | reply to a read request: the result is at +56 |
| vCPU up | request handle (`HVR_PIO`, `HVR_MMIO`) | port I/O or device MMIO. Writes are posted (the VMM releases the message); reads block the vCPU until the reply |
| vCPU up | `HVM_EOI \| vec` | EOI of a level-triggered vector: IOAPIC clears remote IRR and re-delivers if still asserted |
| vCPU up | `HVM_IPI \| vec \| mode<<8 \| target<<12` | IPI to another vCPU (fixed, lowest-priority, INIT, SIPI); self-IPIs stay local |
| vCPU up | `HVM_POWER \| off<<8 \| src<<12` | power state change. Off means waiting for SIPI or halted with IF=0; all off means power off |
| vCPU up | `HVM_CRASH \| src<<12` | triple fault, unhandled exit or failed entry: the VM stops (state 3) |
| vCPU up | `HVM_PARKED`, `HVM_GONE` (`\| src<<12`) | acknowledgements |
| backend down | setup message | queue geometry, guest RAM base and size (`msgAlloc`) |
| backend down | `VIO NOTIFY \| q`, `RESET`, `EXIT` | doorbell, device reset, free and exit |
| backend up | `VIO IRQ \| slot` | used buffers added: the VMM sets ISR and pulses the IOAPIC pin |
| backend up | `VIO GONE \| slot` | exit acknowledgement (the last message) |

### Lifecycle

1. The VMM creates the VM (RAM, NPT/EPT). It spawns the vCPU procs and the
   backends, and waits for every vCPU to report `PARKED`. A vCPU that cannot
   enable SVM/VMX on its CPU reports `CRASH` instead.
2. Boot N: load the image into guest RAM, send `START` to all vCPUs, then
   serve requests and timers. This ends at power off (all vCPUs off), reset
   (0xCF9, port 0x92, i8042 0xFE) or crash.
3. `PARK` to all, wait for `PARKED`. On reset, reset the platform devices
   (virtio backends get `RESET`) and go to step 2 with N+1, up to
   `opt/fsc/hv/boots`.
4. Teardown: `EXIT` to the vCPUs and backends, then wait for `GONE` from
   each. Free the rings, guest RAM, NPT/EPT tree, input buffer and VM block.
   Reap the dead procs and print `[HV] teardown: free pages before=A after=B
   OK|LEAK`. A is taken at VMM proc start.

### vCPU scheduling

* A vCPU proc runs its guest in bounded slices: up to its LAPIC timer deadline
  or 2 ms, whichever comes first.
  * On VMX the slice is bounded by the preemption timer.
  * On SVM it is bounded by the host LAPIC one-shot (the scheduler's own
    timer) armed before VMRUN, with the INTR intercept.
* After 2 ms on the CPU, or at once after a PAUSE exit (an SVM PAUSE filter of
  4000), the proc yields.
* On HLT, or while waiting for SIPI, it sleeps in `sync (Recv down)` until
  a message arrives or its LAPIC deadline passes.
* Before every yield or sleep, `hvVcpuPut` VMCLEARs on VMX, so the proc can
  resume on another CPU. `hvVcpuLoad` is a no-op on the same CPU on SVM;
  on VMX it re-runs VMPTRLD and the host state.
* Per-CPU VMXON regions and SVM HSAVE areas are CPU state, allocated once
  under a lock (`hvCpuTable`).

## Guest platform

* **Transport**: virtio-mmio at GPA 0xD0000000 + 4 KiB × slot. It is announced
  to Linux with `virtio_mmio.device=4K@addr:irq`, so the guest needs no ACPI,
  DT or PCI. Slots: 0 console (IRQ 5), 1 blk (IRQ 6, 8 MiB RAM disk), 2 net
  (IRQ 7).
* **virtio-net**: our side of the link is 10.0.100.1. Until N2's resident
  netdev stack proc lands, the net backend itself answers ARP and ICMP echo
  for that address. Next, the backend registers as a netdev device of kind
  `ndKindVmNet` and bridges frames.
* x2APIC is enabled from reset.
* MP table (`acpi=off`).
* KVM CPUID signature with kvmclock (system time plus wall clock).
* TSC-deadline timer.
* PIT on IRQ0 → IOAPIC pin 2.
* 16550 at 0x3F8 (IRQ4).
* CMOS RTC.
* `pci=off`, no i8042 (only its reset command).
* Unknown MSRs raise #GP and are logged with the RIP. Known-harmless MSRs are
  kept as sticky values.
* CPUID: the host's, filtered. XSAVES is hidden. Leaf 0xD sub 0 and sub 1 EBX
  follow the guest XCR0.
* **Boot**:
  * Linux 64-bit boot protocol (≥2.12): the kernel loads at 16 MiB and is
    entered at +0x200 in long mode, with RSI = boot_params at 0x10000.
  * Our own GDT and identity map cover the first 4 GiB.
  * e820, cmdline at 0x20000 (with ` hvboot=N` appended), initrd near the top
    of RAM.
* **Console**: guest serial output is relayed line by line as `[G<vm>] ...`, and
  hvc0 as `[H<vm>] ...`. Scripted input is fed into the UART RX FIFO, one
  line per shell prompt.

## Status and verdict matrix

All results are from runs on mdai, an AMD Threadripper PRO 5975WX with nested SVM under KVM. Our OS runs as L1 and the guest as L2, driven by `harness/hv/hv_claim.sh` through the `b run` pool.

| item | SVM | VMX |
|---|---|---|
| test guest: long mode, CPUID, port I/O serial, x2APIC timer IRQ, IOAPIC MMIO | PASS | written, untested |
| Linux 7.0 (Ubuntu bzImage) to busybox shell, scripted command, halt → power off | PASS | untested |
| virtio-mmio console (hvc0), blk (RAM disk write / drop_caches / read), net (ping 10.0.100.1) | PASS | untested |
| guest SMP (2 vCPUs: INIT/SIPI, IPIs, `smp: Brought up 2 CPUs`) | set 1 (one multiplexed proc): PASS. Set 2 (a proc per vCPU): boots and brings up 2 CPUs, then stalls under heavy ttyS0 output (see Gaps) | untested |
| guest reboot (`reboot -f` → i8042 reset → platform reset → boot 2) | PASS | untested |
| one proc per vCPU, rings only (set 2) | PASS with 1 vCPU: test guest, Linux shell, reboot | untested |
| soak: 20 reboots + 10 min of blk/net/console I/O, free pages steady, teardown leak check | PASS with 1 vCPU: 21 boots, 342 I/O rounds over 600 s, free pages the same at boot 2 and boot 21, teardown OK | untested |
| no WARN / BUG / oops in guest dmesg | PASS (checked by the harness) | untested |

### Gaps

* **Guest SMP with a proc per vCPU stalls under console load.** With 2 vCPUs, Linux boots, brings up both CPUs and runs /init. The blk, net and hvc checks pass. Then, while the harness dumps dmesg to ttyS0, one vCPU stops taking interrupts: the guest reports RCU stalls, and an NMI IPI from the other vCPU gets it going again. That points to a lost wake-up of a halted vCPU, not to the UART model. The SMP claim is left out of set 2 until this is fixed.
* **VMX is completely untested.** There is no Intel host: mdai and the dev VM are
  both AMD, and TCG has no VMX. The VMX path mirrors SVM through the same
  accessors. These pieces have never run:
  * true-ctls negotiation
  * the VMCS host state, reloaded on every VMPTRLD
  * EPT and EPT-violation decode
  * MSR load/store areas
  * CR0/CR4 guest-host masks and shadows
  * IDT-vectoring re-injection
  * the preemption-timer slice bound
  * VMCLEAR before every yield (migration)
  * unrestricted guest for the AP real-mode SIPI start
  * the XSETBV exit
  Bochs is the only software route to VMX coverage. Otherwise it needs an
  Intel box.
* The guest's virtio-net peer is a responder inside the net backend
  (ARP/ICMP for 10.0.100.1), not our network stack. The netdev wiring (kind
  `ndKindVmNet`, frames bridged to N2's stack proc) waits for N2's resident
  stack proc.
* The blk backend is an 8 MiB RAM disk. The next step is V's bdev, on a GPT
  partition named `FSCVM-*`.
* The console is slow when nested: about 20–40 ms per guest line on mdai,
  dominated by UART exits. In set 2 every UART access is also a ring round
  trip to the VMM proc.
* No ACPI by default (`acpi=off`, MP table). `hv_acpi.fs` (FADT / MADT /
  DSDT `\_S5`, PM1 fixed hardware, power button, PM timer) sits behind
  `opt/fsc/hv/acpi`. Guest RAM is fixed at 512 MiB, and 2–4 GiB is next.
* Guest RAM is one contiguous page-allocator block, NPT mapped with 2 MiB
  pages. A 4 GiB guest needs 4 GiB contiguous, so a scattered allocation is
  next.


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

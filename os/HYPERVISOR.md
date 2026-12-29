# Hypervisor (track H)

## Authority boundary

Follow [OS service blocks and authority](ARCHITECTURE.md). A VM manager is
an optional, instantiable service. Each VMM consumes its own explicitly
delegated resources. Neither the manager nor a VMM gets host-wide lookup
authority. Only the composer needs to know which providers are shared.

The boot composer snapshots media before starting workers. The storage
composer resolves exact, non-overlapping partitions and delegates one block
connection per guest. A manager receives only its launch plans, not the host
disk catalog. Display, input, network and ACPI readiness use separate grants.
A headless guest gets no compositor port. Each RAM view is checked against
the worker's live process identity, role, access direction and range.

## Linux desktop sessions

Supply `opt/fsc/hv=linux`, `opt/fsc/hv/kernel` and `opt/fsc/hv/initrd`.
Use the virtio-MMIO profile, not the dedicated PCI or hardware tests.
The [Linux guest image](../user/linux-guest/README.md) can run a standalone
probe or a desktop session. Desktop launches select a session automatically.
For a standalone session, set `opt/fsc/hv/linux-kind`:

| Value | VM | Storage |
| --- | --- | --- |
| `1` | System Linux | `opt/fsc/hv/disk` if provided, otherwise private RAM |
| `2` | Component Linux | Requires its own persistent `opt/fsc/hv/disk` |
| `3` | Ephemeral Linux | Fresh RAM disk; disk grants are rejected |

DesktopHome starts System Linux on demand unless `opt/fsc/hv/eager` is
present. Start and stop component or ephemeral instances in the Linux
manager. One instance of each kind can run concurrently. In this shared
configuration `disk` belongs to System Linux; `opt/fsc/hv/disk2` supplies
the component's distinct persistent disk. Bind it to an installation with
`opt/fsc/hv/component-id` (default `dev-work`). Other IDs cannot use it.
With `opt/fsc/home-linux`, Home instead offers the configured launches
directly. Without a `gpu` mode, selecting a running VM again stops it.

All three use the same Wayland transport (vsock port 5000) with a host
label and accent. Only System Linux receives the portal and System Linux
agent ports or Home exchange grants. Supply `/bin/rbt-guest-session` in
`LINUX_GUEST_ROOTFS` for component and ephemeral sessions. For X11 clients,
build the guest image with `INCLUDE_XWAYLAND=1` and set `opt/fsc/hv/x11=1`.

## Management protocol

`opt/fsc/hv/managed=1` puts two Linux guests behind one manager;
`managed=2` gives each its own manager. Supply `disk` and `disk2`, at least
two allowed boots and, optionally, `gpu=400x300` for two guest windows.
This profile runs a kernel acceptance client, not a host-wide management API.

Set `RBT_OPERATOR=1` for `hv_managed.sh nested` to delegate the pause/resume
phase to a separately compiled, ring-3 F# test program. Its sole request port
allows query, progress, pause and resume for guest 0. It must be denied a
pause of guest 1, destruction and enumeration, even with a shared manager.
The harness still checks guest 1's progress while 0 is frozen, and completes
reset and teardown after the user process exits. This is an allocation-free
experiment, not a stable user ABI. Rebuild with the pinned compiler using
`bash user/components/build-operator.sh`; `--check` compares the embedded image.

A session is a command endpoint plus a reply endpoint. In `hv_control.fs`
each nonnegative request word packs an operation in bits 0–7 and a
connection-local selector in bits 8–30. The selector is not a capability.
There is one outstanding request. A timeout invalidates both directions.
The reply is a state, requested counter, visible-slot mask or error code.
The manager forwards lifecycle operations on each VMM's private connection;
I/O never passes through the manager.

* Enumerate returns only delegated launch slots. Create reserves RAM and
  vCPUs; usage reports MiB and CPU count in this domain. Start consumes the
  launch grants. Destroy retires the slot; its selector cannot be reused.
* Pause waits for vCPUs and device workers to quiesce. Resume adjusts guest
  time and releases the workers. Reset reloads the same frozen media after
  device reset. Shutdown requests a guest ACPI power button, not forced exit.
* Client disconnect initiates cleanup. A worker exiting is not by itself
  proof that all its children and backing resources have retired.

Under the pinned build runner, use `WORKDIR=<scratch> bash harness/hv/hv_managed.sh oracle`
for stock Linux, then `nested` for the OS. `MANAGERS=1|2`, `GRAPHICS=1`
and `PCI=0|1` select topology, windows and transport. `LIMIT=cpu` or
`LIMIT=memory` uses the shared manager with capacity for one guest and
checks denial, unchanged accounting and reuse after release.

All guests use tickless host idle. Idle host CPUs sleep until an interrupt
or the next deadline. Without a deadline the local timer stays off. A spare
host CPU is reserved for device work only when all guest vCPUs can still run
concurrently.

Use `MANAGED_STRESS=1` with `hv_managed.sh oracle` and `nested` to compare
the same two Linux guests. `cost.json` reports total QEMU CPU time in cores
and mean RSS during overlapping quiet and busy intervals, plus guest CPU
and memory samples. The EDU test records a quiet interval on the first boot
with the device assigned, before testing DMA and recovery. Both profiles
measure Linux wake lateness after the quiet interval using 40 separate
10 ms timers; these are guest observations, not a hard real-time guarantee.

### Opt-in guest applications

`opt/fsc/hv/agent=1` independently selects the guest-agent transport on
`hvc0`. Leave it unset for the ordinary console. The guest must open `hvc0`
in raw mode and announce readiness; UART logging and scripted input are
unchanged. This profile launches only its allowlisted guest application.
Clipboard and directory transfers use bounded, one-use grants. With
`MANAGED_XORG=1 AGENT13=1 PCI=0`, the clipboard is the Linux desktop's X11
`CLIPBOARD` selection (UTF-8 text only, up to 1016 bytes; no incremental
transfers). Headless guests use a private application clipboard instead.
The grant names one fixed entry of the guest's `/run/fsc-share`:
`readme` can be exported but not overwritten; `exchange` can be imported
or exported and edited by guest applications. These files are private
to each guest and start fresh at boot. The directory is not a live host
mount: neither end supplies a path, a host device or a selector for
another VM.

Use the same profile with `hv_managed.sh oracle` to verify actual copy and
paste and local file edits in two stock Linux guests, or `nested` to check
the native transport and guest reset.

With the managed acceptance profile, the kernel verifies both guests'
application and transfer results, requires fresh readiness after guest 0
resets, and checks that guest 1's application still works after guest 0
retires. When the ring-3 operator is enabled, it can start, query and stop
the allowlisted application on guest 0, but cannot perform those operations
on guest 1 or use either guest's clipboard and file grants.

For copy-on-write disks, use `scripts/hv_cow_image.py create RAW OUTDIR` to
pack a raw 512-byte-sector guest image (up to 512 MiB, no host GPT) and two
writable overlays. `--slots N` bounds how many 4 KiB clusters each guest can
change; writes that would exhaust an overlay fail without modifying it.
Attach `cow-base.img` read-only and select it with
`opt/fsc/hv/cow-base=FSCVM-cow-base`; `disk=FSCVM-managed0` and
`disk2=FSCVM-managed1` select the overlays. Guest flushes persist changes.
On a subsequent host boot, `opt/fsc/hv/cow-rollback` restores guest 0's
base view before the composer opens it. Guest 1 keeps its changes. Rollback
does not securely erase old bytes from the backing.

To verify both views with Linux, run `HV_COW=fresh` with `hv_managed.sh oracle`
in one scratch directory. Then use `hv_managed.sh nested` with
`HV_COW=fresh` and `HV_COW=rollback`, in that order, in a second, shared
scratch directory. The nested runs preserve the backing images for reopening.
## Current boot flow

Runs unmodified Linux guests inside the OS, with AMD SVM and Intel VMX behind
one vCPU interface. Each guest is a VMM proc plus one proc per vCPU plus one
proc per virtio backend. They talk only through rings. It is off by default;
enable it with
`-fw_cfg name=opt/fsc/hv,string=test` (built-in test guest) or `string=linux`
(Linux from fw_cfg `opt/fsc/hv/kernel`, `opt/fsc/hv/initrd`, optional
`opt/fsc/hv/cmdline`, `opt/fsc/hv/input` scripted console input,
`opt/fsc/hv/smp` vCPU count 1..8, `opt/fsc/hv/boots` most guest boots before
teardown, default 4). By default the guest disk is an 8 MiB RAM disk.
`-fw_cfg name=opt/fsc/hv/disk,string=FSCVM-myguest` selects a writable GPT
partition by its exact, unique label, on a device with 512-byte logical
blocks. If that partition cannot be used, the VMM does not boot the guest.

For local nested KVM use `bash harness/hv/hv_claim.sh linux`. The test checks
Linux's online CPU list on each boot, virtio binding, data, console delivery,
a scripted shell and page accounting. `SOAK_BOOTS=3 SOAK_SECS=10` adds a
third boot and timed block/network/console I/O. `DISK=1` creates a fresh
partition and checks the marker in the host image after teardown. With
`DISK_IOMMU=vtd` or `DISK_IOMMU=amdvi` the **host** translates NVMe DMA;
the Linux guest still uses virtio. `DISK_REJECT=missing|malformed|ambiguous|overlap`
checks rejection before any VMM starts and verifies the image is unchanged.
`bash harness/hv/hv_net.sh` checks bidirectional TCP without an external NIC.
`HV_NET_GUESTS=2` runs it through two managers and verifies different payloads,
denied foreign destinations, and rejection of a forged source on each link.
`tools/build/b run harness/hv/hv_egress.sh` first runs a Linux reference,
then checks nested Linux DHCP, DNS, and bidirectional TCP through the OS
router. The peer is a separate Linux VM reached only over a private Unix
socket carrying Ethernet frames; neither VM has Internet access.
`--oracle-only` runs just the Linux reference.

### Linux guest audio

Sound is off unless explicitly granted with `opt/fsc/hv/sound`: `1` grants
one playback stream, `2` grants two playback streams mixed into one output,
`3` grants only capture, and `4` grants playback and capture. The selected
HDA codec must expose the granted direction. Each stream uses stereo S16_LE
at 48 kHz with 1024-frame periods and 2–8 periods per buffer. A playback
stream cannot open or read a capture stream. The option requires a
standalone Linux guest and cannot be combined with virtio-IOMMU, which uses
the same transport slot. Sound works with the virtio-mmio or PCI profile.

The QEMU harness uses a private WAV file; it does not access a host sound
server or microphone. Run `WORKDIR=<absolute scratch> tools/build/b run
bash harness/hv/sound/sound.sh oracle` first, then `nested` with the FSC
image and nested KVM. Use `PCI=1` for the nested PCI variant. The playback
proof checks the guest's ALSA result, absence of a capture device, and
every sample in a known stereo pattern in the QEMU audio output.

## Files

| file | contents |
|---|---|
| `os/vmx.fs` | vCPU layer: raw SVM/VMX stubs (generated from `scripts/hv_stubs.S` by `scripts/hv_stubs.sh`), per-CPU enable, VMCB/VMCS init, NPT/EPT build and free, register accessors, event injection, exit decode, `hvVcpuRun`, `hvVcpuLoad`/`hvVcpuPut` |
| `services/virtualization/hv_dev.fs` | device models as data in a VM block: x2APIC/LAPIC (TSC-deadline, one-shot, periodic), IOAPIC, PIT, 16550 UART, CMOS, PIC masks, MMIO instruction decode, guest page walk; the ring message codes (`HVM_*`) |
| `services/virtualization/hv_virtio.fs` | virtio-mmio transport (VMM side), virtqueue view for backends, the console / blk / net backend procs |
| `services/virtualization/hv_boot.fs`, `hv_compose.fs`, `hv_manager.fs`, `hv_control.fs` | boot grants, process wiring, resource accounting and control sessions |
| `services/virtualization/hv_vmm.fs` | VM creation, Linux boot protocol, MP table, CPUID/MSR policy, vCPU and VMM procs, teardown |
| `services/virtualization/hv_pci.fs`, `hv_vpci.fs`, `hv_msi.fs`, `hv_acpi.fs` | virtual PCI buses, virtio transport, interrupts and firmware tables |
| `services/virtualization/hv_viommu.fs`, `hv_viommu_dma.fs`, `hv_xhci.fs`, `hv_block.fs` | DMA translation and faults, USB controller and scoped block service |
| `harness/hv/hv_run.sh`, `mkinitrd.sh`, `hvtest_virtio.sh`, `hv_claim.sh` | boot test (test or linux mode, reboot / SMP / soak options), busybox initramfs builder, guest-side virtio checks, claimed-test wrapper (local by default) |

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
  32-bit. Negative values below `RING_CLOSED` encode complemented scoped
  message handles. The receiving ring identifies the source and reply path.
* **Shared memory**: guest RAM consists of independently allocated, aligned
  2 MiB chunks, never a GC heap. The VMM, vCPUs and virtio backends use the
  same NPT/EPT tree. Guest copies crossing a chunk boundary must translate
  the next chunk independently. A vCPU receives its CPU view, placement,
  TSC frequency and channels in its spawn root. Each vCPU keeps a private
  VM-block copy for its LAPIC, MSR sticky table and decode scratch.
  It allocates its own vCPU block: VMCB or VMCS, xsave areas, permission maps
  and a stub page.
* **No proc calls another's code.** Hook tables (none) would be per proc. ISRs
  are not involved: a host interrupt during guest execution is a #VMEXIT in
  the vCPU proc.

### Linux desktop in a native window

On a nested KVM host, run `tools/build/b run bash harness/hv/hv_desktop.sh`.
The headless test boots X11 on an ext4 disk, drives the outer keyboard and
mouse, compares guest pixels with the composed window, reboots Linux and
checks persistent data. Set `RECORD=1` to verify recorded output too.
Use `WORKDIR` with a fresh absolute directory outside the run pin to keep
artifacts. `INTERACTIVE=1` serves a Unix VNC socket at `$WORKDIR/desktop.sock`;
Alt+Enter toggles fullscreen. Type `finish` in the guest to halt.

`opt/fsc/hv/gpu=800x600` selects a virtio 2D scanout and virtual input.
The guest owns display resources, not host GPU registers. A modeset may
temporarily disable scanout without destroying the host window. For early
boot diagnostics, select `opt/fsc/hv/fb=800x600` **instead** for a reserved
linear boot framebuffer. `bash harness/hv/hv_fb.sh` checks that path.

### Message kinds

| ring | message | meaning |
|---|---|---|
| vCPU down | `HVM_IRQ \| vec \| level<<8` | IOAPIC delivery or a peer's fixed IPI: set IRR (and TMR) |
| vCPU down | `HVM_INIT`, `HVM_SIPI \| vec` | forwarded INIT / SIPI |
| vCPU down | `HVM_START \| mode` | reset the vCPU and run: vCPU 0 enters the loaded image, APs wait for SIPI |
| vCPU down | `HVM_PARK` | leave the guest, report per-reason exit counts and `HVM_PARKED` |
| vCPU down | `HVM_EXIT` | free the vCPU block and private VM block, report `HVM_GONE`, exit |
| vCPU down | request handle | reply to a read request: the result is at +56 |
| vCPU up | request handle (`HVR_PIO`, `HVR_MMIO`) | port I/O or device MMIO. Ordinary writes are posted; reads and virtio reset writes wait for a reply |
| vCPU up | `HVM_EOI \| vec` | EOI of a level-triggered vector: IOAPIC clears remote IRR and re-delivers if still asserted |
| vCPU up | `HVM_IPI \| vec \| mode<<8 \| target<<12` | IPI to another vCPU (fixed, lowest-priority, INIT, SIPI); self-IPIs stay local |
| vCPU up | `HVM_POWER \| off<<8 \| src<<12` | power state change. Off means waiting for SIPI or halted with IF=0; all off means power off |
| vCPU up | `HVM_CRASH \| src<<12` | triple fault, unhandled exit or failed entry: the VM stops (state 3) |
| vCPU up | `HVM_PARKED`, `HVM_GONE` (`\| src<<12`) | acknowledgements |
| backend down | setup message | queue geometry and a worker-bound DMA view; backend copies can resolve RAM only, not MMIO |
| backend down | `VIO NOTIFY \| q`, `RESET`, `EXIT` | doorbell, device reset, free and exit |
| backend up | `VIO IRQ \| slot` | used buffers added: the VMM sets ISR and pulses the IOAPIC pin |
| backend up | `VIO READY`, `FAILED`, `RESET_DONE`, `GONE` (`\| slot`) | backend startup, reset, and exit results; `FAILED` and `GONE` are final |

### Lifecycle

1. The VMM creates the VM (RAM, NPT/EPT) and waits for every vCPU to report
   `PARKED`. A vCPU that cannot enable SVM/VMX reports `CRASH` instead.
   Linux boots only after all required virtio backends report `READY`.
2. Boot N: load the image into guest RAM, send `START` to all vCPUs, then
   serve requests and timers. This ends at power off (all vCPUs off), reset
   (0xCF9, port 0x92, i8042 0xFE) or crash.
3. `PARK` to all, wait for `PARKED`. On reboot, wait for the backends to
   acknowledge reset before reloading Linux into guest RAM and starting boot
   N+1, up to `opt/fsc/hv/boots`.
4. Teardown: send `EXIT` to live vCPUs and backends and wait for the scheduler
   to retire every worker, including workers that failed startup. A final
   `GONE` or `FAILED` message alone does not establish that the ring is no
   longer in use. After retirement, free the rings, guest RAM, NPT/EPT tree,
   input buffer and VM block, then reap the dead procs. On timeout, keep the
   VM and its rings allocated rather than reclaiming memory a worker may
   still use. The teardown diagnostic reports free pages before and after
   the VM and pages retained by the host's stack-guard page tables.

Run `HV_INSTANCES=6 HOST_SMP=3 GUEST_SMP=2 harness/hv/hv_claim.sh test` to
exercise repeated creation and teardown in one host boot with worker slot reuse.

### vCPU scheduling

* A vCPU proc runs its guest in bounded slices: up to its LAPIC timer deadline
  or 2 ms, whichever comes first.
  * On VMX the slice is bounded by the preemption timer.
  * On SVM it is bounded by the host LAPIC one-shot (the scheduler's own
    timer) armed before VMRUN, with the INTR intercept.
* The proc yields at the end of a slice. SVM runs PAUSE natively.
* On HLT, or while waiting for SIPI, it sleeps in `sync (Recv down)` until
  a message arrives or its LAPIC deadline passes.
* Before every yield or sleep, `hvVcpuPut` VMCLEARs on VMX, so the proc can
  resume on another CPU. `hvVcpuLoad` is a no-op on the same CPU on SVM;
  on VMX it re-runs VMPTRLD and the host state.
* Per-CPU VMXON regions and SVM HSAVE areas are CPU state, allocated once
  under a lock (`hvCpuTable`).

## Guest platform

* **PCI profile**: `opt/fsc/hv/pci=1` selects ECAM, legacy CF8/CFC config
  access, ACPI discovery, INTx/MSI/MSI-X and modern virtio PCI. `pci-bridge=1`
  places the virtual USB controller behind a bridge. `iommu=1` enables guest
  translation for covered virtio devices; this does not assign host devices.
  Run `bash harness/hv/viommu_oracle.sh linux` then `nested` to compare
  the same guest driver, block transfers and mapping changes. Two domains
  use the same IOVA with different backing. The probe requires Linux fault
  events for foreign, write-only and unmapped addresses, then checks remapping.
  `bash harness/hv/xhci_linux.sh` uses a stock USB keyboard. `enumerate`
  exposes the virtual controller without test input; `nested` grants a single
  test keystroke and checks both evdev and the interrupt counter.
* **Default transport**: virtio-mmio at GPA 0xD0000000 + 4 KiB × slot. It is announced
  to Linux with `virtio_mmio.device=4K@addr:irq`, so the guest needs no ACPI,
  DT or PCI. Slots: 0 console (IRQ 5), 1 blk (IRQ 6), 2 net (IRQ 7).
* **virtio-net**: the isolated link connects the Linux guest to the OS
  network stack at 10.0.100.1 (10.0.101.1 for the second managed guest).
  By default it supplies no DHCP or forwarding. Each link accepts only its
  assigned Ethernet and IPv4 identity and cannot reach another guest's link.
  To delegate forwarding, attach a 12-byte `opt/fsc/hv/egress` fw_cfg file:
  version (`1`), zero-based launch index, TCP port (16 bits), service IPv4
  address, and DNS IPv4 address (zero if absent), in network byte order.
  Only the selected launch receives DHCP configuration and can connect to
  that TCP destination and optionally UDP port 53 at the named DNS address.
  The router masquerades these flows through the wired virtio uplink and
  admits only matching return traffic. An invalid grant leaves forwarding
  disabled. Run `harness/hv/isolation/run.sh oracle` and then `nested` under
  `tools/build/b run`, each with a fresh absolute `WORKDIR`, to compare the
  dual-guest policy against stock Linux routing and filtering.
* x2APIC is enabled from reset.
* MP table for the default profile (`acpi=off`).
* KVM CPUID signature with kvmclock (system time plus wall clock).
* TSC-deadline timer.
* PIT on IRQ0 → IOAPIC pin 2.
* 16550 at 0x3F8 (IRQ4).
* CMOS RTC only in the default profile. The PCI profile declares no CMOS RTC.
* No i8042 (only its reset command).
* Unknown MSRs raise #GP and are logged with the RIP. Known-harmless MSRs are
  kept as sticky values.
* CPUID: the host's, filtered. XSAVES is hidden. Leaf 0xD sub 0 and sub 1 EBX
  follow the guest XCR0.
* **Boot**:
  * Linux 64-bit boot protocol (≥2.12): the kernel loads at 16 MiB and is
    entered at +0x200 in long mode, with RSI = boot_params at 0x10000.
  * The boot identity map covers the first 4 GiB, plus the next GiB when
    the guest has high RAM. e820 places any RAM that would overlap the MMIO
    aperture at `0xC0000000..0xFFFFFFFF` above 4 GiB instead.
  * Command line at 0x20000 (with ` hvboot=N` appended), initrd near the top
    of low RAM.
* **Console**: guest serial output is relayed line by line as `[G<vm>] ...`, and
  hvc0 as `[H<vm>] ...`. Scripted input is fed into the UART RX FIFO, one
  line per shell prompt.

## Status and verdict matrix

### Native RBT, nested AMD SVM

`HOST_SMP=3 GUEST_SMP=2` gives the OS three CPUs and Linux two vCPUs.
The harness checks the vCPU workers land on host CPUs 1 and 2, leaving
CPU 0 for the VMM. With one host CPU the workers time-share it.
`GUEST_RAM_MIB` selects an even size from 64 to 4096 (default 512).
Use `MEMORY=2688 GUEST_RAM_MIB=2048` for a 2 GiB guest, or
`MEMORY=6144 GUEST_RAM_MIB=4096` for a 4 GiB guest. Guest RAM preferentially
uses host RAM above 4 GiB; host DMA allocations remain below 4 GiB.
The 4 GiB test checks Linux allocations above the guest MMIO hole and that
teardown returns the high host chunks.

* `GUEST_SMP=2 SOAK_BOOTS=3 SOAK_SECS=6 bash harness/hv/hv_claim.sh linux`
  passed three boots, two resets, virtio block, console and network I/O,
  an interactive shell command and power-off. Free pages at guest start
  were unchanged between boots two and three.
* `DISK=1 GUEST_SMP=2 DISK_IOMMU=vtd bash harness/hv/hv_claim.sh linux`
  and the `amdvi` variant passed reboot and host image verification.
  The host NVMe driver uses the remapper; the guest sees virtio-blk,
  not a PCI device assigned through an IOMMU.
* `CMDLINE='ignore_loglevel initcall_debug'` requires live kernel call and
  return records. The generated initramfs tags each userspace printk record
  with `HV-INIT:` and waits for serial acknowledgement before reset.
* `ASSIGN_EDU=vtd` or `ASSIGN_EDU=amdvi` runs a separate assignment test.
  Start with `bash harness/hv/edu_oracle.sh` under the pinned build runner
  for the Linux VFIO reference. Nested Linux then polls a directly mapped
  EDU register page, with one read and one write grant. The harness checks
  actual translations, the blocked write to a revoked page, guard contents
  and revocation on each boot. This is not general PCI enumeration, guest
  MSI delivery or simultaneous use of host NVMe and assigned EDU.

### Historical results

The historical baseline below used nested SVM on mdai. The OS runs as L1
and the guest as L2. The long soak numbers are not results for the current
RBT image.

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

* **Console load on SMP.** Run `GUEST_SMP=2 SOAK_SECS=5 bash harness/hv/hv_claim.sh linux`
  to check both CPUs across reboot with serial, disk and network traffic.
  `CMDLINE='ignore_loglevel initcall_debug'` is a separate stress case:
  reaching the shell is insufficient if Linux reports stalls or lockups.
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
* Serial traffic still costs a VM exit per character. SMP guests post TX
  data through rings, read LSR locally, and wait for the VMM to acknowledge
  changes to UART control state before returning to Linux.
* ACPI power-button shutdown requires the PCI profile and a guest listener.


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
   The host storage experiment below does **not** hand a PCI function to Linux.
3. **IOMMU** (VT-d / AMD-Vi) is required before any real DMA-capable device is
   given to a guest. The device must see guest-physical addresses, so an IOMMU
   domain mirrors the NPT/EPT (or shares it, with AMD-Vi v2 / VT-d nested
   translation). Without an IOMMU, the guest can DMA anywhere in host memory,
   which is unacceptable even for testing. Work items:
   * DMAR/IVRS parsing
   * context/device tables
   * domain page tables for selected guest DMA buffers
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

## DMA isolation tests (headless Q35 only)

Start with `harness/iommu/README.md`: the stock Linux driver must use strict
translation, and its NVMe or AHCI maps must agree with QEMU's translations
and the disk contents. This is a Linux reference boot, not nested Linux.

The native `scripts/storage/test_storage.sh q35-nvme-vtd q35-nvme-amdvi`
profiles boot from the test NVMe disk. `opt/fsc/iommu` enables a
single-requester domain using the sole ACPI remapper, with
no identity map for other devices. Do not use this configuration with the
desktop, hotplug or other DMA drivers. The NVMe profile skips AHCI; the
separate `q35-ahci-vtd` and `q35-ahci-amdvi` profiles select AHCI instead.
Queue mappings live for the controller lifetime; each data mapping belongs
to an outstanding command. The driver unmaps it before returning the buffer.
Partial-page requests use private staging pages.

`opt/fsc/iommu-test` also issues Identify to a revoked mapping. A posted write
can be dropped even if the NVMe completion reports success. The test requires
fault evidence, a byte-unchanged canary, and a successful second translation
of the same IOVA to a different physical page. The host checks QEMU's trace
independently and verifies the resulting files, raw sectors and untouched
partitions. On QEMU builds where AMD-Vi events omit the faulting address,
only the trace proves the denied IOVA.

For host interrupt remapping run `harness/iommu/run.sh intel-ir` or `amd-ir`
under the pinned runner, then `scripts/storage/test_storage.sh q35-nvme-vtd-ir`
or `q35-nvme-amdvi-ir`, respectively. Linux must receive remapped NVMe
interrupts. The native VT-d test requires a wrong-requester fault and valid
delivery. The AMD-Vi test requires delivery, revocation of that entry,
rejection of another MSI-X on the revoked entry, and recovery on a live
entry. QEMU does not report AMD-Vi interrupt aborts in the event ring, so
the trace must confirm the abort in addition to the native interrupt check.
Neither profile tests interrupt injection into a nested guest.

# models/gpu/qemu: QEMU with the in-process `fsc-pci-model` device

Device models run inside QEMU. A thin C device, `fsc-pci-model`
(`hw/display/fsc_intel_gpu.c`), `dlopen()`s a shared library that implements
the device-model ABI in `fakegpu_model.h`, plus the optional extensions in
`fsc_pci_model.h`. For the fake Intel GPU, that library is the F# model
compiled with NativeAOT. This replaces the out-of-process vfio-user server
(`models/gpu/Vfu`).

`fsc-intel-gpu` is the same device under its original name; existing command
lines work unchanged. Vendor, device, class, revision, subsystem IDs and BARs
all come from the model.

`fsc-platform-model` hosts the same kind of model with no PCI function, on
the ISA bus. It is for devices that sit on LPC/eSPI, such as an embedded
controller (see "Platform devices" below).

## Layout

| path | what |
|---|---|
| `build.sh` | builds everything from scratch (see below) |
| `qemu-version.sh` | pinned release: QEMU **11.1.4** (latest stable; 11.2 is still at rc), sha256, signing key |
| `patches/0000-*.patch` | standalone stock QEMU fixes for record/replay, xHCI and RTC, applied before the device patch |
| `patches/0001-hw-display-add-fsc-intel-gpu.patch` | the device plus its Kconfig and meson wiring (applied by `build.sh`) |
| `device/fsc_intel_gpu.c` | editable source of the device; `mkpatch.sh` regenerates the patch from it |
| `abi/fakegpu_model.h` | a verbatim copy of the agreed ABI v1 (identical to `models/gpu/Native/fakegpu_model.h`) |
| `abi/fsc_pci_model.h` | generic-device extensions (all optional exports): capability layout (host-built MSI/MSI-X, model-served PCIe/PM), subsystem IDs, extended host callbacks (`irq_mode`, level INTx, MSI-X mask query) |
| `stub/stub_msix_model.c` | C stub exercising those (installed as `prefix/lib/models/gpu/stub_msix_model.so`) |
| `test/fsc_msix_smoke.c` | guest module for it: PCIe caps, MSI-X on all vectors + mask/PBA, MSI, level INTx |
| `stub/stub_model.c` | C stub model for testing (installed as `prefix/lib/models/gpu/stub_model.so`) |
| `test/fsc_smoke.c`, `smoke.sh` | Linux guest smoke test (a kernel module and a busybox initrd) |
| `src/`, `build/`, `prefixes/`, `prefix` (symlink), `dl/` | generated (gitignored) |

## Build

**Shared builds go through track R's service:**
`tools/build/b path qemu` builds from this directory in a private tree and
prints the binary path. `tools/build/b publish qemu` swaps
`models/gpu/qemu/prefix` to the new build atomically. Run `./mkpatch.sh` first:
a from-scratch build applies `patches/`, not `device/`. To try a build
before publishing, run `QPREFIX=<that prefix> ./smoke.sh`. The steps below
describe `build.sh`, which `b` runs; do not run it by hand into the shared
`prefix`.

```sh
models/gpu/qemu/build.sh            # about 1 min on 18 cores; prefix about 400 MB (316 MB of that is firmware blobs)
```

The script does the following:

1. Fetches `qemu-11.1.4.tar.xz` into `dl/` and checks it against the pinned sha256. If gpg already has the release key, it also checks the signature.
2. Wipes and re-extracts `src/` and applies `patches/*.patch`.
3. Copies the ABI header into `src/hw/display/fakegpu_model.h`. It uses `models/gpu/Native/fakegpu_model.h` if that file exists, and the `abi/` copy otherwise. If the two differ, it warns.
4. Configures with `--target-list=x86_64-softmmu --enable-kvm --enable-slirp --disable-docs --disable-tools --disable-guest-agent`, with gtk, sdl, opengl, spice, virgl, xen and curses turned off.
5. Builds, installs into a staging tree and moves it to `prefixes/<stamp>/`,
   then builds the stub models there.
6. Checks the new tree, then switches the `prefix` symlink to it atomically
   (a rename). Runs that already started keep their files; a new run never
   sees a half-installed or missing binary. The newest three trees are kept.
   The first switch from the old plain `prefix/` directory uses
   `mv --exchange` and keeps that directory as `prefixes/legacy-*`.

`TMPDIR` points to the session scratchpad, never `/tmp`. `KEEP_SRC=1` gives
an incremental rebuild after you edit `device/fsc_intel_gpu.c`. Run
`mkpatch.sh` afterwards so that the patch stays the source of truth.

Build dependencies, all installed already: `libglib2.0-dev libpixman-1-dev
python3-venv libslirp-dev ninja-build flex bison pkg-config`.

## Device properties

| property | meaning |
|---|---|
| `model=PATH` | the model `.so`. It is required. It is loaded with `RTLD_NOW|RTLD_LOCAL|RTLD_NODELETE` and never unloaded. |
| `stolen-base=ADDR`, `stolen-size=SIZE` | override the graphics stolen-memory range. By default (size 0) the range comes from the model's optional `fakegpu_stolen_range` export (`--stolen-mb`/`--stolen-base`). |
| `stolen-e820=on\|off` | reserve the stolen range in E820. Default on. |
| `stolen-tolud=on\|off` | also hide the low RAM above the stolen range (see below). Default on. |
| `express=auto\|on\|off` | PCI Express function (4 KiB config space; 0x100+ goes to the model). `auto` (the default) follows the bus: PCIe on q35, conventional on `pc`/i440fx, which is the original behaviour. The PCIe capability itself is config bytes from the model. |
| `netdev=ID`, `mac=MAC` | NIC backend and MAC, for models that export `fakegpu_net_receive` (see below). |
| `aux-gsi=N` | auxiliary level interrupt line 0, wired straight to IOAPIC GSI N (16-23), for ACPI `Interrupt()` resources (see below). |
| `aux-gsi1..3=N` | auxiliary lines 1-3 (draft 10), same rules; distinct GSIs. |
| `log=FILE` | per-instance log for lines the model writes through `fsc_host_ext.log` (default stderr, prefixed `[id]`). |
| `ctl=CMD` | runtime command channel, settable while running (see below). Not a startup option. |
| `aux-gpe=N` | GPE input line 0 into the chipset GPE0 block, bit N (q35 0-63, pc 0-15; not 1-6). See "GPE input lines" below. |
| `aux-mmio-base=ADDR` | relocate the model's fixed MMIO windows as a block (window i lands at ADDR + (gpa_i − gpa_0)). |
| `isolate=auto\|on\|off` | load a private copy of the model `.so` (memfd). `auto`: only when another instance already loaded the same file. |
| `aperture-fast=on\|off` | GMADR aperture fast path (see below). Default on; it is active when the model exports `fakegpu_aperture_info`/`fakegpu_aperture_runs`. |
| `args=STRING` | CLI-style flags for the model, split on whitespace (space, tab, newline). `argv` holds only the flags, with no program name: `argv[0]` is the first flag. `argv[argc]` is NULL. Quoting is not supported. |

Example (the same flags the vfio-user backend took):

```sh
models/gpu/qemu/prefix/bin/qemu-system-x86_64 -accel kvm \
  -kernel vmlinuz -initrd initrd.cpio.gz -append "console=ttyS0 rdinit=/init" \
  -m 768 -smp 1 -vga none -net none -display none -nographic -serial stdio -no-reboot \
  -device fsc-intel-gpu,model=$PWD/models/gpu/Native/out/libfakegpu.so,args="--width 320 --height 200 --size 0x1000000 --bar2-size 0x10000000 --i915-virtual-edp --pci-msi-cap"
```

`-device` options are comma-separated. A literal comma inside `args` is
written `,,`. With JSON `-device '{"driver":"fsc-intel-gpu","model":...,"args":...}'`
no escaping is needed.

## What the device does

- **Identity.** Vendor, device and the 24-bit class come from the model, and
  so does the subsystem (it gets vendor and device again, as in the vfio-user
  frontend). The revision comes from the optional `fakegpu_revision`
  export; it is 1 when that export is absent. The Native model reports
  0x0C, ADL-S GT D0 / display C0: i915 logs "stepping C0". Interrupt pin A is set.
- **BARs.** Each one comes from `fakegpu_bar_info(i)` for `i < fakegpu_bar_count()`.
  `out->index` is the PCI BAR number. Sizes must be powers of 2.
  `flags & FAKEGPU_BAR_IO` (the former `pad` field) makes an I/O-space BAR
  (4..256 bytes; accesses of 1/2/4 bytes go to the model), e.g. ADL-S's
  64-byte BAR4. A BAR can be
  64-bit or prefetchable. Each BAR is an MMIO region with 1/2/4/8-byte
  accesses (`.valid` and `.impl` both 1..8, unaligned allowed). Accesses go
  to `fakegpu_bar_read`/`write` as a little-endian byte buffer. The regions
  are not lockless, so the BQL is held.
- **Config space.** This is a conventional PCI device, so config space is
  256 bytes. QEMU owns 0x00-0x3f and the MSI capability window at 0x80-0x97
  (MSI: 1 vector, 64-bit, no per-vector masking).
  - Reads of any other offset go to `fakegpu_config_read` first. Unclaimed
    reads (return value 0) come from QEMU's copy, where 0x40-0xff (outside
    MSI) is writable like RAM, as in the vfio-user frontend.
  - Every write is applied by QEMU first: BAR sizing and mapping, command
    register, MSI enable. Then it is forwarded to `fakegpu_config_write` in
    pieces of at most 4 bytes that stay inside one dword. This includes
    header, BAR and MSI writes, which the model sees as raw values (for
    example 0xffffffff during BAR sizing).
- **Host callbacks.**
  - `dma_read`/`dma_write` call `pci_dma_read`/`pci_dma_write`. They return 0
    on success and -1 otherwise. Real-hardware semantics apply: DMA fails
    while the guest has not set Bus Master Enable.
  - `irq_raise(v)` calls `msi_notify(v)` when MSI is enabled. Otherwise it
    pulses INTA# (`pci_set_irq` 1 then 0).
  - `clock_now_ns` returns `qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL)`.
  - `timer_arm(due)` uses one `QEMUTimer` on the virtual clock: `timer_mod`
    to arm it, `timer_del` when `due < 0`. When it expires it calls
    `fakegpu_on_timer`. The timer already exists during `fakegpu_create`.
  - `ram_region_*` lists every top-level alias of `machine->ram` in the
    system address space. On `pc` that is `ram-below-4g` at 0 and, once RAM
    is larger than the low window, `ram-above-4g` at 4 GiB. Examples: 768 MiB
    gives one region, [0, 0x30000000). 5 GiB gives [0, 0xc0000000) and
    [0x100000000, +0x80000000).
- **Lifecycle.**
  - Realize runs `dlopen`, the symbol and ABI-version checks,
    `fakegpu_create`, the config, BAR and MSI setup, and then
    `fakegpu_start`.
  - Device reset (the hold phase) calls `fakegpu_reset`. QEMU's own machine
    reset at startup causes this, so the model sees create, start, reset
    before the guest runs.
  - An exit notifier (`qemu_add_exit_notifier`) calls `fakegpu_stop` exactly
    once, with the BQL held.
  - Unrealize calls stop if it has not run yet, then `fakegpu_destroy`.
- **Threading.** Every model entry point runs under the BQL. `irq_raise`
  takes the BQL itself if a model thread calls it without the BQL (that is
  off-contract). The DMA callbacks must not be called from foreign threads,
  because those threads are not registered with RCU.

### GMADR aperture fast path

BAR2 (GMADR) offset X is GGTT address X. The model translates it through
the PTE at BAR0 0x800000 + (X >> 12) * 8 (`models/gpu/Core/Aperture.fs`).
Sending every access to the model costs one MMIO exit each. With the two
optional exports (`fakegpu_aperture_info`, `fakegpu_aperture_runs`), the
device turns the aperture BAR into a container:

- **Priority 0:** the old MMIO region, the slow path.
- **Priority 1:** a RAM alias (`memory_region_init_alias` of guest RAM) for
  every run of aperture pages whose valid system-memory PTEs map
  consecutive guest-RAM pages. These pages run at plain RAM speed under
  TCG or KVM. Runs are split at RAM-region boundaries and skip 0xA0000–0xFFFFF.
  At most 4096 aliases are installed; any further runs use the slow path.

Coherency is never stale; correctness never depends on the guest flushing:

1. Any BAR0 write that touches the PTE array drops every alias in one
   memory transaction and marks the run table dirty.
2. The next slow-path access rescans the PTEs (`fakegpu_aperture_runs`)
   and translates exactly.
   - Pages in a run are read or written in guest RAM directly through
     `address_space_memory`. This is CPU traffic, so it does not depend on
     PCI bus mastering.
   - Any other page (invalid or local-memory PTE, or a PTE that points
     outside RAM) goes to `fakegpu_bar_read`/`write`. That keeps the model's
     semantics: writes dropped, reads 0, and the `aperture_unmapped` lint.
3. Aliases are reinstalled when:
   - the guest writes GFX_FLSH_CNTL (BAR0 0x101008), as our OS does after
     PTE updates;
   - 256 slow-path accesses have happened since the last PTE write
     ("promotion"). Linux i915 on Gen12 never writes GFX_FLSH_CNTL, so
     without this the Linux gates got no aliases at all;
   - the device is reset;
   - the model starts (seed state).

Between a PTE write and the next flush or promotion, aperture traffic is
exact but slow.
Aperture accesses no longer reach the model, so they do not appear in its
`--trace-access` output or JSONL trace.
`aperture-fast=off` restores the old all-MMIO behaviour. On exit, QEMU prints
counters for rebuilds, scans and slow-path accesses.

Guest benchmark: `test/apbench.c` (static binary; `EXTRA_BIN=... GUEST_CMD="/bin/apbench 32" NOMOD=1 ./smoke.sh`).

### Graphics stolen memory in E820

Real firmware reports Intel DSM ("stolen memory") as reserved. Otherwise
the OS can allocate it before the i915 early quirk reserves it; KASLR
sometimes places the kernel there. During realize, the device does two
things:

1. It cuts the range out of the E820 RAM entries and adds it as
   `E820_RESERVED`. A new helper, `e820_reserve_ram_range()` in
   `hw/i386/e820_memory_layout.c`, does this.
2. It does so before machine-done, which is when `pc_machine_done` hands
   `etc/e820` to fw_cfg. The device is cold-plug only. If E820 is already
   final, it warns and reserves nothing.

SeaBIOS (`int 15h e820`) and Linux direct boot then see the hole as
reserved.

**OVMF** reads `etc/e820` differently (`OvmfPkg/Library/PlatformInitLib/MemDetect.c`):

- Low memory is a single system-memory HOB, [1 MiB, end of the highest
  below-4G RAM entry).
- Reserved entries become `EFI_RESOURCE_MEMORY_RESERVED` HOBs. The DXE GCD
  drops any of them that overlaps memory it already added as system memory.

So a hole in the middle of low RAM would still show up as Conventional in
the UEFI memory map; this was checked.

Real Intel platforms place DSM directly below TOLUD, so there is no RAM
between stolen memory and the PCI hole. With `stolen-tolud=on` (the
default), the device copies that layout: any low RAM above the stolen range
is also marked `E820_RESERVED`, and QEMU prints a warning with the amount
hidden. The UEFI memory map then shows the stolen range as `Reserved`.

To lose no RAM, put stolen memory at the top of low RAM:
`--stolen-base = min(-m, 3 GiB on pc) - stolen size`.

### Generic models: capabilities and interrupts (`fsc_pci_model.h`)

All of the following is optional. A model without these exports gets the
original GPU layout: MSI at 0x80 (one 64-bit vector), INTA#, subsystem IDs
equal to vendor/device, and no MSI-X.

- **`fakegpu_pci_caps`** chooses where QEMU builds MSI (offset, vectors,
  64-bit, per-vector mask) and MSI-X (offset, vectors, table BAR/offset,
  PBA BAR/offset). It also sets the INTx pin (0 = none) and
  `model_cap_head`.
  - The list is 0x34 → MSI-X → MSI → `model_cap_head` → the model's own
    chain.
  - QEMU owns the header and the bytes of its two capabilities. Every
    other offset is answered by `fakegpu_config_read`, so a PCIe
    capability (link status, device control) and extended capabilities at
    0x100+ are plain model bytes.
  - The MSI-X table and PBA are overlaid on the model's BAR (a container,
    as for the aperture). QEMU serves them, including masking and pending
    bits; the rest of that BAR still goes to the model.
- **`irq_raise(vector)`** sends MSI-X entry `vector` when MSI-X is enabled
  (masked: pending bit, delivered on unmask), otherwise MSI vector `vector`,
  otherwise an INTx pulse.
- **`fakegpu_attach_host_ext`** gives the model:
  - `irq_mode()`;
  - `irq_set_level(level)`: a real level-triggered INTx pin, gated off
    while MSI or MSI-X is enabled;
  - `msix_vector_masked(v)`.
- **`fakegpu_subsystem`** sets the subsystem vendor/device IDs.

Verified with `MSIX=1 ./smoke.sh` (and `MACHINE=q35`). The stub exposes an
I226-like layout: PM at 0x40, MSI at 0x50, MSI-X (8 vectors, BAR3) at 0x70,
PCIe v2 at 0xa0, and a Device Serial Number extended capability. lspci shows
all of them; the DSN appears on q35 only. The guest module checks:
- PCIe link status through `pcie_capability_read_word` (5 GT/s x1);
- all 8 MSI-X vectors;
- mask → PBA → unmask delivery;
- MSI;
- level-triggered INTx (the handler deasserts it, with no storm) plus a
  pulse.

### NIC models (netdev)

A model that exports `fakegpu_net_receive` is a QEMU NIC client:
`-netdev user,id=n0 -device fsc-pci-model,model=...,netdev=n0,mac=...`.
The contract is in `fsc_pci_model.h`:

- **TX:** `net->send(frame)` is synchronous and returns 1 when the frame was
  accepted or queued.
- **RX:** `fakegpu_net_receive` returns `len` when it consumed the frame, or
  0 when there is no room. On 0, QEMU queues the frame until the model calls
  `net->rx_ready()`.
- **No re-entrancy:** `rx_ready` only schedules a bottom half. Frames that
  the backend answers synchronously from inside `send` (slirp does this for
  ARP and ICMP) are also queued and delivered after the model call returns.
  RX happens only between start and stop.
- **Link:** `fakegpu_net_link_changed` can arrive at any time outside a
  model call, including before start. Models latch it.

The stub's NIC test sends 4 ARP requests to the user-net gateway into a
2-slot RX ring. All 4 replies arrive, 2 are refused and redelivered, and 0
re-entries are detected.

### Several models in one VM

Every instance has its own model handle, timer, NIC, aux line and log. Its
messages are prefixed `type[id]`, and the model sees `instance_id`. If a
second instance names a `.so` that is already loaded, it gets a private copy
(a memfd loaded through `/proc/self/fd/N`), so library globals and a
NativeAOT runtime are never shared.

`MULTI=1 ./smoke.sh` (also `MACHINE=q35`) runs the GPU stub plus two
`stub_msix` instances of the same `.so`, each with its own netdev, MAC, aux
GSI and `log=` file. Both copies report "library instance #1".

### Auxiliary GSI and ACPI-described children (I2C-HID touchpad)

`aux-gsi=N` plus `fsc_host_ext.aux_irq_set_level(opaque, 0, level)` drives
IOAPIC pin N as a level line (1 = asserted):

- It is independent of MSI and INTx, and is deasserted on reset.
- QEMU's IOAPIC ignores the polarity bit, so `ActiveLow` or `ActiveHigh` in
  `_CRS` both work.
- The device refuses to start if any PCI device's INTx can reach N. It
  checks at realize, and again once all devices exist, where a conflict is
  fatal.

Which N to use:

| machine | PCI INTx routing | free GSIs | use |
|---|---|---|---|
| `pc` (i440fx) | PIIX PIRQ A–D go to ISA IRQs below 16 | 16–23 | 20 |
| `q35` | root-bus slots 0–24: PIRQ E–H = GSI 20–23 (slot s, INTA# gives 20 + s % 4); slots 25–31 (ICH9: AHCI and SMBus on 16) use PIRQ A–D = GSI 16–19 | 17–19 unless something in slots 25–31 uses them | 19 |

QEMU's IOAPIC has a fixed 24 pins.

The ACPI node needs nothing from the device; a per-run `-acpitable` SSDT is
enough. QEMU's DSDT already contains `Device(\_SB.PCI0.S<devfn, 2 hex
digits>)` with `_ADR` for every root-bus device on both pc and q35; for
example, `addr=05.0` gives `\_SB.PCI0.S28`. Linux binds that node as the PCI
device's companion, so a child goes into its scope:

```asl
External (\_SB.PCI0.S28, DeviceObj)
Scope (\_SB.PCI0.S28) { Device (TPD0) { Name (_HID, "...") Name (_CID, "PNP0C50")
  Name (_CRS, ResourceTemplate () {
    I2cSerialBusV2 (0x2C, ControllerInitiated, 400000, AddressingMode7Bit, "\\_SB.PCI0.S28", 0, ResourceConsumer, , Exclusive, )
    Interrupt (ResourceConsumer, Level, ActiveLow, Exclusive, , , ) { 19 } }) } }
```

This was verified on pc (GSI 20) and q35 (GSI 19) with `iasl` and
`-acpitable file=...`: the guest shows `\_SB_.PCI0.S28_.TPD0`, the PCI
device's `firmware_node` is `S28`, and the aux GSI delivers as an exclusive
level IRQ.

### Fixed-address MMIO windows (`fakegpu_aux_mmio_*`, draft 4)

These are for registers that real hardware decodes outside any BAR, such as
the ADL PCH GPIO communities (SBREG) that `pinctrl-alderlake` ioremaps from
`_CRS Memory32Fixed`:

- Each window is a system-memory region at priority 1, above the PCI
  address space.
- Accesses are 1, 2 or 4 bytes and always decoded: the PCI COMMAND register
  and D-state do not gate them.
- Startup is refused if a window overlaps any of: RAM, IOAPIC, HPET,
  LAPIC/MSI, q35 RCBA (listed statically because firmware enables it
  later), TPM, intel-iommu or amd-iommu, a BAR, another window, or the
  32-bit PCI hole where firmware assigns BARs.
- The check runs at realize and again when the machine is complete. Each
  window is logged.

T's default addresses, 0xfed50000/60000/70000/80000 (4 × 64 KiB), are free
on pc and q35 with SeaBIOS and OVMF. This was checked against QEMU's memory
map and against what the guest sees: `/proc/iomem`, the e820/UEFI map, and
the ACPI `PNP0C02` reservations. The only fixed region nearby is amd-iommu
at 0xfed80000, which we don't use; the check catches it.

`MSIX=1 ./smoke.sh` (with `MACHINE=q35` and/or `FW=ovmf`) maps 4 windows
from the stub. The guest module turns PCI memory decode off, then reads and
writes each window with 1, 2 and 4-byte accesses.

### Runtime control: `ctl` (`fakegpu_control`, draft 5)

```
QMP: {"execute":"qom-set","arguments":{"path":"/machine/peripheral/gpu0","property":"ctl","value":"unplug"}}
HMP: qom-set /machine/peripheral/gpu0 ctl replug      (ctl "replug" also works: one quote pair is stripped)
```

- `<id>` is the `-device id=`.
- The device passes the string to the model's optional
  `fakegpu_control(m, cmd)`, with the BQL held and never re-entrantly.
- The qom-set fails, with an error naming the command and its return code,
  if the export is missing, the call returns nonzero, or the device is not
  running.
- `qom-get ... ctl` returns the last `<cmd> -> <rc>`.
- The command syntax belongs to the model. For the GPU (G1) it is the same
  as its file channel: unplug/plug/replug/edid/irq-hpd/link-loss/knobs/status.
- Tested with the stub over both QMP and HMP. The stub accepts
  `status`, `irq N` and `fail`.

### Fixed I/O ports (`fakegpu_aux_io_*`, draft 6)

These are the port twin of the aux MMIO windows, for example an ACPI EC at
0x62 (data) and 0x66 (command/status).

- The model exports `fakegpu_aux_io_count/_info/_read/_write`, with up to 8
  windows of 1 to 256 ports each.
- Windows are mapped in the system I/O space and are always decoded.
- Accesses are 1, 2 or 4 bytes.
- The ports are architectural, so there is no relocation property.
- Realize, and again machine-done, refuse a window that overlaps any other
  I/O region (i8042 0x60/0x64, PIT speaker 0x61, a PCI I/O BAR, another
  window, and so on).
- 0x62 and 0x66 are free on pc and q35. This is checked by the platform smoke
  on both machines.

### GPE input lines (`fsc_host_ext.gpe_set_level`, draft 6)

`aux-gpe=N` gives the model `gpe_set_level(opaque, 0, level)`, which acts
like a PCH GPI routed to GPE0:

- level 1 sets GPE0_STS bit N;
- while the line stays 1, a guest write-1-to-clear re-sets the bit;
- level 0 leaves a latched bit alone.

The chipset is found automatically: ICH9 on q35 (64 GPEs) or PIIX4 on pc (16).

QEMU's `hw/acpi/core.c` is patched in two ways:

- `acpi_gpe_set_input` holds the input level;
- `acpi_update_sci` ORs `STS & EN` over the whole block. Stock QEMU only
  looked at GPE 0-7, so a bit like 0x16 never raised an SCI.

Realize refuses:

- a bit beyond the block;
- QEMU's own GPE bits 1-6 (PCI/CPU/memory hotplug, NVDIMM, vmgenid,
  power-down);
- a bit another fsc device already uses.

The ACPI side belongs to the model: a `\_GPE._Lxx` method in its per-run
SSDT, passed with `-acpitable file=...` (xx = N in hex). The host deasserts
the line on reset. The log line is `aux gpe line 0 -> GPE0 bit N (ich9|piix4)`.

### Platform devices: `fsc-platform-model` (draft 6)

```
-device fsc-platform-model,id=ec0,model=ec.so,aux-gpe=7,log=ec0.log[,aux-gsi=N][,aux-mmio-base=..][,args=..]
```

This is an ISA device with no PCI function. It works with `-device` on pc
and q35.

- Required exports: only the life-cycle ones (abi_version, create, destroy,
  reset, start, stop, on_timer, passed).
- The PCI identity, BAR and config exports are not looked up.
- Available: aux I/O and MMIO windows, aux GSI and GPE lines, the timer, the
  log, `ctl` and `isolate`.
- `irq_mode` returns `FSC_IRQ_NONE`, and `irq_raise` is a no-op.
- DMA goes straight to guest physical memory.

Test stub: `stub_platform_model.so`, an EC-like model on ports 0x62/0x66
with a GPE line and an aux MMIO window. Its register map is at the top of
`stub/stub_platform_model.c`. The test is
`PLATFORM=1 [MACHINE=q35] [GPE=N] smoke.sh`. It generates an SSDT whose
`_Lxx` acks the stub, and checks two things:

- each assert runs the method exactly once;
- an input held high across the guest's STS clear re-latches and runs it
  a second time (level semantics).

### Stock QEMU regressions

Run from `models/gpu/qemu` with Python 3, GNU `as` and `objcopy`. The binary
must include x86 TCG and qtest. No guest kernel, KVM, or fsc devices are
needed. For an uninstalled QEMU, add `-L /path/to/qemu/pc-bios` if needed.

```sh
python3 -I test/qemu_regressions.py /path/to/stock/qemu-system-x86_64
# In a private, clean QEMU 11.1.4 source tree, apply only these patches:
for p in "$PWD"/patches/0000-*.patch; do patch -d "$QEMU_SRC" -p1 -F0 <"$p"; done
ninja -C "$QEMU_BUILD" qemu-system-x86_64
python3 -I test/qemu_regressions.py "$QEMU_BUILD/qemu-system-x86_64" --helper device/rr/fsc-rr
# Or exercise the normal device build through b:
test/gate_smokes.sh regressions
```

Use `-k rr`, `-k xhci` or `-k rtc` to isolate a failure. The IDE ROM
checks the ATAPI signature after reset and reports a still-busy drive as
`B`. It compares `sleep=off` against no recording and `sleep=on`. The
xHCI test stops a pending keyboard interrupt transfer twice, with only a
doorbell between stops. The RTC test advances VM time on `pc` and `q35`
and checks PM1 status, SCI masking and acknowledgement in S0. For the
Linux suspend/resume test use `test/gate_smokes.sh s2idle`.

### Record/replay (reproducing flaky runs)

Any run can be recorded with QEMU's deterministic record/replay
(`-icount rr=record`):

```sh
FSC_RR=record <any harness or smoke command>                # or RR=record
models/gpu/qemu/rr replay <run dir> [--gdb[=PORT]] [--no-check]  # replay standalone
FSC_RR=replay RUN=<failed run dir> <the same harness command>  # replay in the harness
```

**How it works.** With `FSC_RR`/`RR` set, QEMU's `main()` re-execs through
`PREFIX/libexec/fsc-rr` (source: `device/rr/fsc-rr`). When the variable is
unset, nothing changes. The helper rewrites the command line:

- the accelerator becomes TCG (`-cpu host` becomes `max`);
- `-icount shift=auto,rr=record` is added (`FSC_RR_ICOUNT` overrides the
  icount part; an existing `-icount` is kept and extended);
- every block `-drive` is placed behind a `blkreplay` node;
- every `-netdev` gets a `filter-replay`.

It writes `RUNDIR/rr-<stamp>-<pid>/`, where RUNDIR is the directory of
QEMU's stdout/stderr log file, or else `FSC_RR_DIR`, or else the cwd. That
directory holds:

- `replay.bin`;
- `manifest.json`;
- `cmdline.txt`;
- the input files named on the command line: hardlinks, or copies for files
  inside the run dir;
- the writable drive images and vvfat directories as they were at start.

**Replay** runs the recording's own QEMU binary.

- Inputs come from the saved copies, and drives from fresh copies, so a
  recording can be replayed any number of times.
- Paths under the old run dir are mapped to the replay's output dir (that
  is, `log=` files and the serial output).
- Server sockets get `wait=off`.
- Standalone replay uses a unique `rr-.../replay-<stamp>-.../` directory
  or an empty `--out DIR`. It checks recorded stdout/stderr, serial and
  debug console files, and declared fsc device logs, including nested
  paths. The first differing line and byte are reported. Missing files
  or no recorded output to compare fail the check; `--no-check` explicitly
  skips comparison. `--helper` above tests replay after a run-local input
  is overwritten and checks that changed and missing logs fail.
- In-harness replay (`FSC_RR=replay RUN=...`) replaces each QEMU of the
  command with the matching recording: same machine and `-device` list, in
  recording order; `FSC_RR_PICK=<rr dir>` forces a choice. The harness then
  computes its verdict on the replayed output.
- `--gdb` starts the replay stopped with a gdbstub, for forward debugging.
  Reverse debugging would also need `rrsnapshot` and a qcow2 disk; this is
  not wired up.

**What is replay-safe in the fsc devices:**

- model timers run on `QEMU_CLOCK_VIRTUAL`;
- the NIC's flush bottom half uses `replay_bh_schedule_event`;
- incoming packets are recorded by `filter-replay`;
- `ctl` commands go through a per-instance null chardev registered with
  replay, so they are logged as events and re-delivered at the same
  instruction count. Under rr, `qom-set ctl` is therefore asynchronous: it
  returns before the command runs, and the result is in the log and in
  `qom-get ctl`. During replay, live `ctl` commands are ignored.
- Guest input via QMP/HMP is recorded by QEMU itself.

**Not covered:**

- `set_link` (also not covered in stock QEMU);
- `-nic` (no netdev id to filter);
- `-blockdev`;
- models that break the rules in `fsc_pci_model.h` ("Record/replay": no
  threads, no wall clock).

All in-QEMU models (GPU, NIC, HID, EC) follow those rules.

**Retention.** A `replay.bin` is 10 MB to 1 GB per run (OS runs are the
big ones). Every record start, and `fsc-rr gc`, collects the global index at
`~/.cache/fsc-rr/index`:

- a recording whose run passed is deleted. The verdict is found b-slim
  style: `summary.txt` `CHECK:`, or `result.txt` `rc=`/`fail=`, in the run
  dir or up to 3 parents.
- finished recordings are compressed to `replay.bin.zst` (replay
  decompresses into its work dir);
- only the newest `FSC_RR_KEEP` (3) non-passing recordings are kept, and at
  most `FSC_RR_MAX_GB` (8) in total;
- a recording with no verdict yet stays for 30 minutes;
- below `FSC_RR_MIN_FREE_GB` (15) free disk, QEMU runs without recording.

`b slim --pass` should also drop `rr-*/` so a pass is cleaned at once.

**`sleep=off` (QEMU bug, patched here).** Upstream QEMU (11.1.4 and master
as of 2026-12) processes queued replay events (`replay_async_events`: BH
oneshots, block, char and net events) only in `icount_account_warp_timer`,
which returns at once when `-icount sleep=off`. So under `rr=record` such
events never run: on `pc` the PIIX IDE soft reset never completes and SeaBIOS
hangs probing the empty CD-ROM, and ctl commands, filter-replay network
frames and blkreplay completions would stall the same way. Our tree patches
`accel/tcg/icount-common.c` (`patches/0000-1-icount-replay.patch`) to process the events without
the warp when sleep is off. No upstream issue or fix was found. Nothing has
been filed: that needs the user's OK.

**Checked**, all with replays IDENTICAL to the recording:

- the GPU smoke;
- `MSIX=1` (slirp ARP with flow control, MSI-X, INTx, aux GSI/MMIO);
- `MULTI=1` on q35;
- `PLATFORM=1` on q35 (GPE 0x16);
- live `ctl` commands injected over HMP during recording (the GPE SCI count
  matched);
- in-harness replay of the MSIX smoke, which passed.

Overhead (measured 2026-12-14, TCG, one VM per run):

| run | plain | record | replay | replay.bin |
|---|---|---|---|---|
| linux probe, q35 (`sleep=off`) | 26.9 s | 36.8 s (+37%) | 26 s | 2.4 MB |
| linux probe, pc (measured with sleep forced on, before the icount fix) | 22.8 s | 41.3 s (+81%) | 61 s | 39 MB |
| device smokes | 6-10 s | 10-20 s | 10-40 s | 10-66 MB |
| OS multi run | | | | ~1 GB |

zstd -3 shrinks a smoke recording about 70x (18 MB to 254 KB).
Always-record is affordable for q35 items: about +40% wall time, a few MB
each, deleted on pass. OS runs
make about 1 GB each, so keep them under the retention caps (or record them
only on a retry).

### Exit ordering

QEMU runs exit notifiers from an `atexit` handler. That handler is registered
first, in `qemu_init_subsystems`, so it runs **last**: after `qemu_cleanup()`
(`vm_shutdown`, block and net teardown, `user_creatable_cleanup`). Guest RAM
is still mapped at that point, including a user-created
`memory-backend-memfd`, because the machine still holds a reference to it.
`smoke.sh` checks this for all four endings: guest `sysrq-b` under
`-no-reboot` (as the harness does), HMP `quit`, guest poweroff, and a memfd
backend with 5 GiB. In each case the stub's `fakegpu_stop` reads guest RAM
with rc=0.

There is one consequence for the model library: **any `atexit`/`__cxa_atexit`
handler that the library registers runs *before* `fakegpu_stop`**, because it
is registered later. Do not tear down state in such handlers that `stop`
still needs.

## Smoke test

```sh
models/gpu/qemu/smoke.sh                        # END=sysrq-b (default) | quit | poweroff
MEMFD=1 MEM=5120 models/gpu/qemu/smoke.sh       # memfd backend, RAM above 4G
APPEND=pci=nomsi NAME=smoke-intx models/gpu/qemu/smoke.sh   # INTx fallback
MSIX=1 NAME=msix-pc models/gpu/qemu/smoke.sh                 # generic fsc-pci-model + stub_msix_model
MSIX=1 MACHINE=q35 NAME=msix-q35 models/gpu/qemu/smoke.sh    # same as a PCIe function
PLATFORM=1 NAME=plat-pc models/gpu/qemu/smoke.sh             # fsc-platform-model: EC ports, GPE 7, aux MMIO
PLATFORM=1 MACHINE=q35 GPE=0x16 NAME=plat-q35 models/gpu/qemu/smoke.sh   # GPE beyond byte 0 (whole-block SCI)
MODEL=/path/libfakegpu.so ARGS="..." models/gpu/qemu/smoke.sh
```

Run files go to `models/gpu/runs/Q-<name>/`: `qemu.log`, `summary.txt`,
`result.txt` and `cmdline.txt`. The run is headless (`-display none`, and
`DISPLAY` is unset). It uses TCG unless `/dev/kvm` is usable. The guest is the
host's `/boot` kernel (cached in `models/gpu/runs/.kernel`) with a busybox initrd
that contains `lspci` and the `fsc_smoke.ko` test module. The module:

- does BAR0/BAR2 roundtrips at all sizes;
- checks the model-claimed config registers;
- allocates an MSI;
- has the stub DMA-read a guest buffer, checked by FNV hash, and DMA-write a
  pattern back;
- runs the stub's timer at 1 ms for 500 ms with IRQs on.

The run passes when the guest prints `fsc_smoke: RESULT PASS` and the stub
prints `[stub-model] PASS` from `fakegpu_stop`.

The stub's register map is documented at the top of `stub/stub_model.c`.
The stub also takes `--stolen-mb`/`--stolen-base`.

The smoke guest prints the early E820 dump and `/proc/iomem` (`[e820]` and
`[iomem]` lines). The following variants were used to check stolen memory:

```sh
NOMOD=1 MEM=1024 MODEL=models/gpu/Native/.../libfakegpu_model.so ARGS="--stolen-mb 64 --pci-msi-cap" ./smoke.sh
QEMU_EXTRA="-global fsc-intel-gpu.stolen-e820=off" ...        # control: KASLR can land in stolen
QEMU_EXTRA="-drive if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd" APPEND=efi=debug ...
```

`test/find_efi_mmap.py` finds the UEFI memory map that a UEFI OS received
in an HMP `pmemsave` dump of guest RAM, and prints it.

## Draft 10: alternate host bridge, BAR RAM alias, stolen pointer

- `-global mch.x-alt-id=1022:1630[:RR[:SSVV:SSID]] -global mch.x-alt-model=ID`
  (q35): firmware sees the Q35 MCH; the fsc device with `id=ID` calls
  `fsc_host_ext.host_bridge_switch(opaque, 1)` (e.g. from an aux I/O write
  in `\_SB._INI`) and 00:00.0 then reads as the alternate identity, with
  config 0x60-0x6f / 0xb8-0xbf served by `fakegpu_hostcfg_read/_write`
  (an AMD root complex's SMN index/data for amd_nb / amd_pmc).  Every reset
  restores Q35.  S3 resume firmware writes PCIEXBAR into the switched window,
  so this mode is s2idle-only.  The realize-time check fails if `ID` names
  no fsc device.
- `fakegpu_bar_ram_alias`: a BAR range that is plain guest RAM (an APU's
  carve-out through BAR0) is overlaid with a RAM alias; CPU accesses never
  reach the model.
- `fakegpu_stolen_attach`: the model gets a host pointer to its stolen
  range (no dma_read/_write); TCG does not see those writes as code
  changes.
- Tested by `MULTI=1 MACHINE=q35` (stub `--hostcfg --stolen-mib 4` on nicA,
  `aux-gsi1` on nicA).

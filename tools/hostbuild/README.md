# tools/hostbuild: the host build (layer v1 portability gate, track RB6)

The OS layer (docs/handoff/RC/layer/v1) compiled for .NET and run on a simulated machine, so drivers
compile and get unit tests without a VM, and a driver that reaches past the layer does not compile.

```sh
B_PRIORITY=rbt tools/build/b slot -- tools/hostbuild/build.sh .     # build + run the host tests (gates)
B_PRIORITY=rbt tools/build/b slot -- tools/hostbuild/meter.sh .     # host-clean N/M (after build.sh)
```

The build goes to `.cache/hostbuild` (or the second argument), never into the tree.

## Pieces

| piece | what |
|---|---|
| `layer/HostMem.fs` | the simulated machine. RAM is sparse 4 KiB pages with a guard page after each allocation. The kernel sees RAM at `KvaBase + phys` and devices at `DmaBase + phys`, so a kernel/physical/bus address mix-up faults (`HostFault`). MMIO windows sit behind physical BARs (`addWindow`, `Raw.mmioMap`); port I/O has its own registry. |
| `layer/VirtualClock.fs` | the only clock. Busy-waits (`Raw.pause`), polls and idle waits advance it, so timeouts are deterministic and take no wall time. Device models schedule events on it. |
| `layer/Raw.fs` | `module internal Raw`: every val of raw.fsi over HostMem and the clock. Drivers live in another assembly, so `open Raw` there is FS0039 (checked by the RawProbe step). |
| `layer/OverlayAccess.fs`, `gen/` | the overlay generator. Every `[<RawOverlay>]` record becomes a class over a raw address in a host copy of its file, using rbt's RawOverlay layout (declaration order, natural alignment, `[<Bits N>]` in 32-bit containers). Only the declaration is replaced. `Raw.structAt` / `Raw.overlaySizeOf` build views. Writes `overlays.tsv` with every field's offset. |
| `layer/HostIrq.fs` | a LAPIC window at 0xFEE00000 (ID, EOI), MSI delivery, a vector table, cli/sti holding interrupts. |
| `layer/HostPci.fs` | a PCI bus for device models with fakegpu's frozen `IPciDeviceModel` (compiled from `models/gpu/Core/Interfaces.fs`/`Extensions.fs`). The bus owns the header, BAR placement and sizing, MSI (0x80) and MSI-X (0x98: table, mask, PBA). Config space is reached through 0xCF8/0xCFC and ECAM. Device DMA works only through bus addresses with Bus Master on. Model timers run on the virtual clock (`IDeviceClock`). |
| `meter.sh` | compiles every non-layer file in `os/files.txt` against Layer.Host and writes `meter/host_clean.tsv` (errors per file) and `meter/missing_names.tsv` (what unported code still uses). |
| `standin/` | layer files RC has not landed yet, written from the .fsi. `os/<f>.fs` is used as soon as it exists. |
| `tests/` | the host test runner (`Check.fs`) and the layer tests: machine, units, mem, overlays, PCI/MSI-X/DMA, a layer-only driver against a device model. |

Gates in build.sh:
- RawProbe: `open Raw` outside the layer must not compile.
- Opaque probes: field syntax on opaque value types (Bdf, Bar, DmaBuf) must not compile; layer internals (lyr*) are `internal` in the host copies and out of driver reach.
- If the tree has only some layer files, those must compile on the host. The tests switch to the tree's
  files once all of them exist. A tree without `os/raw.fs` is pre-layer (its addr.fs is the R0 one), so it
  gets the stand-ins and no tree check.

Still to come: rt/stubs/dma fakes, then a real driver's host test.

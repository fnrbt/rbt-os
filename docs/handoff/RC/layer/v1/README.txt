OS HARDWARE/RUNTIME LAYER v1: INTERFACE DRAFT (RC, 2026-12-16), for review by RB2, RB3, RB7 and V/N2.

Governing rules (user, verbatim): "we should 1) abstract hardware details, 2) don't assume compiler/runtime knowledge,
3) use f# units". Plus: "make sure the port fixes things the right way so we don't have to do big ports/refactors like this
in the future". The layer is the deliverable; driver files program only against it.

Files are signatures (.fsi style) with doc comments. Implementations land as RC sets with fsc and #if RBT bodies.
Compile order (os/files.txt, before everything else):
  rc_attrs.fs   attributes (exists: RC.8)
  units.fs      [<Measure>]s, conversions, U32 and wire helpers               (AutoOpen; no Raw)
  raw.fs        module Raw: every intrinsic and raw word op                    (NOT AutoOpen; layer-only)
  addr.fs       typed addresses + kernel memory (KPtr) access                  (AutoOpen; opens Raw)
  time.fs       nowUs, Deadline, delays (syncUs/syncUntil live in rt.fs: they need CML) (AutoOpen; opens Raw)
  mem.fs        copy, zero, fill, rows, flush, checksums, byte order, static blocks, overlays (AutoOpen; opens Raw)
  hw.fs         MMIO register blocks, port I/O, PCI config/BAR/MSI-X, IRQ/vector (AutoOpen; opens Raw)
  rt.fs         ONLY runtime-aware file: procs, heaps, GC, roots, cleaners, ctx, strings, closures (AutoOpen; opens Raw)
  stubs.fs      native-entry contract: install machine-code templates, ISR stubs, raw calls (AutoOpen; opens Raw)
  dma.fs        DmaBuf, DmaRing, BufH/MsgH views (after page.fs/ipc.fs; opens Raw)
Allowlist for `open Raw`: exactly the files above plus page.fs (the page allocator). Everything else: lint fails.

OPAQUE VALUE TYPES (rule, main/user 2026-12-16: "no future big refactors"): the layer API must not change when fsc
goes away. Deadline, Bdf, Bar, DmaBuf, DmaRing, MemDesc, IrqWait, GcStats, HeapSize, BootInfo, CpuidRegs, RootSlot,
CleanerKind (and any future multi-field layer value) are OPAQUE: drivers use only the layer's constructor and accessor
functions (deadlineInUs/deadlinePassed, bdfOf/bdfBus, barBase/barSize, dmaBufK/dmaBufDma, memDescType/memDescPhys,
irqWaitVector, ...). Never field syntax ({...}, x.Field), never the representation (no int64/int casts, no arithmetic on
it). The representation is layer-internal: today measured scalars, packed ints or handles (fsc treats every [<Struct>]
record as a memory overlay, and plain records would heap-allocate in PID 0); under rbt they may become value records,
which is then a layer-only change that touches no driver. The .fsi record shapes above document the CONTENT; the
accessor list is the API. Lint/review: field syntax on a layer type outside the layer is a review reject. No fsc
value-struct feature is requested (main: not worth it in a compiler being retired); a case where opacity cannot work
goes to main.

Portability gate (picked): a HOST build. Driver files compile on .NET against host fakes of raw/hw/time/rt/stubs/dma
(fake MMIO = register model with callbacks, DMA = pinned arrays, time = virtual clock). The fakes have no Raw module, so a
driver that reaches raw details does not compile; drivers get VM-free unit tests. Until the flip, the gate also builds
with both compilers. After the flip: ADDR64 rbt image + host build.

Port "done" for a file: hw lint 0; no Raw open; no certain/likely --int32-report rows; register blocks via hw.fs; DMA via
dma.fs; time via time.fs; strings/arrays/procs via rt.fs; stubs via stubs.fs; units on every dimensioned number.
Requests collected from owners: ../requirements.txt (each is mapped in the module that answers it).

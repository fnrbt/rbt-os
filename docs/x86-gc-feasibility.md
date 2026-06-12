# x86 GC: feasibility investigation + the heap watermark

The Win32 (x86) target compiles with `runtimeFuncs = []` — there is **no
garbage collector**. Allocation is a bump pointer (`EDI`) that only moves
forward; when it reaches the end of the 4 MB young semispace, `rt_gc_abort`
calls `ExitProcess`. For short-lived or bounded programs this is invisible;
for a long-running app that allocates per event it is a hard ceiling. This
documents what a real GC port entails (so the cost is known) and what was
shipped instead (so the ceiling is measurable, not a surprise).

## What's there today

- `EDI` = live bump pointer, `ESI` = context. Allocation is `mov tmp, EDI;
  add EDI, size; cmp EDI, [ESI+AllocEnd]; ja slow`. (CodeGen.fs around the
  `AllocPtr`/`AllocEnd`/`GcTrampoline` references.)
- The slow path on x64 calls a GC trampoline (`gcCopyObject`, a host/runtime
  function) that does a copying collection. On **x86 that trampoline is not
  wired** — the slow path is `rt_gc_abort` (Win32PE.genGcAbort), i.e. exit.
- Object headers are arch-independent: `kind` (0=product…4=string…), `tag`,
  `slotCount`, `typeId` packed in 8 bytes (ObjectLayout.fs). The type
  descriptor table gives per-type pointer bitmaps. A collector needs exactly
  this, and it already exists.

## What a real x86 semispace GC needs

A copying (Cheney) collector is the right fit (it matches the existing
two-semispace context fields `YoungFromBase`/`YoungToBase`). The arch-neutral
parts are **done** (object model, type bitmaps, the x64 collector as a
reference). The x86-specific work is:

1. **A gc_collect runtime function for x86.** The algorithm — flip semispaces,
   scan roots into to-space, Cheney-scan the grey set copying reachable
   objects and forwarding pointers, swap — is identical to x64. Porting is
   mechanical *except* for register allocation: x86 has only `EBX`
   allocatable (`ESI`/`EDI` are context/alloc, `EAX`/`ECX`/`EDX` are
   scratch/args), so the collector's working pointers must be juggled through
   `EBX` + stack slots rather than the roomy x64 file. Tedious, not deep.

2. **Stack root scanning — the actual hard part.** The collector must find
   every live pointer in the suspended mutator's frames. Two routes:
   - *Precise* (what x64 does): the codegen already emits "GC push offsets
     with sentinels patched after frame size is known" (see the CodeGen Frame
     Size notes) — a per-call-site stack map of which slots hold pointers.
     Porting that bookkeeping to the x86 frame layout (4-byte slots, EBP
     frames, the different prologue/epilogue and arg-on-stack convention) is
     the bulk of the effort and the easiest place to get subtle, rare-crash
     bugs.
   - *Conservative* (Boehm-style): scan the whole stack range and treat any
     word that looks like a heap pointer as a root (never move such objects —
     a mark/compact or non-moving design). Far simpler to get correct, but
     gives up the copying collector's compaction and can pin garbage. A
     reasonable first cut.

3. **Threading interaction.** With the new `CreateThread` support, a worker
   shares the bump pointer (allocation is already documented as
   single-threaded-only). A collecting heap would need either a stop-the-world
   that suspends worker threads and scans their stacks too, or per-thread
   nurseries. This pushes the precise-stack-map work onto every thread.

**Assessment:** feasible, and most of the pieces exist — but it is a
multi-day task dominated by (2), stack-root scanning on x86, where
correctness bugs are rare and painful. It should be its own focused effort
with its own test regime (allocation-storm soak tests), not a rider on UI
work.

## What shipped instead: the heap watermark

Rather than leave exhaustion as a silent `ExitProcess`, the target now
exposes the bump pointer so a program can self-monitor:

- `win32_heap_used` intrinsic → `EDI - [ESI+YoungFromBase]` (bytes allocated;
  CodeGen.fs). Surfaced as `heapUsed()`, `heapTotal()` (4 MB), `heapPercent()`
  in win32ui.
- Measured: 256 bytes at process start, +13.6 KB after 100 `createSignal`
  Nodes (~136 B/Node). So the 4 MB young space holds on the order of 30K live
  Nodes — ample for a forms app with hundreds of controls and a bounded
  signal graph, but a program that allocates **per event** (the list
  reconciler's cons cells, a closure built per timer tick) will march through
  it and must either pre-allocate into arena buffers (the pattern the CRUD
  demo already uses for its records) or wait for the GC above.

The instrument turns "the app mysteriously vanished after an hour" into a
number you can watch climb, and tells you whether a GC is even on your
critical path before paying for one.

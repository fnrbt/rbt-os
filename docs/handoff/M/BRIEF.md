# Module-level mutable audit (read-only)

Repo: /home/dave/Dev/fsc. The OS sources are /home/dave/Dev/fsc/os/*.fs, written in an F# subset. Compile order and concepts:
- **Kernel (PID 0) context:** boot code in kernel.fs, the BSP scheduler, the AP scheduler and idle loop (ap.fs), and ISRs. Boot-time allocations live in a kernel boot heap that never moves.
- **Processes:** started with `spawn` or `spawnWith` (proc.fs). Each has its own GC heap. A spawn's closure is deep-copied into the child's heap. Find which function each spawn runs to learn which proc executes which code.
- **Rings:** ring buffers, `ringTryWrite` / `ringTryWriteWake` / `sync (Recv r)`, are the only allowed channel between procs. Buf handles (ints) carry bulk data.
- Values are 64-bit ints. Many "pointers" are raw physical addresses from `pageAlloc` / `pageAllocContiguous` (non-GC memory). Those are plain ints, not GC references.

Planned change (track K, compiler):
- Module-level `let mutable` globals become **per-process by default**: each proc gets its own copy.
- Only globals marked `[<Shared>]` stay global, and a `[<Shared>]` global may not hold a GC reference (closure, array, record, DU, string, list). It may hold scalars, raw addresses of non-GC memory (`pageAlloc` tables, MMIO bases), lock words and ring addresses.

Task: for EVERY `let mutable` at module level (column 0) in your assigned files, classify it as one of:
- **P (per-proc):** only one context ever reads or writes it (a single driver proc, or kernel-only boot state that no proc reads), or each proc legitimately wants its own copy.
- **S (Shared):** a scalar or raw non-GC address read or written by more than one context: kernel plus procs, several procs, or ISR plus proc. Examples: locks, the page allocator, proc tables, buf tables, ring addresses published at boot and read by procs, `tscPerUs`.
- **V (violation):** a GC reference (closure, array, record, DU, string) that more than one context reads or writes, i.e. a shared reference used as a channel or a cross-proc callback. Name what should replace it: a ring message, a non-GC table plus an S scalar, or moving it into the owning proc.
- **?:** you could not determine the contexts. Say why in a few words.

For S and V you must name the contexts, e.g. "written: kernel boot (kernel.fs main); read: netProc, tcp test proc". For P you may write a short group line instead of one line per mutable, e.g. "xhci.fs 40 mutables: all xhci driver proc state (P)", as long as you checked that none is touched by another context. List S, V and ? individually.

Also give an owner track guess per file:
- gpu_* / gfx / intel_vbt = V or J
- net / tcp / udp / igc* = I
- acpi_* / i2c / lpss / pch_gpio = T
- usermode / ap / proc / ipc / page / base = M or L
- xhci / scsi / blk / fat32 / jfs / vfs / virtio = M
- vmx = unknown

Rules:
- Read-only: do NOT edit, build or run anything, and never use /tmp.
- Report only, as plain text (no files). Be compact. Group by file. For each file give the counts P/S/V/? and then the S, V and ? lines.

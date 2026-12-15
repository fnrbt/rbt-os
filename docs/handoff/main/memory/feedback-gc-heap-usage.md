---
name: feedback-gc-heap-usage
description: OS design rule — GC heaps only for data structures; bulk data always in out-of-heap ref-counted buffers; many small-heap processes
metadata:
  node_type: memory
  type: feedback
  originSessionId: 41392710-c308-4c7b-8992-b85d953b8361
  modified: 2026-12-15T03:32:35.359Z
---

GC heaps in the fsc OS are for data structures (records, DUs, lists, closures, protocol state): the stuff where GC saves manual freeing. Bulk data (pixels, framebuffers, disk blocks, file contents, packets, DMA targets, large arrays) in a GC heap is "definitely wrong"; it lives in out-of-heap ref-counted buffers passed by handle through rings, released via cleaners. The goal is many processes with small heaps, so GC pauses are small ("small heaps for small waits", "where it fits").

**Why:** the user stated this 2026-12-14 when asking to push the OS process model; it keeps live sets tiny and pauses short while keeping automatic freeing.
**How to apply:** when designing or reviewing OS code, flag large heap allocations and payload copies into heap objects; default new drivers/services to small-heap processes. See [[os-architecture]], [[os-deprivileged-procs-design]].

Addendum (user, same day): where pauses are critical (input, console, compositor, interrupt-completion paths), size heaps so the process stays responsive: heap sizing driven by a per-process pause budget (copying GC cost ∝ live set), plus collecting while blocked/idle.

Kernel heap (2026-12-14): PID 0 has a boot heap with no collector (raw-memory refs prevent moving). The user flagged runtime kernel allocation as a problem. Policy: the kernel heap is for boot-time structures only and is frozen after init; any later kernel allocation panics at its site. Scheduler/ISR/wake paths are allocation-free (compiler `[<NoAlloc>]` check requested from K). Runtime work that needs allocation moves into a process.

Driver structure (user, 2026-12-14): "structuring drivers as pipelines is largely correct". Default pattern: each stage is its own small-heap proc (hardware owner → protocol/class layer → service → client), connected by rings that carry buf handles. Examples: NVMe/AHCI → bdev → fs → vfs; NIC → net stack → sockets; xHCI owner → HID/MSC/UVC class drivers; input devices → compositor → focused client.

## No cross-process calls (user, 2026-12-14)
"callbacks between processes?!! that's not allowed?! has to be message passing". Processes interact ONLY by messages on rings (plus refcounted buf handles). No proc ever calls code/closures belonging to another proc, and no "kernel closures created at boot" as a workaround. Closures stored in globals may only be called by the proc that owns them. Hooks/dispatch tables are fine only within one proc.

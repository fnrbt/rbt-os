# Bufs, small GC heaps and spawnWith: adoption guide (track M)

All code lives in `os/ipc.fs` (bufs, GC policy, pins) and `os/proc.fs`
(spawnWith). Read this before you put bulk data anywhere.

## The rule

GC heaps hold structure only: records, DUs, lists, maps, closures, small
strings and protocol state. The following always go in **bufs**:
- pixels, framebuffers and surfaces;
- disk blocks and file contents;
- packets, DMA targets and descriptor rings;
- anything over about 4 KiB.

There are three reasons:
- The collector copies every live byte on every collection, and pause time is proportional to the live set.
- The collector moves objects, so a device cannot DMA into the GC heap.
- A proc's heap is private. Another proc or the hardware cannot see it safely.

`[HEAP] big=N/size` in the heap stats counts survivors over `gcBigLimit`
(4096). Any non-zero value is a bug in that proc.

## Buf API (ipc.fs)

A buf is a run of physically contiguous, identity-mapped pages: 4 KiB up to
2 MiB (orders 0..9). It is reference-counted and named by a 32-bit
**handle** `(gen<<16)|idx`. Handles are plain ints. Put them in rings and
messages, and pass them between procs. A stale or forged handle fails the
generation check: accessors then return 0 and the `bad` counter goes up.

| call | meaning |
|---|---|
| `bufAlloc bytes : int` | New buf. Capacity is bytes rounded up to a power-of-two number of pages. The caller holds 1 reference. Returns 0 when out of memory. **Contents are not zeroed** (use `bufFill h 0 n 0`). |
| `bufRetain h` / `bufRelease h` | +1 / -1 reference. At 0 the pages go back to the pool (up to 64 runs per order are kept) or to the page allocator. |
| `bufValid h` | 1 if the handle is live. |
| `bufAddr h` | Physical address, which is also the virtual address (identity map). Use it for DMA and for tight loops. It is valid only while you hold a reference. |
| `bufCap h`, `bufLen h`, `bufSetLen h n` | Capacity, and a payload length you can set (clamped to cap). |
| `bufAt h off n` | Bounds-checked address of `[off, off+n)`, or 0. Bad accesses are counted in `oob`. |
| `bufRd8/32/64 h off`, `bufWr8/32/64 h off v` | Bounds-checked accessors. |
| `bufCopy dst doff src soff n` | Checked copy. It is counted in `copied`: zero-copy paths prove themselves by leaving that counter at 0. `memCopy dst src n` is the raw form. |
| `bufFill h off n byte` | memset. |
| `bufMapUser pml4 h va writable` | Map every page of the buf into a ring-3 PML4 at `va`. Flags: P\|U, plus RW when `writable = 1`. Returns the page count. |
| `bufUnmapUser pml4 va pages` | Clear those PTEs and reload CR3. |
| `bufMetaGet h k`, `bufMetaSet h k v` | Two 64-bit metadata words per buf (k = 0..1), e.g. GPU tiling/stride/format. Any proc can read them for a live handle. They are zero on allocation. Generation-checked: a stale handle reads 0, and a set on it is ignored. (wave 2) |
| `ringOwnerAlive ring` | 1 if the proc that created `ring` is still alive (same incarnation). Kernel-created rings are always alive. A server checks this before replying; if the owner is dead it `msgRelease`s the message or `bufRelease`s the handle instead. (proc.fs, wave 2) |
| `bufStatsPrint ()`, `bufPoolDrain ()` | Print the counters (live, pages, peak, allocs, pool hits, cells, copied, bad, oob, holdfail); give pooled pages back to the page allocator. |

### Owning a reference from GC'd code: BufRef

`type BufRef = { BufH: int }`

- `bufOwn bytes : BufRef` allocates a buf and wraps it.
- `bufHold h : BufRef` takes over one reference you already hold.

When the BufRef object becomes garbage, the reference is released
automatically. The collector's cleaner is a tiny asm stub that only queues
the handle; it is drained at the proc's next safe point (sync, yield_ or
exit). When a proc exits, all of its BufRefs are released.

Use BufRef whenever a handle's lifetime follows F# data, such as a window
of packets, a cache entry or a closure that captured the buf. Use explicit
retain and release in driver hot paths.

**Release explicitly on the normal path.** A dead BufRef gives its pages
back only when its proc next collects. A small heap that allocates little
may go a long time without a collection: this is the classic finalizer
problem. So:
- On the normal path, end every buf's life explicitly: either hand it off
  (send the handle and its reference) or call `bufRelease`.
- The cleaner is the safety net for error paths, early exits and process
  death. Do not rely on it for steady-state traffic.

As a backstop, buf pressure triggers collections:
- **Per-proc pressure.** Each proc counts the bytes of cleaner-tracked bufs
  since its last collection. At 1 MiB (`bufPressBytes`) it collects at its
  next safe point.
- **Global low-water mark.** When free pages fall below `bufLowWaterPages`
  (8 MiB), or a buf allocation fails, every proc collects at its next safe
  point.
- **Failed allocation.** A failing `bufAlloc` in a GC'd proc collects
  immediately and retries once.

The `press-gcs` counter shows how often these triggers fire. If it is high,
the proc is leaving releases to the GC.

**Spawn copies closures across heaps.** A closure passed to `spawnWith` is
deep-copied into the child's heap. Buf payloads are **not** copied. Each
BufRef in the copied graph gets its own reference and cleaner in the child,
so parent and child can drop theirs independently.

## Lifetime rules for DMA

1. **Hardware owns a reference.** Retain the buf before you post it to a device, and keep the handle in the slot or descriptor table, never only in a register or a local. Release it when the completion is consumed.
2. **Hand-off counts as a transfer.** Writing a handle into a ring or message hands your reference to the receiver: do not release it after sending. If you want to keep using the buf, `bufRetain` before you send.
3. **Only the holder of a reference may touch the payload.** Once you release, `bufAddr` must not be used again. The pool reuses pages immediately.
4. **Read-only sharing.** Several procs may hold references to one buf. By convention, only the proc that allocated it writes, until it hands the buf off.
5. **Device addresses are 64-bit.** Never store a DMA address in an i32 slot (the old blk wrBuf did this; it is fixed now).
6. **Proc death.** BufRefs are released automatically. Raw handles a dead proc held are leaked, so long-lived drivers keep raw handles only inside their slot tables and release them in their teardown path.

## Small heaps, pause budgets: spawnWith (proc.fs)

`spawnWith heapBytes stackPages budgetUs f : int` returns the pid, or -1 when the table is full (maxProcs = 64).

- **heapBytes**
  - This is the semispace size, rounded to pages.
  - 0 means the default, `gcMinHeapBytes`. That is 256 KiB until K's stale-slot compiler fix lands, then 16 KiB.
  - Heaps grow by doubling when the live set exceeds 1/2 of the semispace. The policy runs at safe points.
  - A reserve pair absorbs bursts in between safe points.
  - Heaps shrink when idle and the live set is under 1/8.
  - The cap is `gcMaxHeapBytes` (16 MiB). Past it the proc panics with "GC heap exhausted" and its pid.
- **stackPages**: 0 means the default.
- **budgetUs**
  - This is the pause budget. Latency-critical procs (input, console, compositor) use something like 50.
  - The proc then collects at every blocking `sync` whenever anything was allocated (idle GC), so collections land off the hot path.
  - Stats count `over` (pauses over budget) and `livewarn` (live set larger than the budget allows, from the measured cycles per live byte).
- `spawn f` is `spawnWith 0 0 0 f`.

Diagnostics:
- `procHeapDump ()` prints one `[HEAP]` line per proc: size, live, max live, collection count, idle count, grow and shrink counts, p50/p99/max pause in TSC ticks, the big-object count, over and livewarn.
- `gcMaxLiveFor ticks` gives the largest live set that fits a budget.

### Closures in global tables: pin them

The collector's roots are the stack and the cleaner table. **Module-level
globals are not roots.** A closure stored in a global array dangles after
the owner's next collection. Pin it instead:
- `let i = gcPin1 handler` (or `gcPin0` for unit closures);
- call it with `gcPinCall1 i arg` / `gcPinCall0 i`;
- release it with `gcUnpin i`.

Store `(ownerPid, i)` and call only from the owner proc, because the pin
lives in that proc's ctx. See `udpListen`, `tcpRegister` and `retransmitAdd`
in net.fs and tcp.fs.

## Pipeline stages: call gcBoundary () between requests (recommended)

A stage's live set is smallest right after it finishes a request or packet
and before it blocks for the next one: only its persistent state is live.
A copying collection there costs almost nothing, and it releases the
stage's dropped BufRefs promptly. Mark that point:

```fsharp
while true do
    let _ = sync (Recv inRing) 0        // wait for the next request
    let r = handle req                  // allocates its working set
    reply r                             // hand off / release bufs
    gcBoundary ()                       // quiescent point: hint the GC
```

`gcBoundary ()` is a hint, not a forced collection:
- It collects when the semispace is at least 25% full (10% for procs with
  a pause budget). Ordinary safe points (`sync`, `yield_`) wait until 50%
  (25% with a budget).
- It also collects when buf pressure asks for a collection.
- Otherwise it only does the bookkeeping that every safe point does.

The effect is that boundaries absorb most collections, and collections in
the middle of a request (from allocation, or from a sub-request's `sync`)
become rare.

The `[HEAP]` line shows whether it works:
- `bnd=<collections>/<skipped hints>`;
- `bndlive` and `otherlive`: average live bytes at boundary collections
  and at all other collections;
- `gctime`: total GC time in TSC ticks;
- `idlefreed` and `idleskip`: average bytes freed per idle collection, and
  the number of safe points that did not collect. A low `idlefreed` with a
  high idle count means wasted collections.

mbench phase 8 compares the same request stage with and without the hint.

## No callbacks between processes

**Rule:** processes interact only by message passing on rings, plus buf
handles. No proc ever invokes a closure or code path belonging to another
proc. There are no exceptions: not boot-time kernel closures, and not
"just this hook".

- **Requests and notifications are ring messages.** The other proc sends an
  opcode, arguments and buf handles. The owning proc runs its own code in its
  own context and replies on a ring. Example: an eviction request goes to the
  GT proc's ring; nobody calls a GT closure.
- **Hook and callback tables are allowed only inside a single proc.** Store
  closures through `gcPin0` / `gcPin1` and call them with `gcPinCall0` /
  `gcPinCall1` from that same proc. Module-level mutables are not GC roots,
  so a closure stored there dangles after its proc's next collection.
- **Interrupts only signal.** An ISR sets a WaitFlag or writes a ring and
  wakes the owner. It never runs proc code.
- **Bulk data and anything shared goes in bufs.** Pass the handle, never a
  heap address.

**Enforcement (proc.fs):**
- `xheapCheckCall (objAddr f) "site"` before calling a stored closure. It
  reports `[XHEAP] cross-proc call` unless the closure lies in the caller's
  own GC heap. A closure in the kernel boot heap counts as the kernel's, so
  only PID 0 may call it.
- `xheapCheck (objAddr v) "site"` at a store into shared state (a global,
  table or ring). It reports any GC-heap pointer, from a proc heap or the
  kernel heap. Buf handles and plain values pass.
- `gcPinCall0` / `gcPinCall1` are same-proc by construction: they read the
  calling proc's own pin table.
- `xheapPanic = 1` halts at the first violation.
- A compiler-emitted check at every store to a module-level mutable of
  reference type (debug builds) is requested from track K.

## Dos and don'ts

- DO:
  - allocate DMA targets, rings and surfaces with `bufAlloc`;
  - pass handles, not copies;
  - DMA directly into the final buf. One copy at most per path, and only for legacy clients.
- DO: keep per-proc state small. A record or DU per request is fine; an `int[]` of 512 entries per packet is not.
- DO: block in `sync` when you are idle. That is where idle GC and the buf-release drain happen.
- DON'T:
  - put packet or pixel arrays in the heap;
  - keep `bufAddr` after releasing;
  - store closures in globals;
  - store heap object addresses (`objAddr`) anywhere that outlives the next collection.
- DON'T call into another proc, by closure, hook or shared driver state.
  Send a ring message. Closure tables are for one proc only (`gcPin`).
- DON'T drop BufRefs in steady state and wait for the GC to free them.
  Release or hand off explicitly (see above).
- DO call `gcBoundary ()` in a pipeline stage after each request, before
  blocking for the next one.
- DON'T run long loops without `sync` or `yield_` in a proc that allocates. Accounting, growth and releases all happen at safe points.

## Worked examples

### Block driver (NVMe, AHCI, virtio-blk)
The contract is `blkReadInto` in blk.fs: DMA lands directly in the caller's memory.

```fsharp
// FS side: read nSec sectors of a file extent into a fresh buf, hand it on
let h = bufAlloc (nSec * 512)
let mutable ok = 1
let mutable i = 0
while i < nSec && ok = 1 do
    ok <- blkReadInto wrCmd wrResp wrCtl (lba + i) (bufAddr h + i * 512)
    i <- i + 1
bufSetLen h (nSec * 512)
// reply [status][n][h]: the requester now owns the reference
```

Driver side, per command:
1. The PRP or PRD entry points at `bufAddr h + off`. Store `h` in the command slot (`slot.[cid] <- h` after a `bufRetain h` if the request did not transfer ownership).
2. On completion, `bufRelease slot.[cid]` and post the status.
3. Never bounce through a driver-private page unless the device needs alignment the caller cannot provide.

### NIC driver (RX/TX rings)

```fsharp
// RX ring setup: one 2 KiB slot per descriptor, carved from 4 KiB bufs
let h = bufAlloc 4096              // driver holds 1 ref while posted
desc.[i].addr <- bufAddr h         // 64-bit
rxSlot.[i] <- h
// RX completion: hand the packet to the stack, then refill the slot
let h = rxSlot.[i]
bufSetLen h len
ringTryWriteWake stackRing h       // the stack now owns this reference
rxSlot.[i] <- bufAlloc 4096        // pooled: no page alloc per packet
// TX: the stack sends h; the driver keeps it in txSlot until the device
// reports completion, then calls bufRelease h
```

Header parsing happens through `bufRd8/32 h off`. Protocol state (connections, timers) lives in GC'd records. Handlers in tables are pinned.

### GPU surface (compositor client)

```fsharp
let surf = bufOwn (w * h * 4)               // client: GC'd owner, auto-release
drawInto (bufAddr surf.BufH) w h            // pixels never in the heap
bufRetain surf.BufH                         // the reference we hand off
sendToGpu [op=PRESENT][surf.BufH][x][y][w][h]
// GPU proc: scan out or copy from bufAddr, then bufRelease when the frame
// is done. A ring-3 client gets the same pages via
// bufMapUser pml4 surf.BufH va 1 (RW), or 0 for read-only.
```

The compositor is latency-critical: `spawnWith 0 0 50 compositor`.

## Status (provisional)

The small-heap numbers are provisional until K's prologue and per-call-site
stack-map fix lands. Until then, a GC UD2 at idle collection is that known
bug, not the buf or heap infrastructure.

## Note: record type ids (until K4)
fsc currently gives every record *construction site* its own typeId. Anything
that recognises an object by typeId (spawn-copy BufRef adoption) must see
objects built at one site: always build BufRefs via `bufRefMake`, never
`{ BufH = ... }` directly. K4 makes ids per-type and adds `typeIdOf<'T> ()`.

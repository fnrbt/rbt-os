[<AutoOpen>]
module AddrK

// ============================================================================
// Typed twins of the core address APIs (track RC, set R0-addr). Additive: the
// int-typed originals stay until P4. Ported files call these, not the
// originals. A null result is kptrNull (0), as before.
// Rings and msgs are left out on purpose: they become RingH/MsgH handles in
// M6 (track M), not KPtr.
// ============================================================================

/// One 4 KiB page of physical memory, identity-mapped (kptrNull when out of memory).
let pageAllocK () : KPtr = kptrOf (int64 (pageAlloc ()))
/// `count` physically contiguous pages (kptrNull when out of memory).
let pageAllocContiguousK (count: int) : KPtr = kptrOf (int64 (pageAllocContiguous count))
/// Physical address of an identity-mapped kernel page (for page tables, DMA setup).
let pageAllocP () : PAddr = paddrOfKva (pageAllocK ())

/// Base of a buf the caller holds (kptrNull for a bad handle).
let bufAddrK (h: BufH) : KPtr = kptrOf (int64 (bufAddr (bufRaw h)))
/// Address of [off, off+n) inside the buf; kptrNull when the handle is bad or out of bounds.
let bufAtK (h: BufH) (off: int) (n: int) : KPtr = kptrOf (int64 (bufAt (bufRaw h) off n))
/// Bus address of [off, off+n) inside the buf, for device descriptors.
let bufDmaK (h: BufH) (off: int) (n: int) : DmaAddr = dmaOfKva (bufAtK h off n)

/// The running proc's fsc context block (raw kernel memory).
let ctxSelfK () : KPtr = kptrOf (int64 (ctxSelfAddr ()))

// ---- Timed sync, int32-safe API (track RC, set RC.3; in addr_k.fs, after proc.fs,
// so it does not touch the core file) -------------------------
// The core timeout API for the int32 port. A TSC-tick timeout does not fit an
// int under standard int32 semantics (a few ms at GHz rates), so:
//   syncUs    evt timeoutUs   relative timeout in microseconds (int, 0 = none;
//                             at most ~35 min), converted to ticks inside
//   syncUntil evt deadline    absolute TSC deadline (int64, 0L = none), for long
//                             or precomputed deadlines
// `sync evt 0` (no timeout) stays. Timed callers move to syncUs/syncUntil in
// their owners' port; a non-zero TSC argument to `sync` is deprecated, and P3
// moves syncBlock's deadline to int64.
// Timed out (deadline passed, event not ready): NOT_READY, as with sync.
let syncUntil (evt: Event) (deadline: int64) : int =
    if deadline = 0L then sync evt 0
    else
        let remaining = deadline - int64 (cpuRdtsc ())
        if remaining <= 0L then trySync evt
        else sync evt (int remaining)

let syncUs (evt: Event) (timeoutUs: int) : int =
    // tscPerUs = 0 (not calibrated yet): no timeout, as the TSC form gave.
    if timeoutUs <= 0 || tscPerUs = 0 then sync evt 0
    else syncUntil evt (int64 (cpuRdtsc ()) + int64 timeoutUs * int64 tscPerUs)

// ---- RC.5: identity mapping of device and physical ranges -------------------
// Typed twins of page.fs's pageMapIdentityRange (1 = mapped, 0 = out of page-
// table memory). The core takes a raw address; rawWord makes this a type error
// under ADDR64 until P3 retypes page.fs to int64, so no build truncates an
// address above 4 GiB (e.g. a 64-bit BAR) silently.
let mmioMapRange (m: MmioBase) (bytes: int) : int = pageMapIdentityRange (rawWord (int64 m)) bytes
let paddrMapRange (p: PAddr) (bytes: int) : int = pageMapIdentityRange (rawWord (int64 p)) bytes

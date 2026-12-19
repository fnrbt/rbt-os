[<AutoOpen>]
module AddrK

// ============================================================================
// Typed twins of the core address APIs (track RC, set R0-addr). Additive: the
// int-typed originals stay until P4. Ported files call these, not the
// originals. A null result is kptrNull (0), as before.
// Rings and msgs are left out on purpose: they become RingH/MsgH handles in
// M6 (track M), not KPtr.
// ============================================================================



/// Base of a buf the caller holds (kptrNull for a bad handle).
let bufAddrK (h: BufH) : KPtr = bufAddrPtr (bufRaw h)
/// Address of [off, off+n) inside the buf; kptrNull when the handle is bad or out of bounds.
let bufAtK (h: BufH) (off: int) (n: int) : KPtr = bufAtPtr (bufRaw h) off n
/// Bus address of [off, off+n) inside the buf, for device descriptors.
let bufDmaK (h: BufH) (off: int) (n: int) : DmaAddr = dmaOfKva (bufAtK h off n)

/// The running proc's context block (raw kernel memory).
let ctxSelfK () : KPtr = kptrOf (int64 (ctxSelfAddr ()))

// Relative microsecond timeout; proc.fs owns absolute Deadline waits.
let syncUs (evt: Event) (timeoutUs: int) : int =
    // tscPerUs = 0 (not calibrated yet): no timeout, as the TSC form gave.
    if timeoutUs <= 0 || tscPerUs = 0 then sync evt 0
    else syncUntil evt (deadlineInUs (int64 timeoutUs * 1L<us>))

// ---- RC.5: identity mapping of device and physical ranges -------------------
let mmioMapRange (m: MmioBase) (bytes: int) : int = pageMapIdentityRangeP (paddrOf (int64 m)) bytes
let paddrMapRange (p: PAddr) (bytes: int) : int = pageMapIdentityRangeP p bytes

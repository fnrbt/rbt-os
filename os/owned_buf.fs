module OwnedBuf

// ============================================================================
// First-class cleaner-backed off-heap buffer handle (os/ARCHITECTURE.md).
//
// Every off-heap bulk buffer (`BufH`) is wrapped in a tiny managed `OwnedBuf`
// anchored to a GC cleaner (`bufHold` -> `cleanerKindWithAdopt` + `cleanerAdd`
// + `gcPressureAdd` in `os/ipc.fs`).
//
// - When an `OwnedBuf` (and all of its zero-copy `slice`s) becomes unreachable,
//   the per-process Cheney GC / `rtGcSafePoint` / `rtExitCleaners` automatically
//   releases the underlying `BufH` reference and decrements off-heap pressure.
// - Drivers NEVER call `bufRelease` manually and NEVER maintain C-style
//   error-bail cleanup ladders.
// - `OwnedBuf.transfer` moves logical ownership across SPSC channels cleanly
//   without double-release, invalidating the sender handle and signaling
//   `rtGcMarkDrop ()` for prompt post-drop reclamation.
// - `OwnedBuf.pinDma` / `OwnedBuf.unpinDma` guard in-flight hardware DMA rings
//   with a dedicated hardware refcount (`bufDmaPin` / `bufDmaUnpin`) immune to
//   process exit / `bufCapSweep`, so a dying driver can never free DMA pages
//   while hardware is still reading or writing them.
// ============================================================================

type OwnedBufError =
    | AllocFailed of requestedBytes: int
    | InvalidRange of offset: int * length: int * available: int
    | AlreadyTransferred
    | ShareFailed of destSerial: int
    | TakeFailed of handle: int
    | DmaPinFailed of handle: int

[<NoEquality; NoComparison>]
type OwnedBuf =
    private {
        mutable Anchor: BufRef option
        Offset: int<bytes>
        Length: int<bytes>
    }

[<NoEquality; NoComparison>]
type DmaPin =
    private {
        PinHandle: int
        PinOffset: int<bytes>
        PinLength: int<bytes>
        PinKva: KPtr
        PinDma: DmaAddr
        mutable Active: bool
    }

/// Allocate an off-heap cleaner-managed buffer of `bytes` bytes.
let alloc (bytes: int<bytes>) : Result<OwnedBuf, OwnedBufError> =
    let n = int bytes
    if n <= 0 then Error (AllocFailed n)
    else
        let h = bufAlloc n
        if h <= 0 then Error (AllocFailed n)
        else
            let r = bufHold h
            Ok { Anchor = Some r; Offset = 0<bytes>; Length = bytes }

/// Non-blocking allocation (does not trigger synchronous GC on pressure).
let allocTry (bytes: int<bytes>) : Result<OwnedBuf, OwnedBufError> =
    let n = int bytes
    if n <= 0 then Error (AllocFailed n)
    else
        let h = bufAllocTry n
        if h <= 0 then Error (AllocFailed n)
        else
            let r = bufHold h
            Ok { Anchor = Some r; Offset = 0<bytes>; Length = bytes }

/// Allocate an off-heap cleaner-managed buffer and zero its contents.
let allocZeroed (bytes: int<bytes>) : Result<OwnedBuf, OwnedBufError> =
    match alloc bytes with
    | Error e -> Error e
    | Ok buf ->
        match buf.Anchor with
        | Some r ->
            let p = bufAtK (bufH r.BufH) 0 (int bytes)
            if not (kIsNull p) then kZero p bytes
            Ok buf
        | None -> Error AlreadyTransferred

/// Adopt an already-held raw `BufH` into cleaner-managed ownership.
/// The caller MUST NOT manually call `bufRelease` after adopting.
let adopt (h: int) (length: int<bytes>) : Result<OwnedBuf, OwnedBufError> =
    if h <= 0 || int length < 0 then Error (TakeFailed h)
    else
        let avail = bufLen h
        if avail <= 0 || int length > avail then
            Error (InvalidRange (0, int length, avail))
        else
            let r = bufHold h
            Ok { Anchor = Some r; Offset = 0<bytes>; Length = length }

/// Consume one pending grant from an authenticated sender serial and wrap it
/// in a cleaner-managed `OwnedBuf`.
let takeFrom (h: int) (senderSerial: int) (length: int<bytes>) : Result<OwnedBuf, OwnedBufError> =
    if h <= 0 || senderSerial <= 0 || int length < 0 then Error (TakeFailed h)
    elif bufTakeFrom h senderSerial <> 1 then Error (TakeFailed h)
    else
        let avail = bufLen h
        let useLen = if int length = 0 then avail * 1<bytes> else length
        if int useLen > avail then
            // Still wrap in a cleaner so the taken ref is released on GC with zero manual free!
            let _ = bufHold h
            rtGcMarkDrop ()
            Error (InvalidRange (0, int useLen, avail))
        else
            let r = bufHold h
            Ok { Anchor = Some r; Offset = 0<bytes>; Length = useLen }

/// Consume any pending grant addressed to this process and wrap in `OwnedBuf`.
let takeGrant (h: int) (length: int<bytes>) : Result<OwnedBuf, OwnedBufError> =
    if h <= 0 || int length < 0 then Error (TakeFailed h)
    elif bufTakeGrant h <> 1 then Error (TakeFailed h)
    else
        let avail = bufLen h
        let useLen = if int length = 0 then avail * 1<bytes> else length
        if int useLen > avail then
            let _ = bufHold h
            rtGcMarkDrop ()
            Error (InvalidRange (0, int useLen, avail))
        else
            let r = bufHold h
            Ok { Anchor = Some r; Offset = 0<bytes>; Length = useLen }

let isAlive (b: OwnedBuf) : bool = Option.isSome b.Anchor

let offset (b: OwnedBuf) : int<bytes> = b.Offset
let length (b: OwnedBuf) : int<bytes> = b.Length

let handle (b: OwnedBuf) : int =
    match b.Anchor with
    | Some r -> r.BufH
    | None -> 0

let cap (b: OwnedBuf) : int<bytes> =
    match b.Anchor with
    | Some r -> bufCap r.BufH * 1<bytes>
    | None -> 0<bytes>

let refCount (b: OwnedBuf) : int =
    match b.Anchor with
    | Some r -> bufRefCount r.BufH
    | None -> 0

let dmaPinCount (b: OwnedBuf) : int =
    match b.Anchor with
    | Some r -> bufDmaPinCount r.BufH
    | None -> 0

/// Checked kernel pointer to the start of this `OwnedBuf` (or sub-slice).
let ptr (b: OwnedBuf) : KPtr =
    match b.Anchor with
    | None -> kptrNull
    | Some r ->
        if int b.Length <= 0 then kptrNull
        else bufAtK (bufH r.BufH) (int b.Offset) (int b.Length)

/// Checked DMA bus address of this `OwnedBuf` (or sub-slice).
let dmaAddr (b: OwnedBuf) : DmaAddr =
    let p = ptr b
    if kIsNull p then dmaOfDevice 0L else dmaOfKva p

/// Create a zero-copy sub-view keeping the parent `BufRef` alive until the
/// last slice referencing it becomes unreachable.
let slice (off: int<bytes>) (len: int<bytes>) (b: OwnedBuf) : Result<OwnedBuf, OwnedBufError> =
    match b.Anchor with
    | None -> Error AlreadyTransferred
    | Some _ ->
        let o = int off
        let l = int len
        let avail = int b.Length
        if o < 0 || l < 0 || o > avail || l > avail - o then
            Error (InvalidRange (o, l, avail))
        else
            Ok { Anchor = b.Anchor; Offset = b.Offset + off; Length = len }

/// Grant a new reference to `destSerial` while keeping `b` valid in the sender.
/// Both sender and receiver release their own reference automatically via cleaners.
let share (destSerial: int) (b: OwnedBuf) : Result<int, OwnedBufError> =
    match b.Anchor with
    | None -> Error AlreadyTransferred
    | Some r ->
        if destSerial <= 0 then Error (ShareFailed destSerial)
        elif bufShareTo r.BufH destSerial = 1 then Ok r.BufH
        else Error (ShareFailed destSerial)

/// Transfer ownership across an SPSC channel to `destSerial`:
/// - Grants a fresh reference to `destSerial` via `bufShareTo`.
/// - Immediately invalidates `b` in the sender (`Anchor <- None`) so it can
///   never be used or transferred twice.
/// - Signals `rtGcMarkDrop ()` so the sender's cleaner reclaims its original
///   reference promptly at the next `rtGcSafePoint ()` with zero double-release
///   (and without disturbing any live sibling slices).
let transfer (destSerial: int) (b: OwnedBuf) : Result<int, OwnedBufError> =
    match b.Anchor with
    | None -> Error AlreadyTransferred
    | Some r ->
        if destSerial <= 0 then Error (ShareFailed destSerial)
        elif bufShareTo r.BufH destSerial = 1 then
            b.Anchor <- None
            rtGcMarkDrop ()
            Ok r.BufH
        else
            Error (ShareFailed destSerial)

/// Signal that transient `OwnedBuf`s were dropped at a work-unit boundary so
/// the next `rtGcSafePoint ()` reclaims their off-heap pages promptly.
let markBoundary () : unit = rtGcMarkDrop ()

/// Pin `b`'s underlying off-heap buffer for active hardware DMA.
/// The DMA pin holds a hardware-owned refcount that survives driver process
/// death until `unpinDma` is called after hardware transfer completion or
/// endpoint quiescence.
let pinDma (b: OwnedBuf) : Result<DmaPin, OwnedBufError> =
    match b.Anchor with
    | None -> Error AlreadyTransferred
    | Some r ->
        let p = ptr b
        if kIsNull p then Error (DmaPinFailed r.BufH)
        elif not (bufDmaPin r.BufH) then Error (DmaPinFailed r.BufH)
        else
            Ok {
                PinHandle = r.BufH
                PinOffset = b.Offset
                PinLength = b.Length
                PinKva = p
                PinDma = dmaOfKva p
                Active = true
            }

/// Idempotently release a hardware DMA pin after hardware quiescence/completion.
let unpinDma (pin: DmaPin) : unit =
    if pin.Active then
        pin.Active <- false
        bufDmaUnpin pin.PinHandle

let pinHandle (pin: DmaPin) : int = pin.PinHandle
let pinOffset (pin: DmaPin) : int<bytes> = pin.PinOffset
let pinLength (pin: DmaPin) : int<bytes> = pin.PinLength
let pinKva (pin: DmaPin) : KPtr = pin.PinKva
let pinDmaAddr (pin: DmaPin) : DmaAddr = pin.PinDma
let pinIsActive (pin: DmaPin) : bool = pin.Active

// ---- Bounded scalar & bulk memory helpers over OwnedBuf --------------------

let private checkAt (b: OwnedBuf) (off: int<bytes>) (width: int<bytes>) : KPtr =
    let o = int off
    let w = int width
    let avail = int b.Length
    if o < 0 || w <= 0 || o > avail - w then kptrNull
    else
        let basePtr = ptr b
        if kIsNull basePtr then kptrNull else kAdd basePtr off

let rd8 (b: OwnedBuf) (off: int<bytes>) : int =
    let p = checkAt b off 1<bytes>
    if kIsNull p then 0 else kRd8 p 0<bytes>

let rd16 (b: OwnedBuf) (off: int<bytes>) : int =
    let p = checkAt b off 2<bytes>
    if kIsNull p then 0 else kRd16 p 0<bytes>

let rd32 (b: OwnedBuf) (off: int<bytes>) : int =
    let p = checkAt b off 4<bytes>
    if kIsNull p then 0 else kRd32 p 0<bytes>

let rd64 (b: OwnedBuf) (off: int<bytes>) : int64 =
    let p = checkAt b off 8<bytes>
    if kIsNull p then 0L else kRd64 p 0<bytes>

let wr8 (b: OwnedBuf) (off: int<bytes>) (v: int) : unit =
    let p = checkAt b off 1<bytes>
    if not (kIsNull p) then kWr8 p 0<bytes> v

let wr16 (b: OwnedBuf) (off: int<bytes>) (v: int) : unit =
    let p = checkAt b off 2<bytes>
    if not (kIsNull p) then kWr16 p 0<bytes> v

let wr32 (b: OwnedBuf) (off: int<bytes>) (v: int) : unit =
    let p = checkAt b off 4<bytes>
    if not (kIsNull p) then kWr32 p 0<bytes> v

let wr64 (b: OwnedBuf) (off: int<bytes>) (v: int64) : unit =
    let p = checkAt b off 8<bytes>
    if not (kIsNull p) then kWr64 p 0<bytes> v

let zero (b: OwnedBuf) : unit =
    let p = ptr b
    if not (kIsNull p) && int b.Length > 0 then kZero p b.Length

let copyFromPtr (dst: OwnedBuf) (dstOff: int<bytes>) (src: KPtr) (len: int<bytes>) : bool =
    if kIsNull src || int len < 0 then false
    elif int len = 0 then isAlive dst
    else
        let p = checkAt dst dstOff len
        if kIsNull p then false
        else
            kCopy p src len
            true

let copyToPtr (src: OwnedBuf) (srcOff: int<bytes>) (dst: KPtr) (len: int<bytes>) : bool =
    if kIsNull dst || int len < 0 then false
    elif int len = 0 then isAlive src
    else
        let p = checkAt src srcOff len
        if kIsNull p then false
        else
            kCopy dst p len
            true

let copyBetween (dst: OwnedBuf) (dstOff: int<bytes>) (src: OwnedBuf) (srcOff: int<bytes>) (len: int<bytes>) : bool =
    if int len < 0 then false
    elif int len = 0 then isAlive dst && isAlive src
    else
        let dp = checkAt dst dstOff len
        let sp = checkAt src srcOff len
        if kIsNull dp || kIsNull sp then false
        else
            kCopy dp sp len
            true

let writeBytes (dst: OwnedBuf) (dstOff: int<bytes>) (src: byte[]) (srcOff: int) (len: int) : bool =
    if srcOff < 0 || len < 0 || srcOff + len > src.Length then false
    elif len = 0 then isAlive dst
    else
        let p = checkAt dst dstOff (len * 1<bytes>)
        if kIsNull p then false
        else
            let mutable i = 0
            while i < len do
                kWr8 p (i * 1<bytes>) (int src.[srcOff + i])
                i <- i + 1
            true

let readBytes (src: OwnedBuf) (srcOff: int<bytes>) (dst: byte[]) (dstOff: int) (len: int) : bool =
    if dstOff < 0 || len < 0 || dstOff + len > dst.Length then false
    elif len = 0 then isAlive src
    else
        let p = checkAt src srcOff (len * 1<bytes>)
        if kIsNull p then false
        else
            let mutable i = 0
            while i < len do
                dst.[dstOff + i] <- byte (kRd8 p (i * 1<bytes>))
                i <- i + 1
            true

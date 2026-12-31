/// Screen/1 wire protocol and zero-copy lock-free SPSC frame-lease ring.
///
/// Powerbox-gated screen and window capture: the compositor never copies pixels
/// into a per-client staging buffer; instead it publishes read-only shared
/// surface FrameLease descriptors (physical page + KPtr + monotonic Seq) into a
/// bounded lock-free SPSC ring owned by a specific CaptureGrant.
module ScreenCaptureWire

// ---- Pixel format identifiers (wire-stable) --------------------------------

[<Literal>]
let FMT_UNKNOWN = 0
[<Literal>]
let FMT_XRGB8888 = 1
[<Literal>]
let FMT_ARGB8888 = 2
[<Literal>]
let FMT_BGRA8888 = 3
[<Literal>]
let FMT_NV12 = 4

let screenFormatBpp (fmt: int) : int =
    match fmt with
    | FMT_XRGB8888 | FMT_ARGB8888 | FMT_BGRA8888 -> 4
    | FMT_NV12 -> 1
    | _ -> 0

let screenFormatValid (fmt: int) : bool =
    fmt = FMT_XRGB8888 || fmt = FMT_ARGB8888 || fmt = FMT_BGRA8888 || fmt = FMT_NV12

// ---- Screen capture targets ------------------------------------------------

[<Literal>]
let TARGET_NONE = 0
[<Literal>]
let TARGET_OUTPUT = 1
[<Literal>]
let TARGET_WINDOW = 2

type ScreenTarget =
    | EntireOutput of int
    | WindowSurface of int

let targetKind (t: ScreenTarget) : int =
    match t with
    | EntireOutput _ -> TARGET_OUTPUT
    | WindowSurface _ -> TARGET_WINDOW

let targetId (t: ScreenTarget) : int =
    match t with
    | EntireOutput id -> id
    | WindowSurface id -> id

let targetEquals (a: ScreenTarget) (b: ScreenTarget) : bool =
    match a, b with
    | EntireOutput x, EntireOutput y -> x = y
    | WindowSurface x, WindowSurface y -> x = y
    | _ -> false

// ---- Capability errors & typed result --------------------------------------

type CaptureError =
    | CaptureDeniedAmbient
    | CaptureRevoked
    | CaptureInvalidTarget
    | CaptureSurfaceClosed
    | CaptureRingEmpty
    | CaptureRingFull
    | CaptureBadGrant

type CaptureResult<'T> =
    | CaptureOk of 'T
    | CaptureErr of CaptureError

// ---- Typed Powerbox capability grant & zero-copy frame lease ---------------

[<Literal>]
let LEASE_FLAG_RO = 1
[<Literal>]
let LEASE_FLAG_RESIZED = 2
[<Literal>]
let LEASE_FLAG_SURFACE_CLOSED = 4

type CaptureGrant =
    { GrantId: int64
      Generation: int64
      HolderPid: int
      Target: ScreenTarget
      RingKva: KPtr
      RingPaddr: PAddr
      SlotCount: int
      MaxWidth: int
      MaxHeight: int
      PowerboxToken: int64 }

type FrameLease =
    { SlotIdx: int
      Width: int
      Height: int
      Stride: int
      Format: int
      Seq: int64
      TimestampNs: int64
      Paddr: PAddr
      Kva: KPtr }

/// Read-only compositor panel summary for OsPanel / Prism top bar.
type CaptureIndicatorSummary =
    { ActiveCount: int
      OutputCount: int
      WindowCount: int
      FirstTargetKind: int
      FirstTargetId: int
      TotalFramesPublished: int64
      Label: string }

// ---- Lock-free SPSC ring layout in shared memory ---------------------------
// Header (64 bytes, cache-line aligned):
//   +0  : Magic (u32 = 0x53435231 "SCR1")
//   +4  : Version (u32 = 1)
//   +8  : SlotCount (u32, power of 2 in 2..256)
//   +12 : SlotMask (u32 = SlotCount - 1)
//   +16 : WriteIdx (i64, monotonic producer cursor)
//   +24 : ReadIdx (i64, monotonic consumer cursor)
//   +32 : Generation (i64, bumped on revoke)
//   +40 : Revoked (i32, 0 = active, 1 = revoked)
//   +44 : SurfaceState (i32, 0 = live, 1 = resized, 2 = closed)
//   +48 : DroppedFrames (i64)
//   +56 : TotalPublished (i64)
//
// Slots start at +64, 64 bytes per FrameLease descriptor:
//   +0  : SlotIdx (i32)
//   +4  : Width (i32)
//   +8  : Height (i32)
//   +12 : Stride (i32)
//   +16 : Format (i32)
//   +20 : Flags (i32)
//   +24 : Seq (i64)
//   +32 : TimestampNs (i64)
//   +40 : Paddr (i64)
//   +48 : Kva (i64)
//   +56 : TargetKind (i32)
//   +60 : TargetId (i32)

[<Literal>]
let SCREEN_RING_MAGIC = 0x53435231
[<Literal>]
let SCREEN_RING_VERSION = 1
[<Literal>]
let SCREEN_RING_HEADER_BYTES = 64
[<Literal>]
let SCREEN_RING_SLOT_BYTES = 64

[<Literal>]
let SURFACE_STATE_LIVE = 0
[<Literal>]
let SURFACE_STATE_RESIZED = 1
[<Literal>]
let SURFACE_STATE_CLOSED = 2

let private isPowerOf2 (n: int) : bool =
    n >= 2 && n <= 256 && (n &&& (n - 1)) = 0

let ringTotalBytes (slotCount: int) : int =
    SCREEN_RING_HEADER_BYTES + slotCount * SCREEN_RING_SLOT_BYTES

let private slotOffset (slotIdx: int) : int<bytes> =
    (SCREEN_RING_HEADER_BYTES + slotIdx * SCREEN_RING_SLOT_BYTES) * 1<bytes>

let ringInit (ringKva: KPtr) (slotCount: int) (generation: int64) : bool =
    if kIsNull ringKva || not (isPowerOf2 slotCount) || generation <= 0L then false
    else
        let total = ringTotalBytes slotCount
        kZero ringKva (total * 1<bytes>)
        kWr32 ringKva 0<bytes> SCREEN_RING_MAGIC
        kWr32 ringKva 4<bytes> SCREEN_RING_VERSION
        kWr32 ringKva 8<bytes> slotCount
        kWr32 ringKva 12<bytes> (slotCount - 1)
        kWr64 ringKva 16<bytes> 0L
        kWr64 ringKva 24<bytes> 0L
        kWr64 ringKva 32<bytes> generation
        kWr32 ringKva 40<bytes> 0
        kWr32 ringKva 44<bytes> SURFACE_STATE_LIVE
        kWr64 ringKva 48<bytes> 0L
        kWr64 ringKva 56<bytes> 0L
        dmaWmb ()
        true

let ringIsRevoked (ringKva: KPtr) (expectedGen: int64) : bool =
    if kIsNull ringKva then true
    else
        let magic = kRd32 ringKva 0<bytes>
        let revoked = kRd32 ringKva 40<bytes>
        let gen = kRd64 ringKva 32<bytes>
        magic <> SCREEN_RING_MAGIC || revoked <> 0 || gen <> expectedGen

let ringSurfaceState (ringKva: KPtr) : int =
    if kIsNull ringKva then SURFACE_STATE_CLOSED
    else kRd32 ringKva 44<bytes>

let ringSetSurfaceState (ringKva: KPtr) (state: int) : unit =
    if not (kIsNull ringKva) && kRd32 ringKva 0<bytes> = SCREEN_RING_MAGIC then
        kWr32 ringKva 44<bytes> state
        dmaWmb ()

/// Publish a zero-copy RO FrameLease descriptor into the SPSC ring.
/// No pixel bytes are copied: only the 64-byte lease metadata + Paddr/Kva is written.
let ringPublish
    (ringKva: KPtr)
    (expectedGen: int64)
    (lease: FrameLease)
    (flags: int)
    (tKind: int)
    (tId: int)
    : CaptureError option =
    if ringIsRevoked ringKva expectedGen then Some CaptureRevoked
    else
        let slotCount = kRd32 ringKva 8<bytes>
        let mask = kRd32 ringKva 12<bytes>
        let w = kRd64 ringKva 16<bytes>
        let r = kRd64 ringKva 24<bytes>
        if w - r >= int64 slotCount then
            let dropped = kRd64 ringKva 48<bytes>
            kWr64 ringKva 48<bytes> (dropped + 1L)
            Some CaptureRingFull
        else
            let idx = int (w &&& int64 mask)
            let off = slotOffset idx
            let slotPtr = kAdd ringKva off
            kWr32 slotPtr 0<bytes> idx
            kWr32 slotPtr 4<bytes> lease.Width
            kWr32 slotPtr 8<bytes> lease.Height
            kWr32 slotPtr 12<bytes> lease.Stride
            kWr32 slotPtr 16<bytes> lease.Format
            kWr32 slotPtr 20<bytes> (flags ||| LEASE_FLAG_RO)
            kWr64 slotPtr 24<bytes> lease.Seq
            kWr64 slotPtr 32<bytes> lease.TimestampNs
            kWr64 slotPtr 40<bytes> (int64 lease.Paddr)
            kWr64 slotPtr 48<bytes> (int64 lease.Kva)
            kWr32 slotPtr 56<bytes> tKind
            kWr32 slotPtr 60<bytes> tId
            dmaWmb ()
            kWr64 ringKva 16<bytes> (w + 1L)
            let pub = kRd64 ringKva 56<bytes>
            kWr64 ringKva 56<bytes> (pub + 1L)
            None

/// Acquire the next zero-copy RO FrameLease from the SPSC ring.
let ringTryAcquire (ringKva: KPtr) (expectedGen: int64) (expectedKind: int) (expectedId: int) : CaptureResult<FrameLease> =
    if ringIsRevoked ringKva expectedGen then CaptureErr CaptureRevoked
    else
        dmaRmb ()
        let mask = kRd32 ringKva 12<bytes>
        let w = kRd64 ringKva 16<bytes>
        let r = kRd64 ringKva 24<bytes>
        if r >= w then
            if kRd32 ringKva 44<bytes> = SURFACE_STATE_CLOSED then CaptureErr CaptureSurfaceClosed
            else CaptureErr CaptureRingEmpty
        else
            let idx = int (r &&& int64 mask)
            let slotPtr = kAdd ringKva (slotOffset idx)
            let tKind = kRd32 slotPtr 56<bytes>
            let tId = kRd32 slotPtr 60<bytes>
            if tKind <> expectedKind || tId <> expectedId then
                CaptureErr CaptureBadGrant
            else
                let lease =
                    { SlotIdx = kRd32 slotPtr 0<bytes>
                      Width = kRd32 slotPtr 4<bytes>
                      Height = kRd32 slotPtr 8<bytes>
                      Stride = kRd32 slotPtr 12<bytes>
                      Format = kRd32 slotPtr 16<bytes>
                      Seq = kRd64 slotPtr 24<bytes>
                      TimestampNs = kRd64 slotPtr 32<bytes>
                      Paddr = paddrOf (kRd64 slotPtr 40<bytes>)
                      Kva = kptrOf (kRd64 slotPtr 48<bytes>) }
                dmaWmb ()
                kWr64 ringKva 24<bytes> (r + 1L)
                CaptureOk lease

/// Immediately mark the ring revoked, bump generation, and zeroize all slot
/// descriptors so no stale surface Paddr/Kva remains readable.
let ringMarkRevoked (ringKva: KPtr) (newGeneration: int64) : unit =
    if not (kIsNull ringKva) && kRd32 ringKva 0<bytes> = SCREEN_RING_MAGIC then
        let slotCount = kRd32 ringKva 8<bytes>
        kWr32 ringKva 40<bytes> 1
        kWr64 ringKva 32<bytes> newGeneration
        kWr32 ringKva 44<bytes> SURFACE_STATE_CLOSED
        if isPowerOf2 slotCount then
            let slotsPtr = kAdd ringKva (SCREEN_RING_HEADER_BYTES * 1<bytes>)
            kZero slotsPtr ((slotCount * SCREEN_RING_SLOT_BYTES) * 1<bytes>)
        dmaWmb ()

let ringStats (ringKva: KPtr) : struct (int64 * int64 * int64 * int64) =
    if kIsNull ringKva || kRd32 ringKva 0<bytes> <> SCREEN_RING_MAGIC then
        struct (0L, 0L, 0L, 0L)
    else
        struct (kRd64 ringKva 16<bytes>, kRd64 ringKva 24<bytes>, kRd64 ringKva 48<bytes>, kRd64 ringKva 56<bytes>)

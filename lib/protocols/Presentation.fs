/// Authority is chosen at wiring time. It is never decoded from a client message.
module Presentation

[<RequireQualifiedAccess>]
type Grant =
    | Window
    /// One window, as Window, whose client is a nested desktop's own compositor.
    /// Only trusted wiring that launches such a desktop assigns it.
    | Desktop
    | WindowFactory
    | Framebuffer
    | Demo
    | Display

// Bounded by the number of distinct surfaces the connection can stage.
[<Literal>]
let factoryCapacity = 4

let canCreate grant typed live =
    match grant with
    | Grant.Window | Grant.Desktop -> typed && live = 0
    | Grant.WindowFactory -> typed && live < factoryCapacity
    | Grant.Framebuffer | Grant.Demo -> not typed && live = 0
    | Grant.Display -> false

let hasEvents grant =
    match grant with
    | Grant.Window | Grant.Desktop | Grant.WindowFactory -> true
    | _ -> false

// A frame is a complete image. Empty damage means repaint the entire image.
// Divide before multiplying: extents and pitch can be supplied by another process.
let fits bytes stride w h =
    w > 0 && h > 0 && stride > 0 && (stride &&& 3) = 0 && w <= stride / 4 && stride <= bytes / h

let damageFits w h x y dw dh =
    (x = 0 && y = 0 && dw = 0 && dh = 0) ||
    (x >= 0 && y >= 0 && dw > 0 && dh > 0 && dw <= w - x && dh <= h - y)

// ---- delegated rendering ------------------------------------------------------
// A render session draws images without needing a window. A window can then show
// one by its lease key, but only through the session which drew it.

/// A window alone grants no rendering, nor does half a lane or a lane without a
/// factory behind it.
let renderGranted (requests: int64) (replies: int64) (factory: bool) =
    requests <> 0L && replies <> 0L && factory

/// Largest Render/1 envelope that crosses a guest link.
let renderEnvelopeLimit = 8388608

/// Is this the next draw of its session? targetBytes is 0 for an invalid size.
let renderAdmits expected serial targetBytes length =
    serial > 0 && serial < 2147483647 && serial = expected && targetBytes > 0 &&
    length > 0 && length <= renderEnvelopeLimit

/// Keys of one issuer are positive and never repeat. 0 = used up.
let renderNextKey last =
    if last < 0 || last >= 2147483647 then 0 else last + 1

// A session keeps its last images: one shown, one on its way, one just drawn.
let renderLeaseLimit = 3
let renderLeaseBytes = 100663296L // 96 MiB

/// LeaseImage is the issuer's own buffer. A guest knows only the key.
type RenderLease =
    { LeaseKey: int; LeaseSerial: int; LeaseW: int; LeaseH: int; LeaseImage: int
      mutable LeaseShown: bool }

let private leaseBytes (lease: RenderLease) = int64 lease.LeaseW * int64 lease.LeaseH * 4L

/// Leases are in the order of issue. Returns struct (kept, dropped). The new lease
/// is always kept, and the oldest are dropped first.
let renderLeaseAdd (leases: RenderLease[]) (lease: RenderLease) : struct (RenderLease[] * RenderLease[]) =
    let mutable first = leases.Length
    let mutable bytes = leaseBytes lease
    while first > 0 && leases.Length - first + 2 <= renderLeaseLimit &&
          bytes + leaseBytes leases.[first - 1] <= renderLeaseBytes do
        first <- first - 1
        bytes <- bytes + leaseBytes leases.[first]
    let start = first
    let kept = leases.Length - start
    struct (Array.init (kept + 1) (fun i -> if i < kept then leases.[start + i] else lease),
            Array.init start (fun i -> leases.[i]))

/// The lease with exactly this key and size.
let renderLeaseFind (leases: RenderLease[]) key width height : RenderLease option =
    let mutable found = None
    for lease in leases do
        if key > 0 && lease.LeaseKey = key && lease.LeaseW = width && lease.LeaseH = height then found <- Some lease
    found

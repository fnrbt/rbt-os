module NtRootlessSurface

// ============================================================================
// Rootless NT Window Manager & Surface/1 (Shm/1) Bridge ("NtRootless/1")
//
// Translates win32k redirected-SURFOBJ surfaces (top-level windows, dialogs,
// and owner-relative popups) into isolated per-session compositor surfaces
// with mandatory trust markings, strict per-session HWND isolation, bounded
// per-window input queues, and atomic cascade teardown.
//
// Zero module-level mutable state. Strict rbtc subset outside #if HOST_TEST:
// no System.*, sprintf, printfn, failwithf, ResizeArray, Dictionary, HashSet,
// or Array.blit. Compiles identically under rbtc (#if !HOST_TEST) and
// dotnet fsi (--define:HOST_TEST --define:VFS_SCOPE_HOST).
// ============================================================================

open NtStatus

[<Literal>]
let maxWindows = 64

[<Literal>]
let maxInputQueue = 32

[<Literal>]
let maxDisplayW = 3840

[<Literal>]
let maxDisplayH = 2160

// CapRpc error constants matching os/cap_rpc.fs (available on HOST_TEST too).
[<Literal>]
let private rpcClosed = 1

[<Literal>]
let private rpcUnknown = 2

[<Literal>]
let private rpcBadType = 3

[<Literal>]
let private rpcExhausted = 4

[<Literal>]
let private rpcDenied = 5

// ----------------------------------------------------------------------------
// Core types & trust markings
// ----------------------------------------------------------------------------

type WindowRole =
    | TopLevel
    | Popup
    | Dialog

type TrustMarking = {
    Label: string
    BorderRgb: uint32
    ForceBorder: bool
}

let systemNtMarking : TrustMarking = {
    Label = "SYSTEM NT"
    BorderRgb = 0x2E7CF6u
    ForceBorder = true
}

let ephemeralNtMarking : TrustMarking = {
    Label = "EPHEMERAL NT"
    BorderRgb = 0xF59E0Bu
    ForceBorder = true
}

let markingForInstance (instanceId: int) : TrustMarking =
    if instanceId = 0 then systemNtMarking else ephemeralNtMarking

type SurfaceBacking = {
    Alloc: int -> int -> int64
    Present: int64 -> int -> int -> int -> int -> bool
    Resize: int64 -> int -> int -> int64
    Destroy: int64 -> unit
}

type RootlessWindow = {
    SurfaceId: int
    Generation: int
    SessionId: int
    InstanceId: int
    Hwnd: int64
    Role: WindowRole
    OwnerSurfaceId: int
    RelX: int
    RelY: int
    ScreenX: int
    ScreenY: int
    Width: int
    Height: int
    Visible: bool
    Focused: bool
    CloseRequested: bool
    BackingId: int64
    FrontSlot: int          // 0 or 1: active double-buffered shared Prism surface slot
    SwapToken: int64        // monotonic zero-copy swap token published over rbt_ring
    ZeroCopyFlips: int      // count of 0-copy double-buffer flips
    PixelCopyCount: int     // always 0: zero pixel-copy blits
    Marking: TrustMarking
    PresentCount: int
    LastDirtyW: int
    LastDirtyH: int
}

// Zero-copy SPSC rbt_ring damage-rect + swap-token descriptor for NtRootlessSurface.
[<Literal>]
let presentRingDepth = 64

[<Literal>]
let presentRingMask = 63

[<Struct>]
type DamageSwapToken = {
    mutable SessionId: int
    mutable SurfaceId: int
    mutable BackingId: int64
    mutable SwapToken: int64
    mutable FrontSlot: int
    mutable Dx: int
    mutable Dy: int
    mutable Dw: int
    mutable Dh: int
}

type PresentRing = {
    Entries: DamageSwapToken[]
    mutable Head: uint32
    mutable Tail: uint32
    mutable Waiting: int
    Doorbell: unit -> unit
    mutable Doorbells: int64
    mutable Published: int64
    mutable PixelCopies: int64
}

let createPresentRing (doorbell: unit -> unit) : PresentRing =
    {
        Entries = Array.zeroCreate presentRingDepth
        Head = 0u
        Tail = 0u
        Waiting = 0
        Doorbell = doorbell
        Doorbells = 0L
        Published = 0L
        PixelCopies = 0L
    }

type InputEvent =
    | PointerMove of x: int * y: int
    | PointerButton of button: int * down: bool * x: int * y: int
    | Key of code: int * down: bool * mods: int
    | Focus of focused: bool
    | Configure of width: int * height: int
    | CloseRequested

type WindowSlot = {
    mutable Active: bool
    mutable SurfaceId: int
    mutable Generation: int
    mutable SessionId: int
    mutable InstanceId: int
    mutable Hwnd: int64
    mutable Role: WindowRole
    mutable OwnerSurfaceId: int
    mutable RelX: int
    mutable RelY: int
    mutable ScreenX: int
    mutable ScreenY: int
    mutable Width: int
    mutable Height: int
    mutable Visible: bool
    mutable Focused: bool
    mutable CloseRequested: bool
    mutable BackingId: int64
    mutable FrontSlot: int
    mutable SwapToken: int64
    mutable ZeroCopyFlips: int
    mutable PixelCopyCount: int
    mutable Marking: TrustMarking
    mutable PresentCount: int
    mutable LastDirtyW: int
    mutable LastDirtyH: int
    Queue: InputEvent[]
    mutable QHead: int
    mutable QTail: int
    mutable QCount: int
}

type Manager = {
    Backing: SurfaceBacking
    Slots: WindowSlot[]
    mutable NextGen: int
}

// ----------------------------------------------------------------------------
// In-memory SurfaceBacking (pure, bounded, zero module-level state)
// ----------------------------------------------------------------------------

type private MemBackingSlot = {
    mutable Active: bool
    mutable Id: int64
    mutable Width: int
    mutable Height: int
    mutable FrontSlot: int
    mutable Presents: int
    mutable PixelCopies: int
}

let inMemoryBacking () : SurfaceBacking =
    let slots = Array.init maxWindows (fun _ -> { Active = false; Id = 0L; Width = 0; Height = 0; FrontSlot = 0; Presents = 0; PixelCopies = 0 })
    let mutable nextId = 1L

    let find (id: int64) : int =
        if id <= 0L then -1
        else
            let mutable i = 0
            let mutable found = -1
            while i < slots.Length && found < 0 do
                if slots.[i].Active && slots.[i].Id = id then found <- i
                i <- i + 1
            found

    let alloc (w: int) (h: int) : int64 =
        if w <= 0 || w > maxDisplayW || h <= 0 || h > maxDisplayH then 0L
        else
            let mutable i = 0
            let mutable free = -1
            while i < slots.Length && free < 0 do
                if not slots.[i].Active then free <- i
                i <- i + 1
            if free < 0 then 0L
            else
                let id = nextId
                nextId <- nextId + 1L
                slots.[free].Active <- true
                slots.[free].Id <- id
                slots.[free].Width <- w
                slots.[free].Height <- h
                slots.[free].FrontSlot <- 0
                slots.[free].Presents <- 0
                slots.[free].PixelCopies <- 0
                id

    let present (id: int64) (dx: int) (dy: int) (dw: int) (dh: int) : bool =
        let idx = find id
        if idx < 0 then false
        else
            let s = slots.[idx]
            if dx < 0 || dy < 0 || dw <= 0 || dh <= 0 then false
            elif int64 dx + int64 dw > int64 s.Width || int64 dy + int64 dh > int64 s.Height then false
            else
                // Zero-copy double-buffer flip: toggle FrontSlot 0<->1, 0 pixel copies.
                s.FrontSlot <- 1 - s.FrontSlot
                s.Presents <- s.Presents + 1
                true

    let resize (id: int64) (w: int) (h: int) : int64 =
        if w <= 0 || w > maxDisplayW || h <= 0 || h > maxDisplayH then 0L
        else
            let idx = find id
            if idx < 0 then 0L
            else
                let newId = nextId
                nextId <- nextId + 1L
                slots.[idx].Id <- newId
                slots.[idx].Width <- w
                slots.[idx].Height <- h
                slots.[idx].FrontSlot <- 0
                newId

    let destroy (id: int64) : unit =
        let idx = find id
        if idx >= 0 then
            slots.[idx].Active <- false
            slots.[idx].Id <- 0L
            slots.[idx].Width <- 0
            slots.[idx].Height <- 0
            slots.[idx].FrontSlot <- 0
            slots.[idx].Presents <- 0
            slots.[idx].PixelCopies <- 0

    { Alloc = alloc; Present = present; Resize = resize; Destroy = destroy }

// ----------------------------------------------------------------------------
// Pure rbtc-safe string / parsing helpers
// ----------------------------------------------------------------------------

let roleToString (role: WindowRole) : string =
    match role with
    | TopLevel -> "toplevel"
    | Popup -> "popup"
    | Dialog -> "dialog"

let private asciiLower (c: int) : int =
    if c >= 65 && c <= 90 then c + 32 else c

let private sameAsciiCI (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while eq && i < a.Length do
            if asciiLower (int a.[i]) <> asciiLower (int b.[i]) then
                eq <- false
            i <- i + 1
        eq

let private splitPipe (s: string) : string[] =
    let mutable count = 1
    let mutable i = 0
    while i < s.Length do
        if s.[i] = '|' then count <- count + 1
        i <- i + 1
    let out = Array.create count ""
    let mutable idx = 0
    let mutable start = 0
    let mutable pos = 0
    while pos <= s.Length do
        if pos = s.Length || s.[pos] = '|' then
            let len = pos - start
            out.[idx] <- if len > 0 then s.Substring(start, len) else ""
            idx <- idx + 1
            start <- pos + 1
        pos <- pos + 1
    out

let private parseSignedInt (s: string) : int option =
    let n = s.Length
    if n = 0 then None
    else
        let mutable neg = false
        let mutable i = 0
        if s.[0] = '-' then
            neg <- true
            i <- 1
        if i >= n then None
        else
            let mutable acc = 0L
            let mutable ok = true
            let limit = if neg then 0x80000000L else 0x7FFFFFFFL
            while ok && i < n do
                let c = int s.[i]
                if c < 48 || c > 57 then ok <- false
                else
                    acc <- acc * 10L + int64 (c - 48)
                    if acc > limit then ok <- false
                i <- i + 1
            if not ok then None
            elif neg then Some (int (-acc))
            else Some (int acc)

let private parseInt64Signed (s: string) : int64 option =
    let n = s.Length
    if n = 0 then None
    else
        let mutable neg = false
        let mutable i = 0
        if s.[0] = '-' then
            neg <- true
            i <- 1
        if i >= n then None
        else
            let mutable acc = 0L
            let mutable ok = true
            while ok && i < n do
                let c = int s.[i]
                if c < 48 || c > 57 then ok <- false
                else
                    let d = int64 (c - 48)
                    if acc > (0x7FFFFFFFFFFFFFFFL - d) / 10L then ok <- false
                    else acc <- acc * 10L + d
                i <- i + 1
            if not ok then None
            elif neg then Some (-acc)
            else Some acc

let private clampOrigin (coord: int64) (extent: int) (displayMax: int) : int =
    let maxStart = int64 (displayMax - extent)
    let bound = if maxStart > 0L then maxStart else 0L
    if coord < 0L then 0
    elif coord > bound then int bound
    else int coord

let private validDims (w: int) (h: int) : bool =
    w > 0 && w <= maxDisplayW && h > 0 && h <= maxDisplayH

// ----------------------------------------------------------------------------
// Manager construction & slot helpers
// ----------------------------------------------------------------------------

let private makeEmptySlot () : WindowSlot =
    {
        Active = false
        SurfaceId = 0
        Generation = 0
        SessionId = 0
        InstanceId = 0
        Hwnd = 0L
        Role = TopLevel
        OwnerSurfaceId = 0
        RelX = 0
        RelY = 0
        ScreenX = 0
        ScreenY = 0
        Width = 0
        Height = 0
        Visible = false
        Focused = false
        CloseRequested = false
        BackingId = 0L
        FrontSlot = 0
        SwapToken = 0L
        ZeroCopyFlips = 0
        PixelCopyCount = 0
        Marking = systemNtMarking
        PresentCount = 0
        LastDirtyW = 0
        LastDirtyH = 0
        Queue = Array.create maxInputQueue (Focus false)
        QHead = 0
        QTail = 0
        QCount = 0
    }

let createManager (backing: SurfaceBacking) : Manager =
    {
        Backing = backing
        Slots = Array.init maxWindows (fun _ -> makeEmptySlot ())
        NextGen = 1
    }

let private snapshot (s: WindowSlot) : RootlessWindow =
    {
        SurfaceId = s.SurfaceId
        Generation = s.Generation
        SessionId = s.SessionId
        InstanceId = s.InstanceId
        Hwnd = s.Hwnd
        Role = s.Role
        OwnerSurfaceId = s.OwnerSurfaceId
        RelX = s.RelX
        RelY = s.RelY
        ScreenX = s.ScreenX
        ScreenY = s.ScreenY
        Width = s.Width
        Height = s.Height
        Visible = s.Visible
        Focused = s.Focused
        CloseRequested = s.CloseRequested
        BackingId = s.BackingId
        FrontSlot = s.FrontSlot
        SwapToken = s.SwapToken
        ZeroCopyFlips = s.ZeroCopyFlips
        PixelCopyCount = s.PixelCopyCount
        Marking = s.Marking
        PresentCount = s.PresentCount
        LastDirtyW = s.LastDirtyW
        LastDirtyH = s.LastDirtyH
    }

let private resolveSlot (mgr: Manager) (surfaceId: int) : int =
    if surfaceId <= 0 then -1
    else
        let slotIdx = surfaceId &&& 0x3F
        let gen = surfaceId >>> 6
        if gen <= 0 || slotIdx < 0 || slotIdx >= mgr.Slots.Length then -1
        else
            let s = mgr.Slots.[slotIdx]
            if s.Active && s.SurfaceId = surfaceId && s.Generation = gen then slotIdx
            else -1

let private resolveOwnedSlot (mgr: Manager) (sessionId: int) (surfaceId: int) : NtCapBridge.CapResult<int> =
    if sessionId <= 0 then NtCapBridge.CapErr invalidParameter
    else
        let idx = resolveSlot mgr surfaceId
        if idx < 0 then NtCapBridge.CapErr invalidHandle
        elif mgr.Slots.[idx].SessionId <> sessionId then NtCapBridge.CapErr accessDenied
        else NtCapBridge.CapOk idx

let private findFreeSlot (mgr: Manager) : int =
    let mutable i = 0
    let mutable free = -1
    while i < mgr.Slots.Length && free < 0 do
        if not mgr.Slots.[i].Active then free <- i
        i <- i + 1
    free

let private hasActiveHwnd (mgr: Manager) (sessionId: int) (hwnd: int64) : bool =
    let mutable i = 0
    let mutable found = false
    while i < mgr.Slots.Length && not found do
        let s = mgr.Slots.[i]
        if s.Active && s.SessionId = sessionId && s.Hwnd = hwnd then found <- true
        i <- i + 1
    found

let private enqueueEvent (s: WindowSlot) (ev: InputEvent) : bool =
    if s.QCount >= maxInputQueue then false
    else
        s.Queue.[s.QTail] <- ev
        s.QTail <- (s.QTail + 1) % maxInputQueue
        s.QCount <- s.QCount + 1
        true

let private clearSlot (mgr: Manager) (s: WindowSlot) : unit =
    let bid = s.BackingId
    s.Active <- false
    s.SurfaceId <- 0
    s.Generation <- 0
    s.SessionId <- 0
    s.InstanceId <- 0
    s.Hwnd <- 0L
    s.Role <- TopLevel
    s.OwnerSurfaceId <- 0
    s.RelX <- 0
    s.RelY <- 0
    s.ScreenX <- 0
    s.ScreenY <- 0
    s.Width <- 0
    s.Height <- 0
    s.Visible <- false
    s.Focused <- false
    s.CloseRequested <- false
    s.BackingId <- 0L
    s.FrontSlot <- 0
    s.SwapToken <- 0L
    s.ZeroCopyFlips <- 0
    s.PixelCopyCount <- 0
    s.Marking <- systemNtMarking
    s.PresentCount <- 0
    s.LastDirtyW <- 0
    s.LastDirtyH <- 0
    s.QHead <- 0
    s.QTail <- 0
    s.QCount <- 0
    if bid > 0L then
        mgr.Backing.Destroy bid

let private allocSurfaceId (mgr: Manager) (slotIdx: int) : int * int =
    let gen = mgr.NextGen
    if gen >= 0x01FFFFFF then (0, 0)
    else
        mgr.NextGen <- gen + 1
        let sid = (gen <<< 6) ||| (slotIdx &&& 0x3F)
        (sid, gen)

// ----------------------------------------------------------------------------
// Public window & surface API
// ----------------------------------------------------------------------------

let createToplevel
    (mgr: Manager)
    (sessionId: int)
    (instanceId: int)
    (hwnd: int64)
    (role: WindowRole)
    (x: int)
    (y: int)
    (w: int)
    (h: int)
    (marking: TrustMarking)
    : NtCapBridge.CapResult<RootlessWindow> =
    if sessionId <= 0 || instanceId < 0 || hwnd = 0L || not (validDims w h) then
        NtCapBridge.CapErr invalidParameter
    elif role = Popup then
        // Popups must be created via createPopup with an owner in the same session.
        NtCapBridge.CapErr invalidParameter
    elif hasActiveHwnd mgr sessionId hwnd then
        NtCapBridge.CapErr nameCollision
    else
        let slotIdx = findFreeSlot mgr
        if slotIdx < 0 then NtCapBridge.CapErr noResources
        else
            let (surfId, gen) = allocSurfaceId mgr slotIdx
            if surfId <= 0 then NtCapBridge.CapErr noResources
            else
                let bid = mgr.Backing.Alloc w h
                if bid <= 0L then NtCapBridge.CapErr noResources
                else
                    let s = mgr.Slots.[slotIdx]
                    let sx = clampOrigin (int64 x) w maxDisplayW
                    let sy = clampOrigin (int64 y) h maxDisplayH
                    s.Active <- true
                    s.SurfaceId <- surfId
                    s.Generation <- gen
                    s.SessionId <- sessionId
                    s.InstanceId <- instanceId
                    s.Hwnd <- hwnd
                    s.Role <- role
                    s.OwnerSurfaceId <- 0
                    s.RelX <- 0
                    s.RelY <- 0
                    s.ScreenX <- sx
                    s.ScreenY <- sy
                    s.Width <- w
                    s.Height <- h
                    s.Visible <- true
                    s.Focused <- false
                    s.CloseRequested <- false
                    s.BackingId <- bid
                    s.FrontSlot <- 0
                    s.SwapToken <- 0L
                    s.ZeroCopyFlips <- 0
                    s.PixelCopyCount <- 0
                    s.Marking <- marking
                    s.PresentCount <- 0
                    s.LastDirtyW <- 0
                    s.LastDirtyH <- 0
                    s.QHead <- 0
                    s.QTail <- 0
                    s.QCount <- 0
                    NtCapBridge.CapOk (snapshot s)

let createPopup
    (mgr: Manager)
    (sessionId: int)
    (hwnd: int64)
    (ownerSurfaceId: int)
    (relX: int)
    (relY: int)
    (w: int)
    (h: int)
    : NtCapBridge.CapResult<RootlessWindow> =
    if sessionId <= 0 || hwnd = 0L || not (validDims w h) then
        NtCapBridge.CapErr invalidParameter
    else
        match resolveOwnedSlot mgr sessionId ownerSurfaceId with
        | NtCapBridge.CapErr e -> NtCapBridge.CapErr e
        | NtCapBridge.CapOk ownerIdx ->
            if hasActiveHwnd mgr sessionId hwnd then
                NtCapBridge.CapErr nameCollision
            else
                let slotIdx = findFreeSlot mgr
                if slotIdx < 0 then NtCapBridge.CapErr noResources
                else
                    let (surfId, gen) = allocSurfaceId mgr slotIdx
                    if surfId <= 0 then NtCapBridge.CapErr noResources
                    else
                        let bid = mgr.Backing.Alloc w h
                        if bid <= 0L then NtCapBridge.CapErr noResources
                        else
                            let owner = mgr.Slots.[ownerIdx]
                            let sx = clampOrigin (int64 owner.ScreenX + int64 relX) w maxDisplayW
                            let sy = clampOrigin (int64 owner.ScreenY + int64 relY) h maxDisplayH
                            let s = mgr.Slots.[slotIdx]
                            s.Active <- true
                            s.SurfaceId <- surfId
                            s.Generation <- gen
                            s.SessionId <- sessionId
                            s.InstanceId <- owner.InstanceId
                            s.Hwnd <- hwnd
                            s.Role <- Popup
                            s.OwnerSurfaceId <- owner.SurfaceId
                            s.RelX <- relX
                            s.RelY <- relY
                            s.ScreenX <- sx
                            s.ScreenY <- sy
                            s.Width <- w
                            s.Height <- h
                            s.Visible <- true
                            s.Focused <- false
                            s.CloseRequested <- false
                            s.BackingId <- bid
                            s.FrontSlot <- 0
                            s.SwapToken <- 0L
                            s.ZeroCopyFlips <- 0
                            s.PixelCopyCount <- 0
                            s.Marking <- owner.Marking
                            s.PresentCount <- 0
                            s.LastDirtyW <- 0
                            s.LastDirtyH <- 0
                            s.QHead <- 0
                            s.QTail <- 0
                            s.QCount <- 0
                            NtCapBridge.CapOk (snapshot s)

let present
    (mgr: Manager)
    (sessionId: int)
    (surfaceId: int)
    (dx: int)
    (dy: int)
    (dw: int)
    (dh: int)
    : NtCapBridge.CapResult<RootlessWindow> =
    match resolveOwnedSlot mgr sessionId surfaceId with
    | NtCapBridge.CapErr e -> NtCapBridge.CapErr e
    | NtCapBridge.CapOk idx ->
        let s = mgr.Slots.[idx]
        if dx < 0 || dy < 0 || dw <= 0 || dh <= 0 then
            NtCapBridge.CapErr invalidParameter
        elif int64 dx + int64 dw > int64 s.Width || int64 dy + int64 dh > int64 s.Height then
            NtCapBridge.CapErr invalidParameter
        elif not (mgr.Backing.Present s.BackingId dx dy dw dh) then
            NtCapBridge.CapErr noResources
        else
            s.FrontSlot <- 1 - s.FrontSlot
            s.SwapToken <- s.SwapToken + 1L
            s.ZeroCopyFlips <- s.ZeroCopyFlips + 1
            s.PresentCount <- s.PresentCount + 1
            s.LastDirtyW <- dw
            s.LastDirtyH <- dh
            NtCapBridge.CapOk (snapshot s)

/// Zero-copy SPSC rbt_ring present: flips the double-buffered shared Prism surface
/// slot in-place (0 pixel copies) and publishes a tiny DamageSwapToken into `ring`
/// with doorbell-only wakeup (eliminating synchronous CapRpc text/exchange-page copies).
let publishPresentRing
    (ring: PresentRing)
    (mgr: Manager)
    (sessionId: int)
    (surfaceId: int)
    (dx: int)
    (dy: int)
    (dw: int)
    (dh: int)
    : NtCapBridge.CapResult<RootlessWindow> =
    if ring.Head - ring.Tail >= uint32 presentRingDepth then
        NtCapBridge.CapErr noResources
    else
        match present mgr sessionId surfaceId dx dy dw dh with
        | NtCapBridge.CapErr e -> NtCapBridge.CapErr e
        | NtCapBridge.CapOk win ->
            let idx = int (ring.Head &&& uint32 presentRingMask)
            ring.Entries.[idx] <-
                {
                    SessionId = win.SessionId
                    SurfaceId = win.SurfaceId
                    BackingId = win.BackingId
                    SwapToken = win.SwapToken
                    FrontSlot = win.FrontSlot
                    Dx = dx
                    Dy = dy
                    Dw = dw
                    Dh = dh
                }
            ring.Head <- ring.Head + 1u
            ring.Published <- ring.Published + 1L
            if ring.Waiting <> 0 then
                ring.Doorbells <- ring.Doorbells + 1L
                ring.Doorbell ()
            NtCapBridge.CapOk win

/// Compositor consumer drains all pending zero-copy damage-rect + swap-token flips
/// from `ring` in a single batch without synchronous IPC or pixel blits.
let drainPresentRing (ring: PresentRing) (onFlip: DamageSwapToken -> unit) : int =
    let mutable count = 0
    while ring.Tail <> ring.Head do
        let idx = int (ring.Tail &&& uint32 presentRingMask)
        let tok = ring.Entries.[idx]
        ring.Tail <- ring.Tail + 1u
        onFlip tok
        count <- count + 1
    count

/// Self-contained zero-copy double-buffer + SPSC PresentRing verification check.
let checkZeroCopy () : bool =
    let mgr = createManager (inMemoryBacking ())
    let mutable bells = 0
    let ring = createPresentRing (fun () -> bells <- bells + 1)
    match createToplevel mgr 1 0 0x4200L TopLevel 10 20 800 600 systemNtMarking with
    | NtCapBridge.CapErr _ -> false
    | NtCapBridge.CapOk w0 ->
        let r1 = publishPresentRing ring mgr 1 w0.SurfaceId 10 20 100 80
        let bellsBefore = bells
        ring.Waiting <- 1
        let r2 = publishPresentRing ring mgr 1 w0.SurfaceId 0 0 800 600
        ring.Waiting <- 0
        let r3 = publishPresentRing ring mgr 1 w0.SurfaceId 32 48 64 32
        let mutable seen = 0
        let mutable lastSlot = -1
        let mutable lastToken = 0L
        let mutable lastDw = 0
        let mutable lastDh = 0
        let drained =
            drainPresentRing ring (fun tok ->
                seen <- seen + 1
                lastSlot <- tok.FrontSlot
                lastToken <- tok.SwapToken
                lastDw <- tok.Dw
                lastDh <- tok.Dh)
        match r1, r2, r3 with
        | NtCapBridge.CapOk w1, NtCapBridge.CapOk w2, NtCapBridge.CapOk w3 ->
            w0.FrontSlot = 0 && w1.FrontSlot = 1 && w2.FrontSlot = 0 && w3.FrontSlot = 1 &&
            w1.SwapToken = 1L && w2.SwapToken = 2L && w3.SwapToken = 3L &&
            w3.ZeroCopyFlips = 3 && w3.PixelCopyCount = 0 &&
            bellsBefore = 0 && bells = 1 && ring.Published = 3L && ring.PixelCopies = 0L &&
            drained = 3 && seen = 3 && lastSlot = 1 && lastToken = 3L && lastDw = 64 && lastDh = 32
        | _ -> false

let configure
    (mgr: Manager)
    (sessionId: int)
    (surfaceId: int)
    (newW: int)
    (newH: int)
    : NtCapBridge.CapResult<RootlessWindow> =
    if not (validDims newW newH) then NtCapBridge.CapErr invalidParameter
    else
        match resolveOwnedSlot mgr sessionId surfaceId with
        | NtCapBridge.CapErr e -> NtCapBridge.CapErr e
        | NtCapBridge.CapOk idx ->
            let s = mgr.Slots.[idx]
            let newBid = mgr.Backing.Resize s.BackingId newW newH
            if newBid <= 0L then NtCapBridge.CapErr noResources
            else
                s.BackingId <- newBid
                s.Width <- newW
                s.Height <- newH
                s.ScreenX <- clampOrigin (int64 s.ScreenX) newW maxDisplayW
                s.ScreenY <- clampOrigin (int64 s.ScreenY) newH maxDisplayH
                enqueueEvent s (Configure (newW, newH)) |> ignore
                NtCapBridge.CapOk (snapshot s)

let setVisible
    (mgr: Manager)
    (sessionId: int)
    (surfaceId: int)
    (visible: bool)
    : NtCapBridge.CapResult<RootlessWindow> =
    match resolveOwnedSlot mgr sessionId surfaceId with
    | NtCapBridge.CapErr e -> NtCapBridge.CapErr e
    | NtCapBridge.CapOk idx ->
        let s = mgr.Slots.[idx]
        s.Visible <- visible
        NtCapBridge.CapOk (snapshot s)

let getWindow
    (mgr: Manager)
    (sessionId: int)
    (surfaceId: int)
    : NtCapBridge.CapResult<RootlessWindow> =
    match resolveOwnedSlot mgr sessionId surfaceId with
    | NtCapBridge.CapErr e -> NtCapBridge.CapErr e
    | NtCapBridge.CapOk idx -> NtCapBridge.CapOk (snapshot mgr.Slots.[idx])

let lookupByHwnd
    (mgr: Manager)
    (sessionId: int)
    (hwnd: int64)
    : NtCapBridge.CapResult<RootlessWindow> =
    if sessionId <= 0 || hwnd = 0L then NtCapBridge.CapErr invalidParameter
    else
        let mutable i = 0
        let mutable ownIdx = -1
        let mutable foreignFound = false
        while i < mgr.Slots.Length && ownIdx < 0 do
            let s = mgr.Slots.[i]
            if s.Active && s.Hwnd = hwnd then
                if s.SessionId = sessionId then ownIdx <- i
                else foreignFound <- true
            i <- i + 1
        if ownIdx >= 0 then NtCapBridge.CapOk (snapshot mgr.Slots.[ownIdx])
        elif foreignFound then NtCapBridge.CapErr accessDenied
        else NtCapBridge.CapErr nameNotFound

let requestClose
    (mgr: Manager)
    (sessionId: int)
    (surfaceId: int)
    : NtCapBridge.CapResult<RootlessWindow> =
    match resolveOwnedSlot mgr sessionId surfaceId with
    | NtCapBridge.CapErr e -> NtCapBridge.CapErr e
    | NtCapBridge.CapOk idx ->
        let s = mgr.Slots.[idx]
        s.CloseRequested <- true
        enqueueEvent s CloseRequested |> ignore
        NtCapBridge.CapOk (snapshot s)

let deliverInput
    (mgr: Manager)
    (sessionId: int)
    (surfaceId: int)
    (ev: InputEvent)
    : NtCapBridge.CapResult<unit> =
    match resolveOwnedSlot mgr sessionId surfaceId with
    | NtCapBridge.CapErr e -> NtCapBridge.CapErr e
    | NtCapBridge.CapOk idx ->
        let s = mgr.Slots.[idx]
        if not (enqueueEvent s ev) then
            NtCapBridge.CapErr noResources
        else
            match ev with
            | Focus f ->
                if f then
                    let mutable i = 0
                    while i < mgr.Slots.Length do
                        let other = mgr.Slots.[i]
                        if other.Active && other.SessionId = sessionId && i <> idx then
                            other.Focused <- false
                        i <- i + 1
                s.Focused <- f
            | CloseRequested ->
                s.CloseRequested <- true
            | _ -> ()
            NtCapBridge.CapOk ()

let pollInput
    (mgr: Manager)
    (sessionId: int)
    (surfaceId: int)
    : NtCapBridge.CapResult<InputEvent option> =
    match resolveOwnedSlot mgr sessionId surfaceId with
    | NtCapBridge.CapErr e -> NtCapBridge.CapErr e
    | NtCapBridge.CapOk idx ->
        let s = mgr.Slots.[idx]
        if s.QCount = 0 then NtCapBridge.CapOk None
        else
            let ev = s.Queue.[s.QHead]
            s.Queue.[s.QHead] <- Focus false
            s.QHead <- (s.QHead + 1) % maxInputQueue
            s.QCount <- s.QCount - 1
            NtCapBridge.CapOk (Some ev)

let destroyWindow
    (mgr: Manager)
    (sessionId: int)
    (surfaceId: int)
    : NtCapBridge.CapResult<int> =
    match resolveOwnedSlot mgr sessionId surfaceId with
    | NtCapBridge.CapErr e -> NtCapBridge.CapErr e
    | NtCapBridge.CapOk rootIdx ->
        let marked = Array.create maxWindows false
        let doomedIds = Array.create maxWindows 0
        marked.[rootIdx] <- true
        doomedIds.[rootIdx] <- mgr.Slots.[rootIdx].SurfaceId
        let mutable changed = true
        while changed do
            changed <- false
            let mutable i = 0
            while i < mgr.Slots.Length do
                if not marked.[i] then
                    let s = mgr.Slots.[i]
                    if s.Active && s.SessionId = sessionId && s.OwnerSurfaceId > 0 then
                        let mutable j = 0
                        let mutable hit = false
                        while j < mgr.Slots.Length && not hit do
                            if marked.[j] && doomedIds.[j] = s.OwnerSurfaceId then hit <- true
                            j <- j + 1
                        if hit then
                            marked.[i] <- true
                            doomedIds.[i] <- s.SurfaceId
                            changed <- true
                i <- i + 1
        let mutable count = 0
        let mutable i = 0
        while i < mgr.Slots.Length do
            if marked.[i] then
                clearSlot mgr mgr.Slots.[i]
                count <- count + 1
            i <- i + 1
        NtCapBridge.CapOk count

let destroySessionWindows (mgr: Manager) (sessionId: int) : int =
    if sessionId <= 0 then 0
    else
        let mutable count = 0
        let mutable i = 0
        while i < mgr.Slots.Length do
            let s = mgr.Slots.[i]
            if s.Active && s.SessionId = sessionId then
                clearSlot mgr s
                count <- count + 1
            i <- i + 1
        count

let listWindows (mgr: Manager) (sessionId: int) : RootlessWindow[] =
    if sessionId <= 0 then [||]
    else
        let mutable count = 0
        let mutable i = 0
        while i < mgr.Slots.Length do
            let s = mgr.Slots.[i]
            if s.Active && s.SessionId = sessionId then count <- count + 1
            i <- i + 1
        let out = Array.zeroCreate<RootlessWindow> count
        let mutable k = 0
        i <- 0
        while i < mgr.Slots.Length do
            let s = mgr.Slots.[i]
            if s.Active && s.SessionId = sessionId then
                out.[k] <- snapshot s
                k <- k + 1
            i <- i + 1
        out

let countAllWindows (mgr: Manager) : int =
    let mutable count = 0
    let mutable i = 0
    while i < mgr.Slots.Length do
        if mgr.Slots.[i].Active then count <- count + 1
        i <- i + 1
    count

// ----------------------------------------------------------------------------
// CapRpc "NtRootless/1" service surface (RVal dispatch + native Value)
// ----------------------------------------------------------------------------

let private capErrToRpc (e: int<status>) : int =
    if e = accessDenied then rpcDenied
    elif e = noResources then rpcExhausted
    elif e = invalidHandle || e = nameNotFound then rpcUnknown
    else rpcBadType

let private windowToRVal (w: RootlessWindow) : CapRpc.RVal =
    CapRpc.RRecord [|
        ("surface_id", CapRpc.RWord (int64 w.SurfaceId))
        ("generation", CapRpc.RWord (int64 w.Generation))
        ("session_id", CapRpc.RWord (int64 w.SessionId))
        ("instance_id", CapRpc.RWord (int64 w.InstanceId))
        ("hwnd", CapRpc.RWord w.Hwnd)
        ("role", CapRpc.RText (roleToString w.Role))
        ("owner_surface_id", CapRpc.RWord (int64 w.OwnerSurfaceId))
        ("rel_x", CapRpc.RWord (int64 w.RelX))
        ("rel_y", CapRpc.RWord (int64 w.RelY))
        ("screen_x", CapRpc.RWord (int64 w.ScreenX))
        ("screen_y", CapRpc.RWord (int64 w.ScreenY))
        ("width", CapRpc.RWord (int64 w.Width))
        ("height", CapRpc.RWord (int64 w.Height))
        ("visible", CapRpc.RBool w.Visible)
        ("focused", CapRpc.RBool w.Focused)
        ("close_requested", CapRpc.RBool w.CloseRequested)
        ("backing_id", CapRpc.RWord w.BackingId)
        ("front_slot", CapRpc.RWord (int64 w.FrontSlot))
        ("swap_token", CapRpc.RWord w.SwapToken)
        ("zero_copy_flips", CapRpc.RWord (int64 w.ZeroCopyFlips))
        ("pixel_copy_count", CapRpc.RWord (int64 w.PixelCopyCount))
        ("trust_label", CapRpc.RText w.Marking.Label)
        ("border_rgb", CapRpc.RWord (int64 w.Marking.BorderRgb))
        ("force_border", CapRpc.RBool w.Marking.ForceBorder)
        ("present_count", CapRpc.RWord (int64 w.PresentCount))
        ("last_dirty_w", CapRpc.RWord (int64 w.LastDirtyW))
        ("last_dirty_h", CapRpc.RWord (int64 w.LastDirtyH))
    |]

let private parseRole (s: string) : WindowRole option =
    if sameAsciiCI s "toplevel" then Some TopLevel
    elif sameAsciiCI s "dialog" then Some Dialog
    else None

let private parseCreateToplevel (raw: string) : (int * int * int64 * WindowRole * int * int * int * int) option =
    let p = splitPipe raw
    if p.Length <> 8 then None
    else
        match parseSignedInt p.[0] with
        | None -> None
        | Some sid ->
            match parseSignedInt p.[1] with
            | None -> None
            | Some iid ->
                match parseInt64Signed p.[2] with
                | None -> None
                | Some hwnd ->
                    match parseRole p.[3] with
                    | None -> None
                    | Some role ->
                        match parseSignedInt p.[4] with
                        | None -> None
                        | Some x ->
                            match parseSignedInt p.[5] with
                            | None -> None
                            | Some y ->
                                match parseSignedInt p.[6] with
                                | None -> None
                                | Some w ->
                                    match parseSignedInt p.[7] with
                                    | None -> None
                                    | Some h -> Some (sid, iid, hwnd, role, x, y, w, h)

let private parseCreatePopup (raw: string) : (int * int64 * int * int * int * int * int) option =
    let p = splitPipe raw
    if p.Length <> 7 then None
    else
        match parseSignedInt p.[0] with
        | None -> None
        | Some sid ->
            match parseInt64Signed p.[1] with
            | None -> None
            | Some hwnd ->
                match parseSignedInt p.[2] with
                | None -> None
                | Some ownerId ->
                    match parseSignedInt p.[3] with
                    | None -> None
                    | Some rx ->
                        match parseSignedInt p.[4] with
                        | None -> None
                        | Some ry ->
                            match parseSignedInt p.[5] with
                            | None -> None
                            | Some w ->
                                match parseSignedInt p.[6] with
                                | None -> None
                                | Some h -> Some (sid, hwnd, ownerId, rx, ry, w, h)

let private parsePresent (raw: string) : (int * int * int * int * int * int) option =
    let p = splitPipe raw
    if p.Length <> 6 then None
    else
        match parseSignedInt p.[0] with
        | None -> None
        | Some sid ->
            match parseSignedInt p.[1] with
            | None -> None
            | Some surfId ->
                match parseSignedInt p.[2] with
                | None -> None
                | Some dx ->
                    match parseSignedInt p.[3] with
                    | None -> None
                    | Some dy ->
                        match parseSignedInt p.[4] with
                        | None -> None
                        | Some dw ->
                            match parseSignedInt p.[5] with
                            | None -> None
                            | Some dh -> Some (sid, surfId, dx, dy, dw, dh)

let private parseConfigure (raw: string) : (int * int * int * int) option =
    let p = splitPipe raw
    if p.Length <> 4 then None
    else
        match parseSignedInt p.[0] with
        | None -> None
        | Some sid ->
            match parseSignedInt p.[1] with
            | None -> None
            | Some surfId ->
                match parseSignedInt p.[2] with
                | None -> None
                | Some w ->
                    match parseSignedInt p.[3] with
                    | None -> None
                    | Some h -> Some (sid, surfId, w, h)

let private parseSidSurf (raw: string) : (int * int) option =
    let p = splitPipe raw
    if p.Length <> 2 then None
    else
        match parseSignedInt p.[0] with
        | None -> None
        | Some sid ->
            match parseSignedInt p.[1] with
            | None -> None
            | Some surfId -> Some (sid, surfId)

let private methodSigs () : CapRpc.Signature[] =
    [|
        { Name = "list_windows";    Id = 2; Input = CapRpc.wordKind; Output = CapRpc.listKind }
        { Name = "create_toplevel"; Id = 3; Input = CapRpc.textKind; Output = CapRpc.recordKind }
        { Name = "create_popup";    Id = 4; Input = CapRpc.textKind; Output = CapRpc.recordKind }
        { Name = "present";         Id = 5; Input = CapRpc.textKind; Output = CapRpc.recordKind }
        { Name = "configure";       Id = 6; Input = CapRpc.textKind; Output = CapRpc.recordKind }
        { Name = "close_window";    Id = 7; Input = CapRpc.textKind; Output = CapRpc.recordKind }
        { Name = "destroy_window";  Id = 8; Input = CapRpc.textKind; Output = CapRpc.wordKind }
    |]

/// Pure RVal dispatch for "NtRootless/1" — identical semantics on HOST_TEST and rbtc.
let dispatchRVal (mgr: Manager) (methodId: int) (arg: CapRpc.RVal) : CapRpc.RVal =
    if methodId = 0 then
        let sigs = methodSigs ()
        match arg with
        | CapRpc.RWord -1L -> CapRpc.RText "NtRootless/1"
        | CapRpc.RWord n when n >= 0L && n < int64 sigs.Length -> CapRpc.RDescription sigs.[int n]
        | _ -> CapRpc.RError rpcUnknown
    elif methodId = 1 then
        CapRpc.REmpty
    elif methodId = 2 then
        match arg with
        | CapRpc.RWord sid64 ->
            if sid64 <= 0L || sid64 > 0x7FFFFFFFL then CapRpc.RError rpcBadType
            else
                let wins = listWindows mgr (int sid64)
                let items = Array.zeroCreate<CapRpc.RVal> wins.Length
                let mutable i = 0
                while i < wins.Length do
                    items.[i] <- windowToRVal wins.[i]
                    i <- i + 1
                CapRpc.RList items
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 3 then
        // "sessionId|instanceId|hwnd|role|x|y|w|h"
        match arg with
        | CapRpc.RText raw ->
            match parseCreateToplevel raw with
            | None -> CapRpc.RError rpcBadType
            | Some (sid, iid, hwnd, role, x, y, w, h) ->
                let marking = markingForInstance iid
                match createToplevel mgr sid iid hwnd role x y w h marking with
                | NtCapBridge.CapOk win -> windowToRVal win
                | NtCapBridge.CapErr e -> CapRpc.RError (capErrToRpc e)
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 4 then
        // "sessionId|hwnd|ownerSurfaceId|relX|relY|w|h"
        match arg with
        | CapRpc.RText raw ->
            match parseCreatePopup raw with
            | None -> CapRpc.RError rpcBadType
            | Some (sid, hwnd, ownerId, rx, ry, w, h) ->
                match createPopup mgr sid hwnd ownerId rx ry w h with
                | NtCapBridge.CapOk win -> windowToRVal win
                | NtCapBridge.CapErr e -> CapRpc.RError (capErrToRpc e)
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 5 then
        // "sessionId|surfaceId|dx|dy|dw|dh"
        match arg with
        | CapRpc.RText raw ->
            match parsePresent raw with
            | None -> CapRpc.RError rpcBadType
            | Some (sid, surfId, dx, dy, dw, dh) ->
                match present mgr sid surfId dx dy dw dh with
                | NtCapBridge.CapOk win -> windowToRVal win
                | NtCapBridge.CapErr e -> CapRpc.RError (capErrToRpc e)
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 6 then
        // "sessionId|surfaceId|w|h"
        match arg with
        | CapRpc.RText raw ->
            match parseConfigure raw with
            | None -> CapRpc.RError rpcBadType
            | Some (sid, surfId, w, h) ->
                match configure mgr sid surfId w h with
                | NtCapBridge.CapOk win -> windowToRVal win
                | NtCapBridge.CapErr e -> CapRpc.RError (capErrToRpc e)
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 7 then
        // "sessionId|surfaceId"
        match arg with
        | CapRpc.RText raw ->
            match parseSidSurf raw with
            | None -> CapRpc.RError rpcBadType
            | Some (sid, surfId) ->
                match requestClose mgr sid surfId with
                | NtCapBridge.CapOk win -> windowToRVal win
                | NtCapBridge.CapErr e -> CapRpc.RError (capErrToRpc e)
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 8 then
        // "sessionId|surfaceId"
        match arg with
        | CapRpc.RText raw ->
            match parseSidSurf raw with
            | None -> CapRpc.RError rpcBadType
            | Some (sid, surfId) ->
                match destroyWindow mgr sid surfId with
                | NtCapBridge.CapOk count -> CapRpc.RWord (int64 count)
                | NtCapBridge.CapErr e -> CapRpc.RError (capErrToRpc e)
        | _ -> CapRpc.RError rpcBadType
    else
        CapRpc.RError rpcUnknown

#if !HOST_TEST
let private windowToNative (w: RootlessWindow) : CapRpc.Value =
    CapRpc.Record [|
        ("surface_id", CapRpc.Word (int64 w.SurfaceId))
        ("generation", CapRpc.Word (int64 w.Generation))
        ("session_id", CapRpc.Word (int64 w.SessionId))
        ("instance_id", CapRpc.Word (int64 w.InstanceId))
        ("hwnd", CapRpc.Word w.Hwnd)
        ("role", CapRpc.Text (roleToString w.Role))
        ("owner_surface_id", CapRpc.Word (int64 w.OwnerSurfaceId))
        ("rel_x", CapRpc.Word (int64 w.RelX))
        ("rel_y", CapRpc.Word (int64 w.RelY))
        ("screen_x", CapRpc.Word (int64 w.ScreenX))
        ("screen_y", CapRpc.Word (int64 w.ScreenY))
        ("width", CapRpc.Word (int64 w.Width))
        ("height", CapRpc.Word (int64 w.Height))
        ("visible", CapRpc.Bool w.Visible)
        ("focused", CapRpc.Bool w.Focused)
        ("close_requested", CapRpc.Bool w.CloseRequested)
        ("backing_id", CapRpc.Word w.BackingId)
        ("front_slot", CapRpc.Word (int64 w.FrontSlot))
        ("swap_token", CapRpc.Word w.SwapToken)
        ("zero_copy_flips", CapRpc.Word (int64 w.ZeroCopyFlips))
        ("pixel_copy_count", CapRpc.Word (int64 w.PixelCopyCount))
        ("trust_label", CapRpc.Text w.Marking.Label)
        ("border_rgb", CapRpc.Word (int64 w.Marking.BorderRgb))
        ("force_border", CapRpc.Bool w.Marking.ForceBorder)
        ("present_count", CapRpc.Word (int64 w.PresentCount))
        ("last_dirty_w", CapRpc.Word (int64 w.LastDirtyW))
        ("last_dirty_h", CapRpc.Word (int64 w.LastDirtyH))
    |]

let private capErrToNative (e: int<status>) : int =
    if e = accessDenied then CapRpc.denied
    elif e = noResources then CapRpc.exhausted
    elif e = invalidHandle || e = nameNotFound then CapRpc.unknown
    else CapRpc.badType

/// Expose an NtRootlessSurface Manager as a native CapRpc "NtRootless/1" service capability.
let capRpcService (mgr: Manager) : CapRpc.Value =
    CapRpc.service "NtRootless/1" [|
        CapRpc.methodOf 2 "list_windows" CapRpc.wordKind CapRpc.listKind (fun arg ->
            match arg with
            | CapRpc.Word sid64 ->
                if sid64 <= 0L || sid64 > 0x7FFFFFFFL then CapRpc.Error CapRpc.badType
                else
                    let wins = listWindows mgr (int sid64)
                    let items = Array.zeroCreate<CapRpc.Value> wins.Length
                    let mutable i = 0
                    while i < wins.Length do
                        items.[i] <- windowToNative wins.[i]
                        i <- i + 1
                    CapRpc.List items
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 3 "create_toplevel" CapRpc.textKind CapRpc.recordKind (fun arg ->
            match arg with
            | CapRpc.Text raw ->
                match parseCreateToplevel raw with
                | None -> CapRpc.Error CapRpc.badType
                | Some (sid, iid, hwnd, role, x, y, w, h) ->
                    let marking = markingForInstance iid
                    match createToplevel mgr sid iid hwnd role x y w h marking with
                    | NtCapBridge.CapOk win -> windowToNative win
                    | NtCapBridge.CapErr e -> CapRpc.Error (capErrToNative e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 4 "create_popup" CapRpc.textKind CapRpc.recordKind (fun arg ->
            match arg with
            | CapRpc.Text raw ->
                match parseCreatePopup raw with
                | None -> CapRpc.Error CapRpc.badType
                | Some (sid, hwnd, ownerId, rx, ry, w, h) ->
                    match createPopup mgr sid hwnd ownerId rx ry w h with
                    | NtCapBridge.CapOk win -> windowToNative win
                    | NtCapBridge.CapErr e -> CapRpc.Error (capErrToNative e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 5 "present" CapRpc.textKind CapRpc.recordKind (fun arg ->
            match arg with
            | CapRpc.Text raw ->
                match parsePresent raw with
                | None -> CapRpc.Error CapRpc.badType
                | Some (sid, surfId, dx, dy, dw, dh) ->
                    match present mgr sid surfId dx dy dw dh with
                    | NtCapBridge.CapOk win -> windowToNative win
                    | NtCapBridge.CapErr e -> CapRpc.Error (capErrToNative e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 6 "configure" CapRpc.textKind CapRpc.recordKind (fun arg ->
            match arg with
            | CapRpc.Text raw ->
                match parseConfigure raw with
                | None -> CapRpc.Error CapRpc.badType
                | Some (sid, surfId, w, h) ->
                    match configure mgr sid surfId w h with
                    | NtCapBridge.CapOk win -> windowToNative win
                    | NtCapBridge.CapErr e -> CapRpc.Error (capErrToNative e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 7 "close_window" CapRpc.textKind CapRpc.recordKind (fun arg ->
            match arg with
            | CapRpc.Text raw ->
                match parseSidSurf raw with
                | None -> CapRpc.Error CapRpc.badType
                | Some (sid, surfId) ->
                    match requestClose mgr sid surfId with
                    | NtCapBridge.CapOk win -> windowToNative win
                    | NtCapBridge.CapErr e -> CapRpc.Error (capErrToNative e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 8 "destroy_window" CapRpc.textKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Text raw ->
                match parseSidSurf raw with
                | None -> CapRpc.Error CapRpc.badType
                | Some (sid, surfId) ->
                    match destroyWindow mgr sid surfId with
                    | NtCapBridge.CapOk count -> CapRpc.Word (int64 count)
                    | NtCapBridge.CapErr e -> CapRpc.Error (capErrToNative e)
            | _ -> CapRpc.Error CapRpc.badType)
    |]
#endif

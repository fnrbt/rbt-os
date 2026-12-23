module AppCaps

// ============================================================================
// Generic, format-agnostic OS Capability Port for dynamically loaded apps.
//
// Zero knowledge of HTTP, TLS, or Browser internals. Provides a bounded,
// generation-tagged handle table backed by explicit per-handle handlers and
// optional deterministic cleanup callbacks on revoke/retire.
// ============================================================================

type CapKind =
    | Net
    | BlockLease
    | VfsScope
    | UserProcess
    | Gpu
    | Audio
    | Fonts
    | TrustAnchors
    | Clock
    | Packages
    | Custom of int

type CapError =
    | InvalidHandle
    | StaleHandle
    | Revoked
    | Retired
    | PortFull
    | InvalidArg
    | HandlerError of int

type CapResult<'T> =
    | Ok of 'T
    | Err of CapError

type CapHandle =
    { Slot: int
      Generation: int64
      Kind: CapKind }

type CapHandler = int -> int64 -> byte[] -> CapResult<byte[]>

type private Slot =
    { mutable Active: bool
      mutable Generation: int64
      mutable Kind: CapKind
      mutable Handler: CapHandler option
      mutable Cleanup: (unit -> unit) option }

type CapPort =
    private
        { MaxHandles: int
          Slots: Slot[]
          mutable NextGen: int64
          mutable ActiveCount: int
          mutable Retired: bool }

let private sameKind a b =
    match a, b with
    | Net, Net -> true
    | BlockLease, BlockLease -> true
    | VfsScope, VfsScope -> true
    | UserProcess, UserProcess -> true
    | Gpu, Gpu -> true
    | Audio, Audio -> true
    | Fonts, Fonts -> true
    | TrustAnchors, TrustAnchors -> true
    | Clock, Clock -> true
    | Packages, Packages -> true
    | Custom x, Custom y -> x = y
    | _ -> false

let private emptySlot () =
    { Active = false
      Generation = 0L
      Kind = Custom 0
      Handler = None
      Cleanup = None }

let createPort (maxHandles: int) : CapPort =
    if maxHandles <= 0 then failwith "AppCaps.createPort: maxHandles must be positive"
    let slots = Array.init maxHandles (fun _ -> emptySlot ())
    { MaxHandles = maxHandles
      Slots = slots
      NextGen = 1L
      ActiveCount = 0
      Retired = false }

let private nextGeneration (port: CapPort) =
    let g = port.NextGen
    port.NextGen <- g + 1L
    g

let registerWithCleanup (port: CapPort) (kind: CapKind) (handler: CapHandler) (onCleanup: (unit -> unit) option) : CapResult<CapHandle> =
    if port.Retired then Err Retired
    elif port.ActiveCount >= port.MaxHandles then Err PortFull
    else
        let mutable free = -1
        let mutable i = 0
        while i < port.MaxHandles && free < 0 do
            if not port.Slots.[i].Active then free <- i
            i <- i + 1
        if free < 0 then Err PortFull
        else
            let gen = nextGeneration port
            let slot = port.Slots.[free]
            slot.Active <- true
            slot.Generation <- gen
            slot.Kind <- kind
            slot.Handler <- Some handler
            slot.Cleanup <- onCleanup
            port.ActiveCount <- port.ActiveCount + 1
            Ok { Slot = free; Generation = gen; Kind = kind }

let register (port: CapPort) (kind: CapKind) (handler: CapHandler) : CapResult<CapHandle> =
    registerWithCleanup port kind handler None

let private validateHandle (port: CapPort) (handle: CapHandle) : CapResult<Slot> =
    if port.Retired then Err Retired
    elif handle.Slot < 0 || handle.Slot >= port.MaxHandles || handle.Generation <= 0L then Err InvalidHandle
    else
        let slot = port.Slots.[handle.Slot]
        if slot.Generation = 0L then Err InvalidHandle
        elif slot.Generation <> handle.Generation then Err StaleHandle
        elif not slot.Active then Err Revoked
        elif not (sameKind slot.Kind handle.Kind) then Err InvalidHandle
        else Ok slot

let revokeHandle (port: CapPort) (handle: CapHandle) : CapResult<unit> =
    match validateHandle port handle with
    | Err e -> Err e
    | Ok slot ->
        let cleanup = slot.Cleanup
        slot.Active <- false
        slot.Handler <- None
        slot.Cleanup <- None
        port.ActiveCount <- port.ActiveCount - 1
        match cleanup with
        | Some fn -> fn ()
        | None -> ()
        Ok ()

let invoke (port: CapPort) (handle: CapHandle) (op: int) (payload: byte[]) : CapResult<byte[]> =
    match validateHandle port handle with
    | Err e -> Err e
    | Ok slot ->
        match slot.Handler with
        | None -> Err Revoked
        | Some handler -> handler op handle.Generation payload

let listHandles (port: CapPort) : CapHandle[] =
    if port.Retired || port.ActiveCount = 0 then [||]
    else
        let result = Array.zeroCreate<CapHandle> port.ActiveCount
        let mutable out = 0
        for i = 0 to port.MaxHandles - 1 do
            let slot = port.Slots.[i]
            if slot.Active && out < result.Length then
                result.[out] <- { Slot = i; Generation = slot.Generation; Kind = slot.Kind }
                out <- out + 1
        result

let retire (port: CapPort) : unit =
    if not port.Retired then
        port.Retired <- true
        let cleanups : (unit -> unit) option[] = Array.create port.MaxHandles None
        for i = 0 to port.MaxHandles - 1 do
            let slot = port.Slots.[i]
            if slot.Active then
                cleanups.[i] <- slot.Cleanup
                slot.Active <- false
            slot.Generation <- nextGeneration port
            slot.Handler <- None
            slot.Cleanup <- None
        port.ActiveCount <- 0
        for i = 0 to cleanups.Length - 1 do
            match cleanups.[i] with
            | Some fn -> fn ()
            | None -> ()

// Build an AppCaps handler bound to a Fonts.View capability.
// Ops: 0 = default handle (i32 LE), 1 = match UTF-8 spec -> "h|fam|wt|it",
//      2 = list UTF-8, 3 = read full TTF bytes for i32 LE handle.
let fontsHandler (view: Fonts.View) : CapHandler =
    let putI32 v =
        [| byte (v &&& 0xFF); byte ((v >>> 8) &&& 0xFF); byte ((v >>> 16) &&& 0xFF); byte ((v >>> 24) &&& 0xFF) |]
    let asciiOut (s: string) =
        let out = Array.zeroCreate<byte> s.Length
        for i = 0 to s.Length - 1 do out.[i] <- byte (int s.[i] &&& 0x7F)
        out
    fun op _gen payload ->
        if Fonts.isRevoked view then Err Revoked
        else
            match op with
            | 0 ->
                let h = match Fonts.defaultFace view with Some info -> info.Handle | None -> 0
                Ok (putI32 h)
            | 1 ->
                Ok (asciiOut (Fonts.formatMatchBytes view payload))
            | 2 ->
                Ok (asciiOut (Fonts.formatList view))
            | 3 when payload.Length = 4 ->
                let h =
                    int payload.[0]
                    ||| (int payload.[1] <<< 8)
                    ||| (int payload.[2] <<< 16)
                    ||| (int payload.[3] <<< 24)
                match Fonts.readFace view h with
                | Some bytes -> Ok bytes
                | None -> Err (HandlerError -2)
            | _ -> Err InvalidArg

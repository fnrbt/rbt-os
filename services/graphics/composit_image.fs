/// Trusted RMC1 provider and per-desktop adapter for the native compositor.
/// Only the finished, immutable image crosses a process boundary. Never pass
/// an Instance: its entry record and moving roots belong to one display loop.
module CompositImage

open CompositWire

let entryName = "__managed_v1_composit_desktop_1"
let magic = 0x31434D52
let maxBytes = ManagedLink.singleBytes
// Budget for an overlay of up to 1280x800, the regular and semibold UI faces,
// retained widgets and raster scratch.
let semispace = 12 * 1024 * 1024

// Little-endian lengths followed by the desktop, entry stubs and runtime.
// Parse directly in the provider copy rather than duplicating the desktop.
let plan (bytes: byte[]) =
    let length = bytes.Length
    let word = Rbo.wordAt bytes
    if length < 16 || length > maxBytes || word 0 <> magic then None
    else
        let server = word 4
        let stubs = word 8
        let runtime = word 12
        if server <= 0 || stubs <= 0 || runtime <= 0 ||
           int64 server + int64 stubs + int64 runtime <> int64 length - 16L then None
        else
            ManagedLink.prepareSingle entryName bytes 16 [| server; stubs; runtime |]

#if RBO_HOST
// The Linux host supplies the same closure-entry ABI and drives these very
// same bindings against the linked RBO, not a .NET copy of Server.
type Instance = int64 -> int64
let invoke (instance: Instance) word = instance word
#else
type Image = private { Grant: FrozenBuf; Base: int64; Entry: int; Literals: int; LiteralSize: int; Initializers: int[] }

let share image child = bufFrozenShare image.Grant child
let reclaim image child = bufFrozenReclaim image.Grant child
let take image = bufFrozenTake image.Grant
let release image = bufFrozenRelease image.Grant

let private loadPlan (p: ManagedLink.Plan) =
    let layout = p.Layout
    let h = bufAllocPrivate (layout.Size * 1<bytes>)
    if h = 0 then None
    else
        let code = if bufIsContig h = 1 then int64 (bufAddrPtr h) else 0L
        let grant = if code <> 0L && ManagedLink.link p code code then bufFreeze h else noFrozenBuf
        if grant = noFrozenBuf then
            bufRelease h
            None
        else
            Some { Grant = grant; Base = code; Entry = layout.Entry; Literals = layout.Literals
                   LiteralSize = layout.LiteralSize; Initializers = layout.Initializers }

let loadBytes bytes = plan bytes |> Option.bind loadPlan

let private borrow h =
    let n = bufLen h
    if n < 16 || n > maxBytes then None
    elif bufSpan h 0 >= n then Rt.bytesCopyOut (bufAtPtr h 0 n) (n * 1<bytes>) |> loadBytes
    else
        let data = Array.zeroCreate<byte> n
        let mutable offset = 0
        while offset < n do
            let span = min (bufSpan h offset) (n - offset)
            let ptr = bufAtPtr h offset span
            for i = 0 to span - 1 do data.[offset + i] <- byte (kRd8 ptr (i * 1<bytes>))
            offset <- offset + span
        loadBytes data

// Staged replacements are linked before installation without consuming the
// provider's bytes. Normal loads consume exactly one reference either way.
let validate h =
    match borrow h with
    | None -> false
    | Some image -> release image; true

let load h =
    let image = borrow h
    bufRelease h
    image

let loadFrozen grant =
    let n = bufFrozenLength grant
    let data = if n < 16 || n > maxBytes then None else bufFrozenBytes grant n
    bufFrozenRelease grant
    Option.bind loadBytes data

type Instance =
    private
    | Static of ActorInstance
    | Loaded of Image * ManagedWindow

let private version = request SceneVersion 0 0

// No kernel implementation: a missing or incompatible actor is a failed bind.
let openDesktop () =
    match rtActorOpen 2 with
    | Some actor ->
        if rtActorCall actor version = Some sceneAbi then Some (Static actor)
        else
            rtActorClose actor
            None
    | None -> None

// Borrowed only; callers must share before transferring to another desktop.
let image instance =
    match instance with
    | Static _ -> None
    | Loaded (image, _) -> Some image

// Takes ownership of an already-held image. Do not publish the entry if the
// initializer failed or did not install the required strong root.
let start image =
    match rtManagedOpenSized semispace image.Base image.Literals image.LiteralSize image.Initializers with
    | Some heap when rtManagedRoot heap 0 <> 0L &&
                     rtManagedCall heap (image.Base + int64 image.Entry) version = Some sceneAbi ->
        Some (Loaded (image, heap))
    | failed ->
        Option.iter rtManagedClose failed
        release image
        None

let close instance =
    match instance with
    | Static actor -> rtActorClose actor
    | Loaded (image, heap) ->
        rtManagedClose heap
        release image

let invoke instance word =
    let result =
        match instance with
        | Static actor -> rtActorCall actor word
        | Loaded (image, heap) -> rtManagedCall heap (image.Base + int64 image.Entry) word
    match result with
    | Some value -> value
    | None -> failwith "compositor server exception"
#endif

let map s sid = invoke s (request Map sid 0) |> ignore
let remove s sid = invoke s (request Remove sid 0) |> ignore
let raiseWindow s sid = invoke s (request Raise sid 0) |> ignore
let focus s sid = invoke s (request Focus sid 0) = 1L
let focused s = int (invoke s (request Focused 0 0))
let selectWorkspace s ws = invoke s (request SelectWorkspace ws 0) = 1L
let moveToWorkspace s sid ws = invoke s (request MoveToWorkspace sid ws) |> ignore
let workspace s = int (invoke s (request Workspace 0 0))
let workspaceOf s sid = int (invoke s (request WorkspaceOf sid 0))
let isVisible s sid = invoke s (request IsVisible sid 0) = 1L
let count s = int (invoke s (request Count 0 0))
let item s index = int (invoke s (request Item index 0))
let replacement s sid mask = int (invoke s (request Replacement sid mask))
let top s mask = replacement s -1 mask
let place s width height =
    let xy = invoke s (request Place width height)
    struct (int xy, int (xy >>> 32))

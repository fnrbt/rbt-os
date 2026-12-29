/// Guest end of ShellWire.Face, compiled into managed guests only. The page is
/// borrowed for one call: its bytes are copied into this heap before replying and
/// its address is never stored. A guest gains two UI typefaces, optionally a code
/// typeface, and no authority.
module GuestFaces

open Addr
open Units
open Rbt.Renderer
open ShellWire

type Receiver =
    private
        { mutable Regular: byte[]
          mutable Bold: byte[]
          mutable Role: int
          mutable Offset: int
          mutable Ready: (Text.FontData * Text.FontData) option
          // MonoOpen: the UI pair waits in Ready and no code face was adopted yet.
          mutable MonoOpen: bool
          mutable Mono: byte[]
          mutable MonoOffset: int
          mutable MonoReady: Text.FontData option }

let create () =
    { Regular = [||]; Bold = [||]; Role = 0; Offset = 0; Ready = None
      MonoOpen = false; Mono = [||]; MonoOffset = 0; MonoReady = None }

let private discard receiver =
    receiver.Regular <- [||]
    receiver.Bold <- [||]
    receiver.Role <- 0
    receiver.Offset <- 0

let private discardMono receiver =
    receiver.Mono <- [||]
    receiver.MonoOffset <- 0

let private usable (face: Text.FontData) =
    match face.Face with
    | Text.ScalableFace font -> (font.Lookup (int 'A')).IsSome
    | _ -> false

// Printable ASCII must be complete and share one positive advance.
let private monospaced (face: Text.FontData) =
    match face.Face with
    | Text.ScalableFace font ->
        let advance cp =
            match font.Lookup cp with
            | Some id -> font.Advance id font.UnitsPerEm
            | None -> 0.0
        let width = advance 32
        let mutable same = width > 0.0
        for cp = 33 to 126 do
            if advance cp <> width then same <- false
        same
    | _ -> false

let private openFace registry (data: byte[]) =
    let handle = WebFont.register registry data
    if handle < 3 then None else WebFont.scalableFace registry handle

// The registry takes ownership of the arrays and is dropped here; only the two
// faces stay alive. A font that trips a bounds check is merely malformed.
let private load regular bold =
    try
        let registry = WebFont.create ()
        match openFace registry regular, openFace registry bold with
        | Some r, Some b when usable r && usable b -> Some (r, b)
        | _ -> None
    with _ -> None

let private loadMono data =
    try
        match openFace (WebFont.create ()) data with
        | Some face when monospaced face -> Some face
        | _ -> None
    with _ -> None

let private copyChunk (page: KPtr) (data: byte[]) offset count =
    for i = 0 to count - 1 do
        data.[offset + i] <- byte (kRd8 page ((FaceHeaderBytes + i) * 1<bytes>))

// One chunk of the code face. Every refusal drops its partial copy, and nothing
// here touches the adopted UI pair.
let private receiveMono receiver (page: KPtr) =
    let role = kRd32 page 0<bytes>
    let total = kRd32 page 4<bytes>
    let offset = kRd32 page 8<bytes>
    let count = kRd32 page 12<bytes>
    // Nothing is allocated or copied until the whole header is consistent.
    let valid =
        receiver.MonoOpen && role = FaceMonoRole && offset = receiver.MonoOffset &&
        total > 0 && total <= MaxFaceBytes && (offset = 0 || total = receiver.Mono.Length) &&
        count = min FaceChunkBytes (total - offset)
    if not valid then
        discardMono receiver
        FaceRefused
    else
        if offset = 0 then receiver.Mono <- Array.zeroCreate<byte> total
        copyChunk page receiver.Mono offset count
        if offset + count < total then
            receiver.MonoOffset <- offset + count
            FaceMore
        else
            let ready = loadMono receiver.Mono
            discardMono receiver
            receiver.MonoReady <- ready
            receiver.MonoOpen <- ready.IsNone
            if ready.IsSome then FaceReady else FaceRefused

/// Handle one chunk. A refusal forgets the partial offer; a new one may start
/// from its first chunk. Once both UI faces are adopted, only one code face is
/// still accepted, and further offers are refused.
let receive receiver (page: KPtr) =
    if receiver.Ready.IsSome then receiveMono receiver page
    else
        let role = kRd32 page 0<bytes>
        let total = kRd32 page 4<bytes>
        let offset = kRd32 page 8<bytes>
        let count = kRd32 page 12<bytes>
        if role = 0 && offset = 0 then discard receiver
        // Nothing is allocated or copied until the whole header is consistent.
        let current = if receiver.Role = 0 then receiver.Regular else receiver.Bold
        let valid =
            role = receiver.Role && offset = receiver.Offset &&
            total > 0 && total <= MaxFaceBytes && (offset = 0 || total = current.Length) &&
            count = min FaceChunkBytes (total - offset)
        if not valid then
            discard receiver
            FaceRefused
        else
            let data = if offset = 0 then Array.zeroCreate<byte> total else current
            if offset = 0 then
                if role = 0 then receiver.Regular <- data else receiver.Bold <- data
            copyChunk page data offset count
            if offset + count < total then
                receiver.Offset <- offset + count
                FaceMore
            elif role = 0 then
                receiver.Role <- 1
                receiver.Offset <- 0
                FaceMore
            else
                let ready = load receiver.Regular receiver.Bold
                discard receiver
                receiver.Ready <- ready
                receiver.MonoOpen <- ready.IsSome
                receiver.MonoReady <- None
                if ready.IsSome then FaceReady else FaceRefused

/// The adopted (regular, semibold) faces, once. Drops an unfinished offer, but
/// keeps an adopted code face for `takeMono`.
let take receiver =
    let ready = receiver.Ready
    discard receiver
    discardMono receiver
    receiver.Ready <- None
    receiver.MonoOpen <- false
    ready

/// The adopted code face, once, whether before or after `take`. Ends the code
/// face offer and drops an unfinished one; the UI pair is unaffected.
let takeMono receiver : Text.FontData option =
    let ready = receiver.MonoReady
    discardMono receiver
    receiver.MonoReady <- None
    receiver.MonoOpen <- false
    ready

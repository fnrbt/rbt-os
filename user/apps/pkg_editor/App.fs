module PkgEditorApp

// The code editor as a dynamically loaded RBP1 package, built by build.sh and
// not part of the OS image. It holds no authority: its host lends a control
// page for each call, carries out the block requests and owns the window.

open Units
open Addr
open Managed.Api
open ShellWire
open Rbt.Renderer

[<Literal>]
let private opInit = 1
[<Literal>]
let private opPaint = 2
[<Literal>]
let private opStoreResult = 4
[<Literal>]
let private opFace = 5 // ShellWire.Face's page and replies, before Init only
[<Literal>]
let private opInput = 6 // i32 RawSurface scalar, pointer x, y, modifiers

// Payload: 0 asks whether the app can resize, else width | height <<< 16. No page.
[<Literal>]
let private opResize = 10

// Two frames of this size, the faces and a document fit a 16 MiB semispace.
let private maxWidth = 1280
let private maxHeight = 960

type private Fonts =
    { Code: Text.FontData
      Body: Text.FontData
      Strong: Text.FontData }

// Not a bare option, which would nest in the event's own.
type private Reply = { Text: string option }

type private State =
    { Faces: GuestFaces.Receiver
      mutable Fonts: Fonts option
      mutable W: int
      mutable H: int
      mutable Resized: bool // by opResize: Paint no longer changes the layout
      mutable Blocks: int
      mutable Scratch: KPtr
      mutable Pending: ManagedBlocks.Event<Reply> option
      // None until the store was read. Without a session there is nothing to
      // save, so a failed read can never lead to an overwrite.
      mutable Session: EditorSession.Session option }

let private validSize w h = w > 0 && h > 0 && w <= maxWidth && h <= maxHeight

// The first event after Init loads; any other saves.
let private advance (st: State) (ev: ManagedBlocks.Event<Reply>) success =
    match ManagedBlocks.advance ev success with
    | ManagedBlocks.Request word -> word
    | ManagedBlocks.Complete reply ->
        st.Pending <- None
        match st.Session, st.Fonts with
        | Some session, _ ->
            EditorSession.saved session
            1L
        | None, Some fonts ->
            st.Session <- Some (EditorSession.create fonts.Code fonts.Body fonts.Strong reply.Text st.W st.H)
            1L
        | _ -> 0L
    | ManagedBlocks.Failed ->
        st.Pending <- None
        match st.Session with
        | Some session ->
            EditorSession.failed session "storage full or unavailable"
            1L
        | None -> 0L

let private beginEvent (st: State) (op: ManagedDocument.Operation) =
    let ev =
        ManagedBlocks.start st.Scratch st.Blocks (fun device ->
            match ManagedDocument.run device op with
            | Ok text -> Ok { Text = text }
            | Error e -> Error e)
    st.Pending <- Some ev
    advance st ev true

// A code face is only ever adopted after the other two. Without one, code uses
// the body face; the embedded bitmap font is only for guests with no faces.
let private takeFonts (st: State) =
    let mono = GuestFaces.takeMono st.Faces
    match GuestFaces.take st.Faces with
    | Some (body, strong) ->
        let code = match mono with Some face -> face | None -> body
        { Code = code; Body = body; Strong = strong }
    | None ->
        let regular = NotoSans.regular ()
        { Code = regular; Body = regular; Strong = NotoSans.bold () }

let private handleInit (st: State) (page: KPtr) =
    let w = kRd32 page 0<bytes>
    let h = kRd32 page 4<bytes>
    if not (validSize w h) then 0L
    else
        st.W <- w
        st.H <- h
        st.Resized <- false
        st.Blocks <- kRd32 page 12<bytes>
        st.Scratch <- kRdPtr page 88<bytes>
        // Once per heap: a retried Init keeps the faces that were adopted.
        if st.Fonts.IsNone then st.Fonts <- Some (takeFonts st)
        // A repeated Init binds a new store, whose document is not this one.
        st.Session <- None
        st.Pending <- None
        if kIsNull st.Scratch then 0L else beginEvent st ManagedDocument.Load

let private resize (session: EditorSession.Session) w h =
    if w <> session.Board.Width || h <> session.Board.Height then EditorSession.resize session w h

// Without a document this only checks the size.
let private handleResize (st: State) (size: int64) =
    let w = int size &&& 0xFFFF
    let h = int (size >>> 16) &&& 0xFFFF
    if size = 0L then 1L
    elif size >>> 32 <> 0L || not (validSize w h) then 0L
    else
        match st.Session with
        | Some session ->
            st.Resized <- true
            resize session w h
            // Painting lays out the lines that input is hit-tested against.
            EditorSession.paint session |> ignore
        | None -> ()
        1L

let private handlePaint (st: State)(page: KPtr) =
    let target = kRd64 page 0<bytes>
    let stride = kRd32 page 8<bytes>
    let w = kRd32 page 12<bytes>
    let h = kRd32 page 16<bytes>
    match st.Session with
    // Once resized, refuse a frame of any other size.
    | Some session when target <> 0L && validSize w h && stride >= w * 4 && stride <= 0x7fffffff / h &&
                        (not st.Resized || (w = session.Board.Width && h = session.Board.Height)) ->
        resize session w h
        let frame = EditorSession.paint session
        // The target may be another buffer than last time, so copy it all.
        for y = 0 to h - 1 do
            kCopyPixels (kAdd (kptrOf target) (y * stride * 1<bytes>)) frame.Px (y * frame.W) w
        1L
    | _ -> 0L

// The snapshot is ASCII.
let private decode (data: byte[]) =
    let chars = Array.zeroCreate<char> data.Length
    for i = 0 to data.Length - 1 do chars.[i] <- char (int data.[i])
    System.String(chars)

let private handleInput (st: State)(page: KPtr) =
    match st.Session with
    | None -> 0L
    | Some session ->
        let scalar = kRd32 page 0<bytes>
        let x = kRd32 page 4<bytes>
        let y = kRd32 page 8<bytes>
        let mods = kRd32 page 12<bytes>
        let struct (repaint, snapshot) = EditorSession.dispatch session scalar mods x y
        match snapshot with
        | Some data -> beginEvent st (ManagedDocument.Save (decode data))
        | None -> if repaint then 1L else 0L

let main (slot: int64) =
    let st =
        { Faces = GuestFaces.create (); Fonts = None
          W = 0; H = 0; Resized = false; Blocks = 0; Scratch = kptrNull
          Pending = None; Session = None }
    let run (word: int64) =
        let op = int (uint64 word >>> 56)
        if word = CompositWire.request CompositWire.Collect 0 0 then collect ()
        elif op = opFace && st.Fonts.IsNone then int64 (GuestFaces.receive st.Faces (kptrOf (payload word)))
        elif op = opInit then handleInit st (kptrOf (payload word))
        elif op = opResize then handleResize st (payload word)
        elif op = opPaint then handlePaint st (kptrOf (payload word))
        elif op = opInput then handleInput st (kptrOf (payload word))
        elif op = opStoreResult then
            match st.Pending with
            | Some ev -> advance st ev (payload word = 1L)
            | None -> 0L
        else 0L
    publish slot run
    collect ()

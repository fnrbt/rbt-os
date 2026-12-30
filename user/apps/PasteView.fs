/// Clipboard keys for a native editor window. The chooser belongs to the
/// compositor; this holds at most one request and never keeps clipboard bytes.
module PasteView

type Host = private {
    Client: Paste.Client
    View: unit -> EditorApp.View
    mutable Focused: bool
    mutable Closed: bool
    mutable Request: (Paste.Ticket * (byte[] -> bool)) option
    // Changes whenever a request is dropped or focus moves, so that a call which
    // reenters the host cannot revive an old request.
    mutable Epoch: int
    // Keys whose press was consumed, and which still owe a release.
    mutable Taken: int list
    mutable PointerTaken: bool
}

let private escape = 1
let private keyX = 45
let private keyC = 46
let private keyV = 47

let create (client: Paste.Client) (view: unit -> EditorApp.View) : Host =
    { Client = client; View = view; Focused = false; Closed = false
      Request = None; Epoch = 0; Taken = []; PointerTaken = false }

let active (host: Host) : bool = Option.isSome host.Request

let private drop (host: Host) : unit =
    let request = host.Request
    host.Request <- None
    host.Epoch <- host.Epoch + 1
    match request with
    | Some (ticket, _) -> Paste.cancel ticket
    | None -> ()

/// Call for each focus generation, including when the document is replaced.
let focus (host: Host) : unit =
    host.Focused <- not host.Closed
    drop host

let blur (host: Host) : unit =
    host.Focused <- false
    host.PointerTaken <- false
    drop host

let close (host: Host) : unit =
    host.Closed <- true
    blur host
    Paste.close host.Client

/// Poll the request, if any. True once it ends, when the window needs a redraw.
let tick (host: Host) : bool =
    match host.Request with
    | None -> false
    | Some (ticket, apply) ->
        let epoch = host.Epoch
        let outcome = Paste.poll ticket
        if host.Epoch <> epoch then true
        else
            match outcome with
            | Paste.Pending -> false
            | Paste.Cancelled ->
                drop host
                true
            | Paste.Delivered bytes ->
                drop host
                // Refused if the text or selection has changed since the request.
                apply bytes |> ignore
                true

let private offer (host: Host) (view: EditorApp.View) (sensitive: bool) : unit =
    match view.CopySelection () with
    | Some bytes -> Paste.offer host.Client sensitive bytes |> ignore
    | None -> ()

/// Ask the compositor for a paste, as Ctrl+V does. Nothing happens without focus,
/// during another request, or while the editor has no settled place for the text.
let request (host: Host) : unit =
    if host.Focused && not (active host) then
        let epoch = host.Epoch
        // Fix the target before the chooser can appear.
        match (host.View ()).PasteTarget () with
        | None -> ()
        | Some apply ->
            match Paste.request host.Client with
            | None -> ()
            | Some ticket ->
                if host.Focused && host.Epoch = epoch then host.Request <- Some (ticket, apply)
                else Paste.cancel ticket

let private release (host: Host) (code: int) : unit =
    host.Taken <- List.filter (fun k -> k <> code) host.Taken

let private take (host: Host) (code: int) : unit =
    host.Taken <- code :: host.Taken

/// Evdev code, value (1 press, 2 repeat, 0 release) and modifiers. False leaves
/// the event to the host.
let key (host: Host) (code: int) (value: int) (mods: int) : bool =
    let taken = List.exists (fun k -> k = code) host.Taken
    // A new press also clears a key whose release went to another window.
    if taken && value <> 2 then release host code
    if active host then
        if value = 1 then
            take host code
            if code = escape then drop host
        true
    elif taken && value <> 1 then true
    elif value = 0 || (mods &&& 0x11) = 0 || (mods &&& 0xCC) <> 0 then false
    // A late chord after blur must not fall through to the editor's private
    // clipboard, especially a paste or a copy marked as sensitive.
    elif not host.Focused then
        let clipboard = code = keyC || code = keyX || code = keyV
        if clipboard && value = 1 then take host code
        clipboard
    else
        let shift = (mods &&& 0x22) <> 0
        // Ctrl+Shift+V falls through to the editor's private paste.
        let ours = code = keyC || (not shift && (code = keyX || code = keyV))
        if ours && value = 1 then
            take host code
            if code = keyV then request host
            else
                let view = host.View ()
                offer host view shift
                // The editor keeps its private copy, except of sensitive text.
                if not shift then view.Key code mods |> ignore
        ours

/// False leaves the event to the host. A button pressed during a request stays
/// consumed until its release, so it cannot start a drag once the request ends.
let pointer (host: Host) (_x: int) (_y: int) (down: bool) : bool =
    let consumed = active host || host.PointerTaken
    host.PointerTaken <- consumed && down
    consumed

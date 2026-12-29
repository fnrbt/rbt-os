/// The guest code editor, without its package wrapper or storage. The host
/// supplies the faces, saved text and input events, copies out the frame, and
/// reports what became of each snapshot it was asked to save.
/// (Editor itself is the namespace of the rope and its history.)
module EditorSession

module Workbench = EditorApp.Workbench

let fileName = "Main.fs"

let sample =
    "module Main\n\n" +
    "// Kepler's third law: distance in AU, period in days.\n" +
    "let earthYear = 365.25\n\n" +
    "let period distance =\n" +
    "    earthYear * sqrt (distance * distance * distance)\n\n" +
    "let planets =\n" +
    "    [ \"Mercury\", 0.387; \"Mars\", 1.524; \"Jupiter\", 5.203 ]\n\n" +
    "for name, distance in planets do\n" +
    "    let days = period distance\n" +
    "    printfn \"%-8s %8.1f days\" name days\n"

type Session =
    { Screen: EditorRender.Screen
      Board: Workbench.Board
      Snapshot: unit -> byte[]
      // Unreadable text is never shown, so it must not be overwritten.
      Writable: bool
      // The revision which the toolbar message describes.
      mutable Seen: int
      // The revision being saved by the host, or -1.
      mutable Saving: int }

let private readable (source: string) =
    let mutable valid = source.Length <= AppCanvas.documentBytes - AppCanvas.stateHeaderBytes
    let mutable i = 0
    while valid && i < source.Length do
        let c = int source.[i]
        valid <- c = 9 || c = 10 || c = 13 || (c >= 32 && c <= 126)
        i <- i + 1
    valid

let resize session width height =
    EditorRender.resize session.Screen session.Board (max 1 width) (max 1 height)

/// The faces are JetBrains Mono Regular, Inter Regular and Inter SemiBold.
/// Without a source, start from the sample.
let create code body strong (source: string option) width height =
    let screen = EditorRender.create [| [ code ]; [ body ]; [ strong ] |]
    let struct (text, message, writable) =
        match source with
        | None -> struct (sample, "New file", true)
        | Some text when readable text -> struct (text, "Opened " + fileName, true)
        | Some _ -> struct ("", "Too large or not ASCII. Saving disabled.", false)
    let struct (view, snapshot) = EditorApp.workspace screen.Metrics fileName text
    let board = Workbench.createEditor screen.Metrics view
    let session =
        { Screen = screen; Board = board; Snapshot = snapshot; Writable = writable
          Seen = view.Revision (); Saving = -1 }
    resize session width height
    Workbench.report board (not writable) message
    session

let needsPaint session = session.Board.Dirty <> 0

/// Draw any changes and return the renderer's framebuffer (W, H, Px). It is
/// borrowed until the next paint or resize.
let paint session =
    EditorRender.paint session.Screen session.Board |> ignore
    session.Screen.Raster.Finish ()

let private requestSave session =
    if not session.Writable then
        Workbench.report session.Board true "Not saved: the stored file is unreadable"
        None
    elif session.Saving >= 0 then
        // One at a time, so that each result belongs to a known revision.
        Workbench.working session.Board "Still saving..."
        None
    else
        let bytes = session.Snapshot ()
        session.Saving <- session.Seen
        Workbench.working session.Board "Saving..."
        Some bytes

/// Apply an input scalar, with x and y the pointer position (on motion, the
/// new one). Returns whether to repaint, and any bytes to save. The host must
/// answer those with saved or failed.
let dispatch session scalar mods x y : struct (bool * byte[] option) =
    let command = EditorRender.dispatch session.Board scalar mods x y
    let revision = session.Board.View.Revision ()
    if revision <> session.Seen then
        session.Seen <- revision
        if session.Writable then Workbench.working session.Board "Edited"
        else Workbench.report session.Board true "Edited. Saving disabled."
    let bytes = if command = 0 then requestSave session else None
    struct (needsPaint session, bytes)

/// The last snapshot is stored. Edits made since then remain unsaved.
let saved session =
    if session.Saving >= 0 then
        if session.Saving = session.Seen then Workbench.report session.Board false ("Saved " + fileName)
        else Workbench.working session.Board "Edited"
        session.Saving <- -1

/// The last snapshot could not be stored. The toolbar has a single line, so
/// only the first line of the reason is shown.
let failed session (reason: string) =
    if session.Saving >= 0 then
        let mutable n = 0
        while n < reason.Length && reason.[n] >= ' ' do n <- n + 1
        Workbench.report session.Board true ("Not saved: " + reason.Substring(0, n))
        session.Saving <- -1

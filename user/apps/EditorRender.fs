module EditorRender

// The editor window's shaped text, pixels and input, shared by the native
// Development app and guests. The host supplies the faces and window events,
// and presents the frame; nothing here depends on the OS.

open Rbt.Renderer
open Rbt.Renderer.Types

module Workbench = EditorApp.Workbench

// Fonts and sizes are indexed by EditorApp.Face: code, body, strong.
let private sizes = [| 15.0; 13.0; 14.0 |]
let private faceIndex face =
    match face with
    | EditorApp.Code -> 0
    | EditorApp.Body -> 1
    | EditorApp.Strong -> 2

type Shaped =
    { Font: int
      Source: string
      Runs: Text.GlyphRun list }

type Screen =
    { Raster: Backend
      Fonts: Text.FontData list[]
      Metrics: EditorApp.Metrics
      // The code face does not advance by whole cells on its own.
      Snap: bool
      Cache: Shaped option[]
      mutable Commands: Cmd list }

// Each entry lists a face and then its fallbacks: code, body, strong.
let create (fonts: Text.FontData list[]) : Screen =
    let size = sizes.[0]
    let width text = Text.measureWidthWithFallback fonts.[0] size text
    let digit = width "0"
    let cell = int (ceil (digit - 0.01))
    let fixedPitch = abs (width "i" - digit) < 0.01 && abs (width "W" - digit) < 0.01
    // Proportional glyphs are centred in the cell; leave the wide ones room.
    let cell = if fixedPitch then cell else cell + 2
    let struct (ascent, height) =
        match (List.head fonts.[0]).Face with
        | Text.ScalableFace face -> struct (face.Ascender size, face.LineHeight size)
        | _ -> struct (1.069 * size, 1.362 * size)
    let row = int (ceil height) + 1
    let measure face (text: string) =
        if text.Length = 0 then 0
        else
            match face with
            | EditorApp.Code -> text.Length * cell
            | _ ->
                let i = faceIndex face
                int (ceil (Text.measureWidthWithFallback fonts.[i] sizes.[i] text))
    let metrics: EditorApp.Metrics =
        { Cell = cell; Row = row; Measure = measure
          Baseline = int (round (ascent + (float row - height) / 2.0)) }
    { Raster = Raster.create (); Fonts = fonts; Metrics = metrics
      Snap = not fixedPitch || abs (float cell - digit) >= 0.01
      Cache = Array.create 1024 None; Commands = [] }

// Center each glyph in its cell, so that the ink agrees with the caret.
let private snap cell (run: Text.GlyphRun) =
    let glyphs = Array.zeroCreate<Text.PositionedGlyph> run.Glyphs.Length
    for i = 0 to glyphs.Length - 1 do
        let g = run.Glyphs.[i]
        glyphs.[i] <- { g with X = float (i * cell) + (float cell - g.XAdv) / 2.0 }
    { run with Glyphs = glyphs }

// Words and labels recur between frames. The table is direct mapped, and so
// bounded: a collision only shapes the run again.
let private shape (screen: Screen) face (text: string) =
    let font = faceIndex face
    let mutable hash = font
    for i = 0 to text.Length - 1 do hash <- (hash * 31 + int text.[i]) &&& 0xFFFFFF
    let slot = hash % screen.Cache.Length
    match screen.Cache.[slot] with
    | Some hit when hit.Font = font && hit.Source = text -> hit.Runs
    | _ ->
        let shaped = Text.layoutWithFallback screen.Fonts.[font] sizes.[font] text
        let runs =
            match shaped with
            | [ run ] when font = 0 && screen.Snap && run.Glyphs.Length = text.Length ->
                [ snap screen.Metrics.Cell run ]
            | _ -> shaped
        screen.Cache.[slot] <- Some { Font = font; Source = text; Runs = runs }
        runs

let private area x y w h = rect (float x) (float y) (float w) (float h)
let private rgb color =
    Color.rgb (byte ((color >>> 16) &&& 255)) (byte ((color >>> 8) &&& 255)) (byte (color &&& 255))

let resize (screen: Screen) (board: Workbench.Board) w h =
    screen.Raster.Init w h
    Workbench.resize board w h

/// Draw what is dirty over the previous frame. Returns the mask drawn, for
/// Workbench.band; screen.Raster.Finish () gives the whole frame.
let paint (screen: Screen) (board: Workbench.Board) =
    let mask = board.Dirty
    if mask <> 0 then
        let push command = screen.Commands <- command :: screen.Commands
        let painter: EditorApp.Painter =
            { W = board.Width
              H = board.Height
              Box = (fun x y w h color -> push (FillRect(area x y w h, rgb color)))
              Round = (fun x y w h radius color -> push (FillRoundedRect(area x y w h, float radius * 1.0<px>, rgb color)))
              Ink = (fun face x y color text ->
                push (DrawGlyphs(vec2 (float x) (float y), shape screen face text, Solid (rgb color)))) }
        Workbench.paint board painter mask
        screen.Raster.Submit (List.rev screen.Commands)
        screen.Commands <- []
        board.Dirty <- 0
    mask

/// Apply a RawSurface input scalar at the pointer position x, y, which on
/// motion is the new one. Returns the command to run (0 Save, 1 Build, 2 Run)
/// or -1. Closing, resizing and focus belong to the host.
let dispatch (board: Workbench.Board) scalar mods x y =
    let code = scalar &&& 0xFFFF
    match scalar with
    | s when s >>> 24 = 2 ->
        Workbench.motion board x y
        -1
    | 0x03010110 -> Workbench.press board x y
    | 0x03000110 | 0x05000000 ->
        Workbench.release board x y
        -1
    | s when s >>> 24 = 4 ->
        let delta = s &&& 4095
        Workbench.wheel board y (3 * (if delta >= 2048 then 4096 - delta else -delta))
        -1
    | s when s >>> 24 = 1 && (s >>> 16) &&& 3 <> 0 ->
        // Without an output pane, the page keys move through the document.
        if (code = 104 || code = 109) && Workbench.hasOutput board then
            Workbench.scrollOutput board (if code = 104 then -4 else 4)
            -1
        elif code = 63 || code = 64 || (code = 31 && mods &&& 0x11 <> 0) then
            let command = if code = 63 then 2 elif code = 64 then 1 else 0
            // Commands do not repeat while the key is held.
            if s >>> 16 = 0x0101 && command < board.Commands then command else -1
        else
            Workbench.key board code mods
            -1
    | _ -> -1

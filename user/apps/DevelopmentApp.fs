module DevelopmentApp

open Units
open Base
open Page
open Ipc
open Proc
open AppCanvas
open Rbt.Renderer
open Rbt.Renderer.Types

module Workbench = EditorApp.Workbench

let private example = "module Main\n\nlet square n = n * n\n\nlet main () =\n    square 6 + 6\n"

// The editor and output have one ASCII glyph per cell. Never treat arbitrary
// guest bytes as a string or interpolate them into a command line.
let private decode (data: byte[]) offset count =
    if count = 0 then Some ""
    else
        let pages = (count + 4095) / 4096
        let p = pageAllocContiguousK pages
        if kIsNull p then None
        else
            let mutable valid = true
            for i = 0 to count - 1 do
                let c = int data.[offset + i]
                if c <> 10 && c <> 13 && c <> 9 && (c < 32 || c > 126) then valid <- false
                kWr8 p (i * 1<bytes>) c
            let result = if valid then Some (strFromBytes p (count * 1<bytes>)) else None
            pageFreeContiguousK p (pages * 1<pages>)
            result

let private word (b: byte[]) i =
    int b.[i] ||| (int b.[i+1] <<< 8) ||| (int b.[i+2] <<< 16) ||| (int b.[i+3] <<< 24)

let private reply run (data: byte[]) =
    if data.Length < 16 || word data 0 <> 0x31434252 then Error "Not an RBC1 compiler response"
    else
        let status = word data 4
        let n = word data 8
        let size = word data 12
        if n < 0 || n > 16384 || size < 0 || size > 2 * 1024 * 1024 || data.Length <> 16 + n + size ||
           (status <> 0 && status <> 1) || ((run || status <> 0) && size <> 0) then Error "Invalid compiler response"
        else
            match decode data 16 n with
            | None -> Error "Invalid compiler diagnostics"
            | Some text when status <> 0 -> Error text
            | Some text when run -> Ok (text, None)
            | Some text ->
                let off = 16 + n
                if size < 8 || word data off <> 0x41544252 || word data (off + 4) <> 0x314D544F then Error "Missing RBTAOTM1 object"
                else
                    let obj = Array.zeroCreate<byte> size
                    Array.blit data off obj 0 size
                    Ok (text, Some obj)

// Build writes an untrusted object. Run always recompiles the current text
// with rbtc --run in a *fresh* user domain, never via ManagedLink or a kernel
// function pointer. No profile, desktop, block device or network is delegated.
let private invoke gate elf pkg run (source: byte[]) =
    match PalProbe.openPackagedVfsWorker gate elf (Some pkg) "build.req" "build.res" with
    | Error e -> Error e
    | Ok worker ->
        let req = Array.zeroCreate<byte> (source.Length + 1)
        req.[0] <- if run then 1uy else 0uy
        Array.blit source 0 req 1 source.Length
        let result = worker.Call req
        worker.Close ()
        match result with
        | Error e -> Error e
        | Ok bytes -> reply run bytes

let private load store file example =
    match ProfileServices.readProject store false with
    | Ok None -> struct (example, "New project. Save with Ctrl+S.", true)
    | Error e -> struct (example, e + ". Scratch only.", false)
    | Ok (Some bytes) ->
        match if bytes.Length <= documentBytes - stateHeaderBytes then decode bytes 0 bytes.Length else None with
        | Some source -> struct (source, "Opened " + file, true)
        | None -> struct ("", file + " is too large or not ASCII. Saving disabled.", false)

// Fonts and sizes are indexed by EditorApp.Face: code, body, strong.
let private sizes = [| 15.0; 13.0; 14.0 |]
let private faceIndex face =
    match face with
    | EditorApp.Code -> 0
    | EditorApp.Body -> 1
    | EditorApp.Strong -> 2

type private Shaped =
    { Font: int
      Source: string
      Runs: Text.GlyphRun list }

type private Screen =
    { Raster: Backend
      Fonts: Text.FontData list[]
      Metrics: EditorApp.Metrics
      // The code face does not advance by whole cells on its own.
      Snap: bool
      Cache: Shaped option[]
      Repairs: int[]
      mutable Commands: Cmd list
      mutable Pending: int
      mutable Input: RawSurface.RawInput }

let private noInput: RawSurface.RawInput = { RawSurface.Scalar = 0; RawSurface.Mods = 0 }

// Exact faces only: a near match would change the design without a trace.
// The compilers receive their own packages and never this one.
let private loadFonts (pack: FrozenBuf) =
    let regular = NotoSans.regular ()
    let strong = NotoSans.bold ()
    let builtin = [| [ regular ]; [ regular ]; [ strong ] |]
    if pack = noFrozenBuf || not (bufFrozenTake pack) then builtin
    else
        let fonts =
            match Fonts.openCatalog pack with
            | None -> builtin
            | Some catalog ->
                let view = Fonts.grant catalog (Fonts.filterByFamilies [ "JetBrains Mono"; "Inter" ])
                let registry = WebFont.create ()
                let load role family weight fallback =
                    let selected =
                        match Fonts.matchQuery view family weight false with
                        | Some info when info.Family = family && info.Weight = weight && not info.Italic -> Some info
                        | _ -> None
                    let face =
                        match selected with
                        | None -> None
                        | Some info ->
                            match Fonts.readFace view info.Handle with
                            | None -> None
                            | Some bytes ->
                                let handle = WebFont.register registry bytes
                                if handle >= 3 then WebFont.scalableFace registry handle else None
                    Fonts.logSelection role (if face.IsSome then selected else None) "Noto Sans"
                    match face with
                    | Some font -> [ font; fallback ]
                    | None -> [ fallback ]
                [| load "development code" "JetBrains Mono" 400 regular
                   load "development body" "Inter" 400 regular
                   load "development strong" "Inter" 600 strong |]
        bufFrozenRelease pack
        fonts

let private openScreen pack =
    let fonts = loadFonts pack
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
      Cache = Array.create 1024 None; Repairs = Array.create RawSurface.slotCount Workbench.all
      Commands = []; Pending = 0; Input = noInput }

// Center each glyph in its cell, so that the ink agrees with the caret.
let private snap cell (run: Text.GlyphRun) =
    let glyphs = Array.zeroCreate<Text.PositionedGlyph> run.Glyphs.Length
    for i = 0 to glyphs.Length - 1 do
        let g = run.Glyphs.[i]
        glyphs.[i] <- { g with X = float (i * cell) + (float cell - g.XAdv) / 2.0 }
    { run with Glyphs = glyphs }

// Words and labels recur between frames. The table is direct mapped, and so
// bounded: a collision only shapes the run again.
let private shape screen face (text: string) =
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

let private draw screen (board: Workbench.Board) mask =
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

// Pending damage is relative to the submitted frame. Each reusable buffer
// also needs what has changed since its own last use.
let private present screen surface (board: Workbench.Board) =
    let mask = board.Dirty
    if mask <> 0 then
        draw screen board mask
        board.Dirty <- 0
        screen.Pending <- screen.Pending ||| mask
        for i = 0 to screen.Repairs.Length - 1 do screen.Repairs.[i] <- screen.Repairs.[i] ||| mask
    let width = board.Width
    let struct (first, stop) = Workbench.band board screen.Pending
    let ok =
        RawSurface.presentDamageWith surface (struct (0, first, width, stop - first)) (fun i handle length ->
            let struct (first, stop) = Workbench.band board screen.Repairs.[i]
            let frame = screen.Raster.Finish ()
            let copied =
                length >= width * board.Height * 4 &&
                RawSurface.copyPixelRange handle frame.Px (first * width) ((stop - first) * width)
            if copied then screen.Repairs.[i] <- 0
            copied)
    if ok then screen.Pending <- 0
    ok

let private resize screen surface (board: Workbench.Board) =
    let struct (w, h) = RawSurface.size surface
    screen.Raster.Init w h
    screen.Pending <- 0
    Workbench.resize board w h

let private window gate surface screen store elf pkg isC =
    let file = if isC then "main.c" else "Main.fs"
    let sample = if isC then "int main(void) {\n    return 6 * 7;\n}\n" else example
    let struct (initial, message, writable) = load store file sample
    let struct (view, snapshot) = EditorApp.workspace screen.Metrics file initial
    let place =
        if not writable then "Scratch"
        elif Bdev.developmentJfs then "JFS"
        else "Temporary"
    let board = Workbench.create screen.Metrics place view
    resize screen surface board
    let report failed text = Workbench.report board failed text
    // Show progress before blocking on a compiler.
    let working text =
        Workbench.working board text
        present screen surface board |> ignore
    let action command =
        let bytes = snapshot ()
        let saved = writable && ProfileServices.writeProject store false bytes
        if command = 0 then report (not saved) (if saved then "Saved " + file else file + " not saved: check workspace grant or quota")
        elif isC && not saved then report true "Save failed. The previous version was not built."
        elif isC then
            working "Cross-compiling in System Linux with Podman..."
            match ProfileServices.buildProject store with
            | Error e -> report true e
            | Ok (succeeded, output) ->
                match decode output 0 output.Length with
                | None -> report true "Invalid build diagnostics"
                | Some text when not succeeded || command = 1 -> report (not succeeded) text
                | Some text ->
                    match ProfileServices.readProject store true with
                    | Ok (Some binary) ->
                        match PalProbe.runProject gate binary with
                        | Ok code -> report false (text + "\nExited with code " + string code)
                        | Error e -> report true e
                    | _ -> report true "Unable to read app.elf"
        else
            match elf, pkg with
            | Some host, Some package ->
                let run = command = 2
                working (if run then "Compiling and running in ring 3..." else "Building Main.rbo...")
                match invoke gate host package run bytes with
                | Error e -> report true ((if saved then "" else "Unsaved buffer. ") + e)
                | Ok (log, None) -> report false ((if saved then "" else "Unsaved buffer. ") + log)
                | Ok (log, Some obj) ->
                    let stored = saved && ProfileServices.writeProject store true obj
                    report (not stored) ((if stored then "Saved Main.rbo\n" else "Build succeeded, object not saved.\n") + log)
            | _ -> report true "Compiler unavailable: provision the CoreCLR host and rbtc RPK1 package."
    if not isC && (elf.IsNone || pkg.IsNone) then report true (message + "\nCompiler not installed: CoreCLR host and rbtc RPK1 required.")
    else report (not writable) message
    RawSurface.takeInitialFocus surface |> ignore
    // Only record input inside the event; an action waits on other events.
    let input = RawSurface.inputEvent surface (fun ev -> screen.Input <- ev; 1)
    let mutable running = true
    let mutable paintAfter = deadlineNever
    let mutable x = 0
    let mutable y = 0
    while running do
        let mutable events = input
        let mutable deadline = deadlineNever
        if board.Dirty <> 0 || screen.Pending <> 0 then
            if not (deadlineIsNever paintAfter) && not (deadlinePassed paintAfter) then deadline <- paintAfter
            else
                let buffers = bufGeneration ()
                let messages = msgGeneration ()
                if present screen surface board then paintAfter <- deadlineInMs 16L<ms>
                else events <- Choose(input, Choose(BuffersChanged buffers, MessagesChanged messages))
        screen.Input <- noInput
        syncUntil events deadline |> ignore
        let ev = screen.Input
        let code = ev.Scalar &&& 0xFFFF
        match ev.Scalar with
        | -1 | 0x06000000 -> running <- false
        | s when s >>> 24 = 7 -> resize screen surface board
        | s when s >>> 24 = 2 ->
            x <- s &&& 4095
            y <- (s >>> 12) &&& 4095
            Workbench.motion board x y
        | 0x03010110 ->
            let command = Workbench.press board x y
            if command >= 0 then action command
        | 0x03000110 | 0x05000000 -> Workbench.release board x y
        | s when s >>> 24 = 4 ->
            let delta = s &&& 4095
            Workbench.wheel board y (3 * (if delta >= 2048 then 4096 - delta else -delta))
        | s when s >>> 24 = 1 && (s >>> 16) &&& 3 <> 0 ->
            if code = 104 || code = 109 then Workbench.scrollOutput board (if code = 104 then -4 else 4)
            elif code = 63 || code = 64 || (code = 31 && ev.Mods &&& 0x11 <> 0) then
                if s >>> 16 = 0x0101 then action (if code = 63 then 2 elif code = 64 then 1 else 0)
            else Workbench.key board code ev.Mods
        | _ -> ()

let private take fb =
    if fb = noFrozenBuf || not (bufFrozenTake fb) then None
    else
        let data = CapRpc.frozenToBytes fb
        bufFrozenRelease fb
        data

let private run (gate, port, w, h, elf, pkg, store, isC, fontPack) =
    bufCapStrict ()
    let host = take elf
    let package = take pkg
    // Take the pack even if the window fails to open.
    let screen = openScreen fontPack
    match RawSurface.openResizableClient port w h with
    | None -> ()
    | Some surface ->
        window gate surface screen store host package isC
        RawSurface.retire surface
    ProfileServices.closeClient store

let start (gate: Ring3Gate) (port: GpuPort) w h elf pkg store isC (fontPack: FrozenBuf) =
    let abort child =
        endpointAbort child
        if elf <> noFrozenBuf then bufFrozenReclaim elf child
        if pkg <> noFrozenBuf then bufFrozenReclaim pkg child
        if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
    // Each size includes 96 MiB for the faces, glyphs and frame, as in Logs.
    let size = if isC then 234881024L<bytes> elif elf <> noFrozenBuf && pkg <> noFrozenBuf then 905969664L<bytes> else 117440512L<bytes>
    let id =
        spawnWithWiring "development" 0 (heapSize size) 524288L<bytes>
            (fun child ->
                let gpu = gpuMovePort port child
                if not (gpuPortAvailable gpu) then None
                elif fontPack <> noFrozenBuf && not (bufFrozenShare fontPack child) then None
                elif elf <> noFrozenBuf && pkg <> noFrozenBuf then
                    if bufFrozenShare elf child && bufFrozenShare pkg child then
                        Some (gate, gpu, w, h, elf, pkg, ProfileServices.moveClient store child, isC, fontPack)
                    else None
                else Some (gate, gpu, w, h, noFrozenBuf, noFrozenBuf, ProfileServices.moveClient store child, isC, fontPack))
            run abort
    if int64 id = 0L then
        gpuClosePort port
        ProfileServices.closeClient store
    id

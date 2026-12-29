module PkgNotesApp

// ============================================================================
// Standalone dynamically loaded graphical .rbo Package app ("Notes (.rbo)").
//
// NOT compiled into BOOTX64.EFI / os/files.txt!
// Compiled to an RBP1 bundle by user/apps/pkg_notes/build.sh, staged into
// Packages/1 with TrustedManagedRbo provenance, and loaded dynamically at
// launch time via ManagedLink + rtManagedOpenSized.
//
// Zero ambient authority: communicates strictly with its host's control page
// (Init / Paint / Click / StoreResult) and has no AppManager/1 authority.
// ============================================================================

open Managed.Api
open ShellWire
open Rbt.Renderer
open Rbt.Renderer.Types

[<Literal>]
let private opInit = 1
[<Literal>]
let private opPaint = 2
[<Literal>]
let private opClick = 3
[<Literal>]
let private opStoreResult = 4
[<Literal>]
let private opFace = 5 // ShellWire.Face's page and replies, before Init only

type private State =
    { Faces: GuestFaces.Receiver
      mutable W: int
      mutable H: int
      mutable Gen: int
      mutable Blocks: int
      mutable Scratch: KPtr
      mutable Pending: ManagedBlocks.Event<int> option
      mutable Counter: int
      mutable SaveFailed: bool
      mutable Digest: string
      mutable PackageVersion: string option
      mutable RegFonts: Text.FontData list
      mutable BoldFonts: Text.FontData list
      mutable Raster: Backend option
      mutable Ready: bool }

let private emitText fonts size x baselineY color (text: string) =
    if text.Length = 0 then []
    else
        let runs = Text.layoutWithFallback fonts size text
        [ DrawGlyphs(vec2 x baselineY, runs, Solid color) ]

let private textWidth (fonts: Text.FontData list) (size: float) (text: string) : int =
    if text.Length = 0 then 0
    else int (ceil (Text.measureWidthWithFallback fonts size text))

/// Shorten text to a pixel width by replacing its middle, so that both ends of a
/// digest or version stay readable.
let private fitMiddle (fonts: Text.FontData list) (size: float) (maxW: int) (text: string) : string =
    if textWidth fonts size text <= maxW then text
    else
        let shorten (keep: int) : string =
            let tail = keep / 2
            text.Substring(0, keep - tail) + "..." + text.Substring(text.Length - tail, tail)
        let mutable n = 0
        let mutable last = text.Length - 1
        while n < last do
            let mid = (n + last + 1) / 2
            if textWidth fonts size (shorten mid) <= maxW then n <- mid else last <- mid - 1
        if n <= 0 then "" else shorten n

/// A button label centred on whole pixels between x and x + w.
let private emitCentered (fonts: Text.FontData list) (size: float) (x: int) (w: int) (baselineY: float) color (text: string) =
    emitText fonts size (float (x + (w - textWidth fonts size text) / 2)) baselineY color text

let private roundedBox x y w h r fill border =
    [ FillRoundedRect(rect (float x) (float y) (float w) (float h), r * 1.0<px>, border)
      FillRoundedRect(rect (float (x + 1)) (float (y + 1)) (float (w - 2)) (float (h - 2)), max 1.0 (r - 1.0) * 1.0<px>, fill) ]

let private advance st ev success =
    match ManagedBlocks.advance ev success with
    | ManagedBlocks.Request word -> word
    | ManagedBlocks.Complete n ->
        st.Pending <- None
        st.Counter <- n
        st.Ready <- true
        st.SaveFailed <- false
        1L
    | ManagedBlocks.Failed ->
        st.Pending <- None
        st.SaveFailed <- true
        if st.Ready then 1L else 0L

let private beginEvent st op =
    let ev = ManagedBlocks.start st.Scratch st.Blocks (fun device -> ProfileDatabase.run device op)
    st.Pending <- Some ev
    advance st ev true

let private handleInit (st: State) (page: KPtr) : int64 =
    let w = kRd32 page 0<bytes>
    let h = kRd32 page 4<bytes>
    if w <= 0 || h <= 0 || w > 1280 || h > 960 then 0L
    else
        st.W <- w
        st.H <- h
        st.Gen <- kRd32 page 8<bytes>
        st.Blocks <- kRd32 page 12<bytes>
        st.Scratch <- kRdPtr page 88<bytes>
        let digestLen = kRd32 page 20<bytes>
        st.Digest <-
            if digestLen > 0 && digestLen <= 64 then
                strFromBytes (kAdd page 24<bytes>) (digestLen * 1<bytes>)
            else "unknown"
        // +16 ASCII length, +96 text; older hosts write length 0.
        let versionLen = kRd32 page 16<bytes>
        st.PackageVersion <-
            if versionLen >= 1 && versionLen <= 32 then
                Some (strFromBytes (kAdd page 96<bytes>) (versionLen * 1<bytes>))
            else None
        // Once per heap: a retried Init keeps the faces that were adopted.
        if st.Raster.IsNone then
            let reg, bold =
                match GuestFaces.take st.Faces with
                | Some faces -> faces
                | None -> NotoSans.regular (), NotoSans.bold ()
            st.RegFonts <- [ reg; bold ]
            st.BoldFonts <- [ bold; reg ]
            st.Raster <- Some (Raster.create ())
        // A repeated Init binds a new store; the previous value is no longer valid.
        st.Ready <- false
        if st.Scratch = kptrOf 0L then 0L else beginEvent st ProfileDatabase.Load

let private handlePaint (st: State) (page: KPtr) : int64 =
    let target = kRd64 page 0<bytes>
    let stride = kRd32 page 8<bytes>
    let w = kRd32 page 12<bytes>
    let h = kRd32 page 16<bytes>
    if not st.Ready || target = 0L || w <= 0 || h <= 0 || stride < w * 4 then 0L
    else
        match st.Raster with
        | None -> 0L
        | Some raster ->
            let bg = Color.rgb 15uy 23uy 42uy
            let cardBg = Color.rgb 24uy 35uy 58uy
            let cardBorder = Color.rgb 56uy 80uy 118uy
            let white = Color.rgb 244uy 247uy 255uy
            let muted = Color.rgb 158uy 176uy 208uy
            let emerald = Color.rgb 52uy 211uy 153uy
            let emeraldBg = Color.rgba 16uy 185uy 129uy 42uy
            let accent = Color.rgb 5uy 150uy 105uy
            let accentBorder = Color.rgb 52uy 211uy 153uy
            let slateBtn = Color.rgb 51uy 65uy 85uy
            let slateBorder = Color.rgb 100uy 116uy 139uy
            let fw = float w
            let title =
                match st.PackageVersion with
                | Some version -> "Notes · " + version
                | None -> "Notes · Dynamic .rbo Package"
            // Card text runs from x = 36 to the same inset on the right.
            let textW = max 0 (w - 72)
            let origin = fitMiddle st.BoldFonts 13.0 (max 0 (textW - 22)) "Packages/1 · TrustedManagedRbo"
            let originW = textWidth st.BoldFonts 13.0 origin + 22

            let mutCmds =
                [ Clear bg
                  // Subtle top accent bar
                  FillRect(rect 0.0 0.0 fw 4.0, emerald) ]
                // Header card
                @ roundedBox 20 18 (w - 40) 76 12.0 cardBg cardBorder
                @ emitText st.BoldFonts 16.0 36.0 39.0 white (fitMiddle st.BoldFonts 16.0 textW title)
                @ [ FillRoundedRect(rect 36.0 47.0 (float originW) 20.0, 10.0<px>, emeraldBg) ]
                @ emitText st.BoldFonts 13.0 47.0 62.0 emerald origin
                @ emitText st.RegFonts 13.0 36.0 85.0 muted (fitMiddle st.RegFonts 13.0 textW ("sha256: " + st.Digest))
                // Virtualized OS Services card
                @ roundedBox 20 108 (w - 40) 64 12.0 cardBg cardBorder
                @ emitText st.BoldFonts 13.0 36.0 132.0 emerald
                    (fitMiddle st.BoldFonts 13.0 textW "Virtualized OS services (profile-scoped)")
                @ emitText st.RegFonts 13.0 36.0 155.0 white
                    (fitMiddle st.RegFonts 13.0 textW
                        ("Block/1: " + string st.Blocks + " x 4 KiB · Embedded database · gen=" + string st.Gen))
                // Persisted counter display card
                @ roundedBox 20 186 (w - 40) 88 12.0 (Color.rgb 19uy 29uy 49uy) cardBorder
                @ emitText st.RegFonts 13.0 36.0 214.0 muted
                    (fitMiddle st.RegFonts 13.0 textW
                        (if st.SaveFailed then "Save failed - showing last confirmed value" else "Profile database"))
                @ emitText st.BoldFonts 16.0 36.0 246.0 white ("Persisted Counter: " + string st.Counter)
                // Primary button: [+1 Save to Blocks] at (28, 290, 220, 44)
                @ roundedBox 28 290 220 44 10.0 accent accentBorder
                @ emitCentered st.BoldFonts 14.0 28 220 317.0 white "+1 Save to Blocks"
                // Secondary button: [Reset to 0] at (268, 290, 140, 44)
                @ roundedBox 268 290 140 44 10.0 slateBtn slateBorder
                @ emitCentered st.BoldFonts 14.0 268 140 317.0 white "Reset to 0"
                // Footer note
                @ emitText st.RegFonts 13.0 28.0 358.0 muted
                    (fitMiddle st.RegFonts 13.0 (max 0 (w - 56)) "Outside BOOTX64.EFI via ManagedLink · zero AppManager/1 authority")

            raster.Init w h
            raster.Submit mutCmds
            let fb = raster.Finish ()
            let dstBase = kptrOf target
            let src = fb.Px
            let srcW = fb.W
            let srcH = fb.H
            let copyW = min w srcW
            let copyH = min h srcH
            for y = 0 to copyH - 1 do
                let rowPtr = kAdd dstBase (y * stride * 1<bytes>)
                let rowOff = y * srcW
                kCopyPixels rowPtr src rowOff copyW
            1L

let private handleClick (st: State) (p: int64) : int64 =
    let x = int (p &&& 0xFFFFL)
    let y = int ((p >>> 16) &&& 0xFFFFL)
    if x >= 28 && x < 248 && y >= 290 && y < 334 then
        beginEvent st ProfileDatabase.Increment
    elif x >= 268 && x < 408 && y >= 290 && y < 334 then
        beginEvent st (ProfileDatabase.Set 0)
    else
        0L

let main (slot: int64) =
    let st =
        { Faces = GuestFaces.create ()
          W = 0
          H = 0
          Gen = 0
          Blocks = 0
          Scratch = kptrOf 0L
          Pending = None
          Counter = 0
          SaveFailed = false
          Digest = ""
          PackageVersion = None
          RegFonts = []
          BoldFonts = []
          Raster = None
          Ready = false }
    let run (word: int64) =
        let op = int (uint64 word >>> 56)
        if word = CompositWire.request CompositWire.Collect 0 0 then collect ()
        elif op = opFace && st.Raster.IsNone then int64 (GuestFaces.receive st.Faces (kptrOf (payload word)))
        elif op = opInit then handleInit st (kptrOf (payload word))
        elif op = opPaint then handlePaint st (kptrOf (payload word))
        elif op = opClick then handleClick st (payload word)
        elif op = opStoreResult then
            match st.Pending with
            | Some ev -> advance st ev (payload word = 1L)
            | None -> 0L
        else 0L
    publish slot run
    collect ()

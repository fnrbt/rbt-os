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
// (Init / Paint / Click) and knows nothing about AppManager/1 or profiles.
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

type private State =
    { mutable W: int
      mutable H: int
      mutable Gen: int
      mutable Blocks: int
      mutable Counter: int
      mutable Digest: string
      mutable RegFonts: Text.FontData list
      mutable BoldFonts: Text.FontData list
      mutable Raster: Backend option
      mutable Ready: bool }

let private emitText fonts size x baselineY color (text: string) =
    if text.Length = 0 then []
    else
        let runs = Text.layoutWithFallback fonts size text
        [ DrawGlyphs(vec2 x baselineY, runs, Solid color) ]

let private roundedBox x y w h r fill border =
    [ FillRoundedRect(rect (float x) (float y) (float w) (float h), r * 1.0<px>, border)
      FillRoundedRect(rect (float (x + 1)) (float (y + 1)) (float (w - 2)) (float (h - 2)), max 1.0 (r - 1.0) * 1.0<px>, fill) ]

let private handleInit (st: State) (page: KPtr) : int64 =
    let w = kRd32 page 0<bytes>
    let h = kRd32 page 4<bytes>
    if w <= 0 || h <= 0 || w > 1280 || h > 960 then 0L
    else
        st.W <- w
        st.H <- h
        st.Gen <- kRd32 page 8<bytes>
        st.Blocks <- kRd32 page 12<bytes>
        st.Counter <- kRd32 page 16<bytes>
        let digestLen = kRd32 page 20<bytes>
        st.Digest <-
            if digestLen > 0 && digestLen <= 64 then
                strFromBytes (kAdd page 24<bytes>) (digestLen * 1<bytes>)
            else "unknown"
        if not st.Ready then
            let reg = NotoSans.regular ()
            let bold = NotoSans.bold ()
            st.RegFonts <- [ reg; bold ]
            st.BoldFonts <- [ bold; reg ]
            st.Raster <- Some (Raster.create ())
            st.Ready <- true
        1L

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

            let mutCmds =
                [ Clear bg
                  // Subtle top accent bar
                  FillRect(rect 0.0 0.0 fw 4.0, emerald) ]
                // Header card
                @ roundedBox 20 18 (w - 40) 76 12.0 cardBg cardBorder
                @ emitText st.BoldFonts 19.0 36.0 49.0 white "Notes · Dynamic .rbo Package"
                @ [ FillRoundedRect(rect 36.0 60.0 218.0 20.0, 10.0<px>, emeraldBg) ]
                @ emitText st.BoldFonts 10.5 47.0 73.5 emerald "Packages/1 · TrustedManagedRbo"
                @ emitText st.RegFonts 11.0 266.0 74.0 muted ("sha256: " + st.Digest)
                // Virtualized OS Services card
                @ roundedBox 20 108 (w - 40) 64 12.0 cardBg cardBorder
                @ emitText st.BoldFonts 11.5 36.0 130.0 emerald "VIRTUALIZED OS SERVICES (PROFILE-SCOPED)"
                @ emitText st.RegFonts 12.0 36.0 154.0 white
                    ("BlockLease: " + string st.Blocks + " x 4 KiB · VfsScope: private dir · Config: config.kv · gen=" + string st.Gen)
                // Persisted counter display card
                @ roundedBox 20 186 (w - 40) 88 12.0 (Color.rgb 19uy 29uy 49uy) cardBorder
                @ emitText st.RegFonts 12.0 36.0 214.0 muted "PERSISTED STATE (BLOCK 0 + CONFIG.KV)"
                @ emitText st.BoldFonts 30.0 36.0 254.0 white ("Persisted Counter: " + string st.Counter)
                // Primary button: [+1 Save to Blocks] at (28, 290, 220, 44)
                @ roundedBox 28 290 220 44 10.0 accent accentBorder
                @ emitText st.BoldFonts 14.0 66.0 317.0 white "+1 Save to Blocks"
                // Secondary button: [Reset to 0] at (268, 290, 140, 44)
                @ roundedBox 268 290 140 44 10.0 slateBtn slateBorder
                @ emitText st.BoldFonts 14.0 299.0 317.0 white "Reset to 0"
                // Footer note
                @ emitText st.RegFonts 10.5 28.0 358.0 muted "Loaded outside BOOTX64.EFI via ManagedLink · zero AppManager/1 authority"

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
                for x = 0 to copyW - 1 do
                    kWr32 rowPtr (x * 4<bytes>) (int src.[rowOff + x])
            1L

let private handleClick (st: State) (p: int64) : int64 =
    let x = int (p &&& 0xFFFFL)
    let y = int ((p >>> 16) &&& 0xFFFFL)
    if x >= 28 && x < 248 && y >= 290 && y < 334 then
        st.Counter <- st.Counter + 1
        (1L <<< 32) ||| (int64 st.Counter &&& 0xFFFFFFFFL)
    elif x >= 268 && x < 408 && y >= 290 && y < 334 then
        st.Counter <- 0
        (1L <<< 32)
    else
        0L

let main (slot: int64) =
    let st =
        { W = 0
          H = 0
          Gen = 0
          Blocks = 0
          Counter = 0
          Digest = ""
          RegFonts = []
          BoldFonts = []
          Raster = None
          Ready = false }
    let run (word: int64) =
        let op = int (uint64 word >>> 56)
        if word = CompositWire.request CompositWire.Collect 0 0 then collect ()
        elif op = opInit then handleInit st (kptrOf (payload word))
        elif op = opPaint then handlePaint st (kptrOf (payload word))
        elif op = opClick then handleClick st (payload word)
        else 0L
    publish slot run
    collect ()

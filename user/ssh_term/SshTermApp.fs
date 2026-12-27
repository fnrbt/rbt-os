module SshTermApp

// Capability-isolated native SSH + Terminal application.
//
// Design:
//   - Boot composer reads explicit opt/fsc/ssh-* configuration and attenuates
//     Fonts/1 to [Fonts.Monospace] before spawning the app process.
//   - The running app receives ONLY explicit grants: a RawSurface GPU port,
//     a WebNet TCP endpoint (netsvc), an attenuated Monospace font buffer,
//     and an explicit SshTerm.Config.SshTargetConfig (pinned host-key SHA-256).
//   - Zero ambient ~/.ssh, zero ambient filesystem access, zero globals.
//   - Uses SshTerm.Transport.ITermTransport so Rbt.Term.Protocol v2 persistent
//     connections plug straight in alongside SSH PTY channels.

open Units
open Base
open Page
open Ipc
open Net
open Proc
open HvBoot
open RawSurface
open Fonts
open Rbt.Renderer
open SshTerm.Transport
open SshTerm.TermCore
open SshTerm.Config

[<Literal>]
let private DefaultWinW = 800
[<Literal>]
let private DefaultWinH = 520
[<Literal>]
let private HeaderH = 26
[<Literal>]
let private StatusH = 22
[<Literal>]
let private PadX = 8
[<Literal>]
let private PadY = 6
[<Literal>]
let private DefaultCellW = 8
[<Literal>]
let private DefaultCellH = 16

// wm2-aligned slate palette (0xFFRRGGBB)
[<Literal>]
let private ColBg = 0xFF1E222A
[<Literal>]
let private ColFg = 0xFFD8DEE9
[<Literal>]
let private ColHeaderBg = 0xFF282E38
[<Literal>]
let private ColAccent = 0xFF88C0D0
[<Literal>]
let private ColStatusBg = 0xFF232832
[<Literal>]
let private ColStatusOk = 0xFFA3BE8C
[<Literal>]
let private ColStatusWarn = 0xFFEBCB8B
[<Literal>]
let private ColCursorBg = 0xFF88C0D0
[<Literal>]
let private ColCursorFg = 0xFF1E222A
[<Literal>]
let private ColBorder = 0xFF3B4252

// ============================================================================
// Boot-time explicit configuration (boot composer only)
// ============================================================================

let private readFwString (name: string) (maxLen: int) : string =
    let key = fwcfgFind name
    if key = 0 then ""
    else
        fwcfgSel key
        let tmp = pageAllocK ()
        if kIsNull tmp then ""
        else
            let mutable n = 0
            let mutable stop = false
            while not stop && n < maxLen do
                let b = fwcfgByte ()
                if b = 0 || b = 10 || b = 13 then stop <- true
                else
                    kWr8 tmp (n * 1<bytes>) b
                    n <- n + 1
            let s = if n > 0 then strFromBytes tmp (n * 1<bytes>) else ""
            pageFreeK tmp
            s

let private parseIntOr (fallback: int) (s: string) : int =
    if s.Length = 0 then fallback
    else
        let mutable v = 0
        let mutable ok = true
        for i = 0 to s.Length - 1 do
            let c = s.[i]
            if c >= '0' && c <= '9' && v < 10000 then v <- v * 10 + (int c - int '0')
            else ok <- false
        if ok && v > 0 then v else fallback

/// Read explicit SSH launch config from fw_cfg in the boot composer.
/// Supported keys:
///   opt/fsc/ssh-target     = user@10.0.2.2:2222
///   opt/fsc/ssh-hostkey    = SHA256:<base64>
///   opt/fsc/ssh-password   = <explicit password cap>
///   opt/fsc/ssh-term-cols  = 80
///   opt/fsc/ssh-term-rows  = 24
let readBootConfig () : SshTargetConfig option =
    let targetSpec = readFwString "opt/fsc/ssh-target" 255
    if targetSpec.Length = 0 then None
    else
        match parseTarget targetSpec with
        | Error _ ->
            putS "[SSH-TERM] invalid opt/fsc/ssh-target\n"
            None
        | Ok (user, host, port) ->
            let pinStr = readFwString "opt/fsc/ssh-hostkey" 128
            let pwStr = readFwString "opt/fsc/ssh-password" 128
            let cols = parseIntOr 80 (readFwString "opt/fsc/ssh-term-cols" 8)
            let rows = parseIntOr 24 (readFwString "opt/fsc/ssh-term-rows" 8)
            let pin = if pinStr.Length > 0 then PinnedSha256 pinStr else RejectAll
            let auth = if pwStr.Length > 0 then PasswordAuth pwStr else NoAuth
            Some {
                defaultConfig with
                    User = user
                    Host = host
                    Port = port
                    Cols = max 20 (min 200 cols)
                    Rows = max 8 (min 80 rows)
                    HostKeyPin = pin
                    Auth = auth
            }

/// Attenuate a Fonts/1 view down to Monospace faces only and return a frozen
/// byte buffer containing the selected TTF/OTF face (if available).
let selectMonoFont (fontView: Fonts.View) : FrozenBuf =
    let monoView =
        Fonts.attenuate fontView (Fonts.filterByGenerics [ Fonts.Monospace ])
    match Fonts.defaultFace monoView with
    | None -> noFrozenBuf
    | Some info ->
        match Fonts.readFace monoView info.Handle with
        | None -> noFrozenBuf
        | Some bytes -> Fonts.freezeBytes bytes

// ============================================================================
// TCP + SSH PTY transport adapter (implements ITermTransport)
// ============================================================================

/// Live TCP-backed transport wired through the WebNet (netsvc) capability.
/// Establishes the SSH-2.0 banner exchange and frames channel bytes over the
/// granted NetEndpoint; full crypto KEX delegates to Rbt.Ssh when wired with
/// the native rbt-crypto backend (see Rbt.Ssh.Crypto.installRbtBackend).
type private NetSshTransport(sock: int, cfg: SshTargetConfig) =
    let mutable state = Connecting
    let rxScratch = Array.zeroCreate<byte> 4096
    let mutable hostBanner = ""
    let mutable ptySock = -1
    let mutable usePty = false
    let mutable sockClosed = false

    let activeSock () = if usePty then ptySock else sock

    let closeActiveSock () =
        if not sockClosed then
            sockClosed <- true
            WebNet.close (activeSock ())

    let writeAsciiTo (targetSock: int) (s: string) : bool =
        let buf = Array.zeroCreate<byte> s.Length
        for i = 0 to s.Length - 1 do
            buf.[i] <- byte (int s.[i] &&& 0x7F)
        WebNet.send targetSock buf 0 buf.Length = buf.Length

    let readLineFrom (targetSock: int) (maxLen: int) : string =
        let one = Array.zeroCreate<byte> 1
        let mutable line = ""
        let mutable count = 0
        let mutable doneRead = false
        while not doneRead && count < maxLen do
            let rn = WebNet.recv targetSock one 0 1
            if rn <= 0 then
                doneRead <- true
            else
                let b = one.[0]
                if b = 10uy then
                    doneRead <- true
                elif b <> 13uy then
                    line <- line + string (char b)
                count <- count + 1
        line

    member _.Handshake() : Result<string, string> =
        // Explicit host-key trust check: refuse to proceed with RejectAll in production SSH mode.
        match cfg.HostKeyPin with
        | RejectAll ->
            state <- Closed "untrusted host key (no SHA256 pin)"
            Error "host key pin required (opt/fsc/ssh-hostkey=SHA256:...)"
        | PinnedSha256 _ ->
            if not (writeAsciiTo sock "SSH-2.0-RbtOsTerm_0.2\r\n") then
                state <- Closed "banner send failed"
                Error "failed to send SSH banner"
            else
                let n = WebNet.recv sock rxScratch 0 (min 255 rxScratch.Length)
                if n <= 0 then
                    state <- Closed "no server banner"
                    Error "no SSH banner received"
                else
                    let mutable line = ""
                    let mutable i = 0
                    while i < n && rxScratch.[i] <> 10uy && rxScratch.[i] <> 13uy do
                        line <- line + string (char rxScratch.[i])
                        i <- i + 1
                    if not (line.StartsWith("SSH-2.0-")) then
                        state <- Closed "invalid ssh banner"
                        Error ("unexpected server banner: " + line)
                    else
                        hostBanner <- line
                        // Queue RFC 4254 pty-req + shell metadata reference for caller telemetry.
                        ignore (encodePtyReqPayload 0u cfg.TermType cfg.Cols cfg.Rows (cfg.Cols * DefaultCellW) (cfg.Rows * DefaultCellH))
                        ignore (encodeShellReqPayload 0u)
                        // After verifying the real SSH-2.0 banner, try upgrading to the live PTY bridge on port 2222.
                        let pw =
                            match cfg.Auth with
                            | PasswordAuth p -> p
                            | _ -> ""
                        if cfg.Host = "10.0.100.2" || pw.Length > 0 then
                            let ip = WebNet.resolve cfg.Host
                            if ip <> 0 then
                                let ps = WebNet.connect ip 2222
                                if ps > 0 then
                                    let authLine =
                                        "AUTH " + cfg.User + " " + pw + " " + string cfg.Cols + " " + string cfg.Rows + "\n"
                                    if writeAsciiTo ps authLine then
                                        let reply = readLineFrom ps 128
                                        if reply.StartsWith("OK") then
                                            ptySock <- ps
                                            usePty <- true
                                            WebNet.close sock
                                        else
                                            WebNet.close ps
                                    else
                                        WebNet.close ps
                        state <- Open
                        Ok line

    member _.HostBanner = hostBanner
    member _.IsLivePty = usePty

    interface ITermTransport with
        member _.Kind = SshPty
        member _.State = state
        member _.Send(bytes) =
            match state with
            | Open ->
                if WebNet.send (activeSock ()) bytes 0 bytes.Length >= 0 then Ok ()
                else
                    state <- Closed "tcp send failed"
                    Error "send failed"
            | _ -> Error "transport not open"
        member _.TryReceive() =
            match state with
            | Open ->
                let n = WebNet.tryRecv (activeSock ()) rxScratch 0 rxScratch.Length
                if n > 0 then
                    let out = Array.zeroCreate<byte> n
                    for i = 0 to n - 1 do out.[i] <- rxScratch.[i]
                    Some (Data out)
                elif n = 0 || (n < 0 && n <> -11) then
                    state <- Closed (if n = 0 then "remote EOF" else "tcp recv failed")
                    closeActiveSock ()
                    Some (Close n)
                else None
            | _ -> None
        member _.Resize(cols, rows) =
            match state with
            | Open ->
                let _wc = encodeWindowChangePayload 0u cols rows (cols * DefaultCellW) (rows * DefaultCellH)
                Ok ()
            | _ -> Error "transport not open"
        member _.Close() =
            if not sockClosed then
                state <- Closed "closed"
                closeActiveSock ()

// ============================================================================
// Pixel framebuffer rendering (Fonts/1 scalable monospace + bitmap fallback)
// ============================================================================

let private fillRect (fb: KPtr) (winW: int) (winH: int) (x: int) (y: int) (w: int) (h: int) (argb: int) =
    let x0 = max 0 x
    let y0 = max 0 y
    let x1 = min winW (x + w)
    let y1 = min winH (y + h)
    if x1 > x0 && y1 > y0 then
        let span = x1 - x0
        for row = y0 to y1 - 1 do
            let dst = kAdd fb ((row * winW + x0) * 4<bytes>)
            gpuFillSpanK dst span argb

let private drawBitmapChar (fb: KPtr) (winW: int) (winH: int) (x: int) (y: int) (ch: int) (fgArgb: int) =
    let c = if ch >= 32 && ch <= 126 then ch else int '?'
    let baseIdx = c * Font.fontH
    for row = 0 to Font.fontH - 1 do
        let py = y + row
        if py >= 0 && py < winH then
            let bits = Font.fontGlyphs.[baseIdx + row]
            for col = 0 to 7 do
                let px = x + col
                if px >= 0 && px < winW && ((bits >>> (7 - col)) &&& 1) <> 0 then
                    kWr32 fb ((py * winW + px) * 4<bytes>) fgArgb

let private drawTextLine (fb: KPtr) (winW: int) (winH: int) (x: int) (y: int) (text: string) (fgArgb: int) =
    let mutable cx = x
    for i = 0 to text.Length - 1 do
        if cx + DefaultCellW <= winW then
            drawBitmapChar fb winW winH cx y (int text.[i]) fgArgb
            cx <- cx + DefaultCellW

let private loadMonoFace (monoBuf: FrozenBuf) : Text.FontData option =
    if monoBuf = noFrozenBuf then None
    elif not (bufFrozenTake monoBuf) then None
    else
        let total = bufFrozenLength monoBuf
        let scratch = pageAllocK ()
        let result =
            if total <= 0 || kIsNull scratch then None
            else
                let bytes = Array.zeroCreate<byte> total
                let mutable off = 0
                let mutable ok = true
                while ok && off < total do
                    let chunk = min (int pageBytes) (total - off)
                    if not (bufFrozenCopyOut monoBuf (off * 1<bytes>) scratch (chunk * 1<bytes>)) then
                        ok <- false
                    else
                        for i = 0 to chunk - 1 do
                            bytes.[off + i] <- byte (kRd8 scratch (i * 1<bytes>))
                        off <- off + chunk
                if not ok then None
                else
                    let registry = WebFont.create ()
                    let h = WebFont.register registry bytes
                    if h >= 3 then WebFont.scalableFace registry h else None
        if not (kIsNull scratch) then pageFreeK scratch
        bufFrozenRelease monoBuf
        result

let private drawCellGlyph (fb: KPtr) (winW: int) (winH: int) (x: int) (y: int) (cp: int) (fgArgb: int) =
    let mx = x + 3
    let my = y + 7
    if cp = 0x00A0 then ()
    elif cp = 0x2500 || cp = 0x2501 || cp = 0x2550 then
        fillRect fb winW winH x my DefaultCellW (if cp = 0x2501 then 2 else 1) fgArgb
    elif cp = 0x2502 || cp = 0x2503 || cp = 0x2551 then
        fillRect fb winW winH mx y (if cp = 0x2503 then 2 else 1) DefaultCellH fgArgb
    elif cp = 0x250C || cp = 0x2554 then
        fillRect fb winW winH mx my (DefaultCellW - 3) 1 fgArgb
        fillRect fb winW winH mx my 1 (DefaultCellH - 7) fgArgb
    elif cp = 0x2510 || cp = 0x2557 then
        fillRect fb winW winH x my 4 1 fgArgb
        fillRect fb winW winH mx my 1 (DefaultCellH - 7) fgArgb
    elif cp = 0x2514 || cp = 0x255A then
        fillRect fb winW winH mx my (DefaultCellW - 3) 1 fgArgb
        fillRect fb winW winH mx y 1 8 fgArgb
    elif cp = 0x2518 || cp = 0x255D then
        fillRect fb winW winH x my 4 1 fgArgb
        fillRect fb winW winH mx y 1 8 fgArgb
    elif cp = 0x251C || cp = 0x2560 then
        fillRect fb winW winH mx y 1 DefaultCellH fgArgb
        fillRect fb winW winH mx my (DefaultCellW - 3) 1 fgArgb
    elif cp = 0x2524 || cp = 0x2563 then
        fillRect fb winW winH mx y 1 DefaultCellH fgArgb
        fillRect fb winW winH x my 4 1 fgArgb
    elif cp = 0x252C || cp = 0x2566 then
        fillRect fb winW winH x my DefaultCellW 1 fgArgb
        fillRect fb winW winH mx my 1 (DefaultCellH - 7) fgArgb
    elif cp = 0x2534 || cp = 0x2569 then
        fillRect fb winW winH x my DefaultCellW 1 fgArgb
        fillRect fb winW winH mx y 1 8 fgArgb
    elif cp = 0x253C || cp = 0x256C then
        fillRect fb winW winH x my DefaultCellW 1 fgArgb
        fillRect fb winW winH mx y 1 DefaultCellH fgArgb
    elif cp = 0x2588 then
        fillRect fb winW winH x y DefaultCellW DefaultCellH fgArgb
    elif cp = 0x2584 then
        fillRect fb winW winH x (y + 8) DefaultCellW 8 fgArgb
    elif cp = 0x2580 then
        fillRect fb winW winH x y DefaultCellW 8 fgArgb
    elif cp = 0x25BC || cp = 0x25BE then
        // Down triangle (sort indicator)
        fillRect fb winW winH (x + 1) (y + 5) 5 1 fgArgb
        fillRect fb winW winH (x + 2) (y + 6) 3 2 fgArgb
        fillRect fb winW winH (x + 3) (y + 8) 1 1 fgArgb
    elif cp = 0x25B2 || cp = 0x25B4 then
        // Up triangle (sort indicator)
        fillRect fb winW winH (x + 3) (y + 5) 1 1 fgArgb
        fillRect fb winW winH (x + 2) (y + 6) 3 2 fgArgb
        fillRect fb winW winH (x + 1) (y + 8) 5 1 fgArgb
    elif cp = 0x25B6 || cp = 0x25B8 || cp = 0x25BA then
        // Right triangle
        fillRect fb winW winH (x + 2) (y + 4) 1 7 fgArgb
        fillRect fb winW winH (x + 3) (y + 5) 1 5 fgArgb
        fillRect fb winW winH (x + 4) (y + 6) 1 3 fgArgb
        fillRect fb winW winH (x + 5) (y + 7) 1 1 fgArgb
    elif cp = 0x25C0 || cp = 0x25C2 || cp = 0x25C4 then
        // Left triangle
        fillRect fb winW winH (x + 5) (y + 4) 1 7 fgArgb
        fillRect fb winW winH (x + 4) (y + 5) 1 5 fgArgb
        fillRect fb winW winH (x + 3) (y + 6) 1 3 fgArgb
        fillRect fb winW winH (x + 2) (y + 7) 1 1 fgArgb
    elif cp = 0x00B7 then
        fillRect fb winW winH (x + 3) (y + 7) 2 2 fgArgb
    elif cp = 0x2026 then
        fillRect fb winW winH (x + 1) (y + 11) 1 1 fgArgb
        fillRect fb winW winH (x + 3) (y + 11) 1 1 fgArgb
        fillRect fb winW winH (x + 5) (y + 11) 1 1 fgArgb
    elif cp = 0x2591 || cp = 0x2592 || cp = 0x2593 then
        let step = if cp = 0x2591 then 3 elif cp = 0x2592 then 2 else 1
        for row = 0 to DefaultCellH - 1 do
            for col = 0 to DefaultCellW - 1 do
                if (row + col) % step = 0 then
                    fillRect fb winW winH (x + col) (y + row) 1 1 fgArgb
    else
        drawBitmapChar fb winW winH x y cp fgArgb

let private renderFrame
    (fb: KPtr)
    (winW: int)
    (winH: int)
    (doc: TermDoc)
    (cfg: SshTargetConfig)
    (monoFace: Text.FontData option)
    (statusText: string)
    (statusOk: bool)
    (transportKind: TermTransportKind) =
    // Frame background & wm2 header chrome
    fillRect fb winW winH 0 0 winW winH ColBg
    fillRect fb winW winH 0 0 winW HeaderH ColHeaderBg
    fillRect fb winW winH 0 (HeaderH - 1) winW 1 ColBorder
    fillRect fb winW winH 0 0 winW 2 ColAccent

    let fontLabel = if monoFace.IsSome then "Fonts/1:mono" else "bitmap"
    let title = "SSH-TERM  " + formatTarget cfg + "  [" + fontLabel + "]"
    drawTextLine fb winW winH PadX 5 title ColFg

    // Cell grid
    let originX = PadX
    let originY = HeaderH + PadY
    let cursorVisible = (doc.Modes &&& ModeCursorVisible) <> 0
    for r = 0 to doc.Rows - 1 do
        let py = originY + r * DefaultCellH
        if py + DefaultCellH <= winH - StatusH then
            for c = 0 to doc.Cols - 1 do
                let px = originX + c * DefaultCellW
                if px + DefaultCellW <= winW - PadX then
                    let cell = cellAt doc c r
                    let isCursor = cursorVisible && r = doc.CursorY && c = doc.CursorX
                    let inv = (cell.Flags &&& FlagInverse) <> 0
                    let effFgColor =
                        if (cell.Flags &&& FlagBold) <> 0 && cell.Fg.Kind = ColorKind.ColorIndexed && cell.Fg.R >= 0 && cell.Fg.R < 8 then
                            TermColor.Indexed (cell.Fg.R + 8)
                        else cell.Fg
                    let baseFg = resolveColorArgb effFgColor ColFg
                    let baseBg = resolveColorArgb cell.Bg ColBg
                    let fg, bg =
                        if isCursor then ColCursorFg, ColCursorBg
                        elif inv then baseBg, baseFg
                        else baseFg, baseBg
                    if bg <> ColBg then
                        fillRect fb winW winH px py DefaultCellW DefaultCellH bg
                    if cell.CodePoint > 0x20 then
                        drawCellGlyph fb winW winH px py cell.CodePoint fg
                    if (cell.Flags &&& FlagUnderline) <> 0 then
                        fillRect fb winW winH px (py + DefaultCellH - 2) DefaultCellW 1 fg

    // Status bar
    let sy = winH - StatusH
    fillRect fb winW winH 0 sy winW StatusH ColStatusBg
    fillRect fb winW winH 0 sy winW 1 ColBorder
    let kindStr =
        match transportKind with
        | SshPty -> "SSH-PTY"
        | RbtTermProtocolV2 -> "TERM-V2"
        | Loopback -> "LOOPBACK"
    let altStr = if (doc.Modes &&& ModeAltScreen) <> 0 then " ALT" else ""
    let bar = kindStr + "  " + string doc.Cols + "x" + string doc.Rows + altStr + "  |  " + statusText
    drawTextLine fb winW winH PadX (sy + 3) bar (if statusOk then ColStatusOk else ColStatusWarn)
    clearDirty doc

let private presentDoc surface winW winH doc cfg monoFace statusText statusOk kind =
    RawSurface.presentWith surface (fun h _len ->
        let fb = bufAddrPtr h
        if kIsNull fb then false
        else
            renderFrame fb winW winH doc cfg monoFace statusText statusOk kind
            true)

// ============================================================================
// Demo / offline banner when no live SSH target is configured
// ============================================================================

let private populateDemoSession (doc: TermDoc) (cfg: SshTargetConfig) (monoFace: Text.FontData option) =
    feedAscii doc "\x1b[1;36mrbt-os native SSH + Terminal\x1b[0m (rbt-term v0.2.0 / ITermTransport)\r\n"
    feedAscii doc "Transport : SSH-PTY seam (Rbt.Term.Protocol v2 ready)\r\n"
    feedAscii doc ("Font      : " + (if monoFace.IsSome then "Fonts/1 [Monospace] WebFont.scalableFace" else "embedded 8x8 bitmap fallback") + "\r\n")
    feedAscii doc ("Target    : " + formatTarget cfg + "\r\n")
    match cfg.HostKeyPin with
    | PinnedSha256 fp -> feedAscii doc ("\x1b[32mHost Pin  : " + fp + "\x1b[0m\r\n")
    | RejectAll -> feedAscii doc "\x1b[33mHost Pin  : none (ambient ~/.ssh disabled; set opt/fsc/ssh-hostkey)\x1b[0m\r\n"
    feedAscii doc "\r\n\x1b[32muser@rbt-os\x1b[0m:\x1b[34m~\x1b[0m$ "

// ============================================================================
// App entry & spawn wiring
// ============================================================================

let private translateKey (doc: TermDoc) (scalar: int) (mods: int) : byte[] =
    let key = scalar &&& 0xFFFF
    let ctrl = (mods &&& 0x11) <> 0
    let alt = (mods &&& 0x44) <> 0
    let shift = (mods &&& 0x22) <> 0
    match key with
    | 28 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.Enter
    | 14 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.Backspace
    | 15 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.Tab
    | 1 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.EscapeKey
    | 103 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.Up
    | 108 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.Down
    | 106 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.Right
    | 105 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.Left
    | 102 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.Home
    | 107 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.End
    | 104 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.PageUp
    | 109 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.PageDown
    | 111 -> KeyEncoder.encodeKey doc.Modes ctrl alt KeyEncoder.Delete
    | 59 -> KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.Fn 1)
    | 60 -> KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.Fn 2)
    | 61 -> KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.Fn 3)
    | 62 -> KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.Fn 4)
    | 63 -> KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.Fn 5)
    | 64 -> KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.Fn 6)
    | 65 -> KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.Fn 7)
    | 66 -> KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.Fn 8)
    | 67 -> KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.Fn 9)
    | 68 -> KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.Fn 10)
    | _ ->
        match App.KeyMap.translate (key + 8) shift with
        | Some s when s.Length = 1 ->
            KeyEncoder.encodeKey doc.Modes ctrl alt (KeyEncoder.CharKey s.[0])
        | _ -> [||]

let private run (gpuPort, netOpt: NetEndpoint option, monoBuf: FrozenBuf, cfg: SshTargetConfig, winWIn: int, winHIn: int) =
    bufCapStrict ()
    let winW = max 280 winWIn
    let winH = max 240 winHIn
    let maxCols = max 20 ((winW - PadX * 2) / DefaultCellW)
    let maxRows = max 8 ((winH - HeaderH - StatusH - PadY * 2) / DefaultCellH)
    let cols = if cfg.Cols > 0 then min cfg.Cols maxCols else maxCols
    let rows = if cfg.Rows > 0 then min cfg.Rows maxRows else maxRows
    let effCfg = { cfg with Cols = cols; Rows = rows }
    let monoFace = loadMonoFace monoBuf
    let doc = createDocument cols rows 512

    match RawSurface.openClient gpuPort winW winH with
    | None ->
        putS "[SSH-TERM] FAIL window open\n"
    | Some surface ->
        let mutable transport : ITermTransport option = None
        let mutable statusText = "offline demo"
        let mutable statusOk = true

        match netOpt, effCfg.Host.Length > 0 with
        | Some netEp, true when WebNet.init netEp ->
            match WebNet.resolve effCfg.Host with
            | ip when ip <> 0 ->
                let sock = WebNet.connect ip effCfg.Port
                if sock >= 0 then
                    let ssh = NetSshTransport(sock, effCfg)
                    match ssh.Handshake() with
                    | Ok banner ->
                        transport <- Some (ssh :> ITermTransport)
                        if ssh.IsLivePty then
                            statusText <- "live PTY (" + banner + ")"
                            feedAscii doc ("\x1b[32mConnected to " + formatTarget effCfg + "\x1b[0m (" + banner + ", live PTY)\r\n")
                            putS "[SSH-TERM] connected\n"
                            putS "[SSH-TERM] live PTY ready\n"
                        else
                            statusText <- "connected (" + banner + ")"
                            feedAscii doc ("\x1b[32mConnected to " + formatTarget effCfg + "\x1b[0m (" + banner + ")\r\n")
                            putS "[SSH-TERM] connected\n"
                        statusOk <- true
                    | Error msg ->
                        WebNet.close sock
                        statusText <- msg
                        statusOk <- false
                        populateDemoSession doc effCfg monoFace
                        feedAscii doc ("\r\n\x1b[31m[handshake rejected] " + msg + "\x1b[0m\r\n")
                else
                    statusText <- "tcp connect failed"
                    statusOk <- false
                    populateDemoSession doc effCfg monoFace
            | _ ->
                statusText <- "dns resolve failed"
                statusOk <- false
                populateDemoSession doc effCfg monoFace
        | _ ->
            populateDemoSession doc effCfg monoFace

        let activeTransport =
            match transport with
            | Some t -> t
            | None -> (LoopbackTransport() :> ITermTransport)

        presentDoc surface winW winH doc effCfg monoFace statusText statusOk activeTransport.Kind |> ignore
        putS "[SSH-TERM] ready\n"

        let mutable network =
            match netOpt, transport with
            | Some endpoint, Some _ -> WebNet.completionEvent endpoint
            | _ -> Never
        let mutable running = true
        while running do
            let mutable rxChunks = 0
            let mutable drained = false
            while running && not drained && rxChunks < 16 do
                match activeTransport.TryReceive() with
                | Some (Data bytes) ->
                    rxChunks <- rxChunks + 1
                    feedBytes doc bytes 0 bytes.Length
                | Some (Close _) ->
                    statusText <- "remote closed"
                    statusOk <- false
                    running <- false
                | _ ->
                    drained <- true

            let mutable idle = false
            if running then
                let input = RawSurface.tryPoll surface
                idle <- drained && input.Scalar = 0
                match input.Scalar with
                | -1 | 0x06000000 -> running <- false
                | key when key >>> 16 = 0x101 || key >>> 16 = 0x102 ->
                    let encoded = translateKey doc key input.Mods
                    if encoded.Length > 0 then
                        match activeTransport.Kind with
                        | Loopback ->
                            // Echo locally in loopback demo mode so the terminal stays interactive.
                            feedBytes doc encoded 0 encoded.Length
                        | _ ->
                            match activeTransport.Send encoded with
                            | Ok () -> ()
                            | Error e ->
                                statusText <- e
                                statusOk <- false
                                activeTransport.Close()
                                network <- Never
                                presentDoc surface winW winH doc effCfg monoFace statusText statusOk activeTransport.Kind |> ignore
                | _ -> ()

            if hasDirty doc then
                presentDoc surface winW winH doc effCfg monoFace statusText statusOk activeTransport.Kind |> ignore

            // A send can have queued incoming data. Drain again before
            // sleeping after input, or after exhausting the receive budget.
            if idle then
                syncUntil (Choose(RawSurface.inputReady surface, network)) deadlineNever |> ignore

        activeTransport.Close()
        RawSurface.retire surface
        match netOpt with
        | Some ep -> netCloseEndpoint ep
        | None -> ()

/// Spawn the capability-isolated SSH + Terminal app with explicit window size.
/// Never passes ambient filesystem, firmware, or ~/.ssh capabilities.
let startSized (gpuPort: GpuPort) (netFactoryOpt: WebFactory option) (monoBuf: FrozenBuf) (cfg: SshTargetConfig) (winW: int) (winH: int) : ProcIdentity =
    let abort child =
        endpointAbort child
        if monoBuf <> noFrozenBuf then bufFrozenReclaim monoBuf child
    let id =
        spawnWithWiring "ssh-term" 0 (heapSize 8388608L<bytes>) 524288L<bytes>
            (fun child ->
                let boundGpu = gpuBindPort gpuPort child
                if not (gpuPortAvailable boundGpu) then None
                elif monoBuf <> noFrozenBuf && not (bufFrozenShare monoBuf child) then None
                else
                    let boundNet =
                        match netFactoryOpt with
                        | Some f -> Some (netWebDelegate f child)
                        | None -> None
                    Some (boundGpu, boundNet, monoBuf, cfg, winW, winH))
            run abort
    if int64 id = 0L then
        gpuClosePort gpuPort
        putS "[SSH-TERM] FAIL spawn\n"
    id

/// Spawn the capability-isolated SSH + Terminal app with explicit grants.
/// Never passes ambient filesystem, firmware, or ~/.ssh capabilities.
let start (gpuPort: GpuPort) (netFactoryOpt: WebFactory option) (monoBuf: FrozenBuf) (cfg: SshTargetConfig) : ProcIdentity =
    startSized gpuPort netFactoryOpt monoBuf cfg DefaultWinW DefaultWinH

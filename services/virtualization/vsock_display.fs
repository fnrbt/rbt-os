module VsockDisplay

// ============================================================================
// Whole-desktop RDS1-over-virtio-vsock bridge (rbt-os KVM guest side).
//
// Wire protocol (little-endian, single stream guest_cid -> CID 2, default port 7000):
//   16-byte header:
//     0..3:   uint32 LE magic = 0x31534452u ("RDS1")
//     4..5:   uint16 LE msgType
//     6..7:   uint16 LE flags = 0
//     8..11:  uint32 LE payloadLen (fail-closed if > 33_554_432u)
//     12..15: uint32 LE seq
//   Guest -> Host:
//     1  (RDS_HELLO, 16B): width: u32, height: u32, format: u32 (1=BGRA8888), fps: u32
//     2  (RDS_FRAME, 28B + pixels): x: u32, y: u32, w: u32, h: u32, stride: u32, ptsUs: u64 + h*stride BGRA bytes
//     3  (RDS_PING, 8B): ptsUs: u64
//   Host -> Guest:
//     10 (RDS_INPUT_ABS, 8B): x: u32 (0..32767), y: u32 (0..32767)
//     11 (RDS_INPUT_BTN, 8B): button: u32 (0x110 left, 0x111 right, 0x112 middle), pressed: u32 (0|1)
//     12 (RDS_INPUT_KEY, 8B): hidUsage: u32 (USB HID keyboard usage page 0x07), pressed: u32 (0|1)
//     13 (RDS_INPUT_SCROLL, 8B): dx: i32, dy: i32
//     14 (RDS_REQUEST_KEYFRAME, 0B)
//
// Heap rule: zero module-level mutables.
// ============================================================================

let RDS_MAGIC = 0x31534452u // "RDS1" LE
let RDS_HDR_SIZE = 16
let RDS_MAX_PAYLOAD_LEN = 33554432u // 32 MiB fail-closed limit
let RDS_FRAME_HDR_SIZE = 28
let RDS_HELLO_SIZE = 16
let RDS_PING_SIZE = 8
let RDS_INPUT_SIZE = 8

let RDS_FMT_BGRA8888 = 1u

let RDS_HELLO = 1us
let RDS_FRAME = 2us
let RDS_PING = 3us

let RDS_INPUT_ABS = 10us
let RDS_INPUT_BTN = 11us
let RDS_INPUT_KEY = 12us
let RDS_INPUT_SCROLL = 13us
let RDS_REQUEST_KEYFRAME = 14us

let RDS_BTN_LEFT = 0x110u
let RDS_BTN_RIGHT = 0x111u
let RDS_BTN_MIDDLE = 0x112u

let RDS_DEFAULT_PORT = 7000u
let RDS_DEFAULT_FPS = 30
let RDS_ABS_MAX = 32767u

let RDS_MAX_HOST_PAYLOAD = 64u // fail-closed bound for host->guest stream reader

// ============================================================================
// Pure LE codecs
// ============================================================================

let private rdU16Le (buf: byte[]) (off: int) : uint16 =
    let b0 = uint16 (int buf.[off] &&& 0xFF)
    let b1 = uint16 (int buf.[off + 1] &&& 0xFF)
    b0 ||| (b1 <<< 8)

let private rdU32Le (buf: byte[]) (off: int) : uint32 =
    let b0 = uint32 (int buf.[off] &&& 0xFF)
    let b1 = uint32 (int buf.[off + 1] &&& 0xFF)
    let b2 = uint32 (int buf.[off + 2] &&& 0xFF)
    let b3 = uint32 (int buf.[off + 3] &&& 0xFF)
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let private rdI32Le (buf: byte[]) (off: int) : int =
    int (rdU32Le buf off)

let private rdU64Le (buf: byte[]) (off: int) : uint64 =
    let lo = uint64 (rdU32Le buf off)
    let hi = uint64 (rdU32Le buf (off + 4))
    lo ||| (hi <<< 32)

let private wrU16Le (dst: byte[]) (off: int) (v: uint16) : unit =
    dst.[off] <- byte (v &&& 0xFFus)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFFus)

let private wrU32Le (dst: byte[]) (off: int) (v: uint32) : unit =
    dst.[off] <- byte (v &&& 0xFFu)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private wrI32Le (dst: byte[]) (off: int) (v: int) : unit =
    wrU32Le dst off (uint32 v)

let private wrU64Le (dst: byte[]) (off: int) (v: uint64) : unit =
    wrU32Le dst off (uint32 (v &&& 0xFFFFFFFFUL))
    wrU32Le dst (off + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFUL))

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private isValidSlice (buf: byte[]) (off: int) (len: int) : bool =
    off >= 0 && len >= 0 && off <= buf.Length && len <= buf.Length - off

// ============================================================================
// Pure RDS1 header & message types
// ============================================================================

[<Struct>]
type RdsHeader =
    { Magic: uint32
      MsgType: uint16
      Flags: uint16
      PayloadLen: uint32
      Seq: uint32 }

type GuestMsg =
    | RdsHello of width: uint32 * height: uint32 * format: uint32 * fps: uint32
    | RdsFrame of x: uint32 * y: uint32 * w: uint32 * h: uint32 * stride: uint32 * ptsUs: uint64 * pixels: byte[]
    | RdsPing of ptsUs: uint64

type HostMsg =
    | RdsInputAbs of x: uint32 * y: uint32
    | RdsInputBtn of button: uint32 * pressed: uint32
    | RdsInputKey of hidUsage: uint32 * pressed: uint32
    | RdsInputScroll of dx: int * dy: int
    | RdsRequestKeyframe

let encodeHeader (msgType: uint16) (payloadLen: uint32) (seq: uint32) (dst: byte[]) (off: int) : bool =
    if payloadLen > RDS_MAX_PAYLOAD_LEN || not (isValidSlice dst off RDS_HDR_SIZE) then
        false
    else
        wrU32Le dst off RDS_MAGIC
        wrU16Le dst (off + 4) msgType
        wrU16Le dst (off + 6) 0us
        wrU32Le dst (off + 8) payloadLen
        wrU32Le dst (off + 12) seq
        true

let decodeHeader (buf: byte[]) (off: int) : RdsHeader option =
    if not (isValidSlice buf off RDS_HDR_SIZE) then
        None
    else
        let magic = rdU32Le buf off
        let msgType = rdU16Le buf (off + 4)
        let flags = rdU16Le buf (off + 6)
        let payloadLen = rdU32Le buf (off + 8)
        let seq = rdU32Le buf (off + 12)
        if magic <> RDS_MAGIC || flags <> 0us || payloadLen > RDS_MAX_PAYLOAD_LEN then
            None
        else
            Some { Magic = magic; MsgType = msgType; Flags = flags; PayloadLen = payloadLen; Seq = seq }

// Guest -> Host encoders

let encodeHello (seq: uint32) (width: uint32) (height: uint32) (format: uint32) (fps: uint32) : byte[] option =
    if width = 0u || height = 0u || format <> RDS_FMT_BGRA8888 || fps = 0u then
        None
    else
        let buf = Array.zeroCreate<byte> (RDS_HDR_SIZE + RDS_HELLO_SIZE)
        if not (encodeHeader RDS_HELLO (uint32 RDS_HELLO_SIZE) seq buf 0) then
            None
        else
            wrU32Le buf 16 width
            wrU32Le buf 20 height
            wrU32Le buf 24 format
            wrU32Le buf 28 fps
            Some buf

let encodePing (seq: uint32) (ptsUs: uint64) : byte[] =
    let buf = Array.zeroCreate<byte> (RDS_HDR_SIZE + RDS_PING_SIZE)
    encodeHeader RDS_PING (uint32 RDS_PING_SIZE) seq buf 0 |> ignore
    wrU64Le buf 16 ptsUs
    buf

// Encodes the 44-byte RDS1 header + RDS_FRAME metadata header into `dst`.
let encodeFramePrefix
    (seq: uint32)
    (x: uint32)
    (y: uint32)
    (w: uint32)
    (h: uint32)
    (stride: uint32)
    (ptsUs: uint64)
    (dst: byte[])
    (off: int)
    : bool =
    let totalHdr = RDS_HDR_SIZE + RDS_FRAME_HDR_SIZE
    if w = 0u || h = 0u || not (isValidSlice dst off totalHdr) then
        false
    else
        let minStride = uint64 w * 4UL
        let pixBytes = uint64 h * uint64 stride
        if uint64 stride < minStride || pixBytes > uint64 (RDS_MAX_PAYLOAD_LEN - uint32 RDS_FRAME_HDR_SIZE) then
            false
        else
            let payloadLen = uint32 RDS_FRAME_HDR_SIZE + uint32 pixBytes
            if not (encodeHeader RDS_FRAME payloadLen seq dst off) then
                false
            else
                let p = off + RDS_HDR_SIZE
                wrU32Le dst p x
                wrU32Le dst (p + 4) y
                wrU32Le dst (p + 8) w
                wrU32Le dst (p + 12) h
                wrU32Le dst (p + 16) stride
                wrU64Le dst (p + 20) ptsUs
                true

let encodeFrame
    (seq: uint32)
    (x: uint32)
    (y: uint32)
    (w: uint32)
    (h: uint32)
    (stride: uint32)
    (ptsUs: uint64)
    (pixels: byte[])
    : byte[] option =
    let pixBytesU = uint64 h * uint64 stride
    if uint64 pixels.Length <> pixBytesU || pixBytesU > uint64 (RDS_MAX_PAYLOAD_LEN - uint32 RDS_FRAME_HDR_SIZE) then
        None
    else
        let total = RDS_HDR_SIZE + RDS_FRAME_HDR_SIZE + pixels.Length
        let buf = Array.zeroCreate<byte> total
        if not (encodeFramePrefix seq x y w h stride ptsUs buf 0) then
            None
        else
            if pixels.Length > 0 then
                copyBytes pixels 0 buf (RDS_HDR_SIZE + RDS_FRAME_HDR_SIZE) pixels.Length
            Some buf

let decodeGuestMsg (hdr: RdsHeader) (payload: byte[]) (off: int) : (uint32 * GuestMsg) option =
    if hdr.Magic <> RDS_MAGIC || hdr.Flags <> 0us || hdr.PayloadLen > RDS_MAX_PAYLOAD_LEN ||
       not (isValidSlice payload off (int hdr.PayloadLen)) then
        None
    elif hdr.MsgType = RDS_HELLO then
        if hdr.PayloadLen <> uint32 RDS_HELLO_SIZE then None
        else
            let w = rdU32Le payload off
            let h = rdU32Le payload (off + 4)
            let fmt = rdU32Le payload (off + 8)
            let fps = rdU32Le payload (off + 12)
            if w = 0u || h = 0u || fmt <> RDS_FMT_BGRA8888 || fps = 0u then None
            else Some (hdr.Seq, RdsHello (w, h, fmt, fps))
    elif hdr.MsgType = RDS_FRAME then
        if hdr.PayloadLen < uint32 RDS_FRAME_HDR_SIZE then None
        else
            let x = rdU32Le payload off
            let y = rdU32Le payload (off + 4)
            let w = rdU32Le payload (off + 8)
            let h = rdU32Le payload (off + 12)
            let stride = rdU32Le payload (off + 16)
            let ptsUs = rdU64Le payload (off + 20)
            let expectedPix = uint64 h * uint64 stride
            let actualPix = uint64 (hdr.PayloadLen - uint32 RDS_FRAME_HDR_SIZE)
            if w = 0u || h = 0u || uint64 stride < uint64 w * 4UL || expectedPix <> actualPix then
                None
            else
                let pixLen = int actualPix
                let pixels = Array.zeroCreate<byte> pixLen
                if pixLen > 0 then
                    copyBytes payload (off + RDS_FRAME_HDR_SIZE) pixels 0 pixLen
                Some (hdr.Seq, RdsFrame (x, y, w, h, stride, ptsUs, pixels))
    elif hdr.MsgType = RDS_PING then
        if hdr.PayloadLen <> uint32 RDS_PING_SIZE then None
        else Some (hdr.Seq, RdsPing (rdU64Le payload off))
    else
        None

// Host -> Guest encoders (for protocol round-trip tests and tooling)

let encodeInputAbs (seq: uint32) (x: uint32) (y: uint32) : byte[] option =
    if x > RDS_ABS_MAX || y > RDS_ABS_MAX then None
    else
        let buf = Array.zeroCreate<byte> (RDS_HDR_SIZE + RDS_INPUT_SIZE)
        encodeHeader RDS_INPUT_ABS (uint32 RDS_INPUT_SIZE) seq buf 0 |> ignore
        wrU32Le buf 16 x
        wrU32Le buf 20 y
        Some buf

let encodeInputBtn (seq: uint32) (button: uint32) (pressed: uint32) : byte[] option =
    if (button <> RDS_BTN_LEFT && button <> RDS_BTN_RIGHT && button <> RDS_BTN_MIDDLE) || pressed > 1u then
        None
    else
        let buf = Array.zeroCreate<byte> (RDS_HDR_SIZE + RDS_INPUT_SIZE)
        encodeHeader RDS_INPUT_BTN (uint32 RDS_INPUT_SIZE) seq buf 0 |> ignore
        wrU32Le buf 16 button
        wrU32Le buf 20 pressed
        Some buf

let encodeInputKey (seq: uint32) (hidUsage: uint32) (pressed: uint32) : byte[] option =
    if hidUsage > 0xFFu || pressed > 1u then None
    else
        let buf = Array.zeroCreate<byte> (RDS_HDR_SIZE + RDS_INPUT_SIZE)
        encodeHeader RDS_INPUT_KEY (uint32 RDS_INPUT_SIZE) seq buf 0 |> ignore
        wrU32Le buf 16 hidUsage
        wrU32Le buf 20 pressed
        Some buf

let encodeInputScroll (seq: uint32) (dx: int) (dy: int) : byte[] =
    let buf = Array.zeroCreate<byte> (RDS_HDR_SIZE + RDS_INPUT_SIZE)
    encodeHeader RDS_INPUT_SCROLL (uint32 RDS_INPUT_SIZE) seq buf 0 |> ignore
    wrI32Le buf 16 dx
    wrI32Le buf 20 dy
    buf

let encodeRequestKeyframe (seq: uint32) : byte[] =
    let buf = Array.zeroCreate<byte> RDS_HDR_SIZE
    encodeHeader RDS_REQUEST_KEYFRAME 0u seq buf 0 |> ignore
    buf

// Host -> Guest decoder (fail-closed)

let decodeHostMsg (hdr: RdsHeader) (payload: byte[]) (off: int) : HostMsg option =
    if hdr.Magic <> RDS_MAGIC || hdr.Flags <> 0us || hdr.PayloadLen > RDS_MAX_PAYLOAD_LEN ||
       not (isValidSlice payload off (int hdr.PayloadLen)) then
        None
    elif hdr.MsgType = RDS_INPUT_ABS then
        if hdr.PayloadLen <> uint32 RDS_INPUT_SIZE then None
        else
            let x = rdU32Le payload off
            let y = rdU32Le payload (off + 4)
            if x > RDS_ABS_MAX || y > RDS_ABS_MAX then None
            else Some (RdsInputAbs (x, y))
    elif hdr.MsgType = RDS_INPUT_BTN then
        if hdr.PayloadLen <> uint32 RDS_INPUT_SIZE then None
        else
            let btn = rdU32Le payload off
            let pressed = rdU32Le payload (off + 4)
            if (btn <> RDS_BTN_LEFT && btn <> RDS_BTN_RIGHT && btn <> RDS_BTN_MIDDLE) || pressed > 1u then
                None
            else Some (RdsInputBtn (btn, pressed))
    elif hdr.MsgType = RDS_INPUT_KEY then
        if hdr.PayloadLen <> uint32 RDS_INPUT_SIZE then None
        else
            let usage = rdU32Le payload off
            let pressed = rdU32Le payload (off + 4)
            if usage > 0xFFu || pressed > 1u then None
            else Some (RdsInputKey (usage, pressed))
    elif hdr.MsgType = RDS_INPUT_SCROLL then
        if hdr.PayloadLen <> uint32 RDS_INPUT_SIZE then None
        else
            let dx = rdI32Le payload off
            let dy = rdI32Le payload (off + 4)
            Some (RdsInputScroll (dx, dy))
    elif hdr.MsgType = RDS_REQUEST_KEYFRAME then
        if hdr.PayloadLen <> 0u then None
        else Some RdsRequestKeyframe
    else
        None

let decodeHostPacket (buf: byte[]) (off: int) (len: int) : (uint32 * HostMsg) option =
    if not (isValidSlice buf off len) || len < RDS_HDR_SIZE then
        None
    else
        match decodeHeader buf off with
        | None -> None
        | Some hdr ->
            if uint64 (len - RDS_HDR_SIZE) <> uint64 hdr.PayloadLen then
                None
            else
                match decodeHostMsg hdr buf (off + RDS_HDR_SIZE) with
                | Some msg -> Some (hdr.Seq, msg)
                | None -> None

// ============================================================================
// Pure input-event translation matching services/input/input.fs and services/graphics/gpu_comp.fs
// ============================================================================

#if HOST_TEST
let private evInputKey = 1
let private evInputRel = 2
let private evInputBtn = 3
let private evInputAbs = 4
let private evInputSyn = 5
let private evAbsX = 0
let private evAbsY = 1
#else
let private evInputKey = Input.INPUT_KEY
let private evInputRel = Input.INPUT_REL
let private evInputBtn = Input.INPUT_BTN
let private evInputAbs = Input.INPUT_ABS
let private evInputSyn = Input.INPUT_SYN
let private evAbsX = Input.ABS_X
let private evAbsY = Input.ABS_Y
#endif

let private evRelHwheel = 6
let private evRelWheel = 8

[<Struct>]
type TranslatedInput =
    { Kind: int
      Code: int
      Value: int }

let translateButtonCode (button: uint32) : int =
    if button = RDS_BTN_LEFT then 0
    elif button = RDS_BTN_RIGHT then 1
    elif button = RDS_BTN_MIDDLE then 2
    else -1

// Translates a validated HostMsg into desktop input events (at most 3 events).
let translateHostInput (msg: HostMsg) : TranslatedInput[] =
    match msg with
    | RdsInputAbs (x, y) ->
        if x > RDS_ABS_MAX || y > RDS_ABS_MAX then [||]
        else
            [| { Kind = evInputAbs; Code = evAbsX; Value = int x }
               { Kind = evInputAbs; Code = evAbsY; Value = int y }
               { Kind = evInputSyn; Code = 0; Value = 0 } |]
    | RdsInputBtn (button, pressed) ->
        let code = translateButtonCode button
        if code < 0 || pressed > 1u then [||]
        else
            [| { Kind = evInputBtn; Code = code; Value = int pressed }
               { Kind = evInputSyn; Code = 0; Value = 0 } |]
    | RdsInputKey (hidUsage, pressed) ->
        if hidUsage > 0xFFu || pressed > 1u then [||]
        else
            [| { Kind = evInputKey; Code = int hidUsage; Value = int pressed }
               { Kind = evInputSyn; Code = 0; Value = 0 } |]
    | RdsInputScroll (dx, dy) ->
        if dx <> 0 && dy <> 0 then
            [| { Kind = evInputRel; Code = evRelHwheel; Value = dx }
               { Kind = evInputRel; Code = evRelWheel; Value = dy }
               { Kind = evInputSyn; Code = 0; Value = 0 } |]
        elif dx <> 0 then
            [| { Kind = evInputRel; Code = evRelHwheel; Value = dx }
               { Kind = evInputSyn; Code = 0; Value = 0 } |]
        elif dy <> 0 then
            [| { Kind = evInputRel; Code = evRelWheel; Value = dy }
               { Kind = evInputSyn; Code = 0; Value = 0 } |]
        else
            [||]
    | RdsRequestKeyframe -> [||]

// ============================================================================
// Pure fw_cfg opt/fsc/vsock-display parser: [port[:fps]] (defaults 7000:30)
// ============================================================================

let parseConfig (raw: byte[]) (rawLen: int) : (uint32 * int) option =
    if rawLen < 0 || rawLen > raw.Length then
        None
    else
        // Trim trailing NUL / CR / LF / spaces.
        let mutable n = rawLen
        let mutable trimming = true
        while n > 0 && trimming do
            let b = int raw.[n - 1] &&& 0xFF
            if b = 0 || b = 10 || b = 13 || b = 32 then n <- n - 1
            else trimming <- false
        if n = 0 then
            Some (RDS_DEFAULT_PORT, RDS_DEFAULT_FPS)
        else
            let mutable i = 0
            let mutable port = 0u
            let mutable hasPort = false
            let mutable bad = false
            while i < n && not bad && (int raw.[i] &&& 0xFF) <> 58 do
                let b = int raw.[i] &&& 0xFF
                if b < 48 || b > 57 then
                    bad <- true
                else
                    let d = uint32 (b - 48)
                    if port > 6553u || (port = 6553u && d > 5u) then
                        bad <- true
                    else
                        port <- port * 10u + d
                        hasPort <- true
                i <- i + 1
            if bad then None
            else
                let finalPort = if hasPort then port else RDS_DEFAULT_PORT
                if finalPort = 0u || finalPort > 65535u then None
                elif i = n then
                    Some (finalPort, RDS_DEFAULT_FPS)
                else
                    // Consume ':'
                    i <- i + 1
                    let mutable fps = 0
                    let mutable hasFps = false
                    while i < n && not bad do
                        let b = int raw.[i] &&& 0xFF
                        if b < 48 || b > 57 then
                            bad <- true
                        else
                            if fps > 100 then bad <- true
                            else
                                fps <- fps * 10 + (b - 48)
                                hasFps <- true
                        i <- i + 1
                    if bad then None
                    else
                        let finalFps = if hasFps then fps else RDS_DEFAULT_FPS
                        if finalFps < 1 || finalFps > 60 then None
                        else Some (finalPort, finalFps)

// ============================================================================
// Pure incremental Host->Guest RDS1 stream decoder (arbitrary chunk splits)
// ============================================================================

type HostStreamDecoder =
    { HdrBuf: byte[]
      mutable HdrLen: int
      mutable CurHdr: RdsHeader option
      PayloadBuf: byte[]
      mutable PayloadLen: int }

let createHostStreamDecoder () : HostStreamDecoder =
    { HdrBuf = Array.zeroCreate<byte> RDS_HDR_SIZE
      HdrLen = 0
      CurHdr = None
      PayloadBuf = Array.zeroCreate<byte> (int RDS_MAX_HOST_PAYLOAD)
      PayloadLen = 0 }

let resetHostStreamDecoder (d: HostStreamDecoder) : unit =
    d.HdrLen <- 0
    d.CurHdr <- None
    d.PayloadLen <- 0

// Feed bytes from `src.[off..off+len-1]` into decoder.
// Returns:
//   `Some (consumed, Some (seq, msg))` when a complete valid HostMsg was parsed
//   `Some (consumed, None)` when more bytes are needed
//   `None` on fatal framing/overflow/validation error (fail closed)
let feedHostStream (d: HostStreamDecoder) (src: byte[]) (off: int) (len: int) : (int * (uint32 * HostMsg) option) option =
    if not (isValidSlice src off len) then
        None
    else
        let mutable pos = off
        let endPos = off + len
        let mutable failed = false
        let mutable result : (uint32 * HostMsg) option = None
        while pos < endPos && not failed && result.IsNone do
            match d.CurHdr with
            | None ->
                let need = RDS_HDR_SIZE - d.HdrLen
                let avail = endPos - pos
                let take = if avail < need then avail else need
                copyBytes src pos d.HdrBuf d.HdrLen take
                d.HdrLen <- d.HdrLen + take
                pos <- pos + take
                if d.HdrLen = RDS_HDR_SIZE then
                    match decodeHeader d.HdrBuf 0 with
                    | None -> failed <- true
                    | Some hdr ->
                        if hdr.PayloadLen > RDS_MAX_HOST_PAYLOAD then
                            failed <- true
                        elif hdr.PayloadLen = 0u then
                            d.HdrLen <- 0
                            d.PayloadLen <- 0
                            match decodeHostMsg hdr d.PayloadBuf 0 with
                            | Some msg -> result <- Some (hdr.Seq, msg)
                            | None -> failed <- true
                        else
                            d.CurHdr <- Some hdr
                            d.PayloadLen <- 0
            | Some hdr ->
                let want = int hdr.PayloadLen
                let need = want - d.PayloadLen
                let avail = endPos - pos
                let take = if avail < need then avail else need
                copyBytes src pos d.PayloadBuf d.PayloadLen take
                d.PayloadLen <- d.PayloadLen + take
                pos <- pos + take
                if d.PayloadLen = want then
                    d.HdrLen <- 0
                    d.CurHdr <- None
                    d.PayloadLen <- 0
                    match decodeHostMsg hdr d.PayloadBuf 0 with
                    | Some msg -> result <- Some (hdr.Seq, msg)
                    | None -> failed <- true
        if failed then
            resetHostStreamDecoder d
            None
        else
            Some (pos - off, result)

// ============================================================================
// Kernel bridge process (opt/fsc/vsock-display)
// ============================================================================

#if !HOST_TEST

type VsockDisplayPlan =
    { Server: CaptureServerPorts
      Client: CaptureClientPorts
      InputTx: SendEndpoint
      InputRx: RecvEndpoint
      HostPort: uint32
      Fps: int }

let private vdCaptureCall (p: CaptureClientPorts) (word: int) : int =
    if endpointTrySend p.RecorderCommand word <> 1 then ENDPOINT_CLOSED
    else syncUntil (endpointRecvEvent p.RecorderReply) (deadlineInUs 30000000L<us>)

let private vdSay (what: string) (v: int) =
    putS "[VSOCK-DISP] "
    putS what
    putd v
    nl ()

let private vdInjectInput (tx: SendEndpoint) (msg: HostMsg) : unit =
    let events = translateHostInput msg
    let mutable i = 0
    while i < events.Length do
        let ev = events.[i]
        inputSend tx ev.Kind 0 ev.Code ev.Value
        i <- i + 1

let private vdPumpHost (s: VirtioVsock.GuestStream) (dec: HostStreamDecoder) (inputTx: SendEndpoint) (tmp: byte[]) (rxScratch: byte[]) (hdrScratch: byte[]) : bool =
    let mutable keyframeWanted = false
    let mutable n = VirtioVsock.guestReadRx s tmp 0 tmp.Length
    while n > 0 && s.State = VirtioVsock.Connected do
        let mutable off = 0
        while off < n && s.State = VirtioVsock.Connected do
            match feedHostStream dec tmp off (n - off) with
            | None ->
                putS "[VSOCK-DISP] protocol error from host, closing stream\n"
                VirtioVsock.vsockSendCtrl (VirtioVsock.guestBuildReset s) hdrScratch (deadlineInUs 100000L<us>) |> ignore
            | Some (consumed, msgOpt) ->
                off <- off + consumed
                match msgOpt with
                | Some (_, RdsRequestKeyframe) ->
                    keyframeWanted <- true
                | Some (_, msg) ->
                    vdInjectInput inputTx msg
                | None -> ()
        n <- VirtioVsock.guestReadRx s tmp 0 tmp.Length
    if VirtioVsock.guestShouldSendCreditUpdate s then
        match VirtioVsock.guestBuildCreditUpdate s with
        | Some h -> VirtioVsock.vsockSendCtrl h hdrScratch (deadlineInUs 100000L<us>) |> ignore
        | None -> ()
    keyframeWanted

let private vdSendFrame
    (s: VirtioVsock.GuestStream)
    (token: int<bufregion>)
    (headerBuf: int)
    (chunkBuf: int)
    (w: int)
    (h: int)
    (seq: uint32)
    (prefixBuf: byte[])
    (rxScratch: byte[])
    (hdrScratch: byte[])
    : bool =
    let dl = deadlineInUs 5000000L<us>
    if bufRegionCopyOut token 0<bytes> headerBuf 0<bytes> captureFrameHeader <> captureFrameHeader then
        false
    elif bufRd32 headerBuf 8 <> w || bufRd32 headerBuf 12 <> h then
        false
    else
        let ptsUs = uint64 (kRd64 (bufAddrPtr headerBuf) 0<bytes>)
        let stride = w * 4
        let pixBytes = h * stride
        if not (encodeFramePrefix seq 0u 0u (uint32 w) (uint32 h) (uint32 stride) ptsUs prefixBuf 0) then
            false
        elif not (VirtioVsock.vsockSendStreamBytes s prefixBuf 0 (RDS_HDR_SIZE + RDS_FRAME_HDR_SIZE) rxScratch hdrScratch dl) then
            false
        else
            let chunkCap = bufCap chunkBuf
            let mutable sent = 0
            let mutable ok = true
            while ok && sent < pixBytes do
                let take = if pixBytes - sent < chunkCap then pixBytes - sent else chunkCap
                let srcOff = captureFrameHeader + (sent * 1<bytes>)
                if bufRegionCopyOut token srcOff chunkBuf 0<bytes> (take * 1<bytes>) <> take * 1<bytes> then
                    ok <- false
                elif not (VirtioVsock.vsockSendStreamK s (bufAddrPtr chunkBuf) take rxScratch hdrScratch dl) then
                    ok <- false
                else
                    sent <- sent + take
            ok

let vsockDisplayProc ((capture: CaptureClientPorts, inputTx: SendEndpoint), (hostPort: uint32, fps: int)) =
    bufCapStrict ()
    if not (VirtioVsock.vsockInit ()) then
        putS "[VSOCK-DISP] virtio-vsock unavailable; exiting\n"
        endpointCloseRecv capture.RecorderFrames |> ignore
        endpointCloseRecv capture.RecorderReply |> ignore
        endpointCloseSend capture.RecorderCommand |> ignore
        endpointCloseSend inputTx |> ignore
    else
        let headerBuf = bufAlloc (int captureFrameHeader)
        let chunkBuf = bufAlloc 65536
        if headerBuf = 0 || chunkBuf = 0 then
            putS "[VSOCK-DISP] buffer allocation failed\n"
            if headerBuf > 0 then bufRelease headerBuf
            if chunkBuf > 0 then bufRelease chunkBuf
            endpointCloseRecv capture.RecorderFrames |> ignore
            endpointCloseRecv capture.RecorderReply |> ignore
            endpointCloseSend capture.RecorderCommand |> ignore
            endpointCloseSend inputTx |> ignore
        else
            let dimensions = vdCaptureCall capture captureInfo
            let w = dimensions >>> 15
            let h = dimensions &&& 0x7FFF
            if dimensions <= 0 || w < 16 || w > 4096 || h < 16 || h > 2304 then
                vdSay "bad dimensions=" dimensions
            else
                let started = vdCaptureCall capture (captureStartWord fps 2) = 1
                if not started then
                    putS "[VSOCK-DISP] capture start failed\n"
                else
                    let rxScratch = Array.zeroCreate<byte> 4096
                    let hdrScratch = Array.zeroCreate<byte> HvVsock.hdrSize
                    let prefixBuf = Array.zeroCreate<byte> (RDS_HDR_SIZE + RDS_FRAME_HDR_SIZE)
                    let hostTmp = Array.zeroCreate<byte> 4096
                    let dec = createHostStreamDecoder ()
                    let mutable localPort = 40000u
                    let mutable stop = false
                    let mutable seq = 1u
                    putS "[VSOCK-DISP] capture active "
                    putd w; putc 120; putd h; putS " fps="; putd fps; putS " port="; putdU (int64 hostPort); nl ()

                    while not stop do
                        // Connect loop to (CID 2, hostPort)
                        let s = VirtioVsock.createGuestStream VirtioVsock.vsockGuestCid localPort hostPort
                        localPort <- if localPort >= 60000u then 40000u else localPort + 1u
                        resetHostStreamDecoder dec
                        let mutable connected = false
                        match VirtioVsock.guestBeginConnect s with
                        | Some req ->
                            if VirtioVsock.vsockSendCtrl req hdrScratch (deadlineInUs 1000000L<us>) then
                                let waitDl = deadlineInUs 5000000L<us>
                                while s.State = VirtioVsock.Connecting && not (deadlinePassed waitDl) do
                                    if VirtioVsock.vsockPollEvent () then
                                        VirtioVsock.guestResetStream s
                                    else
                                        let _ = VirtioVsock.vsockPollRx s rxScratch hdrScratch
                                        if s.State = VirtioVsock.Connecting then
                                            VirtioVsock.vsockWait Never waitDl |> ignore
                                connected <- (s.State = VirtioVsock.Connected)
                        | None -> ()

                        if not connected then
                            // Drain any stale frame token while waiting to reconnect.
                            let w0 = trySync (endpointRecvEvent capture.RecorderFrames)
                            if w0 = ENDPOINT_CLOSED || w0 = 0 then
                                stop <- true
                            elif w0 <> NOT_READY then
                                let tok = w0 * 1<bufregion>
                                if bufRegionTake capture.RecorderFrames tok then
                                    bufRegionRelease tok |> ignore
                            if not stop then
                                syncUntil Never (deadlineInUs 500000L<us>) |> ignore
                        else
                            putS "[VSOCK-DISP] connected\n"
                            let mutable pingDue = deadlineInUs 1000000L<us>
                            match encodeHello seq (uint32 w) (uint32 h) RDS_FMT_BGRA8888 (uint32 fps) with
                            | Some hello ->
                                seq <- seq + 1u
                                if not (VirtioVsock.vsockSendStreamBytes s hello 0 hello.Length rxScratch hdrScratch (deadlineInUs 2000000L<us>)) then
                                    VirtioVsock.guestResetStream s
                            | None ->
                                VirtioVsock.guestResetStream s

                            while not stop && s.State = VirtioVsock.Connected do
                                if VirtioVsock.vsockPollEvent () then
                                    VirtioVsock.guestResetStream s
                                else
                                    let _ = VirtioVsock.vsockPollRx s rxScratch hdrScratch
                                    if s.State = VirtioVsock.Connected then
                                        let _ = vdPumpHost s dec inputTx hostTmp rxScratch hdrScratch
                                        if s.State = VirtioVsock.Connected then
                                            let fw = trySync (endpointRecvEvent capture.RecorderFrames)
                                            if fw = ENDPOINT_CLOSED || fw = 0 then
                                                stop <- true
                                            elif fw <> NOT_READY then
                                                let tok = fw * 1<bufregion>
                                                if bufRegionTake capture.RecorderFrames tok then
                                                    let sentOk = vdSendFrame s tok headerBuf chunkBuf w h seq prefixBuf rxScratch hdrScratch
                                                    bufRegionRelease tok |> ignore
                                                    if sentOk then
                                                        seq <- seq + 1u
                                                        pingDue <- deadlineInUs 1000000L<us>
                                                    else
                                                        VirtioVsock.guestResetStream s
                                            elif deadlinePassed pingDue then
                                                let ping = encodePing seq (uint64 (nowUs ()))
                                                if VirtioVsock.vsockSendStreamBytes s ping 0 ping.Length rxScratch hdrScratch (deadlineInUs 1000000L<us>) then
                                                    seq <- seq + 1u
                                                    pingDue <- deadlineInUs 1000000L<us>
                                                else
                                                    VirtioVsock.guestResetStream s
                                            else
                                                VirtioVsock.vsockWait (EndpointReadable capture.RecorderFrames) pingDue |> ignore

                            putS "[VSOCK-DISP] disconnected\n"
                    vdCaptureCall capture captureStop |> ignore
            bufRelease headerBuf
            bufRelease chunkBuf
            endpointCloseRecv capture.RecorderFrames |> ignore
            endpointCloseRecv capture.RecorderReply |> ignore
            endpointCloseSend capture.RecorderCommand |> ignore
            endpointCloseSend inputTx |> ignore

let prepare (recorderActive: bool) : VsockDisplayPlan option =
    if recorderActive then None
    else
        let file = hvFwcfgFile "opt/fsc/vsock-display"
        if file = 0L then None
        else
            let size = int (file >>> 16)
            let sel = int (file &&& 0xFFFFL)
            if size > 64 then
                putS "[VSOCK-DISP] opt/fsc/vsock-display too large\n"
                None
            else
                let raw = Array.zeroCreate<byte> (if size > 0 then size else 1)
                if size > 0 then
                    fwcfgSel sel
                    let mutable i = 0
                    while i < size do
                        raw.[i] <- byte (fwcfgByte () &&& 0xFF)
                        i <- i + 1
                match parseConfig raw size with
                | None ->
                    putS "[VSOCK-DISP] invalid opt/fsc/vsock-display config\n"
                    None
                | Some (port, fps) ->
                    if not (VirtioVsock.vsockFind ()) then
                        putS "[VSOCK-DISP] virtio-vsock PCI device not found\n"
                        None
                    else
                        let struct (server, client) = capturePorts ()
                        let struct (inTx, inRx) = inputOpen ()
                        Some
                            { Server = server
                              Client = client
                              InputTx = inTx
                              InputRx = inRx
                              HostPort = port
                              Fps = fps }

let captureServer (plan: VsockDisplayPlan option) : CaptureServerPorts option =
    match plan with
    | Some p -> Some p.Server
    | None -> None

let boot (plan: VsockDisplayPlan option) : unit =
    match plan with
    | None -> ()
    | Some p ->
        let hs = heapSize 1048576L<bytes>
        let id =
            spawnWithEndpointWiring "vsock-display" 0 hs 0L<bytes>
                (fun id -> Some ((captureMoveClient p.Client id, inputMoveSend p.InputTx id), (p.HostPort, p.Fps)))
                vsockDisplayProc
        if int64 id = 0L then kernelPanic "vsock-display spawn"

#endif

module HvVsock

// ============================================================================
// Pure-F# virtio-vsock (virtio device ID 19) wire protocol and bounded
// stream multiplexer.
//
// Spec basis: OASIS VirtIO 1.2 section 5.10 (Socket Device) and Linux v7.0
// include/uapi/linux/virtio_vsock.h + net/vmw_vsock/virtio_transport_common.c.
//
// Layout invariants:
//   - Config space (VIO_CFG + 0): 8-byte LE guest_cid.
//   - Packet header (virtio_vsock_hdr): 44 bytes LE.
//   - Stream identity within a single guest VM mux: (hostPort, guestPort) with
//     dst/src CIDs strictly validated against (VSOCK_CID_HOST, mux.GuestCid).
//   - Explicit host listen-port allowlist: inbound OP_REQUEST to any port not
//     present in the allowlist fails closed with OP_RST.
//   - All credit arithmetic uses unsigned 32-bit modular deltas so counter
//     wraparound across 2^32 is exact and overflow-free.
//   - Zero module-level mutable state (all mutable state lives in VsockMux).
//   - Zero external/BCL dependencies so the module compiles identically under
//     dotnet fsi (--define:HOST_TEST) and rbtc (--kernel).
// ============================================================================

let VIRTIO_ID_VSOCK = 19
let VIRTIO_VSOCK_TYPE_STREAM = 1

let OP_INVALID = 0
let OP_REQUEST = 1
let OP_RESPONSE = 2
let OP_RST = 3
let OP_SHUTDOWN = 4
let OP_RW = 5
let OP_CREDIT_UPDATE = 6
let OP_CREDIT_REQUEST = 7

let SHUTDOWN_RCV = 1
let SHUTDOWN_SEND = 2
let private shutdownMask = SHUTDOWN_RCV ||| SHUTDOWN_SEND

let VSOCK_CID_HOST = 2UL

let hdrSize = 44
let guestCidConfigSize = 8
let maxPayloadBytes = 65536
let maxStreams = 32
let streamBufBytes = 65536
let maxListenPorts = 32
let maxTxQueue = 128

// ============================================================================
// Pure little-endian codecs
// ============================================================================

let private readU16Le (buf: byte[]) (off: int) : uint16 =
    let b0 = uint16 (int buf.[off] &&& 0xFF)
    let b1 = uint16 (int buf.[off + 1] &&& 0xFF)
    b0 ||| (b1 <<< 8)

let private readU32Le (buf: byte[]) (off: int) : uint32 =
    let b0 = uint32 (int buf.[off] &&& 0xFF)
    let b1 = uint32 (int buf.[off + 1] &&& 0xFF)
    let b2 = uint32 (int buf.[off + 2] &&& 0xFF)
    let b3 = uint32 (int buf.[off + 3] &&& 0xFF)
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let private readU64Le (buf: byte[]) (off: int) : uint64 =
    let lo = uint64 (readU32Le buf off)
    let hi = uint64 (readU32Le buf (off + 4))
    lo ||| (hi <<< 32)

let private writeU16Le (dst: byte[]) (off: int) (v: uint16) : unit =
    dst.[off] <- byte (v &&& 0xFFus)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFFus)

let private writeU32Le (dst: byte[]) (off: int) (v: uint32) : unit =
    dst.[off] <- byte (v &&& 0xFFu)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private writeU64Le (dst: byte[]) (off: int) (v: uint64) : unit =
    writeU32Le dst off (uint32 (v &&& 0xFFFFFFFFUL))
    writeU32Le dst (off + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFUL))

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private zeroBytes (dst: byte[]) (off: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[off + i] <- 0uy
        i <- i + 1

// Encode virtio_vsock_config.guest_cid (8 bytes LE matching VIO_CFG + 0).
let encodeGuestCidConfig (guestCid: uint64) : byte[] =
    let buf = Array.zeroCreate<byte> guestCidConfigSize
    writeU64Le buf 0 guestCid
    buf

let isValidType (t: uint16) : bool =
    t = uint16 VIRTIO_VSOCK_TYPE_STREAM

let isValidOp (op: uint16) : bool =
    op >= uint16 OP_REQUEST && op <= uint16 OP_CREDIT_REQUEST

// ============================================================================
// Wire header (virtio_vsock_hdr, 44 bytes LE)
// ============================================================================

type VsockHdr =
    { SrcCid: uint64
      DstCid: uint64
      SrcPort: uint32
      DstPort: uint32
      Len: uint32
      Type: uint16
      Op: uint16
      Flags: uint32
      BufAlloc: uint32
      FwdCnt: uint32 }

let decodeHdr (buf: byte[]) (off: int) : VsockHdr option =
    if off < 0 || buf.Length < hdrSize || off > buf.Length - hdrSize then
        None
    else
        let srcCid = readU64Le buf off
        let dstCid = readU64Le buf (off + 8)
        let srcPort = readU32Le buf (off + 16)
        let dstPort = readU32Le buf (off + 20)
        let len = readU32Le buf (off + 24)
        let typ = readU16Le buf (off + 28)
        let op = readU16Le buf (off + 30)
        let flags = readU32Le buf (off + 32)
        let bufAlloc = readU32Le buf (off + 36)
        let fwdCnt = readU32Le buf (off + 40)
        if not (isValidType typ) || not (isValidOp op) || len > uint32 maxPayloadBytes then
            None
        else
            Some
                { SrcCid = srcCid
                  DstCid = dstCid
                  SrcPort = srcPort
                  DstPort = dstPort
                  Len = len
                  Type = typ
                  Op = op
                  Flags = flags
                  BufAlloc = bufAlloc
                  FwdCnt = fwdCnt }

let encodeHdr (h: VsockHdr) (dst: byte[]) (off: int) : bool =
    if off < 0 || dst.Length < hdrSize || off > dst.Length - hdrSize then
        false
    elif not (isValidType h.Type) || not (isValidOp h.Op) || h.Len > uint32 maxPayloadBytes then
        false
    else
        writeU64Le dst off h.SrcCid
        writeU64Le dst (off + 8) h.DstCid
        writeU32Le dst (off + 16) h.SrcPort
        writeU32Le dst (off + 20) h.DstPort
        writeU32Le dst (off + 24) h.Len
        writeU16Le dst (off + 28) h.Type
        writeU16Le dst (off + 30) h.Op
        writeU32Le dst (off + 32) h.Flags
        writeU32Le dst (off + 36) h.BufAlloc
        writeU32Le dst (off + 40) h.FwdCnt
        true

// ============================================================================
// Pure overflow-free credit arithmetic (mod 2^32)
// ============================================================================

let creditInFlight (produced: uint32) (fwdCnt: uint32) : uint32 =
    produced - fwdCnt

let creditFree (bufAlloc: uint32) (produced: uint32) (fwdCnt: uint32) : uint32 =
    let inFlight = produced - fwdCnt
    if inFlight >= bufAlloc then 0u
    else bufAlloc - inFlight

// ============================================================================
// Stream state and bounded multiplexer
// ============================================================================

type VsockState =
    | Closed
    | Connecting
    | Connected
    | ShutdownRcv
    | ShutdownSend
    | Closing

type VsockPacket =
    { Hdr: VsockHdr
      Payload: byte[] }

type VsockStream =
    { mutable State: VsockState
      mutable HostPort: uint32
      mutable GuestPort: uint32
      mutable GuestCid: uint64
      mutable BufAlloc: uint32
      mutable FwdCnt: uint32
      mutable RxCnt: uint32
      mutable TxCnt: uint32
      mutable PeerBufAlloc: uint32
      mutable PeerFwdCnt: uint32
      mutable LastFwdCntSent: uint32
      mutable CreditUpdatePending: bool
      RxBuf: byte[]
      mutable RxHead: int
      mutable RxTail: int
      mutable RxCount: int }

type VsockMux =
    { GuestCid: uint64
      Streams: VsockStream[]
      ListenPorts: uint32[]
      mutable ListenCount: int
      TxQueue: VsockPacket option[]
      mutable TxHead: int
      mutable TxTail: int
      mutable TxCount: int }

let private makeEmptyStream () : VsockStream =
    { State = Closed
      HostPort = 0u
      GuestPort = 0u
      GuestCid = 0UL
      BufAlloc = uint32 streamBufBytes
      FwdCnt = 0u
      RxCnt = 0u
      TxCnt = 0u
      PeerBufAlloc = 0u
      PeerFwdCnt = 0u
      LastFwdCntSent = 0u
      CreditUpdatePending = false
      RxBuf = Array.zeroCreate<byte> streamBufBytes
      RxHead = 0
      RxTail = 0
      RxCount = 0 }

let private resetStreamSlot (s: VsockStream) : unit =
    s.State <- Closed
    s.HostPort <- 0u
    s.GuestPort <- 0u
    s.GuestCid <- 0UL
    s.BufAlloc <- uint32 streamBufBytes
    s.FwdCnt <- 0u
    s.RxCnt <- 0u
    s.TxCnt <- 0u
    s.PeerBufAlloc <- 0u
    s.PeerFwdCnt <- 0u
    s.LastFwdCntSent <- 0u
    s.CreditUpdatePending <- false
    if s.RxCount > 0 || s.RxHead <> 0 || s.RxTail <> 0 then
        zeroBytes s.RxBuf 0 streamBufBytes
    s.RxHead <- 0
    s.RxTail <- 0
    s.RxCount <- 0

let createMux (guestCid: uint64) : VsockMux =
    let streams = Array.zeroCreate<VsockStream> maxStreams
    let mutable i = 0
    while i < maxStreams do
        streams.[i] <- makeEmptyStream ()
        i <- i + 1
    { GuestCid = guestCid
      Streams = streams
      ListenPorts = Array.zeroCreate<uint32> maxListenPorts
      ListenCount = 0
      TxQueue = Array.zeroCreate<VsockPacket option> maxTxQueue
      TxHead = 0
      TxTail = 0
      TxCount = 0 }

let private isValidStreamId (streamId: int) : bool =
    streamId >= 0 && streamId < maxStreams

let private isValidSlice (buf: byte[]) (off: int) (len: int) : bool =
    off >= 0 && len >= 0 && off <= buf.Length && len <= buf.Length - off

let private makeHdr
    (srcCid: uint64)
    (dstCid: uint64)
    (srcPort: uint32)
    (dstPort: uint32)
    (len: uint32)
    (op: int)
    (flags: uint32)
    (bufAlloc: uint32)
    (fwdCnt: uint32)
    : VsockHdr =
    { SrcCid = srcCid
      DstCid = dstCid
      SrcPort = srcPort
      DstPort = dstPort
      Len = len
      Type = uint16 VIRTIO_VSOCK_TYPE_STREAM
      Op = uint16 op
      Flags = flags
      BufAlloc = bufAlloc
      FwdCnt = fwdCnt }

let private enqueueTx (mux: VsockMux) (hdr: VsockHdr) (payload: byte[]) : bool =
    if mux.TxCount >= maxTxQueue then
        false
    else
        mux.TxQueue.[mux.TxHead] <- Some { Hdr = hdr; Payload = payload }
        mux.TxHead <- (mux.TxHead + 1) % maxTxQueue
        mux.TxCount <- mux.TxCount + 1
        true

let private enqueueHostCtrl
    (mux: VsockMux)
    (s: VsockStream)
    (op: int)
    (flags: uint32)
    : bool =
    let h =
        makeHdr
            VSOCK_CID_HOST
            s.GuestCid
            s.HostPort
            s.GuestPort
            0u
            op
            flags
            s.BufAlloc
            s.FwdCnt
    if enqueueTx mux h (Array.zeroCreate<byte> 0) then
        s.LastFwdCntSent <- s.FwdCnt
        s.CreditUpdatePending <- false
        true
    else
        false

let private enqueueRstFor
    (mux: VsockMux)
    (dstCid: uint64)
    (srcPort: uint32)
    (dstPort: uint32)
    : bool =
    let h =
        makeHdr
            VSOCK_CID_HOST
            dstCid
            srcPort
            dstPort
            0u
            OP_RST
            0u
            0u
            0u
    enqueueTx mux h (Array.zeroCreate<byte> 0)

let private rxFreeBytes (s: VsockStream) : uint32 =
    creditFree s.BufAlloc s.RxCnt s.FwdCnt

let private rxWrite (s: VsockStream) (src: byte[]) (srcOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        s.RxBuf.[s.RxHead] <- src.[srcOff + i]
        s.RxHead <- (s.RxHead + 1) % streamBufBytes
        i <- i + 1
    s.RxCount <- s.RxCount + len
    s.RxCnt <- s.RxCnt + uint32 len

let private rxRead (s: VsockStream) (dst: byte[]) (dstOff: int) (len: int) : int =
    let n = if len < s.RxCount then len else s.RxCount
    let mutable i = 0
    while i < n do
        dst.[dstOff + i] <- s.RxBuf.[s.RxTail]
        s.RxBuf.[s.RxTail] <- 0uy
        s.RxTail <- (s.RxTail + 1) % streamBufBytes
        i <- i + 1
    s.RxCount <- s.RxCount - n
    s.FwdCnt <- s.FwdCnt + uint32 n
    if n > 0 && (s.FwdCnt - s.LastFwdCntSent) <> 0u then
        s.CreditUpdatePending <- true
    n

// ============================================================================
// Listen-port allowlist (fail closed)
// ============================================================================

let isPortListening (mux: VsockMux) (port: uint32) : bool =
    let mutable found = false
    let mutable i = 0
    while i < mux.ListenCount && not found do
        if mux.ListenPorts.[i] = port then
            found <- true
        i <- i + 1
    found

let listenPort (mux: VsockMux) (port: uint32) : bool =
    if isPortListening mux port then
        true
    elif mux.ListenCount >= maxListenPorts then
        false
    else
        mux.ListenPorts.[mux.ListenCount] <- port
        mux.ListenCount <- mux.ListenCount + 1
        true

let unlistenPort (mux: VsockMux) (port: uint32) : bool =
    let mutable idx = -1
    let mutable i = 0
    while i < mux.ListenCount && idx < 0 do
        if mux.ListenPorts.[i] = port then
            idx <- i
        i <- i + 1
    if idx < 0 then
        false
    else
        let last = mux.ListenCount - 1
        mux.ListenPorts.[idx] <- mux.ListenPorts.[last]
        mux.ListenPorts.[last] <- 0u
        mux.ListenCount <- last
        true

// ============================================================================
// Stream lookup & inspection
// ============================================================================

let findStream (mux: VsockMux) (hostPort: uint32) (guestPort: uint32) : int =
    let mutable found = -1
    let mutable i = 0
    while i < maxStreams && found < 0 do
        let s = mux.Streams.[i]
        match s.State with
        | Closed -> ()
        | _ ->
            if s.HostPort = hostPort && s.GuestPort = guestPort then
                found <- i
        i <- i + 1
    found

let private allocStreamSlot (mux: VsockMux) : int =
    let mutable found = -1
    let mutable i = 0
    while i < maxStreams && found < 0 do
        match mux.Streams.[i].State with
        | Closed -> found <- i
        | _ -> ()
        i <- i + 1
    found

let streamState (mux: VsockMux) (streamId: int) : VsockState =
    if isValidStreamId streamId then mux.Streams.[streamId].State
    else Closed

let streamRxAvailable (mux: VsockMux) (streamId: int) : int =
    if isValidStreamId streamId then mux.Streams.[streamId].RxCount
    else 0

let streamPeerFreeSpace (mux: VsockMux) (streamId: int) : uint32 =
    if isValidStreamId streamId then
        let s = mux.Streams.[streamId]
        match s.State with
        | Connected
        | ShutdownRcv -> creditFree s.PeerBufAlloc s.TxCnt s.PeerFwdCnt
        | _ -> 0u
    else
        0u

let streamBufAlloc (mux: VsockMux) (streamId: int) : uint32 =
    if isValidStreamId streamId then mux.Streams.[streamId].BufAlloc else 0u

let streamFwdCnt (mux: VsockMux) (streamId: int) : uint32 =
    if isValidStreamId streamId then mux.Streams.[streamId].FwdCnt else 0u

let streamTxCnt (mux: VsockMux) (streamId: int) : uint32 =
    if isValidStreamId streamId then mux.Streams.[streamId].TxCnt else 0u

let streamHostPort (mux: VsockMux) (streamId: int) : uint32 =
    if isValidStreamId streamId then mux.Streams.[streamId].HostPort else 0u

let streamGuestPort (mux: VsockMux) (streamId: int) : uint32 =
    if isValidStreamId streamId then mux.Streams.[streamId].GuestPort else 0u

let activeStreamCount (mux: VsockMux) : int =
    let mutable n = 0
    let mutable i = 0
    while i < maxStreams do
        match mux.Streams.[i].State with
        | Closed -> ()
        | _ -> n <- n + 1
        i <- i + 1
    n

let txQueueCount (mux: VsockMux) : int =
    mux.TxCount

let private isActiveState (st: VsockState) : bool =
    match st with
    | Closed -> false
    | _ -> true

let private canHostSend (st: VsockState) : bool =
    match st with
    | Connected
    | ShutdownRcv -> true
    | _ -> false

let private canHostRecvFromPeer (st: VsockState) : bool =
    match st with
    | Connected
    | ShutdownSend -> true
    | _ -> false

let private applyPeerCredit (s: VsockStream) (hdr: VsockHdr) : unit =
    s.PeerBufAlloc <- hdr.BufAlloc
    s.PeerFwdCnt <- hdr.FwdCnt

// ============================================================================
// Inbound packet handling (guest -> host)
// ============================================================================

let private handleGuestShutdown (mux: VsockMux) (s: VsockStream) (hdr: VsockHdr) : unit =
    let flags = int hdr.Flags &&& shutdownMask
    // Flags are from the sender's (guest's) perspective:
    //   SHUTDOWN_SEND -> guest won't send more -> host receive side closed (ShutdownRcv)
    //   SHUTDOWN_RCV  -> guest won't recv more -> host send side closed (ShutdownSend)
    let closeHostRcv = (flags &&& SHUTDOWN_SEND) <> 0
    let closeHostSnd = (flags &&& SHUTDOWN_RCV) <> 0
    if not closeHostRcv && not closeHostSnd then
        ()
    else
        match s.State with
        | Connected ->
            if closeHostRcv && closeHostSnd then
                s.State <- Closing
                enqueueHostCtrl mux s OP_RST 0u |> ignore
            elif closeHostRcv then
                s.State <- ShutdownRcv
            else
                s.State <- ShutdownSend
        | ShutdownRcv ->
            if closeHostSnd then
                s.State <- Closing
                enqueueHostCtrl mux s OP_RST 0u |> ignore
        | ShutdownSend ->
            if closeHostRcv then
                s.State <- Closing
                enqueueHostCtrl mux s OP_RST 0u |> ignore
        | Closing ->
            // Peer confirmed teardown; free the slot cleanly.
            resetStreamSlot s
        | Connecting ->
            enqueueHostCtrl mux s OP_RST 0u |> ignore
            resetStreamSlot s
        | Closed -> ()

let handleGuestPacket (mux: VsockMux) (hdr: VsockHdr) (payload: byte[]) (payloadOff: int) : int =
    let op = int hdr.Op
    if not (isValidType hdr.Type) || not (isValidOp hdr.Op) || hdr.Len > uint32 maxPayloadBytes then
        -1
    elif hdr.Len > 0u && not (isValidSlice payload payloadOff (int hdr.Len)) then
        if op <> OP_RST then
            enqueueRstFor mux hdr.SrcCid hdr.DstPort hdr.SrcPort |> ignore
        -1
    elif hdr.DstCid <> VSOCK_CID_HOST || hdr.SrcCid <> mux.GuestCid || mux.GuestCid <= VSOCK_CID_HOST then
        if op <> OP_RST then
            enqueueRstFor mux hdr.SrcCid hdr.DstPort hdr.SrcPort |> ignore
        -1
    elif op <> OP_RW && hdr.Len <> 0u then
        // Control packets must never carry payload bytes.
        let existing = findStream mux hdr.DstPort hdr.SrcPort
        if existing >= 0 then
            resetStreamSlot mux.Streams.[existing]
        enqueueRstFor mux hdr.SrcCid hdr.DstPort hdr.SrcPort |> ignore
        -1
    else
        let hostPort = hdr.DstPort
        let guestPort = hdr.SrcPort
        let idx = findStream mux hostPort guestPort
        if op = OP_RST then
            if idx >= 0 then
                resetStreamSlot mux.Streams.[idx]
            idx
        elif op = OP_REQUEST then
            if idx >= 0 then
                // Duplicate connect on an active tuple: reset and reject.
                enqueueHostCtrl mux mux.Streams.[idx] OP_RST 0u |> ignore
                resetStreamSlot mux.Streams.[idx]
                -1
            elif not (isPortListening mux hostPort) then
                enqueueRstFor mux hdr.SrcCid hostPort guestPort |> ignore
                -1
            else
                let slot = allocStreamSlot mux
                if slot < 0 then
                    enqueueRstFor mux hdr.SrcCid hostPort guestPort |> ignore
                    -1
                else
                    let s = mux.Streams.[slot]
                    resetStreamSlot s
                    s.State <- Connected
                    s.HostPort <- hostPort
                    s.GuestPort <- guestPort
                    s.GuestCid <- hdr.SrcCid
                    applyPeerCredit s hdr
                    if enqueueHostCtrl mux s OP_RESPONSE 0u then
                        slot
                    else
                        resetStreamSlot s
                        -1
        elif idx < 0 then
            // No active stream for this tuple: fail closed with OP_RST.
            enqueueRstFor mux hdr.SrcCid hostPort guestPort |> ignore
            -1
        else
            let s = mux.Streams.[idx]
            applyPeerCredit s hdr
            if op = OP_RESPONSE then
                match s.State with
                | Connecting ->
                    s.State <- Connected
                    idx
                | _ ->
                    enqueueHostCtrl mux s OP_RST 0u |> ignore
                    resetStreamSlot s
                    -1
            elif op = OP_RW then
                if not (canHostRecvFromPeer s.State) then
                    enqueueHostCtrl mux s OP_RST 0u |> ignore
                    resetStreamSlot s
                    -1
                else
                    let n = int hdr.Len
                    let availU = rxFreeBytes s
                    if hdr.Len > availU then
                        // Peer violated advertised flow-control window: fail closed with OP_RST.
                        enqueueHostCtrl mux s OP_RST 0u |> ignore
                        resetStreamSlot s
                        -1
                    else
                        if n > 0 then
                            rxWrite s payload payloadOff n
                        idx
            elif op = OP_SHUTDOWN then
                handleGuestShutdown mux s hdr
                idx
            elif op = OP_CREDIT_REQUEST then
                match s.State with
                | Connected
                | ShutdownRcv
                | ShutdownSend ->
                    enqueueHostCtrl mux s OP_CREDIT_UPDATE 0u |> ignore
                    idx
                | _ ->
                    enqueueHostCtrl mux s OP_RST 0u |> ignore
                    resetStreamSlot s
                    -1
            elif op = OP_CREDIT_UPDATE then
                idx
            else
                enqueueHostCtrl mux s OP_RST 0u |> ignore
                resetStreamSlot s
                -1

let handleGuestFrame (mux: VsockMux) (frame: byte[]) (off: int) (len: int) : int =
    if off < 0 || len < hdrSize || off > frame.Length || len > frame.Length - off then
        -1
    else
        match decodeHdr frame off with
        | None -> -1
        | Some hdr ->
            if len - hdrSize <> int hdr.Len then
                if int hdr.Op <> OP_RST then
                    enqueueRstFor mux hdr.SrcCid hdr.DstPort hdr.SrcPort |> ignore
                -1
            else
                handleGuestPacket mux hdr frame (off + hdrSize)

// ============================================================================
// Host-side stream API
// ============================================================================

let hostOpen (mux: VsockMux) (hostPort: uint32) (guestPort: uint32) : int =
    if mux.GuestCid <= VSOCK_CID_HOST then
        -1
    elif findStream mux hostPort guestPort >= 0 then
        -1
    else
        let slot = allocStreamSlot mux
        if slot < 0 then
            -1
        else
            let s = mux.Streams.[slot]
            resetStreamSlot s
            s.State <- Connecting
            s.HostPort <- hostPort
            s.GuestPort <- guestPort
            s.GuestCid <- mux.GuestCid
            if enqueueHostCtrl mux s OP_REQUEST 0u then
                slot
            else
                resetStreamSlot s
                -1

let hostSend (mux: VsockMux) (streamId: int) (data: byte[]) (off: int) (len: int) : int =
    if not (isValidStreamId streamId) || not (isValidSlice data off len) then
        -1
    else
        let s = mux.Streams.[streamId]
        if not (canHostSend s.State) then
            -1
        elif len = 0 then
            0
        elif mux.TxCount >= maxTxQueue then
            0
        else
            let freeU = creditFree s.PeerBufAlloc s.TxCnt s.PeerFwdCnt
            let capU = if freeU > uint32 maxPayloadBytes then uint32 maxPayloadBytes else freeU
            let wantU = uint32 len
            let nU = if wantU < capU then wantU else capU
            let n = int nU
            if n = 0 then
                0
            else
                let payload = Array.zeroCreate<byte> n
                copyBytes data off payload 0 n
                let h =
                    makeHdr
                        VSOCK_CID_HOST
                        s.GuestCid
                        s.HostPort
                        s.GuestPort
                        nU
                        OP_RW
                        0u
                        s.BufAlloc
                        s.FwdCnt
                if enqueueTx mux h payload then
                    s.TxCnt <- s.TxCnt + nU
                    s.LastFwdCntSent <- s.FwdCnt
                    s.CreditUpdatePending <- false
                    n
                else
                    0

let hostRecv (mux: VsockMux) (streamId: int) (dst: byte[]) (off: int) (len: int) : int =
    if not (isValidStreamId streamId) || not (isValidSlice dst off len) then
        -1
    else
        let s = mux.Streams.[streamId]
        if not (isActiveState s.State) then
            -1
        elif len = 0 || s.RxCount = 0 then
            0
        else
            rxRead s dst off len

let hostShutdown (mux: VsockMux) (streamId: int) (flags: int) : bool =
    if not (isValidStreamId streamId) then
        false
    else
        let masked = flags &&& shutdownMask
        if masked = 0 then
            false
        else
            let s = mux.Streams.[streamId]
            match s.State with
            | Closed -> false
            | Connecting ->
                if enqueueHostCtrl mux s OP_RST 0u then
                    resetStreamSlot s
                    true
                else
                    false
            | Closing ->
                if enqueueHostCtrl mux s OP_RST 0u then
                    resetStreamSlot s
                    true
                else
                    false
            | Connected ->
                if enqueueHostCtrl mux s OP_SHUTDOWN (uint32 masked) then
                    if masked = shutdownMask then
                        s.State <- Closing
                    elif (masked &&& SHUTDOWN_RCV) <> 0 then
                        s.State <- ShutdownRcv
                    else
                        s.State <- ShutdownSend
                    true
                else
                    false
            | ShutdownRcv ->
                if enqueueHostCtrl mux s OP_SHUTDOWN (uint32 masked) then
                    if (masked &&& SHUTDOWN_SEND) <> 0 then
                        s.State <- Closing
                    true
                else
                    false
            | ShutdownSend ->
                if enqueueHostCtrl mux s OP_SHUTDOWN (uint32 masked) then
                    if (masked &&& SHUTDOWN_RCV) <> 0 then
                        s.State <- Closing
                    true
                else
                    false

let hostClose (mux: VsockMux) (streamId: int) : bool =
    if not (isValidStreamId streamId) then
        false
    else
        let s = mux.Streams.[streamId]
        match s.State with
        | Closed -> false
        | Connecting
        | Closing ->
            let ok = enqueueHostCtrl mux s OP_RST 0u
            resetStreamSlot s
            ok
        | Connected
        | ShutdownRcv
        | ShutdownSend ->
            if enqueueHostCtrl mux s OP_SHUTDOWN (uint32 shutdownMask) then
                s.State <- Closing
                true
            else
                false

let hostReset (mux: VsockMux) (streamId: int) : bool =
    if not (isValidStreamId streamId) then
        false
    else
        let s = mux.Streams.[streamId]
        match s.State with
        | Closed -> false
        | _ ->
            let ok = enqueueHostCtrl mux s OP_RST 0u
            resetStreamSlot s
            ok

let requestCredit (mux: VsockMux) (streamId: int) : bool =
    if not (isValidStreamId streamId) then
        false
    else
        let s = mux.Streams.[streamId]
        match s.State with
        | Connected
        | ShutdownRcv
        | ShutdownSend -> enqueueHostCtrl mux s OP_CREDIT_REQUEST 0u
        | _ -> false

// ============================================================================
// Outbound queue & credit updates
// ============================================================================

let nextTxPacket (mux: VsockMux) : VsockPacket option =
    if mux.TxCount = 0 then
        None
    else
        let pkt = mux.TxQueue.[mux.TxTail]
        mux.TxQueue.[mux.TxTail] <- None
        mux.TxTail <- (mux.TxTail + 1) % maxTxQueue
        mux.TxCount <- mux.TxCount - 1
        pkt

let pollCreditUpdate (mux: VsockMux) : int =
    let mutable sent = 0
    let mutable i = 0
    while i < maxStreams && mux.TxCount < maxTxQueue do
        let s = mux.Streams.[i]
        match s.State with
        | Connected
        | ShutdownSend ->
            if s.CreditUpdatePending || (s.FwdCnt - s.LastFwdCntSent) <> 0u then
                if enqueueHostCtrl mux s OP_CREDIT_UPDATE 0u then
                    sent <- sent + 1
        | _ -> ()
        i <- i + 1
    sent

// Instant teardown for VM stop / compartment revocation: wipes all stream
// state, zeroes RX buffers, drops pending TX frames, and clears allowlist.
let resetAll (mux: VsockMux) : unit =
    let mutable i = 0
    while i < maxStreams do
        resetStreamSlot mux.Streams.[i]
        i <- i + 1
    let mutable j = 0
    while j < maxListenPorts do
        mux.ListenPorts.[j] <- 0u
        j <- j + 1
    mux.ListenCount <- 0
    let mutable k = 0
    while k < maxTxQueue do
        mux.TxQueue.[k] <- None
        k <- k + 1
    mux.TxHead <- 0
    mux.TxTail <- 0
    mux.TxCount <- 0

#if HOST_TEST
// Host-test helper to position modular uint32 credit counters near wraparound
// without streaming 4 GiB through a unit test.
let seedStreamCredits
    (mux: VsockMux)
    (streamId: int)
    (txCnt: uint32)
    (rxCnt: uint32)
    (fwdCnt: uint32)
    (peerBufAlloc: uint32)
    (peerFwdCnt: uint32)
    : bool =
    if not (isValidStreamId streamId) then
        false
    else
        let s = mux.Streams.[streamId]
        if not (isActiveState s.State) then
            false
        else
            s.TxCnt <- txCnt
            s.RxCnt <- rxCnt
            s.FwdCnt <- fwdCnt
            s.LastFwdCntSent <- fwdCnt
            s.PeerBufAlloc <- peerBufAlloc
            s.PeerFwdCnt <- peerFwdCnt
            s.CreditUpdatePending <- false
            true
#endif

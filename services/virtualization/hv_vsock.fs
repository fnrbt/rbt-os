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

// ============================================================================
// RWL1 (Wayland transport, port 5000) and RCT1 (Portal/System Linux RPC,
// ports 5001/5002) host-side framing codecs, streaming decoders, and SHM pool
// tracker matching user/linux-guest/rbt_vsock_proto.h and
// rbt-composit/src/VsockWaylandTransport.fs.
//
// Zero module-level mutables; all state lives in Rwl1Session / Rct1Decoder.
// ============================================================================

let VSOCK_PORT_WAYLAND = 5000u
let VSOCK_PORT_PORTAL = 5001u
let VSOCK_PORT_SYSTEM_LINUX = 5002u

let RWL1_MAGIC = 0x52574C31u // "RWL1" uint32 LE
let RWL1_HEADER_SIZE = 12
let RWL1_MAX_PAYLOAD = 16777216 // 16 MiB
let RWL1_SHM_DATA_HDR_SIZE = 12
let RWL1_FRAME_WIRE = 1us
let RWL1_FRAME_SHM_CREATE = 2us
let RWL1_FRAME_SHM_DATA = 3us
let RWL1_FRAME_SHM_RESIZE = 4us
let RWL1_FRAME_SHM_CLOSE = 5us
let RWL1_DEFAULT_MAX_POOLS = 64

let RCT1_MAGIC = 0x52435431u // "RCT1" uint32 LE
let RCT1_HEADER_SIZE = 12
let RCT1_MAX_PAYLOAD = 1048576 // 1 MiB
let RCT1_PORTAL_FILE_OPEN = 0x0101us
let RCT1_PORTAL_FILE_SAVE = 0x0102us
let RCT1_PORTAL_OPEN_URI = 0x0103us
let RCT1_PORTAL_CLIPBOARD_GET = 0x0104us
let RCT1_PORTAL_CLIPBOARD_SET = 0x0105us
let RCT1_PORTAL_REGISTER_APP = 0x0106us
let RCT1_PORTAL_UNREGISTER_APP = 0x0107us
let RCT1_PORTAL_LAUNCH_APP = 0x0108us
let RCT1_PORTAL_LIST_APPS = 0x0109us
let RCT1_PORTAL_REVOKE_GRANT = 0x010Aus
let RCT1_SYSTEM_LINUX_REQUEST = 0x0201us
let RCT1_INSTALL_PROGRESS = 0x0202us
let RCT1_RESP_OK = 0x8001us
let RCT1_RESP_ERR = 0x8002us
let CLIPBOARD_MAX_BYTES = 262144 // 256 KiB

let asciiToBytes (s: string) : byte[] =
    let out = Array.zeroCreate<byte> s.Length
    let mutable i = 0
    while i < s.Length do
        out.[i] <- byte (int s.[i] &&& 0xFF)
        i <- i + 1
    out

let bytesToAsciiChecked (buf: byte[]) (allowWs: bool) : Result<string, string> =
    let n = buf.Length
    let chars = Array.zeroCreate<char> n
    let mutable i = 0
    let mutable ok = true
    while ok && i < n do
        let b = int buf.[i] &&& 0xFF
        if b = 0 || b = 0x7F || b >= 0x80 then
            ok <- false
        elif b < 0x20 then
            if allowWs && (b = 9 || b = 10 || b = 13) then
                chars.[i] <- char b
            else
                ok <- false
        else
            chars.[i] <- char b
        i <- i + 1
    if ok then Ok (System.String(chars))
    else Error "invalid_ascii"

let private decU64 (v: uint64) : string =
    if v = 0UL then "0"
    else
        let digits = Array.zeroCreate<char> 24
        let mutable n = v
        let mutable c = 0
        while n > 0UL do
            digits.[c] <- char (48 + int (n % 10UL))
            c <- c + 1
            n <- n / 10UL
        let out = Array.zeroCreate<char> c
        let mutable i = 0
        while i < c do
            out.[i] <- digits.[c - 1 - i]
            i <- i + 1
        System.String(out)

let private hexRgb6 (v: uint32) : string =
    let masked = v &&& 0xFFFFFFu
    let chars = Array.zeroCreate<char> 8
    chars.[0] <- '0'
    chars.[1] <- 'x'
    let mutable i = 0
    while i < 6 do
        let nib = int ((masked >>> (20 - i * 4)) &&& 0xFu)
        chars.[2 + i] <- if nib < 10 then char (48 + nib) else char (87 + nib)
        i <- i + 1
    System.String(chars)

// ============================================================================
// RWL1 types, encoders, streaming decoder, and SHM pool session
// ============================================================================

type Rwl1Frame =
    | Rwl1Wire of byte[]
    | Rwl1ShmCreate of poolId: uint32 * size: uint32
    | Rwl1ShmData of poolId: uint32 * offset: uint32 * data: byte[]
    | Rwl1ShmResize of poolId: uint32 * newSize: uint32
    | Rwl1ShmClose of poolId: uint32

type Rwl1Error =
    | Rwl1BadMagic of uint32
    | Rwl1UnknownType of uint16
    | Rwl1NonZeroFlags of uint16
    | Rwl1PayloadTooLarge of uint32
    | Rwl1InvalidLength of uint16 * int
    | Rwl1InvalidPoolId
    | Rwl1PoolExists of uint32
    | Rwl1PoolNotFound of uint32
    | Rwl1PoolTableFull
    | Rwl1PoolSizeExceeded
    | Rwl1TotalBytesExceeded
    | Rwl1PoolOutOfBounds
    | Rwl1Poisoned

type Rwl1Marking =
    { Label: string
      AccentRgb: uint32
      ForceSsd: bool }

type Rwl1CommitEvent =
    { Marking: Rwl1Marking
      CommitSeq: int
      ActivePools: int
      TotalPoolBytes: uint64
      LastPoolId: uint32
      WireBytes: uint64
      SurfaceCommits: int }

type Rwl1PoolSlot =
    { mutable InUse: bool
      mutable PoolId: uint32
      mutable Size: uint32
      mutable Bytes: byte[] }

type Rwl1Session =
    { Marking: Rwl1Marking
      MaxPools: int
      MaxPoolBytes: uint64
      MaxTotalBytes: uint64
      StoreBytes: bool
      MaxFrameBytes: int
      mutable Buf: byte[]
      mutable BufLen: int
      mutable Poison: Rwl1Error option
      Pools: Rwl1PoolSlot[]
      mutable ActivePools: int
      mutable TotalPoolBytes: uint64
      mutable LastPoolId: uint32
      mutable WireFrames: int
      mutable WireBytes: uint64
      mutable SurfaceCommits: int
      mutable ShmOps: int
      mutable CommitSeq: int
      mutable LastCommit: Rwl1CommitEvent option
      mutable OnCommit: Rwl1CommitEvent -> unit }

let rwl1ErrorText (err: Rwl1Error) : string =
    match err with
    | Rwl1BadMagic _ -> "bad_magic"
    | Rwl1UnknownType _ -> "unknown_frame_type"
    | Rwl1NonZeroFlags _ -> "non_zero_flags"
    | Rwl1PayloadTooLarge _ -> "payload_too_large"
    | Rwl1InvalidLength _ -> "invalid_payload_len"
    | Rwl1InvalidPoolId -> "invalid_pool_id"
    | Rwl1PoolExists _ -> "pool_already_exists"
    | Rwl1PoolNotFound _ -> "pool_not_found"
    | Rwl1PoolTableFull -> "pool_table_full"
    | Rwl1PoolSizeExceeded -> "pool_size_exceeded"
    | Rwl1TotalBytesExceeded -> "total_bytes_exceeded"
    | Rwl1PoolOutOfBounds -> "pool_out_of_bounds"
    | Rwl1Poisoned -> "decoder_poisoned"

let private writeRwl1Header (dst: byte[]) (frameType: uint16) (payloadLen: uint32) : unit =
    writeU32Le dst 0 RWL1_MAGIC
    writeU16Le dst 4 frameType
    writeU16Le dst 6 0us
    writeU32Le dst 8 payloadLen

let encodeRwl1Wire (data: byte[]) : byte[] option =
    if data.Length > RWL1_MAX_PAYLOAD then None
    else
        let out = Array.zeroCreate<byte> (RWL1_HEADER_SIZE + data.Length)
        writeRwl1Header out RWL1_FRAME_WIRE (uint32 data.Length)
        if data.Length > 0 then copyBytes data 0 out RWL1_HEADER_SIZE data.Length
        Some out

let encodeRwl1ShmCreate (poolId: uint32) (size: uint32) : byte[] option =
    if poolId = 0u then None
    else
        let out = Array.zeroCreate<byte> (RWL1_HEADER_SIZE + 8)
        writeRwl1Header out RWL1_FRAME_SHM_CREATE 8u
        writeU32Le out RWL1_HEADER_SIZE poolId
        writeU32Le out (RWL1_HEADER_SIZE + 4) size
        Some out

let encodeRwl1ShmData (poolId: uint32) (offset: uint32) (data: byte[]) : byte[] option =
    if poolId = 0u || data.Length > RWL1_MAX_PAYLOAD - RWL1_SHM_DATA_HDR_SIZE then None
    else
        let payloadLen = RWL1_SHM_DATA_HDR_SIZE + data.Length
        let out = Array.zeroCreate<byte> (RWL1_HEADER_SIZE + payloadLen)
        writeRwl1Header out RWL1_FRAME_SHM_DATA (uint32 payloadLen)
        writeU32Le out RWL1_HEADER_SIZE poolId
        writeU32Le out (RWL1_HEADER_SIZE + 4) offset
        writeU32Le out (RWL1_HEADER_SIZE + 8) (uint32 data.Length)
        if data.Length > 0 then copyBytes data 0 out (RWL1_HEADER_SIZE + RWL1_SHM_DATA_HDR_SIZE) data.Length
        Some out

let encodeRwl1ShmResize (poolId: uint32) (newSize: uint32) : byte[] option =
    if poolId = 0u then None
    else
        let out = Array.zeroCreate<byte> (RWL1_HEADER_SIZE + 8)
        writeRwl1Header out RWL1_FRAME_SHM_RESIZE 8u
        writeU32Le out RWL1_HEADER_SIZE poolId
        writeU32Le out (RWL1_HEADER_SIZE + 4) newSize
        Some out

let encodeRwl1ShmClose (poolId: uint32) : byte[] option =
    if poolId = 0u then None
    else
        let out = Array.zeroCreate<byte> (RWL1_HEADER_SIZE + 4)
        writeRwl1Header out RWL1_FRAME_SHM_CLOSE 4u
        writeU32Le out RWL1_HEADER_SIZE poolId
        Some out

let createRwl1Session
    (marking: Rwl1Marking)
    (maxPools: int)
    (maxPoolBytes: uint64)
    (maxTotalBytes: uint64)
    (storeBytes: bool)
    (maxFrameBytes: int)
    : Rwl1Session =
    let cap = if maxPools < 0 then 0 else maxPools
    let frameCap = if maxFrameBytes < RWL1_HEADER_SIZE then RWL1_HEADER_SIZE else maxFrameBytes
    let pools = Array.zeroCreate<Rwl1PoolSlot> cap
    let mutable i = 0
    while i < cap do
        pools.[i] <- { InUse = false; PoolId = 0u; Size = 0u; Bytes = Array.zeroCreate<byte> 0 }
        i <- i + 1
    { Marking = marking
      MaxPools = cap
      MaxPoolBytes = maxPoolBytes
      MaxTotalBytes = maxTotalBytes
      StoreBytes = storeBytes
      MaxFrameBytes = frameCap
      Buf = Array.zeroCreate<byte> (if frameCap < 256 then frameCap else 256)
      BufLen = 0
      Poison = None
      Pools = pools
      ActivePools = 0
      TotalPoolBytes = 0UL
      LastPoolId = 0u
      WireFrames = 0
      WireBytes = 0UL
      SurfaceCommits = 0
      ShmOps = 0
      CommitSeq = 0
      LastCommit = None
      OnCommit = ignore }

let resetRwl1Session (s: Rwl1Session) : unit =
    let mutable i = 0
    while i < s.Pools.Length do
        let p = s.Pools.[i]
        p.InUse <- false
        p.PoolId <- 0u
        p.Size <- 0u
        p.Bytes <- Array.zeroCreate<byte> 0
        i <- i + 1
    s.BufLen <- 0
    s.Poison <- None
    s.ActivePools <- 0
    s.TotalPoolBytes <- 0UL
    s.LastPoolId <- 0u
    s.WireFrames <- 0
    s.WireBytes <- 0UL
    s.SurfaceCommits <- 0
    s.ShmOps <- 0
    s.CommitSeq <- 0
    s.LastCommit <- None

let private rwl1FindPool (s: Rwl1Session) (poolId: uint32) : int =
    let mutable found = -1
    let mutable i = 0
    while i < s.Pools.Length && found < 0 do
        if s.Pools.[i].InUse && s.Pools.[i].PoolId = poolId then found <- i
        i <- i + 1
    found

let private rwl1FindFreePool (s: Rwl1Session) : int =
    let mutable found = -1
    let mutable i = 0
    while i < s.Pools.Length && found < 0 do
        if not s.Pools.[i].InUse then found <- i
        i <- i + 1
    found

// Borrowed until the next feed or reset. Callers retaining bytes need a snapshot.
let rwl1BorrowPoolBytes (s: Rwl1Session) (poolId: uint32) : byte[] option =
    let idx = rwl1FindPool s poolId
    if idx < 0 then None
    elif not s.StoreBytes then None
    else Some s.Pools.[idx].Bytes

let rwl1GetPoolBytes (s: Rwl1Session) (poolId: uint32) : byte[] option =
    match rwl1BorrowPoolBytes s poolId with
    | None -> None
    | Some src ->
        let out = Array.zeroCreate<byte> src.Length
        if src.Length > 0 then copyBytes src 0 out 0 src.Length
        Some out

let rwl1GetPoolSize (s: Rwl1Session) (poolId: uint32) : uint32 option =
    let idx = rwl1FindPool s poolId
    if idx < 0 then None
    else Some s.Pools.[idx].Size

let private rwl1EmitCommit (s: Rwl1Session) : unit =
    s.CommitSeq <- s.CommitSeq + 1
    let ev : Rwl1CommitEvent =
        { Marking = s.Marking
          CommitSeq = s.CommitSeq
          ActivePools = s.ActivePools
          TotalPoolBytes = s.TotalPoolBytes
          LastPoolId = s.LastPoolId
          WireBytes = s.WireBytes
          SurfaceCommits = s.SurfaceCommits }
    s.LastCommit <- Some ev
    s.OnCommit ev

let private rwl1ApplyFrame (s: Rwl1Session) (frame: Rwl1Frame) : Rwl1Error option =
    match frame with
    | Rwl1Wire data ->
        s.WireFrames <- s.WireFrames + 1
        s.WireBytes <- s.WireBytes + uint64 data.Length
        let commits = WaylandWire.countSurfaceCommits data
        if commits > 0 then
            s.SurfaceCommits <- s.SurfaceCommits + commits
            rwl1EmitCommit s
        None
    | Rwl1ShmCreate (poolId, size) ->
        if poolId = 0u then Some Rwl1InvalidPoolId
        elif size = 0u || uint64 size > s.MaxPoolBytes then Some Rwl1PoolSizeExceeded
        elif rwl1FindPool s poolId >= 0 then Some (Rwl1PoolExists poolId)
        else
            let idx = rwl1FindFreePool s
            if idx < 0 then Some Rwl1PoolTableFull
            elif uint64 size > s.MaxTotalBytes - s.TotalPoolBytes then Some Rwl1TotalBytesExceeded
            else
                let slot = s.Pools.[idx]
                slot.InUse <- true
                slot.PoolId <- poolId
                slot.Size <- size
                slot.Bytes <- if s.StoreBytes then Array.zeroCreate<byte> (int size) else Array.zeroCreate<byte> 0
                s.ActivePools <- s.ActivePools + 1
                s.TotalPoolBytes <- s.TotalPoolBytes + uint64 size
                s.LastPoolId <- poolId
                s.ShmOps <- s.ShmOps + 1
                None
    | Rwl1ShmData (poolId, offset, data) ->
        if poolId = 0u then Some Rwl1InvalidPoolId
        else
            let idx = rwl1FindPool s poolId
            if idx < 0 then Some (Rwl1PoolNotFound poolId)
            else
                let slot = s.Pools.[idx]
                let cap = uint64 slot.Size
                let offU = uint64 offset
                let lenU = uint64 data.Length
                if offU > cap || lenU > cap - offU then Some Rwl1PoolOutOfBounds
                else
                    if s.StoreBytes && data.Length > 0 then
                        copyBytes data 0 slot.Bytes (int offset) data.Length
                    s.LastPoolId <- poolId
                    s.ShmOps <- s.ShmOps + 1
                    None
    | Rwl1ShmResize (poolId, newSize) ->
        if poolId = 0u then Some Rwl1InvalidPoolId
        elif newSize = 0u || uint64 newSize > s.MaxPoolBytes then Some Rwl1PoolSizeExceeded
        else
            let idx = rwl1FindPool s poolId
            if idx < 0 then Some (Rwl1PoolNotFound poolId)
            else
                let slot = s.Pools.[idx]
                let oldBytes = uint64 slot.Size
                let newBytes = uint64 newSize
                let baseTotal = s.TotalPoolBytes - oldBytes
                if newBytes > s.MaxTotalBytes - baseTotal then Some Rwl1TotalBytesExceeded
                else
                    if s.StoreBytes then
                        let grown = Array.zeroCreate<byte> (int newSize)
                        let copyLen = if slot.Bytes.Length < grown.Length then slot.Bytes.Length else grown.Length
                        if copyLen > 0 then copyBytes slot.Bytes 0 grown 0 copyLen
                        slot.Bytes <- grown
                    slot.Size <- newSize
                    s.TotalPoolBytes <- baseTotal + newBytes
                    s.LastPoolId <- poolId
                    s.ShmOps <- s.ShmOps + 1
                    None
    | Rwl1ShmClose poolId ->
        if poolId = 0u then Some Rwl1InvalidPoolId
        else
            let idx = rwl1FindPool s poolId
            if idx < 0 then Some (Rwl1PoolNotFound poolId)
            else
                let slot = s.Pools.[idx]
                s.TotalPoolBytes <- s.TotalPoolBytes - uint64 slot.Size
                slot.InUse <- false
                slot.PoolId <- 0u
                slot.Size <- 0u
                slot.Bytes <- Array.zeroCreate<byte> 0
                s.ActivePools <- s.ActivePools - 1
                s.ShmOps <- s.ShmOps + 1
                None

let private rwl1EnsureCap (s: Rwl1Session) (extra: int) : bool =
    if extra > s.MaxFrameBytes - s.BufLen then false
    else
        let needed = s.BufLen + extra
        if needed > s.Buf.Length then
            let mutable nextLen = s.Buf.Length
            if nextLen < 256 then nextLen <- 256
            while nextLen < needed do
                let doubled = nextLen * 2
                nextLen <- if doubled > nextLen && doubled <= s.MaxFrameBytes then doubled else s.MaxFrameBytes
            let grown = Array.zeroCreate<byte> nextLen
            if s.BufLen > 0 then copyBytes s.Buf 0 grown 0 s.BufLen
            s.Buf <- grown
        true

type Rwl1FeedOutcome =
    | Rwl1FeedOk
    | Rwl1FeedFailed of Rwl1Error // Stream error; the session is poisoned.
    | Rwl1FeedRejected of string // Reason returned by the dispatch callback.

let private rwl1Poison (s: Rwl1Session) (err: Rwl1Error) : Rwl1FeedOutcome =
    s.Poison <- Some err
    s.BufLen <- 0
    Rwl1FeedFailed err

let private rwl1ValidateHeader (buf: byte[]) (off: int) (maxFrameBytes: int) : Result<struct (uint16 * int), Rwl1Error> =
    let magic = readU32Le buf off
    if magic <> RWL1_MAGIC then Error (Rwl1BadMagic magic)
    else
        let ft = readU16Le buf (off + 4)
        let flags = readU16Le buf (off + 6)
        let plen = readU32Le buf (off + 8)
        if flags <> 0us then Error (Rwl1NonZeroFlags flags)
        elif uint64 plen > uint64 RWL1_MAX_PAYLOAD || uint64 plen > uint64 (maxFrameBytes - RWL1_HEADER_SIZE) then
            Error (Rwl1PayloadTooLarge plen)
        else
            let len = int plen
            if ft = RWL1_FRAME_WIRE then Ok (struct (ft, len))
            elif ft = RWL1_FRAME_SHM_CREATE then
                if len = 8 then Ok (struct (ft, len)) else Error (Rwl1InvalidLength (ft, len))
            elif ft = RWL1_FRAME_SHM_DATA then
                if len >= RWL1_SHM_DATA_HDR_SIZE then Ok (struct (ft, len)) else Error (Rwl1InvalidLength (ft, len))
            elif ft = RWL1_FRAME_SHM_RESIZE then
                if len = 8 then Ok (struct (ft, len)) else Error (Rwl1InvalidLength (ft, len))
            elif ft = RWL1_FRAME_SHM_CLOSE then
                if len = 4 then Ok (struct (ft, len)) else Error (Rwl1InvalidLength (ft, len))
            else Error (Rwl1UnknownType ft)

let private rwl1DecodePayload (buf: byte[]) (poff: int) (ft: uint16) (plen: int) : Result<Rwl1Frame, Rwl1Error> =
    if ft = RWL1_FRAME_WIRE then
        let data = Array.zeroCreate<byte> plen
        if plen > 0 then copyBytes buf poff data 0 plen
        Ok (Rwl1Wire data)
    elif ft = RWL1_FRAME_SHM_CREATE then
        let pid = readU32Le buf poff
        let sz = readU32Le buf (poff + 4)
        if pid = 0u then Error Rwl1InvalidPoolId
        else Ok (Rwl1ShmCreate (pid, sz))
    elif ft = RWL1_FRAME_SHM_DATA then
        let pid = readU32Le buf poff
        let offset = readU32Le buf (poff + 4)
        let dlen = readU32Le buf (poff + 8)
        let avail = plen - RWL1_SHM_DATA_HDR_SIZE
        if pid = 0u then Error Rwl1InvalidPoolId
        elif uint64 dlen <> uint64 avail then Error (Rwl1InvalidLength (ft, plen))
        else
            let data = Array.zeroCreate<byte> avail
            if avail > 0 then copyBytes buf (poff + RWL1_SHM_DATA_HDR_SIZE) data 0 avail
            Ok (Rwl1ShmData (pid, offset, data))
    elif ft = RWL1_FRAME_SHM_RESIZE then
        let pid = readU32Le buf poff
        let sz = readU32Le buf (poff + 4)
        if pid = 0u then Error Rwl1InvalidPoolId
        else Ok (Rwl1ShmResize (pid, sz))
    elif ft = RWL1_FRAME_SHM_CLOSE then
        let pid = readU32Le buf poff
        if pid = 0u then Error Rwl1InvalidPoolId
        else Ok (Rwl1ShmClose pid)
    else Error (Rwl1UnknownType ft)

// Direct zero-copy apply of RWL1_FRAME_SHM_DATA straight from the framing buffer into
// slot.Bytes without allocating an intermediate payload byte[] (eliminates 1-2 full-frame copies).
let private rwl1ApplyShmDataDirect
    (s: Rwl1Session)
    (buf: byte[])
    (poff: int)
    (plen: int)
    : Result<struct (uint32 * uint32), Rwl1Error> =
    let pid = readU32Le buf poff
    let offset = readU32Le buf (poff + 4)
    let dlen = readU32Le buf (poff + 8)
    let avail = plen - RWL1_SHM_DATA_HDR_SIZE
    if pid = 0u then Error Rwl1InvalidPoolId
    elif uint64 dlen <> uint64 avail then Error (Rwl1InvalidLength (RWL1_FRAME_SHM_DATA, plen))
    else
        let idx = rwl1FindPool s pid
        if idx < 0 then Error (Rwl1PoolNotFound pid)
        else
            let slot = s.Pools.[idx]
            let cap = uint64 slot.Size
            let offU = uint64 offset
            let lenU = uint64 avail
            if offU > cap || lenU > cap - offU then Error Rwl1PoolOutOfBounds
            else
                if s.StoreBytes && avail > 0 then
                    copyBytes buf (poff + RWL1_SHM_DATA_HDR_SIZE) slot.Bytes (int offset) avail
                s.LastPoolId <- pid
                s.ShmOps <- s.ShmOps + 1
                Ok (struct (pid, offset))

// Dispatches each validated and applied frame before any later frame is applied,
// so pool bytes borrowed inside dispatch reflect exactly that stream position.
// After a rejection the remaining complete frames of the batch are skipped
// unapplied; a partial tail is kept so framing stays aligned. dispatch must not
// feed or reset the same session.
let rwl1FeedOrdered
    (s: Rwl1Session)
    (chunk: byte[])
    (off: int)
    (len: int)
    (dispatch: Rwl1Frame -> Result<unit, string>)
    : Rwl1FeedOutcome =
    match s.Poison with
    | Some err -> Rwl1FeedFailed err
    | None ->
        if not (isValidSlice chunk off len) then rwl1Poison s (Rwl1InvalidLength (0us, len))
        else
            // Fast path: when no partial frame is buffered in s.Buf, parse directly out of
            // `chunk` so RWL1_FRAME_SHM_DATA copies straight from `chunk` -> `slot.Bytes`
            // (1 single copy instead of chunk -> s.Buf -> temp byte[] -> slot.Bytes!).
            let direct = s.BufLen = 0
            if not direct && len > 0 && not (rwl1EnsureCap s len) then
                rwl1Poison s (Rwl1PayloadTooLarge (uint32 len))
            else
                let buf, startPos, total =
                    if direct then
                        chunk, off, off + len
                    else
                        if len > 0 then
                            copyBytes chunk off s.Buf s.BufLen len
                            s.BufLen <- s.BufLen + len
                        s.Buf, 0, s.BufLen
                let mutable pos = startPos
                let mutable errOpt : Rwl1Error option = None
                let mutable rejected : string option = None
                let mutable go = true
                let emptyBytes = Array.zeroCreate<byte> 0
                while go && total - pos >= RWL1_HEADER_SIZE do
                    match rwl1ValidateHeader buf pos s.MaxFrameBytes with
                    | Error e ->
                        errOpt <- Some e
                        go <- false
                    | Ok (struct (ft, plen)) ->
                        let frameBytes = RWL1_HEADER_SIZE + plen
                        if total - pos < frameBytes then
                            go <- false
                        elif rejected.IsSome then
                            pos <- pos + frameBytes
                        elif ft = RWL1_FRAME_SHM_DATA then
                            match rwl1ApplyShmDataDirect s buf (pos + RWL1_HEADER_SIZE) plen with
                            | Error e ->
                                errOpt <- Some e
                                go <- false
                            | Ok (struct (pid, offset)) ->
                                pos <- pos + frameBytes
                                match dispatch (Rwl1ShmData (pid, offset, emptyBytes)) with
                                | Ok () -> ()
                                | Error reason -> rejected <- Some reason
                        else
                            match rwl1DecodePayload buf (pos + RWL1_HEADER_SIZE) ft plen with
                            | Error e ->
                                errOpt <- Some e
                                go <- false
                            | Ok frame ->
                                match rwl1ApplyFrame s frame with
                                | Some e ->
                                    errOpt <- Some e
                                    go <- false
                                | None ->
                                    pos <- pos + frameBytes
                                    match dispatch frame with
                                    | Ok () -> ()
                                    | Error reason -> rejected <- Some reason
                let outcome =
                    match errOpt with
                    | Some e -> rwl1Poison s e
                    | None ->
                        let rem = total - pos
                        if direct then
                            if rem > 0 then
                                if not (rwl1EnsureCap s rem) then
                                    rwl1Poison s (Rwl1PayloadTooLarge (uint32 rem))
                                else
                                    copyBytes chunk pos s.Buf 0 rem
                                    s.BufLen <- rem
                                    Rwl1FeedOk
                            else
                                s.BufLen <- 0
                                Rwl1FeedOk
                        else
                            if pos > 0 && rem > 0 then
                                copyBytes buf pos buf 0 rem
                            s.BufLen <- rem
                            Rwl1FeedOk
                // A rejection always precedes any framing error found while skipping.
                match rejected with
                | Some reason -> Rwl1FeedRejected reason
                | None -> outcome

type private Rwl1Collector =
    { mutable Collected: Rwl1Frame[]
      mutable CollectedCount: int }

let private rwl1Collect (c: Rwl1Collector) (frame: Rwl1Frame) : Result<unit, string> =
    let cap = c.Collected.Length
    if c.CollectedCount >= cap then
        let grown = Array.zeroCreate<Rwl1Frame> (cap * 2)
        let mutable k = 0
        while k < cap do
            grown.[k] <- c.Collected.[k]
            k <- k + 1
        c.Collected <- grown
    c.Collected.[c.CollectedCount] <- frame
    c.CollectedCount <- c.CollectedCount + 1
    Ok ()

// Collecting form for callers that do not read pool bytes per frame: every
// mutation in the chunk has been applied by the time this returns.
let rwl1Feed (s: Rwl1Session) (chunk: byte[]) (off: int) (len: int) : Result<Rwl1Frame[], Rwl1Error> =
    let c : Rwl1Collector = { Collected = Array.zeroCreate<Rwl1Frame> 8; CollectedCount = 0 }
    match rwl1FeedOrdered s chunk off len (fun frame -> rwl1Collect c frame) with
    | Rwl1FeedFailed e -> Error e
    | Rwl1FeedRejected _ -> Error Rwl1Poisoned // Unreachable: rwl1Collect never rejects.
    | Rwl1FeedOk ->
        Ok (if c.CollectedCount = c.Collected.Length then c.Collected
            else Array.sub c.Collected 0 c.CollectedCount)

let rwl1FormatTelemetry (s: Rwl1Session) : string =
    let ssd = if s.Marking.ForceSsd then "1" else "0"
    "label=" + s.Marking.Label
    + " accent=" + hexRgb6 s.Marking.AccentRgb
    + " ssd=" + ssd
    + " pools=" + decU64 (uint64 s.ActivePools)
    + " poolBytes=" + decU64 s.TotalPoolBytes
    + " wireFrames=" + decU64 (uint64 s.WireFrames)
    + " wireBytes=" + decU64 s.WireBytes
    + " commits=" + decU64 (uint64 s.SurfaceCommits)

// ============================================================================
// RCT1 framing codec, streaming decoder, and strict flat JSON helper
// ============================================================================

type Rct1Frame =
    { MsgType: uint16
      Payload: byte[] }

type Rct1Decoder =
    { MaxPayload: int
      mutable Buf: byte[]
      mutable BufLen: int
      mutable Poison: string option }

let isValidRct1MsgType (t: uint16) : bool =
    t = RCT1_PORTAL_FILE_OPEN
    || t = RCT1_PORTAL_FILE_SAVE
    || t = RCT1_PORTAL_OPEN_URI
    || t = RCT1_PORTAL_CLIPBOARD_GET
    || t = RCT1_PORTAL_CLIPBOARD_SET
    || t = RCT1_PORTAL_REGISTER_APP
    || t = RCT1_PORTAL_UNREGISTER_APP
    || t = RCT1_PORTAL_LAUNCH_APP
    || t = RCT1_PORTAL_LIST_APPS
    || t = RCT1_PORTAL_REVOKE_GRANT
    || t = RCT1_SYSTEM_LINUX_REQUEST
    || t = RCT1_INSTALL_PROGRESS
    || t = RCT1_RESP_OK
    || t = RCT1_RESP_ERR

let rct1JsonEscape (s: string) : string =
    let n = s.Length
    let mutable out = ""
    let mutable i = 0
    while i < n do
        let ch = s.[i]
        let c = int ch
        if ch = '"' then out <- out + "\\\""
        elif ch = '\\' then out <- out + "\\\\"
        elif ch = '\n' then out <- out + "\\n"
        elif ch = '\r' then out <- out + "\\r"
        elif ch = '\t' then out <- out + "\\t"
        elif c < 0x20 || c = 0x7F then out <- out + "?"
        else out <- out + string ch
        i <- i + 1
    out

let rct1Encode (msgType: uint16) (payload: byte[]) : byte[] option =
    if not (isValidRct1MsgType msgType) || payload.Length > RCT1_MAX_PAYLOAD then None
    else
        let out = Array.zeroCreate<byte> (RCT1_HEADER_SIZE + payload.Length)
        writeU32Le out 0 RCT1_MAGIC
        writeU16Le out 4 msgType
        writeU16Le out 6 0us
        writeU32Le out 8 (uint32 payload.Length)
        if payload.Length > 0 then copyBytes payload 0 out RCT1_HEADER_SIZE payload.Length
        Some out

let rct1EncodeText (msgType: uint16) (text: string) : byte[] option =
    rct1Encode msgType (asciiToBytes text)

let rct1EncodeOk (jsonBody: string) : byte[] option =
    rct1EncodeText RCT1_RESP_OK jsonBody

let rct1EncodeErr (reason: string) : byte[] option =
    rct1EncodeText RCT1_RESP_ERR ("{\"error\":\"" + rct1JsonEscape reason + "\"}")

let createRct1Decoder (maxPayload: int) : Rct1Decoder =
    let cap = if maxPayload <= 0 then 1024 elif maxPayload > RCT1_MAX_PAYLOAD then RCT1_MAX_PAYLOAD else maxPayload
    { MaxPayload = cap
      Buf = Array.zeroCreate<byte> (if cap < 256 then cap + RCT1_HEADER_SIZE else 256)
      BufLen = 0
      Poison = None }

let resetRct1Decoder (d: Rct1Decoder) : unit =
    d.BufLen <- 0
    d.Poison <- None

let private rct1EnsureCap (d: Rct1Decoder) (extra: int) : bool =
    let limit = RCT1_HEADER_SIZE + d.MaxPayload
    if extra > limit - d.BufLen then false
    else
        let needed = d.BufLen + extra
        if needed > d.Buf.Length then
            let mutable nextLen = d.Buf.Length
            if nextLen < 256 then nextLen <- 256
            while nextLen < needed do
                let doubled = nextLen * 2
                nextLen <- if doubled > nextLen && doubled <= limit then doubled else limit
            let grown = Array.zeroCreate<byte> nextLen
            if d.BufLen > 0 then copyBytes d.Buf 0 grown 0 d.BufLen
            d.Buf <- grown
        true

let rct1Feed (d: Rct1Decoder) (chunk: byte[]) (off: int) (len: int) : Result<Rct1Frame[], string> =
    match d.Poison with
    | Some err -> Error err
    | None ->
        if not (isValidSlice chunk off len) then
            d.Poison <- Some "invalid_slice"
            d.BufLen <- 0
            Error "invalid_slice"
        elif len > 0 && not (rct1EnsureCap d len) then
            d.Poison <- Some "frame_too_large"
            d.BufLen <- 0
            Error "frame_too_large"
        else
            if len > 0 then
                copyBytes chunk off d.Buf d.BufLen len
                d.BufLen <- d.BufLen + len
            let buf = d.Buf
            let total = d.BufLen
            let mutable pos = 0
            let mutable cap = 4
            let mutable out = Array.zeroCreate<Rct1Frame> cap
            let mutable outCount = 0
            let mutable errOpt : string option = None
            let mutable go = true
            while go && total - pos >= RCT1_HEADER_SIZE do
                let magic = readU32Le buf pos
                let msgType = readU16Le buf (pos + 4)
                let flags = readU16Le buf (pos + 6)
                let plen = readU32Le buf (pos + 8)
                if magic <> RCT1_MAGIC then
                    errOpt <- Some "bad_magic"
                    go <- false
                elif not (isValidRct1MsgType msgType) then
                    errOpt <- Some "bad_msg_type"
                    go <- false
                elif flags <> 0us then
                    errOpt <- Some "bad_flags"
                    go <- false
                elif uint64 plen > uint64 d.MaxPayload then
                    errOpt <- Some "payload_too_large"
                    go <- false
                else
                    let pLenI = int plen
                    let frameBytes = RCT1_HEADER_SIZE + pLenI
                    if total - pos < frameBytes then
                        go <- false
                    else
                        let payload = Array.zeroCreate<byte> pLenI
                        if pLenI > 0 then copyBytes buf (pos + RCT1_HEADER_SIZE) payload 0 pLenI
                        if outCount >= cap then
                            let nextCap = cap * 2
                            let grown = Array.zeroCreate<Rct1Frame> nextCap
                            let mutable k = 0
                            while k < outCount do
                                grown.[k] <- out.[k]
                                k <- k + 1
                            out <- grown
                            cap <- nextCap
                        out.[outCount] <- { MsgType = msgType; Payload = payload }
                        outCount <- outCount + 1
                        pos <- pos + frameBytes
            match errOpt with
            | Some e ->
                d.Poison <- Some e
                d.BufLen <- 0
                Error e
            | None ->
                let rem = total - pos
                if pos > 0 && rem > 0 then copyBytes buf pos buf 0 rem
                d.BufLen <- rem
                Ok (if outCount = out.Length then out else Array.sub out 0 outCount)

let private jsonSkipWsClean (buf: byte[]) (pos: int) (endPos: int) : int =
    let mutable p = pos
    let mutable go = true
    while go && p < endPos do
        let b = int buf.[p] &&& 0xFF
        if b = 32 || b = 9 || b = 13 || b = 10 then p <- p + 1
        else go <- false
    p

let private jsonParseString (buf: byte[]) (pos: int) (endPos: int) (allowWsEsc: bool) : Result<struct (string * int), string> =
    if pos >= endPos || buf.[pos] <> 34uy then Error "expected_string"
    else
        let mutable p = pos + 1
        let chars = Array.zeroCreate<char> (endPos - p)
        let mutable len = 0
        let mutable doneOk = false
        let mutable err = ""
        while not doneOk && err.Length = 0 && p < endPos do
            let b = int buf.[p] &&& 0xFF
            p <- p + 1
            if b = 34 then
                doneOk <- true
            elif b < 0x20 || b = 0x7F || b >= 0x80 then
                err <- "invalid_string_char"
            elif b = 92 then // backslash
                if p >= endPos then
                    err <- "truncated_escape"
                else
                    let esc = int buf.[p] &&& 0xFF
                    p <- p + 1
                    if esc = 34 then chars.[len] <- '"'; len <- len + 1
                    elif esc = 92 then chars.[len] <- '\\'; len <- len + 1
                    elif esc = 47 then chars.[len] <- '/'; len <- len + 1
                    elif esc = 110 && allowWsEsc then chars.[len] <- '\n'; len <- len + 1
                    elif esc = 114 && allowWsEsc then chars.[len] <- '\r'; len <- len + 1
                    elif esc = 116 && allowWsEsc then chars.[len] <- '\t'; len <- len + 1
                    else err <- "invalid_escape"
            else
                chars.[len] <- char b
                len <- len + 1
        if err.Length > 0 then Error err
        elif not doneOk then Error "unterminated_string"
        else Ok (struct (System.String(Array.sub chars 0 len), p))

// Parse a strict flat JSON object of string key -> string value pairs.
// Rejects duplicate keys, non-objects, unescaped control chars, and trailing garbage.
let rct1ParseFlatStringJson (payload: byte[]) (allowWsEsc: bool) : Result<(string * string)[], string> =
    let endPos = payload.Length
    if endPos = 0 then Error "empty_json"
    else
        let mutable p = jsonSkipWsClean payload 0 endPos
        if p >= endPos || payload.[p] <> 123uy then Error "expected_object"
        else
            p <- jsonSkipWsClean payload (p + 1) endPos
            if p < endPos && payload.[p] = 125uy then
                let tail = jsonSkipWsClean payload (p + 1) endPos
                if tail = endPos then Ok (Array.zeroCreate<string * string> 0)
                else Error "trailing_bytes"
            else
                let mutable cap = 8
                let mutable out = Array.zeroCreate<string * string> cap
                let mutable count = 0
                let mutable first = true
                let mutable doneOk = false
                let mutable err = ""
                while not doneOk && err.Length = 0 && p < endPos do
                    if not first then
                        if payload.[p] <> 44uy then
                            err <- "expected_comma"
                        else
                            p <- jsonSkipWsClean payload (p + 1) endPos
                    first <- false
                    if err.Length = 0 then
                        match jsonParseString payload p endPos false with
                        | Error e -> err <- e
                        | Ok (struct (key, p1)) ->
                            let mutable dup = false
                            let mutable j = 0
                            while j < count && not dup do
                                let (ek, _) = out.[j]
                                if ek = key then dup <- true
                                j <- j + 1
                            if dup then
                                err <- "duplicate_key"
                            else
                                let p2 = jsonSkipWsClean payload p1 endPos
                                if p2 >= endPos || payload.[p2] <> 58uy then
                                    err <- "expected_colon"
                                else
                                    let p3 = jsonSkipWsClean payload (p2 + 1) endPos
                                    match jsonParseString payload p3 endPos allowWsEsc with
                                    | Error e -> err <- e
                                    | Ok (struct (value, p4)) ->
                                        if count >= cap then
                                            let nextCap = cap * 2
                                            let grown = Array.zeroCreate<string * string> nextCap
                                            let mutable k = 0
                                            while k < count do
                                                grown.[k] <- out.[k]
                                                k <- k + 1
                                            out <- grown
                                            cap <- nextCap
                                        out.[count] <- (key, value)
                                        count <- count + 1
                                        let p5 = jsonSkipWsClean payload p4 endPos
                                        if p5 >= endPos then
                                            err <- "unterminated_object"
                                        elif payload.[p5] = 125uy then
                                            let tail = jsonSkipWsClean payload (p5 + 1) endPos
                                            if tail = endPos then doneOk <- true
                                            else err <- "trailing_bytes"
                                        else
                                            p <- p5
                if err.Length > 0 then Error err
                elif not doneOk then Error "unterminated_object"
                else Ok (if count = out.Length then out else Array.sub out 0 count)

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

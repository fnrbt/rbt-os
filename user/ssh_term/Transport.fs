module SshTerm.Transport

// Clean transport seam so SSH PTY channels, local loopback tests, and
// Rbt.Term.Protocol v2 persistent connections all share the same interface.

type TermTransportKind =
    | SshPty
    | RbtTermProtocolV2
    | Loopback

type TermTransportState =
    | Connecting
    | Open
    | Closed of reason: string

type TermTransportFrame =
    | Data of bytes: byte[]
    | Resize of cols: int * rows: int
    | Ping of seq: int64
    | Pong of seq: int64
    | Close of code: int

type ITermTransport =
    abstract Kind : TermTransportKind
    abstract State : TermTransportState
    abstract Send : byte[] -> Result<unit, string>
    abstract TryReceive : unit -> TermTransportFrame option
    abstract Resize : cols: int * rows: int -> Result<unit, string>
    abstract Close : unit -> unit

/// Wire framing helpers matching Rbt.Term.Protocol v2 (JSON handshake followed
/// by length-prefixed binary frames: [len:u32be][tag:u8][payload...]).
module ProtocolV2Framing =
    [<Literal>]
    let VersionMin = 2

    [<Literal>]
    let VersionMax = 2

    [<Literal>]
    let TagData = 1uy

    [<Literal>]
    let TagResize = 2uy

    [<Literal>]
    let TagPing = 3uy

    [<Literal>]
    let TagPong = 4uy

    [<Literal>]
    let TagClose = 5uy

    [<Literal>]
    let MaxFramePayload = 1048576

    let private writeU32BE (dst: byte[]) (off: int) (v: int) =
        dst.[off] <- byte ((v >>> 24) &&& 0xFF)
        dst.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
        dst.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
        dst.[off + 3] <- byte (v &&& 0xFF)

    let private readU32BE (src: byte[]) (off: int) =
        ((int src.[off]) <<< 24)
        ||| ((int src.[off + 1]) <<< 16)
        ||| ((int src.[off + 2]) <<< 8)
        ||| (int src.[off + 3])

    let private writeI64BE (dst: byte[]) (off: int) (v: int64) =
        for i = 0 to 7 do
            dst.[off + i] <- byte ((v >>> ((7 - i) * 8)) &&& 0xFFL)

    let private readI64BE (src: byte[]) (off: int) =
        let mutable v = 0L
        for i = 0 to 7 do
            v <- (v <<< 8) ||| int64 src.[off + i]
        v

    /// Format a Rbt.Term.Protocol v2 client hello JSON frame without System.Text.Json.
    let encodeClientHello (clientName: string) (cols: int) (rows: int) (cellW: int) (cellH: int) : string =
        let safe =
            let mutable out = ""
            for i = 0 to clientName.Length - 1 do
                let c = clientName.[i]
                if c <> '"' && c <> '\\' && int c >= 32 then out <- out + string c
            out
        "{\"type\":\"hello\",\"minVersion\":" + string VersionMin
        + ",\"maxVersion\":" + string VersionMax
        + ",\"caps\":[],\"client\":\"" + safe
        + "\",\"cols\":" + string cols
        + ",\"rows\":" + string rows
        + ",\"cellW\":" + string cellW
        + ",\"cellH\":" + string cellH + "}"

    /// Minimal field extractor for a serverHello JSON frame.
    let tryParseServerHello (json: string) : Result<int, string> =
        if not (json.Contains("\"serverHello\"")) then
            Error "not a serverHello frame"
        else
            let key = "\"version\":"
            let idx = json.IndexOf(key)
            if idx < 0 then
                Error "missing version field"
            else
                let mutable i = idx + key.Length
                while i < json.Length && (json.[i] = ' ' || json.[i] = '\t') do
                    i <- i + 1
                let mutable v = 0
                let mutable digits = 0
                while i < json.Length && json.[i] >= '0' && json.[i] <= '9' do
                    v <- v * 10 + (int json.[i] - int '0')
                    digits <- digits + 1
                    i <- i + 1
                if digits = 0 then Error "malformed version"
                elif v < VersionMin || v > VersionMax then Error ("unsupported protocol version " + string v)
                else Ok v

    let encodeFrame (frame: TermTransportFrame) : byte[] =
        match frame with
        | Data bytes ->
            let payloadLen = 1 + bytes.Length
            let out = Array.zeroCreate<byte> (4 + payloadLen)
            writeU32BE out 0 payloadLen
            out.[4] <- TagData
            for i = 0 to bytes.Length - 1 do
                out.[5 + i] <- bytes.[i]
            out
        | Resize (cols, rows) ->
            let out = Array.zeroCreate<byte> 13
            writeU32BE out 0 9
            out.[4] <- TagResize
            writeU32BE out 5 cols
            writeU32BE out 9 rows
            out
        | Ping seq ->
            let out = Array.zeroCreate<byte> 13
            writeU32BE out 0 9
            out.[4] <- TagPing
            writeI64BE out 5 seq
            out
        | Pong seq ->
            let out = Array.zeroCreate<byte> 13
            writeU32BE out 0 9
            out.[4] <- TagPong
            writeI64BE out 5 seq
            out
        | Close code ->
            let out = Array.zeroCreate<byte> 9
            writeU32BE out 0 5
            out.[4] <- TagClose
            writeU32BE out 5 code
            out

    /// Decode one frame starting at offset 0. Returns (frame, consumedBytes) on complete frame.
    let tryDecodeFrame (buf: byte[]) (offset: int) (available: int) : Result<(TermTransportFrame * int) option, string> =
        if available < 4 then
            Ok None
        else
            let payloadLen = readU32BE buf offset
            if payloadLen < 1 || payloadLen > MaxFramePayload then
                Error ("invalid frame length " + string payloadLen)
            elif available < 4 + payloadLen then
                Ok None
            else
                let tag = buf.[offset + 4]
                let consumed = 4 + payloadLen
                match tag with
                | t when t = TagData ->
                    let dataLen = payloadLen - 1
                    let data = Array.zeroCreate<byte> dataLen
                    for i = 0 to dataLen - 1 do
                        data.[i] <- buf.[offset + 5 + i]
                    Ok (Some (Data data, consumed))
                | t when t = TagResize ->
                    if payloadLen <> 9 then Error "bad resize frame"
                    else Ok (Some (Resize (readU32BE buf (offset + 5), readU32BE buf (offset + 9)), consumed))
                | t when t = TagPing ->
                    if payloadLen <> 9 then Error "bad ping frame"
                    else Ok (Some (Ping (readI64BE buf (offset + 5)), consumed))
                | t when t = TagPong ->
                    if payloadLen <> 9 then Error "bad pong frame"
                    else Ok (Some (Pong (readI64BE buf (offset + 5)), consumed))
                | t when t = TagClose ->
                    if payloadLen <> 5 then Error "bad close frame"
                    else Ok (Some (Close (readU32BE buf (offset + 5)), consumed))
                | other ->
                    Error ("unknown frame tag " + string other)

/// Deterministic in-memory transport for tests and offline UI demos.
type LoopbackTransport() =
    let inbound = ResizeArray<TermTransportFrame>()
    let outbound = ResizeArray<TermTransportFrame>()
    let mutable state = Open

    member _.PushInbound(frame: TermTransportFrame) =
        inbound.Add frame

    member _.PushInboundBytes(bytes: byte[]) =
        inbound.Add (Data bytes)

    member _.DrainOutbound() : TermTransportFrame[] =
        let arr = outbound.ToArray()
        outbound.Clear()
        arr

    interface ITermTransport with
        member _.Kind = Loopback
        member _.State = state
        member _.Send(bytes) =
            match state with
            | Open ->
                outbound.Add (Data bytes)
                Ok ()
            | _ -> Error "transport closed"
        member _.TryReceive() =
            if inbound.Count = 0 then None
            else
                let f = inbound.[0]
                inbound.RemoveAt 0
                Some f
        member _.Resize(cols, rows) =
            match state with
            | Open ->
                outbound.Add (Resize (cols, rows))
                Ok ()
            | _ -> Error "transport closed"
        member _.Close() =
            match state with
            | Closed _ -> ()
            | _ ->
                state <- Closed "local close"
                outbound.Add (Close 0)

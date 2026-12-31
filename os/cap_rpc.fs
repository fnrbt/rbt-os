module CapRpc

// One synchronous call or one bounded pipeline per endpoint pair. No global
// object IDs. Target zero is the bootstrap capability supplied by the host.
// Frame: [method << 8 | kind, target, lo, hi]. Replies have method zero.
// For text/bytes lo is a channel-bound frozen grant. For a description hi
// packs method ID (16 bits), input and output kinds (8 bits each).
let emptyKind = 0
let wordKind = 1
let textKind = 2
let bytesKind = 3
let objectKind = 4
let private descriptionKind = 5
let private errorKind = 6
let private introductionTag = 7
let moduleKind = 8
let trustedCodeKind = 9
let boolKind = 10
let tupleKind = 11
let listKind = 12
let recordKind = 13

// RVal1 binary codec constants (shared byte-for-byte with RbtOs.PowerShell.RVal1Codec).
[<Literal>]
let rval1Magic = 0x314C5652u // "RVL1"
[<Literal>]
let rval1MaxDepth = 64
[<Literal>]
let rval1MaxBytes = 16777216 // 16 MiB

// Channel-backed CapRpc frame tags (used by serveChan / remoteChan).
[<Literal>]
let chanMsgCall = 1
[<Literal>]
let chanMsgReply = 2
[<Literal>]
let chanMsgClose = 3
[<Literal>]
let chanFlagHasCap = 1
// Payloads larger than 4 KiB pass zero-copy via FrozenBuf sidecar instead of inline RVal1 copy.
[<Literal>]
let chanSidecarBytesThreshold = 4096

// ============================================================================
// RVal1 rich value model & bounds-checked binary codec
// ============================================================================

type Signature = { Name: string; Id: int; Input: int; Output: int }

type RVal =
    | REmpty
    | RWord of int64
    | RText of string
    | RBytes of byte[]
    | RObject of int64
    | RDescription of Signature
    | RError of int
    | RBool of bool
    | RTuple of RVal[]
    | RList of RVal[]
    | RRecord of (string * RVal)[]

let private rvalWrU8At (out: byte[]) (pos: int ref) (v: byte) =
    out.[!pos] <- v
    pos := !pos + 1

let private rvalWrU16LEAt (out: byte[]) (pos: int ref) (v: int) =
    let p = !pos
    out.[p]     <- byte (v &&& 0xFF)
    out.[p + 1] <- byte ((v >>> 8) &&& 0xFF)
    pos := p + 2

let private rvalWrU32LEAt (out: byte[]) (pos: int ref) (v: uint32) =
    let p = !pos
    out.[p]     <- byte (v &&& 0xFFu)
    out.[p + 1] <- byte ((v >>> 8) &&& 0xFFu)
    out.[p + 2] <- byte ((v >>> 16) &&& 0xFFu)
    out.[p + 3] <- byte ((v >>> 24) &&& 0xFFu)
    pos := p + 4

let private rvalWrI32LEAt (out: byte[]) (pos: int ref) (v: int) =
    rvalWrU32LEAt out pos (uint32 v)

let private rvalWrI64LEAt (out: byte[]) (pos: int ref) (v: int64) =
    let p = !pos
    let u = uint64 v
    out.[p]     <- byte (u &&& 0xFFUL)
    out.[p + 1] <- byte ((u >>> 8) &&& 0xFFUL)
    out.[p + 2] <- byte ((u >>> 16) &&& 0xFFUL)
    out.[p + 3] <- byte ((u >>> 24) &&& 0xFFUL)
    out.[p + 4] <- byte ((u >>> 32) &&& 0xFFUL)
    out.[p + 5] <- byte ((u >>> 40) &&& 0xFFUL)
    out.[p + 6] <- byte ((u >>> 48) &&& 0xFFUL)
    out.[p + 7] <- byte ((u >>> 56) &&& 0xFFUL)
    pos := p + 8

let private rvalUtf8ByteCount (s: string) : int =
#if HOST_TEST
    if isNull s then 0 else System.Text.Encoding.UTF8.GetByteCount s
#else
    if isNull s then 0 else max 0 (int (strByteLen s))
#endif

let private rvalWrStrAt (out: byte[]) (pos: int ref) (s: string) =
    let n = rvalUtf8ByteCount s
    rvalWrU32LEAt out pos (uint32 n)
    if n > 0 then
#if HOST_TEST
        let written = System.Text.Encoding.UTF8.GetBytes(s, 0, s.Length, out, !pos)
        pos := !pos + written
#else
        let p = !pos
        let mutable i = 0
        while i < n do
            out.[p + i] <- byte (strByteAt s i)
            i <- i + 1
        pos := p + n
#endif

let private rvalUtf8String (buf: byte[]) (off: int) (len: int) : string =
    if len <= 0 then ""
    else
#if HOST_TEST
        System.Text.Encoding.UTF8.GetString(buf, off, len)
#else
        let pages = (len + 4095) / 4096
        let p = pageAllocContiguousK pages
        if kIsNull p then ""
        else
            kCopyArrayBytes p buf off len
            let s = strFromBytes p (len * 1<bytes>)
            pageFreeContiguousK p (pages * 1<pages>)
            s
#endif

// Compute exact encoded byte size upfront (0 allocations, 0 ResizeArray growth copies).
let rec private rvalNodeSize (depth: int) (v: RVal) : Result<int, string> =
    if depth > rval1MaxDepth then Error "RVal1 max depth exceeded"
    else
        match v with
        | REmpty -> Ok 1
        | RWord _ -> Ok 9
        | RText s -> Ok (1 + 4 + rvalUtf8ByteCount s)
        | RBytes data ->
            let len = if isNull (box data) then 0 else data.Length
            if len > rval1MaxBytes then Error "RVal1 bytes exceed max size"
            else Ok (1 + 4 + len)
        | RObject _ -> Ok 9
        | RDescription s -> Ok (1 + 4 + 4 + rvalUtf8ByteCount s.Name)
        | RError _ -> Ok 5
        | RBool _ -> Ok 2
        | RTuple items | RList items ->
            let mutable total = 1 + 4
            let mutable err = ""
            let mutable i = 0
            while i < items.Length && err = "" do
                match rvalNodeSize (depth + 1) items.[i] with
                | Ok sz ->
                    if sz > rval1MaxBytes - total then err <- "RVal1 payload exceeds max size"
                    else total <- total + sz
                | Error e -> err <- e
                i <- i + 1
            if err = "" then Ok total else Error err
        | RRecord fields ->
            let mutable total = 1 + 4
            let mutable err = ""
            let mutable i = 0
            while i < fields.Length && err = "" do
                let (k, fv) = fields.[i]
                let ksz = 4 + rvalUtf8ByteCount k
                if ksz > rval1MaxBytes - total then err <- "RVal1 payload exceeds max size"
                else
                    total <- total + ksz
                    match rvalNodeSize (depth + 1) fv with
                    | Ok sz ->
                        if sz > rval1MaxBytes - total then err <- "RVal1 payload exceeds max size"
                        else total <- total + sz
                    | Error e -> err <- e
                i <- i + 1
            if err = "" then Ok total else Error err

let rec private encodeRValNodeAt (out: byte[]) (pos: int ref) (v: RVal) : unit =
    match v with
    | REmpty ->
        rvalWrU8At out pos (byte emptyKind)
    | RWord w ->
        rvalWrU8At out pos (byte wordKind)
        rvalWrI64LEAt out pos w
    | RText s ->
        rvalWrU8At out pos (byte textKind)
        rvalWrStrAt out pos s
    | RBytes data ->
        let len = if isNull (box data) then 0 else data.Length
        rvalWrU8At out pos (byte bytesKind)
        rvalWrU32LEAt out pos (uint32 len)
        if len > 0 then
            Array.blit data 0 out !pos len
            pos := !pos + len
    | RObject h ->
        rvalWrU8At out pos (byte objectKind)
        rvalWrI64LEAt out pos h
    | RDescription s ->
        rvalWrU8At out pos (byte descriptionKind)
        rvalWrU16LEAt out pos s.Id
        rvalWrU8At out pos (byte (s.Input &&& 0xFF))
        rvalWrU8At out pos (byte (s.Output &&& 0xFF))
        rvalWrStrAt out pos s.Name
    | RError code ->
        rvalWrU8At out pos (byte errorKind)
        rvalWrI32LEAt out pos code
    | RBool b ->
        rvalWrU8At out pos (byte boolKind)
        rvalWrU8At out pos (if b then 1uy else 0uy)
    | RTuple items ->
        rvalWrU8At out pos (byte tupleKind)
        rvalWrU32LEAt out pos (uint32 items.Length)
        let mutable i = 0
        while i < items.Length do
            encodeRValNodeAt out pos items.[i]
            i <- i + 1
    | RList items ->
        rvalWrU8At out pos (byte listKind)
        rvalWrU32LEAt out pos (uint32 items.Length)
        let mutable i = 0
        while i < items.Length do
            encodeRValNodeAt out pos items.[i]
            i <- i + 1
    | RRecord fields ->
        rvalWrU8At out pos (byte recordKind)
        rvalWrU32LEAt out pos (uint32 fields.Length)
        let mutable i = 0
        while i < fields.Length do
            let (k, fv) = fields.[i]
            rvalWrStrAt out pos k
            encodeRValNodeAt out pos fv
            i <- i + 1

/// Encode an RVal directly into an exact-size byte[] with `prefixBytes` reserved
/// at the start (e.g. 20 B call header or 8 B reply header) — ZERO ResizeArray growth
/// and ZERO subsequent frame re-copy.
let encodeRVal1WithPrefix (prefixBytes: int) (v: RVal) : Result<byte[], string> =
    if prefixBytes < 0 then Error "RVal1 invalid prefix"
    else
        match rvalNodeSize 0 v with
        | Error e -> Error e
        | Ok nodeSz ->
            if nodeSz > rval1MaxBytes - 4 then Error "RVal1 payload exceeds max size"
            else
                let out = Array.zeroCreate<byte> (prefixBytes + 4 + nodeSz)
                let pos = ref prefixBytes
                rvalWrU32LEAt out pos rval1Magic
                encodeRValNodeAt out pos v
                Ok out

/// Encode an RVal into a self-delimited RVL1 binary buffer.
let encodeRVal1 (v: RVal) : Result<byte[], string> =
    encodeRVal1WithPrefix 0 v

let private rvalRdU16LE (buf: byte[]) (pos: int) : int =
    int buf.[pos] ||| (int buf.[pos + 1] <<< 8)

let private rvalRdU32LE (buf: byte[]) (pos: int) : uint32 =
    uint32 buf.[pos]
    ||| (uint32 buf.[pos + 1] <<< 8)
    ||| (uint32 buf.[pos + 2] <<< 16)
    ||| (uint32 buf.[pos + 3] <<< 24)

let private rvalRdI64LE (buf: byte[]) (pos: int) : int64 =
    let mutable u = 0UL
    for i = 0 to 7 do
        u <- u ||| (uint64 buf.[pos + i] <<< (i * 8))
    int64 u

let private rvalRdLen (buf: byte[]) (pos: int ref) (limit: int) (maxElem: int) : Result<int, string> =
    if !pos + 4 > limit then Error "RVal1 truncated length"
    else
        let raw = rvalRdU32LE buf !pos
        pos := !pos + 4
        if raw > uint32 rval1MaxBytes || int64 raw > int64 maxElem then
            Error "RVal1 length out of bounds"
        else
            Ok (int raw)

let private rvalRdStr (buf: byte[]) (pos: int ref) (limit: int) : Result<string, string> =
    match rvalRdLen buf pos limit (limit - !pos) with
    | Error e -> Error e
    | Ok n ->
        if n > limit - !pos then Error "RVal1 truncated string"
        else
            let s = rvalUtf8String buf !pos n
            pos := !pos + n
            Ok s

let rec private decodeRValNode (buf: byte[]) (pos: int ref) (limit: int) (depth: int) : Result<RVal, string> =
    if depth > rval1MaxDepth then Error "RVal1 max depth exceeded"
    elif !pos >= limit then Error "RVal1 unexpected end of input"
    else
        let tag = int buf.[!pos]
        pos := !pos + 1
        if tag = emptyKind then Ok REmpty
        elif tag = wordKind then
            if !pos + 8 > limit then Error "RVal1 truncated word"
            else
                let w = rvalRdI64LE buf !pos
                pos := !pos + 8
                Ok (RWord w)
        elif tag = textKind then
            match rvalRdStr buf pos limit with
            | Ok s -> Ok (RText s)
            | Error e -> Error e
        elif tag = bytesKind then
            match rvalRdLen buf pos limit (limit - !pos) with
            | Error e -> Error e
            | Ok n ->
                if n > limit - !pos then Error "RVal1 truncated bytes"
                else
                    let data = Array.zeroCreate<byte> n
                    if n > 0 then Array.blit buf !pos data 0 n
                    pos := !pos + n
                    Ok (RBytes data)
        elif tag = objectKind then
            if !pos + 8 > limit then Error "RVal1 truncated object handle"
            else
                let h = rvalRdI64LE buf !pos
                pos := !pos + 8
                Ok (RObject h)
        elif tag = descriptionKind then
            if !pos + 4 > limit then Error "RVal1 truncated description header"
            else
                let id = rvalRdU16LE buf !pos
                let inp = int buf.[!pos + 2]
                let outp = int buf.[!pos + 3]
                pos := !pos + 4
                match rvalRdStr buf pos limit with
                | Ok name -> Ok (RDescription { Name = name; Id = id; Input = inp; Output = outp })
                | Error e -> Error e
        elif tag = errorKind then
            if !pos + 4 > limit then Error "RVal1 truncated error code"
            else
                let code = int (rvalRdU32LE buf !pos)
                pos := !pos + 4
                Ok (RError code)
        elif tag = boolKind then
            if !pos >= limit then Error "RVal1 truncated bool"
            else
                let b = buf.[!pos]
                pos := !pos + 1
                if b = 0uy then Ok (RBool false)
                elif b = 1uy then Ok (RBool true)
                else Error "RVal1 invalid bool byte"
        elif tag = tupleKind || tag = listKind then
            match rvalRdLen buf pos limit (limit - !pos) with
            | Error e -> Error e
            | Ok count ->
                let items = Array.zeroCreate<RVal> count
                let mutable err = ""
                let mutable i = 0
                while i < count && err = "" do
                    match decodeRValNode buf pos limit (depth + 1) with
                    | Ok v -> items.[i] <- v
                    | Error e -> err <- e
                    i <- i + 1
                if err <> "" then Error err
                elif tag = tupleKind then Ok (RTuple items)
                else Ok (RList items)
        elif tag = recordKind then
            match rvalRdLen buf pos limit (limit - !pos) with
            | Error e -> Error e
            | Ok count ->
                let fields = Array.zeroCreate<string * RVal> count
                let mutable err = ""
                let mutable i = 0
                while i < count && err = "" do
                    match rvalRdStr buf pos limit with
                    | Error e -> err <- e
                    | Ok k ->
                        match decodeRValNode buf pos limit (depth + 1) with
                        | Error e -> err <- e
                        | Ok fv -> fields.[i] <- (k, fv)
                    i <- i + 1
                if err <> "" then Error err
                else Ok (RRecord fields)
        else
            Error "RVal1 unknown value tag"

/// Decode an RVL1 slice `buf.[offset .. offset + length - 1]` in-place (zero slice copy).
let decodeRVal1Slice (buf: byte[]) (offset: int) (length: int) : Result<RVal, string> =
    if isNull (box buf) || offset < 0 || length < 5 || offset > buf.Length - length then
        Error "RVal1 buffer truncated"
    elif length > rval1MaxBytes then Error "RVal1 buffer exceeds max size"
    elif rvalRdU32LE buf offset <> rval1Magic then Error "RVal1 bad magic"
    else
        let limit = offset + length
        let pos = ref (offset + 4)
        match decodeRValNode buf pos limit 0 with
        | Error e -> Error e
        | Ok v ->
            if !pos <> limit then Error "RVal1 trailing bytes"
            else Ok v

/// Decode an RVL1 binary buffer with strict bounds checking and no trailing bytes.
let decodeRVal1 (buf: byte[]) : Result<RVal, string> =
    if isNull (box buf) then Error "RVal1 buffer truncated"
    else decodeRVal1Slice buf 0 buf.Length

// HOST_TEST alone is the codec above. Adding CAPRPC_HOST also builds local
// services and serveChan/remoteChan; kernel endpoints and resources stay out.
#if !HOST_TEST || CAPRPC_HOST

// In a pipeline, negative targets address earlier answers (-1 = first).
// The provider retains the answers, not the caller. Finish selects one
// word/error reply; abandon selects none. Both retire the entire group.
let private queued = 65536
let private finish = 131072
let private abandon = 262144
let private maxPending = 7

let closed = 1
let unknown = 2
let badType = 3
let exhausted = 4
let denied = 5

#if HOST_TEST
/// Host byte transfer: private copies made by freezeBytes, owned by the GC.
type FrozenBuf = byte[]
let noFrozenBuf : byte[] = null
#else
type Channel = { Send: SendEndpoint; Receive: RecvEndpoint }
type RemoteRef = private { Route: Channel; Target: int }
#endif
type Value =
    | Empty
    | Word of int64
    | Text of string
    | Bytes of FrozenBuf
    | Capability of (int -> Value -> Value)
#if !HOST_TEST
    | Remote of RemoteRef
    | Handoff of Channel
    | Image of BoxImage
    | TrustedCode of TrustedRbo
#endif
    | Description of Signature
    | Error of int
    | Bool of bool
    | Tuple of Value[]
    | List of Value[]
    | Record of (string * Value)[]

type Method = { Signature: Signature; Run: Value -> Value }

/// Transport abstraction allowing CapRpc.serveChan / CapRpc.remoteChan to run
/// directly over OsChan (os/chan.fs) without reversing os/files.txt order.
type ChanTransport = {
    SendFrame: int -> byte[] -> bool
    RecvFrame: unit -> (int * byte[]) option
    SendCap: int -> Value -> bool
    RecvCap: int -> Value option
    Close: unit -> unit
}

let kind value =
    match value with
    | Empty -> emptyKind
    | Word _ -> wordKind
    | Text _ -> textKind
    | Bytes _ -> bytesKind
    | Capability _ -> objectKind
#if !HOST_TEST
    | Remote _ | Handoff _ -> objectKind
    | Image _ -> moduleKind
    | TrustedCode _ -> trustedCodeKind
#endif
    | Description _ -> descriptionKind
    | Error _ -> errorKind
    | Bool _ -> boolKind
    | Tuple _ -> tupleKind
    | List _ -> listKind
    | Record _ -> recordKind

let methodOf id name input output run =
    { Signature = { Id = id; Name = name; Input = input; Output = output }; Run = run }

let dropLocal (v: Value) =
    match v with
    | Capability call -> call 1 Empty |> ignore
    | _ -> ()

// 0: describe (-1 = interface name, then zero-based member ordinals).
// 1: drop a remote reference. A local reference is owned by the GC;
// serviceWithDrop lets stateful services (e.g. Net/1, Vfs/1) release handles.
let serviceWithDrop (name: string) (onDrop: unit -> unit) (methods: Method[]) =
    Capability (fun id arg ->
        if id = 0 then
            match arg with
            | Word -1L -> Text name
            | Word n when n >= 0L && n < int64 methods.Length -> Description methods.[int n].Signature
            | _ -> Error unknown
        elif id = 1 then
            onDrop ()
            Empty
        else
            let mutable i = 0
            while i < methods.Length && methods.[i].Signature.Id <> id do i <- i + 1
            if i = methods.Length then Error unknown
            else
                let m = methods.[i]
                if kind arg <> m.Signature.Input then Error badType
                else
                    let result = m.Run arg
                    if kind result = errorKind || kind result = m.Signature.Output then result
                    else Error badType)

let service (name: string) (methods: Method[]) =
    serviceWithDrop name (fun () -> ()) methods

// Capability-scoped log sink ("Log/1"). Method 2 "write" accepts UTF-8 text
// and returns Empty; callers hold no ambient console/serial authority.
let logService (writeFn: string -> unit) : Value =
    service "Log/1" [|
        methodOf 2 "write" textKind emptyKind (fun arg ->
            match arg with
            | Text msg ->
                writeFn msg
                Empty
            | _ -> Error badType)
    |]

// An overlay is itself an ordinary object. Give an allowlisting resolver
// no parent at all, or explicitly delegate selected lookups to another one.
let environment (names: string[]) (resolve: string -> Value) =
    service "Environment/1" [|
        methodOf 2 "service" wordKind textKind (fun arg ->
            match arg with
            | Word n when n >= 0L && n < int64 names.Length -> Text names.[int n]
            | _ -> Error unknown)
        methodOf 3 "resolve" textKind objectKind (fun arg ->
            match arg with Text name -> resolve name | _ -> Error badType)
    |]

#if !HOST_TEST
let private close channel =
    endpointCloseSend channel.Send |> ignore
    endpointCloseRecv channel.Receive |> ignore

let private sendText tx tag target text extra =
    let n = strByteLen text
    let h = if int n < 0 then 0 else bufAllocPrivate n
    if h = 0 then false
    else
        let total = int n
        let mutable pos = 0
        while pos < total do
            let chunk = min (total - pos) (bufSpan h pos)
            let p = bufAtPtr h pos chunk
            let mutable i = 0
            while i < chunk do
                kWr8 p (i * 1<bytes>) (strByteAt text (pos + i))
                i <- i + 1
            pos <- pos + chunk
        bufSetLen h total
        let grant = bufFreeze h
        if grant = noFrozenBuf then
            bufRelease h
            false
        else
            let sent = bufFrozenSend4 tx tag target grant extra
            bufFrozenRelease grant
            sent

let private send tx id target value =
    let tag = (id <<< 8) ||| kind value
    match value with
    | Empty -> endpointTrySend4 tx tag target 0 0 = 1
    | Word n -> endpointTrySend4 tx tag target (int n) (int (n >>> 32)) = 1
    | Text s -> sendText tx tag target s 0
    | Bytes b -> bufFrozenSend4 tx tag target b 0
    | Image image -> boxSend tx tag image
    | TrustedCode rbo -> rboSend tx tag rbo
    | Description s -> sendText tx tag target s.Name (s.Id ||| (s.Input <<< 16) ||| (s.Output <<< 24))
    | Error code -> endpointTrySend4 tx tag target code 0 = 1
    | Handoff client -> endpointIntroduce tx ((id <<< 8) ||| introductionTag) target client.Send client.Receive
    | Bool b -> endpointTrySend4 tx tag target (if b then 1 else 0) 0 = 1
    | Tuple _ | List _ | Record _ -> false
    | Capability _ | Remote _ -> false

let private decode rx tag lo hi =
    let k = tag &&& 255
    if k = emptyKind then Empty
    elif k = wordKind then Word ((int64 hi <<< 32) ||| (int64 lo &&& 0xFFFFFFFFL))
    elif k = errorKind then Error lo
    elif k = boolKind then Bool (lo <> 0)
    elif k = moduleKind then
        match boxReceive rx lo with Some image -> Image image | None -> Error badType
    elif k = trustedCodeKind then
        match rboReceive rx lo with Some rbo -> TrustedCode rbo | None -> Error badType
    elif k = bytesKind || k = textKind || k = descriptionKind then
        let b = bufFrozenReceive rx lo
        if b = noFrozenBuf then Error badType
        elif k = bytesKind then Bytes b
        else
            let blen = bufFrozenLength b
            let textOpt =
                if blen <= 0 then Some ""
                else
                    match bufFrozenTextBounded b rval1MaxBytes with
                    | Some s -> Some s
                    | None ->
                        match bufFrozenBytes b blen with
                        | Some raw -> Some (rvalUtf8String raw 0 raw.Length)
                        | None -> None
            bufFrozenRelease b
            match textOpt with
            | None -> Error badType
            | Some s when k = textKind -> Text s
            | Some s -> Description { Name = s; Id = hi &&& 65535; Input = (hi >>> 16) &&& 255; Output = hi >>> 24 }
    else Error badType

let private receiveBody rx tag =
    if tag < 0 then None
    else
        let struct (status, target, lo, hi) = endpointTryRead3 rx
        if status = 1 then Some (tag, target, lo, hi) else None

let private receive rx = receiveBody rx (sync (endpointRecvEvent rx) 0)

// A lease carries no messages: EOF, a stale ticket or any word revokes it.
let private revoked lease =
    match lease with
    | None -> false
    | Some held -> evtReady (EndpointReadable held)

// Revocation wakes an idle server and wins over a request already queued.
let private receiveLeased lease rx =
    match lease with
    | None -> receive rx
    | Some held ->
        let ended = Wrap (EndpointReadable held, fun _ -> ENDPOINT_CLOSED)
        receiveBody rx (syncUntil (Choose (ended, endpointRecvEvent rx)) deadlineNever)

let root channel = Remote { Route = channel; Target = 0 }

// Explicitly move an entire route. A wrapped or subordinate capability
// cannot be upgraded to its connection's root.
let move target =
    match target with
    | Remote r when r.Target = 0 -> Handoff r.Route
    | _ -> Error denied

let private accept rx requests replies =
    let struct (tx, input) = endpointAccept rx requests replies
    if tx = 0L<sendendpoint> then Error closed
    else root { Send = tx; Receive = input }
#endif

let invoke target id arg =
    match target with
    | Capability call -> call id arg
#if !HOST_TEST
    | Remote r ->
        let channel = r.Route
        let movable = match arg with Handoff _ -> true | _ -> false
        if id < 0 || id > 65535 || (kind arg > bytesKind && not movable) then Error badType
        elif id = 1 && r.Target = 0 then
            close channel
            Empty
        elif not (send channel.Send id r.Target arg) then Error closed
        else
            match receive channel.Receive with
            | None -> Error closed
            | Some (tag, _, lo, hi) ->
                if tag = introductionTag then accept channel.Receive lo hi
                elif tag = objectKind && lo > 0 then Remote { Route = channel; Target = lo }
                else decode channel.Receive tag lo hi
#endif
    | _ -> Error badType

#if !HOST_TEST
// Never expose wire positions as durable handles. Each pipeline has its
// own route, and client tickets decrease monotonically across groups.
type Pipeline = private {
    mutable Route: Channel option
    mutable Next: int64
    mutable Count: int
}

let newPipeline () = { Route = None; Next = -1L; Count = 0 }
let pending p = p.Count > 0

let private answerTarget p ticket =
    if ticket <= p.Next || ticket > p.Next + int64 p.Count then 0
    else int (ticket - p.Next) - p.Count - 1

let enqueue p receiver ticket id arg =
    let publish channel target =
        if not (send channel.Send (queued ||| id) target arg) then Error closed
        else
            if p.Count = 0 then p.Route <- Some channel
            let key = p.Next
            p.Next <- key - 1L
            p.Count <- p.Count + 1
            Word key
    if id < 2 || id > 65535 || (kind arg <> textKind && kind arg <> wordKind) then Error badType
    elif p.Count = maxPending || p.Next = -0x4000000000000000L then Error exhausted
    else
        match p.Route, receiver with
        | None, Remote r -> publish r.Route r.Target
        | Some route, Empty ->
            let target = answerTarget p ticket
            if target = 0 then Error closed else publish route target
        | _ -> Error closed

// Validate the ticket before touching the active group. Consume exactly
// one reply before reuse; losing the acknowledgement invalidates the route.
let private settle p ticket op =
    let target = answerTarget p ticket
    match p.Route with
    | Some route when target <> 0 ->
        p.Route <- None
        p.Count <- 0
        let reply = if send route.Send op target Empty then receive route.Receive else None
        match reply with
        | Some (tag, 0, 0, 0) when op = abandon && tag = emptyKind -> Empty
        | Some (tag, 0, lo, hi) when op = finish && (tag = wordKind || tag = errorKind) ->
            decode route.Receive tag lo hi
        | _ ->
            close route
            Error closed
    | _ -> Error closed

let awaitAnswer p ticket = settle p ticket finish

// Any live ticket can discard the group's answers. This is an ordered
// barrier, not rollback: methods ahead of it may already have committed.
let cancelAnswer p ticket = settle p ticket abandon
#endif

let describe target index = invoke target 0 (Word (int64 index))
let release target = invoke target 1 Empty

let lookup target (name: string) =
    let mutable i = 0
    let mutable found = None
    let mutable searching = true
    while searching do
        match describe target i with
        | Description s ->
            if s.Name = name then
                found <- Some s
                searching <- false
            else i <- i + 1
        | _ -> searching <- false
    found

let byName target name arg =
    match lookup target name with
    | Some s -> invoke target s.Id arg
    | None -> Error unknown

#if !HOST_TEST
// Export slots are connection-local strong roots. Dynamically grown with no
// 64-slot cap. Reuse storage, never IDs: an escaped proxy cannot address a
// later occupant. Disconnect drops all.
let private serveLoop (lease: RecvEndpoint option) (ready: (Event -> bool) option) (channel: Channel) (bootstrap: Value) =
    // Bound once; Never carries no allocation when there is no callback.
    let readable = match ready with Some _ -> EndpointReadable channel.Receive | None -> Never
    let exports = ResizeArray<Value>(64)
    let tickets = ResizeArray<int>(64)
    exports.Add bootstrap
    tickets.Add 0
    let mutable next = 1
    let mutable running = true
    let mutable answers = [||]
    let mutable count = 0
    while running && (match ready with None -> true | Some wait -> wait readable) do
        match receiveLeased lease channel.Receive with
        | None -> running <- false
        // Nothing is decoded yet. Closing the lane releases its attachments.
        | Some _ when revoked lease -> running <- false
        | Some (tag, target, lo, hi) ->
            let op = tag >>> 8
            let piped = op &&& queued <> 0
            let id = op &&& 65535
            let introduced = tag &&& 255 = introductionTag
            let arg = if introduced then accept channel.Receive lo hi else decode channel.Receive tag lo hi
            let mutable slot = 0
            if target >= 0 then
                while slot < tickets.Count && tickets.[slot] <> target do slot <- slot + 1
            let result =
                if op = finish || op = abandon then
                    if target >= 0 || target < -count then Error unknown
                    elif kind arg <> emptyKind then Error badType
                    else
                        let reply =
                            if op = abandon then Empty
                            else
                                let answer = answers.[-target - 1]
                                match answer with
                                | Word _ | Error _ -> answer
                                | _ -> Error badType
                        for i = 0 to count - 1 do answers.[i] <- Empty
                        count <- 0
                        reply
                elif piped then
                    if id < 2 || (kind arg <> textKind && kind arg <> wordKind) then Error badType
                    elif count >= maxPending then Error exhausted
                    elif count = 0 && target >= 0 && slot < tickets.Count then invoke exports.[slot] id arg
                    elif target < 0 && target >= -count then
                        match answers.[-target - 1] with
                        | Capability _ as cap -> invoke cap id arg
                        | Error code -> Error code
                        | _ -> Error badType
                    else Error unknown
                elif count <> 0 || op <> id then Error badType
                elif target < 0 || slot = tickets.Count then Error unknown
                elif id = 1 then
                    if target > 0 then
                        dropLocal exports.[slot]
                        tickets.[slot] <- -1
                        exports.[slot] <- Empty
                        Empty
                    else
                        // Prevent repeated bootstrap onDrop via (target = 0, id = 1):
                        // terminate the session so teardown drops exports.[0] once.
                        running <- false
                        Empty
                elif kind arg > bytesKind && kind arg < boolKind && not (introduced && kind arg = objectKind) then Error badType
                else invoke exports.[slot] id arg
            // Release inputs before acknowledging completion. A buffer
            // result must carry an independently owned reference.
            match arg with
            | Bytes b -> bufFrozenRelease b
            | Image image -> boxRelease image
            | TrustedCode rbo -> rboRelease rbo
            | _ -> ()
            match result with
            | _ when piped ->
                // Do not retain transport grants or mint an export for a
                // temporary. Only provider-local objects may be chained.
                let answer =
                    match result with
                    | Capability _ | Word _ | Error _ -> result
                    | Handoff client -> close client; Error badType
                    | Bytes b -> bufFrozenRelease b; Error badType
                    | Image image -> boxRelease image; Error badType
                    | TrustedCode rbo -> rboRelease rbo; Error badType
                    | _ -> Error badType
                if count = maxPending then running <- false
                else
                    if answers.Length = 0 then answers <- Array.create maxPending Empty
                    answers.[count] <- answer
                    count <- count + 1
            | Handoff client ->
                if not (send channel.Send 0 0 result) then
                    close client
                    running <- send channel.Send 0 0 (Error closed)
            | Capability _ | Remote _ ->
                let mutable free = 1
                while free < tickets.Count && tickets.[free] >= 0 do free <- free + 1
                if next = 2147483647 then
                    running <- send channel.Send 0 0 (Error exhausted)
                else
                    if free = tickets.Count then
                        exports.Add result
                        tickets.Add next
                    else
                        exports.[free] <- result
                        tickets.[free] <- next
                    running <- endpointTrySend4 channel.Send objectKind 0 next 0 = 1
                    next <- next + 1
            | _ ->
                let sendOk = send channel.Send 0 0 result
                if running then running <- sendOk
                match result with
                | Bytes b -> bufFrozenRelease b
                | Image image -> boxRelease image
                | TrustedCode rbo -> rboRelease rbo
                | _ -> ()
            // Moving a borrowed route onward invalidates our tickets.
            match arg with Remote r -> close r.Route | _ -> ()
    for i = 0 to exports.Count - 1 do
        if tickets.[i] >= 0 then
            dropLocal exports.[i]
            tickets.[i] <- -1
            exports.[i] <- Empty
    close channel

let serve channel bootstrap = serveLoop None None channel bootstrap

/// Serve for a trusted worker that multiplexes other host events. `ready` runs
/// synchronously before every request read, even when one is already queued,
/// and never during dispatch. Its event only reports readiness (including EOF);
/// the callback must not consume from the channel. Return true once the event
/// is ready, or false to stop serving, drop the exports and close the channel.
let serveWithEvents (ready: Event -> bool) (channel: Channel) (bootstrap: Value) : unit =
    serveLoop None (Some ready) channel bootstrap

/// Serve only while the grantor keeps the sending half of `lease` open. Every
/// dispatch is gated, including those on exports resolved earlier. A method
/// already running is not interrupted: one that waits must also watch the lease.
/// Consumes the lease.
let serveScoped (lease: RecvEndpoint) channel bootstrap =
    serveLoop (Some lease) None channel bootstrap
    endpointCloseRecv lease |> ignore

type Worker = private { Id: ProcIdentity; Client: Channel }

let remote worker = root worker.Client

// Bind only a whole, idle route; an exported subobject must stay behind
// its provider. A transferred route conveys no process lifecycle authority.
let bindRoot value owner =
    match value with
    | Remote r when r.Target = 0 ->
        let tx = endpointMoveSend r.Route.Send owner false
        let rx = endpointMoveRecv r.Route.Receive owner false
        if int64 tx = 0L || int64 rx = 0L then None
        else Some (root { Send = tx; Receive = rx })
    | _ -> None

let retired worker = rtProcRetired worker.Id

// Moving the client endpoints does not transfer their creator's teardown
// authority. The composer must stay alive while the delegate uses the route.
let awaitRetirement worker =
    Proc.waitRetired worker.Id deadlineNever |> ignore

// Bootstrap wiring only: the compositor may pass this idle connection
// down one more level. The creator retains teardown authority.
// Use only while wiring a fresh, unpublished child. None must abort that
// child's wiring: spawnWithEndpointWiring (or an abort callback that calls
// endpointAbort) then discards any partial move before the child is published
// or its pid reused. Failure also closes the endpoints the caller still holds;
// a ticket that already moved is stale here, so closing it does nothing.
let tryWireClient (worker: Worker) (owner: ProcIdentity) (transferable: bool) : Worker option =
    let tx = endpointMoveSend worker.Client.Send owner transferable
    let rx =
        if tx = 0L<sendendpoint> then 0L<recvendpoint>
        else endpointMoveRecv worker.Client.Receive owner transferable
    if rx = 0L<recvendpoint> then
        close worker.Client
        None
    else Some { worker with Client = { Send = tx; Receive = rx } }

// Fail-fast form for callers without a wiring failure path.
let wireClient worker owner transferable =
    match tryWireClient worker owner transferable with
    | Some wired -> wired
    | None -> failwith "RPC bootstrap wiring"

// Transfer the whole client connection, never an arbitrary child export.
// To attenuate authority, return a service closure instead.
let handoff worker = Handoff worker.Client

let spawn name cpu heap stack wire abort ([<HeapEntry>] entry: Channel * 'R -> unit) =
    // Seven four-word sends and a terminal frame fit without a receiver turn.
    let struct (_, tx, requests) = endpointCreate 64
    let struct (_, replies, rx) = endpointCreate 8
    let id =
        if tx = 0L<sendendpoint> || replies = 0L<sendendpoint> then 0L<procidentity>
        else
            spawnWithWiring name cpu heap stack
                (fun child ->
                    let input = endpointMoveRecv requests child false
                    let output = endpointMoveSend replies child false
                    if input = 0L<recvendpoint> || output = 0L<sendendpoint> then None
                    else
                        match wire child with
                        | None -> None
                        | Some state -> Some ({ Send = output; Receive = input }, state))
                entry (fun child -> abort child; endpointAbort child)
    if id = 0L<procidentity> then
        endpointCloseSend tx |> ignore
        endpointCloseRecv requests |> ignore
        endpointCloseSend replies |> ignore
        endpointCloseRecv rx |> ignore
        None
    else Some { Id = id; Client = { Send = tx; Receive = rx } }

let stop worker =
    close worker.Client
    worker.Id
#endif

// ============================================================================
// Rich CapRpc over ChanTransport (serveChan / remoteChan)
// ============================================================================

/// Copy a byte array into a freshly allocated immutable FrozenBuf (empty arrays supported).
let freezeBytes (data: byte[]) : FrozenBuf =
#if HOST_TEST
    if isNull (box data) then [||] else Array.copy data
#else
    let len = if isNull (box data) then 0 else data.Length
    let h = bufAllocPrivate ((if len <= 0 then 1 else len) * 1<bytes>)
    if h = 0 then noFrozenBuf
    else
        let mutable off = 0
        while off < len do
            let n = min (len - off) (bufSpan h off)
            let p = bufAtPtr h off n
            kCopyArrayBytes p data off n
            off <- off + n
        bufSetLen h len
        let fb = bufFreeze h
        if fb = noFrozenBuf then bufRelease h
        fb
#endif

/// Length in bytes, or -1 for noFrozenBuf or a grant that is not readable.
let byteLength (fb: FrozenBuf) : int =
#if HOST_TEST
    if isNull (box fb) then -1 else Array.length fb
#else
    bufFrozenLength fb
#endif

/// Drop one owned reference. The GC owns host arrays.
let releaseBytes (fb: FrozenBuf) : unit =
#if HOST_TEST
    ignore fb
#else
    bufFrozenRelease fb
#endif

/// Copy the full contents of a FrozenBuf into a managed byte[].
let frozenToBytes (fb: FrozenBuf) : byte[] option =
#if HOST_TEST
    if isNull (box fb) then None else Some (Array.copy fb)
#else
    if fb = noFrozenBuf then None
    else
        let len = bufFrozenLength fb
        if len < 0 then None
        elif len = 0 then Some [||]
        else bufFrozenBytes fb len
#endif

let private freezeBytesExact (data: byte[]) : FrozenBuf =
    freezeBytes data

let rec valueToRVal (v: Value) (exportCap: Value -> int64) : RVal =
    match v with
    | Empty -> REmpty
    | Word w -> RWord w
    | Text s -> RText s
    | Bytes fb ->
        match frozenToBytes fb with
        | Some raw -> RBytes raw
        | None -> RBytes [||]
    | Capability _ -> RObject (exportCap v)
#if !HOST_TEST
    | Remote _ -> RObject (exportCap v)
    | Handoff _ -> RError badType
    | Image _ -> RError badType
    | TrustedCode _ -> RError badType
#endif
    | Description s -> RDescription s
    | Error code -> RError code
    | Bool b -> RBool b
    | Tuple items ->
        let out = Array.zeroCreate<RVal> items.Length
        for i = 0 to items.Length - 1 do
            out.[i] <- valueToRVal items.[i] exportCap
        RTuple out
    | List items ->
        let out = Array.zeroCreate<RVal> items.Length
        for i = 0 to items.Length - 1 do
            out.[i] <- valueToRVal items.[i] exportCap
        RList out
    | Record fields ->
        let out = Array.zeroCreate<string * RVal> fields.Length
        for i = 0 to fields.Length - 1 do
            let (k, fv) = fields.[i]
            out.[i] <- (k, valueToRVal fv exportCap)
        RRecord out

let rec rvalToValue (rv: RVal) (importCap: int64 -> Value) : Value =
    match rv with
    | REmpty -> Empty
    | RWord w -> Word w
    | RText s -> Text s
    | RBytes data ->
        let fb = freezeBytesExact data
        if fb = noFrozenBuf then Error exhausted else Bytes fb
    | RObject h -> importCap h
    | RDescription s -> Description s
    | RError code -> Error code
    | RBool b -> Bool b
    | RTuple items ->
        let out = Array.zeroCreate<Value> items.Length
        for i = 0 to items.Length - 1 do
            out.[i] <- rvalToValue items.[i] importCap
        Tuple out
    | RList items ->
        let out = Array.zeroCreate<Value> items.Length
        for i = 0 to items.Length - 1 do
            out.[i] <- rvalToValue items.[i] importCap
        List out
    | RRecord fields ->
        let out = Array.zeroCreate<string * Value> fields.Length
        for i = 0 to fields.Length - 1 do
            let (k, fv) = fields.[i]
            out.[i] <- (k, rvalToValue fv importCap)
        Record out

let rec private releaseValueBuffers (v: Value) : unit =
    match v with
    | Bytes fb -> releaseBytes fb
#if !HOST_TEST
    | Image img -> boxRelease img
    | TrustedCode rbo -> rboRelease rbo
#endif
    | Tuple items | List items ->
        for i = 0 to items.Length - 1 do releaseValueBuffers items.[i]
    | Record fields ->
        for i = 0 to fields.Length - 1 do releaseValueBuffers (snd fields.[i])
    | _ -> ()

let private writeChanCallHeader (out: byte[]) (reqId: uint32) (target: int64) (methodId: int) (flags: uint32) : unit =
    let wr32 off (v: uint32) =
        out.[off]     <- byte (v &&& 0xFFu)
        out.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
        out.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
        out.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)
    let wr64 off (v: int64) =
        let u = uint64 v
        for i = 0 to 7 do out.[off + i] <- byte ((u >>> (i * 8)) &&& 0xFFUL)
    wr32 0 reqId
    wr64 4 target
    wr32 12 (uint32 methodId)
    wr32 16 flags

let private writeChanReplyHeader (out: byte[]) (reqId: uint32) (flags: uint32) : unit =
    out.[0] <- byte (reqId &&& 0xFFu)
    out.[1] <- byte ((reqId >>> 8) &&& 0xFFu)
    out.[2] <- byte ((reqId >>> 16) &&& 0xFFu)
    out.[3] <- byte ((reqId >>> 24) &&& 0xFFu)
    out.[4] <- byte (flags &&& 0xFFu)
    out.[5] <- byte ((flags >>> 8) &&& 0xFFu)
    out.[6] <- byte ((flags >>> 16) &&& 0xFFu)
    out.[7] <- byte ((flags >>> 24) &&& 0xFFu)

let private shouldPassBytesSidecar (fb: FrozenBuf) : bool =
    byteLength fb > chanSidecarBytesThreshold

/// Serve a CapRpc bootstrap capability over a unified ChanTransport (RVal1 framing,
/// dynamic export table, unlimited Text/Bytes, zero-copy FrozenBuf sidecars > 4 KiB).
let serveChan (transport: ChanTransport) (bootstrap: Value) : unit =
    let exports = ResizeArray<Value>(64)
    let tickets = ResizeArray<int64>(64)
    exports.Add bootstrap
    tickets.Add 0L
    let maxExports = 4096
    let mutable nextTicket = 1L
    let exportCap (v: Value) : int64 =
        let mutable free = 1
        while free < tickets.Count && tickets.[free] >= 0L do free <- free + 1
        if free = tickets.Count && tickets.Count >= maxExports then -1L
        else
            let t = nextTicket
            nextTicket <- nextTicket + 1L
            if free = tickets.Count then
                exports.Add v
                tickets.Add t
            else
                exports.[free] <- v
                tickets.[free] <- t
            t
    let findSlot (target: int64) : int =
        let mutable i = 0
        while i < tickets.Count && tickets.[i] <> target do i <- i + 1
        if i < tickets.Count then i else -1
    let mutable running = true
    while running do
        match transport.RecvFrame () with
        | None -> running <- false
        | Some (tag, _) when tag = chanMsgClose -> running <- false
        | Some (tag, frame) when tag = chanMsgCall && frame.Length >= 20 ->
            let reqId = rvalRdU32LE frame 0
            let target = rvalRdI64LE frame 4
            let methodId = int (rvalRdU32LE frame 12)
            let flags = rvalRdU32LE frame 16
            let hasCap = (flags &&& uint32 chanFlagHasCap) <> 0u
            let slot = findSlot target
            let result =
                if slot < 0 then
                    if hasCap then
                        match transport.RecvCap 0 with
                        | Some capVal -> releaseValueBuffers capVal
                        | None -> ()
                    Error unknown
                elif methodId = 1 then
                    if hasCap then
                        match transport.RecvCap 0 with
                        | Some capVal -> releaseValueBuffers capVal
                        | None -> ()
                    if target > 0L then
                        dropLocal exports.[slot]
                        tickets.[slot] <- -1L
                        exports.[slot] <- Empty
                        Empty
                    else
                        // Prevent repeated bootstrap onDrop via (target = 0, methodId = 1):
                        // close session so exit cleanup drops exports.[0] exactly once.
                        running <- false
                        Empty
                elif hasCap then
                    match transport.RecvCap 0 with
                    | Some capVal ->
                        let res = invoke exports.[slot] methodId capVal
                        releaseValueBuffers capVal
                        res
                    | None -> Error badType
                else
                    match decodeRVal1Slice frame 20 (frame.Length - 20) with
                    | Result.Error _ -> Error badType
                    | Result.Ok rv ->
                        let argVal = rvalToValue rv (fun h ->
                            let s = findSlot h
                            if s >= 0 then exports.[s] else Error unknown)
                        let res = invoke exports.[slot] methodId argVal
                        releaseValueBuffers argVal
                        res
            let mutable outFlags = 0u
            let rv =
                match result with
                | Bytes fb when shouldPassBytesSidecar fb ->
                    if transport.SendCap 0 result then
                        outFlags <- uint32 chanFlagHasCap
                        REmpty
                    else
                        valueToRVal result exportCap
#if !HOST_TEST
                | Image _ | TrustedCode _ | Handoff _ ->
                    if transport.SendCap 0 result then
                        outFlags <- uint32 chanFlagHasCap
                        REmpty
                    else
                        RError closed
#endif
                | _ ->
                    valueToRVal result exportCap
            let replyFrame =
                match encodeRVal1WithPrefix 8 rv with
                | Result.Ok bytes -> bytes
                | Result.Error _ ->
                    match encodeRVal1WithPrefix 8 (RError exhausted) with
                    | Result.Ok b -> b
                    | Result.Error _ -> Array.zeroCreate<byte> 8
            writeChanReplyHeader replyFrame reqId outFlags
            let sendOk = transport.SendFrame chanMsgReply replyFrame
            if running then running <- sendOk
            releaseValueBuffers result
        | Some _ -> ()
    for i = 0 to exports.Count - 1 do
        if tickets.[i] >= 0L then
            dropLocal exports.[i]
            tickets.[i] <- -1L
            exports.[i] <- Empty
    transport.Close ()

/// Return a rich CapRpc Capability proxy backed by a unified ChanTransport (RVal1 framing).
/// Payloads > 4 KiB (`Bytes FrozenBuf`) transfer zero-copy via the transport sidecar queue.
let remoteChan (transport: ChanTransport) : Value =
    let mutable nextReqId = 1u
    let rec makeProxy (target: int64) : Value =
        Capability (fun methodId arg ->
            let reqId = nextReqId
            nextReqId <- nextReqId + 1u
            if nextReqId = 0u then nextReqId <- 1u
            if methodId = 1 && target = 0L then
                transport.SendFrame chanMsgClose [||] |> ignore
                transport.Close ()
                Empty
            else
                let mutable flags = 0u
                let frameOpt =
                    match arg with
                    | Bytes fb when shouldPassBytesSidecar fb ->
                        if transport.SendCap 0 arg then
                            flags <- uint32 chanFlagHasCap
                            match encodeRVal1WithPrefix 20 REmpty with Result.Ok b -> Some b | Result.Error _ -> None
                        else
                            let rv = valueToRVal arg (fun _ -> -1L)
                            match encodeRVal1WithPrefix 20 rv with Result.Ok b -> Some b | Result.Error _ -> None
#if HOST_TEST
                    | Capability _ ->
#else
                    | Capability _ | Remote _ | Image _ | TrustedCode _ | Handoff _ ->
#endif
                        if transport.SendCap 0 arg then
                            flags <- uint32 chanFlagHasCap
                            match encodeRVal1WithPrefix 20 REmpty with Result.Ok b -> Some b | Result.Error _ -> None
                        else
                            None
                    | _ ->
                        let rv = valueToRVal arg (fun _ -> -1L)
                        match encodeRVal1WithPrefix 20 rv with Result.Ok b -> Some b | Result.Error _ -> None
                match frameOpt with
                | None -> Error badType
                | Some frame ->
                    writeChanCallHeader frame reqId target methodId flags
                    if not (transport.SendFrame chanMsgCall frame) then Error closed
                    else
                        match transport.RecvFrame () with
                        | None -> Error closed
                        | Some (tag, reply) when tag = chanMsgReply && reply.Length >= 8 ->
                            let rReqId = rvalRdU32LE reply 0
                            let rFlags = rvalRdU32LE reply 4
                            if rReqId <> reqId then
                                if (rFlags &&& uint32 chanFlagHasCap) <> 0u then
                                    match transport.RecvCap 0 with
                                    | Some capVal -> releaseValueBuffers capVal
                                    | None -> ()
                                Error closed
                            elif (rFlags &&& uint32 chanFlagHasCap) <> 0u then
                                match transport.RecvCap 0 with
                                | Some capVal -> capVal
                                | None -> Error badType
                            else
                                match decodeRVal1Slice reply 8 (reply.Length - 8) with
                                | Result.Error _ -> Error badType
                                | Result.Ok rv -> rvalToValue rv makeProxy
                        | Some _ -> Error closed)
    makeProxy 0L
#endif

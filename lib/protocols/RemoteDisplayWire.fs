module RemoteDisplayWire

// ============================================================================
// Remote Display & Barrier Wire Protocol + Pure-F# Mutual-Auth Noise Transport
// (lib/protocols/RemoteDisplayWire.fs).
//
// Shared verbatim across:
//   - RBT-OS kernel compositor (`services/compositor/VirtualDisplay.fs`)
//   - RBT-OS remote display bridge (`services/remote-display/RemoteWinBridge.fs`)
//   - Standalone pure-F# Windows companion (`user/tools/rbt-win-bridge/`)
//
// Architectural invariants (os/ARCHITECTURE.md):
//   - 100% pure F# (ZERO C, ZERO BouncyCastle, ZERO external crypto DLLs).
//   - ZERO ambient authority, ZERO global mutable state, ZERO [<NoAlloc>].
//   - Compiles cleanly under rbtc --kernel, dotnet fsi, and dotnet build (net10.0).
// ============================================================================

// ============================================================================
// Wire Constants & Protocol Version
// ============================================================================

[<Literal>]
let RDB_MAGIC = 0x31424452u // "RDB1" little-endian

[<Literal>]
let RDB_PROTOCOL_VERSION = 1us

[<Literal>]
let RDB_DIR_HOST_TO_PEER = 1us

[<Literal>]
let RDB_DIR_PEER_TO_HOST = 2us

[<Literal>]
let RDB_ENVELOPE_HDR_BYTES = 20

[<Literal>]
let RDB_AEAD_TAG_BYTES = 16

[<Literal>]
let RDB_MAX_FRAME_PAYLOAD = 4194304 // 4 MiB compressed NAL fail-closed bound

[<Literal>]
let RDB_HANDSHAKE_INIT_BYTES = 96

[<Literal>]
let RDB_HANDSHAKE_RESP_BYTES = 48

// Host -> Peer message tags
[<Literal>]
let MSG_H2P_HELLO_ACK = 1uy
[<Literal>]
let MSG_H2P_WINDOW_MAP = 2uy
[<Literal>]
let MSG_H2P_WINDOW_UNMAP = 3uy
[<Literal>]
let MSG_H2P_WINDOW_GEOMETRY = 4uy
[<Literal>]
let MSG_H2P_WINDOW_FRAME = 5uy
[<Literal>]
let MSG_H2P_BARRIER_ENTER = 6uy
[<Literal>]
let MSG_H2P_BARRIER_LEAVE = 7uy
[<Literal>]
let MSG_H2P_BARRIER_POINTER = 8uy
[<Literal>]
let MSG_H2P_BARRIER_KEY = 9uy
[<Literal>]
let MSG_H2P_CLIPBOARD_PASTE_GRANT = 10uy
[<Literal>]
let MSG_H2P_PEER_REVOKE = 11uy

// Peer -> Host message tags
[<Literal>]
let MSG_P2H_HELLO = 101uy
[<Literal>]
let MSG_P2H_EDGE_RETURN = 102uy
[<Literal>]
let MSG_P2H_WINDOW_POINTER = 103uy
[<Literal>]
let MSG_P2H_WINDOW_KEY = 104uy
[<Literal>]
let MSG_P2H_WINDOW_RESIZE = 105uy
[<Literal>]
let MSG_P2H_WINDOW_CLOSE = 106uy
[<Literal>]
let MSG_P2H_WINDOW_FRAME_ACK = 107uy
[<Literal>]
let MSG_P2H_CLIPBOARD_PASTE_REQ = 108uy
[<Literal>]
let MSG_P2H_GLOBAL_HOTKEY_ATTEMPT = 109uy
[<Literal>]
let MSG_P2H_POWERBOX_SPOOF_ATTEMPT = 110uy

// Modifier masks & reserved key codes (shared with compositor input seat)
[<Literal>]
let MOD_SHIFT = 0x01u
[<Literal>]
let MOD_CTRL  = 0x02u
[<Literal>]
let MOD_ALT   = 0x04u
[<Literal>]
let MOD_SUPER = 0x08u

[<Literal>]
let KEY_ESCAPE     = 0x29u // USB HID Usage 0x29
[<Literal>]
let KEY_SCROLLLOCK = 0x47u // USB HID Usage 0x47
[<Literal>]
let KEY_TAB        = 0x2Bu
[<Literal>]
let KEY_SPACE      = 0x2Cu
[<Literal>]
let KEY_DELETE     = 0x4Cu
[<Literal>]
let KEY_L          = 0x0Fu

// ============================================================================
// Unified Output, Peer, Geometry & Codec Domain Types
// ============================================================================

type PeerId =
    | PeerId of string

let peerIdValue (PeerId s) : string = s

let peerIdEquals (PeerId a) (PeerId b) : bool = a = b

/// Immutable value-backed peer authorization set (starts empty; 100% compatible
/// with both freestanding rbtc --kernel and .NET 10).
type PeerSet =
    | PeerSet of PeerId list

let peerSetEmpty : PeerSet = PeerSet []

let peerSetContains (peer: PeerId) (PeerSet items) : bool =
    let rec loop xs =
        match xs with
        | [] -> false
        | h :: t -> if peerIdEquals h peer then true else loop t
    loop items

let peerSetAdd (peer: PeerId) (PeerSet items) : PeerSet =
    if peerSetContains peer (PeerSet items) then PeerSet items
    else PeerSet (peer :: items)

let peerSetRemove (peer: PeerId) (PeerSet items) : PeerSet =
    let rec loop acc xs =
        match xs with
        | [] -> List.rev acc
        | h :: t ->
            if peerIdEquals h peer then loop acc t
            else loop (h :: acc) t
    PeerSet (loop [] items)

let peerSetIsEmpty (PeerSet items) : bool =
    match items with
    | [] -> true
    | _ -> false

let peerSetCount (PeerSet items) : int =
    let rec loop n xs =
        match xs with
        | [] -> n
        | _ :: t -> loop (n + 1) t
    loop 0 items

let peerSetToList (PeerSet items) : PeerId list = items

type OutputId =
    | OutputId of string

let outputIdValue (OutputId s) : string = s

let outputIdEquals (OutputId a) (OutputId b) : bool = a = b

type WindowId =
    | WindowId of int64

let windowIdValue (WindowId v) : int64 = v

let windowIdEquals (WindowId a) (WindowId b) : bool = a = b

type OutputEdge =
    | Left
    | Right
    | Top
    | Bottom

let oppositeEdge (edge: OutputEdge) : OutputEdge =
    match edge with
    | Left -> Right
    | Right -> Left
    | Top -> Bottom
    | Bottom -> Top

let edgeToByte (edge: OutputEdge) : byte =
    match edge with
    | Left -> 1uy
    | Right -> 2uy
    | Top -> 3uy
    | Bottom -> 4uy

let edgeOfByte (b: byte) : OutputEdge option =
    if b = 1uy then Some Left
    elif b = 2uy then Some Right
    elif b = 3uy then Some Top
    elif b = 4uy then Some Bottom
    else None

type OutputKind =
    | PhysicalOutput of connectorId: string
    | VirtualRemoteOutput of peerId: PeerId * physicalSlotHint: string option

type Rect = {
    X: int
    Y: int
    W: int
    H: int
}

type OutputGeometry = {
    X: int
    Y: int
    W: int
    H: int
    DpiScalePct: int
}

type RemoteCodecKind =
    | CodecH264
    | CodecHevc
    | CodecVp9
    | CodecAv1

let remoteCodecToByte (c: RemoteCodecKind) : byte =
    match c with
    | CodecH264 -> 1uy
    | CodecHevc -> 2uy
    | CodecVp9  -> 3uy
    | CodecAv1  -> 4uy

let remoteCodecOfByte (b: byte) : RemoteCodecKind option =
    if b = 1uy then Some CodecH264
    elif b = 2uy then Some CodecHevc
    elif b = 3uy then Some CodecVp9
    elif b = 4uy then Some CodecAv1
    else None

// ============================================================================
// Wire Protocol Message Unions (Host <-> Peer)
// ============================================================================

type HostToPeerMsg =
    | PeerHelloAck of protocolVersion: uint16 * assignedPeerSlot: string * width: int * height: int * dpiScalePct: int
    | WindowMap of windowId: int64 * title: string * appId: string * x: int * y: int * w: int * h: int * codec: RemoteCodecKind * generation: int64
    | WindowUnmap of windowId: int64 * generation: int64 * reasonCode: uint16
    | WindowGeometry of windowId: int64 * x: int * y: int * w: int * h: int
    | WindowFrame of windowId: int64 * generation: int64 * seq: uint32 * ptsUs: uint64 * codec: RemoteCodecKind * isKeyframe: bool * damageX: int * damageY: int * damageW: int * damageH: int * bitstream: byte[]
    | BarrierEnter of x: int * y: int * mods: uint32 * serial: uint32
    | BarrierLeave of serial: uint32
    | BarrierPointer of x: int * y: int * buttons: uint32 * timeMs: uint32
    | BarrierKey of keycode: uint32 * pressed: bool * mods: uint32 * timeMs: uint32
    | ClipboardPasteGrant of grantId: uint64 * mime: string * payload: byte[]
    | PeerRevoke of reasonCode: uint16

type PeerToHostMsg =
    | PeerHello of peerName: string * slotHint: string * width: int * height: int * dpiScalePct: int * supportedCodecsMask: uint32
    | EdgeReturn of edge: OutputEdge * offsetCoord: int * timeMs: uint32
    | WindowPointer of windowId: int64 * generation: int64 * localX: int * localY: int * buttons: uint32 * timeMs: uint32
    | WindowKey of windowId: int64 * generation: int64 * keycode: uint32 * pressed: bool * mods: uint32 * timeMs: uint32
    | WindowResizeRequest of windowId: int64 * generation: int64 * width: int * height: int
    | WindowCloseRequest of windowId: int64 * generation: int64
    | WindowFrameAck of windowId: int64 * seq: uint32
    | ClipboardPasteRequest of targetWindowId: int64 * generation: int64
    | GlobalHotkeyAttempt of keycode: uint32 * mods: uint32
    | PowerboxSpoofAttempt of actionCode: uint32 * targetWindowId: int64

// ============================================================================
// Pure-F# Little-Endian Byte Helpers (freestanding rbtc + .NET 10)
// ============================================================================

let private rdU16 (b: byte[]) (o: int) : uint16 =
    uint16 (int b.[o] &&& 0xFF) ||| (uint16 (int b.[o + 1] &&& 0xFF) <<< 8)

let private rdU32 (b: byte[]) (o: int) : uint32 =
    uint32 (int b.[o] &&& 0xFF)
    ||| (uint32 (int b.[o + 1] &&& 0xFF) <<< 8)
    ||| (uint32 (int b.[o + 2] &&& 0xFF) <<< 16)
    ||| (uint32 (int b.[o + 3] &&& 0xFF) <<< 24)

let private rdI32 (b: byte[]) (o: int) : int = int (rdU32 b o)

let private rdU64 (b: byte[]) (o: int) : uint64 =
    uint64 (rdU32 b o) ||| (uint64 (rdU32 b (o + 4)) <<< 32)

let private rdI64 (b: byte[]) (o: int) : int64 = int64 (rdU64 b o)

let private wrU16 (b: byte[]) (o: int) (v: uint16) : unit =
    b.[o] <- byte (v &&& 0xFFus)
    b.[o + 1] <- byte ((v >>> 8) &&& 0xFFus)

let private wrU32 (b: byte[]) (o: int) (v: uint32) : unit =
    b.[o] <- byte (v &&& 0xFFu)
    b.[o + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[o + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[o + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private wrI32 (b: byte[]) (o: int) (v: int) : unit = wrU32 b o (uint32 v)

let private wrU64 (b: byte[]) (o: int) (v: uint64) : unit =
    wrU32 b o (uint32 (v &&& 0xFFFFFFFFUL))
    wrU32 b (o + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFUL))

let private wrI64 (b: byte[]) (o: int) (v: int64) : unit = wrU64 b o (uint64 v)

let private copySlice (src: byte[]) (so: int) (dst: byte[]) (doff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[doff + i] <- src.[so + i]
        i <- i + 1

let private zeroizeBytes (b: byte[]) : unit =
    let mutable i = 0
    while i < b.Length do
        b.[i] <- 0uy
        i <- i + 1

let ctEquals (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable d = 0
        let mutable i = 0
        while i < a.Length do
            d <- d ||| int (a.[i] ^^^ b.[i])
            i <- i + 1
        d = 0

let private ctEqualsSlice (a: byte[]) (ao: int) (b: byte[]) (bo: int) (len: int) : bool =
    if ao < 0 || bo < 0 || len < 0 || ao + len > a.Length || bo + len > b.Length then false
    else
        let mutable d = 0
        let mutable i = 0
        while i < len do
            d <- d ||| int (a.[ao + i] ^^^ b.[bo + i])
            i <- i + 1
        d = 0

let private asciiBytes (s: string) : byte[] =
    let n = s.Length
    let out = Array.zeroCreate<byte> n
    let mutable i = 0
    while i < n do
        out.[i] <- byte (int s.[i] &&& 0xFF)
        i <- i + 1
    out

let private bytesToAscii (b: byte[]) (off: int) (len: int) : string =
    let chars = Array.zeroCreate<char> len
    let mutable i = 0
    while i < len do
        chars.[i] <- char (int b.[off + i] &&& 0xFF)
        i <- i + 1
    System.String(chars)

// ============================================================================
// Pure-F# Cryptographic Primitives (BLAKE2s, X25519, ChaCha20-Poly1305)
// Matches RFC 7693, RFC 7748, RFC 8439 & RBT-OS wireguard.fs (0 C code!)
// ============================================================================

let inline private rotl32 (x: uint32) (n: int) : uint32 = (x <<< n) ||| (x >>> (32 - n))
let inline private rotr32 (x: uint32) (n: int) : uint32 = (x >>> n) ||| (x <<< (32 - n))

let private blake2sIv =
    [| 0x6a09e667u; 0xbb67ae85u; 0x3c6ef372u; 0xa54ff53au
       0x510e527fu; 0x9b05688cu; 0x1f83d9abu; 0x5be0cd19u |]

let private blake2sSigma =
    [| [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15 |]
       [| 14; 10; 4; 8; 9; 15; 13; 6; 1; 12; 0; 2; 11; 7; 5; 3 |]
       [| 11; 8; 12; 0; 5; 2; 15; 13; 10; 14; 3; 6; 7; 1; 9; 4 |]
       [| 7; 9; 3; 1; 13; 12; 11; 14; 2; 6; 5; 10; 4; 0; 15; 8 |]
       [| 9; 0; 5; 7; 2; 4; 10; 15; 14; 1; 11; 12; 6; 8; 3; 13 |]
       [| 2; 12; 6; 10; 0; 11; 8; 3; 4; 13; 7; 5; 15; 14; 1; 9 |]
       [| 12; 5; 1; 15; 14; 13; 4; 10; 0; 7; 6; 3; 9; 2; 8; 11 |]
       [| 13; 11; 7; 14; 12; 1; 3; 9; 5; 0; 15; 4; 8; 6; 2; 10 |]
       [| 6; 15; 14; 9; 11; 3; 0; 8; 12; 2; 13; 7; 1; 4; 10; 5 |]
       [| 10; 2; 8; 4; 7; 6; 1; 5; 15; 11; 9; 14; 3; 12; 13; 0 |] |]

let private blake2sCompress (h: uint32[]) (v: uint32[]) (m: uint32[]) (blk: byte[]) (t: uint64) (last: bool) : unit =
    for i = 0 to 15 do m.[i] <- rdU32 blk (i * 4)
    for i = 0 to 7 do
        v.[i] <- h.[i]
        v.[i + 8] <- blake2sIv.[i]
    v.[12] <- v.[12] ^^^ uint32 t
    v.[13] <- v.[13] ^^^ uint32 (t >>> 32)
    if last then v.[14] <- ~~~v.[14]
    let inline g a b c d x y =
        v.[a] <- v.[a] + v.[b] + x; v.[d] <- rotr32 (v.[d] ^^^ v.[a]) 16
        v.[c] <- v.[c] + v.[d];     v.[b] <- rotr32 (v.[b] ^^^ v.[c]) 12
        v.[a] <- v.[a] + v.[b] + y; v.[d] <- rotr32 (v.[d] ^^^ v.[a]) 8
        v.[c] <- v.[c] + v.[d];     v.[b] <- rotr32 (v.[b] ^^^ v.[c]) 7
    for r = 0 to 9 do
        let s = blake2sSigma.[r]
        g 0 4 8 12 m.[s.[0]] m.[s.[1]];   g 1 5 9 13 m.[s.[2]] m.[s.[3]]
        g 2 6 10 14 m.[s.[4]] m.[s.[5]];  g 3 7 11 15 m.[s.[6]] m.[s.[7]]
        g 0 5 10 15 m.[s.[8]] m.[s.[9]];  g 1 6 11 12 m.[s.[10]] m.[s.[11]]
        g 2 7 8 13 m.[s.[12]] m.[s.[13]]; g 3 4 9 14 m.[s.[14]] m.[s.[15]]
    for i = 0 to 7 do h.[i] <- h.[i] ^^^ v.[i] ^^^ v.[i + 8]

let blake2s (parts: byte[] list) : byte[] =
    let h = Array.copy blake2sIv
    h.[0] <- h.[0] ^^^ 0x01010020u // outLen = 32, keyLen = 0
    let v = Array.zeroCreate<uint32> 16
    let m = Array.zeroCreate<uint32> 16
    let buf = Array.zeroCreate<byte> 64
    let mutable bufLen = 0
    let mutable total = 0UL
    for p in parts do
        let mutable pos = 0
        while pos < p.Length do
            if bufLen = 64 then
                total <- total + 64UL
                blake2sCompress h v m buf total false
                bufLen <- 0
            let space = 64 - bufLen
            let take = if p.Length - pos < space then p.Length - pos else space
            copySlice p pos buf bufLen take
            bufLen <- bufLen + take
            pos <- pos + take
    total <- total + uint64 bufLen
    for i = bufLen to 63 do buf.[i] <- 0uy
    blake2sCompress h v m buf total true
    let out = Array.zeroCreate<byte> 32
    for i = 0 to 7 do wrU32 out (i * 4) h.[i]
    out

let private hmacBlake2s (key: byte[]) (data: byte[]) : byte[] =
    let k = Array.zeroCreate<byte> 64
    if key.Length > 64 then
        let hk = blake2s [ key ]
        copySlice hk 0 k 0 32
    else
        copySlice key 0 k 0 key.Length
    let ipad = Array.zeroCreate<byte> 64
    let opad = Array.zeroCreate<byte> 64
    for i = 0 to 63 do
        ipad.[i] <- k.[i] ^^^ 0x36uy
        opad.[i] <- k.[i] ^^^ 0x5cuy
    blake2s [ opad; blake2s [ ipad; data ] ]

let private hkdfBlake2s2 (ck: byte[]) (ikm: byte[]) : byte[] * byte[] =
    let tk = hmacBlake2s ck ikm
    let t1 = hmacBlake2s tk [| 1uy |]
    let t1p = Array.zeroCreate<byte> 33
    copySlice t1 0 t1p 0 32
    t1p.[32] <- 2uy
    let t2 = hmacBlake2s tk t1p
    t1, t2

// ---- Constant-Time X25519 (RFC 7748, 16x16-bit int64 Montgomery ladder) ----

let private feCarry (o: int64[]) =
    for i = 0 to 15 do
        o.[i] <- o.[i] + 65536L
        let c = o.[i] >>> 16
        if i < 15 then o.[i + 1] <- o.[i + 1] + c - 1L
        else o.[0] <- o.[0] + 38L * (c - 1L)
        o.[i] <- o.[i] - (c <<< 16)

let private feSwap (p: int64[]) (q: int64[]) (b: int64) =
    let c = ~~~(b - 1L)
    for i = 0 to 15 do
        let t = c &&& (p.[i] ^^^ q.[i])
        p.[i] <- p.[i] ^^^ t
        q.[i] <- q.[i] ^^^ t

let private feMul (o: int64[]) (a: int64[]) (b: int64[]) =
    let t = Array.zeroCreate<int64> 31
    for i = 0 to 15 do
        let ai = a.[i]
        for j = 0 to 15 do t.[i + j] <- t.[i + j] + ai * b.[j]
    for i = 0 to 14 do t.[i] <- t.[i] + 38L * t.[i + 16]
    for i = 0 to 15 do o.[i] <- t.[i]
    feCarry o; feCarry o

let private feSq (o: int64[]) (a: int64[]) = feMul o a a

let private feInv (o: int64[]) (inp: int64[]) =
    let c = Array.copy inp
    for a = 253 downto 0 do
        feSq c c
        if a <> 2 && a <> 4 then feMul c c inp
    for i = 0 to 15 do o.[i] <- c.[i]

let x25519 (scalar: byte[]) (uCoord: byte[]) : byte[] =
    let z = Array.copy scalar
    z.[0] <- z.[0] &&& 248uy
    z.[31] <- (z.[31] &&& 127uy) ||| 64uy
    let x = Array.zeroCreate<int64> 16
    for i = 0 to 15 do x.[i] <- int64 uCoord.[2 * i] + (int64 uCoord.[2 * i + 1] <<< 8)
    x.[15] <- x.[15] &&& 0x7fffL
    let a = Array.zeroCreate<int64> 16
    let b = Array.copy x
    let c = Array.zeroCreate<int64> 16
    let d = Array.zeroCreate<int64> 16
    let e = Array.zeroCreate<int64> 16
    let f = Array.zeroCreate<int64> 16
    let a24 = Array.zeroCreate<int64> 16
    a24.[0] <- 0xdb41L; a24.[1] <- 1L
    a.[0] <- 1L; d.[0] <- 1L
    let mutable swap = 0L
    for i = 254 downto 0 do
        let r = int64 ((z.[i >>> 3] >>> (i &&& 7)) &&& 1uy)
        swap <- swap ^^^ r
        feSwap a b swap; feSwap c d swap
        swap <- r
        for k = 0 to 15 do
            e.[k] <- a.[k] + c.[k]; a.[k] <- a.[k] - c.[k]
            c.[k] <- b.[k] + d.[k]; b.[k] <- b.[k] - d.[k]
        feSq d e; feSq f a; feMul a c a; feMul c b e
        for k = 0 to 15 do e.[k] <- a.[k] + c.[k]; a.[k] <- a.[k] - c.[k]
        feSq b a
        for k = 0 to 15 do c.[k] <- d.[k] - f.[k]
        feMul a c a24
        for k = 0 to 15 do a.[k] <- a.[k] + d.[k]
        feMul c c a; feMul a d f; feMul d b x; feSq b e
    feSwap a b swap; feSwap c d swap
    feInv c c; feMul a a c
    let t = Array.copy a
    let m = Array.zeroCreate<int64> 16
    feCarry t; feCarry t; feCarry t
    for _ = 0 to 1 do
        m.[0] <- t.[0] - 0xffedL
        for i = 1 to 14 do
            m.[i] <- t.[i] - 0xffffL - ((m.[i - 1] >>> 16) &&& 1L)
            m.[i - 1] <- m.[i - 1] &&& 0xffffL
        m.[15] <- t.[15] - 0x7fffL - ((m.[14] >>> 16) &&& 1L)
        let borrow = (m.[15] >>> 16) &&& 1L
        m.[14] <- m.[14] &&& 0xffffL
        feSwap t m (1L - borrow)
    let out = Array.zeroCreate<byte> 32
    for i = 0 to 15 do
        out.[2 * i] <- byte (t.[i] &&& 0xffL)
        out.[2 * i + 1] <- byte (t.[i] >>> 8)
    zeroizeBytes z
    out

let x25519Base (sk: byte[]) : byte[] =
    let basePt = Array.zeroCreate<byte> 32
    basePt.[0] <- 9uy
    x25519 sk basePt

// ---- Pure-F# ChaCha20-Poly1305 AEAD (RFC 8439) ----

let private chaChaInit (st: uint32[]) (key: byte[]) (counter: uint32) (nonce: byte[]) =
    st.[0] <- 0x61707865u; st.[1] <- 0x3320646eu; st.[2] <- 0x79622d32u; st.[3] <- 0x6b206574u
    for i = 0 to 7 do st.[4 + i] <- rdU32 key (i * 4)
    st.[12] <- counter
    st.[13] <- rdU32 nonce 0; st.[14] <- rdU32 nonce 4; st.[15] <- rdU32 nonce 8

let private chaChaBlock (st: uint32[]) (w: uint32[]) (out64: byte[]) =
    for i = 0 to 15 do w.[i] <- st.[i]
    let inline qr a b c d =
        w.[a] <- w.[a] + w.[b]; w.[d] <- rotl32 (w.[d] ^^^ w.[a]) 16
        w.[c] <- w.[c] + w.[d]; w.[b] <- rotl32 (w.[b] ^^^ w.[c]) 12
        w.[a] <- w.[a] + w.[b]; w.[d] <- rotl32 (w.[d] ^^^ w.[a]) 8
        w.[c] <- w.[c] + w.[d]; w.[b] <- rotl32 (w.[b] ^^^ w.[c]) 7
    for _ = 0 to 9 do
        qr 0 4 8 12; qr 1 5 9 13; qr 2 6 10 14; qr 3 7 11 15
        qr 0 5 10 15; qr 1 6 11 12; qr 2 7 8 13; qr 3 4 9 14
    for i = 0 to 15 do wrU32 out64 (i * 4) (w.[i] + st.[i])

let private polyInit (acc: uint64[]) (otk: byte[]) =
    let t0 = rdU32 otk 0
    let t1 = rdU32 otk 4
    let t2 = rdU32 otk 8
    let t3 = rdU32 otk 12
    let r0 = uint64 (t0 &&& 0x03ffffffu)
    let r1 = uint64 (((t0 >>> 26) ||| (t1 <<< 6)) &&& 0x03ffff03u)
    let r2 = uint64 (((t1 >>> 20) ||| (t2 <<< 12)) &&& 0x03ffc0ffu)
    let r3 = uint64 (((t2 >>> 14) ||| (t3 <<< 18)) &&& 0x03f03fffu)
    let r4 = uint64 ((t3 >>> 8) &&& 0x000fffffu)
    acc.[0] <- 0UL; acc.[1] <- 0UL; acc.[2] <- 0UL; acc.[3] <- 0UL; acc.[4] <- 0UL
    acc.[5] <- r0; acc.[6] <- r1; acc.[7] <- r2; acc.[8] <- r3; acc.[9] <- r4
    acc.[10] <- r1 * 5UL; acc.[11] <- r2 * 5UL; acc.[12] <- r3 * 5UL; acc.[13] <- r4 * 5UL

let private polyBlock (acc: uint64[]) (blk16: byte[]) (hibits: uint64) =
    let m0 = uint64 (rdU32 blk16 0)
    let m1 = uint64 (rdU32 blk16 4)
    let m2 = uint64 (rdU32 blk16 8)
    let m3 = uint64 (rdU32 blk16 12)
    let h0 = acc.[0] + (m0 &&& 0x3ffffffUL)
    let h1 = acc.[1] + (((m0 >>> 26) ||| (m1 <<< 6)) &&& 0x3ffffffUL)
    let h2 = acc.[2] + (((m1 >>> 20) ||| (m2 <<< 12)) &&& 0x3ffffffUL)
    let h3 = acc.[3] + (((m2 >>> 14) ||| (m3 <<< 18)) &&& 0x3ffffffUL)
    let h4 = acc.[4] + ((m3 >>> 8) ||| (hibits <<< 24))
    let r0 = acc.[5]
    let r1 = acc.[6]
    let r2 = acc.[7]
    let r3 = acc.[8]
    let r4 = acc.[9]
    let s1 = acc.[10]
    let s2 = acc.[11]
    let s3 = acc.[12]
    let s4 = acc.[13]
    let d0 = h0 * r0 + h1 * s4 + h2 * s3 + h3 * s2 + h4 * s1
    let mutable d1 = h0 * r1 + h1 * r0 + h2 * s4 + h3 * s3 + h4 * s2
    let mutable d2 = h0 * r2 + h1 * r1 + h2 * r0 + h3 * s4 + h4 * s3
    let mutable d3 = h0 * r3 + h1 * r2 + h2 * r1 + h3 * r0 + h4 * s4
    let mutable d4 = h0 * r4 + h1 * r3 + h2 * r2 + h3 * r1 + h4 * r0
    let mutable c = d0 >>> 26
    let mutable nh0 = d0 &&& 0x3ffffffUL
    d1 <- d1 + c
    c <- d1 >>> 26
    let mutable nh1 = d1 &&& 0x3ffffffUL
    d2 <- d2 + c
    c <- d2 >>> 26
    let nh2 = d2 &&& 0x3ffffffUL
    d3 <- d3 + c
    c <- d3 >>> 26
    let nh3 = d3 &&& 0x3ffffffUL
    d4 <- d4 + c
    c <- d4 >>> 26
    let nh4 = d4 &&& 0x3ffffffUL
    nh0 <- nh0 + c * 5UL
    c <- nh0 >>> 26
    nh0 <- nh0 &&& 0x3ffffffUL
    nh1 <- nh1 + c
    acc.[0] <- nh0; acc.[1] <- nh1; acc.[2] <- nh2; acc.[3] <- nh3; acc.[4] <- nh4

let private polyUpdatePadded (acc: uint64[]) (data: byte[]) (off: int) (len: int) =
    let blk = Array.zeroCreate<byte> 16
    let mutable pos = 0
    while pos + 16 <= len do
        copySlice data (off + pos) blk 0 16
        polyBlock acc blk 1UL
        pos <- pos + 16
    let rem = len - pos
    if rem > 0 then
        for i = 0 to 15 do blk.[i] <- 0uy
        copySlice data (off + pos) blk 0 rem
        polyBlock acc blk 1UL

let private polyFinish (acc: uint64[]) (otk: byte[]) : byte[] =
    let mutable h0 = acc.[0]
    let mutable h1 = acc.[1]
    let mutable h2 = acc.[2]
    let mutable h3 = acc.[3]
    let mutable h4 = acc.[4]
    let mutable c = h1 >>> 26
    h1 <- h1 &&& 0x3ffffffUL
    h2 <- h2 + c; c <- h2 >>> 26; h2 <- h2 &&& 0x3ffffffUL
    h3 <- h3 + c; c <- h3 >>> 26; h3 <- h3 &&& 0x3ffffffUL
    h4 <- h4 + c; c <- h4 >>> 26; h4 <- h4 &&& 0x3ffffffUL
    h0 <- h0 + c * 5UL; c <- h0 >>> 26; h0 <- h0 &&& 0x3ffffffUL
    h1 <- h1 + c
    let mutable g0 = h0 + 5UL
    c <- g0 >>> 26
    g0 <- g0 &&& 0x3ffffffUL
    let mutable g1 = h1 + c
    c <- g1 >>> 26
    g1 <- g1 &&& 0x3ffffffUL
    let mutable g2 = h2 + c
    c <- g2 >>> 26
    g2 <- g2 &&& 0x3ffffffUL
    let mutable g3 = h3 + c
    c <- g3 >>> 26
    g3 <- g3 &&& 0x3ffffffUL
    let g4 = h4 + c - (1UL <<< 26)
    let mask = (g4 >>> 63) - 1UL
    let nmask = ~~~mask
    h0 <- (h0 &&& nmask) ||| (g0 &&& mask)
    h1 <- (h1 &&& nmask) ||| (g1 &&& mask)
    h2 <- (h2 &&& nmask) ||| (g2 &&& mask)
    h3 <- (h3 &&& nmask) ||| (g3 &&& mask)
    h4 <- (h4 &&& nmask) ||| (g4 &&& mask)
    let f0 = ((h0) ||| (h1 <<< 26)) &&& 0xffffffffUL
    let f1 = ((h1 >>> 6) ||| (h2 <<< 20)) &&& 0xffffffffUL
    let f2 = ((h2 >>> 12) ||| (h3 <<< 14)) &&& 0xffffffffUL
    let f3 = ((h3 >>> 18) ||| (h4 <<< 8)) &&& 0xffffffffUL
    let mutable t0 = f0 + uint64 (rdU32 otk 16)
    let mutable t1 = f1 + uint64 (rdU32 otk 20) + (t0 >>> 32)
    let mutable t2 = f2 + uint64 (rdU32 otk 24) + (t1 >>> 32)
    let t3 = f3 + uint64 (rdU32 otk 28) + (t2 >>> 32)
    let tag = Array.zeroCreate<byte> 16
    wrU32 tag 0 (uint32 t0)
    wrU32 tag 4 (uint32 t1)
    wrU32 tag 8 (uint32 t2)
    wrU32 tag 12 (uint32 t3)
    tag

let private encodeNoiseNonce (n: uint64) : byte[] =
    let b = Array.zeroCreate<byte> 12
    wrU64 b 4 n
    b

let aeadEncrypt (key: byte[]) (nonceVal: uint64) (ad: byte[]) (plaintext: byte[]) : byte[] =
    let nonce = encodeNoiseNonce nonceVal
    let st = Array.zeroCreate<uint32> 16
    let work = Array.zeroCreate<uint32> 16
    let otk = Array.zeroCreate<byte> 64
    let ks = Array.zeroCreate<byte> 64
    chaChaInit st key 0u nonce
    chaChaBlock st work otk
    let ctLen = plaintext.Length
    let out = Array.zeroCreate<byte> (ctLen + RDB_AEAD_TAG_BYTES)
    let mutable ctr = 1u
    let mutable pos = 0
    while pos < ctLen do
        st.[12] <- ctr
        chaChaBlock st work ks
        let chunk = if ctLen - pos < 64 then ctLen - pos else 64
        for i = 0 to chunk - 1 do
            out.[pos + i] <- plaintext.[pos + i] ^^^ ks.[i]
        pos <- pos + chunk
        ctr <- ctr + 1u
    let acc = Array.zeroCreate<uint64> 14
    polyInit acc otk
    if ad.Length > 0 then polyUpdatePadded acc ad 0 ad.Length
    if ctLen > 0 then polyUpdatePadded acc out 0 ctLen
    let lens = Array.zeroCreate<byte> 16
    wrU64 lens 0 (uint64 ad.Length)
    wrU64 lens 8 (uint64 ctLen)
    polyBlock acc lens 1UL
    let tag = polyFinish acc otk
    copySlice tag 0 out ctLen RDB_AEAD_TAG_BYTES
    zeroizeBytes otk; zeroizeBytes ks
    out

let aeadDecrypt (key: byte[]) (nonceVal: uint64) (ad: byte[]) (ciphertextAndTag: byte[]) : Result<byte[], string> =
    if ciphertextAndTag.Length < RDB_AEAD_TAG_BYTES then
        Result.Error "aead_truncated"
    else
        let ctLen = ciphertextAndTag.Length - RDB_AEAD_TAG_BYTES
        let nonce = encodeNoiseNonce nonceVal
        let st = Array.zeroCreate<uint32> 16
        let work = Array.zeroCreate<uint32> 16
        let otk = Array.zeroCreate<byte> 64
        let ks = Array.zeroCreate<byte> 64
        chaChaInit st key 0u nonce
        chaChaBlock st work otk
        let acc = Array.zeroCreate<uint64> 14
        polyInit acc otk
        if ad.Length > 0 then polyUpdatePadded acc ad 0 ad.Length
        if ctLen > 0 then polyUpdatePadded acc ciphertextAndTag 0 ctLen
        let lens = Array.zeroCreate<byte> 16
        wrU64 lens 0 (uint64 ad.Length)
        wrU64 lens 8 (uint64 ctLen)
        polyBlock acc lens 1UL
        let expectedTag = polyFinish acc otk
        if not (ctEqualsSlice expectedTag 0 ciphertextAndTag ctLen RDB_AEAD_TAG_BYTES) then
            zeroizeBytes otk
            Result.Error "noise_auth_failed"
        else
            let pt = Array.zeroCreate<byte> ctLen
            let mutable ctr = 1u
            let mutable pos = 0
            while pos < ctLen do
                st.[12] <- ctr
                chaChaBlock st work ks
                let chunk = if ctLen - pos < 64 then ctLen - pos else 64
                for i = 0 to chunk - 1 do
                    pt.[pos + i] <- ciphertextAndTag.[pos + i] ^^^ ks.[i]
                pos <- pos + chunk
                ctr <- ctr + 1u
            zeroizeBytes otk; zeroizeBytes ks
            Result.Ok pt

// ============================================================================
// Pure-F# Mutual-Authenticated Noise_IK_25519_ChaChaPoly_BLAKE2s
// ============================================================================

type NoiseKeyPair = {
    PrivateKey: byte[]
    PublicKey: byte[]
}

/// Deterministic X25519 key pair derivation from a 32-byte seed / label.
let noiseKeyPairFromSeed (seedLabel: string) : NoiseKeyPair =
    let sk = blake2s [ asciiBytes "rbt-rdb1-key-v1:"; asciiBytes seedLabel ]
    sk.[0] <- sk.[0] &&& 248uy
    sk.[31] <- (sk.[31] &&& 127uy) ||| 64uy
    { PrivateKey = sk; PublicKey = x25519Base sk }

let private noiseProtocolName = asciiBytes "Noise_IK_25519_ChaChaPoly_BLAKE2s"
let private noisePrologue = asciiBytes "rbt-os:remote-display-barrier:v1"

let private noiseInitSymmetric (responderStaticPub: byte[]) : byte[] * byte[] =
    // Noise_IK: protocolName is 33 bytes (> 32), so h = HASH(protocolName), ck = h.
    let h0 = blake2s [ noiseProtocolName ]
    let h1 = blake2s [ h0; noisePrologue ]
    // IK pre-message: <- s (responder static public key mixed into h)
    let h2 = blake2s [ h1; responderStaticPub ]
    h0, h2

type NoiseInitiatorPending = {
    LocalStatic: NoiseKeyPair
    LocalEphemeral: NoiseKeyPair
    RemoteStaticPub: byte[]
    ChainingKey: byte[]
    HandshakeHash: byte[]
}

type NoiseTransport = {
    SendKey: byte[]
    RecvKey: byte[]
    HandshakeHash: byte[]
    RemoteStaticPub: byte[]
    mutable SendNonce: uint64
    mutable LastRecvNonce: uint64
    mutable HasReceived: bool
    mutable Revoked: bool
}

/// Initiator (Windows companion) writes Noise_IK message 1 (96 bytes):
///   -> e, es, s, ss, payload(empty)
let noiseCreateInitiation
    (localStatic: NoiseKeyPair)
    (ephemeralSeed: string)
    (responderStaticPub: byte[])
    : byte[] * NoiseInitiatorPending =
    let ck0, h0 = noiseInitSymmetric responderStaticPub
    let eph = noiseKeyPairFromSeed ("eph-i:" + ephemeralSeed)
    // e
    let h1 = blake2s [ h0; eph.PublicKey ]
    // es = DH(e_i, s_r)
    let es = x25519 eph.PrivateKey responderStaticPub
    let ck1, k1 = hkdfBlake2s2 ck0 es
    zeroizeBytes es
    // s (encrypted under k1, n=0, ad=h1 -> 32 + 16 = 48 bytes)
    let encS = aeadEncrypt k1 0UL h1 localStatic.PublicKey
    let h2 = blake2s [ h1; encS ]
    // ss = DH(s_i, s_r)
    let ss = x25519 localStatic.PrivateKey responderStaticPub
    let ck2, k2 = hkdfBlake2s2 ck1 ss
    zeroizeBytes ss
    // encrypted empty payload (16-byte tag)
    let encPayload = aeadEncrypt k2 0UL h2 [||]
    let h3 = blake2s [ h2; encPayload ]
    zeroizeBytes k1; zeroizeBytes k2
    let msg = Array.zeroCreate<byte> RDB_HANDSHAKE_INIT_BYTES
    copySlice eph.PublicKey 0 msg 0 32
    copySlice encS 0 msg 32 48
    copySlice encPayload 0 msg 80 16
    let pending : NoiseInitiatorPending = {
        LocalStatic = localStatic
        LocalEphemeral = eph
        RemoteStaticPub = Array.copy responderStaticPub
        ChainingKey = ck2
        HandshakeHash = h3
    }
    msg, pending

/// Responder (RBT-OS host) verifies Noise_IK message 1, checks `authorizePeerPub`,
/// and if allowed writes Noise_IK message 2 (48 bytes) + splits into NoiseTransport.
/// Unknown or tampered initiations are rejected FAIL-CLOSED with 0 reply bytes.
let noiseRespondToInitiation
    (responderStatic: NoiseKeyPair)
    (ephemeralSeed: string)
    (authorizePeerPub: byte[] -> bool)
    (initMsg: byte[])
    : Result<byte[] * NoiseTransport, string> =
    if initMsg.Length <> RDB_HANDSHAKE_INIT_BYTES then
        Result.Error "noise_init_bad_len"
    else
        let ck0, h0 = noiseInitSymmetric responderStatic.PublicKey
        let re = Array.zeroCreate<byte> 32
        copySlice initMsg 0 re 0 32
        let encS = Array.zeroCreate<byte> 48
        copySlice initMsg 32 encS 0 48
        let encPayload = Array.zeroCreate<byte> 16
        copySlice initMsg 80 encPayload 0 16
        // e
        let h1 = blake2s [ h0; re ]
        // es = DH(s_r, e_i)
        let es = x25519 responderStatic.PrivateKey re
        let ck1, k1 = hkdfBlake2s2 ck0 es
        zeroizeBytes es
        match aeadDecrypt k1 0UL h1 encS with
        | Result.Error _ ->
            zeroizeBytes k1
            Result.Error "noise_init_static_auth_failed"
        | Result.Ok remoteStaticPub ->
            zeroizeBytes k1
            if not (authorizePeerPub remoteStaticPub) then
                Result.Error "noise_untrusted_peer_key"
            else
                let h2 = blake2s [ h1; encS ]
                // ss = DH(s_r, s_i)
                let ss = x25519 responderStatic.PrivateKey remoteStaticPub
                let ck2, k2 = hkdfBlake2s2 ck1 ss
                zeroizeBytes ss
                match aeadDecrypt k2 0UL h2 encPayload with
                | Result.Error _ ->
                    zeroizeBytes k2
                    Result.Error "noise_init_payload_auth_failed"
                | Result.Ok _ ->
                    zeroizeBytes k2
                    let h3 = blake2s [ h2; encPayload ]
                    // Message 2: <- e, ee, se, payload(empty)
                    let ephR = noiseKeyPairFromSeed ("eph-r:" + ephemeralSeed)
                    let h4 = blake2s [ h3; ephR.PublicKey ]
                    let ee = x25519 ephR.PrivateKey re
                    let ck3, _ = hkdfBlake2s2 ck2 ee
                    zeroizeBytes ee
                    let se = x25519 ephR.PrivateKey remoteStaticPub
                    let ck4, k3 = hkdfBlake2s2 ck3 se
                    zeroizeBytes se
                    let encResp = aeadEncrypt k3 0UL h4 [||]
                    let h5 = blake2s [ h4; encResp ]
                    zeroizeBytes k3
                    // Split: c1 (initiator->responder), c2 (responder->initiator)
                    let c1, c2 = hkdfBlake2s2 ck4 [||]
                    let resp = Array.zeroCreate<byte> RDB_HANDSHAKE_RESP_BYTES
                    copySlice ephR.PublicKey 0 resp 0 32
                    copySlice encResp 0 resp 32 16
                    let transport : NoiseTransport = {
                        SendKey = c2
                        RecvKey = c1
                        HandshakeHash = h5
                        RemoteStaticPub = remoteStaticPub
                        SendNonce = 0UL
                        LastRecvNonce = 0UL
                        HasReceived = false
                        Revoked = false
                    }
                    Result.Ok (resp, transport)

/// Initiator (Windows companion) verifies Noise_IK message 2 and splits into NoiseTransport.
let noiseFinishInitiation
    (pending: NoiseInitiatorPending)
    (respMsg: byte[])
    : Result<NoiseTransport, string> =
    if respMsg.Length <> RDB_HANDSHAKE_RESP_BYTES then
        Result.Error "noise_resp_bad_len"
    else
        let reR = Array.zeroCreate<byte> 32
        copySlice respMsg 0 reR 0 32
        let encResp = Array.zeroCreate<byte> 16
        copySlice respMsg 32 encResp 0 16
        let h4 = blake2s [ pending.HandshakeHash; reR ]
        let ee = x25519 pending.LocalEphemeral.PrivateKey reR
        let ck3, _ = hkdfBlake2s2 pending.ChainingKey ee
        zeroizeBytes ee
        let se = x25519 pending.LocalStatic.PrivateKey reR
        let ck4, k3 = hkdfBlake2s2 ck3 se
        zeroizeBytes se
        match aeadDecrypt k3 0UL h4 encResp with
        | Result.Error _ ->
            zeroizeBytes k3
            Result.Error "noise_resp_auth_failed"
        | Result.Ok _ ->
            zeroizeBytes k3
            let h5 = blake2s [ h4; encResp ]
            let c1, c2 = hkdfBlake2s2 ck4 [||]
            Result.Ok {
                SendKey = c1
                RecvKey = c2
                HandshakeHash = h5
                RemoteStaticPub = Array.copy pending.RemoteStaticPub
                SendNonce = 0UL
                LastRecvNonce = 0UL
                HasReceived = false
                Revoked = false
            }

let noiseZeroizeTransport (t: NoiseTransport) : unit =
    t.Revoked <- true
    zeroizeBytes t.SendKey
    zeroizeBytes t.RecvKey

/// Seal plaintext into an authenticated RDB1 encrypted wire envelope:
///   [magic:u32][ver:u16][dir:u16][nonce:u64][ctLen:u32] || ChaCha20Poly1305(key, nonce, ad=hdr20, pt)
let noiseSealEnvelope (t: NoiseTransport) (direction: uint16) (plaintext: byte[]) : Result<byte[], string> =
    if t.Revoked then Result.Error "noise_transport_revoked"
    elif plaintext.Length > RDB_MAX_FRAME_PAYLOAD then Result.Error "rdb_payload_too_large"
    else
        let nonce = t.SendNonce
        t.SendNonce <- nonce + 1UL
        let hdr = Array.zeroCreate<byte> RDB_ENVELOPE_HDR_BYTES
        wrU32 hdr 0 RDB_MAGIC
        wrU16 hdr 4 RDB_PROTOCOL_VERSION
        wrU16 hdr 6 direction
        wrU64 hdr 8 nonce
        wrU32 hdr 16 (uint32 (plaintext.Length + RDB_AEAD_TAG_BYTES))
        let ct = aeadEncrypt t.SendKey nonce hdr plaintext
        let out = Array.zeroCreate<byte> (RDB_ENVELOPE_HDR_BYTES + ct.Length)
        copySlice hdr 0 out 0 RDB_ENVELOPE_HDR_BYTES
        copySlice ct 0 out RDB_ENVELOPE_HDR_BYTES ct.Length
        Result.Ok out

/// Open and authenticate an RDB1 encrypted wire envelope with strict anti-replay.
let noiseOpenEnvelope (t: NoiseTransport) (expectedDir: uint16) (envelope: byte[]) : Result<byte[], string> =
    if t.Revoked then Result.Error "noise_transport_revoked"
    elif envelope.Length < RDB_ENVELOPE_HDR_BYTES + RDB_AEAD_TAG_BYTES then
        Result.Error "rdb_envelope_truncated"
    else
        let magic = rdU32 envelope 0
        let ver = rdU16 envelope 4
        let dir = rdU16 envelope 6
        let nonce = rdU64 envelope 8
        let ctLen = int (rdU32 envelope 16)
        if magic <> RDB_MAGIC then Result.Error "rdb_bad_magic"
        elif ver <> RDB_PROTOCOL_VERSION then Result.Error "rdb_bad_version"
        elif dir <> expectedDir then Result.Error "rdb_wrong_direction"
        elif ctLen < RDB_AEAD_TAG_BYTES || ctLen > RDB_MAX_FRAME_PAYLOAD + RDB_AEAD_TAG_BYTES then
            Result.Error "rdb_bad_length"
        elif RDB_ENVELOPE_HDR_BYTES + ctLen <> envelope.Length then
            Result.Error "rdb_length_mismatch"
        elif t.HasReceived && nonce <= t.LastRecvNonce then
            Result.Error "noise_replay_rejected"
        else
            let hdr = Array.zeroCreate<byte> RDB_ENVELOPE_HDR_BYTES
            copySlice envelope 0 hdr 0 RDB_ENVELOPE_HDR_BYTES
            let ct = Array.zeroCreate<byte> ctLen
            copySlice envelope RDB_ENVELOPE_HDR_BYTES ct 0 ctLen
            match aeadDecrypt t.RecvKey nonce hdr ct with
            | Result.Error e -> Result.Error e
            | Result.Ok pt ->
                t.HasReceived <- true
                t.LastRecvNonce <- nonce
                Result.Ok pt

// ============================================================================
// Pure-F# Binary Serialization for HostToPeerMsg & PeerToHostMsg
// ============================================================================

let private writeStr (dst: byte[]) (pos: int) (s: string) : int =
    let bs = asciiBytes s
    let n = min 65535 bs.Length
    wrU16 dst pos (uint16 n)
    if n > 0 then copySlice bs 0 dst (pos + 2) n
    pos + 2 + n

let private readStr (src: byte[]) (pos: int) : Result<string * int, string> =
    if pos + 2 > src.Length then Result.Error "rdb_str_len_oob"
    else
        let n = int (rdU16 src pos)
        if pos + 2 + n > src.Length then Result.Error "rdb_str_data_oob"
        else Result.Ok (bytesToAscii src (pos + 2) n, pos + 2 + n)

let encodeHostMsg (msg: HostToPeerMsg) : byte[] =
    match msg with
    | PeerHelloAck (ver, slot, w, h, dpi) ->
        let slotLen = min 65535 slot.Length
        let b = Array.zeroCreate<byte> (1 + 2 + 2 + slotLen + 12)
        b.[0] <- MSG_H2P_HELLO_ACK
        wrU16 b 1 ver
        let p = writeStr b 3 slot
        wrI32 b p w
        wrI32 b (p + 4) h
        wrI32 b (p + 8) dpi
        b
    | WindowMap (wid, title, appId, x, y, w, h, codec, gen) ->
        let tLen = min 65535 title.Length
        let aLen = min 65535 appId.Length
        let b = Array.zeroCreate<byte> (1 + 8 + 2 + tLen + 2 + aLen + 16 + 1 + 8)
        b.[0] <- MSG_H2P_WINDOW_MAP
        wrI64 b 1 wid
        let p1 = writeStr b 9 title
        let p2 = writeStr b p1 appId
        wrI32 b p2 x; wrI32 b (p2 + 4) y; wrI32 b (p2 + 8) w; wrI32 b (p2 + 12) h
        b.[p2 + 16] <- remoteCodecToByte codec
        wrI64 b (p2 + 17) gen
        b
    | WindowUnmap (wid, gen, reason) ->
        let b = Array.zeroCreate<byte> 19
        b.[0] <- MSG_H2P_WINDOW_UNMAP
        wrI64 b 1 wid; wrI64 b 9 gen; wrU16 b 17 reason
        b
    | WindowGeometry (wid, x, y, w, h) ->
        let b = Array.zeroCreate<byte> 25
        b.[0] <- MSG_H2P_WINDOW_GEOMETRY
        wrI64 b 1 wid; wrI32 b 9 x; wrI32 b 13 y; wrI32 b 17 w; wrI32 b 21 h
        b
    | WindowFrame (wid, gen, seq, ptsUs, codec, isKey, dx, dy, dw, dh, bs) ->
        let hdrSize = 1 + 8 + 8 + 4 + 8 + 1 + 1 + 16 + 4
        let b = Array.zeroCreate<byte> (hdrSize + bs.Length)
        b.[0] <- MSG_H2P_WINDOW_FRAME
        wrI64 b 1 wid
        wrI64 b 9 gen
        wrU32 b 17 seq
        wrU64 b 21 ptsUs
        b.[29] <- remoteCodecToByte codec
        b.[30] <- if isKey then 1uy else 0uy
        wrI32 b 31 dx; wrI32 b 35 dy; wrI32 b 39 dw; wrI32 b 43 dh
        wrU32 b 47 (uint32 bs.Length)
        if bs.Length > 0 then copySlice bs 0 b hdrSize bs.Length
        b
    | BarrierEnter (x, y, mods, serial) ->
        let b = Array.zeroCreate<byte> 17
        b.[0] <- MSG_H2P_BARRIER_ENTER
        wrI32 b 1 x; wrI32 b 5 y; wrU32 b 9 mods; wrU32 b 13 serial
        b
    | BarrierLeave serial ->
        let b = Array.zeroCreate<byte> 5
        b.[0] <- MSG_H2P_BARRIER_LEAVE
        wrU32 b 1 serial
        b
    | BarrierPointer (x, y, btns, timeMs) ->
        let b = Array.zeroCreate<byte> 17
        b.[0] <- MSG_H2P_BARRIER_POINTER
        wrI32 b 1 x; wrI32 b 5 y; wrU32 b 9 btns; wrU32 b 13 timeMs
        b
    | BarrierKey (kc, pressed, mods, timeMs) ->
        let b = Array.zeroCreate<byte> 14
        b.[0] <- MSG_H2P_BARRIER_KEY
        wrU32 b 1 kc
        b.[5] <- if pressed then 1uy else 0uy
        wrU32 b 6 mods
        wrU32 b 10 timeMs
        b
    | ClipboardPasteGrant (grantId, mime, payload) ->
        let mLen = min 65535 mime.Length
        let b = Array.zeroCreate<byte> (1 + 8 + 2 + mLen + 4 + payload.Length)
        b.[0] <- MSG_H2P_CLIPBOARD_PASTE_GRANT
        wrU64 b 1 grantId
        let p = writeStr b 9 mime
        wrU32 b p (uint32 payload.Length)
        if payload.Length > 0 then copySlice payload 0 b (p + 4) payload.Length
        b
    | PeerRevoke reason ->
        let b = Array.zeroCreate<byte> 3
        b.[0] <- MSG_H2P_PEER_REVOKE
        wrU16 b 1 reason
        b

let decodeHostMsg (b: byte[]) : Result<HostToPeerMsg, string> =
    if b.Length < 1 then Result.Error "rdb_empty_msg"
    else
        let tag = b.[0]
        if tag = MSG_H2P_HELLO_ACK then
            if b.Length < 5 then Result.Error "rdb_hello_ack_oob"
            else
                let ver = rdU16 b 1
                match readStr b 3 with
                | Result.Error e -> Result.Error e
                | Result.Ok (slot, p) ->
                    if p + 12 > b.Length then Result.Error "rdb_hello_ack_tail_oob"
                    else Result.Ok (PeerHelloAck (ver, slot, rdI32 b p, rdI32 b (p + 4), rdI32 b (p + 8)))
        elif tag = MSG_H2P_WINDOW_MAP then
            if b.Length < 13 then Result.Error "rdb_wmap_oob"
            else
                let wid = rdI64 b 1
                match readStr b 9 with
                | Result.Error e -> Result.Error e
                | Result.Ok (title, p1) ->
                    match readStr b p1 with
                    | Result.Error e -> Result.Error e
                    | Result.Ok (appId, p2) ->
                        if p2 + 25 > b.Length then Result.Error "rdb_wmap_tail_oob"
                        else
                            match remoteCodecOfByte b.[p2 + 16] with
                            | None -> Result.Error "rdb_bad_codec"
                            | Some codec ->
                                Result.Ok (WindowMap (wid, title, appId, rdI32 b p2, rdI32 b (p2 + 4), rdI32 b (p2 + 8), rdI32 b (p2 + 12), codec, rdI64 b (p2 + 17)))
        elif tag = MSG_H2P_WINDOW_UNMAP then
            if b.Length < 19 then Result.Error "rdb_wunmap_oob"
            else Result.Ok (WindowUnmap (rdI64 b 1, rdI64 b 9, rdU16 b 17))
        elif tag = MSG_H2P_WINDOW_GEOMETRY then
            if b.Length < 25 then Result.Error "rdb_wgeom_oob"
            else Result.Ok (WindowGeometry (rdI64 b 1, rdI32 b 9, rdI32 b 13, rdI32 b 17, rdI32 b 21))
        elif tag = MSG_H2P_WINDOW_FRAME then
            if b.Length < 51 then Result.Error "rdb_wframe_oob"
            else
                match remoteCodecOfByte b.[29] with
                | None -> Result.Error "rdb_bad_codec"
                | Some codec ->
                    let bsLen = int (rdU32 b 47)
                    if bsLen < 0 || 51 + bsLen > b.Length then Result.Error "rdb_wframe_bs_oob"
                    else
                        let bs = Array.zeroCreate<byte> bsLen
                        if bsLen > 0 then copySlice b 51 bs 0 bsLen
                        Result.Ok (WindowFrame (rdI64 b 1, rdI64 b 9, rdU32 b 17, rdU64 b 21, codec, b.[30] <> 0uy, rdI32 b 31, rdI32 b 35, rdI32 b 39, rdI32 b 43, bs))
        elif tag = MSG_H2P_BARRIER_ENTER then
            if b.Length < 17 then Result.Error "rdb_benter_oob"
            else Result.Ok (BarrierEnter (rdI32 b 1, rdI32 b 5, rdU32 b 9, rdU32 b 13))
        elif tag = MSG_H2P_BARRIER_LEAVE then
            if b.Length < 5 then Result.Error "rdb_bleave_oob"
            else Result.Ok (BarrierLeave (rdU32 b 1))
        elif tag = MSG_H2P_BARRIER_POINTER then
            if b.Length < 17 then Result.Error "rdb_bptr_oob"
            else Result.Ok (BarrierPointer (rdI32 b 1, rdI32 b 5, rdU32 b 9, rdU32 b 13))
        elif tag = MSG_H2P_BARRIER_KEY then
            if b.Length < 14 then Result.Error "rdb_bkey_oob"
            else Result.Ok (BarrierKey (rdU32 b 1, b.[5] <> 0uy, rdU32 b 6, rdU32 b 10))
        elif tag = MSG_H2P_CLIPBOARD_PASTE_GRANT then
            if b.Length < 15 then Result.Error "rdb_paste_oob"
            else
                let gid = rdU64 b 1
                match readStr b 9 with
                | Result.Error e -> Result.Error e
                | Result.Ok (mime, p) ->
                    if p + 4 > b.Length then Result.Error "rdb_paste_len_oob"
                    else
                        let pLen = int (rdU32 b p)
                        if pLen < 0 || p + 4 + pLen > b.Length then Result.Error "rdb_paste_data_oob"
                        else
                            let payload = Array.zeroCreate<byte> pLen
                            if pLen > 0 then copySlice b (p + 4) payload 0 pLen
                            Result.Ok (ClipboardPasteGrant (gid, mime, payload))
        elif tag = MSG_H2P_PEER_REVOKE then
            if b.Length < 3 then Result.Error "rdb_revoke_oob"
            else Result.Ok (PeerRevoke (rdU16 b 1))
        else
            Result.Error "rdb_unknown_h2p_tag"

let encodePeerMsg (msg: PeerToHostMsg) : byte[] =
    match msg with
    | PeerHello (name, slot, w, h, dpi, mask) ->
        let nLen = min 65535 name.Length
        let sLen = min 65535 slot.Length
        let b = Array.zeroCreate<byte> (1 + 2 + nLen + 2 + sLen + 16)
        b.[0] <- MSG_P2H_HELLO
        let p1 = writeStr b 1 name
        let p2 = writeStr b p1 slot
        wrI32 b p2 w; wrI32 b (p2 + 4) h; wrI32 b (p2 + 8) dpi; wrU32 b (p2 + 12) mask
        b
    | EdgeReturn (edge, offsetCoord, timeMs) ->
        let b = Array.zeroCreate<byte> 10
        b.[0] <- MSG_P2H_EDGE_RETURN
        b.[1] <- edgeToByte edge
        wrI32 b 2 offsetCoord
        wrU32 b 6 timeMs
        b
    | WindowPointer (wid, gen, lx, ly, btns, timeMs) ->
        let b = Array.zeroCreate<byte> 33
        b.[0] <- MSG_P2H_WINDOW_POINTER
        wrI64 b 1 wid; wrI64 b 9 gen; wrI32 b 17 lx; wrI32 b 21 ly; wrU32 b 25 btns; wrU32 b 29 timeMs
        b
    | WindowKey (wid, gen, kc, pressed, mods, timeMs) ->
        let b = Array.zeroCreate<byte> 30
        b.[0] <- MSG_P2H_WINDOW_KEY
        wrI64 b 1 wid; wrI64 b 9 gen; wrU32 b 17 kc
        b.[21] <- if pressed then 1uy else 0uy
        wrU32 b 22 mods; wrU32 b 26 timeMs
        b
    | WindowResizeRequest (wid, gen, w, h) ->
        let b = Array.zeroCreate<byte> 25
        b.[0] <- MSG_P2H_WINDOW_RESIZE
        wrI64 b 1 wid; wrI64 b 9 gen; wrI32 b 17 w; wrI32 b 21 h
        b
    | WindowCloseRequest (wid, gen) ->
        let b = Array.zeroCreate<byte> 17
        b.[0] <- MSG_P2H_WINDOW_CLOSE
        wrI64 b 1 wid; wrI64 b 9 gen
        b
    | WindowFrameAck (wid, seq) ->
        let b = Array.zeroCreate<byte> 13
        b.[0] <- MSG_P2H_WINDOW_FRAME_ACK
        wrI64 b 1 wid; wrU32 b 9 seq
        b
    | ClipboardPasteRequest (wid, gen) ->
        let b = Array.zeroCreate<byte> 17
        b.[0] <- MSG_P2H_CLIPBOARD_PASTE_REQ
        wrI64 b 1 wid; wrI64 b 9 gen
        b
    | GlobalHotkeyAttempt (kc, mods) ->
        let b = Array.zeroCreate<byte> 9
        b.[0] <- MSG_P2H_GLOBAL_HOTKEY_ATTEMPT
        wrU32 b 1 kc; wrU32 b 5 mods
        b
    | PowerboxSpoofAttempt (actionCode, targetWinId) ->
        let b = Array.zeroCreate<byte> 13
        b.[0] <- MSG_P2H_POWERBOX_SPOOF_ATTEMPT
        wrU32 b 1 actionCode; wrI64 b 5 targetWinId
        b

let decodePeerMsg (b: byte[]) : Result<PeerToHostMsg, string> =
    if b.Length < 1 then Result.Error "rdb_empty_peer_msg"
    else
        let tag = b.[0]
        if tag = MSG_P2H_HELLO then
            match readStr b 1 with
            | Result.Error e -> Result.Error e
            | Result.Ok (name, p1) ->
                match readStr b p1 with
                | Result.Error e -> Result.Error e
                | Result.Ok (slot, p2) ->
                    if p2 + 16 > b.Length then Result.Error "rdb_phello_tail_oob"
                    else Result.Ok (PeerHello (name, slot, rdI32 b p2, rdI32 b (p2 + 4), rdI32 b (p2 + 8), rdU32 b (p2 + 12)))
        elif tag = MSG_P2H_EDGE_RETURN then
            if b.Length < 10 then Result.Error "rdb_edgeret_oob"
            else
                match edgeOfByte b.[1] with
                | None -> Result.Error "rdb_bad_edge"
                | Some edge -> Result.Ok (EdgeReturn (edge, rdI32 b 2, rdU32 b 6))
        elif tag = MSG_P2H_WINDOW_POINTER then
            if b.Length < 33 then Result.Error "rdb_wptr_oob"
            else Result.Ok (WindowPointer (rdI64 b 1, rdI64 b 9, rdI32 b 17, rdI32 b 21, rdU32 b 25, rdU32 b 29))
        elif tag = MSG_P2H_WINDOW_KEY then
            if b.Length < 30 then Result.Error "rdb_wkey_oob"
            else Result.Ok (WindowKey (rdI64 b 1, rdI64 b 9, rdU32 b 17, b.[21] <> 0uy, rdU32 b 22, rdU32 b 26))
        elif tag = MSG_P2H_WINDOW_RESIZE then
            if b.Length < 25 then Result.Error "rdb_wresize_oob"
            else Result.Ok (WindowResizeRequest (rdI64 b 1, rdI64 b 9, rdI32 b 17, rdI32 b 21))
        elif tag = MSG_P2H_WINDOW_CLOSE then
            if b.Length < 17 then Result.Error "rdb_wclose_oob"
            else Result.Ok (WindowCloseRequest (rdI64 b 1, rdI64 b 9))
        elif tag = MSG_P2H_WINDOW_FRAME_ACK then
            if b.Length < 13 then Result.Error "rdb_wack_oob"
            else Result.Ok (WindowFrameAck (rdI64 b 1, rdU32 b 9))
        elif tag = MSG_P2H_CLIPBOARD_PASTE_REQ then
            if b.Length < 17 then Result.Error "rdb_cpreq_oob"
            else Result.Ok (ClipboardPasteRequest (rdI64 b 1, rdI64 b 9))
        elif tag = MSG_P2H_GLOBAL_HOTKEY_ATTEMPT then
            if b.Length < 9 then Result.Error "rdb_ghotkey_oob"
            else Result.Ok (GlobalHotkeyAttempt (rdU32 b 1, rdU32 b 5))
        elif tag = MSG_P2H_POWERBOX_SPOOF_ATTEMPT then
            if b.Length < 13 then Result.Error "rdb_pbox_oob"
            else Result.Ok (PowerboxSpoofAttempt (rdU32 b 1, rdI64 b 5))
        else
            Result.Error "rdb_unknown_p2h_tag"

let sealHostMsg (t: NoiseTransport) (msg: HostToPeerMsg) : Result<byte[], string> =
    noiseSealEnvelope t RDB_DIR_HOST_TO_PEER (encodeHostMsg msg)

let openHostMsg (t: NoiseTransport) (envelope: byte[]) : Result<HostToPeerMsg, string> =
    match noiseOpenEnvelope t RDB_DIR_HOST_TO_PEER envelope with
    | Result.Error e -> Result.Error e
    | Result.Ok pt -> decodeHostMsg pt

let sealPeerMsg (t: NoiseTransport) (msg: PeerToHostMsg) : Result<byte[], string> =
    noiseSealEnvelope t RDB_DIR_PEER_TO_HOST (encodePeerMsg msg)

let openPeerMsg (t: NoiseTransport) (envelope: byte[]) : Result<PeerToHostMsg, string> =
    match noiseOpenEnvelope t RDB_DIR_PEER_TO_HOST envelope with
    | Result.Error e -> Result.Error e
    | Result.Ok pt -> decodePeerMsg pt

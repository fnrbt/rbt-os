[<AutoOpen>]
module WireGuardNetdev

// ============================================================================
// RBT-OS Zero-Copy WireGuard Virtual NIC Driver (drivers/network/wireguard.fs)
// ============================================================================
// 100% pure-F# freestanding WireGuard (`Noise_IKpsk2_25519_ChaChaPoly_BLAKE2s`)
// virtual NIC wired directly into `services/network/netdev.fs` (`NdVmDriver`
// `tx`/`rx`/`ctl`/`evt`, `ndHeadroom = 128`, `ndOffFrame`, `NetBuf` handles).
//
// Zero-copy invariants (data plane):
//   - TX: Inner IPv4 packet arrives in a `NetBuf` at `ndHeadroom = 128` (or
//     Ethernet+IPv4 with IP at `142`). ChaCha20-Poly1305 encrypts the payload
//     IN-PLACE directly in `NetBuf` memory, appends the 16B tag, prepends the
//     16B WireGuard header at `112` + 8B UDP at `104` + 20B IPv4 at `84` +
//     14B Eth at `70` (`ndOffFrame = 70`), and hands the EXACT SAME `NetBuf`
//     handle to the outer NIC `NdPort` (0 kCopy, 0 Array.blit, 0 page allocs).
//   - RX: Encrypted UDP/IPv4/Eth `NetBuf` arrives from the outer NIC at
//     `frameOff`. Verifies outer headers, checks session + RFC 6479 2048-bit
//     anti-replay window, authenticates & decrypts IN-PLACE directly in `NetBuf`
//     memory, advances `ndOffFrame += 58` (L3 raw IP) or writes 14B inner Eth
//     at `frameOff + 44` (L2 NdVmDriver), and hands the EXACT SAME `NetBuf`
//     handle to the inner `NdPort` / compartment (0 kCopy, 0 Array.blit, 0 allocs).
//
// Deployment modes:
//   1. Ring-0 kernel virtual NIC registration (`wgBindRing0` / `wgProc`):
//      registers via `ndVmRegister`, publishes link/stats on `evt`, services `ctl`.
//   2. Capability-scoped per-compartment binding (`WgCompartmentCap`):
//      binds a tunnel strictly to one app/VM `NdPort` with CIDR enforcement
//      and instant key-zeroizing revocation (`wgCompartmentRevoke`).
// ============================================================================

#if WG_STANDALONE
// Standalone NetBuf & NdVmDriver contract shim for host `dotnet fsi` and
// native `rbtc --run` verification (identical constants & handle semantics to
// `services/network/netdev.fs`).
let ndOffFlags = 0
let ndOffAux = 4
let ndOffDev = 8
let ndOffHdrs = 12
let ndOffHash = 16
let ndOffFrame = 20
let ndOffData = 24
let ndHeadroom = 128
let ndBufBytes = 2048 + ndHeadroom

let ndCtlMtu = 3
let ndCtlStats = 4
let ndCtlUnregAck = 5
let ndCtlRegResult = 7

type WgSimBuf =
    { Handle: int
      Mem: byte[]
      mutable Len: int
      mutable Flags: int
      mutable Aux: int
      mutable FrameOff: int
      mutable InUse: bool }

let mutable private wgSimPool : WgSimBuf[] = [||]
let mutable wgSimAllocCount = 0L
let mutable wgSimCopyCount = 0L

let wgSimPoolInit (count: int) =
    wgSimPool <-
        Array.init count (fun i ->
            { Handle = i + 1
              Mem = Array.zeroCreate<byte> ndBufBytes
              Len = 0
              Flags = 0
              Aux = 0
              FrameOff = 0
              InUse = false })
    wgSimAllocCount <- 0L
    wgSimCopyCount <- 0L

let wgSimBufAlloc () =
    let mutable found = 0
    let mutable i = 0
    while i < wgSimPool.Length && found = 0 do
        if not wgSimPool.[i].InUse then
            wgSimPool.[i].InUse <- true
            wgSimPool.[i].Len <- 0
            wgSimPool.[i].Flags <- 0
            wgSimPool.[i].Aux <- 0
            wgSimPool.[i].FrameOff <- 0
            found <- wgSimPool.[i].Handle
        i <- i + 1
    wgSimAllocCount <- wgSimAllocCount + 1L
    found

let wgSimBufRelease (h: int) =
    if h >= 1 && h <= wgSimPool.Length then
        wgSimPool.[h - 1].InUse <- false

let wgSimBufGet (h: int) = wgSimPool.[h - 1]

let ndFrameOff (h: int) =
    let o = wgSimPool.[h - 1].FrameOff
    if o > 0 then o else ndHeadroom

let ndSetFrameOff (h: int) (off: int) = wgSimPool.[h - 1].FrameOff <- off
let ndLen (h: int) = wgSimPool.[h - 1].Len
let ndSetLen (h: int) (n: int) = wgSimPool.[h - 1].Len <- n
let ndFlags (h: int) = wgSimPool.[h - 1].Flags
let ndSetFlags (h: int) (f: int) = wgSimPool.[h - 1].Flags <- f

type WgSimQueue =
    { Items: int[]
      mutable Head: int
      mutable Tail: int
      mutable Count: int }

let wgSimQueueCreate (cap: int) : WgSimQueue =
    { Items = Array.zeroCreate<int> cap; Head = 0; Tail = 0; Count = 0 }

let wgSimQueuePush (q: WgSimQueue) (v: int) : int =
    if q.Count >= q.Items.Length then 0
    else
        q.Items.[q.Tail] <- v
        q.Tail <- (q.Tail + 1) % q.Items.Length
        q.Count <- q.Count + 1
        1

let wgSimQueuePop (q: WgSimQueue) : int =
    if q.Count = 0 then 0
    else
        let v = q.Items.[q.Head]
        q.Head <- (q.Head + 1) % q.Items.Length
        q.Count <- q.Count - 1
        v

type NdVmDriver =
    { tx: WgSimQueue
      rx: WgSimQueue
      ctl: WgSimQueue
      evt: WgSimQueue }

type NdPort =
    { subnet: int
      device: NdVmDriver option
      mutable registered: bool
      mutable linkUp: int
      mutable linkMbps: int }

let ndVmPortCreate (subnet: int) : NdPort =
    let drv =
        { tx = wgSimQueueCreate 128
          rx = wgSimQueueCreate 128
          ctl = wgSimQueueCreate 16
          evt = wgSimQueueCreate 16 }
    { subnet = subnet; device = Some drv; registered = false; linkUp = 0; linkMbps = 0 }

let ndVmDevice (port: NdPort) = port.device
let ndVmRegister (port: NdPort) = port.registered <- true; 1
let ndVmLinkChange (drv: NdVmDriver) (up: int) (mbps: int) =
    wgSimQueuePush drv.evt ((up <<< 16) ||| (mbps &&& 0xFFFF))
let ndVmDeliver (drv: NdVmDriver) (h: int) = wgSimQueuePush drv.rx h
let ndVmStats (drv: NdVmDriver) (rxF: int) (txF: int) (_rxD: int) (_txD: int) =
    wgSimQueuePush drv.evt ((rxF <<< 16) ^^^ txF)
let ndVmUnregister (drv: NdVmDriver) = wgSimQueuePush drv.evt -1
let ndSendBuf (tx: WgSimQueue) (h: int) = wgSimQueuePush tx h
let bufRelease (h: int) = wgSimBufRelease h

let inline wgBufRd8 (h: int) (off: int) : byte = wgSimPool.[h - 1].Mem.[off]
let inline wgBufWr8 (h: int) (off: int) (v: byte) : unit = wgSimPool.[h - 1].Mem.[off] <- v
let inline wgBufCap (h: int) : int = wgSimPool.[h - 1].Mem.Length
#else
// Real RBT-OS kernel NetBuf memory accessors (zero copies: direct KPtr reads/writes).
let inline wgBufRd8 (h: int) (off: int) : byte = byte (kRd8 (bufAddrPtr h) (off * 1<bytes>))
let inline wgBufWr8 (h: int) (off: int) (v: byte) : unit = kWr8 (bufAddrPtr h) (off * 1<bytes>) (int v)
let inline wgBufCap (h: int) : int = bufCap h
#endif

// ============================================================================
// Pure-F# Freestanding WireGuard Crypto Core
// (BLAKE2s, X25519, ChaCha20-Poly1305 in-place on NetBuf & byte[], Noise IKpsk2)
// ============================================================================

let wgConstruction = "Noise_IKpsk2_25519_ChaChaPoly_BLAKE2s"
let wgIdentifier   = "WireGuard v1 zx2c4 Jason@zx2c4.com"
let wgLabelMac1    = "mac1----"

let wgMsgInitiation = 1uy
let wgMsgResponse   = 2uy
let wgMsgCookie     = 3uy
let wgMsgTransport  = 4uy

let wgHdrBytes = 16
let wgTagBytes = 16
let wgEthBytes = 14
let wgIpv4Bytes = 20
let wgUdpBytes = 8
let wgOuterHdrBytes = 58 // 14 (Eth) + 20 (IPv4) + 8 (UDP) + 16 (WG) = 58
let wgOuterEthOffL3 = 70 // ndHeadroom (128) - 58 = 70

let wgRekeyAfterMs  = 120_000L
let wgRejectAfterMs = 180_000L
let wgRejectAfterMessages = 0xFFFFFFFFFFFFFFFFUL - 8192UL

let inline private wgRotl32 (x: uint32) (n: int) : uint32 = (x <<< n) ||| (x >>> (32 - n))
let inline private wgRotr32 (x: uint32) (n: int) : uint32 = (x >>> n) ||| (x <<< (32 - n))

let private wgRd32le (b: byte[]) (o: int) : uint32 =
    uint32 b.[o] ||| (uint32 b.[o + 1] <<< 8) ||| (uint32 b.[o + 2] <<< 16) ||| (uint32 b.[o + 3] <<< 24)

let private wgWr32le (b: byte[]) (o: int) (v: uint32) : unit =
    b.[o] <- byte v; b.[o + 1] <- byte (v >>> 8); b.[o + 2] <- byte (v >>> 16); b.[o + 3] <- byte (v >>> 24)

let private wgRd64le (b: byte[]) (o: int) : uint64 =
    uint64 b.[o] ||| (uint64 b.[o + 1] <<< 8) ||| (uint64 b.[o + 2] <<< 16) ||| (uint64 b.[o + 3] <<< 24)
    ||| (uint64 b.[o + 4] <<< 32) ||| (uint64 b.[o + 5] <<< 40) ||| (uint64 b.[o + 6] <<< 48) ||| (uint64 b.[o + 7] <<< 56)

let private wgWr64le (b: byte[]) (o: int) (v: uint64) : unit =
    for i = 0 to 7 do b.[o + i] <- byte (v >>> (8 * i))

let private wgWr64be (b: byte[]) (o: int) (v: uint64) : unit =
    for i = 0 to 7 do b.[o + i] <- byte (v >>> (8 * (7 - i)))

let private wgWr32be (b: byte[]) (o: int) (v: uint32) : unit =
    b.[o] <- byte (v >>> 24); b.[o + 1] <- byte (v >>> 16); b.[o + 2] <- byte (v >>> 8); b.[o + 3] <- byte v

let private wgBufRd16be (h: int) (o: int) : int =
    (int (wgBufRd8 h o) <<< 8) ||| int (wgBufRd8 h (o + 1))

let private wgBufWr16be (h: int) (o: int) (v: int) : unit =
    wgBufWr8 h o (byte (v >>> 8))
    wgBufWr8 h (o + 1) (byte v)

let private wgBufRd32be (h: int) (o: int) : int =
    (int (wgBufRd8 h o) <<< 24)
    ||| (int (wgBufRd8 h (o + 1)) <<< 16)
    ||| (int (wgBufRd8 h (o + 2)) <<< 8)
    ||| int (wgBufRd8 h (o + 3))

let private wgBufWr32be (h: int) (o: int) (v: int) : unit =
    wgBufWr8 h o (byte (v >>> 24))
    wgBufWr8 h (o + 1) (byte (v >>> 16))
    wgBufWr8 h (o + 2) (byte (v >>> 8))
    wgBufWr8 h (o + 3) (byte v)

let private wgBufRd32le (h: int) (o: int) : uint32 =
    uint32 (wgBufRd8 h o)
    ||| (uint32 (wgBufRd8 h (o + 1)) <<< 8)
    ||| (uint32 (wgBufRd8 h (o + 2)) <<< 16)
    ||| (uint32 (wgBufRd8 h (o + 3)) <<< 24)

let private wgBufWr32le (h: int) (o: int) (v: uint32) : unit =
    wgBufWr8 h o (byte v)
    wgBufWr8 h (o + 1) (byte (v >>> 8))
    wgBufWr8 h (o + 2) (byte (v >>> 16))
    wgBufWr8 h (o + 3) (byte (v >>> 24))

let private wgBufRd64le (h: int) (o: int) : uint64 =
    uint64 (wgBufRd32le h o) ||| (uint64 (wgBufRd32le h (o + 4)) <<< 32)

let private wgBufWr64le (h: int) (o: int) (v: uint64) : unit =
    wgBufWr32le h o (uint32 v)
    wgBufWr32le h (o + 4) (uint32 (v >>> 32))

let private wgZeroize (b: byte[]) : unit =
    for i = 0 to b.Length - 1 do b.[i] <- 0uy

let private wgCtEqSlice (a: byte[]) (ao: int) (b: byte[]) (bo: int) (len: int) : bool =
    let mutable d = 0
    for i = 0 to len - 1 do d <- d ||| int (a.[ao + i] ^^^ b.[bo + i])
    d = 0

let private wgCtEqBuf (a: byte[]) (ao: int) (h: int) (bo: int) (len: int) : bool =
    let mutable d = 0
    for i = 0 to len - 1 do d <- d ||| int (a.[ao + i] ^^^ wgBufRd8 h (bo + i))
    d = 0

let private wgAscii (s: string) : byte[] =
    let b = Array.zeroCreate<byte> s.Length
    for i = 0 to s.Length - 1 do b.[i] <- byte s.[i]
    b

// ---- BLAKE2s (RFC 7693) ----

let private wgB2sIv =
    [| 0x6a09e667u; 0xbb67ae85u; 0x3c6ef372u; 0xa54ff53au
       0x510e527fu; 0x9b05688cu; 0x1f83d9abu; 0x5be0cd19u |]

let private wgB2sSigma =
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

let private wgB2sCompress (h: uint32[]) (v: uint32[]) (m: uint32[]) (blk: byte[]) (t: uint64) (last: bool) =
    for i = 0 to 15 do m.[i] <- wgRd32le blk (i * 4)
    for i = 0 to 7 do v.[i] <- h.[i]; v.[i + 8] <- wgB2sIv.[i]
    v.[12] <- v.[12] ^^^ uint32 t
    v.[13] <- v.[13] ^^^ uint32 (t >>> 32)
    if last then v.[14] <- ~~~v.[14]
    let inline g a b c d x y =
        v.[a] <- v.[a] + v.[b] + x; v.[d] <- wgRotr32 (v.[d] ^^^ v.[a]) 16
        v.[c] <- v.[c] + v.[d];     v.[b] <- wgRotr32 (v.[b] ^^^ v.[c]) 12
        v.[a] <- v.[a] + v.[b] + y; v.[d] <- wgRotr32 (v.[d] ^^^ v.[a]) 8
        v.[c] <- v.[c] + v.[d];     v.[b] <- wgRotr32 (v.[b] ^^^ v.[c]) 7
    for r = 0 to 9 do
        let s = wgB2sSigma.[r]
        g 0 4 8 12 m.[s.[0]] m.[s.[1]];   g 1 5 9 13 m.[s.[2]] m.[s.[3]]
        g 2 6 10 14 m.[s.[4]] m.[s.[5]];  g 3 7 11 15 m.[s.[6]] m.[s.[7]]
        g 0 5 10 15 m.[s.[8]] m.[s.[9]];  g 1 6 11 12 m.[s.[10]] m.[s.[11]]
        g 2 7 8 13 m.[s.[12]] m.[s.[13]]; g 3 4 9 14 m.[s.[14]] m.[s.[15]]
    for i = 0 to 7 do h.[i] <- h.[i] ^^^ v.[i] ^^^ v.[i + 8]

let wgBlake2sKeyed (key: byte[]) (outLen: int) (parts: byte[] list) : byte[] =
    let h = Array.copy wgB2sIv
    h.[0] <- h.[0] ^^^ (0x01010000u ||| (uint32 key.Length <<< 8) ||| uint32 outLen)
    let v = Array.zeroCreate<uint32> 16
    let m = Array.zeroCreate<uint32> 16
    let buf = Array.zeroCreate<byte> 64
    let mutable bufLen = 0
    let mutable total = 0UL
    if key.Length > 0 then
        for i = 0 to key.Length - 1 do buf.[i] <- key.[i]
        bufLen <- 64
    for p in parts do
        let mutable pos = 0
        while pos < p.Length do
            if bufLen = 64 then
                total <- total + 64UL
                wgB2sCompress h v m buf total false
                bufLen <- 0
            let space = 64 - bufLen
            let take = if p.Length - pos < space then p.Length - pos else space
            for i = 0 to take - 1 do buf.[bufLen + i] <- p.[pos + i]
            bufLen <- bufLen + take
            pos <- pos + take
    total <- total + uint64 bufLen
    for i = bufLen to 63 do buf.[i] <- 0uy
    wgB2sCompress h v m buf total true
    let tmp = Array.zeroCreate<byte> 32
    for i = 0 to 7 do wgWr32le tmp (i * 4) h.[i]
    let out = Array.zeroCreate<byte> outLen
    for i = 0 to outLen - 1 do out.[i] <- tmp.[i]
    out

let wgBlake2s (parts: byte[] list) : byte[] = wgBlake2sKeyed [||] 32 parts

let wgHmacBlake2s (key: byte[]) (data: byte[]) : byte[] =
    let k = Array.zeroCreate<byte> 64
    if key.Length > 64 then
        let hk = wgBlake2s [ key ]
        for i = 0 to 31 do k.[i] <- hk.[i]
    else
        for i = 0 to key.Length - 1 do k.[i] <- key.[i]
    let ipad = Array.zeroCreate<byte> 64
    let opad = Array.zeroCreate<byte> 64
    for i = 0 to 63 do
        ipad.[i] <- k.[i] ^^^ 0x36uy
        opad.[i] <- k.[i] ^^^ 0x5cuy
    wgBlake2s [ opad; wgBlake2s [ ipad; data ] ]

let wgHkdf (ck: byte[]) (ikm: byte[]) (numOut: int) : byte[][] =
    let tk = wgHmacBlake2s ck ikm
    let t1 = wgHmacBlake2s tk [| 1uy |]
    let t1p = Array.zeroCreate<byte> 33
    for i = 0 to 31 do t1p.[i] <- t1.[i]
    t1p.[32] <- 2uy
    let t2 = wgHmacBlake2s tk t1p
    if numOut = 2 then [| t1; t2 |]
    else
        let t2p = Array.zeroCreate<byte> 33
        for i = 0 to 31 do t2p.[i] <- t2.[i]
        t2p.[32] <- 3uy
        let t3 = wgHmacBlake2s tk t2p
        [| t1; t2; t3 |]

// ---- X25519 (RFC 7748, constant-time 16x16-bit int64 Montgomery ladder) ----

let private wgFeCarry (o: int64[]) =
    for i = 0 to 15 do
        o.[i] <- o.[i] + 65536L
        let c = o.[i] >>> 16
        if i < 15 then o.[i + 1] <- o.[i + 1] + c - 1L
        else o.[0] <- o.[0] + 38L * (c - 1L)
        o.[i] <- o.[i] - (c <<< 16)

let private wgFeSwap (p: int64[]) (q: int64[]) (b: int64) =
    let c = ~~~(b - 1L)
    for i = 0 to 15 do
        let t = c &&& (p.[i] ^^^ q.[i])
        p.[i] <- p.[i] ^^^ t
        q.[i] <- q.[i] ^^^ t

let private wgFeMul (o: int64[]) (a: int64[]) (b: int64[]) =
    let t = Array.zeroCreate<int64> 31
    for i = 0 to 15 do
        let ai = a.[i]
        for j = 0 to 15 do t.[i + j] <- t.[i + j] + ai * b.[j]
    for i = 0 to 14 do t.[i] <- t.[i] + 38L * t.[i + 16]
    for i = 0 to 15 do o.[i] <- t.[i]
    wgFeCarry o; wgFeCarry o

let private wgFeSq (o: int64[]) (a: int64[]) = wgFeMul o a a

let private wgFeInv (o: int64[]) (inp: int64[]) =
    let c = Array.zeroCreate<int64> 16
    for i = 0 to 15 do c.[i] <- inp.[i]
    for a = 253 downto 0 do
        wgFeSq c c
        if a <> 2 && a <> 4 then wgFeMul c c inp
    for i = 0 to 15 do o.[i] <- c.[i]

let wgX25519 (scalar: byte[]) (uCoord: byte[]) : byte[] =
    let z = Array.copy scalar
    z.[0] <- z.[0] &&& 248uy
    z.[31] <- (z.[31] &&& 127uy) ||| 64uy
    let x = Array.zeroCreate<int64> 16
    for i = 0 to 15 do x.[i] <- int64 uCoord.[2 * i] + (int64 uCoord.[2 * i + 1] <<< 8)
    x.[15] <- x.[15] &&& 0x7fffL
    let a = Array.zeroCreate<int64> 16
    let b = Array.zeroCreate<int64> 16
    let c = Array.zeroCreate<int64> 16
    let d = Array.zeroCreate<int64> 16
    let e = Array.zeroCreate<int64> 16
    let f = Array.zeroCreate<int64> 16
    let a24 = Array.zeroCreate<int64> 16
    a24.[0] <- 0xdb41L; a24.[1] <- 1L
    a.[0] <- 1L; d.[0] <- 1L
    for i = 0 to 15 do b.[i] <- x.[i]
    let mutable swap = 0L
    for i = 254 downto 0 do
        let r = int64 ((z.[i >>> 3] >>> (i &&& 7)) &&& 1uy)
        swap <- swap ^^^ r
        wgFeSwap a b swap; wgFeSwap c d swap
        swap <- r
        for k = 0 to 15 do e.[k] <- a.[k] + c.[k]; a.[k] <- a.[k] - c.[k]; c.[k] <- b.[k] + d.[k]; b.[k] <- b.[k] - d.[k]
        wgFeSq d e; wgFeSq f a; wgFeMul a c a; wgFeMul c b e
        for k = 0 to 15 do e.[k] <- a.[k] + c.[k]; a.[k] <- a.[k] - c.[k]
        wgFeSq b a
        for k = 0 to 15 do c.[k] <- d.[k] - f.[k]
        wgFeMul a c a24
        for k = 0 to 15 do a.[k] <- a.[k] + d.[k]
        wgFeMul c c a; wgFeMul a d f; wgFeMul d b x; wgFeSq b e
    wgFeSwap a b swap; wgFeSwap c d swap
    wgFeInv c c; wgFeMul a a c
    let t = Array.copy a
    let m = Array.zeroCreate<int64> 16
    wgFeCarry t; wgFeCarry t; wgFeCarry t
    for _ = 0 to 1 do
        m.[0] <- t.[0] - 0xffedL
        for i = 1 to 14 do
            m.[i] <- t.[i] - 0xffffL - ((m.[i - 1] >>> 16) &&& 1L)
            m.[i - 1] <- m.[i - 1] &&& 0xffffL
        m.[15] <- t.[15] - 0x7fffL - ((m.[14] >>> 16) &&& 1L)
        let borrow = (m.[15] >>> 16) &&& 1L
        m.[14] <- m.[14] &&& 0xffffL
        wgFeSwap t m (1L - borrow)
    let out = Array.zeroCreate<byte> 32
    for i = 0 to 15 do
        out.[2 * i] <- byte (t.[i] &&& 0xffL)
        out.[2 * i + 1] <- byte (t.[i] >>> 8)
    wgZeroize z
    out

let private wgX25519BasePt =
    let b = Array.zeroCreate<byte> 32
    b.[0] <- 9uy
    b

let wgX25519Base (sk: byte[]) : byte[] = wgX25519 sk wgX25519BasePt

// ---- Zero-Allocation In-Place ChaCha20-Poly1305 (directly on NetBuf & byte[]) ----

type WgChaChaScratch =
    { State: uint32[]    // 16
      Work: uint32[]     // 16
      Block: byte[]      // 64
      Otk: byte[]        // 64
      Tag: byte[]        // 16
      Nonce: byte[]      // 12
      PolyBuf: byte[]    // 16
      PolyAcc: uint64[] } // 14

let wgCreateScratch () : WgChaChaScratch =
    { State = Array.zeroCreate<uint32> 16
      Work = Array.zeroCreate<uint32> 16
      Block = Array.zeroCreate<byte> 64
      Otk = Array.zeroCreate<byte> 64
      Tag = Array.zeroCreate<byte> 16
      Nonce = Array.zeroCreate<byte> 12
      PolyBuf = Array.zeroCreate<byte> 16
      PolyAcc = Array.zeroCreate<uint64> 14 }

let wgZeroizeScratch (sc: WgChaChaScratch) =
    for i = 0 to 15 do sc.State.[i] <- 0u; sc.Work.[i] <- 0u
    for i = 0 to 13 do sc.PolyAcc.[i] <- 0UL
    wgZeroize sc.Block; wgZeroize sc.Otk; wgZeroize sc.Tag; wgZeroize sc.Nonce; wgZeroize sc.PolyBuf

let private wgChaChaBlock (st: uint32[]) (w: uint32[]) (out64: byte[]) =
    for i = 0 to 15 do w.[i] <- st.[i]
    let inline qr a b c d =
        w.[a] <- w.[a] + w.[b]; w.[d] <- wgRotl32 (w.[d] ^^^ w.[a]) 16
        w.[c] <- w.[c] + w.[d]; w.[b] <- wgRotl32 (w.[b] ^^^ w.[c]) 12
        w.[a] <- w.[a] + w.[b]; w.[d] <- wgRotl32 (w.[d] ^^^ w.[a]) 8
        w.[c] <- w.[c] + w.[d]; w.[b] <- wgRotl32 (w.[b] ^^^ w.[c]) 7
    for _ = 0 to 9 do
        qr 0 4 8 12; qr 1 5 9 13; qr 2 6 10 14; qr 3 7 11 15
        qr 0 5 10 15; qr 1 6 11 12; qr 2 7 8 13; qr 3 4 9 14
    for i = 0 to 15 do wgWr32le out64 (i * 4) (w.[i] + st.[i])

let private wgChaChaInit (st: uint32[]) (key: byte[]) (counter: uint32) (nonce: byte[]) =
    st.[0] <- 0x61707865u; st.[1] <- 0x3320646eu; st.[2] <- 0x79622d32u; st.[3] <- 0x6b206574u
    for i = 0 to 7 do st.[4 + i] <- wgRd32le key (i * 4)
    st.[12] <- counter
    st.[13] <- wgRd32le nonce 0; st.[14] <- wgRd32le nonce 4; st.[15] <- wgRd32le nonce 8

let private wgEncodeNonce (n: uint64) (dst: byte[]) =
    dst.[0] <- 0uy; dst.[1] <- 0uy; dst.[2] <- 0uy; dst.[3] <- 0uy
    wgWr64le dst 4 n

let private wgPolyBlockWords (acc: uint64[]) (m0: uint64) (m1: uint64) (m2: uint64) (m3: uint64) =
    let h0 = acc.[0] + (m0 &&& 0x3ffffffUL)
    let h1 = acc.[1] + (((m0 >>> 26) ||| (m1 <<< 6)) &&& 0x3ffffffUL)
    let h2 = acc.[2] + (((m1 >>> 20) ||| (m2 <<< 12)) &&& 0x3ffffffUL)
    let h3 = acc.[3] + (((m2 >>> 14) ||| (m3 <<< 18)) &&& 0x3ffffffUL)
    let h4 = acc.[4] + ((m3 >>> 8) ||| (1UL <<< 24))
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
    d1 <- d1 + c; c <- d1 >>> 26
    let mutable nh1 = d1 &&& 0x3ffffffUL
    d2 <- d2 + c; c <- d2 >>> 26
    let nh2 = d2 &&& 0x3ffffffUL
    d3 <- d3 + c; c <- d3 >>> 26
    let nh3 = d3 &&& 0x3ffffffUL
    d4 <- d4 + c; c <- d4 >>> 26
    let nh4 = d4 &&& 0x3ffffffUL
    nh0 <- nh0 + c * 5UL; c <- nh0 >>> 26; nh0 <- nh0 &&& 0x3ffffffUL
    nh1 <- nh1 + c
    acc.[0] <- nh0; acc.[1] <- nh1; acc.[2] <- nh2; acc.[3] <- nh3; acc.[4] <- nh4

let private wgPolyInit (acc: uint64[]) (otk: byte[]) =
    let t0 = wgRd32le otk 0
    let t1 = wgRd32le otk 4
    let t2 = wgRd32le otk 8
    let t3 = wgRd32le otk 12
    let r0 = uint64 (t0 &&& 0x03ffffffu)
    let r1 = uint64 (((t0 >>> 26) ||| (t1 <<< 6)) &&& 0x03ffff03u)
    let r2 = uint64 (((t1 >>> 20) ||| (t2 <<< 12)) &&& 0x03ffc0ffu)
    let r3 = uint64 (((t2 >>> 14) ||| (t3 <<< 18)) &&& 0x03f03fffu)
    let r4 = uint64 ((t3 >>> 8) &&& 0x000fffffu)
    acc.[0] <- 0UL; acc.[1] <- 0UL; acc.[2] <- 0UL; acc.[3] <- 0UL; acc.[4] <- 0UL
    acc.[5] <- r0; acc.[6] <- r1; acc.[7] <- r2; acc.[8] <- r3; acc.[9] <- r4
    acc.[10] <- r1 * 5UL; acc.[11] <- r2 * 5UL; acc.[12] <- r3 * 5UL; acc.[13] <- r4 * 5UL

let private wgPolyFinishToBytes (acc: uint64[]) (otk: byte[]) (dst: byte[]) (dstOff: int) =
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
    let f0 = ((h0 ||| (h1 <<< 26)) &&& 0xffffffffUL) + uint64 (wgRd32le otk 16)
    let f1 = (((h1 >>> 6) ||| (h2 <<< 20)) &&& 0xffffffffUL) + uint64 (wgRd32le otk 20) + (f0 >>> 32)
    let f2 = (((h2 >>> 12) ||| (h3 <<< 14)) &&& 0xffffffffUL) + uint64 (wgRd32le otk 24) + (f1 >>> 32)
    let f3 = (((h3 >>> 18) ||| (h4 <<< 8)) &&& 0xffffffffUL) + uint64 (wgRd32le otk 28) + (f2 >>> 32)
    wgWr32le dst dstOff (uint32 f0)
    wgWr32le dst (dstOff + 4) (uint32 f1)
    wgWr32le dst (dstOff + 8) (uint32 f2)
    wgWr32le dst (dstOff + 12) (uint32 f3)

/// Zero-copy ChaCha20-Poly1305 IN-PLACE directly on a `NetBuf` handle `h` (0 copies, 0 allocs).
/// Encrypts `NetBuf[dataOff .. dataOff + dataLen - 1]` and writes 16-byte tag at `dataOff + dataLen`.
let wgChaChaPolyEncryptNetBufInPlace
    (sc: WgChaChaScratch) (key: byte[]) (nonceVal: uint64)
    (h: int) (dataOff: int) (dataLen: int) : unit =
    wgEncodeNonce nonceVal sc.Nonce
    wgChaChaInit sc.State key 0u sc.Nonce
    wgChaChaBlock sc.State sc.Work sc.Otk
    // Encrypt in-place directly on NetBuf memory (counter = 1..).
    if dataLen > 0 then
        wgChaChaInit sc.State key 1u sc.Nonce
        let mutable pos = 0
        while pos < dataLen do
            wgChaChaBlock sc.State sc.Work sc.Block
            sc.State.[12] <- sc.State.[12] + 1u
            let take = if dataLen - pos < 64 then dataLen - pos else 64
            for i = 0 to take - 1 do
                let idx = dataOff + pos + i
                wgBufWr8 h idx (wgBufRd8 h idx ^^^ sc.Block.[i])
            pos <- pos + take
    // Poly1305 over empty AAD + ciphertext directly from NetBuf memory.
    let acc = sc.PolyAcc
    wgPolyInit acc sc.Otk
    let mutable pos = 0
    while pos + 16 <= dataLen do
        let p = dataOff + pos
        wgPolyBlockWords acc
            (uint64 (wgBufRd32le h p))
            (uint64 (wgBufRd32le h (p + 4)))
            (uint64 (wgBufRd32le h (p + 8)))
            (uint64 (wgBufRd32le h (p + 12)))
        pos <- pos + 16
    let rem = dataLen - pos
    if rem > 0 then
        for i = 0 to rem - 1 do sc.PolyBuf.[i] <- wgBufRd8 h (dataOff + pos + i)
        for i = rem to 15 do sc.PolyBuf.[i] <- 0uy
        wgPolyBlockWords acc
            (uint64 (wgRd32le sc.PolyBuf 0))
            (uint64 (wgRd32le sc.PolyBuf 4))
            (uint64 (wgRd32le sc.PolyBuf 8))
            (uint64 (wgRd32le sc.PolyBuf 12))
    wgWr64le sc.PolyBuf 0 0UL
    wgWr64le sc.PolyBuf 8 (uint64 dataLen)
    wgPolyBlockWords acc
        (uint64 (wgRd32le sc.PolyBuf 0))
        (uint64 (wgRd32le sc.PolyBuf 4))
        (uint64 (wgRd32le sc.PolyBuf 8))
        (uint64 (wgRd32le sc.PolyBuf 12))
    wgPolyFinishToBytes acc sc.Otk sc.Tag 0
    for i = 0 to 15 do wgBufWr8 h (dataOff + dataLen + i) sc.Tag.[i]

/// Zero-copy ChaCha20-Poly1305 decryption IN-PLACE directly on a `NetBuf` handle `h` (0 copies, 0 allocs).
/// Verifies 16-byte tag at `dataOff + plainLen` in constant time BEFORE touching payload.
let wgChaChaPolyDecryptNetBufInPlace
    (sc: WgChaChaScratch) (key: byte[]) (nonceVal: uint64)
    (h: int) (dataOff: int) (plainLen: int) : bool =
    if plainLen < 0 || dataOff < 0 || dataOff + plainLen + 16 > wgBufCap h then false
    else
        wgEncodeNonce nonceVal sc.Nonce
        wgChaChaInit sc.State key 0u sc.Nonce
        wgChaChaBlock sc.State sc.Work sc.Otk
        let acc = sc.PolyAcc
        wgPolyInit acc sc.Otk
        let mutable pos = 0
        while pos + 16 <= plainLen do
            let p = dataOff + pos
            wgPolyBlockWords acc
                (uint64 (wgBufRd32le h p))
                (uint64 (wgBufRd32le h (p + 4)))
                (uint64 (wgBufRd32le h (p + 8)))
                (uint64 (wgBufRd32le h (p + 12)))
            pos <- pos + 16
        let rem = plainLen - pos
        if rem > 0 then
            for i = 0 to rem - 1 do sc.PolyBuf.[i] <- wgBufRd8 h (dataOff + pos + i)
            for i = rem to 15 do sc.PolyBuf.[i] <- 0uy
            wgPolyBlockWords acc
                (uint64 (wgRd32le sc.PolyBuf 0))
                (uint64 (wgRd32le sc.PolyBuf 4))
                (uint64 (wgRd32le sc.PolyBuf 8))
                (uint64 (wgRd32le sc.PolyBuf 12))
        wgWr64le sc.PolyBuf 0 0UL
        wgWr64le sc.PolyBuf 8 (uint64 plainLen)
        wgPolyBlockWords acc
            (uint64 (wgRd32le sc.PolyBuf 0))
            (uint64 (wgRd32le sc.PolyBuf 4))
            (uint64 (wgRd32le sc.PolyBuf 8))
            (uint64 (wgRd32le sc.PolyBuf 12))
        wgPolyFinishToBytes acc sc.Otk sc.Tag 0
        if not (wgCtEqBuf sc.Tag 0 h (dataOff + plainLen) 16) then false
        else
            if plainLen > 0 then
                wgChaChaInit sc.State key 1u sc.Nonce
                let mutable cpos = 0
                while cpos < plainLen do
                    wgChaChaBlock sc.State sc.Work sc.Block
                    sc.State.[12] <- sc.State.[12] + 1u
                    let take = if plainLen - cpos < 64 then plainLen - cpos else 64
                    for i = 0 to take - 1 do
                        let idx = dataOff + cpos + i
                        wgBufWr8 h idx (wgBufRd8 h idx ^^^ sc.Block.[i])
                    cpos <- cpos + take
            true

/// Byte-array AEAD helpers (used only during infrequent 148B/92B Noise IKpsk2 handshakes).
let private wgAeadBytes (encrypt: bool) (key: byte[]) (nonceVal: uint64) (ad: byte[]) (inp: byte[]) : byte[] option =
    let sc = wgCreateScratch ()
    wgEncodeNonce nonceVal sc.Nonce
    wgChaChaInit sc.State key 0u sc.Nonce
    wgChaChaBlock sc.State sc.Work sc.Otk
    let feedBytes (src: byte[]) (len: int) =
        let mutable pos = 0
        while pos + 16 <= len do
            wgPolyBlockWords sc.PolyAcc
                (uint64 (wgRd32le src pos))
                (uint64 (wgRd32le src (pos + 4)))
                (uint64 (wgRd32le src (pos + 8)))
                (uint64 (wgRd32le src (pos + 12)))
            pos <- pos + 16
        let rem = len - pos
        if rem > 0 then
            for i = 0 to rem - 1 do sc.PolyBuf.[i] <- src.[pos + i]
            for i = rem to 15 do sc.PolyBuf.[i] <- 0uy
            wgPolyBlockWords sc.PolyAcc
                (uint64 (wgRd32le sc.PolyBuf 0))
                (uint64 (wgRd32le sc.PolyBuf 4))
                (uint64 (wgRd32le sc.PolyBuf 8))
                (uint64 (wgRd32le sc.PolyBuf 12))
    let xorBytes (buf: byte[]) (len: int) =
        wgChaChaInit sc.State key 1u sc.Nonce
        let mutable pos = 0
        while pos < len do
            wgChaChaBlock sc.State sc.Work sc.Block
            sc.State.[12] <- sc.State.[12] + 1u
            let take = if len - pos < 64 then len - pos else 64
            for i = 0 to take - 1 do buf.[pos + i] <- buf.[pos + i] ^^^ sc.Block.[i]
            pos <- pos + take
    if encrypt then
        let out = Array.zeroCreate<byte> (inp.Length + 16)
        for i = 0 to inp.Length - 1 do out.[i] <- inp.[i]
        if inp.Length > 0 then xorBytes out inp.Length
        wgPolyInit sc.PolyAcc sc.Otk
        if ad.Length > 0 then feedBytes ad ad.Length
        if inp.Length > 0 then feedBytes out inp.Length
        wgWr64le sc.PolyBuf 0 (uint64 ad.Length)
        wgWr64le sc.PolyBuf 8 (uint64 inp.Length)
        wgPolyBlockWords sc.PolyAcc
            (uint64 (wgRd32le sc.PolyBuf 0))
            (uint64 (wgRd32le sc.PolyBuf 4))
            (uint64 (wgRd32le sc.PolyBuf 8))
            (uint64 (wgRd32le sc.PolyBuf 12))
        wgPolyFinishToBytes sc.PolyAcc sc.Otk out inp.Length
        wgZeroizeScratch sc
        Some out
    else
        if inp.Length < 16 then
            wgZeroizeScratch sc
            None
        else
            let plainLen = inp.Length - 16
            wgPolyInit sc.PolyAcc sc.Otk
            if ad.Length > 0 then feedBytes ad ad.Length
            if plainLen > 0 then feedBytes inp plainLen
            wgWr64le sc.PolyBuf 0 (uint64 ad.Length)
            wgWr64le sc.PolyBuf 8 (uint64 plainLen)
            wgPolyBlockWords sc.PolyAcc
                (uint64 (wgRd32le sc.PolyBuf 0))
                (uint64 (wgRd32le sc.PolyBuf 4))
                (uint64 (wgRd32le sc.PolyBuf 8))
                (uint64 (wgRd32le sc.PolyBuf 12))
            wgPolyFinishToBytes sc.PolyAcc sc.Otk sc.Tag 0
            if not (wgCtEqSlice sc.Tag 0 inp plainLen 16) then
                wgZeroizeScratch sc
                None
            else
                let out = Array.zeroCreate<byte> plainLen
                for i = 0 to plainLen - 1 do out.[i] <- inp.[i]
                if plainLen > 0 then xorBytes out plainLen
                wgZeroizeScratch sc
                Some out

// ---- Entropy (RDSEED/RDRAND under RBT-OS; ChaCha20-DRBG fallback) ----

let mutable private wgRngCounter = 1UL
let private wgRngKey =
    let k = wgBlake2s [ wgAscii "rbt-os-wireguard-netdev-drbg-v1" ]
    k

let wgRandomBytes (len: int) : byte[] =
    let out = Array.zeroCreate<byte> len
#if !WG_STANDALONE
    let h = cryptoCtxNew (if len < 64 then 64 else len)
    let ok = if bufRaw h <> 0 then cryptoRandom (bufAddrK h) len else 0
    if ok = 1 then
        let ptr = bufAddrK h
        for i = 0 to len - 1 do out.[i] <- byte (kRd8 ptr (i * 1<bytes>))
        cryptoCtxFree h
        out
    else
        if bufRaw h <> 0 then cryptoCtxFree h
        let sc = wgCreateScratch ()
        let tsc = uint64 (cpuRdtsc ())
        wgEncodeNonce (wgRngCounter ^^^ tsc) sc.Nonce
        wgRngCounter <- wgRngCounter + 1UL
        wgChaChaInit sc.State wgRngKey 0u sc.Nonce
        wgChaChaBlock sc.State sc.Work sc.Otk
        wgChaChaInit sc.State wgRngKey 1u sc.Nonce
        let mutable pos = 0
        while pos < len do
            wgChaChaBlock sc.State sc.Work sc.Block
            sc.State.[12] <- sc.State.[12] + 1u
            let take = if len - pos < 64 then len - pos else 64
            for i = 0 to take - 1 do out.[pos + i] <- sc.Block.[i]
            pos <- pos + take
        for i = 0 to 31 do wgRngKey.[i] <- sc.Otk.[i]
        wgZeroizeScratch sc
        out
#else
    let sc = wgCreateScratch ()
    wgEncodeNonce wgRngCounter sc.Nonce
    wgRngCounter <- wgRngCounter + 1UL
    wgChaChaInit sc.State wgRngKey 0u sc.Nonce
    wgChaChaBlock sc.State sc.Work sc.Otk
    wgChaChaInit sc.State wgRngKey 1u sc.Nonce
    let mutable pos = 0
    while pos < len do
        wgChaChaBlock sc.State sc.Work sc.Block
        sc.State.[12] <- sc.State.[12] + 1u
        let take = if len - pos < 64 then len - pos else 64
        for i = 0 to take - 1 do out.[pos + i] <- sc.Block.[i]
        pos <- pos + take
    for i = 0 to 31 do wgRngKey.[i] <- sc.Otk.[i]
    wgZeroizeScratch sc
    out
#endif

// ---- RFC 6479 2048-bit Anti-Replay Sliding Window (0 allocs) ----

type WgReplayWindow =
    { Words: uint64[]
      mutable MaxCounter: uint64
      mutable Started: bool }

let wgReplayCreate () : WgReplayWindow =
    { Words = Array.zeroCreate<uint64> 32; MaxCounter = 0UL; Started = false }

let wgReplayWouldAccept (rw: WgReplayWindow) (counter: uint64) : bool =
    if not rw.Started then true
    elif counter > rw.MaxCounter then true
    else
        let diff = rw.MaxCounter - counter
        if diff >= 2048UL then false
        else
            let wIdx = int ((counter >>> 6) &&& 31UL)
            let bIdx = int (counter &&& 63UL)
            (rw.Words.[wIdx] &&& (1UL <<< bIdx)) = 0UL

let wgReplayAccept (rw: WgReplayWindow) (counter: uint64) : bool =
    if not rw.Started then
        rw.Started <- true
        rw.MaxCounter <- counter
        rw.Words.[int ((counter >>> 6) &&& 31UL)] <- 1UL <<< int (counter &&& 63UL)
        true
    elif counter > rw.MaxCounter then
        let diff = counter - rw.MaxCounter
        if diff >= 2048UL then
            for i = 0 to 31 do rw.Words.[i] <- 0UL
        else
            let oldBlk = rw.MaxCounter >>> 6
            let newBlk = counter >>> 6
            let clr = int (newBlk - oldBlk)
            let lim = if clr > 32 then 32 else clr
            for k = 1 to lim do
                rw.Words.[int ((oldBlk + uint64 k) &&& 31UL)] <- 0UL
        rw.MaxCounter <- counter
        let wIdx = int ((counter >>> 6) &&& 31UL)
        rw.Words.[wIdx] <- rw.Words.[wIdx] ||| (1UL <<< int (counter &&& 63UL))
        true
    else
        let diff = rw.MaxCounter - counter
        if diff >= 2048UL then false
        else
            let wIdx = int ((counter >>> 6) &&& 31UL)
            let bit = 1UL <<< int (counter &&& 63UL)
            if (rw.Words.[wIdx] &&& bit) <> 0UL then false
            else
                rw.Words.[wIdx] <- rw.Words.[wIdx] ||| bit
                true

let wgReplayReset (rw: WgReplayWindow) =
    for i = 0 to 31 do rw.Words.[i] <- 0UL
    rw.MaxCounter <- 0UL
    rw.Started <- false

// ============================================================================
// WireGuard Noise_IKpsk2_25519_ChaChaPoly_BLAKE2s Handshake
// ============================================================================

type WgKeyPair = { Private: byte[]; Public: byte[] }

let wgGenerateKeyPair () : WgKeyPair =
    let sk = wgRandomBytes 32
    { Private = sk; Public = wgX25519Base sk }

let wgKeyPairFromPrivate (sk: byte[]) : WgKeyPair =
    let c = Array.copy sk
    { Private = c; Public = wgX25519Base c }

let wgMac1Key (peerPub: byte[]) : byte[] = wgBlake2s [ wgAscii wgLabelMac1; peerPub ]

let wgMac1 (peerPub: byte[]) (data: byte[]) (len: int) : byte[] =
    let slice = Array.sub data 0 len
    wgBlake2sKeyed (wgMac1Key peerPub) 16 [ slice ]

let mutable private wgTsSeq = 1UL
let wgMakeTai64n (nowMs: int64) : byte[] =
    let b = Array.zeroCreate<byte> 12
    let sec = 0x400000000000000AUL + 1700000000UL + uint64 (nowMs / 1000L)
    let ns = uint32 ((nowMs % 1000L) * 1000000L) + uint32 (wgTsSeq &&& 0xFFFFFUL)
    wgTsSeq <- wgTsSeq + 1UL
    wgWr64be b 0 sec
    wgWr32be b 8 ns
    b

type WgTransportKeys =
    { LocalIndex: uint32
      RemoteIndex: uint32
      SendKey: byte[]
      RecvKey: byte[]
      mutable SendNonce: uint64
      Replay: WgReplayWindow
      SendScratch: WgChaChaScratch
      RecvScratch: WgChaChaScratch
      CreatedMs: int64
      IsInitiator: bool
      mutable Confirmed: bool
      HandshakeHash: byte[] }

let wgZeroizeSession (s: WgTransportKeys) =
    wgZeroize s.SendKey
    wgZeroize s.RecvKey
    wgZeroizeScratch s.SendScratch
    wgZeroizeScratch s.RecvScratch
    wgReplayReset s.Replay

type WgPendingInitiation =
    { SenderIndex: uint32
      Ephemeral: WgKeyPair
      Ck: byte[]
      H: byte[] }

/// Build a 148-byte WireGuard Type-1 Handshake Initiation (`Noise_IKpsk2_25519_ChaChaPoly_BLAKE2s`).
let wgCreateInitiation (localStatic: WgKeyPair) (remotePub: byte[]) (nowMs: int64) : byte[] * WgPendingInitiation =
    let ck0 = wgBlake2s [ wgAscii wgConstruction ]
    let h0 = wgBlake2s [ ck0; wgAscii wgIdentifier ]
    let h1 = wgBlake2s [ h0; remotePub ] // pre-message: <- s
    let e = wgGenerateKeyPair ()
    let h2 = wgBlake2s [ h1; e.Public ]
    let ck1 = (wgHkdf ck0 e.Public 2).[0] // psk2: mix e into ck too (Noise rev 34 §9.2)
    // es = DH(e, rs)
    let es = wgX25519 e.Private remotePub
    let o1 = wgHkdf ck1 es 2
    let ck2, k1 = o1.[0], o1.[1]
    // s (encrypted static public key)
    let encS = Option.get (wgAeadBytes true k1 0UL h2 localStatic.Public)
    let h3 = wgBlake2s [ h2; encS ]
    // ss = DH(s, rs)
    let ss = wgX25519 localStatic.Private remotePub
    let o2 = wgHkdf ck2 ss 2
    let ck3, k2 = o2.[0], o2.[1]
    // payload = TAI64N timestamp (12 bytes -> 28 bytes encrypted)
    let ts = wgMakeTai64n nowMs
    let encTs = Option.get (wgAeadBytes true k2 0UL h3 ts)
    let h4 = wgBlake2s [ h3; encTs ]

    let senderIdx = wgRd32le (wgRandomBytes 4) 0 ||| 1u
    let msg = Array.zeroCreate<byte> 148
    msg.[0] <- wgMsgInitiation
    wgWr32le msg 4 senderIdx
    for i = 0 to 31 do msg.[8 + i] <- e.Public.[i]
    for i = 0 to 47 do msg.[40 + i] <- encS.[i]
    for i = 0 to 27 do msg.[88 + i] <- encTs.[i]
    let m1 = wgMac1 remotePub msg 116
    for i = 0 to 15 do msg.[116 + i] <- m1.[i]
    wgZeroize es; wgZeroize ss; wgZeroize k1; wgZeroize k2
    msg, { SenderIndex = senderIdx; Ephemeral = e; Ck = ck3; H = h4 }

/// Process a 148-byte Type-1 Initiation and produce a 92-byte Type-2 Response + established responder session.
let wgAcceptInitiationAndRespond
    (localStatic: WgKeyPair) (expectedPeerPub: byte[]) (psk: byte[]) (msg: byte[]) (nowMs: int64)
    : (byte[] * WgTransportKeys) option =
    if msg.Length <> 148 || msg.[0] <> wgMsgInitiation then None
    elif not (wgCtEqSlice (wgMac1 localStatic.Public msg 116) 0 msg 116 16) then None
    else
        let peerIdx = wgRd32le msg 4
        let rePub = Array.sub msg 8 32
        let encS = Array.sub msg 40 48
        let encTs = Array.sub msg 88 28

        let ck0 = wgBlake2s [ wgAscii wgConstruction ]
        let h0 = wgBlake2s [ ck0; wgAscii wgIdentifier ]
        let h1 = wgBlake2s [ h0; localStatic.Public ]
        let h2 = wgBlake2s [ h1; rePub ]
        let ck1 = (wgHkdf ck0 rePub 2).[0]
        let es = wgX25519 localStatic.Private rePub
        let o1 = wgHkdf ck1 es 2
        let ck2, k1 = o1.[0], o1.[1]
        match wgAeadBytes false k1 0UL h2 encS with
        | None -> wgZeroize es; wgZeroize k1; None
        | Some peerStatic ->
            if not (wgCtEqSlice peerStatic 0 expectedPeerPub 0 32) then
                wgZeroize es; wgZeroize k1; None
            else
                let h3 = wgBlake2s [ h2; encS ]
                let ss = wgX25519 localStatic.Private peerStatic
                let o2 = wgHkdf ck2 ss 2
                let ck3, k2 = o2.[0], o2.[1]
                match wgAeadBytes false k2 0UL h3 encTs with
                | None -> wgZeroize es; wgZeroize ss; wgZeroize k1; wgZeroize k2; None
                | Some _ts ->
                    let h4 = wgBlake2s [ h3; encTs ]
                    // Message 2: <- e, ee, se, psk
                    let e = wgGenerateKeyPair ()
                    let h5 = wgBlake2s [ h4; e.Public ]
                    let ck4 = (wgHkdf ck3 e.Public 2).[0]
                    let ee = wgX25519 e.Private rePub
                    let ck5 = (wgHkdf ck4 ee 2).[0]
                    let se = wgX25519 e.Private peerStatic
                    let ck6 = (wgHkdf ck5 se 2).[0]
                    let psk3 = wgHkdf ck6 psk 3
                    let ck7, tau, k3 = psk3.[0], psk3.[1], psk3.[2]
                    let h6 = wgBlake2s [ h5; tau ]
                    let encEmpty = Option.get (wgAeadBytes true k3 0UL h6 [||])
                    let h7 = wgBlake2s [ h6; encEmpty ]
                    let split = wgHkdf ck7 [||] 2
                    // Responder receives on c1 (split[0]), sends on c2 (split[1]).
                    let localIdx = wgRd32le (wgRandomBytes 4) 0 ||| 1u
                    let resp = Array.zeroCreate<byte> 92
                    resp.[0] <- wgMsgResponse
                    wgWr32le resp 4 localIdx
                    wgWr32le resp 8 peerIdx
                    for i = 0 to 31 do resp.[12 + i] <- e.Public.[i]
                    for i = 0 to 15 do resp.[44 + i] <- encEmpty.[i]
                    let m1 = wgMac1 peerStatic resp 60
                    for i = 0 to 15 do resp.[60 + i] <- m1.[i]
                    wgZeroize es; wgZeroize ss; wgZeroize ee; wgZeroize se; wgZeroize k1; wgZeroize k2; wgZeroize k3
                    let session : WgTransportKeys =
                        { LocalIndex = localIdx
                          RemoteIndex = peerIdx
                          SendKey = split.[1]
                          RecvKey = split.[0]
                          SendNonce = 0UL
                          Replay = wgReplayCreate ()
                          SendScratch = wgCreateScratch ()
                          RecvScratch = wgCreateScratch ()
                          CreatedMs = nowMs
                          IsInitiator = false
                          Confirmed = true
                          HandshakeHash = h7 }
                    Some (resp, session)

/// Complete initiator handshake upon receiving 92-byte Type-2 Response.
let wgFinishInitiation
    (localStatic: WgKeyPair) (psk: byte[]) (pending: WgPendingInitiation) (resp: byte[]) (nowMs: int64)
    : WgTransportKeys option =
    if resp.Length <> 92 || resp.[0] <> wgMsgResponse then None
    elif wgRd32le resp 8 <> pending.SenderIndex then None
    elif not (wgCtEqSlice (wgMac1 localStatic.Public resp 60) 0 resp 60 16) then None
    else
        let peerIdx = wgRd32le resp 4
        let rePub = Array.sub resp 12 32
        let encEmpty = Array.sub resp 44 16
        let h5 = wgBlake2s [ pending.H; rePub ]
        let ck4 = (wgHkdf pending.Ck rePub 2).[0]
        let ee = wgX25519 pending.Ephemeral.Private rePub
        let ck5 = (wgHkdf ck4 ee 2).[0]
        let se = wgX25519 localStatic.Private rePub
        let ck6 = (wgHkdf ck5 se 2).[0]
        let psk3 = wgHkdf ck6 psk 3
        let ck7, tau, k3 = psk3.[0], psk3.[1], psk3.[2]
        let h6 = wgBlake2s [ h5; tau ]
        match wgAeadBytes false k3 0UL h6 encEmpty with
        | None -> wgZeroize ee; wgZeroize se; wgZeroize k3; None
        | Some _ ->
            let h7 = wgBlake2s [ h6; encEmpty ]
            let split = wgHkdf ck7 [||] 2
            wgZeroize ee; wgZeroize se; wgZeroize k3
            // Initiator sends on c1 (split[0]), receives on c2 (split[1]).
            Some
                { LocalIndex = pending.SenderIndex
                  RemoteIndex = peerIdx
                  SendKey = split.[0]
                  RecvKey = split.[1]
                  SendNonce = 0UL
                  Replay = wgReplayCreate ()
                  SendScratch = wgCreateScratch ()
                  RecvScratch = wgCreateScratch ()
                  CreatedMs = nowMs
                  IsInitiator = true
                  Confirmed = true
                  HandshakeHash = h7 }

// ============================================================================
// Zero-Copy NetBuf Outer Header Framing & NdVmDriver Virtual NIC
// ============================================================================

type WgDeliveryMode =
    | WgL3RawIp
    | WgL2Ethernet

type WgPeerEndpoint =
    { LocalMac: byte[]    // 6 bytes (outer NIC MAC)
      RemoteMac: byte[]   // 6 bytes (outer next-hop/peer MAC)
      InnerDstMac: byte[] // 6 bytes (for WgL2Ethernet inner delivery)
      InnerSrcMac: byte[] // 6 bytes (for WgL2Ethernet inner delivery)
      LocalOuterIp: int   // packed IPv4: (a<<<24)|(b<<<16)|(c<<<8)|d
      RemoteOuterIp: int
      LocalUdpPort: int
      RemoteUdpPort: int
      AllowedNet: int     // allowed inner IPv4 network
      AllowedMask: int }  // allowed inner IPv4 mask (e.g. 0xFFFF0000 for /16)

type WgDropReason =
    | WgOk
    | WgDropNoSession
    | WgDropRevoked
    | WgDropBounds
    | WgDropBadHeader
    | WgDropAuthFail
    | WgDropReplay
    | WgDropAllowedIp
    | WgDropQueueFull

type WgTunnelStats =
    { mutable TxPackets: int64
      mutable RxPackets: int64
      mutable TxBytes: int64
      mutable RxBytes: int64
      mutable TxDrops: int64
      mutable RxDrops: int64
      mutable RxAuthFails: int64
      mutable RxReplays: int64
      mutable RxAllowedIpDrops: int64 }

type WgTunnel =
    { LocalStatic: WgKeyPair
      RemotePublic: byte[]
      PresharedKey: byte[]
      Endpoint: WgPeerEndpoint
      Mode: WgDeliveryMode
      InnerPort: NdPort
      InnerDriver: NdVmDriver
      mutable Current: WgTransportKeys option
      mutable Previous: WgTransportKeys option
      mutable IpId: int
      mutable Revoked: bool
      CompartmentId: int // 0 = Ring-0 kernel NIC; >0 = capability-scoped per-compartment NIC
      Stats: WgTunnelStats }

let private wgIpv4HdrChecksum (h: int) (ipOff: int) : int =
    let mutable sum = 0
    let mutable i = 0
    while i < 20 do
        sum <- sum + wgBufRd16be h (ipOff + i)
        i <- i + 2
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    (~~~sum) &&& 0xFFFF

/// Zero-copy TX transform IN-PLACE on a `NetBuf` handle `h` (0 kCopy, 0 Array.blit, 0 allocs):
/// - Inner IPv4 packet sits at `ndFrameOff h` (`128` for L3, or `+14` inside L2 Eth frame).
/// - Encrypts payload in-place with ChaCha20-Poly1305 and writes 16B tag directly after padded IP.
/// - Writes 16B WireGuard header + 8B UDP + 20B IPv4 + 14B Ethernet directly into `ndHeadroom`
///   (`offset = 70` for L3 at `128`, or `offset = 84` for L2 at `128`).
/// - Updates `ndSetFrameOff h outerOff` and `ndSetLen h outerLen` on the EXACT SAME `NetBuf` handle!
let wgEncryptNetBufInPlace (tun: WgTunnel) (h: int) (nowMs: int64) : WgDropReason =
    if tun.Revoked then
        tun.Stats.TxDrops <- tun.Stats.TxDrops + 1L
        WgDropRevoked
    else
        match tun.Current with
        | None ->
            tun.Stats.TxDrops <- tun.Stats.TxDrops + 1L
            WgDropNoSession
        | Some s when (nowMs - s.CreatedMs) >= wgRejectAfterMs || s.SendNonce >= wgRejectAfterMessages ->
            tun.Stats.TxDrops <- tun.Stats.TxDrops + 1L
            WgDropNoSession
        | Some s ->
            let origOff = ndFrameOff h
            let origLen = ndLen h
            // Locate inner IPv4 start without copying.
            let ipOff, ipLen =
                match tun.Mode with
                | WgL3RawIp -> origOff, origLen
                | WgL2Ethernet ->
                    if origLen = 0 then
                        origOff, 0 // keepalive
                    elif origLen >= wgEthBytes + wgIpv4Bytes && wgBufRd16be h (origOff + 12) = 0x0800 then
                        origOff + wgEthBytes, origLen - wgEthBytes
                    else
                        origOff, -1
            if ipLen < 0 || ipOff < wgOuterHdrBytes then
                tun.Stats.TxDrops <- tun.Stats.TxDrops + 1L
                WgDropBounds
            else
                // Allowed-IP egress check (for non-keepalive IPv4 packets).
                let allowedOk =
                    if ipLen = 0 then true
                    elif ipLen >= 20 && (int (wgBufRd8 h ipOff) >>> 4) = 4 then
                        let dstIp = wgBufRd32be h (ipOff + 16)
                        tun.Endpoint.AllowedMask = 0
                        || (dstIp &&& tun.Endpoint.AllowedMask) = (tun.Endpoint.AllowedNet &&& tun.Endpoint.AllowedMask)
                    else false
                if not allowedOk then
                    tun.Stats.TxDrops <- tun.Stats.TxDrops + 1L
                    WgDropAllowedIp
                else
                    let paddedLen = (ipLen + 15) &&& ~~~15
                    if ipOff + paddedLen + wgTagBytes > wgBufCap h then
                        tun.Stats.TxDrops <- tun.Stats.TxDrops + 1L
                        WgDropBounds
                    else
                        // 1. Zero-pad tail (0..15 bytes) in-place.
                        let mutable z = ipLen
                        while z < paddedLen do
                            wgBufWr8 h (ipOff + z) 0uy
                            z <- z + 1

                        // 2. ChaCha20-Poly1305 encrypt IN-PLACE + 16B tag at ipOff + paddedLen.
                        let counter = s.SendNonce
                        s.SendNonce <- counter + 1UL
                        wgChaChaPolyEncryptNetBufInPlace s.SendScratch s.SendKey counter h ipOff paddedLen

                        // 3. Write 16B WireGuard Type-4 header directly at ipOff - 16 (112 for L3).
                        let wgOff = ipOff - wgHdrBytes
                        wgBufWr8 h wgOff wgMsgTransport
                        wgBufWr8 h (wgOff + 1) 0uy
                        wgBufWr8 h (wgOff + 2) 0uy
                        wgBufWr8 h (wgOff + 3) 0uy
                        wgBufWr32le h (wgOff + 4) s.RemoteIndex
                        wgBufWr64le h (wgOff + 8) counter

                        // 4. Write 8B outer UDP header directly at ipOff - 24 (104 for L3).
                        let wgTotalLen = wgHdrBytes + paddedLen + wgTagBytes
                        let udpLen = wgUdpBytes + wgTotalLen
                        let udpOff = wgOff - wgUdpBytes
                        wgBufWr16be h udpOff tun.Endpoint.LocalUdpPort
                        wgBufWr16be h (udpOff + 2) tun.Endpoint.RemoteUdpPort
                        wgBufWr16be h (udpOff + 4) udpLen
                        wgBufWr16be h (udpOff + 6) 0 // UDP checksum 0 over IPv4 (WireGuard authenticated by Poly1305)

                        // 5. Write 20B outer IPv4 header directly at ipOff - 44 (84 for L3).
                        let ipTotalLen = wgIpv4Bytes + udpLen
                        let outerIpOff = udpOff - wgIpv4Bytes
                        tun.IpId <- (tun.IpId + 1) &&& 0xFFFF
                        wgBufWr8 h outerIpOff 0x45uy
                        wgBufWr8 h (outerIpOff + 1) 0uy
                        wgBufWr16be h (outerIpOff + 2) ipTotalLen
                        wgBufWr16be h (outerIpOff + 4) tun.IpId
                        wgBufWr16be h (outerIpOff + 6) 0x4000 // DF
                        wgBufWr8 h (outerIpOff + 8) 64uy      // TTL
                        wgBufWr8 h (outerIpOff + 9) 17uy      // UDP
                        wgBufWr16be h (outerIpOff + 10) 0
                        wgBufWr32be h (outerIpOff + 12) tun.Endpoint.LocalOuterIp
                        wgBufWr32be h (outerIpOff + 16) tun.Endpoint.RemoteOuterIp
                        let csum = wgIpv4HdrChecksum h outerIpOff
                        wgBufWr16be h (outerIpOff + 10) csum

                        // 6. Write 14B outer Ethernet header directly at ipOff - 58 (70 for L3).
                        let outerEthOff = outerIpOff - wgEthBytes
                        for i = 0 to 5 do wgBufWr8 h (outerEthOff + i) tun.Endpoint.RemoteMac.[i]
                        for i = 0 to 5 do wgBufWr8 h (outerEthOff + 6 + i) tun.Endpoint.LocalMac.[i]
                        wgBufWr16be h (outerEthOff + 12) 0x0800

                        // 7. Update NetBuf frame metadata in-place (EXACT SAME handle h!).
                        ndSetFrameOff h outerEthOff
                        ndSetLen h (wgEthBytes + ipTotalLen)
                        ndSetFlags h 0

                        tun.Stats.TxPackets <- tun.Stats.TxPackets + 1L
                        tun.Stats.TxBytes <- tun.Stats.TxBytes + int64 ipLen
                        WgOk

/// Zero-copy RX transform IN-PLACE on a `NetBuf` handle `h` (0 kCopy, 0 Array.blit, 0 allocs):
/// - Verifies outer Eth(0x0800) + IPv4(UDP) + UDP(dstPort) + WG Type-4 header.
/// - Checks session expiry, message limit, RFC 6479 2048-bit ReplayWindow, and Poly1305 tag
///   BEFORE touching payload bytes.
/// - Decrypts inner payload IN-PLACE directly in `NetBuf` memory.
/// - Updates `ndSetFrameOff h (frameOff + 58)` (L3) or writes 14B inner Eth at `frameOff + 44`
///   and `ndSetFrameOff h (frameOff + 44)` (L2), keeping the EXACT SAME `NetBuf` handle!
let wgDecryptNetBufInPlace (tun: WgTunnel) (h: int) (nowMs: int64) : WgDropReason =
    if tun.Revoked then
        tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
        WgDropRevoked
    else
        let frameOff = ndFrameOff h
        let frameLen = ndLen h
        // Need at least 14(Eth) + 20(IPv4) + 8(UDP) + 16(WG) + 16(Tag) = 74 bytes.
        if frameLen < wgOuterHdrBytes + wgTagBytes || frameOff + frameLen > wgBufCap h then
            tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
            WgDropBadHeader
        elif wgBufRd16be h (frameOff + 12) <> 0x0800 then
            tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
            WgDropBadHeader
        else
            let ipOff = frameOff + wgEthBytes
            let verIhl = int (wgBufRd8 h ipOff)
            let ihl = (verIhl &&& 0x0F) * 4
            let proto = int (wgBufRd8 h (ipOff + 9))
            if (verIhl >>> 4) <> 4 || ihl < 20 || proto <> 17 || frameLen < wgEthBytes + ihl + wgUdpBytes + wgHdrBytes + wgTagBytes then
                tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
                WgDropBadHeader
            else
                let udpOff = ipOff + ihl
                let dstPort = wgBufRd16be h (udpOff + 2)
                let udpLen = wgBufRd16be h (udpOff + 4)
                let wgOff = udpOff + wgUdpBytes
                let wgLen = udpLen - wgUdpBytes
                if dstPort <> tun.Endpoint.LocalUdpPort
                   || wgLen < wgHdrBytes + wgTagBytes
                   || wgOff + wgLen > frameOff + frameLen
                   || wgBufRd8 h wgOff <> wgMsgTransport then
                    tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
                    WgDropBadHeader
                else
                    let recvIdx = wgBufRd32le h (wgOff + 4)
                    let counter = wgBufRd64le h (wgOff + 8)
                    let mutable matched = false
                    let mutable session = Unchecked.defaultof<WgTransportKeys>
                    match tun.Current with
                    | Some s when s.LocalIndex = recvIdx -> matched <- true; session <- s
                    | _ -> ()
                    if not matched then
                        match tun.Previous with
                        | Some s when s.LocalIndex = recvIdx -> matched <- true; session <- s
                        | _ -> ()

                    if not matched
                       || (nowMs - session.CreatedMs) >= wgRejectAfterMs
                       || counter >= wgRejectAfterMessages then
                        tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
                        tun.Stats.RxAuthFails <- tun.Stats.RxAuthFails + 1L
                        WgDropNoSession
                    elif not (wgReplayWouldAccept session.Replay counter) then
                        tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
                        tun.Stats.RxReplays <- tun.Stats.RxReplays + 1L
                        WgDropReplay
                    else
                        let innerOff = wgOff + wgHdrBytes // frameOff + 58 when ihl = 20
                        let paddedLen = wgLen - wgHdrBytes - wgTagBytes
                        if not (wgChaChaPolyDecryptNetBufInPlace session.RecvScratch session.RecvKey counter h innerOff paddedLen) then
                            tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
                            tun.Stats.RxAuthFails <- tun.Stats.RxAuthFails + 1L
                            WgDropAuthFail
                        elif not (wgReplayAccept session.Replay counter) then
                            tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
                            tun.Stats.RxReplays <- tun.Stats.RxReplays + 1L
                            WgDropReplay
                        else
                            // Determine unpadded inner IPv4 length in-place.
                            let innerLen =
                                if paddedLen >= 20 && (int (wgBufRd8 h innerOff) >>> 4) = 4 then
                                    let tot = wgBufRd16be h (innerOff + 2)
                                    if tot > 0 && tot <= paddedLen then tot else paddedLen
                                else paddedLen
                            // Cryptokey routing: verify inner source IP belongs to this peer!
                            let srcAllowed =
                                if innerLen = 0 then true // keepalive
                                elif innerLen >= 20 && (int (wgBufRd8 h innerOff) >>> 4) = 4 then
                                    let srcIp = wgBufRd32be h (innerOff + 12)
                                    tun.Endpoint.AllowedMask = 0
                                    || (srcIp &&& tun.Endpoint.AllowedMask) = (tun.Endpoint.AllowedNet &&& tun.Endpoint.AllowedMask)
                                else false
                            if not srcAllowed then
                                tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
                                tun.Stats.RxAllowedIpDrops <- tun.Stats.RxAllowedIpDrops + 1L
                                WgDropAllowedIp
                            else
                                // Advance ndOffFrame past outer Eth+IP+UDP+WG headers (0 copies!).
                                // Keepalives (innerLen = 0) stay length 0 in both L2 and L3 modes so
                                // wgRxForwardZeroCopy consumes them without emitting a 14B runt Eth frame.
                                if innerLen = 0 then
                                    ndSetFrameOff h innerOff
                                    ndSetLen h 0
                                    ndSetFlags h 0
                                else
                                    match tun.Mode with
                                    | WgL3RawIp ->
                                        ndSetFrameOff h innerOff
                                        ndSetLen h innerLen
                                        ndSetFlags h 0
                                    | WgL2Ethernet ->
                                        let innerEthOff = innerOff - wgEthBytes // frameOff + 44
                                        for i = 0 to 5 do wgBufWr8 h (innerEthOff + i) tun.Endpoint.InnerDstMac.[i]
                                        for i = 0 to 5 do wgBufWr8 h (innerEthOff + 6 + i) tun.Endpoint.InnerSrcMac.[i]
                                        wgBufWr16be h (innerEthOff + 12) 0x0800
                                        ndSetFrameOff h innerEthOff
                                        ndSetLen h (wgEthBytes + innerLen)
                                        ndSetFlags h 0
                                tun.Stats.RxPackets <- tun.Stats.RxPackets + 1L
                                tun.Stats.RxBytes <- tun.Stats.RxBytes + int64 innerLen
                                WgOk

/// Zero-copy TX forward: encrypts `h` in-place and hands the EXACT SAME `NetBuf` handle
/// to the outer NIC TX endpoint (`0 kCopy, 0 Array.blit, 0 page allocs`).
let wgTxForwardZeroCopy (tun: WgTunnel) outerTx (h: int) (nowMs: int64) : WgDropReason =
    let r = wgEncryptNetBufInPlace tun h nowMs
    match r with
    | WgOk ->
        if ndSendBuf outerTx h = 1 then WgOk
        else
            tun.Stats.TxDrops <- tun.Stats.TxDrops + 1L
            bufRelease h
            WgDropQueueFull
    | drop ->
        bufRelease h
        drop

/// Zero-copy RX forward: authenticates & decrypts `h` in-place and hands the EXACT SAME
/// `NetBuf` handle to the inner `NdVmDriver` (`ndVmDeliver`) (`0 kCopy, 0 Array.blit, 0 allocs`).
let wgRxForwardZeroCopy (tun: WgTunnel) (h: int) (nowMs: int64) : WgDropReason =
    let r = wgDecryptNetBufInPlace tun h nowMs
    match r with
    | WgOk ->
        if ndLen h = 0 then
            // Keepalive consumed cleanly.
            bufRelease h
            WgOk
        elif ndVmDeliver tun.InnerDriver h = 1 then WgOk
        else
            tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
            bufRelease h
            WgDropQueueFull
    | drop ->
        bufRelease h
        drop

// ============================================================================
// Ring-0 Kernel Virtual NIC Registration & Capability-Scoped Compartment Binding
// ============================================================================

/// Create a WireGuard tunnel bound to an `NdPort`/`NdVmDriver` (Ring-0 when `compartmentId = 0`,
/// or capability-scoped per-compartment NIC when `compartmentId > 0`).
let wgCreateTunnel
    (localStatic: WgKeyPair)
    (remotePublic: byte[])
    (presharedKey: byte[])
    (endpoint: WgPeerEndpoint)
    (mode: WgDeliveryMode)
    (innerPort: NdPort)
    (compartmentId: int) : WgTunnel option =
    match ndVmDevice innerPort with
    | None -> None
    | Some drv ->
        let psk = if presharedKey.Length = 32 then Array.copy presharedKey else Array.zeroCreate<byte> 32
        Some
            { LocalStatic = localStatic
              RemotePublic = Array.copy remotePublic
              PresharedKey = psk
              Endpoint = endpoint
              Mode = mode
              InnerPort = innerPort
              InnerDriver = drv
              Current = None
              Previous = None
              IpId = 1
              Revoked = false
              CompartmentId = compartmentId
              Stats =
                { TxPackets = 0L; RxPackets = 0L; TxBytes = 0L; RxBytes = 0L
                  TxDrops = 0L; RxDrops = 0L; RxAuthFails = 0L; RxReplays = 0L
                  RxAllowedIpDrops = 0L } }

/// Install a newly handshaken session into `tun`, rotating `Current -> Previous`
/// and zeroizing any evicted session key material.
let wgInstallSession (tun: WgTunnel) (session: WgTransportKeys) =
    match tun.Previous with
    | Some old -> wgZeroizeSession old
    | None -> ()
    tun.Previous <- tun.Current
    tun.Current <- Some session

/// Ring-0 kernel virtual NIC registration with `netsvc` via `NdVmDriver`.
let wgRegisterRing0 (tun: WgTunnel) : bool =
    if tun.Revoked then false
    elif ndVmRegister tun.InnerPort = 1 then
        ndVmLinkChange tun.InnerDriver 1 10000 |> ignore
        true
    else false

/// Capability-scoped per-compartment binding token: ties a WireGuard tunnel
/// strictly to one app/VM `NdPort` with explicit revocation.
type WgCompartmentCap =
    { CompartmentId: int
      Tunnel: WgTunnel
      mutable Active: bool }

let wgBindCompartment
    (compartmentId: int)
    (localStatic: WgKeyPair)
    (remotePublic: byte[])
    (presharedKey: byte[])
    (endpoint: WgPeerEndpoint)
    (mode: WgDeliveryMode)
    (compartmentPort: NdPort) : WgCompartmentCap option =
    if compartmentId <= 0 then None
    else
        match wgCreateTunnel localStatic remotePublic presharedKey endpoint mode compartmentPort compartmentId with
        | None -> None
        | Some tun ->
            if wgRegisterRing0 tun then
                Some { CompartmentId = compartmentId; Tunnel = tun; Active = true }
            else None

/// Revoke a capability-scoped compartment tunnel immediately: zeroizes all
/// active/previous session keys, marks the tunnel revoked so all future TX/RX
/// frames fail closed, and notifies the `NdVmDriver` of link-down + unregister.
let wgCompartmentRevoke (cap: WgCompartmentCap) : unit =
    if cap.Active then
        cap.Active <- false
        cap.Tunnel.Revoked <- true
        match cap.Tunnel.Current with Some s -> wgZeroizeSession s | None -> ()
        match cap.Tunnel.Previous with Some s -> wgZeroizeSession s | None -> ()
        cap.Tunnel.Current <- None
        cap.Tunnel.Previous <- None
        wgZeroize cap.Tunnel.PresharedKey
        ndVmLinkChange cap.Tunnel.InnerDriver 0 0 |> ignore
        ndVmUnregister cap.Tunnel.InnerDriver |> ignore

#if !WG_STANDALONE
/// Handle one `NdVmDriver` CTL control word from `netsvc`.
let wgHandleCtl (tun: WgTunnel) (word: int) : bool =
    let op = (word >>> 24) &&& 0xFF
    if op = ndCtlStats then
        ndVmStats tun.InnerDriver
            (int tun.Stats.RxPackets) (int tun.Stats.TxPackets)
            (int tun.Stats.RxDrops) (int tun.Stats.TxDrops) |> ignore
        true
    elif op = ndCtlUnregAck then
        false
    else
        true

/// Drain up to `budget` outbound `NetBuf` handles from `tun.InnerDriver.tx`,
/// encrypting each IN-PLACE and handing the EXACT SAME handle to `outerTx`.
let wgPumpTx (tun: WgTunnel) (outerTx: SendEndpoint) (budget: int) (nowMs: int64) : int =
    let sender = endpointSenderForRecv tun.InnerDriver.tx
    let mutable n = 0
    let mutable more = true
    while n < budget && more do
        let h = endpointTryRecv tun.InnerDriver.tx
        if h <= 0 then more <- false
        elif bufTakeFrom h sender = 1 then
            wgTxForwardZeroCopy tun outerTx h nowMs |> ignore
            n <- n + 1
        else
            tun.Stats.TxDrops <- tun.Stats.TxDrops + 1L
    n

/// Drain up to `budget` inbound encrypted `NetBuf` handles from `outerRx`,
/// decrypting each IN-PLACE and handing the EXACT SAME handle to `tun.InnerDriver.rx`.
let wgPumpRx (tun: WgTunnel) (outerRx: RecvEndpoint) (budget: int) (nowMs: int64) : int =
    let sender = endpointSenderForRecv outerRx
    let mutable n = 0
    let mutable more = true
    while n < budget && more do
        let h = endpointTryRecv outerRx
        if h <= 0 then more <- false
        elif bufTakeFrom h sender = 1 then
            wgRxForwardZeroCopy tun h nowMs |> ignore
            n <- n + 1
        else
            tun.Stats.RxDrops <- tun.Stats.RxDrops + 1L
    n

/// Ring-0 kernel WireGuard virtual NIC driver loop.
let wgRunLoop (tun: WgTunnel) (outerTx: SendEndpoint) (outerRx: RecvEndpoint) =
    bufCapStrict ()
    if wgRegisterRing0 tun then
        let mutable running = true
        let mutable src = 0
        let evTx = Wrap(endpointRecvEvent tun.InnerDriver.tx, fun h -> src <- 1; h)
        let evRx = Wrap(endpointRecvEvent outerRx, fun h -> src <- 2; h)
        let evCtl = Wrap(endpointRecvEvent tun.InnerDriver.ctl, fun w -> src <- 3; w)
        let ev = Choose(evCtl, Choose(evTx, evRx))
        let txSender = endpointSenderForRecv tun.InnerDriver.tx
        let rxSender = endpointSenderForRecv outerRx
        while running && not tun.Revoked do
            src <- 0
            let v = syncUntil ev (deadlineInMs 250L<ms>)
            let nowMs = int64 (nowUs ()) / 1000L
            if src = 1 && v > 0 then
                if bufTakeFrom v txSender = 1 then
                    wgTxForwardZeroCopy tun outerTx v nowMs |> ignore
                wgPumpTx tun outerTx 63 nowMs |> ignore
            elif src = 2 && v > 0 then
                if bufTakeFrom v rxSender = 1 then
                    wgRxForwardZeroCopy tun v nowMs |> ignore
                wgPumpRx tun outerRx 63 nowMs |> ignore
            elif src = 3 && v > 0 then
                running <- wgHandleCtl tun v
        ndVmLinkChange tun.InnerDriver 0 0 |> ignore
        ndVmUnregister tun.InnerDriver |> ignore
        ndVmAwaitUnregAck tun.InnerDriver |> ignore
#endif

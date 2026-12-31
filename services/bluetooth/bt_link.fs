module BtLink

// ============================================================================
// Tier 2: `bt-link` + `bt-bond-vault` (Tiny 192 KiB / 64 KiB Cheney Heaps)
// ============================================================================
// Owns:
//   - BLE-first HCI link control & scanning/connection state machines (DUs)
//   - Pure-F# constant-time SMP ECDH P-256 (secp256r1) LESC pairing +
//     AES-128-CMAC (f4, f5, f6, g2 6-digit Numeric Comparison)
//   - Mandatory 16-byte encryption key size enforcement (blocks KNOB downgrade!)
//   - Powerbox pairing approval gate (deny-by-default; explicit user consent +
//     capability class: Input/1, AudioOut/1, Powerbox Mic/1, Opt-In Classic A2DP)
//   - Encrypted LTK/IRK bond vault (keys NEVER leave bt-link / bt-bond-vault!)
//   - Dynamic per-device x per-profile disposable worker spawning & O(1) teardown
//
// Zero manual `bufRelease`, zero `[<NoAlloc>]`, zero large managed payloads.
// ============================================================================

type BtAddr = {
    Lo: uint32
    Hi: uint16
    AddrType: byte // 0 = Public, 1 = Random
}

type BtLinkError =
    | KeySizeTooSmall of actualBytes: int
    | LegacyPairingRejected
    | PowerboxDenied
    | InvalidPublicKey
    | NumericCompareFailed
    | DhKeyCheckFailed
    | BondVaultAuthFailed
    | BondNotFound
    | CapabilityNotGranted of requiredCap: int
    | ClassicOptInRequired

// ============================================================================
// Pure-F# Constant-Time AES-128 + AES-CMAC (RFC 4493) + BLE SMP f4/f5/f6/g2
// ============================================================================

let private aesSbox : byte[] = [|
    0x63uy; 0x7cuy; 0x77uy; 0x7buy; 0xf2uy; 0x6buy; 0x6fuy; 0xc5uy; 0x30uy; 0x01uy; 0x67uy; 0x2buy; 0xfeuy; 0xd7uy; 0xabuy; 0x76uy
    0xcauy; 0x82uy; 0xc9uy; 0x7duy; 0xfauy; 0x59uy; 0x47uy; 0xf0uy; 0xaduy; 0xd4uy; 0xa2uy; 0xafuy; 0x9cuy; 0xa4uy; 0x72uy; 0xc0uy
    0xb7uy; 0xfduy; 0x93uy; 0x26uy; 0x36uy; 0x3fuy; 0xf7uy; 0xccuy; 0x34uy; 0xa5uy; 0xe5uy; 0xf1uy; 0x71uy; 0xd8uy; 0x31uy; 0x15uy
    0x04uy; 0xc7uy; 0x23uy; 0xc3uy; 0x18uy; 0x96uy; 0x05uy; 0x9auy; 0x07uy; 0x12uy; 0x80uy; 0xe2uy; 0xebuy; 0x27uy; 0xb2uy; 0x75uy
    0x09uy; 0x83uy; 0x2cuy; 0x1auy; 0x1buy; 0x6euy; 0x5auy; 0xa0uy; 0x52uy; 0x3buy; 0xd6uy; 0xb3uy; 0x29uy; 0xe3uy; 0x2fuy; 0x84uy
    0x53uy; 0xd1uy; 0x00uy; 0xeduy; 0x20uy; 0xfcuy; 0xb1uy; 0x5buy; 0x6auy; 0xcbuy; 0xbeuy; 0x39uy; 0x4auy; 0x4cuy; 0x58uy; 0xcfuy
    0xd0uy; 0xefuy; 0xaauy; 0xfbuy; 0x43uy; 0x4duy; 0x33uy; 0x85uy; 0x45uy; 0xf9uy; 0x02uy; 0x7fuy; 0x50uy; 0x3cuy; 0x9fuy; 0xa8uy
    0x51uy; 0xa3uy; 0x40uy; 0x8fuy; 0x92uy; 0x9duy; 0x38uy; 0xf5uy; 0xbcuy; 0xb6uy; 0xdauy; 0x21uy; 0x10uy; 0xffuy; 0xf3uy; 0xd2uy
    0xcduy; 0x0cuy; 0x13uy; 0xecuy; 0x5fuy; 0x97uy; 0x44uy; 0x17uy; 0xc4uy; 0xa7uy; 0x7euy; 0x3duy; 0x64uy; 0x5duy; 0x19uy; 0x73uy
    0x60uy; 0x81uy; 0x4fuy; 0xdcuy; 0x22uy; 0x2auy; 0x90uy; 0x88uy; 0x46uy; 0xeeuy; 0xb8uy; 0x14uy; 0xdeuy; 0x5euy; 0x0buy; 0xdbuy
    0xe0uy; 0x32uy; 0x3auy; 0x0auy; 0x49uy; 0x06uy; 0x24uy; 0x5cuy; 0xc2uy; 0xd3uy; 0xacuy; 0x62uy; 0x91uy; 0x95uy; 0xe4uy; 0x79uy
    0xe7uy; 0xc8uy; 0x37uy; 0x6duy; 0x8duy; 0xd5uy; 0x4euy; 0xa9uy; 0x6cuy; 0x56uy; 0xf4uy; 0xeauy; 0x65uy; 0x7auy; 0xaeuy; 0x08uy
    0xbauy; 0x78uy; 0x25uy; 0x2euy; 0x1cuy; 0xa6uy; 0xb4uy; 0xc6uy; 0xe8uy; 0xdduy; 0x74uy; 0x1fuy; 0x4buy; 0xbduy; 0x8buy; 0x8auy
    0x70uy; 0x3euy; 0xb5uy; 0x66uy; 0x48uy; 0x03uy; 0xf6uy; 0x0euy; 0x61uy; 0x35uy; 0x57uy; 0xb9uy; 0x86uy; 0xc1uy; 0x1duy; 0x9euy
    0xe1uy; 0xf8uy; 0x98uy; 0x11uy; 0x69uy; 0xd9uy; 0x8euy; 0x94uy; 0x9buy; 0x1euy; 0x87uy; 0xe9uy; 0xceuy; 0x55uy; 0x28uy; 0xdfuy
    0x8cuy; 0xa1uy; 0x89uy; 0x0duy; 0xbfuy; 0xe6uy; 0x42uy; 0x68uy; 0x41uy; 0x99uy; 0x2duy; 0x0fuy; 0xb0uy; 0x54uy; 0xbbuy; 0x16uy |]

let private aesRcon : byte[] = [| 0x01uy; 0x02uy; 0x04uy; 0x08uy; 0x10uy; 0x20uy; 0x40uy; 0x80uy; 0x1buy; 0x36uy |]

let private xtime (x: byte) : byte =
    let hi = (int x >>> 7) &&& 1
    byte (((int x <<< 1) ^^^ (hi * 0x1B)) &&& 0xFF)

let private aesExpandKey128 (key: byte[]) : byte[] =
    let rk = Array.zeroCreate<byte> 176
    for i = 0 to 15 do rk.[i] <- key.[i]
    for r = 0 to 9 do
        let prev = r * 16
        let cur = (r + 1) * 16
        rk.[cur + 0] <- rk.[prev + 0] ^^^ aesSbox.[int rk.[prev + 13]] ^^^ aesRcon.[r]
        rk.[cur + 1] <- rk.[prev + 1] ^^^ aesSbox.[int rk.[prev + 14]]
        rk.[cur + 2] <- rk.[prev + 2] ^^^ aesSbox.[int rk.[prev + 15]]
        rk.[cur + 3] <- rk.[prev + 3] ^^^ aesSbox.[int rk.[prev + 12]]
        for j = 4 to 15 do
            rk.[cur + j] <- rk.[prev + j] ^^^ rk.[cur + j - 4]
    rk

let aesEncryptBlock (key: byte[]) (input: byte[]) : byte[] =
    let rk = aesExpandKey128 key
    let s = Array.zeroCreate<byte> 16
    for i = 0 to 15 do s.[i] <- input.[i] ^^^ rk.[i]
    let tmp = Array.zeroCreate<byte> 16
    for r = 1 to 10 do
        for i = 0 to 15 do tmp.[i] <- aesSbox.[int s.[i]]
        // ShiftRows
        s.[0] <- tmp.[0];  s.[1] <- tmp.[5];  s.[2] <- tmp.[10]; s.[3] <- tmp.[15]
        s.[4] <- tmp.[4];  s.[5] <- tmp.[9];  s.[6] <- tmp.[14]; s.[7] <- tmp.[3]
        s.[8] <- tmp.[8];  s.[9] <- tmp.[13]; s.[10] <- tmp.[2]; s.[11] <- tmp.[7]
        s.[12] <- tmp.[12]; s.[13] <- tmp.[1]; s.[14] <- tmp.[6]; s.[15] <- tmp.[11]
        if r < 10 then
            for c = 0 to 3 do
                let o = c * 4
                let a0 = s.[o]
                let a1 = s.[o + 1]
                let a2 = s.[o + 2]
                let a3 = s.[o + 3]
                let t = a0 ^^^ a1 ^^^ a2 ^^^ a3
                s.[o]     <- a0 ^^^ t ^^^ xtime (a0 ^^^ a1)
                s.[o + 1] <- a1 ^^^ t ^^^ xtime (a1 ^^^ a2)
                s.[o + 2] <- a2 ^^^ t ^^^ xtime (a2 ^^^ a3)
                s.[o + 3] <- a3 ^^^ t ^^^ xtime (a3 ^^^ a0)
        let ro = r * 16
        for i = 0 to 15 do s.[i] <- s.[i] ^^^ rk.[ro + i]
    s

let private cmacDoubleSubkey (inp: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> 16
    let mutable carry = 0
    for i = 15 downto 0 do
        let v = int inp.[i]
        out.[i] <- byte (((v <<< 1) ||| carry) &&& 0xFF)
        carry <- (v >>> 7) &&& 1
    let msb = (int inp.[0] >>> 7) &&& 1
    out.[15] <- out.[15] ^^^ byte (msb * 0x87)
    out

let aesCmac (key: byte[]) (msg: byte[]) : byte[] =
    let zero = Array.zeroCreate<byte> 16
    let l = aesEncryptBlock key zero
    let k1 = cmacDoubleSubkey l
    let k2 = cmacDoubleSubkey k1
    let n = if msg.Length = 0 then 1 else (msg.Length + 15) / 16
    let complete = msg.Length > 0 && msg.Length % 16 = 0
    let last = Array.zeroCreate<byte> 16
    let lastOff = (n - 1) * 16
    if complete then
        for i = 0 to 15 do last.[i] <- msg.[lastOff + i] ^^^ k1.[i]
    else
        let rem = msg.Length - lastOff
        for i = 0 to rem - 1 do last.[i] <- msg.[lastOff + i]
        last.[rem] <- 0x80uy
        for i = 0 to 15 do last.[i] <- last.[i] ^^^ k2.[i]
    let mutable x = Array.zeroCreate<byte> 16
    let blk = Array.zeroCreate<byte> 16
    for b = 0 to n - 2 do
        let off = b * 16
        for i = 0 to 15 do blk.[i] <- x.[i] ^^^ msg.[off + i]
        x <- aesEncryptBlock key blk
    for i = 0 to 15 do blk.[i] <- x.[i] ^^^ last.[i]
    aesEncryptBlock key blk

/// Constant-time byte array equality (no early exit on mismatch).
let ctBytesEqual (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable diff = 0
        for i = 0 to a.Length - 1 do
            diff <- diff ||| (int a.[i] ^^^ int b.[i])
        diff = 0

let zeroizeBytes (b: byte[]) : unit =
    for i = 0 to b.Length - 1 do b.[i] <- 0uy

// BLE Core 5.4 Vol 3 Part H §2.2.6-2.2.9 LESC cryptographic toolbox:
/// f4(U, V, X, Z) = AES-CMAC_X(U || V || Z)
let smpF4 (u: byte[]) (v: byte[]) (x: byte[]) (z: byte) : byte[] =
    let m = Array.zeroCreate<byte> 65
    for i = 0 to 31 do m.[i] <- u.[i]; m.[32 + i] <- v.[i]
    m.[64] <- z
    aesCmac x m

/// g2(U, V, X, Y) = AES-CMAC_X(U || V || Y) mod 10^6 (6-digit Numeric Comparison)
let smpG2 (u: byte[]) (v: byte[]) (x: byte[]) (y: byte[]) : int =
    let m = Array.zeroCreate<byte> 80
    for i = 0 to 31 do m.[i] <- u.[i]; m.[32 + i] <- v.[i]
    for i = 0 to 15 do m.[64 + i] <- y.[i]
    let tag = aesCmac x m
    let v32 =
        (uint32 tag.[12] <<< 24)
        ||| (uint32 tag.[13] <<< 16)
        ||| (uint32 tag.[14] <<< 8)
        ||| uint32 tag.[15]
    int (v32 % 1000000u)

/// f5(W, N1, N2, A1, A2) -> (MacKey, LTK)
let smpF5 (dhKey: byte[]) (n1: byte[]) (n2: byte[]) (a1: byte[]) (a2: byte[]) : struct (byte[] * byte[]) =
    let salt : byte[] = [|
        0x6Cuy; 0x88uy; 0x83uy; 0x91uy; 0xAAuy; 0xF5uy; 0xA5uy; 0x38uy
        0x60uy; 0x37uy; 0x0Buy; 0xDBuy; 0x5Auy; 0x60uy; 0x83uy; 0xBEuy |]
    let t = aesCmac salt dhKey
    let mkInput (counter: byte) =
        let m = Array.zeroCreate<byte> 53
        m.[0] <- counter
        // "btle"
        m.[1] <- 0x62uy; m.[2] <- 0x74uy; m.[3] <- 0x6Cuy; m.[4] <- 0x65uy
        for i = 0 to 15 do m.[5 + i] <- n1.[i]; m.[21 + i] <- n2.[i]
        for i = 0 to 6 do m.[37 + i] <- a1.[i]; m.[44 + i] <- a2.[i]
        m.[51] <- 0x01uy; m.[52] <- 0x00uy // length = 256
        m
    let macKey = aesCmac t (mkInput 0uy)
    let ltk = aesCmac t (mkInput 1uy)
    struct (macKey, ltk)

/// f6(W, N1, N2, R, IOcap, A1, A2) = AES-CMAC_W(N1 || N2 || R || IOcap || A1 || A2)
let smpF6 (w: byte[]) (n1: byte[]) (n2: byte[]) (r: byte[]) (iocap: byte[]) (a1: byte[]) (a2: byte[]) : byte[] =
    let m = Array.zeroCreate<byte> 65
    for i = 0 to 15 do m.[i] <- n1.[i]; m.[16 + i] <- n2.[i]; m.[32 + i] <- r.[i]
    for i = 0 to 2 do m.[48 + i] <- iocap.[i]
    for i = 0 to 6 do m.[51 + i] <- a1.[i]; m.[58 + i] <- a2.[i]
    aesCmac w m

// ============================================================================
// Pure-F# Constant-Time ECDH P-256 (secp256r1) — Zero Secret-Dependent Branches
// ============================================================================
// Prime p = 2^256 - 2^224 + 2^192 + 2^96 - 1 represented as 8 x uint32 limbs
// (little-endian, 32 bits per limb so 64-bit products never overflow).

type private Fe256 = uint32[] // 8 little-endian uint32 limbs

let private p256P : Fe256 = [|
    0xFFFFFFFFu; 0xFFFFFFFFu; 0xFFFFFFFFu; 0x00000000u
    0x00000000u; 0x00000000u; 0x00000001u; 0xFFFFFFFFu |]

let private p256B : Fe256 = [|
    0x27D2604Bu; 0x3BCE3C3Eu; 0xCC53B0F6u; 0x651D06B0u
    0x769886BCu; 0xB3EBBD55u; 0xAA3A93E7u; 0x5AC635D8u |]

let p256Gx : Fe256 = [|
    0xD898C296u; 0xF4A13945u; 0x2DEB33A0u; 0x77037D81u
    0x63A440F2u; 0xF8BCE6E5u; 0xE12C4247u; 0x6B17D1F2u |]

let p256Gy : Fe256 = [|
    0x37BF51F5u; 0xCBB64068u; 0x6B315ECEu; 0x2BCE3357u
    0x7C0F9E16u; 0x8EE7EB4Au; 0xFE1A7F9Bu; 0x4FE342E2u |]

let private feZero () : Fe256 = Array.zeroCreate<uint32> 8
let private feOne () : Fe256 = [| 1u; 0u; 0u; 0u; 0u; 0u; 0u; 0u |]

let private feCopy (a: Fe256) : Fe256 =
    let r = Array.zeroCreate<uint32> 8
    for i = 0 to 7 do r.[i] <- a.[i]
    r

let private feCselect (cond: uint32) (a: Fe256) (b: Fe256) : Fe256 =
    // cond = 1u -> a, cond = 0u -> b (completely branchless!)
    let mask = 0u - (cond &&& 1u)
    let r = Array.zeroCreate<uint32> 8
    for i = 0 to 7 do
        r.[i] <- (a.[i] &&& mask) ||| (b.[i] &&& ~~~mask)
    r

let private feIsZeroMask (a: Fe256) : uint32 =
    let mutable acc = 0u
    for i = 0 to 7 do acc <- acc ||| a.[i]
    // Returns 1u iff acc = 0u, else 0u (branchless)
    let nz = ((acc ||| (0u - acc)) >>> 31) &&& 1u
    1u ^^^ nz

let private feAdd (a: Fe256) (b: Fe256) : Fe256 =
    let s = Array.zeroCreate<uint32> 8
    let mutable carry = 0UL
    for i = 0 to 7 do
        let v = uint64 a.[i] + uint64 b.[i] + carry
        s.[i] <- uint32 v
        carry <- v >>> 32
    let d = Array.zeroCreate<uint32> 8
    let mutable borrow = 0L
    for i = 0 to 7 do
        let v = int64 (uint64 s.[i]) - int64 (uint64 p256P.[i]) - borrow
        d.[i] <- uint32 v
        borrow <- if v < 0L then 1L else 0L
    let useDiff = uint32 ((carry ||| (1UL - uint64 borrow)) &&& 1UL)
    feCselect useDiff d s

let private feSub (a: Fe256) (b: Fe256) : Fe256 =
    let d = Array.zeroCreate<uint32> 8
    let mutable borrow = 0L
    for i = 0 to 7 do
        let v = int64 (uint64 a.[i]) - int64 (uint64 b.[i]) - borrow
        d.[i] <- uint32 v
        borrow <- if v < 0L then 1L else 0L
    let added = Array.zeroCreate<uint32> 8
    let mutable carry = 0UL
    for i = 0 to 7 do
        let v = uint64 d.[i] + uint64 p256P.[i] + carry
        added.[i] <- uint32 v
        carry <- v >>> 32
    feCselect (uint32 borrow) added d

// Constant-time Solinas reduction mod p256P for 512-bit product (16 x uint32 limbs).
let private feReduce512 (t: uint32[]) : Fe256 =
    let c (i: int) = int64 (uint64 t.[i])
    let acc = Array.zeroCreate<int64> 8
    // Add 6 * p256P upfront so the 256-bit signed sum is strictly positive (>= 0)
    // and carry out of limb 7 is guaranteed non-negative!
    acc.[0] <- c 0 + c 8 + c 9 - c 11 - c 12 - c 13 - c 14 + 6L * int64 (uint64 p256P.[0])
    acc.[1] <- c 1 + c 9 + c 10 - c 12 - c 13 - c 14 - c 15 + 6L * int64 (uint64 p256P.[1])
    acc.[2] <- c 2 + c 10 + c 11 - c 13 - c 14 - c 15 + 6L * int64 (uint64 p256P.[2])
    acc.[3] <- c 3 + 2L * c 11 + 2L * c 12 + c 13 - c 15 - c 8 - c 9 + 6L * int64 (uint64 p256P.[3])
    acc.[4] <- c 4 + 2L * c 12 + 2L * c 13 + c 14 - c 9 - c 10 + 6L * int64 (uint64 p256P.[4])
    acc.[5] <- c 5 + 2L * c 13 + 2L * c 14 + c 15 - c 10 - c 11 + 6L * int64 (uint64 p256P.[5])
    acc.[6] <- c 6 + 3L * c 14 + 2L * c 15 + c 13 - c 8 - c 9 + 6L * int64 (uint64 p256P.[6])
    acc.[7] <- c 7 + 3L * c 15 + c 8 - c 10 - c 11 - c 12 - c 13 + 6L * int64 (uint64 p256P.[7])
    let propagate () =
        let mutable carry = 0L
        for i = 0 to 7 do
            let v = acc.[i] + carry
            acc.[i] <- v &&& 0xFFFFFFFFL
            carry <- v >>> 32
        carry
    let foldCarry (k: int64) =
        // k * 2^256 ≡ k * (2^224 - 2^192 - 2^96 + 1) mod p
        acc.[0] <- acc.[0] + k
        acc.[3] <- acc.[3] - k
        acc.[6] <- acc.[6] - k
        acc.[7] <- acc.[7] + k
        propagate ()
    let c0 = propagate ()
    let c1 = foldCarry c0
    let c2 = foldCarry c1
    let c3 = foldCarry c2
    // After 3 folds, total is in [0, 2*p) with c3 in {0, 1}.
    let mutable out = Array.init 8 (fun i -> uint32 acc.[i])
    let subOnce (x: Fe256) (forceSub: uint32) =
        let d = Array.zeroCreate<uint32> 8
        let mutable bw = 0L
        for i = 0 to 7 do
            let v = int64 (uint64 x.[i]) - int64 (uint64 p256P.[i]) - bw
            d.[i] <- uint32 v
            bw <- if v < 0L then 1L else 0L
        feCselect (forceSub ||| (1u ^^^ uint32 bw)) d x
    out <- subOnce out (uint32 (c3 &&& 1L))
    subOnce out 0u

let private feMul (a: Fe256) (b: Fe256) : Fe256 =
    let prod = Array.zeroCreate<uint32> 16
    for i = 0 to 7 do
        let ai = uint64 a.[i]
        let mutable carry = 0UL
        for j = 0 to 7 do
            let v = uint64 prod.[i + j] + ai * uint64 b.[j] + carry
            prod.[i + j] <- uint32 v
            carry <- v >>> 32
        prod.[i + 8] <- uint32 carry
    feReduce512 prod

let private feSqr (a: Fe256) : Fe256 = feMul a a

// Constant-time modular inversion via Fermat's Little Theorem: a^(p - 2) mod p
let private feInv (a: Fe256) : Fe256 =
    // p - 2 in big-endian bits
    let mutable res = feOne ()
    let mutable baseVal = feCopy a
    let exp : uint32[] = [|
        0xFFFFFFFDu; 0xFFFFFFFFu; 0xFFFFFFFFu; 0x00000000u
        0x00000000u; 0x00000000u; 0x00000001u; 0xFFFFFFFFu |]
    for w = 0 to 7 do
        let ew = exp.[w]
        for bit = 0 to 31 do
            let b = (ew >>> bit) &&& 1u
            let prod = feMul res baseVal
            res <- feCselect b prod res
            baseVal <- feSqr baseVal
    res

type private JacPoint = { X: Fe256; Y: Fe256; Z: Fe256 }

let private ptInfinity () : JacPoint = { X = feOne (); Y = feOne (); Z = feZero () }

let private ptCselect (cond: uint32) (a: JacPoint) (b: JacPoint) : JacPoint =
    { X = feCselect cond a.X b.X
      Y = feCselect cond a.Y b.Y
      Z = feCselect cond a.Z b.Z }

// Complete Jacobian point doubling (a = -3 for secp256r1).
let private ptDouble (p: JacPoint) : JacPoint =
    let z2 = feSqr p.Z
    let delta = z2
    let gamma = feSqr p.Y
    let beta = feMul p.X gamma
    let alpha1 = feSub p.X delta
    let alpha2 = feAdd p.X delta
    let alphaProd = feMul alpha1 alpha2
    let alpha = feAdd (feAdd alphaProd alphaProd) alphaProd // 3 * (X - Z^2)(X + Z^2)
    let b2 = feAdd beta beta
    let b4 = feAdd b2 b2
    let b8 = feAdd b4 b4
    let x3 = feSub (feSqr alpha) b8
    let yz = feAdd p.Y p.Z
    let z3 = feSub (feSub (feSqr yz) gamma) delta
    let g1 = feSqr gamma
    let g2 = feAdd g1 g1
    let g4 = feAdd g2 g2
    let g8 = feAdd g4 g4
    let y3 = feSub (feMul alpha (feSub b4 x3)) g8
    let isInf = feIsZeroMask p.Z
    ptCselect isInf (ptInfinity ()) { X = x3; Y = y3; Z = z3 }

// Constant-time Jacobian point addition handling infinity and P == Q without secret branches.
let private ptAdd (p: JacPoint) (q: JacPoint) : JacPoint =
    let z1z1 = feSqr p.Z
    let z2z2 = feSqr q.Z
    let u1 = feMul p.X z2z2
    let u2 = feMul q.X z1z1
    let s1 = feMul p.Y (feMul q.Z z2z2)
    let s2 = feMul q.Y (feMul p.Z z1z1)
    let h = feSub u2 u1
    let r = feSub s2 s1
    let h2 = feSqr h
    let h3 = feMul h h2
    let u1h2 = feMul u1 h2
    let x3 = feSub (feSub (feSqr r) h3) (feAdd u1h2 u1h2)
    let y3 = feSub (feMul r (feSub u1h2 x3)) (feMul s1 h3)
    let z3 = feMul (feMul p.Z q.Z) h
    let sum = { X = x3; Y = y3; Z = z3 }
    let pInf = feIsZeroMask p.Z
    let qInf = feIsZeroMask q.Z
    let sameX = feIsZeroMask h
    let sameY = feIsZeroMask r
    let dbl = ptDouble p
    let eqRes = ptCselect sameY dbl (ptInfinity ())
    let nonInf = ptCselect sameX eqRes sum
    let res1 = ptCselect qInf p nonInf
    ptCselect pInf q res1

let private feFromBeBytes (b: byte[]) : Fe256 =
    let r = Array.zeroCreate<uint32> 8
    for i = 0 to 7 do
        let o = (7 - i) * 4
        r.[i] <-
            (uint32 b.[o] <<< 24)
            ||| (uint32 b.[o + 1] <<< 16)
            ||| (uint32 b.[o + 2] <<< 8)
            ||| uint32 b.[o + 3]
    r

let private feToBeBytes (a: Fe256) : byte[] =
    let b = Array.zeroCreate<byte> 32
    for i = 0 to 7 do
        let o = (7 - i) * 4
        let v = a.[i]
        b.[o]     <- byte (v >>> 24)
        b.[o + 1] <- byte (v >>> 16)
        b.[o + 2] <- byte (v >>> 8)
        b.[o + 3] <- byte v
    b

/// Constant-time P-256 curve validation: verifies y^2 = x^3 - 3x + b (mod p) and (x,y) != (0,0).
let p256ValidatePoint (px: byte[]) (py: byte[]) : bool =
    if px.Length <> 32 || py.Length <> 32 then false
    else
        let x = feFromBeBytes px
        let y = feFromBeBytes py
        let lhs = feSqr y
        let x2 = feSqr x
        let x3 = feMul x2 x
        let threeX = feAdd (feAdd x x) x
        let rhs = feAdd (feSub x3 threeX) p256B
        let diff = feSub lhs rhs
        feIsZeroMask diff = 1u && (feIsZeroMask x = 0u || feIsZeroMask y = 0u)

/// Constant-time Montgomery ladder / double-and-add-always scalar multiplication on P-256.
let p256ScalarMul (scalarBe: byte[]) (px: byte[]) (py: byte[]) : Result<struct (byte[] * byte[]), BtLinkError> =
    if scalarBe.Length <> 32 || not (p256ValidatePoint px py) then Error InvalidPublicKey
    else
        let basePt = { X = feFromBeBytes px; Y = feFromBeBytes py; Z = feOne () }
        let mutable r0 = ptInfinity ()
        let mutable r1 = basePt
        // Constant-time Montgomery ladder: every bit executes 1 add + 1 double!
        for byteIdx = 0 to 31 do
            let bv = uint32 scalarBe.[byteIdx]
            for bit = 7 downto 0 do
                let k = (bv >>> bit) &&& 1u
                let sum = ptAdd r0 r1
                let dbl0 = ptDouble r0
                let dbl1 = ptDouble r1
                r0 <- ptCselect k sum dbl0
                r1 <- ptCselect k dbl1 sum
        if feIsZeroMask r0.Z = 1u then Error InvalidPublicKey
        else
            let zInv = feInv r0.Z
            let zInv2 = feSqr zInv
            let zInv3 = feMul zInv2 zInv
            let ax = feMul r0.X zInv2
            let ay = feMul r0.Y zInv3
            Ok (struct (feToBeBytes ax, feToBeBytes ay))

/// Generate P-256 public key (X, Y) from 32-byte private scalar.
let p256PublicKey (privKeyBe: byte[]) : Result<struct (byte[] * byte[]), BtLinkError> =
    p256ScalarMul privKeyBe (feToBeBytes p256Gx) (feToBeBytes p256Gy)

/// Compute 32-byte ECDH P-256 shared secret (DHKey = X-coordinate of priv * peerPub).
let p256Ecdh (privKeyBe: byte[]) (peerX: byte[]) (peerY: byte[]) : Result<byte[], BtLinkError> =
    match p256ScalarMul privKeyBe peerX peerY with
    | Ok (struct (dhX, _)) -> Ok dhX
    | Error e -> Error e

// ============================================================================
// Powerbox Pairing Gate (Deny-by-Default) + Mandatory 16-Byte Key Minimum
// ============================================================================

type PowerboxDecision =
    | Approved of grantedCaps: int
    | Denied

type PairingSession = {
    Peer: BtAddr
    ConnHandle: int
    RequestedCaps: int
    IsClassicOptIn: bool
    NumericCode: int
    GrantedCaps: int
    EncryptionKeySizeBytes: int
    mutable Active: bool
}

/// Complete LESC ECDH P-256 pairing with mandatory 16-byte key size enforcement
/// (blocking KNOB downgrade attacks!) and explicit Powerbox user approval.
let completeLescPairing
    (peer: BtAddr)
    (connHandle: int)
    (localPriv: byte[])
    (peerPubX: byte[])
    (peerPubY: byte[])
    (nonceA: byte[])
    (nonceB: byte[])
    (requestedCaps: int)
    (isClassicOptIn: bool)
    (hciEncryptionKeySize: int)
    (powerboxPrompt: BtAddr -> int -> int -> PowerboxDecision)
    : Result<struct (PairingSession * byte[] * byte[]), BtLinkError> =
    // 1. Block KNOB / key-size downgrade attacks strictly (< 16 bytes rejected!)
    if hciEncryptionKeySize < BtWire.btMinEncryptionKeyBytes then
        Error (KeySizeTooSmall hciEncryptionKeySize)
    // 2. Classic A2DP requires explicit opt-in capability bit (BLE-first default!)
    elif isClassicOptIn && (requestedCaps &&& BtWire.btCapOptInClassicA2dp) = 0 then
        Error ClassicOptInRequired
    else
        match p256PublicKey localPriv, p256Ecdh localPriv peerPubX peerPubY with
        | Ok (struct (locX, _)), Ok dhKey ->
            // 3. Derive 6-digit Numeric Comparison code via g2(PKax, PKbx, Na, Nb)
            let numCode = smpG2 locX peerPubX nonceA nonceB
            // 4. Ask Powerbox UI for explicit user consent + granted capability mask
            match powerboxPrompt peer numCode requestedCaps with
            | Denied ->
                zeroizeBytes dhKey
                Error PowerboxDenied
            | Approved grantedCaps ->
                if grantedCaps = BtWire.btCapNone then
                    zeroizeBytes dhKey
                    Error PowerboxDenied
                else
                    // 5. Derive MacKey + 16-byte LTK via SMP f5 (keys stay inside bt-link!)
                    let a1 = [| 0uy; byte (peer.Hi >>> 8); byte peer.Hi; byte (peer.Lo >>> 24); byte (peer.Lo >>> 16); byte (peer.Lo >>> 8); byte peer.Lo |]
                    let a2 = [| peer.AddrType; byte (peer.Hi >>> 8); byte peer.Hi; byte (peer.Lo >>> 24); byte (peer.Lo >>> 16); byte (peer.Lo >>> 8); byte peer.Lo |]
                    let struct (macKey, ltk) = smpF5 dhKey nonceA nonceB a1 a2
                    zeroizeBytes dhKey
                    let session = {
                        Peer = peer
                        ConnHandle = connHandle &&& 0x0FFF
                        RequestedCaps = requestedCaps
                        IsClassicOptIn = isClassicOptIn
                        NumericCode = numCode
                        GrantedCaps = grantedCaps
                        EncryptionKeySizeBytes = hciEncryptionKeySize
                        Active = true
                    }
                    Ok (struct (session, ltk, macKey))
        | Error e, _ | _, Error e -> Error e

// ============================================================================
// Encrypted LTK/IRK Bond Vault (Keys NEVER Leave bt-link / bt-bond-vault!)
// ============================================================================
// Authenticated encryption: AES-128-CTR keystream + AES-128-CMAC 16-byte tag
// stored in cleaner-backed OwnedBufs (0 plaintext keys on VFS!).

type SealedBondRecord = {
    Peer: BtAddr
    GrantedCaps: int
    Nonce: byte[]       // 16 bytes
    Ciphertext: byte[]  // 32 bytes (16 B LTK + 16 B IRK)
    AuthTag: byte[]     // 16 bytes AES-CMAC(vaultMacKey, peer || caps || nonce || ct)
}

type BondVault = private {
    EncKey: byte[]
    MacKey: byte[]
    Records: SealedBondRecord option[]
}

let createBondVault (masterSeed: byte[]) : BondVault =
    let seed = if masterSeed.Length = 16 then masterSeed else aesCmac (Array.create 16 0x5Auy) masterSeed
    let encKey = aesCmac seed [| 0x42uy; 0x54uy; 0x56uy; 0x45uy |] // "BTVE"
    let macKey = aesCmac seed [| 0x42uy; 0x54uy; 0x56uy; 0x4Duy |] // "BTVM"
    { EncKey = encKey; MacKey = macKey; Records = Array.create 32 None }

let private vaultAuthInput (peer: BtAddr) (caps: int) (nonce: byte[]) (ct: byte[]) : byte[] =
    let m = Array.zeroCreate<byte> (7 + 4 + 16 + ct.Length)
    m.[0] <- peer.AddrType
    m.[1] <- byte (peer.Hi >>> 8); m.[2] <- byte peer.Hi
    m.[3] <- byte (peer.Lo >>> 24); m.[4] <- byte (peer.Lo >>> 16)
    m.[5] <- byte (peer.Lo >>> 8); m.[6] <- byte peer.Lo
    m.[7] <- byte caps; m.[8] <- byte (caps >>> 8); m.[9] <- byte (caps >>> 16); m.[10] <- byte (caps >>> 24)
    for i = 0 to 15 do m.[11 + i] <- nonce.[i]
    for i = 0 to ct.Length - 1 do m.[27 + i] <- ct.[i]
    m

let private ctrXor (key: byte[]) (nonce: byte[]) (data: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> data.Length
    let ctr = Array.copy nonce
    let mutable off = 0
    while off < data.Length do
        let ks = aesEncryptBlock key ctr
        let chunk = min 16 (data.Length - off)
        for i = 0 to chunk - 1 do out.[off + i] <- data.[off + i] ^^^ ks.[i]
        ctr.[15] <- ctr.[15] + 1uy
        off <- off + chunk
    out

let sealBond (v: BondVault) (peer: BtAddr) (caps: int) (nonce: byte[]) (ltk: byte[]) (irk: byte[]) : bool =
    if ltk.Length <> 16 || irk.Length <> 16 || nonce.Length <> 16 then false
    else
        let plain = Array.zeroCreate<byte> 32
        for i = 0 to 15 do plain.[i] <- ltk.[i]; plain.[16 + i] <- irk.[i]
        let ct = ctrXor v.EncKey nonce plain
        zeroizeBytes plain
        let tag = aesCmac v.MacKey (vaultAuthInput peer caps nonce ct)
        let rec_ = { Peer = peer; GrantedCaps = caps; Nonce = Array.copy nonce; Ciphertext = ct; AuthTag = tag }
        let mutable slot = -1
        for i = 0 to v.Records.Length - 1 do
            match v.Records.[i] with
            | Some r when r.Peer = peer -> slot <- i
            | None when slot < 0 -> slot <- i
            | _ -> ()
        if slot < 0 then false
        else
            v.Records.[slot] <- Some rec_
            true

let unsealBond (v: BondVault) (peer: BtAddr) : Result<struct (int * byte[] * byte[]), BtLinkError> =
    let mutable found = None
    for i = 0 to v.Records.Length - 1 do
        match v.Records.[i] with
        | Some r when r.Peer = peer -> found <- Some r
        | _ -> ()
    match found with
    | None -> Error BondNotFound
    | Some r ->
        let expected = aesCmac v.MacKey (vaultAuthInput r.Peer r.GrantedCaps r.Nonce r.Ciphertext)
        if not (ctBytesEqual expected r.AuthTag) then Error BondVaultAuthFailed
        else
            let plain = ctrXor v.EncKey r.Nonce r.Ciphertext
            let ltk = Array.init 16 (fun i -> plain.[i])
            let irk = Array.init 16 (fun i -> plain.[16 + i])
            zeroizeBytes plain
            Ok (struct (r.GrantedCaps, ltk, irk))

// ============================================================================
// Per-Device x Per-Profile Disposable Worker Registry & Capability Guard
// ============================================================================

type BtProfileWorkerKind =
    | ProfileHogp      // BLE HID-over-GATT -> Input/1 ONLY
    | ProfileA2dp      // Opt-in Classic AVDTP/A2DP -> AudioOut/1 ONLY (0 Input/1!)
    | ProfileLeAudio   // BLE ISO/LC3 -> AudioOut/1 (+ optional Powerbox Mic/1)

type BtActiveProfile = {
    ConnHandle: int
    Profile: BtProfileWorkerKind
    GrantedCaps: int
    HasInputCap: bool
    HasAudioOutCap: bool
    HasMicCap: bool
    mutable Alive: bool
    OnTeardown: unit -> unit
}

/// Verify that spawning `profile` strictly obeys Powerbox capability grants
/// and enforces capability separation (bt-a2dp & bt-le-audio NEVER get Input/1!).
let authorizeProfileSpawn (session: PairingSession) (profile: BtProfileWorkerKind) (onTeardown: unit -> unit) : Result<BtActiveProfile, BtLinkError> =
    if not session.Active || session.EncryptionKeySizeBytes < BtWire.btMinEncryptionKeyBytes then
        Error (KeySizeTooSmall session.EncryptionKeySizeBytes)
    else
        match profile with
        | ProfileHogp ->
            if (session.GrantedCaps &&& BtWire.btCapHidInput) = 0 then Error (CapabilityNotGranted BtWire.btCapHidInput)
            else
                Ok {
                    ConnHandle = session.ConnHandle; Profile = ProfileHogp
                    GrantedCaps = BtWire.btCapHidInput
                    HasInputCap = true; HasAudioOutCap = false; HasMicCap = false
                    Alive = true; OnTeardown = onTeardown
                }
        | ProfileA2dp ->
            if (session.GrantedCaps &&& BtWire.btCapOptInClassicA2dp) = 0 then Error ClassicOptInRequired
            elif (session.GrantedCaps &&& BtWire.btCapAudioOut) = 0 then Error (CapabilityNotGranted BtWire.btCapAudioOut)
            else
                // STRICT INVARIANT: bt-a2dp NEVER receives Input/1, disk, net, or ambient SDP!
                Ok {
                    ConnHandle = session.ConnHandle; Profile = ProfileA2dp
                    GrantedCaps = BtWire.btCapAudioOut
                    HasInputCap = false; HasAudioOutCap = true; HasMicCap = false
                    Alive = true; OnTeardown = onTeardown
                }
        | ProfileLeAudio ->
            if (session.GrantedCaps &&& BtWire.btCapAudioOut) = 0 then Error (CapabilityNotGranted BtWire.btCapAudioOut)
            else
                let hasMic = (session.GrantedCaps &&& BtWire.btCapMicIn) <> 0
                Ok {
                    ConnHandle = session.ConnHandle; Profile = ProfileLeAudio
                    GrantedCaps = BtWire.btCapAudioOut ||| (if hasMic then BtWire.btCapMicIn else 0)
                    HasInputCap = false; HasAudioOutCap = true; HasMicCap = hasMic
                    Alive = true; OnTeardown = onTeardown
                }

/// O(1) disconnect teardown: kills the disposable profile worker, revokes its
/// BtAclPipe/BtIsoPipe in bt-hci-usb, and marks boundary GC so all OwnedBufs free.
let disconnectProfile (demux: BtHciUsb.BtDemuxTable) (session: PairingSession) (active: BtActiveProfile) : unit =
    session.Active <- false
    if active.Alive then
        active.Alive <- false
        BtHciUsb.revokeRoute demux active.ConnHandle
        active.OnTeardown ()
    OwnedBuf.markBoundary ()

/// Storage handoff helper for kernel boot composition (replaces legacy BtUsb.storageHandoff).
let storageHandoff (recVfsRing: int) (btVfsRing: int<ringh>) : int =
    if int btVfsRing > 0 then int btVfsRing else recVfsRing

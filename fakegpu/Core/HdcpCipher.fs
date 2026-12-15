// HDCP 1.x cipher (hdcpBlockCipher) for the emulated Intel GPU.
//
// Ported from rtjohnso/hdcp, FreeBSD license, Rob Johnson and Mikhail Rubnich
// (hdcp_cipher.c / hdcp.c). The original is bit-sliced (64 independent cipher
// instances per machine word); this port runs a single instance with one int
// (0 or 1) per state bit. The S-box boolean formulas of the original were
// turned into the equivalent 4-bit lookup tables by evaluating them on all 16
// inputs (they equal the spec's Tables of S-boxes Sk0..6 / Sb0..6).
//
// Cipher summary (HDCP 1.x spec section 4):
//   * Block module: two 84-bit registers, K (Kx|Ky|Kz, 28 bits each) and
//     B (Bx|By|Bz). Each round: B-round (Bz' = SboxB(Bx); linear diffusion of
//     Bz,By into Bx,By, keyed by Ky), then the K-round (same shape, no key).
//   * LFSR module: four LFSRs (13/14/16/17 bits) feeding a 4-stage shuffle
//     network; during "rekey" its output bit replaces Ky[13] each round.
//   * Output function: 24 bits per round, nonlinear combination of Bz/Kz plus
//     By/Ky taps.
//   * hdcpBlockCipher(K, REPEATER||Bin): load K and the 65-bit input, run 48
//     warm-up rounds, take Bx|By as the 56-bit Ki, reload (K := B,
//     B := input, LFSRs seeded from Ki), run 56 more rounds with rekey on; the
//     last four rounds' 16 low output bits give Mi (MSB 16-bit chunk first) and
//     the 8 high output bits of the last two give Ri.
//   * Authentication: (Ks, R0, M0) = hdcpBlockCipher(Km, REPEATER||An).
//     Per encrypted frame i >= 1: (Ki, Ri, Mi) = hdcpBlockCipher(Ks, REPEATER||Mi-1).
//
// Also contains a self-consistent fake key-distribution scheme (NOT the real
// HDCP master key): a symmetric 40x40 matrix of 56-bit values derived from a
// fixed splitmix64 seed, so Km computed by source and sink agree.
//
// NativeAOT-safe: no printf-family formatting, no %A, no reflection.
module FakeGpu.HdcpCipher

// ---------------------------------------------------------------------------
// Tables
// ---------------------------------------------------------------------------

// S-boxes. Index = A<<3 | B<<2 | C<<1 | D with D = in[i], C = in[i+7],
// B = in[i+14], A = in[i+21]; the output nibble uses the same bit order.
let private sboxK : int[][] =
    [| [|  8; 14;  5;  9;  3;  0; 12;  6;  1; 11; 15;  2;  4;  7; 10; 13 |]
       [|  1;  6;  4; 15;  8;  3; 11;  5; 10;  0;  9; 12;  7; 13; 14;  2 |]
       [| 13; 11;  8;  6;  7;  4;  2; 15;  1; 12; 14;  0; 10;  3;  9;  5 |]
       [|  0; 14; 11;  7; 12;  3;  2; 13; 15;  4;  8;  1;  9; 10;  5;  6 |]
       [| 12;  7; 15;  8; 11; 14;  1;  4;  6; 10;  3;  5;  0;  9; 13;  2 |]
       [|  1; 12;  7;  2;  8;  3;  4; 14; 11;  5;  0; 15; 13;  6; 10;  9 |]
       [| 10;  7;  6;  1;  0; 14;  3; 13; 12;  9; 11;  2; 15;  5;  4;  8 |] |]

let private sboxB : int[][] =
    [| [| 12;  9;  3;  0; 11;  5; 13;  6;  2;  4; 14;  7;  8; 15;  1; 10 |]
       [|  3;  8; 14;  1;  5;  2; 11; 13; 10;  4;  9;  7;  6; 15; 12;  0 |]
       [|  7;  4;  1; 10; 11; 13; 14;  3; 12; 15;  6;  0;  2;  8;  9;  5 |]
       [|  6;  3;  1;  4; 10; 12; 15;  2;  5; 14; 11;  8;  9;  7;  0; 13 |]
       [|  3;  6; 15; 12;  4;  1;  9;  2;  5;  8; 10;  7; 11; 13;  0; 14 |]
       [| 11; 14;  6;  8;  5;  2; 12;  7;  1;  4; 15;  3; 10; 13;  9;  0 |]
       [|  1; 11;  7;  4;  2;  5; 12;  9; 13;  6;  8; 15; 14;  0;  3; 10 |] |]

// Diffusion network wiring (shared by the K and B networks).
// zmap = 1: input comes from Z, else from Y; imap = index into that register.
let private zmap : int[][] =
    [| [| 1; 1; 1; 1; 1; 0; 0; 0 |]
       [| 1; 1; 1; 1; 1; 0; 0; 0 |]
       [| 1; 1; 1; 1; 1; 0; 0; 0 |]
       [| 1; 0; 0; 0; 0; 0; 0; 0 |]
       [| 1; 0; 0; 0; 0; 1; 1; 1 |]
       [| 1; 0; 0; 0; 0; 1; 1; 1 |]
       [| 1; 0; 0; 0; 0; 1; 1; 1 |] |]

let private imap : int[][] =
    [| [|  0;  7; 10; 13; 16; 16; 20; 24 |]
       [|  1;  8; 11; 14; 17; 17; 21; 25 |]
       [|  2;  9; 12; 15; 18; 18; 22; 26 |]
       [|  3;  0;  3;  6;  9; 19; 23; 27 |]
       [|  4;  1;  4;  7; 10; 19; 22; 25 |]
       [|  5;  2;  5;  8; 11; 20; 23; 26 |]
       [|  6; 12; 13; 14; 15; 21; 24; 27 |] |]

// Output index; column j == 0 or j > 4 writes X, else Y.
let private omap : int[][] =
    [| [|  0;  0;  1;  2;  3;  1;  2;  3 |]
       [|  4;  4;  5;  6;  7;  5;  6;  7 |]
       [|  8;  8;  9; 10; 11;  9; 10; 11 |]
       [| 12; 12; 13; 14; 15; 13; 14; 15 |]
       [| 16; 16; 17; 18; 19; 17; 18; 19 |]
       [| 20; 20; 21; 22; 23; 21; 22; 23 |]
       [| 24; 24; 25; 26; 27; 25; 26; 27 |] |]

// Output function: out[i] = XOR_{j<7} (Bz[t[j]] & Kz[t[j+8]]) ^ By[t[7]] ^ Ky[t[15]].
let private outputTable : int[][] =
    [| [| 17; 26; 22; 27; 21; 18;  2;  5;  3;  6;  0;  9;  4; 22;  5; 10 |]
       [|  5; 20; 15; 24;  2; 25;  0; 16; 20; 18;  7; 23; 15;  5;  3; 25 |]
       [| 22;  5; 14; 16; 25; 17; 20; 11;  7; 19;  2; 10; 22;  4; 13; 21 |]
       [| 19;  3; 15; 11; 21; 16; 27;  1;  6; 14;  9;  8; 17; 18; 12; 24 |]
       [| 19;  6; 17; 18; 22;  7;  9; 12; 25;  6;  5;  2; 10; 15; 21;  8 |]
       [|  3;  7;  4;  8; 16;  6;  5; 17; 27; 14;  2;  4; 24; 19;  1; 12 |]
       [|  8; 21; 27;  2; 11; 24; 12;  3; 17; 26;  4; 16; 27;  7; 22; 11 |]
       [|  9;  5;  7;  4;  8; 13;  3; 15;  9; 10; 19; 11;  7;  6;  8; 23 |]
       [| 26; 13; 23; 10; 11;  7; 15; 19; 13; 12; 18; 24; 15; 23;  7; 16 |]
       [|  1;  0; 19; 11; 13; 16; 24; 18;  0;  5; 20; 25;  1; 24;  9; 27 |]
       [| 26; 13;  9; 14; 10;  4;  1;  2; 14; 23; 27; 25; 17; 19;  1; 22 |]
       [| 21; 15;  5;  3; 13; 25; 16; 27;  6; 21; 17; 15; 26; 11; 16;  7 |]
       [| 20;  7; 18; 12; 17;  1; 16;  0; 11; 22; 20;  0; 26; 23; 17;  2 |]
       [| 14; 23;  1; 12; 24;  6; 18;  9;  8;  4;  3; 14; 20; 26; 23; 15 |]
       [| 19;  6; 21; 25; 23;  1; 10;  8; 19;  0; 18;  2; 13;  8; 24; 14 |]
       [|  3;  0; 27; 23; 19;  8;  4;  7; 16; 21; 24; 25; 12; 27; 15; 18 |]
       [|  6;  5; 14; 22; 24; 18;  2; 21;  3;  5;  8; 25;  7; 27;  2; 26 |]
       [|  3;  4;  2;  6; 22; 14; 12; 26; 11; 14; 23; 17; 22; 13; 19;  4 |]
       [| 25; 21; 19;  9; 10; 15; 13; 22;  1; 16; 14; 11; 12;  6; 10; 19 |]
       [| 23; 11; 10; 20;  1; 12; 14;  4; 21;  1; 10; 20; 18; 26;  9; 13 |]
       [| 11; 26; 20; 17;  8; 23;  0; 24; 20; 21;  9; 25; 12;  3; 15;  0 |]
       [|  9; 17; 26;  4; 27;  0; 15;  6; 18; 12; 21; 27;  1; 16; 24; 20 |]
       [| 22; 12;  2; 10;  7; 20; 25; 13; 13;  0;  3; 16; 22; 11; 26;  9 |]
       [| 27; 24; 26;  8;  0;  9; 18; 23;  2;  0; 13;  5;  4;  8; 10;  3 |] |]

// LFSR definitions: taps (3), feedback positions, length.
let private lfsrTaps : int[][] = [| [| 3; 7; 12 |]; [| 4; 8; 13 |]; [| 5; 9; 15 |]; [| 5; 11; 16 |] |]
let private lfsrFeedbacks : int[][] =
    [| [| 4; 8; 10; 12 |]; [| 3; 5; 6; 9; 10; 13 |]; [| 4; 6; 7; 11; 14; 15 |]; [| 4; 10; 14; 16 |] |]
let private lfsrLens = [| 13; 14; 16; 17 |]

// ---------------------------------------------------------------------------
// Cipher state (one bit per int, values 0/1)
// ---------------------------------------------------------------------------

type private Lfsr(len: int) =
    member val State : int[] = Array.zeroCreate 17
    member val Zero = 0 with get, set
    member _.Len = len
    member this.Bit(i: int) = this.State.[(this.Zero + i) % len]
    member this.SetBit(i: int, v: int) = this.State.[(this.Zero + i) % len] <- v

type private CipherState() =
    // K.[0] = Kx, K.[1] = Ky, K.[2] = Kz; same for B.
    member val K : int[][] = [| Array.zeroCreate 28; Array.zeroCreate 28; Array.zeroCreate 28 |]
    member val B : int[][] = [| Array.zeroCreate 28; Array.zeroCreate 28; Array.zeroCreate 28 |]
    member val Lfsrs : Lfsr[] = Array.init 4 (fun i -> Lfsr(lfsrLens.[i]))
    member val SnA : int[] = Array.zeroCreate 4
    member val SnB : int[] = Array.zeroCreate 4
    member val Rekey = false with get, set

let private lfsrShift (r: Lfsr) (fb: int[]) =
    let mutable nb = 0
    for f in fb do
        nb <- nb ^^^ r.Bit f
    r.Zero <- (if r.Zero = 0 then r.Len - 1 else r.Zero - 1)
    r.SetBit(0, nb)

// input: 56 bits (Bx then By).
let private lfsrInit (st: CipherState) (input: int[]) =
    for i in 0 .. 3 do
        st.SnA.[i] <- 0
        st.SnB.[i] <- 1
        let r = st.Lfsrs.[i]
        r.Zero <- 0
        Array.fill r.State 0 17 0
    let load (r: Lfsr) (start: int) (n: int) (invIdx: int) =
        for i in 0 .. n - 1 do
            r.SetBit(i, input.[start + i])
        r.SetBit(n, input.[invIdx] ^^^ 1)
    load st.Lfsrs.[0] 0 12 6
    load st.Lfsrs.[1] 12 13 18
    load st.Lfsrs.[2] 25 15 32
    load st.Lfsrs.[3] 40 16 47

let private lfsrClock (st: CipherState) : int =
    let tap i j = let r = st.Lfsrs.[i] in r.Bit lfsrTaps.[i].[j]
    let mutable d = 0
    for i in 0 .. 3 do
        d <- d ^^^ tap i 0
    for i in 0 .. 3 do
        // Shuffle network stage i, selector S = tap1.
        let s = tap i 1
        let a = st.SnA.[i]
        let b = st.SnB.[i]
        if s = 0 then
            st.SnA.[i] <- b
            st.SnB.[i] <- d
            d <- a
        else
            st.SnA.[i] <- d
            st.SnB.[i] <- a
            d <- b
    for i in 0 .. 3 do
        d <- d ^^^ tap i 2
    for i in 0 .. 3 do
        lfsrShift st.Lfsrs.[i] lfsrFeedbacks.[i]
    d

let private sbox (tbl: int[][]) (input: int[]) (output: int[]) =
    for i in 0 .. 6 do
        let x = input.[i] ||| (input.[i + 7] <<< 1) ||| (input.[i + 14] <<< 2) ||| (input.[i + 21] <<< 3)
        let v = tbl.[i].[x]
        output.[i] <- v &&& 1
        output.[i + 7] <- (v >>> 1) &&& 1
        output.[i + 14] <- (v >>> 2) &&& 1
        output.[i + 21] <- (v >>> 3) &&& 1

// Linear diffusion: reads Z and Y, writes X and Y. If key is given (B network)
// column 0 is XORed with key[i] and columns 5..7 with key[7*(j-4)+i].
let private diffuse (z: int[]) (y: int[]) (x: int[]) (key: int[]) =
    let inp = Array2D.zeroCreate<int> 7 8
    for i in 0 .. 6 do
        for j in 0 .. 7 do
            inp.[i, j] <- (if zmap.[i].[j] = 1 then z.[imap.[i].[j]] else y.[imap.[i].[j]])
    for j in 0 .. 7 do
        let mutable o6 = 0
        for i in 0 .. 6 do
            o6 <- o6 ^^^ inp.[i, j]
        for i in 0 .. 6 do
            let v0 = if i < 6 then o6 ^^^ inp.[i, j] else o6
            let k =
                if isNull key then 0
                elif j = 0 then key.[i]
                elif j < 5 then 0
                else key.[7 * (j - 4) + i]
            let v = v0 ^^^ k
            if j = 0 || j > 4 then x.[omap.[i].[j]] <- v else y.[omap.[i].[j]] <- v

let private blockModule (st: CipherState) =
    // B round (keyed by Ky, before the K round updates it).
    let newBz = Array.zeroCreate 28
    sbox sboxB st.B.[0] newBz
    diffuse st.B.[2] st.B.[1] st.B.[0] st.K.[1]
    Array.blit newBz 0 st.B.[2] 0 28
    // K round.
    let newKz = Array.zeroCreate 28
    sbox sboxK st.K.[0] newKz
    diffuse st.K.[2] st.K.[1] st.K.[0] null
    Array.blit newKz 0 st.K.[2] 0 28

let private outputFunction (st: CipherState) (result: int[]) =
    let bz = st.B.[2]
    let by = st.B.[1]
    let kz = st.K.[2]
    let ky = st.K.[1]
    for i in 0 .. 23 do
        let t = outputTable.[i]
        let mutable r = 0
        for j in 0 .. 6 do
            r <- r ^^^ (bz.[t.[j]] &&& kz.[t.[j + 8]])
        result.[i] <- r ^^^ by.[t.[7]] ^^^ ky.[t.[15]]

let private hdcpRound (st: CipherState) (output: int[]) =
    if not (isNull output) then outputFunction st output
    blockModule st
    let t = lfsrClock st
    if st.Rekey then st.K.[1].[13] <- t

// Flat 84-bit register access (X = 0..27, Y = 28..55, Z = 56..83).
let private setFlat (reg: int[][]) (idx: int) (v: int) = reg.[idx / 28].[idx % 28] <- v
let private getFlat (reg: int[][]) (idx: int) = reg.[idx / 28].[idx % 28]

let private loadInput (st: CipherState) (repeater: bool) (bin: uint64) =
    for r in st.B do Array.fill r 0 28 0
    for i in 0 .. 63 do
        setFlat st.B i (int ((bin >>> i) &&& 1UL))
    setFlat st.B 64 (if repeater then 1 else 0)

let private bitsToU64 (bits: int[]) (off: int) (n: int) =
    let mutable v = 0UL
    for i in 0 .. n - 1 do
        if bits.[off + i] <> 0 then v <- v ||| (1UL <<< i)
    v

/// HDCP block cipher (BS_HDCPBlockCipher). k: 56-bit key (Km or Ks);
/// bin: 64-bit input (An or Mi-1). Returns (Ki 56-bit, Ri 16-bit, Mi 64-bit).
let blockCipher (k: uint64) (repeater: bool) (bin: uint64) : struct (uint64 * uint16 * uint64) =
    let st = CipherState()
    for r in st.K do Array.fill r 0 28 0
    for i in 0 .. 55 do
        setFlat st.K i (int ((k >>> i) &&& 1UL))
    loadInput st repeater bin
    st.Rekey <- false
    // 48 warm-up rounds.
    for _ in 1 .. 48 do
        blockModule st
    let flatB = Array.init 84 (fun i -> getFlat st.B i)
    let ki = bitsToU64 flatB 0 56
    // Reload: LFSRs from Ki, K := B (all 84 bits), B := input.
    lfsrInit st flatB
    for i in 0 .. 83 do
        setFlat st.K i flatB.[i]
    loadInput st repeater bin
    st.Rekey <- true
    for _ in 1 .. 52 do
        hdcpRound st null
    let out = Array.zeroCreate 24
    let mutable mi = 0UL
    let mutable ri = 0UL
    hdcpRound st out
    mi <- mi ||| (bitsToU64 out 0 16 <<< 48)
    hdcpRound st out
    mi <- mi ||| (bitsToU64 out 0 16 <<< 32)
    hdcpRound st out
    mi <- mi ||| (bitsToU64 out 0 16 <<< 16)
    ri <- ri ||| (bitsToU64 out 16 8 <<< 8)
    hdcpRound st out
    mi <- mi ||| bitsToU64 out 0 16
    ri <- ri ||| bitsToU64 out 16 8
    struct (ki, uint16 ri, mi)

/// First part of authentication: (Ks, R0, M0) = hdcpBlockCipher(Km, REPEATER||An).
let authenticate (km: uint64) (repeater: bool) (an: uint64) : struct (uint64 * uint16 * uint64) =
    blockCipher km repeater an

// ---------------------------------------------------------------------------
// Ri' (link integrity) tracking
// ---------------------------------------------------------------------------
//
// Rule implemented (HDCP 1.091 section 2.3 / Fig. 2-3, same in 1.4): for every
// encrypted frame i >= 1 both sides compute
//     (Ki, Ri, Mi) = hdcpBlockCipher(Ks, REPEATER || Mi-1)
// during the vertical blank preceding frame i. Ri' (register 0x08) is replaced
// by that frame's Ri only when i mod 128 == 0, so after `frame` encrypted
// frames Ri' = R_{128*floor(frame/128)}; for frames 0..127 it is still R0.
// (Irate / Enhanced Ri Computation are optional features and not modelled.)

/// Incremental Ri' tracker. Callers normally ask for non-decreasing frames;
/// asking for an earlier frame restarts the chain from M0.
/// With the 3-argument constructor R0 is unknown, so At(frame < 128) throws;
/// pass r0 to get R0 for those frames.
type RiTracker(ks: uint64, repeater: bool, m0: uint64, r0: uint16 voption) =
    let mutable frame = 0
    let mutable mPrev = m0
    let mutable ri = r0
    new(ks: uint64, repeater: bool, m0: uint64) = RiTracker(ks, repeater, m0, ValueNone)
    new(ks: uint64, repeater: bool, m0: uint64, r0: uint16) = RiTracker(ks, repeater, m0, ValueSome r0)
    /// Number of frames the chain has advanced to.
    member _.Frame = frame
    /// Mi of the current frame (M0 at frame 0).
    member _.CurrentM = mPrev
    member _.At(target: int) : uint16 =
        if target < 0 then invalidArg "target" "frame must be >= 0"
        if target < frame then
            frame <- 0
            mPrev <- m0
            ri <- r0
        // Only Ri at multiples of 128 matters; all frames still need the chain.
        while frame < target do
            let struct (_, r, m) = blockCipher ks repeater mPrev
            frame <- frame + 1
            mPrev <- m
            if frame % 128 = 0 then ri <- ValueSome r
        match ri with
        | ValueSome v -> v
        | ValueNone -> invalidArg "target" "frames 0..127 report R0, which this tracker was not given"

/// Ri' after `frame` encrypted frames (frame >= 128; for 0..127 Ri' = R0,
/// which the caller holds from authentication). Uses a fresh tracker; prefer
/// RiTracker for repeated queries.
let frameRi (ks: uint64) (repeater: bool) (m0: uint64) (frame: int) : uint16 =
    RiTracker(ks, repeater, m0).At(frame)

// ---------------------------------------------------------------------------
// Fake licensing authority: KSVs and device keys
// ---------------------------------------------------------------------------

let private mask56 = (1UL <<< 56) - 1UL
let private mask40 = (1UL <<< 40) - 1UL

/// Source (transmitter) KSV. Value of the spec's facsimile Transmitter A1
/// (Table A-1); keys come from our own matrix, not the spec's table.
let SourceAksv = 0xb70361f714UL
/// Sink (receiver) KSV. Value of the spec's facsimile Receiver B1 (Table A-1).
let SinkBksv = 0x511ef21acdUL

/// A valid KSV is 40 bits with exactly 20 ones.
let ksvValid (ksv: uint64) : bool =
    (ksv &&& ~~~mask40) = 0UL && System.Numerics.BitOperations.PopCount ksv = 20

let private splitmix64 (state: uint64 byref) : uint64 =
    state <- state + 0x9E3779B97F4A7C15UL
    let mutable z = state
    z <- (z ^^^ (z >>> 30)) * 0xBF58476D1CE4E5B9UL
    z <- (z ^^^ (z >>> 27)) * 0x94D049BB133111EBUL
    z ^^^ (z >>> 31)

/// Fixed seed of the fake licensing authority.
let private authoritySeed = 0x46414B4547505531UL // "FAKEGPU1"

/// Symmetric 40x40 secret matrix of 56-bit values.
let private secretMatrix : uint64[,] =
    let m = Array2D.zeroCreate<uint64> 40 40
    let mutable s = authoritySeed
    for i in 0 .. 39 do
        for j in i .. 39 do
            let v = splitmix64 &s &&& mask56
            m.[i, j] <- v
            m.[j, i] <- v
    m

/// The 40 private device keys for a KSV: key_i = sum_j M[i][j]*ksv_bit_j mod 2^56.
let deviceKeys (ksv: uint64) : uint64[] =
    Array.init 40 (fun i ->
        let mutable acc = 0UL
        for j in 0 .. 39 do
            if (ksv >>> j) &&& 1UL <> 0UL then acc <- acc + secretMatrix.[i, j]
        acc &&& mask56)

/// Km = sum of myKeys[i] over the set bits i of the other side's KSV, mod 2^56.
let km (myKeys: uint64[]) (otherKsv: uint64) : uint64 =
    let mutable acc = 0UL
    for i in 0 .. 39 do
        if (otherKsv >>> i) &&& 1UL <> 0UL then acc <- acc + myKeys.[i]
    acc &&& mask56

// ---------------------------------------------------------------------------
// Self-test
// ---------------------------------------------------------------------------

let private hex (v: uint64) = v.ToString("x")

/// Every vector of hdcp.c print_test_vectors (spec Tables A-3/A-4: Ks, R0,
/// M0, K1, M1 for REPEATER = 0 and 1), Ri chain values from the C reference,
/// and the Km symmetry of the fake key scheme.
let selfTest () : (string * bool) list =
    let kms = [| 0x5309c7d22fceccUL; 0xf6aee46089c923UL; 0x4afe34dbec1205UL; 0xa423d78b8676a7UL |]
    let ans = [| 0x34271c130c070403UL; 0x445e62a53ad10fe5UL; 0x83bec2bb01c66e07UL; 0x0351f7175406a74dUL |]
    let ksT = [| 0x54294b7c040e35UL; 0x4e60d941d0e8b1UL; 0x2c9bef71df792eUL; 0x1963deb799ee82UL
                 0xbc607b21d48e97UL; 0xb7894f1754caaaUL; 0xfe3717c12f3bb1UL; 0xaac4147081a2d0UL |]
    let r0T = [| 0x8ae0us; 0xfb65us; 0x3435us; 0x4fd5us; 0x6485us; 0x3f68us; 0xdd9bus; 0x7930us |]
    let m0T = [| 0xa02bc815e73d001cUL; 0xe7d28b9b2f46c49dUL; 0x8e1e91f6d8ae4c25UL; 0xd05d8c26378a126eUL
                 0x372d3dce38bbe78fUL; 0x43d609c682c956e1UL; 0x536dee1e44a58bf4UL; 0x38b57ad3cdd1b266UL |]
    let k1T = [| 0xd692b7ee1d40e8UL; 0xe46f51311a959aUL; 0xf3e27849d067c1UL; 0x65f793e160ec27UL
                 0x98b281e1876a9aUL; 0xffbfea4bc7fd2cUL; 0xa1ec276b2ddaf0UL; 0x0f0b83888e3209UL |]
    let m1T = [| 0x1dbf44e50f523e56UL; 0x445b5c6eebf657ffUL; 0x23d89127a5ee6c26UL; 0x68be984885aafef7UL
                 0x016f9561e001f80dUL; 0x2a067368042fa1aaUL; 0xb365f8813c45db0bUL; 0x06471e358f601ce4UL |]
    let results = ResizeArray<string * bool>()
    let check (name: string) (got: uint64) (want: uint64) =
        let ok = got = want
        let msg = if ok then name + " = " + hex got else name + " = " + hex got + " (want " + hex want + ")"
        results.Add((msg, ok))
    for i in 0 .. 7 do
        let rep = i >= 4
        let tag = "vec" + string (i % 4) + " REPEATER=" + (if rep then "1" else "0")
        let struct (ks, r0, m0) = authenticate kms.[i % 4] rep ans.[i % 4]
        check (tag + " Ks") ks ksT.[i]
        check (tag + " R0") (uint64 r0) (uint64 r0T.[i])
        check (tag + " M0") m0 m0T.[i]
        let struct (k1, _, m1) = blockCipher ks rep m0
        check (tag + " K1") k1 k1T.[i]
        check (tag + " M1") m1 m1T.[i]
    // Ri' chain, reference values from the C code (ref_chain.c) for vector 0.
    let chain = [ (false, 128, 0x6153us); (false, 256, 0xd189us); (false, 384, 0x2b74us)
                  (true, 128, 0xed21us); (true, 256, 0x97e0us); (true, 384, 0xec2bus) ]
    let trackers = [| None; None |]
    for (rep, f, want) in chain do
        let struct (ks, r0, m0) = authenticate kms.[0] rep ans.[0]
        let idx = if rep then 1 else 0
        let t =
            match trackers.[idx] with
            | Some t -> t
            | None ->
                let t = RiTracker(ks, rep, m0, r0)
                trackers.[idx] <- Some t
                t
        let tag = "vec0 REPEATER=" + (if rep then "1" else "0")
        check (tag + " Ri'(frame " + string f + ")") (uint64 (t.At f)) (uint64 want)
        check (tag + " Ri'(frame " + string (f + 127) + ")") (uint64 (t.At(f + 127))) (uint64 want)
    // Tracker details: before 128 it reports R0, restart on earlier frame, frameRi agrees.
    do
        let struct (ks, r0, m0) = authenticate kms.[0] false ans.[0]
        let t = RiTracker(ks, false, m0, r0)
        check "RiTracker At(0) = R0" (uint64 (t.At 0)) 0x8ae0UL
        check "RiTracker At(127) = R0" (uint64 (t.At 127)) 0x8ae0UL
        check "RiTracker At(200)" (uint64 (t.At 200)) 0x6153UL
        check "RiTracker At(130) after rewind" (uint64 (t.At 130)) 0x6153UL
        check "frameRi 256" (uint64 (frameRi ks false m0 256)) 0xd189UL
    // Fake licensing authority.
    results.Add(("ksvValid SourceAksv", ksvValid SourceAksv))
    results.Add(("ksvValid SinkBksv", ksvValid SinkBksv))
    results.Add(("ksvValid rejects 19 ones", not (ksvValid 0x7ffffUL)))
    results.Add(("ksvValid rejects > 40 bits", not (ksvValid (0xfffffUL <<< 21))))
    let pairs = [ (SourceAksv, SinkBksv); (0x43f72d5066UL, 0xe72697f401UL); (0xfffff00000UL, 0x00000fffffUL) ]
    for (a, b) in pairs do
        let kmA = km (deviceKeys a) b
        let kmB = km (deviceKeys b) a
        let ok = kmA = kmB && kmA <> 0UL && kmA <= mask56
        results.Add(("Km symmetry " + hex a + "/" + hex b + ": " + hex kmA + " vs " + hex kmB, ok))
    results.Add(("Km differs for different sink",
                 km (deviceKeys SourceAksv) SinkBksv <> km (deviceKeys SourceAksv) 0x43f72d5066UL))
    List.ofSeq results

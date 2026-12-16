/// Gen12 sampler decode of block-compressed texture formats: ETC1, ETC2
/// (RGB8, punch-through alpha, EAC RGBA8), EAC R11 / RG11 (unsigned and
/// signed), BC1-BC5 (S3TC / RGTC).  ADL samples all of these natively
/// (Mesa isl_format.c: ETC/EAC from gfx8, BC1-5 always).  BC6H, BC7 and FXT1
/// are not decoded yet: `decodeTexel` returns false for them and the sampler
/// reports a render gap.
///
/// Block layouts and decode rules follow the Khronos Data Format
/// Specification (ETC1/ETC2/EAC: big-endian 64-bit blocks; S3TC/RGTC:
/// little-endian).  Channel values come out as `RenderSurf.decode` returns
/// them: float bits, normalized from the format's precision (8-bit for
/// ETC/BC1-3 colour, 11-bit for EAC R11, 8-bit for BC4/5).  sRGB formats
/// return the encoded values; the sampler linearizes as for other formats.
module FakeGpu.RenderTexc

open System

let inline private f2u (x: float32) = BitConverter.SingleToUInt32Bits x
let inline private clampi lo hi (v: int) = if v < lo then lo elif v > hi then hi else v
let private unorm8 (v: int) = f2u (float32 v / 255.0f)

// ------------------------------------------------------------------ ETC ---

let private etcMod =
    [| [| 2; 8 |]; [| 5; 17 |]; [| 9; 29 |]; [| 13; 42 |]; [| 18; 60 |]; [| 24; 80 |]; [| 33; 106 |]; [| 47; 183 |] |]
let private etcDist = [| 3; 6; 11; 16; 23; 32; 41; 64 |]

let inline private ext4 (v: int) = (v <<< 4) ||| v
let inline private ext5 (v: int) = (v <<< 3) ||| (v >>> 2)
let inline private ext6 (v: int) = (v <<< 2) ||| (v >>> 4)
let inline private ext7 (v: int) = (v <<< 1) ||| (v >>> 6)
let inline private sext3 (v: int) = if v &&& 4 <> 0 then v - 8 else v

/// ETC1 / ETC2 RGB block at b[o..o+7], texel (x, y): RGBA 8-bit into rgba.
/// `etc2` enables the T / H / planar modes; `pta` is ETC2 punch-through alpha
/// (bit 33 is then the opaque flag and there is no individual mode).
let private etcRgb (b: byte[]) (o: int) (x: int) (y: int) (etc2: bool) (pta: bool) (rgba: int[]) =
    let b0, b1, b2, b3 = int b.[o], int b.[o + 1], int b.[o + 2], int b.[o + 3]
    let b4, b5, b6, b7 = int b.[o + 4], int b.[o + 5], int b.[o + 6], int b.[o + 7]
    let diffBit = b3 &&& 2 <> 0
    let opaque = if pta then diffBit else true
    let diff = if pta then true else diffBit
    let flip = b3 &&& 1 <> 0
    // pixel index: column-major, LSBs in bits 15..0, MSBs in bits 31..16
    let i = x * 4 + y
    let lsbs = (b6 <<< 8) ||| b7
    let msbs = (b4 <<< 8) ||| b5
    let idx = (((msbs >>> i) &&& 1) <<< 1) ||| ((lsbs >>> i) &&& 1)
    let set r g bl a = rgba.[0] <- clampi 0 255 r; rgba.[1] <- clampi 0 255 g; rgba.[2] <- clampi 0 255 bl; rgba.[3] <- a
    let r5 = b0 >>> 3
    let g5 = b1 >>> 3
    let bb5 = b2 >>> 3
    let rOv = let v = r5 + sext3 (b0 &&& 7) in v < 0 || v > 31
    let gOv = let v = g5 + sext3 (b1 &&& 7) in v < 0 || v > 31
    let bOv = let v = bb5 + sext3 (b2 &&& 7) in v < 0 || v > 31
    if etc2 && diff && rOv then
        // T mode
        let c1 = [| ext4 ((((b0 >>> 3) &&& 3) <<< 2) ||| (b0 &&& 3)); ext4 (b1 >>> 4); ext4 (b1 &&& 15) |]
        let c2 = [| ext4 (b2 >>> 4); ext4 (b2 &&& 15); ext4 (b3 >>> 4) |]
        let d = etcDist.[(((b3 >>> 2) &&& 3) <<< 1) ||| (b3 &&& 1)]
        if not opaque && idx = 2 then set 0 0 0 0
        else
            match idx with
            | 0 -> set c1.[0] c1.[1] c1.[2] 255
            | 1 -> set (c2.[0] + d) (c2.[1] + d) (c2.[2] + d) 255
            | 2 -> set c2.[0] c2.[1] c2.[2] 255
            | _ -> set (c2.[0] - d) (c2.[1] - d) (c2.[2] - d) 255
    elif etc2 && diff && gOv then
        // H mode
        let r1 = ext4 ((b0 >>> 3) &&& 15)
        let g1 = ext4 (((b0 &&& 7) <<< 1) ||| ((b1 >>> 4) &&& 1))
        let bl1 = ext4 ((b1 &&& 8) ||| ((b1 &&& 3) <<< 1) ||| (b2 >>> 7))
        let r2 = ext4 ((b2 >>> 3) &&& 15)
        let g2 = ext4 (((b2 &&& 7) <<< 1) ||| (b3 >>> 7))
        let bl2 = ext4 ((b3 >>> 3) &&& 15)
        let v1 = (r1 <<< 16) ||| (g1 <<< 8) ||| bl1
        let v2 = (r2 <<< 16) ||| (g2 <<< 8) ||| bl2
        let d = etcDist.[(b3 &&& 4) ||| ((b3 &&& 1) <<< 1) ||| (if v1 >= v2 then 1 else 0)]
        if not opaque && idx = 2 then set 0 0 0 0
        else
            match idx with
            | 0 -> set (r1 + d) (g1 + d) (bl1 + d) 255
            | 1 -> set (r1 - d) (g1 - d) (bl1 - d) 255
            | 2 -> set (r2 + d) (g2 + d) (bl2 + d) 255
            | _ -> set (r2 - d) (g2 - d) (bl2 - d) 255
    elif etc2 && diff && bOv then
        // planar mode (always opaque)
        let ro = ext6 ((b0 >>> 1) &&& 0x3F)
        let go = ext7 (((b0 &&& 1) <<< 6) ||| ((b1 >>> 1) &&& 0x3F))
        let bo = ext6 (((b1 &&& 1) <<< 5) ||| (b2 &&& 0x18) ||| ((b2 &&& 3) <<< 1) ||| (b3 >>> 7))
        let rh = ext6 ((((b3 >>> 2) &&& 0x1F) <<< 1) ||| (b3 &&& 1))
        let gh = ext7 (b4 >>> 1)
        let bh = ext6 (((b4 &&& 1) <<< 5) ||| (b5 >>> 3))
        let rv = ext6 (((b5 &&& 7) <<< 3) ||| (b6 >>> 5))
        let gv = ext7 (((b6 &&& 0x1F) <<< 2) ||| (b7 >>> 6))
        let bv = ext6 (b7 &&& 0x3F)
        let p o h v = (x * (h - o) + y * (v - o) + 4 * o + 2) >>> 2
        set (p ro rh rv) (p go gh gv) (p bo bh bv) 255
    else
        let sub2 = if flip then y >= 2 else x >= 2
        let r, g, bl =
            if diff then
                let r1, g1, bl1 = r5, g5, bb5
                if sub2 then ext5 (r1 + sext3 (b0 &&& 7)), ext5 (g1 + sext3 (b1 &&& 7)), ext5 (bl1 + sext3 (b2 &&& 7))
                else ext5 r1, ext5 g1, ext5 bl1
            else
                if sub2 then ext4 (b0 &&& 15), ext4 (b1 &&& 15), ext4 (b2 &&& 15)
                else ext4 (b0 >>> 4), ext4 (b1 >>> 4), ext4 (b2 >>> 4)
        let cw = if sub2 then (b3 >>> 2) &&& 7 else b3 >>> 5
        let a, bm = etcMod.[cw].[0], etcMod.[cw].[1]
        if not opaque && idx = 2 then set 0 0 0 0
        else
            let m =
                match idx with
                | 0 -> if opaque then a else 0
                | 1 -> bm
                | 2 -> -a
                | _ -> -bm
            set (r + m) (g + m) (bl + m) 255

// ------------------------------------------------------------------ EAC ---

let private eacTab =
    [| [| -3; -6; -9; -15; 2; 5; 8; 14 |]; [| -3; -7; -10; -13; 2; 6; 9; 12 |]
       [| -2; -5; -8; -13; 1; 4; 7; 12 |]; [| -2; -4; -6; -13; 1; 3; 5; 12 |]
       [| -3; -6; -8; -12; 2; 5; 7; 11 |]; [| -3; -7; -9; -11; 2; 6; 8; 10 |]
       [| -4; -7; -8; -11; 3; 6; 7; 10 |]; [| -3; -5; -8; -11; 2; 4; 7; 10 |]
       [| -2; -6; -8; -10; 1; 5; 7; 9 |]; [| -2; -5; -8; -10; 1; 4; 7; 9 |]
       [| -2; -4; -8; -10; 1; 3; 7; 9 |]; [| -2; -5; -7; -10; 1; 4; 6; 9 |]
       [| -3; -4; -7; -10; 2; 3; 6; 9 |]; [| -1; -2; -3; -10; 0; 1; 2; 9 |]
       [| -4; -6; -8; -9; 3; 5; 7; 8 |]; [| -3; -5; -7; -9; 2; 4; 6; 8 |] |]

/// The table modifier, multiplier and base of an EAC block for texel (x, y).
let private eacParts (b: byte[]) (o: int) (x: int) (y: int) =
    let mutable bits48 = 0UL
    for k in 2 .. 7 do bits48 <- (bits48 <<< 8) ||| uint64 b.[o + k]
    let i = x * 4 + y
    let ix = int ((bits48 >>> (45 - 3 * i)) &&& 7UL)
    let mult = int b.[o + 1] >>> 4
    eacTab.[int b.[o + 1] &&& 15].[ix], mult, int b.[o]

/// ETC2 EAC alpha (8 bit).
let private eacA8 (b: byte[]) (o: int) (x: int) (y: int) =
    let t, mult, baseV = eacParts b o x y
    clampi 0 255 (baseV + t * mult)

/// EAC R11 as a float (unsigned [0,1] or signed [-1,1]).
let private eacR11 (b: byte[]) (o: int) (x: int) (y: int) (signed: bool) =
    let t, mult, baseU = eacParts b o x y
    if signed then
        let bs = let v = int (sbyte (byte baseU)) in if v = -128 then -127 else v
        let v = if mult <> 0 then bs * 8 + t * mult * 8 else bs * 8 + t
        float32 (clampi -1023 1023 v) / 1023.0f
    else
        let v = if mult <> 0 then baseU * 8 + 4 + t * mult * 8 else baseU * 8 + 4 + t
        float32 (clampi 0 2047 v) / 2047.0f

// ------------------------------------------------------------------- BC ---

let inline private le16 (b: byte[]) (o: int) = int b.[o] ||| (int b.[o + 1] <<< 8)

/// BC1-style colour block at b[o..o+7]: RGBA as floats 0..1.  `fourColor`
/// forces the 4-colour mode (BC2 / BC3 colour blocks).
let private bcColor (b: byte[]) (o: int) (x: int) (y: int) (fourColor: bool) (out: float32[]) =
    let c0, c1 = le16 b o, le16 b (o + 2)
    let rgb (c: int) = float32 (ext5 (c >>> 11)) / 255.0f, float32 (ext6 ((c >>> 5) &&& 63)) / 255.0f, float32 (ext5 (c &&& 31)) / 255.0f
    let r0, g0, b0 = rgb c0
    let r1, g1, b1 = rgb c1
    let idx = int ((uint32 (le16 b (o + 4)) ||| (uint32 (le16 b (o + 6)) <<< 16)) >>> (2 * (y * 4 + x))) &&& 3
    let mix (a: float32) (c: float32) (wa: float32) (wc: float32) (den: float32) = (wa * a + wc * c) / den
    out.[3] <- 1.0f
    match idx with
    | 0 -> out.[0] <- r0; out.[1] <- g0; out.[2] <- b0
    | 1 -> out.[0] <- r1; out.[1] <- g1; out.[2] <- b1
    | 2 ->
        if fourColor || c0 > c1 then
            out.[0] <- mix r0 r1 2.0f 1.0f 3.0f; out.[1] <- mix g0 g1 2.0f 1.0f 3.0f; out.[2] <- mix b0 b1 2.0f 1.0f 3.0f
        else
            out.[0] <- mix r0 r1 1.0f 1.0f 2.0f; out.[1] <- mix g0 g1 1.0f 1.0f 2.0f; out.[2] <- mix b0 b1 1.0f 1.0f 2.0f
    | _ ->
        if fourColor || c0 > c1 then
            out.[0] <- mix r0 r1 1.0f 2.0f 3.0f; out.[1] <- mix g0 g1 1.0f 2.0f 3.0f; out.[2] <- mix b0 b1 1.0f 2.0f 3.0f
        else
            out.[0] <- 0.0f; out.[1] <- 0.0f; out.[2] <- 0.0f; out.[3] <- 0.0f

/// BC4-style single-channel block at b[o..o+7].
let private bc4 (b: byte[]) (o: int) (x: int) (y: int) (signed: bool) =
    let mutable bits48 = 0UL
    for k in 7 .. -1 .. 2 do bits48 <- (bits48 <<< 8) ||| uint64 b.[o + k]
    let ix = int ((bits48 >>> (3 * (y * 4 + x))) &&& 7UL)
    let e (v: byte) =
        if signed then (let s = float32 (sbyte v) in if s < -127.0f then -1.0f else s / 127.0f)
        else float32 v / 255.0f
    let r0, r1 = e b.[o], e b.[o + 1]
    let gt = if signed then sbyte b.[o] > sbyte b.[o + 1] else b.[o] > b.[o + 1]
    match ix with
    | 0 -> r0
    | 1 -> r1
    | k when gt -> (float32 (8 - k) * r0 + float32 (k - 1) * r1) / 7.0f
    | 6 -> if signed then -1.0f else 0.0f
    | 7 -> 1.0f
    | k -> (float32 (6 - k) * r0 + float32 (k - 1) * r1) / 5.0f

// ---------------------------------------------------------------- entry ---

/// Decode texel (x, y) (inside the block) of the block at b[0..]: RGBA
/// channel values into out (float bits).  False when the format is not
/// decoded by the model.
let decodeTexel (name: string) (b: byte[]) (x: int) (y: int) (out: uint32[]) : bool =
    let rgba = Array.zeroCreate<int> 4
    let ok8 () = for c in 0 .. 3 do out.[c] <- unorm8 rgba.[c]
    let fl (v: float32[]) = for c in 0 .. 3 do out.[c] <- f2u v.[c]
    match name with
    | "ETC1_RGB8" -> etcRgb b 0 x y false false rgba; ok8 (); true
    | "ETC2_RGB8" | "ETC2_SRGB8" -> etcRgb b 0 x y true false rgba; ok8 (); true
    | "ETC2_RGB8_PTA" | "ETC2_SRGB8_PTA" -> etcRgb b 0 x y true true rgba; ok8 (); true
    | "ETC2_EAC_RGBA8" | "ETC2_EAC_SRGB8_A8" ->
        etcRgb b 8 x y true false rgba
        rgba.[3] <- eacA8 b 0 x y
        ok8 (); true
    | "EAC_R11" | "EAC_SIGNED_R11" ->
        out.[0] <- f2u (eacR11 b 0 x y (name = "EAC_SIGNED_R11"))
        out.[1] <- 0u; out.[2] <- 0u; out.[3] <- f2u 1.0f; true
    | "EAC_RG11" | "EAC_SIGNED_RG11" ->
        let s = name = "EAC_SIGNED_RG11"
        out.[0] <- f2u (eacR11 b 0 x y s); out.[1] <- f2u (eacR11 b 8 x y s)
        out.[2] <- 0u; out.[3] <- f2u 1.0f; true
    | "BC1_UNORM" | "BC1_UNORM_SRGB" ->
        let v = Array.zeroCreate<float32> 4 in bcColor b 0 x y false v; fl v; true
    | "DXT1_RGB" | "DXT1_RGB_SRGB" ->
        let v = Array.zeroCreate<float32> 4 in bcColor b 0 x y false v; v.[3] <- 1.0f; fl v; true
    | "BC2_UNORM" | "BC2_UNORM_SRGB" ->
        let v = Array.zeroCreate<float32> 4
        bcColor b 8 x y true v
        let i = y * 4 + x
        let a4 = (int b.[i / 2] >>> (4 * (i % 2))) &&& 15
        v.[3] <- float32 (ext4 a4) / 255.0f
        fl v; true
    | "BC3_UNORM" | "BC3_UNORM_SRGB" ->
        let v = Array.zeroCreate<float32> 4
        bcColor b 8 x y true v
        v.[3] <- bc4 b 0 x y false
        fl v; true
    | "BC4_UNORM" | "BC4_SNORM" ->
        out.[0] <- f2u (bc4 b 0 x y (name = "BC4_SNORM")); out.[1] <- 0u; out.[2] <- 0u; out.[3] <- f2u 1.0f; true
    | "BC5_UNORM" | "BC5_SNORM" ->
        let s = name = "BC5_SNORM"
        out.[0] <- f2u (bc4 b 0 x y s); out.[1] <- f2u (bc4 b 8 x y s); out.[2] <- 0u; out.[3] <- f2u 1.0f; true
    | n when n.StartsWith "ASTC_LDR_2D_" -> RenderAstc.texel n b x y out
    | _ -> false

/// Formats `decodeTexel` handles.
let supported (name: string) =
    decodeTexel name (Array.zeroCreate 16) 0 0 (Array.zeroCreate 4)

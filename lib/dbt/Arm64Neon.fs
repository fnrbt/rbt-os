/// Freestanding pure-F# ARM64 NEON & Q-pair instruction encoders extending `Js.Asm.Arm64Asm`.
/// All encodings verified against Apple clang (arm64-apple-darwin).
module Rbt.X64ToArm64.Arm64Neon

open Js.Asm.Arm64Asm

let inline private u (x: int) = uint32 x
let inline private r5 (x: int) = uint32 (x &&& 31)

// ============================================================================
// 128-bit Q-register pair load/store (LDP/STP Qt1, Qt2, [Rn, #off])
// ============================================================================

let private qPairBase (mode: PairMode) (load: bool) =
    let m =
        match mode with
        | PairMode.Post -> 0x00800000u
        | PairMode.Pre -> 0x01800000u
        | _ -> 0x01000000u
    let l = if load then 0x00400000u else 0u
    0xAC000000u ||| m ||| l

let ldpQ (mode: PairMode) rt1 rt2 rn (offset: int) =
    qPairBase mode true ||| (u ((offset / 16) &&& 0x7F) <<< 15) ||| (r5 rt2 <<< 10) ||| (r5 rn <<< 5) ||| r5 rt1

let stpQ (mode: PairMode) rt1 rt2 rn (offset: int) =
    qPairBase mode false ||| (u ((offset / 16) &&& 0x7F) <<< 15) ||| (r5 rt2 <<< 10) ||| (r5 rn <<< 5) ||| r5 rt1

// ============================================================================
// Element insert / extract / broadcast (INS, UMOV, DUP, MOVI)
// ============================================================================

/// INS Vd.S[dstIdx], Vn.S[srcIdx] (preserves all other 32-bit lanes of Vd)
let insS (vd: int) (dstIdx: int) (vn: int) (srcIdx: int) =
    let imm5 = ((dstIdx &&& 3) <<< 3) ||| 4
    let imm4 = (srcIdx &&& 3) <<< 2
    0x6E000400u ||| (u imm5 <<< 16) ||| (u imm4 <<< 11) ||| (r5 vn <<< 5) ||| r5 vd

/// INS Vd.D[dstIdx], Vn.D[srcIdx] (preserves other 64-bit lane of Vd)
let insD (vd: int) (dstIdx: int) (vn: int) (srcIdx: int) =
    let imm5 = ((dstIdx &&& 1) <<< 4) ||| 8
    let imm4 = (srcIdx &&& 1) <<< 3
    0x6E000400u ||| (u imm5 <<< 16) ||| (u imm4 <<< 11) ||| (r5 vn <<< 5) ||| r5 vd

/// INS Vd.S[idx], Wn
let insSFromGpr (vd: int) (idx: int) (rn: int) =
    let imm5 = ((idx &&& 3) <<< 3) ||| 4
    0x4E001C00u ||| (u imm5 <<< 16) ||| (r5 rn <<< 5) ||| r5 vd

/// INS Vd.D[idx], Xn
let insDFromGpr (vd: int) (idx: int) (rn: int) =
    let imm5 = ((idx &&& 1) <<< 4) ||| 8
    0x4E001C00u ||| (u imm5 <<< 16) ||| (r5 rn <<< 5) ||| r5 vd

/// UMOV Wd, Vn.S[idx]
let umovS (rd: int) (vn: int) (idx: int) =
    let imm5 = ((idx &&& 3) <<< 3) ||| 4
    0x0E003C00u ||| (u imm5 <<< 16) ||| (r5 vn <<< 5) ||| r5 rd

/// UMOV Xd, Vn.D[idx]
let umovD (rd: int) (vn: int) (idx: int) =
    let imm5 = ((idx &&& 1) <<< 4) ||| 8
    0x4E003C00u ||| (u imm5 <<< 16) ||| (r5 vn <<< 5) ||| r5 rd

/// DUP Vd.4S, Vn.S[idx]
let dup4s (vd: int) (vn: int) (idx: int) =
    let imm5 = ((idx &&& 3) <<< 3) ||| 4
    0x4E000400u ||| (u imm5 <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

/// MOVI Vd.2D, #0 (zero full 128-bit vector register)
let moviZeroQ (vd: int) = 0x6F00E400u ||| r5 vd

// ============================================================================
// Packed Floating-Point NEON (.4S single, .2D double)
// ============================================================================

let vfadd4s vd vn vm = 0x4E20D400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfadd2d vd vn vm = 0x4E60D400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfsub4s vd vn vm = 0x4EA0D400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfsub2d vd vn vm = 0x4EE0D400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfmul4s vd vn vm = 0x6E20DC00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfmul2d vd vn vm = 0x6E60DC00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfdiv4s vd vn vm = 0x6E20FC00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfdiv2d vd vn vm = 0x6E60FC00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfsqrt4s vd vn = 0x6EA1F800u ||| (r5 vn <<< 5) ||| r5 vd
let vfsqrt2d vd vn = 0x6EE1F800u ||| (r5 vn <<< 5) ||| r5 vd
let vfmin4s vd vn vm = 0x4EA0F400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfmax4s vd vn vm = 0x4E20F400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfmin2d vd vn vm = 0x4EE0F400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfmax2d vd vn vm = 0x4E60F400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vfcmeq4s vd vn vm = 0x4E20E400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfcmgt4s vd vn vm = 0x6EA0E400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfcmge4s vd vn vm = 0x6E20E400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfcmeq2d vd vn vm = 0x4E60E400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfcmgt2d vd vn vm = 0x6EE0E400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vfcmge2d vd vn vm = 0x6E60E400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

// ============================================================================
// Packed Integer / Bitwise / Permute NEON
// ============================================================================

/// BIC Vd.16B, Vn.16B, Vm.16B (Vn & ~Vm)
let vbic16b vd vn vm = 0x4E601C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// MVN/NOT Vd.16B, Vn.16B
let vmvn16b vd vn = 0x6E205800u ||| (r5 vn <<< 5) ||| r5 vd
/// MUL Vd.4S, Vn.4S, Vm.4S
let vmul4s vd vn vm = 0x4EA09C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// CMEQ Vd.4S, Vn.4S, Vm.4S
let vcmeq4s vd vn vm = 0x6EA08C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// CMGT Vd.4S, Vn.4S, Vm.4S
let vcmgt4s vd vn vm = 0x4EA03400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// SSHR Vd.4S, Vn.4S, #shift (1..32)
let vsshr4s vd vn (shift: int) =
    0x4F000400u ||| (u (64 - shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

/// ZIP1 / ZIP2 (UNPCKL / UNPCKH)
let vzip1_4s vd vn vm = 0x4E803800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vzip2_4s vd vn vm = 0x4E807800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vzip1_2d vd vn vm = 0x4EC03800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vzip2_2d vd vn vm = 0x4EC07800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

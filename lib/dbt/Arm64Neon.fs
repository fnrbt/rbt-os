/// Freestanding pure-F# ARM64 NEON & Q-pair instruction encoders extending `Js.Asm.Arm64Asm`.
/// All encodings verified against clang --target=aarch64-none-elf.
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

/// INS Vd.H[dstIdx], Vn.H[srcIdx]
let insH (vd: int) (dstIdx: int) (vn: int) (srcIdx: int) =
    let imm5 = ((dstIdx &&& 7) <<< 2) ||| 2
    let imm4 = (srcIdx &&& 7) <<< 1
    0x6E000400u ||| (u imm5 <<< 16) ||| (u imm4 <<< 11) ||| (r5 vn <<< 5) ||| r5 vd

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

/// INS Vd.B[idx], Wn
let insBFromGpr (vd: int) (idx: int) (rn: int) =
    let imm5 = ((idx &&& 15) <<< 1) ||| 1
    0x4E001C00u ||| (u imm5 <<< 16) ||| (r5 rn <<< 5) ||| r5 vd

/// INS Vd.H[idx], Wn
let insHFromGpr (vd: int) (idx: int) (rn: int) =
    let imm5 = ((idx &&& 7) <<< 2) ||| 2
    0x4E001C00u ||| (u imm5 <<< 16) ||| (r5 rn <<< 5) ||| r5 vd

/// INS Vd.S[idx], Wn
let insSFromGpr (vd: int) (idx: int) (rn: int) =
    let imm5 = ((idx &&& 3) <<< 3) ||| 4
    0x4E001C00u ||| (u imm5 <<< 16) ||| (r5 rn <<< 5) ||| r5 vd

/// INS Vd.D[idx], Xn
let insDFromGpr (vd: int) (idx: int) (rn: int) =
    let imm5 = ((idx &&& 1) <<< 4) ||| 8
    0x4E001C00u ||| (u imm5 <<< 16) ||| (r5 rn <<< 5) ||| r5 vd

/// UMOV Wd, Vn.B[idx]
let umovB (rd: int) (vn: int) (idx: int) =
    let imm5 = ((idx &&& 15) <<< 1) ||| 1
    0x0E003C00u ||| (u imm5 <<< 16) ||| (r5 vn <<< 5) ||| r5 rd

/// UMOV Wd, Vn.H[idx]
let umovH (rd: int) (vn: int) (idx: int) =
    let imm5 = ((idx &&& 7) <<< 2) ||| 2
    0x0E003C00u ||| (u imm5 <<< 16) ||| (r5 vn <<< 5) ||| r5 rd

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

/// DUP Vd.2D, Vn.D[idx]
let dup2d (vd: int) (vn: int) (idx: int) =
    let imm5 = ((idx &&& 1) <<< 4) ||| 8
    0x4E000400u ||| (u imm5 <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

/// DUP Vd.16B / 8H / 4S / 2D from GPR
let dup16bFromGpr (vd: int) (rn: int) = 0x4E010C00u ||| (r5 rn <<< 5) ||| r5 vd
let dup8hFromGpr (vd: int) (rn: int) = 0x4E020C00u ||| (r5 rn <<< 5) ||| r5 vd
let dup4sFromGpr (vd: int) (rn: int) = 0x4E040C00u ||| (r5 rn <<< 5) ||| r5 vd
let dup2dFromGpr (vd: int) (rn: int) = 0x4E080C00u ||| (r5 rn <<< 5) ||| r5 vd

/// MOVI Vd.2D, #0 (zero full 128-bit vector register)
let moviZeroQ (vd: int) = 0x6F00E400u ||| r5 vd

/// MOVI Vd.16B, #imm8 (8-bit immediate replicated across all 16 bytes)
let movi16b (vd: int) (imm8: int) =
    let abc = (imm8 >>> 5) &&& 7
    let defgh = imm8 &&& 31
    0x4F00E400u ||| (u abc <<< 16) ||| (u defgh <<< 5) ||| r5 vd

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

let vscvtf4s vd vn = 0x4E21D800u ||| (r5 vn <<< 5) ||| r5 vd
let vfcvtzs4s vd vn = 0x4EA1B800u ||| (r5 vn <<< 5) ||| r5 vd
let vfcvtns4s vd vn = 0x4E21A800u ||| (r5 vn <<< 5) ||| r5 vd
let vscvtf2d vd vn = 0x4E61D800u ||| (r5 vn <<< 5) ||| r5 vd
let vfcvtzs2d vd vn = 0x4EE1B800u ||| (r5 vn <<< 5) ||| r5 vd
let vfcvtns2d vd vn = 0x4E61A800u ||| (r5 vn <<< 5) ||| r5 vd
let vfcvtl2d vd vn = 0x0E617800u ||| (r5 vn <<< 5) ||| r5 vd
let vfcvtn2s vd vn = 0x0E616800u ||| (r5 vn <<< 5) ||| r5 vd

// ============================================================================
// Packed Integer / Bitwise / Permute / Pack / Unpack NEON
// ============================================================================

/// BIC Vd.16B, Vn.16B, Vm.16B (Vn & ~Vm)
let vbic16b vd vn vm = 0x4E601C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// MVN/NOT Vd.16B, Vn.16B
let vmvn16b vd vn = 0x6E205800u ||| (r5 vn <<< 5) ||| r5 vd
/// BSL Vd.16B, Vn.16B, Vm.16B ((Vd & Vn) | (~Vd & Vm))
let vbsl16b vd vn vm = 0x6E601C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vadd16b vd vn vm = 0x4E208400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vadd8h vd vn vm = 0x4E608400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsub16b vd vn vm = 0x6E208400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsub8h vd vn vm = 0x6E608400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vuqadd16b vd vn vm = 0x6E200C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vuqadd8h vd vn vm = 0x6E600C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsqadd16b vd vn vm = 0x4E200C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsqadd8h vd vn vm = 0x4E600C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vuqsub16b vd vn vm = 0x6E202C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vuqsub8h vd vn vm = 0x6E602C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsqsub16b vd vn vm = 0x4E202C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsqsub8h vd vn vm = 0x4E602C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vmul8h vd vn vm = 0x4E609C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vmul4s vd vn vm = 0x4EA09C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsmull4s vd vn vm = 0x0E60C000u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsmull2_4s vd vn vm = 0x4E60C000u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vumull4s vd vn vm = 0x2E60C000u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vumull2_4s vd vn vm = 0x6E60C000u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vumull2d vd vn vm = 0x2EA0C000u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vcmeq16b vd vn vm = 0x6E208C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vcmeq8h vd vn vm = 0x6E608C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vcmeq4s vd vn vm = 0x6EA08C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vcmeq2d vd vn vm = 0x6EE08C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vcmeq0_16b vd vn = 0x4E209800u ||| (r5 vn <<< 5) ||| r5 vd

let vcmgt16b vd vn vm = 0x4E203400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vcmgt8h vd vn vm = 0x4E603400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vcmgt4s vd vn vm = 0x4EA03400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vcmgt2d vd vn vm = 0x4EE03400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vumin16b vd vn vm = 0x6E206C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vumax16b vd vn vm = 0x6E206400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsmin16b vd vn vm = 0x4E206C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsmax16b vd vn vm = 0x4E206400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vumin8h vd vn vm = 0x6E606C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vumax8h vd vn vm = 0x6E606400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsmin8h vd vn vm = 0x4E606C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsmax8h vd vn vm = 0x4E606400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vumin4s vd vn vm = 0x6EA06C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vumax4s vd vn vm = 0x6EA06400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsmin4s vd vn vm = 0x4EA06C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsmax4s vd vn vm = 0x4EA06400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vurhadd16b vd vn vm = 0x6E201400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vurhadd8h vd vn vm = 0x6E601400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vuabd16b vd vn vm = 0x6E207400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vuaddlp8h vd vn = 0x6E202800u ||| (r5 vn <<< 5) ||| r5 vd
let vuaddlp4s vd vn = 0x6E602800u ||| (r5 vn <<< 5) ||| r5 vd
let vuaddlp2d vd vn = 0x6EA02800u ||| (r5 vn <<< 5) ||| r5 vd
let vaddp4s vd vn vm = 0x4EA0BC00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vsshr16b vd vn (shift: int) = 0x4F000400u ||| (u (16 - shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsshr8h vd vn (shift: int) = 0x4F000400u ||| (u (32 - shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsshr4s vd vn (shift: int) = 0x4F000400u ||| (u (64 - shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vushl8h vd vn vm = 0x6E604400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsshl8h vd vn vm = 0x4E604400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vushl4s vd vn vm = 0x6EA04400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vsshl4s vd vn vm = 0x4EA04400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vushl2d vd vn vm = 0x6EE04400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vext16b vd vn vm (imm4: int) = 0x6E000000u ||| (r5 vm <<< 16) ||| (u (imm4 &&& 15) <<< 11) ||| (r5 vn <<< 5) ||| r5 vd
let vtbl1_16b vd vn vm = 0x4E000000u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vzip1_16b vd vn vm = 0x4E003800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vzip2_16b vd vn vm = 0x4E007800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vzip1_8h vd vn vm = 0x4E403800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vzip2_8h vd vn vm = 0x4E407800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vzip1_4s vd vn vm = 0x4E803800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vzip2_4s vd vn vm = 0x4E807800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vzip1_2d vd vn vm = 0x4EC03800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vzip2_2d vd vn vm = 0x4EC07800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vuzp1_8h vd vn vm = 0x4E401800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vuzp2_8h vd vn vm = 0x4E405800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vuzp1_4s vd vn vm = 0x4E801800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vuzp2_4s vd vn vm = 0x4E805800u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

let vsqxtn_8b vd vn = 0x0E214800u ||| (r5 vn <<< 5) ||| r5 vd
let vsqxtn2_16b vd vn = 0x4E214800u ||| (r5 vn <<< 5) ||| r5 vd
let vsqxtun_8b vd vn = 0x2E212800u ||| (r5 vn <<< 5) ||| r5 vd
let vsqxtun2_16b vd vn = 0x6E212800u ||| (r5 vn <<< 5) ||| r5 vd
let vsqxtn_4h vd vn = 0x0E614800u ||| (r5 vn <<< 5) ||| r5 vd
let vsqxtn2_8h vd vn = 0x4E614800u ||| (r5 vn <<< 5) ||| r5 vd
let vsqxtun_4h vd vn = 0x2E612800u ||| (r5 vn <<< 5) ||| r5 vd
let vsqxtun2_8h vd vn = 0x6E612800u ||| (r5 vn <<< 5) ||| r5 vd

let vsxtl8h vd vn = 0x0F08A400u ||| (r5 vn <<< 5) ||| r5 vd
let vsxtl2_8h vd vn = 0x4F08A400u ||| (r5 vn <<< 5) ||| r5 vd
let vsxtl4s vd vn = 0x0F10A400u ||| (r5 vn <<< 5) ||| r5 vd
let vsxtl2d vd vn = 0x0F20A400u ||| (r5 vn <<< 5) ||| r5 vd
let vuxtl8h vd vn = 0x2F08A400u ||| (r5 vn <<< 5) ||| r5 vd
let vuxtl2_8h vd vn = 0x6F08A400u ||| (r5 vn <<< 5) ||| r5 vd
let vuxtl4s vd vn = 0x2F10A400u ||| (r5 vn <<< 5) ||| r5 vd
let vuxtl2d vd vn = 0x2F20A400u ||| (r5 vn <<< 5) ||| r5 vd

let vsqrdmulh8h vd vn vm = 0x6E60B400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vaddp8h vd vn vm = 0x4E60BC00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
let vabs16b vd vn = 0x4E20B800u ||| (r5 vn <<< 5) ||| r5 vd
let vabs8h vd vn = 0x4E60B800u ||| (r5 vn <<< 5) ||| r5 vd
let vabs4s vd vn = 0x4EA0B800u ||| (r5 vn <<< 5) ||| r5 vd
let vneg16b vd vn = 0x6E20B800u ||| (r5 vn <<< 5) ||| r5 vd
let vneg8h vd vn = 0x6E60B800u ||| (r5 vn <<< 5) ||| r5 vd
let vneg4s vd vn = 0x6EA0B800u ||| (r5 vn <<< 5) ||| r5 vd
let vcmlt0_16b vd vn = 0x4E20A800u ||| (r5 vn <<< 5) ||| r5 vd
let vcmlt0_8h vd vn = 0x4E60A800u ||| (r5 vn <<< 5) ||| r5 vd
let vcmlt0_4s vd vn = 0x4EA0A800u ||| (r5 vn <<< 5) ||| r5 vd
let vcmeq0_8h vd vn = 0x4E609800u ||| (r5 vn <<< 5) ||| r5 vd
let vcmeq0_4s vd vn = 0x4EA09800u ||| (r5 vn <<< 5) ||| r5 vd

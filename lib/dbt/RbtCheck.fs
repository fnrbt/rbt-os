/// Freestanding `rbtc` verification entry point for `Rbt.X64ToArm64` (Tier-1 + Tier-2 SSA).
/// Proves 100% pure-F# freestanding compilation with `Rbt.Compiler.Core` + `Rbt.Compiler.Asm`
/// and 0 app/libc undefs!
module Rbt.X64ToArm64.RbtCheck

open Rbt.X64ToArm64.X64Decode
open Rbt.X64ToArm64.Translator
open Rbt.X64ToArm64.Tier2Ssa

let main () : int =
    // 2-block x86_64 loop (triggers Cytron SSA phi placement at loop header!):
    //   0: xor eax, eax      (31 C0)
    //   2: jmp +0 -> 4       (EB 00)
    //   4: add rax, rdi      (48 01 F8)
    //   7: dec rsi           (48 FF CE)
    //  10: jne -8 -> 4       (75 F8)
    //  12: ret               (C3)
    let x64Code : byte[] =
        [| 0x31uy; 0xC0uy
           0xEBuy; 0x00uy
           0x48uy; 0x01uy; 0xF8uy
           0x48uy; 0xFFuy; 0xCEuy
           0x75uy; 0xF8uy
           0xC3uy |]
    let ctx = createContext 16384
    emitTrampolines ctx
    let blkOff = translateBasicBlock ctx x64Code 0x10000UL 0x10000UL
    let thunkOff = emitNativeThunk ctx 0x20000UL 0x30000UL ABI_WIN64
    let t2Stats = createStats ()
    let t2Off = compileHotRegion ctx x64Code 0x10000UL 0x10000UL t2Stats
    if blkOff > 0 && thunkOff > blkOff && t2Off > thunkOff
       && t2Stats.RegionsCompiled = 1 && t2Stats.TotalLoopsOptimized = 1 && t2Stats.TotalSsaPhis >= 2 then
        SupportedInstructionCount
    else
        -1

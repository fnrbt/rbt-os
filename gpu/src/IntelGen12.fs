module Gpu.IntelGen12

// SUPERSEDED: the real Gen12 work lives in src/Intel/ (Gpu.Intel) and
// src/IntelBackend.fs. Kept only as the original placeholder.
//
// Intel Gen12 / Xe-LP (Alder Lake-S iGPU) ISA emitter and helpers.
//
// Target rationale: fsc's Linux i915 probe binds 8086:4680 (Alder Lake-S),
// which is Xe-LP, the Gen12 graphics architecture. Matching this means the
// shader bytecode we emit can in principle be submitted through the same
// batch/IB path the fsc driver will eventually drive.
//
// Encoding reference: Intel "Graphics Programmer's Reference Manual" Vol. 7
// (3D-Media-GPGPU) and Mesa's intel/compiler (src/intel/compiler) which is
// the most accessible canonical encoder.

[<Struct>]
type Reg = Reg of int          // GRF number, 0..127 (per-thread)

[<RequireQualifiedAccess>]
type ExecSize =
    | Simd1 | Simd2 | Simd4 | Simd8 | Simd16 | Simd32

[<RequireQualifiedAccess>]
type Opcode =
    | MOV | ADD | MUL | MAD | MAC
    | AND | OR | XOR | SHL | SHR | ASR
    | CMP | SEL
    | IF | ELSE | ENDIF | WHILE | BREAK | CONT
    | SEND | SENDC | SENDS         // shared-function message
    | NOP | WAIT | SYNC

let placeholder () : unit = ()

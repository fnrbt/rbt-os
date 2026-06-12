/// Backend interface and shared types for multiarch support
module Fsc.Asm.BackendInterface

open Fsc.Asm.Encoding

/// Portable condition (shared between StructuredAsm and backends)
type Cond =
    | CZero of Reg
    | CNotZero of Reg
    | CEqual of Reg * Reg
    | CNotEqual of Reg * Reg
    | CLess of Reg * Reg
    | CGreater of Reg * Reg
    | CBelow of Reg * Reg

/// Backend for a specific architecture
/// Only handles control flow encoding - instruction bytes come from caller
type IBackend =
    /// Name of the backend (e.g., "x86-64", "ARM64")
    abstract member Name : string

    /// Encode condition test (TEST or CMP instruction)
    abstract member EncodeCondTest : Cond -> byte[]

    /// Encode conditional jump with rel32 offset
    abstract member EncodeJccRel32 : Cond -> int32 -> byte[]

    /// Encode unconditional jump with rel32 offset
    abstract member EncodeJmpRel32 : int32 -> byte[]

    /// Encode return instruction
    abstract member EncodeRet : unit -> byte[]

    /// Size of Jcc rel32 instruction (for patching)
    abstract member JccRel32Size : int

    /// Size of Jmp rel32 instruction (for patching)
    abstract member JmpRel32Size : int

    /// Encode conditional jump with rel8 offset
    abstract member EncodeJccRel8 : Cond -> int8 -> byte[]

    /// Encode unconditional jump with rel8 offset
    abstract member EncodeJmpRel8 : int8 -> byte[]

    /// Size of Jcc rel8 instruction
    abstract member JccRel8Size : int

    /// Size of Jmp rel8 instruction
    abstract member JmpRel8Size : int

/// X64 backend implementing IBackend
module Fsc.Asm.X64Backend

open Fsc.Asm.Encoding
open Fsc.Asm.BackendInterface

let x64Backend =
    { new IBackend with
        member _.Name = "x86-64"

        member _.EncodeCondTest(cond: Cond) =
            match cond with
            | CZero r | CNotZero r ->
                X64.testRegReg r r
            | CEqual(a, b) | CNotEqual(a, b) | CLess(a, b) | CGreater(a, b) | CBelow(a, b) ->
                X64.cmpRegReg a b

        member _.EncodeJccRel32(cond: Cond) (offset: int32) =
            match cond with
            | CZero _ | CEqual _ ->
                X64.jeRel32 offset
            | CNotZero _ | CNotEqual _ ->
                X64.jneRel32 offset
            | CLess _ ->
                // JL rel32 (0F 8C)
                BinaryWriter.bytes (fun b ->
                    b.WriteByte(0x0Fuy)
                    b.WriteByte(0x8Cuy)
                    b.WriteInt32LE(offset))
            | CGreater _ ->
                // JG rel32 (0F 8F)
                BinaryWriter.bytes (fun b ->
                    b.WriteByte(0x0Fuy)
                    b.WriteByte(0x8Fuy)
                    b.WriteInt32LE(offset))
            | CBelow _ ->
                // JB rel32 (0F 82)
                BinaryWriter.bytes (fun b ->
                    b.WriteByte(0x0Fuy)
                    b.WriteByte(0x82uy)
                    b.WriteInt32LE(offset))

        member _.EncodeJmpRel32(offset: int32) =
            X64.jmpRel32 offset

        member _.EncodeRet() =
            X64.ret()

        member _.JccRel32Size = 6   // 0F 8x + 4 byte offset
        member _.JmpRel32Size = 5   // E9 + 4 byte offset

        member _.EncodeJccRel8(cond: Cond) (offset: int8) =
            let cc =
                match cond with
                | CZero _ | CEqual _ -> 0x74uy       // JE/JZ
                | CNotZero _ | CNotEqual _ -> 0x75uy  // JNE/JNZ
                | CLess _ -> 0x7Cuy                   // JL
                | CGreater _ -> 0x7Fuy                // JG
                | CBelow _ -> 0x72uy                  // JB
            [| cc; byte offset |]

        member _.EncodeJmpRel8(offset: int8) =
            [| 0xEBuy; byte offset |]

        member _.JccRel8Size = 2
        member _.JmpRel8Size = 2
    }

/// Binary writer for constructing machine code
module Fsc.Asm.BinaryWriter

open System

type BinaryBuilder() =
    let buffer = ResizeArray<byte>()

    member _.WriteByte(b: byte) = buffer.Add(b)

    member _.WriteBytes(bytes: byte[]) = buffer.AddRange(bytes)

    member _.WriteUInt16LE(value: uint16) =
        buffer.Add(byte value)
        buffer.Add(byte (value >>> 8))

    member _.WriteUInt32LE(value: uint32) =
        buffer.Add(byte value)
        buffer.Add(byte (value >>> 8))
        buffer.Add(byte (value >>> 16))
        buffer.Add(byte (value >>> 24))

    member _.WriteUInt64LE(value: uint64) =
        buffer.Add(byte value)
        buffer.Add(byte (value >>> 8))
        buffer.Add(byte (value >>> 16))
        buffer.Add(byte (value >>> 24))
        buffer.Add(byte (value >>> 32))
        buffer.Add(byte (value >>> 40))
        buffer.Add(byte (value >>> 48))
        buffer.Add(byte (value >>> 56))

    member _.WriteInt32LE(value: int32) =
        let u = uint32 value
        buffer.Add(byte u)
        buffer.Add(byte (u >>> 8))
        buffer.Add(byte (u >>> 16))
        buffer.Add(byte (u >>> 24))

    member _.Position = buffer.Count

    member _.ToArray() = buffer.ToArray()

/// Helper to build byte arrays inline
let inline bytes (builder: BinaryBuilder -> unit) =
    let b = BinaryBuilder()
    builder b
    b.ToArray()

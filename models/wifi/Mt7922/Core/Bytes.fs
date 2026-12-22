/// Little-endian helpers over byte arrays (no BitConverter endianness surprises).
namespace FakeWifi.Mt7922

open System

module Le =
    let u8 (b: byte[]) (o: int) = uint32 b.[o]
    let u16 (b: byte[]) (o: int) = uint32 b.[o] ||| (uint32 b.[o + 1] <<< 8)
    let u32 (b: byte[]) (o: int) =
        uint32 b.[o] ||| (uint32 b.[o + 1] <<< 8) ||| (uint32 b.[o + 2] <<< 16) ||| (uint32 b.[o + 3] <<< 24)
    let u64 (b: byte[]) (o: int) = uint64 (u32 b o) ||| (uint64 (u32 b (o + 4)) <<< 32)
    let be32 (b: byte[]) (o: int) =
        (uint32 b.[o] <<< 24) ||| (uint32 b.[o + 1] <<< 16) ||| (uint32 b.[o + 2] <<< 8) ||| uint32 b.[o + 3]
    let w8 (b: byte[]) (o: int) (v: uint32) = b.[o] <- byte v
    let w16 (b: byte[]) (o: int) (v: uint32) = b.[o] <- byte v; b.[o + 1] <- byte (v >>> 8)
    let w32 (b: byte[]) (o: int) (v: uint32) =
        b.[o] <- byte v; b.[o + 1] <- byte (v >>> 8); b.[o + 2] <- byte (v >>> 16); b.[o + 3] <- byte (v >>> 24)
    let w64 (b: byte[]) (o: int) (v: uint64) = w32 b o (uint32 v); w32 b (o + 4) (uint32 (v >>> 32))
    let ofLen (buf: byte[]) (len: int) =
        let mutable v = 0UL
        for i in 0 .. (min len 8) - 1 do v <- v ||| (uint64 buf.[i] <<< (8 * i))
        v
    let toLen (buf: byte[]) (len: int) (v: uint64) =
        for i in 0 .. (min len 8) - 1 do buf.[i] <- byte (v >>> (8 * i))
    let hex (v: uint32) = "0x" + v.ToString("x8")
    let hex2 (v: int) = v.ToString("x2")
    let mac (b: byte[]) (o: int) =
        String.Join(":", [| for i in 0 .. 5 -> b.[o + i].ToString("x2") |])
    let sub (b: byte[]) (o: int) (n: int) =
        let r = Array.zeroCreate<byte> (max 0 n)
        if n > 0 then Buffer.BlockCopy(b, o, r, 0, n)
        r
    let bytesHex (b: byte[]) (o: int) (n: int) =
        let sb = Text.StringBuilder()
        for i in 0 .. n - 1 do
            if o + i < b.Length then sb.Append(b.[o + i].ToString("x2")) |> ignore
        sb.ToString()

/// Growable little-endian writer.
type LeWriter() =
    let ms = new IO.MemoryStream()
    member _.U8(v: int) = ms.WriteByte(byte v)
    member _.U16(v: int) = ms.WriteByte(byte v); ms.WriteByte(byte (v >>> 8))
    member _.U32(v: uint32) = for i in 0 .. 3 do ms.WriteByte(byte (v >>> (8 * i)))
    member this.I32(v: int) = this.U32(uint32 v)
    member _.U64(v: uint64) = for i in 0 .. 7 do ms.WriteByte(byte (v >>> (8 * i)))
    member _.Bytes(b: byte[]) = ms.Write(b, 0, b.Length)
    member _.Zero(n: int) = for _ in 1 .. n do ms.WriteByte 0uy
    member _.Len = int ms.Length
    member _.ToArray() = ms.ToArray()

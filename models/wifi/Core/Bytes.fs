/// Little-endian helpers for the firmware host interface structures.
namespace FakeWifi

open System
open System.Collections.Generic

module Le =
    let u8 (b: byte[]) (o: int) = if o < b.Length then int b.[o] else 0
    let u16 (b: byte[]) (o: int) = u8 b o ||| (u8 b (o + 1) <<< 8)
    let u32 (b: byte[]) (o: int) = uint32 (u16 b o) ||| (uint32 (u16 b (o + 2)) <<< 16)
    let i32 (b: byte[]) (o: int) = int (u32 b o)
    let u64 (b: byte[]) (o: int) = uint64 (u32 b o) ||| (uint64 (u32 b (o + 4)) <<< 32)
    let put8 (b: byte[]) (o: int) (v: int) = b.[o] <- byte v
    let put16 (b: byte[]) (o: int) (v: int) = b.[o] <- byte v; b.[o + 1] <- byte (v >>> 8)
    let put32 (b: byte[]) (o: int) (v: uint32) = for i in 0 .. 3 do b.[o + i] <- byte (v >>> (8 * i))
    let put64 (b: byte[]) (o: int) (v: uint64) = for i in 0 .. 7 do b.[o + i] <- byte (v >>> (8 * i))
    let sub (b: byte[]) (o: int) (n: int) =
        let r = Array.zeroCreate<byte> n
        if o < b.Length then Array.blit b o r 0 (min n (b.Length - o))
        r
    let hex (b: byte[]) =
        let sb = Text.StringBuilder()
        for x in b do sb.Append(x.ToString("x2")) |> ignore
        sb.ToString()
    let mac (b: byte[]) (o: int) = String.Join(":", [| for i in 0 .. 5 -> (u8 b (o + i)).ToString("x2") |])

/// Growable little-endian struct writer.
type LeWriter() =
    let buf = List<byte>()
    member _.Length = buf.Count
    member this.U8(v: int) = buf.Add(byte v); this
    member this.U16(v: int) = buf.Add(byte v); buf.Add(byte (v >>> 8)); this
    member this.U32(v: uint32) = (for i in 0 .. 3 do buf.Add(byte (v >>> (8 * i)))); this
    member this.I32(v: int) = this.U32(uint32 v)
    member this.U64(v: uint64) = (for i in 0 .. 7 do buf.Add(byte (v >>> (8 * i)))); this
    member this.Bytes(b: byte[]) = buf.AddRange b; this
    member this.Zero(n: int) = (for _ in 1 .. n do buf.Add 0uy); this
    member this.Align(n: int) = (while buf.Count % n <> 0 do buf.Add 0uy); this
    member _.ToArray() = buf.ToArray()

namespace FakeGpu

open System
open System.Collections.Generic

/// Sparse, zero-initialised byte store used as BAR backing (Python keeps a
/// full bytearray per BAR; BAR2 is 256 MiB under the canonical command).
type SparseMem(size: int64) =
    static let PageShift = 12
    static let PageSize = 1 <<< PageShift
    let pages = Dictionary<int64, byte[]>()

    member _.Length = size

    member _.Clear() = pages.Clear()

    /// Allocated page numbers (ascending).
    member _.PageNumbers = pages.Keys |> Seq.sort |> Seq.toArray

    member _.Read(off: int64, dst: byte[], dstOff: int, len: int) =
        let mutable done' = 0
        while done' < len do
            let a = off + int64 done'
            let page = a >>> PageShift
            let po = int (a &&& int64 (PageSize - 1))
            let n = min (len - done') (PageSize - po)
            match pages.TryGetValue page with
            | true, p -> Buffer.BlockCopy(p, po, dst, dstOff + done', n)
            | _ -> Array.Clear(dst, dstOff + done', n)
            done' <- done' + n

    member _.Write(off: int64, src: ReadOnlySpan<byte>) =
        let len = src.Length
        let mutable done' = 0
        while done' < len do
            let a = off + int64 done'
            let page = a >>> PageShift
            let po = int (a &&& int64 (PageSize - 1))
            let n = min (len - done') (PageSize - po)
            let p =
                match pages.TryGetValue page with
                | true, p -> p
                | _ ->
                    let p = Array.zeroCreate PageSize
                    pages.[page] <- p
                    p
            src.Slice(done', n).CopyTo(p.AsSpan(po, n))
            done' <- done' + n

    member this.Write(off: int64, src: byte[], srcOff: int, len: int) =
        this.Write(off, ReadOnlySpan<byte>(src, srcOff, len))

    member this.ReadBytes(off: int64, len: int) =
        let b = Array.zeroCreate len
        this.Read(off, b, 0, len)
        b

    member this.GetU32(off: int) : uint32 =
        let b = this.ReadBytes(int64 off, 4)
        BitConverter.ToUInt32(b, 0)

    member this.PutU32(off: int, v: uint32) =
        this.Write(int64 off, BitConverter.GetBytes v, 0, 4)

    /// Allocation-free aligned u64 read (0 for an untouched page).
    member _.ReadU64(off: int64) : uint64 =
        match pages.TryGetValue(off >>> PageShift) with
        | true, p -> BitConverter.ToUInt64(p, int (off &&& int64 (PageSize - 1)))
        | _ -> 0UL

    member this.GetU64(off: int) : uint64 =
        let b = this.ReadBytes(int64 off, 8)
        BitConverter.ToUInt64(b, 0)

    member this.PutU64(off: int, v: uint64) =
        this.Write(int64 off, BitConverter.GetBytes v, 0, 8)

    member this.PutU16(off: int, v: uint16) =
        this.Write(int64 off, BitConverter.GetBytes v, 0, 2)

module Bytes =
    let u32 (b: byte[]) (off: int) = BitConverter.ToUInt32(b, off)
    let u32be (b: byte[]) (off: int) =
        (uint32 b.[off] <<< 24) ||| (uint32 b.[off + 1] <<< 16) ||| (uint32 b.[off + 2] <<< 8) ||| uint32 b.[off + 3]

    /// Python sample_checksum(buf, start, length).
    let sampleChecksum (buf: byte[]) (start: int) (length: int) : uint32 * int =
        let endp = min buf.Length (start + length)
        let mutable step = max 4 (length / 4096)
        step <- step - (step % 4)
        if step <= 0 then step <- 4
        let mutable total = 0u
        let mutable nonzero = 0
        let mutable off = start
        while off + 4 <= endp do
            let v = BitConverter.ToUInt32(buf, off)
            total <- total + v
            if v <> 0u then nonzero <- nonzero + 1
            off <- off + step
        total, nonzero

    /// bytes.find(sub, start, end) on an array.
    let find (data: byte[]) (sub: byte[]) (start: int) (endp: int) : int =
        if endp - start < sub.Length then -1
        else
            let r = data.AsSpan(start, endp - start).IndexOf(ReadOnlySpan<byte>(sub))
            if r < 0 then -1 else start + r

    let spanEq (a: byte[]) (aOff: int) (b: byte[]) =
        aOff >= 0 && aOff + b.Length <= a.Length
        && a.AsSpan(aOff, b.Length).SequenceEqual(ReadOnlySpan<byte>(b))

    let hex (v: uint64) = v.ToString("x")

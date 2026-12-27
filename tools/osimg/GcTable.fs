/// Merge per-module RBTGCTB1 stack-map tables (rbt AotObject.serializeGcTable)
/// into one image table, rebasing code offsets to the linked .text.
module OsImg.GcTable

open System
open System.Collections.Generic
open System.IO
open System.Text

type private Parsed =
    { Funcs: int[][]      // codeOff codeSize frameSize spStart spCount nameOff nameLen
      Sps: int[][]        // codeOff frameSize baseOff slotCount flags bmStart bmCount
      Bitmap: uint64[]
      Strings: byte[] }

let private parse textLength (b: byte[]) =
    use br = new BinaryReader(new MemoryStream(b, false))
    let magic = Encoding.ASCII.GetString(br.ReadBytes 8)
    if magic <> "RBTGCTB1" then failwithf "bad GC table magic '%s'" magic
    let ver = br.ReadUInt32()
    if ver <> 1u then failwithf "GC table version %d unsupported" ver
    let nf = int (br.ReadUInt32())
    let ns = int (br.ReadUInt32())
    let nb = int (br.ReadUInt32())
    let sl = int (br.ReadUInt32())
    if nf < 0 || ns < 0 || nb < 0 || sl < 0 ||
       28L + 28L * (int64 nf + int64 ns) + 8L * int64 nb + int64 sl <> int64 b.Length then
        failwith "invalid GC table lengths"
    let row () = Array.init 7 (fun _ -> br.ReadInt32())
    let funcs = Array.init nf (fun _ -> row ())
    let sps = Array.init ns (fun _ -> row ())
    // Validate before rebasing: a bad local PC or slice can look in-bounds
    // after concatenation with a neighbouring module.
    let mutable endCode = 0
    let mutable next = 0
    for f in funcs do
        if f.[0] < endCode || f.[1] <= 0 || f.[0] > textLength - f.[1] || f.[2] < 0 ||
           f.[3] <> next || f.[4] < 0 || next > ns - f.[4] ||
           f.[5] < 0 || f.[6] <= 0 || f.[5] > sl - f.[6] then
            failwithf "invalid GC function at offset %d" f.[0]
        endCode <- f.[0] + f.[1]
        let mutable previous = f.[0] - 1
        next <- next + f.[4]
        for j = f.[3] to next - 1 do
            let s = sps.[j]
            if s.[0] <= previous || s.[0] >= endCode || s.[1] <> f.[2] ||
               s.[3] < 0 || s.[4] < 0 || s.[4] > 1 || s.[5] < 0 || s.[6] < 0 ||
               s.[5] > nb - s.[6] || int64 s.[6] <> (int64 s.[3] + 63L) / 64L then
                failwithf "invalid GC safepoint at PC %d for function [%d,%d)" s.[0] f.[0] endCode
            previous <- s.[0]
    if next <> ns then failwith "unowned GC safepoints"
    let bm = Array.init nb (fun _ -> br.ReadUInt64())
    { Funcs = funcs; Sps = sps; Bitmap = bm; Strings = br.ReadBytes sl }

/// Compare the original slices in-place; input objects may or may not
/// already intern their bitmaps.
type private BitmapComparer() =
    interface IEqualityComparer<ReadOnlyMemory<uint64>> with
        member _.Equals(a, b) = a.Span.SequenceEqual(b.Span)
        member _.GetHashCode(a) =
            let mutable hash = HashCode()
            hash.AddBytes(Runtime.InteropServices.MemoryMarshal.AsBytes(a.Span))
            hash.ToHashCode()

/// Modules in linked .text order: (blob, text offset, text length).
let merge (tables: (byte[] * int * int) list) : byte[] =
    let funcs = ResizeArray<int[]>()
    let sps = ResizeArray<int[]>()
    let bm = ResizeArray<uint64>()
    use strs = new MemoryStream()
    let starts = Dictionary<ReadOnlyMemory<uint64>, int>(BitmapComparer())
    let mutable textEnd = 0
    for blob, delta, length in tables do
        if delta < textEnd || length < 0 || delta > Int32.MaxValue - length then
            failwithf "invalid GC module text range at %d, size %d" delta length
        textEnd <- delta + length
        if blob.Length > 0 then
            let p = parse length blob
            let spBase, strBase = sps.Count, int strs.Length
            for f in p.Funcs do
                f.[0] <- f.[0] + delta
                f.[3] <- f.[3] + spBase
                f.[5] <- f.[5] + strBase
                funcs.Add f
            for s in p.Sps do
                s.[0] <- s.[0] + delta
                let slice = ReadOnlyMemory<uint64>(p.Bitmap, s.[5], s.[6])
                match starts.TryGetValue slice with
                | true, start -> s.[5] <- start
                | _ ->
                    starts.Add(slice, bm.Count)
                    s.[5] <- bm.Count
                    bm.AddRange(slice.Span)
                sps.Add s
            strs.Write(p.Strings, 0, p.Strings.Length)
    use ms = new MemoryStream()
    use bw = new BinaryWriter(ms)
    bw.Write(Encoding.ASCII.GetBytes "RBTGCTB1")
    bw.Write 1u
    bw.Write(uint32 funcs.Count)
    bw.Write(uint32 sps.Count)
    bw.Write(uint32 bm.Count)
    bw.Write(uint32 strs.Length)
    for f in funcs do for x in f do bw.Write x
    for s in sps do for x in s do bw.Write x
    for w in bm do bw.Write w
    strs.WriteTo(ms)
    bw.Flush()
    ms.ToArray()

/// Function names and their [start, end) offsets in a table (for maps/tests).
let functions (blob: byte[]) : (string * int * int) list =
    if blob.Length = 0 then []
    else
        let p = parse Int32.MaxValue blob
        [ for f in p.Funcs -> Encoding.UTF8.GetString(p.Strings, f.[5], f.[6]), f.[0], f.[0] + f.[1] ]

namespace FakeGpu.Tests

open System
open System.Collections.Generic
open FakeGpu

/// In-memory guest RAM: a list of (iova, byte[]) mappings.
type MemDma() =
    let maps = List<uint64 * byte[]>()
    member _.Map(iova: uint64, size: int) =
        let b = Array.zeroCreate size
        maps.Add((iova, b))
        b
    member _.Maps = maps
    interface IDmaMemory with
        member _.Read(iova, buf, off, len) =
            match maps |> Seq.tryFind (fun (a, b) -> iova >= a && iova + uint64 len <= a + uint64 b.Length) with
            | Some(a, b) -> Buffer.BlockCopy(b, int (iova - a), buf, off, len); true
            | None -> false
        member _.Write(iova, buf, off, len) =
            match maps |> Seq.tryFind (fun (a, b) -> iova >= a && iova + uint64 len <= a + uint64 b.Length) with
            | Some(a, b) -> Buffer.BlockCopy(buf, off, b, int (iova - a), len); true
            | None -> false

type RecordingIrq() =
    let mutable count = 0
    member _.Count = count
    interface IIrqSink with
        member _.Raise(vector) = Threading.Interlocked.Increment(&count) |> ignore

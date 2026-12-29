namespace global

// Let the native Gen9 batch writer target simulated guest RAM directly.
[<AutoOpen>]
module DrawMemory =
    [<Measure>] type bytes
    type KPtr = System.ValueTuple<byte[], int>
    type GpuVa = int64
    let kAdd (struct (ram, p): KPtr) (n: int<bytes>) = struct (ram, p + int n)
    let kZero (struct (ram, p): KPtr) (n: int<bytes>) = System.Array.Clear(ram, p, int n)
    let kWr32 (struct (ram, p): KPtr) (n: int<bytes>) (v: int) =
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(System.Span(ram, p + int n, 4), v)
    let kWr64 (struct (ram, p): KPtr) (n: int<bytes>) (v: int64) =
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(System.Span(ram, p + int n, 8), v)
    let PIPE_CONTROL6 = 0x7A000004
    let MI_BB_END = 0x05000000
    let gtMocsWb = 2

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

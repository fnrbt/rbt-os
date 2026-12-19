/// Guest-physical memory as the GPU sees it.  On an APU both "VRAM" (the UMA
/// carve-out) and system memory are guest RAM, reached by bus-master DMA.
namespace FakeAmd

open System
open System.Buffers.Binary

type PhysMem(host: IAmdHost) =
    let scratch = Array.zeroCreate<byte> 8
    member _.Read(addr: uint64, buf: byte[], off: int, len: int) = host.DmaRead(addr, buf, off, len)
    member _.Write(addr: uint64, buf: byte[], off: int, len: int) = host.DmaWrite(addr, buf, off, len)
    member _.Read32(addr: uint64) =
        if host.DmaRead(addr, scratch, 0, 4) then BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan(scratch, 0, 4)) else 0u
    member _.Read64(addr: uint64) =
        if host.DmaRead(addr, scratch, 0, 8) then BinaryPrimitives.ReadUInt64LittleEndian(ReadOnlySpan(scratch, 0, 8)) else 0UL
    member _.Write32(addr: uint64, v: uint32) =
        let b = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteUInt32LittleEndian(Span(b), v)
        host.DmaWrite(addr, b, 0, 4) |> ignore
    member _.Write64(addr: uint64, v: uint64) =
        let b = Array.zeroCreate<byte> 8
        BinaryPrimitives.WriteUInt64LittleEndian(Span(b), v)
        host.DmaWrite(addr, b, 0, 8) |> ignore

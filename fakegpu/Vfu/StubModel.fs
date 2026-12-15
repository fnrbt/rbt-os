/// Trivial IPciDeviceModel for self-testing the frontend.
///   vendor 0x8086 device 0x4680 class 0x030000
///   BAR0 16 MiB MMIO: RAM-backed register file (0x00 = magic 'FSGP').
///     write to 0x100 raises MSI vector 0.
///   BAR2 256 MiB: sparse RAM.
/// After the client connects a background thread reads guest memory via DMA and
/// logs the first bytes; Passed = that DMA read succeeded.
namespace FakeGpu.Vfu

open System
open System.Collections.Generic
open System.Threading
open FakeGpu

type StubModel() =
    let bar0 = Array.zeroCreate<byte> (16 * 1024 * 1024)
    let bar2Pages = Dictionary<uint64, byte[]>()
    let pageSize = 65536UL
    let maps = List<uint64 * uint64>()
    let mapsLock = obj ()
    let mutable dma: IDmaMemory = Unchecked.defaultof<_>
    let mutable irq: IIrqSink = Unchecked.defaultof<_>
    let mutable passed = false
    let mutable firstMapLogged = false
    let mutable stop = false
    let mutable worker: Thread = null
    let mutable dmaResult = "none"
    let mutable failures = 0

    do BitConverter.GetBytes(0x46534750u).CopyTo(bar0, 0)

    let bar2Access (off: uint64) (buf: byte[]) (bufOff: int) (len: int) (isWrite: bool) =
        for i in 0 .. len - 1 do
            let a = off + uint64 i
            let pg = a / pageSize
            let o = int (a % pageSize)
            match bar2Pages.TryGetValue pg with
            | true, p -> if isWrite then p.[o] <- buf.[bufOff + i] else buf.[bufOff + i] <- p.[o]
            | _ ->
                if isWrite then
                    let p = Array.zeroCreate<byte> (int pageSize)
                    bar2Pages.[pg] <- p
                    p.[o] <- buf.[bufOff + i]
                else buf.[bufOff + i] <- 0uy

    let dmaProbe () =
        // Try for a while: read 64 bytes at the start of the first mapping that covers
        // the BIOS area (0xF0000) or else the first mapping.
        let deadline = DateTime.UtcNow.AddSeconds 20.0
        while not stop && not passed && DateTime.UtcNow < deadline do
            let target =
                lock mapsLock (fun () ->
                    maps
                    |> Seq.tryFind (fun (a, s) -> a <= 0xF0000UL && 0xF0000UL + 64UL <= a + s)
                    |> Option.map (fun _ -> 0xF0000UL)
                    |> Option.orElse (maps |> Seq.tryHead |> Option.map fst))
            match target with
            | Some addr ->
                let buf = Array.zeroCreate<byte> 64
                let sw = Diagnostics.Stopwatch.StartNew()
                if dma.Read(addr, buf, 0, buf.Length) then
                    let hex = String.Join(" ", buf |> Array.take 16 |> Array.map (fun b -> b.ToString "x2"))
                    let nz = buf |> Array.exists (fun b -> b <> 0uy)
                    dmaResult <- sprintf "addr=0x%x nonzero=%b" addr nz
                    eprintfn "[vfio-fakegpu] stub dma-read addr=0x%x len=64 ok (%.2fms): %s" addr sw.Elapsed.TotalMilliseconds hex
                    // larger reads to exercise chunking / speed
                    for size in [ 4096; 65536; 1048576 - 64; 1048576; 4 * 1048576 ] do
                        let big = Array.zeroCreate<byte> size
                        let sw2 = Diagnostics.Stopwatch.StartNew()
                        let ok = dma.Read(0x100000UL, big, 0, big.Length)
                        eprintfn "[vfio-fakegpu] stub dma-read addr=0x100000 len=0x%x ok=%b (%.1fms)" size ok sw2.Elapsed.TotalMilliseconds
                    // round-trip a write into guest memory at a scratch spot below 640K
                    // (saved and restored, so the guest never notices)
                    let pat = Text.Encoding.ASCII.GetBytes "FAKEGPU-A-DMA-WRITE"
                    let at = 0x4FF000UL // guest RAM; the ROM at 0xF0000 is mapped read-only
                    let saved = Array.zeroCreate<byte> pat.Length
                    let sok = dma.Read(at, saved, 0, saved.Length)
                    let wok = sok && dma.Write(at, pat, 0, pat.Length)
                    let back = Array.zeroCreate<byte> pat.Length
                    let rok = dma.Read(at, back, 0, back.Length)
                    let restored = sok && dma.Write(at, saved, 0, saved.Length)
                    eprintfn "[vfio-fakegpu] stub dma-write ok=%b readback=%b restored=%b" wok (rok && back = pat) restored
                    passed <- true
                else
                    dmaResult <- sprintf "read 0x%x failed" addr
                    failures <- failures + 1
                    if failures <= 3 then
                        eprintfn "[vfio-fakegpu] stub dma-read addr=0x%x failed (%.1fms)" addr sw.Elapsed.TotalMilliseconds
                    Thread.Sleep 200
            | None -> Thread.Sleep 100

    interface IPciDeviceModel with
        member _.VendorId = 0x8086us
        member _.DeviceId = 0x4680us
        member _.ClassCode = 0x030000u
        member _.Bars =
            [ { Index = 0; Size = 16UL * 1024UL * 1024UL; Is64 = false; Prefetchable = false }
              { Index = 2; Size = 256UL * 1024UL * 1024UL; Is64 = false; Prefetchable = false } ]
        member _.ConfigRead(off, len) =
            // a recognisable vendor-area value to prove delegation works
            if off = 0x50 && len = 4 then Some 0x0000_00C0u else None
        member _.ConfigWrite(off, len, value) = ()
        member _.BarRead(bar, off, buf, bufOff, len) =
            match bar with
            | 0 when off + uint64 len <= uint64 bar0.Length -> Array.blit bar0 (int off) buf bufOff len
            | 2 -> bar2Access off buf bufOff len false
            | _ -> ()
        member _.BarWrite(bar, off, buf, bufOff, len) =
            match bar with
            | 0 when off + uint64 len <= uint64 bar0.Length ->
                Array.blit buf bufOff bar0 (int off) len
                if off = 0x100UL then
                    eprintfn "[vfio-fakegpu] stub doorbell write -> raise MSI 0"
                    irq.Raise 0
                    // and once more from a non-run thread (exercises the queued path)
                    Threading.Tasks.Task.Run(fun () ->
                        Thread.Sleep 50
                        eprintfn "[vfio-fakegpu] stub raise MSI 0 from thread %d" Thread.CurrentThread.ManagedThreadId
                        irq.Raise 0) |> ignore
            | 2 -> bar2Access off buf bufOff len true
            | _ -> ()
        member _.Attach(d, i) =
            dma <- d
            irq <- i
        member _.DmaMapChanged(iova, size, added) =
            lock mapsLock (fun () ->
                if added then maps.Add((iova, size))
                else maps.RemoveAll(fun (a, s) -> a = iova && s = size) |> ignore)
            if added && not firstMapLogged then
                firstMapLogged <- true
                eprintfn "[vfio-fakegpu] stub first dma map iova=0x%x size=0x%x" iova size
        member _.Start() =
            worker <- Thread((fun () -> dmaProbe ()), IsBackground = true, Name = "stub-dma")
            worker.Start()
        member _.Stop() =
            stop <- true
            if not (isNull worker) then worker.Join 1000 |> ignore
            eprintfn "[vfio-fakegpu] %s stub dma=%s" (if passed then "PASS" else "FAIL") dmaResult
        member _.Passed = passed

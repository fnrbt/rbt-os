/// The simulated machine (HostMem, VirtualClock) and the address layer on it (addr.fs).
module MachineTests
open HostLayer
open Check

let private newPage () = kvaOfPaddr (HostMem.allocPhys 4096L * 1L<paddr>)

type private Recorder() =
    let log = ResizeArray<string>()
    member _.Log = log
    interface IIoWindow with
        member _.Read(off, width) = log.Add(sprintf "r%d@%X" width off); 0xAABBCCDDL
        member _.Write(off, width, v) = log.Add(sprintf "w%d@%X=%X" width off v)

let run () =
    group "address spaces: kernel, physical and device addresses differ" (fun () ->
        let p = HostMem.allocPhys 8192L * 1L<paddr>
        let k = kvaOfPaddr p
        kWr32 k 0<bytes> 0x12345678
        eq "kva round trip" p (paddrOfKva k)
        check "kva <> phys <> dma" (int64 k <> int64 p && int64 (dmaOfKva k) <> int64 k && int64 (dmaOfKva k) <> int64 p) ""
        let buf = Array.zeroCreate<byte> 4
        HostMem.dmaRead (int64 (dmaOfKva k)) buf 0 4
        eq "device reads what the CPU wrote, through the bus address" [| 0x78uy; 0x56uy; 0x34uy; 0x12uy |] buf
        faults "CPU load through a bus address faults" (fun () -> kRd32 (int64 (dmaOfKva k) * 1L<kva>) 0<bytes>)
        faults "CPU load through a physical address faults" (fun () -> kRd32 (int64 p * 1L<kva>) 0<bytes>)
        faults "device DMA to a kernel address faults" (fun () -> HostMem.dmaRead (int64 k) buf 0 4)
        faults "running past an allocation hits the guard page" (fun () -> kRd8 k 8192<bytes>)
        faults "null page is unmapped" (fun () -> kRd64 kptrNull 0<bytes>)
        HostMem.freePhys (int64 p) 8192L
        faults "freed memory is unmapped" (fun () -> kRd32 k 0<bytes>))

    group "word widths and sign conventions" (fun () ->
        let k = newPage ()
        kWr32 k 0<bytes> -1
        eq "rd32 of 0xFFFFFFFF is -1 (sx32 form)" -1 (kRd32 k 0<bytes>)
        eq "rd8 is zero-extended" 255 (kRd8 k 0<bytes>)
        eq "rd16 is zero-extended" 0xFFFF (kRd16 k 2<bytes>)
        kWr64 k 8<bytes> 0x0123456789ABCDEFL
        eq "rd64" 0x0123456789ABCDEFL (kRd64 k 8<bytes>)
        eq "little endian" 0xEF (kRd8 k 8<bytes>)
        kWrPtr k 16<bytes> k
        eq "pointer slot" k (kRdPtr k 16<bytes>)
        let d = dmaOfKva k
        kWrDma k 24<bytes> d
        eq "DMA slot" d (kRdDma k 24<bytes>)
        eq "dmaLo32/Hi32" (int64 d) ((int64 (dmaHi32 d) <<< 32) ||| (int64 (dmaLo32 d) &&& 0xFFFFFFFFL)))

    group "atomics and spinlocks" (fun () ->
        let k = newPage ()
        eq "xchg returns old" 0L (kXchg64 k 5L)
        check "cas succeeds on match" (kCas64 k 5L 7L) ""
        check "cas fails on mismatch" (not (kCas64 k 5L 9L)) ""
        eq "cas result" 7L (kRd64 k 0<bytes>)
        let l : SpinLock = kAdd k 64<bytes>
        spinLockK l
        eq "locked word" 1L (kRd64 l 0<bytes>)
        spinUnlockK l
        eq "unlocked word" 0L (kRd64 l 0<bytes>)
        let f = spinLockIrq l
        spinUnlockIrq l f
        eq "lock released" 0L (kRd64 l 0<bytes>))

    group "MMIO windows: mapped through the physical BAR, dispatched to the model" (fun () ->
        let r = Recorder()
        let phys = HostMem.addWindow 0x1000L r
        let va = HostMem.mmioMap (phys + 0x100L) 0x10L
        HostMem.write va 4 0x55L
        let v = HostMem.read (va + 4L) 4
        eq "accesses reach the model at window offsets" [ "w4@100=55"; "r4@104" ] (List.ofSeq r.Log)
        eq "4-byte MMIO reads are sign-extended" (int64 (int32 0xAABBCCDDu)) v
        faults "mmioMap outside every window faults" (fun () -> HostMem.mmioMap 0x1000L 4L))

    group "virtual clock" (fun () ->
        let order = ResizeArray<string>()
        VirtualClock.schedule 300L (fun () -> order.Add "c") |> ignore
        VirtualClock.schedule 100L (fun () -> order.Add "a") |> ignore
        let cancelled = VirtualClock.schedule 150L (fun () -> order.Add "x")
        VirtualClock.schedule 200L (fun () -> order.Add "b"; VirtualClock.schedule 250L (fun () -> order.Add "b2") |> ignore) |> ignore
        cancelled.Dispose()
        eq "next event" (Some 100L) (VirtualClock.nextEvent ())
        VirtualClock.advanceTo 260L
        eq "due events ran in time order, cancelled one did not" [ "a"; "b"; "b2" ] (List.ofSeq order)
        eq "clock" 260L (VirtualClock.nowNs ())
        VirtualClock.advance 100L
        eq "later event" [ "a"; "b"; "b2"; "c" ] (List.ofSeq order))

    group "units.fs" (fun () ->
        eq "sx32" -1 (sx32 0xFFFFFFFFL)
        eq "lsr32" 0x7FFFFFFF (lsr32 -1 1)
        eq "u32ToI64" 0xFFFFFFFFL (u32ToI64 -1)
        check "u32Lt" (u32Lt 1 -1) ""
        check "seqLt across wrap" (seqLt (sx32 0xFFFFFFF0L) 5) ""
        eq "seqDiff" 21 (seqDiff 5 (sx32 0xFFFFFFF0L))
        let ip = ip4Of 192 168 1 20
        eq "ip4Octet" [ 192; 168; 1; 20 ] [ for i in 0 .. 3 -> ip4Octet ip i ]
        eq "bytesToPagesCeil" 2<pages> (bytesToPagesCeil 4097L<bytes>)
        eq "pagesToBytes" 8192L<bytes> (pagesToBytes 2<pages>)
        eq "hzPeriodUs" 10000L<us> (hzPeriodUs 100<hz>)
        eq "gva halves" (0x1_2345_6789L) ((int64 (gvaHi32 (gvaOf 0x1_2345_6789L)) <<< 32) ||| u32ToI64 (gvaLo32 (gvaOf 0x1_2345_6789L))))

let runBoot () =
    group "time read before calibration panics (COM1 text, then halt)" (fun () ->
        HostBoot.resetUncalibrated ()
        faults "nowUs before timeSetTscPerUs halts the machine" (fun () -> nowUs ())
        check "the panic reached COM1" ((HostSerial.output ()).Contains "PANIC [TIME]") (HostSerial.output ())
        HostBoot.boot ()
        eq "after boot, time starts at 0" 0L<us> (nowUs ()))

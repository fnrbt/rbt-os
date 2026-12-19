/// rt.fs on the host: baton procs (deterministic interleaving), per-proc blocks, roots, cleaners, strings,
/// console and IRQ waits.
module RtTests
open HostLayer
open Check

type Owner(n: int) =
    member _.N = n

/// Registers a cleaner on an owner that is unreachable once this returns (not inlined, so nothing keeps it).
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private addDeadOwner (kind: CleanerKind) (token: int64) = cleanerAdd (Owner 1) kind token |> ignore

let run () =
    group "procs: spawn, yield, exit, selfPid (deterministic round-robin)" (fun () ->
        let trace = ResizeArray<string>()
        let worker (tag: string) () =
            for i in 1 .. 3 do
                trace.Add(sprintf "%s%d:%d" tag i (int (selfPid ())))
                yieldProc ()
        let a = spawnProc "a" -1 (heapSize 65536L<bytes>) 16384L<bytes> (worker "a")
        let b = spawnWith "b" -1 (heapSize 65536L<bytes>) 16384L<bytes> "b" (fun tag -> worker tag ())
        let c = spawnProc "c" -1 (heapSize 65536L<bytes>) 16384L<bytes> (fun () -> trace.Add "c-exit"; exitProc (); trace.Add "never")
        eq "pids" [ 1; 2; 3 ] [ int a; int b; int c ]
        check "nothing runs before the scheduler" (trace.Count = 0) ""
        HostBoot.runProcs ()
        eq "interleaving" [ "a1:1"; "b1:2"; "c-exit"; "a2:1"; "b2:2"; "a3:1"; "b3:2" ] (List.ofSeq trace)
        check "procBlocks differ per pid" (procBlockOf a <> procBlockOf b) ""
        eq "the idle side is pid 0" 0<pid> (selfPid ())
        let bad = spawnProc "bad" -1 (heapSize 65536L<bytes>) 16384L<bytes> (fun () -> failwith "boom")
        ignore bad
        faults "a proc exception fails the run" (fun () -> HostBoot.runProcs ())
        let spin = spawnProc "spin" -1 (heapSize 65536L<bytes>) 16384L<bytes> (fun () -> while true do yieldProc ())
        ignore spin
        faults "a proc that never stops yielding is caught" (fun () -> HostBoot.runProcs ()))

    group "roots, cleaners, strings, console" (fun () ->
        let r = rootAlloc<int list> ()
        rootSet r [ 1; 2 ]
        eq "rootGet" [ 1; 2 ] (rootGet r)
        rootFree r
        faults "rootGet after rootFree" (fun () -> rootGet r)
        let released = ResizeArray<int64>()
        let kind = cleanerKind (fun t -> released.Add t)
        addDeadOwner kind 42L
        eq "one live cleaner" 1 (gcCleanersLive ())
        gcCollect ()
        eq "gcCollect ran the fired cookie" [ 42L ] (List.ofSeq released)
        eq "cleaner counts" (0, 1) (gcCleanersLive (), gcCleanersFired ())
        eq "gcCleanersLiveAll (one heap on the host)" (gcCleanersLive ()) (gcCleanersLiveAll ())
        let adoptKind = cleanerKindWithAdopt (fun t -> released.Add t) (fun _ _ -> ())
        addDeadOwner adoptKind 7L
        gcCollect ()
        eq "cleanerKindWithAdopt releases like cleanerKind" [ 42L; 7L ] (List.ofSeq released)
        // gcPressureAdd: off-heap bytes count toward the gcSafePoint threshold
        let c0 = gcCollections ()
        gcPolicy (gcUsedBytes () + (1L <<< 30) * 1L<bytes>)
        gcSafePoint ()
        eq "under the threshold: no collection" c0 (gcCollections ())
        gcPressureAdd ((2L <<< 30) * 1L<bytes>)
        gcSafePoint ()
        eq "pressure over the threshold collects" (c0 + 1) (gcCollections ())
        gcPressureAdd ((-3L <<< 30) * 1L<bytes>)   // clamps at 0
        gcPressureAdd ((1L <<< 29) * 1L<bytes>)
        gcSafePoint ()
        eq "pressure never goes below 0" (c0 + 1) (gcCollections ())
        gcPressureAdd ((-1L <<< 29) * 1L<bytes>); gcPolicy 0L<bytes>
        let k = kStaticBlock "rt.test" 64<bytes>
        eq "strCopyBytes (UTF-8)" 4<bytes> (strCopyBytes "hé!" k 64<bytes>)
        eq "strFromBytes" "hé!" (strFromBytes k 4<bytes>)
        eq "strByteLen" 4<bytes> (strByteLen "hé!")
        eq "bytesCopyOut" [| 104uy; 0xC3uy |] (bytesCopyOut k 2<bytes>)
        putS "hello "; putd 42; nl ()
        check "console on COM1" ((HostSerial.output ()).EndsWith "hello 42\n") (HostSerial.output ())
        eq "boot memory map: one RAM region" (1, 7) (bootMemDescCount (), bootMemDescType 0))

    group "IRQ waits: a device interrupt counts, the INTx mask write runs in the ISR" (fun () ->
        let dev = PciTests.InvertDevice()
        HostPci.attach 0 7 0 1 dev |> ignore
        pciRescan ()
        let b = pciEntBdf (pciFindId 0x1AF4 0x10FF 0)
        let regs = barMap (pciBarOf b 0)
        let w = irqWaitAlloc ()
        irqWaitMask w regs 0x28<regoff> 1
        pciEnable b true false true
        msixOn b |> ignore
        msixSetVector b 0 (irqWaitVector w) 0
        let buf = dmaPages 1<pages>
        regWrDma regs 0<regoff> (dmaBufAt buf 0L<bytes>)
        regWr64 regs 8<regoff> 4L
        regWr64 regs 16<regoff> 1L
        VirtualClock.advance 10_000L
        eq "one interrupt counted" 1 (irqWaitCount w)
        eq "mask register written by the ISR" 1 (regRd32 regs 0x28<regoff>))

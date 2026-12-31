// Virtual process heaps (os/page.fs "Process heap windows", os/rt.fs): the real
// kernel sources over the software MMU in vheap_host.fs, and the real #PF stub
// bytes in a native Linux process (vheap_stub.c).
//   dotnet fsi --define:ADDR64 --define:RBT scripts/test_vheap.fsx
#load "../os/rbt_prelude.fs" "vheap_host.fs"
#load "../os/rc_attrs.fs" "../os/units.fs" "../os/raw.fs" "../os/addr.fs" "../os/arch/x64/hw.fs" "../os/arch/x64/pci.fs" "../os/time.fs" "../os/hw.fs"
#load "../os/mem.fs" "../os/arch/x64/stubs.fs" "../os/rt_str.fs" "../os/base.fs" "../os/arch/x64/cpuinfo.fs" "../os/rt_boot.fs" "../os/arch/x64/boot.fs"
#load "../os/pci.fs" "../os/ioapic.fs" "../os/page_scalar.fs" "../os/page.fs" "../os/arch/x64/mmu.fs" "../os/arch/x64/irq.fs" "../os/dev.fs" "../os/rt.fs" "../os/arch/x64/cpu.fs" "../os/rt_heap.fs"

open System
open System.Diagnostics
open System.IO

let mutable checks = 0
let check name ok =
    checks <- checks + 1
    if not ok then failwithf "FAIL: %s" name
let equal name (expected: 'a) (actual: 'a) =
    checks <- checks + 1
    if expected <> actual then failwithf "FAIL: %s: expected %A, got %A" name expected actual

// ---- the stub's machine code, natively, while the rest runs ----
let stubDir = Directory.CreateTempSubdirectory("vheap").FullName
let start (exe: string) (args: string list) =
    let info = ProcessStartInfo(exe, args, RedirectStandardOutput = true, RedirectStandardError = true)
    let p = Process.Start info
    let text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, text
let native =
    Threading.Tasks.Task.Run(fun () ->
        let bytes = Path.Combine(stubDir, "stub.bin")
        let exe = Path.Combine(stubDir, "stub")
        File.WriteAllBytes(bytes, stubHeapFaultTemplate)
        let code, text = start "gcc" [ "-O1"; "-Wall"; "-Werror"; "-o"; exe; Path.Combine(__SOURCE_DIRECTORY__, "vheap_stub.c") ]
        if code <> 0 then code, text else start exe [ bytes ])

// ---- machine and kernel bring-up ----
boot ()
let pool = pageInit ()
rtMemoryInit pool
let available () = pagePoolFreeCount pool
let state = kptrOf (Raw.rd64 (rtProcAreaGet () + 16L))
let free () = kRd32 state 20<bytes>
let committed w = pageHeapCommitted pool w
let page (w: KPtr) i = int64 w + int64 i * 4096L
let frameOf va = walk va &&& 0x000FFFFFFFFFF000L
let faultsAt va =
    try ptrRead8 va |> ignore; false
    with PageFault a -> a = va

check "no handler installed: a heap access is fatal" (faultsAt pageHeapBase)
let idt = pageAllocK ()
stubsInit idt 8 (mmioOf 0xFEE000B0L) (pageAllocContiguousK 4) 16384<bytes>
excStubsInstall ()
// Follow the installed gate to the stub and its patched table, as the CPU would.
let gate (vector: int) =
    let e = int64 idt + int64 vector * 16L
    int64 (Raw.rd16 e) ||| (int64 (Raw.rd16 (e + 6L)) <<< 16) ||| ((int64 (Raw.rd32 (e + 8L)) &&& 0xFFFFFFFFL) <<< 32)
let stub = gate 14
check "the #PF gate enters the heap stub" (Raw.rd8 (stub + 33L) = 0x0F && Raw.rd8 (stub + 35L) = 0xD7)
check "the stub falls through to the panic gate" (Raw.rd64 (stub + 109L) <> 0L && Raw.rd64 (stub + 109L) <> stub)
faultTable <- Raw.rd64 (stub + 52L)
pageGuardShootdownInit 0xF1<vector>
shootdownCounter <- Raw.rd64 (gate 0xF1 + 27L)
cpu <- 1
pageGuardCpuOnline ()
rtHeapFaultCpu ()
cpu <- 0

// ---- 1. reservation is address space, commit is on demand ----
let start0 = free ()
let budget0 = available ()
let w = pageHeapReserve pool 131072<pages> 64<pages> // 512 MiB, five times all RAM
check "a window larger than RAM can be reserved" (w <> kptrNull && int64 w &&& 0xFFFFFFFFL = 4096L)
equal "reserving takes no frame" start0 (free ())
equal "the guarantee (64 pages, 257 PTs, 1 PD) is withheld" (budget0 - 64 - 257 - 1) (available ())
equal "nothing is mapped" 0L (walk (page w 0))
let before = faults
equal "first touch reads zero" 0L (ptrRead64 (page w 100000))
equal "one fault" (before + 1) faults
// Leaf 100000 is slot page 100001: 7 pages remain in its aligned 8-page cluster.
equal "one cluster and its two tables" (7 + 2) (committed w)
equal "frames come out of the pool" (start0 - 9) (free ())
equal "a guaranteed commit does not change what others may take" (budget0 - 322) (available ())
for i in 1 .. 6 do ptrWrite64 (page w (100000 + i)) (int64 i)
equal "fault-around mapped the cluster" (before + 1) faults
check "the next cluster is not mapped" (walk (page w 100007) = 0L && walk (page w 99999) = 0L)
check "leaves are writable, supervisor, no-execute" (walk (page w 100000) &&& 0x8000000000000007L = 0x8000000000000003L)

// ---- 2. guards ----
let held = committed w
check "guard page below" (faultsAt (int64 w - 1L) && faultsAt (int64 w - 4096L))
check "guard above" (faultsAt (page w 131072) && faultsAt (page w 200000))
check "unreserved slots" (faultsAt (page w 0 + 0x100000000L) && faultsAt (pageHeapBase + 255L * 0x100000000L + 4096L))
check "outside the region" (faultsAt (pageHeapBase - 8L) && faultsAt (pageHeapBase + 0x10000000000L))
equal "guard faults commit nothing" held (committed w)
equal "a protection violation is never a heap fault" 0L (rtHeapFault (page w 0) 3L)
check "identity mappings stay out of the region"
    (pageMapIdentity4kP (paddrOf (page w 0)) = 0 && pageMapIdentityRangeP (paddrOf (pageHeapBase - 4096L)) 8192 = 0)
check "release" (pageHeapRelease pool w)
equal "release returns leaves and tables" start0 (free ())
equal "release returns the guarantee" budget0 (available ())
check "a released window faults" (faultsAt (page w 100000))
check "second release is refused" (not (pageHeapRelease pool w))
check "interior and foreign addresses are refused"
    (not (pageHeapRelease pool (kptrOf (page w 1))) && not (pageHeapRelease pool (kptrOf 0x1000000L)))

// ---- 3. fragmented RAM backs a window ----
let rec drain acc = match pageAllocK () with k when k = kptrNull -> acc | k -> drain (k :: acc)
let all = drain [] |> List.sort
equal "RAM exhausted" 0 (free ())
let odd, even = all |> List.partition (fun k -> (int64 k >>> 12) &&& 1L = 1L)
for k in odd do pageFreeK k
check "no two adjacent frames are free" (free () > 5000 && pageAllocContiguousK 2 = kptrNull)
let scattered = pageHeapReserve pool 4096<pages> 4096<pages>
check "16 MiB reserved from single frames" (scattered <> kptrNull)
for i in 0 .. 4095 do
    ptrWrite64 (page scattered i) (int64 i * 7919L)
    ptrWrite64 (page scattered i + 4088L) (~~~(int64 i))
check "every page keeps its own contents"
    (Seq.forall (fun i -> ptrRead64 (page scattered i) = int64 i * 7919L && ptrRead64 (page scattered i + 4088L) = ~~~(int64 i)) (seq { 0 .. 4095 }))
let frames = [ for i in 0 .. 4095 -> frameOf (page scattered i) ]
equal "every page has its own frame" 4096 (List.distinct frames |> List.length)
check "no two pages are physically adjacent" (List.pairwise frames |> List.forall (fun (a, b) -> abs (a - b) > 4096L))
equal "4096 leaves, 9 PTs, 1 PD" (4096 + 9 + 1) (committed scattered)
check "release scattered" (pageHeapRelease pool scattered)
for k in even do pageFreeK k
equal "no frame lost" start0 (free ())

// ---- 4. decommit: refund, zero refill, remote TLBs ----
let d = pageHeapReserve pool 512<pages> 16<pages>
for i in 0 .. 511 do ptrWrite64 (page d i) (int64 i + 1L)
cpu <- 1
check "the other CPU caches the mappings" (ptrRead64 (page d 300) = 301L && tlb.[1].ContainsKey(page d 300 >>> 12))
cpu <- 0
let full = free ()
let shots = shootdowns
let trim first count slack = pageHeapDecommit pool (kptrOf (page d first)) (count * 1<pages>) (slack * 1<pages>)
equal "within the slack nothing happens" 0 (trim 256 32 32)
interrupts <- false
equal "not with interrupts off (no shootdown possible)" 0 (trim 256 256 32)
interrupts <- true
equal "not past the window" 0 (trim 256 257 0)
equal "no shootdown for a refusal" shots shootdowns
equal "decommit counts" 256 (trim 256 256 32)
equal "one shootdown for the range" (shots + 1) shootdowns
equal "frames refunded" (full + 256) (free ())
cpu <- 1
check "no CPU keeps a stale translation" (tlb |> Array.forall (fun t -> not (t.ContainsKey(page d 300 >>> 12))))
equal "a decommitted page refills with zeros" 0L (ptrRead64 (page d 300))
cpu <- 0
equal "the rest is untouched" 256L (ptrRead64 (page d 255))
let cached = page d 0 >>> 12
let stale (t: System.Collections.Generic.Dictionary<int64, int64>) =
    t.Keys |> Seq.exists (fun p -> p >= cached && p < cached + 512L)
check "both CPUs cache the window before its release" (tlb |> Array.forall stale)
let beforeRelease = shootdowns
check "release after decommit" (pageHeapRelease pool d)
equal "one shootdown for the release" (beforeRelease + 1) shootdowns
check "no CPU keeps a translation of a released window" (not (tlb |> Array.exists stale))
equal "no frame lost by decommit" start0 (free ())

// ---- 5. budget and exhaustion ----
let g = pageHeapReserve pool 1024<pages> 40<pages>
let hog = drain []
equal "others cannot take guaranteed frames" 0 (available ())
check "guaranteed frames are still there" (free () = 40 + 3 + 1)
for i in 0 .. 38 do ptrWrite64 (page g i) 1L
let mutable reached = 39
while (try ptrWrite64 (page g reached) 1L; true with PageFault _ -> false) do reached <- reached + 1
check "every guaranteed page was backed" (reached >= 40)
let full5 = committed g
check "out of memory is a clean refusal" (faultsAt (page g (reached + 64)) && committed g = full5)
equal "all frames in use" 0 (free ())
check "the panic path says why" ((console.ToString()).Contains "[RT] out of memory - heap")
check "no reservation without its guarantee" (pageHeapReserve pool 8<pages> 1<pages> = kptrNull)
check "an unaffordable guarantee changes nothing" (not (pageHeapGuarantee pool g 512<pages>) && available () = 0)
pageFreeK hog.Head
check "a returned frame lets the heap grow" (ptrRead64 (page g reached) = 0L)
check "release under exhaustion" (pageHeapRelease pool g)
for k in hog.Tail do pageFreeK k
equal "no frame lost by exhaustion" start0 (free ())
equal "no guarantee left behind" budget0 (available ())
let slots = [ for _ in 1 .. 256 -> pageHeapReserve pool 1<pages> 0<pages> ]
check "256 distinct windows, then a refusal"
    (List.distinct slots |> List.length = 256 && not (List.contains kptrNull slots) && pageHeapReserve pool 1<pages> 0<pages> = kptrNull)
for s in slots do check "release slot" (pageHeapRelease pool s)
check "invalid sizes" (pageHeapReserve pool 0<pages> 0<pages> = kptrNull && pageHeapReserve pool (maxPages * 1<pages> + 1<pages>) 0<pages> = kptrNull)
equal "slots restored" (start0, budget0) (free (), available ())

// ---- 6. processes ----
let record pid = rtProcRec (int pid)
let windowOf pid = kptrOf (Raw.rd64 (record pid + 56L))
let heapOf pid = committed (windowOf pid)
let verifyLive () =
    for struct (a, n) in liveOf (Raw.ctxBase ()) do
        // Word w was written as first * 31 + w; the first word identifies it.
        let first = ptrRead64 a
        for w in 0L .. 8L .. n - 8L do if ptrRead64 (a + w) <> first + w then failwithf "object damaged at 0x%x" (a + w)
let run (pid: Pid) =
    // To completion on CPU 0, reclaiming like the scheduler does.
    let mutable slices = 0
    while Raw.rd64 (record pid) = rtProcReady do
        if rtDispatch 0 pid 0L then rtFinishExit pid true
        slices <- slices + 1
    slices
// Guard tables stay split for good; warm them, and the thread-side state, first.
let warm = spawnProc "warm" 0 (heapSize 0L<bytes>) 0L<bytes> ignore
check "spawn" (int warm <> 0)
run warm |> ignore
let settled () = free () + pageGuardTablePages, available () + pageGuardTablePages
let base6 = settled ()
let mutable log : (string * int) list = []
let note name = log <- (name, heapOf (selfPid ())) :: log

let big = spawnProc "big" 0 (heapSize 536870912L<bytes>) 65536L<bytes> (fun () ->
    note "start"
    check "faults are handled on the idle context" (faultContext <> Raw.ctxBase () && procOfContext faultContext = 0<pid>)
    for _ in 1 .. 8 do managedAlloc 4096L true |> ignore
    for _ in 1 .. 2000 do managedAlloc 8192L false |> ignore      // 16 MiB of garbage
    note "garbage"
    gcCollect ()                                                   // flip: the full space becomes idle
    note "collected"
    verifyLive ()
    yieldProc ()
    for _ in 1 .. 2000 do managedAlloc 8192L false |> ignore
    rtGcCollect () |> ignore                                       // as an allocation-triggered collection
    note "automatic"
    rtGcSafePoint ()                                               // the safe point notices and trims
    note "safe point"
    verifyLive ())
check "a 512 MiB heap spawns in 80 MiB of RAM" (int big <> 0)
check "a spawn commits little" (heapOf big < 200)
check "the forwarding table was bounded" (heapOf big < 200)
let slices = run big
equal "yielded once" 2 slices
let at name = log |> List.find (fun (n, _) -> n = name) |> snd
printfn "  big heap, committed pages: %s" (log |> List.rev |> List.map (fun (n, c) -> sprintf "%s %d" n c) |> String.concat ", ")
check "garbage was backed" (at "garbage" > 4000)
check "collection refunds the old semispace" (at "collected" < 120)
check "an automatic collection is refunded at the next safe point" (at "automatic" > 4000 && at "safe point" < 120)
equal "exit returns everything" base6 (settled ())
check "the window is gone" (Raw.rd64 (record big + 56L) = 0L)

// Many lives, with real allocation-triggered collections in a small heap.
for round in 1 .. 12 do
    let p = spawnProc "worker" 0 (heapSize 1048576L<bytes>) 65536L<bytes> (fun () ->
        for i in 1 .. 400 do
            managedAlloc 4096L (i % 40 = 0) |> ignore
            if i % 50 = 0 then rtGcSafePoint (); yieldProc ()
        check "small semispaces really collected" (gcCollections () > 2)
        verifyLive ())
    check "worker spawn" (int p <> 0)
    run p |> ignore
equal "twelve lives leak nothing" base6 (settled ())

// A parent with live data: the copy arrives and only its size is committed.
for _ in 1 .. 64 do managedAlloc 4096L true |> ignore
let mutable copied = 0
let child = spawnProc "child" 0 (heapSize 134217728L<bytes>) 65536L<bytes> (fun () ->
    verifyLive ()
    copied <- (liveOf (Raw.ctxBase ())).Count)
check "child spawn" (int child <> 0)
let childPages = heapOf child
run child |> ignore
equal "the child received the graph" 64 copied
check "the copy is not what sizes the child" (childPages < 400)
equal "copy leaks nothing" base6 (settled ())
(liveOf (Raw.ctxBase ())).Clear()

// Fragmented RAM: one hole for the stack, single frames for the heap.
let stackHole = pageAllocContiguousK 17
let every = drain [] |> List.sort
let odds, evens = every |> List.partition (fun k -> (int64 k >>> 12) &&& 1L = 1L)
for k in odds do pageFreeK k
pageFreeContiguousK stackHole 17<pages>
check "no contiguous megabyte" (pageAllocContiguousK 256 = kptrNull)
let frag = spawnProc "frag" 0 (heapSize 16777216L<bytes>) 65536L<bytes> (fun () ->
    for i in 1 .. 1000 do managedAlloc 4096L (i % 100 = 0) |> ignore
    gcCollect ()
    verifyLive ())
check "a 16 MiB heap spawns without a contiguous run" (int frag <> 0)
run frag |> ignore
// Refusals: a stack that has no run, then too few frames for the heap.
let quiet = settled ()
equal "no run for the stack" 0 (int (spawnProc "nostack" 0 (heapSize 0L<bytes>) 1048576L<bytes> ignore))
equal "stack refusal leaks nothing" quiet (settled ())
let hog6 = [ for _ in 1 .. available () - 17 - 100 -> pageAllocK () ]
let starved = settled ()
equal "no guarantee for the heap" 0 (int (spawnProc "noheap" 0 (heapSize 0L<bytes>) 65536L<bytes> ignore))
equal "heap refusal leaks nothing" starved (settled ())
for k in hog6 do pageFreeK k
for k in evens do pageFreeK k
equal "fragmentation leaks nothing" base6 (settled ())

// Wiring that declines, and deferred reaping.
let mutable aborted = 0
equal "declined wiring" 0L (int64 (spawnWithWiring "declined" 0 (heapSize 0L<bytes>) 0L<bytes> (fun _ -> None) (ignore: int -> unit) (fun _ -> aborted <- aborted + 1)))
equal "abort ran" 1 aborted
equal "rollback leaks nothing" base6 (settled ())
let late = spawnProc "late" 0 (heapSize 0L<bytes>) 65536L<bytes> ignore
switchFromIdle 0 late
check "a deferred exit still holds its heap" (Raw.rd64 (record late) = rtProcDead && heapOf late > 0)
check "a dead heap is not reported" (not (rtHeapReport (int late)))
rtReapDead ()
equal "the reaper returns it" base6 (settled ())

// Kernel-side heap: physical, so trimming it must do nothing.
let kernel = free ()
gcCollect ()
equal "the kernel heap is never decommitted" kernel (free ())

// A linked image's window. No initializer runs, so no code is called.
match rtManagedOpenSized 8388608 0x4000L 0 5000 [||] with
| None -> failwith "FAIL: managed window"
| Some heap ->
    let used = fst base6 - fst (settled ())
    check "a 16 MiB image heap commits its ends" (used > 0 && used < 40)
    equal "the image's root table is readable" 0L (rtManagedRoot heap 0)
    rtManagedClose heap
equal "closing it returns everything" base6 (settled ())
check "no lock left held" (Seq.forall (fun a -> kRd64 a 0<bytes> = 0L) [ state; kptrOf (rtProcAreaGet ()); rtAreaGet () ])

let code, text = native.Result
Directory.Delete(stubDir, true)
if code <> 0 then failwithf "FAIL: native stub: %s" text
printf "%s" text
printfn "PASS: test_vheap (%d checks, %d page faults, %d shootdowns)" checks faults shootdowns

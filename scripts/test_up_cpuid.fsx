// Native uniprocessor CPU identity (os/addr.fs, os/rt.fs) over the software MMU
// in vheap_host.fs: when the LAPIC id may be cached, and when it must stay live.
//   dotnet fsi --define:ADDR64 --define:RBT scripts/test_up_cpuid.fsx
#load "../os/rbt_prelude.fs" "vheap_host.fs"
#load "../os/rc_attrs.fs" "../os/units.fs" "../os/raw.fs" "../os/addr.fs" "../os/arch/x64/hw.fs" "../os/arch/x64/pci.fs" "../os/time.fs" "../os/hw.fs"
#load "../os/mem.fs" "../os/arch/x64/stubs.fs" "../os/rt_str.fs" "../os/base.fs" "../os/arch/x64/cpuinfo.fs" "../os/rt_boot.fs" "../os/arch/x64/boot.fs"
#load "../os/pci.fs" "../os/ioapic.fs" "../os/page_scalar.fs" "../os/page.fs" "../os/arch/x64/mmu.fs" "../os/arch/x64/irq.fs" "../os/dev.fs" "../os/rt.fs" "../os/arch/x64/cpu.fs"

let mutable checks = 0
let equal name (expected: 'a) (actual: 'a) =
    checks <- checks + 1
    if expected <> actual then failwithf "FAIL: %s: expected %A, got %A" name expected actual

let cycles = 1000
let bsp, ap = 1, 0                        // LAPIC ids: the BSP's is not its index
let bspPid, apPid = 7<pid>, 9<pid>

let reads work =
    let before = lapicIdReads
    work ()
    lapicIdReads - before
let depth index = kRd64 (perCpuBlock index) rtPreemptSpinDepthOff
/// Lock, nested lock, selfPid and both unlocks must each have read the LAPIC id.
let live name count =
    checks <- checks + 1
    if count < 5 * cycles then failwithf "FAIL: %s: only %d LAPIC reads" name count
let setBoot marker count =
    ptrWrite64 (rtBootPage () + 0xE0L) marker
    ptrWrite64 (rtBootPage () + 0xB8L) count

/// Balanced nested locking on the current CPU, which has this index and pid.
let steady index pid (outer: KPtr) (inner: KPtr) () =
    for _ in 1 .. cycles do
        rtLock outer
        spinLockK inner
        equal "nested depth" 2L (depth index)
        equal "selfPid under locks" pid (selfPid ())
        spinUnlockK inner
        equal "outer depth" 1L (depth index)
        rtUnlock outer
        equal "balanced depth" 0L (depth index)

/// Fresh runtime memory, brought up in kernel.fs order. Returns two locks and
/// the LAPIC reads of the steady cycles after rtConsoleInit.
let bringUp pool name marker count apFirst =
    cpu <- bsp
    setBoot marker count
    rtMemoryInit pool
    equal (name + ": BSP index") 0 (cpuIndex ())
    if apFirst then equal (name + ": AP index") 1 (cpuIndexFor ap)
    ptrWrite64 (rtCurPidAddr 0) (int64 bspPid)
    ptrWrite64 (rtCurPidAddr 1) (int64 apPid)
    let page = pageAllocK ()
    kZero page 4096<bytes>
    let outer, inner = page, kAdd page 64<bytes>
    live (name + ", before rtConsoleInit") (reads (steady 0 bspPid outer inner))
    rtConsoleInit ()
    let steadyReads = reads (steady 0 bspPid outer inner)
    printfn "  %-28s %5d LAPIC reads in %d cycles" name steadyReads cycles
    outer, inner, steadyReads

let nativeMarker = 0x31544252L            // "RBT1"

boot ()
setBoot nativeMarker 1L
for id in [ bsp; ap ] do
    cpu <- id
    equal "early id reads the LAPIC once" 1 (reads (fun () -> equal "early id" id (rtLapicId ())))

// One page pool; each case takes its own runtime areas from it.
cpu <- bsp
let pool = pageInit ()

// Must stay live. These run first, so no earlier case can have enabled the cache.
for name, marker, count, apFirst in
    [ "firmware, one CPU", 0L, 1L, false
      "native, count 2", nativeMarker, 2L, false
      "native, count 2^32 + 1", nativeMarker, 0x100000001L, false
      "native, two registered", nativeMarker, 1L, true ] do
    let _, _, steadyReads = bringUp pool name marker count apFirst
    live name steadyReads
    cpu <- ap
    equal (name + ": id follows the CPU") ap (rtLapicId ())

let outer, inner, nativeReads = bringUp pool "native, one CPU" nativeMarker 1L false
equal "native steady state reads no LAPIC id" 0 nativeReads
equal "native id" bsp (rtLapicId ())
equal "native index" 0 (cpuIndex ())

// The BSP reserves the AP's index, holding a lock, before the AP executes.
rtLock outer
equal "AP index" 1 (cpuIndexFor ap)
equal "registration keeps the held depth" 1L (depth 0)
rtUnlock outer
equal "depth after registration" 0L (depth 0)
live "BSP after AP registration" (reads (steady 0 bspPid outer inner))

// Both CPUs hold locks at once: the AP two, the BSP one.
let apOuter, apInner = kAdd outer 128<bytes>, kAdd outer 192<bytes>
rtLock outer
cpu <- ap
equal "AP id" ap (rtLapicId ())
equal "AP cpuIndex" 1 (cpuIndex ())
equal "AP pid" apPid (selfPid ())
rtLock apOuter
spinLockK apInner
equal "distinct depths" (1L, 2L) (depth 0, depth 1)
cpu <- bsp
equal "BSP pid" bspPid (selfPid ())
rtUnlock outer
equal "the BSP's unlock is its own" (0L, 2L) (depth 0, depth 1)
cpu <- ap
spinUnlockK apInner
rtUnlock apOuter
equal "all released" (0L, 0L) (depth 0, depth 1)
live "AP" (reads (steady 1 apPid apOuter apInner))

printfn "PASS: test_up_cpuid (%d checks)" checks

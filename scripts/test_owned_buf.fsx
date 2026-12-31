// dotnet fsi scripts/test_owned_buf.fsx
// Comprehensive verification of Commit 1:
//   - Real os/owned_buf.fs loaded directly against a faithful host runtime/IPC
//     buffer + per-process Cheney cleaner & DMA pin model (backed by real unmanaged RAM)
//   - Automatic cleaner release on GC and on process exit (rtExitCleaners)
//   - Zero-copy OwnedBuf.slice keeping parent BufH alive until last slice dies
//   - OwnedBuf.share & OwnedBuf.transfer across SPSC channels with zero double-release
//   - Idiomatic F# bail-out error paths leaking 0 buffers with 0 manual bufRelease calls
//   - DMA pin/unpin survival across driver process death (rtExitCleaners + bufCapSweep)
//   - Post-drop rtGcSafePoint responsiveness without spin-collecting
//   - Live check_architecture.py --enforce-memory-model verification on synthetic violations

#load "../os/units.fs"

#nowarn "9"

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop

// ---- Minimal Host Kernel/IPC/Cleaner Layer matching os/ipc.fs + os/rt.fs ---
[<AutoOpen>]
module HostOwnedBufRuntime =
    [<Measure>] type kptr
    [<Measure>] type paddr
    [<Measure>] type dmaaddr
    [<Measure>] type bufh

    type KPtr = int64<kptr>
    type PAddr = int64<paddr>
    type DmaAddr = int64<dmaaddr>
    type BufH = int<bufh>

    let kptrNull : KPtr = 0L<kptr>
    let kIsNull (p: KPtr) = int64 p = 0L
    let kptrOf (a: int64) : KPtr = a * 1L<kptr>
    let kAdd (p: KPtr) (off: int<bytes>) : KPtr = (int64 p + int64 (int off)) * 1L<kptr>
    let dmaOfDevice (a: int64) : DmaAddr = a * 1L<dmaaddr>
    let dmaOfKva (p: KPtr) : DmaAddr = dmaOfDevice (int64 p)
    let bufH (h: int) : BufH = h * 1<bufh>
    let bufRaw (h: BufH) : int = int h

    let kRd8 (p: KPtr) (off: int<bytes>) : int =
        int (Marshal.ReadByte(nativeint (int64 p + int64 (int off))))
    let kRd16 (p: KPtr) (off: int<bytes>) : int =
        int (uint16 (Marshal.ReadInt16(nativeint (int64 p + int64 (int off)))))
    let kRd32 (p: KPtr) (off: int<bytes>) : int =
        Marshal.ReadInt32(nativeint (int64 p + int64 (int off)))
    let kRd64 (p: KPtr) (off: int<bytes>) : int64 =
        Marshal.ReadInt64(nativeint (int64 p + int64 (int off)))
    let kWr8 (p: KPtr) (off: int<bytes>) (v: int) =
        Marshal.WriteByte(nativeint (int64 p + int64 (int off)), byte v)
    let kWr16 (p: KPtr) (off: int<bytes>) (v: int) =
        Marshal.WriteInt16(nativeint (int64 p + int64 (int off)), int16 v)
    let kWr32 (p: KPtr) (off: int<bytes>) (v: int) =
        Marshal.WriteInt32(nativeint (int64 p + int64 (int off)), v)
    let kWr64 (p: KPtr) (off: int<bytes>) (v: int64) =
        Marshal.WriteInt64(nativeint (int64 p + int64 (int off)), v)
    let kZero (p: KPtr) (n: int<bytes>) =
        if int n > 0 then
            NativeMemory.Clear(NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> (nativeint (int64 p))), unativeint (int n))
    let kCopy (dst: KPtr) (src: KPtr) (n: int<bytes>) =
        if int n > 0 then
            Buffer.MemoryCopy(
                NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> (nativeint (int64 src))),
                NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> (nativeint (int64 dst))),
                int64 (int n),
                int64 (int n))

    // Simulated off-heap BufH table with per-process held/pending grants + DMA pins
    type SimBuf = {
        Handle: int
        Ptr: nativeint
        Len: int
        Cap: int
        mutable Refs: int
        mutable Freed: bool
        Held: Dictionary<int, int>
        Pending: Dictionary<int * int, int> // (destSerial, grantorSerial) -> count
        mutable DmaPins: int
    }

    [<NoEquality; NoComparison>]
    type BufRef = { BufH: int }

    // Per-process simulated heap + cleaner table + pressure state
    type SimProc = {
        Serial: int
        SemispaceBytes: int64
        Cleaners: ResizeArray<WeakReference<BufRef> * int>
        mutable PressureBytes: int64
        mutable PressureBase: int64
        mutable DropHint: bool
        mutable GcCount: int
        mutable IdleGcCount: int
        mutable CleanersFired: int
        mutable UsedBytes: int64
        mutable LiveBytes: int64
    }

    let private bufs = Dictionary<int, SimBuf>()
    let private procs = Dictionary<int, SimProc>()
    let mutable private nextHandle = 1
    let mutable curSerial = 10
    let mutable totalAllocs = 0
    let mutable totalFrees = 0
    let mutable doubleFreeErrors = 0
    let mutable badHandleErrors = 0

    let makeProc serial semispace =
        let p = {
            Serial = serial
            SemispaceBytes = semispace
            Cleaners = ResizeArray()
            PressureBytes = 0L
            PressureBase = 0L
            DropHint = false
            GcCount = 0
            IdleGcCount = 0
            CleanersFired = 0
            UsedBytes = 0L
            LiveBytes = 0L
        }
        procs.[serial] <- p
        p

    let curProc () = procs.[curSerial]

    let switchProc serial = curSerial <- serial

    let liveBufCount () =
        let mutable n = 0
        for kv in bufs do
            if not kv.Value.Freed then n <- n + 1
        n

    let private freeBuf (b: SimBuf) =
        if b.Freed then
            doubleFreeErrors <- doubleFreeErrors + 1
        else
            b.Freed <- true
            b.Refs <- 0
            NativeMemory.AlignedFree(NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> b.Ptr))
            totalFrees <- totalFrees + 1

    let bufAlloc (bytes: int) : int =
        if bytes <= 0 then 0
        else
            let cap = ((bytes + 4095) / 4096) * 4096
            let mem = NativeMemory.AlignedAlloc(unativeint cap, 4096un)
            NativeMemory.Clear(mem, unativeint cap)
            let h = nextHandle
            nextHandle <- nextHandle + 1
            let held = Dictionary<int, int>()
            held.[curSerial] <- 1
            bufs.[h] <- {
                Handle = h
                Ptr = NativePtr.toNativeInt (NativePtr.ofVoidPtr<byte> mem)
                Len = bytes
                Cap = cap
                Refs = 1
                Freed = false
                Held = held
                Pending = Dictionary()
                DmaPins = 0
            }
            totalAllocs <- totalAllocs + 1
            h

    let bufAllocTry (bytes: int) : int = bufAlloc bytes

    let bufLen (h: int) : int =
        match bufs.TryGetValue h with
        | true, b when not b.Freed -> b.Len
        | _ -> 0

    let bufCap (h: int) : int =
        match bufs.TryGetValue h with
        | true, b when not b.Freed -> b.Cap
        | _ -> 0

    let bufRefCount (h: int) : int =
        match bufs.TryGetValue h with
        | true, b when not b.Freed -> b.Refs
        | _ -> 0

    let bufDmaPinCount (h: int) : int =
        match bufs.TryGetValue h with
        | true, b when not b.Freed -> b.DmaPins
        | _ -> 0

    let private heldBy (b: SimBuf) ser =
        match b.Held.TryGetValue ser with
        | true, n -> n
        | _ -> 0

    let bufAtK (h: BufH) (off: int) (n: int) : KPtr =
        match bufs.TryGetValue (bufRaw h) with
        | true, b when not b.Freed && heldBy b curSerial > 0 && off >= 0 && n > 0 && off + n <= b.Len ->
            kptrOf (int64 b.Ptr + int64 off)
        | _ -> kptrNull

    let bufRelease (h: int) : unit =
        match bufs.TryGetValue h with
        | true, b when not b.Freed ->
            let cur = heldBy b curSerial
            if cur <= 0 then
                doubleFreeErrors <- doubleFreeErrors + 1
            else
                if cur = 1 then b.Held.Remove curSerial |> ignore
                else b.Held.[curSerial] <- cur - 1
                b.Refs <- b.Refs - 1
                if b.Refs <= 0 then freeBuf b
        | _ ->
            badHandleErrors <- badHandleErrors + 1

    let bufShareTo (h: int) (destSerial: int) : int =
        match bufs.TryGetValue h with
        | true, b when not b.Freed && heldBy b curSerial > 0 && destSerial > 0 ->
            let key = (destSerial, curSerial)
            let prev = match b.Pending.TryGetValue key with | true, n -> n | _ -> 0
            b.Pending.[key] <- prev + 1
            b.Refs <- b.Refs + 1
            1
        | _ -> 0

    let bufTakeFrom (h: int) (senderSerial: int) : int =
        match bufs.TryGetValue h with
        | true, b when not b.Freed ->
            let key = (curSerial, senderSerial)
            match b.Pending.TryGetValue key with
            | true, n when n > 0 ->
                if n = 1 then b.Pending.Remove key |> ignore else b.Pending.[key] <- n - 1
                b.Held.[curSerial] <- heldBy b curSerial + 1
                1
            | _ -> 0
        | _ -> 0

    let bufTakeGrant (h: int) : int =
        match bufs.TryGetValue h with
        | true, b when not b.Freed ->
            let mutable found : (int * int) option = None
            for kv in b.Pending do
                if fst kv.Key = curSerial && kv.Value > 0 && found.IsNone then
                    found <- Some kv.Key
            match found with
            | Some key ->
                let n = b.Pending.[key]
                if n = 1 then b.Pending.Remove key |> ignore else b.Pending.[key] <- n - 1
                b.Held.[curSerial] <- heldBy b curSerial + 1
                1
            | None -> 0
        | _ -> 0

    let bufDmaPin (h: int) : bool =
        match bufs.TryGetValue h with
        | true, b when not b.Freed && heldBy b curSerial > 0 ->
            b.DmaPins <- b.DmaPins + 1
            b.Refs <- b.Refs + 1
            true
        | _ -> false

    let bufDmaUnpin (h: int) : unit =
        match bufs.TryGetValue h with
        | true, b when not b.Freed && b.DmaPins > 0 ->
            b.DmaPins <- b.DmaPins - 1
            b.Refs <- b.Refs - 1
            if b.Refs <= 0 then freeBuf b
        | _ -> ()

    let gcPressureAdd (delta: int64<bytes>) =
        let p = curProc ()
        let old = p.PressureBytes
        let next = max 0L (old + int64 delta)
        p.PressureBytes <- next
        if next < old then
            p.PressureBase <- max 0L (p.PressureBase - (old - next))

    let rtGcMarkDrop () =
        (curProc ()).DropHint <- true

    let bufHold (h: int) : BufRef =
        let r = { BufH = h }
        let p = curProc ()
        p.Cleaners.Add(WeakReference<BufRef>(r), h)
        gcPressureAdd (int64 (bufCap h) * 1L<bytes>)
        r

    // Mirrors os/rt.fs rtGcCollectMeasured + cleanersDrain
    let simGcCollect (idle: bool) =
        GC.Collect(2, GCCollectionMode.Forced, true, true)
        GC.WaitForPendingFinalizers()
        GC.Collect(2, GCCollectionMode.Forced, true, true)
        let p = curProc ()
        p.GcCount <- p.GcCount + 1
        if idle then p.IdleGcCount <- p.IdleGcCount + 1
        p.PressureBase <- p.PressureBytes
        p.DropHint <- false
        let survivors = ResizeArray<WeakReference<BufRef> * int>()
        let fired = ResizeArray<int>()
        for (wr, h) in p.Cleaners do
            let mutable target = Unchecked.defaultof<BufRef>
            if wr.TryGetTarget(&target) then survivors.Add(wr, h)
            else fired.Add(h)
        p.Cleaners.Clear()
        p.Cleaners.AddRange(survivors)
        for h in fired do
            p.CleanersFired <- p.CleanersFired + 1
            gcPressureAdd (-(int64 (bufCap h)) * 1L<bytes>)
            bufRelease h

    // Mirrors os/rt.fs rtGcSafePoint exact formula
    let simGcSafePoint () =
        let p = curProc ()
        let capacity = p.SemispaceBytes
        let budget = min 65536L capacity
        let threshold = max 1L ((budget - p.LiveBytes) / 2L)
        let pressureLimit = min 1048576L (max 32768L (capacity * 2L))
        let pressure = max 0L (p.PressureBytes - p.PressureBase)
        let dropHint = p.DropHint && (p.PressureBytes > 0L || p.Cleaners.Count > 0)
        let heapWants = p.UsedBytes - p.LiveBytes >= threshold
        let pressureWants = pressure >= pressureLimit || dropHint
        if heapWants || pressureWants then
            p.DropHint <- false
            simGcCollect true

    // Mirrors os/rt.fs rtExitCleaners + os/ipc.fs bufCapSweep on process death
    let simExitProcess (serial: int) =
        let prev = curSerial
        curSerial <- serial
        let p = curProc ()
        // 1. rtExitCleaners: drain ALL registered cleaners regardless of reachability
        let all = p.Cleaners |> Seq.map snd |> Seq.toArray
        p.Cleaners.Clear()
        for h in all do
            p.CleanersFired <- p.CleanersFired + 1
            gcPressureAdd (-(int64 (bufCap h)) * 1L<bytes>)
            bufRelease h
        // 2. bufCapSweep: sweep any remaining held/pending grants for `serial`
        //    (NEVER sweeps DmaPins!)
        for kv in bufs do
            let b = kv.Value
            if not b.Freed then
                let mutable drop = 0
                match b.Held.TryGetValue serial with
                | true, n ->
                    drop <- drop + n
                    b.Held.Remove serial |> ignore
                | _ -> ()
                let pendKeys =
                    b.Pending
                    |> Seq.filter (fun pkv -> fst pkv.Key = serial)
                    |> Seq.map (fun pkv -> pkv.Key, pkv.Value)
                    |> Seq.toArray
                for (k, n) in pendKeys do
                    drop <- drop + n
                    b.Pending.Remove k |> ignore
                if drop > 0 then
                    b.Refs <- b.Refs - drop
                    if b.Refs <= 0 then freeBuf b
        curSerial <- prev

#load "../os/owned_buf.fs"

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let procA = makeProc 10 32768L // tiny 64 KiB heap -> 32 KiB semispace
let procB = makeProc 20 32768L
switchProc 10

// ============================================================================
// Test 1: Automatic cleaner release on GC (zero manual bufRelease calls!)
// ============================================================================
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let allocAndDrop () =
    match OwnedBuf.allocZeroed 4096<bytes> with
    | Ok b ->
        OwnedBuf.wr32 b 0<bytes> 0x12345678
        OwnedBuf.wr32 b 4092<bytes> 0xCAFEBABE
        let ok = OwnedBuf.rd32 b 0<bytes> = 0x12345678 && OwnedBuf.rd32 b 4092<bytes> = 0xCAFEBABE
        struct (ok, OwnedBuf.handle b)
    | Error _ -> struct (false, 0)

let struct (rwOk, droppedHandle) = allocAndDrop ()
check "OwnedBuf allocZeroed + bounded rd32/wr32 works" rwOk
check "Dropped OwnedBuf still live until GC runs" (bufRefCount droppedHandle = 1)
simGcCollect false
check "GC cleaner automatically released dropped OwnedBuf (refCount = 0)" (bufRefCount droppedHandle = 0)
check "Off-heap live buffer count returned to 0" (liveBufCount () = 0)
check "Zero double-free or bad-handle errors" (doubleFreeErrors = 0 && badHandleErrors = 0)

// ============================================================================
// Test 2: Zero-copy OwnedBuf.slice keeps parent BufH alive until last slice dies
// ============================================================================
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let makeSliceOnly () =
    match OwnedBuf.allocZeroed 8192<bytes> with
    | Error _ -> None
    | Ok parent ->
        OwnedBuf.wr32 parent 1024<bytes> 0x0BADF00D
        match OwnedBuf.slice 1024<bytes> 512<bytes> parent with
        | Ok sub -> Some (sub, OwnedBuf.handle parent)
        | Error _ -> None

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let testSliceLifetime () =
    match makeSliceOnly () with
    | None -> false
    | Some (sub, parentH) ->
        // Parent reference went out of scope, only `sub` is alive!
        simGcCollect false
        let aliveWhileSliced = bufRefCount parentH = 1 && OwnedBuf.rd32 sub 0<bytes> = 0x0BADF00D
        let badSlice =
            match OwnedBuf.slice 500<bytes> 64<bytes> sub with
            | Error (OwnedBuf.InvalidRange _) -> true
            | _ -> false
        aliveWhileSliced && badSlice

check "Slice keeps parent BufH alive across GC + rejects OOB slice" (testSliceLifetime ())
simGcCollect false
check "Parent BufH automatically freed once last slice dies" (liveBufCount () = 0)

// ============================================================================
// Test 3: OwnedBuf.share & OwnedBuf.transfer across SPSC channels (0 double-release)
// ============================================================================
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let testShareAndTransfer () =
    switchProc 10
    let ok1 =
        match OwnedBuf.allocZeroed 4096<bytes> with
        | Error _ -> false
        | Ok b ->
            OwnedBuf.wr64 b 16<bytes> 0x55AA_1122_3344_7788L
            let h = OwnedBuf.handle b
            match OwnedBuf.share 20 b with
            | Error _ -> false
            | Ok sharedH ->
                let refsAfterShare = bufRefCount sharedH = 2
                // Receiver B takes the shared grant
                switchProc 20
                let takenOk =
                    match OwnedBuf.takeFrom sharedH 10 4096<bytes> with
                    | Ok rxBuf -> OwnedBuf.rd64 rxBuf 16<bytes> = 0x55AA_1122_3344_7788L
                    | Error _ -> false
                // Sender A can still read its own handle because it used `share`
                switchProc 10
                let senderStillAlive = OwnedBuf.isAlive b && OwnedBuf.rd64 b 16<bytes> = 0x55AA_1122_3344_7788L
                refsAfterShare && takenOk && senderStillAlive && h = sharedH

    // Now test `transfer`: invalidates sender handle, rejects double-transfer, triggers dropHint!
    switchProc 10
    let struct (ok2, txH) =
        match OwnedBuf.allocZeroed 4096<bytes> with
        | Error _ -> struct (false, 0)
        | Ok b ->
            OwnedBuf.wr32 b 0<bytes> 0xDEADBEEF
            match OwnedBuf.transfer 20 b with
            | Error _ -> struct (false, 0)
            | Ok h ->
                let deadInSender = not (OwnedBuf.isAlive b) && kIsNull (OwnedBuf.ptr b)
                let doubleReject =
                    match OwnedBuf.transfer 20 b with
                    | Error OwnedBuf.AlreadyTransferred -> true
                    | _ -> false
                let dropHintSet = procA.DropHint
                struct (deadInSender && doubleReject && dropHintSet, h)

    // SafePoint on procA reclaims sender's transferred BufRef promptly without spin-collecting!
    let idleBefore = procA.IdleGcCount
    simGcSafePoint ()
    let idleAfter1 = procA.IdleGcCount
    simGcSafePoint ()
    let idleAfter2 = procA.IdleGcCount
    let noSpin = idleAfter1 = idleBefore + 1 && idleAfter2 = idleAfter1

    // Receiver B takes transferred buffer (only 1 ref remaining — B's!)
    switchProc 20
    let rxOk =
        match OwnedBuf.takeFrom txH 10 4096<bytes> with
        | Ok rx ->
            let v = OwnedBuf.rd32 rx 0<bytes>
            let rc = OwnedBuf.refCount rx
            v = 0xDEADBEEF && rc = 1
        | Error _ -> false

    switchProc 10
    ok1 && ok2 && noSpin && rxOk

check "Share/Transfer across SPSC channels + post-drop safepoint + zero spin" (testShareAndTransfer ())
switchProc 10; simGcCollect false
switchProc 20; simGcCollect false
check "All shared & transferred OwnedBufs released cleanly with 0 leaks" (liveBufCount () = 0)
check "Zero double-release after share & transfer" (doubleFreeErrors = 0 && badHandleErrors = 0)

// ============================================================================
// Test 4: Idiomatic F# bail-out error paths leak ZERO buffers (0 manual frees!)
// ============================================================================
type DriverErr = | BadDescriptor | BadEndpoint | BadFirmware | HardwareTimeout

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let probeDriverWithBail (failStep: int) : Result<int, DriverErr> =
    match OwnedBuf.allocZeroed 4096<bytes> with
    | Error _ -> Error BadDescriptor
    | Ok cfgBuf ->
        if failStep = 1 then Error BadDescriptor
        else
            match OwnedBuf.allocZeroed 8192<bytes> with
            | Error _ -> Error BadEndpoint
            | Ok epBuf ->
                if failStep = 2 then Error BadEndpoint
                else
                    match OwnedBuf.allocZeroed 16384<bytes> with
                    | Error _ -> Error BadFirmware
                    | Ok fwBuf ->
                        if failStep = 3 then Error BadFirmware
                        else
                            match OwnedBuf.allocZeroed 4096<bytes> with
                            | Error _ -> Error HardwareTimeout
                            | Ok dmaBuf ->
                                if failStep = 4 then Error HardwareTimeout
                                else Ok (int (OwnedBuf.length cfgBuf + OwnedBuf.length epBuf + OwnedBuf.length fwBuf + OwnedBuf.length dmaBuf))

switchProc 10
let mutable bailResultsOk = true
for step = 1 to 4 do
    match probeDriverWithBail step with
    | Error _ -> ()
    | Ok _ -> bailResultsOk <- false
check "Bail-out error paths return idiomatic Error DU" bailResultsOk
// Tiny 32 KiB semispace has pressureLimit = 64 KiB; 4 bails allocated 4+12+28+32 = 76 KiB -> safepoint auto-collects!
let gcsBeforeBail = procA.GcCount
simGcSafePoint ()
check "Tiny-heap off-heap pressure watermark automatically triggers safepoint GC" (procA.GcCount > gcsBeforeBail)
check "ALL buffers from all 4 error bail-out paths leaked 0 bytes (0 manual bufRelease!)" (liveBufCount () = 0)
check "Off-heap pressure returned to 0 after bail-out GC" (procA.PressureBytes = 0L)

// ============================================================================
// Test 5: DMA pin survival across driver process death (rtExitCleaners + sweep)
// ============================================================================
let procDead = makeProc 30 32768L
switchProc 30

let dmaPinOpt =
    match OwnedBuf.allocZeroed 4096<bytes> with
    | Error _ -> None
    | Ok b ->
        OwnedBuf.wr64 b 0<bytes> 0x444D415F50494E31L // "DMA_PIN1"
        match OwnedBuf.pinDma b with
        | Ok pin -> Some (pin, OwnedBuf.handle b)
        | Error _ -> None

match dmaPinOpt with
| None ->
    check "pinDma succeeded" false
| Some (pin, dmaH) ->
    check "pinDma increments refcount (2: proc + DMA) and dmaPinCount = 1" (bufRefCount dmaH = 2 && bufDmaPinCount dmaH = 1)
    // Simulate driver process crashing / exiting on unplug while DMA is still in flight!
    simExitProcess 30
    check "After driver process death, DMA-pinned BufH STILL ALIVE (refCount = 1)" (bufRefCount dmaH = 1 && bufDmaPinCount dmaH = 1)
    check "Physical DMA pages still intact and readable by hardware!" (kRd64 (OwnedBuf.pinKva pin) 0<bytes> = 0x444D415F50494E31L)
    // Hardware finishes DMA transfer / quiesces endpoint and unpins!
    OwnedBuf.unpinDma pin
    check "After unpinDma, DMA pin inactive and BufH safely freed (refCount = 0)" (not (OwnedBuf.pinIsActive pin) && bufRefCount dmaH = 0 && liveBufCount () = 0)
    // Idempotent second unpinDma must not double-free!
    OwnedBuf.unpinDma pin
    check "Redundant unpinDma is idempotent (0 double-free errors)" (doubleFreeErrors = 0 && badHandleErrors = 0)

// ============================================================================
// Test 6: Anti-regression guard (scripts/check_architecture.py)
// ============================================================================
let repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let tmpRoot = Path.Combine("/srv/rbt/dev/tmp", sprintf "owned_buf_lint_%d" (Process.GetCurrentProcess().Id))
try
    Directory.CreateDirectory(Path.Combine(tmpRoot, "drivers", "usb")) |> ignore
    Directory.CreateDirectory(Path.Combine(tmpRoot, "services", "bluetooth")) |> ignore
    let badUsb = Path.Combine(tmpRoot, "drivers", "usb", "synth_bad.fs")
    File.WriteAllText(
        badUsb,
        "module SynthBad\n[<NoAlloc>]\nlet f () =\n    let big = Array.zeroCreate<byte> 16384\n    bufRelease 1\n    pageFreeK kptrNull\n    big\n")
    let goodBt = Path.Combine(tmpRoot, "services", "bluetooth", "synth_good.fs")
    File.WriteAllText(
        goodBt,
        "module SynthGood\nlet f () = OwnedBuf.alloc 4096<bytes>\n")
    let runLint (args: string) =
        let psi = ProcessStartInfo("python3", sprintf "%s %s" (Path.Combine(repoRoot, "scripts", "check_architecture.py")) args)
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.UseShellExecute <- false
        use p = Process.Start(psi)
        let out = p.StandardOutput.ReadToEnd()
        p.WaitForExit()
        struct (p.ExitCode, out)

    let struct (badCode, badOut) = runLint (sprintf "--enforce-memory-model %s drivers/usb/synth_bad.fs" tmpRoot)
    check "check_architecture.py rejects synthetic bad USB driver (exit=1)" (badCode = 1)
    check "check_architecture.py flags manual-buf-free" (badOut.Contains("manual-buf-free"))
    check "check_architecture.py flags forbidden-noalloc" (badOut.Contains("forbidden-noalloc"))
    check "check_architecture.py flags large-managed-payload" (badOut.Contains("large-managed-payload"))

    let struct (goodCode, _) = runLint (sprintf "--enforce-memory-model %s services/bluetooth/synth_good.fs" tmpRoot)
    check "check_architecture.py accepts clean OwnedBuf BT driver (exit=0)" (goodCode = 0)
finally
    if Directory.Exists(tmpRoot) then Directory.Delete(tmpRoot, true)

printfn "test_owned_buf: %d/%d passed (%d failed)" passed (passed + failed) failed
if failed > 0 then exit 1

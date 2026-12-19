// STAND-IN for os/rt.fs on the host (rt.fsi shape, int<bytes> sizes; scalar accessors as in RB7.9).
// The runtime here is .NET's: processes are baton threads (exactly one runs at a time, switches only at
// yieldProc/exitProc, the "idle" side is the test thread, so runs are deterministic); heaps are the .NET heap
// (a spawned entry is not copied); cleaners fire from .NET finalizers into a queue that gcCollect/cleanersDrain
// run. Kernel-only scheduler pieces (switchFromIdle/switchToIdle/startCpu/spawnIsolated) are not modelled.
// Opaque value types keep a private representation (README "OPAQUE VALUE TYPES").
[<AutoOpen>]
module Rt

open System.Threading
open System.Collections.Generic
open HostLayer

let private unsupported what = raise (HostFault(what + ": kernel scheduler piece, not modelled by the host build"))

// ---- processes and heaps ----
type ProcEntry = unit -> unit
[<Struct>] type HeapSize = private { WindowBytes: int64<bytes>; Cleaners: int; Roots: int }
let heapDefaultCleaners = 64
let heapDefaultRoots = 16
let heapSize (windowBytes: int64<bytes>) : HeapSize = { WindowBytes = windowBytes; Cleaners = heapDefaultCleaners; Roots = heapDefaultRoots }
let heapSizeWith (windowBytes: int64<bytes>) (cleaners: int) (roots: int) : HeapSize = { WindowBytes = windowBytes; Cleaners = cleaners; Roots = roots }
let heapWindowBytes (h: HeapSize) = h.WindowBytes
let heapCleaners (h: HeapSize) = h.Cleaners
let heapRoots (h: HeapSize) = h.Roots

exception private ProcKilled
type private Proc(pid: int, name: string) =
    member val Go = new SemaphoreSlim(0)
    member val Dead = false with get, set
    member val Killed = false with get, set
    member _.Pid = pid
    member _.Name = name
    member val Thread : Thread = null with get, set
    member val Ready : (unit -> bool) option = None with get, set

let private idleGo = new SemaphoreSlim(0)
let private procs = Dictionary<int, Proc>()
let private runq = Queue<Proc>()
let mutable private current : Proc option = None
let mutable private nextPid = 1
let mutable private failure : exn option = None

/// Back to the idle side (the test thread); returns when the scheduler picks this proc again.
let private toIdle (p: Proc) =
    idleGo.Release() |> ignore
    p.Go.Wait()
    if p.Killed then raise ProcKilled

let spawnProc (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) (entry: ProcEntry) : Pid =
    ignore cpu; ignore hs; ignore stackBytes
    let p = Proc(nextPid, name)
    nextPid <- nextPid + 1
    let body () =
        p.Go.Wait()
        try
            try if not p.Killed then entry ()
            with
            | ProcKilled -> ()
            | e -> failure <- Some e
        finally
            p.Dead <- true
            if not p.Killed then idleGo.Release() |> ignore
    p.Thread <- Thread(body, IsBackground = true, Name = "proc " + name)
    procs[p.Pid] <- p
    runq.Enqueue p
    p.Thread.Start()
    p.Pid * 1<pid>
let spawnWith (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) (root: 'R) (entry: 'R -> unit) : Pid =
    spawnProc name cpu hs stackBytes (fun () -> entry root)
let selfPid () : Pid = (match current with Some p -> p.Pid | None -> 0) * 1<pid>
let yieldProc () : unit =
    match current with
    | Some p ->
        runq.Enqueue p
        toIdle p
    | None -> ()          // the kernel/idle side: nothing to give up (HostRt.run drives the procs)
/// Suspend the current host proc until its simulated event becomes ready.
let hostPark (ready: unit -> bool) =
    match current with
    | Some p ->
        p.Ready <- Some ready
        toIdle p
    | None -> raise (HostFault "hostPark outside a proc")

let exitProc () : 'a =
    match current with
    | Some _ -> raise ProcKilled
    | None -> raise (HostFault "exitProc outside a proc")
let switchFromIdle (_: int) (_: Pid) : unit = unsupported "switchFromIdle"
let switchToIdle () : unit = unsupported "switchToIdle"
let startCpu (_: int) (_: HeapSize) (_: ProcEntry) : unit = unsupported "startCpu"
let spawnIsolated (_: string) (_: PAddr) (_: int64) (_: int64) : Pid = unsupported "spawnIsolated"

/// The host scheduler (the idle loop): run ready procs round-robin until none is ready. A proc exception
/// fails the run. `maxSwitches` bounds runaway loops (a proc that yields forever).
let lyrRtRun (maxSwitches: int) =
    let wake () =
        for p in procs.Values do
            match p.Ready with
            | Some ready when not p.Dead && ready () ->
                p.Ready <- None
                runq.Enqueue p
            | _ -> ()
    wake ()
    let mutable n = 0
    // Advance at most one pending device event per invocation. This allows the
    // caller to observe an idle machine even when a device schedules forever.
    let mutable advanced = false
    let mutable running = true
    while running do
        if runq.Count = 0 && not advanced && (procs.Values |> Seq.exists (fun p -> p.Ready.IsSome && not p.Dead)) then
            advanced <- true
            match VirtualClock.nextEvent () with
            | Some due -> VirtualClock.advanceTo due; wake ()
            | None -> ()
        if runq.Count = 0 then running <- false
        else
            if n >= maxSwitches then raise (HostFault(sprintf "host scheduler: still runnable after %d switches" maxSwitches))
            let p = runq.Dequeue()
            if not p.Dead then
                current <- Some p
                p.Go.Release() |> ignore
                idleGo.Wait()
                current <- None
                n <- n + 1
                match failure with
                | Some e -> failure <- None; raise (HostFault(sprintf "proc %s failed: %s" p.Name e.Message))
                | None -> ()
                wake ()
let lyrRtProcDead (pid: Pid) = match procs.TryGetValue(int pid) with | true, p -> p.Dead | _ -> true

// ---- per-CPU and per-proc blocks ----
let cpuIndex () : int = 0
let perCpuBlock (cpu: int) : KPtr = kStaticBlock (sprintf "rt.percpu.%d" cpu) 256<bytes>
let procBlockBytes : int<bytes> = 4096<bytes>
let procBlockOf (pid: Pid) : KPtr = kStaticBlock (sprintf "rt.proc.%d" (int pid)) procBlockBytes
let procBlock () : KPtr = procBlockOf (selfPid ())

// ---- cleaners (cookie model: finalizers enqueue (kind, token); drained on the proc side) ----
[<Struct>] type CleanerKind = private { Kind: int }
let cleanerKindIndex (k: CleanerKind) = k.Kind
let private kinds = ResizeArray<int64 -> unit>()
let private fired = System.Collections.Concurrent.ConcurrentQueue<struct (int * int64)>()
let mutable private live = 0
let mutable private firedCount = 0
type private Sentinel(kind: int, token: int64) =
    override _.Finalize() =
        Interlocked.Decrement(&live) |> ignore
        fired.Enqueue(struct (kind, token))
let private owners = System.Runtime.CompilerServices.ConditionalWeakTable<obj, ResizeArray<Sentinel>>()
let cleanerKind (f: int64 -> unit) : CleanerKind =
    kinds.Add f
    { Kind = kinds.Count - 1 }
/// Host procs share one .NET heap: spawn copies no object graph, so adopt never runs here.
let cleanerKindWithAdopt (f: int64 -> unit) (_adopt: int64 -> Pid -> unit) : CleanerKind = cleanerKind f
let cleanerAdd (owner: 'a) (k: CleanerKind) (token: int64) : bool =
    let o = box owner
    if isNull o || o.GetType().IsValueType then raise (HostFault "cleanerAdd: the owner must be a heap object")
    owners.GetOrCreateValue(o).Add(Sentinel(k.Kind, token))
    Interlocked.Increment(&live) |> ignore
    true
let cleanersDrain () : int =
    let mutable n = 0
    let mutable item = Unchecked.defaultof<struct (int * int64)>
    while fired.TryDequeue(&item) do
        let struct (kind, token) = item
        kinds[kind] token
        n <- n + 1
    firedCount <- firedCount + n
    n

// ---- GC ----
let mutable private collections = 0
let gcCollect () : unit =
    System.GC.Collect()
    System.GC.WaitForPendingFinalizers()
    System.GC.Collect()
    collections <- collections + 1
    cleanersDrain () |> ignore
[<Struct>] type GcStats = private { Collections: int; LiveBytes: int64<bytes>; SemispaceBytes: int64<bytes>; UsedBytes: int64<bytes>; CleanersLive: int; CleanersFired: int }
let gcCollections () = collections
let gcLiveBytes () : int64<bytes> = System.GC.GetTotalMemory(false) * 1L<bytes>
let gcSemispaceBytes () : int64<bytes> = 0L<bytes>
let gcUsedBytes () : int64<bytes> = gcLiveBytes ()
let gcCleanersLive () = live
/// One heap on the host: every live cleaner is this heap's.
let gcCleanersLiveAll () = live
let gcCleanersFired () = firedCount
let gcStats () : GcStats =
    { Collections = gcCollections (); LiveBytes = gcLiveBytes (); SemispaceBytes = 0L<bytes>; UsedBytes = gcUsedBytes ()
      CleanersLive = live; CleanersFired = firedCount }
let mutable private policy = 0L<bytes>
let gcPolicy (threshold: int64<bytes>) = policy <- threshold
/// Off-heap bytes pinned by cleaner-held objects: + when taken, - on release; never below 0.
let mutable private pressure = 0L<bytes>
let gcPressureAdd (b: int64<bytes>) = pressure <- max 0L<bytes> (pressure + b)
let gcSafePoint () = if policy > 0L<bytes> && gcUsedBytes () + pressure > policy then gcCollect ()

// ---- strong roots ----
[<Struct>] type RootSlot<'a> = private { Index: int }
let rootIndex (s: RootSlot<'a>) = s.Index
let private roots = Dictionary<int, obj>()
let mutable private nextRoot = 1
let rootAlloc<'a> () : RootSlot<'a> =
    let i = nextRoot
    nextRoot <- nextRoot + 1
    roots[i] <- null
    { Index = i }
let rootFree (s: RootSlot<'a>) = roots.Remove s.Index |> ignore
let rootSet (s: RootSlot<'a>) (v: 'a) =
    if not (roots.ContainsKey s.Index) then raise (HostFault "rootSet on a freed RootSlot")
    roots[s.Index] <- box v
let rootGet (s: RootSlot<'a>) : 'a =
    match roots.TryGetValue s.Index with
    | true, v when not (isNull v) -> unbox<'a> v
    | _ -> raise (HostFault "rootGet on an empty or freed RootSlot")

// ---- strings and arrays ----
let private utf8 = System.Text.Encoding.UTF8
let strByteLen (s: string) : int<bytes> = utf8.GetByteCount s * 1<bytes>
let strByteAt (s: string) (i: int) : int = int (utf8.GetBytes s).[i]
let strCopyBytes (s: string) (dst: KPtr) (max: int<bytes>) : int<bytes> =
    let b = utf8.GetBytes s
    let n = min b.Length (int max)
    for i in 0 .. n - 1 do kWr8 dst (i * 1<bytes>) (int b[i])
    n * 1<bytes>
let strFromBytes (k: KPtr) (n: int<bytes>) : string = utf8.GetString(Array.init (int n) (fun i -> byte (kRd8 k (i * 1<bytes>))))
let bytesCopyIn (a: byte[]) (dst: KPtr) = a |> Array.iteri (fun i b -> kWr8 dst (i * 1<bytes>) (int b))
let bytesCopyOut (src: KPtr) (n: int<bytes>) : byte[] = Array.init (int n) (fun i -> byte (kRd8 src (i * 1<bytes>)))

// ---- console (COM1, like base.fs) ----
let putc (c: int) = Raw.out8 0x3F8 (c &&& 0xFF)
let putS (s: string) = for b in utf8.GetBytes s do putc (int b)
let putd (v: int) = putS (string v)
let putdL (v: int64) = putS (string v)
let putx (v: int64) = putS (sprintf "0x%X" v)
let putx32 (v: int) = putS (sprintf "0x%08X" v)
let putx8 (v: int) = putS (sprintf "%02X" (v &&& 0xFF))
let putx16 (v: int) = putS (sprintf "%04X" (v &&& 0xFFFF))
let putxL (v: int64) = putS (sprintf "0x%016X" v)
let putKPtr (k: KPtr) = putxL (int64 k)
let nl () = putc 10
let putFlush () = ()

// ---- IRQ waits ----
[<Struct>] type IrqWait = private { Vector: int<vector>; Flag: KPtr }
let irqWaitVector (w: IrqWait) = w.Vector
let private masks = Dictionary<int, struct (MmioBase * int<regoff> * int)>()
let mutable private nextWait = 0
/// vectorAlloc + a counter word + the ISR (host: a HostIrq handler that counts, applies the INTx mask write, EOIs).
let irqWaitAlloc () : IrqWait =
    let v = vectorAlloc ()
    nextWait <- nextWait + 1
    let flag = kStaticBlock (sprintf "rt.irqwait.%d" nextWait) 8<bytes>
    HostIrq.setHandler (int v) (fun () ->
        kWr64 flag 0<bytes> (kRd64 flag 0<bytes> + 1L)
        match masks.TryGetValue(int v) with
        | true, struct (m, off, value) -> regWr32 m off value
        | _ -> ()
        lapicEoi ())
    { Vector = v; Flag = flag }
let irqWaitMask (w: IrqWait) (reg: MmioBase) (off: int<regoff>) (value: int) = masks[int w.Vector] <- struct (reg, off, value)
let irqWaitCount (w: IrqWait) : int = int (kRd64 w.Flag 0<bytes>)

/// Host boot: forget every proc (threads left blocked are released and end), roots and cleaner kinds.
let lyrRtReset () =
    for p in procs.Values do
        if not p.Dead then
            p.Killed <- true
            p.Go.Release() |> ignore
    procs.Clear(); runq.Clear(); current <- None; nextPid <- 1; failure <- None
    roots.Clear(); nextRoot <- 1; kinds.Clear(); masks.Clear()
    let mutable item = Unchecked.defaultof<struct (int * int64)>
    while fired.TryDequeue(&item) do ()
    collections <- 0; firedCount <- 0; live <- 0; policy <- 0L<bytes>; pressure <- 0L<bytes>

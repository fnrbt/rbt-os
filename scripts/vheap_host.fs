[<AutoOpen>]
module VheapHost
// A small x86-64 machine for scripts/test_vheap.fsx: rbt_prelude.fs's intrinsics
// over 96 MiB of RAM, reached through the page tables the kernel code builds
// (4-level walk, one TLB per CPU, IPIs, #PF through the installed table). The
// rbt runtime builtins (window layout, collector, spawn copy, process switch)
// follow compiler/NativeHost/NativeHostRuntime.fs and NativeHostPack.fs.
open System
open System.Collections.Generic
open System.Threading

exception PageFault of int64
exception Halt of string

let ramBytes = 96 * 1024 * 1024
let ram : byte[] = Array.zeroCreate ramBytes
let mutable cpu = 0                       // which CPU executes; its LAPIC id
let mutable interrupts = true
let mutable cr3 = 0x5000L
let mutable cr0 = 0x80010033L
let mutable cr4 = 0xA0L
let mutable rsp = 0x100000L
let mutable context = 0L                  // R14 - 1568
let console = Text.StringBuilder()
// Page number -> leaf entry with the page's own physical address.
let tlb = [| Dictionary<int64, int64>(); Dictionary<int64, int64>() |]
let mutable faults = 0
let mutable shootdowns = 0
let mutable icrTarget = 0
let mutable faultTable = 0L               // set once the kernel installs its stub
let mutable inFault = false
let roots = Dictionary<struct (int64 * int64), obj>()

let physical (p: int64) n =
    if p < 0L || p + int64 n > int64 ramBytes then failwithf "bus error at 0x%x" p
    int p
let phys64 p = BitConverter.ToInt64(ram, physical p 8)

/// Walk the live tables. The leaf entry, or 0 when not present.
let walk (va: int64) =
    let next = 0x000FFFFFFFFFF000L
    let index shift = ((va >>> shift) &&& 511L) * 8L
    let e4 = phys64 ((cr3 &&& next) + index 39)
    if e4 &&& 1L = 0L then 0L
    else
        let e3 = phys64 ((e4 &&& next) + index 30)
        if e3 &&& 1L = 0L then 0L
        elif e3 &&& 0x80L <> 0L then (e3 &&& 0x000FFFFFC0000000L) + (va &&& 0x3FFFF000L) ||| 3L
        else
            let e2 = phys64 ((e3 &&& next) + index 21)
            if e2 &&& 1L = 0L then 0L
            elif e2 &&& 0x80L <> 0L then (e2 &&& 0x000FFFFFFFE00000L) + (va &&& 0x1FF000L) ||| 3L
            else
                let e1 = phys64 ((e2 &&& next) + index 12)
                if e1 &&& 1L = 0L then 0L else e1

// heapFaultStubInstall's stub, as code: table[LAPIC id](CR2, error), on the
// context in the entry's record. Zero falls through to the panic gate.
let mutable faultContext = 0L
let private raiseFault va =
    faults <- faults + 1
    if inFault then failwithf "nested page fault at 0x%x" va
    let entry = if faultTable = 0L then 0L else phys64 (faultTable + int64 cpu * 8L)
    if entry = 0L then raise (PageFault va)
    let interrupted = context
    let enabled = interrupts
    interrupts <- false
    inFault <- true
    context <- phys64 (entry + 32L)
    faultContext <- context
    let handler = roots.[struct (context, phys64 (entry + 40L))] :?> (int64 -> int64 -> int64)
    let result = try handler va 2L finally (context <- interrupted; interrupts <- enabled; inFault <- false)
    if result = 0L then raise (PageFault va)

let translate (va: int64) n : int =
    if va &&& 0xFFFL > 0x1000L - int64 n then failwithf "access at 0x%x crosses a page" va
    let page = va >>> 12
    let mutable leaf = 0L
    while not (tlb.[cpu].TryGetValue(page, &leaf)) do
        let e = walk va
        if e &&& 1L <> 0L then tlb.[cpu].[page] <- e else raiseFault va
    physical ((leaf &&& 0x000FFFFFFFFFF000L) + (va &&& 0xFFFL)) n

let lapic = 0xFEE00000L
let private device (va: int64) = va >= lapic && va < lapic + 4096L
let ptrRead8 (a: int64) : int = int ram.[translate a 1]
let ptrRead16 (a: int64) : int = int (BitConverter.ToUInt16(ram, translate a 2))
let mutable lapicIdReads = 0
let ptrRead32 (a: int64) : int =
    if device a then
        if a = lapic + 0x20L then
            lapicIdReads <- lapicIdReads + 1
            cpu <<< 24
        else 0
    else BitConverter.ToInt32(ram, translate a 4)
// A word move can span two noncontiguous frames. Resolve both halves
// through the virtual addresses, not as a span in physical memory.
let ptrRead64 (a: int64) : int64 =
    if a &&& 0xFFFL <= 0xFF8L then BitConverter.ToInt64(ram, translate a 8)
    else
        let mutable word = 0L
        for i in 0..7 do word <- word ||| (int64 (ptrRead8 (a + int64 i)) <<< (8 * i))
        word
let ptrWrite8 (a: int64) (v: int) : unit = ram.[translate a 1] <- byte v
let ptrWrite16 (a: int64) (v: int) : unit = BitConverter.TryWriteBytes(Span<byte>(ram, translate a 2, 2), uint16 v) |> ignore
let private writeSplit (a: int64) (v: int64) n =
    // Resolve the entire store before changing the first page on a fault.
    let first = int (4096L - (a &&& 0xFFFL))
    let low = translate a first
    let high = translate (a + int64 first) (n - first)
    for i in 0..first-1 do ram.[low + i] <- byte (v >>> (8 * i))
    for i in first..n-1 do ram.[high + i - first] <- byte (v >>> (8 * i))
let ptrWrite64 (a: int64) (v: int64) : unit =
    if a &&& 0xFFFL > 0xFF8L then writeSplit a v 8
    else BitConverter.TryWriteBytes(Span<byte>(ram, translate a 8, 8), v) |> ignore
let mutable shootdownCounter = 0L
let ptrWrite32 (a: int64) (v: int) : unit =
    if a = lapic + 0x310L then icrTarget <- (v >>> 24) &&& 255
    elif a = lapic + 0x300L then
        // The guard TLB vector on the target: flush, then acknowledge.
        tlb.[icrTarget].Clear()
        shootdowns <- shootdowns + 1
        ptrWrite64 shootdownCounter (ptrRead64 shootdownCounter + 1L)
    elif a &&& 0xFFFL > 0xFFCL then writeSplit a (int64 v) 4
    elif not (device a) then BitConverter.TryWriteBytes(Span<byte>(ram, translate a 4, 4), v) |> ignore
let memCopyWords (dst: int64) (src: int64) (n: int) : unit =
    for i in 0 .. n - 1 do ptrWrite64 (dst + int64 i * 8L) (ptrRead64 (src + int64 i * 8L))
let copyPackedBytes (src: byte[]) (offset: int64) (dst: int64) (count: int) =
    for i in 0 .. count - 1 do ptrWrite8 (dst + int64 i) (int src.[int offset + i])
let copyPackedPixels (src: uint32[]) (offset: int64) (dst: int64) (count: int) =
    for i in 0 .. count / 4 - 1 do ptrWrite32 (dst + 4L * int64 i) (int src.[int (offset / 4L) + i])
let memFill32 (dst: int64) (value: int) (count: int) =
    for i in 0 .. count - 1 do ptrWrite32 (dst + 4L * int64 i) value
let cpuOr64 (dst: int64) (mask: int64) = ptrWrite64 dst (ptrRead64 dst ||| mask)
let cpuXchg64 (a: int64) (v: int64) : int64 =
    let old = ptrRead64 a
    if old <> 0L && v = 1L then failwithf "spin on a held lock at 0x%x" a
    ptrWrite64 a v
    old

let cpuReadCr0 () : int64 = cr0
let cpuWriteCr0 (v: int64) : unit = cr0 <- v
let cpuReadCr3 () : int64 = cr3
let cpuWriteCr3 (v: int64) : unit = cr3 <- v; tlb.[cpu].Clear()
let cpuReadCr4 () : int64 = cr4
let cpuWriteCr4 (v: int64) : unit = cr4 <- v
let cpuRdmsr (msr: int) : int64 = if msr = 0xC0000080 then 0xD01L else 0L
let cpuReadRsp () : int64 = rsp
let cpuCli () : unit = interrupts <- false
let cpuSti () : unit = interrupts <- true
let mutable private ticks = 0L
let cpuRdtsc () : int64 = ticks <- ticks + 100L; ticks
let mutable uartBusy = false
let portIn8 (port: int) : int =
    if port = 0x3FD then (if uartBusy then 0 else 0x60)
    else 0x20
let portOut8 (port: int) (v: int) : unit = if port = 0x3F8 then console.Append(char v) |> ignore
let cpuHlt () : unit = raise (Halt(console.ToString()))
let strUtf8Length (s: string) : int64 = int64 s.Length
let strCharUnchecked (s: string) (i: int) : int = int s.[i]
let strFromUtf8 (src: int64) (len: int64) =
    Text.Encoding.UTF8.GetString(Array.init (int len) (fun i -> byte (ptrRead8 (src + int64 i))))

let ctxSelfAddr () : int64 = context
let ctxRead64 (off: int) : int64 = ptrRead64 (context + int64 off)
let ctxWrite64 (off: int) (v: int64) : unit = ptrWrite64 (context + int64 off) v
/// The only native call made here is irqSave (PUSHFQ; POP RAX; CLI).
let rtCallRaw1 (code: int64) (a: int64) : int64 =
    let flags = if interrupts then 0x202L else 2L
    interrupts <- false
    flags
let rtRootSet (index: int64) (value: 'a) : unit = roots.[struct (context, index)] <- box value
let rtRootGet (index: int64) : 'a = unbox<'a> roots.[struct (context, index)]
let procEntryAddr () : int64 = 0x7000L

let rtHeapWindowInit (start: int64) (total: int64) (permSrc: int64) (permBytes: int64) (cleaners: int64) (rootSlots: int64) : int64 =
    let hb = start + 4096L
    let ctx = hb - 1568L
    for a in start .. 8L .. hb do ptrWrite64 a 0L
    for i in 0L .. permBytes - 1L do ptrWrite8 (hb + 8L + i) (ptrRead8 (permSrc + i))
    let permEnd = hb + 8L + ((permBytes + 7L) &&& ~~~7L)
    let tables = (start + total - cleaners * 24L - rootSlots * 8L) &&& ~~~7L
    for t in tables .. start + total - 1L do ptrWrite8 t 0
    let space = ((tables - permEnd) / 2L) &&& ~~~7L
    for (off, v) in [ 0L, permEnd; 8L, permEnd + space; 64L, permEnd; 72L, permEnd + space; 80L, space
                      -40L, tables; -64L, tables + cleaners * 16L; -80L, tables + cleaners * 24L
                      -88L, rootSlots; -96L, hb + 8L; -104L, permEnd ] do ptrWrite64 (ctx + off) v
    ctx

// ---- managed objects: (address, bytes) of the live ones, per context ----
let live = Dictionary<int64, List<struct (int64 * int64)>>()
let liveOf ctx =
    if not (live.ContainsKey ctx) then live.[ctx] <- List()
    live.[ctx]

/// Cheney's effect: copy the live objects into to-space, then flip.
let rtGcCollect () : int64 =
    let from, idle, size = ctxRead64 64, ctxRead64 72, ctxRead64 80
    let objects = liveOf context
    let mutable free = idle
    for i in 0 .. objects.Count - 1 do
        let struct (a, n) = objects.[i]
        memCopyWords free a (int (n / 8L))
        objects.[i] <- struct (free, n)
        free <- free + n
    if free > idle + size then failwith "to-space overflow"
    ctxWrite64 64 idle
    ctxWrite64 72 from
    ctxWrite64 8 (idle + size)
    ctxWrite64 -32 (free - idle)
    ctxWrite64 -24 (ctxRead64 -24 + 1L)
    ctxWrite64 0 free
    free - idle

/// Bump allocation in the current heap; a full semispace collects.
let managedAlloc (bytes: int64) (keep: bool) =
    if ctxRead64 0 + bytes > ctxRead64 8 then rtGcCollect () |> ignore
    let a = ctxRead64 0
    if a + bytes > ctxRead64 8 then failwith "heap exhausted"
    ctxWrite64 0 (a + bytes)
    if keep then (liveOf context).Add(struct (a, bytes))
    for w in 0L .. 8L .. bytes - 8L do ptrWrite64 (a + w) (a * 31L + w)
    a

// The spawn copy: clear the forwarding table in the destination's idle
// semispace, enter one key per live source object, copy them.
let entries = Dictionary<struct (int64 * int64), obj>()
let rtCopyGraph (root: 'a) (dst: int64) (_m: int64) (_s: int64) : int64 =
    let table, size = ptrRead64 (dst + 72L), ptrRead64 (dst + 80L)
    let mutable cap = 1L
    while cap * 16L <= size do cap <- cap * 2L
    for z in 0L .. cap - 1L do ptrWrite64 (table + z * 8L) 0L
    // The caller may shrink the table, but never so that it could fill sooner.
    let mutable whole = 1L
    while whole * 16L <= ptrRead64 (dst + 8L) - ptrRead64 (dst + 64L) do whole <- whole * 2L
    if cap < whole && (ctxRead64 0 - ctxRead64 64) / 8L >= cap then failwith "forwarding table can fill"
    let objects = liveOf context
    let mutable free = ptrRead64 dst
    let bytes = 16L + (objects |> Seq.sumBy (fun (struct (_, n)) -> n))
    if free + bytes > ptrRead64 (dst + 8L) then 0L
    else
        let ref = free - dst - 1568L
        free <- free + 16L
        (liveOf dst).Clear()
        for struct (a, n) in objects do
            memCopyWords free a (int (n / 8L))
            (liveOf dst).Add(struct (free, n))
            free <- free + n
        ptrWrite64 dst free
        entries.[struct (dst, ref)] <- box root
        ref

// ---- process_switch: one thread per stack, exactly one of them running ----
let private batons = Dictionary<int64, SemaphoreSlim>()
let mutable private failure : exn = null
let private batonOf key =
    if not (batons.ContainsKey key) then batons.[key] <- new SemaphoreSlim(0)
    batons.[key]
let processSwitch (save: int64) (load: int64) (ctx: int64) : unit =
    let mine = batonOf save
    let sp = ptrRead64 load
    context <- ctx
    if sp <> 0L && ptrRead64 sp = procEntryAddr () then
        // A fresh stack: [entry][r15], RBX = the closure's address.
        let closure = ptrRead64 (load + 16L)
        let run = entries.[struct (ctx, closure - ctx - 1568L)] :?> (unit -> unit)
        ptrWrite64 load 0L
        // The slot's previous occupant exited while waiting on the old baton.
        batons.[load] <- new SemaphoreSlim(0)
        let body () =
            try run ()
            with e -> failure <- e; (batonOf save).Release() |> ignore
        Thread(body, 16 * 1024 * 1024, IsBackground = true).Start()
    else (batonOf load).Release() |> ignore
    mine.Wait()
    if not (isNull failure) then
        let e = failure
        failure <- null
        raise (Exception("in a process: " + e.Message, e))

/// Boot: firmware tables (1 GiB identity pages), a UEFI map with 80 MiB of
/// conventional memory at 16 MiB, and the kernel's own physical heap.
let boot () =
    let put (a: int64) (v: int64) = BitConverter.TryWriteBytes(Span<byte>(ram, int a, 8), v) |> ignore
    put 0x5000L 0x6003L
    for i in 0L .. 3L do put (0x6000L + i * 8L) (i * 0x40000000L ||| 0x83L)
    put 0x1000L 7L
    put 0x1008L 0x1000000L
    put 0x1018L (int64 (ramBytes / 4096 - 4096))
    put 0x3050L 0x1000L
    put 0x3058L 1L
    put 0x3060L 48L
    context <- rtHeapWindowInit 0x200000L 0x200000L 0x4000L 5000L 256L 64L
    ctxWrite64 -120 0x3000L

module Raw

// ============================================================================
// OS layer v1 (track RC): module Raw, deliberately NOT AutoOpen. Every compiler
// intrinsic that touches raw memory, ports, the TSC, control registers, the
// runtime context or machine code is reached through here. User rule:
// "abstract hardware details" and "don't assume compiler/runtime knowledge".
//
// Only the layer files may `open Raw` or write `Raw.`: units/raw/addr/time/
// mem/hw/rt_str/rt/stubs/dma, plus page.fs (the page allocator). The hardware
// lint (scripts/check_hw_abstraction.sh) fails any other use, and the host
// build (RB6) makes it a compile error: its Raw is internal to the layer.
//
// Addresses and 64-bit words are int64 here. `word` turns them into the type
// the intrinsics take: int under fsc's default prelude (64-bit int there),
// int64 under the int32 preludes (fsc --int32, rbt), which define ADDR64.
// Interface: docs/handoff/RC/layer/v1/raw.fsi.
// ============================================================================

#if ADDR64
let word (x: int64) : int64 = x
#else
let word (x: int64) : int = int x
#endif

// ---- memory ----
let rd8 (a: int64) : int = ptrRead8 (word a)
let rd16 (a: int64) : int = ptrRead16 (word a)
let rd32 (a: int64) : int = ptrRead32 (word a)
let rd64 (a: int64) : int64 = int64 (ptrRead64 (word a))
let wr8 (a: int64) (v: int) = ptrWrite8 (word a) v
let wr16 (a: int64) (v: int) = ptrWrite16 (word a) v
let wr32 (a: int64) (v: int) = ptrWrite32 (word a) v
let wr64 (a: int64) (v: int64) = ptrWrite64 (word a) (word v)
let xchg64 (a: int64) (v: int64) : int64 = int64 (cpuXchg64 (word a) (word v))
let copyWords (dst: int64) (src: int64) (nWords: int) = memCopyWords (word dst) (word src) nWords

// ---- address spaces ----
// Identity today (no IOMMU, kernel identity map). The host build (RB6) puts kva,
// phys and dma at DISTINCT bases, so a driver that mixes them up fails its tests;
// addr.fs converts only through these.
let physToKva (p: int64) : int64 = p
let kvaToPhys (k: int64) : int64 = k
let physToDma (p: int64) : int64 = p
let kvaToDma (k: int64) : int64 = k

// ---- overlay views ----
/// A [<Struct; RawOverlay>] record viewed at a raw address (the struct_at intrinsic). Non-rec lets: the
/// body names below refer to the prelude intrinsics, not to these wrappers.
let structAt<'T> (a: int64) : 'T = structAt<'T> (word a)

// ---- ports ----
let in8 (port: int) : int = portIn8 port
let in16 (port: int) : int = portIn16 port
let in32 (port: int) : int = portIn32 port
let out8 (port: int) (v: int) = portOut8 port v
let out16 (port: int) (v: int) = portOut16 port v
let out32 (port: int) (v: int) = portOut32 port v

// ---- CPU ----
let rdtsc () : int64 = int64 (cpuRdtsc ())
let clflush (a: int64) = cpuClflush (word a)
let clflushopt (a: int64) = cpuClflushopt (word a)
let sfence () = cpuSfence ()
let mfence () = cpuMfence ()
let pause () = cpuPause ()
let hlt () = cpuHlt ()
let cli () = cpuCli ()
let sti () = cpuSti ()
let wbinvd () = cpuWbinvd ()
let readCr0 () : int64 = int64 (cpuReadCr0 ())
let writeCr0 (v: int64) = cpuWriteCr0 (word v)
let readCr3 () : int64 = int64 (cpuReadCr3 ())
let writeCr3 (v: int64) = cpuWriteCr3 (word v)
let readCr4 () : int64 = int64 (cpuReadCr4 ())
let writeCr4 (v: int64) = cpuWriteCr4 (word v)
let rdmsr (msr: int) : int64 = int64 (cpuRdmsr msr)
let wrmsr (msr: int) (v: int64) = cpuWrmsr msr (word v)
let lgdt (a: int64) = cpuLgdt (word a)
let lidt (a: int64) = cpuLidt (word a)
let ltr (sel: int) = cpuLtr sel

// ---- runtime (rt.fs and stubs.fs only) ----
let objAddr (x: 'a) : int64 = int64 (objAddr x)
let processSwitch (save: int64) (load: int64) (ctx: int64) = processSwitch (word save) (word load) (word ctx)
let ctxBase () : int64 = int64 (ctxSelfAddr ())
let ctxRead64 (off: int) : int64 = int64 (ctxRead64 off)
let ctxWrite64 (off: int) (v: int64) = ctxWrite64 off (word v)

#if RBT
// ---- rbt native-host runtime (rt.fs and stubs.fs only; track RB3) ----
// rbt-only intrinsics (os/rbt_prelude.fs, `// rbt-only`); fsc has no counterpart, so the fsc
// bodies of rt.fs/stubs.fs never name these.
/// rt_proc_entry / rt_closure_entry code addresses.
let procEntryAddr () : int64 = procEntryAddr ()
let closureEntryAddr () : int64 = closureEntryAddr ()
/// A 28-byte arg-shifting thunk at dst entering rt_closure_entry with record {ctx; root index}.
let closureThunkWrite (dst: int64) (record: int64) = closureThunkWrite dst record
/// Raw machine code at `code`, SysV (RDI, RSI, RDX -> RAX). Must not re-enter the calling heap.
let callRaw1 (code: int64) (a: int64) : int64 = rtCallRaw1 code a
let callRaw2 (code: int64) (a: int64) (b: int64) : int64 = rtCallRaw2 code a b
let callRaw3 (code: int64) (a: int64) (b: int64) (c: int64) : int64 = rtCallRaw3 code a b c
/// The current heap's strong root table.
let rootSet (index: int64) (v: 'a) = rtRootSet index v
let rootClear (index: int64) = rtRootSet index 0L
let rootGet<'a> (index: int64) : 'a = rtRootGet index
/// Cleaner on owner (cookie into the fired list when it dies); 1, or 0 when the table is full.
let cleanerAdd (owner: 'a) (cookie: int64) : int64 = rtCleanerAdd owner cookie
/// Collect the current heap now; returns the live bytes.
let gcCollect () : int64 = rtGcCollect ()
/// Lay out a heap window; returns its ctx.
let heapWindowInit (start: int64) (total: int64) (permSrc: int64) (permBytes: int64) (cleanerCap: int64) (roots: int64) : int64 =
    rtHeapWindowInit start total permSrc permBytes cleanerCap roots
/// Copy root (+ the module record restricted to slotSet; 0 = all) into the heap of dstCtx; the
/// copy's ref there, 0 when it does not fit.
let copyGraph (root: 'a) (dstCtx: int64) (slotSet: int64) : int64 = rtCopyGraph root dstCtx 0L slotSet
/// The module slot set the front end passes with the [<HeapEntry>] argument f (forwarded by the caller).
let heapEntrySlots ([<RcAttrs.HeapEntry>] f: 'a -> unit) : int64 = heapEntrySlots f
#endif

// ---- scratch memory (tests and early boot, where no page allocator exists) ----
// Raw zeroed bytes, never freed; 0 when unavailable. The memory lives in the calling heap and must not move:
// use it only where that heap never collects (kernel PID 0, the JIT-mode layer tests). Requests of a page or
// more are page-aligned, smaller ones 16-byte aligned. This is the only code that knows where an array's data
// starts; everything else asks for scratch through addr.fs kScratch.
#if RBT
// rbt: one region of its own pages, handed over once at boot (rt.fs rtScratchInit, right after pageInit:
// 256 KiB from the page allocator); 0 before that and in hosts without it (the JIT-mode layer tests).
// Zeroed when handed over, bump-allocated, never freed. Its top word is a canary (scratchCanaryOk, checked
// by rt.fs at every switch) as a backup against a scratch user writing past its block. Statics are shared
// by all heaps (rbt __rbt_statics), which this single global region needs; not SMP-safe (boot/tests only).
let scratchCanary = 0x5C2A7C40CA4A2E5L
let mutable scratchBase = 0L
let mutable scratchNext = 0L
let mutable scratchEnd = 0L
/// Hand the scratch its region (once; later calls are ignored).
let scratchInit (regionBase: int64) (bytes: int64) : unit =
    if scratchBase = 0L && regionBase <> 0L && bytes >= 4096L then
        let mutable i = 0L
        while i < bytes do
            wr64 (regionBase + i) 0L
            i <- i + 8L
        wr64 (regionBase + bytes - 8L) scratchCanary
        scratchNext <- regionBase
        scratchEnd <- regionBase + bytes - 16L
        scratchBase <- regionBase
let scratch (bytes: int) : int64 =
    if scratchBase = 0L || bytes <= 0 then 0L
    else
        let align = if bytes >= 4096 then 4096L else 16L
        let p = (scratchNext + align - 1L) &&& ~~~(align - 1L)
        if p + int64 bytes > scratchEnd then 0L
        else
            scratchNext <- p + int64 bytes
            p
/// false when something wrote past the scratch region (its top-word canary is broken).
let scratchCanaryOk () : bool = scratchBase = 0L || rd64 (scratchEnd + 8L) = scratchCanary
#else
/// fsc: scratch is per-request arrays; nothing to hand over, nothing to overrun.
let scratchInit (regionBase: int64) (bytes: int64) : unit = ()
let scratchCanaryOk () : bool = true
// fsc: one fresh array per request, no module-level state (fsc's JIT mode cannot yet use values of a nested
// module, which is how the layer tests embed this file). Bounded at 256 KiB per request.
let scratch (bytes: int) : int64 =
    if bytes <= 0 || bytes > 262144 then 0L
    else
        let align = if bytes >= 4096 then 4096L else 16L
        let words = (bytes + int align + 7) / 8
        let a : int64[] = Array.zeroCreate words
        let d = int64 (objAddr a) + 16L                         // fsc: array data at +16
        (d + align - 1L) / align * align
#endif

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

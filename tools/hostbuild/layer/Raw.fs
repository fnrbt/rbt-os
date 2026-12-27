/// Host build: module Raw over the simulated machine (HostMem, VirtualClock). INTERNAL to the layer assembly:
/// drivers compile in another assembly, so a driver that opens Raw does not compile. Operations the host
/// does not model (control registers, descriptor tables, MSRs, the runtime's context and process switch)
/// raise HostFault naming the operation: only rt.fs/stubs.fs use them, and those are host fakes.
module internal Raw

open HostLayer

let private unsupported (name: string) : 'a = raise (HostFault(sprintf "Raw.%s: not modelled in the host build" name))
let mutable private interruptsOn = true

let physToKva (p: int64) : int64 = HostMem.physToKva p
let kvaToPhys (k: int64) : int64 = HostMem.kvaToPhys k
let physToDma (p: int64) : int64 = HostMem.physToDma p
let kvaToDma (k: int64) : int64 = HostMem.physToDma (HostMem.kvaToPhys k)
/// Addresses are int64 on the host, as under the int32 preludes (ADDR64).
let word (x: int64) : int64 = x
let mmioMap (phys: int64) (size: int64) : int64 = HostMem.mmioMap phys size
/// Match the optional kernel-provided scratch region; without one, the host's
/// per-request guarded pages model the fsc implementation.
let scratchCanary = 0x5C2A7C40CA4A2E5L
let mutable scratchBase = 0L
let mutable scratchNext = 0L
let mutable scratchEnd = 0L
let scratchReset () =
    scratchBase <- 0L
    scratchNext <- 0L
    scratchEnd <- 0L
let scratchInit (regionBase: int64) (bytes: int64) : unit =
    if scratchBase = 0L && regionBase <> 0L && bytes >= 4096L then
        for off in 0L .. 8L .. bytes - 8L do HostMem.write (regionBase + off) 8 0L
        HostMem.write (regionBase + bytes - 8L) 8 scratchCanary
        scratchBase <- regionBase
        scratchNext <- regionBase
        scratchEnd <- regionBase + bytes - 16L
let scratchCanaryOk () : bool =
    scratchBase = 0L || HostMem.read (scratchEnd + 8L) 8 = scratchCanary
let scratch (bytes: int) : int64 =
    if bytes <= 0 || bytes > 262144 then 0L
    elif scratchBase = 0L then HostMem.physToKva (HostMem.allocPhys (int64 bytes))
    else
        let align = if bytes >= 4096 then 4096L else 16L
        let p = (scratchNext + align - 1L) &&& ~~~(align - 1L)
        if p + int64 bytes > scratchEnd then 0L
        else
            scratchNext <- p + int64 bytes
            p

let rd8 (a: int64) : int = int (HostMem.read a 1)
let rd16 (a: int64) : int = int (HostMem.read a 2)
let rd32 (a: int64) : int = int (HostMem.read a 4)
let rd64 (a: int64) : int64 = HostMem.read a 8
let wr8 (a: int64) (v: int) = HostMem.write a 1 (int64 v)
let wr16 (a: int64) (v: int) = HostMem.write a 2 (int64 v)
let wr32 (a: int64) (v: int) = HostMem.write a 4 (int64 v)
let wr64 (a: int64) (v: int64) = HostMem.write a 8 v
// one CPU: no other writer can interleave, so plain read-modify-write is atomic here
let xchg64 (a: int64) (v: int64) : int64 =
    let old = rd64 a
    wr64 a v
    old
let cmpxchg64 (a: int64) (expected: int64) (v: int64) : int64 =
    let old = rd64 a
    if old = expected then wr64 a v
    old

let in8 (port: int) : int = HostMem.portIn port 1
let in16 (port: int) : int = HostMem.portIn port 2
let in32 (port: int) : int = HostMem.portIn port 4
let out8 (port: int) (v: int) = HostMem.portOut port 1 v
let out16 (port: int) (v: int) = HostMem.portOut port 2 v
let out32 (port: int) (v: int) = HostMem.portOut port 4 v

/// The host TSC runs at 1 GHz: one tick per virtual nanosecond.
let rdtsc () : int64 = VirtualClock.nowNs ()
let clflush (_: int64) = ()
let clflushopt (_: int64) = ()
let sfence () = ()
let mfence () = ()
/// A spin-loop iteration: the only way a busy-wait makes time pass on the host.
let pause () = VirtualClock.advance VirtualClock.PauseNs
/// hlt with interrupts on waits for the next event; with nothing scheduled it would hang the machine.
let hlt () =
    match VirtualClock.nextEvent () with
    | Some t when interruptsOn -> VirtualClock.advanceTo t
    | _ -> raise (HostFault "Raw.hlt: halted with no pending event (or interrupts off): the machine would hang")
let cli () = interruptsOn <- false; HostIrq.setEnabled false
let sti () = interruptsOn <- true; HostIrq.setEnabled true
let readFlags () : int64 = if interruptsOn then 0x202L else 0x2L

let readCr3 () : int64 = unsupported "readCr3"
let writeCr3 (_: int64) : unit = unsupported "writeCr3"
let invlpg (_: int64) = ()
let rdmsr (_: int) : int64 = unsupported "rdmsr"
let wrmsr (_: int) (_: int64) : unit = unsupported "wrmsr"
[<Struct>] type CpuidRegs = { Eax: int; Ebx: int; Ecx: int; Edx: int }
/// A plain x86-64 with SSE2 and invariant TSC; leaves the host build does not describe return zeros.
let cpuid (leaf: int) (_sub: int) : CpuidRegs =
    match leaf with
    | 0 -> { Eax = 0x16; Ebx = 0x756E6547; Ecx = 0x6C65746E; Edx = 0x49656E69 }   // "GenuineIntel"
    | 1 -> { Eax = 0x000906A0; Ebx = 0; Ecx = 0x00000201; Edx = 0x0780FBFF }
    | _ -> { Eax = 0; Ebx = 0; Ecx = 0; Edx = 0 }
let readCr0 () : int64 = unsupported "readCr0"
let writeCr0 (_: int64) : unit = unsupported "writeCr0"
let readCr4 () : int64 = unsupported "readCr4"
let writeCr4 (_: int64) : unit = unsupported "writeCr4"
let lgdt (_: int64) : unit = unsupported "lgdt"
let lidt (_: int64) : unit = unsupported "lidt"
let ltr (_: int) : unit = unsupported "ltr"
let readRbp () : int64 = 0L
let wbinvd () = ()
/// `count` 8-byte words from src to dst (forward; overlapping callers choose the direction).
let copyWords (dst: int64) (src: int64) (count: int) =
    for i in 0 .. count - 1 do wr64 (dst + 8L * int64 i) (rd64 (src + 8L * int64 i))
let copyBytesFrom (src: byte[]) (offset: int64) (dst: int64) (count: int) =
    for i in 0 .. count - 1 do wr8 (dst + int64 i) (int src.[int offset + i])
let copyPixelsFrom (src: uint32[]) (offset: int64) (dst: int64) (count: int) =
    for i in 0 .. count / 4 - 1 do wr32 (dst + 4L * int64 i) (int src.[int (offset / 4L) + i])
let fill32 (dst: int64) (value: int) (count: int) =
    for i in 0 .. count - 1 do wr32 (dst + 4L * int64 i) value
let atomicOr64 (dst: int64) (mask: int64) = wr64 dst (rd64 dst ||| mask)

/// An overlay view at a raw address: on the host, an instance of the generated class (tools/hostbuild/gen).
let structAt<'T> (address: int64) : 'T =
    try System.Activator.CreateInstance(typeof<'T>, [| box address |]) :?> 'T
    with :? System.MissingMethodException ->
        raise (HostFault(sprintf "Raw.structAt<%s>: not a generated overlay class (is the type [<RawOverlay>]?)" typeof<'T>.Name))
/// The overlay's layout size in bytes (the generated class's static Size).
let overlaySizeOf<'T> () : int =
    match typeof<'T>.GetProperty("Size") with
    | null -> raise (HostFault(sprintf "Raw.overlaySizeOf<%s>: not a generated overlay class" typeof<'T>.Name))
    | p -> p.GetValue(null) :?> int
let objAddr (_: 'a) : int64 = unsupported "objAddr"
let ctxBase () : int64 = unsupported "ctxBase"
let callRaw0 (_: int64) : int64 = unsupported "callRaw0"
let callRaw1 (_: int64) (_: int64) : int64 = unsupported "callRaw1"
let processSwitch (_save: int64) (_load: int64) (_ctx: int64) : unit = unsupported "processSwitch"
let ctxRead64 (_: int) : int64 = unsupported "ctxRead64"
let ctxWrite64 (_: int) (_: int64) : unit = unsupported "ctxWrite64"
let procEntryAddr () : int64 = unsupported "procEntryAddr"
let rtHeapWindowInit (_: int64) (_: int64) (_: int64) (_: int64) (_: int64) (_: int64) : int64 = unsupported "rtHeapWindowInit"
let rtCopyGraph (_: int64) (_: int64) (_: int64) (_: int64) : int64 = unsupported "rtCopyGraph"
// rbt native-host runtime (os/raw.fs #if RBT; rt.fs/stubs.fs only, which the host replaces): not modelled
let closureEntryAddr () : int64 = unsupported "closureEntryAddr"
let closureThunkWrite (_dst: int64) (_record: int64) : unit = unsupported "closureThunkWrite"
let callRaw2 (_: int64) (_: int64) (_: int64) : int64 = unsupported "callRaw2"
let callRaw3 (_: int64) (_: int64) (_: int64) (_: int64) : int64 = unsupported "callRaw3"
let rootSet (_index: int64) (_: 'a) : unit = unsupported "rootSet"
let rootClear (_index: int64) : unit = unsupported "rootClear"
let rootGet<'a> (_index: int64) : 'a = unsupported "rootGet"
let cleanerAdd (_owner: 'a) (_cookie: int64) : int64 = unsupported "cleanerAdd"
let gcCollect () : int64 = unsupported "gcCollect"
let heapWindowInit (_start: int64) (_total: int64) (_permSrc: int64) (_permBytes: int64) (_cleanerCap: int64) (_roots: int64) : int64 =
    unsupported "heapWindowInit"
let copyGraph (_root: 'a) (_dstCtx: int64) (_slotSet: int64) : int64 = unsupported "copyGraph"
let heapEntrySlots (_f: 'a -> unit) : int64 = unsupported "heapEntrySlots"
let gcCollectRaw () : unit = unsupported "gcCollectRaw"

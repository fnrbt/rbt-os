[<AutoOpen>]
module ArchArm64Hw

// ============================================================================
// ARM64 Hardware Abstraction Layer: low-level CPU, barriers (DMB/DSB/ISB),
// Generic Timer counter (CNTVCT_EL0 / CNTFRQ_EL0), cache maintenance (DC CVAC/
// IVAC/CIVAC), Stage-1 3-level identity mapping, and multi-SoC serial console.
// Compile-time selected via os/files_desktop_arm64.txt (zero virtual dispatch).
// ============================================================================

open Raw

// Boot-info pointer from runtime context (ctx - 120) and HAL ops table at +0xE80.
let archBootInfoPtr () : int64 = ctxRead64 -120

let archHalOp (slot: int) : int64 =
    let bi = archBootInfoPtr ()
    if bi = 0L then 0L
    else
        let tbl = rd64 (bi + 0xE80L)
        if tbl = 0L then 0L else rd64 (tbl + int64 (slot * 8))

let archHalCall0 (slot: int) : int64 =
    let fn = archHalOp slot
    if fn = 0L then 0L else callRaw1 fn 0L

let archHalCall1 (slot: int) (a: int64) : int64 =
    let fn = archHalOp slot
    if fn = 0L then 0L else callRaw1 fn a

let archHalCall2 (slot: int) (a: int64) (b: int64) : int64 =
    let fn = archHalOp slot
    if fn = 0L then 0L else callRaw2 fn a b

let archHalCall3 (slot: int) (a: int64) (b: int64) (c: int64) : int64 =
    let fn = archHalOp slot
    if fn = 0L then 0L else callRaw3 fn a b c

// Initialize MPIDR_EL1 reader into os/addr.fs spinLapicId (called during early serialInit / archBootInit).
let archInitCpuIdOp () : unit =
    let mpidrOp = archHalOp 12
    if mpidrOp <> 0L then cpuIdOpInit mpidrOp

// ---- Compile-time compatibility shims for x86-only driver code paths -------
// Shared desktop drivers compile identically on both architectures; on ARM64
// no x86 I/O ports, legacy COM1, or x86 MSR/CR devices are present.
type IoPort = int<ioport>
let ioPortOf (raw: int) : IoPort = raw * 1<ioport>
let ioRd8 (_p: IoPort) (_off: int<regoff>) : int = 0
let ioRd16 (_p: IoPort) (_off: int<regoff>) : int = 0
let ioRd32 (_p: IoPort) (_off: int<regoff>) : int = 0
let ioWr8 (_p: IoPort) (_off: int<regoff>) (_v: int) : unit = ()
let ioWr16 (_p: IoPort) (_off: int<regoff>) (_v: int) : unit = ()
let ioWr32 (_p: IoPort) (_off: int<regoff>) (_v: int) : unit = ()

let uartConsole : IoPort = ioPortOf 0
let uartLsr = 5<regoff>
let uartThr = 0<regoff>
let uartIer = 1<regoff>
let uartFcr = 2<regoff>
let uartLcr = 3<regoff>
let uartMcr = 4<regoff>
let uartDll = 0<regoff>
let uartDlm = 1<regoff>
let uartInitOn (_port: IoPort) : unit = ()

let cpuAmdP0Frequency () : int<mhz> = 0<mhz>
let cpuAmdTscAtP0 () : bool = false

let hwReadCr0 () : int64 = 0L
let hwWriteCr0 (_v: int64) : unit = ()
let hwReadCr3 () : int64 = archHalCall0 16
let hwReadCr4 () : int64 = 0L
let hwWriteCr4 (_v: int64) : unit = ()
[<RcAttrs.PerProc>]
let mutable private arm64GuestFsBase = 0L
[<RcAttrs.PerProc>]
let mutable private arm64GuestGsBase = 0L

let hwReadMsr (msr: int) : int64 =
    if msr = 0xC0000080 then 0xD01L // IA32_EFER: SCE | LME | LMA | NXE (x86_64 guest emulation)
    elif msr = 0xC0000100 then arm64GuestFsBase
    elif msr = 0xC0000102 then arm64GuestGsBase
    else 0L

let hwWriteMsr (msr: int) (v: int64) : unit =
    if msr = 0xC0000100 then arm64GuestFsBase <- v
    elif msr = 0xC0000102 then arm64GuestGsBase <- v
let hwEnableInterrupts () : unit = archHalCall0 3 |> ignore
let hwLoadIdtr (_descriptor: KPtr) : unit = ()

// ---- Portable Compile-Time HAL Contract: ArchHw ----------------------------
module ArchHw =

    [<Literal>]
    let isArm64 = true

    let mutable private cachedFreqHz = 0L

    // Hardware CPU ID (MPIDR_EL1 Aff0 on ARM64)
    [<NoPreempt>]
    let hwCpuId () : int = spinLapicId ()

    // Current stack pointer & segment/GS helpers
    let readSp () : KPtr = kptrOf (archHalCall0 33)
    let readCs () : int = 0
    [<NoAlloc>]
    let swapgs () : unit = ()

    // MMU root & control register hooks (TTBR0_EL1 on ARM64)
    let readRoot () : int64 = archHalCall0 16
    let writeRoot (v: int64) : unit = archHalCall1 17 v |> ignore
    let readCr0Reg () : int64 = 0L
    let writeCr0Reg (_v: int64) : unit = ()
    let readCr4Reg () : int64 = 0L
    let writeCr4Reg (_v: int64) : unit = ()
    let wbinvd () : unit = ()
    let tlbFlushAllLow () : unit = archHalCall0 19 |> ignore

    // Stage-1 3-level (39-bit VA) ARMv8 identity page-table helpers for dynamic BARs and exec stubs.
    let private descAddrMask = 0x0000FFFFFFFFF000L
    let private descDeviceL3 = 0x0060000000000607L   // AttrIndx=1 (Device-nGnRnE), OSH, RW, AF, UXN, PXN, Page
    let private descNormalWbL3 = 0x0060000000000703L // AttrIndx=0 (Normal WBWA), ISH, RW, AF, UXN, PXN, Page
    let private descPxnBit : int64 = 1L <<< 53

    let private allocTablePage () : int64 =
        let pa = archHalCall1 24 1L
        if pa <> 0L then
            let mutable off = 0L
            while off < 4096L do
                wr64 (pa + off) 0L
                off <- off + 8L
        pa

    let private ensureTable (slotAddr: int64) : int64 =
        let e = rd64 slotAddr
        if (e &&& 3L) = 3L then e &&& descAddrMask
        elif e <> 0L then 0L
        else
            let t = allocTablePage ()
            if t <> 0L then wr64 slotAddr (t ||| 3L)
            t

    let private splitL2Block (l2Slot: int64) : int64 =
        let e = rd64 l2Slot
        if (e &&& 3L) = 3L then e &&& descAddrMask
        elif (e &&& 3L) <> 1L then 0L
        else
            let l3 = allocTablePage ()
            if l3 = 0L then 0L
            else
                let basePa = e &&& 0x0000FFFFFFE00000L
                let attrs = (e &&& ~~~0x0000FFFFFFFFFFFFL) ||| (e &&& 0xFFCL) ||| 3L
                let mutable i = 0
                while i < 512 do
                    wr64 (l3 + int64 (i * 8)) ((basePa + int64 i * 4096L) ||| attrs)
                    i <- i + 1
                archHalCall0 7 |> ignore // DSB SY
                wr64 l2Slot (l3 ||| 3L)
                archHalCall0 7 |> ignore
                l3

    let mapIdentity4kArch (a: PAddr) (wb: bool) : int =
        let phys = int64 a &&& ~~~4095L
        if phys <= 0L || phys >= 0x8000000000L then 0
        else
            let l1 = readRoot () &&& descAddrMask
            if l1 = 0L then 0
            else
                let i1 = int ((phys >>> 30) &&& 0x1FFL)
                let i2 = int ((phys >>> 21) &&& 0x1FFL)
                let i3 = int ((phys >>> 12) &&& 0x1FFL)
                let l2 = ensureTable (l1 + int64 (i1 * 8))
                if l2 = 0L then 0
                else
                    let l2Slot = l2 + int64 (i2 * 8)
                    let e2 = rd64 l2Slot
                    if (e2 &&& 3L) = 1L then
                        // Already mapped by a 2 MiB block; verify matching identity PA.
                        if (e2 &&& 0x0000FFFFFFE00000L) = (phys &&& 0x0000FFFFFFE00000L) then 1 else 0
                    else
                        let l3 = ensureTable l2Slot
                        if l3 = 0L then 0
                        else
                            let l3Slot = l3 + int64 (i3 * 8)
                            let cur = rd64 l3Slot
                            if (cur &&& 3L) = 3L then
                                if (cur &&& descAddrMask) = phys then 1 else 0
                            else
                                let flags = if wb then descNormalWbL3 else descDeviceL3
                                wr64 l3Slot (phys ||| flags)
                                archHalCall0 7 |> ignore
                                1

    /// Clear PXN on [baseAddr, baseAddr + bytes) so EL1 can execute stub arena thunks.
    let makeRangeExecArch (baseAddr: KPtr) (bytes: int) : unit =
        let l1 = readRoot () &&& descAddrMask
        let first = int64 baseAddr &&& ~~~4095L
        let last = (int64 baseAddr + int64 bytes + 4095L) &&& ~~~4095L
        if l1 <> 0L && first > 0L && last <= 0x8000000000L then
            let mutable va = first
            while va < last do
                let i1 = int ((va >>> 30) &&& 0x1FFL)
                let i2 = int ((va >>> 21) &&& 0x1FFL)
                let i3 = int ((va >>> 12) &&& 0x1FFL)
                let e1 = rd64 (l1 + int64 (i1 * 8))
                if (e1 &&& 3L) = 3L then
                    let l2 = e1 &&& descAddrMask
                    let l2Slot = l2 + int64 (i2 * 8)
                    let l3 = splitL2Block l2Slot
                    if l3 <> 0L then
                        let l3Slot = l3 + int64 (i3 * 8)
                        let e3 = rd64 l3Slot
                        if (e3 &&& 3L) = 3L then
                            wr64 l3Slot (e3 &&& ~~~descPxnBit)
                va <- va + 4096L
            archHalCall0 19 |> ignore // TLBI VMALLE1IS
            archHalCall1 31 first |> ignore // IC sync

    // Memory & instruction barriers (DMB SY via Raw.mfence, DSB SY & ISB via HAL)
    let dmb () : unit = mfence ()
    let dsb () : unit =
        if archHalOp 7 <> 0L then archHalCall0 7 |> ignore
        else mfence ()
    let isb () : unit =
        if archHalOp 8 <> 0L then archHalCall0 8 |> ignore
        else mfence ()
    let dmaWmb () : unit = mfence ()
    let dmaRmb () : unit = mfence ()

    // CPU spin/idle hints (YIELD via Raw.pause, WFI via HAL)
    let cpuPause () : unit = pause ()
    let cpuHalt () : unit = archHalCall0 6 |> ignore

    // Local IRQ mask control (DAIF.I)
    let irqDisable () : unit = archHalCall0 2 |> ignore
    let irqEnable () : unit = archHalCall0 3 |> ignore

    // Monotonic hardware counter (CNTVCT_EL0 / CNTFRQ_EL0)
    let rdCounter () : int64 =
        if archHalOp 0 <> 0L then archHalCall0 0
        else
            let bi = archBootInfoPtr ()
            if bi <> 0L then rd64 (bi + 0xE20L) else 0L

    let setCounterFreqHz (hz: int64) : unit =
        if hz > 0L then cachedFreqHz <- hz

    let counterFreqHz () : int64 =
        if cachedFreqHz > 0L then cachedFreqHz
        elif archHalOp 1 <> 0L then
            let f = archHalCall0 1
            if f > 0L then cachedFreqHz <- f
            f
        else
            let bi = archBootInfoPtr ()
            if bi <> 0L then rd64 (bi + 0xE10L) else 0L

    // Cache maintenance (DC CVAC / DC IVAC / DC CIVAC; 64-byte line)
    [<Literal>]
    let cacheLineBytes = 64
    let cacheClean (k: KPtr) : unit =
        if archHalOp 9 <> 0L then archHalCall1 9 (int64 k) |> ignore
        else mfence ()
    let cacheCleanOpt (k: KPtr) : unit = cacheClean k
    let cacheInvalidate (k: KPtr) : unit =
        if archHalOp 10 <> 0L then archHalCall1 10 (int64 k) |> ignore
        else mfence ()
    let cacheCleanInvalidate (k: KPtr) : unit =
        if archHalOp 11 <> 0L then archHalCall1 11 (int64 k) |> ignore
        else mfence ()

    let icacheSyncRange (baseAddr: int64) (len: int64) : unit =
        if len > 0L && archHalOp 42 <> 0L then archHalCall2 42 baseAddr len |> ignore

    // Early serial debug console (PL011 / Apple S5L / QCOM GENI / DW-APB 8250)
    let private consoleKind () : uint64 =
        let bi = archBootInfoPtr ()
        if bi = 0L then 1UL
        else
            let k = uint64 (rd64 (bi + 0xD00L))
            if k <> 0UL then k else 1UL

    let private consoleBase () : uint64 =
        let bi = archBootInfoPtr ()
        if bi = 0L then 0UL
        else
            let b = uint64 (rd64 (bi + 0xD08L))
            if b <> 0UL then b else uint64 (rd64 (bi + 8L))

    let serialInit () : unit =
        archInitCpuIdOp ()
        let b = consoleBase ()
        if b <> 0UL then ArmHal.consoleInit (consoleKind ()) b |> ignore

    let serialTxReady () : bool =
        let b = consoleBase ()
        if b = 0UL then false
        else
            let k = consoleKind ()
            if k = 1UL then (rd32 (int64 b + 0x18L) &&& 0x20) = 0
            else true

    let serialTxEmpty () : bool =
        let b = consoleBase ()
        if b = 0UL then true
        else
            let k = consoleKind ()
            if k = 1UL then (rd32 (int64 b + 0x18L) &&& 0x08) = 0
            else true

    let putCh (c: int) : unit =
        let b = consoleBase ()
        if b <> 0UL then
            ArmHal.consolePutByte (consoleKind ()) b (byte (c &&& 0xFF)) |> ignore

    [<NoAlloc>]
    let panicPutByte (c: int) : unit =
        let b = consoleBase ()
        if b <> 0UL then
            ArmHal.consolePutByte (consoleKind ()) b (byte (c &&& 0xFF)) |> ignore

    let ioDelay () : unit =
        dsb ()
        pause ()

[<AutoOpen>]
module ArchX64Hw

// ============================================================================
// x86_64 Hardware Abstraction Layer: low-level CPU, barriers, counter, cache,
// early serial console, and x86-specific port/CR/MSR accessors.
// Compile-time selected via os/files.txt (zero virtual dispatch overhead).
// ============================================================================

open Raw

// ---- x86-specific I/O ports & privileged CPU accessors ---------------------
type IoPort = int<ioport>
let ioPortOf (raw: int) : IoPort = raw * 1<ioport>
let ioRd8 (p: IoPort) (off: int<regoff>) : int = in8 (int p + int off)
let ioRd16 (p: IoPort) (off: int<regoff>) : int = in16 (int p + int off)
let ioRd32 (p: IoPort) (off: int<regoff>) : int = in32 (int p + int off)
let ioWr8 (p: IoPort) (off: int<regoff>) (v: int) = out8 (int p + int off) v
let ioWr16 (p: IoPort) (off: int<regoff>) (v: int) = out16 (int p + int off) v
let ioWr32 (p: IoPort) (off: int<regoff>) (v: int) = out32 (int p + int off) v

// COM1 16550 UART constants & port-based init (exposed for legacy x86_64 callers).
let uartConsole : IoPort = ioPortOf 0x3F8
let uartLsr = 5<regoff>
let uartThr = 0<regoff>
let uartIer = 1<regoff>
let uartFcr = 2<regoff>
let uartLcr = 3<regoff>
let uartMcr = 4<regoff>
let uartDll = 0<regoff>
let uartDlm = 1<regoff>

let uartInitOn (port: IoPort) =
    ioWr8 port uartIer 0x00
    ioWr8 port uartLcr 0x80
    ioWr8 port uartDll 0x01
    ioWr8 port uartDlm 0x00
    ioWr8 port uartLcr 0x03
    ioWr8 port uartFcr 0xC7
    ioWr8 port uartMcr 0x03

/// AMD family 17h/19h P0 core frequency. Call only on hardware advertising HwPstate.
let cpuAmdP0Frequency () : int<mhz> =
    let p0 = rdmsr (sx32 0xC0010064L)
    let dfs = int ((p0 >>> 8) &&& 0x3FL)
    if (p0 &&& (1L <<< 63)) = 0L || dfs = 0 then 0<mhz>
    else 200<mhz> * int (p0 &&& 0xFFL) / dfs

/// AMD HWCR.TscFreqSel: the invariant TSC uses the P0 rate. Not a calibration source.
let cpuAmdTscAtP0 () : bool =
    rdmsr (sx32 0xC0010015L) &&& (1L <<< 24) <> 0L

// Privileged x86_64 CPU state for AP bring-up and virtualization.
let hwReadCr0 () = readCr0 ()
let hwWriteCr0 v = writeCr0 v
let hwReadCr3 () = readCr3 ()
let hwReadCr4 () = readCr4 ()
let hwWriteCr4 v = writeCr4 v
let hwReadMsr msr = rdmsr msr
let hwWriteMsr msr v = wrmsr msr v
let hwEnableInterrupts () = sti ()
let hwLoadIdtr (descriptor: KPtr) = lidt (int64 descriptor)

// ---- Portable Compile-Time HAL Contract: ArchHw ----------------------------
module ArchHw =

    [<Literal>]
    let isArm64 = false

    let mutable private tscFreqHz = 0L

    // Hardware CPU ID (xAPIC ID on x86_64)
    [<NoPreempt>]
    let hwCpuId () : int = spinLapicId ()

    // Current stack pointer & segment/GS helpers
    let readSp () : KPtr = kptrOf (cpuReadRsp ())
    let readCs () : int = cpuReadCS ()
    [<NoAlloc>]
    let swapgs () : unit = cpuSwapgs ()

    // Privileged MMU register accessors (x86_64 CR0/CR3/CR4/WBINVD)
    let readRoot () : int64 = readCr3 ()
    let writeRoot (v: int64) : unit = writeCr3 v
    let readCr0Reg () : int64 = readCr0 ()
    let writeCr0Reg (v: int64) : unit = writeCr0 v
    let readCr4Reg () : int64 = readCr4 ()
    let writeCr4Reg (v: int64) : unit = writeCr4 v
    let wbinvd () : unit = Raw.wbinvd ()
    let tlbFlushAllLow () : unit = writeCr3 (readCr3 ())

    // ARM64-only 3-level identity map hooks (unused on x86_64)
    let mapIdentity4kArch (_a: PAddr) (_wb: bool) : int = 0
    let makeRangeExecArch (_baseAddr: KPtr) (_bytes: int) : unit = ()

    // Memory & instruction barriers
    let dmb () : unit = mfence ()
    let dsb () : unit = mfence ()
    let isb () : unit = mfence ()
    let dmaWmb () : unit = sfence ()
    let dmaRmb () : unit = mfence ()

    // CPU spin/idle hints
    let cpuPause () : unit = pause ()
    let cpuHalt () : unit = hlt ()

    // Local IRQ mask control (save/restore lives in ArchIrq after stubs.fs)
    let irqDisable () : unit = cli ()
    let irqEnable () : unit = sti ()

    // Monotonic hardware counter (TSC on x86_64, CNTVCT_EL0 on ARM64)
    let rdCounter () : int64 = rdtsc ()
    let setCounterFreqHz (hz: int64) : unit =
        if hz > 0L then tscFreqHz <- hz
    let counterFreqHz () : int64 = tscFreqHz

    // Cache maintenance (coherent DMA on x86_64, explicit CLFLUSH for WC/MMIO)
    [<Literal>]
    let cacheLineBytes = 64
    let cacheClean (k: KPtr) : unit = clflush (int64 k)
    let cacheCleanOpt (k: KPtr) : unit = clflushopt (int64 k)
    let cacheInvalidate (k: KPtr) : unit = clflush (int64 k)
    let cacheCleanInvalidate (k: KPtr) : unit = clflush (int64 k)

    // Early serial debug console (COM1 16550 on x86_64)
    let serialInit () : unit =
        out8 0x3F9 0x00 // IER: disable interrupts
        out8 0x3FB 0x80 // LCR: enable DLAB
        out8 0x3F8 0x01 // DLL: 115200 baud
        out8 0x3F9 0x00 // DLM
        out8 0x3FB 0x03 // LCR: 8N1
        out8 0x3FA 0xC7 // FCR: enable & clear FIFO
        out8 0x3FC 0x03 // MCR: RTS/DSR

    let serialTxReady () : bool = (in8 0x3FD &&& 0x20) <> 0
    let serialTxEmpty () : bool = (in8 0x3FD &&& 0x40) <> 0
    let putCh (c: int) : unit = out8 0x3F8 c

    [<NoAlloc>]
    let panicPutByte (c: int) : unit =
        let mutable spins = 100000
        while spins > 0 && (in8 0x3FD &&& 0x20) = 0 do spins <- spins - 1
        out8 0x3F8 c

    // Legacy bus settle delay (port 0x80 POST read on x86_64; DSB/pause on ARM64)
    let ioDelay () : unit = in8 0x80 |> ignore

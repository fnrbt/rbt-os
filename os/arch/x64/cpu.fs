module ArchCpu

// ============================================================================
// x86_64 CPU HAL: LAPIC CPU ID, CPUID identity, GS_BASE per-CPU scratch,
// context switching, and INIT-SIPI-SIPI secondary CPU wake.
// ============================================================================

open Raw

let cpuId () : int = rtLapicId ()

let cpuInfo () : struct (string * int) = CpuInfo.bootCpuIdentity ()

let readPerCpu () : int64 = rdmsr (sx32 0xC0000101L)

let writePerCpu (v: int64) : unit = wrmsr (sx32 0xC0000101L) v

let ctxSwitch (saveArea: KPtr) (loadArea: KPtr) (newCtx: KPtr) : unit =
    processSwitch (int64 saveArea) (int64 loadArea) (int64 newCtx)

[<Literal>]
let userTrapFrameSize = 256

/// Wake a secondary CPU via LAPIC INIT + SIPI to `entryPhys` (4 KiB aligned < 1 MiB).
let wakeSecondaryCpu (targetApicId: int) (entryPhys: PAddr) (_arg: int64) : bool =
    let vec = int ((int64 entryPhys >>> 12) &&& 0xFFL)
    if targetApicId < 0 || targetApicId >= 255 then false
    else
        wr32 0xFEE00310L (targetApicId <<< 24)
        wr32 0xFEE00300L 0x00004500 // INIT assert
        spinUs 10000L<us>
        wr32 0xFEE00310L (targetApicId <<< 24)
        wr32 0xFEE00300L (0x00004600 ||| vec) // SIPI 1
        spinUs 200L<us>
        wr32 0xFEE00310L (targetApicId <<< 24)
        wr32 0xFEE00300L (0x00004600 ||| vec) // SIPI 2
        true

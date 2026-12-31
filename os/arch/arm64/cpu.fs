module ArchCpu

// ============================================================================
// ARM64 CPU HAL: MPIDR_EL1 CPU ID, MIDR_EL1 identity, TPIDR_EL1 per-CPU
// scratch, context switching (Raw.processSwitch), and PSCI CPU_ON SMP wake.
// ============================================================================

open Raw

let cpuId () : int =
    int (archHalCall0 12 &&& 0xFFL)

let cpuInfo () : struct (string * int) =
    let midr = archHalCall0 13
    let impl = int ((midr >>> 24) &&& 0xFFL)
    let vendor =
        match impl with
        | 0x61 -> "AppleSilicon"
        | 0x41 -> "ARM"
        | 0x51 -> "Qualcomm"
        | 0x4E -> "NVIDIA"
        | _ -> "AArch64"
    struct (vendor, int (midr &&& 0xFFFFFFL))

let readPerCpu () : int64 = archHalCall0 14

let writePerCpu (v: int64) : unit = archHalCall1 15 v |> ignore

let ctxSwitch (saveArea: KPtr) (loadArea: KPtr) (newCtx: KPtr) : unit =
    processSwitch (int64 saveArea) (int64 loadArea) (int64 newCtx)

[<Literal>]
let userTrapFrameSize = 816

/// Wake a secondary ARM64 CPU via PSCI CPU_ON (0xC4000003).
let wakeSecondaryCpu (targetMpidr: int) (entryPhys: PAddr) (arg: int64) : bool =
    archHalCall3 23 (int64 targetMpidr) (int64 entryPhys) arg <> 0L

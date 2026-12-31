module ArchPci

// ============================================================================
// ARM64 PCIe Configuration Space HAL: pure ECAM MMIO (QEMU virt
// pci-host-ecam-generic + Apple Silicon PCIe root complex).
// Compile-time selected via os/files_arm64.txt (zero virtual dispatch overhead).
// ============================================================================

open Raw

let mutable private ecamMmio : MmioBase = mmioOf 0L
let mutable private ecamMaxBus : int = 0
let mutable private cfgLock : SpinLock = kptrNull

let hasEcam () : bool = ecamMmio <> mmioOf 0L
let ecamBase () : MmioBase = ecamMmio
let ecamBusEnd () : int = ecamMaxBus

let setEcam (basePhys: PAddr) (busEnd: int) : unit =
    ecamMmio <- mmioOf (int64 (kvaOfPaddr basePhys))
    ecamMaxBus <- busEnd

let setConfigLock (l: SpinLock) : unit =
    cfgLock <- l

let private ecamAddr (bus: int) (dev: int) (fn: int) (off: int<regoff>) : int64 =
    int64 ecamMmio + int64 (((bus &&& 255) <<< 20) ||| ((dev &&& 31) <<< 15) ||| ((fn &&& 7) <<< 12) ||| (int off &&& 0xFFC))

let cfgRd32 (bus: int) (dev: int) (fn: int) (off: int<regoff>) : int =
    if hasEcam () && bus >= 0 && bus <= ecamMaxBus then
        rd32 (ecamAddr bus dev fn off)
    else -1

let cfgWr32 (bus: int) (dev: int) (fn: int) (off: int<regoff>) (v: int) : unit =
    if hasEcam () && bus >= 0 && bus <= ecamMaxBus then
        wr32 (ecamAddr bus dev fn off) v

let cfgWr16 (bus: int) (dev: int) (fn: int) (off: int<regoff>) (v: int) : unit =
    if hasEcam () && bus >= 0 && bus <= ecamMaxBus then
        let lane = int off &&& 2
        wr16 (ecamAddr bus dev fn off + int64 lane) (v &&& 0xFFFF)

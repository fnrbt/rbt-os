module ArchPci

// ============================================================================
// x86_64 PCI Configuration Space HAL: ACPI MCFG ECAM MMIO when configured,
// falling back to legacy 0xCF8/0xCFC I/O ports for the first 256 bytes.
// Compile-time selected via os/files.txt (zero virtual dispatch overhead).
// ============================================================================

open Raw

let mutable private ecamMmio : MmioBase = mmioOf 0L
let mutable private ecamMaxBus : int = 0
let mutable private cf8Lock : SpinLock = kptrNull

let hasEcam () : bool = ecamMmio <> mmioOf 0L
let ecamBase () : MmioBase = ecamMmio
let ecamBusEnd () : int = ecamMaxBus

let setEcam (basePhys: PAddr) (busEnd: int) : unit =
    ecamMmio <- mmioOf (int64 (kvaOfPaddr basePhys))
    ecamMaxBus <- busEnd

let setConfigLock (l: SpinLock) : unit =
    cf8Lock <- l

let private ecamOff (bus: int) (dev: int) (fn: int) (off: int<regoff>) : int64 =
    int64 ecamMmio + int64 (((bus &&& 255) <<< 20) ||| ((dev &&& 31) <<< 15) ||| ((fn &&& 7) <<< 12) ||| (int off &&& 0xFFC))

let private cf8Addr (bus: int) (dev: int) (fn: int) (off: int<regoff>) : int =
    sx32 (2147483648L ||| (int64 (bus &&& 255) <<< 16) ||| (int64 (dev &&& 31) <<< 11) ||| (int64 (fn &&& 7) <<< 8) ||| int64 (int off &&& 0xFC))

let cfgRd32 (bus: int) (dev: int) (fn: int) (off: int<regoff>) : int =
    if hasEcam () && bus <= ecamMaxBus then
        rd32 (ecamOff bus dev fn off)
    elif int off >= 256 then -1
    else
        let l = cf8Lock
        if not (kIsNull l) then spinLockK l
        out32 0xCF8 (cf8Addr bus dev fn off)
        let v = in32 0xCFC
        if not (kIsNull l) then spinUnlockK l
        v

let cfgWr32 (bus: int) (dev: int) (fn: int) (off: int<regoff>) (v: int) : unit =
    if hasEcam () && bus <= ecamMaxBus then
        wr32 (ecamOff bus dev fn off) v
    elif int off < 256 then
        let l = cf8Lock
        if not (kIsNull l) then spinLockK l
        out32 0xCF8 (cf8Addr bus dev fn off)
        out32 0xCFC v
        if not (kIsNull l) then spinUnlockK l

let cfgWr16 (bus: int) (dev: int) (fn: int) (off: int<regoff>) (v: int) : unit =
    let lane = int off &&& 2
    let value = v &&& 0xFFFF
    if hasEcam () && bus <= ecamMaxBus then
        wr16 (ecamOff bus dev fn off + int64 lane) value
    elif int off < 256 then
        let l = cf8Lock
        if not (kIsNull l) then spinLockK l
        out32 0xCF8 (cf8Addr bus dev fn off)
        out16 (0xCFC + lane) value
        if not (kIsNull l) then spinUnlockK l

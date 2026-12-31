module Rbt.Drivers.Nvidia.Regs

// =============================================================================
// RBT-OS Bare-Metal NVIDIA Register Map & Architecture Detection (GSP-only)
// =============================================================================
// Pure freestanding F# (zero BCL deps, compiles on `.NET 10` & `rbtc --kernel`).
// Covers Turing (TU10x) -> Ampere (GA10x) -> Ada (AD10x) -> Blackwell (GB20x,
// including 0x2B85 RTX 5090).

let [<Literal>] PciVendorNvidia = 0x10DE

type NvArch =
    | ArchUnknown   = 0
    | ArchTuring    = 1  // TU10x / TU11x (SM75, PMC_BOOT_42 arch 0x16)
    | ArchAmpere    = 2  // GA10x         (SM80/86, PMC_BOOT_42 arch 0x17)
    | ArchAda       = 3  // AD10x         (SM89, PMC_BOOT_42 arch 0x19)
    | ArchBlackwell = 4  // GB20x         (SM120, PMC_BOOT_42 arch 0x1B)

// Exact BAR0 MMIO register offsets (Open GPU Kernel Modules / Nouveau)
module Offset =
    // PMC — Master Control & Identification
    let [<Literal>] PmcBoot0   = 0x000000
    let [<Literal>] PmcIntr0   = 0x000100
    let [<Literal>] PmcIntrEn0 = 0x000140
    let [<Literal>] PmcEnable  = 0x000200
    let [<Literal>] PmcBoot42  = 0x000A00

    // PBUS — BAR1/BAR2 Instance Block Bindings
    let [<Literal>] PbusBar1Block = 0x001704
    let [<Literal>] PbusBar2Block = 0x001714

    // PFB / HUBMMU — VRAM Sizing, WPR2, Fault Buffer, & TLB Invalidation
    let [<Literal>] PfbMmuTlbInvPdb     = 0x100CB8
    let [<Literal>] PfbMmuTlbInv        = 0x100CBC
    let [<Literal>] PfbLocalMemRange    = 0x100CE0
    let [<Literal>] PfbMmuPageFaultCtrl = 0x100CF8
    let [<Literal>] PfbMmuFaultBufGet0  = 0x100E2C
    let [<Literal>] PfbMmuFaultBufPut0  = 0x100E30
    let [<Literal>] PfbWpr2AddrLo       = 0x1FA824
    let [<Literal>] PfbWpr2AddrHi       = 0x1FA828

    // PGSP — GPU System Processor (Falcon + RISC-V Core)
    let [<Literal>] PgspBase            = 0x110000
    let [<Literal>] PgspFalconIrqStat   = 0x110008
    let [<Literal>] PgspFalconMailbox0  = 0x110040
    let [<Literal>] PgspFalconMailbox1  = 0x110044
    let [<Literal>] PgspFalconHwCfg2    = 0x1100F4
    let [<Literal>] PgspFalconCpuCtl    = 0x110100
    let [<Literal>] PgspQueueHead0      = 0x110C00
    let [<Literal>] PgspQueueTail0      = 0x110C04
    let [<Literal>] PgspQueueHead1      = 0x110C08
    let [<Literal>] PgspQueueTail1      = 0x110C0C
    let [<Literal>] PgspRiscvCpuCtl     = 0x111388
    let [<Literal>] PgspRiscvBrRetCode  = 0x11165C
    let [<Literal>] PgspRiscvBcrCtrl    = 0x111668

    // Usermode Channel Doorbell (Turing+ BAR0 + 0x810000)
    let [<Literal>] UsermodeBase                 = 0x810000
    let [<Literal>] UsermodeNotifyChannelPending = 0x810090

// Hardware constants
module Bits =
    let [<Literal>] PmcBoot42ArchShift = 24
    let [<Literal>] PmcBoot42ArchMask  = 0x1Fu
    let [<Literal>] PmcBoot42ImplShift = 20
    let [<Literal>] PmcBoot42ImplMask  = 0x0Fu
    let [<Literal>] PmcArchTuring          = 0x16u
    let [<Literal>] PmcArchAmpere          = 0x17u
    let [<Literal>] PmcArchHopper          = 0x18u
    let [<Literal>] PmcArchAda             = 0x19u
    let [<Literal>] PmcArchBlackwellGb100  = 0x1Au
    let [<Literal>] PmcArchBlackwell       = 0x1Bu

    // RISC-V CPUCTL / BCR flags
    let [<Literal>] RiscvCpuCtlActiveStat = 0x00000080u
    let [<Literal>] RiscvCpuCtlStartCpu   = 0x00000001u
    let [<Literal>] RiscvBcrValid         = 0x00000001u
    let [<Literal>] RiscvBcrCoreRiscv     = 0x00000010u

    // MMU TLB Invalidate trigger (ALL_VA | TRIGGER | SYS_MEMBAR)
    let [<Literal>] TlbInvTriggerAllVa    = 0x00000001u ||| (1u <<< 4) ||| (1u <<< 6)

    // Minimum valid BAR sizes
    let [<Literal>] MinBar0Bytes = 0x01000000UL // 16 MiB MMIO
    let [<Literal>] MinBar1Bytes = 0x10000000UL // 256 MiB VRAM aperture

/// PCI device descriptor entry for known GSP-capable GPUs.
[<Struct>]
type NvPciDeviceInfo = {
    DeviceId: int
    Arch: NvArch
    SmVersion: int
    ChipCode: int     // e.g. 0x162 (TU102), 0x172 (GA102), 0x192 (AD102), 0x1B2 (GB202)
    ComputeClass: uint32
    ThreeDClass: uint32
    DmaCopyClass: uint32
    ChannelClass: uint32
}

/// Known PCI device table (Turing -> Ampere -> Ada -> Blackwell, incl. 0x2B85 RTX 5090).
/// Class IDs grounded against NVIDIA 595.71.05 kernel headers (clc46f..clca6f, clc5b5..clcab5, uvm_hal.c).
let knownDevices : NvPciDeviceInfo[] =
    [| // Turing (SM75): TURING_CHANNEL_GPFIFO_A (0xC46F), TURING_DMA_COPY_A (0xC5B5)
       { DeviceId = 0x1E04; Arch = NvArch.ArchTuring; SmVersion = 75; ChipCode = 0x162
         ComputeClass = 0xC5C0u; ThreeDClass = 0xC597u; DmaCopyClass = 0xC5B5u; ChannelClass = 0xC46Fu }
       { DeviceId = 0x1E84; Arch = NvArch.ArchTuring; SmVersion = 75; ChipCode = 0x164
         ComputeClass = 0xC5C0u; ThreeDClass = 0xC597u; DmaCopyClass = 0xC5B5u; ChannelClass = 0xC46Fu }
       { DeviceId = 0x1F08; Arch = NvArch.ArchTuring; SmVersion = 75; ChipCode = 0x166
         ComputeClass = 0xC5C0u; ThreeDClass = 0xC597u; DmaCopyClass = 0xC5B5u; ChannelClass = 0xC46Fu }
       // Ampere (SM80/86): AMPERE_CHANNEL_GPFIFO_A (0xC56F), AMPERE_DMA_COPY_A/B (0xC6B5/0xC7B5)
       { DeviceId = 0x20B0; Arch = NvArch.ArchAmpere; SmVersion = 80; ChipCode = 0x170
         ComputeClass = 0xC6C0u; ThreeDClass = 0xC697u; DmaCopyClass = 0xC6B5u; ChannelClass = 0xC56Fu }
       { DeviceId = 0x2204; Arch = NvArch.ArchAmpere; SmVersion = 86; ChipCode = 0x172
         ComputeClass = 0xC7C0u; ThreeDClass = 0xC797u; DmaCopyClass = 0xC7B5u; ChannelClass = 0xC56Fu }
       { DeviceId = 0x2206; Arch = NvArch.ArchAmpere; SmVersion = 86; ChipCode = 0x172
         ComputeClass = 0xC7C0u; ThreeDClass = 0xC797u; DmaCopyClass = 0xC7B5u; ChannelClass = 0xC56Fu }
       { DeviceId = 0x2484; Arch = NvArch.ArchAmpere; SmVersion = 86; ChipCode = 0x174
         ComputeClass = 0xC7C0u; ThreeDClass = 0xC797u; DmaCopyClass = 0xC7B5u; ChannelClass = 0xC56Fu }
       // Ada Lovelace (SM89): reuses AMPERE_CHANNEL_GPFIFO_A (0xC56F) & AMPERE_DMA_COPY_B (0xC7B5)
       { DeviceId = 0x2684; Arch = NvArch.ArchAda; SmVersion = 89; ChipCode = 0x192
         ComputeClass = 0xC9C0u; ThreeDClass = 0xC997u; DmaCopyClass = 0xC7B5u; ChannelClass = 0xC56Fu }
       { DeviceId = 0x2704; Arch = NvArch.ArchAda; SmVersion = 89; ChipCode = 0x193
         ComputeClass = 0xC9C0u; ThreeDClass = 0xC997u; DmaCopyClass = 0xC7B5u; ChannelClass = 0xC56Fu }
       { DeviceId = 0x2782; Arch = NvArch.ArchAda; SmVersion = 89; ChipCode = 0x194
         ComputeClass = 0xC9C0u; ThreeDClass = 0xC997u; DmaCopyClass = 0xC7B5u; ChannelClass = 0xC56Fu }
       // Blackwell GB20x (SM120 — GB202 RTX 5090 = 0x2B85):
       // BLACKWELL_CHANNEL_GPFIFO_B (0xCA6F, __gb202_clca6f_h__), BLACKWELL_DMA_COPY_B (0xCAB5, clcab5.h)
       { DeviceId = 0x2B85; Arch = NvArch.ArchBlackwell; SmVersion = 120; ChipCode = 0x1B2
         ComputeClass = 0xCBC0u; ThreeDClass = 0xCB97u; DmaCopyClass = 0xCAB5u; ChannelClass = 0xCA6Fu }
       { DeviceId = 0x2C02; Arch = NvArch.ArchBlackwell; SmVersion = 120; ChipCode = 0x1B3
         ComputeClass = 0xCBC0u; ThreeDClass = 0xCB97u; DmaCopyClass = 0xCAB5u; ChannelClass = 0xCA6Fu }
       { DeviceId = 0x2C05; Arch = NvArch.ArchBlackwell; SmVersion = 120; ChipCode = 0x1B3
         ComputeClass = 0xCBC0u; ThreeDClass = 0xCB97u; DmaCopyClass = 0xCAB5u; ChannelClass = 0xCA6Fu } |]

let tryLookupPciDevice (vendorId: int) (deviceId: int) : NvPciDeviceInfo voption =
    if vendorId <> PciVendorNvidia then ValueNone
    else
        let mutable found = ValueNone
        let mutable i = 0
        while found.IsNone && i < knownDevices.Length do
            if knownDevices.[i].DeviceId = deviceId then
                found <- ValueSome knownDevices.[i]
            i <- i + 1
        found

/// Decode GPU architecture from NV_PMC_BOOT_42 register value.
let decodeArchFromBoot42 (boot42: uint32) : NvArch * int =
    let archCode = (boot42 >>> Bits.PmcBoot42ArchShift) &&& Bits.PmcBoot42ArchMask
    let implCode = (boot42 >>> Bits.PmcBoot42ImplShift) &&& Bits.PmcBoot42ImplMask
    let chipCode = int ((archCode <<< 4) ||| implCode)
    let arch =
        match archCode with
        | Bits.PmcArchTuring    -> NvArch.ArchTuring
        | Bits.PmcArchAmpere    -> NvArch.ArchAmpere
        | Bits.PmcArchAda       -> NvArch.ArchAda
        | Bits.PmcArchBlackwell -> NvArch.ArchBlackwell
        | _                     -> NvArch.ArchUnknown
    arch, chipCode

/// Decode total VRAM bytes from NV_PFB_PRI_MMU_LOCAL_MEMORY_RANGE:
///   [3:0] = LOWER_SCALE, [9:4] = LOWER_MAG -> bytes = LOWER_MAG << (LOWER_SCALE + 20)
let decodeVramBytes (localMemRange: uint32) : uint64 =
    let scale = int (localMemRange &&& 0xFu)
    let mag = uint64 ((localMemRange >>> 4) &&& 0x3Fu)
    if mag = 0UL || scale > 12 then 0UL
    else mag <<< (scale + 20)

/// Encode a valid NV_PFB_PRI_MMU_LOCAL_MEMORY_RANGE register value for `vramGiB` (1..64 GiB).
let encodeVramRangeGiB (vramGiB: uint32) : uint32 =
    // GiB = MiB * 1024 -> scale = 10 (1 << 30 = 1 GiB), mag = vramGiB
    ((vramGiB &&& 0x3Fu) <<< 4) ||| 10u

/// PCI BAR0 (MMIO) + BAR1 (VRAM Aperture) geometry descriptor.
[<Struct>]
type NvPciBars = {
    VendorId: int
    DeviceId: int
    Bar0Phys: uint64
    Bar0Size: uint64
    Bar1Phys: uint64
    Bar1Size: uint64
    Bar1Is64: bool
    Bar1Prefetch: bool
}

let validatePciBars (bars: NvPciBars) : bool =
    bars.VendorId = PciVendorNvidia
    && bars.Bar0Phys <> 0UL
    && bars.Bar0Size >= Bits.MinBar0Bytes
    && bars.Bar1Phys <> 0UL
    && bars.Bar1Size >= Bits.MinBar1Bytes
    && bars.Bar1Is64
    && bars.Bar1Prefetch

/// Hardware-neutral MMIO transport (BAR0 reads/writes + memory fence).
/// In RBT-OS kernel, binds to `regRd32`/`regWr32`/`cpuSfence`; in offline tests,
/// binds to a deterministic mock register bank with zero PCI access!
type NvMmioBus = {
    Rd32: int -> uint32
    Wr32: int -> uint32 -> unit
    Sfence: unit -> unit
}

let inline mmioRd32 (bus: NvMmioBus) (off: int) : uint32 = bus.Rd32 off
let inline mmioWr32 (bus: NvMmioBus) (off: int) (v: uint32) : unit = bus.Wr32 off v
let inline mmioSfence (bus: NvMmioBus) : unit = bus.Sfence ()

let inline mmioRd64 (bus: NvMmioBus) (offLo: int) (offHi: int) : uint64 =
    uint64 (bus.Rd32 offLo) ||| (uint64 (bus.Rd32 offHi) <<< 32)

let inline mmioWr64 (bus: NvMmioBus) (offLo: int) (offHi: int) (v: uint64) : unit =
    bus.Wr32 offLo (uint32 (v &&& 0xFFFFFFFFUL))
    bus.Wr32 offHi (uint32 (v >>> 32))

module Rbt.Drivers.Nvidia.Mmu

// =============================================================================
// Pure-F# NVIDIA GPU MMU Page-Table Builder & Instance Block Setup
// =============================================================================
// Freestanding-compatible (zero BCL deps, zero-copy DMA page pool).
// Grounded 100% bit-exact against NVIDIA 595.71.05 kernel headers:
//   - hwref/turing/tu102/dev_mmu.h + uvm_turing_mmu.c + uvm_ampere_mmu.c
//   - hwref/hopper/gh100/dev_mmu.h + uvm_hopper_mmu.c + uvm_blackwell_mmu.c
//
// Supports BOTH real hardware GMMU page-table formats:
//   1. GMMU_FMT_VERSION_2 (Turing TU102 / Ampere GA102 / Ada AD102, 49-bit VA, 5-level):
//      PDE3 [48:47] (4 entries x 8B)
//        -> PDE2 [46:38] (512 entries x 8B)
//          -> PDE1 [37:29] (512 entries x 8B)
//            -> PDE0 [28:21] (256 entries x 16B = 4 KiB: dual BIG 64K / SMALL 4K OR 2M leaf!)
//              -> PTE_4K  [20:12] (512 entries x 8B)
//              -> PTE_64K [20:16] (32  entries x 8B)
//   2. GMMU_FMT_VERSION_3 (Hopper GH100 / Blackwell GB100 & GB202 RTX 5090, 57-bit VA, 6-level):
//      PDE4 [56:56] (2 entries x 8B)
//        -> PDE3 [55:47] (512 entries x 8B)
//          -> PDE2 [46:38] (512 entries x 8B)
//            -> PDE1 [37:29] (512 entries x 8B)
//              -> PDE0 [28:21] (256 entries x 16B = 4 KiB: dual BIG 64K / SMALL 4K OR 2M leaf!)
//                -> PTE_4K  [20:12] (512 entries x 8B)
//                -> PTE_64K [20:16] (32  entries x 8B)
// Plus NV_RAMIN 4 KiB Instance Block, RAMFC, and UserD/GPFIFO descriptor setup.

module Const =
    let [<Literal>] PageSize4K  = 4096
    let [<Literal>] PageSize64K = 65536
    let [<Literal>] PageSize2M  = 2097152

    // VA limits: VER2 = 49-bit (Turing/Ampere/Ada), VER3 = 57-bit (Hopper/Blackwell GB202)
    let [<Literal>] MaxVaMask     = 0x0001FFFFFFFFFFFFUL
    let [<Literal>] MaxVaMaskVer2 = 0x0001FFFFFFFFFFFFUL
    let [<Literal>] MaxVaMaskVer3 = 0x01FFFFFFFFFFFFFFUL

    // PDE Aperture encodings (NV_MMU_VER2_PDE_APERTURE_* & NV_MMU_VER3_PDE_APERTURE_*)
    let [<Literal>] AperInvalid       = 0UL
    let [<Literal>] AperVideoMemory   = 1UL // VRAM (FB) in PDEs!
    let [<Literal>] AperSysCoherent   = 2UL // Coherent system RAM
    let [<Literal>] AperSysNonCoher   = 3UL // Non-coherent system RAM

    // PTE Aperture encodings (NV_MMU_VER2_PTE_APERTURE_* & NV_MMU_VER3_PTE_APERTURE_*)
    // CRITICAL hardware distinction: VIDEO_MEMORY is 0 in PTEs (1 is PEER_MEMORY)!
    let [<Literal>] PteAperVideoMemory = 0UL
    let [<Literal>] PteAperPeerMemory  = 1UL
    let [<Literal>] PteAperSysCoherent = 2UL
    let [<Literal>] PteAperSysNonCoher = 3UL

    // PTE KIND generic memory (NV_MMU_PTE_KIND_GENERIC_MEMORY = 0x06)
    let [<Literal>] PteKindGenericMem  = 0x06UL
    let [<Literal>] PteKindInvalid     = 0x07UL

    // GMMU_FMT_VERSION_2 bitfields (hwref/turing/tu102/dev_mmu.h)
    let [<Literal>] PteValid             = 1UL <<< 0  // 0:0
    let [<Literal>] PteVolatile          = 1UL <<< 3  // 3:3
    let [<Literal>] PteEncrypted         = 1UL <<< 4  // 4:4
    let [<Literal>] PtePriv              = 1UL <<< 5  // 5:5
    let [<Literal>] PteReadOnly          = 1UL <<< 6  // 6:6
    let [<Literal>] PteAtomicDisable     = 1UL <<< 7  // 7:7
    let [<Literal>] PteAddrShift         = 8          // VER2 ADDRESS_SYS 53:8 (PA >> 12)
    let [<Literal>] Ver2PteAddrShift     = 8          // 53:8 (PA >> 12)
    let [<Literal>] Ver2PteKindShift     = 56         // 63:56
    let [<Literal>] Ver2PdeAddrShift     = 8          // VER2 PDE ADDRESS_SYS 53:8 (PA >> 12)
    let [<Literal>] Ver2DualPdeBigShift  = 4          // VER2 DUAL_PDE ADDRESS_BIG_SYS 53:4 (PA >> 8)
    let [<Literal>] Ver2DualPdeBigPaShr  = 8          // NV_MMU_VER2_DUAL_PDE_ADDRESS_BIG_SHIFT = 8
    let [<Literal>] Ver2DualPdeSmallShift = 8         // VER2 DUAL_PDE ADDRESS_SMALL_SYS 117:72 (qword1 53:8, PA >> 12)
    let [<Literal>] PdeIsPteBit          = 1UL <<< 0  // On PDE0 qword0: bit 0 = 1 => 2 MiB leaf PTE!
    let [<Literal>] PdeAperShift         = 1          // Bits [2:1] = aperture (0 = invalid)
    let [<Literal>] PdeVolBit            = 1UL <<< 3

    // GMMU_FMT_VERSION_3 bitfields (hwref/hopper/gh100/dev_mmu.h, Blackwell GB202)
    let [<Literal>] Ver3PdePcfShift              = 3  // 5:3 (and qword1 5:3 = 69:67)
    let [<Literal>] Ver3PdePcfValidCachedAts     = 0x0UL
    let [<Literal>] Ver3PdePcfValidUncachedAts   = 0x1UL
    let [<Literal>] Ver3PdeAddrShift             = 12 // VER3 PDE ADDRESS 51:12 (PA >> 12)
    let [<Literal>] Ver3DualPdeBigShift          = 8  // VER3 DUAL_PDE ADDRESS_BIG 51:8 (PA >> 8)
    let [<Literal>] Ver3DualPdeBigPaShr          = 8  // NV_MMU_VER3_DUAL_PDE_ADDRESS_BIG_SHIFT = 8
    let [<Literal>] Ver3DualPdeSmallShift        = 12 // VER3 DUAL_PDE ADDRESS_SMALL 115:76 (qword1 51:12, PA >> 12)
    let [<Literal>] Ver3PtePcfShift              = 3  // 7:3
    let [<Literal>] Ver3PteKindShift             = 8  // 11:8
    let [<Literal>] Ver3PteAddrShift             = 12 // 51:12 (PA >> 12)
    let [<Literal>] Ver3PtePcfRwAtomicCached     = 0x00UL // NV_MMU_VER3_PTE_PCF_REGULAR_RW_ATOMIC_CACHED_ACE
    let [<Literal>] Ver3PtePcfRwAtomicUncached   = 0x01UL // NV_MMU_VER3_PTE_PCF_REGULAR_RW_ATOMIC_UNCACHED_ACE
    let [<Literal>] Ver3PtePcfRoNoAtomicCached   = 0x0CUL // NV_MMU_VER3_PTE_PCF_REGULAR_RO_NO_ATOMIC_CACHED_ACE
    let [<Literal>] Ver3PtePcfRoNoAtomicUncached = 0x0DUL // NV_MMU_VER3_PTE_PCF_REGULAR_RO_NO_ATOMIC_UNCACHED_ACE

    // NV_RAMIN Instance Block (4 KiB) offsets
    let [<Literal>] RaminSize         = 4096
    let [<Literal>] RaminRamfcGpGet   = 0x014
    let [<Literal>] RaminRamfcGpPut   = 0x040
    let [<Literal>] RaminRamfcGpBase  = 0x048
    let [<Literal>] RaminRamfcGpBaseH = 0x04C
    let [<Literal>] RaminRamfcUserd   = 0x080
    let [<Literal>] RaminRamfcUserdH  = 0x084
    let [<Literal>] RaminPdbLo        = 0x200
    let [<Literal>] RaminPdbHi        = 0x204
    let [<Literal>] RaminPdbVerMask   = 0x3u <<< 10
    let [<Literal>] RaminPdbVer2      = 1u <<< 10
    let [<Literal>] RaminPdbVer3      = 2u <<< 10
    let [<Literal>] RaminPdbBig64K    = 1u <<< 11 // VER2 BIG_64K indicator (VER3 always 64K)

type GmmuVersion =
    | GmmuVer2 = 2 // Turing TU102 / Ampere GA102 / Ada AD102 (49-bit VA, 5-level)
    | GmmuVer3 = 3 // Hopper GH100 / Blackwell GB100 & GB202 (57-bit VA, 6-level)

type Aperture =
    | Invalid       = 0
    | VideoMemory   = 1
    | SysCoherent   = 2
    | SysNonCoher   = 3

type PageSizeKind =
    | Page4K  = 4096
    | Page64K = 65536
    | Page2M  = 2097152

[<Struct>]
type WalkResult = {
    Valid: bool
    PhysAddr: uint64
    PageSize: PageSizeKind
    Aperture: Aperture
    ReadOnly: bool
    Volatile: bool
    LevelsTraversed: int
}

/// Zero-copy page-aligned DMA allocator backing GPU page tables and instance blocks.
type DmaPagePool = {
    Mem: byte[]
    PhysBase: uint64
    TotalPages: int
    mutable NextPage: int
}

module DmaPagePool =
    let create (mem: byte[]) (physBase: uint64) : DmaPagePool =
        { Mem = mem; PhysBase = physBase; TotalPages = mem.Length / Const.PageSize4K; NextPage = 0 }

    /// Allocate `count` contiguous zeroed 4 KiB pages; returns byte offset in `Mem` and physical addr.
    let allocPages (pool: DmaPagePool) (count: int) : (int * uint64) voption =
        if count <= 0 || pool.NextPage + count > pool.TotalPages then
            ValueNone
        else
            let pageIdx = pool.NextPage
            pool.NextPage <- pool.NextPage + count
            let byteOff = pageIdx * Const.PageSize4K
            let totalBytes = count * Const.PageSize4K
            let mutable i = 0
            while i < totalBytes do
                pool.Mem.[byteOff + i] <- 0uy
                i <- i + 1
            ValueSome (byteOff, pool.PhysBase + uint64 byteOff)

    let physToOffset (pool: DmaPagePool) (phys: uint64) : int =
        if phys < pool.PhysBase then -1
        else
            let delta = phys - pool.PhysBase
            if delta >= uint64 pool.Mem.Length then -1
            else int delta

let inline private readU64 (b: byte[]) (off: int) : uint64 =
    uint64 b.[off]
    ||| (uint64 b.[off + 1] <<< 8)
    ||| (uint64 b.[off + 2] <<< 16)
    ||| (uint64 b.[off + 3] <<< 24)
    ||| (uint64 b.[off + 4] <<< 32)
    ||| (uint64 b.[off + 5] <<< 40)
    ||| (uint64 b.[off + 6] <<< 48)
    ||| (uint64 b.[off + 7] <<< 56)

let inline private writeU64 (b: byte[]) (off: int) (v: uint64) : unit =
    b.[off]     <- byte (v &&& 0xFFUL)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFUL)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFUL)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFUL)
    b.[off + 4] <- byte ((v >>> 32) &&& 0xFFUL)
    b.[off + 5] <- byte ((v >>> 40) &&& 0xFFUL)
    b.[off + 6] <- byte ((v >>> 48) &&& 0xFFUL)
    b.[off + 7] <- byte ((v >>> 56) &&& 0xFFUL)

let inline private writeU32 (b: byte[]) (off: int) (v: uint32) : unit =
    b.[off]     <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let inline private readU32 (b: byte[]) (off: int) : uint32 =
    uint32 b.[off]
    ||| (uint32 b.[off + 1] <<< 8)
    ||| (uint32 b.[off + 2] <<< 16)
    ||| (uint32 b.[off + 3] <<< 24)

// -----------------------------------------------------------------------------
// Exact VER2 & VER3 PDE / DUAL_PDE / PTE Encoders & Decoders
// -----------------------------------------------------------------------------

let inline private pdeApertureBits (aper: Aperture) : uint64 =
    match aper with
    | Aperture.VideoMemory -> Const.AperVideoMemory
    | Aperture.SysCoherent -> Const.AperSysCoherent
    | Aperture.SysNonCoher -> Const.AperSysNonCoher
    | _ -> Const.AperInvalid

let inline private pteApertureBits (aper: Aperture) : uint64 =
    match aper with
    | Aperture.VideoMemory -> Const.PteAperVideoMemory // 0 (CRITICAL: NOT 1!)
    | Aperture.SysCoherent -> Const.PteAperSysCoherent // 2
    | Aperture.SysNonCoher -> Const.PteAperSysNonCoher // 3
    | _ -> Const.PteAperPeerMemory

let inline private decodePdeAperture (e: uint64) : Aperture =
    match (e >>> 1) &&& 3UL with
    | 1UL -> Aperture.VideoMemory
    | 2UL -> Aperture.SysCoherent
    | 3UL -> Aperture.SysNonCoher
    | _   -> Aperture.Invalid

let inline private decodePteAperture (e: uint64) : Aperture =
    match (e >>> 1) &&& 3UL with
    | 0UL -> Aperture.VideoMemory
    | 2UL -> Aperture.SysCoherent
    | 3UL -> Aperture.SysNonCoher
    | _   -> Aperture.Invalid // Peer memory unsupported in single-GPU mode

/// Encode a single non-dual PDE (PDE4/PDE3/PDE2/PDE1).
let encodeSinglePde (ver: GmmuVersion) (childPhys: uint64) (aper: Aperture) : uint64 =
    let a = pdeApertureBits aper <<< Const.PdeAperShift
    if ver = GmmuVersion.GmmuVer3 then
        // VER3 PDE: IS_PTE[0]=0, APERTURE[2:1], PCF[5:3]=VALID_UNCACHED_ATS_ALLOWED(1), ADDRESS[51:12]=(pa>>12)<<12
        let pcf = Const.Ver3PdePcfValidUncachedAts <<< Const.Ver3PdePcfShift
        let addr = ((childPhys >>> 12) &&& 0x000000FFFFFFFFFFUL) <<< Const.Ver3PdeAddrShift
        a ||| pcf ||| addr
    else
        // VER2 PDE: IS_PTE[0]=0, APERTURE[2:1], VOL[3]=1, ADDRESS_SYS[53:8]=(pa>>12)<<8
        let addr = ((childPhys >>> 12) &&& 0x00003FFFFFFFFFFFUL) <<< Const.Ver2PdeAddrShift
        a ||| Const.PdeVolBit ||| addr

/// Decode child physical address from a single non-dual PDE.
let decodeSinglePdePhys (ver: GmmuVersion) (e: uint64) : uint64 =
    if ver = GmmuVersion.GmmuVer3 then
        ((e >>> Const.Ver3PdeAddrShift) &&& 0x000000FFFFFFFFFFUL) <<< 12
    else
        ((e >>> Const.Ver2PdeAddrShift) &&& 0x00003FFFFFFFFFFFUL) <<< 12

/// Encode PDE0 BIG half (qword 0, points to 64 KiB PTE table; PA shifted by 8).
let encodeDualPdeBig (ver: GmmuVersion) (childPhys: uint64) (aper: Aperture) : uint64 =
    let a = pdeApertureBits aper <<< Const.PdeAperShift
    if ver = GmmuVersion.GmmuVer3 then
        // VER3 DUAL_PDE BIG: IS_PTE[0]=0, APERTURE_BIG[2:1], PCF_BIG[5:3]=1, ADDRESS_BIG[51:8]=(pa>>8)<<8
        let pcf = Const.Ver3PdePcfValidUncachedAts <<< Const.Ver3PdePcfShift
        let addr = ((childPhys >>> Const.Ver3DualPdeBigPaShr) &&& 0x00000FFFFFFFFFFFUL) <<< Const.Ver3DualPdeBigShift
        a ||| pcf ||| addr
    else
        // VER2 DUAL_PDE BIG: IS_PTE[0]=0, APERTURE_BIG[2:1], VOL_BIG[3]=1, ADDRESS_BIG_SYS[53:4]=(pa>>8)<<4
        let addr = ((childPhys >>> Const.Ver2DualPdeBigPaShr) &&& 0x0003FFFFFFFFFFFFUL) <<< Const.Ver2DualPdeBigShift
        a ||| Const.PdeVolBit ||| addr

/// Decode child physical address from PDE0 BIG half (qword 0).
let decodeDualPdeBigPhys (ver: GmmuVersion) (q0: uint64) : uint64 =
    if ver = GmmuVersion.GmmuVer3 then
        ((q0 >>> Const.Ver3DualPdeBigShift) &&& 0x00000FFFFFFFFFFFUL) <<< Const.Ver3DualPdeBigPaShr
    else
        ((q0 >>> Const.Ver2DualPdeBigShift) &&& 0x0003FFFFFFFFFFFFUL) <<< Const.Ver2DualPdeBigPaShr

/// Encode PDE0 SMALL half (qword 1, points to 4 KiB PTE table; PA shifted by 12).
let encodeDualPdeSmall (ver: GmmuVersion) (childPhys: uint64) (aper: Aperture) : uint64 =
    let a = pdeApertureBits aper <<< Const.PdeAperShift
    if ver = GmmuVersion.GmmuVer3 then
        // VER3 DUAL_PDE SMALL (qword1): APERTURE_SMALL[2:1], PCF_SMALL[5:3]=1, ADDRESS_SMALL[51:12]=(pa>>12)<<12
        let pcf = Const.Ver3PdePcfValidUncachedAts <<< Const.Ver3PdePcfShift
        let addr = ((childPhys >>> 12) &&& 0x000000FFFFFFFFFFUL) <<< Const.Ver3DualPdeSmallShift
        a ||| pcf ||| addr
    else
        // VER2 DUAL_PDE SMALL (qword1): APERTURE_SMALL[2:1], VOL_SMALL[3]=1, ADDRESS_SMALL_SYS[53:8]=(pa>>12)<<8
        let addr = ((childPhys >>> 12) &&& 0x00003FFFFFFFFFFFUL) <<< Const.Ver2DualPdeSmallShift
        a ||| Const.PdeVolBit ||| addr

/// Decode child physical address from PDE0 SMALL half (qword 1).
let decodeDualPdeSmallPhys (ver: GmmuVersion) (q1: uint64) : uint64 =
    if ver = GmmuVersion.GmmuVer3 then
        ((q1 >>> Const.Ver3DualPdeSmallShift) &&& 0x000000FFFFFFFFFFUL) <<< 12
    else
        ((q1 >>> Const.Ver2DualPdeSmallShift) &&& 0x00003FFFFFFFFFFFUL) <<< 12

/// Encode a leaf PTE (4 KiB, 64 KiB, or 2 MiB in PDE0 qword0).
let encodePte (ver: GmmuVersion) (pagePhys: uint64) (aper: Aperture) (readOnly: bool) (isVolatile: bool) : uint64 =
    let a = pteApertureBits aper <<< 1
    if ver = GmmuVersion.GmmuVer3 then
        let pcf =
            if readOnly then
                if isVolatile then Const.Ver3PtePcfRoNoAtomicUncached else Const.Ver3PtePcfRoNoAtomicCached
            else
                if isVolatile then Const.Ver3PtePcfRwAtomicUncached else Const.Ver3PtePcfRwAtomicCached
        let addr = ((pagePhys >>> 12) &&& 0x000000FFFFFFFFFFUL) <<< Const.Ver3PteAddrShift
        let kind = Const.PteKindGenericMem <<< Const.Ver3PteKindShift
        Const.PteValid ||| a ||| (pcf <<< Const.Ver3PtePcfShift) ||| kind ||| addr
    else
        let ro = if readOnly then Const.PteReadOnly else 0UL
        let ad = if readOnly then Const.PteAtomicDisable else 0UL
        let vol = if isVolatile then Const.PteVolatile else 0UL
        let pfn = pagePhys >>> 12
        let addrBits =
            if aper = Aperture.VideoMemory then
                // VER2 VID: bits [32:8] = pfn[24:0], bits [53:36] = pfn[42:25] (comptagline overload, peer [35:33]=0)
                let lo25 = (pfn &&& 0x1FFFFFFUL) <<< Const.Ver2PteAddrShift
                let hi18 = ((pfn >>> 25) &&& 0x3FFFFUL) <<< 36
                lo25 ||| hi18
            else
                (pfn &&& 0x00003FFFFFFFFFFFUL) <<< Const.Ver2PteAddrShift
        let kind = Const.PteKindGenericMem <<< Const.Ver2PteKindShift
        Const.PteValid ||| a ||| vol ||| ro ||| ad ||| addrBits ||| kind

/// Decode physical base address, ReadOnly, Volatile, Aperture, and Kind from a leaf PTE.
let decodePtePhys (ver: GmmuVersion) (pte: uint64) : uint64 =
    if ver = GmmuVersion.GmmuVer3 then
        ((pte >>> Const.Ver3PteAddrShift) &&& 0x000000FFFFFFFFFFUL) <<< 12
    else
        let aper = decodePteAperture pte
        if aper = Aperture.VideoMemory then
            let lo25 = (pte >>> Const.Ver2PteAddrShift) &&& 0x1FFFFFFUL
            let hi18 = (pte >>> 36) &&& 0x3FFFFUL
            (lo25 ||| (hi18 <<< 25)) <<< 12
        else
            ((pte >>> Const.Ver2PteAddrShift) &&& 0x00003FFFFFFFFFFFUL) <<< 12

let decodePteReadOnly (ver: GmmuVersion) (pte: uint64) : bool =
    if ver = GmmuVersion.GmmuVer3 then
        let pcf = (pte >>> Const.Ver3PtePcfShift) &&& 0x1FUL
        // In NV_MMU_VER3_PTE_PCF_*, bit 2 (0x4) encodes RO (0x04..0x07, 0x0C..0x0F, 0x14..0x17, 0x1C..0x1F)
        (pcf &&& 0x4UL) <> 0UL
    else
        (pte &&& Const.PteReadOnly) <> 0UL

let decodePteVolatile (ver: GmmuVersion) (pte: uint64) : bool =
    if ver = GmmuVersion.GmmuVer3 then
        let pcf = (pte >>> Const.Ver3PtePcfShift) &&& 0x1FUL
        // In NV_MMU_VER3_PTE_PCF_*, bit 0 (0x1) encodes UNCACHED (volatile)
        (pcf &&& 0x1UL) <> 0UL
    else
        (pte &&& Const.PteVolatile) <> 0UL

let decodePteKind (ver: GmmuVersion) (pte: uint64) : uint64 =
    if ver = GmmuVersion.GmmuVer3 then
        (pte >>> Const.Ver3PteKindShift) &&& 0xFUL
    else
        (pte >>> Const.Ver2PteKindShift) &&& 0xFFUL

/// NVIDIA GPU Virtual Memory Address Space (VER2 5-level 49-bit or VER3 6-level 57-bit).
type GpuAddressSpace = {
    Pool: DmaPagePool
    Version: GmmuVersion
    RootPde3Off: int       // Root directory byte offset in Pool.Mem (PDE3 for VER2, PDE4 for VER3)
    RootPde3Phys: uint64   // Root directory physical address (PDB)
    TableAperture: Aperture
}

module GpuAddressSpace =
    let createForVersion (pool: DmaPagePool) (tableAperture: Aperture) (ver: GmmuVersion) : GpuAddressSpace voption =
        match DmaPagePool.allocPages pool 1 with
        | ValueNone -> ValueNone
        | ValueSome (off, phys) ->
            ValueSome { Pool = pool; Version = ver; RootPde3Off = off; RootPde3Phys = phys; TableAperture = tableAperture }

    /// Create a GMMU VER2 (49-bit 5-level) address space (backwards-compatible default).
    let create (pool: DmaPagePool) (tableAperture: Aperture) : GpuAddressSpace voption =
        createForVersion pool tableAperture GmmuVersion.GmmuVer2

    let maxVaMask (ver: GmmuVersion) : uint64 =
        if ver = GmmuVersion.GmmuVer3 then Const.MaxVaMaskVer3 else Const.MaxVaMaskVer2

    let private ensureSingleChild (aspc: GpuAddressSpace) (entryOff: int) : int voption =
        let cur = readU64 aspc.Pool.Mem entryOff
        let ap = decodePdeAperture cur
        if ap <> Aperture.Invalid && (cur &&& Const.PdeIsPteBit) = 0UL then
            let childPhys = decodeSinglePdePhys aspc.Version cur
            let off = DmaPagePool.physToOffset aspc.Pool childPhys
            if off >= 0 then ValueSome off else ValueNone
        else
            match DmaPagePool.allocPages aspc.Pool 1 with
            | ValueNone -> ValueNone
            | ValueSome (childOff, childPhys) ->
                writeU64 aspc.Pool.Mem entryOff (encodeSinglePde aspc.Version childPhys aspc.TableAperture)
                ValueSome childOff

    let private ensureDualChild (aspc: GpuAddressSpace) (entryOff: int) (isSmall: bool) : int voption =
        let cur = readU64 aspc.Pool.Mem entryOff
        let ap = decodePdeAperture cur
        if ap <> Aperture.Invalid && (isSmall || (cur &&& Const.PdeIsPteBit) = 0UL) then
            let childPhys =
                if isSmall then decodeDualPdeSmallPhys aspc.Version cur
                else decodeDualPdeBigPhys aspc.Version cur
            let off = DmaPagePool.physToOffset aspc.Pool childPhys
            if off >= 0 then ValueSome off else ValueNone
        else
            match DmaPagePool.allocPages aspc.Pool 1 with
            | ValueNone -> ValueNone
            | ValueSome (childOff, childPhys) ->
                let encoded =
                    if isSmall then encodeDualPdeSmall aspc.Version childPhys aspc.TableAperture
                    else encodeDualPdeBig aspc.Version childPhys aspc.TableAperture
                writeU64 aspc.Pool.Mem entryOff encoded
                ValueSome childOff

    // Navigate root -> ... -> PDE0 (allocating missing directory tables).
    // Hardware layout: PDE0 has 256 entries x 16 bytes = 4096 bytes (1 single 4 KiB page!).
    let private ensurePde0EntryOffset (aspc: GpuAddressSpace) (va: uint64) : int voption =
        if (va &&& ~~~(maxVaMask aspc.Version)) <> 0UL then ValueNone
        else
            let pde3EntryOffOpt =
                if aspc.Version = GmmuVersion.GmmuVer3 then
                    let i4 = int ((va >>> 56) &&& 0x1UL)
                    let i3 = int ((va >>> 47) &&& 0x1FFUL)
                    match ensureSingleChild aspc (aspc.RootPde3Off + i4 * 8) with
                    | ValueNone -> ValueNone
                    | ValueSome pde3Off -> ValueSome (pde3Off + i3 * 8)
                else
                    let i3 = int ((va >>> 47) &&& 0x3UL)
                    ValueSome (aspc.RootPde3Off + i3 * 8)
            match pde3EntryOffOpt with
            | ValueNone -> ValueNone
            | ValueSome pde3EntryOff ->
                let i2 = int ((va >>> 38) &&& 0x1FFUL)
                let i1 = int ((va >>> 29) &&& 0x1FFUL)
                let i0 = int ((va >>> 21) &&& 0xFFUL) // 28:21 = 8 bits = 256 entries x 16B = 4096B!
                match ensureSingleChild aspc pde3EntryOff with
                | ValueNone -> ValueNone
                | ValueSome pde2Off ->
                    match ensureSingleChild aspc (pde2Off + i2 * 8) with
                    | ValueNone -> ValueNone
                    | ValueSome pde1Off ->
                        match ensureSingleChild aspc (pde1Off + i1 * 8) with
                        | ValueNone -> ValueNone
                        | ValueSome pde0Off ->
                            ValueSome (pde0Off + i0 * 16)

    /// Map a 4 KiB page (PDE* -> PDE0.SMALL -> PTE_4K).
    let mapPage4K (aspc: GpuAddressSpace) (va: uint64) (phys: uint64) (aper: Aperture) (readOnly: bool) : bool =
        if (va &&& 0xFFFUL) <> 0UL || (phys &&& 0xFFFUL) <> 0UL || aper = Aperture.Invalid then false
        else
            match ensurePde0EntryOffset aspc va with
            | ValueNone -> false
            | ValueSome pde0EntryOff ->
                let q0 = readU64 aspc.Pool.Mem pde0EntryOff
                if (q0 &&& Const.PdeIsPteBit) <> 0UL then false
                else
                    // SMALL (4 KiB PT) pointer lives in PDE0 qword 1 (offset + 8)
                    match ensureDualChild aspc (pde0EntryOff + 8) true with
                    | ValueNone -> false
                    | ValueSome pt4kOff ->
                        let pteIdx = int ((va >>> 12) &&& 0x1FFUL)
                        let pte = encodePte aspc.Version phys aper readOnly (aper = Aperture.SysCoherent)
                        writeU64 aspc.Pool.Mem (pt4kOff + pteIdx * 8) pte
                        true

    /// Map a 64 KiB page (PDE* -> PDE0.BIG -> PTE_64K).
    let mapPage64K (aspc: GpuAddressSpace) (va: uint64) (phys: uint64) (aper: Aperture) (readOnly: bool) : bool =
        if (va &&& 0xFFFFUL) <> 0UL || (phys &&& 0xFFFFUL) <> 0UL || aper = Aperture.Invalid then false
        else
            match ensurePde0EntryOffset aspc va with
            | ValueNone -> false
            | ValueSome pde0EntryOff ->
                let q0 = readU64 aspc.Pool.Mem pde0EntryOff
                if (q0 &&& Const.PdeIsPteBit) <> 0UL then false
                else
                    // BIG (64 KiB PT) pointer lives in PDE0 qword 0 (offset + 0)
                    match ensureDualChild aspc pde0EntryOff false with
                    | ValueNone -> false
                    | ValueSome pt64kOff ->
                        let pteIdx = int ((va >>> 16) &&& 0x1FUL)
                        let pte = encodePte aspc.Version phys aper readOnly (aper = Aperture.SysCoherent)
                        writeU64 aspc.Pool.Mem (pt64kOff + pteIdx * 8) pte
                        true

    /// Map a 2 MiB huge page directly as a leaf in PDE0 qword 0 (bit 0 = 1).
    let mapPage2M (aspc: GpuAddressSpace) (va: uint64) (phys: uint64) (aper: Aperture) (readOnly: bool) : bool =
        if (va &&& 0x1FFFFFUL) <> 0UL || (phys &&& 0x1FFFFFUL) <> 0UL || aper = Aperture.Invalid then false
        else
            match ensurePde0EntryOffset aspc va with
            | ValueNone -> false
            | ValueSome pde0EntryOff ->
                let leaf = encodePte aspc.Version phys aper readOnly (aper = Aperture.SysCoherent)
                writeU64 aspc.Pool.Mem pde0EntryOff leaf
                writeU64 aspc.Pool.Mem (pde0EntryOff + 8) 0UL
                true

    /// Unmap a 4 KiB page (clears PTE_4K entry).
    let unmapPage4K (aspc: GpuAddressSpace) (va: uint64) : bool =
        if (va &&& ~~~(maxVaMask aspc.Version)) <> 0UL then false
        else
            let pde3EntryOffOpt =
                if aspc.Version = GmmuVersion.GmmuVer3 then
                    let i4 = int ((va >>> 56) &&& 0x1UL)
                    let e4 = readU64 aspc.Pool.Mem (aspc.RootPde3Off + i4 * 8)
                    if decodePdeAperture e4 = Aperture.Invalid then ValueNone
                    else
                        let o3 = DmaPagePool.physToOffset aspc.Pool (decodeSinglePdePhys aspc.Version e4)
                        if o3 < 0 then ValueNone
                        else ValueSome (o3 + int ((va >>> 47) &&& 0x1FFUL) * 8)
                else
                    ValueSome (aspc.RootPde3Off + int ((va >>> 47) &&& 0x3UL) * 8)
            match pde3EntryOffOpt with
            | ValueNone -> false
            | ValueSome e3Off ->
                let e3 = readU64 aspc.Pool.Mem e3Off
                if decodePdeAperture e3 = Aperture.Invalid then false
                else
                    let o2 = DmaPagePool.physToOffset aspc.Pool (decodeSinglePdePhys aspc.Version e3)
                    if o2 < 0 then false
                    else
                        let i2 = int ((va >>> 38) &&& 0x1FFUL)
                        let e2 = readU64 aspc.Pool.Mem (o2 + i2 * 8)
                        if decodePdeAperture e2 = Aperture.Invalid then false
                        else
                            let o1 = DmaPagePool.physToOffset aspc.Pool (decodeSinglePdePhys aspc.Version e2)
                            if o1 < 0 then false
                            else
                                let i1 = int ((va >>> 29) &&& 0x1FFUL)
                                let e1 = readU64 aspc.Pool.Mem (o1 + i1 * 8)
                                if decodePdeAperture e1 = Aperture.Invalid then false
                                else
                                    let o0 = DmaPagePool.physToOffset aspc.Pool (decodeSinglePdePhys aspc.Version e1)
                                    if o0 < 0 then false
                                    else
                                        let i0 = int ((va >>> 21) &&& 0xFFUL)
                                        let e0Small = readU64 aspc.Pool.Mem (o0 + i0 * 16 + 8)
                                        if decodePdeAperture e0Small = Aperture.Invalid then false
                                        else
                                            let oPt = DmaPagePool.physToOffset aspc.Pool (decodeDualPdeSmallPhys aspc.Version e0Small)
                                            if oPt < 0 then false
                                            else
                                                let pteIdx = int ((va >>> 12) &&& 0x1FFUL)
                                                writeU64 aspc.Pool.Mem (oPt + pteIdx * 8) 0UL
                                                true

    /// Independent hardware-faithful GMMU VER2 (5-level) / VER3 (6-level) page-table walker.
    let walkVa (aspc: GpuAddressSpace) (va: uint64) : WalkResult =
        let invalid lvl =
            { Valid = false; PhysAddr = 0UL; PageSize = PageSizeKind.Page4K
              Aperture = Aperture.Invalid; ReadOnly = false; Volatile = false; LevelsTraversed = lvl }
        let ver = aspc.Version
        if (va &&& ~~~(maxVaMask ver)) <> 0UL then invalid 0
        else
            let mutable lvl = 0
            let pde3EntryOffOpt =
                if ver = GmmuVersion.GmmuVer3 then
                    lvl <- 1
                    let i4 = int ((va >>> 56) &&& 0x1UL)
                    let e4 = readU64 aspc.Pool.Mem (aspc.RootPde3Off + i4 * 8)
                    if decodePdeAperture e4 = Aperture.Invalid then ValueNone
                    else
                        let o3 = DmaPagePool.physToOffset aspc.Pool (decodeSinglePdePhys ver e4)
                        if o3 < 0 then ValueNone
                        else ValueSome (o3 + int ((va >>> 47) &&& 0x1FFUL) * 8)
                else
                    ValueSome (aspc.RootPde3Off + int ((va >>> 47) &&& 0x3UL) * 8)
            match pde3EntryOffOpt with
            | ValueNone -> invalid lvl
            | ValueSome e3Off ->
                lvl <- lvl + 1
                let e3 = readU64 aspc.Pool.Mem e3Off
                if decodePdeAperture e3 = Aperture.Invalid then invalid lvl
                else
                    let o2 = DmaPagePool.physToOffset aspc.Pool (decodeSinglePdePhys ver e3)
                    if o2 < 0 then invalid lvl
                    else
                        lvl <- lvl + 1
                        let i2 = int ((va >>> 38) &&& 0x1FFUL)
                        let e2 = readU64 aspc.Pool.Mem (o2 + i2 * 8)
                        if decodePdeAperture e2 = Aperture.Invalid then invalid lvl
                        else
                            let o1 = DmaPagePool.physToOffset aspc.Pool (decodeSinglePdePhys ver e2)
                            if o1 < 0 then invalid lvl
                            else
                                lvl <- lvl + 1
                                let i1 = int ((va >>> 29) &&& 0x1FFUL)
                                let e1 = readU64 aspc.Pool.Mem (o1 + i1 * 8)
                                if decodePdeAperture e1 = Aperture.Invalid then invalid lvl
                                else
                                    let o0 = DmaPagePool.physToOffset aspc.Pool (decodeSinglePdePhys ver e1)
                                    if o0 < 0 then invalid lvl
                                    else
                                        lvl <- lvl + 1
                                        let i0 = int ((va >>> 21) &&& 0xFFUL)
                                        let pde0Off = o0 + i0 * 16
                                        let q0 = readU64 aspc.Pool.Mem pde0Off
                                        let q1 = readU64 aspc.Pool.Mem (pde0Off + 8)
                                        // Case 1: 2 MiB leaf directly in PDE0 qword 0
                                        if (q0 &&& Const.PdeIsPteBit) <> 0UL then
                                            let basePhys = decodePtePhys ver q0
                                            { Valid = true
                                              PhysAddr = basePhys + (va &&& 0x1FFFFFUL)
                                              PageSize = PageSizeKind.Page2M
                                              Aperture = decodePteAperture q0
                                              ReadOnly = decodePteReadOnly ver q0
                                              Volatile = decodePteVolatile ver q0
                                              LevelsTraversed = lvl }
                                        else
                                            // Case 2: Check SMALL (4 KiB) PT in qword 1 first, then BIG (64 KiB) in qword 0
                                            let mutable res = invalid lvl
                                            if decodePdeAperture q1 <> Aperture.Invalid then
                                                let oPt4 = DmaPagePool.physToOffset aspc.Pool (decodeDualPdeSmallPhys ver q1)
                                                if oPt4 >= 0 then
                                                    let pteIdx = int ((va >>> 12) &&& 0x1FFUL)
                                                    let pte = readU64 aspc.Pool.Mem (oPt4 + pteIdx * 8)
                                                    if (pte &&& Const.PteValid) <> 0UL then
                                                        res <-
                                                            { Valid = true
                                                              PhysAddr = decodePtePhys ver pte + (va &&& 0xFFFUL)
                                                              PageSize = PageSizeKind.Page4K
                                                              Aperture = decodePteAperture pte
                                                              ReadOnly = decodePteReadOnly ver pte
                                                              Volatile = decodePteVolatile ver pte
                                                              LevelsTraversed = lvl + 1 }
                                            if not res.Valid && decodePdeAperture q0 <> Aperture.Invalid then
                                                let oPt64 = DmaPagePool.physToOffset aspc.Pool (decodeDualPdeBigPhys ver q0)
                                                if oPt64 >= 0 then
                                                    let pteIdx = int ((va >>> 16) &&& 0x1FUL)
                                                    let pte = readU64 aspc.Pool.Mem (oPt64 + pteIdx * 8)
                                                    if (pte &&& Const.PteValid) <> 0UL then
                                                        res <-
                                                            { Valid = true
                                                              PhysAddr = decodePtePhys ver pte + (va &&& 0xFFFFUL)
                                                              PageSize = PageSizeKind.Page64K
                                                              Aperture = decodePteAperture pte
                                                              ReadOnly = decodePteReadOnly ver pte
                                                              Volatile = decodePteVolatile ver pte
                                                              LevelsTraversed = lvl + 1 }
                                            res

// -----------------------------------------------------------------------------
// Instance Block (NV_RAMIN 4 KiB) + RAMFC + UserD / GPFIFO Descriptor Builder
// -----------------------------------------------------------------------------

type InstanceBlockConfig = {
    PdbPhysAddr: uint64
    PdbAperture: Aperture
    GpFifoGpuVa: uint64
    GpFifoLog2Entries: int  // e.g. 9 = 512 entries (4 KiB ring)
    UserdPhysAddr: uint64
}

module InstanceBlock =
    /// Populate a 4 KiB NV_RAMIN instance block with PDB (GMMU v2 or v3) and RAMFC channel state.
    let writeForVersion (mem: byte[]) (instBlockOff: int) (ver: GmmuVersion) (cfg: InstanceBlockConfig) : bool =
        if instBlockOff < 0 || instBlockOff + Const.RaminSize > mem.Length then false
        else
            let mutable i = 0
            while i < Const.RaminSize do
                mem.[instBlockOff + i] <- 0uy
                i <- i + 1
            // Page Directory Base at 0x200 (LO) and 0x204 (HI)
            // Bits [1:0] = target aperture (0=VID, 2=SYS_COH, 3=SYS_NCOH),
            // Bits [11:10] = GMMU version (1 = VER2, 2 = VER3), bit 11 (for VER2) = BIG_64K
            let targetBits =
                match cfg.PdbAperture with
                | Aperture.VideoMemory -> 0u
                | Aperture.SysCoherent -> 2u
                | _ -> 3u
            let verBits =
                if ver = GmmuVersion.GmmuVer3 then Const.RaminPdbVer3
                else Const.RaminPdbVer2 ||| Const.RaminPdbBig64K
            let pdbLo = (uint32 (cfg.PdbPhysAddr &&& 0xFFFFF000UL)) ||| targetBits ||| verBits
            let pdbHi = uint32 (cfg.PdbPhysAddr >>> 32)
            writeU32 mem (instBlockOff + Const.RaminPdbLo) pdbLo
            writeU32 mem (instBlockOff + Const.RaminPdbHi) pdbHi

            // RAMFC: GPFIFO base VA + log2 length + initial PUT/GET=0 + UserD phys addr
            writeU32 mem (instBlockOff + Const.RaminRamfcGpGet) 0u
            writeU32 mem (instBlockOff + Const.RaminRamfcGpPut) 0u
            writeU32 mem (instBlockOff + Const.RaminRamfcGpBase) (uint32 (cfg.GpFifoGpuVa &&& 0xFFFFFFFFUL))
            let gpBaseHi = (uint32 (cfg.GpFifoGpuVa >>> 32) &&& 0xFFu) ||| ((uint32 (cfg.GpFifoLog2Entries &&& 0x1F)) <<< 16)
            writeU32 mem (instBlockOff + Const.RaminRamfcGpBaseH) gpBaseHi
            writeU32 mem (instBlockOff + Const.RaminRamfcUserd) (uint32 (cfg.UserdPhysAddr &&& 0xFFFFFFFFUL))
            writeU32 mem (instBlockOff + Const.RaminRamfcUserdH) (uint32 (cfg.UserdPhysAddr >>> 32))
            true

    /// Populate a 4 KiB NV_RAMIN instance block with GMMU VER2 PDB (backwards-compatible).
    let write (mem: byte[]) (instBlockOff: int) (cfg: InstanceBlockConfig) : bool =
        writeForVersion mem instBlockOff GmmuVersion.GmmuVer2 cfg

    let readPdbPhys (mem: byte[]) (instBlockOff: int) : uint64 =
        let lo = uint64 (readU32 mem (instBlockOff + Const.RaminPdbLo) &&& 0xFFFFF000u)
        let hi = uint64 (readU32 mem (instBlockOff + Const.RaminPdbHi))
        lo ||| (hi <<< 32)

    let readGmmuVersion (mem: byte[]) (instBlockOff: int) : GmmuVersion =
        let w = readU32 mem (instBlockOff + Const.RaminPdbLo)
        if (w &&& Const.RaminPdbVerMask) = Const.RaminPdbVer3 then GmmuVersion.GmmuVer3
        else GmmuVersion.GmmuVer2

    let readIsVer2 (mem: byte[]) (instBlockOff: int) : bool =
        (readU32 mem (instBlockOff + Const.RaminPdbLo) &&& Const.RaminPdbVer2) <> 0u

    let readGpFifoLog2 (mem: byte[]) (instBlockOff: int) : int =
        int ((readU32 mem (instBlockOff + Const.RaminRamfcGpBaseH) >>> 16) &&& 0x1Fu)

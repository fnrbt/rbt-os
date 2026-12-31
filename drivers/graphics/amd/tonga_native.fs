module TongaNative

// ============================================================================
// Pure-F# AMD GCN 3 / GCN 4 (gfx802 Tonga / gfx803 Polaris) Kernel Driver Core
//
// Target hardware:
//   - Tonga   (gfx802, VI): iMac17,1 Radeon R9 M380 / M390 / M395 / M395X
//                           (1002:6920, 6921, 6929, 692b, 6938, 6939)
//   - Polaris (gfx803, VI): 2017-2019 iMac Radeon Pro 555-580 & RX 470-590
//                           (1002:67df, 67ef, 67ff, 67e0, 67e3, 67c4)
//
// Hardware & register ground truth: upstream Linux drivers/gpu/drm/amd/amdgpu/
//   vi.c, gmc_v8_0.c, sdma_v3_0.c, gfx_v8_0.c, dce_v10_0.c, vid.h,
//   vi_sdma_pkt_open.h, asic_reg/{bif_5_0_d,gmc_8_1_d,oss_3_0_d,gfx_8_0_d,dce_10_0_d}.h
//
// Purity & OS invariants:
//   - 100% pure F#, zero C, zero #if directives, zero module-level mutable state.
//   - Zero ambient heap allocations on submit/flip hot paths (all scratch
//     buffers are pre-allocated inside TongaState).
//   - Abstract TongaBus / TongaDmaOps / TongaPciOps execute identically inside
//     RBT-OS kernel drivers and the FakeAmdGcn3 executable hardware oracle.
// ============================================================================

// ============================================================================
// PCI Identity & Chip Classification
// ============================================================================

let PCI_VENDOR_ID_ATI = 0x1002us

// Tonga (gfx802 - Volcanic Islands / iMac17,1 R9 M380/M390/M395/M395X)
let PCI_DID_TONGA_6920 = 0x6920us
let PCI_DID_TONGA_6921 = 0x6921us
let PCI_DID_TONGA_6929 = 0x6929us
let PCI_DID_TONGA_692B = 0x692Bus
let PCI_DID_TONGA_6938 = 0x6938us
let PCI_DID_TONGA_6939 = 0x6939us

// Polaris 10 / 11 (gfx803 - 2017-2019 iMacs & RX 470-590)
let PCI_DID_POLARIS_67DF = 0x67DFus
let PCI_DID_POLARIS_67EF = 0x67EFus
let PCI_DID_POLARIS_67FF = 0x67FFus
let PCI_DID_POLARIS_67E0 = 0x67E0us
let PCI_DID_POLARIS_67E3 = 0x67E3us
let PCI_DID_POLARIS_67C4 = 0x67C4us

let PCI_CFG_VENDOR_ID = 0x00
let PCI_CFG_DEVICE_ID = 0x02
let PCI_CFG_COMMAND = 0x04
let PCI_CFG_CLASS_REV = 0x08

let PCI_CMD_MEM = 0x0002us
let PCI_CMD_BUS_MASTER = 0x0004us

type ChipFamily =
    | TongaGfx802
    | Polaris10Gfx803
    | Polaris11Gfx803

type ChipInfo = {
    VendorId: uint16
    DeviceId: uint16
    Family: ChipFamily
    GfxTarget: string
    MarketingName: string
    MaxCrtcs: int
    CopyEngineCount: int
    NeedsGfx802SgprWorkaround: bool
}

let classifyPciId (vendorId: uint16) (deviceId: uint16) : ChipInfo option =
    if vendorId <> PCI_VENDOR_ID_ATI then None
    else
        match deviceId with
        | 0x6920us ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = TongaGfx802; GfxTarget = "gfx802"
                   MarketingName = "AMD Radeon R9 M395X (Tonga)"; MaxCrtcs = 6; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = true }
        | 0x6921us ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = TongaGfx802; GfxTarget = "gfx802"
                   MarketingName = "AMD Radeon R9 M380/M390/M395 (Tonga/Amethyst)"; MaxCrtcs = 6; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = true }
        | 0x6929us ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = TongaGfx802; GfxTarget = "gfx802"
                   MarketingName = "AMD FirePro S7150 (Tonga)"; MaxCrtcs = 6; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = true }
        | 0x692Bus ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = TongaGfx802; GfxTarget = "gfx802"
                   MarketingName = "AMD FirePro W7100 (Tonga)"; MaxCrtcs = 6; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = true }
        | 0x6938us ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = TongaGfx802; GfxTarget = "gfx802"
                   MarketingName = "AMD Radeon R9 M395X / 380X (Tonga XT)"; MaxCrtcs = 6; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = true }
        | 0x6939us ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = TongaGfx802; GfxTarget = "gfx802"
                   MarketingName = "AMD Radeon R9 285 / 380 (Tonga PRO)"; MaxCrtcs = 6; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = true }
        | 0x67DFus ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = Polaris10Gfx803; GfxTarget = "gfx803"
                   MarketingName = "AMD Radeon RX 470/480/570/580 / Pro 570-580 (Polaris 10)"; MaxCrtcs = 6; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = false }
        | 0x67C4us ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = Polaris10Gfx803; GfxTarget = "gfx803"
                   MarketingName = "AMD Radeon Pro WX 7100 (Polaris 10)"; MaxCrtcs = 6; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = false }
        | 0x67EFus ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = Polaris11Gfx803; GfxTarget = "gfx803"
                   MarketingName = "AMD Radeon RX 460/560 / Pro 450-560 (Polaris 11)"; MaxCrtcs = 5; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = false }
        | 0x67FFus ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = Polaris11Gfx803; GfxTarget = "gfx803"
                   MarketingName = "AMD Radeon RX 560 (Polaris 21)"; MaxCrtcs = 5; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = false }
        | 0x67E0us ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = Polaris11Gfx803; GfxTarget = "gfx803"
                   MarketingName = "AMD Radeon Pro WX 4130/4150 (Polaris 11)"; MaxCrtcs = 5; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = false }
        | 0x67E3us ->
            Some { VendorId = vendorId; DeviceId = deviceId; Family = Polaris11Gfx803; GfxTarget = "gfx803"
                   MarketingName = "AMD Radeon Pro WX 4100 (Polaris 11)"; MaxCrtcs = 5; CopyEngineCount = 2
                   NeedsGfx802SgprWorkaround = false }
        | _ -> None

let isSupportedPciId (vendorId: uint16) (deviceId: uint16) : bool =
    (classifyPciId vendorId deviceId).IsSome

// ============================================================================
// Typed Addresses (strictly typed GPU MC vs Host PA, zero raw address mixing)
// ============================================================================

[<Struct>]
type GpuMc = GpuMc of uint64

[<Struct>]
type HostPa = HostPa of uint64

let inline mcRaw (GpuMc v) = v
let inline mcAdd (GpuMc v) (delta: uint64) = GpuMc (v + delta)
let inline mcLo32 (GpuMc v) = uint32 (v &&& 0xFFFFFFFFUL)
let inline mcHi32 (GpuMc v) = uint32 (v >>> 32)
let inline hostPaRaw (HostPa v) = v
let inline hostPaAdd (HostPa v) (delta: uint64) = HostPa (v + delta)

// ============================================================================
// BAR5 MMIO Register Byte Offsets (Linux VI dword index * 4)
// ============================================================================

let inline private regByte (dwIndex: uint32) = dwIndex * 4u

// Indirect access, ROM, BIF, straps
let REG_MM_INDEX                    = regByte 0x0000u // 0x0000
let REG_MM_DATA                     = regByte 0x0001u // 0x0004
let REG_MM_INDEX_HI                 = regByte 0x0006u // 0x0018
let REG_PCIE_INDEX                  = regByte 0x000Cu // 0x0030
let REG_PCIE_DATA                   = regByte 0x000Du // 0x0034
let REG_ROM_INDEX                   = regByte 0x002Au // 0x00A8
let REG_ROM_DATA                    = regByte 0x002Bu // 0x00AC
let REG_SMC_IND_INDEX_0             = regByte 0x0080u // 0x0200
let REG_SMC_IND_DATA_0              = regByte 0x0081u // 0x0204
let REG_SRBM_GFX_CNTL               = regByte 0x0390u // 0x0E40
let REG_BIOS_SCRATCH_7              = regByte 0x05CFu // 0x173C
let REG_CONFIG_MEMSIZE              = regByte 0x150Au // 0x5428
let REG_CONFIG_APER_SIZE            = regByte 0x150Cu // 0x5430
let REG_BIF_FB_EN                   = regByte 0x1524u // 0x5490
let REG_BIF_DOORBELL_APER_EN        = regByte 0x152Bu // 0x54AC
let REG_CC_DRM_ID_STRAPS            = regByte 0x1559u // 0x5564

let BIOS_S7_ASIC_INIT_COMPLETE      = 0x00000200u

// GMC v8.0 (gmc_8_1_d.h / gmc_v8_0.c)
let REG_VM_L2_CNTL                  = regByte 0x0500u // 0x1400
let REG_VM_L2_CNTL2                 = regByte 0x0501u // 0x1404
let REG_VM_L2_CNTL3                 = regByte 0x0502u // 0x1408
let REG_VM_L2_STATUS                = regByte 0x0503u // 0x140C
let REG_VM_CONTEXT0_CNTL            = regByte 0x0504u // 0x1410
let REG_VM_CONTEXT1_CNTL            = regByte 0x0505u // 0x1414
let REG_VM_INVALIDATE_REQUEST       = regByte 0x051Eu // 0x1478
let REG_VM_INVALIDATE_RESPONSE      = regByte 0x051Fu // 0x147C
let REG_VM_CONTEXT1_FAULT_STATUS    = regByte 0x0537u // 0x14DC
let REG_VM_CONTEXT1_FAULT_ADDR      = regByte 0x053Eu // 0x14F8
let REG_VM_CONTEXT0_FAULT_DEFAULT   = regByte 0x0546u // 0x1518
let REG_VM_CONTEXT0_PT_BASE_ADDR    = regByte 0x054Fu // 0x153C
let REG_VM_CONTEXT0_PT_START_ADDR   = regByte 0x0557u // 0x155C
let REG_VM_CONTEXT0_PT_END_ADDR     = regByte 0x055Fu // 0x157C

let REG_MC_VM_FB_LOCATION           = regByte 0x0809u // 0x2024
let REG_MC_VM_AGP_TOP               = regByte 0x080Au // 0x2028
let REG_MC_VM_AGP_BOT               = regByte 0x080Bu // 0x202C
let REG_MC_VM_AGP_BASE              = regByte 0x080Cu // 0x2030
let REG_MC_VM_SYS_APER_LOW          = regByte 0x080Du // 0x2034
let REG_MC_VM_SYS_APER_HIGH         = regByte 0x080Eu // 0x2038
let REG_MC_VM_SYS_APER_DEFAULT      = regByte 0x080Fu // 0x203C
let REG_MC_VM_FB_OFFSET             = regByte 0x081Au // 0x2068

// GMC v8.0 L2 / VM / PTE bitfields
let VM_L2_CNTL_ENABLE_L2            = 0x00000001u
let VM_L2_CNTL_FRAG_PROC            = 0x00000002u
let VM_L2_CNTL_PDE0_TAG_MODE        = 0x00000004u
let VM_L2_CNTL_PTE_LRU_UPDATE       = 0x00000200u
let VM_L2_CNTL_PDE0_LRU_UPDATE      = 0x00000400u
let VM_L2_CNTL_QUEUE_SIZE_7         = 0x00038000u
let VM_L2_CNTL_CTX1_IDENTITY_MODE   = 0x00080000u
let VM_L2_CNTL_DEFAULT =
    VM_L2_CNTL_ENABLE_L2 ||| VM_L2_CNTL_FRAG_PROC ||| VM_L2_CNTL_PDE0_TAG_MODE |||
    VM_L2_CNTL_PTE_LRU_UPDATE ||| VM_L2_CNTL_PDE0_LRU_UPDATE |||
    VM_L2_CNTL_QUEUE_SIZE_7 ||| VM_L2_CNTL_CTX1_IDENTITY_MODE

let VM_L2_CNTL2_INV_ALL_L1_TLBS     = 0x00000001u
let VM_L2_CNTL2_INV_L2_CACHE        = 0x00000002u
let VM_L2_CNTL3_DEFAULT             = 0x00120004u // BIGK_ASSOC | FRAG_SIZE=4 | BANK_SELECT=4

let VM_CONTEXT0_CNTL_ENABLE         = 0x00000001u
let VM_CONTEXT0_CNTL_FAULT_ENABLE   = 0x00000010u

let AMDGPU_PTE_VALID                = 0x00000001UL
let AMDGPU_PTE_SYSTEM               = 0x00000002UL
let AMDGPU_PTE_SNOOPED              = 0x00000004UL
let AMDGPU_PTE_READABLE             = 0x00000020UL
let AMDGPU_PTE_WRITEABLE            = 0x00000040UL
let AMDGPU_PTE_GART_RW =
    AMDGPU_PTE_VALID ||| AMDGPU_PTE_SYSTEM ||| AMDGPU_PTE_SNOOPED |||
    AMDGPU_PTE_READABLE ||| AMDGPU_PTE_WRITEABLE

// SDMA v3.0 (oss_3_0_d.h / sdma_v3_0.c)
let SDMA_ENGINE_STRIDE              = regByte 0x0200u // 0x0800 between SDMA0 and SDMA1
let REG_SDMA0_UCODE_ADDR            = regByte 0x3400u // 0xD000
let REG_SDMA0_UCODE_DATA            = regByte 0x3401u // 0xD004
let REG_SDMA0_CNTL                  = regByte 0x3404u // 0xD010
let REG_SDMA0_F32_CNTL              = regByte 0x3408u // 0xD020
let REG_SDMA0_STATUS_REG            = regByte 0x340Du // 0xD034
let REG_SDMA0_GFX_RB_CNTL           = regByte 0x3480u // 0xD200
let REG_SDMA0_GFX_RB_BASE           = regByte 0x3481u // 0xD204
let REG_SDMA0_GFX_RB_BASE_HI        = regByte 0x3482u // 0xD208
let REG_SDMA0_GFX_RB_RPTR           = regByte 0x3483u // 0xD20C
let REG_SDMA0_GFX_RB_WPTR           = regByte 0x3484u // 0xD210
let REG_SDMA0_GFX_RB_WPTR_POLL_CNTL = regByte 0x3485u // 0xD214
let REG_SDMA0_GFX_RB_WPTR_POLL_HI   = regByte 0x3486u // 0xD218
let REG_SDMA0_GFX_RB_WPTR_POLL_LO   = regByte 0x3487u // 0xD21C
let REG_SDMA0_GFX_RB_RPTR_ADDR_HI   = regByte 0x3488u // 0xD220
let REG_SDMA0_GFX_RB_RPTR_ADDR_LO   = regByte 0x3489u // 0xD224
let REG_SDMA0_GFX_IB_CNTL           = regByte 0x348Au // 0xD228
let REG_SDMA0_GFX_DOORBELL          = regByte 0x3492u // 0xD248

let SDMA_F32_HALT                   = 0x00000001u
let SDMA_STATUS_IDLE                = 0x00000001u
let SDMA_RB_ENABLE                  = 0x00000001u
let SDMA_RB_RPTR_WB_ENABLE          = 0x00001000u
let SDMA_DOORBELL_ENABLE            = 0x10000000u
let SDMA0_DOORBELL_INDEX            = 0x1E0u // dword index 0x1E0 -> byte 0x780 in BAR2
let SDMA0_DOORBELL_BYTE_OFF         = SDMA0_DOORBELL_INDEX * 4u

// SDMA v3.0 Packet Opcodes (vi_sdma_pkt_open.h)
let SDMA_OPCODE_NOP                 = 0u
let SDMA_OPCODE_COPY                = 1u
let SDMA_COPY_SUB_OPCODE_LINEAR     = 0u
let SDMA_OPCODE_WRITE               = 2u
let SDMA_OPCODE_INDIRECT_BUFFER     = 4u
let SDMA_OPCODE_FENCE               = 5u
let SDMA_OPCODE_TRAP                = 6u
let SDMA_OPCODE_POLL_REGMEM         = 8u
let SDMA_OPCODE_CONSTANT_FILL       = 11u

// GFX v8.0 / CP / MEC (gfx_8_0_d.h / gfx_v8_0.c / vid.h)
let REG_GRBM_STATUS2                = regByte 0x2002u // 0x8008
let REG_GRBM_STATUS                 = regByte 0x2004u // 0x8010
let REG_CP_MEC_CNTL                 = regByte 0x20D5u // 0x8354
let REG_CP_ME_CNTL                  = regByte 0x21B6u // 0x86D8
let REG_CP_RB0_RPTR                 = regByte 0x21C0u // 0x8700
let REG_CP_RB_WPTR_DELAY            = regByte 0x21C1u // 0x8704
let REG_CP_RB0_BASE                 = regByte 0x3040u // 0xC100
let REG_CP_RB0_CNTL                 = regByte 0x3041u // 0xC104
let REG_CP_RB0_RPTR_ADDR            = regByte 0x3043u // 0xC10C
let REG_CP_RB0_RPTR_ADDR_HI         = regByte 0x3044u // 0xC110
let REG_CP_RB_VMID                  = regByte 0x3051u // 0xC144
let REG_CP_RB0_WPTR                 = regByte 0x3054u // 0xC150
let REG_CP_RB_DOORBELL_CONTROL      = regByte 0x3059u // 0xC164
let REG_CP_RB0_BASE_HI              = regByte 0x30B1u // 0xC2C4
let REG_SCRATCH_REG0                = regByte 0xC100u // 0x30400

// MEC Compute HQD (Pipe 0 Queue 0)
let REG_CP_HQD_ACTIVE               = regByte 0x3247u // 0xC91C
let REG_CP_HQD_VMID                 = regByte 0x3248u // 0xC920
let REG_CP_HQD_PQ_BASE              = regByte 0x324Du // 0xC934
let REG_CP_HQD_PQ_BASE_HI           = regByte 0x324Eu // 0xC938
let REG_CP_HQD_PQ_RPTR              = regByte 0x324Fu // 0xC93C
let REG_CP_HQD_PQ_RPTR_REPORT_LO    = regByte 0x3250u // 0xC940
let REG_CP_HQD_PQ_RPTR_REPORT_HI    = regByte 0x3251u // 0xC944
let REG_CP_HQD_PQ_WPTR              = regByte 0x3254u // 0xC950
let REG_CP_HQD_PQ_CONTROL           = regByte 0x3255u // 0xC954
let REG_CP_HQD_PQ_DOORBELL_CONTROL  = regByte 0x3259u // 0xC964

let MEC_DOORBELL_INDEX              = 0x100u // dword index 0x100 -> byte 0x400 in BAR2
let MEC_DOORBELL_BYTE_OFF           = MEC_DOORBELL_INDEX * 4u

let GRBM_STATUS_GUI_ACTIVE          = 0x80000000u
let GRBM_STATUS_CP_BUSY             = 0x20000000u
let GRBM_STATUS_BUSY_MASK           = GRBM_STATUS_GUI_ACTIVE ||| GRBM_STATUS_CP_BUSY
let CP_ME_CNTL_HALT_ALL             = 0x1C000000u // ME_HALT (28) | PFP_HALT (27) | CE_HALT (26)
let CP_MEC_CNTL_HALT_ALL            = 0x50000000u // MEC_ME1_HALT (30) | MEC_ME2_HALT (28)

// PM4 Type-3 Opcodes & SH/UCONFIG Register Offsets (vid.h)
let PACKET3_NOP                     = 0x10u
let PACKET3_DISPATCH_DIRECT         = 0x15u
let PACKET3_WAIT_REG_MEM            = 0x3Cu
let PACKET3_INDIRECT_BUFFER         = 0x3Fu
let PACKET3_EVENT_WRITE             = 0x46u
let PACKET3_RELEASE_MEM             = 0x49u
let PACKET3_DMA_DATA                = 0x50u
let PACKET3_ACQUIRE_MEM             = 0x58u
let PACKET3_SET_SH_REG              = 0x76u
let PACKET3_SET_UCONFIG_REG         = 0x79u

let PACKET3_NOP_WORD                = 0xFFFF1000u
let PACKET3_SHADER_TYPE_COMPUTE     = 0x00000002u

// SH registers relative to PACKET3_SET_SH_REG_START (0x2C00)
let SH_COMPUTE_NUM_THREAD_X         = 0x0207u // 0x2E07
let SH_COMPUTE_NUM_THREAD_Y         = 0x0208u // 0x2E08
let SH_COMPUTE_NUM_THREAD_Z         = 0x0209u // 0x2E09
let SH_COMPUTE_PGM_LO               = 0x020Cu // 0x2E0C
let SH_COMPUTE_PGM_HI               = 0x020Du // 0x2E0D
let SH_COMPUTE_PGM_RSRC1            = 0x0212u // 0x2E12
let SH_COMPUTE_PGM_RSRC2            = 0x0213u // 0x2E13
let SH_COMPUTE_RESOURCE_LIMITS      = 0x0215u // 0x2E15
let SH_COMPUTE_USER_DATA_0          = 0x0240u // 0x2E40
let SH_COMPUTE_USER_DATA_8          = 0x0248u // 0x2E48 (Gpu.AmdBackend kernarg lo)
let SH_COMPUTE_USER_DATA_9          = 0x0249u // 0x2E49 (Gpu.AmdBackend kernarg hi)

// UCONFIG registers relative to PACKET3_SET_UCONFIG_REG_START (0xC000)
let UCONFIG_SCRATCH_REG0            = 0x0100u // 0xC100

// DCE v10.0 / v11.0 (dce_10_0_d.h / dce_v10_0.c)
let dceCrtcOffset (pipe: int) : uint32 =
    match pipe with
    | 0 -> regByte 0x0000u
    | 1 -> regByte 0x0300u
    | 2 -> regByte 0x2600u
    | 3 -> regByte 0x2900u
    | 4 -> regByte 0x2C00u
    | 5 -> regByte 0x2F00u
    | _ -> 0u

let REG_GRPH_ENABLE                 = regByte 0x1A00u // 0x6800
let REG_GRPH_CONTROL                = regByte 0x1A01u // 0x6804
let REG_GRPH_PRIMARY_SURF_LO        = regByte 0x1A04u // 0x6810
let REG_GRPH_SECONDARY_SURF_LO      = regByte 0x1A05u // 0x6814
let REG_GRPH_PITCH                  = regByte 0x1A06u // 0x6818
let REG_GRPH_PRIMARY_SURF_HI        = regByte 0x1A07u // 0x681C
let REG_GRPH_SECONDARY_SURF_HI      = regByte 0x1A08u // 0x6820
let REG_GRPH_SURFACE_OFFSET_X       = regByte 0x1A09u // 0x6824
let REG_GRPH_SURFACE_OFFSET_Y       = regByte 0x1A0Au // 0x6828
let REG_GRPH_X_START                = regByte 0x1A0Bu // 0x682C
let REG_GRPH_Y_START                = regByte 0x1A0Cu // 0x6830
let REG_GRPH_X_END                  = regByte 0x1A0Du // 0x6834
let REG_GRPH_Y_END                  = regByte 0x1A0Eu // 0x6838
let REG_GRPH_UPDATE                 = regByte 0x1A11u // 0x6844
let REG_GRPH_FLIP_CONTROL           = regByte 0x1A12u // 0x6848
let REG_VIEWPORT_SIZE               = regByte 0x1AD7u // 0x6B5C
let REG_CRTC_V_BLANK_START_END      = regByte 0x1B8Du // 0x6E34
let REG_CRTC_CONTROL                = regByte 0x1B9Cu // 0x6E70
let REG_CRTC_STATUS_FRAME_COUNT     = regByte 0x1BA9u // 0x6EA4

let CRTC_MASTER_EN                  = 0x00000001u
let CRTC_CURRENT_MASTER_EN_STATE    = 0x00010000u
let GRPH_DEPTH_32BPP                = 2u
let GRPH_FORMAT_ARGB8888            = 0u
let GRPH_UPDATE_PENDING             = 0x00000001u
let GRPH_UPDATE_LOCK                = 0x00010000u

// Ring & poll geometry
let SDMA_RING_BYTES                 = 8192
let SDMA_RING_LOG2_DWORDS           = 11u // log2(8192 / 4)
let GFX_RING_BYTES                  = 8192
let GFX_RING_DWORDS                 = GFX_RING_BYTES / 4
let GFX_RING_LOG2_QWORDS            = 10u // log2(8192 / 8)
let MEC_RING_BYTES                  = 8192
let MEC_RING_DWORDS                 = MEC_RING_BYTES / 4
let MEC_RING_LOG2_DWORDS            = 11u // log2(8192 / 4)
let POLL_LIMIT                      = 10000

// ============================================================================
// Abstract Hardware Traits (mirrors Rtw88Bus / Rtw88DmaOps)
// ============================================================================

/// Abstract BAR5 MMIO, BAR2 Doorbell, and BAR0 CPU-visible VRAM bus.
type TongaBus = {
    ReadReg32: uint32 -> uint32
    WriteReg32: uint32 -> uint32 -> unit
    ReadDoorbell32: uint32 -> uint32
    WriteDoorbell32: uint32 -> uint32 -> unit
    ReadVramBytes: uint64 -> byte[] -> int -> int -> bool
    WriteVramBytes: uint64 -> byte[] -> int -> int -> bool
    DelayUs: int -> unit
}

/// Abstract host memory DMA & barrier operations.
type TongaDmaOps = {
    ReadHostMem: HostPa -> byte[] -> int -> int -> bool
    WriteHostMem: HostPa -> byte[] -> int -> int -> bool
    Wmb: unit -> unit
    Rmb: unit -> unit
}

/// Abstract PCI configuration space access.
type TongaPciOps = {
    Read16: int -> uint16
    Write16: int -> uint16 -> unit
    Read32: int -> uint32
}

// ============================================================================
// Domain Types & Driver State
// ============================================================================

type TongaError =
    | ErrUnsupportedDevice of uint16 * uint16
    | ErrBadStrap of uint32 * uint16
    | ErrZeroVram
    | ErrAtomBiosInvalid of string
    | ErrTlbFlushTimeout
    | ErrVramIoFailed
    | ErrHostIoFailed
    | ErrSdmaTimeout of uint32 * uint32
    | ErrGfxTimeout of uint32 * uint32
    | ErrMecTimeout of uint32 * uint32
    | ErrNoActiveScanout
    | ErrPageFlipTimeout
    | ErrBadAlignment of uint64
    | ErrOutOfRange of string

type AtomBiosInfo = {
    Present: bool
    RomSizeBytes: int
    HeaderOffset: int
    FormatRev: byte
    ContentRev: byte
    MasterCmdTableOffset: uint16
    MasterDataTableOffset: uint16
    SubsystemVendorId: uint16
    SubsystemId: uint16
}

type GmcConfig = {
    VramTotalBytes: uint64
    FbBaseMc: GpuMc
    FbTopMc: GpuMc
    GartStartMc: GpuMc
    GartSizeBytes: uint64
    GartPageTableMc: GpuMc
    GartPageCount: int
}

type ScanoutInfo = {
    Pipe: int
    SurfaceMc: GpuMc
    VramOffset: uint64
    Width: int
    Height: int
    PitchPixels: int
    PitchBytes: int
    DepthBpp: int
    Linear: bool
    FrameCount: uint32
}

/// Compute dispatch specification matching Gpu.AmdBackend.DispatchMetadata.
type ComputeDispatch = {
    ShaderMc: GpuMc
    KernargMc: GpuMc
    PgmRsrc1: uint32
    PgmRsrc2: uint32
    LocalX: uint32
    LocalY: uint32
    LocalZ: uint32
    GridX: uint32
    GridY: uint32
    GridZ: uint32
    UseMec: bool
}

/// Mutable per-device driver state (zero module-level mutable state).
type TongaState = {
    Chip: ChipInfo
    Bus: TongaBus
    Dma: TongaDmaOps
    AtomBios: AtomBiosInfo
    mutable Gmc: GmcConfig
    mutable SdmaRingMc: GpuMc
    mutable SdmaRptrWbMc: GpuMc
    mutable SdmaFenceMc: GpuMc
    mutable CopyRingWriteBytes: uint32
    mutable CopyFenceSeq: uint32
    mutable SdmaReady: bool
    mutable GfxRingMc: GpuMc
    mutable GfxRptrWbMc: GpuMc
    mutable GfxFenceMc: GpuMc
    mutable GfxWriteDwords: uint32
    mutable GfxFenceSeq: uint32
    mutable GfxReady: bool
    mutable MecRingMc: GpuMc
    mutable MecRptrWbMc: GpuMc
    mutable MecFenceMc: GpuMc
    mutable MecWriteDwords: uint32
    mutable MecFenceSeq: uint32
    mutable MecReady: bool
    mutable ActiveScanout: ScanoutInfo option
    Scratch4: byte[]
    Scratch8: byte[]
    RingScratch: byte[]
}

// ============================================================================
// Pure Little-Endian Byte Helpers (zero allocations)
// ============================================================================

let inline private putLe32 (buf: byte[]) (off: int) (v: uint32) =
    buf.[off]     <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let inline private getLe32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let inline private putLe64 (buf: byte[]) (off: int) (v: uint64) =
    putLe32 buf off (uint32 (v &&& 0xFFFFFFFFUL))
    putLe32 buf (off + 4) (uint32 (v >>> 32))

let inline private readVramU32 (state: TongaState) (vramOff: uint64) : uint32 =
    if state.Bus.ReadVramBytes vramOff state.Scratch4 0 4 then getLe32 state.Scratch4 0 else 0u

let inline private writeVramU32 (state: TongaState) (vramOff: uint64) (v: uint32) : bool =
    putLe32 state.Scratch4 0 v
    state.Bus.WriteVramBytes vramOff state.Scratch4 0 4

let inline private writeVramU64 (state: TongaState) (vramOff: uint64) (v: uint64) : bool =
    putLe64 state.Scratch8 0 v
    state.Bus.WriteVramBytes vramOff state.Scratch8 0 8

// ============================================================================
// Indirect Register Access (SMC / PCIE / MM) & Read-Only AtomBIOS Parser
// ============================================================================

let readSmcReg (bus: TongaBus) (smcOff: uint32) : uint32 =
    bus.WriteReg32 REG_SMC_IND_INDEX_0 smcOff
    bus.ReadReg32 REG_SMC_IND_DATA_0

let writeSmcReg (bus: TongaBus) (smcOff: uint32) (value: uint32) =
    bus.WriteReg32 REG_SMC_IND_INDEX_0 smcOff
    bus.WriteReg32 REG_SMC_IND_DATA_0 value

let readPcieReg (bus: TongaBus) (pcieOff: uint32) : uint32 =
    bus.WriteReg32 REG_PCIE_INDEX pcieOff
    bus.ReadReg32 REG_PCIE_DATA

let writePcieReg (bus: TongaBus) (pcieOff: uint32) (value: uint32) =
    bus.WriteReg32 REG_PCIE_INDEX pcieOff
    bus.WriteReg32 REG_PCIE_DATA value

let readMmIndirect (bus: TongaBus) (regOff: uint32) : uint32 =
    bus.WriteReg32 REG_MM_INDEX_HI 0u
    bus.WriteReg32 REG_MM_INDEX regOff
    bus.ReadReg32 REG_MM_DATA

/// Read-only AtomBIOS ROM header parser via mmROM_INDEX / mmROM_DATA.
/// Strictly read-only: NEVER executes any AtomBIOS command table / bytecode.
let readAtomBiosHeader (bus: TongaBus) : Result<AtomBiosInfo, TongaError> =
    let savedIndex = bus.ReadReg32 REG_ROM_INDEX
    let rdDword (byteOff: uint32) =
        bus.WriteReg32 REG_ROM_INDEX (byteOff &&& 0xFFFFFFFCu)
        bus.ReadReg32 REG_ROM_DATA
    let rdU16 (byteOff: uint32) =
        let w = rdDword byteOff
        let shift = int (byteOff &&& 3u) * 8
        if shift <= 16 then uint16 ((w >>> shift) &&& 0xFFFFu)
        else
            let hi = rdDword (byteOff + 4u)
            uint16 (((w >>> 24) &&& 0xFFu) ||| ((hi &&& 0xFFu) <<< 8))
    let first = rdDword 0u
    let second = rdDword 4u
    let res =
        if first = 0xFFFFFFFFu && second = 0xFFFFFFFFu then
            Ok { Present = false; RomSizeBytes = 0; HeaderOffset = 0
                 FormatRev = 0uy; ContentRev = 0uy
                 MasterCmdTableOffset = 0us; MasterDataTableOffset = 0us
                 SubsystemVendorId = 0us; SubsystemId = 0us }
        elif (first &&& 0xFFFFu) <> 0xAA55u then
            Error (ErrAtomBiosInvalid "missing 0xAA55 ROM signature")
        else
            let blocks512 = int ((first >>> 16) &&& 0xFFu)
            let romBytes = if blocks512 > 0 then blocks512 * 512 else 65536
            let hdrOff = int (rdU16 0x48u)
            if hdrOff < 0x4A || hdrOff + 36 > romBytes then
                Error (ErrAtomBiosInvalid "ATOM header offset out of range")
            else
                let atomSig = rdDword (uint32 (hdrOff + 4))
                if atomSig <> 0x4D4F5441u then // "ATOM" little-endian
                    Error (ErrAtomBiosInvalid "missing ATOM header signature")
                else
                    let commonHdr = rdDword (uint32 hdrOff)
                    let fmtRev = byte ((commonHdr >>> 16) &&& 0xFFu)
                    let cntRev = byte ((commonHdr >>> 24) &&& 0xFFu)
                    let svid = rdU16 (uint32 (hdrOff + 24))
                    let ssid = rdU16 (uint32 (hdrOff + 26))
                    let cmdTbl = rdU16 (uint32 (hdrOff + 30))
                    let dataTbl = rdU16 (uint32 (hdrOff + 32))
                    Ok { Present = true; RomSizeBytes = romBytes; HeaderOffset = hdrOff
                         FormatRev = fmtRev; ContentRev = cntRev
                         MasterCmdTableOffset = cmdTbl; MasterDataTableOffset = dataTbl
                         SubsystemVendorId = svid; SubsystemId = ssid }
    bus.WriteReg32 REG_ROM_INDEX savedIndex
    res

// ============================================================================
// Device Probe & Initialization
// ============================================================================

let probe (pci: TongaPciOps) (bus: TongaBus) (dma: TongaDmaOps) : Result<TongaState, TongaError> =
    let vid = pci.Read16 PCI_CFG_VENDOR_ID
    let did = pci.Read16 PCI_CFG_DEVICE_ID
    match classifyPciId vid did with
    | None -> Error (ErrUnsupportedDevice (vid, did))
    | Some chip ->
        let cmd = pci.Read16 PCI_CFG_COMMAND
        let needCmd = cmd ||| PCI_CMD_MEM ||| PCI_CMD_BUS_MASTER
        if needCmd <> cmd then pci.Write16 PCI_CFG_COMMAND needCmd
        let strap = bus.ReadReg32 REG_CC_DRM_ID_STRAPS
        if strap <> 0u && (strap &&& 0xFFFFu) <> uint32 did then
            Error (ErrBadStrap (strap, did))
        else
            let vramMiB = uint64 (bus.ReadReg32 REG_CONFIG_MEMSIZE)
            if vramMiB = 0UL || vramMiB > 65536UL then
                Error ErrZeroVram
            else
                let vramBytes = vramMiB * 1048576UL
                let fbLoc = bus.ReadReg32 REG_MC_VM_FB_LOCATION
                let fbBase = uint64 (fbLoc &&& 0xFFFFu) <<< 24
                let fbTop = ((uint64 ((fbLoc >>> 16) &&& 0xFFFFu) + 1UL) <<< 24) - 1UL
                let resolvedTop = if fbTop > fbBase then fbTop else fbBase + vramBytes - 1UL
                match readAtomBiosHeader bus with
                | Error e -> Error e
                | Ok atom ->
                    let gmc = {
                        VramTotalBytes = vramBytes
                        FbBaseMc = GpuMc fbBase
                        FbTopMc = GpuMc resolvedTop
                        GartStartMc = GpuMc (resolvedTop + 1UL)
                        GartSizeBytes = 0UL
                        GartPageTableMc = GpuMc fbBase
                        GartPageCount = 0
                    }
                    Ok {
                        Chip = chip
                        Bus = bus
                        Dma = dma
                        AtomBios = atom
                        Gmc = gmc
                        SdmaRingMc = GpuMc 0UL
                        SdmaRptrWbMc = GpuMc 0UL
                        SdmaFenceMc = GpuMc 0UL
                        CopyRingWriteBytes = 0u
                        CopyFenceSeq = 0u
                        SdmaReady = false
                        GfxRingMc = GpuMc 0UL
                        GfxRptrWbMc = GpuMc 0UL
                        GfxFenceMc = GpuMc 0UL
                        GfxWriteDwords = 0u
                        GfxFenceSeq = 0u
                        GfxReady = false
                        MecRingMc = GpuMc 0UL
                        MecRptrWbMc = GpuMc 0UL
                        MecFenceMc = GpuMc 0UL
                        MecWriteDwords = 0u
                        MecFenceSeq = 0u
                        MecReady = false
                        ActiveScanout = None
                        Scratch4 = Array.zeroCreate<byte> 4
                        Scratch8 = Array.zeroCreate<byte> 8
                        RingScratch = Array.zeroCreate<byte> 256
                    }

// ============================================================================
// GMC v8.0: GART / VM Context 0 Page-Table Setup & TLB Invalidation
// ============================================================================

let gmcFlushTlb (state: TongaState) (vmidBits: uint32) : Result<unit, TongaError> =
    state.Bus.WriteReg32 REG_VM_INVALIDATE_REQUEST vmidBits
    let mutable tries = 0
    let mutable acked = false
    while not acked && tries < POLL_LIMIT do
        if (state.Bus.ReadReg32 REG_VM_INVALIDATE_RESPONSE &&& vmidBits) = vmidBits then
            acked <- true
        else
            state.Bus.DelayUs 1
            tries <- tries + 1
    if acked then Ok () else Error ErrTlbFlushTimeout

/// Configure GMC v8.0 VM Context 0 GART aperture and page table in VRAM.
let initGmcGart (state: TongaState) (gartStart: GpuMc) (pageCount: int) (ptVramOff: uint64) : Result<unit, TongaError> =
    if pageCount <= 0 || (mcRaw gartStart &&& 0xFFFUL) <> 0UL || (ptVramOff &&& 0xFFFUL) <> 0UL then
        Error (ErrBadAlignment (mcRaw gartStart))
    else
        let gartBytes = uint64 pageCount * 4096UL
        let ptMc = mcAdd state.Gmc.FbBaseMc ptVramOff
        // Clear GART page table entries in VRAM first.
        let mutable ok = true
        let mutable i = 0
        while ok && i < pageCount do
            ok <- writeVramU64 state (ptVramOff + uint64 i * 8UL) 0UL
            i <- i + 1
        if not ok then Error ErrVramIoFailed
        else
            let startPage = uint32 (mcRaw gartStart >>> 12)
            let endPage = uint32 ((mcRaw gartStart + gartBytes) >>> 12) - 1u
            let ptBasePage = uint32 (mcRaw ptMc >>> 12)
            let bus = state.Bus
            // Enable L2 cache and invalidate stale entries (gmc_v8_0_gart_enable).
            bus.WriteReg32 REG_VM_L2_CNTL VM_L2_CNTL_DEFAULT
            bus.WriteReg32 REG_VM_L2_CNTL2 (VM_L2_CNTL2_INV_ALL_L1_TLBS ||| VM_L2_CNTL2_INV_L2_CACHE)
            bus.WriteReg32 REG_VM_L2_CNTL3 VM_L2_CNTL3_DEFAULT
            bus.WriteReg32 REG_MC_VM_SYS_APER_LOW (uint32 (mcRaw state.Gmc.FbBaseMc >>> 12))
            bus.WriteReg32 REG_MC_VM_SYS_APER_HIGH (uint32 (mcRaw state.Gmc.FbTopMc >>> 12))
            bus.WriteReg32 REG_MC_VM_SYS_APER_DEFAULT ptBasePage
            bus.WriteReg32 REG_VM_CONTEXT0_FAULT_DEFAULT ptBasePage
            bus.WriteReg32 REG_VM_CONTEXT0_PT_START_ADDR startPage
            bus.WriteReg32 REG_VM_CONTEXT0_PT_END_ADDR endPage
            bus.WriteReg32 REG_VM_CONTEXT0_PT_BASE_ADDR ptBasePage
            bus.WriteReg32 REG_VM_CONTEXT0_CNTL (VM_CONTEXT0_CNTL_ENABLE ||| VM_CONTEXT0_CNTL_FAULT_ENABLE)
            bus.WriteReg32 REG_VM_CONTEXT1_CNTL 0u
            state.Gmc <- {
                state.Gmc with
                    GartStartMc = gartStart
                    GartSizeBytes = gartBytes
                    GartPageTableMc = ptMc
                    GartPageCount = pageCount
            }
            state.Dma.Wmb ()
            gmcFlushTlb state 1u

/// Map a contiguous host physical memory run into GMC v8.0 GART starting at `firstPage`.
let gmcMapGartPages (state: TongaState) (firstPage: int) (hostBase: HostPa) (pageCount: int) : Result<GpuMc, TongaError> =
    if firstPage < 0 || pageCount <= 0 || firstPage + pageCount > state.Gmc.GartPageCount then
        Error (ErrOutOfRange "GART page range")
    elif (hostPaRaw hostBase &&& 0xFFFUL) <> 0UL then
        Error (ErrBadAlignment (hostPaRaw hostBase))
    else
        let ptVramOff = mcRaw state.Gmc.GartPageTableMc - mcRaw state.Gmc.FbBaseMc
        let mutable ok = true
        let mutable i = 0
        while ok && i < pageCount do
            let pa = hostPaRaw hostBase + uint64 i * 4096UL
            let pte = (pa &&& 0x000000FFFFFFF000UL) ||| AMDGPU_PTE_GART_RW
            ok <- writeVramU64 state (ptVramOff + uint64 (firstPage + i) * 8UL) pte
            i <- i + 1
        if not ok then Error ErrVramIoFailed
        else
            state.Dma.Wmb ()
            match gmcFlushTlb state 1u with
            | Error e -> Error e
            | Ok () -> Ok (mcAdd state.Gmc.GartStartMc (uint64 firstPage * 4096UL))

// ============================================================================
// SDMA v3.0: Ring Bringup, Linear Copy, Constant Fill & Fence
// ============================================================================

/// Initialize SDMA0 ring in VRAM at `ringVramOff` (8 KiB ring + 4 KiB WB/fence page).
let initSdma3 (state: TongaState) (ringVramOff: uint64) (wbVramOff: uint64) : Result<unit, TongaError> =
    if (ringVramOff &&& 0xFFUL) <> 0UL || (wbVramOff &&& 0x3FUL) <> 0UL then
        Error (ErrBadAlignment ringVramOff)
    else
        let ringMc = mcAdd state.Gmc.FbBaseMc ringVramOff
        let rptrWbMc = mcAdd state.Gmc.FbBaseMc wbVramOff
        let fenceMc = mcAdd rptrWbMc 16UL
        if not (writeVramU32 state wbVramOff 0u && writeVramU32 state (wbVramOff + 16UL) 0u) then
            Error ErrVramIoFailed
        else
            let bus = state.Bus
            // Halt F32 while programming RB registers (sdma_v3_0_gfx_resume).
            let f32 = bus.ReadReg32 REG_SDMA0_F32_CNTL
            bus.WriteReg32 REG_SDMA0_F32_CNTL (f32 ||| SDMA_F32_HALT)
            bus.WriteReg32 REG_SDMA0_GFX_RB_CNTL (SDMA_RING_LOG2_DWORDS <<< 1)
            bus.WriteReg32 REG_SDMA0_GFX_RB_RPTR 0u
            bus.WriteReg32 REG_SDMA0_GFX_RB_WPTR 0u
            bus.WriteReg32 REG_SDMA0_GFX_RB_RPTR_ADDR_LO (mcLo32 rptrWbMc)
            bus.WriteReg32 REG_SDMA0_GFX_RB_RPTR_ADDR_HI (mcHi32 rptrWbMc)
            bus.WriteReg32 REG_SDMA0_GFX_RB_BASE (uint32 (mcRaw ringMc >>> 8))
            bus.WriteReg32 REG_SDMA0_GFX_RB_BASE_HI (uint32 (mcRaw ringMc >>> 40))
            bus.WriteReg32 REG_BIF_DOORBELL_APER_EN (bus.ReadReg32 REG_BIF_DOORBELL_APER_EN ||| 1u)
            bus.WriteReg32 REG_SDMA0_GFX_DOORBELL (SDMA0_DOORBELL_INDEX ||| SDMA_DOORBELL_ENABLE)
            bus.WriteReg32 REG_SDMA0_GFX_IB_CNTL 1u
            bus.WriteReg32 REG_SDMA0_GFX_RB_CNTL
                ((SDMA_RING_LOG2_DWORDS <<< 1) ||| SDMA_RB_RPTR_WB_ENABLE ||| SDMA_RB_ENABLE)
            bus.WriteReg32 REG_SDMA0_F32_CNTL (f32 &&& ~~~SDMA_F32_HALT)
            state.SdmaRingMc <- ringMc
            state.SdmaRptrWbMc <- rptrWbMc
            state.SdmaFenceMc <- fenceMc
            state.CopyRingWriteBytes <- 0u
            state.CopyFenceSeq <- 0u
            state.SdmaReady <- true
            Ok ()

let private sdmaWriteDwords (state: TongaState) (count: int) : bool =
    let ringVramBase = mcRaw state.SdmaRingMc - mcRaw state.Gmc.FbBaseMc
    let ringMask = uint32 (SDMA_RING_BYTES - 1)
    let mutable ok = true
    let mutable i = 0
    while ok && i < count do
        let byteOff = (state.CopyRingWriteBytes + uint32 (i * 4)) &&& ringMask
        let w = getLe32 state.RingScratch (i * 4)
        ok <- writeVramU32 state (ringVramBase + uint64 byteOff) w
        i <- i + 1
    if ok then
        state.CopyRingWriteBytes <- (state.CopyRingWriteBytes + uint32 (count * 4)) &&& ringMask
    ok

let private sdmaRingDoorbell (state: TongaState) =
    state.Dma.Wmb ()
    state.Bus.WriteReg32 REG_SDMA0_GFX_RB_WPTR state.CopyRingWriteBytes
    state.Bus.WriteDoorbell32 SDMA0_DOORBELL_BYTE_OFF state.CopyRingWriteBytes

let waitSdmaFence (state: TongaState) (targetSeq: uint32) : Result<unit, TongaError> =
    let fenceOff = mcRaw state.SdmaFenceMc - mcRaw state.Gmc.FbBaseMc
    let mutable tries = 0
    let mutable done_ = false
    let mutable seen = 0u
    while not done_ && tries < POLL_LIMIT do
        state.Dma.Rmb ()
        seen <- readVramU32 state fenceOff
        if seen = targetSeq then done_ <- true
        else
            state.Bus.DelayUs 1
            tries <- tries + 1
    if done_ then Ok () else Error (ErrSdmaTimeout (targetSeq, seen))

/// Submit a zero-copy SDMA v3.0 linear copy + fence and wait for completion.
/// Works identically for VRAM<->VRAM, GART(Host)<->VRAM, and GART<->GART transfers.
let sdmaCopyLinear (state: TongaState) (src: GpuMc) (dst: GpuMc) (byteCount: uint32) : Result<uint32, TongaError> =
    if not state.SdmaReady then Error (ErrOutOfRange "SDMA3 not initialized")
    elif byteCount = 0u || byteCount > 0x001FFFFFu then Error (ErrOutOfRange "SDMA3 linear copy byteCount")
    else
        let seq = state.CopyFenceSeq + 1u
        state.CopyFenceSeq <- seq
        let buf = state.RingScratch
        // SDMA_OPCODE_COPY (linear): 7 dwords
        putLe32 buf 0 (SDMA_OPCODE_COPY ||| (SDMA_COPY_SUB_OPCODE_LINEAR <<< 8))
        putLe32 buf 4 byteCount
        putLe32 buf 8 0u
        putLe32 buf 12 (mcLo32 src)
        putLe32 buf 16 (mcHi32 src)
        putLe32 buf 20 (mcLo32 dst)
        putLe32 buf 24 (mcHi32 dst)
        // SDMA_OPCODE_FENCE: 4 dwords
        putLe32 buf 28 SDMA_OPCODE_FENCE
        putLe32 buf 32 (mcLo32 state.SdmaFenceMc)
        putLe32 buf 36 (mcHi32 state.SdmaFenceMc)
        putLe32 buf 40 seq
        // 1 NOP to keep 12-dword packet alignment
        putLe32 buf 44 SDMA_OPCODE_NOP
        if not (sdmaWriteDwords state 12) then Error ErrVramIoFailed
        else
            sdmaRingDoorbell state
            match waitSdmaFence state seq with
            | Error e -> Error e
            | Ok () -> Ok seq

/// Submit an SDMA v3.0 constant 32-bit dword fill + fence and wait for completion.
let sdmaConstantFill (state: TongaState) (dst: GpuMc) (fillDword: uint32) (byteCount: uint32) : Result<uint32, TongaError> =
    if not state.SdmaReady then Error (ErrOutOfRange "SDMA3 not initialized")
    elif byteCount = 0u || (byteCount &&& 3u) <> 0u || byteCount > 0x001FFFFCu then
        Error (ErrOutOfRange "SDMA3 fill byteCount")
    else
        let seq = state.CopyFenceSeq + 1u
        state.CopyFenceSeq <- seq
        let buf = state.RingScratch
        // SDMA_OPCODE_CONSTANT_FILL (fillsize = 2 -> 32-bit dword): 5 dwords
        putLe32 buf 0 (SDMA_OPCODE_CONSTANT_FILL ||| (2u <<< 30))
        putLe32 buf 4 (mcLo32 dst)
        putLe32 buf 8 (mcHi32 dst)
        putLe32 buf 12 fillDword
        putLe32 buf 16 byteCount
        // SDMA_OPCODE_FENCE: 4 dwords
        putLe32 buf 20 SDMA_OPCODE_FENCE
        putLe32 buf 24 (mcLo32 state.SdmaFenceMc)
        putLe32 buf 28 (mcHi32 state.SdmaFenceMc)
        putLe32 buf 32 seq
        // Pad to 12 dwords
        putLe32 buf 36 SDMA_OPCODE_NOP
        putLe32 buf 40 SDMA_OPCODE_NOP
        putLe32 buf 44 SDMA_OPCODE_NOP
        if not (sdmaWriteDwords state 12) then Error ErrVramIoFailed
        else
            sdmaRingDoorbell state
            match waitSdmaFence state seq with
            | Error e -> Error e
            | Ok () -> Ok seq

// ============================================================================
// GFX v8.0: PM4 Type-3 Primary Ring & Compute MEC Ring Bringup + Dispatch
// ============================================================================

let inline pm4Header (opcode: uint32) (bodyDwords: int) (computeType: bool) : uint32 =
    let countField = uint32 (bodyDwords - 1) &&& 0x3FFFu
    let shaderBit = if computeType then PACKET3_SHADER_TYPE_COMPUTE else 0u
    0xC0000000u ||| (countField <<< 16) ||| ((opcode &&& 0xFFu) <<< 8) ||| shaderBit

/// Initialize GFX v8.0 primary PM4 ring (CP_RB0_*).
let initGfx8Ring (state: TongaState) (ringVramOff: uint64) (wbVramOff: uint64) : Result<unit, TongaError> =
    if (ringVramOff &&& 0xFFUL) <> 0UL || (wbVramOff &&& 0x3FUL) <> 0UL then
        Error (ErrBadAlignment ringVramOff)
    else
        let ringMc = mcAdd state.Gmc.FbBaseMc ringVramOff
        let rptrWbMc = mcAdd state.Gmc.FbBaseMc wbVramOff
        let fenceMc = mcAdd rptrWbMc 16UL
        if not (writeVramU32 state wbVramOff 0u && writeVramU32 state (wbVramOff + 16UL) 0u) then
            Error ErrVramIoFailed
        else
            let bus = state.Bus
            let me = bus.ReadReg32 REG_CP_ME_CNTL
            bus.WriteReg32 REG_CP_ME_CNTL (me ||| CP_ME_CNTL_HALT_ALL)
            bus.WriteReg32 REG_CP_RB_WPTR_DELAY 0u
            bus.WriteReg32 REG_CP_RB_VMID 0u
            bus.WriteReg32 REG_CP_RB_DOORBELL_CONTROL 0u
            bus.WriteReg32 REG_CP_RB0_CNTL (GFX_RING_LOG2_QWORDS ||| ((GFX_RING_LOG2_QWORDS - 2u) <<< 8))
            bus.WriteReg32 REG_CP_RB0_RPTR_ADDR (mcLo32 rptrWbMc)
            bus.WriteReg32 REG_CP_RB0_RPTR_ADDR_HI (mcHi32 rptrWbMc)
            bus.WriteReg32 REG_CP_RB0_BASE (uint32 (mcRaw ringMc >>> 8))
            bus.WriteReg32 REG_CP_RB0_BASE_HI (uint32 (mcRaw ringMc >>> 40))
            bus.WriteReg32 REG_CP_RB0_WPTR 0u
            bus.WriteReg32 REG_CP_ME_CNTL (me &&& ~~~CP_ME_CNTL_HALT_ALL)
            state.GfxRingMc <- ringMc
            state.GfxRptrWbMc <- rptrWbMc
            state.GfxFenceMc <- fenceMc
            state.GfxWriteDwords <- 0u
            state.GfxFenceSeq <- 0u
            state.GfxReady <- true
            Ok ()

/// Initialize GFX v8.0 Compute MEC ring (Pipe 0 Queue 0 HQD).
let initMec8Ring (state: TongaState) (ringVramOff: uint64) (wbVramOff: uint64) : Result<unit, TongaError> =
    if (ringVramOff &&& 0xFFUL) <> 0UL || (wbVramOff &&& 0x3FUL) <> 0UL then
        Error (ErrBadAlignment ringVramOff)
    else
        let ringMc = mcAdd state.Gmc.FbBaseMc ringVramOff
        let rptrWbMc = mcAdd state.Gmc.FbBaseMc wbVramOff
        let fenceMc = mcAdd rptrWbMc 16UL
        if not (writeVramU32 state wbVramOff 0u && writeVramU32 state (wbVramOff + 16UL) 0u) then
            Error ErrVramIoFailed
        else
            let bus = state.Bus
            let mec = bus.ReadReg32 REG_CP_MEC_CNTL
            bus.WriteReg32 REG_CP_MEC_CNTL (mec ||| CP_MEC_CNTL_HALT_ALL)
            bus.WriteReg32 REG_SRBM_GFX_CNTL 0u // ME=0, PIPE=0, QUEUE=0
            bus.WriteReg32 REG_CP_HQD_ACTIVE 0u
            bus.WriteReg32 REG_CP_HQD_VMID 0u
            bus.WriteReg32 REG_CP_HQD_PQ_BASE (uint32 (mcRaw ringMc >>> 8))
            bus.WriteReg32 REG_CP_HQD_PQ_BASE_HI (uint32 (mcRaw ringMc >>> 40))
            bus.WriteReg32 REG_CP_HQD_PQ_RPTR 0u
            bus.WriteReg32 REG_CP_HQD_PQ_WPTR 0u
            bus.WriteReg32 REG_CP_HQD_PQ_RPTR_REPORT_LO (mcLo32 rptrWbMc)
            bus.WriteReg32 REG_CP_HQD_PQ_RPTR_REPORT_HI (mcHi32 rptrWbMc)
            bus.WriteReg32 REG_CP_HQD_PQ_CONTROL (MEC_RING_LOG2_DWORDS ||| (1u <<< 27))
            bus.WriteReg32 REG_CP_HQD_PQ_DOORBELL_CONTROL ((MEC_DOORBELL_INDEX <<< 2) ||| (1u <<< 30))
            bus.WriteReg32 REG_CP_HQD_ACTIVE 1u
            bus.WriteReg32 REG_CP_MEC_CNTL (mec &&& ~~~CP_MEC_CNTL_HALT_ALL)
            state.MecRingMc <- ringMc
            state.MecRptrWbMc <- rptrWbMc
            state.MecFenceMc <- fenceMc
            state.MecWriteDwords <- 0u
            state.MecFenceSeq <- 0u
            state.MecReady <- true
            Ok ()

let private ringWritePm4 (state: TongaState) (useMec: bool) (dwordsCount: int) : bool =
    let ringMc = if useMec then state.MecRingMc else state.GfxRingMc
    let ringVramBase = mcRaw ringMc - mcRaw state.Gmc.FbBaseMc
    let ringMask = uint32 ((if useMec then MEC_RING_DWORDS else GFX_RING_DWORDS) - 1)
    let wptr = if useMec then state.MecWriteDwords else state.GfxWriteDwords
    let mutable ok = true
    let mutable i = 0
    while ok && i < dwordsCount do
        let dwIdx = (wptr + uint32 i) &&& ringMask
        let w = getLe32 state.RingScratch (i * 4)
        ok <- writeVramU32 state (ringVramBase + uint64 dwIdx * 4UL) w
        i <- i + 1
    if ok then
        let nextWptr = (wptr + uint32 dwordsCount) &&& ringMask
        if useMec then state.MecWriteDwords <- nextWptr else state.GfxWriteDwords <- nextWptr
    ok

let private waitComputeFence (state: TongaState) (useMec: bool) (targetSeq: uint32) : Result<unit, TongaError> =
    let fenceMc = if useMec then state.MecFenceMc else state.GfxFenceMc
    let fenceOff = mcRaw fenceMc - mcRaw state.Gmc.FbBaseMc
    let mutable tries = 0
    let mutable done_ = false
    let mutable seen = 0u
    while not done_ && tries < POLL_LIMIT do
        state.Dma.Rmb ()
        seen <- readVramU32 state fenceOff
        if seen = targetSeq && (state.Bus.ReadReg32 REG_GRBM_STATUS &&& GRBM_STATUS_BUSY_MASK) = 0u then
            done_ <- true
        else
            state.Bus.DelayUs 1
            tries <- tries + 1
    if done_ then Ok ()
    elif useMec then Error (ErrMecTimeout (targetSeq, seen))
    else Error (ErrGfxTimeout (targetSeq, seen))

/// Emit a GFX v8.0 PM4 Type-3 compute dispatch + RELEASE_MEM fence on either the
/// GFX primary ring (CP_RB0) or the Compute MEC ring (CP_HQD), wired directly to
/// Gpu.AmdGcn3 / Gpu.AmdBackend's Wave64 compute ABI (kernarg in s[8:9]).
let dispatchCompute (state: TongaState) (d: ComputeDispatch) : Result<uint32, TongaError> =
    if d.UseMec && not state.MecReady then Error (ErrOutOfRange "MEC8 ring not initialized")
    elif not d.UseMec && not state.GfxReady then Error (ErrOutOfRange "GFX8 ring not initialized")
    elif (mcRaw d.ShaderMc &&& 0xFFUL) <> 0UL then Error (ErrBadAlignment (mcRaw d.ShaderMc))
    elif d.GridX = 0u || d.GridY = 0u || d.GridZ = 0u then Error (ErrOutOfRange "empty compute grid")
    else
        let seq =
            if d.UseMec then
                state.MecFenceSeq <- state.MecFenceSeq + 1u
                state.MecFenceSeq
            else
                state.GfxFenceSeq <- state.GfxFenceSeq + 1u
                state.GfxFenceSeq
        let fenceMc = if d.UseMec then state.MecFenceMc else state.GfxFenceMc
        let buf = state.RingScratch
        let mutable pos = 0
        let emit w =
            putLe32 buf (pos * 4) w
            pos <- pos + 1
        // 1. ACQUIRE_MEM: invalidate I$, scalar K$, TCL1, TC
        emit (pm4Header PACKET3_ACQUIRE_MEM 6 false)
        emit 0x28C40000u
        emit 0xFFFFFFFFu
        emit 0x00FFFFFFu
        emit 0u
        emit 0u
        emit 0x00000020u
        // 2. SET_SH_REG: COMPUTE_PGM_LO / COMPUTE_PGM_HI (256-byte aligned shader PC)
        emit (pm4Header PACKET3_SET_SH_REG 3 true)
        emit SH_COMPUTE_PGM_LO
        emit (uint32 (mcRaw d.ShaderMc >>> 8))
        emit (uint32 (mcRaw d.ShaderMc >>> 40))
        // 3. SET_SH_REG: COMPUTE_PGM_RSRC1 / COMPUTE_PGM_RSRC2
        emit (pm4Header PACKET3_SET_SH_REG 3 true)
        emit SH_COMPUTE_PGM_RSRC1
        emit d.PgmRsrc1
        emit d.PgmRsrc2
        // 4. SET_SH_REG: COMPUTE_NUM_THREAD_X / Y / Z
        emit (pm4Header PACKET3_SET_SH_REG 4 true)
        emit SH_COMPUTE_NUM_THREAD_X
        emit d.LocalX
        emit d.LocalY
        emit d.LocalZ
        // 5. SET_SH_REG: COMPUTE_USER_DATA_8 / 9 = kernarg MC address (Gpu.AmdBackend ABI)
        emit (pm4Header PACKET3_SET_SH_REG 3 true)
        emit SH_COMPUTE_USER_DATA_8
        emit (mcLo32 d.KernargMc)
        emit (mcHi32 d.KernargMc)
        // 6. DISPATCH_DIRECT: launch GridX x GridY x GridZ workgroups
        emit (pm4Header PACKET3_DISPATCH_DIRECT 4 true)
        emit d.GridX
        emit d.GridY
        emit d.GridZ
        emit 0x00000041u // COMPUTE_SHADER_EN | FORCE_START_AT_000
        // 7. EVENT_WRITE: CS_PARTIAL_FLUSH
        emit (pm4Header PACKET3_EVENT_WRITE 1 true)
        emit 0x00000407u // CS_PARTIAL_FLUSH (0x07), event index 4
        // 8. RELEASE_MEM: cache flush + 32-bit fence write to fenceMc
        emit (pm4Header PACKET3_RELEASE_MEM 6 false)
        emit (0x00238000u ||| (5u <<< 8) ||| 0x14u) // CACHE_FLUSH_AND_INV_TS_EVENT
        emit (1u <<< 29) // DATA_SEL = 32-bit immediate, no interrupt
        emit (mcLo32 fenceMc)
        emit (mcHi32 fenceMc)
        emit seq
        emit 0u
        // Pad to 4-dword multiple
        while (pos &&& 3) <> 0 do emit PACKET3_NOP_WORD
        if not (ringWritePm4 state d.UseMec pos) then Error ErrVramIoFailed
        else
            state.Dma.Wmb ()
            if d.UseMec then
                state.Bus.WriteReg32 REG_CP_HQD_PQ_WPTR state.MecWriteDwords
                state.Bus.WriteDoorbell32 MEC_DOORBELL_BYTE_OFF state.MecWriteDwords
            else
                state.Bus.WriteReg32 REG_CP_RB0_WPTR state.GfxWriteDwords
            match waitComputeFence state d.UseMec seq with
            | Error e -> Error e
            | Ok () -> Ok seq

/// Lightweight GFX v8.0 ring health test via SET_UCONFIG_REG SCRATCH_REG0 + RELEASE_MEM.
let testGfx8Ring (state: TongaState) (marker: uint32) : Result<uint32, TongaError> =
    if not state.GfxReady then Error (ErrOutOfRange "GFX8 ring not initialized")
    else
        let seq = state.GfxFenceSeq + 1u
        state.GfxFenceSeq <- seq
        let buf = state.RingScratch
        let mutable pos = 0
        let emit w =
            putLe32 buf (pos * 4) w
            pos <- pos + 1
        emit (pm4Header PACKET3_SET_UCONFIG_REG 2 false)
        emit UCONFIG_SCRATCH_REG0
        emit marker
        emit (pm4Header PACKET3_RELEASE_MEM 6 false)
        emit (0x00238000u ||| (5u <<< 8) ||| 0x14u)
        emit (1u <<< 29)
        emit (mcLo32 state.GfxFenceMc)
        emit (mcHi32 state.GfxFenceMc)
        emit seq
        emit 0u
        while (pos &&& 3) <> 0 do emit PACKET3_NOP_WORD
        if not (ringWritePm4 state false pos) then Error ErrVramIoFailed
        else
            state.Dma.Wmb ()
            state.Bus.WriteReg32 REG_CP_RB0_WPTR state.GfxWriteDwords
            match waitComputeFence state false seq with
            | Error e -> Error e
            | Ok () ->
                let readBack = state.Bus.ReadReg32 REG_SCRATCH_REG0
                if readBack = marker then Ok seq
                else Error (ErrGfxTimeout (marker, readBack))

// ============================================================================
// DCE v10.0 / v11.0: Non-Destructive UEFI GOP 5K (5120x2880) Scanout Adoption
//                    and Tear-Free Page-Flip (ZERO CRTC/PLL/eDP timing writes!)
// ============================================================================

/// Read a single DCE10/11 CRTC's live primary surface without modifying any register.
let readCrtcScanout (state: TongaState) (pipe: int) : ScanoutInfo option =
    if pipe < 0 || pipe >= state.Chip.MaxCrtcs then None
    else
        let bus = state.Bus
        let delta = dceCrtcOffset pipe
        let crtcCtl = bus.ReadReg32 (REG_CRTC_CONTROL + delta)
        let grphEn = bus.ReadReg32 (REG_GRPH_ENABLE + delta)
        if (crtcCtl &&& (CRTC_MASTER_EN ||| CRTC_CURRENT_MASTER_EN_STATE)) <> (CRTC_MASTER_EN ||| CRTC_CURRENT_MASTER_EN_STATE)
           || (grphEn &&& 1u) = 0u then
            None
        else
            let grphCtl = bus.ReadReg32 (REG_GRPH_CONTROL + delta)
            let depth = grphCtl &&& 3u
            let fmt = (grphCtl >>> 8) &&& 7u
            let arrayMode = (grphCtl >>> 16) &&& 3u
            let xStart = int (bus.ReadReg32 (REG_GRPH_X_START + delta) &&& 0x3FFFu)
            let yStart = int (bus.ReadReg32 (REG_GRPH_Y_START + delta) &&& 0x3FFFu)
            let xEnd = int (bus.ReadReg32 (REG_GRPH_X_END + delta) &&& 0x3FFFu)
            let yEnd = int (bus.ReadReg32 (REG_GRPH_Y_END + delta) &&& 0x3FFFu)
            let vp = bus.ReadReg32 (REG_VIEWPORT_SIZE + delta)
            let width = if xEnd > xStart then xEnd - xStart else int ((vp >>> 16) &&& 0x3FFFu)
            let height = if yEnd > yStart then yEnd - yStart else int (vp &&& 0x3FFFu)
            let pitchPixels = int (bus.ReadReg32 (REG_GRPH_PITCH + delta) &&& 0x3FFFu)
            let surfLo = bus.ReadReg32 (REG_GRPH_PRIMARY_SURF_LO + delta) &&& 0xFFFFFF00u
            let surfHi = bus.ReadReg32 (REG_GRPH_PRIMARY_SURF_HI + delta) &&& 0xFFu
            let surfMc = (uint64 surfHi <<< 32) ||| uint64 surfLo
            let fbBase = mcRaw state.Gmc.FbBaseMc
            let fbTop = mcRaw state.Gmc.FbTopMc
            let pitchBytes = pitchPixels * 4
            let frameBytes = uint64 pitchBytes * uint64 height
            let isLinear = arrayMode = 0u || arrayMode = 1u
            if depth <> GRPH_DEPTH_32BPP || fmt <> GRPH_FORMAT_ARGB8888 || not isLinear
               || width <= 0 || height <= 0 || pitchPixels < width
               || surfMc < fbBase || surfMc + frameBytes - 1UL > fbTop then
                None
            else
                let frameCount = bus.ReadReg32 (REG_CRTC_STATUS_FRAME_COUNT + delta)
                Some {
                    Pipe = pipe
                    SurfaceMc = GpuMc surfMc
                    VramOffset = surfMc - fbBase
                    Width = width
                    Height = height
                    PitchPixels = pitchPixels
                    PitchBytes = pitchBytes
                    DepthBpp = 32
                    Linear = true
                    FrameCount = frameCount
                }

/// Non-destructively adopt the first live UEFI GOP scanout pipe (e.g. iMac17,1
/// 5120x2880 dual-eDP 5K TCON) without touching any timing, PLL, or DP link regs.
let adoptGopScanout (state: TongaState) : Result<ScanoutInfo, TongaError> =
    let mutable found : ScanoutInfo option = None
    let mutable pipe = 0
    while found.IsNone && pipe < state.Chip.MaxCrtcs do
        found <- readCrtcScanout state pipe
        pipe <- pipe + 1
    match found with
    | None -> Error ErrNoActiveScanout
    | Some info ->
        state.ActiveScanout <- Some info
        Ok info

/// Tear-free DCE v10/11 page-flip on the adopted CRTC pipe.
/// Only writes GRPH_UPDATE (lock/unlock) and GRPH_PRIMARY_SURFACE_ADDRESS(_HIGH).
/// Never touches CRTC timing, PLL, or Apple dual-eDP 5K TCON registers.
let pageFlip (state: TongaState) (nextSurfMc: GpuMc) : Result<ScanoutInfo, TongaError> =
    match state.ActiveScanout with
    | None -> Error ErrNoActiveScanout
    | Some cur ->
        let rawMc = mcRaw nextSurfMc
        let fbBase = mcRaw state.Gmc.FbBaseMc
        let fbTop = mcRaw state.Gmc.FbTopMc
        let frameBytes = uint64 cur.PitchBytes * uint64 cur.Height
        if (rawMc &&& 0xFFUL) <> 0UL then Error (ErrBadAlignment rawMc)
        elif rawMc < fbBase || rawMc + frameBytes - 1UL > fbTop then Error (ErrOutOfRange "pageFlip surface MC")
        else
            let bus = state.Bus
            let delta = dceCrtcOffset cur.Pipe
            let updReg = REG_GRPH_UPDATE + delta
            // 1. Lock double-buffered surface registers
            let upd0 = bus.ReadReg32 updReg
            bus.WriteReg32 updReg (upd0 ||| GRPH_UPDATE_LOCK)
            // 2. Write 64-bit primary surface MC address (high then low)
            bus.WriteReg32 (REG_GRPH_PRIMARY_SURF_HI + delta) (mcHi32 nextSurfMc)
            bus.WriteReg32 (REG_GRPH_PRIMARY_SURF_LO + delta) (mcLo32 nextSurfMc &&& 0xFFFFFF00u)
            // 3. Unlock so flip latches cleanly on vblank
            bus.WriteReg32 updReg (upd0 &&& ~~~GRPH_UPDATE_LOCK)
            // 4. Wait for GRPH_SURFACE_UPDATE_PENDING to clear
            let mutable tries = 0
            let mutable latched = false
            while not latched && tries < POLL_LIMIT do
                if (bus.ReadReg32 updReg &&& GRPH_UPDATE_PENDING) = 0u then
                    latched <- true
                else
                    bus.DelayUs 1
                    tries <- tries + 1
            if not latched then Error ErrPageFlipTimeout
            else
                let nextFrame = bus.ReadReg32 (REG_CRTC_STATUS_FRAME_COUNT + delta)
                let updated = {
                    cur with
                        SurfaceMc = nextSurfMc
                        VramOffset = rawMc - fbBase
                        FrameCount = nextFrame
                }
                state.ActiveScanout <- Some updated
                Ok updated

// ============================================================================
// HiDPI 5K (5120x2880 @ 2x) Scaling Layout Math
// ============================================================================

/// Integer HiDPI display scale factor: 2x for 4K/5K displays (>= 3840x2160,
/// e.g. iMac17,1 5120x2880 -> 2560x1440 logical), 1x otherwise.
let displayScaleFor (panelWidth: int) (panelHeight: int) : int =
    if panelWidth >= 3840 && panelHeight >= 2160 then 2 else 1

/// Logical desktop dimensions for a physical scanout resolution.
let logicalDesktopSize (panelWidth: int) (panelHeight: int) : struct (int * int * int) =
    let scale = displayScaleFor panelWidth panelHeight
    struct (panelWidth / scale, panelHeight / scale, scale)

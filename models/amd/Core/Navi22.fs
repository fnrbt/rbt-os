namespace FakeAmd

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.Runtime.InteropServices

/// Linux discovery.h version 4, with 32-bit register base addresses.
module DiscoveryBinary =
    type Ip =
        { HwId: uint16
          Instance: byte
          Version: IpVersion
          Bases: uint32[] }

    let private tmrSize = 10 <<< 10
    let private harvestEntry = 12 + 2 * 8
    let private harvestSize = 8 + 32 * 4
    let private harvestSignature = 0x56524148u

    let private checksum (data: byte[]) off len =
        let mutable sum = 0
        for i = off to off + len - 1 do sum <- sum + int data.[i]
        uint16 (sum &&& 0xffff)

    /// Serialize the model's active IPs, not a physical board's fuse settings.
    let create (ips: Ip[]) =
        let tableOffset = 60
        let dieOffset = tableOffset + 80
        let harvestOffset = dieOffset + 4 + (ips |> Array.sumBy (fun ip -> 8 + 4 * ip.Bases.Length))
        let ipSize = harvestOffset - tableOffset
        let size = harvestOffset + harvestSize
        if size > tmrSize || ips.Length > 65535 || (ips |> Array.exists (fun ip -> ip.Bases.Length > 255)) then
            invalidArg "ips" "discovery table exceeds wire format"
        let data = Array.zeroCreate<byte> size
        let w16 off v = BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(off, 2), v)
        let w32 off v = BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(off, 4), v)
        w32 0 0x28211407u
        w16 4 1us
        w16 10 (uint16 size)
        w16 12 (uint16 tableOffset)
        w16 16 (uint16 ipSize)
        w32 tableOffset 0x53445049u
        w16 (tableOffset + 4) 4us
        w16 (tableOffset + 6) (uint16 ipSize)
        w16 (tableOffset + 12) 1us
        w16 (tableOffset + 16) (uint16 dieOffset)
        w16 (dieOffset + 2) (uint16 ips.Length)
        let mutable off = dieOffset + 4
        for ip in ips do
            w16 off ip.HwId
            data.[off + 2] <- ip.Instance
            data.[off + 3] <- byte ip.Bases.Length
            data.[off + 4] <- byte ip.Version.Major
            data.[off + 5] <- byte ip.Version.Minor
            data.[off + 6] <- byte ip.Version.Rev
            for i = 0 to ip.Bases.Length - 1 do
                w32 (off + 8 + 4 * i) ip.Bases.[i]
            off <- off + 8 + 4 * ip.Bases.Length
        w16 14 (checksum data tableOffset ipSize)
        // Linux validates all 32 slots, then stops parsing at the first zero hw_id.
        // No modeled IP is marked harvested; unmodeled IPs are omitted entirely.
        w32 harvestOffset harvestSignature
        w16 harvestEntry (uint16 harvestOffset)
        w16 (harvestEntry + 2) (checksum data harvestOffset harvestSize)
        w16 (harvestEntry + 4) (uint16 harvestSize)
        w16 8 (checksum data 10 (size - 10))
        data

    /// A driver-compatible subset, not a dump of the board's complete topology.
    /// IDs are from Linux soc15_hw_ip.h; DCE maps to the discovery DMU ID.
    let internal navi22 () =
        let chip = Chips.navi22
        [| 1us, MP1; 4us, SMUIO; 11us, HwIp.GC; 12us, UVD; 34us, MMHUB; 35us, ATHUB
           40us, OSSSYS; 41us, HDP; 42us, SDMA0; 43us, SDMA1
           108us, NBIO; 255us, MP0; 271us, DCE |]
        |> Array.map (fun (id, ip) ->
            { HwId = id; Instance = (if ip = SDMA1 then 1uy else 0uy)
              Version = chip.Ip.[ip]; Bases = Array.map uint32 chip.Bases.[ip] })
        |> create

    // Optional, trusted Linux debugfs amdgpu_discovery capture, not a VBIOS.
    // Keep the other tables intact, including GC and harvest metadata.
    let validateNavi22 (data: byte[]) =
        let require ok detail = if not ok then invalidArg "discovery" detail
        let u16 offset = int (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2)))
        let u32 offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4))
        require (data.Length >= 60 && data.Length <= tmrSize && u32 0 = 0x28211407u) "invalid binary header"
        let size = u16 10
        require (size >= 60 && size <= data.Length && u16 8 = int (checksum data 10 (size - 10))) "invalid binary checksum"
        let table = u16 12
        require (table >= 60 && table + 80 <= size && u32 table = 0x53445049u) "invalid IP discovery header"
        let version = u16 (table + 4)
        let length = u16 (table + 6)
        let limit = table + length
        require (version >= 1 && version <= 4 && length >= 84 && limit <= size &&
                 u16 14 = int (checksum data table length) && u16 (table + 12) = 1) "invalid single-die IP table"
        // Linux takes the GC and VCN lengths from their respective headers;
        // the harvest table has a fixed wire size. Do not rewrite capture bytes.
        let optionalTable entry signature minimumSize getSize detail =
            let offset = u16 entry
            if offset = 0 then struct (0, 0)
            else
                require (offset >= 60 && minimumSize <= size - offset && u32 offset = signature) detail
                let length = getSize offset
                require (length >= minimumSize && length <= size - offset &&
                         u16 (entry + 2) = int (checksum data offset length)) detail
                struct (offset, offset + length)
        let metadataSize offset = int (u32 (offset + 8))
        let gcInfo = optionalTable (12 + 8) 0x4347u 12 metadataSize "invalid GC info table"
        let harvest = optionalTable harvestEntry harvestSignature harvestSize (fun _ -> harvestSize) "invalid harvest table"
        let vcnInfo = optionalTable (12 + 3 * 8) 0x004E4356u 12 metadataSize "invalid VCN info table"
        let overlaps (struct (a, b)) (struct (c, d)) = a < d && c < b
        let ipTable = struct (table, limit)
        require (not (overlaps ipTable gcInfo || overlaps ipTable harvest || overlaps ipTable vcnInfo ||
                      overlaps gcInfo harvest || overlaps gcInfo vcnInfo || overlaps harvest vcnInfo))
            "overlapping discovery tables"
        let stride = if version = 4 && data.[table + 78] &&& 1uy <> 0uy then 8 else 4
        let die = u16 (table + 16)
        require (die >= table + 80 && die + 4 <= limit && u16 die = 0) "invalid die offset"
        let mutable pos = die + 4
        let mutable gc, mp0 = false, false
        for _ = 1 to u16 (die + 2) do
            require (pos + 8 <= limit) "truncated IP header"
            let next = pos + 8 + stride * int data.[pos + 3]
            require (next <= limit) "truncated register segments"
            if data.[pos + 2] = 0uy then
                let ipVersion () = IpVersion.v (int data.[pos + 4]) (int data.[pos + 5]) (int data.[pos + 6])
                match u16 pos with
                | 11 ->
                    require (not gc && next > pos + 8 && ipVersion () = Chips.navi22.Ip.[HwIp.GC]) "invalid Navi 22 GC"
                    gc <- true
                | 255 ->
                    require (not mp0 && next > pos + 8 && ipVersion () = Chips.navi22.Ip.[MP0]) "invalid Navi 22 MP0"
                    // Linux retains only 30 dword address bits from v4 64-bit bases.
                    let first = u32 (pos + 8)
                    let base0 = if stride = 8 then first &&& 0x3FFFFFFFu else first
                    require (base0 = uint32 Chips.navi22.Bases.[MP0].[0]) "invalid Navi 22 MP0 register base"
                    mp0 <- true
                | _ -> ()
            pos <- next
        require (gc && mp0) "expected Navi 22 GC and MP0"

/// Linux v7.0 register dword offsets for Navi 22 / Navy Flounder
/// (mp_11_0_offset.h, gc_10_3_0_offset.h, osssys_5_0_0_offset.h,
///  soc15_ih_clientid.h, smu_v11_0.h, smu_v11_0_7_ppsmc.h, nvd.h).
module Navi22Regs =
    // MP0 / PSP v11 (segment 0 base 0x16000)
    let MP0_C2PMSG_33 = 0x61
    let MP0_C2PMSG_35 = 0x63
    let MP0_C2PMSG_36 = 0x64
    let MP0_C2PMSG_37 = 0x65
    let MP0_C2PMSG_64 = 0x80
    let MP0_C2PMSG_67 = 0x83
    let MP0_C2PMSG_69 = 0x85
    let MP0_C2PMSG_70 = 0x86
    let MP0_C2PMSG_71 = 0x87
    let MP0_C2PMSG_81 = 0x91

    // MP1 / SMU v11 (segment 0 base 0x16000)
    let MP1_C2PMSG_66 = 0x282
    let MP1_C2PMSG_82 = 0x292
    let MP1_C2PMSG_90 = 0x29A

    // amdgpu_psp.h enum psp_bootloader_cmd & psp_gfx_if.h
    let PSP_BL_LOAD_SYSDRV = 0x10000u
    let PSP_BL_LOAD_SOSDRV = 0x20000u
    let PSP_BL_LOAD_KEY_DATABASE = 0x80000u
    let PSP_BL_LOAD_TOS_SPL_TABLE = 0x10000000u
    let PSP_CMD_INIT_GPCOM_RING = 0x00020000u
    let PSP_CMD_DESTROY_RINGS = 0x00030000u
    let PSP_GFX_CMD_BUF_VERSION = 1u
    let GFX_CMD_ID_SETUP_TMR = 5u
    let GFX_CMD_ID_LOAD_IP_FW = 6u
    let GFX_CMD_ID_DESTROY_TMR = 7u
    let GFX_FW_TYPE_SDMA0 = 9
    let GFX_FW_TYPE_SDMA1 = 10
    let PSP_GFX_STATUS_OK = 0u
    let PSP_GFX_STATUS_UNSUPPORTED = 0xFFFF0002u
    let PSP_GFX_STATUS_INVALID_PARAM = 0xFFFF0003u
    let PSP_GFX_STATUS_NO_MEM = 0xFFFF0005u

    // smu_v11_0.h & smu_v11_0_7_ppsmc.h
    let SMU11_DRIVER_IF_VERSION_NAVY_FLOUNDER = 0xEu
    let PPSMC_Result_OK = 0x1u
    let PPSMC_Result_UnknownCmd = 0xFEu
    let PPSMC_MSG_TestMessage = 0x01u
    let PPSMC_MSG_GetSmuVersion = 0x02u
    let PPSMC_MSG_GetDriverIfVersion = 0x03u
    let PPSMC_MSG_SetDriverDramAddrHigh = 0x0Eu
    let PPSMC_MSG_SetDriverDramAddrLow = 0x0Fu
    let PPSMC_MSG_AllowGfxOff = 0x28u
    let PPSMC_MSG_DisallowGfxOff = 0x29u
    let PPSMC_MSG_PowerUpVcn = 0x2Au
    let PPSMC_MSG_PowerDownVcn = 0x2Bu
    let PPSMC_MSG_PowerUpJpeg = 0x2Cu
    let PPSMC_MSG_PowerDownJpeg = 0x2Du

    // GFXHUB v2.1 (GC segment 0 base 0x1260)
    let GCVM_L2_CNTL = 0x15BC
    let GCVM_L2_CNTL2 = 0x15BD
    let GCVM_L2_CNTL3 = 0x15BE
    let GCVM_L2_STATUS = 0x15BF
    let GCVM_L2_PROTECTION_FAULT_CNTL = 0x15C4
    let GCVM_L2_PROTECTION_FAULT_CNTL2 = 0x15C5
    let GCVM_L2_PROTECTION_FAULT_STATUS = 0x15C8
    let GCVM_L2_PROTECTION_FAULT_ADDR_LO32 = 0x15C9
    let GCVM_L2_PROTECTION_FAULT_ADDR_HI32 = 0x15CA
    let GCVM_L2_PROTECTION_FAULT_DEFAULT_ADDR_LO32 = 0x15CB
    let GCVM_L2_PROTECTION_FAULT_DEFAULT_ADDR_HI32 = 0x15CC
    let GCVM_L2_CNTL4 = 0x15D4
    let GCVM_L2_CNTL5 = 0x15DC
    let GCVM_CONTEXT0_CNTL = 0x15FC
    let GCVM_CONTEXT1_CNTL = 0x15FD
    let GCVM_CONTEXT_CNTL_STRIDE = 1
    let GCVM_CONTEXTS_DISABLE = 0x160C
    let GCVM_INVALIDATE_ENG0_SEM = 0x160D
    let GCVM_INVALIDATE_ENG0_REQ = 0x161F
    let GCVM_INVALIDATE_ENG0_ACK = 0x1631
    let GCVM_INVALIDATE_ENG0_ADDR_RANGE_LO32 = 0x1643
    let GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 = 0x1667
    let GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 = 0x1668
    let GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 = 0x1687
    let GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 = 0x1688
    let GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 = 0x16A7
    let GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 = 0x16A8
    let GCVM_CONTEXT_ADDR_STRIDE = 2
    let GCMC_VM_FB_OFFSET = 0x16E7
    let GCMC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_LSB = 0x16E8
    let GCMC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_MSB = 0x16E9
    let GCMC_VM_FB_LOCATION_BASE = 0x16FC
    let GCMC_VM_FB_LOCATION_TOP = 0x16FD
    let GCMC_VM_AGP_TOP = 0x16FE
    let GCMC_VM_AGP_BOT = 0x16FF
    let GCMC_VM_AGP_BASE = 0x1700
    let GCMC_VM_SYSTEM_APERTURE_LOW_ADDR = 0x1701
    let GCMC_VM_SYSTEM_APERTURE_HIGH_ADDR = 0x1702
    let GCMC_VM_MX_L1_TLB_CNTL = 0x1703

    // OSSSYS v5.0.0 IH rings 0..2 (OSSSYS segment 0 base 0x10A0, osssys_5_0_0_offset.h).
    // Note: only ring 0 has IH_RB_WPTR_ADDR_HI/LO writeback registers.
    let IH_VMID_0_LUT = 0x0000
    let IH_VMID_0_LUT_MM = 0x0010
    let IH_RING_STRIDE = 0x000C
    let IH_RB_CNTL = 0x0080
    let IH_RB_BASE = 0x0081
    let IH_RB_BASE_HI = 0x0082
    let IH_RB_RPTR = 0x0083
    let IH_RB_WPTR = 0x0084
    let IH_RB_WPTR_ADDR_HI = 0x0085
    let IH_RB_WPTR_ADDR_LO = 0x0086
    let IH_DOORBELL_RPTR = 0x0087
    let IH_RB_CNTL_RING1 = 0x008C
    let IH_RB_BASE_RING1 = 0x008D
    let IH_RB_BASE_HI_RING1 = 0x008E
    let IH_RB_RPTR_RING1 = 0x008F
    let IH_RB_WPTR_RING1 = 0x0090
    let IH_DOORBELL_RPTR_RING1 = 0x0093
    let IH_RB_CNTL_RING2 = 0x0098
    let IH_RB_BASE_RING2 = 0x0099
    let IH_RB_BASE_HI_RING2 = 0x009A
    let IH_RB_RPTR_RING2 = 0x009B
    let IH_RB_WPTR_RING2 = 0x009C
    let IH_DOORBELL_RPTR_RING2 = 0x009F
    let IH_CNTL = 0x00C0
    let IH_CNTL2 = 0x00C1
    let IH_STATUS = 0x00C2

    // SOC15 IH client IDs & source IDs (soc15_ih_clientid.h, irqsrcs_*_5_0/1_0/10_1.h)
    let IH_CLIENTID_SDMA0 = 0x08
    let IH_CLIENTID_SDMA1 = 0x09
    let IH_CLIENTID_VMC = 0x12
    let IH_CLIENTID_GRBM_CP = 0x14
    let IH_CLIENTID_UTCL2 = 0x1B
    let SDMA0_5_0_SRCID_SDMA_TRAP = 224
    let SDMA1_5_0_SRCID_SDMA_TRAP = 224
    let VMC_1_0_SRCID_VM_FAULT = 0
    let UTCL2_1_0_SRCID_FAULT = 0
    let GFX_10_1_SRCID_CP_EOP_INTERRUPT = 181
    let GFX_10_1_SRCID_CP_BAD_OPCODE_ERROR = 183

    // GFXHUB v2.1 fault control / retry masks (gc_10_3_0_sh_mask.h, amdgpu_gmc.h)
    let GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK = 0x00001FFCu
    let GCVM_L2_PROTECTION_FAULT_CNTL_CRASH_ON_RETRY = 0x80000000u
    let GCVM_L2_PROTECTION_FAULT_CNTL2_ENABLE_RETRY_INT = 0x00080000u
    let AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE = 0x20u
    let AMDGPU_GMC9_FAULT_SOURCE_DATA_READ = 0x40u
    let AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY = 0x80u

    // GC 10.3.2 GFX10 CP ring 0 (GC segment 0 base 0x1260, gc_10_3_0_offset.h)
    let GRBM_STATUS = 0x0DA4
    let GRBM_GFX_CNTL = 0x0DC2
    let CP_STAT = 0x0F40
    let CP_MEC_CNTL = 0x0F55
    let CP_ME_CNTL = 0x0F56
    let CP_RB0_RPTR = 0x0F60
    let CP_RB_WPTR_DELAY = 0x0F61
    let CP_RB_WPTR_POLL_CNTL = 0x0F62
    let CP_RB0_BASE = 0x1DE0
    let CP_RB0_CNTL = 0x1DE1
    let CP_RB0_RPTR_ADDR = 0x1DE3
    let CP_RB0_RPTR_ADDR_HI = 0x1DE4
    let CP_RB_VMID = 0x1DF1
    let CP_RB0_WPTR = 0x1DF4
    let CP_RB0_WPTR_HI = 0x1DF5
    let CP_RB_DOORBELL_RANGE_LOWER = 0x1DFA
    let CP_RB_DOORBELL_RANGE_UPPER = 0x1DFB
    let CP_MEC_DOORBELL_RANGE_LOWER = 0x1DFC
    let CP_MEC_DOORBELL_RANGE_UPPER = 0x1DFD
    let CP_INT_CNTL_RING0 = 0x1E0A
    let CP_ME1_PIPE0_INT_CNTL = 0x1E25
    let CP_ME2_PIPE0_INT_CNTL = 0x1E29
    let CP_RB0_BASE_HI = 0x1E51
    let CP_RB_WPTR_POLL_ADDR_LO = 0x1E8B
    let CP_RB_WPTR_POLL_ADDR_HI = 0x1E8C
    let CP_RB_DOORBELL_CONTROL = 0x1E8D
    let CP_RB_ACTIVE = 0x1F40

    // GC 10.3.2 GFX10 MEC / KIQ / HQD (gc_10_3_0_offset.h, v10_structs.h dwords 128..183)
    let CP_MQD_BASE_ADDR = 0x1FA9
    let CP_MQD_BASE_ADDR_HI = 0x1FAA
    let CP_HQD_ACTIVE = 0x1FAB
    let CP_HQD_VMID = 0x1FAC
    let CP_HQD_PQ_BASE = 0x1FB1
    let CP_HQD_PQ_BASE_HI = 0x1FB2
    let CP_HQD_PQ_RPTR = 0x1FB3
    let CP_HQD_PQ_RPTR_REPORT_ADDR = 0x1FB4
    let CP_HQD_PQ_RPTR_REPORT_ADDR_HI = 0x1FB5
    let CP_HQD_PQ_WPTR_POLL_ADDR = 0x1FB6
    let CP_HQD_PQ_WPTR_POLL_ADDR_HI = 0x1FB7
    let CP_HQD_PQ_DOORBELL_CONTROL = 0x1FB8
    let CP_HQD_PQ_CONTROL = 0x1FBA
    let CP_HQD_DEQUEUE_REQUEST = 0x1FC1
    let CP_HQD_PQ_WPTR_LO = 0x1FDF
    let CP_HQD_PQ_WPTR_HI = 0x1FE0
    let RLC_CP_SCHEDULERS = 0x4CA1        // GC segment 1
    let CP_MEC_ME1_UCODE_DATA = 0x581B    // GC segment 1
    let CP_MEC_ME2_UCODE_DATA = 0x581D    // GC segment 1

    // PM4 type-3 opcodes (nvd.h)
    let PACKET3_NOP = 0x10u
    let PACKET3_DISPATCH_DIRECT = 0x15u
    let PACKET3_DISPATCH_INDIRECT = 0x16u
    let PACKET3_ATOMIC_MEM = 0x1Eu
    let PACKET3_SET_PREDICATION = 0x20u
    let PACKET3_COND_EXEC = 0x22u
    let PACKET3_CONTEXT_CONTROL = 0x28u
    let PACKET3_INDIRECT_BUFFER_CONST = 0x33u
    let PACKET3_WRITE_DATA = 0x37u
    let PACKET3_WAIT_REG_MEM = 0x3Cu
    let PACKET3_INDIRECT_BUFFER = 0x3Fu
    let PACKET3_COPY_DATA = 0x40u
    let PACKET3_PFP_SYNC_ME = 0x42u
    let PACKET3_COND_WRITE = 0x45u
    let PACKET3_EVENT_WRITE = 0x46u
    let PACKET3_EVENT_WRITE_EOP = 0x47u
    let PACKET3_RELEASE_MEM = 0x49u
    let PACKET3_DMA_DATA = 0x50u
    let PACKET3_ACQUIRE_MEM = 0x58u
    let PACKET3_SET_CONFIG_REG = 0x68u
    let PACKET3_SET_CONTEXT_REG = 0x69u
    let PACKET3_SET_SH_REG = 0x76u
    let PACKET3_SET_UCONFIG_REG = 0x79u
    let PACKET3_WAIT_REG_MEM64 = 0x93u
    let PACKET3_MAP_QUEUES = 0xA2u
    let PACKET3_UNMAP_QUEUES = 0xA3u
    let PACKET3_QUERY_STATUS = 0xA4u
    let PACKET3_SET_CONFIG_REG_START = 0x2000
    let PACKET3_SET_CONFIG_REG_END = 0x2C00
    let PACKET3_SET_SH_REG_START = 0x2C00
    let PACKET3_SET_SH_REG_END = 0x3000
    let PACKET3_SET_CONTEXT_REG_START = 0xA000
    let PACKET3_SET_CONTEXT_REG_END = 0xA400
    let PACKET3_SET_UCONFIG_REG_START = 0xC000
    let PACKET3_SET_UCONFIG_REG_END = 0xC400

    // SDMA v5.2 (GC segment 0 base 0x1260 + 0x600 * inst; UCODE in segment 1 base 0xA000)
    let SDMA_INSTANCE_STRIDE = 0x600
    let SDMA0_POWER_CNTL = 0x001A
    let SDMA0_CNTL = 0x001C
    let SDMA0_STATUS_REG = 0x0025
    let SDMA0_F32_CNTL = 0x002A
    let SDMA0_GFX_RB_CNTL = 0x0080
    let SDMA0_GFX_RB_BASE = 0x0081
    let SDMA0_GFX_RB_BASE_HI = 0x0082
    let SDMA0_GFX_RB_RPTR = 0x0083
    let SDMA0_GFX_RB_RPTR_HI = 0x0084
    let SDMA0_GFX_RB_WPTR = 0x0085
    let SDMA0_GFX_RB_WPTR_HI = 0x0086
    let SDMA0_GFX_RB_WPTR_POLL_CNTL = 0x0087
    let SDMA0_GFX_RB_RPTR_ADDR_HI = 0x0088
    let SDMA0_GFX_RB_RPTR_ADDR_LO = 0x0089
    let SDMA0_GFX_IB_CNTL = 0x008A
    let SDMA0_GFX_DOORBELL = 0x0092
    let SDMA0_GFX_DOORBELL_OFFSET = 0x00AB
    let SDMA0_GFX_RB_WPTR_POLL_ADDR_HI = 0x00B2
    let SDMA0_GFX_RB_WPTR_POLL_ADDR_LO = 0x00B3
    let SDMA0_GFX_MINOR_PTR_UPDATE = 0x00B5
    let SDMA0_UCODE_ADDR = 0x5880
    let SDMA0_UCODE_DATA = 0x5881
    let SDMA1_UCODE_ADDR = 0x58A0
    let SDMA1_UCODE_DATA = 0x58A1

/// Backing store for Navi 22 local memory (VRAM). Production attaches QEMU's
/// 12 GiB LMEM pointer via AttachLmem; unit tests can attach SparseNavi22Memory
/// without allocating 12 GiB.
type INavi22Memory =
    abstract Size : uint64
    abstract ReadBytes : addr: uint64 * dst: byte[] * dstOff: int * len: int -> bool
    abstract WriteBytes : addr: uint64 * src: byte[] * srcOff: int * len: int -> bool

/// Sparse 4 KiB page-backed memory for deterministic unit testing of Navi 22
/// 12 GiB VRAM address spaces (GART/4-level walks, PSP ring, SDMA v5.2).
type SparseNavi22Memory(size: uint64) =
    let pageSize = 4096
    let pageMask = 4095UL
    let pages = Dictionary<uint64, byte[]>()
    let inBounds (addr: uint64) (len: int) =
        len >= 0 && addr <= size && uint64 len <= size - addr
    member _.AllocatedPages = pages.Count
    member _.Clear() = pages.Clear()
    member this.ReadBytes(addr: uint64, dst: byte[], dstOff: int, len: int) =
        (this :> INavi22Memory).ReadBytes(addr, dst, dstOff, len)
    member this.WriteBytes(addr: uint64, src: byte[], srcOff: int, len: int) =
        (this :> INavi22Memory).WriteBytes(addr, src, srcOff, len)
    member this.Read32(addr: uint64) =
        let b = Array.zeroCreate<byte> 4
        if this.ReadBytes(addr, b, 0, 4) then BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan(b)) else 0u
    member this.Read64(addr: uint64) =
        let b = Array.zeroCreate<byte> 8
        if this.ReadBytes(addr, b, 0, 8) then BinaryPrimitives.ReadUInt64LittleEndian(ReadOnlySpan(b)) else 0UL
    member this.Write32(addr: uint64, v: uint32) =
        let b = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteUInt32LittleEndian(Span(b), v)
        if not (this.WriteBytes(addr, b, 0, 4)) then invalidArg "addr" "SparseNavi22Memory write out of range"
    member this.Write64(addr: uint64, v: uint64) =
        let b = Array.zeroCreate<byte> 8
        BinaryPrimitives.WriteUInt64LittleEndian(Span(b), v)
        if not (this.WriteBytes(addr, b, 0, 8)) then invalidArg "addr" "SparseNavi22Memory write out of range"
    interface INavi22Memory with
        member _.Size = size
        member _.ReadBytes(addr, dst, dstOff, len) =
            if not (inBounds addr len) || dstOff < 0 || dstOff > dst.Length || len > dst.Length - dstOff then false
            else
                let mutable left = len
                let mutable cur = addr
                let mutable off = dstOff
                while left > 0 do
                    let pageBase = cur &&& ~~~pageMask
                    let pageOff = int (cur &&& pageMask)
                    let chunk = min left (pageSize - pageOff)
                    let mutable pg = Unchecked.defaultof<byte[]>
                    if pages.TryGetValue(pageBase, &pg) then
                        Buffer.BlockCopy(pg, pageOff, dst, off, chunk)
                    else
                        Array.Clear(dst, off, chunk)
                    cur <- cur + uint64 chunk
                    off <- off + chunk
                    left <- left - chunk
                true
        member _.WriteBytes(addr, src, srcOff, len) =
            if not (inBounds addr len) || srcOff < 0 || srcOff > src.Length || len > src.Length - srcOff then false
            else
                let mutable left = len
                let mutable cur = addr
                let mutable off = srcOff
                while left > 0 do
                    let pageBase = cur &&& ~~~pageMask
                    let pageOff = int (cur &&& pageMask)
                    let chunk = min left (pageSize - pageOff)
                    let mutable pg = Unchecked.defaultof<byte[]>
                    if not (pages.TryGetValue(pageBase, &pg)) then
                        pg <- Array.zeroCreate<byte> pageSize
                        pages.[pageBase] <- pg
                    Buffer.BlockCopy(src, off, pg, pageOff, chunk)
                    cur <- cur + uint64 chunk
                    off <- off + chunk
                    left <- left - chunk
                true

type private NativePtrNavi22Memory(ptr: nativeint, size: uint64) =
    let inBounds (addr: uint64) (len: int) =
        ptr <> 0n && len >= 0 && addr <= size && uint64 len <= size - addr
    interface INavi22Memory with
        member _.Size = size
        member _.ReadBytes(addr, dst, dstOff, len) =
            if not (inBounds addr len) || dstOff < 0 || dstOff > dst.Length || len > dst.Length - dstOff then false
            else
                Marshal.Copy(ptr + nativeint addr, dst, dstOff, len)
                true
        member _.WriteBytes(addr, src, srcOff, len) =
            if not (inBounds addr len) || srcOff < 0 || srcOff > src.Length || len > src.Length - srcOff then false
            else
                Marshal.Copy(src, srcOff, ptr + nativeint addr, len)
                true

type private Sdma52State =
    { mutable Rptr: uint64
      mutable Wptr: uint64
      mutable LastPolledWptr: uint64
      mutable PollForce: bool
      mutable Ib: (uint32[] * int * int) option // (dwords, ip, vmid)
      mutable Executed: int64
      mutable Traps: int64
      mutable Blocked: bool
      mutable Faulted: bool }

type private IhRingState =
    { CntlReg: uint64
      BaseReg: uint64
      BaseHiReg: uint64
      RptrReg: uint64
      WptrReg: uint64
      DbRptrReg: uint64
      HasWptrWb: bool
      mutable Wptr: uint32
      mutable Overflow: bool
      mutable Posted: int64
      mutable Dropped: int64 }

type private Navi22HqdQueue =
    { Me: int
      Pipe: int
      Queue: int
      Hqd: uint32[] // v10_compute_mqd dwords 128..183 (CP_MQD_BASE_ADDR..CP_HQD_PQ_WPTR_HI)
      mutable Rptr: uint64
      mutable Wptr: uint64
      mutable WptrPollAddr: uint64
      mutable LastPolledWptr: uint64
      mutable PollForce: bool
      mutable AtomicReturn: uint64
      mutable MqdVmid: int
      mutable IbStack: (uint32[] * int * int * int) list
      mutable Executed: int64
      mutable Eops: int64
      mutable Blocked: bool
      mutable Faulted: bool }

type private Navi22PspPendingCommit =
    | NoPspCommit
    | CommitPspSetupTmr of mc: uint64 * size: uint64
    | CommitPspDestroyTmr
    | CommitPspFw of LoadedFw * nextTmr: uint64

/// Public boot interfaces plus GFXHUB v2.1 / IH v5.0 / SDMA v5.2 / GFX10 CP / PSP v11 / SMU v11.
/// The default 3-arg constructor keeps MP0/MP1, IH, SDMA and GFX10 execution cold; opt-in
/// mailbox/engine mode (enableMailboxStubs = true) exercises PSP v11 GPCOM ring
/// execution, SMU v11 mailbox handshakes, IH v5.0 rings 0..2 IV delivery, the SDMA v5.2
/// packet/doorbell engine and the minimal GC 10.3.2 GFX10 ring/CP stub.
type Navi22(host: IAmdHost, capture: byte[] option, rom: ReadOnlyMemory<byte>, enableMailboxStubs: bool) =
    let chip = Chips.navi22
    let pci = PciConfig(discrete = true)
    let mutable vram : INavi22Memory option = None
    let vramSize = 12UL <<< 30
    let tmr = vramSize - 65536UL
    let mmio ip segment offset = uint64 (Chips.reg chip ip segment offset) * 4UL
    // mp_11_0_offset.h and amdgpu_discovery.c: readiness of the discovery data.
    let discoveryReady = mmio MP0 0 Navi22Regs.MP0_C2PMSG_33
    // nv_need_reset_on_init checks sOS sign-of-life, not discovery readiness.
    // Without a running PSP (default cold device) C2PMSG_81 remains zero.
    let pspSignOfLife = mmio MP0 0 Navi22Regs.MP0_C2PMSG_81
    let pspBlCmd = mmio MP0 0 Navi22Regs.MP0_C2PMSG_35
    let pspBlAddr = mmio MP0 0 Navi22Regs.MP0_C2PMSG_36
    let pspTosCmd = mmio MP0 0 Navi22Regs.MP0_C2PMSG_64
    let pspKmWptr = mmio MP0 0 Navi22Regs.MP0_C2PMSG_67
    let pspRingLo = mmio MP0 0 Navi22Regs.MP0_C2PMSG_69
    let pspRingHi = mmio MP0 0 Navi22Regs.MP0_C2PMSG_70
    let pspRingSize = mmio MP0 0 Navi22Regs.MP0_C2PMSG_71
    let smuMsg = mmio MP1 0 Navi22Regs.MP1_C2PMSG_66
    let smuArg = mmio MP1 0 Navi22Regs.MP1_C2PMSG_82
    let smuResp = mmio MP1 0 Navi22Regs.MP1_C2PMSG_90
    // nbio_2_3_offset.h: RCC_DEV0_EPF0_RCC_CONFIG_MEMSIZE.
    let configMemsize = mmio NBIO 2 0xC3
    let asicStrap = mmio NBIO 2 0x11
    // nbio_2_3_offset.h/default.h: independent BIOS_SCRATCH_0..15 dwords.
    // Cold reset clears them; only guest writes can claim ASIC_INIT_COMPLETE.
    let biosScratch0 = mmio NBIO 1 0x38
    let biosScratch = Array.zeroCreate<uint32> 16
    let biosScratchEnd = biosScratch0 + 4UL * uint64 biosScratch.Length
    let isBiosScratch off = off >= biosScratch0 && off < biosScratchEnd && off &&& 3UL = 0UL
    let biosScratchIndex off = int ((off - biosScratch0) >>> 2)
    // Linux v5.10 nv_read_bios_from_rom (Navy Flounder); v7.0
    // smuio_v11_0 and amdgpu_soc15_read_bios_from_rom use the same sequence.
    let romIndex = mmio SMUIO 0 0xE4
    let romData = mmio SMUIO 0 0xE5
    let mutable romCursor = 0u
    let mutable romStreamFromZero = false
    // amdgpu_read_bios_from_rom reads through the AMD signature at 0x30
    // before deciding whether to fetch the complete legacy image.
    let romProbeBytes = 60u
    // gc_10_3_0_offset.h and gfxhub_v2_1.c: framebuffer range in 16 MiB units.
    let fbBase = mmio HwIp.GC 0 Navi22Regs.GCMC_VM_FB_LOCATION_BASE
    let fbTop = mmio HwIp.GC 0 Navi22Regs.GCMC_VM_FB_LOCATION_TOP
    let fbOffset = mmio HwIp.GC 0 Navi22Regs.GCMC_VM_FB_OFFSET
    let gcReg off = mmio HwIp.GC 0 off
    let gcReg1 off = mmio HwIp.GC 1 off
    let ossReg off = mmio OSSSYS 0 off
    let l2StatusReg = gcReg Navi22Regs.GCVM_L2_STATUS
    let grbmStatusReg = gcReg Navi22Regs.GRBM_STATUS
    let cpStatReg = gcReg Navi22Regs.CP_STAT
    let gfxRegs = Dictionary<uint64, uint32>()
    let sdmaRegs = Dictionary<uint64, uint32>()
    let ihRegs = Dictionary<uint64, uint32>()
    let cpRegs = Dictionary<uint64, uint32>()
    // Generic NBIO GPU_HDP_FLUSH_REQ / GPU_HDP_FLUSH_DONE loopback backing.
    // Exact NBIO 2.3 (nbio_2_3_offset.h) mmBIF_BX_PF_GPU_HDP_FLUSH_{REQ,DONE}
    // offsets are not present in models/amd/regs/ or local headers, so we do NOT
    // hardcode unverified hex constants (nor assume Raven NBIO 7.0 0xE26/0xE27).
    let nbioRegs = Dictionary<uint64, uint32>()
    let mutable nbioHdpFlushPair : (uint64 * uint64) option = None
    let configRegs = Dictionary<int, uint32>()
    let contextRegs = Dictionary<int, uint32>()
    let shRegs = Dictionary<int, uint32>()
    let uconfigRegs = Dictionary<int, uint32>()
    let sdmaUcodeLoaded = [| false; false |]
    let sdmaState =
        Array.init 2 (fun _ -> { Rptr = 0UL; Wptr = 0UL; LastPolledWptr = 0UL; PollForce = false; Ib = None; Executed = 0L; Traps = 0L; Blocked = false; Faulted = false })
    let mutable faultLatched = false
    // OSSSYS v5.0 IH rings 0..2 state (active only when enableMailboxStubs = true).
    let ihRings =
        [| for idx in 0 .. 2 ->
            let stride = idx * Navi22Regs.IH_RING_STRIDE
            { CntlReg = ossReg (Navi22Regs.IH_RB_CNTL + stride)
              BaseReg = ossReg (Navi22Regs.IH_RB_BASE + stride)
              BaseHiReg = ossReg (Navi22Regs.IH_RB_BASE_HI + stride)
              RptrReg = ossReg (Navi22Regs.IH_RB_RPTR + stride)
              WptrReg = ossReg (Navi22Regs.IH_RB_WPTR + stride)
              DbRptrReg = ossReg (Navi22Regs.IH_DOORBELL_RPTR + stride)
              HasWptrWb = (idx = 0)
              Wptr = 0u
              Overflow = false
              Posted = 0L
              Dropped = 0L } |]
    let mutable ihTimestamp = 0UL
    let ihEntry = Array.zeroCreate<byte> 32
    // GC 10.3.2 GFX10 ring 0 / CP stub state (active only when enableMailboxStubs = true).
    let mutable cpRptr = 0UL
    let mutable cpWptr = 0UL
    let mutable cpLastPolledWptr = 0UL
    let mutable cpPollForce = false
    let mutable cpExecuted = 0L
    let mutable cpEops = 0L
    let mutable cpDispatches = 0L
    let mutable cpFaulted = false
    let mutable cpBlocked = false
    let mutable cpAtomicReturn = 0UL
    let mutable cpGfxPredicate = true
    let mutable cpIbStack : (uint32[] * int * int * int) list = []
    // GC 10.3.2 GFX10 MEC / KIQ / HQD stub state (active only when enableMailboxStubs = true).
    let hqdFirst = Navi22Regs.CP_MQD_BASE_ADDR
    let hqdLast = Navi22Regs.CP_HQD_PQ_WPTR_HI
    let hqdCount = hqdLast - hqdFirst + 1 // 56 dwords
    let hqdIdx reg = reg - hqdFirst
    let hqdKey me pipe queue = ((me &&& 3) <<< 5) ||| ((pipe &&& 3) <<< 3) ||| (queue &&& 7)
    let hqdQueues = Dictionary<int, Navi22HqdQueue>()
    let hqdPostedDoorbells = Dictionary<int, uint64>()
    let mecPendingKick = Queue<Navi22HqdQueue>()
    let maxIbDwords = 0x40000 // 1 MiB sanity bound for INDIRECT_BUFFER fetches.
    let maxHqdRingDw = 0x100000UL // 4 MiB sanity bound for HQD ring fetches.
    let maxPspFwBytes = 0x1000000u // 16 MiB sanity bound for PSP LOAD_IP_FW allocations.
    // Opt-in PSP v11 / SMU v11 handshake and GPCOM ring state (never active on cold default).
    let mutable pspBlStatus = 0u
    let mutable pspFwAddr = 0u
    let mutable pspSosAlive = false
    let mutable pspTosStatus = 0u
    let mutable pspRingBase = 0UL
    let mutable pspRingLen = 0u
    let mutable pspRingActive = false
    let mutable pspKmRingWptr = 0u
    let mutable pspKmRingRptr = 0u
    let mutable pspRingLoVal = 0u
    let mutable pspRingHiVal = 0u
    let mutable pspTmrMc = 0UL
    let mutable pspTmrSize = 0UL
    let mutable pspTmrNext = 0UL
    let mutable pspCommands = 0
    let mutable pspCmdFailures = 0
    let pspLoadedFw = Dictionary<int, LoadedFw>()
    let pspFrameBuf = Array.zeroCreate<byte> 64
    let pspCmdBuf = Array.zeroCreate<byte> 1024
    let mutable smuLastMsg = 0u
    let mutable smuArgVal = 0u
    let mutable smuRespVal = 0u
    let mutable smuDramAddr = 0UL
    let mutable smuGfxOffAllowed = false
    let initGfxRegs () =
        gfxRegs.Clear()
        faultLatched <- false
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_CNTL] <- 0x00080602u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_CNTL2] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_CNTL3] <- 0x80100007u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_CNTL4] <- 0x000000C1u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_CNTL5] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_STATUS] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_DEFAULT_ADDR_LO32] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_DEFAULT_ADDR_HI32] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXTS_DISABLE] <- 0u
        for vmid in 0 .. 15 do
            let cd = vmid * Navi22Regs.GCVM_CONTEXT_CNTL_STRIDE
            let ad = vmid * Navi22Regs.GCVM_CONTEXT_ADDR_STRIDE
            gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_CNTL + cd)] <- 0u
            gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + ad)] <- 0u
            gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + ad)] <- 0u
            gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + ad)] <- 0u
            gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + ad)] <- 0u
            gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + ad)] <- 0u
            gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + ad)] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_TOP] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_BOT] <- 0xFFFFFFu
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_BASE] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_SYSTEM_APERTURE_LOW_ADDR] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_SYSTEM_APERTURE_HIGH_ADDR] <-
            if vramSize = 0UL then 0u else uint32 ((vramSize - 1UL) >>> 18)
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_LSB] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_MSB] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_MX_L1_TLB_CNTL] <- 0u
        for e in 0 .. 17 do
            gfxRegs.[gcReg (Navi22Regs.GCVM_INVALIDATE_ENG0_SEM + e)] <- 0u
            gfxRegs.[gcReg (Navi22Regs.GCVM_INVALIDATE_ENG0_REQ + e)] <- 0u
            gfxRegs.[gcReg (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + e)] <- 0u
            gfxRegs.[gcReg (Navi22Regs.GCVM_INVALIDATE_ENG0_ADDR_RANGE_LO32 + 2 * e)] <- 0u
            gfxRegs.[gcReg (Navi22Regs.GCVM_INVALIDATE_ENG0_ADDR_RANGE_LO32 + 2 * e + 1)] <- 0u
    let initSdmaRegs () =
        sdmaRegs.Clear()
        sdmaUcodeLoaded.[0] <- false
        sdmaUcodeLoaded.[1] <- false
        let baseOffs =
            [ Navi22Regs.SDMA0_POWER_CNTL; Navi22Regs.SDMA0_CNTL; Navi22Regs.SDMA0_STATUS_REG
              Navi22Regs.SDMA0_F32_CNTL; Navi22Regs.SDMA0_GFX_RB_CNTL; Navi22Regs.SDMA0_GFX_RB_BASE
              Navi22Regs.SDMA0_GFX_RB_BASE_HI; Navi22Regs.SDMA0_GFX_RB_RPTR; Navi22Regs.SDMA0_GFX_RB_RPTR_HI
              Navi22Regs.SDMA0_GFX_RB_WPTR; Navi22Regs.SDMA0_GFX_RB_WPTR_HI; Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL
              Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_HI; Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_LO
              Navi22Regs.SDMA0_GFX_IB_CNTL; Navi22Regs.SDMA0_GFX_DOORBELL; Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET
              Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI; Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO
              Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE ]
        for inst in 0 .. 1 do
            let d = inst * Navi22Regs.SDMA_INSTANCE_STRIDE
            for reg in baseOffs do
                sdmaRegs.[gcReg (reg + d)] <- 0u
            sdmaRegs.[gcReg (Navi22Regs.SDMA0_F32_CNTL + d)] <- 1u      // halted
            sdmaRegs.[gcReg (Navi22Regs.SDMA0_STATUS_REG + d)] <- 1u    // IDLE bit 0
            sdmaState.[inst].Rptr <- 0UL
            sdmaState.[inst].Wptr <- 0UL
            sdmaState.[inst].LastPolledWptr <- 0UL
            sdmaState.[inst].PollForce <- false
            sdmaState.[inst].Ib <- None
            sdmaState.[inst].Executed <- 0L
            sdmaState.[inst].Traps <- 0L
            sdmaState.[inst].Blocked <- false
            sdmaState.[inst].Faulted <- false
        sdmaRegs.[gcReg1 Navi22Regs.SDMA0_UCODE_ADDR] <- 0u
        sdmaRegs.[gcReg1 Navi22Regs.SDMA0_UCODE_DATA] <- 0u
        sdmaRegs.[gcReg1 Navi22Regs.SDMA1_UCODE_ADDR] <- 0u
        sdmaRegs.[gcReg1 Navi22Regs.SDMA1_UCODE_DATA] <- 0u
    let initMailboxStubs () =
        pspBlStatus <- if enableMailboxStubs then 0x80000000u else 0u
        pspFwAddr <- 0u
        pspSosAlive <- false
        pspTosStatus <- 0u
        pspRingBase <- 0UL
        pspRingLen <- 0u
        pspRingActive <- false
        pspKmRingWptr <- 0u
        pspKmRingRptr <- 0u
        pspRingLoVal <- 0u
        pspRingHiVal <- 0u
        pspTmrMc <- 0UL
        pspTmrSize <- 0UL
        pspTmrNext <- 0UL
        pspCommands <- 0
        pspCmdFailures <- 0
        pspLoadedFw.Clear()
        smuLastMsg <- 0u
        smuArgVal <- 0u
        smuRespVal <- if enableMailboxStubs then Navi22Regs.PPSMC_Result_OK else 0u
        smuDramAddr <- 0UL
        smuGfxOffAllowed <- false
    let initIhRegs () =
        ihRegs.Clear()
        ihTimestamp <- 0UL
        for v in 0 .. 15 do
            ihRegs.[ossReg (Navi22Regs.IH_VMID_0_LUT + v)] <- 0u
            ihRegs.[ossReg (Navi22Regs.IH_VMID_0_LUT_MM + v)] <- 0u
        for ring in ihRings do
            ring.Wptr <- 0u
            ring.Overflow <- false
            ring.Posted <- 0L
            ring.Dropped <- 0L
            ihRegs.[ring.CntlReg] <- 0u
            ihRegs.[ring.BaseReg] <- 0u
            ihRegs.[ring.BaseHiReg] <- 0u
            ihRegs.[ring.RptrReg] <- 0u
            ihRegs.[ring.WptrReg] <- 0u
            ihRegs.[ring.DbRptrReg] <- 0u
        for off in
            [ Navi22Regs.IH_RB_WPTR_ADDR_HI; Navi22Regs.IH_RB_WPTR_ADDR_LO
              Navi22Regs.IH_CNTL; Navi22Regs.IH_CNTL2; Navi22Regs.IH_STATUS ] do
            ihRegs.[ossReg off] <- 0u
    let initCpRegs () =
        cpRegs.Clear()
        configRegs.Clear()
        contextRegs.Clear()
        shRegs.Clear()
        uconfigRegs.Clear()
        hqdQueues.Clear()
        hqdPostedDoorbells.Clear()
        mecPendingKick.Clear()
        cpRptr <- 0UL
        cpWptr <- 0UL
        cpLastPolledWptr <- 0UL
        cpPollForce <- false
        cpExecuted <- 0L
        cpEops <- 0L
        cpDispatches <- 0L
        cpFaulted <- false
        cpBlocked <- false
        cpAtomicReturn <- 0UL
        cpGfxPredicate <- true
        cpIbStack <- []
        for off in
            [ Navi22Regs.GRBM_STATUS; Navi22Regs.GRBM_GFX_CNTL; Navi22Regs.CP_STAT
              Navi22Regs.CP_RB0_RPTR; Navi22Regs.CP_RB_WPTR_DELAY
              Navi22Regs.CP_RB_WPTR_POLL_CNTL; Navi22Regs.CP_RB0_BASE; Navi22Regs.CP_RB0_CNTL
              Navi22Regs.CP_RB0_RPTR_ADDR; Navi22Regs.CP_RB0_RPTR_ADDR_HI; Navi22Regs.CP_RB_VMID
              Navi22Regs.CP_RB0_WPTR; Navi22Regs.CP_RB0_WPTR_HI
              Navi22Regs.CP_RB_DOORBELL_RANGE_LOWER; Navi22Regs.CP_RB_DOORBELL_RANGE_UPPER
              Navi22Regs.CP_MEC_DOORBELL_RANGE_LOWER; Navi22Regs.CP_MEC_DOORBELL_RANGE_UPPER
              Navi22Regs.CP_INT_CNTL_RING0; Navi22Regs.CP_RB0_BASE_HI
              Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO; Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI
              Navi22Regs.CP_RB_DOORBELL_CONTROL; Navi22Regs.CP_RB_ACTIVE ] do
            cpRegs.[gcReg off] <- 0u
        for p in 0 .. 3 do
            cpRegs.[gcReg (Navi22Regs.CP_ME1_PIPE0_INT_CNTL + p)] <- 0u
            cpRegs.[gcReg (Navi22Regs.CP_ME2_PIPE0_INT_CNTL + p)] <- 0u
        cpRegs.[gcReg1 Navi22Regs.RLC_CP_SCHEDULERS] <- 0u
        cpRegs.[gcReg1 Navi22Regs.CP_MEC_ME1_UCODE_DATA] <- 0u
        cpRegs.[gcReg1 Navi22Regs.CP_MEC_ME2_UCODE_DATA] <- 0u
        // MEC_ME2_HALT (bit 28) | MEC_ME1_HALT (bit 30) at reset.
        cpRegs.[gcReg Navi22Regs.CP_MEC_CNTL] <- (1u <<< 28) ||| (1u <<< 30)
        // CE_HALT (bit 24) | PFP_HALT (bit 26) | ME_HALT (bit 28) at reset.
        cpRegs.[gcReg Navi22Regs.CP_ME_CNTL] <- (1u <<< 24) ||| (1u <<< 26) ||| (1u <<< 28)
    let readPhysBytes (phys: uint64) (dst: byte[]) (dstOff: int) (len: int) =
        if len = 0 then true
        elif phys < vramSize && uint64 len <= vramSize - phys then
            match vram with
            | Some m -> m.ReadBytes(phys, dst, dstOff, len)
            | None -> false
        elif phys >= vramSize then
            host.DmaRead(phys, dst, dstOff, len)
        else
            false
    let canWritePhys (phys: uint64) (len: int) =
        if len = 0 then true
        elif phys < vramSize && uint64 len <= vramSize - phys then
            match vram with
            | Some m -> phys <= m.Size && uint64 len <= m.Size - phys
            | None -> false
        elif phys >= vramSize then
            true
        else
            false
    let writePhysBytes (phys: uint64) (src: byte[]) (srcOff: int) (len: int) =
        if len = 0 then true
        elif phys < vramSize && uint64 len <= vramSize - phys then
            match vram with
            | Some m -> m.WriteBytes(phys, src, srcOff, len)
            | None -> false
        elif phys >= vramSize then
            host.DmaWrite(phys, src, srcOff, len)
        else
            false
    let writePhysU32 (phys: uint64) (v: uint32) =
        let b = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteUInt32LittleEndian(Span(b), v)
        writePhysBytes phys b 0 4
    let reported = HashSet<string>()
    let report key =
        if reported.Add key then host.Log(2, "navi22 unsupported " + key)
    let observe key =
        if reported.Add key then host.Log(0, "navi22 " + key)
    // OSSSYS v5.0 IH rings 0..2 helpers (navi10_ih.c, osssys_5_0_0_sh_mask.h).
    let ihCntlOf (r: IhRingState) = ihRegs.[r.CntlReg]
    let ihEnabledOf (r: IhRingState) =
        enableMailboxStubs && (ihCntlOf r &&& 1u <> 0u) && (ihCntlOf r &&& (1u <<< 17) <> 0u)
    let ihRingSizeOf (r: IhRingState) =
        // Offset fields use mask 0x3FFFC (max 256 KiB); require power-of-two size in [64 B, 256 KiB].
        let bits = int ((ihCntlOf r >>> 1) &&& 0x1Fu)
        if bits < 4 || bits > 16 then 0u else 4u <<< bits
    let ihRingBaseOf (r: IhRingState) =
        (uint64 ihRegs.[r.BaseReg] <<< 8) |||
        (uint64 (ihRegs.[r.BaseHiReg] &&& 0xFFu) <<< 40)
    let ihWbAddr () =
        uint64 (ihRegs.[ossReg Navi22Regs.IH_RB_WPTR_ADDR_LO] &&& 0xFFFFFFFCu) |||
        (uint64 (ihRegs.[ossReg Navi22Regs.IH_RB_WPTR_ADDR_HI] &&& 0xFFFFu) <<< 32)
    let ihRptrOf (r: IhRingState) = ihRegs.[r.RptrReg] &&& 0x3FFE0u
    let ihWptrRegOf (r: IhRingState) = r.Wptr ||| (if r.Overflow then 1u else 0u)
    let ihUnread (r: IhRingState) (rptrVal: uint32) =
        let size = ihRingSizeOf r
        size >= 64u && ((rptrVal &&& 0x3FFE0u) % size) <> ((r.Wptr &&& 0x3FFE0u) % size)
    let ihPasidOf (vmid: int) =
        int (ihRegs.[ossReg (Navi22Regs.IH_VMID_0_LUT + (vmid &&& 0xF))] &&& 0xFFFFu)
    let ihWriteback (ringIdx: int) (r: IhRingState) =
        if r.HasWptrWb && (ihCntlOf r &&& (1u <<< 8)) <> 0u then
            let wb = ihWbAddr ()
            if wb <> 0UL && not (writePhysU32 wb (ihWptrRegOf r)) then
                report ($"IH ring {ringIdx} wptr writeback fault addr=0x{wb:x}")
    let postIvToRing (ringIdx: int) (client: int) (src: int) (ringId: int) (vmid: int) (d0: uint32) (d1: uint32) (d2: uint32) (d3: uint32) =
        if ringIdx < 0 || ringIdx >= ihRings.Length then false
        else
            let r = ihRings.[ringIdx]
            if not (ihEnabledOf r) then
                r.Dropped <- r.Dropped + 1L
                false
            else
                let size = ihRingSizeOf r
                let baseAddr = ihRingBaseOf r
                if size < 64u || baseAddr = 0UL then
                    r.Dropped <- r.Dropped + 1L
                    false
                else
                    let rawRptr = ihRegs.[r.RptrReg]
                    if (rawRptr &&& 0x1Cu) <> 0u then
                        report ($"IH ring {ringIdx} unaligned rptr 0x{rawRptr:x}")
                    if (r.Wptr &&& 0x1Cu) <> 0u then
                        report ($"IH ring {ringIdx} unaligned wptr 0x{r.Wptr:x}")
                    let rptr = (rawRptr &&& 0x3FFE0u) % size
                    let cur = (r.Wptr &&& 0x3FFE0u) % size
                    let next = (cur + 32u) % size
                    if next = rptr then
                        // Ring full: set RB_OVERFLOW when WPTR_OVERFLOW_ENABLE (bit 16) is set.
                        if ihCntlOf r &&& (1u <<< 16) <> 0u then r.Overflow <- true
                        r.Dropped <- r.Dropped + 1L
                        ihRegs.[r.WptrReg] <- ihWptrRegOf r
                        ihWriteback ringIdx r
                        host.RaiseVector 0
                        true
                    else
                        let nextTs = ihTimestamp + 1UL
                        let pasid = ihPasidOf vmid
                        let s = Span(ihEntry)
                        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0),
                            uint32 (client &&& 0xFF) ||| (uint32 (src &&& 0xFF) <<< 8) |||
                            (uint32 (ringId &&& 0xFF) <<< 16) ||| (uint32 (vmid &&& 0xF) <<< 24))
                        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(4), uint32 nextTs)
                        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(8), uint32 (nextTs >>> 32) &&& 0xFFFFu)
                        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(12), uint32 (pasid &&& 0xFFFF))
                        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(16), d0)
                        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(20), d1)
                        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(24), d2)
                        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(28), d3)
                        let entryAddr = baseAddr + uint64 cur
                        if not (writePhysBytes entryAddr ihEntry 0 32) then
                            report ($"IH ring {ringIdx} write fault addr=0x{entryAddr:x}")
                            r.Dropped <- r.Dropped + 1L
                            false
                        else
                            ihTimestamp <- nextTs
                            r.Wptr <- next
                            ihRegs.[r.WptrReg] <- ihWptrRegOf r
                            r.Posted <- r.Posted + 1L
                            ihWriteback ringIdx r
                            host.RaiseVector 0
                            true
    let notifyIrq (client: int) (src: int) (ringId: int) (vmid: int) (d0: uint32) (d1: uint32) (d2: uint32) (d3: uint32) =
        if ihEnabledOf ihRings.[0] then postIvToRing 0 client src ringId vmid d0 d1 d2 d3 |> ignore
        else host.RaiseVector 0
    let latchGfxFault (vmid: int) (addr: uint64) (write: bool) =
        let v = vmid &&& 0xF
        let stReg = gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS
        let statusVal =
            if faultLatched then
                let s = gfxRegs.[stReg] ||| 1u
                gfxRegs.[stReg] <- s
                s
            else
                faultLatched <- true
                let s = (uint32 v <<< 20) ||| (if write then 1u <<< 18 else 0u) ||| (1u <<< 8)
                gfxRegs.[stReg] <- s
                gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32] <- uint32 (addr >>> 12)
                gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32] <- uint32 (addr >>> 44) &&& 0xFu
                s
        // Keep cold 3-arg Navi22 silent; in active engine mode route GFXHUB retry faults to
        // IH ring 1 when ring 1 is enabled and retry mode is set in GCVM_L2_PROTECTION_FAULT_CNTL{,2}.
        if enableMailboxStubs then
            let faultCntl = gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL]
            let faultCntl2 = gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2]
            let retryMode =
                (faultCntl &&& Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_CRASH_ON_RETRY) = 0u &&
                ((faultCntl &&& Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK) <> 0u ||
                 (faultCntl2 &&& Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2_ENABLE_RETRY_INT) <> 0u)
            let d0 = uint32 (addr >>> 12)
            let hiNibble = uint32 (addr >>> 44) &&& 0xFu
            if retryMode && ihEnabledOf ihRings.[1] then
                let dir = if write then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ
                let d1 = hiNibble ||| dir ||| Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY
                postIvToRing 1 Navi22Regs.IH_CLIENTID_UTCL2 Navi22Regs.UTCL2_1_0_SRCID_FAULT 1 v d0 d1 statusVal 0u |> ignore
            else
                notifyIrq Navi22Regs.IH_CLIENTID_UTCL2 Navi22Regs.UTCL2_1_0_SRCID_FAULT 0 v d0 hiNibble statusVal 0u
    let readLmemU64 (pos: uint64) =
        let tmp = Array.zeroCreate<byte> 8
        if readPhysBytes pos tmp 0 8 then Some (BinaryPrimitives.ReadUInt64LittleEndian(ReadOnlySpan(tmp)))
        else None
    // Shared GFXHUB v2.1 page-table walker for VMID 0..15 (depth 0 flat or depth 1..3 multi-level).
    let walkPageTables (root: uint64) (depth: int) (blockSize: int) (off: uint64) : uint64 option =
        let addrMask = 0x0000FFFFFFFFF000UL
        if depth = 0 then
            let pteAddr = root + (off >>> 12) * 8UL
            match readLmemU64 pteAddr with
            | Some pte when pte &&& 1UL <> 0UL ->
                Some ((pte &&& addrMask) ||| (off &&& 0xFFFUL))
            | _ -> None
        else
            let ptbBits = 9 + blockSize
            let mutable table = root
            let mutable level = depth
            let mutable result : uint64 option = None
            let mutable doneWalk = false
            while not doneWalk do
                if level > 0 then
                    let l = level - 1
                    let shift = 12 + ptbBits + 9 * l
                    let idx = (off >>> shift) &&& 0x1FFUL
                    match readLmemU64 (table + idx * 8UL) with
                    | Some pde when pde &&& 1UL <> 0UL ->
                        if pde &&& (1UL <<< 54) <> 0UL then
                            // AMDGPU_PDE_PTE (bit 54): PDE acts as huge-page leaf entry.
                            let pageMask = (1UL <<< shift) - 1UL
                            result <- Some (((pde &&& addrMask) &&& ~~~pageMask) ||| (off &&& pageMask))
                            doneWalk <- true
                        else
                            table <- pde &&& 0x0000FFFFFFFFFFC0UL
                            level <- level - 1
                    | _ ->
                        doneWalk <- true
                else
                    let idx = (off >>> 12) &&& ((1UL <<< ptbBits) - 1UL)
                    match readLmemU64 (table + idx * 8UL) with
                    | Some pte when pte &&& 1UL <> 0UL ->
                        result <- Some ((pte &&& addrMask) ||| (off &&& 0xFFFUL))
                    | _ -> ()
                    doneWalk <- true
            result
    let translateVmid (vmid: int) (mcAddr: uint64) (write: bool) (latchFault: bool) : uint64 option =
        let fault () = if latchFault then latchGfxFault vmid mcAddr write
        if vmid < 0 || vmid > 15 then
            fault ()
            None
        elif (gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXTS_DISABLE] &&& (1u <<< vmid)) <> 0u then
            fault ()
            None
        else
            let cd = vmid * Navi22Regs.GCVM_CONTEXT_CNTL_STRIDE
            let ad = vmid * Navi22Regs.GCVM_CONTEXT_ADDR_STRIDE
            let cntl = gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_CNTL + cd)]
            let ptStart =
                ((uint64 gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + ad)] |||
                  (uint64 gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + ad)] <<< 32)) &&& 0xFFFFFFFFFUL) <<< 12
            let ptEnd =
                (((uint64 gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + ad)] |||
                   (uint64 gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + ad)] <<< 32)) &&& 0xFFFFFFFFFUL) <<< 12) ||| 0xFFFUL
            let addrMask = 0x0000FFFFFFFFF000UL
            if cntl &&& 1u <> 0u && mcAddr >= ptStart && mcAddr <= ptEnd then
                let depth = int ((cntl >>> 1) &&& 3u)
                let blockSize = int ((cntl >>> 3) &&& 0xFu)
                let root =
                    (uint64 gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + ad)] |||
                     (uint64 gfxRegs.[gcReg (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + ad)] <<< 32)) &&& addrMask
                match walkPageTables root depth blockSize (mcAddr - ptStart) with
                | Some phys -> Some phys
                | None ->
                    fault ()
                    None
            elif vmid = 0 && mcAddr < vramSize then
                Some mcAddr
            elif vmid = 0 then
                let agpBot = uint64 (gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_BOT] &&& 0xFFFFFFu) <<< 24
                let agpTop = (uint64 (gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_TOP] &&& 0xFFFFFFu) <<< 24) ||| 0xFFFFFFUL
                let agpBase = uint64 (gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_BASE] &&& 0x3FFFFu) <<< 24
                if agpBot <= agpTop && mcAddr >= agpBot && mcAddr <= agpTop then
                    Some (mcAddr - agpBot + agpBase)
                else
                    fault ()
                    None
            else
                // Non-zero VMIDs never alias to physical VRAM identity or AGP aperture.
                fault ()
                None
    let readMcBytesV (vmid: int) (mcAddr: uint64) (dst: byte[]) (dstOff: int) (len: int) (latchFault: bool) =
        if len < 0 || dstOff < 0 || dstOff > dst.Length || len > dst.Length - dstOff then false
        elif len > 0 && mcAddr > UInt64.MaxValue - uint64 (len - 1) then false
        else
            let mutable left = len
            let mutable cur = mcAddr
            let mutable off = dstOff
            let mutable ok = true
            while ok && left > 0 do
                let chunk = min left (4096 - int (cur &&& 0xFFFUL))
                match translateVmid vmid cur false latchFault with
                | Some phys ->
                    if readPhysBytes phys dst off chunk then
                        cur <- cur + uint64 chunk
                        off <- off + chunk
                        left <- left - chunk
                    else
                        ok <- false
                | None -> ok <- false
            ok
    /// Fetch `availDw` dwords from a wrapped ring in at most two contiguous reads.
    /// Mirrors `WrappedRing.fetch` using `readMcBytesV` so VM faults are latched properly,
    /// overflow is rejected before any read, and a first-segment fault short-circuits wrap.
    let fetchWrappedRing (vmid: int) (baseAddr: uint64) (sizeDw: uint64) (rpDw: uint64) (availDw: int) : WrappedRingFetch =
        if availDw <= 0 then WrappedRingFetch.Data [||]
        elif WrappedRing.hasOverflow baseAddr sizeDw rpDw availDw then WrappedRingFetch.Overflow
        else
            let firstDw = int (min (uint64 availDw) (sizeDw - rpDw))
            let secondDw = availDw - firstDw
            let rOff = rpDw * 4UL
            let raw = Array.zeroCreate<byte> (availDw * 4)
            let firstOk = readMcBytesV vmid (baseAddr + rOff) raw 0 (firstDw * 4) true
            let wrapOk = not firstOk || secondDw <= 0 || readMcBytesV vmid baseAddr raw (firstDw * 4) (secondDw * 4) true
            if not firstOk then WrappedRingFetch.ReadFault (baseAddr + rOff)
            elif not wrapOk then WrappedRingFetch.ReadFault baseAddr
            else
                let dws = Array.zeroCreate<uint32> availDw
                Buffer.BlockCopy(raw, 0, dws, 0, raw.Length)
                WrappedRingFetch.Data dws
    let writeMcBytesV (vmid: int) (mcAddr: uint64) (src: byte[]) (srcOff: int) (len: int) (latchFault: bool) =
        if len < 0 || srcOff < 0 || srcOff > src.Length || len > src.Length - srcOff then false
        elif len = 0 then true
        elif mcAddr > UInt64.MaxValue - uint64 (len - 1) then false
        else
            let firstOff = int (mcAddr &&& 0xFFFUL)
            if len <= 4096 - firstOff then
                match translateVmid vmid mcAddr true latchFault with
                | Some phys -> writePhysBytes phys src srcOff len
                | None -> false
            else
                // Two-phase translate/bounds-check then write (with rollback on phys-write failure)
                // so a fault or failed write on a later page leaves earlier pages untouched.
                let pageCount = int ((int64 firstOff + int64 len + 4095L) >>> 12)
                let segs = Array.zeroCreate<struct (uint64 * int * int)> pageCount
                let mutable left = len
                let mutable cur = mcAddr
                let mutable off = srcOff
                let mutable i = 0
                let mutable ok = true
                while ok && left > 0 do
                    let chunk = min left (4096 - int (cur &&& 0xFFFUL))
                    match translateVmid vmid cur true latchFault with
                    | Some phys when canWritePhys phys chunk ->
                        segs.[i] <- struct (phys, off, chunk)
                        i <- i + 1
                        cur <- cur + uint64 chunk
                        off <- off + chunk
                        left <- left - chunk
                    | _ -> ok <- false
                if ok then
                    let backups = Array.zeroCreate<byte[]> (i - 1)
                    let mutable j = 0
                    while ok && j < i do
                        let struct (phys, sOff, chunk) = segs.[j]
                        if j < i - 1 then
                            let prev = Array.zeroCreate<byte> chunk
                            if readPhysBytes phys prev 0 chunk then
                                backups.[j] <- prev
                        ok <- writePhysBytes phys src sOff chunk
                        if not ok then
                            for k = j - 1 downto 0 do
                                let prev = backups.[k]
                                if not (isNull prev) then
                                    let struct (pPhys, _, pChunk) = segs.[k]
                                    writePhysBytes pPhys prev 0 pChunk |> ignore
                        j <- j + 1
                ok
    let readMcU32V (vmid: int) (mcAddr: uint64) (latchFault: bool) =
        let b = Array.zeroCreate<byte> 4
        if readMcBytesV vmid mcAddr b 0 4 latchFault then Some (BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan(b)))
        else None
    let readMcU64V (vmid: int) (mcAddr: uint64) (latchFault: bool) =
        let b = Array.zeroCreate<byte> 8
        if readMcBytesV vmid mcAddr b 0 8 latchFault then Some (BinaryPrimitives.ReadUInt64LittleEndian(ReadOnlySpan(b)))
        else None
    let writeMcU32V (vmid: int) (mcAddr: uint64) (v: uint32) (latchFault: bool) =
        let b = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteUInt32LittleEndian(Span(b), v)
        writeMcBytesV vmid mcAddr b 0 4 latchFault
    let writeMcU64V (vmid: int) (mcAddr: uint64) (v: uint64) (latchFault: bool) =
        let b = Array.zeroCreate<byte> 8
        BinaryPrimitives.WriteUInt64LittleEndian(Span(b), v)
        writeMcBytesV vmid mcAddr b 0 8 latchFault
    let readMcBytes mcAddr dst dstOff len latchFault = readMcBytesV 0 mcAddr dst dstOff len latchFault
    let writeMcBytes mcAddr src srcOff len latchFault = writeMcBytesV 0 mcAddr src srcOff len latchFault
    let writeMcU32 mcAddr v latchFault = writeMcU32V 0 mcAddr v latchFault
    let mcPair lo hi = uint64 lo ||| (uint64 hi <<< 32)
    let rd32le (b: byte[]) o = BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan(b, o, 4))
    let wr32le (b: byte[]) o (v: uint32) = BinaryPrimitives.WriteUInt32LittleEndian(Span(b, o, 4), v)
    let executePspCmd () =
        let bufSize = rd32le pspCmdBuf 0
        let id = rd32le pspCmdBuf 8
        let u = 28 // struct psp_gfx_cmd_resp command union offset (psp_gfx_if.h)
        let mutable status = Navi22Regs.PSP_GFX_STATUS_OK
        let mutable fwLo = 0u
        let mutable fwHi = 0u
        let mutable session = 0u
        let mutable pending = NoPspCommit
        if bufSize < 960u then
            status <- Navi22Regs.PSP_GFX_STATUS_INVALID_PARAM
        else
            match id with
            | c when c = Navi22Regs.GFX_CMD_ID_SETUP_TMR ->
                let addr = mcPair (rd32le pspCmdBuf u) (rd32le pspCmdBuf (u + 4))
                let size = uint64 (rd32le pspCmdBuf (u + 8))
                if size < 4096UL || ((addr ||| size) &&& 0xFFFUL) <> 0UL || addr > UInt64.MaxValue - (size - 1UL) then
                    status <- Navi22Regs.PSP_GFX_STATUS_INVALID_PARAM
                else
                    pending <- CommitPspSetupTmr (addr, size)
            | c when c = Navi22Regs.GFX_CMD_ID_DESTROY_TMR ->
                pending <- CommitPspDestroyTmr
            | c when c = Navi22Regs.GFX_CMD_ID_LOAD_IP_FW ->
                let src = mcPair (rd32le pspCmdBuf u) (rd32le pspCmdBuf (u + 4))
                let fwSize = rd32le pspCmdBuf (u + 8)
                let fwType = int (rd32le pspCmdBuf (u + 12))
                if pspTmrSize = 0UL || fwSize = 0u || fwSize > maxPspFwBytes ||
                   pspTmrNext >= pspTmrSize || uint64 fwSize > pspTmrSize - pspTmrNext then
                    status <- Navi22Regs.PSP_GFX_STATUS_NO_MEM
                elif pspTmrMc > UInt64.MaxValue - pspTmrNext then
                    report ($"PSP LOAD_IP_FW dst base address overflow tmr=0x{pspTmrMc:x} next=0x{pspTmrNext:x}")
                    status <- Navi22Regs.PSP_GFX_STATUS_NO_MEM
                else
                    let dst = pspTmrMc + pspTmrNext
                    let span = uint64 (fwSize - 1u)
                    if src > UInt64.MaxValue - span || dst > UInt64.MaxValue - span then
                        report ($"PSP LOAD_IP_FW address overflow src=0x{src:x} dst=0x{dst:x} size={fwSize}")
                        status <- Navi22Regs.PSP_GFX_STATUS_NO_MEM
                    else
                        let img = Array.zeroCreate<byte> (int fwSize)
                        if readMcBytes src img 0 img.Length false && writeMcBytes dst img 0 img.Length false then
                            let ver = if img.Length >= 4 then rd32le img 0 else 0u
                            let nextTmr = (pspTmrNext + uint64 fwSize + 0xFFFUL) &&& ~~~0xFFFUL
                            fwLo <- uint32 dst
                            fwHi <- uint32 (dst >>> 32)
                            pending <- CommitPspFw ({ Type = fwType; Size = img.Length; TmrMc = dst; Version = ver }, nextTmr)
                        else
                            status <- Navi22Regs.PSP_GFX_STATUS_NO_MEM
            | _ ->
                status <- Navi22Regs.PSP_GFX_STATUS_UNSUPPORTED
        // psp_gfx_resp at +864 (96 bytes).
        Array.Clear(pspCmdBuf, 864, 96)
        wr32le pspCmdBuf 864 status
        wr32le pspCmdBuf 868 session
        wr32le pspCmdBuf 872 fwLo
        wr32le pspCmdBuf 876 fwHi
        status, pending
    let processPspRing (wptr: uint32) =
        if pspRingActive && pspSosAlive && pspRingLen >= 64u && (pspRingLen &&& 63u) = 0u then
            let sizeDw = pspRingLen / 4u
            let target = wptr % sizeDw
            let mutable guard = 0
            let mutable stop = false
            while not stop && pspKmRingRptr <> target && guard < 64 do
                let availDw = (target + sizeDw - pspKmRingRptr) % sizeDw
                if availDw < 16u then
                    stop <- true
                else
                    guard <- guard + 1
                    let rptrBytes = uint64 pspKmRingRptr * 4UL
                    if pspRingBase > UInt64.MaxValue - rptrBytes || pspRingBase + rptrBytes > UInt64.MaxValue - 63UL then
                        report ($"PSP GPCOM ring address overflow base=0x{pspRingBase:x} rptr=0x{pspKmRingRptr:x}")
                        pspCmdFailures <- pspCmdFailures + 1
                        stop <- true
                    else
                        let frameAddr = pspRingBase + rptrBytes
                        if not (readMcBytes frameAddr pspFrameBuf 0 64 false) then
                            report ($"PSP GPCOM ring read fault addr=0x{frameAddr:x}")
                            pspCmdFailures <- pspCmdFailures + 1
                            stop <- true
                        else
                            let cmdMc = mcPair (rd32le pspFrameBuf 0) (rd32le pspFrameBuf 4)
                            let fenceMc = mcPair (rd32le pspFrameBuf 12) (rd32le pspFrameBuf 16)
                            let fenceVal = rd32le pspFrameBuf 20
                            if cmdMc > UInt64.MaxValue - 1023UL then
                                report ($"PSP command buffer address overflow addr=0x{cmdMc:x}")
                                pspCmdFailures <- pspCmdFailures + 1
                                stop <- true
                            elif not (readMcBytes cmdMc pspCmdBuf 0 1024 false) then
                                report ($"PSP command buffer read fault addr=0x{cmdMc:x}")
                                pspCmdFailures <- pspCmdFailures + 1
                                stop <- true
                            else
                                let status, pending = executePspCmd ()
                                // Response must be written before the fence (psp_v11_0 / amdgpu_psp.c).
                                if not (writeMcBytes (cmdMc + 864UL) pspCmdBuf 864 96 false) then
                                    report ($"PSP response write fault addr=0x{cmdMc + 864UL:x}")
                                    pspCmdFailures <- pspCmdFailures + 1
                                    stop <- true
                                elif fenceMc <> 0UL && fenceMc > UInt64.MaxValue - 3UL then
                                    report ($"PSP fence address overflow addr=0x{fenceMc:x}")
                                    pspCmdFailures <- pspCmdFailures + 1
                                    stop <- true
                                elif fenceMc <> 0UL && not (writeMcU32 fenceMc fenceVal false) then
                                    report ($"PSP fence write fault addr=0x{fenceMc:x}")
                                    pspCmdFailures <- pspCmdFailures + 1
                                    stop <- true
                                else
                                    match pending with
                                    | NoPspCommit -> ()
                                    | CommitPspSetupTmr (addr, size) ->
                                        pspTmrMc <- addr
                                        pspTmrSize <- size
                                        pspTmrNext <- 0UL
                                    | CommitPspDestroyTmr ->
                                        pspTmrMc <- 0UL
                                        pspTmrSize <- 0UL
                                        pspTmrNext <- 0UL
                                    | CommitPspFw (fw, nextTmr) ->
                                        pspLoadedFw.[fw.Type] <- fw
                                        if fw.Type = Navi22Regs.GFX_FW_TYPE_SDMA0 then sdmaUcodeLoaded.[0] <- true
                                        elif fw.Type = Navi22Regs.GFX_FW_TYPE_SDMA1 then sdmaUcodeLoaded.[1] <- true
                                        pspTmrNext <- nextTmr
                                    if status <> Navi22Regs.PSP_GFX_STATUS_OK then pspCmdFailures <- pspCmdFailures + 1
                                    pspCommands <- pspCommands + 1
                                    pspKmRingRptr <- (pspKmRingRptr + 16u) % sizeDw
    let handleSmuMsg msg arg =
        smuLastMsg <- msg
        let ok v = Navi22Regs.PPSMC_Result_OK, v
        match msg with
        | m when m = Navi22Regs.PPSMC_MSG_TestMessage -> ok (arg + 1u)
        | m when m = Navi22Regs.PPSMC_MSG_GetSmuVersion -> ok 0x00410000u
        | m when m = Navi22Regs.PPSMC_MSG_GetDriverIfVersion -> ok Navi22Regs.SMU11_DRIVER_IF_VERSION_NAVY_FLOUNDER
        | m when m = Navi22Regs.PPSMC_MSG_SetDriverDramAddrHigh ->
            smuDramAddr <- (smuDramAddr &&& 0xFFFFFFFFUL) ||| (uint64 arg <<< 32); ok 0u
        | m when m = Navi22Regs.PPSMC_MSG_SetDriverDramAddrLow ->
            smuDramAddr <- (smuDramAddr &&& 0xFFFFFFFF00000000UL) ||| uint64 arg; ok 0u
        | m when m = Navi22Regs.PPSMC_MSG_AllowGfxOff -> smuGfxOffAllowed <- true; ok 0u
        | m when m = Navi22Regs.PPSMC_MSG_DisallowGfxOff -> smuGfxOffAllowed <- false; ok 0u
        | m when m = Navi22Regs.PPSMC_MSG_PowerUpVcn || m = Navi22Regs.PPSMC_MSG_PowerDownVcn ||
                 m = Navi22Regs.PPSMC_MSG_PowerUpJpeg || m = Navi22Regs.PPSMC_MSG_PowerDownJpeg -> ok 0u
        | _ -> Navi22Regs.PPSMC_Result_UnknownCmd, 0u
    let discovery =
        match capture with
        | Some data -> DiscoveryBinary.validateNavi22 data; data
        | None -> DiscoveryBinary.navi22 ()
    let publish () =
        match vram with
        | Some m ->
            m.WriteBytes(tmr, discovery, 0, discovery.Length) |> ignore
            host.Log(0, if capture.IsNone then "navi22 public IP layout published" else "navi22 Linux discovery capture published")
        | None -> ()
    let mutable mmIndex = 0u
    let mutable mmIndexHi = 0u
    let bars =
        [ { Index = 2; Is64 = true; Prefetch = true; Io = false; Size = chip.DoorbellBarSize }
          { Index = 4; Is64 = false; Prefetch = false; Io = true; Size = 256L }
          { Index = 5; Is64 = false; Prefetch = false; Io = false; Size = chip.MmioBarSize } ]
    let isModeledReg (off: uint64) =
        gfxRegs.ContainsKey off || sdmaRegs.ContainsKey off || ihRegs.ContainsKey off || cpRegs.ContainsKey off
    let isGcIndirectReg (off: uint64) =
        let dw = int (off >>> 2)
        (dw >= Navi22Regs.PACKET3_SET_CONFIG_REG_START && dw < Navi22Regs.PACKET3_SET_CONFIG_REG_END) ||
        (dw >= Navi22Regs.PACKET3_SET_CONTEXT_REG_START && dw < Navi22Regs.PACKET3_SET_CONTEXT_REG_END) ||
        (dw >= Navi22Regs.PACKET3_SET_SH_REG_START && dw < Navi22Regs.PACKET3_SET_SH_REG_END) ||
        (dw >= Navi22Regs.PACKET3_SET_UCONFIG_REG_START && dw < Navi22Regs.PACKET3_SET_UCONFIG_REG_END)
    let tryWriteNbioHdp (off: uint64) (v: uint32) =
        match nbioHdpFlushPair with
        | Some (cfgReq, cfgDone) when off = cfgReq ->
            nbioRegs.[cfgReq] <- v
            nbioRegs.[cfgDone] <- v
            true
        | Some (_, cfgDone) when off = cfgDone ->
            nbioRegs.[cfgDone] <- v
            true
        | _ when nbioRegs.ContainsKey off ->
            nbioRegs.[off] <- v
            true
        | _ -> false
    let readRegByByteOff (off: uint64) =
        let mutable v = 0u
        if gfxRegs.TryGetValue(off, &v) then v
        elif sdmaRegs.TryGetValue(off, &v) then v
        elif ihRegs.TryGetValue(off, &v) then v
        elif cpRegs.TryGetValue(off, &v) then v
        elif nbioRegs.TryGetValue(off, &v) then v
        else
            let dw = int (off >>> 2)
            if shRegs.TryGetValue(dw, &v) then v
            elif uconfigRegs.TryGetValue(dw, &v) then v
            elif configRegs.TryGetValue(dw, &v) then v
            elif contextRegs.TryGetValue(dw, &v) then v
            else 0u
    let writeRegByByteOff (off: uint64) (v: uint32) =
        if off = l2StatusReg || off = grbmStatusReg || off = cpStatReg then ()
        elif gfxRegs.ContainsKey off then gfxRegs.[off] <- v
        elif sdmaRegs.ContainsKey off then sdmaRegs.[off] <- v
        elif ihRegs.ContainsKey off then ihRegs.[off] <- v
        elif cpRegs.ContainsKey off then cpRegs.[off] <- v
        elif tryWriteNbioHdp off v then ()
        else
            let dw = int (off >>> 2)
            if dw >= Navi22Regs.PACKET3_SET_SH_REG_START && dw < Navi22Regs.PACKET3_SET_SH_REG_END then
                shRegs.[dw] <- v
            elif dw >= Navi22Regs.PACKET3_SET_CONFIG_REG_START && dw < Navi22Regs.PACKET3_SET_CONFIG_REG_END then
                configRegs.[dw] <- v
            elif dw >= Navi22Regs.PACKET3_SET_CONTEXT_REG_START && dw < Navi22Regs.PACKET3_SET_CONTEXT_REG_END then
                contextRegs.[dw] <- v
            else
                uconfigRegs.[dw] <- v
    let writeHdpFlushReq (reqOff: uint64) (doneOff: uint64) (refv: uint32) =
        // When no explicit NBIO 2.3 HDP_FLUSH pair is configured, loopback
        // unmodeled adjacent REQ/DONE pairs (DONE = REQ + 4) so
        // sdma_v5_2_ring_emit_hdp_flush and gfx_v10_0_ring_emit_hdp_flush
        // complete without external writes while preserving modeled register
        // tests (e.g. SDMA0 WPTR_POLL_ADDR).
        let genericPair =
            nbioHdpFlushPair.IsNone &&
            reqOff <> 0UL && doneOff <> 0UL && doneOff = reqOff + 4UL &&
            not (isModeledReg reqOff) && not (isModeledReg doneOff) &&
            not (isGcIndirectReg reqOff) && not (isGcIndirectReg doneOff)
        if genericPair then
            nbioRegs.[reqOff] <- refv
            nbioRegs.[doneOff] <- refv
        else
            writeRegByByteOff reqOff refv
    let sdmaCopyBuf = Array.zeroCreate<byte> 4096
    let cpDmaBuf = Array.zeroCreate<byte> 4096
    let computeAtomicOp (code: uint32) (wide: bool) (old: uint64) (src: uint64) =
        let sign = if wide then 1UL <<< 63 else 1UL <<< 31
        match code with
        | 7u | 8u -> src                                                    // SWAP, CMPSWAP
        | 0x0Fu -> old + src
        | 0x10u -> old - src
        | 0x11u -> if (old ^^^ sign) < (src ^^^ sign) then old else src     // SMIN
        | 0x12u -> min old src                                              // UMIN
        | 0x13u -> if (old ^^^ sign) > (src ^^^ sign) then old else src     // SMAX
        | 0x14u -> max old src                                              // UMAX
        | 0x15u -> old &&& src
        | 0x16u -> old ||| src
        | 0x17u -> old ^^^ src
        | 0x18u -> if old >= src then 0UL else old + 1UL                    // INC
        | _ -> if old = 0UL || old > src then src else old - 1UL            // DEC
    let copySdmaBytes (vmid: int) (src: uint64) (dst: uint64) (count: int) (broadcast: bool) (dst2: uint64) =
        let mutable left = count
        let mutable off = 0
        let mutable ok = true
        while ok && left > 0 do
            let chunk = min sdmaCopyBuf.Length left
            ok <-
                readMcBytesV vmid (src + uint64 off) sdmaCopyBuf 0 chunk true &&
                writeMcBytesV vmid (dst + uint64 off) sdmaCopyBuf 0 chunk true &&
                (not broadcast || writeMcBytesV vmid (dst2 + uint64 off) sdmaCopyBuf 0 chunk true)
            off <- off + chunk
            left <- left - chunk
        ok
    let copySdmaSubwindow (vmid: int) (buf: uint32[]) (p: int) (shift: int) =
        let dw i = buf.[p + i]
        let x v = uint64 (v &&& 0x3FFFu)
        let y v = uint64 ((v >>> 16) &&& 0x3FFFu)
        let z v = uint64 (v &&& 0x7FFu)
        let addOk (a: uint64) (b: uint64) = a <= UInt64.MaxValue - b
        let surface i =
            let xy, zp = dw (i + 2), dw (i + 3)
            let baseAddr = mcPair (dw i) (dw (i + 1))
            let pitch = (uint64 (zp >>> 13) + 1UL) <<< shift
            let slice = (uint64 (dw (i + 4) &&& 0xFFFFFFFu) + 1UL) <<< shift
            let xOff = x xy <<< shift
            let yVal = y xy
            let zVal = z zp
            if pitch > 0UL && yVal > UInt64.MaxValue / pitch then None
            elif slice > 0UL && zVal > UInt64.MaxValue / slice then None
            else
                let yOff = yVal * pitch
                let zOff = zVal * slice
                if not (addOk baseAddr xOff) then None
                else
                    let o1 = baseAddr + xOff
                    if not (addOk o1 yOff) then None
                    else
                        let o2 = o1 + yOff
                        if not (addOk o2 zOff) then None
                        else Some (o2 + zOff, pitch, slice)
        let rangeOk (origin: uint64) (pitch: uint64) (slice: uint64) (depth: int) (height: int) (rowSpan: uint64) =
            let maxLayer = uint64 (depth - 1)
            let maxRow = uint64 (height - 1)
            if (slice > 0UL && maxLayer > UInt64.MaxValue / slice) ||
               (pitch > 0UL && maxRow > UInt64.MaxValue / pitch) then false
            else
                let layerSpan = maxLayer * slice
                let rowStepSpan = maxRow * pitch
                if not (addOk origin layerSpan) then false
                else
                    let o1 = origin + layerSpan
                    if not (addOk o1 rowStepSpan) then false
                    else addOk (o1 + rowStepSpan) rowSpan
        match surface 1, surface 6 with
        | Some (src, srcPitch, srcSlice), Some (dst, dstPitch, dstSlice) ->
            let rowBytes = int ((x (dw 11) + 1UL) <<< shift)
            let rowSpan = if rowBytes > 0 then uint64 (rowBytes - 1) else 0UL
            let height = int (y (dw 11) + 1UL)
            let depth = int (z (dw 12) + 1UL)
            if not (rangeOk src srcPitch srcSlice depth height rowSpan) ||
               not (rangeOk dst dstPitch dstSlice depth height rowSpan) then
                None
            else
                let mutable layer = 0
                let mutable ok = true
                while ok && layer < depth do
                    let srcBase = src + uint64 layer * srcSlice
                    let dstBase = dst + uint64 layer * dstSlice
                    let mutable row = 0
                    while ok && row < height do
                        ok <- copySdmaBytes vmid (srcBase + uint64 row * srcPitch) (dstBase + uint64 row * dstPitch) rowBytes false 0UL
                        row <- row + 1
                    layer <- layer + 1
                Some ok
        | _ -> None
    let sdmaReg inst rel = gcReg (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let sdmaRbSize inst =
        // Require ring size in [64 B, 4 MiB] (parity with Sdma4.rbSizeBytes / maxHqdRingDw).
        let bits = int ((sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_CNTL] >>> 1) &&& 0x1Fu)
        if bits < 4 || bits > 20 then 0UL else 4UL <<< bits
    let sdmaRbVmid inst =
        int ((sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_CNTL] >>> 24) &&& 0xFu)
    let sdmaWriteRptr inst vmid =
        let s = sdmaState.[inst]
        sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_RPTR] <- uint32 s.Rptr
        sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_RPTR_HI] <- uint32 (s.Rptr >>> 32)
        let cntl = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_CNTL]
        if cntl &&& (1u <<< 12) <> 0u then
            let wbAddr =
                uint64 (sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_LO] &&& 0xFFFFFFFCu) |||
                (uint64 sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_HI] <<< 32)
            if wbAddr = 0UL then true
            elif wbAddr > UInt64.MaxValue - 7UL then
                report ($"SDMA{inst} RPTR writeback address overflow 0x{wbAddr:x}")
                false
            else writeMcU64V vmid wbAddr s.Rptr true
        else true
    let rec execSdmaPacket inst (inIb: bool) (vmid: int) (buf: uint32[]) (p: int) (n: int) : int * bool * bool =
        // Returns (consumedDwords, blocked, faulted). consumedDwords = 0 means incomplete/blocked.
        let s = sdmaState.[inst]
        let h = buf.[p]
        let op = h &&& 0xFFu
        let sub = (h >>> 8) &&& 0xFFu
        let dw i = buf.[p + i]
        match op with
        | 0u -> // SDMA_OP_NOP
            let k = 1 + int ((h >>> 16) &&& 0x3FFFu)
            if k > n then 0, false, false else k, false, false
        | 1u when sub = 0u -> // SDMA_OP_COPY (LINEAR)
            let broadcast = h &&& (1u <<< 27) <> 0u
            let k = if broadcast then 9 else 7
            if k > n then 0, false, false
            elif h &&& 0x50000u <> 0u || dw 2 &&& (if broadcast then 0x03030300u else 0x03030000u) <> 0u then
                report ($"SDMA{inst} encrypted or byte-swapped linear copy")
                k, false, true
            else
                let count = int (dw 1 &&& 0x3FFFFFu) + 1
                let src = mcPair (dw 3) (dw 4)
                let dst = mcPair (dw 5) (dw 6)
                let dst2 = if broadcast then mcPair (dw 7) (dw 8) else 0UL
                let span = uint64 (count - 1)
                if src > UInt64.MaxValue - span || dst > UInt64.MaxValue - span || (broadcast && dst2 > UInt64.MaxValue - span) then
                    report ($"SDMA{inst} COPY_LINEAR address overflow src=0x{src:x} dst=0x{dst:x} dst2=0x{dst2:x} len={count}")
                    k, false, true
                else
                    let ok = copySdmaBytes vmid src dst count broadcast dst2
                    k, false, not ok
        | 1u when sub = 4u -> // SDMA_OP_COPY (LINEAR_SUBWIN, navi10_sdma_pkt_open.h)
            if n < 13 then 0, false, false
            else
                let shift = int (h >>> 29)
                if h &&& (1u <<< 18) <> 0u || dw 12 &&& 0x03030000u <> 0u || shift > 4 then
                    report ($"SDMA{inst} unsupported COPY_LINEAR_SUBWIN (tmz/swap/elementSize={shift})")
                    13, false, true
                else
                    match copySdmaSubwindow vmid buf p shift with
                    | Some ok -> 13, false, not ok
                    | None ->
                        report ($"SDMA{inst} COPY_LINEAR_SUBWIN address overflow")
                        13, false, true
        | 2u -> // SDMA_OP_WRITE (LINEAR)
            if n < 4 then 0, false, false
            else
                let count = int (dw 3 &&& 0xFFFFFu) + 1
                let k = 4 + count
                if k > n then 0, false, false
                else
                    let dst = mcPair (dw 1 &&& 0xFFFFFFFCu) (dw 2)
                    let bytes = uint64 count * 4UL
                    if dst > UInt64.MaxValue - (bytes - 1UL) then
                        report ($"SDMA{inst} WRITE_LINEAR address overflow dst=0x{dst:x} len={bytes}")
                        k, false, true
                    else
                        let b = Array.zeroCreate<byte> (count * 4)
                        Buffer.BlockCopy(buf, (p + 4) * 4, b, 0, b.Length)
                        let ok = writeMcBytesV vmid dst b 0 b.Length true
                        k, false, not ok
        | 4u -> // SDMA_OP_INDIRECT
            if inIb then
                report ($"SDMA{inst} nested INDIRECT packet")
                min 6 n, false, true
            elif n < 6 then 0, false, false
            else
                let ibEnabled = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_IB_CNTL] &&& 1u <> 0u
                let ibVmid = int ((h >>> 16) &&& 0xFu)
                let ibAddr = mcPair (dw 1 &&& 0xFFFFFFE0u) (dw 2)
                let ibSizeDw = int (dw 3 &&& 0xFFFFFu)
                if not ibEnabled then 6, false, false
                elif ibSizeDw = 0 then 6, false, false
                elif ibSizeDw > maxIbDwords then
                    report ($"SDMA{inst} INDIRECT size {ibSizeDw} dwords exceeds bound")
                    6, false, true
                elif ibAddr > UInt64.MaxValue - uint64 (ibSizeDw * 4 - 1) then
                    report ($"SDMA{inst} INDIRECT address overflow 0x{ibAddr:x}")
                    6, false, true
                else
                    let raw = Array.zeroCreate<byte> (ibSizeDw * 4)
                    if not (readMcBytesV ibVmid ibAddr raw 0 raw.Length true) then
                        6, false, true
                    else
                        let ibDws = Array.zeroCreate<uint32> ibSizeDw
                        Buffer.BlockCopy(raw, 0, ibDws, 0, raw.Length)
                        s.Ib <- Some (ibDws, 0, ibVmid)
                        6, false, false
        | 5u -> // SDMA_OP_FENCE
            if n < 4 then 0, false, false
            else
                let ok = writeMcU32V vmid (mcPair (dw 1 &&& 0xFFFFFFFCu) (dw 2)) (dw 3) true
                4, false, not ok
        | 6u -> // SDMA_OP_TRAP
            if n < 2 then 0, false, false
            else
                if sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_CNTL] &&& 1u <> 0u then
                    s.Traps <- s.Traps + 1L
                    let client = if inst = 0 then Navi22Regs.IH_CLIENTID_SDMA0 else Navi22Regs.IH_CLIENTID_SDMA1
                    let src = if inst = 0 then Navi22Regs.SDMA0_5_0_SRCID_SDMA_TRAP else Navi22Regs.SDMA1_5_0_SRCID_SDMA_TRAP
                    notifyIrq client src 0 vmid (dw 1) 0u 0u 0u
                2, false, false
        | 8u -> // SDMA_OP_POLL_REGMEM
            if n < 6 then 0, false, false
            else
                let func = (h >>> 28) &&& 7u
                let memPoll = h &&& 0x80000000u <> 0u
                let hdpFlush = h &&& (1u <<< 26) <> 0u
                let refv, mask = dw 3, dw 4
                if memPoll then
                    match readMcU32V vmid (mcPair (dw 1 &&& 0xFFFFFFFCu) (dw 2)) true with
                    | Some v -> if Cmp.test func (v &&& mask) (refv &&& mask) then 6, false, false else 0, true, false
                    | None -> 6, false, true
                else
                    let doneOff = uint64 (dw 1 &&& 0xFFFFFFFCu)
                    let reqOff = uint64 (dw 2 &&& 0xFFFFFFFCu)
                    if hdpFlush then
                        writeHdpFlushReq reqOff doneOff refv
                    let v = readRegByByteOff doneOff
                    if Cmp.test func (v &&& mask) (refv &&& mask) then 6, false, false else 0, true, false
        | 10u -> // SDMA_OP_ATOMIC (navi10_sdma_pkt_open.h, integer TC_OPs)
            if n < 8 then 0, false, false
            elif h &&& (1u <<< 18) <> 0u then
                report ($"SDMA{inst} encrypted atomic not modelled")
                8, false, true
            else
                let aop = h >>> 25
                let loopBit = (h >>> 16) &&& 1u
                let addr = mcPair (dw 1) (dw 2)
                let wide = aop &&& 0x20u <> 0u
                let size = if wide then 8 else 4
                let code = aop &&& 0x1Fu
                if (code <> 7u && code <> 8u && (code < 0xFu || code > 0x19u)) ||
                   (loopBit <> 0u && code <> 8u) then
                    report ($"SDMA{inst} ATOMIC invalid op 0x{aop:x} loop {loopBit} addr 0x{addr:x}")
                    8, false, true
                elif addr > UInt64.MaxValue - uint64 (size - 1) then
                    report ($"SDMA{inst} ATOMIC address overflow 0x{addr:x}")
                    8, false, true
                elif (addr &&& uint64 (size - 1)) <> 0UL then
                    report ($"SDMA{inst} ATOMIC invalid op 0x{aop:x} loop {loopBit} addr 0x{addr:x}")
                    8, false, true
                else
                    let oldOpt =
                        if wide then readMcU64V vmid addr true
                        else readMcU32V vmid addr true |> Option.map uint64
                    match oldOpt with
                    | None -> 8, false, true
                    | Some old ->
                        let srcVal = if wide then mcPair (dw 3) (dw 4) else uint64 (dw 3)
                        let cmpVal = if wide then mcPair (dw 5) (dw 6) else uint64 (dw 5)
                        if code = 8u && old <> cmpVal then
                            if loopBit = 1u then 0, true, false else 8, false, false
                        else
                            let nextVal = computeAtomicOp code wide old srcVal
                            let wrOk =
                                if wide then writeMcU64V vmid addr nextVal true
                                else writeMcU32V vmid addr (uint32 nextVal) true
                            8, false, not wrOk
        | 11u when sub = 0u -> // SDMA_OP_CONST_FILL
            if n < 5 then 0, false, false
            else
                let dst = mcPair (dw 1) (dw 2)
                let data = dw 3
                let count = int (dw 4 &&& 0x3FFFFFu) + 1
                let size = 1 <<< int (h >>> 30)
                if size > 4 || h &&& 0x30000u <> 0u || (dst ||| uint64 count) &&& uint64 (size - 1) <> 0UL then
                    report ($"SDMA{inst} invalid CONST_FILL size/alignment")
                    5, false, true
                elif dst > UInt64.MaxValue - uint64 (count - 1) then
                    report ($"SDMA{inst} CONST_FILL address overflow dst=0x{dst:x} len={count}")
                    5, false, true
                else
                    for i in 0 .. min count sdmaCopyBuf.Length - 1 do
                        sdmaCopyBuf.[i] <- byte (data >>> (8 * (i &&& (size - 1))))
                    let mutable pos = 0
                    let mutable ok = true
                    while ok && pos < count do
                        let chunk = min sdmaCopyBuf.Length (count - pos)
                        ok <- writeMcBytesV vmid (dst + uint64 pos) sdmaCopyBuf 0 chunk true
                        pos <- pos + chunk
                    5, false, not ok
        | 12u when sub = 0u -> // SDMA_OP_PTEPDE (GEN, navi10_sdma_pkt_open.h / sdma_v5_2.c)
            if n < 10 then 0, false, false
            else
                let pe = mcPair (dw 1) (dw 2)
                let flags = mcPair (dw 3) (dw 4)
                let addr = mcPair (dw 5) (dw 6)
                let incr = mcPair (dw 7) (dw 8)
                let count = int (dw 9 &&& 0x7FFFFu) + 1
                let span = uint64 count * 8UL
                if (pe &&& 7UL) <> 0UL || pe > UInt64.MaxValue - (span - 1UL) then
                    report ($"SDMA{inst} PTEPDE_GEN invalid/address overflow pe=0x{pe:x} count={count}")
                    10, false, true
                elif incr <> 0UL && uint64 (count - 1) > (UInt64.MaxValue - addr) / incr then
                    report ($"SDMA{inst} PTEPDE_GEN address overflow addr=0x{addr:x} incr=0x{incr:x} count={count}")
                    10, false, true
                else
                    let mutable i = 0
                    let mutable ok = true
                    while ok && i < count do
                        ok <- writeMcU64V vmid (pe + uint64 i * 8UL) ((addr + uint64 i * incr) ||| flags) true
                        i <- i + 1
                    10, false, not ok
        | 12u when sub = 1u || sub = 3u -> // SDMA_OP_PTEPDE (COPY / COPY_BACKWARDS, navi10_sdma_pkt_open.h / sdma_v5_2.c)
            if n < 8 then 0, false, false
            else
                let backwards = (sub = 3u)
                let src = mcPair (dw 1) (dw 2)
                let dst = mcPair (dw 3) (dw 4)
                let mask = mcPair (dw 5) (dw 6)
                let count = int (dw 7 &&& 0x7FFFFu) + 1
                let span = uint64 count * 8UL
                if (src &&& 7UL) <> 0UL || (dst &&& 7UL) <> 0UL ||
                   src > UInt64.MaxValue - (span - 1UL) || dst > UInt64.MaxValue - (span - 1UL) then
                    let label = if backwards then "PTEPDE_COPY_BACKWARDS" else "PTEPDE_COPY"
                    report ($"SDMA{inst} {label} invalid/address overflow src=0x{src:x} dst=0x{dst:x} count={count}")
                    8, false, true
                else
                    let mutable step = 0
                    let mutable ok = true
                    while ok && step < count do
                        let i = if backwards then count - 1 - step else step
                        let o = uint64 i * 8UL
                        match readMcU64V vmid (src + o) true with
                        | Some v -> ok <- writeMcU64V vmid (dst + o) (v &&& mask) true
                        | None -> ok <- false
                        step <- step + 1
                    8, false, not ok
        | 12u when sub = 2u -> // SDMA_OP_PTEPDE (RMW, navi10_sdma_pkt_open.h / sdma_v5_2.c)
            if n < 8 then 0, false, false
            else
                let pe = mcPair (dw 1) (dw 2)
                let mask = mcPair (dw 3) (dw 4)
                let value = mcPair (dw 5) (dw 6)
                let count = int (dw 7 &&& 0x7FFFFu) + 1
                let span = uint64 count * 8UL
                if (pe &&& 7UL) <> 0UL || pe > UInt64.MaxValue - (span - 1UL) then
                    report ($"SDMA{inst} PTEPDE_RMW invalid/address overflow pe=0x{pe:x} count={count}")
                    8, false, true
                else
                    let mutable i = 0
                    let mutable ok = true
                    while ok && i < count do
                        let o = uint64 i * 8UL
                        match readMcU64V vmid (pe + o) true with
                        | Some old -> ok <- writeMcU64V vmid (pe + o) ((old &&& mask) ||| value) true
                        | None -> ok <- false
                        i <- i + 1
                    8, false, not ok
        | 12u ->
            report ($"SDMA{inst} unsupported PTEPDE subop {sub}")
            1, false, true
        | 13u -> // SDMA_OP_TIMESTAMP (SET=0, GET=1, GET_GLOBAL=2)
            if n < 3 then 0, false, false
            elif sub = 0u then
                3, false, false
            elif sub = 1u || sub = 2u then
                let dst = mcPair (dw 1 &&& 0xFFFFFFF8u) (dw 2)
                if dst > UInt64.MaxValue - 7UL then
                    report ($"SDMA{inst} TIMESTAMP address overflow 0x{dst:x}")
                    3, false, true
                else
                    let nextTs = ihTimestamp + 1UL
                    let ok = writeMcU64V vmid dst nextTs true
                    if ok then ihTimestamp <- nextTs
                    3, false, not ok
            else
                report ($"SDMA{inst} unsupported TIMESTAMP subop {sub}")
                3, false, true
        | 14u when sub = 0u -> // SDMA_OP_SRBM_WRITE
            if n < 3 then 0, false, false
            else
                let byteEn = (h >>> 28) &&& 0xFu
                let regByteOff = uint64 (dw 1 &&& 0x3FFFFu) * 4UL
                let nextVal =
                    if byteEn = 0xFu then dw 2
                    else
                        let old = readRegByByteOff regByteOff
                        let mutable mask = 0u
                        if byteEn &&& 1u <> 0u then mask <- mask ||| 0x000000FFu
                        if byteEn &&& 2u <> 0u then mask <- mask ||| 0x0000FF00u
                        if byteEn &&& 4u <> 0u then mask <- mask ||| 0x00FF0000u
                        if byteEn &&& 8u <> 0u then mask <- mask ||| 0xFF000000u
                        (old &&& ~~~mask) ||| (dw 2 &&& mask)
                writeRegByByteOff regByteOff nextVal
                3, false, false
        | 16u -> // SDMA_OP_DUMMY_TRAP
            if n < 1 then 0, false, false else 1, false, false
        | _ ->
            report ($"SDMA{inst} packet 0x{h:x8}")
            1, false, true
    let runSdmaIb (inst: int) =
        let s = sdmaState.[inst]
        match s.Ib with
        | None -> false, false
        | Some (ibDws, startIp, ibVmid) ->
            let mutable ip = startIp
            let mutable ibBlocked = false
            let mutable ibFaulted = false
            let mutable steps = 0
            while not ibBlocked && not ibFaulted && ip < ibDws.Length && steps < 4096 do
                steps <- steps + 1
                let consumed, b, f = execSdmaPacket inst true ibVmid ibDws ip (ibDws.Length - ip)
                if consumed = 0 then
                    if b then ibBlocked <- true else ip <- ibDws.Length
                else
                    ip <- ip + consumed
                    s.Executed <- s.Executed + 1L
                    if f then ibFaulted <- true
            let hitStepLimit = not ibBlocked && not ibFaulted && ip < ibDws.Length && steps >= 4096
            if hitStepLimit then ibBlocked <- true
            if ibBlocked then s.Ib <- Some (ibDws, ip, ibVmid) else s.Ib <- None
            ibBlocked, ibFaulted
    let sdmaWptrPollAddr (inst: int) =
        mcPair (sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO] &&& 0xFFFFFFFCu)
               sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI]
    let pollSdmaWptr (inst: int) (vmid: int) =
        // Gate on SDMA0_GFX_RB_WPTR_POLL_CNTL ENABLE (bit 0) or F32_POLL_ENABLE (bit 1)
        // so tests repurposing POLL_ADDR_{HI,LO} as dummy register targets with POLL_CNTL=0 stay unaffected.
        let pollCntl = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL]
        let pollAddr = sdmaWptrPollAddr inst
        if (pollCntl &&& 3u) <> 0u && pollAddr <> 0UL then
            if pollAddr > UInt64.MaxValue - 7UL then
                report ($"SDMA{inst} WPTR poll address overflow 0x{pollAddr:x}")
                false
            else
            let s = sdmaState.[inst]
            match readMcU64V vmid pollAddr true with
            | Some w ->
                if s.PollForce || w <> s.LastPolledWptr then
                    s.PollForce <- false
                    s.LastPolledWptr <- w
                    s.Wptr <- w
                    sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR] <- uint32 w
                    sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR_HI] <- uint32 (w >>> 32)
                true
            | None -> false
        else true
    let runSdma (inst: int) =
        if enableMailboxStubs && inst >= 0 && inst < 2 then
            let s = sdmaState.[inst]
            let cntl = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_CNTL]
            let rbEnabled = cntl &&& 1u <> 0u
            let halted = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_F32_CNTL] &&& 1u <> 0u
            let rbVmid = sdmaRbVmid inst
            let rbSize = sdmaRbSize inst
            if rbEnabled && not halted && rbSize >= 64UL then
                if not sdmaUcodeLoaded.[inst] then
                    report ($"SDMA{inst} ring kicked without firmware")
                else
                    let ibBlocked, ibFaulted = runSdmaIb inst
                    if ibBlocked || ibFaulted then
                        s.Blocked <- ibBlocked
                        s.Faulted <- (if ibBlocked then s.Faulted || ibFaulted else ibFaulted)
                    elif not (pollSdmaWptr inst rbVmid) then
                        s.Faulted <- true
                        s.Blocked <- false
                    else
                        let rMod = s.Rptr % rbSize
                        let wMod = s.Wptr % rbSize
                        if (rMod &&& 3UL) <> 0UL || (wMod &&& 3UL) <> 0UL then
                            report ($"SDMA{inst} unaligned ring pointer rMod=0x{rMod:x} wMod=0x{wMod:x}")
                            s.Faulted <- true
                            s.Blocked <- false
                        else
                        let availBytes = (wMod + rbSize - rMod) % rbSize
                        let availDw = int (availBytes / 4UL)
                        if availDw > 0 then
                            let rbBase =
                                (uint64 sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_BASE] <<< 8) |||
                                (uint64 sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_BASE_HI] <<< 40)
                            match fetchWrappedRing rbVmid rbBase (rbSize / 4UL) (rMod / 4UL) availDw with
                            | WrappedRingFetch.Overflow ->
                                report ($"SDMA{inst} ring fetch address overflow base=0x{rbBase:x} rMod=0x{rMod:x} availDw={availDw}")
                                s.Faulted <- true
                                s.Blocked <- false
                            | WrappedRingFetch.ReadFault _ ->
                                s.Faulted <- true
                                s.Blocked <- false
                            | WrappedRingFetch.Data dws ->
                                    let mutable p = 0
                                    let mutable blocked = false
                                    let mutable incomplete = false
                                    let mutable faulted = false
                                    let mutable steps = 0
                                    while not blocked && not incomplete && not faulted && p < dws.Length && steps < 4096 do
                                        steps <- steps + 1
                                        let consumed, b, f = execSdmaPacket inst false rbVmid dws p (dws.Length - p)
                                        if consumed = 0 then
                                            if b then blocked <- true else incomplete <- true
                                        else
                                            p <- p + consumed
                                            s.Executed <- s.Executed + 1L
                                            if f then faulted <- true
                                            elif s.Ib.IsSome then
                                                let ibB, ibF = runSdmaIb inst
                                                if ibB then blocked <- true
                                                if ibF then faulted <- true
                                    let hitStepLimit = not blocked && not incomplete && not faulted && p < dws.Length && steps >= 4096
                                    if hitStepLimit then blocked <- true
                                    s.Blocked <- blocked
                                    s.Rptr <- (rMod + uint64 (p * 4)) % rbSize
                                    let wbOk = sdmaWriteRptr inst rbVmid
                                    s.Faulted <- faulted || not wbOk
                        else
                            s.Blocked <- false
    // Minimal GC 10.3.2 GFX10 ring 0 / CP stub (gfx_v10_0.c, nvd.h).
    let cpRbSizeDw () =
        // Require ring size in [16 dw (64 B), 0x100000 dw (4 MiB)] (parity with Gfx9.sizeDwOf / maxHqdRingDw;
        // avoids 2UL <<< 63 = 0UL divide-by-zero and huge allocations).
        let bits = int (cpRegs.[gcReg Navi22Regs.CP_RB0_CNTL] &&& 0x3Fu)
        if bits < 3 || bits > 19 then 0UL else 2UL <<< bits
    let cpWptrPollAddr () =
        mcPair (cpRegs.[gcReg Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO] &&& 0xFFFFFFFCu)
               cpRegs.[gcReg Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI]
    let pollCpWptr (vmid: int) =
        let pollAddr = cpWptrPollAddr ()
        if pollAddr <> 0UL then
            if pollAddr > UInt64.MaxValue - 7UL then
                report ($"GFX10 CP WPTR poll address overflow 0x{pollAddr:x}")
                false
            else
            match readMcU64V vmid pollAddr true with
            | Some w ->
                if cpPollForce || w <> cpLastPolledWptr then
                    cpPollForce <- false
                    cpLastPolledWptr <- w
                    cpWptr <- w
                    cpRegs.[gcReg Navi22Regs.CP_RB0_WPTR] <- uint32 w
                    cpRegs.[gcReg Navi22Regs.CP_RB0_WPTR_HI] <- uint32 (w >>> 32)
                true
            | None -> false
        else true
    let cpWriteRptr () =
        let rp = uint32 cpRptr
        cpRegs.[gcReg Navi22Regs.CP_RB0_RPTR] <- rp
        if (cpRegs.[gcReg Navi22Regs.CP_RB0_CNTL] &&& (1u <<< 27)) = 0u then
            let wb =
                mcPair (cpRegs.[gcReg Navi22Regs.CP_RB0_RPTR_ADDR] &&& 0xFFFFFFFCu)
                       cpRegs.[gcReg Navi22Regs.CP_RB0_RPTR_ADDR_HI]
            if wb = 0UL then true
            elif wb > UInt64.MaxValue - 7UL then
                report ($"GFX10 CP RPTR writeback address overflow 0x{wb:x}")
                false
            else writeMcU32V 0 wb rp true
        else true
    // GC 10.3.2 GFX10 MEC / KIQ / HQD helpers (gfx_v10_0.c, v10_structs.h, nvd.h).
    let mecSel () =
        let g = cpRegs.[gcReg Navi22Regs.GRBM_GFX_CNTL]
        int ((g >>> 2) &&& 3u), int (g &&& 3u), int ((g >>> 8) &&& 7u)
    let hqdOf me pipe queue =
        let k = hqdKey me pipe queue
        let mutable q = Unchecked.defaultof<Navi22HqdQueue>
        if hqdQueues.TryGetValue(k, &q) then q
        else
            let created =
                { Me = me &&& 3
                  Pipe = pipe &&& 3
                  Queue = queue &&& 7
                  Hqd = Array.zeroCreate<uint32> hqdCount
                  Rptr = 0UL
                  Wptr = 0UL
                  WptrPollAddr = 0UL
                  LastPolledWptr = 0UL
                  PollForce = false
                  AtomicReturn = 0UL
                  MqdVmid = 0
                  IbStack = []
                  Executed = 0L
                  Eops = 0L
                  Blocked = false
                  Faulted = false }
            hqdQueues.[k] <- created
            created
    let hqdActive (q: Navi22HqdQueue) = q.Hqd.[hqdIdx Navi22Regs.CP_HQD_ACTIVE] &&& 1u <> 0u
    let hqdBase (q: Navi22HqdQueue) =
        (uint64 q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_BASE] <<< 8) |||
        (uint64 q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_BASE_HI] <<< 40)
    let hqdSizeDw (q: Navi22HqdQueue) =
        // Require ring size in [16 dw (64 B), 0x100000 dw (4 MiB)] (parity with Gfx9.sizeDwOf / cpRbSizeDw;
        // avoids 2UL <<< 63 = 0UL divide-by-zero and huge allocations).
        let bits = int (q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_CONTROL] &&& 0x3Fu)
        if bits < 3 || bits > 19 then 0UL else 2UL <<< bits
    let hqdVmid (q: Navi22HqdQueue) = int (q.Hqd.[hqdIdx Navi22Regs.CP_HQD_VMID] &&& 0xFu)
    let hqdDoorbell (q: Navi22HqdQueue) =
        let c = q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL]
        if c &&& (1u <<< 30) <> 0u then int ((c >>> 2) &&& 0x3FFFFFFu) else -1
    let hqdRingId (q: Navi22HqdQueue) = ((q.Queue &&& 7) <<< 4) ||| ((q.Me &&& 3) <<< 2) ||| (q.Pipe &&& 3)
    let mecHalted (me: int) =
        let mecCntl = cpRegs.[gcReg Navi22Regs.CP_MEC_CNTL]
        match me with
        | 1 -> mecCntl &&& (1u <<< 30) <> 0u
        | 2 -> mecCntl &&& (1u <<< 28) <> 0u
        | _ -> true
    let isKiq (q: Navi22HqdQueue) =
        let s = cpRegs.[gcReg1 Navi22Regs.RLC_CP_SCHEDULERS]
        (s &&& 0x80u <> 0u) && q.Me = int ((s >>> 5) &&& 3u) && q.Pipe = int ((s >>> 3) &&& 3u) && q.Queue = int (s &&& 7u)
    let kiqPending () =
        hqdQueues.Values |> Seq.exists (fun q ->
            let sizeDw = hqdSizeDw q
            isKiq q && hqdActive q && not (mecHalted q.Me) &&
            (not q.IbStack.IsEmpty || (sizeDw >= 16UL && q.Rptr % sizeDw <> q.Wptr % sizeDw)))
    let hqdMqdPollAddr (q: Navi22HqdQueue) =
        mcPair (q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR] &&& 0xFFFFFFFCu)
               q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI]
    let setHqdWptr (q: Navi22HqdQueue) (value: uint64) =
        q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_WPTR_LO] <- uint32 value
        q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_WPTR_HI] <- uint32 (value >>> 32)
        q.Wptr <- value
    let pollHqdWptr (q: Navi22HqdQueue) (force: bool) =
        let pollAddr = if q.WptrPollAddr <> 0UL then q.WptrPollAddr else hqdMqdPollAddr q
        if pollAddr <> 0UL then
            if pollAddr > UInt64.MaxValue - 7UL then
                report ($"MEC HQD {q.Me}.{q.Pipe}.{q.Queue} WPTR poll address overflow 0x{pollAddr:x}")
                false
            else
            match readMcU64V (hqdVmid q) pollAddr true with
            | Some w ->
                if force || q.PollForce || w <> q.LastPolledWptr then
                    q.PollForce <- false
                    q.LastPolledWptr <- w
                    setHqdWptr q w
                true
            | None -> false
        else true
    let writeHqdRptr (q: Navi22HqdQueue) =
        let rp = uint32 q.Rptr
        q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_RPTR] <- rp
        let wb =
            mcPair (q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR] &&& 0xFFFFFFFCu)
                   q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR_HI]
        if wb = 0UL then true
        elif wb > UInt64.MaxValue - 7UL then
            report ($"MEC HQD {q.Me}.{q.Pipe}.{q.Queue} RPTR writeback address overflow 0x{wb:x}")
            false
        else writeMcU32V (hqdVmid q) wb rp true
    let mapHqdQueue (vmid: int) (me: int) (pipe: int) (queue: int) (doorbell: int) (mqdAddr: uint64) (wptrAddr: uint64) =
        let mqdStart = mqdAddr + 128UL * 4UL
        if mqdAddr = 0UL || (mqdAddr &&& 3UL) <> 0UL || mqdAddr > UInt64.MaxValue - uint64 ((128 + hqdCount) * 4 - 1) then
            report ($"KIQ MAP_QUEUES invalid MQD address 0x{mqdAddr:x}")
            false
        else
            let raw = Array.zeroCreate<byte> (hqdCount * 4)
            if not (readMcBytesV vmid mqdStart raw 0 raw.Length true) then
                report ($"KIQ MAP_QUEUES MQD read fault at 0x{mqdAddr:x}")
                false
            else
                let q = hqdOf me pipe queue
                Buffer.BlockCopy(raw, 0, q.Hqd, 0, raw.Length)
                let dbIdx = hqdIdx Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL
                q.Hqd.[dbIdx] <- (q.Hqd.[dbIdx] &&& ~~~0x0FFFFFFCu) ||| (uint32 (doorbell &&& 0x3FFFFFF) <<< 2) ||| (1u <<< 30)
                q.Hqd.[hqdIdx Navi22Regs.CP_HQD_ACTIVE] <- 1u
                q.Rptr <- uint64 q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_RPTR]
                q.AtomicReturn <- 0UL
                q.MqdVmid <- vmid
                let effectivePoll = if wptrAddr <> 0UL then wptrAddr else hqdMqdPollAddr q
                q.WptrPollAddr <- effectivePoll
                q.LastPolledWptr <- 0UL
                q.IbStack <- []
                q.Blocked <- false
                q.Faulted <- false
                let mutable posted = 0UL
                if hqdPostedDoorbells.Remove(doorbell, &posted) then
                    q.PollForce <- false
                    setHqdWptr q posted
                else
                    // Defer the initial poll to runHqdQueue so an unmapped wptrAddr faults once, not twice.
                    q.PollForce <- effectivePoll <> 0UL
                    q.Wptr <- mcPair q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_WPTR_LO] q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_WPTR_HI]
                mecPendingKick.Enqueue q
                true
    let unmapHqdQueue (q: Navi22HqdQueue) =
        q.Hqd.[hqdIdx Navi22Regs.CP_HQD_ACTIVE] <- 0u
        q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_RPTR] <- uint32 q.Rptr
        q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_WPTR_LO] <- uint32 q.Wptr
        q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_WPTR_HI] <- uint32 (q.Wptr >>> 32)
        q.LastPolledWptr <- 0UL
        q.PollForce <- false
        q.AtomicReturn <- 0UL
        q.IbStack <- []
        q.Blocked <- false
        q.Faulted <- false
        let mqd = mcPair q.Hqd.[hqdIdx Navi22Regs.CP_MQD_BASE_ADDR] q.Hqd.[hqdIdx Navi22Regs.CP_MQD_BASE_ADDR_HI]
        if mqd <> 0UL then
            if mqd > UInt64.MaxValue - uint64 (184 * 4 - 1) then
                q.Faulted <- true
                report ($"GFX10 HQD({q.Me},{q.Pipe},{q.Queue}) MQD writeback address overflow 0x{mqd:x}")
            elif not (writeMcU32V q.MqdVmid (mqd + 138UL * 4UL) (uint32 q.Rptr) false) then
                q.Faulted <- true
                report ($"GFX10 HQD({q.Me},{q.Pipe},{q.Queue}) MQD rptr writeback fault at 0x{mqd + 138UL * 4UL:x}")
            elif not (writeMcU64V q.MqdVmid (mqd + 182UL * 4UL) q.Wptr false) then
                q.Faulted <- true
                report ($"GFX10 HQD({q.Me},{q.Pipe},{q.Queue}) MQD wptr writeback fault at 0x{mqd + 182UL * 4UL:x}")
    let maxCpSteps = 4096
    let rec execCpBuf (activeQueue: Navi22HqdQueue option) (vmid: int) (ibDepth: int) (dws: uint32[]) (startIp: int) (lenDw: int) (stepLimit: int) : int * bool * bool * bool * int * (uint32[] * int * int * int) list =
        // Returns (consumedDwords, blocked, faulted, yielded, stepsUsed, pausedInnerFrames).
        let getAtomicRet () = match activeQueue with Some q -> q.AtomicReturn | None -> cpAtomicReturn
        let setAtomicRet v = match activeQueue with Some q -> q.AtomicReturn <- v | None -> cpAtomicReturn <- v
        let bumpExec () = match activeQueue with Some q -> q.Executed <- q.Executed + 1L | None -> cpExecuted <- cpExecuted + 1L
        let raiseCpEop cookie =
            match activeQueue with
            | Some q ->
                let intReg = (if q.Me = 1 then Navi22Regs.CP_ME1_PIPE0_INT_CNTL else Navi22Regs.CP_ME2_PIPE0_INT_CNTL) + q.Pipe
                if (cpRegs.[gcReg intReg] &&& (1u <<< 26)) <> 0u then
                    q.Eops <- q.Eops + 1L
                    notifyIrq Navi22Regs.IH_CLIENTID_GRBM_CP Navi22Regs.GFX_10_1_SRCID_CP_EOP_INTERRUPT
                        (hqdRingId q) vmid cookie 0u 0u 0u
            | None ->
                if (cpRegs.[gcReg Navi22Regs.CP_INT_CNTL_RING0] &&& (1u <<< 26)) <> 0u then
                    cpEops <- cpEops + 1L
                    notifyIrq Navi22Regs.IH_CLIENTID_GRBM_CP Navi22Regs.GFX_10_1_SRCID_CP_EOP_INTERRUPT
                        0 vmid cookie 0u 0u 0u
        let isGfxCtx = activeQueue.IsNone
        let isKiqCtx = match activeQueue with Some q -> isKiq q | None -> false
        let mutable ip = startIp
        let mutable blocked = false
        let mutable faulted = false
        let mutable yielded = false
        let mutable incomplete = false
        let mutable paused : (uint32[] * int * int * int) list = []
        let mutable steps = 0
        let limit = min dws.Length (startIp + lenDw)
        while not blocked && not faulted && not yielded && not incomplete && ip < limit && steps < stepLimit do
            steps <- steps + 1
            let h = dws.[ip]
            let pktType = h >>> 30
            if pktType = 2u then
                // Type-2 filler NOP (1 dword).
                ip <- ip + 1
                bumpExec ()
            elif pktType = 0u then
                // Type-0 register write: writes (cnt + 1) consecutive dwords starting at (h & 0xFFFF).
                let cnt = int ((h >>> 16) &&& 0x3FFFu) + 1
                let pktLen = 1 + cnt
                if ip + pktLen > limit then
                    incomplete <- true
                else
                    let reg = int (h &&& 0xFFFFu)
                    for i in 0 .. cnt - 1 do
                        writeRegByByteOff (uint64 (reg + i) * 4UL) dws.[ip + 1 + i]
                    ip <- ip + pktLen
                    bumpExec ()
            elif pktType = 3u then
                let cnt = int ((h >>> 16) &&& 0x3FFFu)
                let op = (h >>> 8) &&& 0xFFu
                let pktLen = cnt + 2
                if ip + pktLen > limit then
                    // Incomplete packet at end of current buffer.
                    incomplete <- true
                elif (h &&& 1u) <> 0u && isGfxCtx && not cpGfxPredicate then
                    // Predicated packet skipped while GFX predication is false.
                    ip <- ip + pktLen
                    bumpExec ()
                else
                    let dw i = dws.[ip + i]
                    let mutable advance = true
                    match op with
                    | o when o = Navi22Regs.PACKET3_NOP -> ()
                    | o when o = Navi22Regs.PACKET3_DISPATCH_DIRECT || o = Navi22Regs.PACKET3_DISPATCH_INDIRECT ->
                        let name = if o = Navi22Regs.PACKET3_DISPATCH_DIRECT then "DISPATCH_DIRECT" else "DISPATCH_INDIRECT"
                        cpDispatches <- cpDispatches + 1L
                        report ($"GFX10 {name} not yet connected to the shader engine")
                    | o when o = Navi22Regs.PACKET3_SET_CONFIG_REG ->
                        if cnt >= 1 then
                            let rel = int (dw 1 &&& 0xFFFFu)
                            let regBase = Navi22Regs.PACKET3_SET_CONFIG_REG_START + rel
                            if regBase + cnt > Navi22Regs.PACKET3_SET_CONFIG_REG_END then
                                report ($"GFX10 SET_CONFIG_REG out of range 0x{regBase:x} count {cnt}")
                                faulted <- true
                            else
                                for i in 0 .. cnt - 1 do
                                    writeRegByByteOff (uint64 (regBase + i) * 4UL) (dw (2 + i))
                        else
                            report "GFX10 SET_CONFIG_REG too short"
                            faulted <- true
                    | o when o = Navi22Regs.PACKET3_SET_CONTEXT_REG ->
                        if cnt >= 1 then
                            let rel = int (dw 1 &&& 0xFFFFu)
                            let regBase = Navi22Regs.PACKET3_SET_CONTEXT_REG_START + rel
                            if regBase + cnt > Navi22Regs.PACKET3_SET_CONTEXT_REG_END then
                                report ($"GFX10 SET_CONTEXT_REG out of range 0x{regBase:x} count {cnt}")
                                faulted <- true
                            else
                                for i in 0 .. cnt - 1 do
                                    contextRegs.[regBase + i] <- dw (2 + i)
                        else
                            report "GFX10 SET_CONTEXT_REG too short"
                            faulted <- true
                    | o when o = Navi22Regs.PACKET3_SET_PREDICATION ->
                        let ctl = dw 1
                        let kind = (ctl >>> 16) &&& 7u
                        if not isGfxCtx || pktLen <> 4 || (kind <> 0u && kind <> 3u && kind <> 4u) || (ctl >>> 31) <> 0u then
                            report ($"GFX10 SET_PREDICATION unsupported gfx={isGfxCtx} ctl=0x{ctl:x} len={pktLen}")
                            faulted <- true
                        elif kind = 0u then
                            cpGfxPredicate <- true
                        else
                            let addr = mcPair (dw 2) (dw 3 &&& 0xFFu)
                            let predBool = (ctl &&& 0x100u) <> 0u
                            if kind = 3u then
                                if addr > UInt64.MaxValue - 7UL then
                                    report ($"GFX10 SET_PREDICATION address overflow 0x{addr:x}")
                                    faulted <- true
                                else
                                    match readMcU64V vmid addr true with
                                    | Some v -> cpGfxPredicate <- ((v <> 0UL) = predBool)
                                    | None -> faulted <- true
                            else
                                match readMcU32V vmid addr true with
                                | Some v -> cpGfxPredicate <- ((v <> 0u) = predBool)
                                | None -> faulted <- true
                    | o when o = Navi22Regs.PACKET3_CONTEXT_CONTROL ->
                        if pktLen <> 3 then
                            report ($"GFX10 CONTEXT_CONTROL length {pktLen}, expected 3")
                            faulted <- true
                        elif isGfxCtx && (dw 1 &&& 0x80000002u) = 0x80000002u then
                            cpGfxPredicate <- true
                    | o when o = Navi22Regs.PACKET3_SET_SH_REG ->
                        if cnt >= 1 then
                            let rel = int (dw 1 &&& 0xFFFFu)
                            let regBase = Navi22Regs.PACKET3_SET_SH_REG_START + rel
                            if regBase + cnt > Navi22Regs.PACKET3_SET_SH_REG_END then
                                report ($"GFX10 SET_SH_REG out of range 0x{regBase:x} count {cnt}")
                                faulted <- true
                            else
                                for i in 0 .. cnt - 1 do
                                    shRegs.[regBase + i] <- dw (2 + i)
                        else
                            report "GFX10 SET_SH_REG too short"
                            faulted <- true
                    | o when o = Navi22Regs.PACKET3_SET_UCONFIG_REG ->
                        if cnt >= 1 then
                            let rel = int (dw 1 &&& 0xFFFFu)
                            let regBase = Navi22Regs.PACKET3_SET_UCONFIG_REG_START + rel
                            if regBase + cnt > Navi22Regs.PACKET3_SET_UCONFIG_REG_END then
                                report ($"GFX10 SET_UCONFIG_REG out of range 0x{regBase:x} count {cnt}")
                                faulted <- true
                            else
                                for i in 0 .. cnt - 1 do
                                    uconfigRegs.[regBase + i] <- dw (2 + i)
                        else
                            report "GFX10 SET_UCONFIG_REG too short"
                            faulted <- true
                    | o when o = Navi22Regs.PACKET3_WRITE_DATA ->
                        if cnt < 3 then
                            report "GFX10 WRITE_DATA too short"
                            faulted <- true
                        else
                            let ctl = dw 1
                            let dst = (ctl >>> 8) &&& 0xFu
                            let oneAddr = ctl &&& (1u <<< 16) <> 0u
                            let dataCount = cnt - 2
                            match dst with
                            | 0u ->
                                let reg = int (dw 2 &&& 0x3FFFFu)
                                for i in 0 .. dataCount - 1 do
                                    let target = if oneAddr then reg else reg + i
                                    writeRegByByteOff (uint64 target * 4UL) (dw (4 + i))
                            | 1u | 2u | 5u | 8u ->
                                let addr = mcPair (dw 2 &&& 0xFFFFFFFCu) (dw 3)
                                let span = if oneAddr then 3UL else uint64 (dataCount * 4 - 1)
                                if addr > UInt64.MaxValue - span then
                                    report ($"GFX10 WRITE_DATA address overflow dst=0x{addr:x} len={span + 1UL}")
                                    faulted <- true
                                elif oneAddr then
                                    let mutable i = 0
                                    while not faulted && i < dataCount do
                                        if not (writeMcU32V vmid addr (dw (4 + i)) true) then faulted <- true
                                        i <- i + 1
                                else
                                    let b = Array.zeroCreate<byte> (dataCount * 4)
                                    Buffer.BlockCopy(dws, (ip + 4) * 4, b, 0, b.Length)
                                    if not (writeMcBytesV vmid addr b 0 b.Length true) then faulted <- true
                            | d ->
                                report ($"GFX10 WRITE_DATA DST_SEL {d}")
                                faulted <- true
                    | o when o = Navi22Regs.PACKET3_WAIT_REG_MEM ->
                        if pktLen < 7 then
                            report "GFX10 WAIT_REG_MEM too short"
                            faulted <- true
                        else
                            let ctl = dw 1
                            let func = ctl &&& 7u
                            let memSpace = (ctl >>> 4) &&& 1u
                            let op1 = (ctl >>> 6) &&& 3u
                            let refv, mask = dw 4, dw 5
                            if op1 = 1u && memSpace = 0u then
                                let reqOff = uint64 (dw 2 &&& 0x3FFFFu) * 4UL
                                let doneOff = uint64 (dw 3 &&& 0x3FFFFu) * 4UL
                                writeHdpFlushReq reqOff doneOff refv
                            if memSpace = 1u then
                                let addr = mcPair (dw 2 &&& 0xFFFFFFFCu) (dw 3)
                                match readMcU32V vmid addr true with
                                | Some v ->
                                    if not (Cmp.test func (v &&& mask) (refv &&& mask)) then
                                        blocked <- true
                                        advance <- false
                                | None ->
                                    faulted <- true
                            else
                                let reg = int ((if op1 = 1u then dw 3 else dw 2) &&& 0x3FFFFu)
                                let v = readRegByByteOff (uint64 reg * 4UL)
                                if not (Cmp.test func (v &&& mask) (refv &&& mask)) then
                                    blocked <- true
                                    advance <- false
                    | o when o = Navi22Regs.PACKET3_WAIT_REG_MEM64 ->
                        let ctl = dw 1
                        let func = ctl &&& 7u
                        let space = (ctl >>> 4) &&& 3u
                        let operation = (ctl >>> 6) &&& 3u
                        if pktLen <> 9 || space <> 1u || operation <> 0u || func = 7u then
                            report ($"GFX10 WAIT_REG_MEM64 unsupported control 0x{ctl:x}, len {pktLen}")
                            faulted <- true
                        else
                            let addr = mcPair (dw 2 &&& 0xFFFFFFF8u) (dw 3)
                            let reference = mcPair (dw 4) (dw 5)
                            let mask = mcPair (dw 6) (dw 7)
                            if addr > UInt64.MaxValue - 7UL then
                                report ($"GFX10 WAIT_REG_MEM64 address overflow 0x{addr:x}")
                                faulted <- true
                            else
                                match readMcU64V vmid addr true with
                                | Some v ->
                                    if not (Cmp.test func (v &&& mask) reference) then
                                        blocked <- true
                                        advance <- false
                                | None ->
                                    faulted <- true
                    | o when o = Navi22Regs.PACKET3_ATOMIC_MEM ->
                        if pktLen <> 9 then
                            report ($"GFX10 ATOMIC_MEM length {pktLen}, expected 9")
                            faulted <- true
                        else
                            let ctl = dw 1
                            let aop = ctl &&& 0x3Fu
                            let command = (ctl >>> 8) &&& 0xFu
                            let addr = mcPair (dw 2) (dw 3)
                            let wide = aop &&& 0x20u <> 0u
                            let size = if wide then 8 else 4
                            let code = aop &&& 0x1Fu
                            if (code <> 7u && code <> 8u && (code < 0xFu || code > 0x19u)) ||
                               (command <> 0u && not (command = 1u && code = 8u)) then
                                report ($"GFX10 ATOMIC_MEM invalid op 0x{aop:x} cmd {command} addr 0x{addr:x}")
                                faulted <- true
                            elif addr > UInt64.MaxValue - uint64 (size - 1) then
                                report ($"GFX10 ATOMIC_MEM address overflow 0x{addr:x}")
                                faulted <- true
                            elif (addr &&& uint64 (size - 1)) <> 0UL then
                                report ($"GFX10 ATOMIC_MEM invalid op 0x{aop:x} cmd {command} addr 0x{addr:x}")
                                faulted <- true
                            else
                                let oldOpt =
                                    if wide then readMcU64V vmid addr true
                                    else readMcU32V vmid addr true |> Option.map uint64
                                match oldOpt with
                                | None -> faulted <- true
                                | Some old ->
                                    let cmpVal = if wide then mcPair (dw 6) (dw 7) else uint64 (dw 6)
                                    let srcVal = if wide then mcPair (dw 4) (dw 5) else uint64 (dw 4)
                                    if code = 8u && old <> cmpVal then
                                        if command = 1u then
                                            blocked <- true
                                            advance <- false
                                        else
                                            setAtomicRet old
                                    else
                                        let nextVal = computeAtomicOp code wide old srcVal
                                        let wrOk =
                                            if wide then writeMcU64V vmid addr nextVal true
                                            else writeMcU32V vmid addr (uint32 nextVal) true
                                        if wrOk then setAtomicRet old else faulted <- true
                    | o when o = Navi22Regs.PACKET3_COPY_DATA ->
                        if pktLen < 6 then
                            report "GFX10 COPY_DATA too short"
                            faulted <- true
                        else
                            let ctl = dw 1
                            let srcSel = ctl &&& 0xFu
                            let dstSel = (ctl >>> 8) &&& 0xFu
                            let is64 = ctl &&& (1u <<< 16) <> 0u
                            let dstAddr = mcPair (dw 4 &&& 0xFFFFFFFCu) (dw 5)
                            let srcOpt =
                                match srcSel with
                                | 0u ->
                                    let reg = int (dw 2 &&& 0x3FFFFu)
                                    let lo = readRegByByteOff (uint64 reg * 4UL)
                                    let hi = if is64 then readRegByByteOff (uint64 (reg + 1) * 4UL) else 0u
                                    Some (if is64 then mcPair lo hi else uint64 lo)
                                | 1u | 2u ->
                                    let addr = mcPair (dw 2 &&& 0xFFFFFFFCu) (dw 3)
                                    if is64 && addr > UInt64.MaxValue - 7UL then
                                        report ($"GFX10 COPY_DATA src address overflow 0x{addr:x}")
                                        None
                                    elif is64 then readMcU64V vmid addr true
                                    else readMcU32V vmid addr true |> Option.map uint64
                                | 5u ->
                                    Some (if is64 then mcPair (dw 2) (dw 3) else uint64 (dw 2))
                                | 6u ->
                                    Some (getAtomicRet ())
                                | 9u ->
                                    Some (ihTimestamp + 1UL)
                                | s ->
                                    report ($"GFX10 COPY_DATA SRC_SEL {s}")
                                    None
                            match srcOpt with
                            | None -> faulted <- true
                            | Some value ->
                                match dstSel with
                                | 0u ->
                                    let reg = int (dw 4 &&& 0x3FFFFu)
                                    writeRegByByteOff (uint64 reg * 4UL) (uint32 value)
                                    if is64 then writeRegByByteOff (uint64 (reg + 1) * 4UL) (uint32 (value >>> 32))
                                    if srcSel = 9u then ihTimestamp <- value
                                | 1u | 2u | 5u ->
                                    if is64 && dstAddr > UInt64.MaxValue - 7UL then
                                        report ($"GFX10 COPY_DATA dst address overflow 0x{dstAddr:x}")
                                        faulted <- true
                                    else
                                        let wrOk =
                                            if is64 then writeMcU64V vmid dstAddr value true
                                            else writeMcU32V vmid dstAddr (uint32 value) true
                                        if wrOk then
                                            if srcSel = 9u then ihTimestamp <- value
                                        else
                                            faulted <- true
                                | d ->
                                    report ($"GFX10 COPY_DATA DST_SEL {d}")
                                    faulted <- true
                    | o when o = Navi22Regs.PACKET3_COND_WRITE ->
                        if pktLen <> 9 then
                            report ($"GFX10 COND_WRITE length {pktLen}, expected 9")
                            faulted <- true
                        else
                            let ctl = dw 1
                            let func = ctl &&& 7u
                            let pollSpace = (ctl >>> 4) &&& 1u
                            let writeSpace = (ctl >>> 8) &&& 1u
                            if func = 7u then
                                report ($"GFX10 COND_WRITE unsupported function {func}")
                                faulted <- true
                            else
                                let refv, mask = dw 4, dw 5
                                let polledOpt =
                                    if pollSpace = 1u then
                                        readMcU32V vmid (mcPair (dw 2 &&& 0xFFFFFFFCu) (dw 3)) true
                                    else
                                        Some (readRegByByteOff (uint64 (dw 2 &&& 0x3FFFFu) * 4UL))
                                match polledOpt with
                                | None -> faulted <- true
                                | Some polled ->
                                    if Cmp.test func (polled &&& mask) (refv &&& mask) then
                                        if writeSpace = 1u then
                                            if not (writeMcU32V vmid (mcPair (dw 6 &&& 0xFFFFFFFCu) (dw 7)) (dw 8) true) then
                                                faulted <- true
                                        else
                                            writeRegByByteOff (uint64 (dw 6 &&& 0x3FFFFu) * 4UL) (dw 8)
                    | o when o = Navi22Regs.PACKET3_EVENT_WRITE_EOP ->
                        if pktLen < 6 then
                            report ($"GFX10 EVENT_WRITE_EOP too short len={pktLen}")
                            faulted <- true
                        else
                            let addr = mcPair (dw 2 &&& 0xFFFFFFFCu) (dw 3 &&& 0xFFFFu)
                            let dataSel = (dw 3 >>> 29) &&& 7u
                            let intSel = (dw 3 >>> 24) &&& 3u
                            let wrOk =
                                match dataSel with
                                | 1u -> writeMcU32V vmid addr (dw 4) true
                                | 2u ->
                                    if addr > UInt64.MaxValue - 7UL then
                                        report ($"GFX10 EVENT_WRITE_EOP dataSel=2 address overflow 0x{addr:x}")
                                        false
                                    else
                                        writeMcU64V vmid addr (mcPair (dw 4) (dw 5)) true
                                | 3u ->
                                    if addr > UInt64.MaxValue - 7UL then
                                        report ($"GFX10 EVENT_WRITE_EOP dataSel=3 address overflow 0x{addr:x}")
                                        false
                                    else
                                        let nextTs = ihTimestamp + 1UL
                                        let ok = writeMcU64V vmid addr nextTs true
                                        if ok then ihTimestamp <- nextTs
                                        ok
                                | _ -> true
                            if not wrOk then faulted <- true
                            elif intSel <> 0u then raiseCpEop (dw 4)
                    | o when o = Navi22Regs.PACKET3_RELEASE_MEM ->
                        if pktLen < 7 then
                            report "GFX10 RELEASE_MEM too short"
                            faulted <- true
                        else
                            let sel2 = dw 2
                            let dataSel = (sel2 >>> 29) &&& 7u
                            let intSel = (sel2 >>> 24) &&& 7u
                            let addr = mcPair (dw 3 &&& 0xFFFFFFFCu) (dw 4)
                            let wrOk =
                                match dataSel with
                                | 1u -> writeMcU32V vmid addr (dw 5) true
                                | 2u ->
                                    if addr > UInt64.MaxValue - 7UL then
                                        report ($"GFX10 RELEASE_MEM dataSel=2 address overflow 0x{addr:x}")
                                        false
                                    else
                                        writeMcU64V vmid addr (mcPair (dw 5) (dw 6)) true
                                | 3u ->
                                    if addr > UInt64.MaxValue - 7UL then
                                        report ($"GFX10 RELEASE_MEM dataSel=3 address overflow 0x{addr:x}")
                                        false
                                    else
                                        let nextTs = ihTimestamp + 1UL
                                        let ok = writeMcU64V vmid addr nextTs true
                                        if ok then ihTimestamp <- nextTs
                                        ok
                                | _ -> true
                            if not wrOk then faulted <- true
                            elif intSel <> 0u then raiseCpEop (dw 5)
                    | o when o = Navi22Regs.PACKET3_MAP_QUEUES ->
                        if not isKiqCtx || pktLen <> 7 then
                            report ($"GFX10 MAP_QUEUES invalid context/length (kiq={isKiqCtx}, len={pktLen})")
                            faulted <- true
                        else
                            let c = dw 1
                            let queue = int ((c >>> 13) &&& 7u)
                            let pipe = int ((c >>> 16) &&& 3u)
                            let me = 1 + int ((c >>> 18) &&& 3u)
                            let numQ = int ((c >>> 29) &&& 7u)
                            let doorbell = int ((dw 2 >>> 2) &&& 0x3FFFFFFu)
                            let mqdAddr = mcPair (dw 3) (dw 4)
                            let wptrAddr = mcPair (dw 5) (dw 6)
                            if numQ <> 1 || (me <> 1 && me <> 2) then
                                report ($"GFX10 MAP_QUEUES unsupported me={me} numQ={numQ}")
                                faulted <- true
                            elif not (mapHqdQueue vmid me pipe queue doorbell mqdAddr wptrAddr) then
                                faulted <- true
                    | o when o = Navi22Regs.PACKET3_UNMAP_QUEUES ->
                        if not isKiqCtx || pktLen <> 6 then
                            report ($"GFX10 UNMAP_QUEUES invalid context/length (kiq={isKiqCtx}, len={pktLen})")
                            faulted <- true
                        else
                            let c = dw 1
                            let action = c &&& 3u
                            let queueSel = (c >>> 4) &&& 3u
                            let numQ = int ((c >>> 29) &&& 7u)
                            let offsets =
                                [ yield int ((dw 2 >>> 2) &&& 0x3FFFFFFu)
                                  if numQ > 1 && action <> 3u then yield int ((dw 3 >>> 2) &&& 0x3FFFFFFu)
                                  if numQ > 2 then yield int ((dw 4 >>> 2) &&& 0x3FFFFFFu)
                                  if numQ > 3 then yield int ((dw 5 >>> 2) &&& 0x3FFFFFFu) ]
                            let snapshot = hqdQueues.Values |> Seq.toArray
                            for cq in snapshot do
                                if hqdActive cq && not (isKiq cq) then
                                    let hit = if queueSel >= 2u then true else List.contains (hqdDoorbell cq) offsets
                                    if hit && action <> 3u then unmapHqdQueue cq
                    | o when o = Navi22Regs.PACKET3_QUERY_STATUS ->
                        if not isKiqCtx || pktLen <> 7 then
                            report ($"GFX10 QUERY_STATUS invalid context/length (kiq={isKiqCtx}, len={pktLen})")
                            faulted <- true
                        else
                            let addr = mcPair (dw 3 &&& 0xFFFFFFFCu) (dw 4)
                            if addr <> 0UL then
                                if addr > UInt64.MaxValue - 7UL then
                                    report ($"GFX10 QUERY_STATUS address overflow 0x{addr:x}")
                                    faulted <- true
                                elif not (writeMcU64V vmid addr (mcPair (dw 5) (dw 6)) true) then
                                    faulted <- true
                    | o when o = Navi22Regs.PACKET3_COND_EXEC ->
                        if pktLen <> 5 then
                            report ($"GFX10 COND_EXEC length {pktLen}, expected 5")
                            faulted <- true
                        else
                            let addr = mcPair (dw 1 &&& 0xFFFFFFFCu) (dw 2)
                            match readMcU32V vmid addr true with
                            | None -> faulted <- true
                            | Some v ->
                                if v = 0u then
                                    let skip = int (dw 4 &&& 0x3FFFu)
                                    if ip + pktLen + skip > limit then
                                        if ibDepth > 0 then
                                            report ($"GFX10 COND_EXEC skip {skip} exceeds IB length")
                                            faulted <- true
                                        else
                                            // Wait at ring level for the full skip block.
                                            advance <- false
                                            incomplete <- true
                                    else
                                        ip <- ip + pktLen + skip
                                        advance <- false
                                        bumpExec ()
                    | o when o = Navi22Regs.PACKET3_DMA_DATA ->
                        if pktLen <> 7 then
                            report ($"GFX10 DMA_DATA length {pktLen}, expected 7")
                            faulted <- true
                        else
                            let ctl = dw 1
                            let srcSel = (ctl >>> 29) &&& 3u
                            let dstSel = (ctl >>> 20) &&& 3u
                            let bytes = int (dw 6 &&& 0x1FFFFFu)
                            let srcAddr = mcPair (dw 2) (dw 3)
                            let dstAddr = mcPair (dw 4) (dw 5)
                            if dstSel <> 0u && dstSel <> 3u then
                                report ($"GFX10 DMA_DATA DST_SEL {dstSel}")
                                faulted <- true
                            elif srcSel <> 0u && srcSel <> 2u && srcSel <> 3u then
                                report ($"GFX10 DMA_DATA SRC_SEL {srcSel}")
                                faulted <- true
                            elif bytes > 0 then
                                if dstAddr > UInt64.MaxValue - uint64 (bytes - 1) ||
                                   (srcSel <> 2u && srcAddr > UInt64.MaxValue - uint64 (bytes - 1)) then
                                    report ($"GFX10 DMA_DATA address overflow src=0x{srcAddr:x} dst=0x{dstAddr:x} len={bytes}")
                                    faulted <- true
                                else
                                    let pat = if srcSel = 2u then BitConverter.GetBytes(dw 2) else null
                                    let mutable off = 0
                                    let mutable ok = true
                                    while ok && off < bytes do
                                        let chunk = min cpDmaBuf.Length (bytes - off)
                                        if srcSel = 2u then
                                            for i in 0 .. chunk - 1 do
                                                cpDmaBuf.[i] <- pat.[(off + i) &&& 3]
                                        else
                                            ok <- readMcBytesV vmid (srcAddr + uint64 off) cpDmaBuf 0 chunk true
                                        if ok then
                                            ok <- writeMcBytesV vmid (dstAddr + uint64 off) cpDmaBuf 0 chunk true
                                        off <- off + chunk
                                    if not ok then faulted <- true
                    | o when o = Navi22Regs.PACKET3_INDIRECT_BUFFER || o = Navi22Regs.PACKET3_INDIRECT_BUFFER_CONST ->
                        let execIbTarget ibAddr ibSizeDw ibVmid isChained =
                            let replaceFrame = ibDepth > 0 && isChained
                            let targetDepth = if replaceFrame then ibDepth else ibDepth + 1
                            let targetVmid = if replaceFrame then vmid else ibVmid
                            if not replaceFrame && ibDepth >= 4 then
                                report "GFX10 INDIRECT_BUFFER nesting depth exceeded"
                                faulted <- true
                            elif ibSizeDw > maxIbDwords then
                                report ($"GFX10 INDIRECT_BUFFER size {ibSizeDw} dwords exceeds bound")
                                faulted <- true
                            elif ibSizeDw > 0 && ibAddr > UInt64.MaxValue - uint64 (ibSizeDw * 4 - 1) then
                                report ($"GFX10 INDIRECT_BUFFER address overflow 0x{ibAddr:x}")
                                faulted <- true
                            elif ibSizeDw = 0 then
                                if replaceFrame then
                                    paused <- []
                                    yielded <- true
                                    advance <- false
                                    bumpExec ()
                            else
                                let raw = Array.zeroCreate<byte> (ibSizeDw * 4)
                                if not (readMcBytesV targetVmid ibAddr raw 0 raw.Length true) then
                                    faulted <- true
                                else
                                    let ibDws = Array.zeroCreate<uint32> ibSizeDw
                                    Buffer.BlockCopy(raw, 0, ibDws, 0, raw.Length)
                                    if ibDepth > 0 then
                                        // Return frame transition to resumeIbStack (no recursion / supports chained loops).
                                        let selfFrame =
                                            if not replaceFrame && ip + pktLen < limit then
                                                [ (dws, ip + pktLen, vmid, ibDepth) ]
                                            else []
                                        paused <- (ibDws, 0, targetVmid, targetDepth) :: selfFrame
                                        yielded <- true
                                        advance <- false
                                        bumpExec ()
                                    else
                                        let budget = max 1 (stepLimit - steps)
                                        let ibB, ibF, ibSteps, remaining = resumeIbStack activeQueue [ (ibDws, 0, targetVmid, 1) ] budget
                                        steps <- steps + ibSteps
                                        if ibF then
                                            faulted <- true
                                        elif ibB then
                                            paused <- remaining
                                            blocked <- true
                                            // Advance ring rptr past the IB packet so PollCp/PollMec resumes the paused IB first.
                                            advance <- true
                        if pktLen = 4 then
                            let ibAddr = mcPair (dw 1 &&& 0xFFFFFFFCu) (dw 2 &&& 0xFFFFu)
                            let ibSizeDw = int (dw 3 &&& 0xFFFFFu)
                            let isChained = (dw 3 &&& (1u <<< 20)) <> 0u
                            let ibVmid = int ((dw 3 >>> 24) &&& 0xFu)
                            execIbTarget ibAddr ibSizeDw ibVmid isChained
                        elif o = Navi22Regs.PACKET3_INDIRECT_BUFFER && pktLen = 14 then
                            // PAL 14-dword COND_INDIRECT_BUFFER shares opcode 0x3F (no VMID field).
                            let mode = dw 1 &&& 3u
                            let func = (dw 1 >>> 8) &&& 7u
                            if (mode <> 1u && mode <> 2u) || func = 7u then
                                report ($"GFX10 COND_INDIRECT_BUFFER invalid control 0x{dw 1:x}")
                                faulted <- true
                            else
                                let condAddr = mcPair (dw 2 &&& 0xFFFFFFFCu) (dw 3)
                                if condAddr > UInt64.MaxValue - 7UL then
                                    report ($"GFX10 COND_INDIRECT_BUFFER address overflow 0x{condAddr:x}")
                                    faulted <- true
                                else
                                match readMcU64V vmid condAddr true with
                                | None -> faulted <- true
                                | Some value ->
                                    let mask = mcPair (dw 4) (dw 5)
                                    let reference = mcPair (dw 6) (dw 7)
                                    let branchOff =
                                        if Cmp.test func (value &&& mask) reference then Some 8
                                        elif mode = 2u then Some 11
                                        else None
                                    match branchOff with
                                    | Some off ->
                                        let ibAddr = mcPair (dw off &&& 0xFFFFFFFCu) (dw (off + 1) &&& 0xFFFFu)
                                        let ibSizeDw = int (dw (off + 2) &&& 0xFFFFFu)
                                        let isChained = (dw (off + 2) &&& (1u <<< 20)) <> 0u
                                        execIbTarget ibAddr ibSizeDw vmid isChained
                                    | None -> ()
                        else
                            report ($"GFX10 INDIRECT_BUFFER length {pktLen}")
                            faulted <- true
                    // Known packets with no effect the driver can observe here (state
                    // setup, PFP_SYNC_ME, cache/sync events: in-order and coherent).
                    | 0x11u | 0x12u | 0x42u | 0x43u | 0x46u | 0x4Au | 0x58u | 0x8Bu | 0x90u
                    | 0xD7u | 0x98u | 0xA0u | 0x80u | 0x81u | 0x83u | 0x84u | 0x85u | 0x86u | 0x88u -> ()
                    | o ->
                        report ($"GFX10 PM4 opcode 0x{o:x2}")
                        faulted <- true
                        advance <- true
                        notifyIrq Navi22Regs.IH_CLIENTID_GRBM_CP Navi22Regs.GFX_10_1_SRCID_CP_BAD_OPCODE_ERROR
                            (match activeQueue with Some q -> hqdRingId q | None -> 0) vmid o 0u 0u 0u
                    if advance then
                        ip <- ip + pktLen
                        bumpExec ()
            else
                report ($"GFX10 PM4 header type {pktType} (0x{h:x8})")
                faulted <- true
        let hitStepLimit = not blocked && not faulted && not yielded && not incomplete && ip < limit && steps >= stepLimit
        let outBlocked = blocked || hitStepLimit
        let outPaused =
            if outBlocked && ibDepth > 0 && paused.IsEmpty then [ (dws, ip, vmid, ibDepth) ]
            else paused
        ip - startIp, outBlocked, faulted, yielded, steps, outPaused
    and resumeIbStack (activeQueue: Navi22HqdQueue option) (stack: (uint32[] * int * int * int) list) (stepBudget: int) =
        let mutable cur = stack
        let mutable blocked = false
        let mutable faulted = false
        let mutable totalSteps = 0
        while not blocked && not faulted && not cur.IsEmpty && totalSteps < stepBudget do
            match cur with
            | [] -> ()
            | (ibDws, ibIp, ibVmid, ibDepth) :: rest ->
                let remSteps = stepBudget - totalSteps
                let _, ibB, ibF, ibYielded, ibSteps, innerPaused = execCpBuf activeQueue ibVmid ibDepth ibDws ibIp (ibDws.Length - ibIp) remSteps
                totalSteps <- totalSteps + ibSteps
                if ibF then
                    faulted <- true
                    cur <- []
                elif ibYielded then
                    cur <- innerPaused @ rest
                elif ibB then
                    blocked <- true
                    cur <- innerPaused @ rest
                else
                    cur <- rest
        if not blocked && not faulted && not cur.IsEmpty && totalSteps >= stepBudget then
            blocked <- true
        blocked, faulted, totalSteps, cur
    let runCp () =
        if enableMailboxStubs then
            let active = cpRegs.[gcReg Navi22Regs.CP_RB_ACTIVE] &&& 1u <> 0u
            let haltMask = (1u <<< 24) ||| (1u <<< 26) ||| (1u <<< 28)
            let halted = (cpRegs.[gcReg Navi22Regs.CP_ME_CNTL] &&& haltMask) <> 0u
            let sizeDw = cpRbSizeDw ()
            if active && not halted && sizeDw >= 16UL then
                let ibBlocked, ibFaulted, _, nextStack = resumeIbStack None cpIbStack maxCpSteps
                cpIbStack <- nextStack
                let rbVmid = int (cpRegs.[gcReg Navi22Regs.CP_RB_VMID] &&& 0xFu)
                if ibBlocked || ibFaulted then
                    cpBlocked <- ibBlocked
                    cpFaulted <- (if ibBlocked then cpFaulted || ibFaulted else ibFaulted)
                elif not (pollCpWptr rbVmid) then
                    cpFaulted <- true
                    cpBlocked <- false
                else
                    let rMod = cpRptr % sizeDw
                    let wMod = cpWptr % sizeDw
                    let availDw = int ((wMod + sizeDw - rMod) % sizeDw)
                    if availDw > 0 then
                        let rbBase =
                            (uint64 cpRegs.[gcReg Navi22Regs.CP_RB0_BASE] <<< 8) |||
                            (uint64 cpRegs.[gcReg Navi22Regs.CP_RB0_BASE_HI] <<< 40)
                        match fetchWrappedRing rbVmid rbBase sizeDw rMod availDw with
                        | WrappedRingFetch.Overflow ->
                            report ($"GFX10 CP ring fetch address overflow base=0x{rbBase:x} rMod=0x{rMod:x} availDw={availDw}")
                            cpFaulted <- true
                            cpBlocked <- false
                        | WrappedRingFetch.ReadFault _ ->
                            cpFaulted <- true
                            cpBlocked <- false
                        | WrappedRingFetch.Data dws ->
                            let consumed, blocked, faulted, _, _, paused = execCpBuf None rbVmid 0 dws 0 availDw maxCpSteps
                            cpIbStack <- paused
                            cpBlocked <- blocked
                            cpRptr <- (rMod + uint64 consumed) % sizeDw
                            let wbOk = cpWriteRptr ()
                            cpFaulted <- faulted || not wbOk
                    else
                        cpBlocked <- false
    let runHqdQueue (q: Navi22HqdQueue) =
        if enableMailboxStubs && hqdActive q && not (mecHalted q.Me) then
            let sizeDw = hqdSizeDw q
            if sizeDw >= 16UL && sizeDw <= maxHqdRingDw then
                let ibBlocked, ibFaulted, _, nextStack = resumeIbStack (Some q) q.IbStack maxCpSteps
                q.IbStack <- nextStack
                if ibBlocked || ibFaulted then
                    q.Blocked <- ibBlocked
                    q.Faulted <- (if ibBlocked then q.Faulted || ibFaulted else ibFaulted)
                elif not (pollHqdWptr q false) then
                    q.Faulted <- true
                    q.Blocked <- false
                else
                    let rMod = q.Rptr % sizeDw
                    let wMod = q.Wptr % sizeDw
                    let availDw = int ((wMod + sizeDw - rMod) % sizeDw)
                    if availDw > 0 then
                        let vmid = hqdVmid q
                        let rbBase = hqdBase q
                        match fetchWrappedRing vmid rbBase sizeDw rMod availDw with
                        | WrappedRingFetch.Overflow ->
                            report ($"GFX10 HQD({q.Me},{q.Pipe},{q.Queue}) ring fetch address overflow base=0x{rbBase:x} rMod=0x{rMod:x} availDw={availDw}")
                            q.Faulted <- true
                            q.Blocked <- false
                        | WrappedRingFetch.ReadFault _ ->
                            q.Faulted <- true
                            q.Blocked <- false
                        | WrappedRingFetch.Data dws ->
                            let consumed, blocked, faulted, _, _, paused = execCpBuf (Some q) vmid 0 dws 0 availDw maxCpSteps
                            q.IbStack <- paused
                            q.Blocked <- blocked
                            q.Rptr <- (rMod + uint64 consumed) % sizeDw
                            let wbOk = writeHqdRptr q
                            q.Faulted <- faulted || not wbOk
                    else
                        q.Blocked <- false
    let runMec () =
        if enableMailboxStubs then
            let snapshot = hqdQueues.Values |> Seq.toArray
            let ranThisPass = HashSet<int>()
            // Run KIQ queues first and deduplicate via ranThisPass so a queue mapped by
            // this KIQ batch runs once instead of once in the snapshot loop and again on dequeue.
            for q in snapshot do
                if hqdActive q && isKiq q then
                    ranThisPass.Add(hqdKey q.Me q.Pipe q.Queue) |> ignore
                    runHqdQueue q
            let mutable guard = 0
            while mecPendingKick.Count > 0 && guard < 64 do
                guard <- guard + 1
                let q = mecPendingKick.Dequeue()
                if hqdActive q && ranThisPass.Add(hqdKey q.Me q.Pipe q.Queue) then
                    runHqdQueue q
            for q in snapshot do
                if hqdActive q && not (isKiq q) && ranThisPass.Add(hqdKey q.Me q.Pipe q.Queue) then
                    runHqdQueue q
            if hqdPostedDoorbells.Count > 0 && not (kiqPending ()) then
                for KeyValue(index, value) in hqdPostedDoorbells do
                    report ($"unrouted MEC doorbell dword 0x{index:x} <- 0x{value:x}")
                hqdPostedDoorbells.Clear()
    let readRom () =
        // ROM_INDEX is a 24-bit byte address. Unpopulated flash bytes read
        // as erased (0xff); reads advance the dword stream without writing it.
        if romCursor = 0u then
            observe (if rom.IsEmpty then "SMUIO ROM read: no image" else "SMUIO ROM read: supplied image")
        let off = int romCursor
        romCursor <- (romCursor + 4u) &&& 0xFFFFFFu
        if rom.IsEmpty && romStreamFromZero && romCursor = romProbeBytes then
            observe "SMUIO erased ROM header read from byte 0 through 59"
        let remaining = rom.Length - off
        if remaining >= 4 then BinaryPrimitives.ReadUInt32LittleEndian(rom.Span.Slice(off, 4))
        elif remaining <= 0 then 0xFFFFFFFFu
        else
            let bytes = rom.Span.Slice(off)
            let mutable value = 0xFFFFFFFFu
            for i = 0 to bytes.Length - 1 do
                let shift = 8 * i
                value <- (value &&& ~~~(0xFFu <<< shift)) ||| (uint32 bytes.[i] <<< shift)
            value
    let invReqStart = gcReg Navi22Regs.GCVM_INVALIDATE_ENG0_REQ
    let invReqEnd = invReqStart + 18UL * 4UL
    let invAckStart = gcReg Navi22Regs.GCVM_INVALIDATE_ENG0_ACK
    let faultCntlReg = gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL
    let sdma0UcodeData = gcReg1 Navi22Regs.SDMA0_UCODE_DATA
    let sdma1UcodeData = gcReg1 Navi22Regs.SDMA1_UCODE_DATA
    let cpRbBaseReg = gcReg Navi22Regs.CP_RB0_BASE
    let cpRbCntlReg = gcReg Navi22Regs.CP_RB0_CNTL
    let cpRbWptrReg = gcReg Navi22Regs.CP_RB0_WPTR
    let cpRbWptrHiReg = gcReg Navi22Regs.CP_RB0_WPTR_HI
    let cpRbWptrPollLoReg = gcReg Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO
    let cpRbWptrPollHiReg = gcReg Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI
    let cpRbRptrReg = gcReg Navi22Regs.CP_RB0_RPTR
    let cpMeCntlReg = gcReg Navi22Regs.CP_ME_CNTL
    let cpMecCntlReg = gcReg Navi22Regs.CP_MEC_CNTL
    let cpRbActiveReg = gcReg Navi22Regs.CP_RB_ACTIVE
    let cpDbCntlReg = gcReg Navi22Regs.CP_RB_DOORBELL_CONTROL
    let hqdBaseByte = gcReg hqdFirst
    let hqdLastByte = gcReg hqdLast
    let isHqdReg off = off >= hqdBaseByte && off <= hqdLastByte && off &&& 3UL = 0UL
    let hqdRegOf off = int ((off - hqdBaseByte) >>> 2) + hqdFirst
    do
        pci.Reset()
        initGfxRegs ()
        initSdmaRegs ()
        initIhRegs ()
        initCpRegs ()
        nbioRegs.Clear()
        match nbioHdpFlushPair with
        | Some (cfgReq, cfgDone) ->
            nbioRegs.[cfgReq] <- 0u
            nbioRegs.[cfgDone] <- 0u
        | None -> ()
        initMailboxStubs ()
    /// Keep the default 3-arg constructor cold for discovery/aperture/rom tests.
    new(host: IAmdHost, capture: byte[] option, rom: ReadOnlyMemory<byte>) =
        Navi22(host, capture, rom, false)
    member _.Chip = chip
    member _.Bars = bars
    member _.VramBase = 0UL
    member _.VramSize = vramSize
    member _.PspSosAlive = pspSosAlive
    member _.PspKmRingActive = pspRingActive
    member _.PspKmRingBase = pspRingBase
    member _.PspKmRingSize = pspRingLen
    member _.PspKmRingWptr = pspKmRingWptr
    member _.PspKmRingRptr = pspKmRingRptr
    member _.PspTmrBase = pspTmrMc
    member _.PspTmrSize = pspTmrSize
    member _.PspCommands = pspCommands
    member _.PspFailures = pspCmdFailures
    member _.PspLoadedFw(fwType: int) =
        match pspLoadedFw.TryGetValue fwType with
        | true, fw -> Some fw
        | _ -> None
    member _.SmuLastMessage = smuLastMsg
    member _.SmuDramAddr = smuDramAddr
    member _.SmuGfxOffAllowed = smuGfxOffAllowed
    member _.SdmaUcodeLoaded(inst: int) = inst >= 0 && inst < 2 && sdmaUcodeLoaded.[inst]
    member _.SdmaExecuted(inst: int) = if inst >= 0 && inst < 2 then sdmaState.[inst].Executed else 0L
    member _.SdmaTraps(inst: int) = if inst >= 0 && inst < 2 then sdmaState.[inst].Traps else 0L
    member _.SdmaRptr(inst: int) = if inst >= 0 && inst < 2 then sdmaState.[inst].Rptr else 0UL
    member _.SdmaWptr(inst: int) = if inst >= 0 && inst < 2 then sdmaState.[inst].Wptr else 0UL
    member _.SdmaBlocked(inst: int) = inst >= 0 && inst < 2 && sdmaState.[inst].Blocked
    member _.SdmaFaulted(inst: int) = inst >= 0 && inst < 2 && sdmaState.[inst].Faulted
    member _.IhPosted = ihRings.[0].Posted
    member _.IhDropped = ihRings.[0].Dropped
    member _.IhOverflow = ihRings.[0].Overflow
    member _.IhRptr = ihRptrOf ihRings.[0]
    member _.IhWptr = ihWptrRegOf ihRings.[0]
    member _.IhEnabled = ihEnabledOf ihRings.[0]
    member _.IhRingPosted(ring: int) = if ring >= 0 && ring < ihRings.Length then ihRings.[ring].Posted else 0L
    member _.IhRingDropped(ring: int) = if ring >= 0 && ring < ihRings.Length then ihRings.[ring].Dropped else 0L
    member _.IhRingOverflow(ring: int) = ring >= 0 && ring < ihRings.Length && ihRings.[ring].Overflow
    member _.IhRingRptr(ring: int) = if ring >= 0 && ring < ihRings.Length then ihRptrOf ihRings.[ring] else 0u
    member _.IhRingWptr(ring: int) = if ring >= 0 && ring < ihRings.Length then ihWptrRegOf ihRings.[ring] else 0u
    member _.IhRingEnabled(ring: int) = ring >= 0 && ring < ihRings.Length && ihEnabledOf ihRings.[ring]
    /// Post a 32-byte SOC15 IV directly to OSSSYS v5.0 IH ring 0, 1, or 2.
    member _.PostIvToRing(ring: int, client: int, src: int, ringId: int, vmid: int, d0: uint32, d1: uint32, d2: uint32, d3: uint32) =
        postIvToRing ring client src ringId vmid d0 d1 d2 d3
    member _.CpExecuted = cpExecuted
    member _.CpEops = cpEops
    member _.CpDispatches = cpDispatches
    member _.CpRptr = cpRptr
    member _.CpWptr = cpWptr
    member _.CpFaulted = cpFaulted
    member _.CpBlocked = cpBlocked
    member _.CpAtomicReturn = cpAtomicReturn
    member _.CpGfxPredicate = cpGfxPredicate
    member _.ReadConfigReg(reg: int) =
        if reg >= Navi22Regs.PACKET3_SET_CONFIG_REG_START && reg < Navi22Regs.PACKET3_SET_CONFIG_REG_END then
            readRegByByteOff (uint64 reg * 4UL)
        else 0u
    member _.ReadContextReg(reg: int) =
        let mutable v = 0u
        if contextRegs.TryGetValue(reg, &v) then v else 0u
    member _.ReadShReg(reg: int) =
        let mutable v = 0u
        if shRegs.TryGetValue(reg, &v) then v else 0u
    member _.ReadUconfigReg(reg: int) =
        let mutable v = 0u
        if uconfigRegs.TryGetValue(reg, &v) then v else 0u
    member _.HqdActive(me: int, pipe: int, queue: int) =
        let mutable q = Unchecked.defaultof<Navi22HqdQueue>
        hqdQueues.TryGetValue(hqdKey me pipe queue, &q) && hqdActive q
    member _.HqdRptr(me: int, pipe: int, queue: int) =
        let mutable q = Unchecked.defaultof<Navi22HqdQueue>
        if hqdQueues.TryGetValue(hqdKey me pipe queue, &q) then q.Rptr else 0UL
    member _.HqdWptr(me: int, pipe: int, queue: int) =
        let mutable q = Unchecked.defaultof<Navi22HqdQueue>
        if hqdQueues.TryGetValue(hqdKey me pipe queue, &q) then q.Wptr else 0UL
    member _.HqdExecuted(me: int, pipe: int, queue: int) =
        let mutable q = Unchecked.defaultof<Navi22HqdQueue>
        if hqdQueues.TryGetValue(hqdKey me pipe queue, &q) then q.Executed else 0L
    member _.HqdEops(me: int, pipe: int, queue: int) =
        let mutable q = Unchecked.defaultof<Navi22HqdQueue>
        if hqdQueues.TryGetValue(hqdKey me pipe queue, &q) then q.Eops else 0L
    member _.HqdBlocked(me: int, pipe: int, queue: int) =
        let mutable q = Unchecked.defaultof<Navi22HqdQueue>
        hqdQueues.TryGetValue(hqdKey me pipe queue, &q) && q.Blocked
    member _.HqdFaulted(me: int, pipe: int, queue: int) =
        let mutable q = Unchecked.defaultof<Navi22HqdQueue>
        hqdQueues.TryGetValue(hqdKey me pipe queue, &q) && q.Faulted
    member _.HqdAtomicReturn(me: int, pipe: int, queue: int) =
        let mutable q = Unchecked.defaultof<Navi22HqdQueue>
        if hqdQueues.TryGetValue(hqdKey me pipe queue, &q) then q.AtomicReturn else 0UL
    member _.HqdDoorbell(me: int, pipe: int, queue: int) =
        let mutable q = Unchecked.defaultof<Navi22HqdQueue>
        if hqdQueues.TryGetValue(hqdKey me pipe queue, &q) then hqdDoorbell q else -1
    /// Configure the NBIO GPU_HDP_FLUSH_REQ / GPU_HDP_FLUSH_DONE byte-offset loopback pair.
    /// Exact NBIO 2.3 offsets are not bundled in models/amd/regs/; callers supply verified offsets.
    member _.ConfigureHdpFlushLoopback(reqByteOff: uint64, doneByteOff: uint64) =
        if reqByteOff = 0UL || doneByteOff = 0UL || reqByteOff = doneByteOff ||
           reqByteOff &&& 3UL <> 0UL || doneByteOff &&& 3UL <> 0UL then
            invalidArg "reqByteOff" "HDP flush REQ/DONE byte offsets must be distinct non-zero 4-byte aligned addresses"
        nbioHdpFlushPair <- Some (reqByteOff, doneByteOff)
        nbioRegs.[reqByteOff] <- 0u
        nbioRegs.[doneByteOff] <- 0u
    /// Poll SDMA v5.2 instance again (e.g., after a POLL_REGMEM condition changes).
    member _.PollSdma(inst: int) = runSdma inst
    /// Poll GFX10 ring 0 / CP again.
    member _.PollCp() = runCp ()
    /// Poll active GFX10 MEC / KIQ queues again.
    member _.PollMec() = runMec ()
    /// Translate an MC address in VMID 0 using GFXHUB v2.1 FB/AGP apertures,
    /// flat GART (PAGE_TABLE_DEPTH = 0), or multi-level (up to 4-level) walk.
    member _.TranslateVmid0(mcAddr: uint64) : uint64 option =
        translateVmid 0 mcAddr false true
    /// Translate an MC address in any VMID 0..15 using GFXHUB v2.1 context tables.
    /// Non-zero VMIDs never alias to physical VRAM identity or AGP aperture.
    member _.TranslateVmid(vmid: int, mcAddr: uint64, write: bool) : uint64 option =
        translateVmid vmid mcAddr write true
    member _.AttachMemory(mem: INavi22Memory) =
        if mem.Size <> vramSize then invalidArg "mem" "incorrect Navi 22 local memory size"
        vram <- Some mem
        publish ()
    member _.AttachLmem(ptr: nativeint, size: uint64) =
        if size <> vramSize then invalidArg "size" "incorrect Navi 22 local memory size"
        vram <- if ptr = 0n then None else Some (NativePtrNavi22Memory(ptr, size) :> INavi22Memory)
        publish ()
    member _.Passed = false
    member _.Summary() =
        if enableMailboxStubs then
            "navi22: VRAM discovery, SMUIO ROM, GFXHUB v2.1 (VMID 0..15), IH v5.0 (rings 0..2), PSP v11 GPCOM ring, SMU v11 mailbox, SDMA v5.2, GFX10 CP/MEC/KIQ stub"
        else
            "navi22: VRAM discovery and SMUIO ROM transport; GPU engines not implemented"
    member _.Reset() =
        pci.Reset()
        reported.Clear()
        mmIndex <- 0u
        mmIndexHi <- 0u
        romCursor <- 0u
        romStreamFromZero <- false
        Array.Clear(biosScratch, 0, biosScratch.Length)
        initGfxRegs ()
        initSdmaRegs ()
        initIhRegs ()
        initCpRegs ()
        nbioRegs.Clear()
        match nbioHdpFlushPair with
        | Some (cfgReq, cfgDone) ->
            nbioRegs.[cfgReq] <- 0u
            nbioRegs.[cfgDone] <- 0u
        | None -> ()
        initMailboxStubs ()
        publish ()
    member _.ConfigRead(off, len) = pci.Read(off, len)
    member _.ConfigWrite(off, len, value) = pci.Write(off, len, value)
    member _.BarRead(bar: int, off: uint64, buf: byte[], len: int) =
        if len > 0 then Array.Clear(buf, 0, min len buf.Length)
        if bar = 5 && len = 4 && buf.Length >= 4 then
            let read (value: uint32) = BitConverter.TryWriteBytes(Span(buf, 0, 4), value) |> ignore
            let mutable v = 0u
            if off = discoveryReady then
                if vram.IsSome then read 0x80000000u
            elif off = pspSignOfLife then
                if enableMailboxStubs && pspSosAlive then read 1u
                else
                    observe "MP0 sOS sign-of-life read: cold"
                    read 0u
            elif enableMailboxStubs && off = pspBlCmd then read pspBlStatus
            elif enableMailboxStubs && off = pspBlAddr then read pspFwAddr
            elif enableMailboxStubs && off = pspTosCmd then read pspTosStatus
            elif enableMailboxStubs && off = pspKmWptr then read pspKmRingWptr
            elif enableMailboxStubs && off = pspRingLo then read pspRingLoVal
            elif enableMailboxStubs && off = pspRingHi then read pspRingHiVal
            elif enableMailboxStubs && off = pspRingSize then read pspRingLen
            elif enableMailboxStubs && off = smuMsg then read smuLastMsg
            elif enableMailboxStubs && off = smuArg then read smuArgVal
            elif enableMailboxStubs && off = smuResp then read smuRespVal
            elif off = configMemsize then read (uint32 (vramSize >>> 20))
            elif off = asicStrap then
                observe "NBIO ASIC strap read"
                read (0x10000000u ||| (uint32 chip.AsicRevId <<< 24) ||| uint32 chip.DeviceId)
            elif isBiosScratch off then read biosScratch.[biosScratchIndex off]
            elif off = romIndex then read romCursor
            elif off = romData then read (readRom ())
            elif off = 0UL then read mmIndex
            elif off = 24UL then read mmIndexHi
            // A cold discrete device has gated HUBPs. Only DOMAINn_PG_STATUS
            // is accessible, not a firmware-programmed DCN3 plane.
            elif off >= mmio DCE 2 0x81 && off <= mmio DCE 2 0x95 &&
                 (off - mmio DCE 2 0x81) % 16UL = 0UL then read 0x90000000u
            elif off = fbTop then read (if vramSize = 0UL then 0u else uint32 ((vramSize - 1UL) >>> 24))
            elif off = fbBase || off = fbOffset then () // VRAM starts at GPU physical address zero.
            elif enableMailboxStubs && off = sdmaReg 0 Navi22Regs.SDMA0_STATUS_REG then
                let s = sdmaState.[0]
                let size = sdmaRbSize 0
                let idle = s.Ib.IsNone && not s.Blocked && (size < 64UL || s.Rptr % size = s.Wptr % size)
                read (if idle then 1u else 0u)
            elif enableMailboxStubs && off = sdmaReg 1 Navi22Regs.SDMA0_STATUS_REG then
                let s = sdmaState.[1]
                let size = sdmaRbSize 1
                let idle = s.Ib.IsNone && not s.Blocked && (size < 64UL || s.Rptr % size = s.Wptr % size)
                read (if idle then 1u else 0u)
            elif off = ihRings.[0].WptrReg then read (ihWptrRegOf ihRings.[0])
            elif off = ihRings.[1].WptrReg then read (ihWptrRegOf ihRings.[1])
            elif off = ihRings.[2].WptrReg then read (ihWptrRegOf ihRings.[2])
            elif off = cpRbRptrReg then read (uint32 cpRptr)
            elif off = grbmStatusReg || off = cpStatReg then read 0u
            elif isHqdReg off then
                let me, pipe, queue = mecSel ()
                let reg = hqdRegOf off
                let q = hqdOf me pipe queue
                if reg = Navi22Regs.CP_HQD_PQ_RPTR && hqdActive q then read (uint32 q.Rptr)
                else read q.Hqd.[hqdIdx reg]
            elif gfxRegs.TryGetValue(off, &v) then read v
            elif sdmaRegs.TryGetValue(off, &v) then read v
            elif ihRegs.TryGetValue(off, &v) then read v
            elif cpRegs.TryGetValue(off, &v) then read v
            elif nbioRegs.TryGetValue(off, &v) then read v
            elif off &&& 3UL = 0UL && off < uint64 chip.MmioBarSize && shRegs.TryGetValue(int (off >>> 2), &v) then read v
            elif off &&& 3UL = 0UL && off < uint64 chip.MmioBarSize && uconfigRegs.TryGetValue(int (off >>> 2), &v) then read v
            elif off &&& 3UL = 0UL && off < uint64 chip.MmioBarSize && configRegs.TryGetValue(int (off >>> 2), &v) then read v
            elif off &&& 3UL = 0UL && off < uint64 chip.MmioBarSize && contextRegs.TryGetValue(int (off >>> 2), &v) then read v
            elif off = 4UL && mmIndex &&& 0x80000000u <> 0u then
                let pos = (uint64 mmIndexHi <<< 31) ||| uint64 (mmIndex &&& 0x7fffffffu)
                match vram with
                | Some m when vramSize >= 4UL && pos <= vramSize - 4UL && m.ReadBytes(pos, buf, 0, 4) ->
                    if pos = tmr then observe "VRAM discovery header read"
                | _ -> report "VRAM indirect read out of range"
            else report ($"BAR{bar} read 0x{off:x}")
        else report ($"BAR{bar} read 0x{off:x}")
    member _.BarWrite(bar: int, off: uint64, buf: byte[], len: int) =
        if bar = 2 && enableMailboxStubs && (len = 4 || len = 8) && buf.Length >= len && off &&& 3UL = 0UL then
            let barSize = uint64 chip.DoorbellBarSize
            if uint64 len > barSize || off > barSize - uint64 len then
                report ($"BAR2 doorbell OOB write 0x{off:x} ({len} B)")
            else
            let dwIndex = uint32 (off >>> 2)
            let mutable matched = false
            // IH v5.0 RPTR doorbells for rings 0..2 (WDOORBELL32 in navi10_ih.c; accept 4- or 8-byte write).
            for ringIdx in 0 .. ihRings.Length - 1 do
                let ring = ihRings.[ringIdx]
                if not matched then
                    let ihDb = ihRegs.[ring.DbRptrReg]
                    if (ihDb &&& (1u <<< 28)) <> 0u && (ihDb &&& 0x03FFFFFFu) = dwIndex then
                        matched <- true
                        let newRptr = BitConverter.ToUInt32(buf, 0)
                        if (newRptr &&& 0x1Cu) <> 0u then
                            report ($"IH ring {ringIdx} unaligned rptr doorbell 0x{newRptr:x}")
                        ihRegs.[ring.RptrReg] <- newRptr
                        // RPTR_REARM (bit 21): re-raise vector 0 if unread entries remain.
                        if ihEnabledOf ring && (ihCntlOf ring &&& (1u <<< 21)) <> 0u && ihUnread ring newRptr then
                            host.RaiseVector 0
            // GFX10 CP ring 0 doorbell (WDOORBELL64 in gfx_v10_0.c).
            if not matched && len = 8 then
                let cpDb = cpRegs.[cpDbCntlReg]
                let cpDbOff = (cpDb >>> 2) &&& 0x03FFFFFFu
                if (cpDb &&& (1u <<< 30)) <> 0u && cpDbOff = dwIndex then
                    matched <- true
                    let wptr = BitConverter.ToUInt64(buf, 0)
                    cpWptr <- wptr
                    cpRegs.[cpRbWptrReg] <- uint32 wptr
                    cpRegs.[cpRbWptrHiReg] <- uint32 (wptr >>> 32)
                    runCp ()
            // SDMA v5.2 ring 0/1 doorbells.
            if not matched && len = 8 then
                for inst in 0 .. 1 do
                    let db = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_DOORBELL]
                    let dbOff = (sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET] >>> 2) &&& 0x3FFFFFFu
                    if not matched && db &&& (1u <<< 28) <> 0u && dbOff = dwIndex then
                        matched <- true
                        let wptr = BitConverter.ToUInt64(buf, 0)
                        sdmaState.[inst].Wptr <- wptr
                        sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR] <- uint32 wptr
                        sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR_HI] <- uint32 (wptr >>> 32)
                        runSdma inst
            // Active GFX10 MEC / KIQ HQD doorbells (WDOORBELL64 in gfx_v10_0.c).
            if not matched && len = 8 then
                let dbInt = int dwIndex
                let mutable target : Navi22HqdQueue option = None
                for q in hqdQueues.Values do
                    if target.IsNone && hqdActive q && hqdDoorbell q = dbInt then target <- Some q
                match target with
                | Some q ->
                    matched <- true
                    let wptr = BitConverter.ToUInt64(buf, 0)
                    setHqdWptr q wptr
                    if isKiq q then runMec () else runHqdQueue q
                | None when kiqPending () ->
                    matched <- true
                    hqdPostedDoorbells.[dbInt] <- BitConverter.ToUInt64(buf, 0)
                | None -> ()
            if not matched then report ($"BAR{bar} write 0x{off:x}")
        elif bar = 5 && len = 4 && buf.Length >= 4 then
            let value = BitConverter.ToUInt32(buf, 0)
            match off with
            | 0UL -> mmIndex <- value
            | 24UL -> mmIndexHi <- value
            | 4UL when mmIndex &&& 0x80000000u <> 0u ->
                let pos = (uint64 mmIndexHi <<< 31) ||| uint64 (mmIndex &&& 0x7fffffffu)
                match vram with
                | Some m when vramSize >= 4UL && pos <= vramSize - 4UL && m.WriteBytes(pos, buf, 0, 4) -> ()
                | _ -> report "VRAM indirect write out of range"
            | _ when isBiosScratch off -> biosScratch.[biosScratchIndex off] <- value
            | _ when off = romIndex ->
                romCursor <- value &&& 0xFFFFFCu
                romStreamFromZero <- romCursor = 0u
            | _ when off = discoveryReady || off = pspSignOfLife -> () // PSP-owned boot status.
            | _ when enableMailboxStubs && off = pspBlAddr -> pspFwAddr <- value
            | _ when enableMailboxStubs && off = pspBlCmd ->
                if value = Navi22Regs.PSP_BL_LOAD_SOSDRV then
                    pspSosAlive <- true
                    pspTosStatus <- 0x80000000u
                    pspBlStatus <- 0x80000000u
                elif value = Navi22Regs.PSP_BL_LOAD_SYSDRV ||
                     value = Navi22Regs.PSP_BL_LOAD_KEY_DATABASE ||
                     value = Navi22Regs.PSP_BL_LOAD_TOS_SPL_TABLE then
                    pspBlStatus <- 0x80000000u
                else
                    pspBlStatus <- 0x80000001u
            | _ when enableMailboxStubs && off = pspRingLo -> pspRingLoVal <- value
            | _ when enableMailboxStubs && off = pspRingHi -> pspRingHiVal <- value
            | _ when enableMailboxStubs && off = pspRingSize -> pspRingLen <- value
            | _ when enableMailboxStubs && off = pspTosCmd ->
                if not pspSosAlive then
                    pspTosStatus <- 0u
                elif value = Navi22Regs.PSP_CMD_INIT_GPCOM_RING then
                    pspRingBase <- uint64 pspRingLoVal ||| (uint64 pspRingHiVal <<< 32)
                    pspKmRingRptr <- 0u
                    pspRingActive <- pspRingLen >= 64u && (pspRingLen &&& 63u) = 0u
                    pspTosStatus <- 0x80000000u ||| value
                elif value = Navi22Regs.PSP_CMD_DESTROY_RINGS then
                    pspRingBase <- 0UL
                    pspRingLen <- 0u
                    pspRingActive <- false
                    pspKmRingRptr <- 0u
                    pspTosStatus <- 0x80000000u ||| value
                else
                    pspTosStatus <- 0x80000000u ||| (value &&& 0xFF0000u) ||| 1u
            | _ when enableMailboxStubs && off = pspKmWptr ->
                pspKmRingWptr <- value
                processPspRing value
            | _ when enableMailboxStubs && off = smuArg -> smuArgVal <- value
            | _ when enableMailboxStubs && off = smuResp -> smuRespVal <- value
            | _ when enableMailboxStubs && off = smuMsg ->
                let resp, ret = handleSmuMsg (value &&& 0xFFFFu) smuArgVal
                smuArgVal <- ret
                smuRespVal <- resp
            | _ when off = faultCntlReg ->
                if value &&& 1u <> 0u then
                    gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS] <- 0u
                    gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32] <- 0u
                    gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32] <- 0u
                    faultLatched <- false
                gfxRegs.[off] <- value
            | _ when off >= invReqStart && off < invReqEnd && off &&& 3UL = 0UL ->
                let eng = int ((off - invReqStart) >>> 2)
                gfxRegs.[off] <- value
                gfxRegs.[invAckStart + uint64 eng * 4UL] <- value &&& 0xFFFFu
            | _ when off = l2StatusReg || off = grbmStatusReg || off = cpStatReg -> ()
            | _ when gfxRegs.ContainsKey off -> gfxRegs.[off] <- value
            | _ when tryWriteNbioHdp off value -> ()
            | _ when ihRegs.ContainsKey off ->
                let mutable handled = false
                for ringIdx in 0 .. ihRings.Length - 1 do
                    let ring = ihRings.[ringIdx]
                    if not handled then
                        if off = ring.CntlReg then
                            handled <- true
                            if value &&& 0x80000000u <> 0u then
                                ring.Overflow <- false
                                ihRegs.[ring.WptrReg] <- ihWptrRegOf ring
                            ihRegs.[off] <- value
                        elif off = ring.WptrReg then
                            handled <- true
                            if (value &&& 0x1Cu) <> 0u then
                                report ($"IH ring {ringIdx} unaligned wptr write 0x{value:x}")
                            ring.Wptr <- value &&& 0x3FFE0u
                            ring.Overflow <- false
                            ihRegs.[off] <- ihWptrRegOf ring
                        elif off = ring.RptrReg then
                            handled <- true
                            if (value &&& 0x1Cu) <> 0u then
                                report ($"IH ring {ringIdx} unaligned rptr write 0x{value:x}")
                            ihRegs.[off] <- value
                            if ihEnabledOf ring && (ihCntlOf ring &&& (1u <<< 21)) <> 0u && ihUnread ring value then
                                host.RaiseVector 0
                if not handled then ihRegs.[off] <- value
            | _ when isHqdReg off ->
                let me, pipe, queue = mecSel ()
                let reg = hqdRegOf off
                let q = hqdOf me pipe queue
                q.Hqd.[hqdIdx reg] <- value
                if reg = Navi22Regs.CP_HQD_ACTIVE && value &&& 1u <> 0u then
                    q.Rptr <- uint64 q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_RPTR]
                    q.WptrPollAddr <- hqdMqdPollAddr q
                    q.LastPolledWptr <- 0UL
                    // Defer the initial poll to runHqdQueue so an unmapped poll address faults once, not twice.
                    q.PollForce <- q.WptrPollAddr <> 0UL
                    q.Wptr <- mcPair q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_WPTR_LO] q.Hqd.[hqdIdx Navi22Regs.CP_HQD_PQ_WPTR_HI]
                    q.AtomicReturn <- 0UL
                    q.MqdVmid <- 0
                    q.IbStack <- []
                    q.Blocked <- false
                    q.Faulted <- false
                    if enableMailboxStubs then
                        if isKiq q then runMec () else runHqdQueue q
                elif reg = Navi22Regs.CP_HQD_DEQUEUE_REQUEST && value &&& 7u <> 0u && hqdActive q then
                    unmapHqdQueue q
                elif reg = Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR || reg = Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI then
                    q.WptrPollAddr <- hqdMqdPollAddr q
                    q.LastPolledWptr <- 0UL
                    q.PollForce <- true
                elif reg = Navi22Regs.CP_HQD_PQ_RPTR then q.Rptr <- uint64 value
                elif reg = Navi22Regs.CP_HQD_PQ_WPTR_LO then q.Wptr <- (q.Wptr &&& 0xFFFFFFFF00000000UL) ||| uint64 value
                elif reg = Navi22Regs.CP_HQD_PQ_WPTR_HI then q.Wptr <- (q.Wptr &&& 0xFFFFFFFFUL) ||| (uint64 value <<< 32)
            | _ when cpRegs.ContainsKey off ->
                let prevVal = cpRegs.[off]
                cpRegs.[off] <- value
                if enableMailboxStubs then
                    if off = cpRbBaseReg then
                        cpRptr <- 0UL
                        cpLastPolledWptr <- 0UL
                        cpPollForce <- false
                        cpAtomicReturn <- 0UL
                        cpGfxPredicate <- true
                        cpFaulted <- false
                        cpBlocked <- false
                        cpIbStack <- []
                    elif off = cpRbWptrPollLoReg || off = cpRbWptrPollHiReg then
                        cpLastPolledWptr <- 0UL
                        cpPollForce <- true
                    elif off = cpRbWptrReg then
                        cpWptr <- (cpWptr &&& 0xFFFFFFFF00000000UL) ||| uint64 value
                        runCp ()
                    elif off = cpRbWptrHiReg then
                        cpWptr <- (cpWptr &&& 0xFFFFFFFFUL) ||| (uint64 value <<< 32)
                    elif off = cpMeCntlReg && (value &&& ((1u <<< 24) ||| (1u <<< 26) ||| (1u <<< 28))) = 0u then
                        runCp ()
                    elif off = cpMecCntlReg && (value &&& ((1u <<< 28) ||| (1u <<< 30))) <> ((1u <<< 28) ||| (1u <<< 30)) then
                        runMec ()
                    elif off = cpRbActiveReg && value &&& 1u <> 0u then
                        if prevVal &&& 1u = 0u then
                            cpLastPolledWptr <- 0UL
                            cpPollForce <- true
                        runCp ()
            | _ when sdmaRegs.ContainsKey off ->
                let prevVal = sdmaRegs.[off]
                sdmaRegs.[off] <- value
                if off = sdma0UcodeData then sdmaUcodeLoaded.[0] <- true
                elif off = sdma1UcodeData then sdmaUcodeLoaded.[1] <- true
                elif enableMailboxStubs then
                    for inst in 0 .. 1 do
                        let s = sdmaState.[inst]
                        if off = sdmaReg inst Navi22Regs.SDMA0_GFX_RB_BASE then
                            s.Rptr <- 0UL
                            s.LastPolledWptr <- 0UL
                            s.PollForce <- false
                            s.Ib <- None
                            s.Blocked <- false
                            s.Faulted <- false
                        elif off = sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO ||
                             off = sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI ||
                             off = sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL then
                            s.LastPolledWptr <- 0UL
                            s.PollForce <- true
                        elif off = sdmaReg inst Navi22Regs.SDMA0_GFX_RB_RPTR then
                            if sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE] &&& 1u <> 0u then
                                s.Rptr <- (s.Rptr &&& 0xFFFFFFFF00000000UL) ||| uint64 value
                        elif off = sdmaReg inst Navi22Regs.SDMA0_GFX_RB_RPTR_HI then
                            if sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE] &&& 1u <> 0u then
                                s.Rptr <- (s.Rptr &&& 0xFFFFFFFFUL) ||| (uint64 value <<< 32)
                        elif off = sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR then
                            s.Wptr <- (s.Wptr &&& 0xFFFFFFFF00000000UL) ||| uint64 value
                            if sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE] &&& 1u = 0u then
                                runSdma inst
                        elif off = sdmaReg inst Navi22Regs.SDMA0_GFX_RB_WPTR_HI then
                            s.Wptr <- (s.Wptr &&& 0xFFFFFFFFUL) ||| (uint64 value <<< 32)
                        elif off = sdmaReg inst Navi22Regs.SDMA0_F32_CNTL && value &&& 1u = 0u then
                            runSdma inst
                        elif off = sdmaReg inst Navi22Regs.SDMA0_GFX_RB_CNTL && value &&& 1u <> 0u then
                            if prevVal &&& 1u = 0u then
                                s.LastPolledWptr <- 0UL
                                s.PollForce <- true
                            runSdma inst
            | _ -> report ($"BAR{bar} write 0x{off:x}")
        else report ($"BAR{bar} write 0x{off:x}")

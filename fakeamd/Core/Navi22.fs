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
/// (mp_11_0_offset.h, gc_10_3_0_offset.h, smu_v11_0.h, smu_v11_0_7_ppsmc.h).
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
      mutable Ib: (uint32[] * int) option
      mutable Executed: int64
      mutable Traps: int64
      mutable Blocked: bool
      mutable Faulted: bool }

/// Public boot interfaces plus GFXHUB v2.1 / SDMA v5.2 / PSP v11 / SMU v11.
/// The default 3-arg constructor keeps MP0/MP1 and SDMA execution cold; opt-in
/// mailbox/engine mode (enableMailboxStubs = true) exercises PSP v11 GPCOM ring
/// execution, SMU v11 mailbox handshakes and the SDMA v5.2 packet/doorbell engine.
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
    let gfxRegs = Dictionary<uint64, uint32>()
    let sdmaRegs = Dictionary<uint64, uint32>()
    let sdmaUcodeLoaded = [| false; false |]
    let sdmaState =
        Array.init 2 (fun _ -> { Rptr = 0UL; Wptr = 0UL; Ib = None; Executed = 0L; Traps = 0L; Blocked = false; Faulted = false })
    let mutable faultLatched = false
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
        gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_CNTL] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXTS_DISABLE] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_TOP] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_BOT] <- 0xFFFFFFu
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_BASE] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_SYSTEM_APERTURE_LOW_ADDR] <- 0u
        gfxRegs.[gcReg Navi22Regs.GCMC_VM_SYSTEM_APERTURE_HIGH_ADDR] <- uint32 ((vramSize - 1UL) >>> 18)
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
    let latchGfxFault (vmid: int) (addr: uint64) (write: bool) =
        let stReg = gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS
        if faultLatched then
            gfxRegs.[stReg] <- gfxRegs.[stReg] ||| 1u
        else
            faultLatched <- true
            gfxRegs.[stReg] <- (uint32 vmid <<< 20) ||| (if write then 1u <<< 18 else 0u) ||| (1u <<< 8)
            gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32] <- uint32 (addr >>> 12)
            gfxRegs.[gcReg Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32] <- uint32 (addr >>> 44) &&& 0xFu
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
    let readLmemU64 (pos: uint64) =
        let tmp = Array.zeroCreate<byte> 8
        if readPhysBytes pos tmp 0 8 then Some (BinaryPrimitives.ReadUInt64LittleEndian(ReadOnlySpan(tmp)))
        else None
    let translateVmid0 (mcAddr: uint64) (write: bool) (latchFault: bool) : uint64 option =
        let fault () = if latchFault then latchGfxFault 0 mcAddr write
        let cntl = gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_CNTL]
        let gartStart =
            ((uint64 gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32] |||
              (uint64 gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32] <<< 32)) &&& 0xFFFFFFFFFUL) <<< 12
        let gartEnd =
            (((uint64 gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32] |||
               (uint64 gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32] <<< 32)) &&& 0xFFFFFFFFFUL) <<< 12) ||| 0xFFFUL
        let addrMask = 0x0000FFFFFFFFF000UL
        if cntl &&& 1u <> 0u && mcAddr >= gartStart && mcAddr <= gartEnd then
            let depth = int ((cntl >>> 1) &&& 3u)
            let blockSize = int ((cntl >>> 3) &&& 0xFu)
            let off = mcAddr - gartStart
            let root =
                (uint64 gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32] |||
                 (uint64 gfxRegs.[gcReg Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32] <<< 32)) &&& addrMask
            if depth = 0 then
                // Flat 1-level GART table (GCVM_CONTEXT0_CNTL.PAGE_TABLE_DEPTH = 0).
                let pteAddr = root + (off >>> 12) * 8UL
                match readLmemU64 pteAddr with
                | Some pte when pte &&& 1UL <> 0UL ->
                    Some ((pte &&& addrMask) ||| (off &&& 0xFFFUL))
                | _ ->
                    fault ()
                    None
            else
                // Multi-level walk (depth 1..3 => PDB(depth-1)..PDB0 -> PTB; depth=3 is 4-level).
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
                            fault ()
                            doneWalk <- true
                    else
                        let idx = (off >>> 12) &&& ((1UL <<< ptbBits) - 1UL)
                        match readLmemU64 (table + idx * 8UL) with
                        | Some pte when pte &&& 1UL <> 0UL ->
                            result <- Some ((pte &&& addrMask) ||| (off &&& 0xFFFUL))
                        | _ ->
                            fault ()
                        doneWalk <- true
                result
        elif mcAddr < vramSize then
            Some mcAddr
        else
            let agpBot = uint64 (gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_BOT] &&& 0xFFFFFFu) <<< 24
            let agpTop = (uint64 (gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_TOP] &&& 0xFFFFFFu) <<< 24) ||| 0xFFFFFFUL
            let agpBase = uint64 (gfxRegs.[gcReg Navi22Regs.GCMC_VM_AGP_BASE] &&& 0x3FFFFu) <<< 24
            if agpBot <= agpTop && mcAddr >= agpBot && mcAddr <= agpTop then
                Some (mcAddr - agpBot + agpBase)
            else
                fault ()
                None
    let readMcBytes (mcAddr: uint64) (dst: byte[]) (dstOff: int) (len: int) (latchFault: bool) =
        if len < 0 || dstOff < 0 || dstOff > dst.Length || len > dst.Length - dstOff then false
        else
            let mutable left = len
            let mutable cur = mcAddr
            let mutable off = dstOff
            let mutable ok = true
            while ok && left > 0 do
                let chunk = min left (4096 - int (cur &&& 0xFFFUL))
                match translateVmid0 cur false latchFault with
                | Some phys ->
                    if readPhysBytes phys dst off chunk then
                        cur <- cur + uint64 chunk
                        off <- off + chunk
                        left <- left - chunk
                    else
                        ok <- false
                | None -> ok <- false
            ok
    let writeMcBytes (mcAddr: uint64) (src: byte[]) (srcOff: int) (len: int) (latchFault: bool) =
        if len < 0 || srcOff < 0 || srcOff > src.Length || len > src.Length - srcOff then false
        else
            let mutable left = len
            let mutable cur = mcAddr
            let mutable off = srcOff
            let mutable ok = true
            while ok && left > 0 do
                let chunk = min left (4096 - int (cur &&& 0xFFFUL))
                match translateVmid0 cur true latchFault with
                | Some phys ->
                    if writePhysBytes phys src off chunk then
                        cur <- cur + uint64 chunk
                        off <- off + chunk
                        left <- left - chunk
                    else
                        ok <- false
                | None -> ok <- false
            ok
    let readMcU32 (mcAddr: uint64) (latchFault: bool) =
        let b = Array.zeroCreate<byte> 4
        if readMcBytes mcAddr b 0 4 latchFault then Some (BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan(b)))
        else None
    let writeMcU32 (mcAddr: uint64) (v: uint32) (latchFault: bool) =
        let b = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteUInt32LittleEndian(Span(b), v)
        writeMcBytes mcAddr b 0 4 latchFault
    let writeMcU64 (mcAddr: uint64) (v: uint64) (latchFault: bool) =
        let b = Array.zeroCreate<byte> 8
        BinaryPrimitives.WriteUInt64LittleEndian(Span(b), v)
        writeMcBytes mcAddr b 0 8 latchFault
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
        if bufSize < 960u then
            status <- Navi22Regs.PSP_GFX_STATUS_INVALID_PARAM
        else
            match id with
            | c when c = Navi22Regs.GFX_CMD_ID_SETUP_TMR ->
                let addr = mcPair (rd32le pspCmdBuf u) (rd32le pspCmdBuf (u + 4))
                let size = uint64 (rd32le pspCmdBuf (u + 8))
                if size < 4096UL || ((addr ||| size) &&& 0xFFFUL) <> 0UL then
                    status <- Navi22Regs.PSP_GFX_STATUS_INVALID_PARAM
                else
                    pspTmrMc <- addr
                    pspTmrSize <- size
                    pspTmrNext <- 0UL
            | c when c = Navi22Regs.GFX_CMD_ID_DESTROY_TMR ->
                pspTmrMc <- 0UL
                pspTmrSize <- 0UL
                pspTmrNext <- 0UL
            | c when c = Navi22Regs.GFX_CMD_ID_LOAD_IP_FW ->
                let src = mcPair (rd32le pspCmdBuf u) (rd32le pspCmdBuf (u + 4))
                let fwSize = rd32le pspCmdBuf (u + 8)
                let fwType = int (rd32le pspCmdBuf (u + 12))
                if pspTmrSize = 0UL || fwSize = 0u || uint64 fwSize > pspTmrSize - pspTmrNext then
                    status <- Navi22Regs.PSP_GFX_STATUS_NO_MEM
                else
                    let dst = pspTmrMc + pspTmrNext
                    let img = Array.zeroCreate<byte> (int fwSize)
                    if readMcBytes src img 0 img.Length false && writeMcBytes dst img 0 img.Length false then
                        let ver = if img.Length >= 4 then rd32le img 0 else 0u
                        pspLoadedFw.[fwType] <- { Type = fwType; Size = img.Length; TmrMc = dst; Version = ver }
                        if fwType = Navi22Regs.GFX_FW_TYPE_SDMA0 then sdmaUcodeLoaded.[0] <- true
                        elif fwType = Navi22Regs.GFX_FW_TYPE_SDMA1 then sdmaUcodeLoaded.[1] <- true
                        pspTmrNext <- (pspTmrNext + uint64 fwSize + 0xFFFUL) &&& ~~~0xFFFUL
                        fwLo <- uint32 dst
                        fwHi <- uint32 (dst >>> 32)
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
        if status <> Navi22Regs.PSP_GFX_STATUS_OK then pspCmdFailures <- pspCmdFailures + 1
        pspCommands <- pspCommands + 1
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
                    let frameAddr = pspRingBase + uint64 pspKmRingRptr * 4UL
                    if not (readMcBytes frameAddr pspFrameBuf 0 64 false) then
                        stop <- true
                    else
                        let cmdMc = mcPair (rd32le pspFrameBuf 0) (rd32le pspFrameBuf 4)
                        let fenceMc = mcPair (rd32le pspFrameBuf 12) (rd32le pspFrameBuf 16)
                        let fenceVal = rd32le pspFrameBuf 20
                        if not (readMcBytes cmdMc pspCmdBuf 0 1024 false) then
                            stop <- true
                        else
                            executePspCmd ()
                            // Response must be written before the fence (psp_v11_0 / amdgpu_psp.c).
                            writeMcBytes (cmdMc + 864UL) pspCmdBuf 864 96 false |> ignore
                            if fenceMc <> 0UL then writeMcU32 fenceMc fenceVal false |> ignore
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
    let reported = HashSet<string>()
    let bars =
        [ { Index = 2; Is64 = true; Prefetch = true; Io = false; Size = chip.DoorbellBarSize }
          { Index = 4; Is64 = false; Prefetch = false; Io = true; Size = 256L }
          { Index = 5; Is64 = false; Prefetch = false; Io = false; Size = chip.MmioBarSize } ]
    let report key =
        if reported.Add key then host.Log(2, "navi22 unsupported " + key)
    let observe key =
        if reported.Add key then host.Log(0, "navi22 " + key)
    let readRegByByteOff (off: uint64) =
        let mutable v = 0u
        if gfxRegs.TryGetValue(off, &v) then v
        elif sdmaRegs.TryGetValue(off, &v) then v
        else 0u
    let sdmaCopyBuf = Array.zeroCreate<byte> 4096
    let sdmaReg inst rel = gcReg (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let sdmaRbSize inst =
        let cntl = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_CNTL]
        4UL <<< int ((cntl >>> 1) &&& 0x1Fu)
    let sdmaWriteRptr inst =
        let s = sdmaState.[inst]
        sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_RPTR] <- uint32 s.Rptr
        sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_RPTR_HI] <- uint32 (s.Rptr >>> 32)
        let cntl = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_CNTL]
        if cntl &&& (1u <<< 12) <> 0u then
            let wbAddr =
                uint64 (sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_LO] &&& 0xFFFFFFFCu) |||
                (uint64 sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_HI] <<< 32)
            if wbAddr <> 0UL then writeMcU64 wbAddr s.Rptr true |> ignore
    let rec execSdmaPacket inst (inIb: bool) (buf: uint32[]) (p: int) (n: int) : int * bool * bool =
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
                let mutable left = count
                let mutable off = 0
                let mutable ok = true
                while ok && left > 0 do
                    let chunk = min sdmaCopyBuf.Length left
                    ok <-
                        readMcBytes (src + uint64 off) sdmaCopyBuf 0 chunk true &&
                        writeMcBytes (dst + uint64 off) sdmaCopyBuf 0 chunk true &&
                        (not broadcast || writeMcBytes (dst2 + uint64 off) sdmaCopyBuf 0 chunk true)
                    off <- off + chunk
                    left <- left - chunk
                k, false, not ok
        | 2u -> // SDMA_OP_WRITE (LINEAR)
            if n < 4 then 0, false, false
            else
                let count = int (dw 3 &&& 0xFFFFFu) + 1
                let k = 4 + count
                if k > n then 0, false, false
                else
                    let dst = mcPair (dw 1 &&& 0xFFFFFFFCu) (dw 2)
                    let b = Array.zeroCreate<byte> (count * 4)
                    Buffer.BlockCopy(buf, (p + 4) * 4, b, 0, b.Length)
                    let ok = writeMcBytes dst b 0 b.Length true
                    k, false, not ok
        | 4u -> // SDMA_OP_INDIRECT
            if n < 6 then 0, false, false
            elif inIb then
                report ($"SDMA{inst} nested INDIRECT packet")
                6, false, true
            else
                let ibEnabled = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_IB_CNTL] &&& 1u <> 0u
                let ibVmid = int ((h >>> 16) &&& 0xFu)
                let ibAddr = mcPair (dw 1 &&& 0xFFFFFFE0u) (dw 2)
                let ibSizeDw = int (dw 3 &&& 0xFFFFFu)
                if not ibEnabled then 6, false, false
                elif ibVmid <> 0 then
                    report ($"SDMA{inst} INDIRECT non-zero VMID {ibVmid}")
                    6, false, true
                elif ibSizeDw = 0 then 6, false, false
                else
                    let raw = Array.zeroCreate<byte> (ibSizeDw * 4)
                    if not (readMcBytes ibAddr raw 0 raw.Length true) then
                        6, false, true
                    else
                        let ibDws = Array.zeroCreate<uint32> ibSizeDw
                        Buffer.BlockCopy(raw, 0, ibDws, 0, raw.Length)
                        s.Ib <- Some (ibDws, 0)
                        6, false, false
        | 5u -> // SDMA_OP_FENCE
            if n < 4 then 0, false, false
            else
                let ok = writeMcU32 (mcPair (dw 1 &&& 0xFFFFFFFCu) (dw 2)) (dw 3) true
                4, false, not ok
        | 6u -> // SDMA_OP_TRAP
            if n < 2 then 0, false, false
            else
                if sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_CNTL] &&& 1u <> 0u then
                    s.Traps <- s.Traps + 1L
                    host.RaiseVector 0
                2, false, false
        | 8u -> // SDMA_OP_POLL_REGMEM
            if n < 6 then 0, false, false
            else
                let func = (h >>> 28) &&& 7u
                let memPoll = h &&& 0x80000000u <> 0u
                let refv, mask = dw 3, dw 4
                if memPoll then
                    match readMcU32 (mcPair (dw 1 &&& 0xFFFFFFFCu) (dw 2)) true with
                    | Some v -> if Cmp.test func (v &&& mask) (refv &&& mask) then 6, false, false else 0, true, false
                    | None -> 6, false, true
                else
                    let v = readRegByByteOff (uint64 (dw 1 &&& 0xFFFFFFFCu))
                    if Cmp.test func (v &&& mask) (refv &&& mask) then 6, false, false else 0, true, false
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
                else
                    for i in 0 .. min count sdmaCopyBuf.Length - 1 do
                        sdmaCopyBuf.[i] <- byte (data >>> (8 * (i &&& (size - 1))))
                    let mutable pos = 0
                    let mutable ok = true
                    while ok && pos < count do
                        let chunk = min sdmaCopyBuf.Length (count - pos)
                        ok <- writeMcBytes (dst + uint64 pos) sdmaCopyBuf 0 chunk true
                        pos <- pos + chunk
                    5, false, not ok
        | _ ->
            report ($"SDMA{inst} packet 0x{h:x8}")
            1, false, true
    let runSdmaIb (inst: int) =
        let s = sdmaState.[inst]
        match s.Ib with
        | None -> false, false
        | Some (ibDws, startIp) ->
            let mutable ip = startIp
            let mutable ibBlocked = false
            let mutable ibFaulted = false
            let mutable steps = 0
            while not ibBlocked && not ibFaulted && ip < ibDws.Length && steps < 4096 do
                steps <- steps + 1
                let consumed, b, f = execSdmaPacket inst true ibDws ip (ibDws.Length - ip)
                if consumed = 0 then
                    if b then ibBlocked <- true else ip <- ibDws.Length
                else
                    ip <- ip + consumed
                    s.Executed <- s.Executed + 1L
                    if f then ibFaulted <- true
            if ibBlocked then s.Ib <- Some (ibDws, ip) else s.Ib <- None
            ibBlocked, ibFaulted
    let runSdma (inst: int) =
        if enableMailboxStubs && inst >= 0 && inst < 2 then
            let s = sdmaState.[inst]
            let cntl = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_CNTL]
            let rbEnabled = cntl &&& 1u <> 0u
            let halted = sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_F32_CNTL] &&& 1u <> 0u
            let rbVmid = int ((cntl >>> 24) &&& 0xFu)
            let rbSize = sdmaRbSize inst
            if rbEnabled && not halted && rbSize >= 64UL then
                if not sdmaUcodeLoaded.[inst] then
                    report ($"SDMA{inst} ring kicked without firmware")
                elif rbVmid <> 0 then
                    report ($"SDMA{inst} non-zero RB_VMID {rbVmid}")
                    s.Faulted <- true
                else
                    let ibBlocked, ibFaulted = runSdmaIb inst
                    if ibBlocked || ibFaulted then
                        s.Blocked <- ibBlocked
                        s.Faulted <- ibFaulted
                    else
                        let rMod = s.Rptr % rbSize
                        let wMod = s.Wptr % rbSize
                        let availBytes = (wMod + rbSize - rMod) % rbSize
                        let availDw = int (availBytes / 4UL)
                        if availDw > 0 then
                            let rbBase =
                                (uint64 sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_BASE] <<< 8) |||
                                (uint64 sdmaRegs.[sdmaReg inst Navi22Regs.SDMA0_GFX_RB_BASE_HI] <<< 40)
                            let raw = Array.zeroCreate<byte> (availDw * 4)
                            let firstDw = min availDw (int ((rbSize - rMod) / 4UL))
                            let ok =
                                readMcBytes (rbBase + rMod) raw 0 (firstDw * 4) true &&
                                (availDw <= firstDw || readMcBytes rbBase raw (firstDw * 4) ((availDw - firstDw) * 4) true)
                            if not ok then
                                s.Faulted <- true
                            else
                                let dws = Array.zeroCreate<uint32> availDw
                                Buffer.BlockCopy(raw, 0, dws, 0, raw.Length)
                                let mutable p = 0
                                let mutable blocked = false
                                let mutable faulted = false
                                let mutable steps = 0
                                while not blocked && not faulted && p < dws.Length && steps < 4096 do
                                    steps <- steps + 1
                                    let consumed, b, f = execSdmaPacket inst false dws p (dws.Length - p)
                                    if consumed = 0 then
                                        if b then blocked <- true else p <- dws.Length
                                    else
                                        p <- p + consumed
                                        s.Executed <- s.Executed + 1L
                                        if f then faulted <- true
                                        elif s.Ib.IsSome then
                                            let ibB, ibF = runSdmaIb inst
                                            if ibB then blocked <- true
                                            if ibF then faulted <- true
                                s.Blocked <- blocked
                                s.Faulted <- faulted
                                s.Rptr <- (rMod + uint64 (p * 4)) % rbSize
                                sdmaWriteRptr inst
                        else
                            s.Blocked <- false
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
    let l2StatusReg = gcReg Navi22Regs.GCVM_L2_STATUS
    let sdma0UcodeData = gcReg1 Navi22Regs.SDMA0_UCODE_DATA
    let sdma1UcodeData = gcReg1 Navi22Regs.SDMA1_UCODE_DATA
    do
        pci.Reset()
        initGfxRegs ()
        initSdmaRegs ()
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
    /// Poll SDMA v5.2 instance again (e.g., after a POLL_REGMEM condition changes).
    member _.PollSdma(inst: int) = runSdma inst
    /// Translate an MC address in VMID 0 using GFXHUB v2.1 FB/AGP apertures,
    /// flat GART (PAGE_TABLE_DEPTH = 0), or multi-level (up to 4-level) walk.
    member _.TranslateVmid0(mcAddr: uint64) : uint64 option =
        translateVmid0 mcAddr false true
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
            "navi22: VRAM discovery, SMUIO ROM, GFXHUB v2.1, PSP v11 GPCOM ring, SMU v11 mailbox, SDMA v5.2 packet/doorbell engine"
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
        initMailboxStubs ()
        publish ()
    member _.ConfigRead(off, len) = pci.Read(off, len)
    member _.ConfigWrite(off, len, value) = pci.Write(off, len, value)
    member _.BarRead(bar: int, off: uint64, buf: byte[], len: int) =
        Array.Clear(buf, 0, len)
        if bar = 5 && len = 4 then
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
            elif off = fbTop then read (uint32 ((vramSize - 1UL) >>> 24))
            elif off = fbBase || off = fbOffset then () // VRAM starts at GPU physical address zero.
            elif enableMailboxStubs && off = sdmaReg 0 Navi22Regs.SDMA0_STATUS_REG then
                let s = sdmaState.[0]
                let idle = s.Ib.IsNone && not s.Blocked && s.Rptr = (s.Wptr % max 4UL (sdmaRbSize 0))
                read (if idle then 1u else 0u)
            elif enableMailboxStubs && off = sdmaReg 1 Navi22Regs.SDMA0_STATUS_REG then
                let s = sdmaState.[1]
                let idle = s.Ib.IsNone && not s.Blocked && s.Rptr = (s.Wptr % max 4UL (sdmaRbSize 1))
                read (if idle then 1u else 0u)
            elif gfxRegs.TryGetValue(off, &v) then read v
            elif sdmaRegs.TryGetValue(off, &v) then read v
            elif off = 4UL && mmIndex &&& 0x80000000u <> 0u then
                let pos = (uint64 mmIndexHi <<< 31) ||| uint64 (mmIndex &&& 0x7fffffffu)
                match vram with
                | Some m when pos <= vramSize - 4UL && m.ReadBytes(pos, buf, 0, 4) ->
                    if pos = tmr then observe "VRAM discovery header read"
                | _ -> report "VRAM indirect read out of range"
            else report ($"BAR{bar} read 0x{off:x}")
        else report ($"BAR{bar} read 0x{off:x}")
    member _.BarWrite(bar: int, off: uint64, buf: byte[], len: int) =
        if bar = 2 && enableMailboxStubs && len = 8 && off &&& 3UL = 0UL then
            let dwIndex = uint32 (off >>> 2)
            let mutable matched = false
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
            if not matched then report ($"BAR{bar} write 0x{off:x}")
        elif bar = 5 && len = 4 then
            let value = BitConverter.ToUInt32(buf, 0)
            match off with
            | 0UL -> mmIndex <- value
            | 24UL -> mmIndexHi <- value
            | 4UL when mmIndex &&& 0x80000000u <> 0u ->
                let pos = (uint64 mmIndexHi <<< 31) ||| uint64 (mmIndex &&& 0x7fffffffu)
                match vram with
                | Some m when pos <= vramSize - 4UL && m.WriteBytes(pos, buf, 0, 4) -> ()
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
                    pspRingActive <- false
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
            | _ when off = l2StatusReg -> ()
            | _ when gfxRegs.ContainsKey off -> gfxRegs.[off] <- value
            | _ when sdmaRegs.ContainsKey off ->
                sdmaRegs.[off] <- value
                if off = sdma0UcodeData then sdmaUcodeLoaded.[0] <- true
                elif off = sdma1UcodeData then sdmaUcodeLoaded.[1] <- true
                elif enableMailboxStubs then
                    for inst in 0 .. 1 do
                        let s = sdmaState.[inst]
                        if off = sdmaReg inst Navi22Regs.SDMA0_GFX_RB_BASE then
                            s.Rptr <- 0UL
                            s.Ib <- None
                            s.Blocked <- false
                            s.Faulted <- false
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
                            runSdma inst
            | _ -> report ($"BAR{bar} write 0x{off:x}")
        else report ($"BAR{bar} write 0x{off:x}")

namespace FakeAmdGcn3

open System
open System.Collections.Generic
open Gpu.AmdGcn3
open Gpu.AmdEmu

/// Host DMA & interrupt callbacks provided by the test harness or NativeAOT QEMU bridge.
type ITongaHostDma =
    abstract ReadPhys: uint64 * byte[] * int * int -> bool
    abstract WritePhys: uint64 * byte[] * int * int -> bool
    abstract RaiseIrq: bool -> unit

/// PCI configuration space for AMD Radeon R9 M395X (1002:6938, gfx802 Tonga, iMac17,1)
/// or any configured Tonga/Polaris VI GPU.
type TongaPciConfig(deviceId: uint16, subsysVendor: uint16, subsysId: uint16) =
    let regs = Array.zeroCreate<byte> 4096
    let mutable bar0Size = 0x10000000UL // 256 MiB BAR0 CPU-visible VRAM aperture
    let mutable bar2Size = 0x00200000UL //   2 MiB BAR2 Doorbell aperture
    let mutable bar5Size = 0x00040000UL // 256 KiB BAR5 MMIO register aperture

    let wr16 (off: int) (v: uint16) =
        regs.[off] <- byte (v &&& 0xFFus)
        regs.[off + 1] <- byte (v >>> 8)

    let wr32 (off: int) (v: uint32) =
        regs.[off] <- byte (v &&& 0xFFu)
        regs.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
        regs.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
        regs.[off + 3] <- byte (v >>> 24)

    member _.Reset() =
        Array.Clear(regs, 0, regs.Length)
        wr16 0x00 0x1002us           // Vendor: AMD/ATI
        wr16 0x02 deviceId           // Device: 0x6938 (R9 M395X Tonga XT)
        wr16 0x04 0x0007us           // Command: IO | MEM | BusMaster
        wr16 0x06 0x0010us           // Status: Capabilities list
        wr32 0x08 0x030000F1u        // Class: VGA compatible controller (0x030000), rev 0xF1
        regs.[0x0E] <- 0x80uy        // Multi-function header (display + HDA audio)
        wr16 0x2C subsysVendor       // Apple Inc. (0x106B) on iMac17,1
        wr16 0x2E subsysId           // iMac17,1 Radeon R9 M395X SSID
        regs.[0x34] <- 0x48uy        // Capabilities pointer -> PM at 0x48
        regs.[0x3C] <- 0x0Buy        // Interrupt line
        regs.[0x3D] <- 0x01uy        // Interrupt pin: INTA#
        // Power Management capability at 0x48 -> next 0x50
        regs.[0x48] <- 0x01uy
        regs.[0x49] <- 0x50uy
        wr16 0x4A 0x0603us
        // PCI Express capability at 0x50 -> next 0xA0
        regs.[0x50] <- 0x10uy
        regs.[0x51] <- 0xA0uy
        wr16 0x52 0x0002us
        wr32 0x5C 0x00033C03u        // Link cap: Gen3 x16
        wr16 0x62 0x1103us           // Link status: Gen3 x16
        // MSI capability at 0xA0 -> end
        regs.[0xA0] <- 0x05uy
        regs.[0xA1] <- 0x00uy
        wr16 0xA2 0x0080us           // 64-bit address capable

    member _.VendorId = 0x1002us
    member _.DeviceId = deviceId
    member _.SubsystemVendor = subsysVendor
    member _.SubsystemId = subsysId
    member _.ClassCode = 0x030000u
    member _.Bar0Size = bar0Size
    member _.Bar2Size = bar2Size
    member _.Bar5Size = bar5Size

    member _.Read(off: int, len: int) : uint32 =
        if off < 0 || len <= 0 || off + len > regs.Length then 0xFFFFFFFFu
        else
            let mutable v = 0u
            for i = 0 to len - 1 do
                v <- v ||| (uint32 regs.[off + i] <<< (i * 8))
            v

    member _.Write(off: int, len: int, v: uint32) =
        if off >= 0 && len > 0 && off + len <= regs.Length then
            for i = 0 to len - 1 do
                let o = off + i
                // Preserve read-only ID & class registers
                if o >= 0x04 && o <> 0x08 && o <> 0x09 && o <> 0x0A && o <> 0x0B then
                    regs.[o] <- byte ((v >>> (i * 8)) &&& 0xFFu)

/// Sparse page-backed 4 GiB VRAM store (commits 64 KiB host chunks on demand).
type SparseVram(totalBytes: uint64) =
    let chunkShift = 16 // 64 KiB chunks
    let chunkSize = 1 <<< chunkShift
    let chunks = Dictionary<uint64, byte[]>()

    let getChunk (idx: uint64) (create: bool) : byte[] option =
        match chunks.TryGetValue(idx) with
        | true, arr -> Some arr
        | false, _ ->
            if create then
                let arr = Array.zeroCreate<byte> chunkSize
                chunks.[idx] <- arr
                Some arr
            else None

    member _.TotalBytes = totalBytes
    member _.CommittedBytes = uint64 chunks.Count * uint64 chunkSize
    member _.Clear() = chunks.Clear()

    member _.Read(offset: uint64, dst: byte[], dstOff: int, len: int) : bool =
        if len < 0 || dstOff < 0 || dstOff + len > dst.Length || offset + uint64 len > totalBytes then false
        else
            let mutable done_ = 0
            while done_ < len do
                let cur = offset + uint64 done_
                let cidx = cur >>> chunkShift
                let coff = int (cur &&& uint64 (chunkSize - 1))
                let take = min (len - done_) (chunkSize - coff)
                match getChunk cidx false with
                | Some arr -> Buffer.BlockCopy(arr, coff, dst, dstOff + done_, take)
                | None -> Array.Clear(dst, dstOff + done_, take)
                done_ <- done_ + take
            true

    member _.Write(offset: uint64, src: byte[], srcOff: int, len: int) : bool =
        if len < 0 || srcOff < 0 || srcOff + len > src.Length || offset + uint64 len > totalBytes then false
        else
            let mutable done_ = 0
            while done_ < len do
                let cur = offset + uint64 done_
                let cidx = cur >>> chunkShift
                let coff = int (cur &&& uint64 (chunkSize - 1))
                let take = min (len - done_) (chunkSize - coff)
                let arr = (getChunk cidx true).Value
                Buffer.BlockCopy(src, srcOff + done_, arr, coff, take)
                done_ <- done_ + take
            true

    member this.ReadU32(offset: uint64) : uint32 =
        let b = Array.zeroCreate<byte> 4
        if this.Read(offset, b, 0, 4) then
            uint32 b.[0] ||| (uint32 b.[1] <<< 8) ||| (uint32 b.[2] <<< 16) ||| (uint32 b.[3] <<< 24)
        else 0u

    member this.WriteU32(offset: uint64, v: uint32) : bool =
        let b = [| byte (v &&& 0xFFu); byte ((v >>> 8) &&& 0xFFu); byte ((v >>> 16) &&& 0xFFu); byte (v >>> 24) |]
        this.Write(offset, b, 0, 4)

    member this.ReadU64(offset: uint64) : uint64 =
        uint64 (this.ReadU32 offset) ||| (uint64 (this.ReadU32 (offset + 4UL)) <<< 32)

/// Pure-F# executable hardware model of AMD Radeon R9 M395X (1002:6938, gfx802 Tonga, 4 GiB VRAM)
/// and Polaris (gfx803): BAR0/BAR2/BAR5, AtomBIOS ROM, GMC v8.0 GART/VM, SDMA v3.0 packet
/// executor, GFX v8.0 PM4 + Compute MEC ring executor running Gpu.AmdGcn3 / Gpu.AmdEmu kernels
/// directly on guest VRAM/GART buffers, and DCE v10.0 5K (5120x2880) GOP scanout + page-flip.
type TongaDevice(dma: ITongaHostDma, ?deviceId: uint16, ?vramMiB: uint32, ?gopWidth: int, ?gopHeight: int) =
    let devId = defaultArg deviceId 0x6938us
    let vramMb = defaultArg vramMiB 4096u
    let vramTotalBytes = uint64 vramMb * 1048576UL
    let initW = defaultArg gopWidth 5120
    let initH = defaultArg gopHeight 2880

    let pci = TongaPciConfig(devId, 0x106Bus, 0x0152us)
    let vram = SparseVram(vramTotalBytes)
    let regs = Dictionary<uint32, uint32>()
    let smcRegs = Dictionary<uint32, uint32>()
    let pcieRegs = Dictionary<uint32, uint32>()
    let rom = Array.zeroCreate<byte> 65536

    // SH compute register state (indexed by SH offset relative to 0x2C00)
    let shRegs = Dictionary<uint32, uint32>()

    // Metrics & oracle assertions
    let mutable tlbFlushCount = 0
    let mutable sdmaPacketsExecuted = 0
    let mutable sdmaBytesCopied = 0UL
    let mutable gfxPacketsExecuted = 0
    let mutable mecPacketsExecuted = 0
    let mutable computeDispatches = 0
    let mutable executedWaves = 0
    let mutable lastComputeError : string option = None
    let mutable pageFlipCount = 0
    let mutable timingRegWrites = 0
    let mutable activeScanoutMc = 0x00100000UL
    let mutable gopFrameCount = 1u
    let mutable dmaErrors = 0

    // Register offsets (byte offsets = Linux VI dword * 4)
    let REG_MM_INDEX                    = 0x0000u
    let REG_MM_DATA                     = 0x0004u
    let REG_MM_INDEX_HI                 = 0x0018u
    let REG_PCIE_INDEX                  = 0x0030u
    let REG_PCIE_DATA                   = 0x0034u
    let REG_ROM_INDEX                   = 0x00A8u
    let REG_ROM_DATA                    = 0x00ACu
    let REG_SMC_IND_INDEX_0             = 0x0200u
    let REG_SMC_IND_DATA_0              = 0x0204u
    let REG_VM_L2_CNTL                  = 0x1400u
    let REG_VM_L2_CNTL2                 = 0x1404u
    let REG_VM_CONTEXT0_CNTL            = 0x1410u
    let REG_VM_INVALIDATE_REQUEST       = 0x1478u
    let REG_VM_INVALIDATE_RESPONSE      = 0x147Cu
    let REG_VM_CONTEXT0_PT_BASE_ADDR    = 0x153Cu
    let REG_VM_CONTEXT0_PT_START_ADDR   = 0x155Cu
    let REG_VM_CONTEXT0_PT_END_ADDR     = 0x157Cu
    let REG_BIOS_SCRATCH_7              = 0x173Cu
    let REG_MC_VM_FB_LOCATION           = 0x2024u
    let REG_CONFIG_MEMSIZE              = 0x5428u
    let REG_CONFIG_APER_SIZE            = 0x5430u
    let REG_BIF_FB_EN                   = 0x5490u
    let REG_BIF_DOORBELL_APER_EN        = 0x54ACu
    let REG_CC_DRM_ID_STRAPS            = 0x5564u

    // DCE 10.0 CRTC 0..5 registers
    let REG_GRPH_ENABLE                 = 0x6800u
    let REG_GRPH_CONTROL                = 0x6804u
    let REG_GRPH_PRIMARY_SURF_LO        = 0x6810u
    let REG_GRPH_PITCH                  = 0x6818u
    let REG_GRPH_PRIMARY_SURF_HI        = 0x681Cu
    let REG_GRPH_X_START                = 0x682Cu
    let REG_GRPH_Y_START                = 0x6830u
    let REG_GRPH_X_END                  = 0x6834u
    let REG_GRPH_Y_END                  = 0x6838u
    let REG_GRPH_UPDATE                 = 0x6844u
    let REG_VIEWPORT_SIZE               = 0x6B5Cu
    let REG_CRTC_V_BLANK_START_END      = 0x6E34u
    let REG_CRTC_CONTROL                = 0x6E70u
    let REG_CRTC_STATUS_FRAME_COUNT     = 0x6EA4u

    // GFX 8.0 & MEC registers
    let REG_GRBM_STATUS                 = 0x8010u
    let REG_CP_MEC_CNTL                 = 0x8354u
    let REG_CP_ME_CNTL                  = 0x86D8u
    let REG_CP_RB0_RPTR                 = 0x8700u
    let REG_CP_RB0_BASE                 = 0xC100u
    let REG_CP_RB0_CNTL                 = 0xC104u
    let REG_CP_RB0_RPTR_ADDR            = 0xC10Cu
    let REG_CP_RB0_RPTR_ADDR_HI         = 0xC110u
    let REG_CP_RB0_WPTR                 = 0xC150u
    let REG_CP_RB0_BASE_HI              = 0xC2C4u
    let REG_CP_HQD_ACTIVE               = 0xC91Cu
    let REG_CP_HQD_PQ_BASE              = 0xC934u
    let REG_CP_HQD_PQ_BASE_HI           = 0xC938u
    let REG_CP_HQD_PQ_RPTR              = 0xC93Cu
    let REG_CP_HQD_PQ_RPTR_REPORT_LO    = 0xC940u
    let REG_CP_HQD_PQ_RPTR_REPORT_HI    = 0xC944u
    let REG_CP_HQD_PQ_WPTR              = 0xC950u
    let REG_CP_HQD_PQ_CONTROL           = 0xC954u
    let REG_SCRATCH_REG0                = 0x30400u

    // SDMA 3.0 registers
    let REG_SDMA0_F32_CNTL              = 0xD020u
    let REG_SDMA0_STATUS_REG            = 0xD034u
    let REG_SDMA0_GFX_RB_CNTL           = 0xD200u
    let REG_SDMA0_GFX_RB_BASE           = 0xD204u
    let REG_SDMA0_GFX_RB_BASE_HI        = 0xD208u
    let REG_SDMA0_GFX_RB_RPTR           = 0xD20Cu
    let REG_SDMA0_GFX_RB_WPTR           = 0xD210u
    let REG_SDMA0_GFX_RB_RPTR_ADDR_HI   = 0xD220u
    let REG_SDMA0_GFX_RB_RPTR_ADDR_LO   = 0xD224u
    let REG_SDMA0_GFX_DOORBELL          = 0xD248u

    let SDMA0_DOORBELL_BYTE_OFF         = 0x1E0u * 4u
    let MEC_DOORBELL_BYTE_OFF           = 0x100u * 4u

    let getReg (off: uint32) : uint32 =
        match regs.TryGetValue(off) with
        | true, v -> v
        | false, _ -> 0u

    let setReg (off: uint32) (v: uint32) =
        regs.[off] <- v

    let getSh (off: uint32) : uint32 =
        match shRegs.TryGetValue(off) with
        | true, v -> v
        | false, _ -> 0u

    let buildAtomBiosRom () =
        Array.Clear(rom, 0, rom.Length)
        let wr16 (o: int) (v: uint16) =
            rom.[o] <- byte (v &&& 0xFFus)
            rom.[o + 1] <- byte (v >>> 8)
        let wr32 (o: int) (v: uint32) =
            rom.[o] <- byte (v &&& 0xFFu)
            rom.[o + 1] <- byte ((v >>> 8) &&& 0xFFu)
            rom.[o + 2] <- byte ((v >>> 16) &&& 0xFFu)
            rom.[o + 3] <- byte (v >>> 24)
        // Standard PCI Expansion ROM header
        wr16 0x00 0xAA55us
        rom.[0x02] <- 128uy // 128 * 512 = 65536 bytes
        wr16 0x18 0x0080us  // PCIR pointer
        wr16 0x48 0x0100us  // AtomBIOS ROM header offset
        // PCIR table at 0x80
        wr32 0x80 0x52494350u // "PCIR"
        wr16 0x84 0x1002us
        wr16 0x86 devId
        wr16 0x8A 0x0018us
        rom.[0x8E] <- 0x03uy // VGA class
        wr16 0x90 128us
        rom.[0x95] <- 0x80uy // Last image
        // ATOM ROM header v1.1 at 0x100
        wr16 0x100 0x0024us  // Structure size = 36
        rom.[0x102] <- 1uy   // FormatRev = 1
        rom.[0x103] <- 1uy   // ContentRev = 1
        wr32 0x104 0x4D4F5441u // "ATOM"
        wr16 0x118 0x106Bus  // SubsystemVendorId (Apple)
        wr16 0x11A 0x0152us  // SubsystemId (iMac17,1)
        wr16 0x11E 0x0200us  // MasterCommandTableOffset
        wr16 0x120 0x0300us  // MasterDataTableOffset

    // ---- GMC v8.0 MC Address Translation (VRAM + VM Context 0 GART) --------

    let fbBaseMc () : uint64 = uint64 (getReg REG_MC_VM_FB_LOCATION &&& 0xFFFFu) <<< 24
    let fbTopMc () : uint64 = ((uint64 ((getReg REG_MC_VM_FB_LOCATION >>> 16) &&& 0xFFFFu) + 1UL) <<< 24) - 1UL

    let translateGartPage (mc: uint64) : (uint64 * bool) option =
        if (getReg REG_VM_CONTEXT0_CNTL &&& 1u) = 0u then None
        else
            let startMc = uint64 (getReg REG_VM_CONTEXT0_PT_START_ADDR) <<< 12
            let endMc = ((uint64 (getReg REG_VM_CONTEXT0_PT_END_ADDR) + 1UL) <<< 12)
            if mc < startMc || mc >= endMc then None
            else
                let ptBaseMc = uint64 (getReg REG_VM_CONTEXT0_PT_BASE_ADDR) <<< 12
                let fbBase = fbBaseMc ()
                if ptBaseMc < fbBase then None
                else
                    let pageIdx = (mc - startMc) >>> 12
                    let pte = vram.ReadU64 ((ptBaseMc - fbBase) + pageIdx * 8UL)
                    if (pte &&& 1UL) = 0UL then None
                    else
                        let isSystem = (pte &&& 2UL) <> 0UL
                        let physBase = pte &&& 0x000000FFFFFFF000UL
                        Some (physBase + (mc &&& 0xFFFUL), isSystem)

    let mcRead (mc: uint64) (dst: byte[]) (dstOff: int) (len: int) : bool =
        let fbBase = fbBaseMc ()
        let fbTop = fbTopMc ()
        if mc >= fbBase && mc + uint64 len - 1UL <= fbTop then
            vram.Read(mc - fbBase, dst, dstOff, len)
        else
            let mutable done_ = 0
            let mutable ok = true
            while ok && done_ < len do
                let cur = mc + uint64 done_
                let take = min (len - done_) (4096 - int (cur &&& 0xFFFUL))
                match translateGartPage cur with
                | Some (pa, true) ->
                    if not (dma.ReadPhys(pa, dst, dstOff + done_, take)) then
                        dmaErrors <- dmaErrors + 1
                        ok <- false
                | Some (pa, false) ->
                    ok <- vram.Read(pa, dst, dstOff + done_, take)
                | None ->
                    dmaErrors <- dmaErrors + 1
                    ok <- false
                done_ <- done_ + take
            ok

    let mcWrite (mc: uint64) (src: byte[]) (srcOff: int) (len: int) : bool =
        let fbBase = fbBaseMc ()
        let fbTop = fbTopMc ()
        if mc >= fbBase && mc + uint64 len - 1UL <= fbTop then
            vram.Write(mc - fbBase, src, srcOff, len)
        else
            let mutable done_ = 0
            let mutable ok = true
            while ok && done_ < len do
                let cur = mc + uint64 done_
                let take = min (len - done_) (4096 - int (cur &&& 0xFFFUL))
                match translateGartPage cur with
                | Some (pa, true) ->
                    if not (dma.WritePhys(pa, src, srcOff + done_, take)) then
                        dmaErrors <- dmaErrors + 1
                        ok <- false
                | Some (pa, false) ->
                    ok <- vram.Write(pa, src, srcOff + done_, take)
                | None ->
                    dmaErrors <- dmaErrors + 1
                    ok <- false
                done_ <- done_ + take
            ok

    let mcReadU32 (mc: uint64) : uint32 =
        let b = Array.zeroCreate<byte> 4
        if mcRead mc b 0 4 then
            uint32 b.[0] ||| (uint32 b.[1] <<< 8) ||| (uint32 b.[2] <<< 16) ||| (uint32 b.[3] <<< 24)
        else 0u

    let mcWriteU32 (mc: uint64) (v: uint32) : bool =
        let b = [| byte (v &&& 0xFFu); byte ((v >>> 8) &&& 0xFFu); byte ((v >>> 16) &&& 0xFFu); byte (v >>> 24) |]
        mcWrite mc b 0 4

    // ---- SDMA v3.0 Packet Executor -----------------------------------------

    let rec executeSdmaStream (fetchDw: unit -> uint32) (hasMore: unit -> bool) =
        let mutable guard = 0
        while hasMore () && guard < 4096 do
            guard <- guard + 1
            let hdr = fetchDw ()
            let op = hdr &&& 0xFFu
            sdmaPacketsExecuted <- sdmaPacketsExecuted + 1
            match op with
            | 0u -> () // SDMA_OPCODE_NOP
            | 1u -> // SDMA_OPCODE_COPY (linear, sub-op 0)
                let count = fetchDw () &&& 0x001FFFFFu
                let _sw = fetchDw ()
                let srcLo = fetchDw ()
                let srcHi = fetchDw ()
                let dstLo = fetchDw ()
                let dstHi = fetchDw ()
                let srcMc = (uint64 srcHi <<< 32) ||| uint64 srcLo
                let dstMc = (uint64 dstHi <<< 32) ||| uint64 dstLo
                if count > 0u then
                    let tmp = Array.zeroCreate<byte> (int count)
                    if mcRead srcMc tmp 0 (int count) && mcWrite dstMc tmp 0 (int count) then
                        sdmaBytesCopied <- sdmaBytesCopied + uint64 count
            | 2u -> // SDMA_OPCODE_WRITE (linear)
                let dstLo = fetchDw ()
                let dstHi = fetchDw ()
                let countDw = int (fetchDw () &&& 0xFFFFFu)
                let dstMc = (uint64 dstHi <<< 32) ||| uint64 dstLo
                for i = 0 to countDw - 1 do
                    mcWriteU32 (dstMc + uint64 i * 4UL) (fetchDw ()) |> ignore
            | 4u -> // SDMA_OPCODE_INDIRECT_BUFFER
                let ibLo = fetchDw ()
                let ibHi = fetchDw ()
                let ibSizeDw = int (fetchDw () &&& 0xFFFFFu)
                let _csaLo = fetchDw ()
                let _csaHi = fetchDw ()
                let ibMc = (uint64 ibHi <<< 32) ||| uint64 ibLo
                let mutable idx = 0
                executeSdmaStream
                    (fun () ->
                        let w = mcReadU32 (ibMc + uint64 idx * 4UL)
                        idx <- idx + 1
                        w)
                    (fun () -> idx < ibSizeDw)
            | 5u -> // SDMA_OPCODE_FENCE
                let dstLo = fetchDw ()
                let dstHi = fetchDw ()
                let data = fetchDw ()
                let dstMc = (uint64 dstHi <<< 32) ||| uint64 dstLo
                mcWriteU32 dstMc data |> ignore
            | 6u -> // SDMA_OPCODE_TRAP
                let _ctx = fetchDw ()
                dma.RaiseIrq true
            | 8u -> // SDMA_OPCODE_POLL_REGMEM
                let _aLo = fetchDw ()
                let _aHi = fetchDw ()
                let _refv = fetchDw ()
                let _mask = fetchDw ()
                let _intv = fetchDw ()
                ()
            | 11u -> // SDMA_OPCODE_CONSTANT_FILL
                let dstLo = fetchDw ()
                let dstHi = fetchDw ()
                let fillVal = fetchDw ()
                let byteCount = fetchDw () &&& 0x001FFFFFu
                let dstMc = (uint64 dstHi <<< 32) ||| uint64 dstLo
                let n = int (byteCount / 4u)
                let tmp = Array.zeroCreate<byte> (n * 4)
                for i = 0 to n - 1 do
                    tmp.[i * 4] <- byte (fillVal &&& 0xFFu)
                    tmp.[i * 4 + 1] <- byte ((fillVal >>> 8) &&& 0xFFu)
                    tmp.[i * 4 + 2] <- byte ((fillVal >>> 16) &&& 0xFFu)
                    tmp.[i * 4 + 3] <- byte (fillVal >>> 24)
                if n > 0 && mcWrite dstMc tmp 0 (n * 4) then
                    sdmaBytesCopied <- sdmaBytesCopied + uint64 (n * 4)
            | _ -> ()

    let processSdmaRing () =
        let rbCntl = getReg REG_SDMA0_GFX_RB_CNTL
        let f32 = getReg REG_SDMA0_F32_CNTL
        if (rbCntl &&& 1u) <> 0u && (f32 &&& 1u) = 0u then
            let log2Dw = int ((rbCntl >>> 1) &&& 0x3Fu)
            let ringBytes = uint32 (1 <<< (log2Dw + 2))
            let ringMask = ringBytes - 1u
            let ringBaseMc =
                (uint64 (getReg REG_SDMA0_GFX_RB_BASE) <<< 8)
                ||| (uint64 (getReg REG_SDMA0_GFX_RB_BASE_HI) <<< 40)
            let mutable rptr = getReg REG_SDMA0_GFX_RB_RPTR &&& ringMask
            let wptr = getReg REG_SDMA0_GFX_RB_WPTR &&& ringMask
            if rptr <> wptr then
                setReg REG_SDMA0_STATUS_REG 0u // busy
                executeSdmaStream
                    (fun () ->
                        let w = mcReadU32 (ringBaseMc + uint64 rptr)
                        rptr <- (rptr + 4u) &&& ringMask
                        w)
                    (fun () -> rptr <> wptr)
                setReg REG_SDMA0_GFX_RB_RPTR rptr
                if (rbCntl &&& 0x1000u) <> 0u then
                    let wbMc =
                        uint64 (getReg REG_SDMA0_GFX_RB_RPTR_ADDR_LO)
                        ||| (uint64 (getReg REG_SDMA0_GFX_RB_RPTR_ADDR_HI) <<< 32)
                    if wbMc <> 0UL then mcWriteU32 wbMc rptr |> ignore
                setReg REG_SDMA0_STATUS_REG 1u // IDLE

    // ---- GFX v8.0 / Compute MEC PM4 Type-3 Executor (runs Gpu.AmdEmu!) -----

    let executeComputeDispatch (dimX: uint32) (dimY: uint32) (dimZ: uint32) =
        let pgmLo = getSh 0x020Cu
        let pgmHi = getSh 0x020Du
        let shaderMc = (uint64 pgmLo <<< 8) ||| (uint64 pgmHi <<< 40)
        let kernargMc = uint64 (getSh 0x0248u) ||| (uint64 (getSh 0x0249u) <<< 32)
        // Fetch GCN3 shader words up to s_endpgm (0xBF810000u)
        let words = ResizeArray<uint32>()
        let mutable off = 0UL
        let mutable foundEnd = false
        while not foundEnd && words.Count < 2048 do
            let w = mcReadU32 (shaderMc + off)
            words.Add(w)
            off <- off + 4UL
            if w = 0xBF810000u then foundEnd <- true
        if not foundEnd then
            lastComputeError <- Some "shader missing s_endpgm"
        else
            try
                let prog = Gpu.AmdGcn3.decodeFor Target.Gcn3 (words.ToArray())
                // Discover flat address span covered by kernarg + its three bindings (a, b, out)
                let ptr0 = uint64 (mcReadU32 kernargMc) ||| (uint64 (mcReadU32 (kernargMc + 4UL)) <<< 32)
                let ptr1 = uint64 (mcReadU32 (kernargMc + 8UL)) ||| (uint64 (mcReadU32 (kernargMc + 12UL)) <<< 32)
                let ptr2 = uint64 (mcReadU32 (kernargMc + 16UL)) ||| (uint64 (mcReadU32 (kernargMc + 20UL)) <<< 32)
                let totalGroups = max 1 (int (dimX * dimY * dimZ))
                let bufBytes = uint64 totalGroups * 256UL
                let lo = min kernargMc (min ptr0 (min ptr1 ptr2))
                let hi = max (kernargMc + 64UL) (max (ptr0 + bufBytes) (max (ptr1 + bufBytes) (ptr2 + bufBytes)))
                let span = int (hi - lo)
                let flatBytes = Array.zeroCreate<byte> span
                if not (mcRead lo flatBytes 0 span) then
                    lastComputeError <- Some "failed to map VRAM/GART flat span for compute"
                else
                    let mem : Gpu.AmdEmu.Memory = { Bytes = flatBytes; Base = lo }
                    let mutable ok = true
                    let mutable gx = 0
                    while ok && gx < totalGroups do
                        let wave = Gpu.AmdEmu.initDispatchWave kernargMc gx
                        match Gpu.AmdEmu.run wave mem prog 10000 with
                        | Ok _ -> executedWaves <- executedWaves + 1
                        | Error msg ->
                            lastComputeError <- Some msg
                            ok <- false
                        gx <- gx + 1
                    if ok then
                        // Write modified output buffer back to VRAM/GART
                        let outOff = int (ptr2 - lo)
                        if not (mcWrite ptr2 flatBytes outOff (int bufBytes)) then
                            lastComputeError <- Some "failed to write compute output back to VRAM/GART"
                        else
                            computeDispatches <- computeDispatches + 1
                            lastComputeError <- None
            with ex ->
                lastComputeError <- Some ex.Message

    let rec executePm4Stream (isMec: bool) (fetchDw: unit -> uint32) (hasMore: unit -> bool) =
        let mutable guard = 0
        while hasMore () && guard < 4096 do
            guard <- guard + 1
            let hdr = fetchDw ()
            let pktType = hdr >>> 30
            if pktType = 3u then
                if isMec then mecPacketsExecuted <- mecPacketsExecuted + 1
                else gfxPacketsExecuted <- gfxPacketsExecuted + 1
                let countField = int ((hdr >>> 16) &&& 0x3FFFu)
                let bodyDw = if hdr = 0xFFFF1000u then 0 else countField + 1
                let opcode = (hdr >>> 8) &&& 0xFFu
                let body = Array.init bodyDw (fun _ -> fetchDw ())
                match opcode with
                | 0x10u -> () // PACKET3_NOP
                | 0x58u -> () // PACKET3_ACQUIRE_MEM
                | 0x46u -> () // PACKET3_EVENT_WRITE
                | 0x3Cu -> () // PACKET3_WAIT_REG_MEM
                | 0x76u when body.Length >= 2 -> // PACKET3_SET_SH_REG
                    let baseReg = body.[0] &&& 0xFFFFu
                    for i = 1 to body.Length - 1 do
                        shRegs.[baseReg + uint32 (i - 1)] <- body.[i]
                | 0x79u when body.Length >= 2 -> // PACKET3_SET_UCONFIG_REG
                    let baseReg = (body.[0] &&& 0xFFFFu) + 0xC000u
                    for i = 1 to body.Length - 1 do
                        setReg ((baseReg + uint32 (i - 1)) * 4u) body.[i]
                | 0x15u when body.Length >= 4 -> // PACKET3_DISPATCH_DIRECT
                    executeComputeDispatch body.[0] body.[1] body.[2]
                | 0x50u when body.Length >= 6 -> // PACKET3_DMA_DATA
                    let srcMc = (uint64 body.[2] <<< 32) ||| uint64 body.[1]
                    let dstMc = (uint64 body.[4] <<< 32) ||| uint64 body.[3]
                    let byteCount = int (body.[5] &&& 0x001FFFFFu)
                    if byteCount > 0 then
                        let tmp = Array.zeroCreate<byte> byteCount
                        if mcRead srcMc tmp 0 byteCount then
                            mcWrite dstMc tmp 0 byteCount |> ignore
                | 0x3Fu when body.Length >= 3 -> // PACKET3_INDIRECT_BUFFER
                    let ibMc = (uint64 body.[1] <<< 32) ||| uint64 (body.[0] &&& 0xFFFFFFFCu)
                    let ibDw = int (body.[2] &&& 0xFFFFFu)
                    let mutable idx = 0
                    executePm4Stream isMec
                        (fun () ->
                            let w = mcReadU32 (ibMc + uint64 idx * 4UL)
                            idx <- idx + 1
                            w)
                        (fun () -> idx < ibDw)
                | 0x49u when body.Length >= 6 -> // PACKET3_RELEASE_MEM
                    let dataSel = (body.[1] >>> 29) &&& 7u
                    let intSel = (body.[1] >>> 24) &&& 3u
                    let fenceMc = (uint64 body.[3] <<< 32) ||| uint64 body.[2]
                    if dataSel = 1u then
                        mcWriteU32 fenceMc body.[4] |> ignore
                    elif dataSel = 2u then
                        mcWriteU32 fenceMc body.[4] |> ignore
                        mcWriteU32 (fenceMc + 4UL) body.[5] |> ignore
                    if intSel <> 0u then dma.RaiseIrq true
                | _ -> ()

    let processGfxRing () =
        let me = getReg REG_CP_ME_CNTL
        if (me &&& 0x1C000000u) = 0u then
            let cntl = getReg REG_CP_RB0_CNTL
            let log2Qw = int (cntl &&& 0x3Fu)
            if log2Qw > 0 then
                let ringDw = uint32 (1 <<< (log2Qw + 1))
                let ringMask = ringDw - 1u
                let ringBaseMc =
                    (uint64 (getReg REG_CP_RB0_BASE) <<< 8)
                    ||| (uint64 (getReg REG_CP_RB0_BASE_HI) <<< 40)
                let mutable rptr = getReg REG_CP_RB0_RPTR &&& ringMask
                let wptr = getReg REG_CP_RB0_WPTR &&& ringMask
                if rptr <> wptr then
                    setReg REG_GRBM_STATUS 0xA0000000u // busy
                    executePm4Stream false
                        (fun () ->
                            let w = mcReadU32 (ringBaseMc + uint64 rptr * 4UL)
                            rptr <- (rptr + 1u) &&& ringMask
                            w)
                        (fun () -> rptr <> wptr)
                    setReg REG_CP_RB0_RPTR rptr
                    let wbMc =
                        uint64 (getReg REG_CP_RB0_RPTR_ADDR)
                        ||| (uint64 (getReg REG_CP_RB0_RPTR_ADDR_HI) <<< 32)
                    if wbMc <> 0UL then mcWriteU32 wbMc rptr |> ignore
                    setReg REG_GRBM_STATUS 0u

    let processMecRing () =
        let mec = getReg REG_CP_MEC_CNTL
        if (mec &&& 0x50000000u) = 0u && (getReg REG_CP_HQD_ACTIVE &&& 1u) <> 0u then
            let cntl = getReg REG_CP_HQD_PQ_CONTROL
            let log2Dw = int (cntl &&& 0x3Fu)
            if log2Dw > 0 then
                let ringDw = uint32 (1 <<< log2Dw)
                let ringMask = ringDw - 1u
                let ringBaseMc =
                    (uint64 (getReg REG_CP_HQD_PQ_BASE) <<< 8)
                    ||| (uint64 (getReg REG_CP_HQD_PQ_BASE_HI) <<< 40)
                let mutable rptr = getReg REG_CP_HQD_PQ_RPTR &&& ringMask
                let wptr = getReg REG_CP_HQD_PQ_WPTR &&& ringMask
                if rptr <> wptr then
                    setReg REG_GRBM_STATUS 0xA0000000u
                    executePm4Stream true
                        (fun () ->
                            let w = mcReadU32 (ringBaseMc + uint64 rptr * 4UL)
                            rptr <- (rptr + 1u) &&& ringMask
                            w)
                        (fun () -> rptr <> wptr)
                    setReg REG_CP_HQD_PQ_RPTR rptr
                    let wbMc =
                        uint64 (getReg REG_CP_HQD_PQ_RPTR_REPORT_LO)
                        ||| (uint64 (getReg REG_CP_HQD_PQ_RPTR_REPORT_HI) <<< 32)
                    if wbMc <> 0UL then mcWriteU32 wbMc rptr |> ignore
                    setReg REG_GRBM_STATUS 0u

    // ---- MMIO Register Read / Write ----------------------------------------

    let readMmio32 (off: uint32) : uint32 =
        if off = REG_ROM_DATA then
            let idx = int (getReg REG_ROM_INDEX &&& 0xFFFCu)
            if idx + 4 <= rom.Length then
                let v =
                    uint32 rom.[idx]
                    ||| (uint32 rom.[idx + 1] <<< 8)
                    ||| (uint32 rom.[idx + 2] <<< 16)
                    ||| (uint32 rom.[idx + 3] <<< 24)
                setReg REG_ROM_INDEX (uint32 (idx + 4))
                v
            else 0xFFFFFFFFu
        elif off = REG_SMC_IND_DATA_0 then
            let idx = getReg REG_SMC_IND_INDEX_0
            match smcRegs.TryGetValue(idx) with | true, v -> v | _ -> 0u
        elif off = REG_PCIE_DATA then
            let idx = getReg REG_PCIE_INDEX
            match pcieRegs.TryGetValue(idx) with | true, v -> v | _ -> 0u
        elif off = REG_MM_DATA then
            let idx = getReg REG_MM_INDEX
            getReg idx
        elif off = REG_CRTC_STATUS_FRAME_COUNT then
            gopFrameCount
        else
            getReg off

    let writeMmio32 (off: uint32) (v: uint32) =
        // Track accidental writes to CRTC timing / control registers (must remain 0 for non-destructive GOP!)
        if off = REG_CRTC_CONTROL || off = REG_CRTC_V_BLANK_START_END || off = REG_VIEWPORT_SIZE then
            timingRegWrites <- timingRegWrites + 1

        if off = REG_SMC_IND_DATA_0 then
            smcRegs.[getReg REG_SMC_IND_INDEX_0] <- v
        elif off = REG_PCIE_DATA then
            pcieRegs.[getReg REG_PCIE_INDEX] <- v
        elif off = REG_MM_DATA then
            let idx = getReg REG_MM_INDEX
            setReg idx v
        elif off = REG_VM_INVALIDATE_REQUEST then
            setReg off v
            setReg REG_VM_INVALIDATE_RESPONSE v
            tlbFlushCount <- tlbFlushCount + 1
        elif off = REG_GRPH_UPDATE then
            let prev = getReg off
            let wasLocked = (prev &&& 0x10000u) <> 0u
            let nowLocked = (v &&& 0x10000u) <> 0u
            if wasLocked && not nowLocked then
                // Latch pending double-buffered surface address cleanly on unlock
                let lo = getReg REG_GRPH_PRIMARY_SURF_LO &&& 0xFFFFFF00u
                let hi = getReg REG_GRPH_PRIMARY_SURF_HI &&& 0xFFu
                activeScanoutMc <- (uint64 hi <<< 32) ||| uint64 lo
                gopFrameCount <- gopFrameCount + 1u
                pageFlipCount <- pageFlipCount + 1
                setReg REG_CRTC_STATUS_FRAME_COUNT gopFrameCount
                setReg off (v &&& ~~~0x10001u)
            else
                setReg off v
        elif off = REG_SDMA0_GFX_RB_WPTR then
            setReg off v
            processSdmaRing ()
        elif off = REG_CP_RB0_WPTR then
            setReg off v
            processGfxRing ()
        elif off = REG_CP_HQD_PQ_WPTR then
            setReg off v
            processMecRing ()
        else
            setReg off v

    let resetInternal () =
        pci.Reset()
        vram.Clear()
        regs.Clear()
        smcRegs.Clear()
        pcieRegs.Clear()
        shRegs.Clear()
        buildAtomBiosRom ()
        tlbFlushCount <- 0
        sdmaPacketsExecuted <- 0
        sdmaBytesCopied <- 0UL
        gfxPacketsExecuted <- 0
        mecPacketsExecuted <- 0
        computeDispatches <- 0
        executedWaves <- 0
        lastComputeError <- None
        pageFlipCount <- 0
        timingRegWrites <- 0
        activeScanoutMc <- 0x00100000UL
        gopFrameCount <- 1u
        dmaErrors <- 0

        // Core VI identity & VRAM configuration
        setReg REG_CONFIG_MEMSIZE vramMb
        setReg REG_CONFIG_APER_SIZE 256u
        setReg REG_BIF_FB_EN 1u
        setReg REG_BIF_DOORBELL_APER_EN 1u
        setReg REG_BIOS_SCRATCH_7 0x00000200u // ASIC_INIT_COMPLETE
        setReg REG_CC_DRM_ID_STRAPS (uint32 devId)
        let fbTopUnits = uint32 ((vramTotalBytes >>> 24) - 1UL)
        setReg REG_MC_VM_FB_LOCATION (fbTopUnits <<< 16) // FB_BASE=0, FB_TOP=4GiB-1

        // SMC & PCIE sample registers for indirect access checks
        smcRegs.[0x80000000u] <- 0x00000001u // SMC_FIRMWARE_RUNNING
        pcieRegs.[0x00000010u] <- 0x00030010u // PCIE_LC_LINK_WIDTH_CNTL

        // SDMA & GFX initial halted/idle state
        setReg REG_SDMA0_F32_CNTL 1u // HALT
        setReg REG_SDMA0_STATUS_REG 1u // IDLE
        setReg REG_CP_ME_CNTL 0x1C000000u // ME/PFP/CE halted
        setReg REG_CP_MEC_CNTL 0x50000000u // MEC halted
        setReg REG_GRBM_STATUS 0u

        // Live UEFI GOP 5K (5120x2880) scanout on DCE 10.0 CRTC 0
        setReg REG_CRTC_CONTROL 0x00010001u // CRTC_MASTER_EN | CRTC_CURRENT_MASTER_EN_STATE
        setReg REG_GRPH_ENABLE 1u
        setReg REG_GRPH_CONTROL 0x00010002u // 32bpp ARGB8888, LINEAR_ALIGNED
        setReg REG_GRPH_X_START 0u
        setReg REG_GRPH_Y_START 0u
        setReg REG_GRPH_X_END (uint32 initW)
        setReg REG_GRPH_Y_END (uint32 initH)
        setReg REG_GRPH_PITCH (uint32 initW)
        setReg REG_VIEWPORT_SIZE ((uint32 initW <<< 16) ||| uint32 initH)
        setReg REG_GRPH_PRIMARY_SURF_LO (uint32 (activeScanoutMc &&& 0xFFFFFFFFUL))
        setReg REG_GRPH_PRIMARY_SURF_HI (uint32 (activeScanoutMc >>> 32))
        setReg REG_GRPH_UPDATE 0u
        setReg REG_CRTC_STATUS_FRAME_COUNT gopFrameCount

    do resetInternal ()

    member _.Reset() = resetInternal ()
    member _.Pci = pci
    member _.Vram = vram
    member _.TlbFlushCount = tlbFlushCount
    member _.SdmaPacketsExecuted = sdmaPacketsExecuted
    member _.SdmaBytesCopied = sdmaBytesCopied
    member _.GfxPacketsExecuted = gfxPacketsExecuted
    member _.MecPacketsExecuted = mecPacketsExecuted
    member _.ComputeDispatches = computeDispatches
    member _.ExecutedWaves = executedWaves
    member _.LastComputeError = lastComputeError
    member _.PageFlipCount = pageFlipCount
    member _.TimingRegWrites = timingRegWrites
    member _.ActiveScanoutMc = activeScanoutMc
    member _.FrameCount = gopFrameCount
    member _.DmaErrors = dmaErrors

    member _.ReadReg32(off: uint32) : uint32 = readMmio32 off
    member _.WriteReg32(off: uint32, v: uint32) = writeMmio32 off v

    member _.ReadDoorbell32(_off: uint32) : uint32 = 0u
    member _.WriteDoorbell32(off: uint32, v: uint32) =
        if off = SDMA0_DOORBELL_BYTE_OFF then
            setReg REG_SDMA0_GFX_RB_WPTR v
            processSdmaRing ()
        elif off = MEC_DOORBELL_BYTE_OFF then
            setReg REG_CP_HQD_PQ_WPTR v
            processMecRing ()

    member _.BarRead(bar: int, off: uint64, dst: byte[], len: int) =
        if len <= 0 then ()
        elif bar = 0 then
            vram.Read(off, dst, 0, len) |> ignore
        elif bar = 2 then
            Array.Clear(dst, 0, len)
        elif bar = 5 then
            let mutable i = 0
            while i < len do
                let regOff = uint32 ((off + uint64 i) &&& ~~~3UL)
                let v = readMmio32 regOff
                let shift = int ((off + uint64 i) &&& 3UL) * 8
                dst.[i] <- byte ((v >>> shift) &&& 0xFFu)
                i <- i + 1

    member this.BarWrite(bar: int, off: uint64, src: byte[], len: int) =
        if len <= 0 then ()
        elif bar = 0 then
            vram.Write(off, src, 0, len) |> ignore
        elif bar = 2 && len >= 4 then
            let v = uint32 src.[0] ||| (uint32 src.[1] <<< 8) ||| (uint32 src.[2] <<< 16) ||| (uint32 src.[3] <<< 24)
            this.WriteDoorbell32(uint32 off, v)
        elif bar = 5 && len >= 4 then
            let mutable i = 0
            while i + 4 <= len do
                let v = uint32 src.[i] ||| (uint32 src.[i + 1] <<< 8) ||| (uint32 src.[i + 2] <<< 16) ||| (uint32 src.[i + 3] <<< 24)
                writeMmio32 (uint32 (off + uint64 i)) v
                i <- i + 4

module VegaNative

// Opt-in Raven/Picasso SDMA 4.1 ↔ GFX9 ring 0 and DCN1 scanout diagnostic.
// Register byte offsets and queue/packet layouts follow Linux amdgpu's
// vega10_ip_offset.h, ASIC register headers, sdma_v4_0.c, gfx_v9_0.c and soc15d.h.
let private configMemsize = 0x378C<regoff>
let private asicStrap = 0x34BC<regoff>
let private mmFbBase = 0x6A0B0<regoff>
let private mmFbTop = 0x6A0B4<regoff>
let private mmFaultStatus = 0x69A2C<regoff>
let private smuCommand = 0x58A08<regoff>
let private smuArgument = 0x58A48<regoff>
let private smuResponse = 0x58A68<regoff>
let private doorbellAperture = 0x3780<regoff>
let private sdmaDoorbellRange = 0x3BC0<regoff>
let private sdmaBell = 0x780<regoff> // SDMA0 doorbell dword index 0x1e0
let private ucodeAddr = 0x4980<regoff>
let private ucodeData = 0x4984<regoff>
let private sdmaControl = 0x49F0<regoff>
let private sdmaStatus = 0x4A14<regoff>
let private f32Control = 0x4A28<regoff>
let private rbControl = 0x4B80<regoff>
let private rbBaseLo = 0x4B84<regoff>
let private rbBaseHi = 0x4B88<regoff>
let private rbRptr = 0x4B8C<regoff>
let private rbWptr = 0x4B94<regoff>
let private rbWptrPoll = 0x4B9C<regoff>
let private rbRptrAddrHi = 0x4BA0<regoff>
let private rbRptrAddrLo = 0x4BA4<regoff>
let private rbIbControl = 0x4BA8<regoff>
let private rbDoorbell = 0x4BC8<regoff>
let private rbDoorbellOffset = 0x4C2C<regoff>
let private rbMinorPtrUpdate = 0x4C54<regoff>

let private grbmStatus = 0x8010<regoff>
let private cpMeControl = 0x86D8<regoff>
let private cpRptr = 0x8700<regoff>
let private cpWptrDelay = 0x8704<regoff>
let private gfxFaultStatus = 0xA12C<regoff>
let private gfxFbOffset = 0xA5AC<regoff>
let private gfxFbBase = 0xA600<regoff>
let private gfxFbTop = 0xA604<regoff>
let private mmFbOffset = 0x6A05C<regoff>
let private cpBaseLo = 0xC100<regoff>
let private cpControl = 0xC104<regoff>
let private cpRptrAddrLo = 0xC10C<regoff>
let private cpRptrAddrHi = 0xC110<regoff>
let private cpVmid = 0xC144<regoff>
let private cpWptrLo = 0xC150<regoff>
let private cpWptrHi = 0xC154<regoff>
let private cpDoorbell = 0xC164<regoff>
let private cpBaseHi = 0xC2C4<regoff>
let private cpScratch0 = 0x30100<regoff>
let private cpPfpAddr = 0x3E050<regoff>
let private cpPfpData = 0x3E054<regoff>
let private cpMeAddr = 0x3E058<regoff>
let private cpMeData = 0x3E05C<regoff>
let private cpCeAddr = 0x3E060<regoff>
let private cpCeData = 0x3E064<regoff>

let private ringBytes = 8192<bytes>
let private gfxRingOff = ringBytes
let private dataOff = gfxRingOff + ringBytes
let private scratchBytes = dataOff + pageBytes
let private copyBytes = 1024<bytes>
let private sourceOff = dataOff
let private bridgeOff = sourceOff + copyBytes
let private outputOff = bridgeOff + copyBytes
let private sdmaIbOff = outputOff + copyBytes // 32-byte aligned
let private ibBytes = 32<bytes>
let private gfxIbOff = sdmaIbOff + ibBytes
let private sdmaFenceOff = gfxIbOff + ibBytes
let private sdmaRptrOff = sdmaFenceOff + 8<bytes>
let private gfxFenceOff = sdmaRptrOff + 8<bytes>
let private gfxRptrOff = gfxFenceOff + 4<bytes>
let private sdmaSubmitBytes = 64<bytes> // 16-dword ring fetch alignment
let private sdmaDirectFence = 0x51DAF00D
let private sdmaIndirectFence = 0x51DAF00E
let private bridgePoison = -1
let private outputPoison = 0x5A5A5A5A
let private repeatMask = 0x13579BDF
let private gfxSubmitBytes = 1024<bytes> // gfx9 ring align_mask: 256 dwords
let private gfxScratchValue = 0xC04DF00D
let private gfxDirectFence = 0x6F580001
let private gfxIndirectFence = 0x6F580002
let private cpHalt = 0x15000000 // ME, PFP, CE
let private cpStop = cpHalt ||| 0x003F0150 // pipe reset and I-cache invalidate
let private gfxBusy = (1 <<< 31) ||| (1 <<< 29) // GUI_ACTIVE and CP_BUSY

// The display boot profile reserves [8,12) MiB for one linear buffer,
// followed by five queue/data pages. Never allocate from live scanout.
let private frameOffset = 0x800000L<bytes>
let private queueOffset = 0xC00000L<bytes>
let private frameClear = 0x00334966
let private clearFence = 0x51DAF00F
let private frameFence = 0x51DAF010
let private tileFence = 0x6F580003

[<Struct>]
type private Display =
    { Original: DmaAddr; Frame: DmaAddr; Pixels: KPtr
      Width: int; Height: int; Pitch: int }

let private fail (reason: string) =
    putS "[VEGA-NATIVE] FAIL "
    putS reason
    nl ()

let private mapWindow (bar: Bar) (offset: int64<bytes>) (size: int<bytes>) : KPtr =
    let addr = paddrOf (int64 (barPhys bar) + int64 offset)
    if pageMapIdentityRangeP addr (int size) = 1 then kvaOfPaddr addr else kptrNull

let private readLe32 () =
    let b0 = fwcfgByte ()
    let b1 = fwcfgByte ()
    let b2 = fwcfgByte ()
    let b3 = fwcfgByte ()
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

// amdgpu's common_firmware_header and the v1.0 SDMA/GFX headers. Validate
// the declared image and payload against fw_cfg before streaming to the IP.
let private selectFirmware (file: int64) (minHeader: int) (expectedIp: int) =
    let length = int (file >>> 16)
    if length < minHeader || length > 1048576 then 0L
    else
        fwcfgSel (int (file &&& 0xFFFFL))
        let size = readLe32 ()
        let headerSize = readLe32 ()
        let headerVersion = readLe32 ()
        let ipVersion = readLe32 ()
        let version = readLe32 ()
        let payloadSize = readLe32 ()
        let payloadOffset = readLe32 ()
        if size <> length || headerSize < minHeader || headerVersion <> 1 || ipVersion <> expectedIp
           || version <= 0 || payloadOffset < headerSize || payloadOffset > length
           || payloadSize <= 0 || payloadSize > length - payloadOffset || payloadSize &&& 3 <> 0 then 0L
        else
            let mutable off = 28
            while off < payloadOffset do
                fwcfgByte () |> ignore
                off <- off + 1
            (int64 version <<< 32) ||| int64 payloadSize

let private loadFirmware (regs: MmioBase) (addr: int<regoff>) (data: int<regoff>) (firmware: int64) =
    regWr32 regs addr 0
    let mutable left = int (firmware &&& 0xFFFFFFFFL)
    while left > 0 do
        regWr32 regs data (readLe32 ())
        left <- left - 4
    regWr32 regs addr (int (firmware >>> 32))

let private smuWait (regs: MmioBase) =
    let dl = deadlineInMs 100L<ms>
    let mutable response = regRd32 regs smuResponse
    while response = 0 && not (deadlinePassed dl) do
        cpuRelax ()
        response <- regRd32 regs smuResponse
    response

let private sdmaPower (regs: MmioBase) (on: bool) =
    let pre = smuWait regs
    if pre <= 0 || isOnes32 pre then false
    else
        regWr32 regs smuResponse 0
        regWr32 regs smuArgument 0
        regWr32 regs smuCommand (if on then 0x0E else 0x0D)
        smuWait regs = 1

let private pattern (off: int<bytes>) = 0x4AD51CE1 ^^^ (int off * 0x1010193)

let private bufferMatches (scratch: KPtr) (baseOff: int<bytes>) (mask: int) =
    let mutable off = 0<bytes>
    let mutable valid = true
    while valid && off < copyBytes do
        valid <- kRd32 scratch (baseOff + off) = (pattern off ^^^ mask)
        off <- off + 4<bytes>
    valid

let private fillBuffer (scratch: KPtr) (baseOff: int<bytes>) (mask: int) =
    let mutable off = 0<bytes>
    while off < copyBytes do
        kWr32 scratch (baseOff + off) (pattern off ^^^ mask)
        off <- off + 4<bytes>

let private fillAperture (scratch: KPtr) =
    fillBuffer scratch sourceOff 0
    fillBuffer scratch bridgeOff bridgePoison
    fillBuffer scratch outputOff outputPoison
    kWr32 scratch sdmaFenceOff 0
    kWr64 scratch sdmaRptrOff 0L
    kWr32 scratch gfxFenceOff 0
    kWr32 scratch gfxRptrOff -1
    dmaWmb ()
    bufferMatches scratch sourceOff 0
    && bufferMatches scratch bridgeOff bridgePoison
    && bufferMatches scratch outputOff outputPoison

let private scratchDma (mc: DmaAddr) (off: int<bytes>) = dmaAdd mc (int64 off * 1L<bytes>)

let private emitCopy (scratch: KPtr) (off: int<bytes>) (src: DmaAddr) (dst: DmaAddr) =
    kWr32 scratch off 1 // COPY_LINEAR: byte count minus one
    kWr32 scratch (off + 4<bytes>) (int copyBytes - 1)
    kWr32 scratch (off + 8<bytes>) 0
    kWr32 scratch (off + 12<bytes>) (dmaLo32 src)
    kWr32 scratch (off + 16<bytes>) (dmaHi32 src)
    kWr32 scratch (off + 20<bytes>) (dmaLo32 dst)
    kWr32 scratch (off + 24<bytes>) (dmaHi32 dst)

let private emitFence (scratch: KPtr) (off: int<bytes>) (fence: DmaAddr) (seq: int) =
    kWr32 scratch off 5 // 32-bit FENCE, no TRAP
    kWr32 scratch (off + 4<bytes>) (dmaLo32 fence)
    kWr32 scratch (off + 8<bytes>) (dmaHi32 fence)
    kWr32 scratch (off + 12<bytes>) seq

let private emitNops (scratch: KPtr) (start: int<bytes>) (limit: int<bytes>) =
    let mutable off = start
    while off < limit do
        kWr32 scratch off 0
        off <- off + 4<bytes>

let private dwords (size: int<bytes>) = size / 4<bytes>

let private emitSdmaTransfer (scratch: KPtr) (mc: DmaAddr) (start: int<bytes>) (seq: int) (indirect: bool) =
    let src = scratchDma mc sourceOff
    let dst = scratchDma mc bridgeOff
    let next =
        if not indirect then
            emitCopy scratch start src dst
            start + 28<bytes>
        else
            emitCopy scratch sdmaIbOff src dst
            emitNops scratch (sdmaIbOff + 28<bytes>) (sdmaIbOff + ibBytes)
            // VMID 0; two NOPs align the end of INDIRECT to 8 dwords.
            let ib = scratchDma mc sdmaIbOff
            emitNops scratch start (start + 8<bytes>)
            kWr32 scratch (start + 8<bytes>) 4
            kWr32 scratch (start + 12<bytes>) (dmaLo32 ib)
            kWr32 scratch (start + 16<bytes>) (dmaHi32 ib)
            kWr32 scratch (start + 20<bytes>) (dwords ibBytes)
            kWr32 scratch (start + 24<bytes>) 0 // no context save area
            kWr32 scratch (start + 28<bytes>) 0
            start + 32<bytes>
    emitFence scratch next (scratchDma mc sdmaFenceOff) seq
    emitNops scratch (next + 16<bytes>) (start + sdmaSubmitBytes)

let private pm4 (opcode: int) (size: int<bytes>) =
    0xC0000000 ||| ((dwords size - 2) <<< 16) ||| (opcode <<< 8)

let private pm4Nops (scratch: KPtr) (start: int<bytes>) (limit: int<bytes>) =
    let mutable off = start
    while off < limit do
        kWr32 scratch off 0xFFFF1000 // PACKET3_NOP with the one-dword count
        off <- off + 4<bytes>

let private pm4Copy (scratch: KPtr) (off: int<bytes>) (src: DmaAddr) (dst: DmaAddr) =
    kWr32 scratch off (pm4 0x50 28<bytes>) // DMA_DATA, ME / memory to memory
    kWr32 scratch (off + 4<bytes>) (1 <<< 31) // CP_SYNC
    kWr32 scratch (off + 8<bytes>) (dmaLo32 src)
    kWr32 scratch (off + 12<bytes>) (dmaHi32 src)
    kWr32 scratch (off + 16<bytes>) (dmaLo32 dst)
    kWr32 scratch (off + 20<bytes>) (dmaHi32 dst)
    kWr32 scratch (off + 24<bytes>) (int copyBytes)

let private pm4Wait (scratch: KPtr) (off: int<bytes>) (fence: DmaAddr) (seq: int) =
    kWr32 scratch off (pm4 0x3C 28<bytes>) // WAIT_REG_MEM
    kWr32 scratch (off + 4<bytes>) 0x13 // ME, memory, equal
    kWr32 scratch (off + 8<bytes>) (dmaLo32 fence)
    kWr32 scratch (off + 12<bytes>) (dmaHi32 fence)
    kWr32 scratch (off + 16<bytes>) seq
    kWr32 scratch (off + 20<bytes>) -1
    kWr32 scratch (off + 24<bytes>) 0x20 // poll interval

let private pm4Release (scratch: KPtr) (off: int<bytes>) (fence: DmaAddr) (seq: int) =
    kWr32 scratch off (pm4 0x49 32<bytes>) // RELEASE_MEM
    // L1/L2 writeback + invalidate, CACHE_FLUSH_AND_INV_TS_EVENT, index 5.
    kWr32 scratch (off + 4<bytes>) (0x00238000 ||| (5 <<< 8) ||| 0x14)
    kWr32 scratch (off + 8<bytes>) (1 <<< 29) // low 32-bit data, no interrupt
    kWr32 scratch (off + 12<bytes>) (dmaLo32 fence)
    kWr32 scratch (off + 16<bytes>) (dmaHi32 fence)
    kWr32 scratch (off + 20<bytes>) seq
    kWr32 scratch (off + 24<bytes>) 0
    kWr32 scratch (off + 28<bytes>) 0

let private emitGfxTransfer (scratch: KPtr) (mc: DmaAddr) (start: int<bytes>) (marker: int)
                            (sdmaSeq: int) (gfxSeq: int) (indirect: bool) =
    let src = scratchDma mc bridgeOff
    let dst = scratchDma mc outputOff
    kWr32 scratch start (pm4 0x79 12<bytes>) // SET_UCONFIG_REG, Linux gfx ring test
    kWr32 scratch (start + 4<bytes>) 0x40 // SCRATCH_REG0 relative to UCONFIG base
    kWr32 scratch (start + 8<bytes>) marker
    pm4Wait scratch (start + 12<bytes>) (scratchDma mc sdmaFenceOff) sdmaSeq
    let copy = start + 40<bytes>
    let next =
        if not indirect then
            pm4Copy scratch copy src dst
            copy + 28<bytes>
        else
            pm4Copy scratch gfxIbOff src dst
            pm4Nops scratch (gfxIbOff + 28<bytes>) (gfxIbOff + ibBytes)
            let ib = scratchDma mc gfxIbOff
            kWr32 scratch copy (pm4 0x3F 16<bytes>) // INDIRECT_BUFFER, VMID 0
            kWr32 scratch (copy + 4<bytes>) (dmaLo32 ib)
            kWr32 scratch (copy + 8<bytes>) (dmaHi32 ib)
            kWr32 scratch (copy + 12<bytes>) (dwords ibBytes)
            copy + 16<bytes>
    pm4Release scratch next (scratchDma mc gfxFenceOff) gfxSeq
    pm4Nops scratch (next + 32<bytes>) (start + gfxSubmitBytes)

let private reportQueues (regs: MmioBase) (scratch: KPtr) =
    putS "[VEGA-NATIVE] SDMA status="; putx32 (regRd32 regs sdmaStatus)
    putS " MMHUB fault="; putx32 (regRd32 regs mmFaultStatus)
    putS " fence="; putx32 (kRd32 scratch sdmaFenceOff)
    putS " rptr="; putxL (kRd64 scratch sdmaRptrOff); nl ()
    putS "[VEGA-NATIVE] GFX9 GRBM status="; putx32 (regRd32 regs grbmStatus)
    putS " GFXHUB fault="; putx32 (regRd32 regs gfxFaultStatus)
    putS " fence="; putx32 (kRd32 scratch gfxFenceOff)
    putS " rptr_dw="; putd (kRd32 scratch gfxRptrOff)
    putS " mmio_rptr_dw="; putd (regRd32 regs cpRptr); nl ()

let private queuesRetired (regs: MmioBase) (scratch: KPtr) (sdmaEnd: int<bytes>) (gfxEnd: int<bytes>) =
    let sdmaExpected = int64 sdmaEnd // SDMA pointers count bytes.
    let gfxExpected = dwords (gfxEnd - gfxRingOff) // CP pointers count dwords.
    let dl = deadlineInMs 100L<ms>
    let mutable retired = false
    while not retired && not (deadlinePassed dl) do
        retired <- kRd64 scratch sdmaRptrOff = sdmaExpected && regRd32 regs rbRptr = int sdmaExpected
                   && regRd32 regs sdmaStatus &&& 1 <> 0 // IDLE
                   && kRd32 scratch gfxRptrOff = gfxExpected && regRd32 regs cpRptr = gfxExpected
                   && regRd32 regs grbmStatus &&& gfxBusy = 0
        if not retired then cpuRelax ()
    dmaRmb ()
    retired && regRd32 regs mmFaultStatus = 0 && regRd32 regs gfxFaultStatus = 0

let private crossEngineRound (regs: MmioBase) (doorbells: MmioBase) (scratch: KPtr)
                             (sdmaMc: DmaAddr) (gfxMc: DmaAddr) (did: int) (indirect: bool) =
    let sdmaStart = if indirect then sdmaSubmitBytes else 0<bytes>
    let gfxStart = if indirect then gfxRingOff + gfxSubmitBytes else gfxRingOff
    let sdmaEnd = sdmaStart + sdmaSubmitBytes
    let gfxEnd = gfxStart + gfxSubmitBytes
    let sdmaSeq = if indirect then sdmaIndirectFence else sdmaDirectFence
    let gfxSeq = if indirect then gfxIndirectFence else gfxDirectFence
    let marker = if indirect then gfxScratchValue + 1 else gfxScratchValue
    let mask = if indirect then repeatMask else 0
    if indirect then fillBuffer scratch sourceOff mask
    emitSdmaTransfer scratch sdmaMc sdmaStart sdmaSeq indirect
    emitGfxTransfer scratch gfxMc gfxStart marker sdmaSeq gfxSeq indirect

    // Start the consumer first. Its marker must execute, but the fence and
    // output must remain unchanged until SDMA is actually given the producer.
    dmaWmb ()
    regWr32 regs cpWptrLo (dwords (gfxEnd - gfxRingOff))
    let startedBy = deadlineInMs 100L<ms>
    let mutable started = regRd32 regs cpScratch0 = marker
    while not started && not (deadlinePassed startedBy) do
        cpuRelax ()
        started <- regRd32 regs cpScratch0 = marker
    if not started then
        reportQueues regs scratch
        fail "GFX9 did not reach the SDMA dependency"
        false
    else
        delayUs 50 // Give CP time to run past the marker if it ignores WAIT_REG_MEM.
        dmaRmb ()
        let previousSdma = if indirect then sdmaDirectFence else 0
        let previousGfx = if indirect then gfxDirectFence else 0
        let previousBridge = if indirect then 0 else bridgePoison
        let previousOutput = if indirect then 0 else outputPoison
        if kRd32 scratch sdmaFenceOff <> previousSdma || kRd32 scratch gfxFenceOff <> previousGfx
           || regRd32 regs grbmStatus &&& gfxBusy = 0
           || not (bufferMatches scratch bridgeOff previousBridge)
           || not (bufferMatches scratch outputOff previousOutput) then
            reportQueues regs scratch
            fail "GFX9 advanced before SDMA submission"
            false
        else
            // No CPU wait for SDMA: PM4 itself waits for the SDMA fence, reads
            // the SDMA-written bridge, and releases its own completion fence.
            regWr64 doorbells sdmaBell (int64 sdmaEnd)
            let completedBy = deadlineInMs 100L<ms>
            let mutable complete = kRd32 scratch gfxFenceOff = gfxSeq
            while not complete && not (deadlinePassed completedBy) do
                cpuRelax ()
                complete <- kRd32 scratch gfxFenceOff = gfxSeq
            dmaRmb ()
            if not complete || kRd32 scratch sdmaFenceOff <> sdmaSeq then
                reportQueues regs scratch
                fail "ordered SDMA to GFX9 fences did not complete"
                false
            elif not (bufferMatches scratch sourceOff mask && bufferMatches scratch bridgeOff mask
                      && bufferMatches scratch outputOff mask) then
                fail "cross-engine copy data mismatch at the GFX9 fence"
                false
            elif not (queuesRetired regs scratch sdmaEnd gfxEnd) then
                reportQueues regs scratch
                fail "cross-engine read pointers, idle or fault status"
                false
            else
                putS "[VEGA-NATIVE] PASS 1002:"
                putx16 did
                putS (if indirect then " SDMA->GFX9 indirect" else " SDMA->GFX9 direct")
                putS " blocked copy="; putd (int copyBytes)
                putS " sdma_fence="; putx32 (kRd32 scratch sdmaFenceOff)
                putS " sdma_rptr="; putd (int (kRd64 scratch sdmaRptrOff))
                putS " gfx_fence="; putx32 (kRd32 scratch gfxFenceOff)
                putS " gfx_rptr_dw="; putd (kRd32 scratch gfxRptrOff); nl ()
                true

// opt/fsc/vega-tile (Gpu.AmdTile): 12-byte VGT1 header, then pairs of
// [opcode, dst, lhs, rhs] and a literal. Only v0..31 and initialized VCC
// can be read. The VMID0 address in s[0:1] and byte offset in v32 are
// inaccessible, and no client word is ever treated as an instruction.
let private assembleTile scratch (file: int64) =
    let length = int (file >>> 16)
    if length < 20 || length > 972 || (length - 12) % 8 <> 0 then None
    else
        fwcfgSel (int (file &&& 0xFFFFL))
        let magic = readLe32 ()
        let result = readLe32 ()
        let expected = readLe32 ()
        let mutable valid = magic = 0x31544756 && result >= 0 && result < 32
        let mutable live = 3 // v0,v1 = local x,y
        let mutable predicate = false
        // Reuse the retired transfer source. 120 pairs take at most 240
        // dwords; address generation and the only store add six more.
        kWr32 scratch sourceOff 0xD2000020 // v_lshl_or_b32 v32,v1,4,v0
        kWr32 scratch (sourceOff + 4<bytes>) 0x04010901
        kWr32 scratch (sourceOff + 8<bytes>) 0x24404082 // v_lshlrev_b32 v32,2,v32
        let mutable pc = sourceOff + 12<bytes>
        let mutable pos = 12
        while valid && pos < length do
            let fields = readLe32 ()
            let imm = readLe32 ()
            let op = fields &&& 255
            let d = (fields >>> 8) &&& 255
            let a = (fields >>> 16) &&& 255
            let b = (fields >>> 24) &&& 255
            let literal = a = 255
            let src = if literal then 255 else 256 + a
            let code =
                match op with
                | 1 -> 0x7E000200 // mov
                | 2 -> 0x68000000 // add_u32
                | 3 -> 0x10000000 // mul_u32_u24
                | 4 -> 0x24000000 // lshlrev_b32
                | 5 -> 0xD2000000 // lshl_or_b32
                | 6 -> 0x7D980000 // cmp_gt_u32
                | 7 -> 0 // cndmask_b32
                | 8 -> 0x02000000 // add_f32
                | 9 -> 0x0A000000 // mul_f32
                | 10 -> 0x14000000 // min_f32
                | 11 -> 0x16000000 // max_f32
                | _ -> -1
            valid <- code <> -1 && d < 32
                     && (literal || (a < 32 && live &&& (1 <<< a) <> 0))
                     && (if op = 1 then b = 0 else b < 32 && live &&& (1 <<< b) <> 0)
                     && (if op = 5 then not literal && imm >= 0 && imm < 32 else literal || imm = 0)
                     && (op <> 6 || d = 0) && (op <> 7 || predicate)
            if valid then
                if op = 5 then
                    kWr32 scratch pc (code ||| d)
                    kWr32 scratch (pc + 4<bytes>) (src ||| ((128 + imm) <<< 9) ||| ((256 + b) <<< 18))
                    pc <- pc + 8<bytes>
                else
                    kWr32 scratch pc (code ||| (d <<< 17) ||| (b <<< 9) ||| src)
                    pc <- pc + 4<bytes>
                    if literal then
                        kWr32 scratch pc imm
                        pc <- pc + 4<bytes>
                if op = 6 then predicate <- true else live <- live ||| (1 <<< d)
            pos <- pos + 8
        if not valid || live &&& (1 <<< result) = 0 then None
        else
            kWr32 scratch pc 0xDC708000 // global_store_dword v32,vResult,s[0:1]
            kWr32 scratch (pc + 4<bytes>) ((result <<< 8) ||| 32)
            kWr32 scratch (pc + 8<bytes>) 0xBF810000
            Some expected

// Graphics ring 0, compute shader type. Only the BSP-owned 1 KiB code
// and output slots are reachable, aligned to the PGM_LO 256-byte unit.
// The caller appends RELEASE_MEM for the SDMA consumer.
let private dispatchTile scratch mc start =
    let entry = dmaRaw (scratchDma mc sourceOff)
    let output = scratchDma mc outputOff
    kWr32 scratch start (pm4 0x58 28<bytes>) // ACQUIRE_MEM: I$, scalar, TCL1, TC
    kWr32 scratch (start + 4<bytes>) 0x28C40000
    kWr32 scratch (start + 8<bytes>) -1
    kWr32 scratch (start + 12<bytes>) 0xFFFFFF
    kWr32 scratch (start + 16<bytes>) 0
    kWr32 scratch (start + 20<bytes>) 0
    kWr32 scratch (start + 24<bytes>) 0x20
    let set2 offset reg a b =
        let p = start + offset
        kWr32 scratch p (pm4 0x76 16<bytes> ||| 2)
        kWr32 scratch (p + 4<bytes>) reg
        kWr32 scratch (p + 8<bytes>) a
        kWr32 scratch (p + 12<bytes>) b
    set2 28<bytes> 0x20C (int (entry >>> 8)) (int (entry >>> 40))
    // 33 VGPRs, 16 SGPRs, IEEE/DX10, no LDS or scratch, two user SGPRs,
    // TGID X/Y/Z, TIDIG_COMP_CNT=1 for local X/Y.
    set2 44<bytes> 0x212 0x00AF0048 0xB84
    set2 60<bytes> 0x240 (dmaLo32 output) (dmaHi32 output)
    kWr32 scratch (start + 76<bytes>) (pm4 0x76 20<bytes> ||| 2)
    kWr32 scratch (start + 80<bytes>) 0x207
    kWr32 scratch (start + 84<bytes>) 16
    kWr32 scratch (start + 88<bytes>) 16
    kWr32 scratch (start + 92<bytes>) 1
    kWr32 scratch (start + 96<bytes>) (pm4 0x15 20<bytes> ||| 2)
    kWr32 scratch (start + 100<bytes>) 1
    kWr32 scratch (start + 104<bytes>) 1
    kWr32 scratch (start + 108<bytes>) 1
    kWr32 scratch (start + 112<bytes>) 0x41 // COMPUTE_SHADER_EN, FORCE_START_AT_000
    kWr32 scratch (start + 116<bytes>) (pm4 0x46 8<bytes> ||| 2)
    kWr32 scratch (start + 120<bytes>) 0x407 // CS_PARTIAL_FLUSH, index 4
    start + 124<bytes>

let private tileMatches scratch expected =
    match expected with
    | None -> bufferMatches scratch outputOff 0
    | Some hash ->
        let mutable actual = 0x811C9DC5
        let mutable off = 0<bytes>
        while off < copyBytes do
            actual <- (actual ^^^ kRd32 scratch (outputOff + off)) * 16777619
            off <- off + 4<bytes>
        actual = hash

// SDMA consumes GFX9 this time. Use the same surface, tile, guard columns
// and queue order as the render-node check in multi/vega-native.
let private emitFrame scratch sdmaMc start (display: Display) =
    let frame = display.Frame
    let tile = scratchDma sdmaMc outputOff
    let fence = scratchDma sdmaMc sdmaFenceOff
    let wait = scratchDma sdmaMc gfxFenceOff
    let pixels = display.Pitch * display.Height
    kWr32 scratch start 0x8000000B // CONST_FILL, dword data, byte count minus one
    kWr32 scratch (start + 4<bytes>) (dmaLo32 frame)
    kWr32 scratch (start + 8<bytes>) (dmaHi32 frame)
    kWr32 scratch (start + 12<bytes>) frameClear
    kWr32 scratch (start + 16<bytes>) (pixels * 4 - 1)
    emitFence scratch (start + 20<bytes>) fence clearFence
    kWr32 scratch (start + 36<bytes>) 0xB0000008 // POLL_REGMEM: memory, equal
    kWr32 scratch (start + 40<bytes>) (dmaLo32 wait)
    kWr32 scratch (start + 44<bytes>) (dmaHi32 wait)
    kWr32 scratch (start + 48<bytes>) tileFence
    kWr32 scratch (start + 52<bytes>) -1
    kWr32 scratch (start + 56<bytes>) 0x0FFF0020
    kWr32 scratch (start + 60<bytes>) 0x40000401 // COPY_LINEAR_SUBWIN, 4-byte elements
    kWr32 scratch (start + 64<bytes>) (dmaLo32 tile)
    kWr32 scratch (start + 68<bytes>) (dmaHi32 tile)
    kWr32 scratch (start + 72<bytes>) (3 ||| (2 <<< 16))
    kWr32 scratch (start + 76<bytes>) (15 <<< 13)
    kWr32 scratch (start + 80<bytes>) 255
    kWr32 scratch (start + 84<bytes>) (dmaLo32 frame)
    kWr32 scratch (start + 88<bytes>) (dmaHi32 frame)
    kWr32 scratch (start + 92<bytes>) ((display.Width - 13) ||| ((display.Height - 11) <<< 16))
    kWr32 scratch (start + 96<bytes>) ((display.Pitch - 1) <<< 13)
    kWr32 scratch (start + 100<bytes>) (pixels - 1)
    kWr32 scratch (start + 104<bytes>) (12 ||| (10 <<< 16))
    kWr32 scratch (start + 108<bytes>) 0
    emitFence scratch (start + 112<bytes>) fence frameFence

let private presentFrame regs did scratch (display: Display) =
    let mutable hash = 0x811C9DC5
    let mutable valid = true
    let mutable y = 0
    while valid && y < display.Height do
        let mutable x = 0
        while valid && x < display.Pitch do
            let expected =
                if x >= display.Width - 13 && x < display.Width && y >= display.Height - 11 then
                    let i = (y - display.Height + 13) * 16 + x - display.Width + 16
                    kRd32 scratch (outputOff + i * 4<bytes>)
                else frameClear
            let pixel = kRd32 display.Pixels ((y * display.Pitch + x) * 4<bytes>)
            valid <- pixel = expected
            if x < display.Width then hash <- (hash ^^^ pixel) * 16777619
            x <- x + 1
        y <- y + 1
    if not valid then
        fail "SDMA frame pixel or padding mismatch"
        false
    else
        let struct (shown, restored) = amdVegaShowAndRestore regs display.Original display.Frame
        if not restored then fail "DCN1 firmware primary restoration failed"
        elif not shown then fail "DCN1 frame did not latch"
        else
            putS "[VEGA-NATIVE] PASS 1002:"; putx16 did
            putS " GFX9->SDMA blocked fill+blit "; putd display.Width; putc 120; putd display.Height
            putS " pitch="; putd (display.Pitch * 4); putS " visible-fnv32="; putx32 hash
            putS " DCN1 flip restored\n"
        shown && restored

let private frameRound regs doorbells scratch sdmaMc gfxMc did (display: Display) tile =
    let start = sdmaSubmitBytes * 2
    let sdmaEnd = start + 128<bytes>
    let gfx = gfxRingOff + gfxSubmitBytes * 2
    let gfxEnd = gfx + gfxSubmitBytes
    emitFrame scratch sdmaMc start display
    let release =
        match tile with
        | Some _ -> dispatchTile scratch gfxMc gfx
        | None ->
            fillBuffer scratch sourceOff 0
            pm4Copy scratch gfx (scratchDma gfxMc sourceOff) (scratchDma gfxMc outputOff)
            gfx + 28<bytes>
    pm4Release scratch release (scratchDma gfxMc gfxFenceOff) tileFence
    pm4Nops scratch (release + 32<bytes>) gfxEnd
    dmaWmb ()
    regWr64 doorbells sdmaBell (int64 sdmaEnd)
    let clearedBy = deadlineInMs 100L<ms>
    while kRd32 scratch sdmaFenceOff = sdmaIndirectFence && not (deadlinePassed clearedBy) do cpuRelax ()
    delayUs 50
    dmaRmb ()
    let corner = ((display.Height - 1) * display.Pitch + display.Width - 1) * 4<bytes>
    if kRd32 scratch sdmaFenceOff <> clearFence || kRd32 scratch gfxFenceOff <> gfxIndirectFence
       || kRd32 display.Pixels corner <> frameClear || not (bufferMatches scratch outputOff repeatMask) then
        reportQueues regs scratch
        fail "SDMA did not stop at GFX9 release dependency"
        false
    else
        regWr32 regs cpWptrLo (dwords (gfxEnd - gfxRingOff))
        let completedBy = deadlineInMs 100L<ms>
        while kRd32 scratch sdmaFenceOff <> frameFence && not (deadlinePassed completedBy) do cpuRelax ()
        dmaRmb ()
        if kRd32 scratch sdmaFenceOff <> frameFence || kRd32 scratch gfxFenceOff <> tileFence
           || not (tileMatches scratch tile && queuesRetired regs scratch sdmaEnd gfxEnd) then
            reportQueues regs scratch
            fail "GFX9 to SDMA frame dependency or retirement"
            false
        else
            match tile with
            | Some expected ->
                putS "[VEGA-NATIVE] GFX9 wave64 16x16 tile-fnv32="; putx32 expected; nl ()
            | None -> ()
            presentFrame regs did scratch display

let private loadGfxFirmware (regs: MmioBase) (name: string) (addr: int<regoff>) (data: int<regoff>) =
    let firmware = selectFirmware (hvFwcfgFile name) 44 0x10009
    if firmware = 0L then
        putS "[VEGA-NATIVE] FAIL missing or invalid GFX 9.1 firmware: "
        putS name
        nl ()
        false
    else
        loadFirmware regs addr data firmware
        true

let private runGfxQueue (regs: MmioBase) (doorbells: MmioBase) (scratch: KPtr)
                        (sdmaMc: DmaAddr) (gfxMc: DmaAddr) (did: int) (display: Display option) =
    let me = regRd32 regs cpMeControl
    if me &&& cpHalt <> cpHalt || regRd32 regs grbmStatus &&& gfxBusy <> 0
       || (regRd32 regs cpRptr ||| regRd32 regs cpWptrLo ||| regRd32 regs cpWptrHi) <> 0 then
        fail "GFX9 ring 0 is not cold and halted"
        false
    else
        let stopped = me ||| cpStop
        regWr32 regs cpMeControl stopped
        delayUs 50
        if loadGfxFirmware regs "opt/fsc/vega-pfp" cpPfpAddr cpPfpData
           && loadGfxFirmware regs "opt/fsc/vega-ce" cpCeAddr cpCeData
           && loadGfxFirmware regs "opt/fsc/vega-me" cpMeAddr cpMeData then
            let ctl = regRd32 regs cpControl
            let delay = regRd32 regs cpWptrDelay
            let vmid = regRd32 regs cpVmid
            let bell = regRd32 regs cpDoorbell
            let baseLo = regRd32 regs cpBaseLo
            let baseHi = regRd32 regs cpBaseHi
            let wbLo = regRd32 regs cpRptrAddrLo
            let wbHi = regRd32 regs cpRptrAddrHi
            let savedScratch = regRd32 regs cpScratch0
            regWr32 regs cpScratch0 (~~~gfxScratchValue)

            // Distinct rings, one shared data page. Each hub addresses the
            // same VRAM through its own VMID 0 framebuffer window.
            let wb = scratchDma gfxMc gfxRptrOff
            let base_ = scratchDma gfxMc gfxRingOff
            regWr32 regs cpWptrDelay 0
            regWr32 regs cpVmid 0
            regWr32 regs cpDoorbell (bell &&& ~~~(1 <<< 30))
            regWr32 regs cpControl (10 ||| (8 <<< 8)) // log2(8192 / 8), RB_BLKSZ = RB_BUFSZ - 2
            regWr32 regs cpRptrAddrLo (dmaLo32 wb)
            regWr32 regs cpRptrAddrHi (dmaHi32 wb)
            regWr32 regs cpBaseLo (int (dmaRaw base_ >>> 8))
            regWr32 regs cpBaseHi (int (dmaRaw base_ >>> 40))
            regWr32 regs cpMeControl (me &&& ~~~cpStop)
            delayUs 50

            let retired =
                crossEngineRound regs doorbells scratch sdmaMc gfxMc did false
                && crossEngineRound regs doorbells scratch sdmaMc gfxMc did true
                && (match display with
                    | Some frame ->
                        let file = hvFwcfgFile "opt/fsc/vega-tile"
                        let tile = if file = 0L then None else assembleTile scratch file
                        if file <> 0L && Option.isNone tile then
                            fail "invalid Vega pixel program"
                            false
                        elif file <> 0L && tileMatches scratch tile then
                            // A skipped DISPATCH_DIRECT must never pass on the
                            // preceding DMA round's already-resident bytes.
                            fail "tile checksum indistinguishable from stale output"
                            false
                        else frameRound regs doorbells scratch sdmaMc gfxMc did frame tile
                    | None -> true)

            regWr32 regs cpMeControl stopped
            delayUs 50
            if regRd32 regs cpMeControl &&& cpHalt <> cpHalt then
                fail "GFX9 CP halt did not latch"
                false
            else
                regWr32 regs cpWptrLo 0
                regWr32 regs cpBaseLo baseLo
                regWr32 regs cpBaseHi baseHi
                regWr32 regs cpRptrAddrLo wbLo
                regWr32 regs cpRptrAddrHi wbHi
                regWr32 regs cpControl ctl
                regWr32 regs cpVmid vmid
                regWr32 regs cpWptrDelay delay
                regWr32 regs cpDoorbell bell
                regWr32 regs cpScratch0 savedScratch
                regWr32 regs cpMeControl me
                regRd32 regs cpMeControl |> ignore // flush posted MMIO
                retired
        else
            regWr32 regs cpMeControl me
            regRd32 regs cpMeControl |> ignore
            false

let private runQueues (regs: MmioBase) (doorbells: MmioBase) (scratch: KPtr)
                      (sdmaMc: DmaAddr) (gfxMc: DmaAddr) (firmware: int64) (did: int) (display: Display option) =
    let rptr = scratchDma sdmaMc sdmaRptrOff
    let ringSizeField = 11 <<< 1 // log2(8192 / 4) in RB_SIZE
    let f32 = regRd32 regs f32Control
    let control = regRd32 regs sdmaControl
    let ibControl = regRd32 regs rbIbControl
    let bellControl = regRd32 regs rbDoorbell
    let bellOffset = regRd32 regs rbDoorbellOffset
    let bellAperture = regRd32 regs doorbellAperture
    let bellRange = regRd32 regs sdmaDoorbellRange
    regWr32 regs f32Control (f32 ||| 1)
    loadFirmware regs ucodeAddr ucodeData firmware

    // This ring and its data live in the posted MMHUB framebuffer window.
    regWr32 regs rbControl ringSizeField
    regWr32 regs rbBaseLo (int (dmaRaw sdmaMc >>> 8))
    regWr32 regs rbBaseHi (int (dmaRaw sdmaMc >>> 40))
    regWr32 regs rbMinorPtrUpdate 1
    regWr64Halves regs rbRptr 0L
    regWr64Halves regs rbWptr 0L
    regWr32 regs rbMinorPtrUpdate 0
    regWr32 regs rbWptrPoll (regRd32 regs rbWptrPoll &&& ~~~5)
    regWr32 regs rbRptrAddrHi (dmaHi32 rptr)
    regWr32 regs rbRptrAddrLo (dmaLo32 rptr)
    regWr32 regs doorbellAperture (bellAperture ||| 1)
    regWr32 regs sdmaDoorbellRange ((bellRange &&& ~~~0x001F0FFC) ||| (4 <<< 16) ||| int sdmaBell)
    regWr32 regs rbDoorbellOffset (int sdmaBell)
    regWr32 regs rbDoorbell (bellControl ||| (1 <<< 28))
    regWr32 regs sdmaControl ((control &&& ~~~0x19) ||| 2) // UTC L1; no TRAP or endian swap
    regWr32 regs rbControl (ringSizeField ||| (1 <<< 12) ||| 1)
    regWr32 regs rbIbControl ((ibControl &&& ~~~0x10) ||| 1)
    regWr32 regs f32Control (f32 &&& ~~~1)

    let retired = runGfxQueue regs doorbells scratch sdmaMc gfxMc did display

    // Stop SDMA even when CP initialization or either submission fails.
    // Wait for SDMA0_STATUS_REG.IDLE (bit 0) to drain in-flight writes before SMU power down.
    regWr32 regs rbControl 0
    regWr32 regs rbIbControl ibControl
    regWr32 regs f32Control (f32 ||| 1)
    let idleDl = deadlineInMs 100L<ms>
    let mutable idle = false
    while not idle && not (deadlinePassed idleDl) do
        let st = regRd32 regs sdmaStatus
        if isOnes32 st then idle <- false
        elif (st &&& 1) <> 0 then idle <- true
        else cpuRelax ()
    regWr32 regs sdmaControl control
    regWr32 regs rbDoorbell bellControl
    regWr32 regs rbDoorbellOffset bellOffset
    regWr32 regs sdmaDoorbellRange bellRange
    regWr32 regs doorbellAperture bellAperture
    let f32Now = regRd32 regs f32Control
    let halted = not (isOnes32 f32Now) && (f32Now &&& 1) <> 0 && idle // flush MMIO & confirm IDLE before power down
    let poweredDown = if halted then sdmaPower regs false else false
    if not halted then fail "SDMA halt/idle did not latch"
    if halted && not poweredDown then fail "SMU refused SDMA power down"
    if retired && halted && poweredDown then
        putS "[VEGA-NATIVE] PASS 1002:"
        putx16 did
        putS " SDMA->GFX9 queues stopped\n"

let private prepareDisplay regs vram visible first =
    let dcnFirst = int64 (regRd32 regs 0xE54C<regoff> &&& 0xFFFFFF) <<< 24
    let dcnLimit = (int64 (regRd32 regs 0xE550<regoff> &&& 0xFFFFFF) + 1L) <<< 24
    match amdReadPrimary regs false 0 visible with
    | Some (struct (off, width, height, pitch)) when width >= 13 && height >= 11 &&
        dcnFirst = first && dcnLimit - first >= int64 queueOffset &&
        visible >= queueOffset + int64 scratchBytes * 1L<bytes> &&
        int64 height * int64 pitch <= int64 (queueOffset - frameOffset) &&
        int64 off + int64 height * int64 pitch <= int64 frameOffset ->
        let pixels = mapWindow vram frameOffset (height * pitch * 1<bytes>)
        if kIsNull pixels then None
        else
            Some { Original = dmaOfDevice (first + int64 off); Frame = dmaOfDevice (first + int64 frameOffset)
                   Pixels = pixels; Width = width; Height = height; Pitch = pitch / 4 }
    | _ -> None

let private runDevice (regs: MmioBase) (doorbells: MmioBase) (vram: Bar) (vramBytes: int64<bytes>) (did: int) =
    let first = int64 (regRd32 regs mmFbBase &&& 0xFFFFFF) <<< 24
    let limit = (int64 (regRd32 regs mmFbTop &&& 0xFFFFFF) + 1L) <<< 24
    let gfxFirst = int64 (regRd32 regs gfxFbBase &&& 0xFFFFFF) <<< 24
    let gfxLimit = (int64 (regRd32 regs gfxFbTop &&& 0xFFFFFF) + 1L) <<< 24
    let reported = int64 (regRd32 regs configMemsize) * 1048576L<bytes>
    let visible = min vramBytes reported
    let strap = regRd32 regs asicStrap
    let rev = (strap >>> 24) &&& 0xF
    if strap &&& 0xFFFF <> did || rev >= 8 then fail "unsupported ASIC revision or strap ID"
    elif visible < int64 scratchBytes * 1L<bytes> || int64 reported > limit - first then
        fail "invalid BAR0/MMHUB aperture"
    elif int64 reported > gfxLimit - gfxFirst
         || (regRd32 regs gfxFbOffset ^^^ regRd32 regs mmFbOffset) &&& 0xFFFFFF <> 0 then
        fail "invalid BAR0/GFXHUB aperture"
    elif (regRd32 regs rbControl ||| regRd32 regs rbIbControl) &&& 1 <> 0 then
        fail "SDMA queue already enabled"
    else
        let show = fwcfgFind "opt/fsc/vega-display" <> 0
        let display = if show then prepareDisplay regs vram visible first else None
        // The headless diagnostic owns the last five visible VRAM pages.
        let offset = if show then queueOffset else visible - int64 scratchBytes * 1L<bytes>
        if show && Option.isNone display then fail "no compatible DCN1 primary or display workspace"
        else
            let scratch = mapWindow vram offset scratchBytes
            let firmwareFile = hvFwcfgFile "opt/fsc/vega-sdma"
            let firmware = selectFirmware firmwareFile 48 0x10004
            if kIsNull scratch then fail "BAR0 scratch mapping unavailable"
            elif firmware = 0L then fail "missing or invalid SDMA 4.1 firmware"
            elif not (fillAperture scratch) then fail "BAR0 aperture readback mismatch"
            elif not (sdmaPower regs true) then fail "SMU refused SDMA power up"
            else
                let sdmaMc = dmaOfDevice (first + int64 offset)
                let gfxMc = dmaOfDevice (gfxFirst + int64 offset)
                runQueues regs doorbells scratch sdmaMc gfxMc firmware did display

let private probe (bdf: Bdf) (did: int) =
    let vram = pciBarOf bdf 0
    let doorbellBar = pciBarOf bdf 2
    let regsBar = pciBarOf bdf 5
    if not (barIs64 vram && barPrefetch vram && barIs64 doorbellBar && barPrefetch doorbellBar
            && barIsMem regsBar && not (barIs64 regsBar) && not (barPrefetch regsBar)) then
        fail "unexpected Vega PCI BAR types"
    elif int64 (barPhys vram) = 0L || int64 (barPhys doorbellBar) = 0L || int64 (barPhys regsBar) = 0L then
        fail "unassigned Vega PCI BAR"
    else
        let vramBytes = barBytes vram
        let doorbellBytes = barBytes doorbellBar
        let regsBytes = barBytes regsBar
        if vramBytes < int64 scratchBytes * 1L<bytes> || doorbellBytes < 4096L<bytes> || regsBytes < 0x6B000L<bytes> then
            fail "Vega PCI BAR too small"
        else
            let regs = mapWindow regsBar 0L<bytes> 0x6B000<bytes>
            let doorbells = mapWindow doorbellBar 0L<bytes> pageBytes
            if kIsNull regs || kIsNull doorbells then fail "Vega register/doorbell mapping unavailable"
            else
                let command = pciRd16 bdf 4<regoff>
                pciEnable bdf true false true
                runDevice (mmioOf (int64 regs)) (mmioOf (int64 doorbells)) vram vramBytes did
                pciWr16 bdf 4<regoff> command

/// Opt-in on the BSP after PCI enumeration and timer calibration, before
/// launching device owners. The optional display round restores the primary.
let boot () =
    if fwcfgFind "opt/fsc/vega-native" <> 0 then
        let raven = pciFindId 0x1002 0x15DD 0
        let entry = if raven >= 0 then raven else pciFindId 0x1002 0x15D8 0
        if entry < 0 then fail "Raven/Picasso PCI function not present"
        else probe (pciEntBdf entry) (pciDeviceOf entry)

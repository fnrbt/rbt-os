/// Pure-F# Freestanding Bare-Metal Apple Silicon M1–M3 Driver Suite (`ArmAppleSoc`).
///
/// Covers:
///   - Apple AICv1 (M1 T8103) & AICv2 (M2/M3 T8112/T8122) dynamic-offset init / enable / ack / eoi
///   - Apple 16 KB DART IOMMU (T8020 M1 + T8110 M2/M3): real 16 KB L1/L2 page tables & TLB invalidation
///   - Apple SART (SARTv2 M1 + SARTv3 M2/M3) DMA allowlist
///   - Apple ASC v4 Mailbox & RTKit protocol handshake (HELLO / EPMAP / STARTEP / IOREPORT / PWR_STATE)
///   - Apple ANS2 NVMe Linear-SQ + NVMMU driver (IDENTIFY, CREATE_IOCQ/IOSQ, READ, WRITE over DART IOVAs)
///   - Apple simple-framebuffer scanout render via ArmSimpleFb
///   - Apple SMC (`MBSE = off1`) clean system power-off over RTKit endpoint 0x20 + SRAM
///
/// Strictly freestanding NoAlloc F#: uint64/bool scalars, while/if, direct calls only. Zero heap/globals.
module ArmAppleSoc

[<Literal>]
let private DtbLimit = 0x200000UL
[<Literal>]
let private MaxSpins = 2000000
[<Literal>]
let private Page16K = 0x4000UL

// Boot info diagnostic slots for Stage 12 ([APPLE]) report: 0xDC0..0xDF8
[<Literal>]
let InfoAppleAicV2    = 0xDC0<bytes>
[<Literal>]
let InfoAppleDartT8110 = 0xDC8<bytes>
[<Literal>]
let InfoAppleRtkit    = 0xDD0<bytes>
[<Literal>]
let InfoAppleNvmeVid  = 0xDD8<bytes>
[<Literal>]
let InfoAppleNvmeRw   = 0xDE0<bytes>
[<Literal>]
let InfoAppleAicIrqs  = 0xDE8<bytes>
[<Literal>]
let InfoAppleFbOk     = 0xDF0<bytes>
[<Literal>]
let InfoAppleSmcKeys  = 0xDF8<bytes>

// ---- Raw MMIO & RAM helpers ----------------------------------------------------

let private rd32 (b: uint64) (off: int) : uint64 =
    uint64 (mmioRd32 (mmioOf (int64 b)) off) &&& 0xFFFFFFFFUL

let private wr32 (b: uint64) (off: int) (v: uint64) : unit =
    mmioWr32 (mmioOf (int64 b)) off (int v)

let private rd64Mmio (b: uint64) (off: int) : uint64 =
    let lo = rd32 b off
    let hi = rd32 b (off + 4)
    lo ||| (hi <<< 32)

let private wr64Mmio (b: uint64) (off: int) (v: uint64) : unit =
    wr32 b off (v &&& 0xFFFFFFFFUL)
    wr32 b (off + 4) (v >>> 32)

let private ramRd8 (at: uint64) : uint64 =
    uint64 (Addr.kRd8 (Addr.kptrOf (int64 at)) 0<bytes>)

let private ramRd16 (at: uint64) : uint64 =
    uint64 (Addr.kRd16 (Addr.kptrOf (int64 at)) 0<bytes>) &&& 0xFFFFUL

let private ramRd32 (at: uint64) : uint64 =
    uint64 (Addr.kRd32 (Addr.kptrOf (int64 at)) 0<bytes>) &&& 0xFFFFFFFFUL

let private ramRd64 (at: uint64) : uint64 =
    uint64 (Addr.kRd64 (Addr.kptrOf (int64 at)) 0<bytes>)

let private ramWr8 (at: uint64) (v: uint64) : unit =
    Addr.kWr8 (Addr.kptrOf (int64 at)) 0<bytes> (int v)

let private ramWr16 (at: uint64) (v: uint64) : unit =
    Addr.kWr16 (Addr.kptrOf (int64 at)) 0<bytes> (int v)

let private ramWr32 (at: uint64) (v: uint64) : unit =
    Addr.kWr32 (Addr.kptrOf (int64 at)) 0<bytes> (int v)

let private ramWr64 (at: uint64) (v: uint64) : unit =
    Addr.kWr64 (Addr.kptrOf (int64 at)) 0<bytes> (int64 v)

let private zeroMem (at: uint64) (bytes: uint64) : unit =
    let mutable o = 0UL
    while o < bytes do
        ramWr64 (at + o) 0UL
        o <- o + 8UL

// ---- AICv1 (M1) & AICv2 (M2/M3) helpers ---------------------------------------

let private aic2MaskSetOff (aicBase: uint64) : int =
    let info3 = rd32 aicBase 0x000C
    let maxIrq = info3 &&& 0xFFFFUL
    let words = maxIrq >>> 5
    // IRQ_CFG(0x2000) + maxIrq*4 + SW_SET(words*4) + SW_CLR(words*4)
    0x2000 + int (maxIrq * 4UL + words * 8UL)

let private aic2MaskClrOff (aicBase: uint64) : int =
    let info3 = rd32 aicBase 0x000C
    let maxIrq = info3 &&& 0xFFFFUL
    let words = maxIrq >>> 5
    0x2000 + int (maxIrq * 4UL + words * 12UL)

let aicInitAny (dtb: uint64) : bool =
    let aicBase = ArmFdtRanges.detectIrqChipBase dtb DtbLimit
    if aicBase = 0UL then false
    elif ArmFdtRanges.isAppleAicV2 dtb DtbLimit then
        let info1 = rd32 aicBase 0x0004
        let nrIrq = info1 &&& 0xFFFFUL
        if nrIrq = 0UL then false
        else
            let msOff = aic2MaskSetOff aicBase
            let words = (nrIrq + 31UL) >>> 5
            let mutable i = 0UL
            while i < words do
                wr32 aicBase (msOff + int (i <<< 2)) 0xFFFFFFFFUL
                i <- i + 1UL
            wr32 aicBase 0x0014 (rd32 aicBase 0x0014 ||| 1UL) // AIC2_CONFIG_ENABLE
            true
    else
        ArmHal.appleAicInit aicBase

let aicEnableIrqAny (dtb: uint64) (irq: uint64) : bool =
    let aicBase = ArmFdtRanges.detectIrqChipBase dtb DtbLimit
    if aicBase = 0UL then false
    elif ArmFdtRanges.isAppleAicV2 dtb DtbLimit then
        wr32 aicBase (0x2000 + int (irq <<< 2)) 0UL // target CPU 0
        ArmHal.appleAicV2Unmask aicBase (aic2MaskClrOff aicBase) irq
    else
        ArmHal.appleAicEnableIrq aicBase irq

let aicAckAny (dtb: uint64) : uint64 =
    let aicBase = ArmFdtRanges.detectIrqChipBase dtb DtbLimit
    if aicBase = 0UL then 0UL
    elif ArmFdtRanges.isAppleAicV2 dtb DtbLimit then
        let evtBase = ArmFdtRanges.detectIrqChipReg1Base dtb DtbLimit
        if evtBase = 0UL then 0UL else ArmHal.appleAicV2Acknowledge evtBase 0
    else
        ArmHal.appleAicAcknowledge aicBase

let aicEoiAny (dtb: uint64) (ev: uint64) : bool =
    let aicBase = ArmFdtRanges.detectIrqChipBase dtb DtbLimit
    if aicBase = 0UL then false
    elif ArmFdtRanges.isAppleAicV2 dtb DtbLimit then
        let evType = ArmHal.appleAicEventType ev
        let evNum = ArmHal.appleAicEventNum ev
        if evType = ArmHal.AicEventHw then
            ArmHal.appleAicV2Unmask aicBase (aic2MaskClrOff aicBase) evNum
        else false
    else
        ArmHal.appleAicEoi aicBase ev

// ---- Apple 16 KB DART IOMMU (T8020 M1 & T8110 M2/M3) --------------------------

let private dartInvalidateSid0 (dartBase: uint64) (isT8110: bool) : bool =
    if isT8110 then
        // DART_T8110_TLB_CMD (0x80): OP_FLUSH_SID(1 << 8) | stream 0
        wr32 dartBase 0x80 (1UL <<< 8)
        let mutable spins = MaxSpins
        while spins > 0 && (rd32 dartBase 0x80 &&& 0x80000000UL) <> 0UL do
            spins <- spins - 1
        spins > 0
    else
        // DART_T8020_STREAM_SELECT (0x34) = bit 0, STREAM_COMMAND (0x20) = INVALIDATE (1 << 20)
        wr32 dartBase 0x34 1UL
        wr32 dartBase 0x20 (1UL <<< 20)
        let mutable spins = MaxSpins
        while spins > 0 && (rd32 dartBase 0x20 &&& 4UL) <> 0UL do
            spins <- spins - 1
        spins > 0

let private dartInitSid0 (dartBase: uint64) (isT8110: bool) (l1Pa: uint64) (l2Pa: uint64) : bool =
    let params1 = rd32 dartBase 0x00
    let pgShift = (params1 >>> 24) &&& 0xFUL
    if pgShift <> 14UL then false // require 16 KB DART granule!
    else
        zeroMem l1Pa Page16K
        zeroMem l2Pa Page16K
        Mem.kFlushFence ()
        if isT8110 then
            wr32 dartBase 0xC00 0xFFFFFFFFUL // ENABLE_STREAMS
            wr32 dartBase 0x104 0UL          // ERROR_MASK = 0
            // T8110 TTBR[0] at 0x1400: VALID(bit0) | ((l1Pa >> 14) << 2)
            let ttbrVal = 1UL ||| ((l1Pa >>> 14) <<< 2)
            wr32 dartBase 0x1400 ttbrVal
            wr32 dartBase 0x1000 1UL         // TCR[0] = TRANSLATE_ENABLE
        else
            wr32 dartBase 0xFC 0xFFFFFFFFUL  // T8020 STREAMS_ENABLE
            // T8020 TTBR[0][0] at 0x200: VALID(bit31) | (l1Pa >> 12)
            let ttbrVal = 0x80000000UL ||| (l1Pa >>> 12)
            wr32 dartBase 0x200 ttbrVal
            wr32 dartBase 0x204 0UL
            wr32 dartBase 0x208 0UL
            wr32 dartBase 0x20C 0UL
            wr32 dartBase 0x100 (1UL <<< 7)  // T8020 TCR[0] = TRANSLATE_ENABLE
        dartInvalidateSid0 dartBase isT8110

let private dartMap16K (dartBase: uint64) (isT8110: bool) (l1Pa: uint64) (l2Pa: uint64) (iova: uint64) (paddr: uint64) : bool =
    let l1Idx = (iova >>> 25) &&& 0x7FFUL
    let l2Idx = (iova >>> 14) &&& 0x7FFUL
    let l1Pte, l2Pte =
        if isT8110 then
            // APPLE_DART2 PTE: (paddr >> 4) & GENMASK(37, 10) | VALID(bit 0) | subpage [0..0xfff]
            let sub = 0x000FFF0000000000UL
            let p1 = ((l2Pa >>> 4) &&& 0x3FFFFFFC00UL) ||| 1UL
            let p2 = sub ||| ((paddr >>> 4) &&& 0x3FFFFFFC00UL) ||| 1UL
            p1, p2
        else
            // APPLE_DART1 PTE: paddr & GENMASK(35, 12) | VALID(bit 0) | SP_DIS(bit 1) | subpage [0..0xfff]
            let sub = 0x000FFF0000000000UL
            let p1 = (l2Pa &&& 0xFFFFFF000UL) ||| 1UL
            let p2 = sub ||| (paddr &&& 0xFFFFFF000UL) ||| 3UL
            p1, p2
    ramWr64 (l1Pa + l1Idx * 8UL) l1Pte
    ramWr64 (l2Pa + l2Idx * 8UL) l2Pte
    Mem.kFlushFence ()
    dartInvalidateSid0 dartBase isT8110

// ---- Apple SART (SARTv2 M1 & SARTv3 M2/M3) ------------------------------------

let private sartAllowRegion (sartBase: uint64) (isV3: bool) (slot: int) (addr: uint64) (size: uint64) : unit =
    let off = slot * 4
    let pShift = addr >>> 12
    let sShift = size >>> 12
    if isV3 then
        wr32 sartBase (0x40 + off) pShift
        wr32 sartBase (0x80 + off) sShift
        wr32 sartBase (0x00 + off) 0xFFUL
    else
        wr32 sartBase (0x40 + off) pShift
        wr32 sartBase (0x00 + off) ((0xFFUL <<< 24) ||| (sShift &&& 0xFFFFFFUL))

// ---- Apple ASC v4 Mailbox & RTKit Handshake -----------------------------------

let private mboxSend (mbox: uint64) (msg0: uint64) (ep: uint64) : bool =
    let mutable spins = MaxSpins
    while spins > 0 && (rd32 mbox 0x110 &&& (1UL <<< 16)) <> 0UL do
        spins <- spins - 1
    if spins = 0 then false
    else
        wr64Mmio mbox 0x800 msg0
        wr64Mmio mbox 0x808 (ep &&& 0xFFFFFFFFUL)
        true

let private mboxWaitRecv (mbox: uint64) (outBuf: uint64) : bool =
    let mutable spins = MaxSpins
    while spins > 0 && (rd32 mbox 0x114 &&& (1UL <<< 17)) <> 0UL do
        spins <- spins - 1
    if spins = 0 then false
    else
        let m0 = rd64Mmio mbox 0x830
        let m1 = rd64Mmio mbox 0x838 &&& 0xFFFFFFFFUL
        ramWr64 outBuf m0
        ramWr64 (outBuf + 8UL) m1
        true

/// Complete RTKit handshake over ASC v4 mailbox (`isWake = true` sends SET_IOP_PWR_STATE(0x220) first).
let private rtkitBoot (mbox: uint64) (isWake: bool) (sartBase: uint64) (isSartV3: bool) (ioreportIova: uint64) (tmpBuf: uint64) : bool =
    if isWake then
        // SET_IOP_PWR_STATE (6) = INIT (0x220)
        if not (mboxSend mbox ((6UL <<< 52) ||| 0x220UL) 0UL) then false
        else true
    else true
    |> fun ok0 ->
        if not ok0 then false
        else
            let mutable iopOn = false
            let mutable apSent = false
            let mutable apOn = false
            let mutable steps = 0
            let mutable ok = true
            while ok && not apOn && steps < 32 do
                steps <- steps + 1
                if not (mboxWaitRecv mbox tmpBuf) then ok <- false
                else
                    let m0 = ramRd64 tmpBuf
                    let ep = ramRd64 (tmpBuf + 8UL) &&& 0xFFUL
                    if ep = 0UL then
                        let ty = (m0 >>> 52) &&& 0xFFUL
                        if ty = 1UL then // HELLO -> HELLO_REPLY (v12)
                            ok <- mboxSend mbox ((2UL <<< 52) ||| (12UL <<< 16) ||| 12UL) 0UL
                        elif ty = 8UL then // EPMAP -> EPMAP_REPLY
                            let baseIdx = (m0 >>> 32) &&& 7UL
                            let isLast = (m0 &&& (1UL <<< 51)) <> 0UL
                            let bm = m0 &&& 0xFFFFFFFFUL
                            let reply =
                                (8UL <<< 52) ||| (baseIdx <<< 32)
                                ||| (if isLast then (1UL <<< 51) else 1UL)
                            ok <- mboxSend mbox reply 0UL
                            // If EP 4 (IOREPORT) is advertised in base 0, start it!
                            if ok && baseIdx = 0UL && (bm &&& (1UL <<< 4)) <> 0UL then
                                ok <- mboxSend mbox ((5UL <<< 52) ||| (4UL <<< 32) ||| 2UL) 0UL
                        elif ty = 7UL then // SET_IOP_PWR_STATE_ACK
                            if (m0 &&& 0xFFUL) = 0x20UL then
                                iopOn <- true
                                if not apSent then
                                    apSent <- true
                                    ok <- mboxSend mbox ((0xBUL <<< 52) ||| 0x20UL) 0UL
                        elif ty = 0xBUL then // SET_AP_PWR_STATE_ACK
                            if (m0 &&& 0xFFUL) = 0x20UL then apOn <- true
                    elif ep = 4UL then
                        // IOREPORT buffer request -> allow in SART & reply with DART-mapped IOVA!
                        let pages = (m0 >>> 44) &&& 0xFFUL
                        let sz = pages <<< 12
                        if sartBase <> 0UL && sz <> 0UL then
                            sartAllowRegion sartBase isSartV3 0 ioreportIova sz
                        let reply = (1UL <<< 52) ||| (pages <<< 44) ||| (ioreportIova &&& 0x00000FFFFFFFFFFFUL)
                        ok <- mboxSend mbox reply 4UL
            ok && iopOn && apOn

// ---- Apple ANS2 NVMe Linear-SQ + NVMMU over 16 KB DART ------------------------

let private nvmePollCq (cqPa: uint64) (cqHead: uint64) (phase: uint64) : uint64 =
    let entry = cqPa + cqHead * 16UL
    let mutable spins = MaxSpins
    let mutable doneFlag = false
    while spins > 0 && not doneFlag do
        let st = ramRd16 (entry + 14UL)
        if (st &&& 1UL) = phase then doneFlag <- true
        else spins <- spins - 1
    if not doneFlag then 0xFFFFUL
    else ramRd16 (entry + 14UL) >>> 1 // status code (0 = success)

let private nvmeSubmitAndWait
    (dtb: uint64) (nvmeBase: uint64) (isAdmin: bool)
    (sqPa: uint64) (tcbPa: uint64) (cqPa: uint64)
    (tag: uint64) (cqHead: uint64) (phase: uint64)
    (opcode: uint64) (nsid: uint64) (prp1: uint64) (prp2: uint64)
    (cdw10: uint64) (cdw11: uint64) (cdw12: uint64) (dmaFlags: uint64)
    (irqCountOut: uint64) : bool =
    let sqe = sqPa + tag * 64UL
    zeroMem sqe 64UL
    ramWr8 sqe opcode
    ramWr16 (sqe + 2UL) tag
    ramWr32 (sqe + 4UL) nsid
    ramWr64 (sqe + 24UL) prp1
    ramWr64 (sqe + 32UL) prp2
    ramWr32 (sqe + 40UL) cdw10
    ramWr32 (sqe + 44UL) cdw11
    ramWr32 (sqe + 48UL) cdw12

    // Populate 128-byte NVMMU TCB
    let tcb = tcbPa + tag * 128UL
    zeroMem tcb 128UL
    ramWr8 (tcb + 1UL) dmaFlags
    ramWr8 (tcb + 2UL) tag
    ramWr16 (tcb + 4UL) (cdw12 &&& 0xFFFFUL)
    ramWr64 (tcb + 24UL) prp1
    ramWr64 (tcb + 32UL) prp2
    Mem.kFlushFence ()

    // Ring Linear SQ doorbell (tag!)
    let sqDb = if isAdmin then 0x2490C else 0x24910
    wr32 nvmeBase sqDb tag

    let st = nvmePollCq cqPa cqHead phase
    // Invalidate NVMMU TCB
    wr32 nvmeBase 0x28118 tag
    let _ = rd32 nvmeBase 0x28120

    // Acknowledge pending AIC NVMe IRQ if raised!
    let ev = aicAckAny dtb
    if ArmHal.appleAicEventType ev = ArmHal.AicEventHw then
        ramWr64 irqCountOut (ramRd64 irqCountOut + 1UL)
        aicEoiAny dtb ev |> ignore

    // Advance CQ head doorbell
    let cqDb = if isAdmin then 0x1004 else 0x100C
    let depth = if isAdmin then 2UL else 64UL
    let nextHead = if cqHead + 1UL >= depth then 0UL else cqHead + 1UL
    wr32 nvmeBase cqDb nextHead
    st = 0UL

// ---- Apple SMC RTKit Client (Read #KEY & Clean Poweroff via MBSE = off1) -------

let private smcExecCmd (mbox: uint64) (cmd: uint64) (key: uint64) (size: uint64) (msgId: uint64) (tmpBuf: uint64) : uint64 =
    let msg =
        (cmd &&& 0xFFUL)
        ||| ((msgId &&& 0xFUL) <<< 12)
        ||| ((size &&& 0xFFUL) <<< 16)
        ||| (key <<< 32)
    if not (mboxSend mbox msg 0x20UL) then 0xFFFFFFFFFFFFFFFFUL
    elif not (mboxWaitRecv mbox tmpBuf) then 0xFFFFFFFFFFFFFFFFUL
    else ramRd64 tmpBuf

let private smcProbeAndReadKeyCount (dtb: uint64) (tmpBuf: uint64) : uint64 =
    let smcMbox = ArmFdtRanges.appleSmcMboxBase dtb DtbLimit
    if smcMbox = 0UL then 0UL
    elif not (rtkitBoot smcMbox true 0UL false 0UL tmpBuf) then 0UL
    elif not (mboxSend smcMbox ((5UL <<< 52) ||| (0x20UL <<< 32) ||| 2UL) 0UL) then 0UL // STARTEP 0x20
    elif not (mboxSend smcMbox 0x17UL 0x20UL) then 0UL // SMC_MSG_INITIALIZE
    elif not (mboxWaitRecv smcMbox tmpBuf) then 0UL
    else
        // Read '#KEY' (0x234B4559)
        let rep = smcExecCmd smcMbox 0x10UL 0x234B4559UL 4UL 1UL tmpBuf
        if rep = 0xFFFFFFFFFFFFFFFFUL || (rep &&& 0xFFUL) <> 0UL then 0UL
        else
            let beCnt = rep >>> 32
            // Swap big-endian u32 -> host count
            ((beCnt &&& 0xFFUL) <<< 24)
            ||| ((beCnt &&& 0xFF00UL) <<< 8)
            ||| ((beCnt &&& 0xFF0000UL) >>> 8)
            ||| ((beCnt &&& 0xFF000000UL) >>> 24)

/// Power off Apple Silicon via SMC (`MBSE = 'off1'`). Called from virt.S at end of boot.
[<NoAllocSysV("arm_apple_power_off")>]
let applePowerOff (dtb: uint64) : uint64 =
    let smcMbox = ArmFdtRanges.appleSmcMboxBase dtb DtbLimit
    let smcSram = ArmFdtRanges.appleSmcSramBase dtb DtbLimit
    if smcMbox = 0UL || smcSram = 0UL then 0UL
    else
        // Write 'off1' (0x6F666631) to SMC SRAM offset 0
        wr32 smcSram 0 0x6F666631UL
        Mem.kFlushFence ()
        // Send SMC_MSG_WRITE_KEY (0x11) for 'MBSE' (0x4D425345), size 4, msgId 2
        let msg = 0x11UL ||| (2UL <<< 12) ||| (4UL <<< 16) ||| (0x4D425345UL <<< 32)
        if mboxSend smcMbox msg 0x20UL then 1UL else 0UL

/// Returns 1UL if running on an Apple Silicon SoC (`apple,aic` / `apple,aic2` + `apple,nvme-ans2`).
[<NoAllocSysV("arm_is_apple_soc")>]
let isAppleSoc (dtb: uint64) : uint64 =
    if ArmFdtRanges.detectIrqChipKind dtb DtbLimit = ArmFdtRanges.IrqAppleAic
       && ArmFdtRanges.appleNvmeBase dtb DtbLimit <> 0UL then 1UL
    else 0UL

/// Stage 12: Full bare-metal Apple Silicon M1–M3 bringup & verification:
///   1. AICv1 / AICv2 HW IRQ enable + ack/eoi
///   2. DART 16 KB (T8020 M1 / T8110 M2) page tables + non-identity IOVA mappings + TLB invalidation
///   3. RTKit + SART handshake on ANS2 coprocessor
///   4. ANS2 NVMe Linear-SQ + NVMMU: IDENTIFY, CREATE_IOCQ/IOSQ, LBA 0 read, LBA 32 write + readback verify
///   5. simple-framebuffer scanout render + pixel readback verify
///   6. SMC RTKit handshake + #KEY count read (ready for clean SMC power-off!)
/// Returns 1UL on full PASS, 0UL on failure.
[<NoAllocSysV("arm_apple_soc")>]
let runAppleSoc (dtb: uint64) (bootInfo: uint64) (scratch: uint64) : uint64 =
    let dartBase = ArmFdtRanges.appleDartBase dtb DtbLimit
    let sartBase = ArmFdtRanges.appleSartBase dtb DtbLimit
    let nvmeBase = ArmFdtRanges.appleNvmeBase dtb DtbLimit
    let ansBase  = ArmFdtRanges.appleAnsCoprocBase dtb DtbLimit
    let ansMbox  = ArmFdtRanges.appleAnsMboxBase dtb DtbLimit
    if dartBase = 0UL || sartBase = 0UL || nvmeBase = 0UL || ansBase = 0UL || ansMbox = 0UL then 0UL
    else
        let isAicV2 = ArmFdtRanges.isAppleAicV2 dtb DtbLimit
        let isDartT8110 = ArmFdtRanges.isAppleDartT8110 dtb DtbLimit
        let isSartV3 = ArmFdtRanges.isAppleSartV3 dtb DtbLimit
        let info = Addr.kptrOf (int64 bootInfo)
        Addr.kWr64 info InfoAppleAicV2 (if isAicV2 then 1L else 0L)
        Addr.kWr64 info InfoAppleDartT8110 (if isDartT8110 then 1L else 0L)

        // Align scratch base up to 16 KB for DART page tables & NVMe queues
        let base16 = (scratch + 0x3FFFUL) &&& 0xFFFFFFFFFFFFC000UL
        let l1Pa      = base16 + 0x00000UL
        let l2Pa      = base16 + 0x04000UL
        let asqPa     = base16 + 0x08000UL
        let acqPa     = base16 + 0x0C000UL
        let iosqPa    = base16 + 0x10000UL
        let iocqPa    = base16 + 0x14000UL
        let asqTcbPa  = base16 + 0x18000UL
        let iosqTcbPa = base16 + 0x1C000UL
        let dmaRdPa   = base16 + 0x20000UL
        let dmaWrPa   = base16 + 0x24000UL
        let iorepPa   = base16 + 0x28000UL
        let tmpBuf    = base16 + 0x2C000UL
        let irqCntPtr = base16 + 0x2C100UL
        let fbDesc    = base16 + 0x2C200UL
        let fbSrc     = base16 + 0x30000UL // 128 KB backbuffer slice

        // Non-identity DART IOVAs (proving real 16 KB DART translation!)
        let asqIova     = 0x10000000UL
        let acqIova     = 0x10004000UL
        let iosqIova    = 0x10008000UL
        let iocqIova    = 0x1000C000UL
        let asqTcbIova  = 0x10010000UL
        let iosqTcbIova = 0x10014000UL
        let dmaRdIova   = 0x10018000UL
        let dmaWrIova   = 0x1001C000UL
        let iorepIova   = 0x10020000UL

        zeroMem asqPa 0x24000UL
        ramWr64 irqCntPtr 0UL

        // 1. Initialize AIC & unmask NVMe IRQ 590
        let aicOk = aicInitAny dtb && aicEnableIrqAny dtb 590UL
        // 2. Initialize 16 KB DART & map all 9 non-identity 16 KB DMA windows
        let dartOk =
            aicOk
            && dartInitSid0 dartBase isDartT8110 l1Pa l2Pa
            && dartMap16K dartBase isDartT8110 l1Pa l2Pa asqIova asqPa
            && dartMap16K dartBase isDartT8110 l1Pa l2Pa acqIova acqPa
            && dartMap16K dartBase isDartT8110 l1Pa l2Pa iosqIova iosqPa
            && dartMap16K dartBase isDartT8110 l1Pa l2Pa iocqIova iocqPa
            && dartMap16K dartBase isDartT8110 l1Pa l2Pa asqTcbIova asqTcbPa
            && dartMap16K dartBase isDartT8110 l1Pa l2Pa iosqTcbIova iosqTcbPa
            && dartMap16K dartBase isDartT8110 l1Pa l2Pa dmaRdIova dmaRdPa
            && dartMap16K dartBase isDartT8110 l1Pa l2Pa dmaWrIova dmaWrPa
            && dartMap16K dartBase isDartT8110 l1Pa l2Pa iorepIova iorepPa

        if not dartOk then 0UL
        else
            // 3. Boot ANS2 coprocessor + RTKit + SART handshake
            wr32 ansBase 0x44 0UL
            wr32 ansBase 0x44 (1UL <<< 4) // APPLE_ANS_COPROC_CPU_CONTROL_RUN
            let rtkitOk = rtkitBoot ansMbox false sartBase isSartV3 iorepIova tmpBuf
            Addr.kWr64 info InfoAppleRtkit (if rtkitOk then 1L else 0L)
            let bootStat = rd32 nvmeBase 0x1300
            if not rtkitOk || bootStat <> 0xDE71CE55UL then 0UL
            else
                // 4. Configure ANS2 NVMe Linear SQ + NVMMU + Admin Queue
                wr32 nvmeBase 0x24908 1UL // LINEAR_SQ_EN
                wr32 nvmeBase 0x1210 (64UL ||| (64UL <<< 16))
                wr32 nvmeBase 0x28100 63UL
                wr32 nvmeBase 0x24 (1UL ||| (1UL <<< 16)) // AQA: depth 2
                wr64Mmio nvmeBase 0x28 asqIova
                wr64Mmio nvmeBase 0x30 acqIova
                wr64Mmio nvmeBase 0x28108 asqTcbIova
                wr64Mmio nvmeBase 0x28110 iosqTcbIova
                // CC: EN=1, MPS=0 (4K), IOSQES=6, IOCQES=4
                wr32 nvmeBase 0x14 (1UL ||| (6UL <<< 16) ||| (4UL <<< 20))
                let mutable spins = MaxSpins
                while spins > 0 && (rd32 nvmeBase 0x1C &&& 1UL) = 0UL do
                    spins <- spins - 1
                if spins = 0 then 0UL
                else
                    // Admin cmd 0: IDENTIFY Controller (CNS=1) -> dmaRdIova
                    let okId = nvmeSubmitAndWait dtb nvmeBase true asqPa asqTcbPa acqPa 0UL 0UL 1UL 0x06UL 0UL dmaRdIova 0UL 1UL 0UL 0UL 1UL irqCntPtr
                    let vid = ramRd16 dmaRdPa
                    Addr.kWr64 info InfoAppleNvmeVid (int64 vid)
                    // Admin cmd 1: CREATE_IOCQ (qid=1, qsize=63, flags=3) -> acq head 1, phase 1
                    let okCq = okId && (vid = 0x106BUL) && nvmeSubmitAndWait dtb nvmeBase true asqPa asqTcbPa acqPa 0UL 1UL 1UL 0x05UL 0UL iocqIova 0UL ((63UL <<< 16) ||| 1UL) 3UL 0UL 0UL irqCntPtr
                    // Admin cmd 2: CREATE_IOSQ (qid=1, qsize=63, flags=1, cqid=1) -> acq head 0, phase 0 (wrapped!)
                    let okSq = okCq && nvmeSubmitAndWait dtb nvmeBase true asqPa asqTcbPa acqPa 0UL 0UL 0UL 0x01UL 0UL iosqIova 0UL ((63UL <<< 16) ||| 1UL) ((1UL <<< 16) ||| 1UL) 0UL 0UL irqCntPtr

                    // IO cmd 0: READ LBA 0 (1 sector) -> dmaRdIova
                    let okRd0 = okSq && nvmeSubmitAndWait dtb nvmeBase false iosqPa iosqTcbPa iocqPa 0UL 0UL 1UL 0x02UL 1UL dmaRdIova 0UL 0UL 0UL 0UL 1UL irqCntPtr
                    let lba0Ok = okRd0 && ramRd32 dmaRdPa = 0x454B4146UL // "FAKE"

                    // IO cmd 1: WRITE LBA 32 (1 sector) from dmaWrIova ("RBT-OS-M1-ANS2-DART-OK!\0")
                    zeroMem dmaWrPa 512UL
                    ramWr64 dmaWrPa 0x4D2D534F2D544252UL       // "RBT-OS-M"
                    ramWr64 (dmaWrPa + 8UL) 0x32534E412D31UL   // "1-ANS2\0\0"
                    ramWr64 (dmaWrPa + 16UL) 0x214B4F2D54524144UL // "DART-OK!"
                    let okWr = lba0Ok && nvmeSubmitAndWait dtb nvmeBase false iosqPa iosqTcbPa iocqPa 1UL 1UL 1UL 0x01UL 1UL dmaWrIova 0UL 32UL 0UL 0UL 2UL irqCntPtr

                    // IO cmd 2: READ LBA 32 back into dmaRdIova & verify exact 3 qwords!
                    zeroMem dmaRdPa 512UL
                    let okRd32 = okWr && nvmeSubmitAndWait dtb nvmeBase false iosqPa iosqTcbPa iocqPa 2UL 2UL 1UL 0x02UL 1UL dmaRdIova 0UL 32UL 0UL 0UL 1UL irqCntPtr
                    let rwMatch =
                        okRd32
                        && ramRd64 dmaRdPa = 0x4D2D534F2D544252UL
                        && ramRd64 (dmaRdPa + 8UL) = 0x32534E412D31UL
                        && ramRd64 (dmaRdPa + 16UL) = 0x214B4F2D54524144UL
                    Addr.kWr64 info InfoAppleNvmeRw (if rwMatch then 1L else 0L)
                    Addr.kWr64 info InfoAppleAicIrqs (int64 (ramRd64 irqCntPtr))

                    // 5. Render to simple-framebuffer via ArmSimpleFb & verify scanout pixel
                    let mutable fbOk = false
                    if ArmSimpleFb.probe dtb DtbLimit fbDesc then
                        // Fill 64x32 tile in fbSrc with distinctive RBT-OS cobalt blue (0xFF2563EB)
                        let mutable i = 0UL
                        while i < 64UL * 32UL do
                            ramWr32 (fbSrc + i * 4UL) 0xFF2563EBUL
                            i <- i + 1UL
                        if ArmSimpleFb.blitRect fbDesc fbSrc 64UL 0UL 0UL 64UL 32UL then
                            let fbBase = ramRd64 (fbDesc + ArmSimpleFb.DescBase)
                            fbOk <- ramRd32 fbBase = 0xFF2563EBUL
                    Addr.kWr64 info InfoAppleFbOk (if fbOk then 1L else 0L)

                    // 6. Wake SMC over RTKit & read #KEY count (prepares SMC for clean power-off!)
                    let smcKeys = smcProbeAndReadKeyCount dtb tmpBuf
                    Addr.kWr64 info InfoAppleSmcKeys (int64 smcKeys)

                    if rwMatch && fbOk && smcKeys > 0UL && ramRd64 irqCntPtr >= 6UL then 1UL
                    else 0UL

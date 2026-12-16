[<AutoOpen>]
module I2cHid

// ============================================================================
// HID over I2C touchpad (Precision Touchpad) on the LPSS I2C controller.
//
// Discovery (tpdDiscover): no AML interpreter yet, so scan the DSDT and the
// SSDTs for a device whose _HID/_CID is PNP0C50 (string or EISAID) and read
// its resources from the static ResourceTemplate buffer in the device body:
// I2cSerialBus (address, speed, controller path), Interrupt (GSI, level /
// polarity) or GpioInt (pin), and the HID descriptor register from the
// _DSM's first integer Return. Fallback: probe common addresses/registers
// (a HID descriptor is accepted only with length 30 and bcdVersion 1.00).
//
// Protocol (HID over I2C 1.00): HID descriptor, SET_POWER ON, RESET and its
// reset-complete interrupt (an empty input report), report descriptor,
// SET_REPORT(feature Input Mode = 3: PTP), then input reports on interrupt.
//
// Interrupt: level / active low (from _CRS) on the IOAPIC. The ISR masks the
// redirection entry, sets a flag and EOIs; the driver process drains input
// reports until the device returns an empty one (line deasserted), then
// unmasks. Reports become input events (input.fs inputPost, evdev-style
// multitouch protocol B like Linux hid-multitouch: contact id -> MT slot,
// MT_TRACKING_ID -1 on lift, MT_TOOL_TYPE palm for confidence 0, BTN,
// MSC_TIMESTAMP, SYN); a monitor proc subscribed to them logs [INPUT] lines.
//
// int32-clean (os/addr.fs): ACPI bytes and buffers are KPtr, TSC spans int64.
// The interrupt stub page and its flag word are KPtr; the stub itself is an
// existing raw stub (sets a flag, wakes a sleeper, no closure call) and
// migrates with the other stubs later. ms (int TSC ticks) stays for ec.fs
// until that is ported; new code uses msTicks.
// ============================================================================

// --- discovery results ----------------------------------------------------
let mutable tpdAddr = 0           // 7-bit I2C address, 0 = none
let mutable tpdSpeed = 0
let mutable tpdDescReg = -1       // HID descriptor register, -1 = unknown
let mutable tpdIrqKind = 0        // 0 none, 1 Interrupt(GSI), 2 GpioInt(pin)
let mutable tpdGsi = -1
let mutable tpdIrqLevel = 1       // 1 level, 0 edge
let mutable tpdIrqLow = 1         // 1 active low
let mutable tpdGpioPin = -1
let mutable tpdCtrlDevfn = -1     // controller devfn from the resource source (QEMU \_SB.PCI0.Sxx)
let mutable tpdCtrlSrcEnd = kptrNull  // the resource source's NUL (AMD: \_SB.I2Cn)
let mutable tpdAcpiVia = 0        // 0 not found, 1 string _HID/_CID, 2 EISAID
let mutable tpdAcpiTable = kptrNull

// I2cSerialBus (large item 0x0E -> 0x8E, serial bus type 1)
let tpdParseI2c (r: KPtr) =
    tpdSpeed <- kRd32 r 12
    tpdAddr <- kRd16 r 16 &&& 0x3FF
    // resource source after the type-specific data: QEMU names the PCI
    // function \_SB.PCI0.Sxx with xx = devfn in hex
    let s = kAdd r (12 + kRd16 r 10)
    let mutable n = 0
    while kRd8 s n <> 0 && n < 64 do
        n <- n + 1
    let e = kAdd s n
    if n >= 4 && kRd8 e 0 = 0 then tpdCtrlSrcEnd <- e
    if n >= 4 && kRd8 e (-3) = 0x53 && kRd8 e (-4) = 0x2E then
        let hexv (c: int) = if c >= 0x41 then c - 0x41 + 10 else c - 0x30
        tpdCtrlDevfn <- (hexv (kRd8 e (-2)) <<< 4) ||| hexv (kRd8 e (-1))

// Extended Interrupt (0x89)
let tpdParseIrq (r: KPtr) =
    let fl = kRd8 r 3
    tpdIrqKind <- 1
    tpdIrqLevel <- if (fl &&& 2) <> 0 then 0 else 1
    tpdIrqLow <- if (fl &&& 4) <> 0 then 1 else 0
    tpdGsi <- kRd32 r 5

// GpioInt (0x8C, connection type 0)
let tpdParseGpioInt (r: KPtr) =
    let fl = kRd16 r 7
    tpdIrqKind <- 2
    tpdIrqLevel <- if (fl &&& 1) <> 0 then 0 else 1
    tpdIrqLow <- if ((fl >>> 1) &&& 3) = 1 then 1 else 0
    tpdGpioPin <- kRd16 r (kRd16 r 14)

let tpdScanResource (p: KPtr) =
    let b = kRd8 p 0
    let len = kRd16 p 1
    if b = 0x8E && tpdAddr = 0 && kRd8 p 5 = 1 && len >= 15 && len < 256 then tpdParseI2c p
    if b = 0x89 && tpdIrqKind = 0 && len >= 6 && len < 64 then tpdParseIrq p
    if b = 0x8C && tpdIrqKind = 0 && kRd8 p 4 = 0 && len >= 22 && len < 256 then tpdParseGpioInt p

// _DSM: first "Return (integer)" (A4 0A b / A4 0B w) = HID descriptor register
let tpdScanDsm (p: KPtr) =
    if tpdDescReg < 0 && kRd8 p 0 = 0xA4 then
        let op = kRd8 p 1
        if op = 0x0A then tpdDescReg <- kRd8 p 2
        if op = 0x0B then tpdDescReg <- kRd16 p 2

let tpdScanDevice () =
    let e = devEndK
    let mutable p = devStartK
    let mutable dsm = 0
    while kDiff e p > 0L do
        tpdScanResource p
        if kRd8 p 0 = 0x5F && kRd8 p 1 = 0x44 && kRd8 p 2 = 0x53 && kRd8 p 3 = 0x4D then dsm <- 1
        if dsm = 1 then tpdScanDsm p
        p <- kAdd p 1

// an ELAN native-protocol touchpad _HID: 0D "ELAN" 4 hex digits 00
// (ELAN0000..ELAN06xx, Linux elan-i2c-ids.h; never with a PNP0C50 _CID)
let elanHex (c: int) = if (c >= 0x30 && c <= 0x39) || (c >= 0x41 && c <= 0x46) then 1 else 0
let elanHidAt (p: KPtr) =
    if kRd8 p 0 = 0x0D && kRd32 p 1 = 0x4E414C45 && kRd8 p 9 = 0 then
        elanHex (kRd8 p 5) * elanHex (kRd8 p 6) * elanHex (kRd8 p 7) * elanHex (kRd8 p 8)
    else 0

// PNP0C50 as a string (0D "PNP0C50" 00) or EISAID (0C D0 41 0C 50): 1 / 2;
// an ELAN native-protocol touchpad: 3
let mutable tpdElanHid = kptrNull // the ELANxxxx string
let tpdHitAt (p: KPtr) =
    if kRd8 p 0 = 0x0D && amlMatchK (kAdd p 1) pnp0c50 = 1 then 1
    elif kRd8 p 0 = 0x0C && kRd32 p 1 = 0x500C41D0 then 2
    elif elanHidAt p = 1 then
        tpdElanHid <- kAdd p 1
        3
    else 0

let tpdScanTable (t: KPtr) =
    let e = kAdd t (kRd32 t 4 - 8)
    let mutable p = kAdd t 36
    while tpdAddr = 0 && kDiff e p > 0L do
        let h = tpdHitAt p
        if h <> 0 then
            if amlEnclosingDeviceK t p = 1 then
                tpdScanDevice ()
                if tpdAddr <> 0 then
                    tpdAcpiVia <- h
                    tpdAcpiTable <- t
        p <- kAdd p 1

// The one discovery entry point (to be replaced by the AML interpreter's
// "devices with _HID/_CID PNP0C50 + decoded _CRS" query).
let tpdDiscover () =
    tpdCollectTables ()
    let mutable i = 0
    while tpdAddr = 0 && i < tpdTableCount do
        tpdScanTable (tpdTableK i)
        i <- i + 1
    putS "[TPD] ACPI: tables="
    putd tpdTableCount
    if tpdAddr <> 0 then
        if tpdAcpiVia = 3 then
            putS " "
            let mutable k = 0
            while k < 8 do
                putc (kRd8 tpdElanHid k)
                k <- k + 1
            putS " (ELAN protocol) via string"
        else
            putS " PNP0C50 via "
            if tpdAcpiVia = 1 then putS "string" else putS "EISAID"
        putS " in "
        putc (kRd8 tpdAcpiTable 0); putc (kRd8 tpdAcpiTable 1); putc (kRd8 tpdAcpiTable 2); putc (kRd8 tpdAcpiTable 3)
        putS " i2c=0x"
        putx8 tpdAddr
        putS " speed="
        putd tpdSpeed
        putS " ctrl-devfn="
        putd tpdCtrlDevfn
        putS " desc-reg="
        putd tpdDescReg
        putS " irq-kind="
        putd tpdIrqKind
        putS " gsi="
        putd tpdGsi
        putS " gpio-pin="
        putd tpdGpioPin
        putS " level="
        putd tpdIrqLevel
        putS " low="
        putd tpdIrqLow
    else putS " no PNP0C50 or ELAN device (static scan)"
    nl ()

// --- HID over I2C ---------------------------------------------------------
let mutable hidLen = 0
let mutable hidBcd = 0
let mutable hidRdLen = 0
let mutable hidRdReg = 0
let mutable hidInReg = 0
let mutable hidMaxIn = 0
let mutable hidOutReg = 0
let mutable hidCmdReg = 0
let mutable hidDataReg = 0
let mutable hidVid = 0
let mutable hidPid = 0
let mutable hidVer = 0
let mutable hidRdesc = kptrNull   // report descriptor copy (outside the GC heap)
let mutable hidInBuf = kptrNull   // input report buffer

let rd16 (p: KPtr) (off: int) = kRd8 p off ||| (kRd8 p (off + 1) <<< 8)

// read len bytes from a 16-bit register into i2cRBuf
let hidRegRead (reg: int) (len: int) =
    i2cWBuf.[0] <- reg &&& 0xFF
    i2cWBuf.[1] <- (reg >>> 8) &&& 0xFF
    i2cXfer tpdAddr 2 len

let hidTryDesc (reg: int) =
    let r = hidRegRead reg 30
    if r = 0 && rd16 i2cRBufK 0 = 30 && rd16 i2cRBufK 2 = 0x0100 then 1 else 0

let hidLoadDesc () =
    let b = i2cRBufK
    hidLen <- rd16 b 0
    hidBcd <- rd16 b 2
    hidRdLen <- rd16 b 4
    hidRdReg <- rd16 b 6
    hidInReg <- rd16 b 8
    hidMaxIn <- rd16 b 10
    hidOutReg <- rd16 b 12
    hidCmdReg <- rd16 b 16
    hidDataReg <- rd16 b 18
    hidVid <- rd16 b 20
    hidPid <- rd16 b 22
    hidVer <- rd16 b 24

[<Immutable>]
let tpdProbeAddrs : int[] = [| 0x2C; 0x15; 0x2A; 0x20; 0x10; 0x38; 0x5D; 0x24 |]
[<Immutable>]
let tpdProbeRegs : int[] = [| 0x20; 0x01; 0x00 |]

// Find the HID descriptor: ACPI register first, then the common ones; with
// no ACPI device, probe the common addresses too. 1 = found.
let hidFindDesc () =
    let mutable ok = 0
    if tpdAddr <> 0 && tpdDescReg >= 0 then ok <- hidTryDesc tpdDescReg
    let mutable i = 0
    while ok = 0 && tpdAddr <> 0 && i < Array.length tpdProbeRegs do
        tpdDescReg <- tpdProbeRegs.[i]
        ok <- hidTryDesc tpdDescReg
        i <- i + 1
    let mutable a = 0
    while ok = 0 && tpdAcpiVia = 0 && a < Array.length tpdProbeAddrs do
        tpdAddr <- tpdProbeAddrs.[a]
        let mutable j = 0
        while ok = 0 && j < Array.length tpdProbeRegs do
            tpdDescReg <- tpdProbeRegs.[j]
            ok <- hidTryDesc tpdDescReg
            j <- j + 1
        a <- a + 1
    if ok = 1 then hidLoadDesc ()
    ok

// command register write: [cmd lo, cmd hi, b0, b1] + extra bytes already in i2cWBuf[4..]
let hidCommand (op: int) (arg: int) (extra: int) =
    i2cWBuf.[0] <- hidCmdReg &&& 0xFF
    i2cWBuf.[1] <- (hidCmdReg >>> 8) &&& 0xFF
    i2cWBuf.[2] <- arg &&& 0xFF
    i2cWBuf.[3] <- op &&& 0x0F
    i2cXfer tpdAddr (4 + extra) 0

let hidSetPower (on: int) = hidCommand 0x08 (if on = 1 then 0 else 1) 0
let hidReset () = hidCommand 0x01 0 0

// SET_REPORT(feature, id, value bytes in i2cWBuf from index 9) -- payload = id + n bytes
let hidSetFeature (id: int) (n: int) =
    i2cWBuf.[4] <- hidDataReg &&& 0xFF
    i2cWBuf.[5] <- (hidDataReg >>> 8) &&& 0xFF
    i2cWBuf.[6] <- (3 + n) &&& 0xFF
    i2cWBuf.[7] <- 0
    i2cWBuf.[8] <- id
    hidCommand 0x03 (0x30 ||| (id &&& 0x0F)) (5 + n)

// GET_REPORT(feature, id): command then read the data register (length-prefixed)
let hidGetFeature (id: int) (len: int) =
    i2cWBuf.[0] <- hidCmdReg &&& 0xFF
    i2cWBuf.[1] <- (hidCmdReg >>> 8) &&& 0xFF
    i2cWBuf.[2] <- 0x30 ||| (id &&& 0x0F)
    i2cWBuf.[3] <- 0x02
    i2cWBuf.[4] <- hidDataReg &&& 0xFF
    i2cWBuf.[5] <- (hidDataReg >>> 8) &&& 0xFF
    i2cXfer tpdAddr 6 len

// --- report descriptor parser (just the PTP fields) -----------------------
let maxFingers = 10
// per finger: bit offset (in the report, after the report ID) and size
[<PerProc>]
let fTipOff : int[] = Array.zeroCreate 10
[<PerProc>]
let fConfOff : int[] = Array.zeroCreate 10
[<PerProc>]
let fIdOff : int[] = Array.zeroCreate 10
[<PerProc>]
let fIdSize : int[] = Array.zeroCreate 10
[<PerProc>]
let fXOff : int[] = Array.zeroCreate 10
[<PerProc>]
let fXSize : int[] = Array.zeroCreate 10
[<PerProc>]
let fYOff : int[] = Array.zeroCreate 10
[<PerProc>]
let fYSize : int[] = Array.zeroCreate 10
let mutable fingers = 0
let mutable touchId = -1          // input report with Contact Count
let mutable ccOff = -1
let mutable ccSize = 0
let mutable scanOff = -1
let mutable scanSize = 0
let mutable btnOff = -1
let mutable inputModeId = -1      // feature report with Input Mode
let mutable contactMaxId = -1
let mutable contactMaxOff = 0
let mutable contactMaxSize = 0
let mutable xMax = 0
let mutable yMax = 0
let mutable xPhys = 0
let mutable yPhys = 0
let mutable xExp = 0
let mutable xUnit = 0

// parser state
let mutable pPage = 0
let mutable pLMax = 0
let mutable pPMax = 0
let mutable pExp = 0
let mutable pUnit = 0
let mutable pSize = 0
let mutable pCount = 0
let mutable pId = 0
[<PerProc>]
let usages : int[] = Array.zeroCreate 64
let mutable nUsages = 0
let mutable usageMin = -1
let mutable usageMax = -1
[<PerProc>]
let inBits : int[] = Array.zeroCreate 256      // bit offset per input report id
[<PerProc>]
let featBits : int[] = Array.zeroCreate 256
let mutable depth = 0
let mutable fingerDepth = -1                   // collection depth of the current finger collection
let mutable curFinger = -1
let mutable fingerUsed = 0                     // current finger already got a field in this report

let pUsage (i: int) =
    if i < nUsages then usages.[i]
    elif usageMin >= 0 then usageMin + i
    elif nUsages > 0 then usages.[nUsages - 1]
    else 0

let pFull (u: int) = if u > 0xFFFF then u else (pPage <<< 16) ||| u

let pInputField (u: int) (off: int) =
    if u = 0x0D0054 then
        touchId <- pId
        ccOff <- off
        ccSize <- pSize
    if u = 0x0D0056 then
        scanOff <- off
        scanSize <- pSize
    if u = 0x090001 && pId = touchId then btnOff <- off
    if curFinger >= 0 && curFinger < maxFingers then
        if u = 0x0D0042 then fTipOff.[curFinger] <- off
        if u = 0x0D0047 then fConfOff.[curFinger] <- off
        if u = 0x0D0051 then
            fIdOff.[curFinger] <- off
            fIdSize.[curFinger] <- pSize
        if u = 0x010030 then
            fXOff.[curFinger] <- off
            fXSize.[curFinger] <- pSize
            xMax <- pLMax
            xPhys <- pPMax
            xExp <- pExp
            xUnit <- pUnit
        if u = 0x010031 then
            fYOff.[curFinger] <- off
            fYSize.[curFinger] <- pSize
            yMax <- pLMax
            yPhys <- pPMax

let pInput (flags: int) =
    let mutable i = 0
    while i < pCount do
        let off = inBits.[pId] + i * pSize
        if (flags &&& 1) = 0 then pInputField (pFull (pUsage i)) off
        i <- i + 1
    inBits.[pId] <- inBits.[pId] + pCount * pSize

let pFeature () =
    let mutable i = 0
    while i < pCount do
        let u = pFull (pUsage i)
        if u = 0x0D0052 then inputModeId <- pId
        if u = 0x0D0055 then
            contactMaxId <- pId
            contactMaxOff <- featBits.[pId] + i * pSize
            contactMaxSize <- pSize
        i <- i + 1
    featBits.[pId] <- featBits.[pId] + pCount * pSize

let pCollection (kind: int) =
    let u = pFull (pUsage 0)
    depth <- depth + 1
    if kind = 2 && u = 0x0D0022 then
        fingerDepth <- depth
        curFinger <- curFinger + 1
        if curFinger + 1 > fingers then fingers <- curFinger + 1

let pEndCollection () =
    if depth = fingerDepth then
        fingerDepth <- -1
    depth <- depth - 1

let pClearLocals () =
    nUsages <- 0
    usageMin <- -1
    usageMax <- -1

let sext (v: int) (size: int) =
    if size = 1 && v >= 0x80 then v - 0x100
    elif size = 2 && v >= 0x8000 then v - 0x10000
    elif size = 4 then
        // portable: fsc reads the 4 bytes zero-extended, int32 already wraps
        let u = int64 v &&& 0xFFFFFFFFL
        int (if u >= 0x80000000L then u - 0x100000000L else u)
    else v

let pMain (tag: int) (v: int) =
    if tag = 8 then pInput v
    if tag = 0xB then pFeature ()
    if tag = 0xA then pCollection v
    if tag = 0xC then pEndCollection ()
    if tag = 9 then ()
    pClearLocals ()

let pGlobal (tag: int) (v: int) (size: int) =
    if tag = 0 then pPage <- v
    if tag = 2 then pLMax <- sext v size
    if tag = 4 then pPMax <- sext v size
    if tag = 5 then pExp <- (if v >= 8 then v - 16 else v)
    if tag = 6 then pUnit <- v
    if tag = 7 then pSize <- v
    if tag = 8 then
        pId <- v &&& 0xFF
        // a new touch report starts the finger numbering again
        if curFinger >= 0 && fingerDepth < 0 then curFinger <- -1
    if tag = 9 then pCount <- v

let pLocal (tag: int) (v: int) (size: int) =
    let full = if size = 4 then v else v
    if tag = 0 && nUsages < 64 then
        usages.[nUsages] <- full
        nUsages <- nUsages + 1
    if tag = 1 then usageMin <- full
    if tag = 2 then usageMax <- full

let pItemValue (p: KPtr) (off: int) (size: int) =
    if size = 1 then kRd8 p off
    elif size = 2 then rd16 p off
    elif size = 4 then kRd32 p off
    else 0

let hidParse (rd: KPtr) (len: int) =
    let mutable p = 0
    while p < len do
        let b = kRd8 rd p
        if b = 0xFE then p <- p + 3 + kRd8 rd (p + 1)
        else
            let size = if (b &&& 3) = 3 then 4 else b &&& 3
            let typ = (b >>> 2) &&& 3
            let tag = b >>> 4
            let v = pItemValue rd (p + 1) size
            if typ = 0 then pMain tag v
            if typ = 1 then pGlobal tag v size
            if typ = 2 then pLocal tag v size
            p <- p + 1 + size

// --- report field access ----------------------------------------------------
let getBits (buf: KPtr) (off: int) (size: int) =
    let mutable v = 0
    let mutable i = 0
    while i < size do
        let bit = off + i
        if ((kRd8 buf (bit >>> 3) >>> (bit &&& 7)) &&& 1) <> 0 then v <- v ||| (1 <<< i)
        i <- i + 1
    v

// --- interrupt ----------------------------------------------------------------
let tpdVector = 0x46
let mutable tpdIrqFlag = kptrNull // stub page + 2048: [+0] flag set by the ISR, [+4] waiter
let mutable tpdIrqOn = 0
let mutable tpdIoapicIdx = -1
let mutable tpdRedir = 0          // unmasked redirection low dword
let mutable tpdIrqCount = 0

let le32 (v: int64) (k: int) = int ((v >>> (8 * k)) &&& 0xFFL)

// push rax; push rcx; [flag] = 1; IOAPIC[sel] |= MASK; [EOI] = 0; pop; iretq
// The IOAPIC index register (IOREGSEL) is saved and restored around the mask:
// the interrupt can land between another ioapicWrite's index and data writes,
// which would otherwise write that value into this entry (1-CPU stalls).
// (32-bit absolute addresses: the flag page and the IOAPIC/LAPIC are below 4 GiB)
let tpdBuildIsr (pg: KPtr) (flagK: KPtr) (sel32: int) =
    let eoi = 0xFEE000B0L
    let io = int64 ioapicBase
    let flag = int64 flagK
    let sel = int64 sel32
    // flag word = 1, then wake a sync (WaitFlag flag) waiter: [flag+4] holds
    // its procState address; SLEEPING -> READY with lock cmpxchg (never a
    // plain store: the proc may not have gone to sleep yet).
    let code = [| 0x50; 0x51; 0x52
                  0xB9; le32 flag 0; le32 flag 1; le32 flag 2; le32 flag 3
                  0xC7; 0x01; 0x01; 0x00; 0x00; 0x00
                  0x8B; 0x51; 0x04                         // mov edx, [rcx+4]
                  0x85; 0xD2                               // test edx, edx
                  0x74; 0x0E                               // jz +14
                  0xB8; 0x03; 0x00; 0x00; 0x00             // mov eax, PROC_SLEEPING
                  0xB9; 0x01; 0x00; 0x00; 0x00             // mov ecx, PROC_READY
                  0xF0; 0x0F; 0xB1; 0x0A                   // lock cmpxchg [rdx], ecx
                  0xB9; le32 io 0; le32 io 1; le32 io 2; le32 io 3
                  0x8B; 0x11                               // mov edx, [rcx]: save IOREGSEL
                  0xC7; 0x01; le32 sel 0; le32 sel 1; le32 sel 2; le32 sel 3
                  0x8B; 0x41; 0x10
                  0x0D; 0x00; 0x00; 0x01; 0x00
                  0x89; 0x41; 0x10
                  0x89; 0x11                               // mov [rcx], edx: restore it
                  0xB9; le32 eoi 0; le32 eoi 1; le32 eoi 2; le32 eoi 3
                  0x31; 0xC0
                  0x89; 0x01
                  0x5A; 0x59; 0x58; 0x48; 0xCF |]
    let mutable i = 0
    while i < Array.length code do
        kWr8 pg i code.[i]
        i <- i + 1

let tpdUnmask () =
    if tpdIrqOn = 1 then
        let ifOn = cpuIfEnabled ()
        cpuCli ()
        ioapicWrite (0x10 + tpdIoapicIdx * 2) tpdRedir
        if ifOn <> 0 then cpuSti ()

// Route the touchpad GSI (level/low from _CRS) to tpdVector, masked.
// Route a GSI (level/edge, polarity) to tpdVector through the mask-in-ISR stub.
let tpdRouteGsi (gsi: int) (level: int) (low: int) =
    ioapicInit ()
    let idx = gsi - acpiIoapicGsiBase
    let pg = pageAllocContiguousK 1
    if ioapicBase <> 0 && int64 pg <> 0L && idx >= 0 && idx <= ioapicMaxRedir then
        kZero pg 4096
        tpdIrqFlag <- kAdd pg 2048
        tpdBuildIsr pg tpdIrqFlag (0x10 + idx * 2)
        idtSetEntry tpdVector (int (int64 pg))     // LEGACY: idt API takes int
        tpdIoapicIdx <- idx
        let pol = if low = 1 then 1 <<< 13 else 0
        let trig = if level = 1 then 1 <<< 15 else 0
        tpdRedir <- tpdVector ||| pol ||| trig
        ioapicWrite (0x10 + idx * 2) (1 <<< 16)
        ioapicWrite (0x11 + idx * 2) ((getLapicId () &&& 0xFF) <<< 24)
        ioapicWrite (0x10 + idx * 2) (tpdRedir ||| (1 <<< 16))
        tpdIrqOn <- 1
    putS "[TPD] irq: gsi="
    putd gsi
    putS " ioapic-pin="
    putd idx
    putS " vector="
    putx8 tpdVector
    if level = 1 then putS " level" else putS " edge"
    if low = 1 then putS " active-low" else putS " active-high"
    if tpdIrqKind = 2 && agOn = 1 then putS " (AMD GPIO controller, touchpad on its pin)"
    if tpdIrqKind = 2 && agOn = 0 then putS " (PCH GPIO controller, touchpad on its pad)"
    if tpdIrqOn = 1 then putS " routed\n" else putS " NOT routed (polling)\n"

let tpdIrqSetup () =
    if tpdIrqKind = 1 then tpdRouteGsi tpdGsi tpdIrqLevel tpdIrqLow
    if tpdIrqKind = 2 then
        if agSetup tpdGpioPin tpdIrqLevel tpdIrqLow = 1 then tpdRouteGsi agGsi agLevel agLow
        elif gpioSetup tpdGpioPin tpdIrqLevel tpdIrqLow = 1 then tpdRouteGsi gpioGsi gpioIrqLevel gpioIrqLow
        else putS "[TPD] irq: GpioInt pin unusable, polling\n"

// After the device was drained: GPIO mode acks the pad (level: re-latches if
// the device still asserts), then the IOAPIC entry is unmasked.
let tpdIrqDone () =
    if tpdIrqKind = 2 then
        if agOn = 1 then agAck () else gpioAck ()
        gpEvents <- gpEvents + 1
    tpdUnmask ()

let ms (n: int) = n * 1000 * (if tscPerUs > 0 then tscPerUs else 1000)

// Timed wait on an ISR/producer flag word: sync (WaitFlag flag) with a
// timeout (sync returns NOT_READY at the deadline since L's proc.fs fix).
// The ISR stubs and flagSignal wake the sleeper.  flag = 0: just sleep.
// 1 = flag was set (cleared now), 0 = timed out.
let waitFlagFor (flag: KPtr) (timeoutMs: int) =
    if int64 flag = 0L then
        let _ = syncUs Never (timeoutMs * 1000)
        0
    else
        // LEGACY: WaitFlag takes the flag's address as an int (proc.fs)
        let r = syncUs (WaitFlag (int (int64 flag))) (timeoutMs * 1000)
        if r = NOT_READY then 0 else 1

// Producer side for a proc-to-proc flag: set it, then wake the waiter
// (SLEEPING -> READY under schedLock, as ringTryWriteWake does).
let flagSignal (flag: KPtr) =
    kWr32 flag 0 1
    spinLock schedLock
    let st = kptrOf (int64 (kRd32 flag 4) &&& 0xFFFFFFFFL)
    if int64 st <> 0L && kRd64 st 0 = int64 PROC_SLEEPING then kWr64 st 0 (int64 PROC_READY)
    spinUnlock schedLock

// wait for the touchpad interrupt (without one: poll every timeoutMs)
let tpdWaitIrq (timeoutMs: int) =
    if tpdIrqOn = 1 then
        let r = waitFlagFor tpdIrqFlag timeoutMs
        if r > 0 then tpdIrqCount <- tpdIrqCount + 1
        r
    else
        let _ = waitFlagFor kptrNull timeoutMs
        1

// --- input reports -> pointer queue -----------------------------------------
let mutable tpdDevId = 0
let mutable tpdFrames = 0
let mutable tpdPrevBtn = 0
let mutable tpdEmpty = 0
let mutable tpdBadReports = 0

// MT slots keyed by contact id (cid + 1; 0 = free), like input_mt_get_slot_by_key
[<PerProc>]
let tpdSlotKey : int[] = Array.zeroCreate 16
let tpdSlotFor (cid: int) (alloc: int) =
    let mutable s = -1
    let mutable i = 0
    while i < 16 do
        if s < 0 && tpdSlotKey.[i] = cid + 1 then s <- i
        i <- i + 1
    if s < 0 && alloc = 1 then
        i <- 0
        while i < 16 do
            if s < 0 && tpdSlotKey.[i] = 0 then s <- i
            i <- i + 1
        if s >= 0 then tpdSlotKey.[s] <- cid + 1
    s

let tpdContact (rep: KPtr) (f: int) =
    let tip = getBits rep fTipOff.[f] 1
    let conf = getBits rep fConfOff.[f] 1
    let cid = getBits rep fIdOff.[f] fIdSize.[f]
    let x = getBits rep fXOff.[f] fXSize.[f]
    let y = getBits rep fYOff.[f] fYSize.[f]
    // a lifted contact that was never down has no slot: dropped, as Linux does
    let s = tpdSlotFor cid tip
    if s >= 0 then
        inputPost INPUT_ABS tpdDevId ABS_MT_SLOT s
        inputPost INPUT_ABS tpdDevId ABS_MT_TRACKING_ID (if tip = 1 then cid else -1)
        inputPost INPUT_ABS tpdDevId ABS_MT_POSITION_X x
        inputPost INPUT_ABS tpdDevId ABS_MT_POSITION_Y y
        inputPost INPUT_ABS tpdDevId ABS_MT_TOOL_TYPE (if conf = 1 then MT_TOOL_FINGER else MT_TOOL_PALM)
        if tip = 0 then tpdSlotKey.[s] <- 0

let tpdTouchReport (rep: KPtr) =
    let cc = if ccOff >= 0 then getBits rep ccOff ccSize else fingers
    let n = if cc > fingers then fingers else cc
    let mutable f = 0
    while f < n do
        tpdContact rep f
        f <- f + 1
    let btn = if btnOff >= 0 then getBits rep btnOff 1 else 0
    inputPost INPUT_BTN tpdDevId 0 btn
    tpdPrevBtn <- btn
    let st = if scanOff >= 0 then getBits rep scanOff scanSize else 0
    inputPost INPUT_MSC tpdDevId MSC_TIMESTAMP st
    inputPost INPUT_SYN tpdDevId 0 n
    tpdFrames <- tpdFrames + 1

// read one input report; 0 = empty (device idle), 1 = got one, -1 = I2C error
let tpdReadInput () =
    let r = i2cXfer tpdAddr 0 hidMaxIn
    if r <> 0 then -1
    else
        let len = rd16 i2cRBufK 0
        if len = 0 || len = 0xFFFF then
            tpdEmpty <- tpdEmpty + 1
            0
        else
            let id = kRd8 i2cRBufK 2
            if id = touchId then tpdTouchReport (kAdd i2cRBufK 3)
            else tpdBadReports <- tpdBadReports + 1
            1

let tpdDrain () =
    let mutable more = 1
    let mutable g = 0
    while more = 1 && g < 64 do
        inputBackoff ()
        more <- tpdReadInput ()
        g <- g + 1
    tpdIrqDone ()

// --- bring-up -----------------------------------------------------------------
let tpdRes () =
    // units per mm from the X logical/physical range (unit cm, exponent -1/-2)
    if xPhys <= 0 then 0
    elif xExp = -2 then (xMax * 10) / xPhys
    elif xExp = -1 then xMax / xPhys
    else 0

let tpdReportLayout () =
    putS "[TPD] report: touch id="
    putd touchId
    putS " fingers="
    putd fingers
    putS " x-max="
    putd xMax
    putS " y-max="
    putd yMax
    putS " res="
    putd (tpdRes ())
    putS " contact-count@"
    putd ccOff
    putS " button@"
    putd btnOff
    putS " input-mode-feature="
    putd inputModeId
    putS " contact-max-feature="
    putd contactMaxId
    nl ()

let tpdHidReport () =
    putS "[TPD] HID descriptor @0x"
    putx16 tpdDescReg
    putS ": "
    putx16 hidVid
    putc 58
    putx16 hidPid
    putS " v"
    putx16 hidVer
    putS " rdesc="
    putd hidRdLen
    putS " max-input="
    putd hidMaxIn
    putS " cmd=0x"
    putx16 hidCmdReg
    putS " data=0x"
    putx16 hidDataReg
    nl ()

// RESET and its completion: an empty input report with the interrupt
let tpdResetHandshake () =
    let _ = hidSetPower 1
    delayUs 1000
    let r = hidReset ()
    tpdUnmask ()
    let w = tpdWaitIrq 1000
    let e = tpdReadInput ()
    tpdIrqDone ()
    putS "[TPD] reset: cmd="
    putd r
    putS " irq="
    putd w
    putS " sentinel="
    if e = 0 then putS "ok" else putS "MISSING"
    nl ()

let tpdLoadRdesc () =
    hidRdesc <- pageAllocContiguousK 2
    i2cSetRBuf hidRdesc
    let r = hidRegRead hidRdReg hidRdLen
    i2cSetRBuf hidInBuf
    if r = 0 then
        hidParse hidRdesc hidRdLen
        1
    else 0

let tpdContactMax () =
    if contactMaxId >= 0 then
        let r = hidGetFeature contactMaxId 8
        if r = 0 then getBits (kAdd i2cRBufK 3) contactMaxOff contactMaxSize else 0
    else 0

let tpdSetPtpMode () =
    if inputModeId >= 0 then
        i2cWBuf.[9] <- 3
        let r = hidSetFeature inputModeId 1
        putS "[TPD] input mode -> PTP (feature "
        putd inputModeId
        putS "): "
        putd r
        nl ()

let tpdInit () =
    tpdDiscover ()
    lpssWantDevfn <- tpdCtrlDevfn
    // an AMDI0010 platform controller named by the resource source, else LPSS
    let ctl = if amdI2cStart tpdCtrlSrcEnd = 1 then 1 else lpssI2cStart ()
    if ctl = 0 then 0
    elif tpdAcpiVia = 3 then 2      // ELAN native protocol: elan_i2c.fs takes over
    else
        hidInBuf <- i2cRBufK
        if hidFindDesc () = 0 then
            putS "[TPD] no HID-over-I2C descriptor found\n"
            0
        else
            tpdHidReport ()
            tpdIrqSetup ()
            tpdResetHandshake ()
            if tpdLoadRdesc () = 0 then
                putS "[TPD] report descriptor read failed\n"
                0
            else
                tpdReportLayout ()
                let cmax = tpdContactMax ()
                tpdDevId <- inputDevRegister 1 xMax yMax (tpdRes ()) (tpdRes ()) cmax
                putS "[TPD] touchpad registered as input device "
                putd tpdDevId
                putS " max-contacts="
                putd cmax
                nl ()
                tpdSetPtpMode ()
                1

let tpdStatus () =
    putS "[TPD] status: frames="
    putd tpdFrames
    putS " irqs="
    putd tpdIrqCount
    putS " empty="
    putd tpdEmpty
    putS " other-reports="
    putd tpdBadReports
    putS " i2c xfers="
    putd i2cXfers
    putS " aborts="
    putd i2cAborts
    putS " timeouts="
    putd i2cTimeouts
    putS " dropped="
    putd (inputDroppedAll ())
    nl ()

// --- input monitor: the pointer queue as [INPUT] log lines ---------------------
[<PerProc>]
let monX : int[] = Array.zeroCreate 16
[<PerProc>]
let monY : int[] = Array.zeroCreate 16
[<PerProc>]
let monTip : int[] = Array.zeroCreate 16
[<PerProc>]
let monCid : int[] = Array.zeroCreate 16
let mutable monN = 0
let mutable monBtn = 0
let mutable monFrames = 0
let mutable monSlot = 0

let monPrintFrame (dev: int) =
    putS "[INPUT] dev="
    putd dev
    putS " n="
    putd monFrames
    putS " contacts="
    let mutable i = 0
    while i < monN do
        if i > 0 then putc 44
        putd monCid.[i]
        putc 58
        putd monTip.[i]
        putc 58
        putd monX.[i]
        putc 58
        putd monY.[i]
        i <- i + 1
    putS " btn="
    putd monBtn
    nl ()
    monFrames <- monFrames + 1
    monN <- 0

// evdev MT protocol B back to one entry per reported contact, in report order
[<PerProc>]
let monSlotCid : int[] = Array.zeroCreate 16
let mutable monCur = -1

let monAbs (code: int) (v: int) =
    if code = ABS_MT_SLOT then
        if monN < 16 && v >= 0 && v < 16 then
            monCur <- monN
            monCid.[monN] <- monSlotCid.[v]
            monTip.[monN] <- 0
            monX.[monN] <- 0
            monY.[monN] <- 0
            monN <- monN + 1
            monSlot <- v
        else monCur <- -1
    elif monCur >= 0 then
        if code = ABS_MT_TRACKING_ID then
            if v >= 0 then
                monSlotCid.[monSlot] <- v
                monCid.[monCur] <- v
                monTip.[monCur] <- 1
            else monTip.[monCur] <- 0
        elif code = ABS_MT_POSITION_X then monX.[monCur] <- v
        elif code = ABS_MT_POSITION_Y then monY.[monCur] <- v

let monEvent (ev: int[]) =
    let w0 = ev.[0]
    let kind = inputKind w0
    if kind = INPUT_ABS then monAbs (inputCode w0) ev.[1]
    elif kind = INPUT_BTN then
        if inputCode w0 = 0 then monBtn <- ev.[1]
    elif kind = INPUT_SYN then
        monPrintFrame (inputDev w0)
        monCur <- -1

let inputMonProc (ring: int) =
    let ev : int[] = Array.zeroCreate 3
    let mutable quiet = 0
    while quiet < 4000 do
        if inputReadUs ring ev 10000 = 0 then quiet <- quiet + 1
        else
            monEvent ev
            quiet <- 0
    putS "[INPUT] monitor done frames="
    putd monFrames
    putS " dropped="
    putd (inputDropped ring)
    nl ()

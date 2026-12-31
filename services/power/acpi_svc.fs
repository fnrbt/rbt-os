[<AutoOpen>]
module AcpiSvc

open RcAttrs

// ACPI service proc (track P): owns the AML namespace in its own GC heap and
// accepts explicitly wired client connections. One request buffer travels
// to the service and back on that client's own pair of endpoints.
//   request  +0 kind (i32)   +16.. kind-specific
//   reply    +4 status (i32: 0 ok, <0 error)   +16.. kind-specific
//
//   1 FIND     +16 index n (i32), +24 HID/CID string (NUL-terminated).
//              n-th present device (by _STA) whose _HID or _CID matches.
//              reply: +16 node id, +24 path string ("\_SB_.PCI0.SA8_.TPD0")
//   2 EVAL     +16 argc (0..2), +24 arg0 (i64), +32 arg1 (i64), +40 path.
//              reply: +16 type (1 int, 2 str, 3 buf, 4 pkg, 0 none),
//                     +24 integer value / byte length, +32.. string/buffer bytes
//   3 RES      +40 device path; evaluates _CRS and decodes it.
//              reply: +16 count; entries of 208 bytes from +32:
//                     +0 kind (ACPI_RESOURCE_TYPE_*), +4 nv, +8 nl,
//                     +16 16 x i64 (RV values, then RList), +144 source (64 bytes)
//              (field order per kind = acpi_res.fs mkRes calls)
//   4 PRT      +40 bridge path; reply +16 count, entries of 64 bytes from +32:
//              +0 address (i64) +8 pin +16 source index / GSI +24 resolved GSI
//              (link device's current IRQ, -1 if none) +32 source path (32 bytes)
//   5 SUBSCRIBE to the connection's events; each Notify sends a fresh buffer:
//              kind 6 NOTIFY, +16 value, +24 path of the notified node
//   7 EC_QUERY +16 query number: evaluates <EC>._Qxx, then drains Notify
//   8 EC_UP    EC driver ready: runs the EmbeddedControl _REG(3,1)
//              reply +4 = 0, kind set to 9 REG_DONE
//   10 ROUTE   +16 bus +20 dev +24 pin (1..4): PCI INTx via _PRT, link
//              devices (_CRS / _PRS+_SRS with Linux's penalties), bridge
//              swizzle, MADT overrides. reply +16 = gsi | low<<24 | level<<25
//   11 POWEROFF: quiesce drivers (kind 15/16), _TTS(5), \_S5 -> SLP_TYPa/b,
//              _PTS(5), _SST, then the PM1 write (pci.fs acpiPoweroff)
//   12 REBOOT: quiesce, _TTS(5), reset (pci.fs acpiReboot)
//              both reply only on failure
//   14 QUIESCE_REGISTER +24 timeout ms +28 order +32 name (below)
//   17 TYPEC   +16 connector (1-based): cached UCSI power state, never AML.
//              reply +4 = 0, -1 no controller, -2 no such connector; +16 count,
//              +20 flags (1 connected, 2 source, 4 sink path), +24 mV, +28 mA
//   13 GPE_REGISTER +16 gpe: the service sends gpe+1 on the EC event port.
// Events: the service owns the SCI. Fixed power/sleep button -> NOTIFY
// "LNXPWRBN"/"LNXSLPBN" 0x80; GPE _Lxx/_Exx run here, their Notify()s go to
// subscribers (kind 6). Boot log: @ADEV (devices), @GPE, @TZ (thermal zones),
// @AC/@BAT (power supply), @CST/@PCT/@PSS/@PPC (firmware CPU power data),
// INTx routes.

[<PerProc>]
let private acpiSubs : SendEndpoint[] = Array.zeroCreate 16
[<PerProc>]
let mutable private acpiSubN = 0

let private pRd64 (m: AcpiPacket) (off: int<bytes>) = kRd64 m.AcpiPayload off
let private pWr64 (m: AcpiPacket) (off: int<bytes>) (v: int64) = kWr64 m.AcpiPayload off v

let private pStr (m: AcpiPacket) (off: int<bytes>) : ABuf =
    let a = kAdd m.AcpiPayload off
    let cap = min 255 (m.AcpiSize - int off)
    let mutable n = 0
    while n < cap && kRd8 a (n * 1<bytes>) <> 0 do n <- n + 1
    let b = abNew n
    let mutable i = 0
    while i < n do
        abSet b i (kRd8 a (i * 1<bytes>))
        i <- i + 1
    b

let private pPutBuf (m: AcpiPacket) (off: int<bytes>) (b: ABuf) (maxLen: int<bytes>) : int =
    let a = kAdd m.AcpiPayload off
    let cap = min (int maxLen) (m.AcpiSize - int off)
    let n = max 0 (min b.BLen (cap - 1))
    let mutable i = 0
    while i < n do
        kWr8 a (i * 1<bytes>) (abGet b i)
        i <- i + 1
    if cap > 0 then kWr8 a (n * 1<bytes>) 0
    n

// path of a node as a byte string
let rec pathAdd (sb: ABuild) (n: int) =
    if n = 0 then sbAdd sb 0x5C
    else
        let p = nsParent.[n]
        pathAdd sb p
        if p <> 0 then sbAdd sb 0x2E
        let s = nsName.[n]
        sbAdd sb (s &&& 0xFF)
        sbAdd sb ((s >>> 8) &&& 0xFF)
        sbAdd sb ((s >>> 16) &&& 0xFF)
        sbAdd sb ((s >>> 24) &&& 0xFF)
let putBytes (b: ABuf) =
    let mutable i = 0
    while i < b.BLen do
        putc (abGet b i)
        i <- i + 1
let pathOf (n: int) : ABuf =
    let sb = sbNew ()
    pathAdd sb n
    sbDone sb

// ---- device identification ------------------------------------------------
// EISA id integer -> "PNP0A08"
let eisaStr (v: int64) : ABuf =
    let b = abNew 7
    let x = int (((v &&& 0xFFL) <<< 24) ||| (((v >>> 8) &&& 0xFFL) <<< 16) ||| (((v >>> 16) &&& 0xFFL) <<< 8) ||| ((v >>> 24) &&& 0xFFL))
    abSet b 0 (0x40 + ((x >>> 26) &&& 0x1F))
    abSet b 1 (0x40 + ((x >>> 21) &&& 0x1F))
    abSet b 2 (0x40 + ((x >>> 16) &&& 0x1F))
    abSet b 3 (hexDigit ((x >>> 12) &&& 0xF))
    abSet b 4 (hexDigit ((x >>> 8) &&& 0xF))
    abSet b 5 (hexDigit ((x >>> 4) &&& 0xF))
    abSet b 6 (hexDigit (x &&& 0xF))
    b
let idStr (o: AObj) : ABuf =
    match o with
    | OInt v -> eisaStr v
    | OStr s -> s
    | _ -> abNew 0
let bufEq (a: ABuf) (b: ABuf) : bool =
    if a.BLen <> b.BLen then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < a.BLen do
            if abGet a i <> abGet b i then ok <- false
            i <- i + 1
        ok
let idMatches (o: AObj) (want: ABuf) : bool =
    match o with
    | OPkg a ->
        let mutable hit = false
        let mutable i = 0
        while i < a.Length do
            if bufEq (idStr a.[i]) want then hit <- true
            i <- i + 1
        hit
    | _ -> bufEq (idStr o) want

let staOfDev (n: int) : int64 =
    let v = evalChild n segSTA
    if not childFound then 0xFL
    elif aErr <> 0 then
        aErr <- 0
        0L
    else match v with OInt x -> x | _ -> 0L

// present = _STA bit 0, and every ancestor device present too
let rec devPresent (n: int) : bool =
    if n = 0 then true
    elif isDevLike nsType.[n] && (staOfDev n &&& 1L) = 0L then false
    else devPresent nsParent.[n]

let devHasId (n: int) (want: ABuf) : bool =
    let h = evalChild n segHID
    let hf = childFound && aErr = 0
    aErr <- 0
    let c = evalChild n segCID
    let cf = childFound && aErr = 0
    aErr <- 0
    (hf && idMatches h want) || (cf && idMatches c want)

let findDevice (want: ABuf) (index: int) : int =
    let mutable n = nsWalkNext 0 0
    let mutable k = 0
    let mutable r = -1
    while n >= 0 && r < 0 do
        if nsType.[n] = tyDevice && devHasId n want && devPresent n then
            if k = index then r <- n
            k <- k + 1
        n <- nsWalkNext 0 n
    r

module Battery = AcpiBattery

// Retain namespace handles, not repeated walks of every _HID/_CID on each
// EC event. Re-bind after EC _REG, which can make more devices visible.
[<PerProc>]
let mutable private supplies : Battery.Supply[] = [||]
[<PerProc>]
let mutable private refreshSupplies = false
[<PerProc>]
let mutable private zones : ThermalZone[] = [||]
[<PerProc>]
let mutable private thermalStates : AcpiThermal.ThermalZoneState option[] = [||]
[<PerProc>]
let mutable private panel : AcpiPanel.Panel option = None
[<PerProc>]
let mutable private powerPolicy : AcpiPower.PowerState option = None

// UCSI mailbox transport: the ACPI device, its _DSM and the RAM mailbox.
type private UcsiLink =
    { UNode: int
      UDsm: int
      UArgs: AObj[]
      UBase: int64
      USize: int
      mutable UGone: bool       // sticky: set by the first transport fault
      mutable UFresh: bool }    // the mailbox holds the PPM's current CCI
[<PerProc>]
let mutable private ucsi : (UcsiLink * Ucsi.UcsiState) option = None
[<PerProc>]
let mutable private ucsiStarted = false

let private bindSupplies () =
    let ac = abOfString "ACPI0003"
    let bat = abOfString "PNP0C0A"
    let psr = nsSegOf "_PSR"
    let bst = nsSegOf "_BST"
    let mutable found = []
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        if nsType.[n] = tyDevice then
            if nsChild n psr >= 0 && devHasId n ac && devPresent n then
                found <- Battery.supply n true :: found
            elif nsChild n bst >= 0 && devHasId n bat && devPresent nsParent.[n] then
                found <- Battery.supply n false :: found
        n <- nsWalkNext 0 n
    supplies <- List.toArray found

// ---- notifications -------------------------------------------------------------
let private publishNotify n v =
    if acpiSubN > 0 then
        let path = pathOf n
        for i = 0 to acpiSubN - 1 do
            let h = bufAlloc 256
            if h <> 0 then
                let m = acpiPacket h
                acpiWrite32 m 0 6
                acpiWrite32 m 16 v
                pPutBuf m 24<bytes> path 200<bytes> |> ignore
                if acpiSendPacket acpiSubs.[i] h <> 1 then bufRelease h

let drainNotify () =
    while notifyHead < notifyTail do
        let n = notifyNode.[notifyHead % notifyCap]
        let v = notifyVal.[notifyHead % notifyCap]
        notifyHead <- notifyHead + 1
        // Latch only: the main loop talks to the PPM.
        match ucsi with
        | Some (link, st) when link.UNode = n && v = 0x80 -> Ucsi.onIrq st
        | _ -> ()
        if Battery.notify supplies n v then refreshSupplies <- true
        match panel with
        | Some p -> AcpiPanel.notify p n v
        | None -> ()
        if nsType.[n] = tyThermal then
            for z in zones do
                if z.Node = n then thermalNotify z v
        putS "[acpi] Notify "
        outPath n
        putS " 0x"
        outHex (int64 v)
        nl ()
        publishNotify n v

// ---- SCI, fixed events, GPEs -------------------------------------------------------
// The service owns the SCI (FADT SCI_INT through the IOAPIC). Model: ACPICA's
// evgpe/evevent. At init every GPE is disabled and its status cleared, then
// GPEs with a \_GPE._Lxx/_Exx method that no device lists in _PRW (wake-only)
// are enabled, plus GPEs a driver registered (EC: acpiGpeRegister). The fixed
// power/sleep buttons are enabled when the FADT says they are fixed hardware.
// The indexed IOAPIC wake stub masks the SCI before EOI. The service drains
// the controller and unmasks the line.
type AcpiRoutes =
    { IsaGsi: int[]
      Bridges: Bdf[]
      Pins: (Bdf * int)[] }

[<Struct>]
type AcpiSci =
    { Ioapic: MmioBase
      GsiBase: int
      RedirMax: int
      IsaFlags: int[] }

let private noPort = ioPortOf 0
[<PerProc>]
let mutable private sciPm1a = noPort
[<PerProc>]
let mutable private sciPm1Len = 0<bytes>
[<PerProc>]
let mutable private sciGpe0 = noPort
[<PerProc>]
let mutable private sciGpe0Len = 0<bytes>
[<PerProc>]
let mutable private sciGpe1 = noPort
[<PerProc>]
let mutable private sciGpe1Len = 0<bytes>
[<PerProc>]
let mutable private sciGpe1Base = 0
[<PerProc>]
let mutable private sciGpeCount = 0
[<PerProc>]
let mutable private sciIrq = -1
[<PerProc>]
let mutable private sciGsi = -1
[<PerProc>]
let mutable private sciRedir = 0
[<PerProc>]
let mutable private sciIoIdx = -1
[<PerProc>]
let mutable private sciWait = 0<irqwait>
[<PerProc>]
let mutable private sciFixedPwr = 0
[<PerProc>]
let mutable private sciFixedSlp = 0
// per GPE: 0 none, 1 level method, 2 edge method, 3 driver ring; wake marks
[<PerProc>]
let gpeKind : int[] = Array.zeroCreate 256
[<PerProc>]
let gpeNode : int[] = Array.create 256 -1
[<PerProc>]
let gpeWake : int[] = Array.zeroCreate 256
[<PerProc>]
let gpeOn : int[] = Array.zeroCreate 256
[<PerProc>]
let gpeCount : int[] = Array.zeroCreate 256
[<PerProc>]
let private gpePortTx : SendEndpoint[] = Array.zeroCreate 256

let fadtIoAddr (f: KPtr) (legacyOff: int<bytes>) (gasOff: int<bytes>) : IoPort =
    let lg = u32ToI64 (kRd32 f legacyOff)
    let addr =
        if lg <> 0L then lg
        elif kRd32 f 4<bytes> * 1<bytes> >= gasOff + 12<bytes> && kRd8 f gasOff = 1 then
            kRd64 f (gasOff + 4<bytes>)
        else 0L
    if addr > 0L && addr < 0x10000L then ioPortOf (int addr) else noPort

let private sciReadFadt (fadt: PAddr) =
    if fadt <> acpiNone then
        let f = kvaOfPaddr fadt
        sciIrq <- kRd16 f 46<bytes>
        sciPm1a <- fadtIoAddr f 56<bytes> 148<bytes>
        sciPm1Len <- kRd8 f 88<bytes> * 1<bytes>
        sciGpe0 <- fadtIoAddr f 80<bytes> 220<bytes>
        sciGpe1 <- fadtIoAddr f 84<bytes> 232<bytes>
        sciGpe0Len <- kRd8 f 92<bytes> * 1<bytes>
        sciGpe1Len <- kRd8 f 93<bytes> * 1<bytes>
        sciGpe1Base <- kRd8 f 94<bytes>
        let flags = kRd32 f 112<bytes>
        sciFixedPwr <- if (flags &&& 0x10) = 0 then 1 else 0
        sciFixedSlp <- if (flags &&& 0x20) = 0 then 1 else 0
        let n0 = if sciGpe0 <> noPort then int sciGpe0Len * 4 else 0
        let n1 = if sciGpe1 <> noPort then sciGpe1Base + int sciGpe1Len * 4 else 0
        sciGpeCount <- min 256 (max n0 n1)

// GPE register index within its status or enable bank. The blocks are
// contiguous I/O ports; the first half is status and the second is enable.
let private gpePort (g: int) (enable: bool) : IoPort =
    if sciGpe0 <> noPort && g < int sciGpe0Len * 4 then
        sciGpe0 + ((if enable then int sciGpe0Len / 2 else 0) + g / 8) * 1<ioport>
    elif sciGpe1 <> noPort && g >= sciGpe1Base && g < sciGpe1Base + int sciGpe1Len * 4 then
        sciGpe1 + ((if enable then int sciGpe1Len / 2 else 0) + (g - sciGpe1Base) / 8) * 1<ioport>
    else noPort
let private gpeBit (g: int) : int =
    let b = if g >= sciGpe1Base && sciGpe1 <> noPort && g >= int sciGpe0Len * 4 then g - sciGpe1Base else g
    1 <<< (b % 8)
let gpeSetEnable (g: int) (on: int) =
    let p = gpePort g true
    if p <> noPort then
        let v = ioRd8 p 0<regoff>
        ioWr8 p 0<regoff> (if on <> 0 then v ||| gpeBit g else v &&& ~~~(gpeBit g))
let gpeClearStatus (g: int) =
    let p = gpePort g false
    if p <> noPort then ioWr8 p 0<regoff> (gpeBit g)
let gpeStatus (g: int) : int =
    let p = gpePort g false
    if p = noPort then 0 elif (ioRd8 p 0<regoff> &&& gpeBit g) <> 0 then 1 else 0

let hexVal (c: int) : int =
    if c >= 0x30 && c <= 0x39 then c - 0x30
    elif c >= 0x41 && c <= 0x46 then c - 0x41 + 10
    else -1
// \_GPE._Lxx / _Exx
let gpeScanMethods () =
    let gp = resolveStrPath (abOfString "\\_GPE") 0
    if gp >= 0 then
        let mutable c = nsFirst.[gp]
        while c >= 0 do
            let s = nsName.[c]
            let k = (s >>> 8) &&& 0xFF
            let hi = hexVal ((s >>> 16) &&& 0xFF)
            let lo = hexVal ((s >>> 24) &&& 0xFF)
            if (s &&& 0xFF) = 0x5F && (k = 0x4C || k = 0x45) && hi >= 0 && lo >= 0 && nsType.[c] = tyMethod then
                let g = hi * 16 + lo
                gpeKind.[g] <- if k = 0x4C then 1 else 2
                gpeNode.[g] <- c
            c <- nsNext.[c]
let segPRW = nsSegOf "_PRW"
let markWakeOf (n: int) =
    let v = evalChild n segPRW
    let ok = childFound && aErr = 0
    aErr <- 0
    match v with
    | OPkg a when ok && a.Length >= 2 ->
        (match a.[0] with
         | OInt g -> if g >= 0L && g < 256L then gpeWake.[int g] <- 1
         | _ -> ())
    | _ -> ()
let gpeScanWake () =
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        if nsType.[n] = tyDevice then markWakeOf n
        n <- nsWalkNext 0 n

// SCI pin: the ISO's flags; "conforming" means level/active-low for the SCI.
let private sciRoute (isoGsi: int[]) (sci: AcpiSci) =
    let io = sci.Ioapic
    if sciIrq > 0 && io <> mmioOf 0L then
        let gsi = if sciIrq < 16 then isoGsi.[sciIrq] else sciIrq
        let flags = if sciIrq < 16 then sci.IsaFlags.[sciIrq] else 0
        let idx = gsi - sci.GsiBase
        if idx >= 0 && idx <= sci.RedirMax then
            let pol = if (flags &&& 3) = 1 then 0 else 1 <<< 13
            let trig = if ((flags >>> 2) &&& 3) = 1 then 0 else 1 <<< 15
            let reg = 0x10<regoff> + idx * 2<regoff>
            let wait = irqWaitAlloc ()
            let redir = int (irqWaitVector wait) ||| pol ||| trig
            irqWaitMaskIoapic wait io (ioapicLock ()) reg (redir ||| 0x10000)
            sciWait <- wait
            sciGsi <- gsi
            sciIoIdx <- idx
            sciRedir <- redir
            ioapicWriteRegAt io reg (redir ||| 0x10000)
            ioapicWriteRegAt io (reg + 1<regoff>) (rtLapicId () <<< 24)

let private pm1EnOff () = int sciPm1Len / 2 * 1<regoff>
let sciInit mode fadt isoGsi sci =
    sciReadFadt fadt
    acpiEnterMode mode
    // Reserve the masked pin before enabling any event source.
    sciRoute isoGsi sci
    if sciIoIdx < 0 then putS "[acpi] No SCI route; fixed events and GPEs disabled, requests available\n"
    // fixed events: all off and clear, then the buttons ACPI owns
    if sciPm1a <> noPort && sciPm1Len >= 4<bytes> then
        ioWr16 sciPm1a (pm1EnOff ()) 0
        ioWr16 sciPm1a 0<regoff> 0xFFFF
        let en = (if sciFixedPwr <> 0 then 0x100 else 0) ||| (if sciFixedSlp <> 0 then 0x200 else 0)
        if sciIoIdx >= 0 then ioWr16 sciPm1a (pm1EnOff ()) en
    // GPEs: disable + clear all, then enable runtime ones (ACPICA
    // AcpiEvInitializeGpeBlock + AcpiUpdateAllGpes)
    let mutable g = 0
    while g < sciGpeCount do
        gpeSetEnable g 0
        gpeClearStatus g
        g <- g + 1
    gpeScanMethods ()
    gpeScanWake ()
    g <- 0
    while g < sciGpeCount do
        if sciIoIdx >= 0 && (gpeKind.[g] = 1 || gpeKind.[g] = 2) && gpeWake.[g] = 0 then
            gpeOn.[g] <- 1
            gpeSetEnable g 1
        g <- g + 1
    putS "[acpi] SCI irq="
    putd sciIrq
    putS " gsi="
    putd sciGsi
    putS " pm1="
    outHex (int64 sciPm1a)
    putS " gpe0="
    outHex (int64 sciGpe0)
    putS "/"
    putd (int sciGpe0Len)
    putS " gpes="
    putd sciGpeCount
    putS " flags="
    putd (if sciIrq >= 0 && sciIrq < 16 then acpiIsoFlags.[sciIrq] else -1)
    putS " pm1sts="
    outHex (if sciPm1a = noPort then 0L else int64 (ioRd16 sciPm1a 0<regoff>))
    putS " pm1en="
    outHex (if sciPm1a = noPort then 0L else int64 (ioRd16 sciPm1a (pm1EnOff ())))
    putS " cnt="
    outHex (if acpiPm1aCnt = 0 then 0L else int64 (ioRd16 (ioPortOf acpiPm1aCnt) 0<regoff>))
    putS " fixed pwr="
    putd sciFixedPwr
    putS " slp="
    putd sciFixedSlp
    nl ()

let gpeKindStr (g: int) =
    if gpeKind.[g] = 1 then putS " L"
    elif gpeKind.[g] = 2 then putS " E"
    else putS " H"
let gpeWakeStr (g: int) =
    if gpeWake.[g] <> 0 then putS " wake" else putS " -"
let gpeOnStr (g: int) =
    if gpeOn.[g] <> 0 then putS " enabled" else putS " disabled"
// "@GPE nn method wake enabled": compared with Linux /sys/firmware/acpi/interrupts
// (re-printed when a driver takes a GPE: the last line per GPE is its state)
let logGpe (g: int) =
    putS "@GPE "
    outHex2 g
    gpeKindStr g
    gpeWakeStr g
    gpeOnStr g
    nl ()
let logGpes () =
    let mutable g = 0
    while g < sciGpeCount do
        if gpeKind.[g] <> 0 || gpeOn.[g] <> 0 then logGpe g
        g <- g + 1

// deliver a fixed event to subscribers as NOTIFY with a pseudo path
let notifySubsFixed (name: string) (v: int) =
    let mutable i = 0
    while i < acpiSubN do
        let h = bufAlloc 256
        if h <> 0 then
            let m = acpiPacket h
            acpiWrite32 m 0 6
            acpiWrite32 m 16 v
            let path = kAdd m.AcpiPayload 24<bytes>
            let len = strCopyBytes name path 199<bytes>
            kWr8 path len 0
            if acpiSendPacket acpiSubs.[i] h <> 1 then bufRelease h
        i <- i + 1

let sciFixed () =
    if sciPm1a <> noPort && sciPm1Len >= 4<bytes> then
        let st = ioRd16 sciPm1a 0<regoff>
        let en = ioRd16 sciPm1a (pm1EnOff ())
        if (st &&& en &&& 0x100) <> 0 then
            ioWr16 sciPm1a 0<regoff> 0x100
            putS "[acpi] event: fixed power button (isr="
            putd (if sciIoIdx < 0 then 0 else irqWaitCount sciWait)
            putS ")"
            nl ()
            notifySubsFixed "LNXPWRBN" 0x80
        if (st &&& en &&& 0x200) <> 0 then
            ioWr16 sciPm1a 0<regoff> 0x200
            putS "[acpi] event: fixed sleep button"
            nl ()
            notifySubsFixed "LNXSLPBN" 0x80

let gpeDispatch (g: int) =
    gpeCount.[g] <- gpeCount.[g] + 1
    putS "[acpi] event: GPE "
    outHex2 g
    nl ()
    if gpeKind.[g] = 3 then
        gpeClearStatus g
        if endpointTrySend gpePortTx.[g] (g + 1) = -2 then
            gpePortTx.[g] <- 0L<_>
            gpeOn.[g] <- 0
            gpeSetEnable g 0
    else
        // edge: clear before the method; level: after (ACPICA AcpiEvGpeDispatch)
        if gpeKind.[g] = 2 then gpeClearStatus g
        if gpeNode.[g] >= 0 then
            evalNode gpeNode.[g] (Array.create 0 ONone) |> ignore
            aErr <- 0
        if gpeKind.[g] = 1 then gpeClearStatus g
        drainNotify ()

let sciPoll (sci: AcpiSci) =
    sciFixed ()
    let mutable g = 0
    while g < sciGpeCount do
        if gpeOn.[g] <> 0 && gpeStatus g <> 0 then gpeDispatch g
        g <- g + 1
    if sciIoIdx >= 0 then ioapicWriteRegAt sci.Ioapic (0x10<regoff> + sciIoIdx * 2<regoff>) sciRedir

let reqGpeRegister (tx: SendEndpoint) (m: AcpiPacket) =
    let g = acpiRead32 m 16
    if sciIoIdx < 0 || g < 0 || g >= 256 || gpePort g false = noPort then acpiWrite32 m 4 -1
    else
        gpeKind.[g] <- 3
        gpePortTx.[g] <- tx
        gpeOn.[g] <- 1
        gpeClearStatus g
        gpeSetEnable g 1
        logGpe g
        acpiWrite32 m 4 0

// ---- request handlers ------------------------------------------------------------
let reqFind (m: AcpiPacket) =
    let n = findDevice (pStr m 24<bytes>) (acpiRead32 m 16)
    if n < 0 then acpiWrite32 m 4 -1
    else
        acpiWrite32 m 4 0
        acpiWrite32 m 16 n
        pPutBuf m 24<bytes> (pathOf n) 256<bytes> |> ignore

let putValue (m: AcpiPacket) (v: AObj) =
    match v with
    | OInt x ->
        acpiWrite32 m 16 1
        pWr64 m 24<bytes> x
    | OStr b ->
        acpiWrite32 m 16 2
        pWr64 m 24<bytes> (int64 (pPutBuf m 32<bytes> b 3000<bytes>))
    | OBuf b ->
        acpiWrite32 m 16 3
        pWr64 m 24<bytes> (int64 (pPutBuf m 32<bytes> b 3000<bytes>))
    | OPkg a ->
        acpiWrite32 m 16 4
        pWr64 m 24<bytes> (int64 a.Length)
    | _ -> acpiWrite32 m 16 0

let reqEval (role: AcpiRole) (m: AcpiPacket) =
    let n = resolveStrPath (pStr m 40<bytes>) 0
    let argc = acpiRead32 m 16
    let permitted =
        if n < 0 then false
        elif role = AcpiNamespace then true
        elif argc <> 0 then false
        else
            let seg = nsName.[n]
            let owner = nsParent.[n]
            (seg = nsSegOf "_LID" && devHasId owner (abOfString "PNP0C0D")) ||
            (seg = nsSegOf "HDEM" && devHasId owner (abOfString "INT33D5"))
    if not permitted || argc < 0 || argc > 2 then acpiWrite32 m 4 -1
    else
        let args = Array.create argc ONone
        if argc > 0 then args.[0] <- OInt (pRd64 m 24<bytes>)
        if argc > 1 then args.[1] <- OInt (pRd64 m 32<bytes>)
        let v = evalNode n args
        if aErr <> 0 then
            acpiWrite32 m 4 (-100 - aErr)
            aErr <- 0
        else
            acpiWrite32 m 4 0
            putValue m v

let putRes (m: AcpiPacket) (k: int) (r: ARes) =
    let e = 32 + k * 208
    acpiWrite32 m e r.RKind
    acpiWrite32 m (e + 4) r.RV.Length
    acpiWrite32 m (e + 8) r.RList.Length
    let mutable j = 0
    while j < 16 do
        let v =
            if j < r.RV.Length then r.RV.[j]
            elif j - r.RV.Length < r.RList.Length then r.RList.[j - r.RV.Length]
            else 0L
        pWr64 m ((e + 16 + 8 * j) * 1<bytes>) v
        j <- j + 1
    let src = (e + 144) * 1<bytes>
    if r.RHasSrc then pPutBuf m src r.RSrc 64<bytes> |> ignore
    else kWr8 m.AcpiPayload src 0

let reqRes (m: AcpiPacket) =
    let n = resolveStrPath (pStr m 40<bytes>) 0
    let v = if n < 0 then ONone else evalChild n segCRS
    let ok = n >= 0 && childFound && aErr = 0
    aErr <- 0
    match v with
    | OBuf b when ok ->
        (match resDecode b with
         | Some rs ->
            let cnt = min rs.Length (min 19 ((m.AcpiSize - 32) / 208))
            let mutable k = 0
            while k < cnt do
                putRes m k rs.[k]
                k <- k + 1
            acpiWrite32 m 16 cnt
            acpiWrite32 m 4 0
         | None -> acpiWrite32 m 4 -2)
    | _ -> acpiWrite32 m 4 -1

// current GSI of a PCI interrupt link device (first IRQ of its _CRS)
let linkGsi (n: int) : int64 =
    let v = evalChild n segCRS
    let ok = childFound && aErr = 0
    aErr <- 0
    match v with
    | OBuf b when ok ->
        (match resDecode b with
         | Some rs ->
            let mutable g = -1L
            let mutable i = 0
            while i < rs.Length do
                if g < 0L && (rs.[i].RKind = rkIrq || rs.[i].RKind = rkXIrq) && rs.[i].RList.Length > 0 then
                    g <- rs.[i].RList.[0]
                i <- i + 1
            g
         | None -> -1L)
    | _ -> -1L

let putPrtEntry (m: AcpiPacket) (k: int) (e: AObj) =
    let off = 32<bytes> + k * 64<bytes>
    match e with
    | OPkg a when a.Length >= 4 ->
        pWr64 m off (toInt a.[0])
        pWr64 m (off + 8<bytes>) (toInt a.[1])
        pWr64 m (off + 16<bytes>) (toInt a.[3])
        aErr <- 0
        (match a.[2] with
         | ORefNode ln ->
            pWr64 m (off + 24<bytes>) (linkGsi ln)
            pPutBuf m (off + 32<bytes>) (pathOf ln) 32<bytes> |> ignore
         | _ ->
            pWr64 m (off + 24<bytes>) (toInt a.[3])
            kWr8 m.AcpiPayload (off + 32<bytes>) 0)
        aErr <- 0
    | _ -> ()

let reqPrt (m: AcpiPacket) =
    let n = resolveStrPath (pStr m 40<bytes>) 0
    let v = if n < 0 then ONone else evalChild n segPRT
    let ok = n >= 0 && childFound && aErr = 0
    aErr <- 0
    match v with
    | OPkg a when ok ->
        let cnt = min a.Length (min 60 ((m.AcpiSize - 32) / 64))
        let mutable k = 0
        while k < cnt do
            putPrtEntry m k a.[k]
            k <- k + 1
        acpiWrite32 m 16 cnt
        acpiWrite32 m 4 0
    | _ -> acpiWrite32 m 4 -1

// the EC device: _HID PNP0C09 with an EmbeddedControl region
let ecNode () : int = findDevice (abOfString "PNP0C09") 0

let hexSeg2 (q: int) : int =
    // "_Qxx" packed name
    let hi = hexDigit ((q >>> 4) &&& 0xF)
    let lo = hexDigit (q &&& 0xF)
    0x5F ||| (0x51 <<< 8) ||| (hi <<< 16) ||| (lo <<< 24)

let reqEcQuery (m: AcpiPacket) =
    let ec = ecNode ()
    let q = acpiRead32 m 16
    if ec < 0 then acpiWrite32 m 4 -1
    else
        evalChild ec (hexSeg2 q) |> ignore
        acpiWrite32 m 4 (if childFound && aErr = 0 then 0 else -1)
        aErr <- 0
        drainNotify ()

// set by EC_UP: the main loop re-prints @AC/@BAT once the EC is bound (like
// Linux, whose ec driver probes before battery/ac); the last line per device
// is its state
[<PerProc>]
let mutable private powerLogPending = 0
let reqEcUp (port: AcpiProvider) (m: AcpiPacket) =
    aBindEc port.Events port.Return
    regMask <- regMask ||| 8
    runRegs 3
    powerLogPending <- 1
    acpiWrite32 m 0 9
    acpiWrite32 m 4 0


// ---- PCI INTx routing (kind 10: +16 bus +20 dev +24 pin -> +16 packed) --------
let segBBN2 = nsSegOf "_BBN"
let segPRS = nsSegOf "_PRS"
let segSRS = nsSegOf "_SRS"
// host bridge: present device with _HID/_CID PNP0A08 or PNP0A03 and this _BBN
let hostBridgeFor (bus: int) : int =
    let mutable r = -1
    let mutable k = 0
    let mutable go = true
    while go do
        let n0 = findDevice (abOfString "PNP0A08") k
        let n = if n0 >= 0 then n0 else findDevice (abOfString "PNP0A03") k
        if n < 0 then go <- false
        else
            let b = evalChild n segBBN2
            let bbn = if childFound && aErr = 0 then (match b with OInt v -> int v | _ -> 0) else 0
            aErr <- 0
            if bbn = bus then
                r <- n
                go <- false
            k <- k + 1
            if k > 16 then go <- false
    r
// child device of `parent` whose _ADR = dev<<16 | fn
let childWithAdr (parent: int) (adr: int64) : int =
    let mutable c = nsFirst.[parent]
    let mutable r = -1
    while c >= 0 && r < 0 do
        if nsType.[c] = tyDevice then
            let a = evalChild c segADR
            if childFound && aErr = 0 then
                (match a with OInt v -> (if v = adr then r <- c) | _ -> ())
            aErr <- 0
        c <- nsNext.[c]
    r
// The bridge whose secondary bus is bus, from the wired routing snapshot.
let private parentBridge (routes: AcpiRoutes) (bus: int) =
    if bus > 0 && bus < routes.Bridges.Length then routes.Bridges.[bus] else -1<bdf>

let rec acpiNodeForBus (routes: AcpiRoutes) (bus: int) : int =
    let h = hostBridgeFor bus
    if h >= 0 then h
    else
        let bridge = parentBridge routes bus
        if bridge < 0<bdf> then -1
        else
            let pn = acpiNodeForBus routes (bdfBus bridge)
            if pn < 0 then -1
            else childWithAdr pn ((int64 (bdfDev bridge) <<< 16) ||| int64 (bdfFn bridge))

// first IRQ/XIRQ in a template: packed gsi/flags, -1 if none
let firstIrq (b: ABuf) : int =
    match resDecode b with
    | Some rs ->
        let mutable r = -1
        let mutable i = 0
        while i < rs.Length do
            let x = rs.[i]
            if r < 0 && x.RList.Length > 0 && (x.RKind = rkIrq || x.RKind = rkXIrq) then
                let trig = if x.RKind = rkIrq then x.RV.[1] else x.RV.[1]
                let pol = if x.RKind = rkIrq then x.RV.[2] else x.RV.[2]
                let irq = int x.RList.[0]
                let level = if trig = 0L then 1 else 0
                r <- (irq &&& 0xFFFFFF) ||| (int pol <<< 24) ||| (level <<< 25)
            i <- i + 1
        r
    | None -> -1
// a one-interrupt template from the first IRQ/XIRQ descriptor of b (for _SRS)
let srsTemplate (b: ABuf) (irq: int) : ABuf =
    let mutable i = 0
    let mutable out = abNew 0
    let mutable done_ = false
    while not done_ && i < b.BLen do
        let h = abGet b i
        if h = 0x79 then done_ <- true
        elif (h &&& 0x80) <> 0 then
            let l = abGet b (i + 1) ||| (abGet b (i + 2) <<< 8)
            if h = 0x89 then
                out <- abNew 13
                abSet out 0 0x89
                abSet out 1 6
                abSet out 2 0
                abSet out 3 (abGet b (i + 3))
                abSet out 4 1
                abSet out 5 (irq &&& 0xFF)
                abSet out 6 ((irq >>> 8) &&& 0xFF)
                abSet out 7 ((irq >>> 16) &&& 0xFF)
                abSet out 8 0
                abSet out 9 0x79
                abSet out 10 0
                out <- abResize out 11
                done_ <- true
            i <- i + 3 + l
        else
            let l = h &&& 7
            if ((h >>> 3) &&& 0xF) = 4 then
                out <- abNew (1 + l + 2)
                abSet out 0 h
                abSet out 1 ((1 <<< irq) &&& 0xFF)
                abSet out 2 (((1 <<< irq) >>> 8) &&& 0xFF)
                if l = 3 then abSet out 3 (abGet b (i + 3))
                abSet out (1 + l) 0x79
                abSet out (2 + l) 0
                done_ <- true
            i <- i + 1 + l
    out
// remembered link choices (node -> packed)
[<PerProc>]
let linkChoiceNode : int[] = Array.create 32 -1
[<PerProc>]
let linkChoiceVal : int[] = Array.zeroCreate 32
[<PerProc>]
let mutable linkChoiceN = 0
// Linux pci_link.c: ISA IRQ penalties, plus PCI_USING per link on the IRQ;
// lowest wins, ties go to the later _PRS entry
let isaPenalty (irq: int) : int =
    if irq <= 2 then 16384 * 16 * 16 * 16 * 16
    elif irq <= 8 then 16384 * 16 * 16
    elif irq <= 11 then 0
    elif irq <= 15 then 16384 * 16 * 16 * 16
    else 0
let irqPenalty (irq: int) : int =
    let mutable p = isaPenalty irq
    let mutable i = 0
    while i < linkChoiceN do
        if (linkChoiceVal.[i] &&& 0xFFFFFF) = irq then p <- p + 16384 * 16
        i <- i + 1
    p
let pickFrom (x: ARes) : int =
    let mutable best = int x.RList.[x.RList.Length - 1]
    let mutable i = x.RList.Length - 1
    while i >= 0 do
        let c = int x.RList.[i]
        if irqPenalty c < irqPenalty best then best <- c
        i <- i - 1
    let level = if x.RV.[1] = 0L then 1 else 0
    (best &&& 0xFFFFFF) ||| (int x.RV.[2] <<< 24) ||| (level <<< 25)
let pickIrq (b: ABuf) : int =
    match resDecode b with
    | Some rs ->
        let mutable r = -1
        let mutable i = 0
        while i < rs.Length do
            let x = rs.[i]
            if r < 0 && x.RList.Length > 0 && (x.RKind = rkIrq || x.RKind = rkXIrq) then r <- pickFrom x
            i <- i + 1
        r
    | None -> -1
let linkRoute (ln: int) : int =
    let mutable known = -1
    let mutable i = 0
    while i < linkChoiceN do
        if linkChoiceNode.[i] = ln then known <- linkChoiceVal.[i]
        i <- i + 1
    if known >= 0 then known
    else
        let cur = evalChild ln segCRS
        let curOk = childFound && aErr = 0
        aErr <- 0
        let c = (match cur with OBuf b when curOk -> firstIrq b | _ -> -1)
        let v =
            if c >= 0 && (c &&& 0xFFFFFF) <> 0 then c
            else
                let prs = evalChild ln segPRS
                let prsOk = childFound && aErr = 0
                aErr <- 0
                match prs with
                | OBuf b when prsOk ->
                    let p = pickIrq b
                    if p >= 0 then
                        let a = Array.create 1 (OBuf (srsTemplate b (p &&& 0xFFFFFF)))
                        let srs = nsChild ln segSRS
                        if srs >= 0 then evalNode srs a |> ignore
                        aErr <- 0
                    p
                | _ -> -1
        if v >= 0 && linkChoiceN < 32 then
            linkChoiceNode.[linkChoiceN] <- ln
            linkChoiceVal.[linkChoiceN] <- v
            linkChoiceN <- linkChoiceN + 1
        v
// ISA IRQs from links go through the MADT source overrides
let isaFix (isoGsi: int[]) (v: int) : int =
    let irq = v &&& 0xFFFFFF
    if v >= 0 && irq < 16 then (v &&& ~~~0xFFFFFF) ||| isoGsi.[irq] else v
let prtEntryRoute isoGsi (node: int) (e: AObj[]) : int =
    match e.[2] with
    | ORefNode ln -> isaFix isoGsi (linkRoute ln)
    | OStr s ->
        let ln = resolveStrPath s node
        if ln >= 0 then isaFix isoGsi (linkRoute ln) else -1
    | _ -> (int (toInt e.[3]) &&& 0xFFFFFF) ||| (1 <<< 24) ||| (1 <<< 25)
let prtLookup isoGsi (node: int) (dev: int) (pin: int) : int =
    let v = evalChild node segPRT
    let ok = childFound && aErr = 0
    aErr <- 0
    match v with
    | OPkg a when ok ->
        let mutable r = -2
        let mutable i = 0
        while i < a.Length && r = -2 do
            (match a.[i] with
             | OPkg e when e.Length >= 4 ->
                let adr = toInt e.[0]
                let p = toInt e.[1]
                aErr <- 0
                if int ((adr >>> 16) &&& 0xFFFFL) = dev && int p = pin - 1 then
                    r <- prtEntryRoute isoGsi node e
                aErr <- 0
             | _ -> ())
            i <- i + 1
        r
    | _ -> -3       // no _PRT here
let rec routeIrq (routes: AcpiRoutes) (bus: int) (dev: int) (pin: int) (depth: int) : int =
    let node = acpiNodeForBus routes bus
    let r = if node >= 0 then prtLookup routes.IsaGsi node dev pin else -3
    if r <> -3 then (if r < 0 then -1 else r)
    elif depth > 8 then -1
    else
        let bridge = parentBridge routes bus
        if bridge < 0<bdf> then -1
        else routeIrq routes (bdfBus bridge) (bdfDev bridge) (((pin - 1 + dev) % 4) + 1) (depth + 1)
let reqRoute routes (m: AcpiPacket) =
    let bus = acpiRead32 m 16
    let dev = acpiRead32 m 20
    let pin = acpiRead32 m 24
    let v = if bus >= 0 && bus < 256 && dev >= 0 && dev < 32 && pin >= 1 && pin <= 4 then routeIrq routes bus dev pin 0 else -1
    if v < 0 then acpiWrite32 m 4 -1
    else
        acpiWrite32 m 4 0
        acpiWrite32 m 16 v

// ---- power: kinds 11 POWEROFF-prepare, 12 REBOOT-prepare ----------------------
// What Linux does before the PM1/reset-register write (drivers/acpi/sleep.c):
// reboot notifier _TTS(5); for S5 also AcpiEnterSleepStatePrep: \_S5 package
// -> SLP_TYPa/b, _PTS(5), \_SI._SST(0). The register write itself stays in
// the power hardware functions in pci.fs.
let evalPathInt (path: string) (arg: int) : bool =
    let n = resolveStrPath (abOfString path) 0
    if n < 0 then false
    else
        evalNode n (Array.create 1 (OInt (int64 arg))) |> ignore
        aErr <- 0
        true
let sleepTypes (path: string) =
    let n = resolveStrPath (abOfString path) 0
    let v = if n < 0 then ONone else evalNode n (Array.create 0 ONone)
    let types =
        match v with
        | OPkg a when aErr = 0 && a.Length >= 2 ->
            let ta = int (toInt a.[0]) &&& 0xFF
            let tb = int (toInt a.[1]) &&& 0xFF
            Some (ta, tb)
        | OPkg a when aErr = 0 && a.Length = 1 ->
            let x = int (toInt a.[0])
            Some (x &&& 0xFF, (x >>> 8) &&& 0xFF)
        | _ -> None
    aErr <- 0
    types

// ---- UCSI (USB Type-C) mailbox behind USBC000 / PNP0CA0 -------------------------------
// _DSM 1 sends CONTROL to the PPM, _DSM 2 fetches VERSION, CCI and MESSAGE_IN
// into the RAM mailbox. Every _DSM allocates in a heap that must never be
// collected, so CCI polls sleep and a fetched mailbox is reused until the
// next write or poll.
let private ucsiFault (link: UcsiLink) (why: string) =
    if not link.UGone then
        link.UGone <- true
        putS "[acpi] UCSI: "
        putS why
        nl ()

let private ucsiDsm (link: UcsiLink) (fn: int64) : AObj =
    link.UArgs.[2] <- OInt fn
    let v = evalNode link.UDsm link.UArgs
    if aErr <> 0 then
        aErr <- 0
        ucsiFault link "_DSM failed"
        ONone
    else v

// All ones on any fault: the driver's DeviceGone sentinel.
let private ucsiRead (link: UcsiLink) (off: int) (bits: int) : int64 =
    if not link.UGone && (off < 0 || off + bits / 8 > link.USize) then ucsiFault link "mailbox read out of bounds"
    if link.UGone then -1L
    else
        aRegStatus <- 0
        let v = aRegRead 0 (link.UBase + int64 off) bits 0L
        if aRegStatus <> 0 then ucsiFault link "mailbox read failed"
        if link.UGone then -1L else v
let private ucsiFetch (link: UcsiLink) (off: int) (bits: int) : int64 =
    if not link.UFresh && not link.UGone then
        ucsiDsm link 2L |> ignore
        link.UFresh <- true
    ucsiRead link off bits
let private ucsiWrite (link: UcsiLink) (off: int) (v: uint64) =
    link.UFresh <- false
    if not link.UGone then
        aRegStatus <- 0
        if off = Ucsi.OFF_CONTROL then aRegWrite 0 (link.UBase + int64 off) 64 (int64 v) 0L
        if off <> Ucsi.OFF_CONTROL || aRegStatus <> 0 then ucsiFault link "mailbox write failed"
        else ucsiDsm link 1L |> ignore

let private ucsiBus (link: UcsiLink) : Ucsi.UcsiBus =
    { ReadByte = (fun off -> byte (ucsiRead link off 8 &&& 0xFFL))
      WriteByte = (fun _ _ -> ucsiFault link "mailbox write refused")
      Read16 = (fun off -> uint16 (ucsiFetch link off 16 &&& 0xFFFFL))
      Read32 = (fun off -> uint32 (ucsiFetch link off 32 &&& 0xFFFFFFFFL))
      Read64 = (fun off -> uint64 (ucsiFetch link off 64))
      Write64 = (fun off v -> ucsiWrite link off v)
      Relax = (fun () ->
          link.UFresh <- false
          aSleep 20L) }

// The mailbox is the first writable Memory32Fixed that holds the 1.2 layout.
let private ucsiBind (n: int) : UcsiLink option =
    // 6f8398c2-7ca4-11e4-ad36-631042b5008f in ToUUID byte order
    let uuid = abNew 16
    bufWriteLE uuid 0 8 0x11E47CA46F8398C2L
    bufWriteLE uuid 8 8 0x8F00B542106336ADL
    let args = [| OBuf uuid; OInt 1L; OInt 0L; OPkg [||] |]
    let dsm = childNamed n "_DSM"
    let functions = match evalNode dsm args with OBuf b when aErr = 0 && b.BLen > 0 -> abGet b 0 | _ -> 0
    let crs = evalChild n segCRS
    aErr <- 0
    let resources = match crs with OBuf b -> resDecode b | _ -> None
    let mutable found = None
    match resources with
    | Some rs when (functions &&& 7) = 7 ->
        for r in rs do
            if Option.isNone found && r.RKind = rkFixMem32 && r.RV.[0] = 1L && r.RV.[1] > 0L &&
               r.RV.[2] >= int64 Ucsi.MAILBOX_SIZE_V1 && r.RV.[1] + r.RV.[2] <= 0x100000000L then
                found <- Some { UNode = n; UDsm = dsm; UArgs = args; UBase = r.RV.[1]
                                USize = int (min r.RV.[2] (int64 Ucsi.MAILBOX_SIZE_V2))
                                UGone = false; UFresh = false }
    | _ -> ()
    found

let private ucsiReport (st: Ucsi.UcsiState) (con: int) =
    match Ucsi.getPowerDeliveryStatus Ucsi.readOnlyCap st con with
    | Ucsi.UcsiOk p ->
        putS "@UCSI con="
        putd con
        putS " connected="
        putd (if p.Connected then 1 else 0)
        putS " source="
        putd (if p.Connected && p.IsProvider then 1 else 0)
        putS " mv="
        putd p.NegotiatedMv
        putS " ma="
        putd p.NegotiatedMa
        putS " sink="
        putd (if p.Connected && p.SinkPathEnabled then 1 else 0)
        nl ()
    | Ucsi.UcsiErr _ -> ()

// One attempt per boot, from acpiMain only: never inside a request or AML.
let private ucsiStart () =
    let find hid = if ucsiStarted then -1 else findDevice (abOfString hid) 0
    let usbc = find "USBC000"
    let n = if usbc >= 0 then usbc else find "PNP0CA0"
    ucsiStarted <- true
    if n >= 0 then
        match ucsiBind n with
        | None -> putS "[acpi] UCSI: device has no usable _DSM or mailbox\n"
        | Some link ->
            let st = Ucsi.createState (ucsiBus link)
            st.PollLimit <- 50      // per command wait, 20 ms each
            let v2 = Ucsi.readVersion st >= Ucsi.VERSION_2_0
            if v2 && link.USize < Ucsi.MAILBOX_SIZE_V2 then ucsiFault link "mailbox too small for version 2.0"
            // Completion is polled; leaving its notification on would raise
            // an SCI for every command.
            let all = if v2 then Ucsi.ALL_NOTIFICATIONS_V20 else Ucsi.ALL_NOTIFICATIONS_V12
            match Ucsi.init st (all ^^^ Ucsi.NTFY_CMD_COMPLETE) with
            | Ucsi.UcsiOk _ when not link.UGone ->
                putS "[acpi] UCSI version=0x"
                outHex (int64 st.Version)
                putS " connectors="
                putd st.Ports.Length
                nl ()
                ucsi <- Some (link, st)
                for con = 1 to st.Ports.Length do ucsiReport st con
            | _ ->
                if st.NotificationMask <> 0us && not link.UGone then Ucsi.setNotificationEnable st 0us |> ignore
                putS "[acpi] UCSI: initialization failed\n"

// One connector change per Notify: the PPM notifies again for the next one.
let private ucsiService () =
    match ucsi with
    | Some (link, st) when st.IrqPending ->
        link.UFresh <- false
        match Ucsi.pollConnectorChange st with
        | Ucsi.UcsiOk None -> ()
        | Ucsi.UcsiOk (Some ev) ->
            if Option.isSome ev.RefreshError then putS "[acpi] UCSI: connector refresh incomplete\n"
            if not link.UGone then ucsiReport st ev.Connector
        | Ucsi.UcsiErr Ucsi.UcsiErrDeviceGone -> ucsiFault link "device gone"
        | Ucsi.UcsiErr _ -> putS "[acpi] UCSI: connector event failed\n"
        if link.UGone then ucsi <- None
    | _ -> ()

// Before the drivers quiesce: the _DSM may need the EC.
let private ucsiShutdown () =
    match ucsi with
    | Some (link, st) ->
        link.UFresh <- false
        match Ucsi.setNotificationEnable st 0us with
        | Ucsi.UcsiErr _ -> putS "[acpi] UCSI: notifications not disabled\n"
        | Ucsi.UcsiOk _ -> ()
    | None -> ()
    ucsi <- None
    ucsiStarted <- true

let private reqTypec (m: AcpiPacket) =
    match ucsi with
    | None -> acpiWrite32 m 4 -1
    | Some (_, st) ->
        match Ucsi.getPowerDeliveryStatus Ucsi.readOnlyCap st (acpiRead32 m 16) with
        | Ucsi.UcsiErr _ -> acpiWrite32 m 4 -2
        | Ucsi.UcsiOk p ->
            let source = if p.Connected && p.IsProvider then 2 else 0
            let sink = if p.Connected && p.SinkPathEnabled then 4 else 0
            acpiWrite32 m 16 st.Ports.Length
            acpiWrite32 m 20 ((if p.Connected then 1 else 0) ||| source ||| sink)
            acpiWrite32 m 24 p.NegotiatedMv
            acpiWrite32 m 28 p.NegotiatedMa
            acpiWrite32 m 4 0

// ---- orderly shutdown: quiesce, then the ACPI state ----------------------------------
// Registration selects timeout, order and name, never the destination.
// Each driver stops DMA/interrupts and returns the same buffer on its own
// ack endpoint; timeouts and ascending-order power groups are unchanged.
[<PerProc>]
let private qEvents : SendEndpoint[] = Array.zeroCreate 32
[<PerProc>]
let private qReturn : RecvEndpoint[] = Array.zeroCreate 32
[<PerProc>]
let qTmo : int64<ms>[] = Array.zeroCreate 32
[<PerProc>]
let qPend : int[] = Array.zeroCreate 32
[<PerProc>]
let qOrder : int[] = Array.zeroCreate 32
[<PerProc>]
let qName : ABuf[] = Array.create 32 (abNew 0)
[<PerProc>]
let mutable private qN = 0
let reqQuiesceRegister (port: AcpiProvider) (m: AcpiPacket) =
    let mutable i = 0
    while i < qN && qEvents.[i] <> port.Events do i <- i + 1
    if i >= 32 then acpiWrite32 m 4 -1
    else
        qEvents.[i] <- port.Events
        qReturn.[i] <- port.Return
        let t = acpiRead32 m 24
        qTmo.[i] <- if t > 0 then int64 t * 1L<ms> else 2000L<ms>
        qName.[i] <- pStr m 32<bytes>
        let o = acpiRead32 m 28
        qOrder.[i] <- if o > 0 then o else 50
        if i = qN then qN <- qN + 1
        acpiWrite32 m 4 0
let putQName (i: int) =
    putS "[acpi] quiesce "
    putBytes qName.[i]
let quiesceSend (i: int) (target: int) =
    let h = bufAlloc 256
    qPend.[i] <- 0
    if h <> 0 then
        let m = acpiPacket h
        acpiWrite32 m 0 15
        acpiWrite32 m 16 target
        if acpiSendPacket qEvents.[i] h <> 1 then
            bufRelease h
            putQName i
            putS ": channel unavailable, skipped"
            nl ()
        else qPend.[i] <- h
let quiesceAck (i: int) (elapsed: int64<ms>) =
    let r = endpointTryRecv qReturn.[i]
    if r = ENDPOINT_CLOSED then
        qPend.[i] <- 0
        putQName i
        putS ": channel closed, skipped\n"
    elif r > 0 && acpiAcceptPacket qReturn.[i] r then
        if r = qPend.[i] && acpiRead32 (acpiPacket r) 0 = 16 then
            qPend.[i] <- 0
            putQName i
            putS ": done in "
            putd (int elapsed)
            putS " ms"
            nl ()
        bufRelease r
let quiesceExpire (elapsed: int64<ms>) =
    let mutable i = 0
    while i < qN do
        if qPend.[i] <> 0 && elapsed >= qTmo.[i] then
            qPend.[i] <- 0
            putQName i
            putS ": no ack within "
            putd (int qTmo.[i])
            putS " ms, going on"
            nl ()
        i <- i + 1
let quiescePending () : int =
    let mutable n = 0
    let mutable i = 0
    while i < qN do
        if qPend.[i] <> 0 then n <- n + 1
        i <- i + 1
    n
let quiesceGroup (order: int) (target: int) =
    let t0 = nowUs ()
    let mutable i = 0
    while i < qN do
        if qOrder.[i] = order then quiesceSend i target
        i <- i + 1
    while quiescePending () > 0 do
        let elapsed = usToMsFloor (nowUs () - t0)
        let mutable j = 0
        while j < qN do
            if qPend.[j] <> 0 then quiesceAck j elapsed
            j <- j + 1
        quiesceExpire elapsed
        if quiescePending () > 0 then
            let mutable replies = Never
            let mutable deadline = deadlineNever
            for k = 0 to qN - 1 do
                if qPend.[k] <> 0 then
                    replies <- Choose (EndpointReadable qReturn.[k], replies)
                    deadline <- deadlineEarliest deadline (deadlineAtUs (t0 + msToUs qTmo.[k]))
            syncUntil replies deadline |> ignore
let nextOrder (level: int) : int =
    let mutable next = -1
    let mutable i = 0
    while i < qN do
        if qOrder.[i] > level && (next < 0 || qOrder.[i] < next) then next <- qOrder.[i]
        i <- i + 1
    next
let quiesceGroups (target: int) =
    let mutable level = nextOrder 0
    while level >= 0 do
        quiesceGroup level target
        level <- nextOrder level
let quiesceAll (target: int) =
    if qN > 0 then
        putS "[acpi] quiesce: "
        putd qN
        putS " driver(s), target "
        putd target
        nl ()
        // ascending order groups (10 display, 20 net, 30 USB, 40 storage, 50
        // default); one group at a time, its drivers in parallel
        quiesceGroups target

let reqPoweroff (hw: AcpiPowerHardware) (m: AcpiPacket) =
    ucsiShutdown ()
    quiesceAll 5
    evalPathInt "\\_TTS" 5 |> ignore
    let types = sleepTypes "\\_S5_"
    let ta, tb = match types with Some value -> value | None -> hw.SleepA, hw.SleepB
    evalPathInt "\\_PTS" 5 |> ignore
    evalPathInt "\\_SI_._SST" 0 |> ignore
    putS "[acpi] S5 prepared: SLP_TYPa="
    putd ta
    putS " SLP_TYPb="
    putd tb
    nl ()
    // the PM1 write itself (pci.fs); returns only on failure
    if Option.isSome types then acpiPoweroffWith hw ta tb
    acpiWrite32 m 4 -1
let reqReboot hw (m: AcpiPacket) =
    ucsiShutdown ()
    quiesceAll 6
    evalPathInt "\\_TTS" 5 |> ignore
    acpiRebootWith hw
    acpiWrite32 m 4 -1

let private acpiSubscribe (tx: SendEndpoint) (m: AcpiPacket) =
    let mutable i = 0
    while i < acpiSubN && acpiSubs.[i] <> tx do i <- i + 1
    if i >= acpiSubs.Length then acpiWrite32 m 4 -1
    else
        if i = acpiSubN then
            acpiSubs.[i] <- tx
            acpiSubN <- acpiSubN + 1
        acpiWrite32 m 4 0

let private acpiHandle hw routes (port: AcpiProvider) (h: int) =
    let m = acpiPacket h
    if m.AcpiSize < 8 then bufRelease h
    else
        let kind = acpiRead32 m 0
        match port.Role with
        | AcpiButtons | AcpiNamespace when kind = 1 && m.AcpiSize >= 25 -> reqFind m
        | AcpiButtons | AcpiNamespace when kind = 2 && m.AcpiSize >= 41 -> reqEval port.Role m
        | AcpiNamespace when kind = 3 && m.AcpiSize >= 41 -> reqRes m
        | AcpiNamespace when kind = 4 && m.AcpiSize >= 41 -> reqPrt m
        | AcpiButtons when kind = 5 -> acpiSubscribe port.Events m
        | AcpiEmbeddedControl when kind = 7 && m.AcpiSize >= 20 -> reqEcQuery m
        | AcpiEmbeddedControl when kind = 8 -> reqEcUp port m
        | AcpiEmbeddedControl when kind = 13 && m.AcpiSize >= 20 -> reqGpeRegister port.Events m
        | AcpiRoute when kind = 10 && m.AcpiSize >= 28 -> reqRoute routes m
        | AcpiPower when kind = 11 -> reqPoweroff hw m
        | AcpiPower when kind = 12 -> reqReboot hw m
        | AcpiPower when kind = 17 && m.AcpiSize >= 32 -> reqTypec m
        | AcpiQuiesce when kind = 14 && m.AcpiSize >= 33 -> reqQuiesceRegister port m
        | _ -> acpiWrite32 m 4 -1
        drainNotify ()
        if (port.Role = AcpiEmbeddedControl && kind = 7) || acpiSendPacket port.Reply h <> 1 then bufRelease h

// ---- boot log: devices as Linux's /sys/bus/acpi would show them ------------------
// "@ADEV <path> <hid|-> <sta decimal|->": one line per ACPI device object,
// the same fields as Linux's /sys/bus/acpi/devices/*/{path,hid,status}
let putIdOrDash (ok: bool) (h: AObj) =
    if ok then putBytes (idStr h) else putS "-"
// line-atomic: both evaluations (which may block on the EC driver) come first
let adevPrint (n: int) (h: AObj) (hf: bool) (st: AObj) (sf: bool) (sok: bool) =
    putS "@ADEV "
    outPath n
    putS " "
    putIdOrDash hf h
    putS " "
    if not sf then putS "-"
    elif not sok then putS "0"
    else (match st with OInt x -> putd (int x) | _ -> putS "0")
    nl ()
let adevLine (n: int) =
    let h = evalChild n segHID
    let hf = childFound && aErr = 0
    aErr <- 0
    let st = evalChild n segSTA
    let sf = childFound
    let sok = aErr = 0
    aErr <- 0
    adevPrint n h hf st sf sok
let logRoutes (routes: AcpiRoutes) =
    let mutable i = 0
    while i < routes.Pins.Length do
        let bdf, pin = routes.Pins.[i]
        if pin >= 1 && pin <= 4 then
            let b = bdfBus bdf
            let d = bdfDev bdf
            // AML evaluation can block; finish it before printing the line.
            let v = routeIrq routes b d pin 0
            putS "[acpi] INTx "
            putx8 b
            putS ":"
            putd d
            putS "."
            putd (bdfFn bdf)
            putS " pin "
            putd pin
            if v < 0 then putS " -> none"
            else
                putS " -> gsi "
                putd (v &&& 0xFFFFFF)
                putS " level="
                putd ((v >>> 25) &&& 1)
                putS " low="
                putd ((v >>> 24) &&& 1)
            nl ()
        i <- i + 1

// Linux's pci_link driver disables every interrupt link when it binds and
// re-enables it (_SRS) on first use; do the same so _STA/_CRS agree with it
let segDIS = nsSegOf "_DIS"
let disableLinks () =
    // A _DIS can change _STA. Walk once rather than repeatedly indexing
    // the changing list of present links and re-evaluating earlier devices.
    let link = abOfString "PNP0C0F"
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        if nsType.[n] = tyDevice && devHasId n link && devPresent n then
            let d = nsChild n segDIS
            if d >= 0 then evalNode d (Array.create 0 ONone) |> ignore
            aErr <- 0
        n <- nsWalkNext 0 n
// after EC_UP: _STA of EC-backed devices (battery present bit) can change;
// the last @ADEV line per path is the state (harness/multi/devices/acpi)
let relistDevices () =
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        if nsType.[n] = tyDevice || nsType.[n] = tyProc || nsType.[n] = tyThermal || nsType.[n] = tyPower then adevLine n
        n <- nsWalkNext 0 n
let logDevices routes =
    disableLinks ()
    yield_ ()
    // route INTx of every PCI function first: Linux enables (_SRS) a link
    // when a driver enables the device, before userspace looks at _STA
    logRoutes routes
    // Keep the root bridge's large _PRT dump separate from route evaluation.
    yield_ ()
    adevLine 0
    let mutable n = nsWalkNext 0 0
    let mutable count = 0
    while n >= 0 do
        if nsType.[n] = tyDevice || nsType.[n] = tyProc || nsType.[n] = tyThermal || nsType.[n] = tyPower then
            dumpDev n
            adevLine n
            count <- count + 1
            // Synchronous UART output must not occupy an entire CPU sweep.
            if count &&& 3 = 0 then yield_ ()
        n <- nsWalkNext 0 n
    putS "[acpi] devices: "
    putd count
    nl ()

// ---- thermal zones -------------------------------------------------------------------
// Keep @TZ a single boot snapshot comparable with Linux sysfs. Subsequent
// changes have a separate prefix. Publish hot/critical upward crossings as
// ACPI thermal events on the zone path (0xf1 / 0xf0).
let private thermalLine (z: ThermalZone) boot =
    putS (if boot then "@TZ " else "[acpi] thermal ")
    outPath z.Node
    let milli v = putd (int ((v - z.Offset) * 100L))
    if z.Temperature >= 0L then
        putS " temp="
        milli z.Temperature
    elif not boot then putS " temp=unknown"
    for i = 0 to 12 do
        if z.Trips.[i] >= 0L then
            if i = 0 then putS " critical="
            elif i = 1 then putS " hot="
            elif i = 2 then putS " passive="
            else
                putS " active"
                putd (i - 3)
                putS "="
            milli z.Trips.[i]
    if not boot then
        putS " crossed=0x"
        outHex (int64 z.Crossed)
    nl ()

let private optTripDk (raw: int64) : int option =
    if AcpiThermal.isValidRawDecikelvin raw then Some (int raw) else None

let private thermalConfigOfZone (z: ThermalZone) : AcpiThermal.ThermalZoneConfig =
    let crt = optTripDk z.Trips.[0]
    let rawHot = optTripDk z.Trips.[1]
    let hot =
        match crt, rawHot with
        | Some c, Some h when h > c -> Some c
        | _ -> rawHot
    let psv = optTripDk z.Trips.[2]
    let active = Array.zeroCreate AcpiThermal.activeTripCount
    let mutable prev = -1
    for i = 0 to AcpiThermal.activeTripCount - 1 do
        match optTripDk z.Trips.[3 + i] with
        | Some dk when prev < 0 || dk <= prev ->
            active.[i] <- Some dk
            prev <- dk
        | _ -> active.[i] <- None
    { Name = "TZ"
      CriticalDk = crt
      HotDk = hot
      PassiveDk = psv
      ActiveDk = active
      Tc1 = 4
      Tc2 = 3
      TspDs = AcpiThermal.defaultTspDs
      HysteresisDk = AcpiThermal.defaultHysteresisDk
      MaxConsecutiveFaults = AcpiThermal.defaultMaxConsecutiveFaults }

let private syncPanel (p: AcpiPanel.Panel) =
    match powerPolicy with
    | Some st when not st.DisplayDimmed ->
        let actual = AcpiPanel.level p
        if st.BacklightPct <> actual then
            powerPolicy <- Some { st with BacklightPct = actual; SavedBacklightPct = actual }
    | _ -> ()

let private applyPowerDirectives (dirs: AcpiPower.PowerDirective[]) =
    for d in dirs do
        match d, panel with
        | AcpiPower.DirSetBacklight target, Some p ->
            if not (AcpiPanel.setLevel p target) then putS "[acpi] _BCM failed\n"
            syncPanel p
        | _ -> ()

let private stepPowerPolicy (ev: AcpiPower.PowerEvent) =
    match powerPolicy with
    | Some st ->
        match AcpiPower.step st ev with
        | AcpiPower.PowerOk (next, dirs) ->
            powerPolicy <- Some next
            applyPowerDirectives dirs
        | AcpiPower.PowerErr _ -> ()
    | None -> ()

let private reportSupplies () =
    refreshSupplies <- false
    let struct (mode, sample) = Battery.report supplies
    match powerPolicy with
    | Some st ->
        if st.Supply <> mode then stepPowerPolicy (AcpiPower.AcAdapterChanged mode)
    | None ->
        // The service has no runtime driver drain/S3 or unattended shutdown
        // authority. Keep publishing thermal crossings; do not enter a pending
        // transition that nobody can complete.
        let cfg = AcpiPower.defaultPolicyConfig ()
        let policy =
            { cfg with HotAction = AcpiPower.ActionIgnore; CriticalAction = AcpiPower.ActionIgnore
                       EmergencyBatteryAction = AcpiPower.ActionIgnore }
        match AcpiPower.createState policy mode with
        | AcpiPower.PowerOk st -> powerPolicy <- Some st
        | AcpiPower.PowerErr _ -> ()
    stepPowerPolicy (AcpiPower.BatteryUpdated sample)

let private bindPanel () =
    let bcm = nsSegOf "_BCM"
    let bcl = nsSegOf "_BCL"
    let mutable n = nsWalkNext 0 0
    let onBattery =
        match powerPolicy with
        | Some st -> st.Supply = AcpiPower.OnBattery
        | None -> false
    panel <- None
    while n >= 0 && Option.isNone panel do
        if nsType.[n] = tyDevice && nsChild n bcm >= 0 && nsChild n bcl >= 0 && devPresent n then
            panel <- AcpiPanel.tryBind n onBattery
        n <- nsWalkNext 0 n
    match panel with
    | Some p -> syncPanel p
    | None -> ()

// Snapshot-only clients must not call AML, open EC sessions, or follow
// references into the ACPI owner's per-process thermal state.
let mutable private hottestTenths = -10000
let mutable private lastWake = 0
let mutable private sleeping = false
let powerSnapshot () = struct (hottestTenths, sleeping, lastWake)
let internal enteringSleep () = sleeping <- true
let internal recordRtcWake fromS3 =
    lastWake <- if fromS3 then 3 else 1
    sleeping <- false

let private serviceThermal boot =
    if zones.Length > 0 then
        let now = int64 (nowMs ())
        let mutable hottest = -10000
        let mutable updated = false
        for i = 0 to zones.Length - 1 do
            let z = zones.[i]
            if thermalDue z now then
                let before = z.Crossed
                let refresh = z.Refresh
                let changed = thermalSample z now
                if changed then thermalLine z boot
                // Firmware thresholds are only available AFTER thermalSample,
                // and can change again on Notify(0x81/0x82) or EC registration.
                if refresh then
                    match AcpiThermal.createZone (thermalConfigOfZone z) with
                    | AcpiThermal.ThermalOk initial ->
                        match thermalStates.[i] with
                        | Some prev -> thermalStates.[i] <- Some { prev with Config = initial.Config }
                        | None -> thermalStates.[i] <- Some initial
                    | AcpiThermal.ThermalErr _ -> thermalStates.[i] <- None
                match thermalStates.[i] with
                | Some st when changed || (if z.Temperature < 0L then not st.FailClosed else st.PassiveActive && st.PassiveThrottle < 100) ->
                    // Repeated invalid polls count even when the log is unchanged.
                    let next, _ = AcpiThermal.evaluateSample st z.Temperature
                    if next.FailClosed <> st.FailClosed then
                        putS "[acpi] thermal sensor "
                        outPath z.Node
                        putS (if next.FailClosed then " failed, maximum cooling requested\n" else " recovered\n")
                    thermalStates.[i] <- Some next
                    updated <- true
                | None -> updated <- true
                | _ -> ()
                let rising = z.Crossed &&& ~~~before
                if rising &&& 3 <> 0 then
                    let event = if rising &&& 1 <> 0 then 0xF0 else 0xF1
                    putS "[acpi] thermal trip "
                    outPath z.Node
                    putS (if event = 0xF0 then " critical\n" else " hot\n")
                    publishNotify z.Node event
            if z.Temperature >= 0L then hottest <- max hottest (int (z.Temperature - z.Offset))
        hottestTenths <- hottest
        if updated then stepPowerPolicy (AcpiPower.ThermalUpdated (AcpiPower.aggregateZones thermalStates))

let private bindThermal () =
    let mutable found = []
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        if nsType.[n] = tyThermal then found <- thermalZone n :: found
        n <- nsWalkNext 0 n
    zones <- List.toArray found
    thermalStates <- Array.create zones.Length None
    serviceThermal true

// The interpreter keeps its state (namespace arrays, objects, dispatch
// closures) in module-level globals. The proc collector's roots are only the
// stack and the cleaner table, so a collection would leave those globals
// dangling. Until globals are GC roots (track K) this proc must never
// collect: a large heap, idle collections off, and a tripwire that withdraws
// the service (clients fall back) if a collection happens anyway.
let acpiHeapBytes = 32L * 1024L * 1024L<bytes>
[<PerProc>]
let mutable private acpiGc0 = 0
let acpiHeapLine () =
    putS "[acpi] heap used="
    putd (int (gcUsedBytes () / 1024L<bytes>))
    putS " KB of "
    putd (int (gcSemispaceBytes () / 1024L<bytes>))
    putS " KB, collections="
    putd (gcCollections () - acpiGc0)
    nl ()
let acpiGcTripped () : bool =
    gcCollections () <> acpiGc0
let acpiWithdraw (sci: AcpiSci) =
    if sciIoIdx >= 0 then ioapicWriteRegAt sci.Ioapic (0x10<regoff> + sciIoIdx * 2<regoff>) (sciRedir ||| 0x10000)
    putS "[acpi] FATAL: the ACPI proc's heap was collected; AML state is not GC-rooted. Service withdrawn."
    nl ()
    acpiHeapLine ()

let private acpiMain ((hw: AcpiPowerHardware), routes, sci, (rsdp, dsdt, fadt), (ports: AcpiProvider option[]), (observers: SendEndpoint option[])) =
    bufCapStrict ()
    gcDisableIdle ()
    acpiGc0 <- gcCollections ()
    acpiAmlCollectFrom rsdp dsdt fadt
    putS "[acpi] AML tables: "
    putd acpiAmlCount
    nl ()
    // handlers present in the OS: memory, I/O, PCI config; EC once bound
    regMask <- 0x07
    yield_ ()
    acpiBringUp ()
    yield_ ()
    // APIC mode, as Linux's acpi_bus_init_irq does (selects the GSI _PRTs)
    let pic = resolveStrPath (abOfString "\\_PIC") 0
    if pic >= 0 then
        evalNode pic (Array.create 1 (OInt 1L)) |> ignore
        aErr <- 0
    putS "[acpi] namespace nodes: "
    putd nsCount
    putS " load errors: "
    putd loadErrors
    nl ()
    putS "@BEGIN"
    nl ()
    logDevices routes
    putS "@END"
    nl ()
    yield_ ()
    sciInit hw.Mode fadt routes.IsaGsi sci
    logGpes ()
    bindSupplies ()
    reportSupplies ()
    bindPanel ()
    bindThermal ()
    // With an EC, UCSI waits for EC_UP: its _DSM may need EC regions.
    if ecNode () < 0 then ucsiStart ()
    acpiHeapLine ()
    putS "[acpi] service ready"
    nl ()
    for observer in observers do
        match observer with
        | Some tx -> endpointTrySend tx 1 |> ignore
        | None -> ()
    let selected = Array.create 1 -1
    let irq = if sciIoIdx >= 0 then WaitIrq sciWait else Never
    let requestEvent () =
        let mutable event = irq
        for i in 0 .. ports.Length - 1 do
            match ports.[i] with
            | Some p ->
                event <- Choose (Wrap (endpointRecvEvent p.Request, fun h -> selected.[0] <- i; h), event)
            | None -> ()
        event
    let mutable evt = requestEvent ()
    let mutable serviceSci = sciIoIdx >= 0
    while not (acpiGcTripped ()) do
        // One request per connection per slice, even if another client floods.
        yield_ ()
        // Boot and background AML (_TMP, _BST, _BCM, ...) can also issue
        // Notify. Dispatch after evaluation, before sleeping for another IRQ.
        let mutable work = notifyHead < notifyTail
        if work then drainNotify ()
        let mutable rebuild = false
        let mutable i = 0
        while i < ports.Length && not (acpiGcTripped ()) do
            match ports.[i] with
            | Some p ->
                let h = endpointTryRecv p.Request
                if h = -2 then
                    ports.[i] <- None
                    rebuild <- true
                elif h >= 0 then
                    work <- true
                    if acpiAcceptPacket p.Request h then acpiHandle hw routes p h
            | None -> ()
            i <- i + 1
        if not (acpiGcTripped ()) && rebuild then evt <- requestEvent ()
        if not (acpiGcTripped ()) && not work && not serviceSci then
            selected.[0] <- -1
            // _TZP is firmware's requested sampling period. A zero period
            // means the zone relies solely on Notify.
            let mutable next = deadlineNever
            for z in zones do
                if z.Check || z.Refresh then next <- deadlineInUs 0L<us>
                elif z.PollMs > 0L then next <- deadlineEarliest next (deadlineAtUs (msToUs (z.DueMs * 1L<ms>)))
            let h = syncUntil evt next
            let i = selected.[0]
            if i < 0 && h <> NOT_READY then serviceSci <- true
            if i >= 0 then
                if h = -2 then
                    ports.[i] <- None
                    evt <- requestEvent ()
                elif h >= 0 then
                    match ports.[i] with
                    | Some p when acpiAcceptPacket p.Request h -> acpiHandle hw routes p h
                    | _ -> ()
        if not (acpiGcTripped ()) then
            if powerLogPending <> 0 then
                powerLogPending <- 0
                relistDevices ()
                bindSupplies ()
                reportSupplies ()
                bindPanel ()
                for z in zones do z.Refresh <- true
                ucsiStart ()
            // Consume a pending IRQ even when clients keep the service busy.
            if serviceSci || trySync irq = 1 then
                sciPoll sci
                serviceSci <- false
            ucsiService ()
            serviceThermal false
            if refreshSupplies then reportSupplies ()
            match panel with
            | Some p when AcpiPanel.flush p -> syncPanel p
            | _ -> ()
    // Retirement closes the endpoints and drops any queued buffer grants.
    acpiWithdraw sci

// Spawn after ACPI/PCI discovery, with the scheduler and clock ready.
let acpiStart hw routes sci tables (ports: AcpiProvider option[]) (observers: SendEndpoint option[]) =
    let wire id =
        let mutable ok = true
        let bindPort port =
            match port with
            | None -> None
            | Some p ->
                let b = acpiBindProvider p id
                if Option.isNone b then ok <- false
                b
        let bindObserver observer =
            match observer with
            | None -> None
            | Some tx ->
                let e = endpointMoveSend tx id false
                if e = 0L<_> then
                    ok <- false
                    None
                else Some e
        let bound = Array.map bindPort ports
        let ready = Array.map bindObserver observers
        if ok then Some (hw, routes, sci, tables, bound, ready) else None
    let id = spawnWithEndpointWiring "acpi" 0 (heapSize acpiHeapBytes) 65536L<bytes> wire acpiMain
    if id = 0L<procidentity> then
        for port in ports do
            match port with
            | Some p ->
                endpointCloseRecv p.Request |> ignore
                endpointCloseSend p.Reply |> ignore
                if p.Events <> 0L<_> then endpointCloseSend p.Events |> ignore
                if p.Return <> 0L<_> then endpointCloseRecv p.Return |> ignore
            | None -> ()
        for ready in observers do
            match ready with
            | Some tx -> endpointCloseSend tx |> ignore
            | None -> ()
    id

[<AutoOpen>]
module AcpiSvc

// ACPI service proc (track P): owns the AML namespace in its own GC heap and
// answers requests over a ring. Protocol (all offsets into msgPayload):
//
//   client: m = msgAlloc 4096; fill request; ringTryWriteWake acpiReqRing m
//           then sync (Recv replyRing) -> the same m comes back, answered.
//   request  +0 kind (i32)   +8 reply ring (i64)   +16.. kind-specific
//   reply    +4 status (i32: 0 ok, <0 error)        +16.. kind-specific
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
//   5 SUBSCRIBE +24 ring for notifications; each Notify sends a fresh msg:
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
//              both reply only on failure (acpi_client.fs acpiSvcPoweroff/Reboot)
//   14 QUIESCE_REGISTER +16 ring +24 timeout ms +28 order +32 name (below)
//   13 GPE_REGISTER +16 gpe, +24 ring: the service enables the GPE and sends
//              gpe+1 to the ring on each event (EC driver)
// Events: the service owns the SCI. Fixed power/sleep button -> NOTIFY
// "LNXPWRBN"/"LNXSLPBN" 0x80; GPE _Lxx/_Exx run here, their Notify()s go to
// subscribers (kind 6). Boot log: @ADEV (devices), @GPE, @TZ (thermal zones),
// @AC/@BAT (power supply), INTx routes.

let acpiSubs : int[] = Array.zeroCreate 16
let mutable acpiSubN = 0

let pRd32 (m: int) (off: int) = ptrRead32 (msgPayload m + off)
let pWr32 (m: int) (off: int) (v: int) = ptrWrite32 (msgPayload m + off) v
// i64 payload fields (AML integers, sizes); ring fields stay int until M6
let pRd64 (m: int) (off: int) : int64 = kRd64 (kptrOf (int64 (msgPayload m))) off
let pWr64 (m: int) (off: int) (v: int64) = kWr64 (kptrOf (int64 (msgPayload m))) off v
let pRdRing (m: int) (off: int) : int = ptrRead64 (msgPayload m + off)
let pWrRing (m: int) (off: int) (r: int) = ptrWrite64 (msgPayload m + off) r

let pStr (m: int) (off: int) : ABuf =
    let a = msgPayload m + off
    let mutable n = 0
    while n < 255 && ptrRead8 (a + n) <> 0 do n <- n + 1
    let b = abNew n
    let mutable i = 0
    while i < n do
        abSet b i (ptrRead8 (a + i))
        i <- i + 1
    b
let pPutBuf (m: int) (off: int) (b: ABuf) (maxLen: int) =
    let a = msgPayload m + off
    let n = if b.BLen < maxLen - 1 then b.BLen else maxLen - 1
    let mutable i = 0
    while i < n do
        ptrWrite8 (a + i) (abGet b i)
        i <- i + 1
    ptrWrite8 (a + n) 0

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

// ---- notifications -------------------------------------------------------------
let drainNotify () =
    while notifyHead < notifyTail do
        let n = notifyNode.[notifyHead % notifyCap]
        let v = notifyVal.[notifyHead % notifyCap]
        notifyHead <- notifyHead + 1
        putS "[acpi] Notify "
        outPath n
        putS " 0x"
        outHex (int64 v)
        nl ()
        let mutable i = 0
        while i < acpiSubN do
            let m = msgAlloc 256
            if m <> 0 then
                pWr32 m 0 6
                pWr32 m 16 v
                pPutBuf m 24 (pathOf n) 200
                if ringTryWriteWake acpiSubs.[i] m = 0 then msgRelease m
            i <- i + 1

// ---- SCI, fixed events, GPEs -------------------------------------------------------
// The service owns the SCI (FADT SCI_INT through the IOAPIC). Model: ACPICA's
// evgpe/evevent. At init every GPE is disabled and its status cleared, then
// GPEs with a \_GPE._Lxx/_Exx method that no device lists in _PRW (wake-only)
// are enabled, plus GPEs a driver registered (EC: acpiGpeRegister). The fixed
// power/sleep buttons are enabled when the FADT says they are fixed hardware.
// The ISR masks the SCI pin, sets sciFlag and wakes the service proc, which
// dispatches and unmasks.
let mutable sciPm1a = 0
let mutable sciPm1b = 0
let mutable sciPm1Len = 0
let mutable sciGpe0 = 0
let mutable sciGpe0Len = 0
let mutable sciGpe1 = 0
let mutable sciGpe1Len = 0
let mutable sciGpe1Base = 0
let mutable sciGpeCount = 0
let mutable sciIrq = -1
let mutable sciGsi = -1
let mutable sciRedir = 0
let mutable sciIoIdx = -1
let mutable sciPage : KPtr = kptrNull   // +0 flag, +4 waiter state addr, +8 ISR count, +64 ISR
let mutable sciFixedPwr = 0
let mutable sciFixedSlp = 0
let mutable sciCount = 0
let sciVector = 0x4B
let mutable sciUseIrq = 1          // route the SCI (0: poll only)
let mutable sciUseFlag = 1         // wait on the ISR flag (0: poll only)
// per GPE: 0 none, 1 level method, 2 edge method, 3 driver ring; wake marks
let gpeKind : int[] = Array.zeroCreate 256
let gpeNode : int[] = Array.create 256 -1
let gpeWake : int[] = Array.zeroCreate 256
let gpeOn : int[] = Array.zeroCreate 256
let gpeCount : int[] = Array.zeroCreate 256
let gpeRing : int[] = Array.zeroCreate 256

// FADT block address: an I/O port (legacy field, else the X_ GAS's low dword)
let fadtIoAddr (f: KPtr) (legacyOff: int) (gasOff: int) : int =
    let lg = kRd32 f legacyOff
    if lg <> 0 then lg
    elif kRd32 f 4 > gasOff + 4 then kRd32 f (gasOff + 4)
    else 0
let sciReadFadt () =
    if acpiFadt <> 0 then
        let f = acpiTabK (int64 acpiFadt)
        sciIrq <- kRd16 f 46
        sciPm1a <- fadtIoAddr f 56 148
        sciPm1b <- fadtIoAddr f 60 160
        sciPm1Len <- kRd8 f 88
        sciGpe0 <- fadtIoAddr f 80 220
        sciGpe1 <- fadtIoAddr f 84 232
        sciGpe0Len <- kRd8 f 92
        sciGpe1Len <- kRd8 f 93
        sciGpe1Base <- kRd8 f 94
        let flags = kRd32 f 112
        sciFixedPwr <- if ((flags >>> 4) &&& 1) = 0 then 1 else 0
        sciFixedSlp <- if ((flags >>> 5) &&& 1) = 0 then 1 else 0
        let n0 = if sciGpe0 <> 0 then sciGpe0Len * 4 else 0
        let n1 = if sciGpe1 <> 0 then sciGpe1Base + sciGpe1Len * 4 else 0
        let n = if n1 > n0 then n1 else n0
        sciGpeCount <- if n > 256 then 256 else n

// GPE register ports: (status port, enable port, bit); status port 0 = none
let gpeStsPort (g: int) : int =
    if sciGpe0 <> 0 && g < sciGpe0Len * 4 then sciGpe0 + g / 8
    elif sciGpe1 <> 0 && g >= sciGpe1Base && g < sciGpe1Base + sciGpe1Len * 4 then sciGpe1 + (g - sciGpe1Base) / 8
    else 0
let gpeEnPort (g: int) : int =
    if sciGpe0 <> 0 && g < sciGpe0Len * 4 then sciGpe0 + sciGpe0Len / 2 + g / 8
    elif sciGpe1 <> 0 && g >= sciGpe1Base && g < sciGpe1Base + sciGpe1Len * 4 then sciGpe1 + sciGpe1Len / 2 + (g - sciGpe1Base) / 8
    else 0
let gpeBit (g: int) : int =
    let b = if g >= sciGpe1Base && sciGpe1 <> 0 && g >= sciGpe0Len * 4 then g - sciGpe1Base else g
    1 <<< (b % 8)
let gpeSetEnable (g: int) (on: int) =
    let p = gpeEnPort g
    if p <> 0 then
        let v = portIn8 p
        portOut8 p (if on <> 0 then v ||| gpeBit g else v &&& ~~~(gpeBit g))
let gpeClearStatus (g: int) =
    let p = gpeStsPort g
    if p <> 0 then portOut8 p (gpeBit g)
let gpeStatus (g: int) : int =
    let p = gpeStsPort g
    if p = 0 then 0 elif (portIn8 p &&& gpeBit g) <> 0 then 1 else 0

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

// ISR: mask the SCI pin, flag = 1, wake the waiter (SLEEPING -> READY), EOI
let sciBuildIsr () =
    let pg = sciPage
    let isr = kAdd pg 64
    let code = [| 0x50; 0x51; 0x52;
                  0x48; 0xB9; 0; 0; 0; 0; 0; 0; 0; 0;          // mov rcx, ioapicBase   (+3, imm at +5)
                  0x8B; 0x01; 0x50;                            // mov eax, [rcx]; push rax (save IOREGSEL)
                  0xC7; 0x01; 0; 0; 0; 0;                      // mov dword [rcx], reg   (imm at +18)
                  0xC7; 0x41; 0x10; 0; 0; 0; 0;                // mov dword [rcx+16], redir|mask (imm at +25)
                  0x58; 0x89; 0x01;                            // pop rax; mov [rcx], eax (restore IOREGSEL:
                                                               //  the ISR may land inside ioapicRead/Write)
                  0x48; 0xB9; 0; 0; 0; 0; 0; 0; 0; 0;          // mov rcx, flag          (imm at +34)
                  0xC7; 0x01; 0x01; 0x00; 0x00; 0x00;          // mov dword [rcx], 1
                  0xFF; 0x41; 0x08;                            // inc dword [rcx+8] (ISR count)
                  0x8B; 0x49; 0x04;                            // mov ecx, [rcx+4]
                  0x85; 0xC9;                                  // test ecx, ecx
                  0x74; 0x10;                                  // jz +16
                  0xB8; 0x03; 0x00; 0x00; 0x00;                // mov eax, SLEEPING
                  0xBA; 0x01; 0x00; 0x00; 0x00;                // mov edx, READY
                  0xF0; 0x48; 0x0F; 0xB1; 0x11;                // lock cmpxchg [rcx], rdx
                  0x90;
                  0x48; 0xB9; 0; 0; 0; 0; 0; 0; 0; 0;          // mov rcx, eoi           (imm at +76)
                  0xC7; 0x01; 0x00; 0x00; 0x00; 0x00;          // mov dword [rcx], 0
                  0x5A; 0x59; 0x58; 0x48; 0xCF |]
    let mutable i = 0
    while i < Array.length code do
        kWr8 isr i code.[i]
        i <- i + 1
    kWr64 isr 5 (int64 ioapicBase)           // ioapic/lapic bases: not ported yet (int)
    kWr32 isr 18 (0x10 + sciIoIdx * 2)
    kWr32 isr 25 (sciRedir ||| 0x10000)
    kWrPtr isr 34 pg
    kWr64 isr 76 (int64 lapicBase + 0xB0L)
    idtSetEntry sciVector (int isr)          // idt.fs takes a raw code address

// SCI pin: the ISO's flags; "conforming" means level/active-low for the SCI
let sciRoute () =
    ioapicInit ()
    if sciIrq >= 0 && ioapicBase <> 0 then
        let gsi = if sciIrq < 16 then acpiIsoGsi.[sciIrq] else sciIrq
        let flags = if sciIrq < 16 then acpiIsoFlags.[sciIrq] else 0
        let idx = gsi - acpiIoapicGsiBase
        if idx >= 0 && idx <= ioapicMaxRedir then
            let pol = if (flags &&& 3) = 1 then 0 else 1 <<< 13
            let trig = if ((flags >>> 2) &&& 3) = 1 then 0 else 1 <<< 15
            sciGsi <- gsi
            sciIoIdx <- idx
            sciRedir <- sciVector ||| pol ||| trig
            sciBuildIsr ()
            ioapicWrite (0x10 + idx * 2) 0x10000
            ioapicWrite (0x11 + idx * 2) ((getLapicId () &&& 0xFF) <<< 24)
            ioapicWrite (0x10 + idx * 2) sciRedir

let pm1EnPort () = sciPm1a + sciPm1Len / 2
let sciInit () =
    sciReadFadt ()
    if sciPage = kptrNull then sciPage <- pageAllocContiguousK 1
    kWr64 sciPage 0 0L
    acpiEnterAcpiMode ()
    // fixed events: all off and clear, then the buttons ACPI owns
    if sciPm1a <> 0 && sciPm1Len >= 4 then
        portOut16 (pm1EnPort ()) 0
        portOut16 sciPm1a 0xFFFF
        let en = (if sciFixedPwr <> 0 then 0x100 else 0) ||| (if sciFixedSlp <> 0 then 0x200 else 0)
        portOut16 (pm1EnPort ()) en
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
        if (gpeKind.[g] = 1 || gpeKind.[g] = 2) && gpeWake.[g] = 0 then
            gpeOn.[g] <- 1
            gpeSetEnable g 1
        g <- g + 1
    if sciUseIrq <> 0 then sciRoute ()
    putS "[acpi] SCI irq="
    putd sciIrq
    putS " gsi="
    putd sciGsi
    putS " pm1="
    outHex (int64 sciPm1a)
    putS " gpe0="
    outHex (int64 sciGpe0)
    putS "/"
    putd sciGpe0Len
    putS " gpes="
    putd sciGpeCount
    putS " flags="
    putd (if sciIrq >= 0 && sciIrq < 16 then acpiIsoFlags.[sciIrq] else -1)
    putS " pm1sts="
    outHex (int64 (portIn16 sciPm1a))
    putS " pm1en="
    outHex (int64 (portIn16 (pm1EnPort ())))
    putS " cnt="
    outHex (int64 (portIn16 acpiPm1aCnt))
    putS " fixed pwr="
    putd sciFixedPwr
    putS " slp="
    putd sciFixedSlp
    nl ()

// (separate helpers: putS of an if-expression of literals prints garbage)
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
        let m = msgAlloc 256
        if m <> 0 then
            pWr32 m 0 6
            pWr32 m 16 v
            pPutBuf m 24 (abOfString name) 200
            if ringTryWriteWake acpiSubs.[i] m = 0 then msgRelease m
        i <- i + 1

let sciFixed () =
    if sciPm1a <> 0 && sciPm1Len >= 4 then
        let st = portIn16 sciPm1a
        let en = portIn16 (pm1EnPort ())
        if (st &&& en &&& 0x100) <> 0 then
            portOut16 sciPm1a 0x100
            putS "[acpi] event: fixed power button (isr="
            putd (kRd32 sciPage 8)
            putS ")"
            nl ()
            notifySubsFixed "LNXPWRBN" 0x80
        if (st &&& en &&& 0x200) <> 0 then
            portOut16 sciPm1a 0x200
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
        ringTryWriteWake gpeRing.[g] (g + 1) |> ignore
    else
        // edge: clear before the method; level: after (ACPICA AcpiEvGpeDispatch)
        if gpeKind.[g] = 2 then gpeClearStatus g
        if gpeNode.[g] >= 0 then
            evalNode gpeNode.[g] (Array.create 0 ONone) |> ignore
            aErr <- 0
        if gpeKind.[g] = 1 then gpeClearStatus g
        drainNotify ()

let sciPoll () =
    kWr32 sciPage 0 0
    sciFixed ()
    let mutable g = 0
    while g < sciGpeCount do
        if gpeOn.[g] <> 0 && gpeStatus g <> 0 then gpeDispatch g
        g <- g + 1
    sciCount <- sciCount + 1
    if sciIoIdx >= 0 then ioapicWrite (0x10 + sciIoIdx * 2) sciRedir

// kind 13 GPE_REGISTER: +16 gpe, +24 ring. The service enables that GPE and,
// on each SCI with its status set, clears the status and sends (gpe + 1) to
// the ring (the EC driver then drains its queries).
let reqGpeRegister (m: int) =
    let g = pRd32 m 16
    if g < 0 || g >= 256 || gpeStsPort g = 0 then pWr32 m 4 -1
    else
        gpeKind.[g] <- 3
        gpeRing.[g] <- pRdRing m 24
        gpeOn.[g] <- 1
        gpeClearStatus g
        gpeSetEnable g 1
        logGpe g
        pWr32 m 4 0

// ---- request handlers ------------------------------------------------------------
let reqFind (m: int) =
    let n = findDevice (pStr m 24) (pRd32 m 16)
    if n < 0 then pWr32 m 4 -1
    else
        pWr32 m 4 0
        pWr32 m 16 n
        pPutBuf m 24 (pathOf n) 256

let putValue (m: int) (v: AObj) =
    match v with
    | OInt x ->
        pWr32 m 16 1
        pWr64 m 24 x
    | OStr b ->
        pWr32 m 16 2
        pWr64 m 24 (int64 b.BLen)
        pPutBuf m 32 b 3000
    | OBuf b ->
        pWr32 m 16 3
        pWr64 m 24 (int64 b.BLen)
        pPutBuf m 32 b 3000
    | OPkg a ->
        pWr32 m 16 4
        pWr64 m 24 (int64 a.Length)
    | _ -> pWr32 m 16 0

let reqEval (m: int) =
    let n = resolveStrPath (pStr m 40) 0
    if n < 0 then pWr32 m 4 -1
    else
        let argc = pRd32 m 16
        let args = Array.create argc ONone
        if argc > 0 then args.[0] <- OInt (pRd64 m 24)
        if argc > 1 then args.[1] <- OInt (pRd64 m 32)
        let v = evalNode n args
        if aErr <> 0 then
            pWr32 m 4 (-100 - aErr)
            aErr <- 0
        else
            pWr32 m 4 0
            putValue m v

let putRes (m: int) (k: int) (r: ARes) =
    let e = 32 + k * 208
    pWr32 m e r.RKind
    pWr32 m (e + 4) r.RV.Length
    pWr32 m (e + 8) r.RList.Length
    let mutable j = 0
    while j < 16 do
        let v =
            if j < r.RV.Length then r.RV.[j]
            elif j - r.RV.Length < r.RList.Length then r.RList.[j - r.RV.Length]
            else 0L
        pWr64 m (e + 16 + 8 * j) v
        j <- j + 1
    pPutBuf m (e + 144) (if r.RHasSrc then r.RSrc else abNew 0) 64

let reqRes (m: int) =
    let n = resolveStrPath (pStr m 40) 0
    let v = if n < 0 then ONone else evalChild n segCRS
    let ok = n >= 0 && childFound && aErr = 0
    aErr <- 0
    match v with
    | OBuf b when ok ->
        (match resDecode b with
         | Some rs ->
            let cnt = if rs.Length > 19 then 19 else rs.Length
            let mutable k = 0
            while k < cnt do
                putRes m k rs.[k]
                k <- k + 1
            pWr32 m 16 cnt
            pWr32 m 4 0
         | None -> pWr32 m 4 -2)
    | _ -> pWr32 m 4 -1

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

let putPrtEntry (m: int) (k: int) (e: AObj) =
    let off = 32 + k * 64
    match e with
    | OPkg a when a.Length >= 4 ->
        pWr64 m off (toInt a.[0])
        pWr64 m (off + 8) (toInt a.[1])
        pWr64 m (off + 16) (toInt a.[3])
        aErr <- 0
        (match a.[2] with
         | ORefNode ln ->
            pWr64 m (off + 24) (int64 (linkGsi ln))
            pPutBuf m (off + 32) (pathOf ln) 32
         | _ ->
            pWr64 m (off + 24) (toInt a.[3])
            pPutBuf m (off + 32) (abNew 0) 32)
        aErr <- 0
    | _ -> ()

let reqPrt (m: int) =
    let n = resolveStrPath (pStr m 40) 0
    let v = if n < 0 then ONone else evalChild n segPRT
    let ok = n >= 0 && childFound && aErr = 0
    aErr <- 0
    match v with
    | OPkg a when ok ->
        let cnt = if a.Length > 60 then 60 else a.Length
        let mutable k = 0
        while k < cnt do
            putPrtEntry m k a.[k]
            k <- k + 1
        pWr32 m 16 cnt
        pWr32 m 4 0
    | _ -> pWr32 m 4 -1

// the EC device: _HID PNP0C09 with an EmbeddedControl region
let ecNode () : int = findDevice (abOfString "PNP0C09") 0

let hexSeg2 (q: int) : int =
    // "_Qxx" packed name
    let hi = hexDigit ((q >>> 4) &&& 0xF)
    let lo = hexDigit (q &&& 0xF)
    0x5F ||| (0x51 <<< 8) ||| (hi <<< 16) ||| (lo <<< 24)

let reqEcQuery (m: int) =
    let ec = ecNode ()
    let q = pRd32 m 16
    if ec < 0 then pWr32 m 4 -1
    else
        evalChild ec (hexSeg2 q) |> ignore
        pWr32 m 4 (if childFound && aErr = 0 then 0 else -1)
        aErr <- 0
        drainNotify ()

// set by EC_UP: the main loop re-prints @AC/@BAT once the EC is bound (like
// Linux, whose ec driver probes before battery/ac); the last line per device
// is its state
let mutable powerLogPending = 0
let reqEcUp (m: int) =
    acpiEcBound <- 1
    regMask <- regMask ||| 8
    runRegs 3
    powerLogPending <- 1
    pWr32 m 0 9
    pWr32 m 4 0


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
// the bridge (bus, dev, fn) whose secondary bus is `bus`; -1 if none
let mutable brBus = 0
let mutable brDev = 0
let mutable brFn = 0
let findParentBridge (bus: int) : bool =
    let mutable found = false
    let mutable b = 0
    while b < bus && not found do
        let mutable d = 0
        while d < 32 && not found do
            let mutable f = 0
            while f < 8 && not found do
                let id = pciRead32 b d f 0
                if (id &&& 0xFFFF) <> 0xFFFF then
                    let ht = (pciRead32 b d f 0x0C >>> 16) &&& 0x7F
                    if ht = 1 && ((pciRead32 b d f 0x18 >>> 8) &&& 0xFF) = bus then
                        found <- true
                        brBus <- b
                        brDev <- d
                        brFn <- f
                f <- f + 1
            d <- d + 1
        b <- b + 1
    found
let rec acpiNodeForBus (bus: int) : int =
    let h = hostBridgeFor bus
    if h >= 0 then h
    elif bus = 0 then -1
    elif findParentBridge bus then
        let pb = brBus
        let pd = brDev
        let pf = brFn
        let pn = acpiNodeForBus pb
        if pn < 0 then -1 else childWithAdr pn ((int64 pd <<< 16) ||| int64 pf)
    else -1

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
let linkChoiceNode : int[] = Array.create 32 -1
let linkChoiceVal : int[] = Array.zeroCreate 32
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
let isaFix (v: int) : int =
    let irq = v &&& 0xFFFFFF
    if v >= 0 && irq < 16 then (v &&& ~~~0xFFFFFF) ||| acpiIsoGsi.[irq] else v
let prtEntryRoute (node: int) (e: AObj[]) : int =
    match e.[2] with
    | ORefNode ln -> isaFix (linkRoute ln)
    | OStr s ->
        let ln = resolveStrPath s node
        if ln >= 0 then isaFix (linkRoute ln) else -1
    | _ -> (int (toInt e.[3]) &&& 0xFFFFFF) ||| (1 <<< 24) ||| (1 <<< 25)
let prtLookup (node: int) (dev: int) (pin: int) : int =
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
                    r <- prtEntryRoute node e
                aErr <- 0
             | _ -> ())
            i <- i + 1
        r
    | _ -> -3       // no _PRT here
let rec routeIrq (bus: int) (dev: int) (pin: int) (depth: int) : int =
    let node = acpiNodeForBus bus
    let r = if node >= 0 then prtLookup node dev pin else -3
    if r <> -3 then (if r < 0 then -1 else r)
    elif depth > 8 || not (findParentBridge bus) then -1
    else
        let pb = brBus
        let pd = brDev
        routeIrq pb pd (((pin - 1 + dev) % 4) + 1) (depth + 1)
let reqRoute (m: int) =
    let v = routeIrq (pRd32 m 16) (pRd32 m 20) (pRd32 m 24) 0
    if v < 0 then pWr32 m 4 -1
    else
        pWr32 m 4 0
        pWr32 m 16 v

// ---- power: kinds 11 POWEROFF-prepare, 12 REBOOT-prepare ----------------------
// What Linux does before the PM1/reset-register write (drivers/acpi/sleep.c):
// reboot notifier _TTS(5); for S5 also AcpiEnterSleepStatePrep: \_S5 package
// -> SLP_TYPa/b, _PTS(5), \_SI._SST(0). The register write itself stays in
// L's acpiPoweroff/acpiReboot (pci.fs), called by the client afterwards.
let evalPathInt (path: string) (arg: int) : bool =
    let n = resolveStrPath (abOfString path) 0
    if n < 0 then false
    else
        evalNode n (Array.create 1 (OInt (int64 arg))) |> ignore
        aErr <- 0
        true
let readSleepType (state: int) : bool =
    let n = resolveStrPath (abOfString (if state = 5 then "\\_S5_" elif state = 4 then "\\_S4_" else "\\_S3_")) 0
    let v = if n < 0 then ONone else evalNode n (Array.create 0 ONone)
    let ok = n >= 0 && aErr = 0
    aErr <- 0
    match v with
    | OPkg a when ok && a.Length >= 2 ->
        acpiSlpTypA <- int (toInt a.[0]) &&& 0xFF
        acpiSlpTypB <- int (toInt a.[1]) &&& 0xFF
        aErr <- 0
        true
    | OPkg a when ok && a.Length = 1 ->
        let x = int (toInt a.[0])
        acpiSlpTypA <- x &&& 0xFF
        acpiSlpTypB <- (x >>> 8) &&& 0xFF
        aErr <- 0
        true
    | _ -> false
// ---- orderly shutdown: quiesce, then the ACPI state ----------------------------------
// kind 14 QUIESCE_REGISTER (driver, at bind): +16 ring, +24 timeout ms,
// +28 order (lower first), +32 name. On poweroff/reboot the service sends every registered ring a
// fresh msg: kind 15 QUIESCE, +8 ack ring, +16 target (5 = S5 poweroff,
// 6 = reboot, 3 = S3), +20 slot. The driver stops DMA/interrupts, then
// returns the same msg with kind 16 QUIESCED (acpiQuiesceAck m). The service
// waits for every ack up to each driver's timeout, logs stragglers, and goes on.
let qRing : int[] = Array.zeroCreate 32
let qTmo : int[] = Array.zeroCreate 32
let qPend : int[] = Array.zeroCreate 32
let qOrder : int[] = Array.zeroCreate 32
let qName : ABuf[] = Array.create 32 (abNew 0)
let mutable qN = 0
let mutable qAckRing = 0
let reqQuiesceRegister (m: int) =
    if qN >= 32 then pWr32 m 4 -1
    else
        qRing.[qN] <- pRdRing m 16
        let t = pRd32 m 24
        qTmo.[qN] <- if t > 0 then t else 2000
        qName.[qN] <- pStr m 32
        let o = pRd32 m 28
        qOrder.[qN] <- if o > 0 then o else 50
        qN <- qN + 1
        pWr32 m 4 0
let usToTsc (us: int) : int64 = int64 us * int64 (if tscPerUs > 0 then tscPerUs else 3000)
let tscNow64 () : int64 = int64 (cpuRdtsc ())
let putQName (i: int) =
    putS "[acpi] quiesce "
    putBytes qName.[i]
let quiesceSend (i: int) (target: int) =
    let m = msgAlloc 256
    qPend.[i] <- 0
    if m <> 0 then
        pWr32 m 0 15
        pWrRing m 8 qAckRing
        pWr32 m 16 target
        pWr32 m 20 i
        if ringTryWriteWake qRing.[i] m = 0 then
            msgRelease m
            putQName i
            putS ": ring full, skipped"
            nl ()
        else qPend.[i] <- 1
let quiesceAck (r: int) (t0: int64) =
    let i = pRd32 r 20
    if pRd32 r 0 = 16 && i >= 0 && i < qN && qPend.[i] <> 0 then
        qPend.[i] <- 0
        putQName i
        putS ": done in "
        putd (int ((tscNow64 () - t0) / usToTsc 1000))
        putS " ms"
        nl ()
    msgRelease r
let quiesceExpire (t0: int64) =
    let now = tscNow64 ()
    let mutable i = 0
    while i < qN do
        if qPend.[i] <> 0 && now - t0 > usToTsc (qTmo.[i] * 1000) then
            qPend.[i] <- 0
            putQName i
            putS ": no ack within "
            putd qTmo.[i]
            putS " ms, going on"
            nl ()
        i <- i + 1
let quiescePending () : int =
    let mutable n = 0
    let mutable i = 0
    while i < qN do
        n <- n + qPend.[i]
        i <- i + 1
    n
let quiesceGroup (order: int) (target: int) =
    let t0 = tscNow64 ()
    let mutable i = 0
    while i < qN do
        if qOrder.[i] = order then quiesceSend i target
        i <- i + 1
    while quiescePending () > 0 do
        let r = sync (Recv qAckRing) (int (usToTsc 10000))
        if r > 0x10000 then quiesceAck r t0
        quiesceExpire t0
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
        if qAckRing = 0 then qAckRing <- ringCreate 64
        putS "[acpi] quiesce: "
        putd qN
        putS " driver(s), target "
        putd target
        nl ()
        // ascending order groups (10 display, 20 net, 30 USB, 40 storage, 50
        // default); one group at a time, its drivers in parallel
        quiesceGroups target

let reqPoweroff (m: int) =
    quiesceAll 5
    evalPathInt "\\_TTS" 5 |> ignore
    let ok = readSleepType 5
    evalPathInt "\\_PTS" 5 |> ignore
    evalPathInt "\\_SI_._SST" 0 |> ignore
    putS "[acpi] S5 prepared: SLP_TYPa="
    putd acpiSlpTypA
    putS " SLP_TYPb="
    putd acpiSlpTypB
    nl ()
    // the PM1 write itself (pci.fs); returns only on failure
    if ok then acpiPoweroff ()
    pWr32 m 4 -1
let reqReboot (m: int) =
    quiesceAll 6
    evalPathInt "\\_TTS" 5 |> ignore
    acpiReboot ()
    pWr32 m 4 -1

let acpiHandle (m: int) =
    let kind = pRd32 m 0
    if kind = 1 then reqFind m
    elif kind = 2 then reqEval m
    elif kind = 3 then reqRes m
    elif kind = 4 then reqPrt m
    elif kind = 5 then
        if acpiSubN < 16 then
            acpiSubs.[acpiSubN] <- pRdRing m 24
            acpiSubN <- acpiSubN + 1
        pWr32 m 4 0
    elif kind = 7 then reqEcQuery m
    elif kind = 8 then reqEcUp m
    elif kind = 10 then reqRoute m
    elif kind = 11 then reqPoweroff m
    elif kind = 12 then reqReboot m
    elif kind = 13 then reqGpeRegister m
    elif kind = 14 then reqQuiesceRegister m
    else pWr32 m 4 -1
    drainNotify ()
    let reply = pRdRing m 8
    if reply = 0 || ringTryWriteWake reply m = 0 then msgRelease m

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
let logRoutes () =
    let mutable d = 0
    while d < 32 do
        let mutable f = 0
        while f < 8 do
            let id = pciRead32 0 d f 0
            if (id &&& 0xFFFF) <> 0xFFFF then
                let pin = (pciRead32 0 d f 0x3C >>> 8) &&& 0xFF
                if pin >= 1 && pin <= 4 then
                    let v = routeIrq 0 d pin 0
                    putS "[acpi] INTx 00:"
                    putd d
                    putS "."
                    putd f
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
            f <- f + 1
        d <- d + 1

// Linux's pci_link driver disables every interrupt link when it binds and
// re-enables it (_SRS) on first use; do the same so _STA/_CRS agree with it
let segDIS = nsSegOf "_DIS"
let disableLinks () =
    let mutable k = 0
    let mutable n = findDevice (abOfString "PNP0C0F") 0
    while n >= 0 do
        let d = nsChild n segDIS
        if d >= 0 then evalNode d (Array.create 0 ONone) |> ignore
        aErr <- 0
        k <- k + 1
        n <- findDevice (abOfString "PNP0C0F") k
// after EC_UP: _STA of EC-backed devices (battery present bit) can change;
// the last @ADEV line per path is the state (harness/multi/devices/acpi)
let relistDevices () =
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        if nsType.[n] = tyDevice || nsType.[n] = tyProc || nsType.[n] = tyThermal || nsType.[n] = tyPower then adevLine n
        n <- nsWalkNext 0 n
let logDevices () =
    disableLinks ()
    // route INTx of every PCI function first: Linux enables (_SRS) a link
    // when a driver enables the device, before userspace looks at _STA
    logRoutes ()
    adevLine 0
    let mutable n = nsWalkNext 0 0
    let mutable count = 0
    while n >= 0 do
        if nsType.[n] = tyDevice || nsType.[n] = tyProc || nsType.[n] = tyThermal || nsType.[n] = tyPower then
            dumpDev n
            adevLine n
            count <- count + 1
        n <- nsWalkNext 0 n
    putS "[acpi] devices: "
    putd count
    nl ()

// ---- thermal zones -------------------------------------------------------------------
// "@TZ <path> temp=<mC> [critical=..] [hot=..] [passive=..] [active0=..]...":
// what Linux's ACPI thermal driver shows in /sys/class/thermal (deci-Kelvin
// -> millidegrees C: (t - 2732) * 100)
let tzEvalSeg (n: int) (seg: int) : int64 =
    let v = evalChild n seg
    let ok = childFound && aErr = 0
    aErr <- 0
    if not ok then -1L else (match v with OInt x -> x | _ -> -1L)
let tzEvalInt (n: int) (name: string) : int64 = tzEvalSeg n (nsSegOf name)
let tzMilli (v: int64) = putd (int ((v - 2732L) * 100L))
let tzPut (label: string) (v: int64) =
    if v > 0L then
        putS " "
        putS label
        putS "="
        tzMilli v
// _AC0.._AC9: the packed name's last byte is the digit
// Each @-line is printed in one go AFTER every evaluation it needs: an
// evaluation may block on another proc (EC_RW to the EC driver), and that
// proc's output would land in the middle of a half-printed line.
let tzVals : int64[] = Array.zeroCreate 14
let tzActivePut (i: int) (v: int64) =
    if v > 0L then
        putS " active"
        putd i
        putS "="
        tzMilli v
let logThermalZone (n: int) =
    tzVals.[0] <- tzEvalInt n "_TMP"
    tzVals.[1] <- tzEvalInt n "_CRT"
    tzVals.[2] <- tzEvalInt n "_HOT"
    tzVals.[3] <- tzEvalInt n "_PSV"
    let mutable i = 0
    while i < 10 do
        tzVals.[4 + i] <- tzEvalSeg n (nsSegOf "_AC0" + (i <<< 24))
        i <- i + 1
    putS "@TZ "
    outPath n
    tzPut "temp" tzVals.[0]
    tzPut "critical" tzVals.[1]
    tzPut "hot" tzVals.[2]
    tzPut "passive" tzVals.[3]
    i <- 0
    while i < 10 do
        tzActivePut i tzVals.[4 + i]
        i <- i + 1
    nl ()
let logThermal () =
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        if nsType.[n] = tyThermal then logThermalZone n
        n <- nsWalkNext 0 n

// ---- AC adapter / battery ---------------------------------------------------------------
// "@AC <path> online=N" and "@BAT <path> present=N [status=..] [energy/charge
// values]" in Linux power_supply units (uWh/uAh/uW/uA/uV), see
// drivers/acpi/battery.c: _BIX (or _BIF), _BST; power unit 0 = mW(h)
let pkgInt (a: AObj[]) (i: int) : int64 =
    if i < a.Length then (match a.[i] with OInt x -> x | _ -> -1L) else -1L
let pick (c: bool) (a: string) (b: string) : string = if c then a else b
let putKv (k: string) (v: int64) =
    putS " "
    putS k
    putS "="
    putd (int v)
let putUnit (k: string) (v: int64) =
    // ACPI "unknown" = 0xFFFFFFFF; Linux omits those
    if v >= 0L && v < 0xFFFFFFFFL then putKv k (v * 1000L)
let logAc (n: int) =
    let v = tzEvalInt n "_PSR"
    putS "@AC "
    outPath n
    putKv "online" v
    nl ()
// drivers/acpi/battery.c acpi_battery_get_property(STATUS)
let putBatStatus (st: int64) (rem: int64) (full: int64) =
    if (st &&& 1L) <> 0L then putS "Discharging"
    elif (st &&& 2L) <> 0L then putS "Charging"
    elif full > 0L && rem >= full then putS "Full"
    else putS "Not charging"
let logBatInfo (a: AObj[]) (off: int) (st: AObj) =
    // off: 1 for _BIX (revision first), 0 for _BIF
    let unitMw = pkgInt a off = 0L
    let design = pkgInt a (off + 1)
    let full = pkgInt a (off + 2)
    putS (pick unitMw " unit=mWh" " unit=mAh")
    putUnit (pick unitMw "energy_full_design" "charge_full_design") design
    putUnit (pick unitMw "energy_full" "charge_full") full
    putUnit "voltage_min_design" (pkgInt a (off + 4))
    match st with
    | OPkg b when b.Length >= 4 ->
        putS " status="
        putBatStatus (pkgInt b 0) (pkgInt b 2) full
        putUnit (pick unitMw "power_now" "current_now") (pkgInt b 1)
        putUnit (pick unitMw "energy_now" "charge_now") (pkgInt b 2)
        putUnit "voltage_now" (pkgInt b 3)
        let rem = pkgInt b 2
        if full > 0L && rem >= 0L && full < 0xFFFFFFFFL then putKv "capacity" (rem * 100L / full)
    | _ -> ()
let batInfoOf (v: AObj) (ok: bool) (off: int) (st: AObj) =
    if ok then
        match v with
        | OPkg a -> logBatInfo a off st
        | _ -> ()
let batPresent (sta: int64) : bool = ((sta >>> 4) &&& 1L) <> 0L
let logBatLine (n: int) (sta: int64) (bix: AObj) (bixOk: bool) (bif: AObj) (bifOk: bool) (st: AObj) =
    putS "@BAT "
    outPath n
    putKv "present" ((sta >>> 4) &&& 1L)
    if batPresent sta then
        batInfoOf bix bixOk 1 st
        batInfoOf bif bifOk 0 st
    nl ()
let logBattery (n: int) =
    let sta = staOfDev n
    let bix = if batPresent sta then evalChild n (nsSegOf "_BIX") else ONone
    let bixOk = batPresent sta && childFound && aErr = 0
    aErr <- 0
    let bif = if batPresent sta && not bixOk then evalChild n (nsSegOf "_BIF") else ONone
    let bifOk = batPresent sta && (not bixOk) && childFound && aErr = 0
    aErr <- 0
    let st = if batPresent sta then evalChild n (nsSegOf "_BST") else ONone
    aErr <- 0
    logBatLine n sta bix bixOk bif bifOk st
// ---- processor power objects (_CST, _PSS, _PPC) -------------------------------------
// "@CST <path> C<i> <latency> <desc>" per C-state acpi_idle would register
// (drivers/acpi/acpi_processor.c acpi_processor_evaluate_cst + processor_idle.c
// verify): type 1..3; Register() in FFixedHW = MWAIT (needs CPUID.1:ECX.MONITOR
// bit 3) else HLT for C1, else skipped; SystemIO = "ACPI IOPORT 0x<addr>"; C2
// needs latency <= 100 us; C3 <= 1000 us and FADT PM2_CNT (approximation of
// Linux's bus-master checks). C<i>: i counts the accepted _CST entries.
// "@PSS <path> n=<count> freq=<MHz,...> ppc=<_PPC>" (no Linux reference in
// QEMU: acpi-cpufreq needs EST; ACPICA difftest case "cpu" covers parsing).
let cstName : int[] = Array.zeroCreate 8
let cstLat : int[] = Array.zeroCreate 8
let cstKind : int[] = Array.zeroCreate 8      // 1 HLT, 2 MWAIT, 3 IOPORT
let cstAddr : int64[] = Array.zeroCreate 8
let mutable cstN = 0
let cpuHasMwait () : bool = ((cpuCpuid 1 >>> 3) &&& 1) <> 0
let gasSpace (b: ABuf) : int = if b.BLen >= 15 && abGet b 0 = 0x82 then abGet b 3 else -1
let gasAddr (b: ABuf) : int64 =
    let mutable v = 0L
    let mutable i = 7
    while i >= 0 do
        v <- (v <<< 8) ||| int64 (abGet b (7 + i))
        i <- i - 1
    v
let cstFadtPm2 () : bool = acpiFadt <> 0 && kRd8 (acpiTabK (int64 acpiFadt)) 91 > 0
// one _CST entry (accepted index i, already counted): -> cst* arrays if valid
let cstAdd (i: int) (kind: int) (addr: int64) (ctype: int) (lat: int) =
    let ok =
        if ctype = 1 then true
        elif ctype = 2 then lat <= 100
        else lat <= 1000 && cstFadtPm2 ()
    if ok && cstN < 8 then
        cstName.[cstN] <- i
        cstLat.[cstN] <- lat
        cstKind.[cstN] <- kind
        cstAddr.[cstN] <- addr
        cstN <- cstN + 1
// kind for a Register() and C-type: 0 = Linux skips the entry
let cstKindOf (b: ABuf) (ctype: int) : int =
    let sp = gasSpace b
    if sp = 0x7F then (if cpuHasMwait () then 2 elif ctype = 1 then 1 else 0)
    elif sp = 1 then 3
    else 0
let cstEntryBuf (r: AObj) (ctype: int) (lat: int) (accepted: int) : int =
    match r with
    | OBuf b ->
        let kind = cstKindOf b ctype
        if kind = 0 then accepted
        else
            cstAdd (accepted + 1) kind (gasAddr b) ctype lat
            accepted + 1
    | _ -> accepted
let cstEntryPkg (a: AObj[]) (accepted: int) : int =
    let ctype = int (pkgInt a 1)
    let lat = int (pkgInt a 2)
    if a.Length < 4 || ctype < 1 || ctype > 3 then accepted
    else cstEntryBuf a.[0] ctype lat accepted
let cstEntry (e: AObj) (accepted: int) : int =
    // returns the new accepted count
    match e with
    | OPkg a -> cstEntryPkg a accepted
    | _ -> accepted
let cstWalk (a: AObj[]) =
    let count = int (pkgInt a 0)
    let mutable acc = 0
    let mutable i = 1
    while i <= count && i < a.Length do
        acc <- cstEntry a.[i] acc
        i <- i + 1
let cstCollect (v: AObj) =
    cstN <- 0
    match v with
    | OPkg a -> cstWalk a
    | _ -> ()
let cstDesc (k: int) =
    if cstKind.[k] = 1 then putS "ACPI HLT"
    elif cstKind.[k] = 2 then
        putS "ACPI FFH MWAIT 0x"
        outHex cstAddr.[k]
    else
        putS "ACPI IOPORT 0x"
        outHex cstAddr.[k]
let cstPrint (n: int) =
    let mutable k = 0
    while k < cstN do
        putS "@CST "
        outPath n
        putS " C"
        putd cstName.[k]
        putS " "
        putd cstLat.[k]
        putS " "
        cstDesc k
        nl ()
        k <- k + 1
let pssFreq (e: AObj) =
    match e with
    | OPkg x -> putd (int (pkgInt x 0))
    | _ -> putS "?"
let pssFreqs (a: AObj[]) =
    let mutable i = 0
    while i < a.Length do
        if i > 0 then putS ","
        pssFreq a.[i]
        i <- i + 1
let pssLine (n: int) (a: AObj[]) (ppc: int64) =
    putS "@PSS "
    outPath n
    putS " n="
    putd a.Length
    putS " freq="
    pssFreqs a
    putS " ppc="
    putd (int ppc)
    nl ()
let pssPrint (n: int) (pss: AObj) (ppc: int64) =
    match pss with
    | OPkg a -> pssLine n a ppc
    | _ -> ()
let logCpu (n: int) =
    let cst = evalChild n (nsSegOf "_CST")
    let cstOk = childFound && aErr = 0
    aErr <- 0
    let pss = evalChild n (nsSegOf "_PSS")
    let pssOk = childFound && aErr = 0
    aErr <- 0
    let ppc = tzEvalInt n "_PPC"
    if cstOk then cstCollect cst else cstN <- 0
    cstPrint n
    if pssOk then pssPrint n pss (if ppc < 0L then 0L else ppc)
let isCpu (n: int) : bool =
    nsType.[n] = tyProc || (nsType.[n] = tyDevice && idMatches (evalChild n segHID) (abOfString "ACPI0007"))
let logCpus () =
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        if isCpu n then logCpu n
        aErr <- 0
        n <- nsWalkNext 0 n

let logPower () =
    let mutable k = 0
    let mutable n = findDevice (abOfString "ACPI0003") 0
    while n >= 0 do
        logAc n
        k <- k + 1
        n <- findDevice (abOfString "ACPI0003") k
    k <- 0
    n <- findDevice (abOfString "PNP0C0A") 0
    while n >= 0 do
        logBattery n
        k <- k + 1
        n <- findDevice (abOfString "PNP0C0A") k

// The interpreter keeps its state (namespace arrays, objects, dispatch
// closures) in module-level globals. The proc collector's roots are only the
// stack and the cleaner table, so a collection would leave those globals
// dangling. Until globals are GC roots (track K) this proc must never
// collect: a large heap, idle collections off, and a tripwire that withdraws
// the service (clients fall back) if a collection happens anyway.
let acpiHeapBytes = 32 * 1024 * 1024
let mutable acpiGc0 = 0
let acpiHeapLine () =
    let ctx = ctxSelfK ()
    putS "[acpi] heap used="
    putd (int ((kRd64 ctx ctxAllocPtr - kRd64 ctx ctxYoungFromBase) / 1024L))
    putS " KB of "
    putd (int (kRd64 ctx ctxYoungSize / 1024L))
    putS " KB, collections="
    putd (gcStatAt (int ctx) gstCount - acpiGc0)
    nl ()
let acpiGcTripped () : bool =
    gcStatAt (ctxSelfAddr ()) gstCount <> acpiGc0
let acpiWithdraw () =
    acpiSvcUp <- 0
    acpiReqRing <- 0
    putS "[acpi] FATAL: the ACPI proc's heap was collected; AML state is not GC-rooted. Service withdrawn."
    nl ()
    acpiHeapLine ()

let acpiMain () =
    let ctx0 = ctxSelfAddr ()
    gcStatSetAt ctx0 gstIdleDiv 0
    acpiGc0 <- gcStatAt ctx0 gstCount
    acpiAmlCollect ()
    putS "[acpi] AML tables: "
    putd acpiAmlCount
    nl ()
    // handlers present in the OS: memory, I/O, PCI config; EC once bound
    regMask <- if acpiEcBound <> 0 then 0x0F else 0x07
    acpiBringUp ()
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
    logDevices ()
    putS "@END"
    nl ()
    sciInit ()
    logGpes ()
    logThermal ()
    logPower ()
    logCpus ()
    acpiHeapLine ()
    acpiSvcUp <- 1
    putS "[acpi] service ready"
    nl ()
    let rb = acpiReqRing
    // the SCI wakes us; a slow poll (~100 ms) covers lost or unrouted SCIs
    let tmo = if sciIoIdx >= 0 then 300000000 else 60000000
    while acpiReqRing <> 0 do
        let m = if sciUseFlag <> 0 then sync (Choose (Recv rb, WaitFlag (int sciPage))) tmo else sync (Recv rb) tmo
        if acpiGcTripped () then acpiWithdraw ()
        else
            if m > 0x10000 then acpiHandle m
            if powerLogPending <> 0 then
                powerLogPending <- 0
                relistDevices ()
                logPower ()
            sciPoll ()
            if acpiGcTripped () then acpiWithdraw ()
    // withdrawn: keep the proc parked (its heap must not be touched again)
    while true do
        sync Never 0 |> ignore

// spawn the service proc (call after acpiInit / pciInit, with procs running)
let acpiStart () =
    if acpiReqRing = 0 then acpiReqRing <- ringCreate 64
    spawnWith acpiHeapBytes 16 0 acpiMain |> ignore

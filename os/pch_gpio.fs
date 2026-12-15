[<AutoOpen>]
module PchGpio

// ============================================================================
// Intel PCH GPIO (pinctrl) -- just enough to take a GpioInt interrupt:
// Tiger Lake-LP / Alder Lake-P layout (ACPI INTC1055, INT34C5).
//
// Found by a static scan of the ACPI tables (see acpi_scan.fs): the device's
// _CRS template gives the community windows (Memory32Fixed, in community
// order 0, 1, 4, 5) and the shared controller interrupt (Interrupt()).
// Per community: REVID 0x000, PADBAR 0x00c, PAD_OWN 0x020, PADCFGLOCK 0x080,
// HOSTSW_OWN 0x0b0, GPI_IS 0x100 (W1C), GPI_IE 0x120; pad DW0 at PADBAR +
// pad * 16 (4 DWs per pad from revision 0x92 on, else 2).
// An ACPI GpioInt pin number is the Linux/Windows "GPIO base" numbering:
// each pad group has a gpio_base (see the tables below).
// ============================================================================

let gpioWin : int[] = Array.zeroCreate 8     // community window bases
let mutable gpioWins = 0
let mutable gpioGsi = -1
let mutable gpioIrqLevel = 1
let mutable gpioIrqLow = 1
let mutable gpioFound = 0                    // 1 = INTC1055-style controller found in ACPI

// TGL-LP / ADL-P pad groups: community index, reg_num, size, gpio_base (-1 = no mapping)
let gpGrpComm : int[] = [| 0; 0; 0;  1; 1; 1; 1; 1;  2; 2; 2; 2; 2;  3; 3 |]
let gpGrpReg : int[] = [| 0; 1; 2;  0; 1; 2; 3; 4;  0; 1; 2; 3; 4;  0; 1 |]
let gpGrpSize : int[] = [| 26; 16; 25;  8; 24; 21; 24; 27;  24; 25; 6; 25; 9;  8; 9 |]
let gpGrpBase : int[] = [| 0; 32; 64;  96; 128; 160; 192; 224;  256; 288; -1; 320; -1;  352; -1 |]

// the touchpad pad, resolved from its ACPI pin
let mutable gpComm = -1
let mutable gpReg = -1
let mutable gpBit = -1
let mutable gpPad = -1
let mutable gpDw0 = 0                         // address of the pad's DW0
let mutable gpIsAddr = 0
let mutable gpIeAddr = 0
let mutable gpEvents = 0

let intc1055 : int[] = [| 0x49; 0x4E; 0x54; 0x43; 0x31; 0x30; 0x35; 0x35; 0x00 |]
let int34c5 : int[] = [| 0x49; 0x4E; 0x54; 0x33; 0x34; 0x43; 0x35; 0x00 |]

let gpioScanResource (p: int) =
    let b = ptrRead8 p
    if b = 0x86 && ptrRead16 (p + 1) = 9 && gpioWins < 8 then
        gpioWin.[gpioWins] <- ptrRead32 (p + 4)
        gpioWins <- gpioWins + 1
    if b = 0x89 && gpioGsi < 0 then
        let fl = ptrRead8 (p + 3)
        gpioIrqLevel <- if (fl &&& 2) <> 0 then 0 else 1
        gpioIrqLow <- if (fl &&& 4) <> 0 then 1 else 0
        gpioGsi <- ptrRead32 (p + 5)

let gpioScanDevice () =
    let mutable p = devStart
    while p < devEnd do
        gpioScanResource p
        p <- p + 1

let gpioHitAt (p: int) =
    if ptrRead8 p = 0x0D && (amlMatch (p + 1) intc1055 = 1 || amlMatch (p + 1) int34c5 = 1) then 1 else 0

let gpioScanTable (t: int) =
    let len = ptrRead32 (t + 4)
    let mutable p = t + 36
    while gpioFound = 0 && p < t + len - 10 do
        if gpioHitAt p = 1 then
            amlEnclosingDevice t p
            if devStart <> 0 then
                gpioScanDevice ()
                if gpioWins >= 4 then gpioFound <- 1
        p <- p + 1

let gpioDiscover () =
    if tpdTableCount = 0 then tpdCollectTables ()
    let mutable i = 0
    while gpioFound = 0 && i < tpdTableCount do
        gpioScanTable tpdTables.[i]
        i <- i + 1

// ACPI pin -> community / group / bit / pad index. 1 = mapped.
let gpioMapPin (pin: int) =
    let mutable g = 0
    let mutable padStart = 0
    let mutable prevComm = 0
    while g < Array.length gpGrpBase do
        if gpGrpComm.[g] <> prevComm then
            padStart <- 0
            prevComm <- gpGrpComm.[g]
        let b = gpGrpBase.[g]
        if b >= 0 && pin >= b && pin < b + gpGrpSize.[g] then
            gpComm <- gpGrpComm.[g]
            gpReg <- gpGrpReg.[g]
            gpBit <- pin - b
            gpPad <- padStart + (pin - b)
        padStart <- padStart + gpGrpSize.[g]
        g <- g + 1
    if gpComm >= 0 then 1 else 0

let gpioMapWindows () =
    let mutable i = 0
    while i < gpioWins do
        let _ = pageMapIdentityRange gpioWin.[i] 0x10000
        i <- i + 1

// mask and clear every group of every community (like pinctrl-intel's init)
let gpioMaskAll () =
    let mutable c = 0
    let mutable g = 0
    while g < Array.length gpGrpComm do
        c <- gpGrpComm.[g]
        let w = gpioWin.[c]
        ptrWrite32 (w + 0x120 + gpGrpReg.[g] * 4) 0
        ptrWrite32 (w + 0x100 + gpGrpReg.[g] * 4) 0xFFFF
        g <- g + 1

// Pad as a level/edge, active-low/high GPIO input interrupt in driver mode.
let gpioConfigPad (level: int) (low: int) =
    let w = gpioWin.[gpComm]
    let rev = (ptrRead32 w >>> 16) &&& 0xFFFF
    let padbar = ptrRead32 (w + 0x0C)
    let dws = if rev >= 0x92 then 16 else 8
    gpDw0 <- w + padbar + gpPad * dws
    gpIsAddr <- w + 0x100 + gpReg * 4
    gpIeAddr <- w + 0x120 + gpReg * 4
    let own = ptrRead32 (w + 0x20 + ((gpPad / 8) * 4))
    let host = (ptrRead32 (w + 0xB0 + gpReg * 4) >>> gpBit) &&& 1
    let lock = (ptrRead32 (w + 0x80 + gpReg * 8) >>> gpBit) &&& 1
    let old = ptrRead32 gpDw0
    // RXEVCFG (26:25) = 0 level / 1 edge; RXINV (23) for active low; PMODE (13:10) = GPIO;
    // RXDIS (9) = 0, TXDIS (8) = 1; no NMI/SMI/SCI/IOxAPIC routing (20:17)
    let mutable v = old &&& ~~~(3 <<< 25) &&& ~~~(1 <<< 23) &&& ~~~(15 <<< 17) &&& ~~~(15 <<< 10) &&& ~~~(1 <<< 9)
    v <- v ||| (1 <<< 8)
    if level = 0 then v <- v ||| (1 <<< 25)
    if low = 1 then v <- v ||| (1 <<< 23)
    if lock = 0 then ptrWrite32 gpDw0 v
    putS "[GPIO] pad community-idx="
    putd gpComm
    putS " group="
    putd gpReg
    putS " bit="
    putd gpBit
    putS " pad="
    putd gpPad
    putS " rev="
    putx16 rev
    putS " padbar="
    putx16 padbar
    putS " pad-own="
    putd ((own >>> ((gpPad % 8) * 4)) &&& 15)
    putS " hostsw-own="
    putd host
    putS " locked="
    putd lock
    putS " dw0 "
    putx32 old
    putS " -> "
    putx32 (ptrRead32 gpDw0)
    nl ()
    host

let gpioAck () = ptrWrite32 gpIsAddr (1 <<< gpBit)
let gpioUnmaskPad () =
    gpioAck ()
    ptrWrite32 gpIeAddr (ptrRead32 gpIeAddr ||| (1 <<< gpBit))
let gpioPending () = ((ptrRead32 gpIsAddr &&& ptrRead32 gpIeAddr) >>> gpBit) &&& 1

// Set up the controller and the device's pad. 1 = interrupt path ready.
let gpioSetup (pin: int) (level: int) (low: int) =
    gpioDiscover ()
    putS "[GPIO] ACPI: controller="
    putd gpioFound
    putS " windows="
    putd gpioWins
    putS " first="
    putx32 gpioWin.[0]
    putS " gsi="
    putd gpioGsi
    putS " pin="
    putd pin
    nl ()
    if gpioFound = 0 || gpioMapPin pin = 0 then 0
    else
        gpioMapWindows ()
        if ptrRead32 gpioWin.[0] = (1 <<< 32) - 1 then
            putS "[GPIO] community 0 does not answer\n"
            0
        else
            gpioMaskAll ()
            let host = gpioConfigPad level low
            if host = 0 then putS "[GPIO] pad is in ACPI mode (HOSTSW_OWN=0): no GPI_IS\n"
            gpioUnmaskPad ()
            host

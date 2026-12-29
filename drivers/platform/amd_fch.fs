[<AutoOpen>]
module AmdFch

// ============================================================================
// AMD FCH blocks for the touchpad path (Ryzen laptops: Raven/Picasso,
// Renoir/Cezanne), found by a static scan of the ACPI tables like the Intel
// LPSS/PCH ones (acpi_scan.fs):
//
// AMDI0010: DesignWare I2C as an ACPI platform device (no PCI function, no
//   LPSS private space). The controller is the one the touchpad's
//   I2cSerialBus resource source names (\_SB.I2Cn); its MMIO base is the
//   Memory32Fixed in that device's _CRS. Input clock 150 MHz (Linux
//   acpi_apd wt_i2c_desc). The controller's own Interrupt() drives FIFO
//   transfers independently of the GPIO report-ready interrupt.
// AMDI0030: the GPIO controller (Linux pinctrl-amd). One register per pin
//   at base + pin * 4: LEVEL_TRIG bit 8, ACTIVE_LEVEL 10:9 (1 = low),
//   INTERRUPT_ENABLE bit 11, INTERRUPT_MASK (deliver) bit 12,
//   INTERRUPT_STS bit 28 and WAKE_STS bit 29 (both W1C). WAKE_INT_MASTER at
//   0xfc: EOI bit 29. All pins share the controller's Interrupt() GSI.
//
// int32-clean (os/addr.fs): AML bytes are KPtr, register windows MmioBase,
// _CRS bases PAddr; AML scans use the typed acpi_scan.fs interface.
// ============================================================================

[<Immutable>]
let amdi0010 : int[] = [| 0x41; 0x4D; 0x44; 0x49; 0x30; 0x30; 0x31; 0x30; 0x00 |]
[<Immutable>]
let amdi0030 : int[] = [| 0x41; 0x4D; 0x44; 0x49; 0x30; 0x30; 0x33; 0x30; 0x00 |]


// a NUL-terminated "AMDI00x0" string at p (AML String prefix 0x0D)
let amdHidAt (p: KPtr) (pat: int[]) = if kRd8 p 0<bytes> = 0x0D && amlMatch (kAdd p 1<bytes>) pat = 1 then 1 else 0

// first Memory32Fixed (86 09 00 rw base len) in the current device body
let amdMem32 () : PAddr =
    let e = devEnd
    let mutable b = 0L
    let mutable p = devStart
    while b = 0L && kDiff e p > 0L<bytes> do
        if kRd8 p 0<bytes> = 0x86 && kRd16 p 1<bytes> = 9 then b <- int64 (kRd32 p 4<bytes>) &&& 0xFFFFFFFFL
        p <- kAdd p 1<bytes>
    paddrOf b

// NameSeg of the device found by amlEnclosingDevice (DeviceOp PkgLength NameSeg)
let amdDevName () = kRd32 devStart (2<bytes> + amlPkgBytes)

// A single extended interrupt descriptor inside the selected device.
let private amdInterrupt () =
    let mutable p = devStart
    let mutable route = -1
    while route < 0 && kDiff devEnd p >= 9L<bytes> do
        if kRd8 p 0<bytes> = 0x89 && kRd16 p 1<bytes> >= 6 && kRd8 p 4<bytes> = 1 then
            let gsi = kRd32 p 5<bytes>
            let fl = kRd8 p 3<bytes>
            if gsi >= 0 && gsi < 256 then
                let level = if fl &&& 2 = 0 then 1 else 0
                route <- gsi ||| (((fl >>> 2) &&& 1) <<< 24) ||| (level <<< 25)
        p <- kAdd p 1<bytes>
    route

// --- AMDI0010 I2C controller -------------------------------------------------
// The AMDI0010 device whose NameSeg is `want`.
let amdI2cScanTable (t: KPtr) (want: int) =
    let e = kAdd t ((kRd32 t 4<bytes> - 10) * 1<bytes>)
    let mutable p = kAdd t 36<bytes>
    let mutable phys = paddrOf 0L
    while phys = paddrOf 0L && kDiff e p > 0L<bytes> do
        if amdHidAt p amdi0010 = 1 then
            amlEnclosingDevice t p
            if devStart <> kptrNull && amdDevName () = want then phys <- amdMem32 ()
        p <- kAdd p 1<bytes>
    phys

let amdPutSeg (v: int) =
    let mutable k = 0
    while k < 4 do
        putc ((v >>> (8 * k)) &&& 0xFF)
        k <- k + 1

let amdI2cReport (ctl: I2cController) (name: int) (phys: PAddr) (hcnt: int) (lcnt: int) (hold: int) =
    putS "[I2C] AMD AMDI0010 "
    amdPutSeg name
    putS " mmio="
    putx32 (sx32 (int64 phys))
    putS " comp="
    putx32 (regRd32 ctl.Registers DW_COMP_VERSION)
    putS " fifo="
    putd ctl.Fifo
    putS " clk=150MHz fs-hcnt="
    putd hcnt
    putS " fs-lcnt="
    putd lcnt
    putS " sda-hold="
    putx32 hold
    nl ()

// Fast mode counts for 150 MHz as Linux i2c_dw_scl_hcnt/lcnt computes them
// (tHIGH 600 + tf 300 ns, tLOW 1300 + tf 300 ns); SDA hold as
// i2c_dw_set_sda_hold: keep the reset value, add an RX hold of 1 on cores
// >= 1.11a. Then the common DW init.
let amdI2cInit (m: MmioBase) (name: int) (phys: PAddr) =
    let hcnt = 132
    let lcnt = 239
    let baseHold = regRd32 m DW_SDA_HOLD
    let hold =
        if regRd32 m DW_COMP_VERSION >= 0x3131312A && (baseHold &&& 0xFF0000) = 0 then baseHold ||| 0x10000
        else baseHold
    let ctl = i2cInit m hcnt lcnt hold (amdInterrupt ())
    match ctl with
    | Some c -> amdI2cReport c name phys hcnt lcnt hold
    | None -> putS "[I2C] controller IRQ or read buffer unavailable\n"
    ctl

// Bring up the AMDI0010 named by the touchpad's resource source.
// None leaves the LPSS controller as the other possible path.
let amdI2cStart (srcEnd: KPtr) =
    if kIsNull srcEnd then None
    else
        if tpdTableCount = 0 then tpdCollectTables ()
        let want = kRd32 srcEnd (-4<bytes>)
        let mutable i = 0
        let mutable phys = paddrOf 0L
        while phys = paddrOf 0L && i < tpdTableCount do
            phys <- amdI2cScanTable (tpdTables.[i]) want
            i <- i + 1
        if phys = paddrOf 0L then None
        else
            let m = i2cMapMmio phys 0x1000<bytes>
            if m = mmioOf 0L || regRd32 m DW_COMP_TYPE <> 0x44570140 then
                putS "[I2C] AMD AMDI0010 does not answer (COMP_TYPE)\n"
                None
            else amdI2cInit m want phys

// --- AMDI0030 GPIO -------------------------------------------------------------
let mutable agPhys = paddrOf 0L
let mutable agMmio = mmioOf 0L
let mutable agGsi = -1
let mutable agLevel = 1
let mutable agLow = 1
let mutable agPinOff = 0<regoff>   // register offset of the touchpad's pin
let mutable agOn = 0               // 1 = the touchpad's pin is set up here

let agScanIrq () =
    let route = amdInterrupt ()
    if route >= 0 then
        agGsi <- route &&& 0xFFFFFF
        agLow <- (route >>> 24) &&& 1
        agLevel <- (route >>> 25) &&& 1

let agScanTable (t: KPtr) =
    let e = kAdd t ((kRd32 t 4<bytes> - 10) * 1<bytes>)
    let mutable p = kAdd t 36<bytes>
    while int64 agPhys = 0L && kDiff e p > 0L<bytes> do
        if amdHidAt p amdi0030 = 1 then
            amlEnclosingDevice t p
            if devStart <> kptrNull then
                agPhys <- amdMem32 ()
                agScanIrq ()
        p <- kAdd p 1<bytes>

// Pin as a level/edge, active-low/high interrupt, enabled and delivered,
// stale status cleared (pinctrl-amd irq_set_type + irq_enable/unmask).
let agConfigPin (level: int) (low: int) =
    let old = regRd32 agMmio agPinOff
    let mutable v = old &&& ~~~(0x1F <<< 8) &&& ~~~(1 <<< 29)
    if level = 1 then v <- v ||| (1 <<< 8)
    if low = 1 then v <- v ||| (1 <<< 9)
    v <- v ||| (1 <<< 11) ||| (1 <<< 12) ||| (1 <<< 28)
    regWr32 agMmio agPinOff v
    putS "[AGPIO] pin reg "
    putx32 old
    putS " -> "
    putx32 (regRd32 agMmio agPinOff)
    nl ()

// 1 = the pin's interrupt reaches agGsi; 0 = no AMDI0030 controller (quiet)
// or an unusable pin.
let agSetup (pin: int) (level: int) (low: int) =
    if tpdTableCount = 0 then tpdCollectTables ()
    let mutable i = 0
    while int64 agPhys = 0L && i < tpdTableCount do
        agScanTable (tpdTables.[i])
        i <- i + 1
    if int64 agPhys = 0L then 0
    else
        putS "[AGPIO] ACPI: AMDI0030 mmio="
        putx32 (int (int64 agPhys &&& 0xFFFFFFFFL))
        putS " gsi="
        putd agGsi
        putS " pin="
        putd pin
        nl ()
        // pin registers below WAKE_INT_MASTER (0xfc) and from 0x100 up to the
        // WAKE_INT_STATUS words (0x2f8)
        if pin < 0 || pin = 63 || pin * 4 >= 0x2F0 || not (gpioRoutable agGsi) then
            putS "[AGPIO] pin unusable\n"
            0
        else
            agMmio <- i2cMapMmio agPhys 0x400<bytes>
            if agMmio = mmioOf 0L then 0
            else
                agPinOff <- pin * 4<regoff>
                agConfigPin level low
                agOn <- 1
                1

// After the device was drained: clear the pin's status (W1C; a level pin
// that is still asserted latches again), then EOI the controller.
let agAck () =
    regWr32 agMmio agPinOff (regRd32 agMmio agPinOff)
    regWr32 agMmio 0xFC<regoff> (regRd32 agMmio 0xFC<regoff> ||| (1 <<< 29))

let agMaskPin () =
    regWr32 agMmio agPinOff (regRd32 agMmio agPinOff &&& ~~~(3 <<< 11))
    agAck ()
    agOn <- 0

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
//   acpi_apd wt_i2c_desc). The DW core is driven by lpss_i2c.fs (polled
//   transfers, INTR_MASK 0, so the controller's own Interrupt() is unused).
// AMDI0030: the GPIO controller (Linux pinctrl-amd). One register per pin
//   at base + pin * 4: LEVEL_TRIG bit 8, ACTIVE_LEVEL 10:9 (1 = low),
//   INTERRUPT_ENABLE bit 11, INTERRUPT_MASK (deliver) bit 12,
//   INTERRUPT_STS bit 28 and WAKE_STS bit 29 (both W1C). WAKE_INT_MASTER at
//   0xfc: EOI bit 29. All pins share the controller's Interrupt() GSI.
//
// int32-clean (os/addr.fs): AML bytes are KPtr, register windows MmioBase,
// _CRS bases PAddr. The not-yet-ported int APIs (acpi_scan.fs tables and
// device extent, lpss_i2c.fs i2cBar, page.fs identity map) are crossed only
// in the helpers marked LEGACY, which go when those files are ported.
// ============================================================================

let amdi0010 : int[] = [| 0x41; 0x4D; 0x44; 0x49; 0x30; 0x30; 0x31; 0x30; 0x00 |]
let amdi0030 : int[] = [| 0x41; 0x4D; 0x44; 0x49; 0x30; 0x30; 0x33; 0x30; 0x00 |]

// LEGACY crossings to int-typed APIs (acpi_scan.fs, page.fs, lpss_i2c.fs)
let amdTable (i: int) : KPtr = kptrOf (int64 tpdTables.[i])
let amdDevStart () : KPtr = kptrOf (int64 devStart)
let amdDevEnd () : KPtr = kptrOf (int64 devEnd)
let amdEnclosing (t: KPtr) (p: KPtr) = amlEnclosingDevice (int t) (int p)
let amdMatch (p: KPtr) (pat: int[]) = amlMatch (int p) pat
let amdMapMmio (p: PAddr) (bytes: int) : MmioBase =
    let _ = pageMapIdentityRange (int p) bytes
    mmioOf (int64 p)
let amdUseI2cBar (m: MmioBase) = i2cBar <- int m

// a NUL-terminated "AMDI00x0" string at p (AML String prefix 0x0D)
let amdHidAt (p: KPtr) (pat: int[]) = if kRd8 p 0<bytes> = 0x0D && amdMatch (kAdd p 1<bytes>) pat = 1 then 1 else 0

// first Memory32Fixed (86 09 00 rw base len) in the current device body
let amdMem32 () : PAddr =
    let e = amdDevEnd ()
    let mutable b = 0L
    let mutable p = amdDevStart ()
    while b = 0L && kDiff e p > 0L<bytes> do
        if kRd8 p 0<bytes> = 0x86 && kRd16 p 1<bytes> = 9 then b <- int64 (kRd32 p 4<bytes>) &&& 0xFFFFFFFFL
        p <- kAdd p 1<bytes>
    paddrOf b

// NameSeg of the device found by amlEnclosingDevice (DeviceOp PkgLength NameSeg)
let amdDevName () = kRd32 (amdDevStart ()) ((2 + amlPkgBytes) * 1<bytes>)

// --- AMDI0010 I2C controller -------------------------------------------------
let mutable amdI2cName = 0         // NameSeg as a little-endian int
let mutable amdI2cBase = paddrOf 0L

// the AMDI0010 device whose NameSeg is `want`
let amdI2cScanTable (t: KPtr) (want: int) =
    let e = kAdd t ((kRd32 t 4<bytes> - 10) * 1<bytes>)
    let mutable p = kAdd t 36<bytes>
    while int64 amdI2cBase = 0L && kDiff e p > 0L<bytes> do
        if amdHidAt p amdi0010 = 1 then
            amdEnclosing t p
            if devStart <> 0 && amdDevName () = want then
                amdI2cName <- want
                amdI2cBase <- amdMem32 ()
        p <- kAdd p 1<bytes>

let amdPutSeg (v: int) =
    let mutable k = 0
    while k < 4 do
        putc ((v >>> (8 * k)) &&& 0xFF)
        k <- k + 1

let amdI2cReport (m: MmioBase) =
    putS "[I2C] AMD AMDI0010 "
    amdPutSeg amdI2cName
    putS " mmio="
    putx32 (int (int64 amdI2cBase &&& 0xFFFFFFFFL))
    putS " comp="
    putx32 (mmioRd32 m DW_COMP_VERSION)
    putS " fifo="
    putd i2cFifo
    putS " clk=150MHz fs-hcnt="
    putd i2cFsHcnt
    putS " fs-lcnt="
    putd i2cFsLcnt
    putS " sda-hold="
    putx32 i2cSdaHold
    nl ()

// Fast mode counts for 150 MHz as Linux i2c_dw_scl_hcnt/lcnt computes them
// (tHIGH 600 + tf 300 ns, tLOW 1300 + tf 300 ns); SDA hold as
// i2c_dw_set_sda_hold: keep the reset value, add an RX hold of 1 on cores
// >= 1.11a. Then the common DW init.
let amdI2cInit (m: MmioBase) =
    i2cFsHcnt <- 132
    i2cFsLcnt <- 239
    let mutable hold = mmioRd32 m DW_SDA_HOLD
    if mmioRd32 m DW_COMP_VERSION >= 0x3131312A && (hold &&& 0xFF0000) = 0 then hold <- hold ||| 0x10000
    i2cSdaHold <- hold
    i2cRBuf <- pageAllocContiguous 2
    i2cInit ()
    amdI2cReport m

// Bring up the AMDI0010 controller named by the touchpad's resource source
// (srcEnd = its terminating NUL). 0 = not an AMD platform controller (quiet:
// the LPSS path is tried next), 1 = ready.
let amdI2cStart (srcEnd: KPtr) =
    if int64 srcEnd = 0L then 0
    else
        if tpdTableCount = 0 then tpdCollectTables ()
        let want = kRd32 srcEnd (-4<bytes>)
        let mutable i = 0
        while int64 amdI2cBase = 0L && i < tpdTableCount do
            amdI2cScanTable (amdTable i) want
            i <- i + 1
        if int64 amdI2cBase = 0L then 0
        else
            let m = amdMapMmio amdI2cBase 0x1000
            if mmioRd32 m DW_COMP_TYPE <> 0x44570140 then
                putS "[I2C] AMD AMDI0010 does not answer (COMP_TYPE)\n"
                0
            else
                amdUseI2cBar m
                amdI2cInit m
                1

// --- AMDI0030 GPIO -------------------------------------------------------------
let mutable agPhys = paddrOf 0L
let mutable agMmio = mmioOf 0L
let mutable agGsi = -1
let mutable agLevel = 1
let mutable agLow = 1
let mutable agPinOff = 0           // register offset of the touchpad's pin
let mutable agOn = 0               // 1 = the touchpad's pin is set up here

let agScanIrq () =
    let e = amdDevEnd ()
    let mutable p = amdDevStart ()
    while agGsi < 0 && kDiff e p > 0L<bytes> do
        if kRd8 p 0<bytes> = 0x89 && kRd16 p 1<bytes> >= 6 then
            let fl = kRd8 p 3<bytes>
            agLevel <- if (fl &&& 2) <> 0 then 0 else 1
            agLow <- if (fl &&& 4) <> 0 then 1 else 0
            agGsi <- kRd32 p 5<bytes>
        p <- kAdd p 1<bytes>

let agScanTable (t: KPtr) =
    let e = kAdd t ((kRd32 t 4<bytes> - 10) * 1<bytes>)
    let mutable p = kAdd t 36<bytes>
    while int64 agPhys = 0L && kDiff e p > 0L<bytes> do
        if amdHidAt p amdi0030 = 1 then
            amdEnclosing t p
            if devStart <> 0 then
                agPhys <- amdMem32 ()
                agScanIrq ()
        p <- kAdd p 1<bytes>

// Pin as a level/edge, active-low/high interrupt, enabled and delivered,
// stale status cleared (pinctrl-amd irq_set_type + irq_enable/unmask).
let agConfigPin (level: int) (low: int) =
    let old = mmioRd32 agMmio agPinOff
    let mutable v = old &&& ~~~(0x1F <<< 8) &&& ~~~(1 <<< 29)
    if level = 1 then v <- v ||| (1 <<< 8)
    if low = 1 then v <- v ||| (1 <<< 9)
    v <- v ||| (1 <<< 11) ||| (1 <<< 12) ||| (1 <<< 28)
    mmioWr32 agMmio agPinOff v
    putS "[AGPIO] pin reg "
    putx32 old
    putS " -> "
    putx32 (mmioRd32 agMmio agPinOff)
    nl ()

// 1 = the pin's interrupt reaches agGsi; 0 = no AMDI0030 controller (quiet)
// or an unusable pin.
let agSetup (pin: int) (level: int) (low: int) =
    if tpdTableCount = 0 then tpdCollectTables ()
    let mutable i = 0
    while int64 agPhys = 0L && i < tpdTableCount do
        agScanTable (amdTable i)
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
        if pin < 0 || pin = 63 || pin * 4 >= 0x2F0 || agGsi < 0 then
            putS "[AGPIO] pin unusable\n"
            0
        else
            agMmio <- amdMapMmio agPhys 0x400
            agPinOff <- pin * 4
            agConfigPin level low
            agOn <- 1
            1

// After the device was drained: clear the pin's status (W1C; a level pin
// that is still asserted latches again), then EOI the controller.
let agAck () =
    mmioWr32 agMmio agPinOff (mmioRd32 agMmio agPinOff)
    mmioWr32 agMmio 0xFC (mmioRd32 agMmio 0xFC ||| (1 <<< 29))

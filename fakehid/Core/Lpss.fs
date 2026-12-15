/// Intel LPSS (Low Power Subsystem) I2C PCI function, as on Alder Lake-P
/// (PCH "Serial IO I2C Host Controller", 8086:51E8 = I2C0 at 00:15.0):
///
///   BAR0 (4 KiB, 64-bit):  0x000-0x1ff  DesignWare I2C core
///                          0x200-0x2ff  LPSS private registers
///                          0x800-0xfff  iDMA 64-bit (DW AHB DMA derivative)
///   config: PM capability at 0x80 (D0/D3hot), vendor-specific capability at
///   0x90 (len 0x14), INTA#, no MSI (real LPSS functions have no MSI cap).
///
/// The private block is what drivers/mfd/intel-lpss.c touches: RESETS
/// (function + iDMA held in reset until 1s are written), ACTIVE/IDLE LTR,
/// REMAP_ADDR, CAPS (type I2C, iDMA present).  Leaving D3hot resets the
/// function's internal state (PMCSR.No_Soft_Reset = 0), like the runtime-PM
/// path of intel-lpss expects (it restores the private registers and the DW
/// driver re-initialises the core).
namespace FakeHid

open System

module LpssPriv =
    let CLOCK_PARAMS = 0x00
    let RESETS = 0x04
    let GENERAL = 0x08
    let ACTIVE_LTR = 0x10
    let IDLE_LTR = 0x14
    let SSP_REG = 0x20
    let REMAP_LO = 0x40
    let REMAP_HI = 0x44
    let CAPS = 0xfc

/// iDMA 64 register block (drivers/dma/idma64.h).  The I2C driver never
/// starts DMA; the block answers the probe (CFG off, masks, STATUS_INT = 0)
/// with the real write-enable semantics of the mask/enable registers.
type Idma64() =
    let regs : uint32[] = Array.zeroCreate (0x800 / 4)
    let isWeReg (off: int) =
        // MASK(x) at 0x310 + 8*k, CH_EN at 0x3a0: bits[15:8] write-enable bits[7:0]
        (off >= 0x310 && off < 0x338 && (off - 0x310) % 8 = 0) || off = 0x3a0
    member _.Reset() = Array.fill regs 0 regs.Length 0u
    member _.Read(off: int) : uint32 =
        if off = 0x360 then 0u                                  // STATUS_INT
        elif off >= 0x2c0 && off < 0x310 then 0u                // RAW(x), STATUS(x)
        elif off >= 0x338 && off < 0x360 then 0u                // CLEAR(x): write-only
        else regs.[off / 4]
    member _.Write(off: int, v: uint32) =
        if off >= 0x2c0 && off < 0x310 then ()
        elif off >= 0x338 && off < 0x360 then ()
        elif off = 0x360 then ()
        elif isWeReg off then
            let we = (v >>> 8) &&& 0xffu
            let cur = regs.[off / 4]
            regs.[off / 4] <- (cur &&& ~~~we) ||| (v &&& we)
        else regs.[off / 4] <- v

type LpssConfig =
    { VendorId: uint16
      DeviceId: uint16
      Revision: byte
      ClassCode: uint32
      SubsystemVendor: uint16
      SubsystemId: uint16
      Dw: DwI2cConfig }

type LpssI2c(cfg: LpssConfig, clock: IClock, intx: IIrqLine, log: Logger) =
    let bus = I2cBus()
    let mutable dwIrq = false
    let mutable intxLevel = false
    let mutable funcInReset = true
    let mutable powerState = 0     // PMCSR.PowerState
    let mutable pmeEn = false
    let priv : uint32[] = Array.zeroCreate 64
    let idma = Idma64()
    let mutable lintCount = 0
    let updateIntx () =
        let l = dwIrq && not funcInReset && powerState = 0
        if l <> intxLevel then
            intxLevel <- l
            intx.Set l
    let dw = DwI2c(cfg.Dw, bus, clock, IrqLine.ofFn (fun l -> dwIrq <- l; updateIntx ()), log)
    let privPor () =
        Array.fill priv 0 priv.Length 0u
        priv.[LpssPriv.CAPS / 4] <- 0u            // type 0 = I2C, bit 8 = 0: iDMA present
        funcInReset <- true
    do privPor ()

    let enterReset () =
        dw.Reset()
        idma.Reset()

    // ---------------------------------------------------------------- config space
    // 0x80 PM cap: [01][next 90][PMC = 0x0003: version 3, no D1/D2, no PME]
    // 0x84 PMCSR
    // 0x90 vendor-specific: [09][next 00][len 14] + 0x11 bytes
    let cfgByte (off: int) : byte =
        match off with
        | 0x80 -> 0x01uy
        | 0x81 -> 0x90uy
        | 0x82 -> 0x03uy
        | 0x83 -> 0x00uy
        | 0x84 -> byte powerState                  // No_Soft_Reset (bit 3) = 0
        | 0x85 -> (if pmeEn then 1uy else 0uy)
        | 0x90 -> 0x09uy
        | 0x91 -> 0x00uy
        | 0x92 -> 0x14uy
        | _ -> 0uy

    member _.Bus = bus
    member _.Dw = dw
    member _.Idma = idma
    member _.PowerState = powerState
    member _.InReset = funcInReset
    member _.IntxLevel = intxLevel
    member _.Lint = lintCount + dw.Stats.Lint

    member _.ConfigRead(off: int, len: int) : uint32 voption =
        if off < 0x40 || off + len > 0x100 then ValueNone
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do v <- v ||| (uint32 (cfgByte (off + i)) <<< (8 * i))
            ValueSome v

    member _.ConfigWrite(off: int, len: int, value: uint32) =
        for i in 0 .. len - 1 do
            let o = off + i
            let b = (value >>> (8 * i)) &&& 0xffu
            match o with
            | 0x84 ->
                let ns = int (b &&& 3u)
                if ns = 1 || ns = 2 then
                    lintCount <- lintCount + 1
                    log ($"""HWLINT lpss: PMCSR D{ns} not supported (PMC has no D1/D2), ignored""")
                elif ns <> powerState then
                    log ($"""lpss: D{powerState} -> D{ns}""")
                    if powerState = 3 && ns = 0 then
                        // D3hot -> D0 with No_Soft_Reset = 0: internal reset
                        privPor ()
                        enterReset ()
                    powerState <- ns
                    updateIntx ()
            | 0x85 -> pmeEn <- (b &&& 1u) <> 0u
            | _ -> ()

    member _.BarRead(off: int) : uint32 =
        if powerState <> 0 then 0xffffffffu
        else
            let r =
                if off < 0x200 then
                    if funcInReset || off >= 0x100 then 0u else dw.Read off
                elif off < 0x300 then priv.[(off - 0x200) / 4]
                elif off >= 0x800 then
                    if priv.[LpssPriv.RESETS / 4] &&& 4u = 0u then 0u else idma.Read(off - 0x800)
                else 0u
            updateIntx ()
            r

    member _.BarWrite(off: int, v: uint32) =
        if powerState <> 0 then
            lintCount <- lintCount + 1
            log ($"""HWLINT lpss: BAR0+0x{off:x3}=0x{v:x} written in D{powerState} (dropped)""")
        elif off < 0x200 then
            if funcInReset then
                lintCount <- lintCount + 1
                log ($"""HWLINT lpss: I2C register 0x{off:x2}=0x{v:x} written while LPSS RESETS holds the function in reset""")
            elif off < 0x100 then dw.Write(off, v)
        elif off < 0x300 then
            let p = (off - 0x200) / 4
            match p * 4 with
            | o when o = LpssPriv.CAPS -> ()
            | o when o = LpssPriv.RESETS ->
                let was = priv.[p]
                priv.[p] <- v &&& 7u
                let inReset = (v &&& 3u) <> 3u
                if inReset && not funcInReset then dw.Reset()
                if (v &&& 4u) = 0u && (was &&& 4u) <> 0u then idma.Reset()
                if funcInReset <> inReset then
                    log ($"""lpss: function {(if inReset then "held in" else "released from")} reset""")
                funcInReset <- inReset
            | _ -> priv.[p] <- v
        elif off >= 0x800 then
            if priv.[LpssPriv.RESETS / 4] &&& 4u <> 0u then idma.Write(off - 0x800, v)
        updateIntx ()

    /// Device reset (PCI reset / power-on).
    member _.Reset() =
        powerState <- 0
        pmeEn <- false
        privPor ()
        enterReset ()
        updateIntx ()

/// Pluggable ARM64 HAL for Console (PL011, Apple S5L UART, Qualcomm GENI SE UART) and
/// IrqChip (GICv2 / GIC-400, GICv3, Apple AIC v1/v2).
///
/// Freestanding `uint64`-dispatched operations compile directly into the no-alloc ARM64 kernel;
/// `ConsoleOps` and `IrqChipOps` expose clean pluggable HAL traits for host & kernel-service dispatch.
module ArmHal

[<Literal>]
let private MaxSpins = 1000000

[<Literal>]
let NoByte = 0x100UL

// ---- MMIO helpers --------------------------------------------------------------

let private rd32 (baseAddr: uint64) (reg: int) : uint64 =
    uint64 (mmioRd32 (mmioOf (int64 baseAddr)) reg) &&& 0xFFFFFFFFUL

let private wr32 (baseAddr: uint64) (reg: int) (value: uint64) : unit =
    mmioWr32 (mmioOf (int64 baseAddr)) reg (int value)

let private waitClear32 (baseAddr: uint64) (reg: int) (mask: uint64) : bool =
    let mutable spins = MaxSpins
    while spins > 0 && (rd32 baseAddr reg &&& mask) <> 0UL do
        spins <- spins - 1
    spins > 0

let private waitSet32 (baseAddr: uint64) (reg: int) (mask: uint64) : bool =
    let mutable spins = MaxSpins
    while spins > 0 && (rd32 baseAddr reg &&& mask) = 0UL do
        spins <- spins - 1
    spins > 0

// ================================================================================
// CONSOLE DRIVERS
// ================================================================================

// ---- 1. ARM PL011 UART (QEMU virt, Raspberry Pi, SBSA) -------------------------

[<Literal>]
let Pl011_DR = 0x00
[<Literal>]
let Pl011_FR = 0x18
[<Literal>]
let Pl011_IBRD = 0x24
[<Literal>]
let Pl011_FBRD = 0x28
[<Literal>]
let Pl011_LCRH = 0x2C
[<Literal>]
let Pl011_CR = 0x30
[<Literal>]
let Pl011_IMSC = 0x38
[<Literal>]
let Pl011_ICR = 0x44
[<Literal>]
let Pl011_FR_BUSY = 0x08UL
[<Literal>]
let Pl011_FR_RXFE = 0x10UL
[<Literal>]
let Pl011_FR_TXFF = 0x20UL

// Allocation-free unsigned 64-bit integer division (avoids DivideByZeroException allocation under [<NoAlloc>]).
let private udiv64 (num: uint64) (den: uint64) : uint64 =
    if den = 0UL || num < den then 0UL
    else
        let mutable q = 0UL
        let mutable r = 0UL
        let mutable i = 63
        while i >= 0 do
            r <- (r <<< 1) ||| ((num >>> i) &&& 1UL)
            if r >= den then
                r <- r - den
                q <- q ||| (1UL <<< i)
            i <- i - 1
        q

/// Compute PL011 `(IBRD <<< 16) ||| FBRD` from `clockHz` and `baud` (e.g. 24 MHz @ 115200 -> IBRD=13, FBRD=1; 48 MHz Pi 5 -> IBRD=26, FBRD=3).
let pl011Divisors (clockHz: uint64) (baud: uint64) : uint64 =
    let clk = if clockHz = 0UL then 24000000UL else clockHz
    let b = if baud = 0UL then 115200UL else baud
    let div64 = udiv64 (clk * 4UL + (b >>> 1)) b
    let ibrd = div64 >>> 6
    let fbrd = div64 &&& 0x3FUL
    ((if ibrd = 0UL then 1UL else ibrd) <<< 16) ||| fbrd

let pl011InitWithClock (baseAddr: uint64) (clockHz: uint64) (baud: uint64) : bool =
    if baseAddr = 0UL then false
    elif not (waitClear32 baseAddr Pl011_FR Pl011_FR_BUSY) then false
    else
        let divs = pl011Divisors clockHz baud
        let ibrd = (divs >>> 16) &&& 0xFFFFUL
        let fbrd = divs &&& 0x3FUL
        wr32 baseAddr Pl011_CR 0UL
        wr32 baseAddr Pl011_LCRH 0UL
        wr32 baseAddr Pl011_IMSC 0UL
        wr32 baseAddr Pl011_ICR 0x7FFUL
        wr32 baseAddr Pl011_IBRD ibrd
        wr32 baseAddr Pl011_FBRD fbrd
        wr32 baseAddr Pl011_LCRH 0x70UL
        wr32 baseAddr Pl011_CR 0x301UL // UARTEN | TXE | RXE
        true

let pl011Init (baseAddr: uint64) : bool =
    pl011InitWithClock baseAddr 24000000UL 115200UL

let pl011PutByte (baseAddr: uint64) (c: byte) : bool =
    if baseAddr = 0UL then false
    elif not (waitClear32 baseAddr Pl011_FR Pl011_FR_TXFF) then false
    else
        wr32 baseAddr Pl011_DR (uint64 c)
        true

let pl011TryGetByte (baseAddr: uint64) : uint64 =
    if baseAddr = 0UL then NoByte
    elif (rd32 baseAddr Pl011_FR &&& Pl011_FR_RXFE) <> 0UL then NoByte
    else rd32 baseAddr Pl011_DR &&& 0xFFUL

let pl011Flush (baseAddr: uint64) : bool =
    if baseAddr = 0UL then false
    else waitClear32 baseAddr Pl011_FR Pl011_FR_BUSY

// ---- 2. Apple Silicon S5L UART (M1 / M2 / M3) ----------------------------------
// Register layout: ULCON(0x00), UCON(0x04), UFCON(0x08), UTRSTAT/UTXSTAT(0x10),
// UFSTAT(0x18), UTXH(0x20), URXH(0x24), UBRDIV(0x28), UFRACVAL(0x2C).

[<Literal>]
let S5l_ULCON = 0x00
[<Literal>]
let S5l_UCON = 0x04
[<Literal>]
let S5l_UFCON = 0x08
[<Literal>]
let S5l_UTRSTAT = 0x10          // UTXSTAT: bit 0 RX_READY, bit 1 TX_BUF_EMPTY, bit 2 TX_EMPTY
[<Literal>]
let S5l_UFSTAT = 0x18           // bit 9 TX_FIFO_FULL, bits [3:0] RX_FIFO_CNT
[<Literal>]
let S5l_UTXH = 0x20
[<Literal>]
let S5l_URXH = 0x24
[<Literal>]
let S5l_UTRSTAT_RX_READY = 0x1UL
[<Literal>]
let S5l_UTRSTAT_TX_BUF_EMPTY = 0x2UL
[<Literal>]
let S5l_UTRSTAT_TX_EMPTY = 0x4UL
[<Literal>]
let S5l_UFSTAT_TX_FULL = 0x200UL

let appleS5lInit (baseAddr: uint64) : bool =
    if baseAddr = 0UL then false
    else
        wr32 baseAddr S5l_ULCON 0x3UL  // 8N1
        wr32 baseAddr S5l_UCON 0x5UL   // RX/TX polling mode enabled
        wr32 baseAddr S5l_UFCON 0x7UL  // FIFO enable + reset RX/TX FIFOs
        true

let appleS5lPutByte (baseAddr: uint64) (c: byte) : bool =
    if baseAddr = 0UL then false
    else
        let mutable spins = MaxSpins
        let mutable ready = false
        while spins > 0 && not ready do
            let stat = rd32 baseAddr S5l_UTRSTAT
            let fstat = rd32 baseAddr S5l_UFSTAT
            if (stat &&& S5l_UTRSTAT_TX_BUF_EMPTY) <> 0UL && (fstat &&& S5l_UFSTAT_TX_FULL) = 0UL then
                ready <- true
            else spins <- spins - 1
        if not ready then false
        else
            wr32 baseAddr S5l_UTXH (uint64 c)
            true

let appleS5lTryGetByte (baseAddr: uint64) : uint64 =
    if baseAddr = 0UL then NoByte
    else
        let stat = rd32 baseAddr S5l_UTRSTAT
        let fstat = rd32 baseAddr S5l_UFSTAT
        if (stat &&& S5l_UTRSTAT_RX_READY) = 0UL && (fstat &&& 0xFUL) = 0UL then NoByte
        else rd32 baseAddr S5l_URXH &&& 0xFFUL

let appleS5lFlush (baseAddr: uint64) : bool =
    if baseAddr = 0UL then false
    else waitSet32 baseAddr S5l_UTRSTAT S5l_UTRSTAT_TX_EMPTY

// ---- 3. Qualcomm QUPv3 GENI SE UART (Snapdragon X Elite / 8cx / 8 Gen) ---------

[<Literal>]
let Geni_STATUS = 0x040
[<Literal>]
let Geni_TX_TRANS_LEN = 0x270
[<Literal>]
let Geni_M_CMD0 = 0x600
[<Literal>]
let Geni_M_IRQ_STATUS = 0x610
[<Literal>]
let Geni_M_IRQ_CLEAR = 0x618
[<Literal>]
let Geni_TX_FIFOn = 0x700
[<Literal>]
let Geni_RX_FIFOn = 0x780
[<Literal>]
let Geni_TX_FIFO_STATUS = 0x800
[<Literal>]
let Geni_RX_FIFO_STATUS = 0x804
[<Literal>]
let Geni_STATUS_M_ACTIVE = 0x1UL
[<Literal>]
let Geni_M_CMD_UART_START_TX = 0x08000000UL // opcode 1 << 27
[<Literal>]
let Geni_M_IRQ_CMD_DONE = 0x1UL
[<Literal>]
let Geni_RX_WC_MASK = 0x1FFFFFFUL

let qualcommGeniInit (baseAddr: uint64) : bool =
    if baseAddr = 0UL then false
    elif not (waitClear32 baseAddr Geni_STATUS Geni_STATUS_M_ACTIVE) then false
    else
        wr32 baseAddr Geni_M_IRQ_CLEAR 0xFFFFFFFFUL
        true

let qualcommGeniPutByte (baseAddr: uint64) (c: byte) : bool =
    if baseAddr = 0UL then false
    elif not (waitClear32 baseAddr Geni_STATUS Geni_STATUS_M_ACTIVE) then false
    else
        wr32 baseAddr Geni_M_IRQ_CLEAR Geni_M_IRQ_CMD_DONE
        wr32 baseAddr Geni_TX_TRANS_LEN 1UL
        wr32 baseAddr Geni_M_CMD0 Geni_M_CMD_UART_START_TX
        wr32 baseAddr Geni_TX_FIFOn (uint64 c)
        let ok = waitSet32 baseAddr Geni_M_IRQ_STATUS Geni_M_IRQ_CMD_DONE
        if ok then wr32 baseAddr Geni_M_IRQ_CLEAR Geni_M_IRQ_CMD_DONE
        ok

let qualcommGeniTryGetByte (baseAddr: uint64) : uint64 =
    if baseAddr = 0UL then NoByte
    elif (rd32 baseAddr Geni_RX_FIFO_STATUS &&& Geni_RX_WC_MASK) = 0UL then NoByte
    else rd32 baseAddr Geni_RX_FIFOn &&& 0xFFUL

let qualcommGeniFlush (baseAddr: uint64) : bool =
    if baseAddr = 0UL then false
    else
        waitClear32 baseAddr Geni_STATUS Geni_STATUS_M_ACTIVE
        && waitClear32 baseAddr Geni_TX_FIFO_STATUS 0xFFFFFFFFUL

// ---- 4. DesignWare APB / 16550A 8250 UART (RK3588, SBSA, Rockchip, Allwinner) --
// 32-bit MMIO stride (reg-shift = 2): THR/RBR=0x00, IER=0x04, FCR=0x08, LCR=0x0C, MCR=0x10, LSR=0x14.

[<Literal>]
let Dw8250_RBR_THR = 0x00
[<Literal>]
let Dw8250_IER = 0x04
[<Literal>]
let Dw8250_FCR = 0x08
[<Literal>]
let Dw8250_LCR = 0x0C
[<Literal>]
let Dw8250_MCR = 0x10
[<Literal>]
let Dw8250_LSR = 0x14
[<Literal>]
let Dw8250_LSR_DR = 0x01UL
[<Literal>]
let Dw8250_LSR_THRE = 0x20UL
[<Literal>]
let Dw8250_LSR_TEMT = 0x40UL

let dw8250InitWithClock (baseAddr: uint64) (clockHz: uint64) (baud: uint64) : bool =
    if baseAddr = 0UL then false
    else
        wr32 baseAddr Dw8250_IER 0UL    // disable interrupts
        if clockHz > 0UL && baud > 0UL then
            let denom = 16UL * baud
            let rawDiv = udiv64 (clockHz + (denom >>> 1)) denom
            let div = if rawDiv = 0UL then 1UL else rawDiv
            wr32 baseAddr Dw8250_LCR 0x83UL // DLAB=1, 8N1
            wr32 baseAddr Dw8250_RBR_THR (div &&& 0xFFUL)
            wr32 baseAddr Dw8250_IER ((div >>> 8) &&& 0xFFUL)
        wr32 baseAddr Dw8250_LCR 0x03UL // DLAB=0, 8N1
        wr32 baseAddr Dw8250_FCR 0x07UL // FIFO enable + clear RX/TX FIFOs
        wr32 baseAddr Dw8250_MCR 0x03UL // DTR | RTS
        true

let dw8250Init (baseAddr: uint64) : bool =
    // Preserve firmware/U-Boot baud divisor on RK3588 (1500000 or 115200) when clock is unspecified.
    dw8250InitWithClock baseAddr 0UL 0UL

let dw8250PutByte (baseAddr: uint64) (c: byte) : bool =
    if baseAddr = 0UL then false
    elif not (waitSet32 baseAddr Dw8250_LSR Dw8250_LSR_THRE) then false
    else
        wr32 baseAddr Dw8250_RBR_THR (uint64 c)
        true

let dw8250TryGetByte (baseAddr: uint64) : uint64 =
    if baseAddr = 0UL then NoByte
    elif (rd32 baseAddr Dw8250_LSR &&& Dw8250_LSR_DR) = 0UL then NoByte
    else rd32 baseAddr Dw8250_RBR_THR &&& 0xFFUL

let dw8250Flush (baseAddr: uint64) : bool =
    if baseAddr = 0UL then false
    else waitSet32 baseAddr Dw8250_LSR Dw8250_LSR_TEMT

// ---- Freestanding Console Dispatch ---------------------------------------------

let consoleInitWithClock (kind: uint64) (baseAddr: uint64) (clockHz: uint64) : bool =
    if kind = ArmFdtRanges.ConsolePl011 then pl011InitWithClock baseAddr clockHz 115200UL
    elif kind = ArmFdtRanges.ConsoleAppleS5l then appleS5lInit baseAddr
    elif kind = ArmFdtRanges.ConsoleQualcommGeni then qualcommGeniInit baseAddr
    elif kind = ArmFdtRanges.ConsoleDw8250 then dw8250InitWithClock baseAddr clockHz (if clockHz > 0UL then 115200UL else 0UL)
    else false

let consoleInit (kind: uint64) (baseAddr: uint64) : bool =
    if kind = ArmFdtRanges.ConsolePl011 then pl011Init baseAddr
    elif kind = ArmFdtRanges.ConsoleAppleS5l then appleS5lInit baseAddr
    elif kind = ArmFdtRanges.ConsoleQualcommGeni then qualcommGeniInit baseAddr
    elif kind = ArmFdtRanges.ConsoleDw8250 then dw8250Init baseAddr
    else false

let consolePutByte (kind: uint64) (baseAddr: uint64) (c: byte) : bool =
    if kind = ArmFdtRanges.ConsolePl011 then pl011PutByte baseAddr c
    elif kind = ArmFdtRanges.ConsoleAppleS5l then appleS5lPutByte baseAddr c
    elif kind = ArmFdtRanges.ConsoleQualcommGeni then qualcommGeniPutByte baseAddr c
    elif kind = ArmFdtRanges.ConsoleDw8250 then dw8250PutByte baseAddr c
    else false

let consoleTryGetByte (kind: uint64) (baseAddr: uint64) : uint64 =
    if kind = ArmFdtRanges.ConsolePl011 then pl011TryGetByte baseAddr
    elif kind = ArmFdtRanges.ConsoleAppleS5l then appleS5lTryGetByte baseAddr
    elif kind = ArmFdtRanges.ConsoleQualcommGeni then qualcommGeniTryGetByte baseAddr
    elif kind = ArmFdtRanges.ConsoleDw8250 then dw8250TryGetByte baseAddr
    else NoByte

let consoleFlush (kind: uint64) (baseAddr: uint64) : bool =
    if kind = ArmFdtRanges.ConsolePl011 then pl011Flush baseAddr
    elif kind = ArmFdtRanges.ConsoleAppleS5l then appleS5lFlush baseAddr
    elif kind = ArmFdtRanges.ConsoleQualcommGeni then qualcommGeniFlush baseAddr
    elif kind = ArmFdtRanges.ConsoleDw8250 then dw8250Flush baseAddr
    else false

// ================================================================================
// IRQ CHIP DRIVERS
// ================================================================================

// ---- 1. ARM GICv2 / GIC-400 ----------------------------------------------------

[<Literal>]
let GicV2_GICD_CTLR = 0x000
[<Literal>]
let GicV2_GICD_TYPER = 0x004
[<Literal>]
let GicV2_GICD_IGROUPR = 0x080
[<Literal>]
let GicV2_GICD_ISENABLER = 0x100
[<Literal>]
let GicV2_GICD_ICENABLER = 0x180
[<Literal>]
let GicV2_GICD_ICPENDR = 0x280
[<Literal>]
let GicV2_GICD_IPRIORITYR = 0x400
[<Literal>]
let GicV2_GICD_ITARGETSR = 0x800
[<Literal>]
let GicV2_GICD_SGIR = 0xF00

[<Literal>]
let GicV2_GICC_CTLR = 0x000
[<Literal>]
let GicV2_GICC_PMR = 0x004
[<Literal>]
let GicV2_GICC_IAR = 0x00C
[<Literal>]
let GicV2_GICC_EOIR = 0x010

[<Literal>]
let GicSpurious = 1023UL

let gicV2Init (distBase: uint64) (cpuBase: uint64) : bool =
    if distBase = 0UL || cpuBase = 0UL then false
    else
        wr32 distBase GicV2_GICD_CTLR 0UL
        let typer = rd32 distBase GicV2_GICD_TYPER
        let itLines = ((typer &&& 0x1FUL) + 1UL)
        let groups = if itLines > 32UL then 32UL else itLines
        let mutable g = 0UL
        while g < groups do
            let off = int (g * 4UL)
            wr32 distBase (GicV2_GICD_ICENABLER + off) 0xFFFFFFFFUL
            wr32 distBase (GicV2_GICD_ICPENDR + off) 0xFFFFFFFFUL
            wr32 distBase (GicV2_GICD_IGROUPR + off) 0xFFFFFFFFUL // Group 1 NS
            g <- g + 1UL
        let prioWords = groups * 8UL
        let mutable p = 0UL
        while p < prioWords do
            wr32 distBase (GicV2_GICD_IPRIORITYR + int (p * 4UL)) 0xA0A0A0A0UL
            p <- p + 1UL
        wr32 distBase GicV2_GICD_CTLR 3UL   // EnableGrp0 | EnableGrp1
        wr32 cpuBase GicV2_GICC_PMR 0xFFUL  // unmask all priorities
        wr32 cpuBase GicV2_GICC_CTLR 3UL    // EnableGrp0 | EnableGrp1 CPU interface
        (rd32 distBase GicV2_GICD_CTLR &&& 1UL) = 1UL
        && (rd32 cpuBase GicV2_GICC_CTLR &&& 1UL) = 1UL

let gicV2EnableIrq (distBase: uint64) (irq: uint64) : bool =
    if distBase = 0UL || irq >= 1020UL then false
    else
        let regIdx = int (irq >>> 5) * 4
        let bit = 1UL <<< int (irq &&& 31UL)
        wr32 distBase (GicV2_GICD_IGROUPR + regIdx) (rd32 distBase (GicV2_GICD_IGROUPR + regIdx) ||| bit)
        let prioReg = GicV2_GICD_IPRIORITYR + int (irq &&& ~~~3UL)
        let shift = int (irq &&& 3UL) * 8
        let curPrio = rd32 distBase prioReg &&& ~~~(0xFFUL <<< shift)
        wr32 distBase prioReg (curPrio ||| (0x80UL <<< shift))
        if irq >= 32UL then
            let selfMask = rd32 distBase GicV2_GICD_ITARGETSR &&& 0xFFUL
            let target = if selfMask <> 0UL then selfMask else 0x01UL
            let tgtReg = GicV2_GICD_ITARGETSR + int (irq &&& ~~~3UL)
            let curTgt = rd32 distBase tgtReg &&& ~~~(0xFFUL <<< shift)
            wr32 distBase tgtReg (curTgt ||| (target <<< shift))
        wr32 distBase (GicV2_GICD_ISENABLER + regIdx) bit
        (rd32 distBase (GicV2_GICD_ISENABLER + regIdx) &&& bit) <> 0UL

let gicV2DisableIrq (distBase: uint64) (irq: uint64) : bool =
    if distBase = 0UL || irq >= 1020UL then false
    else
        let regIdx = int (irq >>> 5) * 4
        let bit = 1UL <<< int (irq &&& 31UL)
        wr32 distBase (GicV2_GICD_ICENABLER + regIdx) bit
        true

let gicV2Acknowledge (cpuBase: uint64) : uint64 =
    if cpuBase = 0UL then GicSpurious
    else rd32 cpuBase GicV2_GICC_IAR &&& 0x3FFUL

let gicV2Eoi (cpuBase: uint64) (intid: uint64) : bool =
    if cpuBase = 0UL || intid >= 1020UL then false
    else
        wr32 cpuBase GicV2_GICC_EOIR (intid &&& 0x3FFUL)
        true

let gicV2SendIpi (distBase: uint64) (targetCpuMask: uint64) (sgiId: uint64) : bool =
    if distBase = 0UL || sgiId >= 16UL || (targetCpuMask &&& 0xFFUL) = 0UL then false
    else
        wr32 distBase GicV2_GICD_SGIR (((targetCpuMask &&& 0xFFUL) <<< 16) ||| (sgiId &&& 0xFUL))
        true

// ---- 2. ARM GICv3 (QEMU virt, Snapdragon, Server ARM64) ------------------------

[<Literal>]
let GicV3_GICD_CTLR = 0x0000
[<Literal>]
let GicV3_GICD_IGROUPR = 0x0080
[<Literal>]
let GicV3_GICD_ISENABLER = 0x0100
[<Literal>]
let GicV3_GICD_ICENABLER = 0x0180
[<Literal>]
let GicV3_GICD_IPRIORITYR = 0x0400
[<Literal>]
let GicV3_GICD_IROUTER = 0x6000
[<Literal>]
let GicV3_GICD_PIDR2 = 0xFFE8
[<Literal>]
let GicV3_GICR_TYPER = 0x0008
[<Literal>]
let GicV3_GICR_WAKER = 0x0014
[<Literal>]
let GicV3_GICR_STRIDE = 0x20000UL
[<Literal>]
let GicV3_SGI_BASE = 0x10000UL
[<Literal>]
let GicV3_SGI_IGROUPR0 = 0x0080
[<Literal>]
let GicV3_SGI_ISENABLER0 = 0x0100
[<Literal>]
let GicV3_SGI_ICENABLER0 = 0x0180
[<Literal>]
let GicV3_SGI_IPRIORITYR = 0x0400
[<Literal>]
let GicV3_SGI_IGRPMODR0 = 0x0D00
[<Literal>]
let GicV3_CTLR_ARE = 0x10UL
[<Literal>]
let GicV3_CTLR_GRP1 = 0x2UL
[<Literal>]
let GicV3_CTLR_RWP = 0x80000000UL

let gicV3Init (distBase: uint64) (redistBase: uint64) : bool =
    if distBase = 0UL || redistBase = 0UL then false
    else
        let rev = (rd32 distBase GicV3_GICD_PIDR2 >>> 4) &&& 0xFUL
        if rev <> 3UL && rev <> 4UL then false
        else
            // Walk redistributors via GICR_TYPER.Last (bit 4) and wake every CPU's redistributor.
            let mutable rBase = redistBase
            let mutable wakeOk = true
            let mutable doneWalk = false
            let mutable cpuIdx = 0UL
            while wakeOk && not doneWalk && cpuIdx < 64UL do
                wr32 rBase GicV3_GICR_WAKER (rd32 rBase GicV3_GICR_WAKER &&& ~~~2UL)
                if not (waitClear32 rBase GicV3_GICR_WAKER 4UL) then wakeOk <- false
                else
                    let typerLo = rd32 rBase GicV3_GICR_TYPER
                    // Stop when GICR_TYPER.Last (bit 4) is set, or typerLo=0 (single-frame mock).
                    if typerLo = 0UL || (typerLo &&& 0x10UL) <> 0UL then doneWalk <- true
                    else
                        rBase <- rBase + GicV3_GICR_STRIDE
                        cpuIdx <- cpuIdx + 1UL
            if not wakeOk then false
            else
                // Enable ARE + Group 1 NS on distributor
                let cur = rd32 distBase GicV3_GICD_CTLR &&& ~~~(GicV3_CTLR_RWP ||| 3UL)
                wr32 distBase GicV3_GICD_CTLR (cur ||| GicV3_CTLR_ARE)
                if not (waitClear32 distBase GicV3_GICD_CTLR GicV3_CTLR_RWP) then false
                else
                    wr32 distBase GicV3_GICD_CTLR (cur ||| GicV3_CTLR_ARE ||| GicV3_CTLR_GRP1)
                    waitClear32 distBase GicV3_GICD_CTLR GicV3_CTLR_RWP

let gicV3EnableIrq (distBase: uint64) (redistBase: uint64) (irq: uint64) : bool =
    if distBase = 0UL || irq >= 1020UL then false
    elif irq < 32UL then
        if redistBase = 0UL then false
        else
            let sgi = redistBase + GicV3_SGI_BASE
            let bit = 1UL <<< int irq
            let prioReg = GicV3_SGI_IPRIORITYR + int (irq &&& ~~~3UL)
            let shift = int (irq &&& 3UL) * 8
            let curPrio = rd32 sgi prioReg &&& ~~~(0xFFUL <<< shift)
            wr32 sgi prioReg (curPrio ||| (0x80UL <<< shift))
            wr32 sgi GicV3_SGI_IGROUPR0 (rd32 sgi GicV3_SGI_IGROUPR0 ||| bit)
            wr32 sgi GicV3_SGI_IGRPMODR0 (rd32 sgi GicV3_SGI_IGRPMODR0 &&& ~~~bit)
            wr32 sgi GicV3_SGI_ISENABLER0 bit
            (rd32 sgi GicV3_SGI_ISENABLER0 &&& bit) <> 0UL
    else
        let regIdx = int (irq >>> 5) * 4
        let bit = 1UL <<< int (irq &&& 31UL)
        let prioReg = GicV3_GICD_IPRIORITYR + int (irq &&& ~~~3UL)
        let shift = int (irq &&& 3UL) * 8
        let curPrio = rd32 distBase prioReg &&& ~~~(0xFFUL <<< shift)
        wr32 distBase prioReg (curPrio ||| (0x80UL <<< shift))
        wr32 distBase (GicV3_GICD_IGROUPR + regIdx) (rd32 distBase (GicV3_GICD_IGROUPR + regIdx) ||| bit)
        // Route SPI to boot CPU affinity 0 (GICD_IROUTER is 64-bit at +0x6000 + irq*8).
        let routerOff = GicV3_GICD_IROUTER + int (irq * 8UL)
        wr32 distBase routerOff 0UL
        wr32 distBase (routerOff + 4) 0UL
        wr32 distBase (GicV3_GICD_ISENABLER + regIdx) bit
        (rd32 distBase (GicV3_GICD_ISENABLER + regIdx) &&& bit) <> 0UL

let gicV3DisableIrq (distBase: uint64) (redistBase: uint64) (irq: uint64) : bool =
    if distBase = 0UL || irq >= 1020UL then false
    elif irq < 32UL then
        if redistBase = 0UL then false
        else
            let sgi = redistBase + GicV3_SGI_BASE
            wr32 sgi GicV3_SGI_ICENABLER0 (1UL <<< int irq)
            true
    else
        let regIdx = int (irq >>> 5) * 4
        wr32 distBase (GicV3_GICD_ICENABLER + regIdx) (1UL <<< int (irq &&& 31UL))
        true

// ---- 3. Apple Interrupt Controller (AIC v1 / v2 — Apple M1/M2/M3, FIQ-based) ---

[<Literal>]
let Aic_INFO = 0x0004
[<Literal>]
let Aic_WHOAMI = 0x2000
[<Literal>]
let Aic_EVENT = 0x2004
[<Literal>]
let Aic_IPI_SET = 0x2008
[<Literal>]
let Aic_IPI_CLEAR = 0x200C
[<Literal>]
let Aic_TARGET_CPU = 0x3000
[<Literal>]
let Aic_SW_SET = 0x4000
[<Literal>]
let Aic_SW_CLR = 0x4080
[<Literal>]
let Aic_MASK_SET = 0x4100
[<Literal>]
let Aic_MASK_CLR = 0x4180

[<Literal>]
let AicEventNone = 0UL
[<Literal>]
let AicEventHw = 1UL
[<Literal>]
let AicEventIpi = 4UL
[<Literal>]
let AicIpiSelf = 0x80000000UL
[<Literal>]
let AicIpiOther = 0x00000001UL

[<Literal>]
let AicV1MaxIrqs = 1024UL

/// AIC v2 configurable offsets: AIC v2 places EVENT at `eventOff` and MASK_SET/CLR at dynamic bases.
let appleAicMaxIrqs (baseAddr: uint64) : uint64 =
    if baseAddr = 0UL then 0UL else rd32 baseAddr Aic_INFO &&& 0xFFFFUL

let appleAicWhoAmI (baseAddr: uint64) : uint64 =
    if baseAddr = 0UL then 0UL else rd32 baseAddr Aic_WHOAMI

/// Initialize AIC v1: read max IRQs from AIC_INFO, clamp to AICv1 register-bank limit (<= 1024 IRQs
/// so MASK_SET at 0x4100..0x417F can NEVER spill into MASK_CLR at 0x4180), and mask all HW interrupts.
let appleAicInit (baseAddr: uint64) : bool =
    if baseAddr = 0UL then false
    else
        let rawMaxIrqs = appleAicMaxIrqs baseAddr
        if rawMaxIrqs = 0UL then false
        else
            let maxIrqs = if rawMaxIrqs > AicV1MaxIrqs then AicV1MaxIrqs else rawMaxIrqs
            let words = (maxIrqs + 31UL) >>> 5
            let mutable i = 0UL
            while i < words do
                wr32 baseAddr (Aic_MASK_SET + int (i <<< 2)) 0xFFFFFFFFUL
                i <- i + 1UL
            wr32 baseAddr Aic_IPI_CLEAR 0xFFFFFFFFUL
            true

let appleAicEnableIrq (baseAddr: uint64) (irq: uint64) : bool =
    if baseAddr = 0UL then false
    else
        let rawMaxIrqs = appleAicMaxIrqs baseAddr
        let maxIrqs = if rawMaxIrqs > AicV1MaxIrqs then AicV1MaxIrqs else rawMaxIrqs
        if maxIrqs = 0UL || irq >= maxIrqs then false
        else
            let wordOff = int ((irq >>> 5) <<< 2)
            let bit = 1UL <<< int (irq &&& 31UL)
            wr32 baseAddr (Aic_TARGET_CPU + int (irq <<< 2)) 1UL // route to CPU0
            wr32 baseAddr (Aic_MASK_CLR + wordOff) bit
            true

let appleAicDisableIrq (baseAddr: uint64) (irq: uint64) : bool =
    if baseAddr = 0UL then false
    else
        let rawMaxIrqs = appleAicMaxIrqs baseAddr
        let maxIrqs = if rawMaxIrqs > AicV1MaxIrqs then AicV1MaxIrqs else rawMaxIrqs
        if maxIrqs = 0UL || irq >= maxIrqs then false
        else
            let wordOff = int ((irq >>> 5) <<< 2)
            let bit = 1UL <<< int (irq &&& 31UL)
            wr32 baseAddr (Aic_MASK_SET + wordOff) bit
            true

/// Read AIC_EVENT (returns packed `(type <<< 16) ||| number`). HW IRQ read auto-masks it.
let appleAicAcknowledge (baseAddr: uint64) : uint64 =
    if baseAddr = 0UL then 0UL else rd32 baseAddr Aic_EVENT

let appleAicEventType (ev: uint64) : uint64 = (ev >>> 16) &&& 0xFFFFUL
let appleAicEventNum (ev: uint64) : uint64 = ev &&& 0xFFFFUL

/// Apple AIC IPI clear mask: AIC_EVENT_IPI_OTHER = 1 -> AicIpiOther, AIC_EVENT_IPI_SELF = 2 -> AicIpiSelf.
let appleAicIpiClearMask (evNum: uint64) : uint64 =
    if evNum = 2UL then AicIpiSelf
    elif evNum = 1UL then AicIpiOther
    else 0UL

/// End of Interrupt for AIC: HW IRQ unmasks via MASK_CLR; IPI clears via IPI_CLEAR.
let appleAicEoi (baseAddr: uint64) (ev: uint64) : bool =
    if baseAddr = 0UL then false
    else
        let evType = appleAicEventType ev
        let evNum = appleAicEventNum ev
        if evType = AicEventHw then
            let rawMaxIrqs = appleAicMaxIrqs baseAddr
            let maxIrqs = if rawMaxIrqs > AicV1MaxIrqs then AicV1MaxIrqs else rawMaxIrqs
            if maxIrqs = 0UL || evNum >= maxIrqs then false
            else
                let wordOff = int ((evNum >>> 5) <<< 2)
                wr32 baseAddr (Aic_MASK_CLR + wordOff) (1UL <<< int (evNum &&& 31UL))
                true
        elif evType = AicEventIpi then
            let mask = appleAicIpiClearMask evNum
            if mask = 0UL then false
            else
                wr32 baseAddr Aic_IPI_CLEAR mask
                true
        else false

/// Send an AIC IPI (`selfFlag = true` sets bit 31 SELF; otherwise writes `targetMask` to IPI_SET).
let appleAicSendIpi (baseAddr: uint64) (selfFlag: bool) (targetMask: uint64) : bool =
    if baseAddr = 0UL then false
    else
        let bits = if selfFlag then AicIpiSelf else targetMask
        if bits = 0UL then false
        else
            wr32 baseAddr Aic_IPI_SET bits
            true

/// AIC v2 parameterized ack/mask/unmask (for M1 Ultra / M2 / M3 multi-die AIC2 layout).
let appleAicV2Acknowledge (baseAddr: uint64) (eventOff: int) : uint64 =
    if baseAddr = 0UL then 0UL else rd32 baseAddr eventOff

let appleAicV2Unmask (baseAddr: uint64) (maskClrOff: int) (irq: uint64) : bool =
    if baseAddr = 0UL || maskClrOff < 0 || irq >= 4096UL then false
    else
        wr32 baseAddr (maskClrOff + int ((irq >>> 5) <<< 2)) (1UL <<< int (irq &&& 31UL))
        true

let appleAicV2Mask (baseAddr: uint64) (maskSetOff: int) (irq: uint64) : bool =
    if baseAddr = 0UL || maskSetOff < 0 || irq >= 4096UL then false
    else
        wr32 baseAddr (maskSetOff + int ((irq >>> 5) <<< 2)) (1UL <<< int (irq &&& 31UL))
        true

// ---- Freestanding IrqChip Dispatch ---------------------------------------------

let irqChipUsesFiq (kind: uint64) : bool = kind = ArmFdtRanges.IrqAppleAic

let irqChipInit (kind: uint64) (base0: uint64) (base1: uint64) : bool =
    if kind = ArmFdtRanges.IrqGicV2 then gicV2Init base0 base1
    elif kind = ArmFdtRanges.IrqGicV3 then gicV3Init base0 base1
    elif kind = ArmFdtRanges.IrqAppleAic then appleAicInit base0
    else false

let irqChipEnable (kind: uint64) (base0: uint64) (base1: uint64) (irq: uint64) : bool =
    if kind = ArmFdtRanges.IrqGicV2 then gicV2EnableIrq base0 irq
    elif kind = ArmFdtRanges.IrqGicV3 then gicV3EnableIrq base0 base1 irq
    elif kind = ArmFdtRanges.IrqAppleAic then appleAicEnableIrq base0 irq
    else false

let irqChipDisable (kind: uint64) (base0: uint64) (base1: uint64) (irq: uint64) : bool =
    if kind = ArmFdtRanges.IrqGicV2 then gicV2DisableIrq base0 irq
    elif kind = ArmFdtRanges.IrqGicV3 then gicV3DisableIrq base0 base1 irq
    elif kind = ArmFdtRanges.IrqAppleAic then appleAicDisableIrq base0 irq
    else false

// ================================================================================
// PLUGGABLE HAL TRAIT INTERFACES (Pure F# Traits / Ops Records)
// ================================================================================

type ConsoleOps =
    { Name: string
      Kind: uint64
      Init: uint64 -> bool
      PutByte: uint64 -> byte -> bool
      TryGetByte: uint64 -> uint64
      Flush: uint64 -> bool }

type IrqChipOps =
    { Name: string
      Kind: uint64
      UsesFiq: bool
      Init: uint64 -> uint64 -> bool
      EnableIrq: uint64 -> uint64 -> uint64 -> bool
      DisableIrq: uint64 -> uint64 -> uint64 -> bool
      Acknowledge: uint64 -> uint64
      EndOfInterrupt: uint64 -> uint64 -> bool
      SendIpi: uint64 -> uint64 -> uint64 -> bool }

let pl011ConsoleOps : ConsoleOps =
    { Name = "pl011"
      Kind = ArmFdtRanges.ConsolePl011
      Init = pl011Init
      PutByte = pl011PutByte
      TryGetByte = pl011TryGetByte
      Flush = pl011Flush }

let appleS5lConsoleOps : ConsoleOps =
    { Name = "apple-s5l-uart"
      Kind = ArmFdtRanges.ConsoleAppleS5l
      Init = appleS5lInit
      PutByte = appleS5lPutByte
      TryGetByte = appleS5lTryGetByte
      Flush = appleS5lFlush }

let qualcommGeniConsoleOps : ConsoleOps =
    { Name = "qcom-geni-uart"
      Kind = ArmFdtRanges.ConsoleQualcommGeni
      Init = qualcommGeniInit
      PutByte = qualcommGeniPutByte
      TryGetByte = qualcommGeniTryGetByte
      Flush = qualcommGeniFlush }

let dw8250ConsoleOps : ConsoleOps =
    { Name = "dw-8250-uart"
      Kind = ArmFdtRanges.ConsoleDw8250
      Init = dw8250Init
      PutByte = dw8250PutByte
      TryGetByte = dw8250TryGetByte
      Flush = dw8250Flush }

let consoleOpsFor (kind: uint64) : ConsoleOps option =
    if kind = ArmFdtRanges.ConsolePl011 then Some pl011ConsoleOps
    elif kind = ArmFdtRanges.ConsoleAppleS5l then Some appleS5lConsoleOps
    elif kind = ArmFdtRanges.ConsoleQualcommGeni then Some qualcommGeniConsoleOps
    elif kind = ArmFdtRanges.ConsoleDw8250 then Some dw8250ConsoleOps
    else None

let gicV2IrqChipOps : IrqChipOps =
    { Name = "gicv2"
      Kind = ArmFdtRanges.IrqGicV2
      UsesFiq = false
      Init = gicV2Init
      EnableIrq = fun dist _ irq -> gicV2EnableIrq dist irq
      DisableIrq = fun dist _ irq -> gicV2DisableIrq dist irq
      Acknowledge = gicV2Acknowledge
      EndOfInterrupt = gicV2Eoi
      SendIpi = gicV2SendIpi }

let gicV3IrqChipOps : IrqChipOps =
    { Name = "gicv3"
      Kind = ArmFdtRanges.IrqGicV3
      UsesFiq = false
      Init = gicV3Init
      EnableIrq = gicV3EnableIrq
      DisableIrq = gicV3DisableIrq
      Acknowledge = fun _ -> GicSpurious // handled via ICC_IAR1_EL1 sysreg in interrupt.S
      EndOfInterrupt = fun _ _ -> true   // handled via ICC_EOIR1_EL1 sysreg in interrupt.S
      SendIpi = fun _ _ _ -> true }      // handled via ICC_SGI1R_EL1 sysreg

let appleAicIrqChipOps : IrqChipOps =
    { Name = "apple-aic"
      Kind = ArmFdtRanges.IrqAppleAic
      UsesFiq = true
      Init = fun base0 _ -> appleAicInit base0
      EnableIrq = fun base0 _ irq -> appleAicEnableIrq base0 irq
      DisableIrq = fun base0 _ irq -> appleAicDisableIrq base0 irq
      Acknowledge = appleAicAcknowledge
      EndOfInterrupt = appleAicEoi
      SendIpi = fun base0 mask flags -> appleAicSendIpi base0 (flags <> 0UL) mask }

let irqChipOpsFor (kind: uint64) : IrqChipOps option =
    if kind = ArmFdtRanges.IrqGicV2 then Some gicV2IrqChipOps
    elif kind = ArmFdtRanges.IrqGicV3 then Some gicV3IrqChipOps
    elif kind = ArmFdtRanges.IrqAppleAic then Some appleAicIrqChipOps
    else None

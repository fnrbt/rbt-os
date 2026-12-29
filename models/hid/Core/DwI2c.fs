/// Synopsys DesignWare APB I2C controller (DW_apb_i2c), master mode, as
/// integrated in Intel LPSS: 64-entry TX/RX FIFOs, IC_EMPTYFIFO_HOLD_MASTER_EN=1
/// (the master holds SCL when the TX FIFO runs dry without a STOP command),
/// combined interrupt output, 32-bit APB.
///
/// The bus is clocked in virtual time: each START+address, data byte and
/// STOP takes the SCL periods the programmed *CNT registers give at the
/// configured input clock (DwI2cConfig.ClockHz), so drivers see FIFO levels, TX_EMPTY/RX_FULL
/// interrupts and STOP_DET at the moments real hardware produces them.
///
/// Register semantics follow the DW_apb_i2c databook as used by Linux
/// (drivers/i2c/busses/i2c-designware-*): latched vs. level interrupt bits,
/// the IC_CLR_* read-to-clear registers, TX_ABRT flushing the TX FIFO until
/// IC_CLR_TX_ABRT, IC_ENABLE_STATUS lagging IC_ENABLE while a transfer
/// drains, and writes to configuration registers ignored while enabled.
namespace FakeHid

open System
open System.Collections.Generic

module DwReg =
    let CON = 0x00
    let TAR = 0x04
    let SAR = 0x08
    let HS_MADDR = 0x0c
    let DATA_CMD = 0x10
    let SS_SCL_HCNT = 0x14
    let SS_SCL_LCNT = 0x18
    let FS_SCL_HCNT = 0x1c
    let FS_SCL_LCNT = 0x20
    let HS_SCL_HCNT = 0x24
    let HS_SCL_LCNT = 0x28
    let INTR_STAT = 0x2c
    let INTR_MASK = 0x30
    let RAW_INTR_STAT = 0x34
    let RX_TL = 0x38
    let TX_TL = 0x3c
    let CLR_INTR = 0x40
    let CLR_RX_UNDER = 0x44
    let CLR_RX_OVER = 0x48
    let CLR_TX_OVER = 0x4c
    let CLR_RD_REQ = 0x50
    let CLR_TX_ABRT = 0x54
    let CLR_RX_DONE = 0x58
    let CLR_ACTIVITY = 0x5c
    let CLR_STOP_DET = 0x60
    let CLR_START_DET = 0x64
    let CLR_GEN_CALL = 0x68
    let ENABLE = 0x6c
    let STATUS = 0x70
    let TXFLR = 0x74
    let RXFLR = 0x78
    let SDA_HOLD = 0x7c
    let TX_ABRT_SOURCE = 0x80
    let SLV_DATA_NACK_ONLY = 0x84
    let DMA_CR = 0x88
    let DMA_TDLR = 0x8c
    let DMA_RDLR = 0x90
    let SDA_SETUP = 0x94
    let ACK_GENERAL_CALL = 0x98
    let ENABLE_STATUS = 0x9c
    let FS_SPKLEN = 0xa0
    let HS_SPKLEN = 0xa4
    let CLR_RESTART_DET = 0xa8
    let SCL_STUCK_TIMEOUT = 0xac
    let SDA_STUCK_TIMEOUT = 0xb0
    let CLR_SCL_STUCK_DET = 0xb4
    let SMBUS_INTR_MASK = 0xcc
    let COMP_PARAM_1 = 0xf4
    let COMP_VERSION = 0xf8
    let COMP_TYPE = 0xfc

module DwIntr =
    let RX_UNDER = 1u <<< 0
    let RX_OVER = 1u <<< 1
    let RX_FULL = 1u <<< 2
    let TX_OVER = 1u <<< 3
    let TX_EMPTY = 1u <<< 4
    let RD_REQ = 1u <<< 5
    let TX_ABRT = 1u <<< 6
    let RX_DONE = 1u <<< 7
    let ACTIVITY = 1u <<< 8
    let STOP_DET = 1u <<< 9
    let START_DET = 1u <<< 10
    let GEN_CALL = 1u <<< 11
    let RESTART_DET = 1u <<< 12
    let MST_ON_HOLD = 1u <<< 13
    let ALL = 0x3fffu

module DwAbrt =
    let ADDR7_NOACK = 1u <<< 0
    let ADDR10_1_NOACK = 1u <<< 1
    let TXDATA_NOACK = 1u <<< 3
    let MASTER_DIS = 1u <<< 11
    let USER_ABRT = 1u <<< 16

type DwI2cConfig =
    { FifoDepth: int
      /// IC input clock (Hz); on Intel LPSS it depends on the PCH (120/133/216 MHz).
      ClockHz: int64
      CompVersion: uint32
      /// Value of IC_COMP_PARAM_1.
      CompParam1: uint32 }

type DwI2cStats =
    { mutable Transactions: int
      mutable Bytes: int
      mutable Aborts: int
      mutable Lint: int }

type private Op =
    | NoOp
    | Addr of read: bool * restart: bool
    | Byte of cmd: int
    | StopCond

type DwI2c(cfg: DwI2cConfig, bus: I2cBus, clock: IClock, irq: IIrqLine, log: Logger) =
    let depth = cfg.FifoDepth
    let tx = Queue<int>()
    let rx = Queue<byte>()
    let stats = { Transactions = 0; Bytes = 0; Aborts = 0; Lint = 0 }
    // registers
    let mutable con = 0u
    let mutable tar = 0u
    let mutable sar = 0u
    let mutable hsMaddr = 0u
    let mutable ssH = 0u
    let mutable ssL = 0u
    let mutable fsH = 0u
    let mutable fsL = 0u
    let mutable hsH = 0u
    let mutable hsL = 0u
    let mutable intrMask = 0u
    let mutable rxTl = 0u
    let mutable txTl = 0u
    let mutable enable = 0u
    let mutable sdaHold = 0u
    let mutable sdaSetup = 0u
    let mutable ackGc = 0u
    let mutable fsSpk = 0u
    let mutable hsSpk = 0u
    let mutable dmaCr = 0u
    let mutable dmaTdlr = 0u
    let mutable dmaRdlr = 0u
    let mutable slvNack = 0u
    let mutable smbusMask = 0u
    let mutable sclStuck = 0u
    let mutable sdaStuck = 0u
    // state
    let mutable latched = 0u
    let mutable abortSrc = 0u
    let mutable txFlushHold = false
    let mutable icEn = false            // IC_ENABLE_STATUS.IC_EN
    let mutable active = false          // master owns the bus (between START and STOP)
    let mutable readDir = false         // direction of the current address phase
    let mutable hold = false            // SCL held low: TX FIFO empty without STOP
    let mutable op = NoOp
    let mutable opTimer : IDisposable = null
    let mutable restartDone = false     // address phase already done for the head command's RESTART
    let mutable disablePending = false
    let mutable irqLevel = false
    let mutable txnBytes = ResizeArray<string>()
    let mutable timingLogged = false    // timing line emitted since the last controller reset

    let lint (msg: string) =
        stats.Lint <- stats.Lint + 1
        log ("HWLINT dw-i2c: " + msg)

    let por () =
        // DW_apb_i2c reset values (IC_CON: master, max speed, restart, slave disabled)
        con <- 0x7fu
        tar <- 0x1055u
        sar <- 0x55u
        hsMaddr <- 1u
        ssH <- 0x190u; ssL <- 0x1d6u
        fsH <- 0x3cu; fsL <- 0x82u
        hsH <- 0x6u; hsL <- 0x10u
        intrMask <- 0x8ffu
        rxTl <- 0u; txTl <- 0u
        enable <- 0u
        sdaHold <- 1u
        sdaSetup <- 0x64u
        ackGc <- 1u
        fsSpk <- 5u; hsSpk <- 1u
        dmaCr <- 0u; dmaTdlr <- 0u; dmaRdlr <- 0u
        slvNack <- 0u; smbusMask <- 0u
        sclStuck <- 0xffffffffu; sdaStuck <- 0xffffffffu
        latched <- 0u; abortSrc <- 0u; txFlushHold <- false
        icEn <- false; active <- false; hold <- false
        if not (isNull opTimer) then opTimer.Dispose()
        opTimer <- null
        op <- NoOp
        restartDone <- false
        disablePending <- false
        timingLogged <- false
        tx.Clear(); rx.Clear()

    let raw () =
        let mutable r = latched
        // TX_EMPTY (IC_CON.TX_EMPTY_CTRL=0): TX FIFO at/below IC_TX_TL while
        // enabled; held 0 while disabled and idle (databook).
        if (icEn && not txFlushHold && tx.Count <= int txTl) || (not icEn && active) then
            r <- r ||| DwIntr.TX_EMPTY
        if rx.Count > int rxTl then r <- r ||| DwIntr.RX_FULL
        if hold then r <- r ||| DwIntr.MST_ON_HOLD
        r

    let updateIrq () =
        let l = (raw () &&& intrMask) <> 0u
        if l <> irqLevel then
            irqLevel <- l
            irq.Set l

    /// One SCL period in ns for the current speed mode (DW: tHIGH =
    /// HCNT + SPKLEN + 7 ic_clk cycles, tLOW = LCNT + 1 cycles).
    let bitNs () =
        let speed = (con >>> 1) &&& 3u
        let h, l, spk =
            match speed with
            | 1u -> ssH, ssL, fsSpk
            | 3u -> hsH, hsL, hsSpk
            | _ -> fsH, fsL, fsSpk
        let cycles = int64 (h + spk + 7u) + int64 (l + 1u)
        max 1L (cycles * 1_000_000_000L / cfg.ClockHz)

    let addr7 () = int (tar &&& 0x7fu)
    let tenBit () = (tar &&& (1u <<< 12)) <> 0u || (con &&& (1u <<< 4)) <> 0u

    let rec schedule (o: Op) (bits: int) =
        op <- o
        let due = clock.NowNs() + int64 bits * bitNs ()
        opTimer <- clock.Schedule(due, fun () -> opTimer <- null; complete ())

    and abort (src: uint32) =
        let flushed = tx.Count
        tx.Clear()
        abortSrc <- abortSrc ||| src ||| (uint32 (min flushed 511) <<< 23)
        latched <- latched ||| DwIntr.TX_ABRT
        txFlushHold <- true
        stats.Aborts <- stats.Aborts + 1
        log ($"""dw-i2c: TX_ABRT src=0x{src:x} addr=0x{(addr7 ()):x2} after [{(String.Join(" ", txnBytes))}]""")
        if active then
            bus.Stop()
            active <- false
            latched <- latched ||| DwIntr.STOP_DET
        hold <- false
        restartDone <- false
        txnBytes.Clear()

    and finishDisable () =
        if disablePending && not active && op = NoOp then
            disablePending <- false
            icEn <- false
            hold <- false
            tx.Clear()
            rx.Clear()
            txFlushHold <- false

    and complete () =
        let o = op
        op <- NoOp
        match o with
        | Addr (rd, restart) ->
            latched <- latched ||| DwIntr.START_DET ||| DwIntr.ACTIVITY
            let ack = if tenBit () then false else bus.Start(addr7 (), rd)
            txnBytes.Add($"""{(if restart then "Sr " else "S ")}{(addr7 ()):x2}{(if rd then "r" else "w")}""")
            if not ack then
                active <- true // a NACKed address still owns the bus until the STOP
                abort (if tenBit () then DwAbrt.ADDR10_1_NOACK else DwAbrt.ADDR7_NOACK)
            else
                active <- true
                readDir <- rd
                restartDone <- restart
        | Byte cmd ->
            stats.Bytes <- stats.Bytes + 1
            let isRead = cmd &&& 0x100 <> 0
            let mutable ok = true
            if isRead then
                let b = bus.Read()
                txnBytes.Add($"""<{b:x2}""")
                if rx.Count >= depth then latched <- latched ||| DwIntr.RX_OVER
                else rx.Enqueue b
            else
                let ack = bus.Write(byte cmd)
                txnBytes.Add($""">{(cmd &&& 0xff):x2}""")
                if not ack then
                    ok <- false
                    abort DwAbrt.TXDATA_NOACK
            if ok && (cmd &&& 0x200) <> 0 then
                schedule StopCond 1
        | StopCond ->
            bus.Stop()
            active <- false
            hold <- false
            restartDone <- false
            latched <- latched ||| DwIntr.STOP_DET
            stats.Transactions <- stats.Transactions + 1
            log ($"""dw-i2c: xfer {(String.Join(" ", txnBytes))} P""")
            txnBytes.Clear()
        | NoOp -> ()
        if op = NoOp then advance ()
        updateIrq ()

    /// Start the next bus operation if the controller can.
    and advance () =
        if op <> NoOp then ()
        elif (enable &&& 2u) <> 0u then
            // IC_ENABLE.ABORT: abort the transfer, STOP, flush (self-clearing)
            enable <- enable &&& ~~~2u
            if active || tx.Count > 0 then abort DwAbrt.USER_ABRT
            finishDisable ()
        elif not icEn then ()
        elif disablePending then
            if active then
                if hold then () // SCL held: only ABORT gets out of here (databook)
                else
                    tx.Clear()
                    schedule StopCond 1
            else finishDisable ()
        elif txFlushHold then ()
        elif tx.Count = 0 then
            if active && not hold then
                hold <- true
                latched <- latched ||| DwIntr.ACTIVITY
        else
            hold <- false
            let cmd = tx.Peek()
            let rd = cmd &&& 0x100 <> 0
            let restartReq = (cmd &&& 0x400) <> 0
            if not active then
                latched <- latched ||| DwIntr.ACTIVITY
                if not timingLogged then
                    timingLogged <- true
                    log ($"""timing: clock={cfg.ClockHz} hcnt={fsH} lcnt={fsL} hold={(sdaHold &&& 0xffffu)}""")
                schedule (Addr(rd, false)) 10
            elif not restartDone && (rd <> readDir || restartReq) then
                if (con &&& (1u <<< 5)) = 0u then
                    // RESTART disabled: STOP then START
                    schedule StopCond 1
                else schedule (Addr(rd, true)) 10
            else
                tx.Dequeue() |> ignore
                restartDone <- false
                schedule (Byte cmd) 9

    do por ()

    member _.Stats = stats
    member _.IrqLevel = irqLevel
    member _.Reset() =
        por ()
        bus.Reset()
        updateIrq ()

    member _.Read(off: int) : uint32 =
        let r =
            match off with
            | o when o = DwReg.CON -> con
            | o when o = DwReg.TAR -> tar
            | o when o = DwReg.SAR -> sar
            | o when o = DwReg.HS_MADDR -> hsMaddr
            | o when o = DwReg.DATA_CMD ->
                if rx.Count > 0 then uint32 (rx.Dequeue())
                else
                    latched <- latched ||| DwIntr.RX_UNDER
                    0u
            | o when o = DwReg.SS_SCL_HCNT -> ssH
            | o when o = DwReg.SS_SCL_LCNT -> ssL
            | o when o = DwReg.FS_SCL_HCNT -> fsH
            | o when o = DwReg.FS_SCL_LCNT -> fsL
            | o when o = DwReg.HS_SCL_HCNT -> hsH
            | o when o = DwReg.HS_SCL_LCNT -> hsL
            | o when o = DwReg.INTR_STAT -> raw () &&& intrMask
            | o when o = DwReg.INTR_MASK -> intrMask
            | o when o = DwReg.RAW_INTR_STAT -> raw ()
            | o when o = DwReg.RX_TL -> rxTl
            | o when o = DwReg.TX_TL -> txTl
            | o when o = DwReg.CLR_INTR ->
                // clears all combined, individually clearable interrupts and TX_ABRT_SOURCE
                let keepAct = if active then DwIntr.ACTIVITY else 0u
                latched <- latched &&& keepAct
                abortSrc <- 0u
                txFlushHold <- false
                0u
            | o when o = DwReg.CLR_RX_UNDER -> latched <- latched &&& ~~~DwIntr.RX_UNDER; 0u
            | o when o = DwReg.CLR_RX_OVER -> latched <- latched &&& ~~~DwIntr.RX_OVER; 0u
            | o when o = DwReg.CLR_TX_OVER -> latched <- latched &&& ~~~DwIntr.TX_OVER; 0u
            | o when o = DwReg.CLR_RD_REQ -> latched <- latched &&& ~~~DwIntr.RD_REQ; 0u
            | o when o = DwReg.CLR_TX_ABRT ->
                latched <- latched &&& ~~~DwIntr.TX_ABRT
                abortSrc <- 0u
                txFlushHold <- false
                0u
            | o when o = DwReg.CLR_RX_DONE -> latched <- latched &&& ~~~DwIntr.RX_DONE; 0u
            | o when o = DwReg.CLR_ACTIVITY ->
                if not active then latched <- latched &&& ~~~DwIntr.ACTIVITY
                0u
            | o when o = DwReg.CLR_STOP_DET -> latched <- latched &&& ~~~DwIntr.STOP_DET; 0u
            | o when o = DwReg.CLR_START_DET -> latched <- latched &&& ~~~DwIntr.START_DET; 0u
            | o when o = DwReg.CLR_GEN_CALL -> latched <- latched &&& ~~~DwIntr.GEN_CALL; 0u
            | o when o = DwReg.CLR_RESTART_DET -> latched <- latched &&& ~~~DwIntr.RESTART_DET; 0u
            | o when o = DwReg.ENABLE -> enable
            | o when o = DwReg.STATUS ->
                let mstAct = active || op <> NoOp || (icEn && tx.Count > 0 && not txFlushHold)
                (if mstAct then 1u else 0u)
                ||| (if tx.Count < depth then 2u else 0u)
                ||| (if tx.Count = 0 then 4u else 0u)
                ||| (if rx.Count > 0 then 8u else 0u)
                ||| (if rx.Count >= depth then 16u else 0u)
                ||| (if mstAct then 32u else 0u)
                ||| (if hold then 128u else 0u)
            | o when o = DwReg.TXFLR -> uint32 tx.Count
            | o when o = DwReg.RXFLR -> uint32 rx.Count
            | o when o = DwReg.SDA_HOLD -> sdaHold
            | o when o = DwReg.TX_ABRT_SOURCE -> abortSrc
            | o when o = DwReg.SLV_DATA_NACK_ONLY -> slvNack
            | o when o = DwReg.DMA_CR -> dmaCr
            | o when o = DwReg.DMA_TDLR -> dmaTdlr
            | o when o = DwReg.DMA_RDLR -> dmaRdlr
            | o when o = DwReg.SDA_SETUP -> sdaSetup
            | o when o = DwReg.ACK_GENERAL_CALL -> ackGc
            | o when o = DwReg.ENABLE_STATUS -> if icEn then 1u else 0u
            | o when o = DwReg.FS_SPKLEN -> fsSpk
            | o when o = DwReg.HS_SPKLEN -> hsSpk
            | o when o = DwReg.SCL_STUCK_TIMEOUT -> sclStuck
            | o when o = DwReg.SDA_STUCK_TIMEOUT -> sdaStuck
            | o when o = DwReg.SMBUS_INTR_MASK -> smbusMask
            | o when o = DwReg.COMP_PARAM_1 -> cfg.CompParam1
            | o when o = DwReg.COMP_VERSION -> cfg.CompVersion
            | o when o = DwReg.COMP_TYPE -> 0x44570140u
            | _ -> 0u
        updateIrq ()
        r

    member _.Write(off: int, v: uint32) =
        let cfgWrite (name: string) (setter: unit -> unit) =
            if icEn then lint ($"""write {name}=0x{v:x} ignored while IC_ENABLE_STATUS.IC_EN=1""")
            else setter ()
        let clampCnt minv x = max minv (x &&& 0xffffu)
        match off with
        | o when o = DwReg.CON -> cfgWrite "IC_CON" (fun () ->
            let speed = (v >>> 1) &&& 3u
            let v' = if speed = 0u then (v &&& ~~~6u) ||| (con &&& 6u) else v
            con <- v' &&& 0xfffu)
        | o when o = DwReg.TAR ->
            // dynamic TAR update is allowed only while the master is idle
            if icEn && (active || op <> NoOp) then lint ($"""IC_TAR=0x{v:x} written during a transfer""")
            else tar <- v &&& 0x1fffu
        | o when o = DwReg.SAR -> cfgWrite "IC_SAR" (fun () -> sar <- v &&& 0x3ffu)
        | o when o = DwReg.HS_MADDR -> cfgWrite "IC_HS_MADDR" (fun () -> hsMaddr <- v &&& 7u)
        | o when o = DwReg.DATA_CMD ->
            if not icEn then lint ($"""IC_DATA_CMD=0x{v:x} written while disabled (dropped)""")
            elif txFlushHold then () // TX FIFO held flushed until IC_CLR_TX_ABRT
            elif tx.Count >= depth then latched <- latched ||| DwIntr.TX_OVER
            else
                tx.Enqueue(int (v &&& 0x7ffu))
                advance ()
        | o when o = DwReg.SS_SCL_HCNT -> cfgWrite "IC_SS_SCL_HCNT" (fun () -> ssH <- clampCnt 6u v)
        | o when o = DwReg.SS_SCL_LCNT -> cfgWrite "IC_SS_SCL_LCNT" (fun () -> ssL <- clampCnt 8u v)
        | o when o = DwReg.FS_SCL_HCNT -> cfgWrite "IC_FS_SCL_HCNT" (fun () -> fsH <- clampCnt 6u v)
        | o when o = DwReg.FS_SCL_LCNT -> cfgWrite "IC_FS_SCL_LCNT" (fun () -> fsL <- clampCnt 8u v)
        | o when o = DwReg.HS_SCL_HCNT -> cfgWrite "IC_HS_SCL_HCNT" (fun () -> hsH <- clampCnt 6u v)
        | o when o = DwReg.HS_SCL_LCNT -> cfgWrite "IC_HS_SCL_LCNT" (fun () -> hsL <- clampCnt 8u v)
        | o when o = DwReg.INTR_MASK -> intrMask <- v &&& DwIntr.ALL
        | o when o = DwReg.RX_TL -> rxTl <- min (v &&& 0xffu) (uint32 depth - 1u)
        | o when o = DwReg.TX_TL -> txTl <- min (v &&& 0xffu) (uint32 depth - 1u)
        | o when o = DwReg.ENABLE ->
            let was = enable
            enable <- v &&& 7u
            if (v &&& 1u) <> 0u then
                disablePending <- false
                if not icEn then
                    icEn <- true
                    txFlushHold <- false
            elif icEn then
                disablePending <- true
            ignore was
            advance ()
        | o when o = DwReg.SDA_HOLD -> cfgWrite "IC_SDA_HOLD" (fun () -> sdaHold <- v &&& 0xffffffu)
        | o when o = DwReg.SLV_DATA_NACK_ONLY -> slvNack <- v &&& 1u
        | o when o = DwReg.DMA_CR -> dmaCr <- v &&& 3u
        | o when o = DwReg.DMA_TDLR -> dmaTdlr <- v &&& 0xffu
        | o when o = DwReg.DMA_RDLR -> dmaRdlr <- v &&& 0xffu
        | o when o = DwReg.SDA_SETUP -> cfgWrite "IC_SDA_SETUP" (fun () -> sdaSetup <- max 2u (v &&& 0xffu))
        | o when o = DwReg.ACK_GENERAL_CALL -> ackGc <- v &&& 1u
        | o when o = DwReg.FS_SPKLEN -> cfgWrite "IC_FS_SPKLEN" (fun () -> fsSpk <- max 1u (v &&& 0xffu))
        | o when o = DwReg.HS_SPKLEN -> cfgWrite "IC_HS_SPKLEN" (fun () -> hsSpk <- max 1u (v &&& 0xffu))
        | o when o = DwReg.SCL_STUCK_TIMEOUT -> cfgWrite "IC_SCL_STUCK_AT_LOW_TIMEOUT" (fun () -> sclStuck <- v)
        | o when o = DwReg.SDA_STUCK_TIMEOUT -> cfgWrite "IC_SDA_STUCK_AT_LOW_TIMEOUT" (fun () -> sdaStuck <- v)
        | o when o = DwReg.SMBUS_INTR_MASK -> smbusMask <- v
        | _ -> () // read-only / reserved
        updateIrq ()

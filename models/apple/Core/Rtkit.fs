namespace FakeApple

open System.Collections.Generic

/// Apple ASC v4 Mailbox (`apple,t8103-asc-mailbox`, `apple,asc-mailbox-v4`).
/// A2I = AP -> IOP (guest writes A2I_SEND0/1), I2A = IOP -> AP (guest reads I2A_RECV0/1).
type AppleAscMailbox(setSendEmptyIrq: bool -> unit, setRecvNotEmptyIrq: bool -> unit) =
    let i2aFifo = Queue<struct(uint64 * uint32)>()
    let mutable pendingSend0 = 0UL
    let mutable pendingRecv1 = 0u
    let mutable onApMessage : (uint64 -> uint32 -> unit) = fun _ _ -> ()
    let mutable txCount = 0UL
    let mutable rxCount = 0UL

    let updateIrqs () =
        // A2I is always drained immediately -> send-empty stays true
        setSendEmptyIrq true
        // I2A recv-not-empty stays asserted level-high while FIFO has messages
        setRecvNotEmptyIrq (i2aFifo.Count > 0)

    member _.SetHandler(h: uint64 -> uint32 -> unit) =
        onApMessage <- h

    member _.TxCount = txCount
    member _.RxCount = rxCount

    member _.Reset() =
        i2aFifo.Clear()
        pendingSend0 <- 0UL
        pendingRecv1 <- 0u
        updateIrqs ()

    /// Push a message from IOP (firmware) -> AP (guest CPU).
    member _.SendToAp(msg0: uint64, ep: uint32) =
        i2aFifo.Enqueue(struct(msg0, ep))
        rxCount <- rxCount + 1UL
        updateIrqs ()

    member _.Read(off: uint64, size: uint32) : uint64 =
        match off with
        | 0x110UL -> // A2I_CONTROL: BIT(17) EMPTY = 1, BIT(16) FULL = 0
            1UL <<< 17
        | 0x114UL -> // I2A_CONTROL: BIT(17) EMPTY if fifo empty
            if i2aFifo.Count = 0 then 1UL <<< 17 else 0UL
        | 0x830UL -> // I2A_RECV0 (low/full 64-bit)
            if i2aFifo.Count > 0 then
                let struct(m0, m1) = i2aFifo.Peek()
                pendingRecv1 <- m1
                m0
            else 0UL
        | 0x834UL -> // I2A_RECV0 high 32-bit (if 32-bit access)
            if i2aFifo.Count > 0 then
                let struct(m0, _) = i2aFifo.Peek()
                m0 >>> 32
            else 0UL
        | 0x838UL -> // I2A_RECV1 (reading this pops the FIFO!)
            let res =
                if i2aFifo.Count > 0 then
                    let struct(_, m1) = i2aFifo.Dequeue()
                    updateIrqs ()
                    uint64 m1
                else
                    uint64 pendingRecv1
            res
        | 0x83CUL -> 0UL
        | _ -> 0UL

    member _.Write(off: uint64, value: uint64, size: uint32) =
        match off with
        | 0x800UL -> // A2I_SEND0
            if size = 8u then pendingSend0 <- value
            else pendingSend0 <- (pendingSend0 &&& 0xFFFFFFFF00000000UL) ||| (value &&& 0xFFFFFFFFUL)
        | 0x804UL -> // A2I_SEND0 high 32-bit
            pendingSend0 <- (pendingSend0 &&& 0x00000000FFFFFFFFUL) ||| ((value &&& 0xFFFFFFFFUL) <<< 32)
        | 0x808UL -> // A2I_SEND1 (triggers message delivery to IOP!)
            let ep = uint32 (value &&& 0xFFFFFFFFUL)
            txCount <- txCount + 1UL
            onApMessage pendingSend0 ep
        | _ -> ()

/// Reusable Apple RTKit firmware protocol engine (HELLO, EPMAP, STARTEP, IOREPORT, PWR_STATE).
type RtkitEngine(name: string, mbox: AppleAscMailbox, epBitmapBase0: uint32, epBitmapBase1: uint32, requestIoreportBuf: bool) =
    let mutable helloComplete = false
    let mutable epmapComplete = false
    let mutable bootedEver = false
    let mutable iopPowerState = 0u
    let mutable apPowerState = 0u
    let mutable ioreportIova = 0UL
    let mutable onAppMsg : (byte -> uint64 -> unit) = fun _ _ -> ()
    let mutable onStartEp : (byte -> unit) = fun _ -> ()
    let mutable onIoreportBuf : (uint64 -> uint64 -> unit) = fun _ _ -> ()

    let mgmtType (msg: uint64) = byte ((msg >>> 52) &&& 0xFFUL)
    let makeMgmt (ty: byte) (payload: uint64) =
        (uint64 ty <<< 52) ||| (payload &&& 0x000FFFFFFFFFFFFFUL)

    let sendHello () =
        // minver = 11, maxver = 12
        let payload = (12UL <<< 16) ||| 11UL
        mbox.SendToAp(makeMgmt 1uy payload, 0u)

    let sendEpmap () =
        if epBitmapBase1 = 0u then
            // Single EPMAP with LAST = BIT(51)
            let p = (1UL <<< 51) ||| (0UL <<< 32) ||| uint64 epBitmapBase0
            mbox.SendToAp(makeMgmt 8uy p, 0u)
        else
            let p0 = (0UL <<< 32) ||| uint64 epBitmapBase0
            mbox.SendToAp(makeMgmt 8uy p0, 0u)
            let p1 = (1UL <<< 51) ||| (1UL <<< 32) ||| uint64 epBitmapBase1
            mbox.SendToAp(makeMgmt 8uy p1, 0u)

    let sendIopPwrAck (st: uint32) =
        iopPowerState <- st
        mbox.SendToAp(makeMgmt 7uy (uint64 st), 0u)

    let sendApPwrAck (st: uint32) =
        apPowerState <- st
        if (iopPowerState &&& 0xFFu) = 0x20u && (apPowerState &&& 0xFFu) = 0x20u then
            bootedEver <- true
        mbox.SendToAp(makeMgmt 0xBuy (uint64 st), 0u)

    let handleMgmt (msg: uint64) =
        match mgmtType msg with
        | 2uy -> // HELLO_REPLY
            helloComplete <- true
            sendEpmap ()
        | 8uy -> // EPMAP_REPLY
            let isLast = (msg &&& (1UL <<< 51)) <> 0UL
            if isLast then
                epmapComplete <- true
                if not requestIoreportBuf then
                    sendIopPwrAck 0x20u // PWR_STATE_ON
        | 5uy -> // STARTEP
            let ep = byte ((msg >>> 32) &&& 0xFFUL)
            if ep = 4uy && requestIoreportBuf then
                // Request 4 pages (16 KB) of IOREPORT buffer -> triggers SART + DART allocation in nvme-apple!
                let req = (1UL <<< 52) ||| (4UL <<< 44)
                mbox.SendToAp(req, 4u)
            else
                onStartEp ep
        | 6uy -> // SET_IOP_PWR_STATE
            let st = uint32 (msg &&& 0xFFFFUL)
            if st = 0x220u then // PWR_STATE_INIT (apple_rtkit_wake!)
                helloComplete <- false
                epmapComplete <- false
                sendHello ()
            elif st = 0x20u then // PWR_STATE_ON
                sendIopPwrAck 0x20u
            else
                sendIopPwrAck st
        | 0xBuy -> // SET_AP_PWR_STATE
            let st = uint32 (msg &&& 0xFFFFUL)
            sendApPwrAck st
        | _ -> ()

    let handleMsg (msg0: uint64) (ep32: uint32) =
        let ep = byte (ep32 &&& 0xFFu)
        if ep = 0uy then
            handleMgmt msg0
        elif ep = 4uy then
            // IOREPORT buffer reply from AP
            let ty = byte ((msg0 >>> 52) &&& 0xFFUL)
            if ty = 1uy then
                let pages = (msg0 >>> 44) &&& 0xFFUL
                let iova = msg0 &&& 0x00000FFFFFFFFFFFUL
                ioreportIova <- iova
                onIoreportBuf iova (pages <<< 12)
                sendIopPwrAck 0x20u // Now complete IOP boot!
        else
            onAppMsg ep msg0

    do mbox.SetHandler(handleMsg)

    member _.HelloComplete = helloComplete
    member _.EpmapComplete = epmapComplete
    member _.IsRunning = (iopPowerState &&& 0xFFu) = 0x20u && (apPowerState &&& 0xFFu) = 0x20u
    member _.BootedEver = bootedEver
    member _.IoreportIova = ioreportIova
    member _.SetAppHandler(h: byte -> uint64 -> unit) = onAppMsg <- h
    member _.SetStartEpHandler(h: byte -> unit) = onStartEp <- h
    member _.SetIoreportHandler(h: uint64 -> uint64 -> unit) = onIoreportBuf <- h

    member _.Boot() =
        mbox.Reset()
        helloComplete <- false
        epmapComplete <- false
        iopPowerState <- 0u
        apPowerState <- 0u
        sendHello ()

    member _.SendApp(ep: byte, msg0: uint64) =
        mbox.SendToAp(msg0, uint32 ep)

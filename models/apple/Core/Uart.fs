namespace FakeApple

open System.Collections.Generic

/// Apple Silicon S5L UART (`apple,s5l-uart`, driven by Linux `samsung_tty.c` and RBT-OS `ArmHal`).
type AppleS5lUartModel(host: IHost, setIrq: bool -> unit) =
    let mutable ulcon = 0x3u
    let mutable ucon = 0x5u
    let mutable ufcon = 0u
    let mutable umcon = 0u
    let mutable ubrdiv = 0u
    let mutable ufracval = 0u
    let mutable irqPending = 0u // bits 3 (RXTO_LEGACY), 4 (RXTHRESH), 5 (TXTHRESH), 9 (RXTO)
    let rxFifo = Queue<byte>()
    let mutable txBytes = 0UL

    let updateIrq () =
        let mutable active = false
        if (ucon &&& (1u <<< 13)) <> 0u && (irqPending &&& (1u <<< 5)) <> 0u then active <- true
        if (ucon &&& (1u <<< 12)) <> 0u && (irqPending &&& (1u <<< 4)) <> 0u then active <- true
        if (ucon &&& (1u <<< 9)) <> 0u && (irqPending &&& (1u <<< 9)) <> 0u then active <- true
        if (ucon &&& (1u <<< 11)) <> 0u && (irqPending &&& (1u <<< 3)) <> 0u then active <- true
        setIrq active

    member _.TxBytes = txBytes

    member _.PushRx(ch: byte) =
        if rxFifo.Count < 64 then
            rxFifo.Enqueue(ch)
            irqPending <- irqPending ||| (1u <<< 4) ||| (1u <<< 9)
            updateIrq ()

    member _.Read(off: uint64) : uint64 =
        match off with
        | 0x00UL -> uint64 ulcon
        | 0x04UL -> uint64 ucon
        | 0x08UL -> uint64 ufcon
        | 0x0CUL -> uint64 umcon
        | 0x10UL -> // UTRSTAT: bit0=RX_READY, bit1=TX_BUF_EMPTY, bit2=TX_EMPTY, bits 3..9=IRQ flags
            let rxReady = if rxFifo.Count > 0 then 1u else 0u
            uint64 (rxReady ||| 0x6u ||| irqPending)
        | 0x14UL -> 0UL // UERSTAT
        | 0x18UL -> // UFSTAT: [3:0] RX FIFO count, TX always empty (0)
            uint64 (min 15 rxFifo.Count)
        | 0x1CUL -> 0UL // UMSTAT
        | 0x24UL -> // URXH
            if rxFifo.Count > 0 then
                let b = rxFifo.Dequeue()
                if rxFifo.Count = 0 then
                    irqPending <- irqPending &&& (~~~((1u <<< 4) ||| (1u <<< 9) ||| (1u <<< 3)))
                    updateIrq ()
                uint64 b
            else 0UL
        | 0x28UL -> uint64 ubrdiv
        | 0x2CUL -> uint64 ufracval
        | _ -> 0UL

    member _.Write(off: uint64, value: uint64) =
        let v = uint32 (value &&& 0xFFFFFFFFUL)
        match off with
        | 0x00UL -> ulcon <- v
        | 0x04UL ->
            let wasTxEn = (ucon &&& (1u <<< 13)) <> 0u
            ucon <- v
            let nowTxEn = (ucon &&& (1u <<< 13)) <> 0u
            if nowTxEn && not wasTxEn then
                irqPending <- irqPending ||| (1u <<< 5)
            updateIrq ()
        | 0x08UL ->
            if (v &&& 2u) <> 0u then rxFifo.Clear()
            ufcon <- v &&& (~~~6u)
            updateIrq ()
        | 0x0CUL -> umcon <- v
        | 0x10UL -> // UTRSTAT W1C for IRQ flags bits 3..9
            irqPending <- irqPending &&& (~~~(v &&& 0x3F8u))
            updateIrq ()
        | 0x20UL -> // UTXH
            host.UartTx(byte (v &&& 0xFFu))
            txBytes <- txBytes + 1UL
            if (ucon &&& (1u <<< 13)) <> 0u then
                irqPending <- irqPending ||| (1u <<< 5)
                updateIrq ()
        | 0x28UL -> ubrdiv <- v
        | 0x2CUL -> ufracval <- v
        | _ -> ()

[<AutoOpen>]
module HvVnetNd

// ============================================================================
// virtio-net backend as a netdev device (track H, netdev v3 by N2): the guest
// link is a NIC of kind ndKindVmNet to our network stack proc, which gives
// it the static address 10.0.(100+n).1/24 (the guest uses .2).
// Rings: the VMM's (setup / NOTIFY / RESET / EXIT), and netdev's TX (stack ->
// us: frames for the guest), CTL (control words), plus our RX (guest frames
// -> stack) and EVT (LINK / STATS) rings, all created here.
// Guest TX: gather (skip the 12-byte virtio-net header) into a netdev buf.
// Guest RX: a stack frame goes into the guest's next rx buffer behind a
// zeroed header (num_buffers = 1); with no guest buffer it waits in a small
// queue (oldest dropped when full).
// ============================================================================

let VND_PEND = 64
// state: +0 rxq bq, +64 txq bq, +0x100 counters, +0x200 pending handles
let VND_RXF = 0x100
let VND_TXF = 0x108
let VND_RXD = 0x110
let VND_TXD = 0x118
let VND_NP = 0x120
let VND_PH = 0x128
let VND_LINK = 0x130
let VND_PQ = 0x200
let VND_SCR = 0x1000          // one frame of scratch (header + 2048)

// Stack -> guest: copy into guest rx buffers; returns chains completed
let vndFlushToGuest (st: int) : int =
    let rxq = st
    let mutable n = 0
    let mutable go = 1
    while go = 1 && ptrRead64 (st + VND_NP) > 0 do
        let head = bqPop rxq
        if head < 0 then go <- 0
        else
            let i = ptrRead64 (st + VND_PH)
            let h = ptrRead64 (st + VND_PQ + i * 8)
            let len = ndLen h
            let scr = st + VND_SCR
            memzero scr VNET_HDR
            ptrWrite16 (scr + 10) 1                       // num_buffers
            let take = if len > 2048 then 2048 else len
            memCopy (scr + VNET_HDR) (ndFrame h) take
            let w = bqScatter rxq head scr (VNET_HDR + take)
            bqPush rxq head w
            bufRelease h
            ptrWrite64 (st + VND_PH) ((i + 1) % VND_PEND)
            ptrWrite64 (st + VND_NP) (ptrRead64 (st + VND_NP) - 1)
            ptrWrite64 (st + VND_RXF) (ptrRead64 (st + VND_RXF) + 1)
            n <- n + 1
    n

let vndQueue (st: int) (h: int) =
    if ptrRead64 (st + VND_NP) >= VND_PEND then
        // drop the oldest
        let i = ptrRead64 (st + VND_PH)
        bufRelease (ptrRead64 (st + VND_PQ + i * 8))
        ptrWrite64 (st + VND_PH) ((i + 1) % VND_PEND)
        ptrWrite64 (st + VND_NP) (ptrRead64 (st + VND_NP) - 1)
        ptrWrite64 (st + VND_RXD) (ptrRead64 (st + VND_RXD) + 1)
    let n = ptrRead64 (st + VND_NP)
    let j = (ptrRead64 (st + VND_PH) + n) % VND_PEND
    ptrWrite64 (st + VND_PQ + j * 8) h
    ptrWrite64 (st + VND_NP) (n + 1)

// Guest -> stack; returns chains completed
let vndFromGuest (st: int) (rxRing: int) : int =
    let txq = st + BQ_SIZE
    let mutable n = 0
    let mutable again = 1
    while again = 1 do
        bqNoNotify txq 1
        let mutable head = bqPop txq
        while head >= 0 do
            let scr = st + VND_SCR
            let len = bqGather txq head scr (VNET_HDR + 2048)
            bqPush txq head 0
            n <- n + 1
            if len > VNET_HDR + 13 then
                let h = ndBufAlloc ()
                if h > 0 then
                    memCopy (ndFrame h) (scr + VNET_HDR) (len - VNET_HDR)
                    ndSetLen h (len - VNET_HDR)
                    if ndDrvDeliver rxRing h = 1 then ptrWrite64 (st + VND_TXF) (ptrRead64 (st + VND_TXF) + 1)
                    else ptrWrite64 (st + VND_TXD) (ptrRead64 (st + VND_TXD) + 1)
                else ptrWrite64 (st + VND_TXD) (ptrRead64 (st + VND_TXD) + 1)
            head <- bqPop txq
        bqNoNotify txq 0
        again <- bqHasWork txq
    n

// macLo/macHi: our (host) side of the link, MAC bytes 0..3 / 4..5
let hvNetNdProc (ring: int) (up: int) (slot: int) (macLo: int) (macHi: int) =
    let st = pageAllocContiguous 2
    let tx = ringCreate 256
    let rx = ringCreate 256
    let ctl = ringCreate 16
    let evt = ringCreate 16
    if st <> 0 && tx <> 0 && rx <> 0 && ctl <> 0 && evt <> 0 then
        memzero st 8192
        let reg = ndDrvRegister ndKindVmNet 0 1500 0 macLo macHi tx rx ctl evt
        putS (if reg = 1 then "[HV] virtio-net: netdev device registered (vmnet)\n" else "[HV] virtio-net: netdev registration failed\n")
        let mutable running = 1
        while running = 1 do
            // tags: bit 40 = stack TX frame, bit 41 = control word
            let x = sync (Choose (Recv ring, Choose (Wrap (Recv tx, fun v -> v ||| (1 <<< 40)), Wrap (Recv ctl, fun v -> v ||| (1 <<< 41))))) 0
            let mutable irq = 0
            if x >= (1 <<< 41) then
                let w = x &&& hvM32
                if (w >>> 24) = ndCtlStats then
                    let _ = ndDrvStats evt (ptrRead64 (st + VND_TXF)) (ptrRead64 (st + VND_RXF)) (ptrRead64 (st + VND_TXD)) (ptrRead64 (st + VND_RXD)) 0 0
                    ()
            elif x >= (1 <<< 40) then vndQueue st (x &&& hvM32)
            elif x >= 0x100000 then
                let q = msgReadI64 x 0
                if q = 0 then bqSetup st x
                elif q = 1 then bqSetup (st + BQ_SIZE) x
                msgRelease x
                // link up once the guest has both queues
                if ptrRead64 (st + VND_LINK) = 0 && ptrRead64 (st + 56) = 1 && ptrRead64 (st + BQ_SIZE + 56) = 1 then
                    ptrWrite64 (st + VND_LINK) 1
                    let _ = ndDrvLink evt 1 10000
                    ()
            elif x &&& 0xF000 = VIO_CODE_RESET then
                memzero st 0x100
                if ptrRead64 (st + VND_LINK) = 1 then
                    ptrWrite64 (st + VND_LINK) 0
                    let _ = ndDrvLink evt 0 0
                    ()
            elif x &&& 0xF000 = VIO_CODE_EXIT then running <- 0
            elif x &&& 0xF000 = VIO_CODE_NOTIFY then
                if x &&& 0xFF = 1 then irq <- vndFromGuest st rx
            irq <- irq + vndFlushToGuest st
            if irq > 0 then
                let _ = ringTryWriteWake up (VIO_CODE_IRQ ||| slot)
                ()
        if ptrRead64 (st + VND_LINK) = 1 then
            let _ = ndDrvLink evt 0 0
            ()
        // netdev UNREGISTER (N2 set 5): our last write to the four rings; once
        // the stack acks it never touches them again and we free them
        let _ = ndDrvUnregister evt
        let acked = ndDrvAwaitUnregAck ctl tx 2000
        if acked = 1 then ndDrvFreeRings tx rx ctl evt
        else putS "[HV] virtio-net: no netdev unregister ack (rings kept)\n"
        while ptrRead64 (st + VND_NP) > 0 do
            let i = ptrRead64 (st + VND_PH)
            bufRelease (ptrRead64 (st + VND_PQ + i * 8))
            ptrWrite64 (st + VND_PH) ((i + 1) % VND_PEND)
            ptrWrite64 (st + VND_NP) (ptrRead64 (st + VND_NP) - 1)
        pageFree st
        pageFree (st + 4096)
    while ringTryWriteWake up (VIO_CODE_GONE ||| slot) = 0 do yield_ ()

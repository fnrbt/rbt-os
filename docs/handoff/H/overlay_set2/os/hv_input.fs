[<AutoOpen>]
module HvInput

// ============================================================================
// virtio-input backends for VMM guests (track H): a keyboard and an absolute
// tablet. Device 18; eventq q0 (guest posts 8-byte buffers), statusq q1
// (LEDs, consumed). Input arrives as compositor event messages (comp_proto
// KEY / FOCUS / POINTER / BUTTON / AXIS) forwarded by the virtio-gpu backend,
// which owns the window; pointer X/Y are already scaled to 0..32767.
// The config space (select / subsel queries) is answered by the VMM proc's
// transport (vioInputCfg in hv_virtio.fs).
// ============================================================================

let EV_SYN = 0
let EV_KEY = 1
let EV_REL = 2
let EV_ABS = 3

let VIN_PENDMAX = 512             // events waiting for guest buffers
// state page: +0 eventq bq, +64 statusq bq, +0x100 pending count, +0x108 head,
// +0x200 held-key bitmap (768 bits), +0x400 pending events (8 bytes each)
let VIN_PCOUNT = 0x100
let VIN_PHEAD = 0x108
let VIN_HELD = 0x200
let VIN_PEND = 0x400

let vinQueue (st: int) (typ: int) (code: int) (value: int) =
    let n = ptrRead64 (st + VIN_PCOUNT)
    if n < VIN_PENDMAX then
        let i = (ptrRead64 (st + VIN_PHEAD) + n) % VIN_PENDMAX
        let e = st + VIN_PEND + i * 8
        ptrWrite16 e typ
        ptrWrite16 (e + 2) code
        ptrWrite32 (e + 4) (value &&& hvM32)
        ptrWrite64 (st + VIN_PCOUNT) (n + 1)

// Move pending events into guest buffers; returns events delivered
let vinFlush (st: int) : int =
    let bq = st
    let mutable n = 0
    let mutable go = 1
    while go = 1 && ptrRead64 (st + VIN_PCOUNT) > 0 do
        let head = bqPop bq
        if head < 0 then go <- 0
        else
            let i = ptrRead64 (st + VIN_PHEAD)
            let w = bqScatter bq head (st + VIN_PEND + i * 8) 8
            bqPush bq head w
            ptrWrite64 (st + VIN_PHEAD) ((i + 1) % VIN_PENDMAX)
            ptrWrite64 (st + VIN_PCOUNT) (ptrRead64 (st + VIN_PCOUNT) - 1)
            n <- n + 1
    n

let vinHeldSet (st: int) (code: int) (on: int) =
    if code >= 0 && code < 768 then
        let a = st + VIN_HELD + (code >>> 3)
        let b = 1 <<< (code &&& 7)
        if on = 1 then ptrWrite8 a (ptrRead8 a ||| b) else ptrWrite8 a (ptrRead8 a &&& ~~~b)

// Focus lost: release every key still held (the compositor does not)
let vinReleaseAll (st: int) =
    let mutable c = 0
    let mutable any = 0
    while c < 768 do
        if (ptrRead8 (st + VIN_HELD + (c >>> 3)) >>> (c &&& 7)) &&& 1 = 1 then
            vinQueue st EV_KEY c 0
            vinHeldSet st c 0
            any <- 1
        c <- c + 1
    if any = 1 then vinQueue st EV_SYN 0 0

let vinOnEvent (st: int) (m: int) =
    if compMsgOk m COMP_EV_KEY_HDR = 1 then
        let k = structAt<CompEvKey> m
        if (k.Value = 0 || k.Value = 1) && k.Code > 0 && k.Code < 768 then
            vinHeldSet st k.Code k.Value
            vinQueue st EV_KEY k.Code k.Value
            vinQueue st EV_SYN 0 0
    elif compMsgOk m COMP_EV_FOCUS_HDR = 1 then
        if (structAt<CompEvFocus> m).In = 0 then vinReleaseAll st
    elif compMsgOk m COMP_EV_POINTER_HDR = 1 then
        let p = structAt<CompEvPointer> m
        // coalesce: drop a motion if the guest is not keeping up
        if ptrRead64 (st + VIN_PCOUNT) < VIN_PENDMAX / 2 then
            vinQueue st EV_ABS 0 p.X
            vinQueue st EV_ABS 1 p.Y
            vinQueue st EV_SYN 0 0
    elif compMsgOk m COMP_EV_BUTTON_HDR = 1 then
        let b = structAt<CompEvButton> m
        if b.Code >= 0x110 && b.Code <= 0x112 && (b.Value = 0 || b.Value = 1) then
            vinQueue st EV_KEY b.Code b.Value
            vinQueue st EV_SYN 0 0
    elif compMsgOk m COMP_EV_AXIS_HDR = 1 then
        let a = structAt<CompEvAxis> m
        if a.Wheel <> 0 then
            vinQueue st EV_REL 8 (0 - a.Wheel)
            vinQueue st EV_SYN 0 0
    msgRelease m

// ring: VMM -> us, up: us -> VMM, ev: input events from the gpu backend
let hvInputProc (ring: int) (up: int) (slot: int) (ev: int) =
    let st = pageAllocContiguous 2
    if st <> 0 then
        memzero st 8192
        let mutable running = 1
        while running = 1 do
            let x = sync (Choose (Recv ring, Wrap (Recv ev, fun v -> v ||| (1 <<< 40)))) 0
            let mutable irq = 0
            if x >= (1 <<< 40) then vinOnEvent st (x &&& ((1 <<< 40) - 1))
            elif x >= 0x100000 then
                let q = msgReadI64 x 0
                if q = 0 then bqSetup st x
                elif q = 1 then bqSetup (st + 64) x
                msgRelease x
            elif x &&& 0xF000 = VIO_CODE_RESET then
                memzero st 0x400
            elif x &&& 0xF000 = VIO_CODE_EXIT then running <- 0
            elif x &&& 0xF000 = VIO_CODE_NOTIFY then
                if x &&& 0xFF = 1 then
                    // statusq (LED state): consume
                    let sq = st + 64
                    let mutable head = bqPop sq
                    while head >= 0 do
                        bqPush sq head 0
                        irq <- irq + 1
                        head <- bqPop sq
            irq <- irq + vinFlush st
            if irq > 0 then
                let _ = ringTryWriteWake up (VIO_CODE_IRQ ||| slot)
                ()
        // drain anything still queued to us
        let mutable y = ringTryRead ev
        while y <> -1 do
            if y >= 0x100000 then msgRelease y
            y <- ringTryRead ev
        pageFree st
        pageFree (st + 4096)
    while ringTryWriteWake up (VIO_CODE_GONE ||| slot) = 0 do yield_ ()

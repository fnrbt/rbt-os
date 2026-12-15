[<AutoOpen>]
module AcpiClient

// Client side of the ACPI service (track P). Small and early in the build
// (needs only ipc.fs + proc.fs) so drivers anywhere can call it; the
// interpreter itself runs in its own proc (acpi_svc.fs, near the end).

let mutable acpiReqRing = 0       // set by acpiStart before any proc runs
let mutable acpiSvcUp = 0         // 1 once the namespace is initialised

// EmbeddedControl (track T's ecProc): acpiEcRing is the EC's request ring, set
// by ecStart at kernel init. ecProc sends EC_UP (kind 8, +8 = acpiEcRing) and
// keeps serving EC_RW while it waits for REG_DONE: the service's _REG run
// does EC accesses. One access = kind 20 EC_RW: +4 status (0 ok, -1 EC timeout
// / not up), +8 reply ring, +16 address i32, +20 bits (8/16/32/64), +24 1 =
// write, +32 value i64 (in for writes, out for reads). No closures cross procs.
let mutable acpiEcRing = 0
let mutable acpiEcBound = 0

let mutable acpiEcReply = 0      // the ACPI proc's EC reply ring
// one EC access from the ACPI proc; status -1 if the EC is gone
let acpiEcRw (addr: int) (bits: int) (write: int) (v: int64) (st: int[]) : int64 =
    if acpiEcRing = 0 || acpiEcBound = 0 then
        st.[0] <- -1
        0L
    else
        if acpiEcReply = 0 then acpiEcReply <- ringCreate 2
        let m = msgAlloc 64
        if m = 0 then
            st.[0] <- -1
            0L
        else
            let p = msgPayload m
            ptrWrite32 p 20
            ptrWrite32 (p + 4) -1
            ptrWrite64 (p + 8) acpiEcReply
            ptrWrite32 (p + 16) addr
            ptrWrite32 (p + 20) bits
            ptrWrite32 (p + 24) write
            ptrWrite64 (p + 32) (int v)
            let mutable sent = 0
            while sent = 0 && acpiEcRing <> 0 do
                sent <- ringTryWriteWake acpiEcRing m
                if sent = 0 then yield_ ()
            if sent = 0 then
                msgRelease m
                st.[0] <- -1
                0L
            else
                let r = sync (Recv acpiEcReply) 0
                let rp = msgPayload r
                st.[0] <- ptrRead32 (rp + 4)
                let out = int64 (ptrRead64 (rp + 32))
                msgRelease r
                out

// one blocking request: m filled by the caller (kind at +0); returns m answered
let acpiReplyRings : int[] = Array.zeroCreate 256   // one per pid, reused
let acpiCall (m: int) : int =
    let pid = getMyPid () &&& 255
    if acpiReplyRings.[pid] = 0 then acpiReplyRings.[pid] <- ringCreate 2
    let reply = acpiReplyRings.[pid]
    ptrWrite64 (msgPayload m + 8) reply
    let mutable sent = 0
    while sent = 0 && acpiReqRing <> 0 do
        sent <- ringTryWriteWake acpiReqRing m
        if sent = 0 then yield_ ()
    // no service (withdrawn): status -1 in the request itself
    if sent = 0 then
        ptrWrite32 (msgPayload m + 4) -1
        m
    else sync (Recv reply) 0

// PCI INTx routing (_PRT + link devices + bridge swizzle). pin 1..4.
// -1 = no route, else gsi ||| (activeLow <<< 24) ||| (level <<< 25)
let pciIrqRoute (bus: int) (dev: int) (pin: int) : int =
    if acpiReqRing = 0 then -1
    else
        while acpiSvcUp = 0 && acpiReqRing <> 0 do yield_ ()
        let m = if acpiSvcUp = 0 then 0 else msgAlloc 256
        if m = 0 then -1
        else
            let p = msgPayload m
            ptrWrite32 p 10
            ptrWrite32 (p + 16) bus
            ptrWrite32 (p + 20) dev
            ptrWrite32 (p + 24) pin
            acpiCall m |> ignore
            let st = ptrRead32 (p + 4)
            let v = if st = 0 then ptrRead32 (p + 16) else -1
            msgRelease m
            v

// simple request with no arguments; status (0 ok), -1 if no service
let acpiSimple (kind: int) : int =
    if acpiReqRing = 0 || acpiSvcUp = 0 then -1
    else
        let m = msgAlloc 256
        if m = 0 then -1
        else
            ptrWrite32 (msgPayload m) kind
            acpiCall m |> ignore
            let st = ptrRead32 (msgPayload m + 4)
            msgRelease m
            st

// request with a deadline: NOT_READY (-1) if no reply in time
let acpiCallTmo (m: int) (tmoTsc: int) : int =
    let pid = getMyPid () &&& 255
    if acpiReplyRings.[pid] = 0 then acpiReplyRings.[pid] <- ringCreate 2
    let reply = acpiReplyRings.[pid]
    ptrWrite64 (msgPayload m + 8) reply
    let mutable sent = 0
    while sent = 0 && acpiReqRing <> 0 do
        sent <- ringTryWriteWake acpiReqRing m
        if sent = 0 then yield_ ()
    if sent = 0 then -1 else sync (Recv reply) tmoTsc

// Orderly poweroff / reboot (track P): the ACPI service quiesces every
// driver that registered (kind 14), runs _TTS/_PTS/_SST like Linux, then
// writes PM1 / resets (pci.fs acpiPoweroff / acpiReboot). It answers only
// if that failed. With no service, or no answer within 30 s, this falls back
// to the direct pci.fs path. Call from a proc with interrupts on; the panic
// screen (interrupts off) keeps calling acpiPoweroff/acpiReboot directly.
let acpiSvcPower (kind: int) =
    if acpiReqRing <> 0 && acpiSvcUp <> 0 then
        let m = msgAlloc 256
        if m <> 0 then
            ptrWrite32 (msgPayload m) kind
            let r = acpiCallTmo m (30000000 * (if tscPerUs > 0 then tscPerUs else 3000))
            if r > 0 then msgRelease r
let acpiSvcPoweroff () =
    acpiSvcPower 11
    acpiPoweroff ()
let acpiSvcReboot () =
    acpiSvcPower 12
    acpiReboot ()

// ---- driver side of the quiesce protocol --------------------------------------------
// At bind: acpiQuiesceRegister myRing timeoutMs order "name" (order: lower
// quiesced first; 10 display, 20 net, 30 USB, 40 storage, 0 = 50). The driver's proc then
// gets a msg with kind 15 (QUIESCE; +16 target: 5 poweroff, 6 reboot, 3 S3)
// on myRing; it stops its device (DMA, interrupts, queues) and answers with
// acpiQuiesceAck m (same msg back, kind 16). Status 0 = registered.
let acpiQuiesceRegister (ring: int) (timeoutMs: int) (order: int) (name: string) : int =
    if acpiReqRing = 0 then -1
    else
        while acpiSvcUp = 0 && acpiReqRing <> 0 do yield_ ()
        let m = if acpiSvcUp = 0 then 0 else msgAlloc 256
        if m = 0 then -1
        else
            let p = msgPayload m
            ptrWrite32 p 14
            ptrWrite64 (p + 16) ring
            ptrWrite32 (p + 24) timeoutMs
            ptrWrite32 (p + 28) order
            let n = if name.Length < 63 then name.Length else 63
            let mutable i = 0
            while i < n do
                ptrWrite8 (p + 32 + i) (int name.[i])
                i <- i + 1
            ptrWrite8 (p + 32 + n) 0
            acpiCall m |> ignore
            let st = ptrRead32 (p + 4)
            msgRelease m
            st
let acpiQuiesceAck (m: int) =
    let p = msgPayload m
    ptrWrite32 p 16
    let back = ptrRead64 (p + 8)
    if back = 0 || ringTryWriteWake back m = 0 then msgRelease m

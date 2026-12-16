[<AutoOpen>]
module AcpiButtons

// ============================================================================
// Laptop lid and hotkeys: ACPI notifications -> input events (track T).
//
// A proc subscribes to the ACPI service's Notify stream (kind 5 SUBSCRIBE;
// each Notify arrives as a kind 6 msg: +16 value, +24 node path) and turns
// the platform's button notifications into input.fs events on its own input
// device (kind 5, platform buttons), the way Linux's ACPI button, video and
// intel-hid drivers do:
//   PNP0C0D lid       Notify 0x80 -> EVAL <lid>._LID -> SW code 0 (SW_LID),
//                     value 1 closed / 0 open; the initial state at start
//   PNP0C0C / fixed   Notify 0x80 -> KEY 0x0C30 (consumer Power) down + up
//   video output      Notify 0x86 / 0x87 -> KEY 0x0C6F / 0x0C70 (brightness)
//   INT33D5 Intel HID Notify 0xC0 -> EVAL <hid>.HDEM -> key index (intel-hid
//                     keymap: 16 mute, 17 volume up, 18 volume down,
//                     19 / 20 brightness up / down) -> KEY 0x0Cxx down + up
// KEY codes >= 0x100 are 0x0C00 | consumer-page usage (input.fs).  Every
// event is followed by SYN.  A monitor proc subscribed to KEY|SW logs what
// comes out of the input rings as [KEYS] lines.
// No closures cross procs: requests and notifications are ring msgs.
// ============================================================================

let mutable btnDev = 0
let mutable btnNotifies = 0
let mutable btnPosted = 0
let mutable btnScratch = 0       // page: +0 lid path, +256 power button path, +512 intel-hid path
let mutable btnLidState = -1

// NUL-terminated byte strings in raw memory
let bstrLen (p: int) =
    let mutable n = 0
    while n < 250 && ptrRead8 (p + n) <> 0 do
        n <- n + 1
    n

let bstrEq (a: int) (b: int) =
    let la = bstrLen a
    if la = 0 || la <> bstrLen b then 0
    else
        let mutable ok = 1
        let mutable i = 0
        while i < la do
            if ptrRead8 (a + i) <> ptrRead8 (b + i) then ok <- 0
            i <- i + 1
        ok

let bstrCopy (dst: int) (src: int) (max: int) =
    let mutable i = 0
    while i < max - 1 && ptrRead8 (src + i) <> 0 do
        ptrWrite8 (dst + i) (ptrRead8 (src + i))
        i <- i + 1
    ptrWrite8 (dst + i) 0

let bstrPut (p: int) =
    let n = bstrLen p
    let mutable i = 0
    while i < n do
        putc (ptrRead8 (p + i))
        i <- i + 1

// FIND the first present device with this _HID/_CID; its path -> dst (256 bytes)
let btnFind (hid: int[]) (dst: int) =
    ptrWrite8 dst 0
    let m = msgAlloc 256
    if m <> 0 then
        let p = msgPayload m
        ptrWrite32 p 1
        ptrWrite32 (p + 16) 0
        let mutable i = 0
        while i < Array.length hid do
            ptrWrite8 (p + 24 + i) hid.[i]
            i <- i + 1
        ptrWrite8 (p + 24 + i) 0
        acpiCall m |> ignore
        if ptrRead32 (p + 4) = 0 then bstrCopy dst (p + 24) 200
        msgRelease m

// EVAL <path>.<4-char method> with no arguments -> integer, -1 on failure
let btnEvalInt (path: int) (m0: int) (m1: int) (m2: int) (m3: int) =
    let m = msgAlloc 256
    if m = 0 then -1
    else
        let p = msgPayload m
        ptrWrite32 p 2
        ptrWrite32 (p + 16) 0
        let n = bstrLen path
        bstrCopy (p + 40) path 200
        ptrWrite8 (p + 40 + n) 0x2E
        ptrWrite8 (p + 41 + n) m0
        ptrWrite8 (p + 42 + n) m1
        ptrWrite8 (p + 43 + n) m2
        ptrWrite8 (p + 44 + n) m3
        ptrWrite8 (p + 45 + n) 0
        acpiCall m |> ignore
        let v = if ptrRead32 (p + 4) = 0 && ptrRead32 (p + 16) = 1 then ptrRead32 (p + 24) else -1
        msgRelease m
        v

let btnKey (code: int) =
    inputPost INPUT_KEY btnDev code 1
    inputPost INPUT_SYN btnDev 0 0
    inputPost INPUT_KEY btnDev code 0
    inputPost INPUT_SYN btnDev 0 0
    btnPosted <- btnPosted + 1

let btnLid () =
    let v = btnEvalInt btnScratch 0x5F 0x4C 0x49 0x44     // _LID
    if v >= 0 then
        let closed = if v = 0 then 1 else 0
        btnLidState <- closed
        inputPost INPUT_SW btnDev SW_LID closed
        inputPost INPUT_SYN btnDev 0 0
        btnPosted <- btnPosted + 1
    v

// intel-hid keymap index -> consumer code (0 = not a key we map)
let btnHidKey (idx: int) =
    if idx = 16 then 0x0CE2
    elif idx = 17 then 0x0CE9
    elif idx = 18 then 0x0CEA
    elif idx = 19 then 0x0C6F
    elif idx = 20 then 0x0C70
    else 0

let btnLogNotify (path: int) (v: int) (what: int) =
    putS "[KEYS] notify "
    bstrPut path
    putS " 0x"
    putx8 v
    putS " -> "
    if what = 0 then putS "ignored"
    elif what = 1 then putS "lid"
    elif what = 2 then putS "key"
    else putS "unmapped"
    nl ()

let btnNotify (path: int) (v: int) =
    btnNotifies <- btnNotifies + 1
    let isPwr = bstrEq path (btnScratch + 256) = 1 || (ptrRead32 path = 0x50584E4C && ptrRead32 (path + 4) = 0x4E425257)  // "LNXPWRBN"
    if v = 0x80 && bstrLen btnScratch > 0 && bstrEq path btnScratch = 1 then
        btnLid () |> ignore
        btnLogNotify path v 1
    elif v = 0x80 && isPwr then
        btnKey 0x0C30
        btnLogNotify path v 2
    elif v = 0x86 then
        btnKey 0x0C6F
        btnLogNotify path v 2
    elif v = 0x87 then
        btnKey 0x0C70
        btnLogNotify path v 2
    elif v = 0xC0 && bstrLen (btnScratch + 512) > 0 && bstrEq path (btnScratch + 512) = 1 then
        let idx = btnEvalInt (btnScratch + 512) 0x48 0x44 0x45 0x4D   // HDEM
        let code = btnHidKey idx
        if code <> 0 then
            btnKey code
            btnLogNotify path v 2
        else btnLogNotify path v 3
    else btnLogNotify path v 0

let pnp0c0d : int[] = [| 0x50; 0x4E; 0x50; 0x30; 0x43; 0x30; 0x44 |]
let pnp0c0c : int[] = [| 0x50; 0x4E; 0x50; 0x30; 0x43; 0x30; 0x43 |]
let int33d5 : int[] = [| 0x49; 0x4E; 0x54; 0x33; 0x33; 0x44; 0x35 |]

let btnProc (ring: int) =
    // wait for the ACPI service (it may be absent: then there is nothing to do)
    let mutable w = 0
    while acpiSvcUp = 0 && acpiReqRing <> 0 && w < 3000 do
        let _ = sync Never (10 * 1000 * (if tscPerUs > 0 then tscPerUs else 1000))
        w <- w + 1
    if acpiSvcUp = 0 || acpiReqRing = 0 then putS "[KEYS] no ACPI service: lid/hotkeys off\n"
    else
        btnScratch <- pageAllocContiguous 1
        memzero btnScratch 4096
        let m = msgAlloc 256
        if m <> 0 then
            ptrWrite32 (msgPayload m) 5
            ptrWrite64 (msgPayload m + 24) ring
            acpiCall m |> ignore
            msgRelease m
        btnFind pnp0c0d btnScratch
        btnFind pnp0c0c (btnScratch + 256)
        btnFind int33d5 (btnScratch + 512)
        btnDev <- inputDevRegister 5 0 0 0 0 0
        putS "[KEYS] platform buttons: input device "
        putd btnDev
        putS " lid="
        bstrPut btnScratch
        putS " power="
        bstrPut (btnScratch + 256)
        putS " intel-hid="
        bstrPut (btnScratch + 512)
        nl ()
        if bstrLen btnScratch > 0 then
            let v = btnLid ()
            putS "[KEYS] lid initial _LID="
            putd v
            nl ()
        while true do
            let r = sync (Recv ring) 0
            if r > 0 then
                let p = msgPayload r
                if ptrRead32 p = 6 then btnNotify (p + 24) (ptrRead32 (p + 16))
                msgRelease r

// --- monitor: KEY codes >= 0x100 and SW events out of an input ring ---------
let btnMonProc (ring: int) =
    let ev : int[] = Array.zeroCreate 3
    while true do
        if inputRead ring ev 0 = 1 then
            let w0 = ev.[0]
            let k = inputKind w0
            if k = INPUT_SW || (k = INPUT_KEY && inputCode w0 >= 0x100) then
                putS "[KEYS] input dev="
                putd (inputDev w0)
                if k = INPUT_SW then putS " SW code=" else putS " KEY code=0x"
                if k = INPUT_SW then putd (inputCode w0) else putx16 (inputCode w0)
                putS " value="
                putd ev.[1]
                nl ()

let btnStart () =
    let ring = ringCreate 32
    let mon = inputSubscribe ((1 <<< INPUT_KEY) ||| (1 <<< INPUT_SW))
    let p = spawnWith 0 0 50 (fun () -> btnProc ring)
    let q = spawnWith 0 0 50 (fun () -> btnMonProc mon)
    putS "[KEYS] lid/hotkey pid="
    putd p
    putS " monitor pid="
    putd q
    nl ()

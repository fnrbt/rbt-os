[<AutoOpen>]
module Gpu

// ============================================================================
// Virtio-GPU driver
// ============================================================================

let mutable vgpuCommon = 0
let mutable vgpuNotify = 0
let mutable vgpuNotifyMul = 0
let mutable vgpuQI = 4
let mutable vgpuCmdBuf = 0
let mutable vgpuFbAddr = 0
let mutable vgpuFbW = 0
let mutable vgpuFbH = 0
let mutable vgpuFound = 0
let mutable vgpuBus = 0
let mutable vgpuDev = 0
let mutable vgpuFunc = 0

let vgpuFind () =
    let mutable dev = 0
    while dev < 32 && vgpuFound = 0 do
        let mutable func = 0
        while func < 8 && vgpuFound = 0 do
            let id = pciRead32 0 dev func 0x00
            let vid = id &&& 0xFFFF
            let did = (id >>> 16) &&& 0xFFFF
            if vid = 0x1AF4 && did = 0x1050 then
                vgpuBus <- 0
                vgpuDev <- dev
                vgpuFunc <- func
                vgpuFound <- 1
            func <- func + 1
        dev <- dev + 1

let vgpuWriteHdr (buf: int) (cmdType: int) =
    ptrWrite32 buf cmdType
    ptrWrite32 (buf + 4) 0
    ptrWrite64 (buf + 8) 0
    ptrWrite32 (buf + 16) 0
    ptrWrite32 (buf + 20) 0

let vgpuCmd (reqLen: int) (respLen: int) =
    let qi = vgpuQI
    let reqAddr = vgpuCmdBuf
    let respAddr = vgpuCmdBuf + 512
    let mutable zi = 0
    while zi < respLen do
        ptrWrite8 (respAddr + zi) 0
        zi <- zi + 1
    let d0 = vqAllocDescQ qi
    let d1 = vqAllocDescQ qi
    if d0 < 0 || d1 < 0 then 0
    else
        vqSetDescChain qi d0 reqAddr reqLen 0 d1
        vqSetDesc qi d1 respAddr respLen 2
        vqPushAvail qi d0
        vqNotifyModern vgpuCommon vgpuNotify vgpuNotifyMul 0
        let mutable done_ = 0
        let mutable timeout = 1000000
        while done_ = 0 && timeout > 0 do
            let ud = vqPollUsed qi
            if ud >= 0 then done_ <- 1
            else
                timeout <- timeout - 1
                cpuPause ()
        vqFreeDescQ qi d1
        vqFreeDescQ qi d0
        if done_ = 1 then ptrRead32 respAddr
        else 0

let vgpuInit () =
    if vgpuFound = 0 then ()
    else
    pciEnableBusMaster vgpuBus vgpuDev vgpuFunc
    vgpuCommon <- virtioPciFindCfg vgpuBus vgpuDev vgpuFunc 1
    vgpuNotify <- virtioPciFindCfg vgpuBus vgpuDev vgpuFunc 2
    vgpuNotifyMul <- virtioNotifyMul vgpuBus vgpuDev vgpuFunc
    if vgpuCommon = 0 || vgpuNotify = 0 then
        putS "[GPU] No caps\n"
    else

    putS "[GPU] common="
    putx32 vgpuCommon
    putS " notify="
    putx32 vgpuNotify
    putS " mul="
    putd vgpuNotifyMul
    nl ()

    virtioModernInit vgpuCommon
    let qSize = vqInitQueueModern vgpuQI vgpuCommon 0
    putS "[GPU] Q="
    putd qSize
    nl ()

    vgpuCmdBuf <- pageAlloc ()
    if vgpuCmdBuf = 0 then ()
    else
    memzero vgpuCmdBuf 4096

    // GET_DISPLAY_INFO
    vgpuWriteHdr vgpuCmdBuf 0x0100
    let r1 = vgpuCmd 24 408
    let resp = vgpuCmdBuf + 512
    let dispW = ptrRead32 (resp + 24 + 8)
    let dispH = ptrRead32 (resp + 24 + 12)
    let dispEn = ptrRead32 (resp + 24 + 16)
    if dispW = 0 || dispH = 0 then
        vgpuFbW <- 1024
        vgpuFbH <- 768
    else
        vgpuFbW <- dispW
        vgpuFbH <- dispH
    putS "[GPU] Disp "
    putd vgpuFbW; putc 120; putd vgpuFbH
    putS " en="
    putd dispEn; nl ()

    // RESOURCE_CREATE_2D
    let cmd2 = vgpuCmdBuf
    vgpuWriteHdr cmd2 0x0101
    ptrWrite32 (cmd2 + 24) 1       // resource_id
    ptrWrite32 (cmd2 + 28) 1       // format B8G8R8A8_UNORM
    ptrWrite32 (cmd2 + 32) vgpuFbW
    ptrWrite32 (cmd2 + 36) vgpuFbH
    let r2 = vgpuCmd 40 24
    putS "[GPU] Cr2D="
    putx32 r2; nl ()

    // Allocate framebuffer
    let fbBytes = vgpuFbW * vgpuFbH * 4
    let fbPages = (fbBytes + 4095) / 4096
    vgpuFbAddr <- pageAllocContiguous fbPages
    if vgpuFbAddr = 0 then ()
    else
    memzero vgpuFbAddr (fbPages * 4096)

    // RESOURCE_ATTACH_BACKING
    let cmd3 = vgpuCmdBuf
    vgpuWriteHdr cmd3 0x0106
    ptrWrite32 (cmd3 + 24) 1           // resource_id
    ptrWrite32 (cmd3 + 28) 1           // nr_entries
    ptrWrite64 (cmd3 + 32) vgpuFbAddr
    ptrWrite32 (cmd3 + 40) fbBytes
    ptrWrite32 (cmd3 + 44) 0
    let r3 = vgpuCmd 48 24
    putS "[GPU] Att="
    putx32 r3; nl ()

    // SET_SCANOUT
    let cmd4 = vgpuCmdBuf
    vgpuWriteHdr cmd4 0x0103
    ptrWrite32 (cmd4 + 24) 0           // rect.x
    ptrWrite32 (cmd4 + 28) 0           // rect.y
    ptrWrite32 (cmd4 + 32) vgpuFbW
    ptrWrite32 (cmd4 + 36) vgpuFbH
    ptrWrite32 (cmd4 + 40) 0           // scanout_id
    ptrWrite32 (cmd4 + 44) 1           // resource_id
    let r4 = vgpuCmd 48 24
    putS "[GPU] Scan="
    putx32 r4; nl ()

    // Draw test bars
    let w = vgpuFbW
    let h = vgpuFbH
    let barW = w / 8
    let colors = [| 0x00FF0000; 0x0000FF00; 0x000000FF; 0x00FFFF00;
                    0x0000FFFF; 0x00FF00FF; 0x00FFFFFF; 0x00808080 |]
    let mutable y = 0
    while y < h do
        let mutable x = 0
        while x < w do
            let barIdx = x / barW
            let ci = if barIdx < 8 then barIdx else 7
            ptrWrite32 (vgpuFbAddr + (y * w + x) * 4) colors.[ci]
            x <- x + 1
        y <- y + 1

    // TRANSFER_TO_HOST_2D
    let cmd6 = vgpuCmdBuf
    vgpuWriteHdr cmd6 0x0105
    ptrWrite32 (cmd6 + 24) 0
    ptrWrite32 (cmd6 + 28) 0
    ptrWrite32 (cmd6 + 32) vgpuFbW
    ptrWrite32 (cmd6 + 36) vgpuFbH
    ptrWrite64 (cmd6 + 40) 0           // offset
    ptrWrite32 (cmd6 + 48) 1           // resource_id
    ptrWrite32 (cmd6 + 52) 0
    let r6 = vgpuCmd 56 24
    putS "[GPU] Xfr="
    putx32 r6; nl ()

    // RESOURCE_FLUSH
    let cmd7 = vgpuCmdBuf
    vgpuWriteHdr cmd7 0x0104
    ptrWrite32 (cmd7 + 24) 0
    ptrWrite32 (cmd7 + 28) 0
    ptrWrite32 (cmd7 + 32) vgpuFbW
    ptrWrite32 (cmd7 + 36) vgpuFbH
    ptrWrite32 (cmd7 + 40) 1           // resource_id
    ptrWrite32 (cmd7 + 44) 0
    let r7 = vgpuCmd 48 24
    putS "[GPU] Fls="
    putx32 r7; nl ()


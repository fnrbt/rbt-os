[<AutoOpen>]
module RecDesktop

// ============================================================================
// Desktop recording demo (track E, showcase tree only): fw_cfg
// opt/fsc/recdesk = "1" full scanout in NV12, "2" half size (2:1 box, BGRA);
// optional ",<seconds>" (default 15) and ",<fps>" (default 10).
// The recorder proc connects to the compositor itself (gpuConnect: a normal
// client), asks CompCaptureStart, and writes screen.h264 + screen.mp4 as a
// record stream on COM2 (0x2F8; QEMU -serial file / chardev), since the
// demo machine has no disk.  Encoder: the SW encoder proc (encSwProc), over
// the encoder protocol.
// ============================================================================

let recDeskNum (key: int) =
    // reads "<mode>[,<secs>[,<fps>]]"; returns mode | secs << 8 | fps << 16
    fwcfgSel key
    let mode = fwcfgByte () - 48
    let mutable secs = 0
    let mutable fps = 0
    let mutable field = 0
    let mutable i = 0
    let mutable go = 1
    while go = 1 && i < 16 do
        let c = fwcfgByte ()
        if c = 44 then field <- field + 1
        elif c >= 48 && c <= 57 then
            if field = 1 then secs <- secs * 10 + c - 48 else fps <- fps * 10 + c - 48
        else go <- 0
        i <- i + 1
    let s2 = if secs < 1 then 15 else secs
    let f2 = if fps < 1 then 10 else fps
    mode ||| (s2 <<< 8) ||| (f2 <<< 16)

// GPU_GET_INFO on the client connection: scanout width | height << 32
let recDeskInfo (req: int) (resp: int) =
    let m = msgAlloc 32
    if m <= 0 then 0
    else
        msgWriteI32 m 0 GPU_GET_INFO
        if ringTryWriteWake req m <> 1 then
            msgRelease m
            0
        else
            let r = sync (Recv resp) 0
            let v = if msgReadI32 r 0 = 1 then msgReadI32 r 4 ||| (msgReadI32 r 8 <<< 32) else 0
            msgRelease r
            v

let recDeskProc (cfg: int) =
    let conn = gpuConnect ()
    if conn.Cid < 0 then putS "[REC] desktop: compositor connect failed\n"
    else
        let info = recDeskInfo conn.Req conn.Resp
        let gw = info &&& ((1 <<< 32) - 1)
        let gh = info >>> 32
        let half = ptrRead64 (cfg + RC_W)       // launcher: 2 = half size, else full
        ptrWrite64 (cfg + RC_W) (if half = 2 then gw / 2 else gw)
        ptrWrite64 (cfg + RC_H) (if half = 2 then gh / 2 else gh)
        putS "[REC] desktop: scanout "
        putd gw
        putc 120
        putd gh
        nl ()
        ptrWrite64 (cfg + RC_COMPREQ) conn.Req
        ptrWrite64 (cfg + RC_COMPRESP) conn.Resp
        ptrWrite64 (cfg + RC_COMPEV) conn.Evt
        ptrWrite64 (cfg + RC_COMPMODE) 1
        recorderProc cfg
    // keep the connection (its lease) alive until the recording is done
    putS "[REC] desktop: client cid="
    putd conn.Cid
    nl ()

let recDeskBoot () =
    let key = fwcfgFind "opt/fsc/recdesk"
    if key <> 0 then
        let v = recDeskNum key
        let mode = v &&& 15
        let pref = (v >>> 4) &&& 15
        let secs = (v >>> 8) &&& 255
        let fps = (v >>> 16) &&& 255
        let encConn = ringCreate 16
        let encPid = spawn (fun () -> encSwProc encConn)
        let cfg = pageAlloc ()
        memzero cfg 4096
        ptrWrite64 (cfg + RC_NENC) 1
        ptrWrite64 (cfg + RC_ENC0) encConn
        // stock QEMU with the qemuenc ivshmem region: the paravirtual encoder
        let qbar = encQemuFind ()
        if qbar <> 0 then
            let qConn = ringCreate 16
            let qNap = ringCreate 2
            let qPid = spawn (fun () -> encQemuProc qConn qbar qNap)
            ptrWrite64 (cfg + RC_NENC) 2
            ptrWrite64 (cfg + RC_ENC0 + 8) qConn
            putS "[REC] qemu encoder pid="
            putd qPid
            nl ()
        ptrWrite64 (cfg + RC_RCMODE) ENC_RC_CQP
        ptrWrite64 (cfg + RC_PREF) pref
        ptrWrite64 (cfg + RC_SINK) 0x2F8
        ptrWrite64 (cfg + RC_FPS) fps
        ptrWrite64 (cfg + RC_FRAMES) (secs * fps)
        // size: the recorder proc asks the compositor (GPU_GET_INFO)
        ptrWrite64 (cfg + RC_W) mode
        let infmt = if mode = 1 then REC_FMT_NV12 else 0
        ptrWrite64 (cfg + RC_INFMT) infmt
        putS "[REC] desktop mode="
        putd mode
        putS " infmt="
        putd infmt
        nl ()
        let recPid = spawn (fun () -> recDeskProc cfg)
        putS "[REC] desktop recording: enc="
        putd encPid
        putS " rec="
        putd recPid
        putS " secs="
        putd secs
        putS " fps="
        putd fps
        nl ()

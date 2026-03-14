[<AutoOpen>]
module GpuDrv

// ============================================================================
// GPU abstraction layer — dispatch table + IPC protocol + detection
// ============================================================================

// --- IPC opcodes ---
let GPU_GET_INFO     = 1
let GPU_SET_MODE     = 2
let GPU_FILL_RECT    = 3
let GPU_BLIT         = 4
let GPU_FLIP         = 5
let GPU_ALLOC_BUF    = 6
let GPU_FREE_BUF     = 7
let GPU_FLUSH        = 8
let GPU_SUBMIT_BATCH = 9
let GPU_WAIT_FENCE   = 10
let GPU_MAP_BO       = 11

// --- GPU info (filled by backend init or GOP) ---
let mutable gpuFbAddr   = 0
let mutable gpuFbWidth  = 0
let mutable gpuFbHeight = 0
let mutable gpuFbStride = 0
let mutable gpuFbBpp    = 32
let mutable gpuReady    = 0

// --- Closure dispatch table ---
// Backends set these at init time. Default = software fallback.

let mutable gpuDoInit    : unit -> int = fun () -> 0
let mutable gpuDoSetMode : int -> int -> int -> int = fun _ _ _ -> 0
let mutable gpuDoFlip    : int -> int = fun _ -> 0
let mutable gpuDoFlush   : int -> int -> int -> int -> int = fun _ _ _ _ -> 0

// Software fill: write pixels directly to framebuffer
let swFillRect (x: int) (y: int) (w: int) (h: int) (color: int) : int =
    if gpuFbAddr = 0 then 0
    else
    let stride = gpuFbStride
    let mutable py = 0
    while py < h do
        let mutable px = 0
        let rowBase = gpuFbAddr + (y + py) * stride
        while px < w do
            ptrWrite32 (rowBase + (x + px) * 4) color
            px <- px + 1
        py <- py + 1
    1

// Software blit: copy rectangle between framebuffers
let swBlit (srcFb: int) (srcX: int) (srcY: int) (dstX: int) (dstY: int) (w: int) (h: int) (srcStride: int) : int =
    if gpuFbAddr = 0 then 0
    else
    let dstStride = gpuFbStride
    let mutable py = 0
    while py < h do
        let srcRow = srcFb + (srcY + py) * srcStride
        let dstRow = gpuFbAddr + (dstY + py) * dstStride
        let mutable px = 0
        while px < w do
            let pixel = ptrRead32 (srcRow + (srcX + px) * 4)
            ptrWrite32 (dstRow + (dstX + px) * 4) pixel
            px <- px + 1
        py <- py + 1
    1

let mutable gpuDoFillRect : int -> int -> int -> int -> int -> int = fun x y w h c -> swFillRect x y w h c
let mutable gpuDoBlit     : int -> int -> int -> int -> int -> int -> int -> int -> int = fun sf sx sy dx dy w h ss -> swBlit sf sx sy dx dy w h ss

// --- GOP info reader ---
// UEFI stub stores GOP info at physical 0x1000 if signature 0x474F5021 present
let gopSignatureAddr = 0x1020

let gopReadInfo () =
    let gopSig = ptrRead32 gopSignatureAddr
    if gopSig = 0x474F5021 then
        gpuFbAddr   <- ptrRead64 0x1000
        let fbSize  = ptrRead64 0x1008
        gpuFbWidth  <- ptrRead32 0x1010
        gpuFbHeight <- ptrRead32 0x1014
        gpuFbStride <- (ptrRead32 0x1018) * 4  // pixelsPerScanLine * 4 bytes
        gpuFbBpp    <- 32
        putS "[GPU] GOP fb="
        putx32 gpuFbAddr
        putS " "
        putd gpuFbWidth
        putc 120
        putd gpuFbHeight
        nl ()
        1
    else 0

// --- GPU detection via PCI class 03h ---
// Scans PCI bus, picks best available GPU, binds backend.
// Priority: Intel Gen12 > Intel Gen9 > AMD RDNA > Virtio-GPU > BGA

let mutable gpuPciBus  = 0
let mutable gpuPciDev  = 0
let mutable gpuPciFunc = 0
let mutable gpuPciVid  = 0
let mutable gpuPciDid  = 0
let mutable gpuPciBar0 = 0
let mutable gpuBackend = 0  // 0=none, 1=virtio, 2=intel, 3=amd, 4=bga

// Backend bind functions — set by gpu_virtio.fs, gpu_intel.fs, gpu_amd.fs
let mutable gpuBindVirtio : unit -> unit = fun () -> ()
let mutable gpuBindIntel  : unit -> unit = fun () -> ()
let mutable gpuBindAmd    : unit -> unit = fun () -> ()
let mutable gpuBindSw     : unit -> unit = fun () -> ()

let gpuDetect () =
    // Scan for display controllers (PCI class 03h)
    let mutable dev = 0
    let mutable found = 0
    while dev < 32 do
        let mutable func = 0
        let mutable skipRest = 0
        while func < 8 && skipRest = 0 do
            let id = pciRead32 0 dev func 0x00
            let vid = id &&& 0xFFFF
            let did = (id >>> 16) &&& 0xFFFF
            if vid <> 0xFFFF then
                let classCode = pciRead32 0 dev func 0x08
                let baseClass = (classCode >>> 24) &&& 0xFF
                if baseClass = 0x03 then
                    let priority =
                        if vid = 0x8086 then 10       // Intel
                        elif vid = 0x1002 then 8      // AMD
                        elif vid = 0x1AF4 && did = 0x1050 then 5  // Virtio-GPU
                        elif vid = 0x1234 && did = 0x1111 then 2  // BGA
                        else 1
                    if priority > found then
                        found <- priority
                        gpuPciBus  <- 0
                        gpuPciDev  <- dev
                        gpuPciFunc <- func
                        gpuPciVid  <- vid
                        gpuPciDid  <- did
                        let bar0raw = pciRead32 0 dev func 0x10
                        gpuPciBar0 <- bar0raw &&& ~~~0xF
                if func = 0 then
                    let hdr = pciRead32 0 dev 0 0x0C
                    if (hdr >>> 16) &&& 0x80 = 0 then skipRest <- 1
            else
                if func = 0 then skipRest <- 1
            func <- func + 1
        dev <- dev + 1

    // Bind backend
    if found >= 10 then
        gpuBackend <- 2
        putS "[GPU] Intel "
        putx16 gpuPciDid
        putS " bar0="
        putx32 gpuPciBar0
        nl ()
        gpuBindIntel ()
    elif found >= 8 then
        gpuBackend <- 3
        putS "[GPU] AMD "
        putx16 gpuPciDid
        putS " bar0="
        putx32 gpuPciBar0
        nl ()
        gpuBindAmd ()
    elif found >= 5 then
        gpuBackend <- 1
        putS "[GPU] Virtio "
        putx16 gpuPciDid
        nl ()
        gpuBindVirtio ()
    elif found >= 2 then
        gpuBackend <- 4
        putS "[GPU] BGA bar0="
        putx32 gpuPciBar0
        nl ()
        gpuBindSw ()
    else
        putS "[GPU] No display controller\n"

// --- GPU driver process (IPC server) ---
let gpuProc (reqRing: int) (respRing: int) =
    putS "[GPU-P] started\n"

    let mutable running = 1
    while running = 1 do
        let msg = sync (Recv reqRing) 0
        if msg > 0 then
            let op = msgReadI32 msg 0
            let resp = msgAlloc 32
            if resp > 0 then
                if op = GPU_GET_INFO then
                    msgWriteI32 resp 0 1  // status OK
                    msgWriteI32 resp 4 gpuFbWidth
                    msgWriteI32 resp 8 gpuFbHeight
                    msgWriteI32 resp 12 gpuFbStride
                    msgWriteI32 resp 16 gpuFbAddr
                    msgWriteI32 resp 20 gpuBackend
                elif op = GPU_SET_MODE then
                    let w = msgReadI32 msg 4
                    let h = msgReadI32 msg 8
                    let bpp = msgReadI32 msg 12
                    let rc = gpuDoSetMode w h bpp
                    msgWriteI32 resp 0 rc
                elif op = GPU_FILL_RECT then
                    let x = msgReadI32 msg 4
                    let y = msgReadI32 msg 8
                    let w = msgReadI32 msg 12
                    let h = msgReadI32 msg 16
                    let c = msgReadI32 msg 20
                    let rc = gpuDoFillRect x y w h c
                    msgWriteI32 resp 0 rc
                elif op = GPU_FLIP then
                    let buf = msgReadI32 msg 4
                    let rc = gpuDoFlip buf
                    msgWriteI32 resp 0 rc
                elif op = GPU_FLUSH then
                    let x = msgReadI32 msg 4
                    let y = msgReadI32 msg 8
                    let w = msgReadI32 msg 12
                    let h = msgReadI32 msg 16
                    let rc = gpuDoFlush x y w h
                    msgWriteI32 resp 0 rc
                elif op = GPU_BLIT then
                    let sf = msgReadI32 msg 4
                    let sx = msgReadI32 msg 8
                    let sy = msgReadI32 msg 12
                    let dx = msgReadI32 msg 16
                    let dy = msgReadI32 msg 20
                    let w  = msgReadI32 msg 24
                    let h  = msgReadI32 msg 28
                    let ss = if msgReadI32 msg 32 > 0 then msgReadI32 msg 32 else gpuFbStride
                    let rc = gpuDoBlit sf sx sy dx dy w h ss
                    msgWriteI32 resp 0 rc
                else
                    msgWriteI32 resp 0 0  // unknown op
                msgRelease msg
                let _ = ringTryWriteWake respRing resp
                ()
            else
                msgRelease msg

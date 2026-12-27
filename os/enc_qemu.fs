[<AutoOpen>]
module EncQemu

// ============================================================================
// Paravirtual QEMU->FFmpeg encoder backend (track E, ENC_BACKEND_QEMU = 4).
// Shared ivshmem-doorbell BAR2 carrying magic "FSCQENC1" (write-back via
// barMapMem) with host daemon harness/rec/qemuenc.py running ffmpeg/libx264.
// Region layout (little-endian):
//   0 magic "FSCQENC1"  8 version  12 header bytes  16 region bytes
//   24 frame slots  28 slot bytes  32 frames offset  40 AU offset  48 AU bytes
//   64 host state (1 up, 2 session ready, 3 session closed)  68 host error
//   72 host session  76 host doorbell peer ID + 1 (zero = no notifications)
//   128 os state (1 open, 2 closing)  132 session  136 w  140 h  144 stride
//   148 fmt  152 fpsN  156 fpsD  160 rc (0=CQP)  164 qp  168 kbps  172 maxk
//   176 gop  180 profile (1=baseline, 2=main, 4=high)
//   256 F_HEAD  264 F_TAIL  320 A_HEAD  328 A_TAIL   (u64 counters)
//   slot: seq u64, pts u64, flags u32, len u32 (64-byte header) + pixels
//   AU record: len u32 (-1 = wrap to 0), type u32, seq u64, pts u64,
//   qp u32, pad u32 (32-byte header) + data padded to 8
// ============================================================================

let private qeMagic = 0x31434E4551435346L // "FSCQENC1" little-endian
let mutable private qeIrq = 0<irqwait>
let mutable private qeDoorbell = mmioOf 0L
let mutable private qePeer = 0
let private qeOpenWaitUs = 10000000L<us>
let private qeSubmitWaitUs = 20000L<us>

[<Struct; RawOverlay>]
type private QeSession =
    { mutable Bar: KPtr
      mutable W: int
      mutable H: int
      mutable Fmt: int
      mutable Seq: int
      mutable Done: int
      mutable Bytes: int
      mutable Session: int }

// Host vector 0: commands and frame submissions. Vector 1 wakes the
// independent FFmpeg output thread when the guest frees AU ring space.
let private qeNotify vector =
    Raw.mfence ()
    regWr32 qeDoorbell 12<regoff> ((qePeer <<< 16) ||| vector)

let qeWake () = WaitIrq qeIrq

// Never bind a plain shared region: it has no completion notification.
let encQemuFind () : KPtr =
    let mutable found = kptrNull
    let mutable i = 0
    while i < pciCount () && kIsNull found do
        if pciVendorOf i = 0x1AF4 && pciDeviceOf i = 0x1110 then
            let bdf = pciEntBdf i
            pciEnable bdf true false false
            let bar = pciBarOf bdf 2
            if barIsMem bar && barBytes bar >= 4096L<bytes> then
                let mapped = barMapMem bar
                if not (kIsNull mapped) && kRd64 mapped 0<bytes> = qeMagic then
                    let regSize = kRd64 mapped 16<bytes>
                    if regSize >= 4096L && regSize <= int64 (barBytes bar) then
                        let peer = kRd32 mapped 76<bytes> - 1
                        let bell = pciBarOf bdf 0
                        if peer < 0 || peer >= 65535 || msixCount bdf < 2 || not (barIsMem bell) ||
                           barBytes bell < 16L<bytes> then
                            putS "[ENC] FSCQENC1 requires ivshmem-doorbell with two vectors\n"
                        else
                            let regs = barMap bell
                            if regs <> mmioOf 0L && regRd32 regs 8<regoff> <> peer && msixOn bdf then
                                pciIntxDisable bdf
                                qeDoorbell <- regs
                                qePeer <- peer
                                qeIrq <- irqWaitAlloc ()
                                msixSetVector bdf 0 (irqWaitVector qeIrq) (rtLapicId ())
                                found <- mapped
        i <- i + 1
    found

let private qeCopyBufOut (buf: int) (off0: int) (dst: KPtr) (n: int) =
    let mutable copied = 0
    while copied < n do
        let at = off0 + copied
        let count = min (n - copied) (bufSpan buf at)
        kCopy (kAdd dst (copied * 1<bytes>)) (bufAtPtr buf at count) (count * 1<bytes>)
        copied <- copied + count

let private qeCopyBufIn (buf: int) (src: KPtr) (n: int) =
    let mutable copied = 0
    while copied < n do
        let count = min (n - copied) (bufSpan buf copied)
        kCopy (bufAtPtr buf copied count) (kAdd src (copied * 1<bytes>)) (count * 1<bytes>)
        copied <- copied + count

let qeOpen (st: KPtr) (bar: KPtr) (w: int) (h: int) (fmt: int) (fpsN: int) (fpsD: int) (qp: int) (gop: int) : int =
    if kIsNull bar || kRd32 bar 64<bytes> = 0 then -2
    else
        let fbytes = if fmt = ENC_FMT_NV12 then w * h * 3 / 2 else w * h * 4
        if fbytes > kRd32 bar 28<bytes> - 64 then -2
        else
            kWr32 bar 136<bytes> w
            kWr32 bar 140<bytes> h
            kWr32 bar 144<bytes> (if fmt = ENC_FMT_NV12 then w else w * 4)
            kWr32 bar 148<bytes> fmt
            kWr32 bar 152<bytes> (if fpsN > 0 then fpsN else 30)
            kWr32 bar 156<bytes> (if fpsD > 0 then fpsD else 1)
            kWr32 bar 160<bytes> 0 // RC_CQP
            kWr32 bar 164<bytes> qp
            kWr32 bar 168<bytes> 0
            kWr32 bar 172<bytes> 0
            kWr32 bar 176<bytes> gop
            kWr32 bar 180<bytes> 4 // High profile
            kWr64 bar 256<bytes> 0L
            kWr64 bar 264<bytes> 0L
            kWr64 bar 328<bytes> (kRd64 bar 320<bytes>)
            let sess = kRd32 bar 132<bytes> + 1
            kWr32 bar 132<bytes> sess
            Raw.mfence ()
            kWr32 bar 128<bytes> 1
            qeNotify 0
            let until = deadlineInUs qeOpenWaitUs
            let mutable hostState = kRd32 bar 64<bytes>
            while (hostState <> 2 || kRd32 bar 72<bytes> <> sess) && hostState <> 0 && not (deadlinePassed until) do
                syncUntil (qeWake ()) until |> ignore
                hostState <- kRd32 bar 64<bytes>
            if hostState <> 2 || kRd32 bar 72<bytes> <> sess then
                kWr32 bar 128<bytes> 0
                qeNotify 0
                putS "[ENC] qemu: host daemon did not open session\n"
                -2
            else
                let mutable q = kStruct<QeSession> st
                q.Bar <- bar
                q.W <- w
                q.H <- h
                q.Fmt <- fmt
                q.Seq <- 0
                q.Done <- 0
                q.Bytes <- 0
                q.Session <- sess
                0

let qeSubmit (st: KPtr) (buf: int) (stride: int) (pts: int64) (flags: int) : bool =
    let mutable q = kStruct<QeSession> st
    let bar = q.Bar
    let slots = int64 (kRd32 bar 24<bytes>)
    let slotBytes = int64 (kRd32 bar 28<bytes>)
    let foff = kRd64 bar 32<bytes>
    let until = deadlineInUs qeSubmitWaitUs
    let head = kRd64 bar 256<bytes>
    while head - kRd64 bar 264<bytes> >= slots && not (deadlinePassed until) do
        syncUntil (qeWake ()) until |> ignore
    if slots <= 0L || head - kRd64 bar 264<bytes> >= slots then false
    else
        let slotOff = int (foff + (head % slots) * slotBytes)
        let dst = kAdd bar (slotOff * 1<bytes>)
        let rowBytes = if q.Fmt = ENC_FMT_NV12 then q.W else q.W * 4
        let rows = if q.Fmt = ENC_FMT_NV12 then q.H * 3 / 2 else q.H
        let pxDst = kAdd dst 64<bytes>
        if bufIsContig buf = 1 then
            kCopyRows pxDst (rowBytes * 1<bytes>) (bufAddrPtr buf) (stride * 1<bytes>) (rowBytes * 1<bytes>) rows
        else
            for y = 0 to rows - 1 do
                qeCopyBufOut buf (y * stride) (kAdd pxDst ((y * rowBytes) * 1<bytes>)) rowBytes
        kWr64 dst 0<bytes> (int64 q.Seq)
        kWr64 dst 8<bytes> pts
        kWr32 dst 16<bytes> flags
        kWr32 dst 20<bytes> (rowBytes * rows)
        Raw.mfence ()
        kWr64 bar 256<bytes> (head + 1L)
        qeNotify 0
        q.Seq <- q.Seq + 1
        true

let qeOutputReady (st: KPtr) =
    let q = kStruct<QeSession> st
    kRd64 q.Bar 328<bytes> < kRd64 q.Bar 320<bytes>

let qeNextAu (st: KPtr) : struct (int * int * int * int64 * int) =
    let mutable q = kStruct<QeSession> st
    let bar = q.Bar
    let auOff = kRd64 bar 40<bytes>
    let auSize = kRd64 bar 48<bytes>
    let mutable result = struct (0, 0, 0, 0L, 0)
    let mutable scanning = auSize > 0L
    while scanning && kRd64 bar 328<bytes> < kRd64 bar 320<bytes> do
        let tail = kRd64 bar 328<bytes>
        let pos = tail % auSize
        let p = kAdd bar (int (auOff + pos) * 1<bytes>)
        let len = kRd32 p 0<bytes>
        if len = -1 then
            kWr64 bar 328<bytes> (tail + (auSize - pos))
            qeNotify 1
        else
            scanning <- false
            if len >= 0 then
                let typ = kRd32 p 4<bytes>
                let pts = kRd64 p 16<bytes>
                let ob = bufAlloc (max 1 len)
                if ob <> 0 then
                    if len > 0 then qeCopyBufIn ob (kAdd p 32<bytes>) len
                    bufSetLen ob len
                    q.Bytes <- q.Bytes + len
                // Return the credit even on allocation failure; the client
                // receives an explicit failed frame instead of hanging.
                Raw.mfence ()
                kWr64 bar 328<bytes> (tail + 32L + int64 (((len + 7) / 8) * 8))
                qeNotify 1
                let seq = q.Done
                q.Done <- seq + 1
                result <- struct (ob, (if ob = 0 then -1 else len), typ, pts, seq)
    result

let qeCloseStart (st: KPtr) =
    let q = kStruct<QeSession> st
    Raw.mfence ()
    kWr32 q.Bar 128<bytes> 2
    qeNotify 0

let qeCloseReady (st: KPtr) : bool =
    let q = kStruct<QeSession> st
    let stv = kRd32 q.Bar 64<bytes>
    stv = 3 || stv = 0

let qeCloseFinish (st: KPtr) =
    let q = kStruct<QeSession> st
    if not (kIsNull q.Bar) then
        kWr32 q.Bar 128<bytes> 0
        qeNotify 0
        qeNotify 1

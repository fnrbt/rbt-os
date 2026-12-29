[<AutoOpen>]
module HvFb

// Guest-only aperture in the 32-bit MMIO hole: above the largest supported
// RAM size and below EDU, virtio-mmio and the platform interrupt controllers.
let HV_FB_GPA = 0xC0000000L
let private backingSlot = 0x2BE0<bytes>
let private modeSlot = 0x2BE8<bytes>
let private writableSlot = 0x2BEC<bytes>
let private fbWidth (mode: int) = mode &&& 0xFFFF
let private fbHeight (mode: int) = mode >>> 16
let private fbStride mode = fbWidth mode * 4<bytes>
let private fbLength mode = fbStride mode * fbHeight mode
let private fbPages mode = (fbLength mode + pageBytes - 1<bytes>) / pageBytes
let hvFbReservedBytes mode = fbPages mode * pageBytes
let hvFbMode (vm: KPtr) = kRd32 vm modeSlot
let hvFbSetMode (vm: KPtr) mode = kWr32 vm modeSlot mode
let hvFbContains vm gpa =
    gpa >= HV_FB_GPA && gpa - HV_FB_GPA < int64 (int (hvFbReservedBytes (hvFbMode vm)))
let hvFbDirty vm = kRd32 vm writableSlot <> 0
let private fbBacking (vm: KPtr) = kRdPtr vm backingSlot

// 0 = absent, -1 = malformed, otherwise width | height << 16.
let hvFbReadMode (file: int64) =
    if file = 0L then 0
    else
        let size = int (file >>> 16)
        if size < 3 || size > 10 then -1
        else
            fwcfgSel (int (file &&& 0xFFFFL))
            let mutable w = 0
            let mutable n = 0
            let mutable digits = 0
            let mutable valid = true
            for i = 0 to size - 1 do
                let c = fwcfgByte ()
                if c >= 48 && c <= 57 && digits < 4 then
                    n <- n * 10 + c - 48
                    digits <- digits + 1
                elif c = 120 && w = 0 && n > 0 then
                    w <- n
                    n <- 0
                    digits <- 0
                elif (c <> 0 && c <> 10) || i <> size - 1 then valid <- false
            if valid && w > 0 && w <= 2048 && n > 0 && n <= 2048 then w ||| (n <<< 16) else -1

// Prefix of the packed Linux x86 boot_params.screen_info at offset zero.
// No field we write has an unaligned multi-byte offset. The loader zeroes
// the whole boot_params first, including the unused tail of screen_info.
[<Struct; RawOverlay>]
type private LinuxScreenInfo = {
    mutable Legacy0: int64
    mutable Legacy8: int
    mutable Legacy12: int16
    mutable TextLines: byte
    mutable VideoType: byte
    mutable TextPoints: int16
    mutable Width: int16
    mutable Height: int16
    mutable Depth: int16
    mutable Base: int
    mutable Size: int
    mutable CommandLine: int
    mutable Stride: int16
    mutable RedSize: byte
    mutable RedPos: byte
    mutable GreenSize: byte
    mutable GreenPos: byte
    mutable BlueSize: byte
    mutable BluePos: byte
    mutable ReservedSize: byte
    mutable ReservedPos: byte
}

let hvFbScreenInfo (bp: KPtr) mode =
    let mutable si = kStruct<LinuxScreenInfo> bp
    si.VideoType <- 0x70uy // VIDEO_TYPE_EFI: lfb_size in bytes, no VESA BIOS calls
    si.Width <- int16 (fbWidth mode)
    si.Height <- int16 (fbHeight mode)
    si.Depth <- 32s
    si.Base <- int HV_FB_GPA
    si.Size <- int (hvFbReservedBytes mode)
    si.Stride <- int16 (int (fbStride mode))
    si.RedSize <- 8uy; si.RedPos <- 16uy
    si.GreenSize <- 8uy; si.GreenPos <- 8uy
    si.BlueSize <- 8uy; si.BluePos <- 0uy
    si.ReservedSize <- 8uy; si.ReservedPos <- 24uy

// Install before any vCPU starts. These pages are never a RAM leaf or
// shared with the GPU service; Linux's aperture is backed by normal WB RAM.
let hvFbMap (vm: KPtr) mode =
    if mode = 0 then true
    else
        let pages = fbPages mode
        let backing = pageAllocContiguousK pages
        if kIsNull backing then false
        else
            kWrPtr vm backingSlot backing
            hvFbSetMode vm mode
            kWr32 vm writableSlot 1
            kZero backing (hvFbReservedBytes mode)
            let root = kvaOfPaddr (paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>)))
            let vendor = kRd32 vm (VM_VENDOR * 1<bytes>)
            let mutable i = 0
            let mutable ok = true
            while i < pages && ok do
                let off = i * pageBytes
                ok <- hvNptMap4K vendor root (HV_FB_GPA + int64 (int off)) (paddrOfKva (kAdd backing off)) = 1
                i <- i + 1
            ok

// Only the owner edits permissions. The aperture starts at a 2 MiB
// boundary and occupies dedicated 4 KiB page tables in the MMIO hole.
// Toggle W in their parent entries, preserving every leaf and all other
// permission/cache bits. Revocation requires the unloaded-vCPU barrier.
let private fbWritable vm writable =
    let root = kvaOfPaddr (paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>)))
    let pdpt = hvNptAddr (kRd64 root 0<bytes>)
    let pd = hvNptAddr (kRd64 pdpt (int (HV_FB_GPA >>> 30) * 8<bytes>))
    let count = (fbPages (hvFbMode vm) + 511) / 512
    for i = 0 to count - 1 do
        let off = i * 8<bytes>
        let entry = kRd64 pd off
        if entry &&& 0x81L <> 1L then kernelPanic "HV: framebuffer page table missing"
        kWr64 pd off (if writable then entry ||| 2L else entry &&& ~~~2L)
    cpuMfence ()
    kWr32 vm writableSlot (if writable then 1 else 0)

let hvFbAllowWrites vm =
    if not (hvFbDirty vm) then fbWritable vm true

let hvFbReset (vm: KPtr) =
    let mode = hvFbMode vm
    if mode <> 0 then
        hvFbAllowWrites vm
        kZero (fbBacking vm) (hvFbReservedBytes mode)

// Call after the NPT and every vCPU that used it are gone. Also handles a
// partial mapping failure (the backing is recorded before the first leaf).
let hvFbFree (vm: KPtr) =
    let backing = fbBacking vm
    let pages = fbPages (hvFbMode vm)
    for i = 0 to pages - 1 do
        pageFreeK (kAdd backing (i * pageBytes))

type HvFbDisplay = {
    Conn: GpuClient
    Sid: int
    A: int
    B: int
    mutable Front: int
    mutable Next: Deadline
    mutable Blocked: Event
}

// Snapshot into two compositor bufs. A displayed buf remains immutable
// until the service has replaced it and dropped its reference.
let hvFbOpen port mode =
    if mode <= 0 then None
    else
        bufCapStrict ()
        let conn = gpuOpen port
        let length = int (fbLength mode)
        let a = if gpuClientAvailable conn then bufAllocTry length else 0
        let b = if a <> 0 && bufIsContig a = 1 then bufAllocTry length else 0
        let sid =
            if b <> 0 && bufIsContig b = 1 then gpuReq conn GPU_SURF_CREATE 0 0 (fbWidth mode) (fbHeight mode)
            else -1
        if sid >= 0 then
            Some { Next = deadlineNever; Blocked = Never
                   Conn = conn; Sid = sid; A = a; B = b; Front = 0 }
        else
            if a <> 0 then bufRelease a
            if b <> 0 then bufRelease b
            gpuClose conn
            putS "[HV-FB] no compositor surface; guest aperture remains usable\n"
            None

// Pace only a dirty frame. When clean, the next write causes a nested
// page fault; when congested, only the outstanding resource can unblock it.
let hvFbSchedule vm (d: HvFbDisplay) =
    if not (hvFbDirty vm) || not (gpuClientAvailable d.Conn) then struct (deadlineNever, Never)
    else
        if deadlineIsNever d.Next then d.Next <- deadlineInMs 66L<ms>
        if not (deadlinePassed d.Next) then struct (d.Next, Never)
        elif not (gpuServiceFrames d.Conn) then struct (deadlineNever, Never)
        elif gpuFramePending d.Conn then struct (deadlineNever, gpuFrameReplyReady d.Conn)
        else
            match d.Blocked with
            | Never -> struct (d.Next, Never)
            | event when evtReady event ->
                d.Blocked <- Never
                struct (d.Next, Never)
            | event -> struct (deadlineNever, event)

// No vCPU can modify the backing between the snapshot and write protection.
let hvFbRefresh vm (d: HvFbDisplay) =
    let src = fbBacking vm
    let length = fbLength (hvFbMode vm)
    if d.Front = 0 || not (kEq src (bufAddrK (bufH d.Front)) length) then
        let next = if d.Front = d.A then d.B else d.A
        let generation = bufGeneration ()
        if bufRefs next <> 1 then d.Blocked <- BuffersChanged generation
        else
            kCopy (bufAddrK (bufH next)) src length
            let messages = msgGeneration ()
            if gpuQueueLegacyPresent d.Conn d.Sid next (int (fbStride (hvFbMode vm))) then d.Front <- next
            elif gpuClientAvailable d.Conn then d.Blocked <- MessagesChanged messages
    match d.Blocked with
    | Never ->
        fbWritable vm false
        d.Next <- deadlineNever
    | _ -> ()

let hvFbClose display =
    match display with
    | None -> ()
    | Some d ->
        let _ = gpuReq d.Conn GPU_SURF_DESTROY d.Sid 0 0 0
        gpuClose d.Conn
        bufRelease d.A
        bufRelease d.B

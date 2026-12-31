/// Native state shared by the facades of one environment.
/// The loader keeps one canonical root, plus all storage registered here, alive until every
/// caller and callback has quiesced. Registration happens once and is never replaced.
/// The rbt_env_* entries are for the loader and are not published by facades. They are not an
/// enforcement boundary: services validate the grants behind every call.
/// Managed code is serialized, but callRaw* releases that lock, so leases span native calls.
module EnvironmentRuntime

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read16")>]
let ptrRead16 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (addr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write16")>]
let ptrWrite16 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (addr: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("call_raw0")>]
let callRaw0 (fn: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw1")>]
let callRaw1 (fn: int64) (a: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw2")>]
let callRaw2 (fn: int64) (a: int64) (b: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw3")>]
let callRaw3 (fn: int64) (a: int64) (b: int64) (c: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw4")>]
let callRaw4 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw5")>]
let callRaw5 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) (e: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw6")>]
let callRaw6 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) (e: int64) (f: int64) : int64 =
    failwith "intrinsic"

/// A nonempty range whose end is representable as a signed address.
let private validRange (address: int64) (length: int64) : bool =
    address > 0L && length > 0L && address <= 0x7fffffffffffffffL - length

/// Both ranges must already satisfy validRange (or be 0, 0), so the additions cannot overflow.
let private overlaps (a: int64) (aLength: int64) (b: int64) (bLength: int64) : bool =
    a < b + bLength && b < a + aLength

// Registered render lane. Zero scratchBytes means none; zero scratchLease means not leased.
let mutable private renderSubmit = 0L
let mutable private renderExports = false
let mutable private scratchBase = 0L
let mutable private scratchBytes = 0L
let mutable private scratchLease = 0L

// Registered zero-copy Rbt.Pipe / rbt_ring shared bulk slice. Zero pipeSliceBytes means none.
let mutable private pipeSliceBase = 0L
let mutable private pipeSliceBytes = 0L

/// Registers a pinned shared bulk memory slice once for zero-copy POSIX/environment I/O.
/// Must not overlap the render scratch region. Pure code gains no authority beyond the
/// already-mapped shared region granted by the loader.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_env_pipe_slice")>]
let startPipeSlice (baseAddr: int64) (bytes: int64) : int64 =
    if pipeSliceBytes <> 0L || bytes < 4096L
       || not (validRange baseAddr bytes)
       || (scratchBytes <> 0L && overlaps baseAddr bytes scratchBase scratchBytes) then
        -1L
    else
        pipeSliceBase <- baseAddr
        pipeSliceBytes <- bytes
        0L

let pipeSliceCapacity () : int64 = pipeSliceBytes

/// True when [address, address + bytes) lies strictly within the registered shared bulk slice.
let inPipeSlice (address: int64) (bytes: int64) : bool =
    pipeSliceBytes <> 0L
    && validRange address bytes
    && address >= pipeSliceBase
    && address - pipeSliceBase <= pipeSliceBytes - bytes

#if RBT_POSIX

// The PAL path uses only these zeroed image-local cells, never module data or the heap.
// The loader passes an immutable, process-lifetime rbt_pal_backend_t and serializes start
// before first use; neither cell is rebound. The capability is opaque and untrusted.
[<CompilerIntrinsic("nativeCell:palBackend")>]
let private backendCell () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("nativeCell:palVfsCap")>]
let private vfsCapCell () : int64 = failwith "intrinsic"

// rbt_pal_backend_t slots: user +0, get_errno +8, current_tls +16, vfs open +112, read +120,
// write +128, close +144. 152 bytes cover every slot used here.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_env_start")>]
let start (backend: int64) (vfsCap: int64) : int64 =
    if ptrRead64 (backendCell ()) <> 0L || not (validRange backend 152L) then
        -1L
    else
        let getErrno = ptrRead64 (backend + 8L)
        if getErrno = 0L then
            -1L
        elif vfsCap <> 0L
             && (ptrRead64 (backend + 112L) = 0L
                 || ptrRead64 (backend + 120L) = 0L
                 || ptrRead64 (backend + 128L) = 0L
                 || ptrRead64 (backend + 144L) = 0L) then
            -1L
        else
            // The backend is written last: it marks registration as complete.
            ptrWrite64 (vfsCapCell ()) vfsCap
            ptrWrite64 (backendCell ()) backend
            0L

/// The calling thread's errno address, or 0 when unavailable.
/// get_errno must use the PAL's own native TLS: libc's __errno_location would recurse here.
let errnoAddress () : int64 =
    let backend = ptrRead64 (backendCell ())
    if backend = 0L then
        0L
    else
        callRaw1 (ptrRead64 (backend + 8L)) (ptrRead64 backend)

/// An opaque key for the calling thread, or 0 when unavailable.
let threadKey () : int64 =
    let backend = ptrRead64 (backendCell ())
    if backend = 0L then
        0L
    else
        let currentTls = ptrRead64 (backend + 16L)
        if currentTls = 0L then 0L else callRaw1 currentTls (ptrRead64 backend)

let private denyVfs () : int64 =
    let errno = errnoAddress ()
    if errno <> 0L then ptrWrite32 errno 13 // EACCES
    -1L

// Caller buffers go straight to the PAL, which reports failure as -1 plus errno.
let vfsOpen (path: int64) (length: int64) (rights: int64) : int64 =
    let backend = ptrRead64 (backendCell ())
    let cap = ptrRead64 (vfsCapCell ())
    if backend = 0L || cap = 0L then denyVfs ()
    else callRaw5 (ptrRead64 (backend + 112L)) (ptrRead64 backend) cap path length rights

let vfsRead (fd: int64) (offset: int64) (ptr: int64) (length: int64) : int64 =
    let backend = ptrRead64 (backendCell ())
    let cap = ptrRead64 (vfsCapCell ())
    if backend = 0L || cap = 0L then denyVfs ()
    else callRaw6 (ptrRead64 (backend + 120L)) (ptrRead64 backend) cap fd offset ptr length

let vfsWrite (fd: int64) (offset: int64) (ptr: int64) (length: int64) : int64 =
    let backend = ptrRead64 (backendCell ())
    let cap = ptrRead64 (vfsCapCell ())
    if backend = 0L || cap = 0L then denyVfs ()
    else callRaw6 (ptrRead64 (backend + 128L)) (ptrRead64 backend) cap fd offset ptr length

let vfsClose (fd: int64) : int64 =
    let backend = ptrRead64 (backendCell ())
    let cap = ptrRead64 (vfsCapCell ())
    if backend = 0L || cap = 0L then denyVfs ()
    else int64 (int (callRaw3 (ptrRead64 (backend + 144L)) (ptrRead64 backend) cap fd)) // C int result

// Optional rbt_pal_backend_t slots: futex_wait +48, futex_wake +56, clock_now_ns +64.
let private backendUser () : int64 = ptrRead64 (ptrRead64 (backendCell ()))

let private rejectCallback (code: int) : int64 =
    let errno = errnoAddress ()
    if errno <> 0L then ptrWrite32 errno code
    0L

/// The callback at `slot` for a naturally aligned `size`-byte cell, or 0 with errno set.
/// A nonzero result means the backend is attached.
let private cellCallback (slot: int64) (address: int64) (size: int64) : int64 =
    if not (validRange address size) || (address &&& (size - 1L)) <> 0L then
        rejectCallback 22 // EINVAL
    else
        let backend = ptrRead64 (backendCell ())
        let callback = if backend = 0L then 0L else ptrRead64 (backend + slot)
        if callback = 0L then rejectCallback 38 else callback // ENOSYS

/// Writes the PAL clock in nanoseconds to outPtr. Returns the PAL code, or -1 when rejected.
let clockNowNs (outPtr: int64) : int =
    let callback = cellCallback 64L outPtr 8L
    if callback = 0L then -1 else int (callRaw2 callback (backendUser ()) outPtr)

/// Waits while the uint32 at word equals expected. The timeout's bits pass through as uint64.
/// Returns the PAL code, or -1 when rejected.
let futexWait (word: int64) (expected: int) (timeoutNs: int64) : int =
    let callback = cellCallback 48L word 4L
    if callback = 0L then -1
    else int (callRaw4 callback (backendUser ()) word (int64 expected &&& 0xffffffffL) timeoutNs)

/// Wakes up to maxWake (as uint32) waiters. Returns the PAL result, or -1 when rejected.
let futexWake (word: int64) (maxWake: int) : int64 =
    let callback = cellCallback 56L word 4L
    if callback = 0L then -1L
    else callRaw3 callback (backendUser ()) word (int64 maxWake &&& 0xffffffffL)

// Process-lifetime PAL page callbacks: alloc(hint, pages, prot) and free(address, pages).
[<CompilerIntrinsic("nativeCell:pagesAlloc")>]
let private pagesAllocCell () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("nativeCell:pagesFree")>]
let private pagesFreeCell () : int64 = failwith "intrinsic"

/// Installs the page callbacks once. The trusted loader serializes this before first use.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_env_pages")>]
let startPages (allocFn: int64) (freeFn: int64) : int64 =
    if ptrRead64 (pagesAllocCell ()) <> 0L || allocFn = 0L || freeFn = 0L then
        -1L
    else
        // The allocator is written last: it marks registration as complete.
        ptrWrite64 (pagesFreeCell ()) freeFn
        ptrWrite64 (pagesAllocCell ()) allocFn
        0L

/// Allocates zeroed read/write 4 KiB pages, or returns 0 when invalid, unavailable or failed.
let allocatePages (pages: int) : int64 =
    let allocFn = ptrRead64 (pagesAllocCell ())
    if allocFn = 0L || pages <= 0 then
        0L
    else
        let address = callRaw3 allocFn 0L (int64 pages) 2L // RBT_PROT_READWRITE
        if validRange address (int64 pages * 4096L) then address else 0L

/// Frees pages returned by allocatePages.
let freePages (address: int64) (pages: int) : bool =
    let freeFn = ptrRead64 (pagesFreeCell ())
    if freeFn = 0L || pages <= 0 || not (validRange address (int64 pages * 4096L)) then
        false
    else
        int (callRaw2 freeFn address (int64 pages)) = 0 // C int result

#else

// Registered NtFileWire frame. Zero ntFrame means none.
let mutable private ntTransact = 0L
let mutable private ntFrame = 0L
let mutable private ntLastError = 0L
let mutable private ntFrameLeased = false

// Reserved non-moving D3D storage, held by the loader. Zero graphicsBytes means none.
let mutable private graphicsBase = 0L
let mutable private graphicsBytes = 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_env_start")>]
let start (transact: int64) (frame: int64) (getLastErrorAddress: int64) : int64 =
    if ntFrame <> 0L || transact = 0L || getLastErrorAddress = 0L
       || not (validRange frame 4096L)
       || overlaps frame 4096L scratchBase scratchBytes
       || overlaps frame 4096L graphicsBase graphicsBytes then
        -1L
    else
        ntTransact <- transact
        ntLastError <- getLastErrorAddress
        ntFrame <- frame
        0L

/// Leases the frame, or returns 0 when it is busy or unregistered.
let acquireFrame () : int64 =
    if ntFrameLeased || ntFrame = 0L then
        0L
    else
        ntFrameLeased <- true
        ntFrame

let releaseFrame (address: int64) : unit =
    if address = ntFrame then ntFrameLeased <- false

let transactFrame (address: int64) : bool =
    ntFrameLeased && address = ntFrame && callRaw1 ntTransact ntFrame = 1L

/// The calling thread's last-error address, or 0 when detached.
let lastErrorAddress () : int64 =
    if ntLastError = 0L then 0L else callRaw0 ntLastError

let private overlapsFrame (address: int64) (length: int64) : bool =
    ntFrame <> 0L && overlaps address length ntFrame 4096L

/// Reserves the D3D storage region once. It must not overlap scratch or the frame.
let reserveGraphics (address: int64) (bytes: int64) : bool =
    if graphicsBytes <> 0L
       || not (validRange address bytes)
       || overlaps address bytes scratchBase scratchBytes
       || overlapsFrame address bytes then
        false
    else
        graphicsBase <- address
        graphicsBytes <- bytes
        true

#endif

let private registerRender (submitFn: int64) (scratch: int64) (bytes: int64) (exporter: bool) : int64 =
    if renderSubmit <> 0L || submitFn = 0L || bytes < 16L
       || not (validRange scratch bytes)
       || (pipeSliceBytes <> 0L && overlaps scratch bytes pipeSliceBase pipeSliceBytes) then
        -1L
#if RBT_NT
    elif overlapsFrame scratch bytes || overlaps scratch bytes graphicsBase graphicsBytes then
        -1L
#endif
    else
        renderSubmit <- submitFn
        renderExports <- exporter
        scratchBase <- scratch
        scratchBytes <- bytes
        0L

/// Installs a readback-only lane.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_env_render")>]
let startRender (submitFn: int64) (scratch: int64) (bytes: int64) : int64 =
    registerRender submitFn scratch bytes false

#if RBT_POSIX

// Service-authorized present dimensions. Zero means no exporter-backed lane is installed.
let mutable private authorizedWidth = 0
let mutable private authorizedHeight = 0

/// Installs an exporter-backed lane, which can also present, with its service-authorized
/// dimensions. They are descriptive, not authority: the service still validates every present.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_env_render_present")>]
let startRenderPresent (submitFn: int64) (scratch: int64) (bytes: int64) (width: int64) (height: int64) : int64 =
    if width < 1L || width > 16384L || height < 1L || height > 16384L then
        -1L
    elif registerRender submitFn scratch bytes true <> 0L then
        -1L
    else
        authorizedWidth <- int width
        authorizedHeight <- int height
        0L

/// The authorized present width in pixels, or 0 when absent.
let presentWidth () : int = authorizedWidth

/// The authorized present height in pixels, or 0 when absent.
let presentHeight () : int = authorizedHeight

#else

/// Installs an exporter-backed lane, which can also present.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_env_render_present")>]
let startRenderPresent (submitFn: int64) (scratch: int64) (bytes: int64) : int64 =
    registerRender submitFn scratch bytes true

#endif

let renderReady () : bool = renderSubmit <> 0L

let renderPresentReady () : bool = renderExports

#if RBT_POSIX

/// Exclusive ownership of the one service-authorized window, shared by Vulkan and EGL.
/// Retain it through deferred destruction, until the last use of the window has finished.
/// The grant says nothing about FIFO or any other present pacing.
type WindowLease = private { mutable Active: bool }

let mutable private windowLeased = false

/// Claims the window, or returns None when no present lane is registered or it is already leased.
/// Managed code is serialized and this makes no native call, so check and claim are atomic.
let tryClaimWindow () : WindowLease option =
    if windowLeased || not (renderPresentReady ()) then
        None
    else
        windowLeased <- true
        Some { Active = true }

/// Releases a live lease once. A stale or repeated release cannot affect a later owner.
let releaseWindow (lease: WindowLease) : unit =
    if lease.Active then
        lease.Active <- false
        windowLeased <- false

#endif

/// The registered scratch size in bytes, or 0 when no lane is installed.
let scratchCapacity () : int64 = scratchBytes

/// Whether a lane is installed and the range is valid and disjoint from its whole scratch.
let separateFromScratch (address: int64) (bytes: int64) : bool =
    renderSubmit <> 0L
    && validRange address bytes
    && not (overlaps address bytes scratchBase scratchBytes)

/// Leases the first `bytes` of scratch, or returns 0 when busy, unregistered or out of bounds.
let acquireScratch (bytes: int) : int64 =
    if scratchLease <> 0L || bytes <= 0 || int64 bytes > scratchBytes then
        0L
    else
        scratchLease <- int64 bytes
        scratchBase

let releaseScratch (address: int64) : unit =
    if address = scratchBase then scratchLease <- 0L

let private validEnvelope (envelope: int64) (length: int) : bool =
    length >= 16
    && (length &&& 3) = 0
    && envelope >= scratchBase
    && int64 length <= scratchLease - (envelope - scratchBase)
    && ptrRead32 envelope = 0x31444e52 // "RND1"

/// Reads a uint32 zero-extended, whatever the signedness of ptrRead32.
let private readU32 (address: int64) : int64 =
    int64 (ptrRead32 address) &&& 0xffffffffL

/// Bit 31 of grantCount (+8) marks a 64-bit presentId: low half at +12, high half at +16.
let private widePresent (envelope: int64) : bool =
    (readU32 (envelope + 8L) &&& 0x80000000L) <> 0L

/// A wide presentId must be fully inside the envelope and must need its high half.
/// Requires validEnvelope.
let private validPresentId (envelope: int64) (length: int) : bool =
    not (widePresent envelope)
    || (length >= 20 && readU32 (envelope + 16L) <> 0L)

/// Whether the envelope presents. A wide presentId does even when its low half is zero.
let private isPresent (envelope: int64) : bool =
    widePresent envelope || readU32 (envelope + 12L) <> 0L

let private validReadback(envelope: int64) (length: int) (readback: int64) (capacity: int) : bool =
    capacity = 0
    || (capacity > 0
        && validRange readback (int64 capacity)
        && not (overlaps readback (int64 capacity) envelope (int64 length)))

/// Submits an RND1 envelope from leased scratch. Returns 0 on success, a positive readback
/// byte count, or a negative error. The provider authenticates the lease and the commands.
let submitRender (envelope: int64) (length: int) (readback: int64) (capacity: int) : int =
    if not (validEnvelope envelope length)
       || not (validPresentId envelope length)
       || not (validReadback envelope length readback capacity) then
        -1
    // A nonzero presentId forwards an image: it needs the exporter and has no readback.
    elif isPresent envelope && (not renderExports || capacity <> 0) then
        -1
    else
        // Check the full 64-bit result: narrowing first could make a malformed value look valid.
        let result = callRaw4 renderSubmit envelope (int64 length) readback (int64 capacity)
        if result < -2147483648L || result > int64 capacity then -1 else int result

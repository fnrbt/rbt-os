module Media

open UmSection

// One stopped address space per decoder. The only mapped file is the RBM1
// exchange: a header page, sparse output pages and a read-only input grant.
// No fd table, pointer or process identity is supplied by the worker.
type Session = private {
    Gate: Ring3Gate; Root: KPtr; State: KPtr; Header: KPtr
    Decoder: FrozenBuf; Layout: MediaProtocol.Layout; Input: FrozenBuf; Size: int
    Still: bool; mutable Tracks: int; mutable Duration: int64; mutable Failed: bool
    mutable Streaming: bool; mutable Used: int; mutable More: bool; mutable Waiting: bool; mutable Opened: bool
    mutable Loans: FrozenBuf list; mutable LoanedOffHeap: VideoCodecWire.OffHeapBufRef list; mutable LoanCount: int
    mutable Ready: bool; mutable Closed: bool
    mutable Pages: int; mutable Credit: int64; mutable Outstanding: bool
    mutable CachedPage: int; mutable CachedPtr: KPtr }

type Lease = private { Owner: Session; Credit: int64; Limit: int }
type Frame = {
    Width: int; Height: int; Samples: int; Length: int; PtsUs: int64; DurationUs: int64
    Lease: Lease }

let readGuest () = fwBootObject "opt/fsc/media-image" MediaProtocol.decoderLimit

let tracks (s: Session) = if s.Opened then s.Tracks else 0
let needsInput (s: Session) = not s.Closed && s.Waiting
let durationUs (s: Session) = s.Duration
let failed (s: Session) = s.Failed

let close (s: Session) =
    if not s.Closed then
        s.Closed <- true
        s.Outstanding <- false
        umFreeUserTable s.Root 4
        pageFreeK s.State
        List.iter bufFrozenRelease s.Loans
        s.Loans <- []
        List.iter (fun r -> VideoCodecWire.offHeapRelease r |> ignore) s.LoanedOffHeap
        s.LoanedOffHeap <- []
        bufFrozenRelease s.Input
        bufFrozenRelease s.Decoder

let private createCore gate decoder input size still tracks streaming =
    let length = bufFrozenLength decoder
    let inputOk =
        if input = noFrozenBuf then streaming && size = 0
        else size > 0 && size <= MediaProtocol.inputLimit
    if not inputOk || length < MediaProtocol.headerBytes ||
       length > MediaProtocol.decoderLimit || tracks < 0 || tracks > 3 ||
       cpuIndex () <> 0 || hwReadMsr 0xC0000080 &&& 0x800L = 0L then None
    else
        let parsed =
            match bufFrozenBytes decoder MediaProtocol.headerBytes with
            | Some data -> MediaProtocol.parse data length
            | None -> None
        match parsed with
        | Some layout when bufFrozenRetain decoder ->
            if input <> noFrozenBuf && not (bufFrozenRetain input) then
                bufFrozenRelease decoder
                None
            else
                let root = umTryCreateAddressSpace ()
                let state = if kIsNull root then kptrNull else umTryNewPage ()
                let header = if kIsNull state then kptrNull else umTryNewPage ()
                if kIsNull header || not (umTryMapUserPage root (MediaProtocol.mapping * 1L<userva>)
                                               (paddrOfKva header) (umNx ||| 7L)) then
                    if not (kIsNull header) then pageFreeK header
                    if not (kIsNull state) then pageFreeK state
                    if not (kIsNull root) then umFreeUserTable root 4
                    bufFrozenRelease input
                    bufFrozenRelease decoder
                    None
                else
                    umInitState state (paddrOfKva root) (layout.Entry * 1L<userva>) MediaProtocol.stackTop 0L
                    Some { Gate = gate; Root = root; State = state; Header = header
                           Decoder = decoder; Layout = layout; Input = input; Size = size
                           Still = still; Tracks = if tracks = 0 then 3 else tracks
                           Duration = -1L; Failed = false; Ready = false; Closed = false
                           Streaming = streaming; Used = size; More = streaming; Waiting = false; Opened = false
                           Loans = []; LoanedOffHeap = []; LoanCount = 0
                           Pages = 0; Credit = 0L; Outstanding = false
                           CachedPage = -1; CachedPtr = kptrNull }
        | _ -> None

let private create gate decoder input still tracks streaming =
    createCore gate decoder input (bufFrozenLength input) still tracks streaming

// Never loan a partial last page: padding can belong to another object.
// BSS, stack and output have a combined 320 MiB private resident limit.
let private mapPage (s: Session) va error access source offset count =
    let flags = if access = 5 then 5L elif access = 6 then umNx ||| 7L else umNx ||| 5L
    let address = va * 1L<userva>
    if (error = 6L && access <> 6) || (error = 20L && access <> 5) then false
    elif access <> 6 && count = pageBytes then
        let page = bufFrozenFrame source offset
        int64 page <> 0L && umTryMapUserPage s.Root address page (flags ||| umLoan)
    elif s.Pages >= 81920 then false
    else
        let p = umTryNewPage ()
        if kIsNull p then false
        elif (count = 0<bytes> || bufFrozenCopyOut source offset p count) &&
             umTryMapUserPage s.Root address (paddrOfKva p) flags then
            s.Pages <- s.Pages + 1
            true
        else
            pageFreeK p
            false

let private fault (s: Session) addr error =
    let va = addr &&& -4096L
    if error <> 4L && error <> 6L && error <> 20L then false
    elif va >= MediaProtocol.stackBase && va < MediaProtocol.stackTop ||
         s.Ready && va >= MediaProtocol.output && va < MediaProtocol.input then
        mapPage s va error 6 noFrozenBuf 0<bytes> 0<bytes>
    elif s.Ready && va >= MediaProtocol.input && va < MediaProtocol.input + int64 s.Size then
        let offset = int (va - MediaProtocol.input)
        mapPage s va error 4 s.Input (offset * 1<bytes>) (min pageBytes ((s.Size - offset) * 1<bytes>))
    else
        let i = MediaProtocol.find s.Layout va
        if i < 0 then false
        else
            let load = s.Layout.Loads.[i]
            let delta = int (va - load.Start)
            let count = min 4096 (max 0 (load.Size - delta))
            mapPage s va error load.Flags s.Decoder ((load.Offset + delta) * 1<bytes>) (count * 1<bytes>)

// Append through the stopped root's kernel aliases only. A whole aligned
// chunk can be loaned directly. Preserve arbitrary chunk boundaries without
// ever exposing the tail of a frozen buffer; a partial leaf is always private.
let private appendPage (s: Session) chunk offset count =
    let start = s.Used + offset
    let va = MediaProtocol.input + int64 (start &&& -4096)
    let within = start % 4096
    if within = 0 then
        let p = umTryNewPage ()
        if kIsNull p then false
        elif bufFrozenCopyOut chunk (offset * 1<bytes>) p (count * 1<bytes>) &&
             umTryMapUserPage s.Root (va * 1L<userva>) (paddrOfKva p) (umNx ||| 5L) then true
        else
            pageFreeK p
            false
    else
        let entry () =
            let slot = umLeafSlot s.Root (va * 1L<userva>)
            if kIsNull slot then 0L else kRd64 slot 0<bytes>
        let mutable pte = entry ()
        if pte = 0L && fault s va 4L then pte <- entry ()
        pte &&& (umNx ||| umLoan ||| 7L) = (umNx ||| 5L) &&
        bufFrozenCopyOut chunk (offset * 1<bytes>)
            (kAdd (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))) (within * 1<bytes>)) (count * 1<bytes>)

// The worker is stopped even if its consumer holds an output credit. A
// producer can append proactively; neither output nor the credit is touched.
// A final empty append means EOF and never authorizes another page.
let append (s: Session) chunk final =
    let size = if chunk = noFrozenBuf then 0 else bufFrozenLength chunk
    if s.Closed || not s.More || size < 0 || (size = 0 && not final) || size > MediaProtocol.inputLimit - s.Used then false
    else
        let loan = s.Used % 4096 = 0 && size >= 4096 && s.LoanCount < 128 && bufFrozenRetain chunk
        if loan then
            s.Loans <- chunk :: s.Loans
            s.LoanCount <- s.LoanCount + 1
        let mutable offset = 0
        let mutable ok = true
        while ok && offset < size do
            let at = s.Used + offset
            let count = min (size - offset) (4096 - at % 4096)
            ok <-
                if loan && count = 4096 then
                    mapPage s (MediaProtocol.input + int64 at) 4L 4 chunk (offset * 1<bytes>) pageBytes
                else appendPage s chunk offset count
            offset <- offset + count
        if ok then
            s.Used <- s.Used + size
            s.More <- not final
            s.Waiting <- false
        else
            s.Failed <- true
            close s
        ok

// Only anonymous writable user leaves in the stack/output windows. The
// caller has already checked its window; never follow arbitrary syscall VAs.
let private writablePage (s: Session) va =
    let slot = umLeafSlot s.Root (va * 1L<userva>)
    let pte = if kIsNull slot then 0L else kRd64 slot 0<bytes>
    if pte &&& (umNx ||| umLoan ||| 7L) <> (umNx ||| 7L) then kptrNull
    else kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))

let private creditByte s va writing =
    if va < MediaProtocol.stackBase || va >= MediaProtocol.stackTop then kptrNull
    else
        let mutable page = writablePage s va
        if kIsNull page && writing && fault s va 6L then page <- writablePage s va
        if kIsNull page then page else kAdd page (int (va &&& 4095L) * 1<bytes>)

// Implement just the guest's Linux ABI handshake. mmap grants no ambient
// authority: offset, protection, size and fd are all fixed. The input can
// never be faulted writable, even before the worker calls mprotect.
let private exchange (s: Session) op pts =
    let h = s.Header
    kZero h 88<bytes>
    kWr32 h 0<bytes> MediaProtocol.magic
    kWr32 h 4<bytes> op
    if s.Streaming || op = MediaProtocol.image || op = MediaProtocol.openStream then
        kWr32 h 8<bytes> s.Used
        kWr32 h 12<bytes> (s.Tracks ||| (if s.More then 8 else 0))
    kWr64 h 16<bytes> pts
    kWr32 h 32<bytes> -1
    let limit = deadlineInMs 10000L<ms>
    let state = s.State
    let capacity = if s.Streaming then MediaProtocol.inputLimit else s.Size
    let size = MediaProtocol.input - MediaProtocol.mapping + int64 capacity
    let mutable phase = if s.Ready then 3 else 0
    let mutable running = true
    while running && phase < 5 && not (deadlinePassed limit) do
        let reason = umResumeSlice s.Gate s.Root state 0L<userva>
        if reason = 2 then yield_ ()
        elif reason = 3 then
            match umPageFault state with
            | Some (struct (addr, error)) -> running <- fault s addr error
            | None -> running <- false
        elif reason <> 1 then running <- false
        else
            let nr = kRd64 state 0<bytes>
            let a = kRd64 state 40<bytes>
            let b = kRd64 state 32<bytes>
            let c = kRd64 state 24<bytes>
            if phase = 0 && nr = 8L && a = 3L && b = 0L && c = 2L then kWr64 state 0<bytes> size
            elif phase = 1 && nr = 9L && a = 0L && b = size && c = 3L &&
                 kRd64 state 80<bytes> = 1L && kRd64 state 64<bytes> = 3L && kRd64 state 72<bytes> = 0L then
                kWr64 state 0<bytes> MediaProtocol.mapping
            elif phase = 2 && nr = 10L && a = MediaProtocol.input && b = int64 capacity && c = 1L then
                s.Ready <- true
                kWr64 state 0<bytes> 0L
            elif phase = 3 && nr = 0L && a = 0L && c = 1L then
                let p = creditByte s b true
                if kIsNull p then running <- false
                else
                    kWr8 p 0<bytes> 1
                    kWr64 state 0<bytes> 1L
            elif phase = 4 && nr = 1L && a = 1L && c = 1L then
                let p = creditByte s b false
                running <- not (kIsNull p) && kRd8 p 0<bytes> = 1
                kWr64 state 0<bytes> 1L
            else running <- false
            phase <- phase + 1
    if running && phase = 5 && kRd32 h 0<bytes> = MediaProtocol.magic && kRd32 h 4<bytes> = op then
        let status = kRd32 h 32<bytes>
        s.Waiting <- status = 4 && s.More
        status
    else
        putS "[MEDIA] worker stopped pc="; putxL (kRd64 state 128<bytes>); nl ()
        -1

// A frame owns the sole output credit. Snapshot validated metadata while
// stopped, and verify all reported pages before handing it to the browser.
let private receive (s: Session) op =
    let status = exchange s op 0L
    let h = s.Header
    let length = kRd32 h 36<bytes>
    let width = kRd32 h 40<bytes>
    let height = kRd32 h 44<bytes>
    let samples = kRd32 h 52<bytes>
    let mutable ok = MediaProtocol.validFrame s.Tracks status length width height samples
    let mutable at = 0
    while ok && at < length do
        ok <- not (kIsNull (writablePage s (MediaProtocol.output + int64 at)))
        at <- at + 4096
    if ok then
        s.Credit <- s.Credit + 1L
        s.Outstanding <- true
        Some { Width = if status = 1 then width else 0
               Height = if status = 1 then height else 0
               Samples = samples; Length = length; PtsUs = kRd64 h 56<bytes>; DurationUs = kRd64 h 64<bytes>
               Lease = { Owner = s; Credit = s.Credit; Limit = length } }
    else
        if s.Still || (status <> 3 && not s.Waiting) then
            s.Failed <- true
            close s
        None

let image gate decoder input =
    match create gate decoder input true 1 false with
    | Some s -> receive s MediaProtocol.image
    | None -> None

let private finishOpen s =
    let status = exchange s MediaProtocol.openStream 0L
    let available = kRd32 s.Header 48<bytes>
    if status = 0 && available > 0 && available <= 3 && available &&& s.Tracks <> 0 then
        s.Tracks <- available &&& s.Tracks
        s.Duration <- max -1L (kRd64 s.Header 64<bytes>)
        s.Opened <- true
    elif not s.Waiting then
        s.Failed <- true
        close s

let private start gate decoder input tracks streaming =
    match create gate decoder input false tracks streaming with
    | Some s ->
        finishOpen s
        if s.Closed then None else Some s
    | None -> None

let openStream gate decoder input tracks = start gate decoder input tracks false
let openFeed gate decoder input tracks = start gate decoder input tracks true

let next (s: Session) =
    if s.Closed || s.Outstanding || s.Still || s.Waiting then None
    else
        if not s.Opened then finishOpen s
        if s.Opened then receive s MediaProtocol.next else None

// Once the producer has marked EOF the same immutable pages form a seekable
// source. RESET also cancels a suspended AVIO read inside OPEN or NEXT.
let promote (s: Session) =
    if s.Closed || s.Outstanding || not s.Streaming || s.More then false
    elif exchange s 5 0L <> 0 then
        s.Failed <- true
        close s
        false
    else
        s.Streaming <- false
        s.Opened <- false
        finishOpen s
        s.Opened

let seek (s: Session) ptsUs =
    if s.Closed || s.Outstanding || s.Still || s.Streaming || ptsUs < 0L then false
    else
        let status = exchange s MediaProtocol.seek ptsUs
        if status <> 0 then
            s.Failed <- true
            close s
        status = 0

let private active (lease: Lease) = lease.Owner.Outstanding && lease.Credit = lease.Owner.Credit

let release (frame: Frame) =
    let lease = frame.Lease
    if active lease then
        lease.Owner.Outstanding <- false
        if lease.Owner.Still then close lease.Owner

let private address (s: Session) offset =
    let page = offset &&& -4096
    if s.CachedPage <> page then
        s.CachedPtr <- writablePage s (MediaProtocol.output + int64 page)
        s.CachedPage <- page
    kAdd s.CachedPtr ((offset - page) * 1<bytes>)

// Packed straight BGRA pixels or 48 kHz S16LE stereo pairs. Offsets are
// byte offsets, not sample numbers. No raw pointer into a frame escapes.
let read32 (frame: Frame) offset =
    let lease = frame.Lease
    if offset < 0 || offset > lease.Limit - 4 || offset % 4 <> 0 || not (active lease) then 0u
    else uint32 (kRd32 (address lease.Owner offset) 0<bytes>)

let copy (frame: Frame) offset dst count =
    let lease = frame.Lease
    if offset < 0 || count < 0 || offset > lease.Limit - count || kIsNull dst || not (active lease) then false
    else
        let mutable doneBytes = 0
        while doneBytes < count do
            let at = offset + doneBytes
            let n = min (count - doneBytes) (4096 - at % 4096)
            kCopy (kAdd dst (doneBytes * 1<bytes>)) (address lease.Owner at) (n * 1<bytes>)
            doneBytes <- doneBytes + n
        true

// The probe uses ordinary delegated sessions. Run the malformed worker
// first so the successful decodes also exercise a fresh root after a trap.
let private probeFault gate broken still =
    match create gate broken still true 1 false with
    | None -> false
    | Some s ->
        let failed = exchange s MediaProtocol.image 0L < 0 && kRd64 s.State 128<bytes> = s.Layout.Entry
        close s
        failed && bufFrozenRefs broken = 1 && bufFrozenRefs still = 1

let private probeImage gate decoder still =
    match image gate decoder still with
    | None -> false
    | Some frame ->
        let pixel = read32 frame 0
        let scratch = umTryNewPage ()
        let ok =
            frame.Width = 64 && frame.Height = 48 && frame.Length = 12288 &&
            pixel &&& 0xFFFF0000u >= 0xFFF00000u && pixel &&& 0xFFFFu < 0x1010u &&
            not (kIsNull scratch) && copy frame 4092 scratch 8 &&
            uint32 (kRd32 scratch 4<bytes>) = pixel &&
            not (copy frame (frame.Length - 1) scratch 2)
        if not (kIsNull scratch) then pageFreeK scratch
        release frame
        ok && read32 frame 0 = 0u && bufFrozenRefs still = 1

let private probeMovie gate decoder movie =
    match openStream gate decoder movie 0 with
    | None -> false
    | Some s ->
        let mutable video = 0
        let mutable samples = 0
        let mutable audible = false
        let mutable eof = false
        let mutable ok = bufFrozenRefs movie = 2
        let mutable n = 0
        while ok && not eof && n < 64 do
            match next s with
            | None -> eof <- not s.Closed; ok <- eof
            | Some frame ->
                if frame.Samples > 0 then
                    samples <- samples + frame.Samples
                    let mutable i = 0
                    while i < frame.Length && not audible do
                        audible <- read32 frame i <> 0u
                        i <- i + 4
                else
                    ok <- frame.Width = 64 && frame.Height = 48 && read32 frame 0 >>> 24 = 255u
                    video <- video + 1
                ok <- ok && Option.isNone (next s) && not (seek s 0L)
                release frame
            n <- n + 1
        ok <- ok && eof && video = 4 && audible && samples >= 23000 && samples < 26000 && seek s 0L
        if ok then
            match next s with
            | Some frame -> release frame
            | None -> ok <- false
        close s
        ok && bufFrozenRefs movie = 1

let private probeFeed gate decoder movie =
    let part offset count =
        let h = bufAllocPrivate (count * 1<bytes>)
        if h = 0 then noFrozenBuf
        else
            let p = bufAtPtr h 0 count
            let chunk =
                if not (kIsNull p) && bufFrozenCopyOut movie (offset * 1<bytes>) p (count * 1<bytes>) then bufFreeze h
                else noFrozenBuf
            if chunk = noFrozenBuf then bufRelease h
            chunk
    let first = part 0 5
    let feed = openFeed gate decoder first 1
    bufFrozenRelease first
    match feed with
    | None -> false
    | Some s ->
        let middle = part 5 4091
        let last = part 4096 (bufFrozenLength movie - 4096)
        let mutable ok =
            needsInput s && not (append s noFrozenBuf false) && append s middle false &&
            not (needsInput s) && append s last true && not (append s last true) && not (seek s 0L)
        bufFrozenRelease middle
        bufFrozenRelease last
        let mutable frames = 0
        let mutable eof = false
        while ok && not eof && frames <= 4 do
            match next s with
            | Some frame ->
                ok <- frame.Samples = 0 && frame.PtsUs = int64 frames * 125000L
                frames <- frames + 1
                release frame
            | None -> eof <- true
        ok <- ok && eof && not (failed s) && tracks s = 1 && frames = 4 && promote s && seek s 250000L
        if ok then
            match next s with
            | Some frame ->
                ok <- frame.PtsUs = 250000L
                release frame
            | None -> ok <- false
        close s
        ok && bufFrozenRefs first = 0 && bufFrozenRefs middle = 0 && bufFrozenRefs last = 0

let private runProbe (gate, decoder, broken, still, movie) =
    bufCapStrict ()
    let pendingDenied = not (bufFrozenRetain movie)
    let taken = bufFrozenTake decoder && bufFrozenTake broken && bufFrozenTake still && bufFrozenTake movie
    let ok = taken && pendingDenied && probeFault gate broken still &&
             probeImage gate decoder still && probeMovie gate decoder movie && probeFeed gate decoder movie
    bufFrozenRelease decoder
    bufFrozenRelease broken
    bufFrozenRelease still
    bufFrozenRelease movie
    putS (if ok then "[MEDIA] PASS fault recovery, AVIF, H264/AAC, seek, feed, credits and grants\n" else "[MEDIA] FAIL decode\n")

let bootProbe gate decoder =
    let broken = fwBootObject "opt/fsc/media-fault" MediaProtocol.decoderLimit
    let still = fwBootObject "opt/fsc/media-img" 1048576
    let movie = fwBootObject "opt/fsc/media-av" 1048576
    let wire id =
        if decoder <> noFrozenBuf && broken <> noFrozenBuf && still <> noFrozenBuf && movie <> noFrozenBuf &&
           bufFrozenShare decoder id && bufFrozenShare broken id && bufFrozenShare still id && bufFrozenShare movie id then
            Some (gate, decoder, broken, still, movie)
        else None
    let abort id =
        bufFrozenReclaim decoder id
        bufFrozenReclaim broken id
        bufFrozenReclaim still id
        bufFrozenReclaim movie id
    let pid = spawnWithWiring "media" 0 (heapSize 1048576L<bytes>) 131072L<bytes> wire runProbe abort
    bufFrozenRelease broken
    bufFrozenRelease still
    bufFrozenRelease movie
    if pid = 0L<procidentity> then putS "[MEDIA] FAIL wiring\n"

// ============================================================================
// VideoCodec/1 Sandboxed Ring-3 Software Fallback Worker Bridge (RBM1)
// ============================================================================
// Loans read-only off-heap bitstream pages from VideoCodec/1 `OffHeapBufRef`
// into an isolated stopped Ring-3 FFmpeg 8.0.1 + libaom address space, and
// emits decoded NV12/P010/BGRA8 frames directly into the session's off-heap
// DPB slot `BufH`. Strict teardown via `Media.close` on destroy/revoke/fault.

let private appendOffHeapPartial (s: Session) (srcKva: KPtr) (srcOff: int) (count: int) : bool =
    let start = s.Used
    let va = MediaProtocol.input + int64 (start &&& -4096)
    let within = start % 4096
    if within = 0 then
        if s.Pages >= 81920 then false
        else
            let p = umTryNewPage ()
            if kIsNull p then false
            else
                kCopy p (kAdd srcKva (srcOff * 1<bytes>)) (count * 1<bytes>)
                if umTryMapUserPage s.Root (va * 1L<userva>) (paddrOfKva p) (umNx ||| 5L) then
                    s.Pages <- s.Pages + 1
                    true
                else
                    pageFreeK p
                    false
    else
        let slot = umLeafSlot s.Root (va * 1L<userva>)
        let pte = if kIsNull slot then 0L else kRd64 slot 0<bytes>
        if pte &&& (umNx ||| umLoan ||| 7L) <> (umNx ||| 5L) then false
        else
            let dst = kAdd (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))) (within * 1<bytes>)
            kCopy dst (kAdd srcKva (srcOff * 1<bytes>)) (count * 1<bytes>)
            true

/// Append off-heap bitstream bytes into a stopped Ring-3 RBM1 `Media.Session`,
/// loaning whole 4 KiB page-aligned slices read-only via `umLoan` (0 copies)
/// and isolating partial boundary pages privately so adjacent padding never leaks.
let appendOffHeap
    (s: Session)
    (bsBuf: VideoCodecWire.OffHeapBufRef)
    (bsOff: int<bytes>)
    (bsLen: int<bytes>)
    (final: bool)
    : struct (bool * int) =
    let off = int bsOff
    let len = int bsLen
    if s.Closed || not s.More || bsBuf.Released || off < 0 || len < 0 ||
       (len = 0 && not final) || off + len > int bsBuf.CapacityBytes ||
       len > MediaProtocol.inputLimit - s.Used then
        struct (false, 0)
    else
        let canLoan =
            (s.Used % 4096) = 0 && (off % 4096) = 0 && len >= 4096 &&
            s.LoanCount < 128 && VideoCodecWire.offHeapRetain bsBuf
        if canLoan then
            s.LoanedOffHeap <- bsBuf :: s.LoanedOffHeap
            s.LoanCount <- s.LoanCount + 1
        let mutable pos = 0
        let mutable loanedPages = 0
        let mutable ok = true
        while ok && pos < len do
            let at = s.Used
            let count = min (len - pos) (4096 - at % 4096)
            if canLoan && count = 4096 && (at % 4096) = 0 then
                let pa = paddrOf (int64 bsBuf.Paddr + int64 (off + pos))
                ok <- int64 pa <> 0L && umTryMapUserPage s.Root ((MediaProtocol.input + int64 at) * 1L<userva>) pa (umNx ||| 5L ||| umLoan)
                if ok then loanedPages <- loanedPages + 1
            else
                ok <- appendOffHeapPartial s bsBuf.Kva (off + pos) count
            if ok then
                s.Used <- s.Used + count
                pos <- pos + count
        if ok then
            s.More <- not final
            s.Waiting <- false
            struct (true, loanedPages)
        else
            s.Failed <- true
            close s
            struct (false, 0)

let private openOffHeapFeed
    (gate: Ring3Gate)
    (decoder: FrozenBuf)
    (bsBuf: VideoCodecWire.OffHeapBufRef)
    (bsOff: int<bytes>)
    (bsLen: int<bytes>)
    : struct (Session option * int) =
    match createCore gate decoder noFrozenBuf 0 false 1 true with
    | None -> struct (None, 0)
    | Some s ->
        let struct (ok, loaned) = appendOffHeap s bsBuf bsOff bsLen false
        if not ok then struct (None, 0)
        else
            finishOpen s
            if s.Closed then struct (None, 0)
            else struct (Some s, loaned)

type private CodecWorkerSlot =
    { mutable Live: bool
      mutable SessionId: int
      mutable Handle: int64
      mutable MediaSession: Session option
      mutable Fence: int64 }

/// Create a `VideoCodecSvc.Ring3MediaWorkerPort` backed by RBT-OS's sandboxed
/// Ring-3 FFmpeg 8.0.1 + libaom (`RBM1` stopped address space) worker.
/// Supports zero-ambient-authority decode for H.264, HEVC, VP9, and AV1.
let createVideoCodecSwWorker (gate: Ring3Gate) (decoder: FrozenBuf) : VideoCodecSvc.Ring3MediaWorkerPort =
    let slots =
        Array.init VideoCodecSvc.MAX_CODEC_SESSIONS (fun _ ->
            { Live = false; SessionId = 0; Handle = 0L; MediaSession = None; Fence = 0L })
    let nextHandle = [| 1L |]
    let findSlot (sid: int) (wh: int64) : int =
        let mutable idx = -1
        let mutable i = 0
        while i < slots.Length && idx < 0 do
            if slots.[i].Live && slots.[i].SessionId = sid && slots.[i].Handle = wh then idx <- i
            i <- i + 1
        idx
    let closeSlotIdx (idx: int) : unit =
        if idx >= 0 && idx < slots.Length && slots.[idx].Live then
            let sl = slots.[idx]
            match sl.MediaSession with
            | Some ms -> close ms
            | None -> ()
            sl.MediaSession <- None
            sl.Live <- false
            sl.SessionId <- 0
            sl.Handle <- 0L
            sl.Fence <- 0L
    { SupportedCodecsMask = VideoCodecWire.CODEC_MASK_ALL
      SupportedModesMask = VideoCodecWire.MODE_MASK_DECODE
      MaxWidth = 8192
      MaxHeight = 4320
      OpenWorkerSession = fun sid _codec _w _h ->
          let mutable freeIdx = -1
          let mutable i = 0
          while i < slots.Length && freeIdx < 0 do
              if not slots.[i].Live then freeIdx <- i
              i <- i + 1
          if freeIdx < 0 then VideoCodecWire.CodecErr VideoCodecWire.PoolExhausted
          else
              let wh = nextHandle.[0]
              nextHandle.[0] <- wh + 1L
              slots.[freeIdx].Live <- true
              slots.[freeIdx].SessionId <- sid
              slots.[freeIdx].Handle <- wh
              slots.[freeIdx].MediaSession <- None
              slots.[freeIdx].Fence <- 0L
              VideoCodecWire.CodecOk wh
      DecodeToOffHeapSurface = fun sid wh _codec _pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow ->
          let idx = findSlot sid wh
          if idx < 0 then VideoCodecWire.CodecErr VideoCodecWire.SessionNotFound
          else
              let sl = slots.[idx]
              let struct (sessionOpt, loanedPages) =
                  match sl.MediaSession with
                  | None ->
                      let struct (msOpt, loaned) = openOffHeapFeed gate decoder bsBuf bsOff bsLen
                      sl.MediaSession <- msOpt
                      struct (msOpt, loaned)
                  | Some ms ->
                      let struct (ok, loaned) = appendOffHeap ms bsBuf bsOff bsLen false
                      if ok then struct (Some ms, loaned)
                      else
                          sl.MediaSession <- None
                          struct (None, 0)
              match sessionOpt with
              | None ->
                  closeSlotIdx idx
                  VideoCodecWire.CodecErr VideoCodecWire.HardwareFault
              | Some ms ->
                  match next ms with
                  | None ->
                      if failed ms then
                          closeSlotIdx idx
                          VideoCodecWire.CodecErr VideoCodecWire.HardwareFault
                      else VideoCodecWire.CodecErr VideoCodecWire.InvalidBitstream
                  | Some frame ->
                      let ok =
                          VideoCodecSvc.convertBgra32ReaderToSurface
                              (fun off -> read32 frame off)
                              frame.Width
                              frame.Height
                              pixFmt
                              outBuf
                              yStride
                              uvRow
                      release frame
                      if not ok then
                          VideoCodecWire.CodecErr VideoCodecWire.InvalidSurfaceLayout
                      else
                          sl.Fence <- sl.Fence + 1L
                          VideoCodecWire.CodecOk
                              { Width = frame.Width
                                Height = frame.Height
                                PixelFormat = pixFmt
                                LoanedInputPages = loanedPages
                                FenceSeq = sl.Fence }
      EncodeFromOffHeapSurface = None
      CloseWorkerSession = fun sid wh ->
          let idx = findSlot sid wh
          if idx >= 0 then closeSlotIdx idx }

/// Convenience wrapper exposing the sandboxed Ring-3 FFmpeg/libaom worker directly
/// as a `VideoCodecSvc.HardwareCodecAdapter` (`BackendKind = SandboxedSw`).
let createVideoCodecSwAdapter (gate: Ring3Gate) (decoder: FrozenBuf) : VideoCodecSvc.HardwareCodecAdapter =
    VideoCodecSvc.createSandboxedSwAdapter (createVideoCodecSwWorker gate decoder)

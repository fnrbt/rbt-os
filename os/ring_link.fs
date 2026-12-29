module RingLink

open Units
open Addr
open Time
open Base
open Page
open Hw
open Rt
open Proc
open UmSection

// A direct ring-3 to ring-3 link: two 16-slot rings in shared pages, and a
// kernel slow path for parking, disconnecting and moving bulk snapshots.
//
// All hosts are pinned to the BSP, as in um_section.fs. Managed host code can
// still be preempted at a safe point unless it holds a spin lock, so all state
// transitions, and each lookup-and-copy of a user page, run under the link lock.
//
// Guest view, 35 pages from the bound address (all NX):
//   0       own control, RW: uint32 head at 0, tail at 64, waiting mask at 128
//   1       peer control, RO
//   2       status, RO: uint32 at 0, nonzero = disconnected; uint32 lane at 4,
//           0 = multiplexed, positive = dedicated to that lane
//   3..18   own transmit slots, RW
//   19..34  peer transmit slots, RO
// Slot: uint32 tag, length, sidecar ticket, reserved, then 4080 data bytes.
//
// The kernel never uses a value from a guest page as an address or an index.
// For a bound end, cursors only decide whether a parked guest may resume. An
// end that is never bound can instead be driven by its kernel host (trySend,
// trySendFrozen, tryRecv): its cursors live in the link page, peer cursors are
// checked against the last ones seen, and a slot length is loaded once and
// bounded before use.

/// Raw kernel address of the link page, with the side (0 or 1) in bit 0. It
/// has no managed references and may cross procs. It is never given to a guest.
[<Measure>] type ringend
type End = int64<ringend>

let pageCount = 35
let slotCount = 16
let maxData = 4080
/// Largest snapshot a guest may create from its own private memory (operation 4).
let maxUserSidecar = 0x400000L
/// Largest snapshot of a kernel-held frozen grant (trySendFrozen), for any caller.
/// A receiver must therefore accept this much, whoever sent it.
let maxFrozenSidecar = 0x1000000L

let private errPerm = -1L
let private errNoTicket = -2L
let private errBadEnd = -9L
let private errAgain = -11L
let private errNoMemory = -12L
let private errFault = -14L
let private errBusy = -16L
let private errInvalid = -22L
let private errClosed = -32L
let private errNoSys = -38L
let private errProtocol = -71L
let private errOverflow = -75L
let private errMessageSize = -90L

// Link page (supervisor only):
//   +0   lock
//   +8   bit per side whose end is still open; the last close frees the link
//   +12  disconnected
//   +16  next sidecar ticket
//   +128 + side * 64: side record
//   +512 frame pointers: control A, control B, status, slots A, slots B
let private openOffset = 8<bytes>
let private closedOffset = 12<bytes>
let private ticketOffset = 16<bytes>
let private framesOffset = 512<bytes>

// Side record
let private waiterOffset = 0<bytes>     // pid parked on this side, or 0
let private buildingOffset = 4<bytes>   // a snapshot is being copied or freed
let private rootOffset = 8<bytes>       // bound root, or null
let private vaOffset = 16<bytes>
let private sidecarOffset = 24<bytes>   // outgoing snapshot, or null
// Kernel-driven end only; the shared copies are never read back.
let private txHeadOffset = 32<bytes>    // own head
let private txTailOffset = 36<bytes>    // last accepted peer tail
let private rxTailOffset = 40<bytes>    // own tail
let private rxHeadOffset = 44<bytes>    // last accepted peer head
let private brokenOffset = 48<bytes>    // the peer broke the protocol; sticky

let private headOffset = 0<bytes>
let private tailOffset = 64<bytes>
let private laneOffset = 4<bytes>       // in the status page

// Slot
let private lengthOffset = 4<bytes>
let private slotTicketOffset = 8<bytes>
let private reservedOffset = 12<bytes>
let private dataOffset = 16<bytes>

let private onBsp () = cpuIndex () = 0
let private stateOf (e: End) : KPtr = kptrOf (int64 e &&& ~~~1L)
let private sideOf (e: End) = int (int64 e &&& 1L)
let private sideRecord state side = kAdd state (128<bytes> + side * 64<bytes>)
let private frameSlot index = framesOffset + index * 8<bytes>
let private frameAt state index = kRdPtr state (frameSlot index)
let private isClosed state = kRd32 state closedOffset <> 0
let private isOpen state side = (kRd32 state openOffset &&& (1 <<< side)) <> 0

// ---- guest mappings ---------------------------------------------------------

// Backing frame for a page of one side's view. Both sides use one layout.
let private frameIndex side page =
    if page = 2 then 2
    elif page < 2 then page ^^^ side
    elif side = 0 then page
    elif page < 3 + slotCount then page + slotCount
    else page - slotCount

let private pageFlags page =
    let writable = page = 0 || (page >= 3 && page < 3 + slotCount)
    umNx ||| umLoan ||| (if writable then 7L else 5L)

let private pageVa (va: UserVa) page = va + int64 page * 4096L * 1L<userva>

// Clear a leaf only while it still holds this link's frame. The host may have
// removed or replaced it, and that must not become a guest-triggered panic.
let private unmapPages state side (root: KPtr) (va: UserVa) count =
    for page = 0 to count - 1 do
        let leaf = umLeafSlot root (pageVa va page)
        if leaf <> kptrNull then
            let entry = kRd64 leaf 0<bytes>
            let frame = int64 (paddrOfKva (frameAt state (frameIndex side page)))
            if (entry &&& 1L) <> 0L && (entry &&& umPageAddressMask) = frame then kWr64 leaf 0<bytes> 0L

/// Pages of a pair, apart from its sidecars.
let internal backingPages = pageCount + 1

// Returns how many pages the allocator took back.
let private freeLink state : int =
    let mutable freed = 0
    for i = 0 to pageCount - 1 do
        let frame = frameAt state i
        if frame <> kptrNull && pageTryFreeK frame then freed <- freed + 1
    if pageTryFreeK state then freed + 1 else freed

// ---- sidecar snapshots ------------------------------------------------------

// Header page: +0 byte length, +8 ticket, +16 pointers to the vectors, which are
// pages of frame pointers. Each vector covers 2 MiB and is allocated on demand.
// Everything here is private to the kernel and is never mapped in any root.
let private snapshotTicketOffset = 8<bytes>
let private vectorsOffset = 16<bytes>
let private vectorFrames = 512
let private maxSnapshotFrames = int (maxFrozenSidecar >>> 12)
let private maxVectors = (maxSnapshotFrames + vectorFrames - 1) / vectorFrames
let private vectorSlot vector = vectorsOffset + vector * 8<bytes>

let private freeSnapshot (header: KPtr) =
    if header <> kptrNull then
        for v = 0 to maxVectors - 1 do
            let vector = kRdPtr header (vectorSlot v)
            if vector <> kptrNull then
                for i = 0 to vectorFrames - 1 do
                    let frame = kRdPtr vector (i * 8<bytes>)
                    if frame <> kptrNull then pageFreeK frame
                pageFreeK vector
        pageFreeK header

let private snapshotFrame header index =
    kRdPtr (kRdPtr header (vectorSlot (index / vectorFrames))) ((index % vectorFrames) * 8<bytes>)

// The header owns each page as soon as it is linked, so a partial snapshot
// is released in the same way as a complete one. An index past the limit is
// refused here too: freeSnapshot would never reach its vector.
let private addSnapshotFrame header index : KPtr =
    if index < 0 || index >= maxSnapshotFrames then kptrNull
    else
        let slot = vectorSlot (index / vectorFrames)
        if kRdPtr header slot = kptrNull then kWrPtr header slot (umTryNewPage ())
        let vector = kRdPtr header slot
        if vector = kptrNull then kptrNull
        else
            let frame = umTryNewPage ()
            if frame <> kptrNull then kWrPtr vector ((index % vectorFrames) * 8<bytes>) frame
            frame

// Caller holds the link lock.
let private detachSidecar state side : KPtr =
    let record = sideRecord state side
    let header = kRdPtr record sidecarOffset
    kWrPtr record sidecarOffset kptrNull
    header

// Caller holds the link lock.
let private findSidecar state side ticket : KPtr =
    let header = kRdPtr (sideRecord state side) sidecarOffset
    if header <> kptrNull && kRd64 header snapshotTicketOffset = ticket then header else kptrNull

// Take a snapshot away from its issuing side, or null if the ticket is not
// pending. The direction stays reserved until releaseSidecar, so the pages of
// one snapshot are gone before the next can be created.
let private claimSidecar state side ticket : KPtr =
    spinLockK state
    let header = findSidecar state side ticket
    if header <> kptrNull then
        detachSidecar state side |> ignore
        kWr32 (sideRecord state side) buildingOffset 1
    spinUnlockK state
    header

// Free a claimed or partly built snapshot (or null), then end the reservation.
let private releaseSidecar state side (header: KPtr) =
    freeSnapshot header
    spinLockK state
    kWr32 (sideRecord state side) buildingOffset 0
    spinUnlockK state

// ---- guest memory -----------------------------------------------------------

let private userLow = 4096L
let private userHigh = 0x7FFFFFFFF000L

let private validRange va length limit =
    length > 0L && length <= limit && va >= userLow && va <= userHigh - length

// Private user leaves only: a loan is shared or borrowed memory, including
// this link's own pages. A destination must also be writable and NX.
let private userPage (root: KPtr) (va: int64) writing : KPtr =
    let leaf = umLeafSlot root (va * 1L<userva>)
    let entry = if leaf = kptrNull then 0L else kRd64 leaf 0<bytes>
    let valid =
        if writing then (entry &&& (umNx ||| umLoan ||| 7L)) = (umNx ||| 7L)
        else (entry &&& (umLoan ||| 5L)) = 5L
    if valid then kvaOfPaddr (paddrOf (entry &&& umPageAddressMask)) else kptrNull

let private writableRange root va length =
    let mutable page = va &&& ~~~4095L
    let mutable ok = true
    while ok && page < va + length do
        ok <- userPage root page true <> kptrNull
        page <- page + 4096L
    ok

// One piece within a single user page. The lock keeps another host of the
// same root from freeing the page between its lookup and the copy.
let private copyPiece state root va (kernel: KPtr) count writing =
    spinLockK state
    let page = userPage root va writing
    if page <> kptrNull then
        let user = kAdd page (int (va &&& 4095L) * 1<bytes>)
        if writing then kCopy user kernel count else kCopy kernel user count
    spinUnlockK state
    page <> kptrNull

let private pieceLength va offset length =
    let user = 4096L - ((va + offset) &&& 4095L)
    let kernel = 4096L - (offset &&& 4095L)
    min (length - offset) (min user kernel)

// ---- operations -------------------------------------------------------------

let private wake pid = if pid > 0 then rtSignalWaiter pid

// Publish the closed state before waking anyone: a woken predicate must see it.
let private disconnect state =
    spinLockK state
    let first = not (isClosed state)
    if first then
        kWr32 state closedOffset 1
        kWr32 (frameAt state 2) 0<bytes> 1
    let a = detachSidecar state 0
    let b = detachSidecar state 1
    let waiterA = kRd32 (sideRecord state 0) waiterOffset
    let waiterB = kRd32 (sideRecord state 1) waiterOffset
    spinUnlockK state
    freeSnapshot a
    freeSnapshot b
    if first then
        wake waiterA
        wake waiterB

// Cursor differences wrap modulo 2^32. A distance above 2^31 is negative here,
// so one signed range check rejects every invalid distance.
let private readiness state side mask =
    if isClosed state then errClosed
    else
        let own = frameAt state side
        let peer = frameAt state (1 - side)
        let sent = kRd32 own headOffset - kRd32 peer tailOffset
        let received = kRd32 peer headOffset - kRd32 own tailOffset
        if sent < 0 || sent > slotCount || received < 0 || received > slotCount then errProtocol
        else
            let readable = if received > 0 then 1L else 0L
            let writable = if sent < slotCount then 2L else 0L
            (readable ||| writable) &&& mask

let private park state side mask =
    if mask < 1L || mask > 3L then errInvalid
    else
        let record = sideRecord state side
        spinLockK state
        let free = kRd32 record waiterOffset = 0
        if free then kWr32 record waiterOffset (int (selfPid ()))
        spinUnlockK state
        if not free then errBusy
        else
            // The waiter is registered before the first check, and the wait
            // rechecks after it publishes its sleep. A notify in between
            // finds either the new cursor or the sleeping waiter.
            let mutable result = readiness state side mask
            while result = 0L do
                Proc.waitUntil (fun () -> readiness state side mask <> 0L) deadlineNever |> ignore
                result <- readiness state side mask
            spinLockK state
            kWr32 record waiterOffset 0
            spinUnlockK state
            result

let private notify state side =
    if isClosed state then errClosed
    else
        wake (kRd32 (sideRecord state (1 - side)) waiterOffset)
        0L

let private fillSnapshot state root (header: KPtr) va length =
    let mutable offset = 0L
    let mutable status = 0L
    while status = 0L && offset < length do
        let index = int (offset >>> 12)
        let within = int (offset &&& 4095L) * 1<bytes>
        let frame = if within = 0<bytes> then addSnapshotFrame header index else snapshotFrame header index
        let count = pieceLength va offset length
        if frame = kptrNull then status <- errNoMemory
        elif isClosed state then status <- errClosed
        elif not (copyPiece state root (va + offset) (kAdd frame within) (int count * 1<bytes>) false) then
            status <- errFault
        else offset <- offset + count
    status

// The same from a frozen buffer. Each copy checks that the calling process holds
// the grant; the pages of the grant itself are never linked into the snapshot.
let private fillFrozenSnapshot state (header: KPtr) (grant: FrozenBuf) length =
    let mutable offset = 0L
    let mutable status = 0L
    while status = 0L && offset < length do
        let frame = addSnapshotFrame header (int (offset >>> 12))
        let count = min (length - offset) 4096L
        if frame = kptrNull then status <- errNoMemory
        elif isClosed state then status <- errClosed
        elif not (bufFrozenCopyOut grant (int offset * 1<bytes>) frame (int count * 1<bytes>)) then
            status <- errFault
        else offset <- offset + count
    status

// Reserve the direction first, so copying needs no long lock hold and a second
// creator cannot exceed the bound of one snapshot. After 0 the caller must fill
// a header and call finishSidecar.
let private reserveSidecar state side =
    let record = sideRecord state side
    spinLockK state
    let admitted =
        if isClosed state then errClosed
        elif kRd32 record buildingOffset <> 0 || kRdPtr record sidecarOffset <> kptrNull then errAgain
        elif kRd64 state ticketOffset > 0xFFFFFFFFL then errOverflow
        else
            kWr32 record buildingOffset 1
            0L
    spinUnlockK state
    admitted

// End the reservation: publish the filled snapshot and return its ticket, or
// free it and return the error. header may be null only if filled is an error.
// A partial snapshot holds the reservation until its last page is freed.
let private finishSidecar state side (header: KPtr) filled length =
    let record = sideRecord state side
    spinLockK state
    let ticket = kRd64 state ticketOffset
    let result =
        if filled <> 0L then filled
        elif isClosed state then errClosed
        elif ticket > 0xFFFFFFFFL then errOverflow
        else
            kWr64 state ticketOffset (ticket + 1L)
            kWr32 header 0<bytes> (int length)
            kWr64 header snapshotTicketOffset ticket
            kWrPtr record sidecarOffset header
            kWr32 record buildingOffset 0
            ticket
    spinUnlockK state
    if result < 0L then releaseSidecar state side header
    result

let private createSidecar state side va length =
    let root = kRdPtr (sideRecord state side) rootOffset
    if root = kptrNull || length <= 0L || length > maxUserSidecar then errInvalid
    elif not (validRange va length maxUserSidecar) then errFault
    else
        let admitted = reserveSidecar state side
        if admitted <> 0L then admitted
        else
            let header = umTryNewPage ()
            let filled = if header = kptrNull then errNoMemory else fillSnapshot state root header va length
            finishSidecar state side header filled length

// length is that of the grant, already checked to be 1..maxFrozenSidecar.
let private createFrozenSidecar state side (grant: FrozenBuf) length =
    let admitted = reserveSidecar state side
    if admitted <> 0L then admitted
    else
        let header = umTryNewPage ()
        let filled = if header = kptrNull then errNoMemory else fillFrozenSnapshot state header grant length
        finishSidecar state side header filled length

let private peekSidecar state owner ticket =
    spinLockK state
    let header = findSidecar state owner ticket
    let result =
        if isClosed state then errClosed
        elif header = kptrNull then errNoTicket
        else int64 (kRd32 header 0<bytes>)
    spinUnlockK state
    result

let private receiveSidecar state side ticket va =
    let root = kRdPtr (sideRecord state side) rootOffset
    let length = peekSidecar state (1 - side) ticket
    if length < 0L then length
    elif root = kptrNull then errInvalid
    elif not (validRange va length maxFrozenSidecar) || not (writableRange root va length) then errFault
    else
        // Claim it only after the destination is known to be good. The issuer
        // may have cancelled meanwhile; tickets are unique, so a match is
        // still the same snapshot with the same length.
        let header = claimSidecar state (1 - side) ticket
        if header = kptrNull then (if isClosed state then errClosed else errNoTicket)
        else
            let mutable offset = 0L
            let mutable ok = true
            while ok && offset < length do
                let count = pieceLength va offset length
                let source = kAdd (snapshotFrame header (int (offset >>> 12))) (int (offset &&& 4095L) * 1<bytes>)
                ok <- copyPiece state root (va + offset) source (int count * 1<bytes>) true
                offset <- offset + count
            releaseSidecar state (1 - side) header
            if ok then length else errFault

let private cancelSidecar state side ticket =
    let header = claimSidecar state side ticket
    if header <> kptrNull then
        releaseSidecar state side header
        0L
    elif isClosed state then errClosed
    else errNoTicket

// ---- kernel-driven end --------------------------------------------------------

let private isBound state side = kRdPtr (sideRecord state side) rootOffset <> kptrNull

// 0 when this end may be used from its host, else a negative error.
let private endStatus state side =
    if state = kptrNull then errBadEnd
    elif not (onBsp ()) then errPerm
    elif not (isOpen state side) then errBadEnd
    else 0L

let private hostStatus state side =
    let status = endStatus state side
    if status <> 0L then status
    elif isBound state side then errInvalid
    elif kRd32 (sideRecord state side) brokenOffset <> 0 then errProtocol
    else 0L

let private breakLink record =
    kWr32 record brokenOffset 1
    errProtocol

// Load each peer cursor once and accept both or neither. A cursor may only
// advance: unread messages never shrink and queued ones never grow. The
// accepted distances are always 0..slotCount, so negative ones fail here too.
let private observe state side =
    let record = sideRecord state side
    let peer = frameAt state (1 - side)
    let head = kRd32 peer headOffset
    let tail = kRd32 peer tailOffset
    let ownHead = kRd32 record txHeadOffset
    let ownTail = kRd32 record rxTailOffset
    let received = head - ownTail
    let queued = ownHead - tail
    if received < kRd32 record rxHeadOffset - ownTail || received > slotCount ||
       queued < 0 || queued > ownHead - kRd32 record txTailOffset then breakLink record
    else
        kWr32 record rxHeadOffset head
        kWr32 record txTailOffset tail
        0L

let private queuedCount record = kRd32 record txHeadOffset - kRd32 record txTailOffset
let private unreadCount record = kRd32 record rxHeadOffset - kRd32 record rxTailOffset

let private hostReadiness state side mask =
    if isClosed state then errClosed
    else
        let status = observe state side
        if status <> 0L then status
        else
            let record = sideRecord state side
            let readable = if unreadCount record > 0 then 1L else 0L
            let writable = if queuedCount record < slotCount then 2L else 0L
            (readable ||| writable) &&& mask

// The cursor store follows the slot stores: the machine intrinsics are never
// reordered by the compiler, and x86 keeps stores in order.
let private publish state side recordCursor sharedCursor =
    let record = sideRecord state side
    let next = kRd32 record recordCursor + 1
    kWr32 record recordCursor next
    kWr32 (frameAt state side) sharedCursor next
    notify state side |> ignore

// 0 when a message of this length can be queued now, else a negative error.
let private sendStatus state side length =
    let status = hostStatus state side
    if status <> 0L then status
    elif length > maxData then errMessageSize
    elif isClosed state then errClosed
    else
        let observed = observe state side
        if observed <> 0L then observed
        elif queuedCount (sideRecord state side) >= slotCount then errAgain
        else 0L

// Only after sendStatus returned 0. This end is the sole producer, so the slot
// stays free until it is published. ticket is 0 for no sidecar.
let private enqueue state side (tag: uint32) (data: byte[]) (ticket: int64) =
    let index = kRd32 (sideRecord state side) txHeadOffset &&& (slotCount - 1)
    let slot = frameAt state (frameIndex side (3 + index))
    kWr32 slot 0<bytes> (int tag)
    kWr32 slot lengthOffset data.Length
    kWr32 slot slotTicketOffset (int ticket)
    kWr32 slot reservedOffset 0
    kCopyArrayBytes (kAdd slot dataOffset) data 0 data.Length
    publish state side txHeadOffset headOffset

let private receiveError status =
    if status = errClosed then "ring link closed"
    elif status = errProtocol then "ring link protocol error"
    elif status = errInvalid then "ring link end is bound to a guest"
    elif status = errPerm then "ring link used off the BSP"
    else "bad ring link end"

// ---- public interface -------------------------------------------------------

/// Allocate a connected pair, or None without memory or off the BSP. The
/// caller must close both ends, including ends that were never bound.
let create () : (End * End) option =
    if not (onBsp ()) then None
    else
        let state = umTryNewPage ()
        if state = kptrNull then None
        else
            let mutable i = 0
            let mutable ok = true
            while ok && i < pageCount do
                let frame = umTryNewPage ()
                if frame = kptrNull then ok <- false
                else
                    kWrPtr state (frameSlot i) frame
                    i <- i + 1
            if not ok then
                freeLink state |> ignore
                None
            else
                kWr32 state openOffset 3
                kWr64 state ticketOffset 1L
                Some (int64 state * 1L<ringend>, (int64 state ||| 1L) * 1L<ringend>)

/// Publish the lane in the status page, which both ends can read and neither
/// can write. Positive only; a new link has lane 0 (multiplexed). Returns false
/// once either end is bound or disconnected.
let setLane (e: End) (lane: int) : bool =
    let state = stateOf e
    if lane <= 0 || endStatus state (sideOf e) <> 0L then false
    elif isClosed state || isBound state 0 || isBound state 1 then false
    else
        kWr32 (frameAt state 2) laneOffset lane
        true

/// Map this end's 35 pages into a stopped root, all or none. An end binds
/// once. The peer cannot use the same root, which would defeat its RO views.
let bind (e: End) (root: KPtr) (va: UserVa) : bool =
    let state = stateOf e
    let offset = int64 va - int64 umUserWindowBase
    if state = kptrNull || root = kptrNull || not (onBsp ()) then false
    elif offset < 0L || offset > pagePdSpanL - int64 pageCount * 4096L || (offset &&& 4095L) <> 0L then false
    elif (hwReadMsr 0xC0000080 &&& 0x800L) = 0L || (kRd64 root 8<bytes> &&& 0x87L) <> 7L then false
    else
        let side = sideOf e
        let record = sideRecord state side
        if not (isOpen state side) || isClosed state || kRdPtr record rootOffset <> kptrNull ||
           kRdPtr (sideRecord state (1 - side)) rootOffset = root then false
        else
            let mutable mapped = 0
            let mutable ok = true
            while ok && mapped < pageCount do
                let frame = paddrOfKva (frameAt state (frameIndex side mapped))
                ok <- umTryMapUserPage root (pageVa va mapped) frame (pageFlags mapped)
                if ok then mapped <- mapped + 1
            if ok then
                kWr64 record vaOffset (int64 va)
                kWrPtr record rootOffset root
            else unmapPages state side root va mapped
            ok

/// Slow path for the host that owns this end. The host chooses the end; it
/// must never come from the guest. Negative results are errno values.
///   1 park: arg = events (1 readable, 2 writable); returns the ready events
///   2 notify the peer
///   3 disconnect both sides without freeing the link
///   4 create a sidecar from guest address arg, length arg2 (1 to
///     maxUserSidecar); returns a ticket
///   5 receive peer ticket arg at guest address arg2; returns the byte count,
///     which is up to maxFrozenSidecar if the peer end is kernel-driven
///   6 byte length of peer ticket arg
///   7 cancel own ticket arg
let call (e: End) (op: int64) (arg: int64) (arg2: int64) : int64 =
    let state = stateOf e
    let side = sideOf e
    if state = kptrNull then errBadEnd
    elif not (onBsp ()) then errPerm
    elif not (isOpen state side) then errBadEnd
    else
        match op with
        | 1L -> park state side arg
        | 2L -> notify state side
        | 3L ->
            disconnect state
            0L
        | 4L -> createSidecar state side arg arg2
        | 5L | 6L | 7L when arg < 1L || arg > 0xFFFFFFFFL -> errInvalid
        | 5L -> receiveSidecar state side arg arg2
        | 6L -> peekSidecar state (1 - side) arg
        | 7L -> cancelSidecar state side arg
        | _ -> errNoSys

/// Nonblocking form of call operation 1, for either end: the ready subset of
/// events (1 readable, 2 writable), 0 if none, or a negative errno. Like park,
/// it reports -32 after a disconnect even if messages are still unread.
let ready (e: End) (events: int) : int =
    let state = stateOf e
    let side = sideOf e
    let status = endStatus state side
    if status <> 0L then int status
    elif events < 1 || events > 3 then int errInvalid
    elif isBound state side then int (readiness state side (int64 events))
    elif kRd32 (sideRecord state side) brokenOffset <> 0 then int errProtocol
    else int (hostReadiness state side (int64 events))

/// Whether a bound end is readable, on any CPU: 1, 0, or a negative errno. It
/// only loads, each cursor once, and grants no other use of a link off the BSP.
/// The caller must have borrowed the end from its BSP host, which may neither
/// close nor rebind it until the loan is returned; the supervision worker's
/// claim is such a loan. One guest of the pair must be stopped, or a moving
/// cursor could look like a protocol error.
let internal borrowedReadable (e: End) : int =
    let state = stateOf e
    let side = sideOf e
    if state = kptrNull || not (isOpen state side) then int errBadEnd
    elif not (isBound state side) then int errInvalid
    else int (readiness state side 1L)

/// True when a receive would not come back empty-handed: a message is waiting,
/// or the link is closed, malformed or not usable, which the receive reports.
let readable (e: End) : bool = ready e 1 <> 0

/// Send one message of at most maxData bytes from an end that is not bound.
/// Returns its length (0 is a valid message), or -11 full, -32 disconnected,
/// -71 the peer broke the protocol (sticky), -90 too long, -22 bound end, or
/// -1/-9 for a wrong CPU or end. One host proc at a time may drive an end.
let trySend (e: End) (tag: uint32) (data: byte[]) : int =
    let state = stateOf e
    let side = sideOf e
    let status = sendStatus state side data.Length
    if status <> 0L then int status
    else
        enqueue state side tag data 0L
        data.Length

/// trySend with a snapshot of a whole frozen buffer (1 byte to maxFrozenSidecar) as
/// the sidecar. The calling process must hold the grant, which it still owns and may
/// release on return. Further results: -11 also while the peer has not consumed
/// the previous sidecar, -12 no memory, -22 also for an empty grant or one not
/// held, and -90 also for a grant that is too long. On any error nothing was
/// published and no snapshot is left behind.
let trySendFrozen (e: End) (tag: uint32) (data: byte[]) (grant: FrozenBuf) : int =
    let state = stateOf e
    let side = sideOf e
    let status = sendStatus state side data.Length
    if status <> 0L then int status
    else
        let length = int64 (bufFrozenLength grant)
        if length <= 0L then int errInvalid
        elif length > maxFrozenSidecar then int errMessageSize
        else
            let ticket = createFrozenSidecar state side grant length
            if ticket < 0L then int ticket
            // A disconnect since then has already freed the snapshot.
            elif isClosed state then int errClosed
            else
                enqueue state side tag data ticket
                data.Length

/// Take one message as (tag, private copy) from an end that is not bound, or
/// Ok None when empty. Messages sent before a disconnect are still delivered,
/// then Error. Invalid cursors, a length above maxData, a nonzero reserved word
/// and any sidecar ticket (this end cannot accept one) are sticky errors; the
/// caller should then close the link.
let tryRecv (e: End) : Result<(uint32 * byte[]) option, string> =
    let state = stateOf e
    let side = sideOf e
    let status = hostStatus state side
    if status <> 0L then Error (receiveError status)
    else
        // Closed before the cursors, so that a final message is not missed.
        let closed = isClosed state
        let observed = observe state side
        let record = sideRecord state side
        if observed <> 0L then Error (receiveError observed)
        elif unreadCount record = 0 then
            if closed then Error (receiveError errClosed) else Ok None
        else
            let index = kRd32 record rxTailOffset &&& (slotCount - 1)
            let slot = frameAt state (frameIndex side (3 + slotCount + index))
            let tag = uint32 (kRd32 slot 0<bytes>)
            let length = kRd32 slot lengthOffset
            let ticket = kRd32 slot slotTicketOffset
            let reserved = kRd32 slot reservedOffset
            if length < 0 || length > maxData || ticket <> 0 || reserved <> 0 then
                Error (receiveError (breakLink record))
            else
                let data = Array.zeroCreate<byte> length
                for i = 0 to length - 1 do
                    data.[i] <- byte (kRd8 slot (dataOffset + i * 1<bytes>))
                publish state side rxTailOffset tailOffset
                Ok (Some (tag, data))

/// Disconnect, wake the peer, and remove this end's mappings. Call once from
/// the owning host, outside call, while its root still exists. The second end
/// to close frees the link, and neither End value may be used after that.
/// Returns how many of the pair's `backingPages` this call gave back.
let internal closeCounted (e: End) : int =
    let state = stateOf e
    if state = kptrNull then 0
    else
        if not (onBsp ()) then kernelPanic "ring link close off BSP"
        let side = sideOf e
        if isOpen state side then
            disconnect state
            let record = sideRecord state side
            let root = kRdPtr record rootOffset
            if root <> kptrNull then
                unmapPages state side root (kRd64 record vaOffset * 1L<userva>) pageCount
                kWrPtr record rootOffset kptrNull
            spinLockK state
            let remaining = kRd32 state openOffset &&& ~~~(1 <<< side)
            kWr32 state openOffset remaining
            spinUnlockK state
            if remaining = 0 then freeLink state else 0
        else 0

/// `closeCounted` without the count.
let close (e: End) : unit = closeCounted e |> ignore

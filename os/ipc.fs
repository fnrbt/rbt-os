[<AutoOpen>]
module Ipc

// ============================================================================
// Ring buffer (physical memory, lock-free SPSC)
// ============================================================================


let ipcSelf () : KPtr = procBlockOf (selfPid ())

let ipcCapStrictOf (pid: int) : int =
    let b = ipcProcOf pid
    if ipcProcOk b then int (overlay<IpcProc> b).CapStrict else 0
let ipcCapImplicitOf (pid: int) : int =
    let b = ipcProcOf pid
    if ipcProcOk b then int (overlay<IpcProc> b).CapImplicit else 0
let ipcCapDeniedOf (pid: int) : int =
    let b = ipcProcOf pid
    if ipcProcOk b then int (overlay<IpcProc> b).CapDenied else 0


// Ring handles (track M, M7a): ringCreate returns a handle, never an address;
// procs pass handles (in msgs, in other rings) and only ipc.fs/proc.fs turn
// one into memory (ringMem). Table entry, 16 bytes: [ring memory: KPtr][gen].
// Handle = (gen <<< 16) ||| idx, gen 1..0x7FFF: never 0, always >= 0x10000.
// Ring memory: a RingHdr, then cap x 32-bit slots, then the creator's spawn
// serial (a spare word) and the reader's serial + 1 (0 = none).
[<Struct; RawOverlay>]
type private RingHdr =
    { mutable Head: int
      mutable Tail: int
      mutable Cap: int
      mutable Waiter: int }
let private ringHdrBytes = 16<bytes>
let private ringSlotBytes = 4<bytes>
let private ringSlotsEnd (cap: int) : int<bytes> = ringHdrBytes + cap * ringSlotBytes
let private ringSpareOff (cap: int) = ringSlotsEnd cap
let private ringOwnerSerialOff (cap: int) = ringSlotsEnd cap + 8<bytes>
let private ringReaderOff (cap: int) = ringSlotsEnd cap + 16<bytes>
let private ringPostLockOff (cap: int) = ringSlotsEnd cap + 24<bytes>
let private ringTailBytes = 32<bytes> + rtWatchBytes
let private ringWriters m cap = kAdd m (ringSlotsEnd cap + 32<bytes>)
let private ringEndpointBytes = 48<bytes>

let private ringTabCap = 4096
let private ringTabEntry = 16<bytes>
let private ringEntGen = 8<bytes>
let private ringEntNext = 12<bytes>
let mutable private ringTab = kptrNull
let mutable private ringTabNext = 0
let mutable private ringTabFree = 0
let mutable private ringTabLock = kptrNull
let mutable ringBadCount = 0

let private ringHIdx (h: int) = h &&& 0x7FFF
let private ringHGen (h: int) = (h >>> 16) &&& 0x7FFF
let private ringEnt (idx: int) : KPtr = kAdd ringTab (idx * ringTabEntry)

let private ringTabInit () =
    if int64 ringTab = 0L then
        let t = pageAllocContiguousK (ringTabCap * ringTabEntry / pageBytes)
        let l = pageAllocK ()
        if int64 t <> 0L && int64 l <> 0L then
            kZero t (ringTabCap * ringTabEntry)
            kZero l pageBytes
            ringTabLock <- l
            ringTab <- t
        else
            if not (kIsNull t) then pageFreeContiguousK t ((ringTabCap * ringTabEntry / pageBytes) * 1<pages>)
            if not (kIsNull l) then pageFreeK l

// The pointer tag is published with the address. The fixed-holder ABI also
// tags the handle so a stale CML operation can report closure, not raw-empty.
let private ringTag (p: KPtr) = int (int64 p &&& 3L)
let private ringIsEndpoint p = ringTag p = 1
let private ringIsBound p = ringTag p = 2
let private ringBoundId (h: int) = h &&& 0x8000 <> 0
let private ringBase p = kAdd p (-(ringTag p) * 1<bytes>)

let private ringLookup (rb: int) : KPtr =
    let idx = ringHIdx rb
    if rb <= 0 || int64 ringTab = 0L || idx >= ringTabNext then kptrNull
    else
        let e = ringEnt idx
        if kRd32 e ringEntGen <> ringHGen rb then kptrNull
        else
            let p = kRdPtr e 0<bytes>
            if ringIsBound p = ringBoundId rb then p else kptrNull

let private ringMem (rb: int) : KPtr =
    let p = ringLookup rb
    if ringTag p = 0 then p else kptrNull

let private ringBad (rb: int) =
    ringBadCount <- ringBadCount + 1
    if ringBadCount <= 16 then
        putS "[RINGCAP] bad ring handle h="
        putd rb
        putS "\n"

let private ringHdr (m: KPtr) : RingHdr = overlay<RingHdr> m
let private ringCapOf (m: KPtr) = (ringHdr m).Cap

// Spawn serial of the running proc: its identity for buf ownership (0 =
// kernel / AP scheduler context; serials never repeat, pids do).
let bufMe () : int =
    let b = ipcSelf ()
    if ipcProcOk b then int (overlay<IpcProc> b).Serial else 0

// Quotas follow a spawn, not its PID. The proc block is cleared before a
// new serial is published. Ring fields are protected by ringTabLock, buffer
// fields by bufLock. Zero limits leave boot services unrestricted.
[<Struct; RawOverlay>]
type private IpcBudget =
    { mutable BufferLimit: int
      mutable BufferPages: int
      mutable HandleLimit: int
      mutable Handles: int
      mutable RingLimit: int
      mutable RingPages: int }

let private ipcBudget block = overlay<IpcBudget> (kAdd block 192<bytes>)

let private ipcPidForSerial serial =
    let mutable pid = 1
    while serial > 0 && pid < rtMaxPids && ipcSerialOfPid pid <> serial do pid <- pid + 1
    if serial > 0 && pid < rtMaxPids then pid else 0

// Fast path: frees normally happen on the allocating process. A final
// release from another process can outlive that allocator and its PID.
let private ipcOwnerBlock serial =
    if serial <= 0 then kptrNull
    else
        let me = ipcSelf ()
        if ipcProcOk me && (overlay<IpcProc> me).Serial = int64 serial then me
        else
            let pid = ipcPidForSerial serial
            if pid = 0 then kptrNull else ipcProcOf pid

let private ipcFits used limit pages = limit = 0 || pages <= limit - used

let private ringTabAddLocked (m: KPtr) : int =
    let idx =
        if ringTabFree <> 0 then
            let i = ringTabFree - 1
            ringTabFree <- kRd32 (ringEnt i) ringEntNext
            i
        elif ringTabNext < ringTabCap then
            let i = ringTabNext
            ringTabNext <- i + 1
            i
        else -1
    if idx >= 0 then
        let e = ringEnt idx
        let oldGen = kRd32 e ringEntGen
        let gen = if oldGen = 0 then 1 else oldGen
        kWrPtr e 0<bytes> m
        kWr32 e ringEntGen gen
        (gen <<< 16) ||| idx ||| (if ringIsBound m then 0x8000 else 0)
    else 0

let private ringPages cap extra =
    (ringSlotsEnd cap + ringTailBytes + extra + pageBytes - 1<bytes>) / pageBytes

let private ringReleasePages m pages = pageFreeContiguousK m (pages * 1<pages>)

let private ringValidCap cap = cap > 1 && cap <= (1 <<< 28) && (cap &&& (cap - 1)) = 0

let private ringAlloc cap extra serial =
    if not (ringValidCap cap) then kptrNull
    else
        let m = pageAllocContiguousK (ringPages cap extra)
        if not (kIsNull m) then
            let mutable r = ringHdr m
            r.Head <- 0
            r.Tail <- 0
            r.Cap <- cap
            r.Waiter <- 0
            kWr64 m (ringSpareOff cap) 0L
            kWr64 m (ringOwnerSerialOff cap) (int64 serial)
            kWr64 m (ringReaderOff cap) 0L
            kWr64 m (ringPostLockOff cap) 0L
            kZero (ringWriters m cap) rtWatchBytes
        m

let ringCreate (cap: int) : int =
    ringTabInit ()
    if kIsNull ringTab then 0
    else
        let m = ringAlloc cap 0<bytes> (bufMe ())
        if kIsNull m then 0
        else
            spinLockK ringTabLock
            let h = ringTabAddLocked m
            spinUnlockK ringTabLock
            if h = 0 then ringReleasePages m (ringPages cap 0<bytes>)
            h

let private ringFreeLocked (idx: int) (m: KPtr) extra =
    let e = ringEnt idx
    let gen0 = kRd32 e ringEntGen + 1
    let gen = if gen0 > 0x7FFF then 1 else gen0
    kWrPtr e 0<bytes> kptrNull
    kWr32 e ringEntGen gen
    kWr32 e ringEntNext ringTabFree
    ringTabFree <- idx + 1
    ringReleasePages m (ringPages (ringCapOf m) extra)

// The raw owner must first stop all users and drain any owned contents.
let private ringFreeRaw (rb: int) =
    if not (kIsNull ringTab) then
        spinLockK ringTabLock
        let m = ringMem rb
        if not (kIsNull m) then ringFreeLocked (ringHIdx rb) m 0<bytes>
        spinUnlockK ringTabLock

let private ringOwnerSerialRaw (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then 0 else int (kRd64 m (ringOwnerSerialOff (ringCapOf m)))

// The reader of a ring registers itself (once, before data flows); bufs sent
// with ringSendBuf are then given to it. -1 = no reader registered.
let ringSetReaderSerial (rb: int) (serial: int) =
    let m = ringMem rb
    if int64 m = 0L then ringBad rb
    else kWr64 m (ringReaderOff (ringCapOf m)) (int64 serial + 1L)
let ringSetReader (rb: int) = ringSetReaderSerial rb (bufMe ())
let private ringReaderSerialRaw (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then -1 else int (kRd64 m (ringReaderOff (ringCapOf m))) - 1

// Low 16 bits: PID. An indexed endpoint reader also supplies a one-based
// source number above it. Only the owning receiver may install a tag.
let ringWaiter (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then 0 else (ringHdr m).Waiter
let private ringSetWaiterRaw (rb: int) (v: int) =
    let m = ringMem rb
    if int64 m <> 0L then
        let mutable r = ringHdr m
        r.Waiter <- v

// The reader and writer each publish and clear only their own registration.
// Recheck readiness after arming; a peer must publish the index before
// looking for a sleeper. Wait cells are stable across context switches.
let private ringSetWriterRaw (rb: int) (pid: int) =
    let m = ringMem rb
    if not (kIsNull m) then kWr32 m (ringSpareOff (ringCapOf m)) pid

let internal sourceBits = 32<bytes>
let ringSignal (waiter: int) =
    if waiter > 0 then
        let pid = waiter &&& 0xffff
        let source = waiter >>> 16
        if source <> 0 then
            kAtomicOr64 (rtWaitCell (pid * 1<pid>)) sourceBits (1L <<< (source - 1))
        rtSignalWaiter pid

let private ringPublished (m: KPtr) =
    dmaRmb ()
    ringSignal (ringHdr m).Waiter

let internal ringWatchWriters rb armed =
    let m = ringMem rb
    if not (kIsNull m) then rtWatchArm (ringWriters m (ringCapOf m)) armed

let private ringSlotWrite (m: KPtr) (i: int) (v: int) = kWr32 m (ringHdrBytes + i * ringSlotBytes) v
let private ringSlotRead (m: KPtr) (i: int) : int = kRd32 m (ringHdrBytes + i * ringSlotBytes)

let private ringTryWriteMem (m: KPtr) (value: int) : int =
    let mutable r = ringHdr m
    let head = r.Head
    let nextHead = (head + 1) &&& (r.Cap - 1)
    if nextHead = r.Tail then 0
    else
        ringSlotWrite m head value
        r.Head <- nextHead
        ringPublished m
        1

let private ringTryWriteRaw (rb: int) (value: int) : int =
    let m = ringMem rb
    if int64 m = 0L then
        ringBad rb
        0
    else ringTryWriteMem m value

// A legacy block queue can have several producers.
let ringTryWriteSerialized (rb: int) (value: int) : int =
    let m = ringMem rb
    if kIsNull m then 0
    else
        let lk = kAdd m (ringPostLockOff (ringCapOf m))
        spinLockK lk
        let posted = ringTryWriteMem m value
        spinUnlockK lk
        posted

let private ringTryReadMem (m: KPtr) : int =
    let mutable r = ringHdr m
    let tail = r.Tail
    if r.Head = tail then -1
    else
        let value = ringSlotRead m tail
        r.Tail <- (tail + 1) &&& (r.Cap - 1)
        dmaRmb ()
        ringSignal (kRd32 m (ringSpareOff r.Cap))
        // A concurrent writer may fill the ring between head sampling
        // and publication of tail. Always inspect the subscriber mask.
        rtWatchWakePublished (ringWriters m r.Cap)
        value

let private ringTryReadRaw (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then
        ringBad rb
        -1
    else ringTryReadMem m

// Capacity in slots and slots in use (producer backpressure), 0 for a bad handle.
let private ringCapacityRaw (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then 0 else (ringHdr m).Cap

let private ringUsedMem m =
    let r = ringHdr m
    (r.Head - r.Tail) &&& (r.Cap - 1)

let private ringUsedRaw (rb: int) : int =
    let m = ringMem rb
    if kIsNull m then 0 else ringUsedMem m

// Several slots in one go (multi-word records, e.g. input events): all
// four or nothing. 1 = written.
let private ringTryWrite4Mem m (a: int) (b: int) (c: int) (d: int) : int =
    let mutable r = ringHdr m
    let head = r.Head
    let mask = r.Cap - 1
    let used = (head - r.Tail) &&& mask
    if used + 4 > mask then 0
    else
        ringSlotWrite m head a
        ringSlotWrite m ((head + 1) &&& mask) b
        ringSlotWrite m ((head + 2) &&& mask) c
        ringSlotWrite m ((head + 3) &&& mask) d
        cpuMfence ()
        r.Head <- (head + 4) &&& mask
        ringPublished m
        1

let private ringTryWrite4Raw (rb: int) (a: int) (b: int) (c: int) (d: int) : int =
    let m = ringMem rb
    if kIsNull m then 0 else ringTryWrite4Mem m a b c d

[<Measure>] type endpointctl
[<Measure>] type sendendpoint
[<Measure>] type recvendpoint
type EndpointCtl = int64<endpointctl>
type SendEndpoint = int64<sendendpoint>
type RecvEndpoint = int64<recvendpoint>

[<Literal>]
let ENDPOINT_CLOSED = -2

// Endpoint metadata shares the ring's allocation, and is only accessible
// while holding ringTabLock. The nonwrapping ticket authenticates an
// incarnation of one right, not the whole ring. Every move changes it.
let private epCtl = 0<bytes>
let private epSend = 4<bytes>
let private epRecv = 8<bytes>
let private epSender = 12<bytes>
let private epReceiver = 16<bytes>
let private epMoveRights = 20<bytes>
let private epPrev = 24<bytes>
let private epResources = 28<bytes>
let private epCarrier = 32<bytes>
let private epMate = 36<bytes>
// One attachment on an otherwise empty lane. Positive = held buffer,
// negative = introduced request ring. Complement the end until the length
// is consumed, so a stray length cannot claim a subsequent record's grant.
let private epRecordGrant = 40<bytes>
let private epRecordEnd = 44<bytes>
let private epFrozen = 1
let private epRegions = 2
let private epRoutes = 4
let private epMark meta flag = kWr32 meta epResources (kRd32 meta epResources ||| flag)
// The ring table's lock page also owns its endpoint bookkeeping.
let private epTicketOff = 8<bytes>
let private epLiveOff = 12<bytes> // intrusive list head: ring slot + 1
let private epSweepOff = 16<bytes>

let private epMeta m = kAdd m (ringSlotsEnd (ringCapOf m) + ringTailBytes)
let private epOwner m = int (kRd64 m (ringOwnerSerialOff (ringCapOf m)))
let private epIdentity rb ticket = (int64 ticket <<< 32) ||| int64 rb
let private epMe () =
    let serial = bufMe ()
    if serial <> 0 || cpuIndex () = 0 then serial else -1

let private epLocate (token: int64) =
    let p = ringLookup (int token)
    if ringIsEndpoint p then kAdd p -1<bytes> else kptrNull

let private epAuthorized (token: int64) right holder =
    let m = epLocate token
    let ticket = int (token >>> 32)
    if kIsNull m || ticket <= 0 then kptrNull
    else
        let meta = epMeta m
        if kRd32 meta right = ticket && kRd32 meta holder = epMe () then m
        else kptrNull

let private ringLinkProtected idx m =
    let first = kRd32 ringTabLock epLiveOff
    kWr32 (epMeta m) epPrev 0
    kWr32 (ringEnt idx) ringEntNext first
    if first <> 0 then
        let p = kRdPtr (ringEnt (first - 1)) 0<bytes>
        kWr32 (epMeta (ringBase p)) epPrev (idx + 1)
    kWr32 ringTabLock epLiveOff (idx + 1)

// Only protected rings have an automatically retired owner. Account the
// full allocation, including the metadata and any partly used last page.
let private protectedPages m = ringPages (ringCapOf m) ringEndpointBytes

let private ringDebit serial pages =
    let block = ipcOwnerBlock serial
    if not (kIsNull block) then
        let mutable q = ipcBudget block
        q.RingPages <- q.RingPages - pages

let private ringCreateProtected cap serial tag =
    let mutable q = ipcBudget (ipcSelf ())
    if not (ringValidCap cap) || not (ipcFits q.RingPages q.RingLimit (ringPages cap ringEndpointBytes)) then 0
    else
        let m = ringAlloc cap ringEndpointBytes serial
        if kIsNull m then 0
        else
            let rb = ringTabAddLocked (kAdd m tag)
            let pages = protectedPages m
            if rb = 0 then ringReleasePages m pages
            else
                if serial > 0 then q.RingPages <- q.RingPages + pages
                ringLinkProtected (ringHIdx rb) m
            rb

let private ringCloseProtected idx m =
    // Wake before returning storage, while exact waiter identities are live.
    let r = ringHdr m
    ringSignal r.Waiter
    ringSignal (kRd32 m (ringSpareOff r.Cap))
    let e = ringEnt idx
    let prev = kRd32 (epMeta m) epPrev
    let next = kRd32 e ringEntNext
    if prev = 0 then kWr32 ringTabLock epLiveOff next
    else kWr32 (ringEnt (prev - 1)) ringEntNext next
    if next <> 0 then
        let p = kRdPtr (ringEnt (next - 1)) 0<bytes>
        kWr32 (epMeta (ringBase p)) epPrev prev
    ringDebit (epOwner m) (protectedPages m)
    ringFreeLocked idx m ringEndpointBytes

let endpointCreate (cap: int) : struct (EndpointCtl * SendEndpoint * RecvEndpoint) =
    let serial = epMe ()
    if serial < 0 || kIsNull ringTab then struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
    else
        spinLockK ringTabLock
        let last = kRd32 ringTabLock epTicketOff
        let rb = if last <= 2147483644 then ringCreateProtected cap serial 1<bytes> else 0
        let ctl = last + 1
        if rb <> 0 then
            kWr32 ringTabLock epTicketOff (last + 3)
            let meta = epMeta (epLocate (int64 rb))
            kWr32 meta epCtl ctl
            kWr32 meta epSend (ctl + 1)
            kWr32 meta epRecv (ctl + 2)
            kWr32 meta epSender serial
            kWr32 meta epReceiver serial
            kWr32 meta epMoveRights 3
            kWr32 meta epResources 0
            kWr32 meta epRecordGrant 0
        spinUnlockK ringTabLock
        if rb = 0 then struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
        else
            struct (epIdentity rb ctl * 1L<endpointctl>,
                    epIdentity rb (ctl + 1) * 1L<sendendpoint>,
                    epIdentity rb (ctl + 2) * 1L<recvendpoint>)

let private epMove (token: int64) (dest: ProcIdentity) keepTransfer right holder mask =
    if kIsNull ringTab then 0L
    else
        let serial = int (int64 dest >>> 32)
        spinLockK ringTabLock
        let m = epAuthorized token right holder
        let last = kRd32 ringTabLock epTicketOff
        let moved =
            if kIsNull m || serial <= 0 || last = 2147483647 ||
               serial <> ipcSerialOfPid (int (procIdentityPid dest)) then 0L
            else
                let meta = epMeta m
                let rights = kRd32 meta epMoveRights
                // A move must not change the recorded author or recipient
                // of words already queued.
                if rights < 0 || rights &&& mask = 0 || ringUsedMem m <> 0 || kRd32 meta epRecordGrant <> 0 then 0L
                else
                    let ticket = last + 1
                    kWr32 ringTabLock epTicketOff ticket
                    kWr32 meta right ticket
                    kWr32 meta holder serial
                    if holder = epReceiver then ringSignal (kRd32 m (ringSpareOff (ringCapOf m)))
                    if not keepTransfer then kWr32 meta epMoveRights (rights &&& ~~~mask)
                    epIdentity (int token) ticket
        spinUnlockK ringTabLock
        moved

let endpointMoveSend (tx: SendEndpoint) dest keepTransfer : SendEndpoint =
    epMove (int64 tx) dest keepTransfer epSend epSender 1 * 1L<sendendpoint>

let endpointMoveRecv (rx: RecvEndpoint) dest keepTransfer : RecvEndpoint =
    epMove (int64 rx) dest keepTransfer epRecv epReceiver 2 * 1L<recvendpoint>

let private epChannel token right holder =
    if kIsNull ringTab then 0L
    else
        spinLockK ringTabLock
        let m = epAuthorized token right holder
        let channel = if kIsNull m then 0L else epIdentity (int token) (kRd32 (epMeta m) epCtl)
        spinUnlockK ringTabLock
        channel

let endpointSendChannel (tx: SendEndpoint) = epChannel (int64 tx) epSend epSender
let endpointRecvChannel (rx: RecvEndpoint) = epChannel (int64 rx) epRecv epReceiver

let private epPeer token right holder peer =
    if kIsNull ringTab then 0
    else
        spinLockK ringTabLock
        let m = epAuthorized token right holder
        let serial = if kIsNull m then 0 else kRd32 (epMeta m) peer
        spinUnlockK ringTabLock
        serial

let endpointReceiverForSend (tx: SendEndpoint) = epPeer (int64 tx) epSend epSender epReceiver
let endpointSenderForRecv (rx: RecvEndpoint) = epPeer (int64 rx) epRecv epReceiver epSender

let private epSendTarget (tx: SendEndpoint) expectedSerial =
    let m = epAuthorized (int64 tx) epSend epSender
    if not (kIsNull m) && expectedSerial > 0 && kRd32 (epMeta m) epReceiver <> expectedSerial then kptrNull
    else m

let private epTrySend (tx: SendEndpoint) expectedSerial value =
    if value < 0 || kIsNull ringTab then ENDPOINT_CLOSED
    else
        spinLockK ringTabLock
        let m = epSendTarget tx expectedSerial
        let rc = if kIsNull m then ENDPOINT_CLOSED else ringTryWriteMem m value
        spinUnlockK ringTabLock
        rc

let endpointSendRoom (tx: SendEndpoint) =
    if kIsNull ringTab then ENDPOINT_CLOSED
    else
        spinLockK ringTabLock
        let m = epAuthorized (int64 tx) epSend epSender
        let room = if kIsNull m then ENDPOINT_CLOSED else ringCapOf m - 1 - ringUsedMem m
        spinUnlockK ringTabLock
        room

let endpointTrySend tx value = epTrySend tx 0 value
let endpointTrySendTo tx expectedSerial value =
    if expectedSerial <= 0 then ENDPOINT_CLOSED else epTrySend tx expectedSerial value

let private epTrySend4 (tx: SendEndpoint) expectedSerial a b c d =
    if a < 0 || kIsNull ringTab then ENDPOINT_CLOSED
    else
        spinLockK ringTabLock
        let m = epSendTarget tx expectedSerial
        let rc = if kIsNull m then ENDPOINT_CLOSED else ringTryWrite4Mem m a b c d
        spinUnlockK ringTabLock
        rc

// Inline bounded control records. Only the nonnegative length is consumed
// by an event; all following words are committed atomically with it. Neither
// a process pointer nor ownership of a heap allocation enters the queue.
let private epWriteBytes m (payload: KPtr) (length: int<bytes>) =
    let mutable r = ringHdr m
    let words = (length + 3<bytes>) / 4<bytes>
    let head = r.Head
    let mask = r.Cap - 1
    let used = (head - r.Tail) &&& mask
    if used + words + 1 > mask then 0
    else
        ringSlotWrite m head (int length)
        let full = length / 4<bytes>
        for i = 0 to full - 1 do
            ringSlotWrite m ((head + 1 + i) &&& mask) (kRd32 payload (i * 4<bytes>))
        if words > full then
            let mutable tail = 0
            for j = 0 to int length % 4 - 1 do
                tail <- tail ||| (kRd8 payload (full * 4<bytes> + j * 1<bytes>) <<< (8*j))
            ringSlotWrite m ((head + 1 + full) &&& mask) tail
        cpuMfence ()
        r.Head <- (head + words + 1) &&& mask
        ringPublished m
        1

let private epAttachRecord m grant =
    let meta = epMeta m
    kWr32 meta epRecordGrant grant
    kWr32 meta epRecordEnd (~~~(ringHdr m).Head)

let private epPublishPair carrier tag target payload length requests replies =
    if kIsNull payload then ringTryWrite4Mem carrier tag target requests replies = 1
    elif ringUsedMem carrier <> 0 || kRd32 (epMeta carrier) epRecordGrant <> 0 then false
    else
        // The last two reserved words are ring names, never endpoint tickets.
        kWr32 payload (length - 8<bytes>) requests
        kWr32 payload (length - 4<bytes>) replies
        if epWriteBytes carrier payload length <> 1 then false
        else
            epAttachRecord carrier (-requests)
            true

// Hand off an idle client pair, including its lifetime, in one ring record.
// Only the owner can introduce a pair; both server halves must already be
// fixed to the same peer. A negative move mask binds acceptance to the
// delivering channel's unique ticket. No PID or ambient connector is exposed.
let private epIntroduce via expectedSerial tag target payload length (requests: SendEndpoint) (replies: RecvEndpoint) =
    spinLockK ringTabLock
    let carrier = epSendTarget via expectedSerial
    let req = epAuthorized (int64 requests) epSend epSender
    let rep = epAuthorized (int64 replies) epRecv epReceiver
    let last = kRd32 ringTabLock epTicketOff
    let mutable sent = false
    if not (kIsNull carrier || kIsNull req || kIsNull rep) && req <> rep && req <> carrier && rep <> carrier &&
       tag >= 0 && last <= 2147483645 && epOwner req = epMe () && epOwner rep = epMe () &&
       ringUsedMem req = 0 && ringUsedMem rep = 0 then
        let dest = kRd32 (epMeta carrier) epReceiver
        let server = kRd32 (epMeta req) epReceiver
        let reqMeta = epMeta req
        let repMeta = epMeta rep
        let pages = protectedPages req + protectedPages rep
        let destPid = ipcPidForSerial dest
        let mutable q = ipcBudget (ipcProcOf destPid)
        if destPid > 0 && dest <> epMe () && server > 0 && server <> dest && server <> epMe () &&
           kRd32 reqMeta epRecordGrant = 0 && kRd32 repMeta epRecordGrant = 0 &&
           ipcFits q.RingPages q.RingLimit pages &&
           kRd32 repMeta epSender = server && kRd32 repMeta epSend <> 0 &&
           kRd32 reqMeta epMoveRights = 1 && kRd32 repMeta epMoveRights = 2 &&
           epPublishPair carrier tag target payload length (int requests) (int replies) then
            ringDebit (epOwner req) pages
            q.RingPages <- q.RingPages + pages
            let pending = -(kRd32 (epMeta carrier) epCtl)
            kWr32 ringTabLock epTicketOff (last + 2)
            kWr64 req (ringOwnerSerialOff (ringCapOf req)) (int64 dest)
            kWr64 rep (ringOwnerSerialOff (ringCapOf rep)) (int64 dest)
            kWr32 reqMeta epSender dest
            kWr32 repMeta epReceiver dest
            kWr32 reqMeta epSend (last + 1)
            kWr32 repMeta epRecv (last + 2)
            kWr32 reqMeta epMoveRights pending
            kWr32 repMeta epMoveRights pending
            kWr32 reqMeta epCarrier (int via)
            kWr32 repMeta epCarrier (int via)
            kWr32 reqMeta epMate (int replies)
            kWr32 repMeta epMate (int requests)
            epMark (epMeta carrier) epRoutes
            sent <- true
    spinUnlockK ringTabLock
    sent

let endpointIntroduce via tag target requests replies =
    epIntroduce via 0 tag target kptrNull 0<bytes> requests replies

let internal endpointIntroduceRecordTo via expectedSerial payload length requests replies =
    expectedSerial > 0 && not (kIsNull payload || kIsNull ringTab) &&
    length >= 20<bytes> && length <= 64<bytes> && int length &&& 3 = 0 &&
    epIntroduce via expectedSerial 0 0 payload length requests replies

// The wire names rings, not rights. Only a pending pair assigned together
// to this recipient on this channel can be converted into endpoint tickets.
let private epAcceptLocked carrier (requestRing: int) (replyRing: int) =
    let req = epLocate (int64 requestRing)
    let rep = epLocate (int64 replyRing)
    let mutable tx = 0L
    let mutable rx = 0L
    if not (kIsNull carrier || kIsNull req || kIsNull rep) && req <> rep then
        let pending = -(kRd32 (epMeta carrier) epCtl)
        let first = kRd32 (epMeta req) epSend
        if first > 0 && kRd32 (epMeta rep) epRecv = first + 1 &&
           kRd32 (epMeta req) epSender = epMe () && kRd32 (epMeta rep) epReceiver = epMe () &&
           kRd32 (epMeta req) epMoveRights = pending && kRd32 (epMeta rep) epMoveRights = pending then
            kWr32 (epMeta req) epMoveRights 1
            kWr32 (epMeta rep) epMoveRights 2
            tx <- epIdentity requestRing first
            rx <- epIdentity replyRing (first + 1)
    struct (tx * 1L<sendendpoint>, rx * 1L<recvendpoint>)

let endpointAccept (via: RecvEndpoint) requestRing replyRing =
    spinLockK ringTabLock
    let carrier = epAuthorized (int64 via) epRecv epReceiver
    let result =
        if kIsNull carrier || kRd32 (epMeta carrier) epRecordGrant = -requestRing then
            struct (0L<sendendpoint>, 0L<recvendpoint>)
        else epAcceptLocked carrier requestRing replyRing
    spinUnlockK ringTabLock
    result

let endpointTrySend4 tx a b c d = epTrySend4 tx 0 a b c d
let endpointTrySend4To tx expectedSerial a b c d =
    if expectedSerial <= 0 then ENDPOINT_CLOSED else epTrySend4 tx expectedSerial a b c d

let endpointTrySendBytesTo (tx: SendEndpoint) expectedSerial (payload: KPtr) (length: int<bytes>) =
    if expectedSerial <= 0 || length <= 0<bytes> || length > 64<bytes> || kIsNull ringTab then ENDPOINT_CLOSED
    else
        spinLockK ringTabLock
        let m = epSendTarget tx expectedSerial
        let result = if kIsNull m then ENDPOINT_CLOSED else epWriteBytes m payload length
        spinUnlockK ringTabLock
        result

let endpointTrySendRecordTo tx expectedSerial payload (length: int<bytes>) =
    if int length &&& 3 <> 0 then ENDPOINT_CLOSED
    else endpointTrySendBytesTo tx expectedSerial payload length

// Read the body after consuming its frame length; a null destination skips
// a complete frame. Even signed body words are ordinary data here.
let private epReadBody m (payload: KPtr) (length: int<bytes>) =
    let words = length / 4<bytes>
    if ringUsedMem m < words then 0
    else
        let mutable r = ringHdr m
        let tail = r.Tail
        let mask = r.Cap - 1
        if not (kIsNull payload) then
            for i = 0 to words - 1 do
                kWr32 payload (i * 4<bytes>) (ringSlotRead m ((tail + i) &&& mask))
        r.Tail <- (tail + words) &&& mask
        ringSignal (kRd32 m (ringSpareOff r.Cap))
        1

let private epRecordValid length =
    length > 0<bytes> && length <= 64<bytes> && int length &&& 3 = 0 && not (kIsNull ringTab)

let endpointReadRecord (rx: RecvEndpoint) (payload: KPtr) (length: int<bytes>) =
    if not (epRecordValid length) then ENDPOINT_CLOSED
    else
        spinLockK ringTabLock
        let m = epAuthorized (int64 rx) epRecv epReceiver
        let result =
            if kIsNull m || kRd32 (epMeta m) epRecordGrant <> 0 then ENDPOINT_CLOSED
            else epReadBody m payload length
        spinUnlockK ringTabLock
        result

let private epReady token right holder sending =
    if kIsNull ringTab then true
    else
        spinLockK ringTabLock
        let m = epAuthorized token right holder
        let ready =
            if kIsNull m then true
            elif sending then ringUsedMem m < ringCapOf m - 1
            else ringUsedMem m <> 0 || kRd32 (epMeta m) epSend = 0
        spinUnlockK ringTabLock
        ready

let private epArm token right holder writer armed =
    if not (kIsNull ringTab) then
        spinLockK ringTabLock
        let m = epAuthorized token right holder
        if not (kIsNull m) then
            let pid = if armed then int (selfPid ()) else 0
            let mutable r = ringHdr m
            if writer then kWr32 m (ringSpareOff r.Cap) pid
            else r.Waiter <- pid
        spinUnlockK ringTabLock

let internal endpointArmSend (tx: SendEndpoint) armed = epArm (int64 tx) epSend epSender true armed
let internal endpointArmRecv (rx: RecvEndpoint) armed = epArm (int64 rx) epRecv epReceiver false armed

// A long-lived single-consumer wait set. Subscribe and check the current
// level under the same lock as publication, including EOF before registration.
let internal endpointWatch (rx: RecvEndpoint) index =
    let pid = selfPid ()
    let tag = int pid ||| ((index + 1) <<< 16)
    spinLockK ringTabLock
    let m = epAuthorized (int64 rx) epRecv epReceiver
    if not (kIsNull m) then
        let mutable r = ringHdr m
        r.Waiter <- tag
    if kIsNull m || ringUsedMem m <> 0 || kRd32 (epMeta m) epSend = 0 then
        kAtomicOr64 (rtWaitCell pid) sourceBits (1L <<< index)
    spinUnlockK ringTabLock

// Fixed two-party rings use the same table and retirement lock as endpoints.
// Their compatibility ABI carries a 32-bit handle (including signed words).
[<Literal>]
let RING_CLOSED = -2

let currentProcIdentity () : ProcIdentity =
    let serial = bufMe ()
    if serial > 0 then procIdentityOf (selfPid ()) serial else 0L<procidentity>

let procIdentityForSerial serial : ProcIdentity =
    let pid = ipcPidForSerial serial
    if pid > 0 then procIdentityOf (pid * 1<pid>) serial else 0L<procidentity>

let private ringIdentitySerial (identity: ProcIdentity) = int (int64 identity >>> 32)
let private ringIdentityLive identity =
    let serial = ringIdentitySerial identity
    serial > 0 && ipcSerialOfPid (int (procIdentityPid identity)) = serial

let private boundWriterOff = 0<bytes>
let private boundReaderOff = 8<bytes>
let private boundMessagesOff = 16<bytes>
let private boundStateOff = 20<bytes>
let private boundCanMove = 1
let private boundStopped = 2
let private boundParty m off = kRd64 (epMeta m) off * 1L<procidentity>
let private boundMessages m = kRd32 (epMeta m) boundMessagesOff <> 0
let private boundWriterOpen m = kRd32 (epMeta m) boundStateOff &&& boundStopped = 0

let private boundLocate rb =
    let p = ringLookup rb
    if ringIsBound p then ringBase p else kptrNull

let private boundAuthorized rb off =
    let m = boundLocate rb
    if not (kIsNull m) && boundParty m off = currentProcIdentity () then m else kptrNull

let private boundMember rb =
    let m = boundLocate rb
    if kIsNull m then kptrNull
    else
        let me = currentProcIdentity ()
        if boundParty m boundReaderOff = me || boundParty m boundWriterOff = me then m else kptrNull

let private boundCreate cap writer reader messages =
    let me = currentProcIdentity ()
    if kIsNull ringTab || me = 0L<procidentity> || (me <> writer && me <> reader) then 0
    else
        spinLockK ringTabLock
        let rb =
            if ringIdentityLive writer && ringIdentityLive reader then ringCreateProtected cap (ringIdentitySerial me) 2<bytes>
            else 0
        if rb <> 0 then
            let meta = epMeta (boundLocate rb)
            kWr64 meta boundWriterOff (int64 writer)
            kWr64 meta boundReaderOff (int64 reader)
            kWr32 meta boundMessagesOff messages
            // A non-owner writer may delegate once, on an empty ring.
            kWr32 meta boundStateOff (if writer <> me then boundCanMove else 0)
        spinUnlockK ringTabLock
        rb

let ringCreateBound cap writer reader = boundCreate cap writer reader 0
let ringCreateBoundMessages cap writer reader = boundCreate cap writer reader 1

let private boundIdentity rb off =
    if not (ringBoundId rb) || kIsNull ringTab then 0L<procidentity>
    else
        spinLockK ringTabLock
        let m = boundMember rb
        let id = if kIsNull m then 0L<procidentity> else boundParty m off
        spinUnlockK ringTabLock
        id

let ringBoundReaderIdentity rb = boundIdentity rb boundReaderOff
let ringBoundWriterIdentity rb = boundIdentity rb boundWriterOff

let ringMoveBoundWriter rb dest =
    if not (ringBoundId rb) || kIsNull ringTab then false
    else
        spinLockK ringTabLock
        let m = boundAuthorized rb boundWriterOff
        let moved =
            not (kIsNull m) && kRd32 (epMeta m) boundStateOff = boundCanMove &&
            ringUsedMem m = 0 && ringIdentityLive dest &&
            ringIdentityLive (boundParty m boundReaderOff) && dest <> currentProcIdentity ()
        if moved then
            let meta = epMeta m
            kWr64 meta boundWriterOff (int64 dest)
            kWr32 meta boundStateOff 0
        spinUnlockK ringTabLock
        moved

// Stop publication without dropping unread values or the original sender
// identity. The owning reader can now drain grants before freeing the ring.
let ringStopBoundWriter rb =
    if not (ringBoundId rb) || kIsNull ringTab then false
    else
        spinLockK ringTabLock
        let m = boundAuthorized rb boundReaderOff
        let valid = not (kIsNull m) && epOwner m = bufMe ()
        if valid then
            kWr32 (epMeta m) boundStateOff boundStopped
            let r = ringHdr m
            let writer = ringSpareOff r.Cap
            ringSignal (kRd32 m writer)
            kWr32 m writer 0
            ringSignal r.Waiter
        spinUnlockK ringTabLock
        valid

// ============================================================================
// Ref-counted message buffers (slab allocator)
// ============================================================================
// Block layout: [refcount:i32][size:i32][payload...] (msgHdrBytes = 8).
// Small messages (<= 1 KiB total) use an arena + free lists (the link is a
// 64-bit word at +0 of a free block); larger ones get dedicated page(s).
let msgHdrBytes = 8<bytes>
let msgSmallMax = 1024<bytes>

// The arena: small blocks are cut from [msgArenaNext, msgArenaEnd); kernel
// init reserves a first run (msgArenaReserve) so early messages do not hit
// the page allocator. The lock word is set by proc.fs perCpuInit.
let mutable msgArenaNext = kptrNull
let mutable msgArenaEnd = kptrNull
let mutable msgAllocLock = kptrNull
// Single-threaded boot may allocate messages before installing SMP locks.
let ipcLock (l: KPtr) = if not (kIsNull l) then spinLockK l
let ipcUnlock (l: KPtr) = if not (kIsNull l) then spinUnlockK l

// Msg handles (track M, M6a; KPtr port M7a): msgAlloc returns a handle, never
// an address. Rings and other procs only ever see handles; msgPayloadK/msgAt
// resolve one in the caller. The table holds the tagged block pointer,
// generation, owner/free link and scoped retirement links out of GC heaps.
// Handle = (gen <<< 16) ||| idx, gen 1..0x7FFF: never 0, never negative,
// always >= 0x10000 (callers tell msgs from small status values with
// `m > 0x10000`, e.g. acpi_svc). Only msgHIdx/msgHGen know the split.
// The small-block free-list heads live in the msgMeta page (128 x 8 bytes).
let msgTabCap = 32768
let private msgTabEntry = 24<bytes>
let private msgEntGen = 8<bytes>
// Free-list link in a free row. In a scoped row: holder serial, or the
// negated handle of the ring that owns a message until its reader pops it.
let private msgEntNext = 12<bytes>
let private msgEntPrevScoped = 16<bytes>
let private msgEntNextScoped = 20<bytes>
let msgMetaSlot (idx: int) : int<bytes> = idx * 8<bytes>
let mutable private msgTab = kptrNull
let mutable private msgMeta = kptrNull
let mutable private msgSink = kptrNull // stand-in for bad *legacy* handles
let mutable private msgTabNext = 0     // next never-used index
let mutable private msgTabFree = 0     // free index + 1 (0 = none)
let mutable private msgTabLive = 0
let mutable private msgTabFull = 0
let mutable private msgBadCount = 0

// Read-only audit counters; a diagnostic must never reset another client's evidence.
let msgLiveCount () = msgTabLive
let msgInvalidCount () = msgBadCount

let private msgHIdx (h: int) = h &&& 0x7FFF
let private msgHGen (h: int) = (h >>> 16) &&& 0x7FFF
let private msgEnt (idx: int) : KPtr = kAdd msgTab (idx * msgTabEntry)
let private msgScopedId h = h &&& 0x8000 <> 0
let private msgScopedPtr (p: KPtr) = int64 p &&& 1L <> 0L
let private msgScopedHeadOff = 2056<bytes>

// under msgAllocLock (or single-threaded boot)
let private msgTabInit () =
    if kIsNull msgTab then
        let m = pageAllocK ()
        let sk = pageAllocK ()
        let t = pageAllocContiguousK (msgTabCap * msgTabEntry / pageBytes)
        if not (kIsNull m) && not (kIsNull sk) && not (kIsNull t) then
            kZero m pageBytes
            kZero sk pageBytes
            kZero t (msgTabCap * msgTabEntry)
            msgMeta <- m
            msgSink <- sk
            msgTab <- t
        else
            if not (kIsNull m) then pageFreeK m
            if not (kIsNull sk) then pageFreeK sk
            if not (kIsNull t) then pageFreeContiguousK t ((msgTabCap * msgTabEntry / pageBytes) * 1<pages>)

let private msgFreeHead (idx: int) : KPtr = kRdPtr msgMeta (msgMetaSlot idx)
let private msgSetFreeHead (idx: int) (v: KPtr) = kWrPtr msgMeta (msgMetaSlot idx) v

let private msgTabTakeNew () : int =
    if msgTabNext < msgTabCap then
        let idx = msgTabNext
        msgTabNext <- idx + 1
        idx
    else -1

let private msgTabTake () : int =
    if msgTabFree <> 0 then
        let idx = msgTabFree - 1
        msgTabFree <- kRd32 (msgEnt idx) msgEntNext
        idx
    else msgTabTakeNew ()

// under msgAllocLock: a handle for block b (0 = table full)
let private msgTabGet (b: KPtr) serial : int =
    let idx = msgTabTake ()
    if idx < 0 then
        msgTabFull <- msgTabFull + 1
        0
    else
        let e = msgEnt idx
        let g0 = kRd32 e msgEntGen
        let g = if g0 = 0 then 1 else g0
        kWr32 e msgEntGen g
        kWr32 e msgEntNext serial
        if serial > 0 then
            let first = kRd32 msgMeta msgScopedHeadOff
            kWr32 e msgEntPrevScoped 0
            kWr32 e msgEntNextScoped first
            if first <> 0 then kWr32 (msgEnt (first - 1)) msgEntPrevScoped (idx + 1)
            kWr32 msgMeta msgScopedHeadOff (idx + 1)
        kWrPtr e 0<bytes> (if serial > 0 then kAdd b 1<bytes> else b)
        msgTabLive <- msgTabLive + 1
        (g <<< 16) ||| idx ||| (if serial > 0 then 0x8000 else 0)

// under msgAllocLock: retire a handle (its gen moves on: stale copies fail)
let private msgTabPut (idx: int) =
    let e = msgEnt idx
    if msgScopedPtr (kRdPtr e 0<bytes>) then
        let prev = kRd32 e msgEntPrevScoped
        let next = kRd32 e msgEntNextScoped
        if prev = 0 then kWr32 msgMeta msgScopedHeadOff next
        else kWr32 (msgEnt (prev - 1)) msgEntNextScoped next
        if next <> 0 then kWr32 (msgEnt (next - 1)) msgEntPrevScoped prev
    kWrPtr e 0<bytes> kptrNull
    let g0 = kRd32 e msgEntGen + 1
    let g = if g0 > 0x7FFF then 1 else g0
    kWr32 e msgEntGen g
    kWr32 e msgEntNext msgTabFree
    msgTabFree <- idx + 1
    msgTabLive <- msgTabLive - 1
    rtWatchChanged rtMaxPids

// Table entry for a handle, kptrNull = out of range (gen not checked).
let private msgEntOf (h: int) : KPtr =
    let idx = msgHIdx h
    if h > 0 && not (kIsNull msgTab) && idx < msgTabNext then msgEnt idx else kptrNull

let private msgLookup h =
    let e = msgEntOf h
    if not (kIsNull e) && kRd32 e msgEntGen = msgHGen h then kRdPtr e 0<bytes> else kptrNull

let private msgHeldLocked h =
    let p = msgLookup h
    if msgScopedPtr p then
        if msgScopedId h && kRd32 (msgEnt (msgHIdx h)) msgEntNext = bufMe () then kAdd p -1<bytes>
        else kptrNull
    elif msgScopedId h then kptrNull
    else p

let private msgBlk h =
    if msgScopedId h then
        ipcLock msgAllocLock
        let b = msgHeldLocked h
        ipcUnlock msgAllocLock
        b
    else
        let p = msgLookup h
        if msgScopedPtr p then kptrNull else p

let msgBad (op: int) (h: int) =
    msgBadCount <- msgBadCount + 1
    if msgBadCount <= 16 then
        putS "[MSGCAP] bad handle op="
        putd op
        putS " h="
        putd h
        putS " serial="
        putd (bufMe ())
        putS "\n"

// Preserve the old audit sink for legacy messages only. Scoped denial
// exposes no storage and cannot alter another operation's result.
let private msgBlkChecked (op: int) (h: int) : KPtr =
    let b = msgBlk h
    if not (kIsNull b) || msgScopedId h then b
    else
        msgBad op h
        msgSink

let msgAlign8 (n: int<bytes>) : int<bytes> = (int n + 7 &&& ~~~7) * 1<bytes>
let msgRefs (b: KPtr) = kRd32 b 0<bytes>
let msgSetRefs (b: KPtr) (n: int) = kWr32 b 0<bytes> n
let msgBlkSize (b: KPtr) = kRd32 b 4<bytes>

let mutable msgPagePool = kptrNull
let mutable msgPagePoolN = 0
let mutable msgPagePoolHits = 0

let msgBlkInit (b: KPtr) (payloadSize: int) : KPtr =
    if not (kIsNull b) then
        msgSetRefs b 1
        kWr32 b 4<bytes> payloadSize
    b

// under msgAllocLock
let msgArenaTake (totalSize: int<bytes>) (payloadSize: int) : KPtr =
    if kIsNull msgArenaNext || kDiff msgArenaEnd msgArenaNext < bytesI64 totalSize then
        let page = pageAllocK ()
        if kIsNull page then kptrNull
        else
            msgArenaNext <- kAdd page totalSize
            msgArenaEnd <- kAdd page pageBytes
            msgBlkInit page payloadSize
    else
        let b = msgArenaNext
        msgArenaNext <- kAdd b totalSize
        msgBlkInit b payloadSize

// Kernel init: a first arena run of `pages` pages.
let msgArenaReserve (pages: int) =
    let k = pageAllocContiguousK pages
    if not (kIsNull k) then
        msgArenaNext <- k
        msgArenaEnd <- kAdd k (pages * pageBytes)

// Free-list slot of a small block size class.
let msgClass (totalSize: int<bytes>) : int = totalSize / 8<bytes> - 1

// under msgAllocLock
let msgAllocSmall (totalSize: int<bytes>) (payloadSize: int) : KPtr =
    let idx = msgClass totalSize
    let head = msgFreeHead idx
    if not (kIsNull head) then
        msgSetFreeHead idx (kRdPtr head 0<bytes>)
        msgBlkInit head payloadSize
    else msgArenaTake totalSize payloadSize

let msgPagesFor (totalSize: int<bytes>) : int = (totalSize + pageBytes - 1<bytes>) / pageBytes

// under msgAllocLock
let msgAllocLarge (totalSize: int<bytes>) (payloadSize: int) : KPtr =
    let pages = msgPagesFor totalSize
    // one-page messages (packets): recycled through a small pool
    // instead of a page alloc + free per packet (track M)
    let pooled = if pages = 1 then msgPagePool else kptrNull
    if not (kIsNull pooled) then
        msgPagePool <- kRdPtr pooled 0<bytes>
        msgPagePoolN <- msgPagePoolN - 1
        msgPagePoolHits <- msgPagePoolHits + 1
    let b = if not (kIsNull pooled) then pooled else pageAllocContiguousK pages
    msgBlkInit b payloadSize

// Messages over 1 KB come straight from the page allocator (see msgAlloc):
// give their pages back. (They used to leak: one page per received packet.)
let msgFreeLarge (b: KPtr) (totalSize: int<bytes>) =
    let pages = msgPagesFor totalSize
    if pages = 1 && msgPagePoolN < 64 then
        kWrPtr b 0<bytes> msgPagePool
        msgPagePool <- b
        msgPagePoolN <- msgPagePoolN + 1
    else pageFreeContiguousK b (pages * 1<pages>)

let msgReleaseSmall (b: KPtr) (totalSize: int<bytes>) =
    let idx = msgClass totalSize
    kWrPtr b 0<bytes> (msgFreeHead idx)
    msgSetFreeHead idx b

let msgTotalFor (payloadSize: int) : int<bytes> = msgAlign8 (msgHdrBytes + payloadSize * 1<bytes>)

// under msgAllocLock: give a block back
let msgFreeBlk (b: KPtr) =
    let totalSize = msgTotalFor (msgBlkSize b)
    if totalSize <= msgSmallMax then msgReleaseSmall b totalSize
    else msgFreeLarge b totalSize

let private msgFreeScoped b =
    kZero (kAdd b msgHdrBytes) (msgBlkSize b * 1<bytes>)
    msgFreeBlk b

// under msgAllocLock: block + handle (0 = out of memory or handles)
let private msgAllocLocked (payloadSize: int) serial : int =
    msgTabInit ()
    // Leave room for both alignment round-ups in msgTotalFor/msgPagesFor.
    if kIsNull msgTab || payloadSize < 0 || payloadSize > 2147483647 - int msgHdrBytes - int pageBytes - 7 then 0
    else
        let totalSize = msgTotalFor payloadSize
        let b = if totalSize <= msgSmallMax then msgAllocSmall totalSize payloadSize else msgAllocLarge totalSize payloadSize
        if kIsNull b then 0
        else
            let h = msgTabGet b serial
            if h = 0 then msgFreeBlk b
            elif serial > 0 then kZero (kAdd b msgHdrBytes) (payloadSize * 1<bytes>)
            h

// Returns a msg handle (> 0x10000), 0 on failure.
let msgAlloc (payloadSize: int) : int =
    ipcLock msgAllocLock
    let h = msgAllocLocked payloadSize 0
    ipcUnlock msgAllocLock
    if h = 0 && baseRaw <> kptrNull then logAnomaly (int (selfPid ())) 3 "[IPC] message allocation failed bytes=" (int64 (max 0 payloadSize))
    h

// A scoped message is exclusive: it can be sent only on a scoped ring,
// cannot be refcount-shared, and belongs to no process while queued.
let msgAllocScoped payloadSize =
    let serial = bufMe ()
    if serial <= 0 then 0
    else
        ipcLock msgAllocLock
        let h = msgAllocLocked payloadSize serial
        ipcUnlock msgAllocLock
        if h = 0 then logAnomaly (int (selfPid ())) 3 "[IPC] scoped message allocation failed bytes=" (int64 (max 0 payloadSize))
        h

// Payload of a msg (unchecked range; hot paths).
let msgPayloadK (msg: int) : KPtr =
    let b = msgBlkChecked 1 msg
    if kIsNull b then kptrNull else kAdd b msgHdrBytes
let msgSize (msg: int) =
    let b = msgBlkChecked 2 msg
    if kIsNull b then 0 else msgBlkSize b
let msgRefCount (msg: int) =
    let b = msgBlkChecked 3 msg
    if kIsNull b then 0 else msgRefs b
// 1 = a live msg handle
let msgValid (msg: int) = if kIsNull (msgBlk msg) then 0 else 1

// Payload bytes [off, off+n) of a live msg, kptrNull = bad handle or range.
let msgAtK (msg: int) (off: int) (n: int) : KPtr =
    let b = msgBlk msg
    if not (kIsNull b) && off >= 0 && n >= 0 && off <= msgBlkSize b - n then kAdd b (msgHdrBytes + off * 1<bytes>)
    else
        msgBad 4 msg
        kptrNull

let msgAddRef (msg: int) =
    ipcLock msgAllocLock
    let b = if msgScopedId msg then kptrNull else msgHeldLocked msg
    if not (kIsNull b) then msgSetRefs b (msgRefs b + 1)
    ipcUnlock msgAllocLock
    if kIsNull b then msgBad 5 msg

// under msgAllocLock: 1 = released, 0 = bad handle
let private msgReleaseLocked (msg: int) : int =
    let b = msgHeldLocked msg
    if kIsNull b then 0
    else
        let rc = msgRefs b - 1
        if rc <= 0 then
            if msgScopedId msg then msgFreeScoped b else msgFreeBlk b
            msgTabPut (msgHIdx msg)
        else msgSetRefs b rc
        1

let msgRelease (msg: int) =
    ipcLock msgAllocLock
    let ok = msgReleaseLocked msg
    ipcUnlock msgAllocLock
    if ok = 0 then msgBad 6 msg

let private msgField msg off size op =
    let b = msgBlkChecked op msg
    if not (kIsNull b) && (not (msgScopedId msg) || (off >= 0 && off <= msgBlkSize b - size)) then
        kAdd b (msgHdrBytes + off * 1<bytes>)
    else kptrNull

let msgWriteI32 (msg: int) (off: int) (v: int) =
    let p = msgField msg off 4 7
    if not (kIsNull p) then kWr32 p 0<bytes> v

let msgReadI32 (msg: int) (off: int) =
    let p = msgField msg off 4 8
    if kIsNull p then 0 else kRd32 p 0<bytes>

let msgWriteI64 (msg: int) (off: int) (v: int) =
    let p = msgField msg off 8 9
    if not (kIsNull p) then kWr64 p 0<bytes> (int64 v)

let msgReadI64 (msg: int) (off: int) =
    let p = msgField msg off 8 10
    if kIsNull p then 0 else int (kRd64 p 0<bytes>)

// Scoped queue ownership changes only while holding ringTabLock followed
// by msgAllocLock. A failed publication makes no ownership change.
let private boundTransfer rb m value =
    let h = ~~~value
    ipcLock msgAllocLock
    let sent =
        if not (msgScopedId h) || kIsNull (msgHeldLocked h) then RING_CLOSED
        else
            kWr32 (msgEnt (msgHIdx h)) msgEntNext (-rb)
            ringTryWriteMem m value
    ipcUnlock msgAllocLock
    sent

let private boundAccept rb value =
    let h = ~~~value
    ipcLock msgAllocLock
    let e = msgEnt (msgHIdx h)
    if not (msgScopedPtr (msgLookup h)) || kRd32 e msgEntNext <> -rb then
        kernelPanic "scoped ring lost message ownership"
    kWr32 e msgEntNext (bufMe ())
    ipcUnlock msgAllocLock

let private boundDiscard rb m =
    if boundMessages m && ringUsedMem m <> 0 then
        ipcLock msgAllocLock
        let mutable r = ringHdr m
        while r.Tail <> r.Head do
            let value = ringSlotRead m r.Tail
            if value < RING_CLOSED then
                let h = ~~~value
                let p = msgLookup h
                let idx = msgHIdx h
                if not (msgScopedPtr p) || kRd32 (msgEnt idx) msgEntNext <> -rb then
                    kernelPanic "scoped ring lost queued message"
                msgFreeScoped (kAdd p -1<bytes>)
                msgTabPut idx
            r.Tail <- (r.Tail + 1) &&& (r.Cap - 1)
        ipcUnlock msgAllocLock

let ringTryWrite rb value =
    if not (ringBoundId rb) then ringTryWriteRaw rb value
    elif kIsNull ringTab || value = -1 || value = RING_CLOSED then RING_CLOSED
    else
        spinLockK ringTabLock
        let m = boundAuthorized rb boundWriterOff
        let result =
            if kIsNull m || not (boundWriterOpen m) || not (ringIdentityLive (boundParty m boundReaderOff)) then RING_CLOSED
            elif ringUsedMem m = ringCapOf m - 1 then 0
            elif boundMessages m && value < RING_CLOSED then boundTransfer rb m value
            else ringTryWriteMem m value
        spinUnlockK ringTabLock
        result

let ringTryRead rb =
    if not (ringBoundId rb) then ringTryReadRaw rb
    elif kIsNull ringTab then RING_CLOSED
    else
        spinLockK ringTabLock
        let m = boundAuthorized rb boundReaderOff
        let result =
            if kIsNull m then RING_CLOSED
            else
                let value = ringTryReadMem m
                if value = -1 && (not (boundWriterOpen m) || not (ringIdentityLive (boundParty m boundWriterOff))) then RING_CLOSED
                else
                    if value < RING_CLOSED && boundMessages m then boundAccept rb value
                    value
        spinUnlockK ringTabLock
        result

let ringTryWrite4 rb a b c d =
    if not (ringBoundId rb) then ringTryWrite4Raw rb a b c d
    elif kIsNull ringTab then RING_CLOSED
    else
        spinLockK ringTabLock
        let m = boundAuthorized rb boundWriterOff
        let result =
            if kIsNull m || boundMessages m || not (boundWriterOpen m) || not (ringIdentityLive (boundParty m boundReaderOff)) ||
               a = -1 || a = RING_CLOSED || b = -1 || b = RING_CLOSED ||
               c = -1 || c = RING_CLOSED || d = -1 || d = RING_CLOSED then RING_CLOSED
            else ringTryWrite4Mem m a b c d
        spinUnlockK ringTabLock
        result

let ringFree rb =
    if not (ringBoundId rb) then ringFreeRaw rb
    elif not (kIsNull ringTab) then
        spinLockK ringTabLock
        let m = boundLocate rb
        if not (kIsNull m) && epOwner m = bufMe () then
            boundDiscard rb m
            ringCloseProtected (ringHIdx rb) m
        spinUnlockK ringTabLock

let ringOwnerSerial rb =
    if not (ringBoundId rb) then ringOwnerSerialRaw rb
    elif kIsNull ringTab then 0
    else
        spinLockK ringTabLock
        let m = boundMember rb
        let owner = if kIsNull m then 0 else epOwner m
        spinUnlockK ringTabLock
        owner

let ringReaderSerial rb =
    if not (ringBoundId rb) then ringReaderSerialRaw rb
    else
        let reader = ringBoundReaderIdentity rb
        if reader = 0L<procidentity> then -1 else ringIdentitySerial reader

let private boundCount rb capacity =
    if kIsNull ringTab then 0
    else
        spinLockK ringTabLock
        let m = boundMember rb
        let count = if kIsNull m then 0 elif capacity then ringCapOf m else ringUsedMem m
        spinUnlockK ringTabLock
        count

let ringUsed rb = if ringBoundId rb then boundCount rb false else ringUsedRaw rb
let ringCapacity rb = if ringBoundId rb then boundCount rb true else ringCapacityRaw rb

let private boundArm rb off pid =
    if not (kIsNull ringTab) && (pid = 0 || (pid &&& 0xffff) = int (selfPid ())) then
        spinLockK ringTabLock
        let m = boundAuthorized rb off
        if not (kIsNull m) then
            let mutable r = ringHdr m
            if off = boundWriterOff then
                if boundWriterOpen m then kWr32 m (ringSpareOff r.Cap) pid
            else r.Waiter <- pid
        spinUnlockK ringTabLock

let ringSetWriter rb pid =
    if ringBoundId rb then boundArm rb boundWriterOff pid else ringSetWriterRaw rb pid

let ringSetWaiterWord rb pid =
    if ringBoundId rb then boundArm rb boundReaderOff pid else ringSetWaiterRaw rb pid

let private boundStatus rb off peer sending =
    if kIsNull ringTab then RING_CLOSED
    else
        spinLockK ringTabLock
        let m = boundAuthorized rb off
        let ready =
            if kIsNull m || not (boundWriterOpen m) || not (ringIdentityLive (boundParty m peer)) then RING_CLOSED
            elif (if sending then ringUsedMem m < ringCapOf m - 1 else ringUsedMem m <> 0) then 1
            else -1
        spinUnlockK ringTabLock
        ready

let private boundReady rb off peer sending = boundStatus rb off peer sending <> -1

let private msgRetireScoped serial =
    if not (kIsNull msgMeta) then
        ipcLock msgAllocLock
        let mutable link = kRd32 msgMeta msgScopedHeadOff
        while link <> 0 do
            let idx = link - 1
            let e = msgEnt idx
            link <- kRd32 e msgEntNextScoped
            if kRd32 e msgEntNext = serial then
                msgFreeScoped (kAdd (kRdPtr e 0<bytes>) -1<bytes>)
                msgTabPut idx
        ipcUnlock msgAllocLock

// ============================================================================
// Bufs: page-granular, ref-counted, out-of-heap bulk data (track M)
// ============================================================================
// Bulk data (pixels, disk blocks, file contents, packets) never lives in a GC
// heap. A buf is a page allocation owned by a global table and named
// by a handle = (gen << 12) | index (legacy generations are randomized;
// private roots and region tokens occupy disjoint generation ranges).
// A handle can go through rings, be checked (stale/forged
// handles fail), and be mapped into a ring-3 page table. Every reference has
// an owning proc (capabilities, below): only holders may use a buf.
//   bufAlloc bytes -> handle (refcount 1; 0 = out of memory)
//   bufRetain h / bufRelease h         refcount; 0 -> pages back to the pool
//   bufAddrPtr h  (trusted native code / DMA), bufLen, bufCap, bufSetLen
//   bufRd8/32/64, bufWr8/32/64         bounds-checked accessors
//   bufCopy dst doff src soff n        counted (bufCopiedBytes) bulk copy
//   bufMetaGet h k / bufMetaSet h k v  two metadata words (k = 0..1)
//   bufHold h -> BufRef                GC'd owner: a cleaner releases h when
//                                      the BufRef dies or its proc exits
// Passing a buf to another proc is explicit: bufGive / bufShare + bufTake
// on the other side (ringSendBuf for a ring with a registered reader). The pool keeps freed runs per size class so hot paths do not hit
// the page allocator.

[<Literal>]
let bufMax = 4096
[<Literal>]
let bufEntry = 64
[<Literal>]
let bufOrders = 15          // 1 .. 16384 pages (64 MiB: up to a 5120x2880 5K XRGB frame)

// One buf table entry (bufEntry = 64 bytes).
[<Struct; RawOverlay>]
type BufEnt =
    { mutable Mem: KPtr         // run base, or the chunk-list page of a scatter buf
      mutable Order: int        // run order (contiguous) / bufSgOrder (scatter)
      mutable Refs: int         // reference count (0 = free entry)
      mutable Len: int          // bytes in use (bufSetLen)
      mutable Gen: int          // handle generation
      mutable NextFree: int     // allocator's spawn serial while live, free-list link otherwise
      mutable Private: int     // never exported by the whole-buffer protocol
      mutable Meta0: int64      // bufMetaGet/Set k = 0
      mutable Meta1: int64      //                k = 1
      mutable Holders: int      // holder list head (index + 1)
      mutable PrivateGen: int  // last private generation, even after a legacy use
      mutable SgN: int          // chunk count (0 = contiguous)
      mutable CapPages: int }   // capacity in pages

let mutable bufTable = kptrNull
let mutable bufLock = kptrNull
let mutable bufFreeIdx = 0     // free-entry list head (index + 1; 0 = empty)
let mutable bufNextIdx = 1     // never-used entries start here (0 is invalid)
let mutable bufPool = kptrNull // bufOrders heads (+o*8), then counts (+128+o*8)
let mutable bufLive = 0
let mutable bufPeak = 0
let mutable bufPagesLive = 0
let mutable bufAllocs = 0
let mutable bufPoolHits = 0
let mutable bufPageAllocs = 0
let mutable bufBadHandle = 0
let mutable bufOob = 0
let mutable bufCopiedBytes = 0
let mutable bufCopies = 0
let mutable bufPoolKeep = 64   // max cached runs per order

let bufEntBytes = 64<bytes>
let bufE (idx: int) : KPtr = kAdd bufTable (idx * bufEntBytes)
let bufEnt (e: KPtr) : BufEnt = overlay<BufEnt> e
let bufIdxOf (e: KPtr) : int = int (kDiff e bufTable / bytesI64 bufEntBytes)

// --- Capabilities: who holds a reference --------------------------------------
// Every reference has an owner: held references are keyed by proc serial;
// pending grants are keyed by recipient and grantor serial. A grantor may
// undo only its own undelivered grant. A proc may only use, retain, release or pass on
// a buf it holds (or was given). Passing is explicit:
//   bufGiveTo h ser   my reference -> a pending grant for proc `ser`
//   bufShareTo h ser  an extra reference for `ser` (I keep mine)
//   bufTake h         turn a grant to me into a held reference (1 = ok)
// (bufGive / bufShare h pid in proc.fs; ringSendBuf gives to a ring's reader).
// A use without a reference is a capability violation: counted per proc and
// globally, the first bufCapLogMax logged as [BUFCAP] lines. bufCapMode:
//   1 = audit: the violation is carried out as the implicit transfer the old
//       model meant (books stay balanced: the reference moves from a holder)
//   2 = enforce: denied (returns 0 / does nothing), never dereferenced.
// A proc that has converted calls bufCapStrict (): its own violations are
// denied even in audit mode and logged as STRICT (the gate fails on those).
// Identity is the spawn serial (bufMe), so a reused pid never inherits refs.
[<Literal>]
let bufHMax = 16384
[<Literal>]
let bufHEnt = 32

// One holder record (bufHEnt = 32 bytes).
[<Struct; RawOverlay>]
type BufHolder =
    { mutable Next: int         // next record of the buf (index + 1)
      mutable BufIdx: int
      mutable Serial: int64     // owning proc's spawn serial (bufBearer = anyone)
      mutable Held: int
      mutable Pend: int         // grants not yet taken
      mutable Grantor: int }    // -2 held; below -2 reserved for a specific endpoint; otherwise sender

let mutable bufHTab = kptrNull
let mutable bufHFree = 0       // free record list (index + 1)
let mutable bufHNext = 1       // never-used records start here
let mutable bufHLive = 0
let mutable bufHFails = 0      // holder pool exhausted
let mutable bufCapMode = 2
let bufCapSetMode (mode: int) = if mode = 1 || mode = 2 then bufCapMode <- mode
let mutable bufCapImplicit = 0
let mutable bufCapDenied = 0
let mutable bufCapStrictEv = 0
let mutable bufCapLogged = 0
let mutable bufCapBearer = 0   // bufs sent on rings with no registered reader
let mutable bufCapLogMax = 64
let mutable bufGenSeed = 0L
let bufBearer = -1             // pending grant anyone may take (ring w/o reader)
let private bufHeldKey = -2
let private bufDmaOwner = -3   // hardware DMA pin owner (immune to proc bufCapSweep)

let bufHEntBytes = 32<bytes>
let bufHR (i: int) : KPtr = kAdd bufHTab (i * bufHEntBytes)
let bufHRec (a: KPtr) : BufHolder = overlay<BufHolder> a
let bufHIdxOf (a: KPtr) : int = int (kDiff a bufHTab / bytesI64 bufHEntBytes)
let bufHeld (a: KPtr) = (bufHRec a).Held
let bufPend (a: KPtr) = (bufHRec a).Pend
let bufHSetHeld (a: KPtr) (v: int) =
    let mutable r = bufHRec a
    r.Held <- v
let bufHSetPend (a: KPtr) (v: int) =
    let mutable r = bufHRec a
    r.Pend <- v
let bufHNextOf (a: KPtr) = (bufHRec a).Next
let bufHSetNext (a: KPtr) (v: int) =
    let mutable r = bufHRec a
    r.Next <- v
let bufHSerial (a: KPtr) : int = int (bufHRec a).Serial
let bufEHolders (e: KPtr) = (bufEnt e).Holders
let bufESetHolders (e: KPtr) (v: int) =
    let mutable b = bufEnt e
    b.Holders <- v

// The running proc's capability fields (IpcProc; kernel: none).
let bufMeStrict () : int =
    let b = ipcSelf ()
    if ipcProcOk b then int (overlay<IpcProc> b).CapStrict else 0
let bufMePid () : int =
    let b = ipcSelf ()
    if ipcProcOk b then int (overlay<IpcProc> b).Pid else 0
let bufMeSetStrict (v: int64) =
    let b = ipcSelf ()
    if ipcProcOk b then
        let mutable r = overlay<IpcProc> b
        r.CapStrict <- v
let bufMeImplicit () =
    let b = ipcSelf ()
    if ipcProcOk b then
        let mutable r = overlay<IpcProc> b
        r.CapImplicit <- r.CapImplicit + 1L
let bufMeDenied () =
    let b = ipcSelf ()
    if ipcProcOk b then
        let mutable r = overlay<IpcProc> b
        r.CapDenied <- r.CapDenied + 1L

// This proc follows the capability rules: enforce them for it.
let bufCapStrict () = bufMeSetStrict 1L

// Self-tests that provoke violations on purpose: enforced, not STRICT.
let bufCapEnforceTest () = bufMeSetStrict 2L

let private bufHFind (e: KPtr) (ser: int) (key: int) : KPtr =
    let mutable i = bufEHolders e
    let mutable r = kptrNull
    while i <> 0 && kIsNull r do
        let a = bufHR (i - 1)
        if bufHSerial a = ser && (bufHRec a).Grantor = key then r <- a
        else i <- bufHNextOf a
    r

let private bufHFindPending (e: KPtr) (ser: int) : KPtr =
    let mutable i = bufEHolders e
    let mutable r = kptrNull
    while i <> 0 && kIsNull r do
        let a = bufHR (i - 1)
        if bufHSerial a = ser && bufPend a > 0 && (bufHRec a).Grantor >= bufBearer then r <- a
        else i <- bufHNextOf a
    r

let bufHNewIdx () : int =
    if bufHFree <> 0 then
        let f = bufHFree - 1
        bufHFree <- bufHNextOf (bufHR f)
        f
    elif bufHNext < bufHMax then
        let f = bufHNext
        bufHNext <- f + 1
        f
    else -1

let private bufHAdd (e: KPtr) (ser: int) (key: int) : KPtr =
    let i = bufHNewIdx ()
    if i < 0 then
        bufHFails <- bufHFails + 1
        kptrNull
    else
        let a = bufHR i
        let mutable r = bufHRec a
        r.Next <- bufEHolders e
        r.BufIdx <- bufIdxOf e
        r.Serial <- int64 ser
        r.Held <- 0
        r.Pend <- 0
        r.Grantor <- key
        bufESetHolders e (i + 1)
        bufHLive <- bufHLive + 1
        a

let private bufHGet (e: KPtr) (ser: int) (key: int) : KPtr =
    let a = bufHFind e ser key
    if not (kIsNull a) then a else bufHAdd e ser key

let bufHFreeRec (a: KPtr) =
    bufHSetNext a bufHFree
    bufHFree <- bufHIdxOf a + 1
    bufHLive <- bufHLive - 1

// Unlink + free a record that holds nothing any more.
let bufHDrop (e: KPtr) (a: KPtr) =
    if not (kIsNull a) && bufHeld a = 0 && bufPend a = 0 then
        let ai = bufHIdxOf a + 1
        if bufEHolders e = ai then bufESetHolders e (bufHNextOf a)
        else
            let mutable p = bufHR (bufEHolders e - 1)
            while bufHNextOf p <> ai && bufHNextOf p <> 0 do
                p <- bufHR (bufHNextOf p - 1)
            if bufHNextOf p = ai then bufHSetNext p (bufHNextOf a)
        bufHFreeRec a

// All records of a buf being freed
let bufHFreeAll (e: KPtr) =
    let mutable i = bufEHolders e
    while i <> 0 do
        let a = bufHR (i - 1)
        i <- bufHNextOf a
        bufHFreeRec a
    bufESetHolders e 0

// Implicit-transfer donor: another holder, a pending grant first.
let bufHScore (a: KPtr) (me: int) : int =
    if bufHSerial a = me then 0
    elif bufPend a > 0 then 2
    elif bufHeld a > 0 then 1
    else 0

let bufHDonor (e: KPtr) (me: int) : KPtr =
    let mutable i = bufEHolders e
    let mutable best = kptrNull
    let mutable bs = 0
    while i <> 0 do
        let a = bufHR (i - 1)
        let sc = bufHScore a me
        if sc > bs then
            best <- a
            bs <- sc
        i <- bufHNextOf a
    best

let private bufHDec (e: KPtr) (a: KPtr) =
    if bufHeld a > 0 then bufHSetHeld a (bufHeld a - 1)
    else bufHSetPend a (bufPend a - 1)
    bufHDrop e a

let private bufHOwned (e: KPtr) (ser: int) : KPtr =
    let a = bufHFind e ser bufHeldKey
    if not (kIsNull a) then a else bufHFindPending e ser

let bufOpName (op: int) =
    if op = 1 then "use"
    elif op = 2 then "retain"
    elif op = 3 then "release"
    elif op = 4 then "give"
    elif op = 5 then "share"
    elif op = 6 then "take"
    else "send"

let bufCapLog (kind: string) (op: int) (h: int) (e: KPtr) =
    if bufCapLogged < bufCapLogMax then
        bufCapLogged <- bufCapLogged + 1
        let d = if not (kIsNull e) then bufHDonor e (bufMe ()) else kptrNull
        putS "[BUFCAP] "
        putS kind
        putS " op="
        putS (bufOpName op)
        putS " h="
        putx h
        putS " pid="
        putd (bufMePid ())
        putS " serial="
        putd (bufMe ())
        putS " holder-serial="
        putd (if not (kIsNull d) then bufHSerial d else -2)
        nl ()

// A use without a reference. 1 = carry out as an implicit transfer (audit),
// 0 = denied. take: a converted receiver of an unconverted sender's buf is
// not its fault, so a strict proc's take falls back to the implicit
// transfer. Strict level 2 (bufCapEnforceTest, self-tests) denies
// everything and logs "denied (test)" rather than STRICT.
let bufCapViolation (op: int) (h: int) (e: KPtr) : int =
    let lvl = bufMeStrict ()
    let strict = if op = 6 && lvl = 1 then 0 else lvl
    if bufCapMode = 2 || strict >= 1 then
        bufCapDenied <- bufCapDenied + 1
        bufMeDenied ()
        if strict = 1 then
            bufCapStrictEv <- bufCapStrictEv + 1
            bufCapLog "STRICT denied" op h e
        elif strict = 2 then bufCapLog "denied (test)" op h e
        else bufCapLog "denied" op h e
        0
    else
        bufCapImplicit <- bufCapImplicit + 1
        bufMeImplicit ()
        bufCapLog "implicit" op h e
        1

// May the running proc touch buf entry e? (holds it or was given it)
let private bufIsPrivate (e: KPtr) = (bufEnt e).Private = 1
let private bufHeldBy (e: KPtr) (ser: int) =
    not (kIsNull (bufHFind e ser bufHeldKey))

let bufCanUse (e: KPtr) (h: int) : int =
    if bufIsPrivate e then (if bufHeldBy e (bufMe ()) then 1 else 0)
    elif not (kIsNull (bufHOwned e (bufMe ()))) then 1
    else bufCapViolation 1 h e

let private bufPrivateGenBit = 0x40000
let private bufRegionGenBit = 0x60000
let private bufScopedGenMask = 0x1FFFF
let private bufGenMask = 0x3FFFF

let bufGenNext (old: int) : int =
    if bufGenSeed = 0L then bufGenSeed <- int64 (cycles ()) ||| 1L
    let mutable x = bufGenSeed
    x <- x ^^^ (x <<< 13)
    x <- x ^^^ (x >>> 7)
    x <- x ^^^ (x <<< 17)
    bufGenSeed <- x
    let g = int ((x >>> 23) &&& int64 bufGenMask)
    let prev = old &&& bufGenMask
    if g = 0 || g = prev then (if prev = bufGenMask then 1 else prev + 1) else g


// SMP: one-time setup of shared runtime state (buf table, cleaner-cell stub,
// GC shim, RFLAGS stub, spawn lock) runs under ipcInitLock and re-checks its
// guard inside, so two CPUs can't both initialise (the second would replace
// a live table). The locks live in the per-CPU lock page (perCpuInit); before
// that, the null lock is a no-op and boot is single-threaded.
let mutable ipcInitLock = kptrNull

// Region grants are terminal: only a backing owner can issue one, and a
// receiver gets byte access (never a raw buffer handle, address or mapping).
// The table is kernel resource bookkeeping, protected by bufLock. If a
// connection closes while both peers stay live, only pending grants are
// discarded; accepted grants last until release, revocation or peer death.
[<Measure>]
type bufregion
[<Measure>]
type bufrights

let bufRegionRead = 1<bufrights>
let bufRegionWrite = 2<bufrights>
let bufRegionReadWrite = 3<bufrights>

[<Struct; RawOverlay>]
type private BufRegionEntry =
    { mutable Channel: int64
      mutable Issuer: int
      mutable Receiver: int
      mutable Backing: int
      mutable Offset: int<bytes>
      mutable Length: int<bytes>
      mutable Access: int<bufrights>
      mutable Generation: int
      mutable State: int        // 0 free, 1 pending, 2 accepted
      mutable Next: int
      mutable Pad: int }

let private bufRegionSlots = 4096
let private bufRegionStride = 48<bytes>
let mutable private bufRegionTable = kptrNull
let mutable private bufRegionNext = 1
let mutable private bufRegionFree = 0
let private bufRegionRecord i =
    overlay<BufRegionEntry> (kAdd bufRegionTable (i * bufRegionStride))

let bufInit () =
    ipcLock ipcInitLock
    if kIsNull bufTable then
        let t = pageAllocContiguousK (bufMax * bufEntry / 4096)
        let pl = pageAllocContiguousK 1
        let ht = pageAllocContiguousK (bufHMax * bufHEnt / 4096)
        let regions = pageAllocContiguousK (bufRegionSlots * bufRegionStride / pageBytes)
        if not (kIsNull t) && not (kIsNull pl) && not (kIsNull ht) && not (kIsNull regions) then
            kZero t (bufMax * bufEntBytes)
            kZero pl pageBytes
            kZero regions (bufRegionSlots * bufRegionStride)
            bufLock <- kAdd pl 2048<bytes>
            bufPool <- pl
            bufHTab <- ht
            bufRegionTable <- regions
            bufTable <- t
        else
            // No partially initialized tables may survive an allocation failure.
            if not (kIsNull t) then pageFreeContiguousK t ((bufMax * bufEntBytes / pageBytes) * 1<pages>)
            if not (kIsNull pl) then pageFreeK pl
            if not (kIsNull ht) then pageFreeContiguousK ht ((bufHMax * bufHEntBytes / pageBytes) * 1<pages>)
            if not (kIsNull regions) then pageFreeContiguousK regions ((bufRegionSlots * bufRegionStride / pageBytes) * 1<pages>)
    ipcUnlock ipcInitLock

// A hosted instance may tighten, never lift, its budgets. Existing charges
// remain in force. Allocation denial is local, not a system pressure event.
let ipcLimitCurrent bufferPages handles ringPages =
    if bufferPages <= 0 || handles <= 0 || ringPages <= 0 || bufMe () <= 0 then kernelPanic "invalid IPC budget"
    spinLockK ringTabLock
    ipcLock bufLock
    let mutable q = ipcBudget (ipcSelf ())
    if q.BufferLimit = 0 || bufferPages < q.BufferLimit then q.BufferLimit <- bufferPages
    if q.HandleLimit = 0 || handles < q.HandleLimit then q.HandleLimit <- handles
    if q.RingLimit = 0 || ringPages < q.RingLimit then q.RingLimit <- ringPages
    ipcUnlock bufLock
    spinUnlockK ringTabLock

let ipcScopedPages identity =
    spinLockK ringTabLock
    ipcLock bufLock
    let result =
        if not (ringIdentityLive identity) then struct (0, 0)
        else
            let q = ipcBudget (procBlockOf (procIdentityPid identity))
            struct (q.BufferPages, q.RingPages)
    ipcUnlock bufLock
    spinUnlockK ringTabLock
    result

let bufOrderOf (pages: int) =
    let mutable o = 0
    while (1 <<< o) < pages do o <- o + 1
    o

let bufPoolHeadOff (o: int) : int<bytes> = o * 8<bytes>
let bufPoolCountOff (o: int) : int<bytes> = 128<bytes> + o * 8<bytes>
let bufPoolHead (o: int) : KPtr = kRdPtr bufPool (bufPoolHeadOff o)
let bufPoolSetHead (o: int) (k: KPtr) = kWrPtr bufPool (bufPoolHeadOff o) k
let bufPoolCount (o: int) : int = int (kRd64 bufPool (bufPoolCountOff o))
let bufPoolSetCount (o: int) (n: int) = kWr64 bufPool (bufPoolCountOff o) (int64 n)

let mutable bufLowWaterPages = 2048     // 8 MiB
let mutable bufGcEpoch = 0
let mutable private bufUnderPressure = false
let mutable bufPressGcs = 0

let bufPagesFree (run: KPtr) (pages: int) =
    pageFreeContiguousK run (pages * 1<pages>)

let private bufPoolDrainLocked () =
    let mutable freed = 0
    for o = 0 to bufOrders - 1 do
        let mutable head = bufPoolHead o
        if not (kIsNull head) then
            freed <- freed + (bufPoolCount o <<< o)
            while not (kIsNull head) do
                let next = kRdPtr head 0<bytes>
                bufPagesFree head (1 <<< o)
                head <- next
            bufPoolSetHead o kptrNull
            bufPoolSetCount o 0
    freed

// The cache holds physically allocated runs. An empty size class need
// not mean exhaustion; other classes may be pinning a suitable extent.
let private bufFreshRun pages =
    let first = pageAllocContiguousK pages
    if kIsNull first && bufPoolDrainLocked () > 0 then pageAllocContiguousK pages
    else first

// Pages for one run of order o: pool first, page allocator otherwise.
let bufRunGet (o: int) : KPtr =
    let head = bufPoolHead o
    if not (kIsNull head) then
        bufPoolSetHead o (kRdPtr head 0<bytes>)
        bufPoolSetCount o (bufPoolCount o - 1)
        bufPoolHits <- bufPoolHits + 1
        head
    else
        bufPageAllocs <- bufPageAllocs + 1
        bufFreshRun (1 <<< o)

// Runs cached per order: bufPoolKeep for small runs, fewer for big ones
// (at most ~8 MiB cached per order above 128 KiB).
let bufKeepFor (o: int) =
    if o <= 5 then bufPoolKeep
    elif o >= 13 then 0
    else
        let k = 2048 >>> o
        if k < 1 then 1 else k

let bufRunPut (o: int) (run: KPtr) =
    let n = bufPoolCount o
    if n < bufKeepFor o && pageFreeCount () >= bufLowWaterPages then
        kWrPtr run 0<bytes> (bufPoolHead o)
        bufPoolSetHead o run
        bufPoolSetCount o (n + 1)
    else bufPagesFree run (1 <<< o)

let bufEntryGet () : int =
    if bufFreeIdx <> 0 then
        let i = bufFreeIdx - 1
        bufFreeIdx <- (bufEnt (bufE i)).NextFree
        i
    elif bufNextIdx < bufMax then
        let i = bufNextIdx
        bufNextIdx <- i + 1
        i
    else 0

// --- Large bufs ---------------------------------------------------------------
// One handle for any size up to bufMaxBytes. Up to 16 MiB a buf is one
// physically contiguous run when the page allocator has one; otherwise (or
// above 16 MiB) it is a scatter list of 2 MiB contiguous chunks (the last
// one smaller) behind the same handle. Entry: Mem = chunk-list page (8-byte
// words: chunk address | order), SgN = chunk count, CapPages = capacity.
// Contiguous: SgN = 0. Accessors work on both; bufAddrPtr is only for
// contiguous bufs (0 for a scatter buf): DMA / GPU code walks the chunks
// (bufChunks / bufChunkAddr / bufChunkBytes) or pages (bufPageAddr).
[<Literal>]
let bufSgOrder = 9             // 2 MiB chunks
[<Literal>]
let bufSgMax = 512             // chunks per buf: 1 GiB
let bufMaxBytes = bufSgMax * (4096 <<< bufSgOrder)
let mutable bufSgAllocs = 0
let mutable bufSgAddrDenied = 0

let bufIsSg (e: KPtr) = if (bufEnt e).SgN <> 0 then 1 else 0
let bufCapPagesE (e: KPtr) = (bufEnt e).CapPages
let bufMemOf (e: KPtr) : KPtr = (bufEnt e).Mem

// Chunk list words: chunk address | order (chunks are page aligned).
let bufSgWord (lst: KPtr) (i: int) : KPtr = kRdPtr lst (i * 8<bytes>)
let bufSgChunkOrder (v: KPtr) : int = int (int64 v &&& 0xFFFL)
let bufSgChunk (v: KPtr) : KPtr = kAdd v (-(bufSgChunkOrder v) * 1<bytes>)

// Free the chunks of a scatter list (count n) and the list page.
let private bufSgReturn (lst: KPtr) (n: int) reuse =
    for i = 0 to n - 1 do
        let v = bufSgWord lst i
        let order = bufSgChunkOrder v
        if reuse then bufRunPut order (bufSgChunk v)
        else bufPagesFree (bufSgChunk v) (1 <<< order)
    pageFreeK lst

let bufSgFree (lst: KPtr) (n: int) = bufSgReturn lst n true

// Build a scatter list for `pages` pages: list page or kptrNull (nothing kept).
let bufSgBuild (pages: int) : KPtr =
    let per = 1 <<< bufSgOrder
    let n = (pages + per - 1) / per
    if n > bufSgMax then kptrNull
    else
        let lst = bufFreshRun 1
        if kIsNull lst then kptrNull
        else
            let mutable i = 0
            let mutable ok = 1
            while i < n && ok = 1 do
                let left = pages - i * per
                let o = if left >= per then bufSgOrder else bufOrderOf left
                let a = bufRunGet o
                if kIsNull a then ok <- 0
                else
                    kWrPtr lst (i * 8<bytes>) (kAdd a (o * 1<bytes>))
                    i <- i + 1
            if ok = 1 then lst
            else
                bufSgReturn lst i false
                kptrNull

// Scatter capacity excludes the list page and rounded tail padding, but
// both are physically resident and count against the allocator's budget.
let private bufSgCharge pages =
    let per = 1 <<< bufSgOrder
    let last = (pages - 1) % per + 1
    pages - last + (1 <<< bufOrderOf last) + 1

let private bufCharge pages sgN = if sgN = 0 then pages else bufSgCharge pages

// Fill a fresh entry with its already reserved owner record.
let bufEntrySet (idx: int) (mem: KPtr) (o: int) (sgN: int) (pages: int) (bytes: int) (isPrivate: bool) : int =
    let e = bufE idx
    let mutable b = bufEnt e
    let gen =
        if isPrivate then
            let nextPriv = if b.PrivateGen >= bufScopedGenMask then 1 else b.PrivateGen + 1
            b.PrivateGen <- nextPriv
            bufPrivateGenBit ||| nextPriv
        else bufGenNext b.Gen
    let owner = bufHSerial (bufHR (b.Holders - 1))
    b.NextFree <- owner
    if owner > 0 then
        let mutable q = ipcBudget (ipcSelf ())
        q.BufferPages <- q.BufferPages + bufCharge pages sgN
        q.Handles <- q.Handles + 1
    b.Private <- if isPrivate then 1 else 0
    b.Mem <- mem
    b.Order <- o
    b.Len <- bytes
    b.Gen <- gen
    b.Meta0 <- 0L
    b.Meta1 <- 0L
    b.SgN <- sgN
    b.CapPages <- pages
    b.Refs <- 1
    bufLive <- bufLive + 1
    if bufLive > bufPeak then bufPeak <- bufLive
    bufPagesLive <- bufPagesLive + pages
    bufAllocs <- bufAllocs + 1
    (gen <<< 12) ||| idx

let bufEntryPut (idx: int) =
    let mutable b = bufEnt (bufE idx)
    // Safe generation wrap in bufEntrySet prevents permanent slot retirement.
    b.NextFree <- bufFreeIdx
    bufFreeIdx <- idx + 1

let bufAllocSg (idx: int) (pages: int) (bytes: int) (isPrivate: bool) : int =
    let lst = bufSgBuild pages
    if kIsNull lst then
        bufEntryPut idx
        0
    else
        bufSgAllocs <- bufSgAllocs + 1
        let per = 1 <<< bufSgOrder
        bufEntrySet idx lst bufSgOrder ((pages + per - 1) / per) pages bytes isPrivate

// -1 is a local quota miss. Do not drain other instances' caches or
// request global collections when the system still has plenty of memory.
let private bufAllocLocked (bytes: int) (isPrivate: bool) exact : int =
    let pages = max 1 ((bytes + 4095) / 4096)
    let o = bufOrderOf pages
    let runPages = if exact then pages else 1 <<< o
    let q = ipcBudget (ipcSelf ())
    let contiguous = o < bufOrders && ipcFits q.BufferPages q.BufferLimit runPages
    let scatter = o > bufSgOrder && (q.BufferLimit = 0 || ipcFits q.BufferPages q.BufferLimit (bufSgCharge pages))
    if not (ipcFits q.Handles q.HandleLimit 1) || (not contiguous && not scatter) then -1
    else
        let idx = bufEntryGet ()
        if idx = 0 then 0
        else
            let e = bufE idx
            let hr = bufHAdd e (bufMe ()) bufHeldKey
            if kIsNull hr then
                bufEntryPut idx
                0
            else
                bufHSetHeld hr 1
                let run =
                    if not contiguous then kptrNull
                    elif runPages = (1 <<< o) then bufRunGet o
                    else bufFreshRun runPages
                let h =
                    if not (kIsNull run) then bufEntrySet idx run o 0 runPages bytes isPrivate
                    elif not scatter then
                        bufEntryPut idx
                        0
                    else bufAllocSg idx pages bytes isPrivate
                if h = 0 then bufHFreeAll e
                h

// A failed allocation can be waiting on this heap's own cleaner table.
// Collect outside bufLock: releases re-enter the allocator. Try-only callers
// never run GC, and a low-memory episode signals other heaps just once.
let mutable bufPressBytes = 1048576
let mutable bufGcNow : unit -> int = fun () ->
    if rtGcPressure () <= 0L || int (selfPid ()) = 0 then 0
    else
        let before = rtGcPressure ()
        gcCollect ()
        bufPressGcs <- bufPressGcs + 1
        if rtGcPressure () < before then 1 else 0

let private bufAllocTryKind (bytes: int) (isPrivate: bool) exact : int =
    if kIsNull bufTable then bufInit ()
    if kIsNull bufTable || bytes < 0 || bytes > bufMaxBytes then 0
    else
        ipcLock bufLock
        let h = bufAllocLocked bytes isPrivate exact
        if h >= 0 then
            let low = h = 0 || pageFreeCount () < bufLowWaterPages
            if low && not bufUnderPressure then
                bufGcEpoch <- bufGcEpoch + 1
                rtGcPressureSignal bufGcEpoch
                bufPoolDrainLocked () |> ignore
            bufUnderPressure <- low
        ipcUnlock bufLock
        if h <= 0 && baseRaw <> kptrNull then logAnomaly (int (selfPid ())) 4 "[IPC] buffer allocation failed bytes=" (int64 bytes)
        max 0 h

let bufAllocTry (bytes: int) = bufAllocTryKind bytes false false

// Long-lived desktop snapshots need only page rounding. Non-power-of-two
// runs return directly to the page allocator instead of pinning a cache bin.
let bufAllocFrameTry (bytes: int) = bufAllocTryKind bytes false true

let private bufAllocKind (bytes: int) (isPrivate: bool) =
    let h = bufAllocTryKind bytes isPrivate false
    if h <> 0 || bytes < 0 || bytes > bufMaxBytes then h
    elif bufGcNow () = 1 then bufAllocTryKind bytes isPrivate false
    else 0

let bufAlloc (bytes: int) = bufAllocKind bytes false

// Entry for a live handle, kptrNull for a stale/forged one.
let bufCheck (h: int) : KPtr =
    let idx = h &&& 0xFFF
    let gen = (h >>> 12) &&& 0x7FFFF
    if h <= 0 || idx = 0 || idx >= bufMax || kIsNull bufTable then kptrNull
    else
        let e = bufE idx
        let b = bufEnt e
        if b.Gen = gen && b.Refs > 0 then e else kptrNull

let bufValid (h: int) = if kIsNull (bufCheck h) then 0 else 1

// Immutable bulk data. The first non-handle generation bit removes a sealed
// entry from all legacy buffer access, including the implicit audit path.
[<Struct>]
type FrozenBuf = private FrozenBuf of int

let noFrozenBuf = FrozenBuf 0

let private bufFrozenBit = 0x80000
// Not in the wire handle. A data grant can never be relabelled executable or trusted RBO.
let private bufExecutableBit = 0x100000
let private bufTrustedRboBit = 0x200000

let private bufCheckFrozen (h: int) =
    let idx = h &&& 0xFFF
    let gen = (h >>> 12) &&& 0x7FFFF
    if h <= 0 || idx = 0 || idx >= bufMax || kIsNull bufTable then kptrNull
    else
        let e = bufE idx
        let b = bufEnt e
        if (b.Gen &&& ~~~(bufExecutableBit ||| bufTrustedRboBit)) = (gen ||| bufFrozenBit) && b.Refs > 0 then e else kptrNull

let bufRcAdd (e: KPtr) (d: int) =
    let mutable b = bufEnt e
    b.Refs <- b.Refs + d
    if d < 0 then rtWatchChanged (rtMaxPids + 1)

let private bufAddHeld (e: KPtr) (ser: int) =
    let a = bufHGet e ser bufHeldKey
    if not (kIsNull a) then
        bufHSetHeld a (bufHeld a + 1)
        bufRcAdd e 1

// One more reference for the caller (a holder, or one given it).
let bufRetainLocked (h: int) (e: KPtr) =
    let me = bufMe ()
    if bufIsPrivate e then
        if bufHeldBy e me then bufAddHeld e me
    elif not (kIsNull (bufHOwned e me)) || bufCapViolation 2 h e = 1 then bufAddHeld e me

let bufRetain (h: int) =
    ipcLock bufLock
    let e = bufCheck h
    if not (kIsNull e) then bufRetainLocked h e
    else bufBadHandle <- bufBadHandle + 1
    ipcUnlock bufLock

let bufFreeLocked (e: KPtr) =
    let mutable b = bufEnt e
    let pages = bufCapPagesE e
    let block = ipcOwnerBlock b.NextFree
    if not (kIsNull block) then
        let mutable q = ipcBudget block
        q.BufferPages <- q.BufferPages - bufCharge pages b.SgN
        q.Handles <- q.Handles - 1
    if b.SgN <> 0 then bufSgFree (bufMemOf e) b.SgN
    elif pages = (1 <<< b.Order) then bufRunPut b.Order (bufMemOf e)
    else bufPagesFree (bufMemOf e) pages
    b.Mem <- kptrNull
    b.Refs <- 0
    b.SgN <- 0
    rtWatchChanged (rtMaxPids + 1)
    bufHFreeAll e
    bufLive <- bufLive - 1
    bufPagesLive <- bufPagesLive - pages
    bufEntryPut (bufIdxOf e)

// Metadata is protected by the same capability check as payload access.
let bufMetaGet (h: int) (k: int) : int =
    ipcLock bufLock
    let e = bufCheck h
    let value =
        if kIsNull e || k < 0 || k > 1 || bufCanUse e h = 0 then 0
        else int (if k = 0 then (bufEnt e).Meta0 else (bufEnt e).Meta1)
    ipcUnlock bufLock
    value

let bufMetaSet (h: int) (k: int) (v: int) =
    ipcLock bufLock
    let e = bufCheck h
    if not (kIsNull e) && k >= 0 && k <= 1 && bufCanUse e h = 1 then
        let mutable b = bufEnt e
        if k = 0 then b.Meta0 <- int64 v else b.Meta1 <- int64 v
    ipcUnlock bufLock

// Drop one reference count; free at zero.
let bufRcDec (e: KPtr) =
    let mutable b = bufEnt e
    let rc = b.Refs - 1
    if rc <= 0 then bufFreeLocked e
    else bufRcAdd e -1

let private bufRefFor (e: KPtr) (h: int) (me: int) (op: int) =
    let a = bufHOwned e me
    if not (kIsNull a) then a
    elif not (bufIsPrivate e) && bufCapViolation op h e = 1 then bufHDonor e me
    else kptrNull

// Release one of the caller's references (held first, else decline a grant).
let bufReleaseLocked (h: int) (e: KPtr) =
    let a = bufRefFor e h (bufMe ()) 3
    if not (kIsNull a) then
        bufHDec e a
        bufRcDec e

let bufRelease (h: int) =
    ipcLock bufLock
    let e = bufCheck h
    if kIsNull e then bufBadHandle <- bufBadHandle + 1
    else bufReleaseLocked h e
    ipcUnlock bufLock

/// Current total reference count of a live buffer handle (0 if freed/invalid).
let bufRefCount (h: int) : int =
    ipcLock bufLock
    let e = bufCheck h
    let rc = if kIsNull e then 0 else (bufEnt e).Refs
    ipcUnlock bufLock
    rc

/// Pin a buffer for active hardware DMA. Takes a dedicated hardware-owned
/// reference (`bufDmaOwner`) that is NOT swept by `bufCapSweep` if the
/// submitting driver process exits while DMA is in flight.
let bufDmaPin (h: int) : bool =
    ipcLock bufLock
    let e = bufCheck h
    let ok =
        if kIsNull e || bufCanUse e h = 0 then false
        else
            let a = bufHGet e bufDmaOwner bufHeldKey
            if kIsNull a then false
            else
                bufHSetHeld a (bufHeld a + 1)
                bufRcAdd e 1
                true
    ipcUnlock bufLock
    ok

/// Release one hardware DMA pin after transfer completion or DMA quiescence.
/// If the submitting process already died, this final decrement safely frees
/// the buffer's physical pages once DMA has stopped touching them.
let bufDmaUnpin (h: int) : unit =
    ipcLock bufLock
    let e = bufCheck h
    if not (kIsNull e) then
        let a = bufHFind e bufDmaOwner bufHeldKey
        if not (kIsNull a) && bufHeld a > 0 then
            bufHDec e a
            bufRcDec e
    ipcUnlock bufLock

/// Number of active hardware DMA pins currently holding `h` alive.
let bufDmaPinCount (h: int) : int =
    ipcLock bufLock
    let e = bufCheck h
    let n =
        if kIsNull e then 0
        else
            let a = bufHFind e bufDmaOwner bufHeldKey
            if kIsNull a then 0 else bufHeld a
    ipcUnlock bufLock
    n

// A sole owner may freeze its completed buffer; any borrowed writable address
// (including DMA) must already be quiescent. On failure it still owns h.
let private bufSeal (h: int) flags =
    ipcLock bufLock
    let e = bufCheck h
    let result =
        if kIsNull e || (bufEnt e).Refs <> 1 || kIsNull (bufHFind e (bufMe ()) bufHeldKey) then noFrozenBuf
        else
            let mutable b = bufEnt e
            b.Gen <- b.Gen ||| bufFrozenBit ||| flags
            FrozenBuf h
    ipcUnlock bufLock
    result

let bufFreeze h = bufSeal h 0

// Pin a loan for an independent lifetime in the same process. A pending
// grant (possibly bound to a channel) is not authority to retain it.
let internal bufFrozenRetain (FrozenBuf h) =
    ipcLock bufLock
    let e = bufCheckFrozen h
    let me = bufMe ()
    let held = not (kIsNull e) && not (kIsNull (bufHFind e me bufHeldKey))
    if held then bufAddHeld e me
    ipcUnlock bufLock
    held

// Sharing requires a held reference, not just a supplied number or pending
// grant. A receiver may decline its pending grant without taking it.
let bufFrozenRelease (FrozenBuf h) =
    if h <> 0 then
        ipcLock bufLock
        let e = bufCheckFrozen h
        if not (kIsNull e) then
            let a = bufHOwned e (bufMe ())
            if not (kIsNull a) then
                bufHDec e a
                bufRcDec e
        ipcUnlock bufLock

// Move a reference to the specified ownership bucket, without changing the
// total. A single-reference bucket can be rekeyed without another slot.
let private bufMoveRef (e: KPtr) (a: KPtr) (ser: int) (key: int) =
    let g = bufHFind e ser key
    if g = a then 1
    elif not (kIsNull g) then
        if key = bufHeldKey then bufHSetHeld g (bufHeld g + 1)
        else bufHSetPend g (bufPend g + 1)
        bufHDec e a
        1
    elif bufHeld a + bufPend a = 1 then
        let mutable r = bufHRec a
        r.Serial <- int64 ser
        r.Grantor <- key
        r.Held <- if key = bufHeldKey then 1 else 0
        r.Pend <- 1 - r.Held
        1
    else
        let g = bufHAdd e ser key
        if kIsNull g then 0
        else
            if key = bufHeldKey then bufHSetHeld g 1 else bufHSetPend g 1
            bufHDec e a
            1

// Called under bufLock. Retirement clears the serial before acquiring
// that lock to sweep; a grant is either swept or rejected, never orphaned.
let bufDestinationLive (ser: int) =
    let mutable p = 1
    while ser > 0 && p < rtMaxPids && ipcSerialOfPid p <> ser do p <- p + 1
    p < rtMaxPids

let bufFrozenShare (FrozenBuf h) (identity: ProcIdentity) =
    if h = 0 then true
    else
        let ser = int (int64 identity >>> 32)
        ipcLock bufLock
        let e = bufCheckFrozen h
        let me = bufMe ()
        let ok =
            if kIsNull e || ser <= 0 || kIsNull (bufHFind e me bufHeldKey) ||
               ipcSerialOfPid (int (procIdentityPid identity)) <> ser then false
            else
                let a = bufHGet e ser me
                if kIsNull a then false
                else
                    bufHSetPend a (bufPend a + 1)
                    bufRcAdd e 1
                    true
        ipcUnlock bufLock
        ok

// Cancel only a grant issued by this caller that the child has not taken.
// Used when a spawn reserves an identity but cannot publish its heap.
let bufFrozenReclaim (FrozenBuf h) (identity: ProcIdentity) =
    if h <> 0 then
        let ser = int (int64 identity >>> 32)
        ipcLock bufLock
        let e = bufCheckFrozen h
        if not (kIsNull e) then
            let a = bufHFind e ser (bufMe ())
            if not (kIsNull a) && bufPend a > 0 then
                bufHDec e a
                bufRcDec e
        ipcUnlock bufLock

let bufFrozenTake (FrozenBuf h) =
    if h = 0 then true
    else
        ipcLock bufLock
        let e = bufCheckFrozen h
        let me = bufMe ()
        let ok =
            if kIsNull e then false
            else
                let a = bufHFindPending e me
                not (kIsNull a) && bufMoveRef e a me bufHeldKey = 1
        ipcUnlock bufLock
        ok

// Attach a frozen grant to a four-word frame. The channel's non-recycled
// control ticket, not a sender-supplied serial, selects the pending bucket.
// All nested transfers take ringTabLock then bufLock (including bound
// rings). Hold both through publication, so close cannot strand a grant.
let private frozenChannelKey (channel: int64) = -2 - int (channel >>> 32)

let private epGrantTarget (tx: SendEndpoint) =
    let m = epAuthorized (int64 tx) epSend epSender
    if kIsNull m then struct (kptrNull, 0, 0L)
    else
        let meta = epMeta m
        struct (m, kRd32 meta epReceiver, epIdentity (int tx) (kRd32 meta epCtl))

let private epGrantChannel (rx: RecvEndpoint) =
    let m = epAuthorized (int64 rx) epRecv epReceiver
    if kIsNull m then 0L else epIdentity (int rx) (kRd32 (epMeta m) epCtl)

let bufFrozenSend4 tx tag target (FrozenBuf h) extra =
    spinLockK ringTabLock
    let struct (m, dest, channel) = epGrantTarget tx
    let mutable sent = false
    if tag >= 0 && dest > 0 && ringUsedMem m + 4 < ringCapOf m && bufDestinationLive dest then
        ipcLock bufLock
        let e = bufCheckFrozen h
        if not (kIsNull e) && bufHeldBy e (bufMe ()) then
            let a = bufHGet e dest (frozenChannelKey channel)
            if not (kIsNull a) then
                bufHSetPend a (bufPend a + 1)
                bufRcAdd e 1
                epMark (epMeta m) epFrozen
                sent <- ringTryWrite4Mem m tag target h extra = 1
        ipcUnlock bufLock
    spinUnlockK ringTabLock
    sent

let bufFrozenReceive rx h =
    spinLockK ringTabLock
    let channel = epGrantChannel rx
    ipcLock bufLock
    let e = bufCheckFrozen h
    let me = bufMe ()
    let mutable result = noFrozenBuf
    if not (kIsNull e) && channel <> 0L then
        let a = bufHFind e me (frozenChannelKey channel)
        if not (kIsNull a) && bufPend a > 0 then
            if bufMoveRef e a me bufHeldKey = 1 then result <- FrozenBuf h
            else
                bufHDec e a
                bufRcDec e
    ipcUnlock bufLock
    spinUnlockK ringTabLock
    result

// One outstanding mutable frame per request lane. The endpoint itself
// holds the reference until the receiver consumes this record or the
// lane is discarded. No grant is discoverable by a sibling connection,
// even between the same two processes. Plain records retain their ABI.
let endpointTrySendRecordBufTo tx expectedSerial payload length h =
    if h = 0 then endpointTrySendRecordTo tx expectedSerial payload length
    elif expectedSerial <= 0 || not (epRecordValid length) then ENDPOINT_CLOSED
    else
        spinLockK ringTabLock
        let m = epSendTarget tx expectedSerial
        let mutable result = ENDPOINT_CLOSED
        if not (kIsNull m) then
            result <- 0
            let meta = epMeta m
            if ringUsedMem m = 0 && kRd32 meta epRecordGrant = 0 then
                ipcLock bufLock
                let e = bufCheck h
                if not (kIsNull e) && not (bufIsPrivate e) && bufHeldBy e (bufMe ()) &&
                   epWriteBytes m payload length = 1 then
                    bufRcAdd e 1
                    epAttachRecord m h
                    result <- 1
                ipcUnlock bufLock
        spinUnlockK ringTabLock
        result

// Only the kernel's saved handle conveys a reference, never the payload.
let private epReadRecordBuf (rx: RecvEndpoint) expectedSerial payload length =
    if not (epRecordValid length) then struct (ENDPOINT_CLOSED, 0, 0L<sendendpoint>, 0L<recvendpoint>)
    else
        spinLockK ringTabLock
        let m = epAuthorized (int64 rx) epRecv epReceiver
        let mutable status = ENDPOINT_CLOSED
        let mutable grant = 0
        let mutable tx = 0L<sendendpoint>
        let mutable input = 0L<recvendpoint>
        if not (kIsNull m) && (expectedSerial = 0 || kRd32 (epMeta m) epSender = expectedSerial) then
            let meta = epMeta m
            let h = kRd32 meta epRecordGrant
            let r = ringHdr m
            if h = 0 then status <- epReadBody m payload length
            elif ((r.Tail + length / 4<bytes>) &&& (r.Cap - 1)) = kRd32 meta epRecordEnd then
                if h > 0 then
                    status <- epReadBody m payload length
                    if status = 1 then
                        ipcLock bufLock
                        let e = bufCheck h
                        let a = if kIsNull payload then kptrNull else bufHGet e (bufMe ()) bufHeldKey
                        if kIsNull a then
                            bufRcDec e
                            if not (kIsNull payload) then status <- 0
                        else
                            bufHSetHeld a (bufHeld a + 1)
                            grant <- h
                        kWr32 meta epRecordGrant 0
                        ipcUnlock bufLock
                elif expectedSerial > 0 && length >= 20<bytes> then
                    // Read the trailer even on an allocation miss. Only this
                    // record can claim the pending pair; the caller closes
                    // accepted tickets when dropping the frame.
                    let last = kRd32 meta epRecordEnd
                    let requests = ringSlotRead m ((last - 2) &&& (r.Cap - 1))
                    let replies = ringSlotRead m ((last - 1) &&& (r.Cap - 1))
                    if requests = -h && epReadBody m payload length = 1 then
                        let struct (send, receive) = epAcceptLocked m requests replies
                        kWr32 meta epRecordGrant 0
                        tx <- send
                        input <- receive
                        status <- if send = 0L<sendendpoint> then 0 else 1
        spinUnlockK ringTabLock
        struct (status, grant, tx, input)

let endpointReadRecordBuf rx payload length =
    let struct (status, grant, _, _) = epReadRecordBuf rx 0 payload length
    struct (status, grant)

let internal endpointReadAttachedRecordFrom rx expectedSerial payload length =
    if expectedSerial <= 0 then struct (ENDPOINT_CLOSED, 0, 0L<sendendpoint>, 0L<recvendpoint>)
    else epReadRecordBuf rx expectedSerial payload length

// Move my reference to proc (it must bufTake it). 1 = given.
let bufGiveTo (h: int) (ser: int) : int =
    ipcLock bufLock
    let e = bufCheck h
    let r =
        if kIsNull e || ser < bufBearer then
            bufBadHandle <- bufBadHandle + 1
            0
        elif bufIsPrivate e || not (bufDestinationLive ser) then 0
        else
            let me = bufMe ()
            let a = bufRefFor e h me 4
            if kIsNull a then 0 else bufMoveRef e a ser me
    ipcUnlock bufLock
    r

// Return -1 for the unbound ABI. For a bound ring, check room and the exact
// reader before moving a reference, with retirement excluded until publish.
let internal ringTrySendBoundBuf rb h =
    if not (ringBoundId rb) then -1
    elif kIsNull ringTab then 0
    else
        spinLockK ringTabLock
        let m = boundAuthorized rb boundWriterOff
        let sent =
            if kIsNull m || not (boundWriterOpen m) || ringUsedMem m = ringCapOf m - 1 then 0
            else
                let reader = boundParty m boundReaderOff
                if ringIdentityLive reader && bufGiveTo h (ringIdentitySerial reader) = 1 then ringTryWriteMem m h
                else 0
        spinUnlockK ringTabLock
        sent

// An extra reference for proc `ser`; I keep mine. 1 = shared.
let bufShareTo (h: int) (ser: int) : int =
    ipcLock bufLock
    let e = bufCheck h
    let r =
        if kIsNull e || ser < bufBearer then
            bufBadHandle <- bufBadHandle + 1
            0
        elif bufIsPrivate e || not (bufDestinationLive ser) then 0
        else
            let me = bufMe ()
            if kIsNull (bufHOwned e me) && bufCapViolation 5 h e = 0 then 0
            else
                let g = bufHGet e ser me
                if kIsNull g then 0
                else
                    bufHSetPend g (bufPend g + 1)
                    bufRcAdd e 1
                    1
    ipcUnlock bufLock
    r

// Accept a grant (to me, else a bearer grant). 1 = I now hold it.
let bufTakeLocked (h: int) (e: KPtr) : int =
    let me = bufMe ()
    if bufIsPrivate e then (if bufHeldBy e me then 1 else 0)
    else
        let a = bufHFindPending e me
        if not (kIsNull a) then bufMoveRef e a me bufHeldKey
        elif bufHeldBy e me then 1
        else
            let b = bufHFindPending e bufBearer
            if not (kIsNull b) then bufMoveRef e b me bufHeldKey
            elif bufCapViolation 6 h e = 1 then
                let d = bufHDonor e me
                if kIsNull d then 0 else bufMoveRef e d me bufHeldKey
            else 0

let bufTake (h: int) : int =
    ipcLock bufLock
    let e = bufCheck h
    let r =
        if kIsNull e then
            bufBadHandle <- bufBadHandle + 1
            0
        else bufTakeLocked h e
    ipcUnlock bufLock
    r

// A protocol import must consume a grant, rather than succeed because the
// receiver already holds a reference or because the legacy audit mode can
// infer a transfer. Replay without another explicit grant returns 0.
let bufTakeGrant (h: int) : int =
    ipcLock bufLock
    let e = bufCheck h
    let r =
        if kIsNull e then 0
        else
            let me = bufMe ()
            let a = bufHFindPending e me
            let a = if kIsNull a then bufHFindPending e bufBearer else a
            if kIsNull a then 0 else bufMoveRef e a me bufHeldKey
    ipcUnlock bufLock
    r

// Consume one pending grant from the authenticated sender of a message.
// Never accept a bearer, an already-held reference or another peer's grant.
let bufTakeFrom (h: int) (senderSerial: int) : int =
    ipcLock bufLock
    let e = bufCheck h
    let r =
        if kIsNull e || senderSerial <= 0 then 0
        else
            let me = bufMe ()
            let a = bufHFind e me senderSerial
            if kIsNull a || bufPend a <= 0 then 0 else bufMoveRef e a me bufHeldKey
    ipcUnlock bufLock
    r

// Cancel one unpublished shared reference. If peer exit has already swept
// the grant, the sender's original reference must not be touched.
let bufCancelGrant (h: int) (receiver: int) =
    ipcLock bufLock
    let e = bufCheck h
    if not (kIsNull e) then
        let a = bufHFind e receiver (bufMe ())
        if not (kIsNull a) && bufPend a > 0 then
            bufHDec e a
            bufRcDec e
    ipcUnlock bufLock

// Undo my undelivered grant (ring full); never take another sender's grant.
let bufReclaim (h: int) (ser: int) =
    ipcLock bufLock
    let e = bufCheck h
    if not (kIsNull e) then
        let me = bufMe ()
        let g = bufHFind e ser me
        if not (kIsNull g) then bufMoveRef e g me bufHeldKey |> ignore
    ipcUnlock bufLock

// Retirement drops all incoming grants. Release held references for a proc
// that used explicit capabilities; preserve the legacy implicit hand-offs
// of unconverted procs in audit mode.
let private bufCapSweepOne (e: KPtr) (ser: int) (enforced: bool) (channelKey: int) =
    let mutable i = bufEHolders e
    let mutable prev = kptrNull
    let mutable n = 0
    let heldToo = enforced || (bufEnt e).Gen &&& bufFrozenBit <> 0
    while i <> 0 do
        let a = bufHR (i - 1)
        i <- bufHNextOf a
        let drop =
            if channelKey <> 0 then (bufHRec a).Grantor = channelKey
            else bufHSerial a = ser && (heldToo || bufPend a > 0)
        if drop then
            n <- n + bufHeld a + bufPend a
            if kIsNull prev then bufESetHolders e i else bufHSetNext prev i
            bufHFreeRec a
        else prev <- a
    if n > 0 then
        if (bufEnt e).Refs = n then bufFreeLocked e
        else bufRcAdd e (-n)
    n

let private bufRegionDrop i =
    let mutable r = bufRegionRecord i
    let backing = r.Backing
    r.State <- 0
    r.Next <- bufRegionFree
    bufRegionFree <- i
    bufRcDec (bufE backing)

let mutable bufCapSwept = 0
let bufCapSweep (ser: int) (enforced: bool) =
    if not (kIsNull bufTable) && ser > 0 then
        ipcLock bufLock
        for i = 1 to bufRegionNext - 1 do
            let r = bufRegionRecord i
            if r.State <> 0 && (r.Receiver = ser || r.Issuer = ser) then bufRegionDrop i
        let mutable i = 1
        while i < bufNextIdx do
            let e = bufE i
            let mutable b = bufEnt e
            if b.Refs > 0 then
                // The allocator is gone. A surviving foreign grant still
                // pins the backing, but cannot refund a replacement PID.
                if b.NextFree = ser then b.NextFree <- 0
                bufCapSwept <- bufCapSwept + bufCapSweepOne e ser (enforced || bufCapMode = 2 || bufIsPrivate e) 0
            i <- i + 1
        ipcUnlock bufLock

// Only a pending grant belongs to the channel. Once taken, the recipient's
// own capability survives a disconnect. Never parse payload words to decide
// what to free: those can be supplied by an ordinary sender.
let private epDisposeLocked idx m =
    let meta = epMeta m
    let flags = kRd32 meta epResources
    let grant = kRd32 meta epRecordGrant
    if grant > 0 || flags &&& (epFrozen ||| epRegions) <> 0 then
        let channel = epIdentity ((kRd32 (ringEnt idx) ringEntGen <<< 16) ||| idx) (kRd32 meta epCtl)
        ipcLock bufLock
        if grant > 0 then bufRcDec (bufCheck grant)
        if flags &&& epFrozen <> 0 then
            let key = frozenChannelKey channel
            for i = 1 to bufNextIdx - 1 do
                let e = bufE i
                if (bufEnt e).Refs > 0 && (bufEnt e).Gen &&& bufFrozenBit <> 0 then
                    bufCapSweepOne e 0 false key |> ignore
        if flags &&& epRegions <> 0 then
            for i = 1 to bufRegionNext - 1 do
                let r = bufRegionRecord i
                if r.State = 1 && r.Channel = channel then bufRegionDrop i
        ipcUnlock bufLock
    if flags &&& epRoutes <> 0 || kRd32 meta epMoveRights < 0 then
        kWr32 ringTabLock epSweepOff 1
    ringCloseProtected idx m

// Losing a delivery channel, or either half of a pending introduction,
// must wake the server even if the intended recipient stays alive. Complete
// each traversal before following secondary closures (no recursion or heap).
let private epSweepRoutesLocked () =
    while kRd32 ringTabLock epSweepOff <> 0 do
        kWr32 ringTabLock epSweepOff 0
        let mutable link = kRd32 ringTabLock epLiveOff
        while link <> 0 do
            let idx = link - 1
            let e = ringEnt idx
            link <- kRd32 e ringEntNext
            let p = kRdPtr e 0<bytes>
            if ringIsEndpoint p then
                let m = ringBase p
                let meta = epMeta m
                if kRd32 meta epMoveRights < 0 &&
                   (kIsNull (epLocate (int64 (kRd32 meta epCarrier))) ||
                    kIsNull (epLocate (int64 (kRd32 meta epMate)))) then
                    epDisposeLocked idx m

let private epDiscardLocked idx m =
    epDisposeLocked idx m
    epSweepRoutesLocked ()

let endpointRevoke (ctl: EndpointCtl) =
    if kIsNull ringTab then false
    else
        let token = int64 ctl
        spinLockK ringTabLock
        let m = epLocate token
        let valid = not (kIsNull m) && kRd32 (epMeta m) epCtl = int (token >>> 32) && epOwner m = epMe ()
        if valid then epDiscardLocked (ringHIdx (int token)) m
        spinUnlockK ringTabLock
        valid

let private epStopSendLocked m =
    // The reader can inspect the sending identity before observing EOF.
    kWr32 (epMeta m) epSend 0
    kWr32 m (ringSpareOff (ringCapOf m)) 0
    ringSignal (ringHdr m).Waiter

let private epClose token right holder send =
    if kIsNull ringTab then false
    else
        spinLockK ringTabLock
        let m = epAuthorized token right holder
        let valid = not (kIsNull m)
        if valid then
            if send then epStopSendLocked m else epDiscardLocked (ringHIdx (int token)) m
        spinUnlockK ringTabLock
        valid

let endpointCloseSend (tx: SendEndpoint) = epClose (int64 tx) epSend epSender true
let endpointCloseRecv (rx: RecvEndpoint) = epClose (int64 rx) epRecv epReceiver false

let private epEmpty token m =
    if kRd32 (epMeta m) epSend <> 0 then -1
    else
        epDiscardLocked (ringHIdx (int token)) m
        ENDPOINT_CLOSED

let endpointTryRecv (rx: RecvEndpoint) =
    if kIsNull ringTab then ENDPOINT_CLOSED
    else
        let token = int64 rx
        spinLockK ringTabLock
        let m = epAuthorized token epRecv epReceiver
        let rc =
            if kIsNull m then ENDPOINT_CLOSED
            else
                let meta = epMeta m
                if kRd32 meta epRecordGrant <> 0 then
                    let marker = kRd32 meta epRecordEnd
                    if marker >= 0 then ENDPOINT_CLOSED
                    else
                        kWr32 meta epRecordEnd (~~~marker)
                        ringTryReadMem m
                else
                    let value = ringTryReadMem m
                    if value = -1 then epEmpty token m else value
        spinUnlockK ringTabLock
        rc

// For a four-word protocol polled without events, or for reading the
// three signed words after consuming its nonnegative header via RecvEvent.
let private epTryReadWords (rx: RecvEndpoint) n =
    if kIsNull ringTab then struct (ENDPOINT_CLOSED, 0, 0, 0, 0)
    else
        let token = int64 rx
        spinLockK ringTabLock
        let m = epAuthorized token epRecv epReceiver
        let words =
            if kIsNull m || kRd32 (epMeta m) epRecordGrant <> 0 then struct (ENDPOINT_CLOSED, 0, 0, 0, 0)
            elif ringUsedMem m < n then struct (epEmpty token m, 0, 0, 0, 0)
            else
                let mutable r = ringHdr m
                let tail = r.Tail
                let mask = r.Cap - 1
                let a = ringSlotRead m tail
                let b = ringSlotRead m ((tail + 1) &&& mask)
                let c = ringSlotRead m ((tail + 2) &&& mask)
                let d = if n = 4 then ringSlotRead m ((tail + 3) &&& mask) else 0
                r.Tail <- (tail + n) &&& mask
                ringSignal (kRd32 m (ringSpareOff r.Cap))
                struct (1, a, b, c, d)
        spinUnlockK ringTabLock
        words

let endpointTryRecv4 rx =
    let struct (status, a, b, c, d) = epTryReadWords rx 4
    if status = 1 then struct (a, b, c, d) else struct (status, 0, 0, 0)

// Status is separate from the signed body; a successful read returns 1.
let endpointTryRead3 rx =
    let struct (status, a, b, c, _) = epTryReadWords rx 3
    struct (status, a, b, c)

// Invalidate identities under the same lock used by transfers and waiter
// signaling, before the scheduler can recycle the retiring proc's slot.
let private epRetire pid serial abort =
    if kIsNull ringTab then ipcClearProc pid
    else
        spinLockK ringTabLock
        ipcClearProc pid
        if serial > 0 then
            let identity = procIdentityOf (pid * 1<pid>) serial
            let mutable link = kRd32 ringTabLock epLiveOff
            while link <> 0 do
                let idx = link - 1
                let e = ringEnt idx
                let p = kRdPtr e 0<bytes>
                let m = ringBase p
                let meta = epMeta m
                link <- kRd32 e ringEntNext
                if ringIsBound p then
                    let writer = boundParty m boundWriterOff = identity
                    let reader = boundParty m boundReaderOff = identity
                    if writer || reader then
                        let mutable r = ringHdr m
                        if writer then kWr32 m (ringSpareOff r.Cap) 0
                        if reader then r.Waiter <- 0
                        let rb = (kRd32 e ringEntGen <<< 16) ||| 0x8000 ||| idx
                        if abort || epOwner m = serial then
                            boundDiscard rb m
                            ringCloseProtected idx m
                        elif reader then
                            boundDiscard rb m
                            ringSignal (kRd32 m (ringSpareOff r.Cap))
                        else ringSignal r.Waiter
                elif epOwner m = serial || kRd32 meta epReceiver = serial then epDisposeLocked idx m
                elif kRd32 meta epSender = serial && kRd32 meta epSend <> 0 then
                    if abort then epDisposeLocked idx m else epStopSendLocked m
            epSweepRoutesLocked ()
            msgRetireScoped serial
        spinUnlockK ringTabLock

let internal endpointRetire pid serial = epRetire pid serial false
let internal endpointAbort (identity: ProcIdentity) =
    let serial = ringIdentitySerial identity
    epRetire (int (procIdentityPid identity)) serial true
    // A failed wiring callback can already have published ordinary grants
    // to the reserved serial, even if no endpoint was moved.
    bufCapSweep serial true

// ============================================================================
// CML event type (uses raw memory ring buffers)
// ============================================================================

let msgGeneration () = rtWatchGeneration rtMaxPids
let bufGeneration () = rtWatchGeneration (rtMaxPids + 1)

type Event =
    | Recv of int              // receive from ring handle
    | RingReadable of int      // wake without removing the next word
    | Send of int * int        // send value to ring handle
    | EndpointRecv of RecvEndpoint
    | EndpointReadable of RecvEndpoint // readiness only; leave the record for its protocol decoder
    | EndpointWritable of SendEndpoint * int // room for a complete framed record, in words
    | PendingSources // persistent endpoint subscriptions, one bitmap per actor
    | ConsoleOutput
    | LogChanged of int64
    | WatchChanged of KPtr * int64
    | MessagesChanged of int64
    | BuffersChanged of int64
    | Retired of ProcIdentity
    | RingWritable of int
    | MultiRingWritable of int
    | EndpointReceiverInstalled of SendEndpoint
    | ReceiverClosed of SendEndpoint
    | Readable of Event
    | Signaled of (unit -> bool)
    | EndpointSend of SendEndpoint * int
    | Always of int            // always succeeds with value
    | Never                    // never succeeds
    | Choose of Event * Event  // try first, fallback to second
    | Wrap of Event * (int -> int)  // transform result with function
    | WaitIrq of IrqWait       // counted, single consumer; returns 1 on a new delivery

let NOT_READY = -1

let endpointRecvEvent rx = EndpointRecv rx
let endpointSendEvent tx value = EndpointSend(tx, value)

// The scheduler probes after registering waiters. Never consume, wake a
// peer or run a Wrap function here: any of those can re-enter schedLock.
let rec evtReady (evt: Event) : bool =
    match evt with
    | Always _ -> true
    | Never -> false
    | Recv rb | RingReadable rb ->
        if ringBoundId rb then boundReady rb boundReaderOff boundWriterOff false else ringUsedRaw rb > 0
    | Send(rb, value) ->
        if ringBoundId rb then value = -1 || value = RING_CLOSED || boundReady rb boundWriterOff boundReaderOff true
        else
            let cap = ringCapacityRaw rb
            cap > 0 && ringUsedRaw rb < cap - 1
    | EndpointRecv rx | EndpointReadable rx -> epReady (int64 rx) epRecv epReceiver false
    | PendingSources -> kRd64 (rtWaitCell (selfPid ())) sourceBits <> 0L
    | ConsoleOutput -> gpuLogTail <> logRingPos
    | LogChanged pos -> logRingPos <> pos
    | WatchChanged (row, epoch) -> kRd64 row 8<bytes> <> epoch
    | MessagesChanged epoch -> msgGeneration () <> epoch
    | BuffersChanged epoch -> bufGeneration () <> epoch
    | Retired id -> rtProcRetired id
    | RingWritable rb | MultiRingWritable rb ->
        if ringBoundId rb then boundReady rb boundWriterOff boundReaderOff true
        else
            let cap = ringCapacityRaw rb
            cap = 0 || ringUsedRaw rb < cap - 1
    | ReceiverClosed tx -> endpointSendRoom tx = ENDPOINT_CLOSED
    | EndpointReceiverInstalled tx -> endpointReceiverForSend tx <> 0 || endpointSendRoom tx = ENDPOINT_CLOSED
    | Readable inner -> evtReady inner
    | Signaled ready -> ready ()
    | EndpointWritable(tx, words) ->
        let room = endpointSendRoom tx
        room = ENDPOINT_CLOSED || room >= words
    | EndpointSend(tx, value) -> value < 0 || epReady (int64 tx) epSend epSender true
    | Choose(a, b) -> evtReady a || evtReady b
    | Wrap(inner, _) -> evtReady inner
    | WaitIrq w -> irqPending w

let rec trySync (evt: Event) : int =
    match evt with
    | Always v -> v
    | Never -> NOT_READY
    | Recv rb ->
        ringTryRead rb
    | Send(rb, v) ->
        let sent = ringTryWrite rb v
        if sent = 1 then v elif sent = 0 then NOT_READY else sent
    | EndpointRecv rx -> endpointTryRecv rx
    | LogChanged _ -> if evtReady evt then 3 else NOT_READY
    | RingWritable rb | MultiRingWritable rb ->
        if ringBoundId rb then boundStatus rb boundWriterOff boundReaderOff true
        elif ringCapacity rb = 0 then RING_CLOSED
        elif evtReady evt then 1 else NOT_READY
    | ReceiverClosed tx -> if endpointSendRoom tx = ENDPOINT_CLOSED then ENDPOINT_CLOSED else NOT_READY
    | EndpointReceiverInstalled tx ->
        if endpointSendRoom tx = ENDPOINT_CLOSED then ENDPOINT_CLOSED
        elif endpointReceiverForSend tx <> 0 then 1 else NOT_READY
    | EndpointReadable _ | RingReadable _ | PendingSources | ConsoleOutput | Readable _
    | Retired _ | BuffersChanged _ | MessagesChanged _ | WatchChanged _ | Signaled _ -> if evtReady evt then 1 else NOT_READY
    | EndpointWritable(tx, words) ->
        let room = endpointSendRoom tx
        if room = ENDPOINT_CLOSED then ENDPOINT_CLOSED elif room >= words then 1 else NOT_READY
    | EndpointSend(tx, value) ->
        let sent = endpointTrySend tx value
        if sent = 1 then value elif sent = 0 then NOT_READY else sent
    | Choose(a, b) ->
        let r = trySync a
        if r <> NOT_READY then r
        else trySync b
    | Wrap(inner, f) ->
        let r = trySync inner
        if r <> NOT_READY then f r
        else NOT_READY
    | WaitIrq w -> if irqConsume w then 1 else NOT_READY

// Spawn adoption: a copied BufRef in the child (serial ser) owns its own
// reference, created from the spawner's.
let bufAdoptFor (h: int) (ser: int) =
    ipcLock bufLock
    let e = bufCheck h
    if not (kIsNull e) && not (bufIsPrivate e) && bufDestinationLive ser then
        if not (kIsNull (bufHOwned e (bufMe ()))) || bufCapViolation 5 h e = 1 then
            bufAddHeld e ser
    ipcUnlock bufLock


// Base of a contiguous buf (DMA, trusted native code). A scatter buf has
// none: kptrNull (counted) -- use bufChunk* / bufPageAddr.
let bufAddrPtr (h: int) : KPtr =
    ipcLock bufLock
    let e = bufCheck h
    let addr =
        if kIsNull e || bufCanUse e h = 0 then kptrNull
        elif bufIsSg e = 1 then
            bufSgAddrDenied <- bufSgAddrDenied + 1
            kptrNull
        else bufMemOf e
    ipcUnlock bufLock
    addr
let bufCap (h: int) =
    let e = bufCheck h
    if kIsNull e then 0 else bufCapPagesE e * 4096
let bufLen (h: int) =
    let e = bufCheck h
    if kIsNull e then 0 else (bufEnt e).Len
let bufRefs (h: int) =
    let e = bufCheck h
    if kIsNull e then 0 else (bufEnt e).Refs
let bufSetLen (h: int) (n: int) =
    ipcLock bufLock
    let e = bufCheck h
    if not (kIsNull e) && bufCanUse e h = 1 then
        let cap = bufCapPagesE e * 4096
        let mutable b = bufEnt e
        b.Len <- (if n < 0 then 0 elif n > cap then cap else n)
    ipcUnlock bufLock

// [off, off+n) in a scatter buf: kptrNull if it crosses a chunk end
// (counted as oob; bulk ops go through bufSpan pieces instead).
let mutable bufSgCross = 0
let bufSgAt (e: KPtr) (off: int) (n: int) : KPtr =
    let cs = 4096 <<< bufSgOrder
    let ci = off / cs
    let v = if ci < (bufEnt e).SgN then bufSgWord (bufMemOf e) ci else kptrNull
    let within = off - ci * cs
    if kIsNull v then kptrNull
    elif within + n > (4096 <<< bufSgChunkOrder v) then
        bufSgCross <- bufSgCross + 1
        kptrNull
    else kAdd (bufSgChunk v) (within * 1<bytes>)

// [off, off+n) inside the buf, kptrNull when out of bounds.
let bufAtPtr (h: int) (off: int) (n: int) : KPtr =
    ipcLock bufLock
    let e = bufCheck h
    let addr =
        if kIsNull e then
            bufBadHandle <- bufBadHandle + 1
            kptrNull
        elif off < 0 || n < 0 || off > bufCapPagesE e * 4096 - n then
            bufOob <- bufOob + 1
            kptrNull
        elif bufCanUse e h = 0 then kptrNull
        elif bufIsSg e = 0 then kAdd (bufMemOf e) (off * 1<bytes>)
        else bufSgAt e off n
    ipcUnlock bufLock
    addr

// Contiguous bytes available at off (to the end of its chunk / the buf).
let bufSpan (h: int) (off: int) : int =
    ipcLock bufLock
    let e = bufCheck h
    let span =
        if kIsNull e || off < 0 then 0
        else
            let cap = bufCapPagesE e * 4096
            if off >= cap || bufCanUse e h = 0 then 0
            elif bufIsSg e = 0 then cap - off
            else
                let cs = 4096 <<< bufSgOrder
                let ci = off / cs
                let v = bufSgWord (bufMemOf e) ci
                let clen = 4096 <<< bufSgChunkOrder v
                clen - (off - ci * cs)
    ipcUnlock bufLock
    span

// Chunks of a buf (1 for a contiguous buf), their addresses and sizes, and
// the physical page holding byte off (GPU / IOMMU mapping, ring-3 maps).
let bufChunks (h: int) : int =
    let e = bufCheck h
    if kIsNull e then 0
    elif bufIsSg e = 1 then (bufEnt e).SgN
    else 1
let bufChunkPtr (h: int) (i: int) : KPtr =
    ipcLock bufLock
    let e = bufCheck h
    let addr =
        if kIsNull e || bufCanUse e h = 0 then kptrNull
        elif bufIsSg e = 0 then (if i = 0 then bufMemOf e else kptrNull)
        elif i < 0 || i >= (bufEnt e).SgN then kptrNull
        else bufSgChunk (bufSgWord (bufMemOf e) i)
    ipcUnlock bufLock
    addr
let bufChunkBytes (h: int) (i: int) : int =
    ipcLock bufLock
    let e = bufCheck h
    let size =
        if kIsNull e || bufCanUse e h = 0 then 0
        elif bufIsSg e = 0 then (if i = 0 then bufCapPagesE e * 4096 else 0)
        elif i < 0 || i >= (bufEnt e).SgN then 0
        else 4096 <<< bufSgChunkOrder (bufSgWord (bufMemOf e) i)
    ipcUnlock bufLock
    size
let bufIsContig (h: int) : int =
    let e = bufCheck h
    if kIsNull e then 0 else 1 - bufIsSg e
let bufPagePtr (h: int) (off: int) : KPtr = bufAtPtr h ((off / 4096) * 4096) 4096

let private bufFrozenRange (h: int) (off: int<bytes>) (n: int<bytes>) =
    ipcLock bufLock
    let e = bufCheckFrozen h
    let result =
        if kIsNull e || off < 0<bytes> || n < 0<bytes> || off > (bufEnt e).Len * 1<bytes> - n ||
           kIsNull (bufHFind e (bufMe ()) bufHeldKey) then kptrNull
        else e
    ipcUnlock bufLock
    result

// For immutable ring-3 image loans only. Map the returned frame read-only
// and retire the user root before releasing the grant which pins it.
let internal bufFrozenFrame (FrozenBuf h) (off: int<bytes>) : PAddr =
    let e = bufFrozenRange h off pageBytes
    if kIsNull e || off % pageBytes <> 0<bytes> then paddrOf 0L
    else
        let p = if bufIsSg e = 0 then kAdd (bufMemOf e) off else bufSgAt e (int off) (int pageBytes)
        if kIsNull p then paddrOf 0L else paddrOfKva p

// No pointer into a sealed buffer escapes. Its holder pins it until the
// current process releases the grant or retires.
let bufFrozenCopyOut (FrozenBuf h) (off: int<bytes>) (dst: KPtr) (n: int<bytes>) =
    let e = bufFrozenRange h off n
    if kIsNull e then false
    else
        let b = bufEnt e
        if b.SgN = 0 then kCopy dst (kAdd b.Mem off) n
        else
            let chunkBytes = (4096 <<< bufSgOrder) * 1<bytes>
            let mutable at = 0<bytes>
            while at < n do
                let start = off + at
                let count = min (n - at) (chunkBytes - start % chunkBytes)
                kCopy (kAdd dst at) (bufSgAt e (int start) (int count)) count
                at <- at + count
        true

// Copy `count` bytes from raw kernel pointer `src` into `dst.[dstOff .. dstOff + count - 1]`
// using 64-bit word loads rather than per-byte scatter-gather lookups.
let private copyKPtrToBytes (src: KPtr) (dst: byte[]) (dstOff: int) (count: int) =
    let mutable i = 0
    let n8 = count &&& ~~~7
    while i < n8 do
        let w = kRd64 src (i * 1<bytes>)
        dst.[dstOff + i]     <- byte (w &&& 0xFFL)
        dst.[dstOff + i + 1] <- byte ((w >>> 8) &&& 0xFFL)
        dst.[dstOff + i + 2] <- byte ((w >>> 16) &&& 0xFFL)
        dst.[dstOff + i + 3] <- byte ((w >>> 24) &&& 0xFFL)
        dst.[dstOff + i + 4] <- byte ((w >>> 32) &&& 0xFFL)
        dst.[dstOff + i + 5] <- byte ((w >>> 40) &&& 0xFFL)
        dst.[dstOff + i + 6] <- byte ((w >>> 48) &&& 0xFFL)
        dst.[dstOff + i + 7] <- byte ((w >>> 56) &&& 0xFFL)
        i <- i + 8
    while i < count do
        dst.[dstOff + i] <- byte (kRd8 src (i * 1<bytes>))
        i <- i + 1

// Extent-at-a-time copy from a verified FrozenBuf slice [off, off + length) into a byte[].
// Performs ONE scatter-gather lookup per contiguous extent (never per byte).
let bufFrozenSliceBytes (FrozenBuf h) (off: int) (length: int) : byte[] option =
    if off < 0 || length < 0 then None
    elif length = 0 then
        let e = bufFrozenRange h (off * 1<bytes>) 0<bytes>
        if kIsNull e then None else Some [||]
    else
        let n = length * 1<bytes>
        let e = bufFrozenRange h (off * 1<bytes>) n
        if kIsNull e then None
        else
            let out = Array.zeroCreate<byte> length
            if bufIsSg e = 0 then
                copyKPtrToBytes (kAdd (bufMemOf e) (off * 1<bytes>)) out 0 length
            else
                let cs = 4096 <<< bufSgOrder
                let mutable at = 0
                while at < length do
                    let start = off + at
                    let ci = start / cs
                    let within = start - ci * cs
                    let v = bufSgWord (bufMemOf e) ci
                    let chunkLen = 4096 <<< bufSgChunkOrder v
                    let count = min (length - at) (chunkLen - within)
                    copyKPtrToBytes (kAdd (bufSgChunk v) (within * 1<bytes>)) out at count
                    at <- at + count
            Some out

// A single range check pins the view for the copy. No writable alias escapes.
let bufFrozenBytes (FrozenBuf h) (length: int) =
    bufFrozenSliceBytes (FrozenBuf h) 0 length

let bufFrozenRd8 (FrozenBuf h) (off: int<bytes>) =
    let e = bufFrozenRange h off 1<bytes>
    if kIsNull e then -1
    else
        let p = if bufIsSg e = 0 then kAdd (bufMemOf e) off else bufSgAt e (int off) 1
        kRd8 p 0<bytes>

let bufFrozenLength (FrozenBuf h) =
    let e = bufFrozenRange h 0<bytes> 0<bytes>
    if kIsNull e then -1 else (bufEnt e).Len

// Bounded protocol strings only. Conversion allocates in the receiver's heap;
// the held grant pins the source throughout, without exposing a writable alias.
let bufFrozenTextBounded (FrozenBuf h) (maxLen: int) =
    let e = bufFrozenRange h 0<bytes> 0<bytes>
    if kIsNull e || maxLen < 0 || (bufEnt e).Len > maxLen || bufIsSg e <> 0 then None
    else Some (strFromBytes (bufMemOf e) ((bufEnt e).Len * 1<bytes>))

let bufFrozenText (FrozenBuf h) =
    bufFrozenTextBounded (FrozenBuf h) 4096

// Trusted compiler output only. A frozen data grant alone is NOT executable.
// Private generations never recycle; an old port cannot call a replacement.
[<Struct>]
type BoxImage = private BoxImage of FrozenBuf

// RBX1: magic, byte length, entry, text end. The packer has already
// resolved internal PC-relative references. Consume the builder on success.
let boxSeal h =
    let size = bufLen h
    let p = if size < 17 || size > 2097152 || bufIsContig h <> 1 then kptrNull else bufAtPtr h 0 size
    if kIsNull p || not (bufIsPrivate (bufCheck h)) ||
       kRd32 p 0<bytes> <> 0x31584252 || kRd32 p 4<bytes> <> size ||
       kRd32 p 8<bytes> < 16 || kRd32 p 8<bytes> >= kRd32 p 12<bytes> ||
       kRd32 p 12<bytes> > size then None
    else
        let image = bufSeal h bufExecutableBit
        if image = noFrozenBuf then None else Some (BoxImage image)

let boxSend tx tag (BoxImage image) = bufFrozenSend4 tx tag 0 image 0

let boxReceive rx handle =
    let image = bufFrozenReceive rx handle
    let e = bufFrozenRange handle 0<bytes> 16<bytes>
    if image = noFrozenBuf then None
    elif not (kIsNull e) && (bufEnt e).Gen &&& bufExecutableBit <> 0 then Some (BoxImage image)
    else
        bufFrozenRelease image
        None

let boxShare (BoxImage image) id = bufFrozenShare image id
let boxReclaim (BoxImage image) id = bufFrozenReclaim image id
let boxTake (BoxImage image) = bufFrozenTake image
let boxRelease (BoxImage image) = bufFrozenRelease image

let internal bufFrozenRefs (FrozenBuf h) =
    ipcLock bufLock
    let e = bufCheckFrozen h
    let count = if kIsNull e then 0 else (bufEnt e).Refs
    ipcUnlock bufLock
    count

let internal boxRefs (BoxImage image) = bufFrozenRefs image

// The held grant pins the bytes until this process releases or retires.
// No callbacks, suspension, heap objects or escaping native pointers.
let boxCall (BoxImage (FrozenBuf h)) (word: int64) =
    let e = bufFrozenRange h 0<bytes> 16<bytes>
    if kIsNull e then None
    else
        let p = bufMemOf e
        let ctx = rtHeapBlock () + 2048L
        Raw.wr64 (ctx - 8L) word
        Raw.wr64 (ctx + 48L) (ctx + rtCtxBytes)
        Some (Raw.callRaw1 (int64 p + int64 (kRd32 p 8<bytes>)) ctx)

// Unforgeable ring-0 trusted RBO code capability. Like BoxImage, the brand bit
// lives only in the kernel table and never on the wire; a plain FrozenBuf or
// BoxImage grant can never be relabelled as TrustedRbo.
[<Struct>]
type RboMinter = private RboMinter of int

[<Struct>]
type TrustedRbo = private TrustedRbo of FrozenBuf

let noTrustedRbo = TrustedRbo noFrozenBuf

let private rboMinterToken = 0x52424F4D
let mutable private rboMinterClaimed = false

let rboMintAuthority () : RboMinter option =
    ipcLock bufLock
    let minted =
        if rboMinterClaimed then None
        else
            rboMinterClaimed <- true
            Some (RboMinter rboMinterToken)
    ipcUnlock bufLock
    minted

let rboSealTrusted (RboMinter tok) (h: int) : TrustedRbo option =
    if tok <> rboMinterToken || h <= 0 || bufLen h <= 0 then None
    else
        let e = bufCheck h
        if kIsNull e || not (bufIsPrivate e) then None
        else
            let image = bufSeal h bufTrustedRboBit
            if image = noFrozenBuf then None else Some (TrustedRbo image)

let rboSend tx tag (TrustedRbo image) = bufFrozenSend4 tx tag 0 image 0

let rboReceive rx handle : TrustedRbo option =
    let image = bufFrozenReceive rx handle
    if image = noFrozenBuf then None
    else
        ipcLock bufLock
        let e = bufCheckFrozen handle
        let ok = not (kIsNull e) && not (kIsNull (bufHFind e (bufMe ()) bufHeldKey)) && ((bufEnt e).Gen &&& bufTrustedRboBit <> 0)
        ipcUnlock bufLock
        if ok then Some (TrustedRbo image)
        else
            bufFrozenRelease image
            None

let rboShare (TrustedRbo image) id = bufFrozenShare image id
let rboReclaim (TrustedRbo image) id = bufFrozenReclaim image id
let rboTake (TrustedRbo image) = bufFrozenTake image
let rboRelease (TrustedRbo image) = bufFrozenRelease image
let rboLength (TrustedRbo image) = bufFrozenLength image

let rboReadBytes (TrustedRbo image) : byte[] option =
    let (FrozenBuf h) = image
    ipcLock bufLock
    let e = bufCheckFrozen h
    let ok = not (kIsNull e) && not (kIsNull (bufHFind e (bufMe ()) bufHeldKey)) && ((bufEnt e).Gen &&& bufTrustedRboBit <> 0)
    let len = if ok then (bufEnt e).Len else -1
    ipcUnlock bufLock
    if not ok || len <= 0 then None
    else bufFrozenBytes image len

let bufRd8 (h: int) (off: int) =
    let a = bufAtPtr h off 1
    if kIsNull a then 0 else kRd8 a 0<bytes>
let bufRd32 (h: int) (off: int) =
    let a = bufAtPtr h off 4
    if kIsNull a then 0 else kRd32 a 0<bytes>
let bufRd64 (h: int) (off: int) =
    let a = bufAtPtr h off 8
    if kIsNull a then 0 else int (kRd64 a 0<bytes>)
let bufWr8 (h: int) (off: int) (v: int) =
    let a = bufAtPtr h off 1
    if not (kIsNull a) then kWr8 a 0<bytes> v
let bufWr32 (h: int) (off: int) (v: int) =
    let a = bufAtPtr h off 4
    if not (kIsNull a) then kWr32 a 0<bytes> v
let bufWr64 (h: int) (off: int) (v: int) =
    let a = bufAtPtr h off 8
    if not (kIsNull a) then kWr64 a 0<bytes> (int64 v)

// Copy n bytes buf -> buf, piece by piece across chunk ends. Returns n,
// or 0 (nothing copied) when either range is out of bounds / not allowed.
let bufCopy (dst: int) (doff: int) (src: int) (soff: int) (n: int) : int =
    let d0 = bufAtPtr dst doff 0
    let s0 = bufAtPtr src soff 0
    if n <= 0 || kIsNull d0 || kIsNull s0 || doff > bufCap dst - n || soff > bufCap src - n then 0
    else
        let mutable done_ = 0
        while done_ < n do
            let ds = bufSpan dst (doff + done_)
            let ss = bufSpan src (soff + done_)
            let k0 = if ds < ss then ds else ss
            let k = if k0 < n - done_ then k0 else n - done_
            kCopy (bufAtPtr dst (doff + done_) k) (bufAtPtr src (soff + done_) k) (k * 1<bytes>)
            done_ <- done_ + k
        bufCopiedBytes <- bufCopiedBytes + n
        bufCopies <- bufCopies + 1
        n

let bufFillRaw (a: KPtr) (n: int) (byteVal: int) =
    if not (kIsNull a) then
        let b = int64 (byteVal &&& 0xFF)
        let w2 = b ||| (b <<< 8)
        let w4 = w2 ||| (w2 <<< 16)
        let w = w4 ||| (w4 <<< 32)
        let n8 = n &&& ~~~7
        let mutable i = 0
        while i < n8 do
            kWr64 a (i * 1<bytes>) w
            i <- i + 8
        while i < n do
            kWr8 a (i * 1<bytes>) (byteVal &&& 0xFF)
            i <- i + 1

let bufFill (h: int) (off: int) (n: int) (byteVal: int) =
    if n > 0 && off >= 0 && off <= bufCap h - n && not (kIsNull (bufAtPtr h off 0)) then
        let mutable done_ = 0
        while done_ < n do
            let sp = bufSpan h (off + done_)
            let k = if sp < n - done_ then sp else n - done_
            bufFillRaw (bufAtPtr h (off + done_) k) k byteVal
            done_ <- done_ + k

// Allocate a backing owner local to this proc. Never expose data from a
// recycled run, including padding that a later bufSetLen could make visible.
let bufAllocPrivate (length: int<bytes>) : int =
    let h = bufAllocKind (int length) true
    if h <> 0 then
        for i = 0 to bufChunks h - 1 do
            kZero (bufChunkPtr h i) (bufChunkBytes h i * 1<bytes>)
    h

let rboMintFromBytes (minter: RboMinter) (data: byte[]) : TrustedRbo option =
    if data.Length <= 0 then None
    else
        let h = bufAllocPrivate (data.Length * 1<bytes>)
        if h = 0 then None
        else
            let copied =
                if bufIsContig h = 1 then
                    let dst = bufAddrPtr h
                    if kIsNull dst then false
                    else
                        Rt.bytesCopyIn data dst
                        true
                else
                    let mutable off = 0
                    while off < data.Length do
                        let sp = bufSpan h off
                        let k = if sp < data.Length - off then sp else data.Length - off
                        let dst = bufAtPtr h off k
                        if kIsNull dst || k <= 0 then
                            off <- data.Length + 1
                        else
                            kCopyArrayBytes dst data off k
                            off <- off + k
                    off = data.Length
            if not copied then
                bufRelease h
                None
            else
                match rboSealTrusted minter h with
                | Some rbo -> Some rbo
                | None ->
                    bufRelease h
                    None

let private bufRegionFits (size: int<bytes>) (off: int<bytes>) (n: int<bytes>) =
    off >= 0<bytes> && n > 0<bytes> && off <= size - n

let private bufRegionNew () =
    if bufRegionFree <> 0 then
        let i = bufRegionFree
        bufRegionFree <- (bufRegionRecord i).Next
        i
    elif bufRegionNext < bufRegionSlots then
        let i = bufRegionNext
        bufRegionNext <- i + 1
        i
    else 0

let private bufRegionIndex (h: int<bufregion>) =
    let i = int h &&& 0xFFF
    let gen = int h >>> 12
    if gen <= bufRegionGenBit || gen > (bufRegionGenBit ||| bufScopedGenMask) ||
       i <= 0 || i >= bufRegionNext then 0
    else
        let r = bufRegionRecord i
        if r.State = 0 || r.Generation <> (gen &&& bufScopedGenMask) then 0 else i

// Publish just the token. The queue owns no storage: retirement can revoke
// pending grants even if their words were never read. The sender always
// keeps its original backing reference; a failed enqueue creates no grant.
let bufRegionSend (tx: SendEndpoint) (h: int) (off: int<bytes>) (n: int<bytes>)
                  (access: int<bufrights>) : int<bufregion> =
    if access < bufRegionRead || access > bufRegionReadWrite then 0<bufregion>
    else
        spinLockK ringTabLock
        let struct (m, dest, channel) = epGrantTarget tx
        ipcLock bufLock
        let e = bufCheck h
        let me = bufMe ()
        let mutable token = 0<bufregion>
        if me > 0 && not (kIsNull e) && bufIsPrivate e && bufHeldBy e me &&
           bufRegionFits ((bufEnt e).Len * 1<bytes>) off n then
            if dest > 0 && ringUsedMem m < ringCapOf m - 1 && bufDestinationLive dest then
                let i = bufRegionNew ()
                if i <> 0 then
                    let mutable r = bufRegionRecord i
                    r.Channel <- channel
                    r.Issuer <- me
                    r.Receiver <- dest
                    r.Backing <- bufIdxOf e
                    r.Offset <- off
                    r.Length <- n
                    r.Access <- access
                    r.Generation <- if r.Generation >= bufScopedGenMask then 1 else r.Generation + 1
                    r.State <- 1
                    bufRcAdd e 1
                    let wire = ((bufRegionGenBit ||| r.Generation) <<< 12) ||| i
                    epMark (epMeta m) epRegions
                    if ringTryWriteMem m wire = 1 then token <- wire * 1<bufregion>
                    else bufRegionDrop i
        ipcUnlock bufLock
        spinUnlockK ringTabLock
        token

// A token is importable only on its destination connection and only once.
let bufRegionTake (rx: RecvEndpoint) (h: int<bufregion>) =
    spinLockK ringTabLock
    let channel = epGrantChannel rx
    ipcLock bufLock
    let i = bufRegionIndex h
    let ok =
        if i = 0 then false
        else
            let mutable r = bufRegionRecord i
            if r.State <> 1 || r.Receiver <> bufMe () || r.Channel <> channel then false
            else
                r.State <- 2
                true
    ipcUnlock bufLock
    spinUnlockK ringTabLock
    ok

// Either the recipient declines/releases the grant or the original issuer
// revokes it. The same lock protects data use and retirement on either death.
let private bufRegionClose (h: int<bufregion>) (issuer: bool) =
    ipcLock bufLock
    let i = bufRegionIndex h
    let ok =
        if i = 0 then false
        else
            let r = bufRegionRecord i
            let owner = if issuer then r.Issuer else r.Receiver
            if owner <> bufMe () then false
            else
                bufRegionDrop i
                true
    ipcUnlock bufLock
    ok

let bufRegionRelease h = bufRegionClose h false
let bufRegionRevoke h = bufRegionClose h true

let private bufRegionSpan (e: KPtr) (off: int) =
    if bufIsSg e = 0 then bufCapPagesE e * 4096 - off
    else
        let chunkSize = 4096 <<< bufSgOrder
        let word = bufSgWord (bufMemOf e) (off / chunkSize)
        (4096 <<< bufSgChunkOrder word) - (off % chunkSize)

let private bufRegionAddr (e: KPtr) (off: int) (n: int) =
    if bufIsSg e = 0 then kAdd (bufMemOf e) (off * 1<bytes>)
    else bufSgAt e off n

let private bufRegionCopy (h: int<bufregion>) (off: int<bytes>) (localBuf: int)
                          (localOff: int<bytes>) (n: int<bytes>) (write: bool) =
    ipcLock bufLock
    let i = bufRegionIndex h
    let mutable copied = 0<bytes>
    if i <> 0 then
        let r = bufRegionRecord i
        let right = if write then bufRegionWrite else bufRegionRead
        if r.State = 2 && r.Receiver = bufMe () && (int r.Access &&& int right) <> 0 &&
           bufRegionFits r.Length off n then
            let local = bufCheck localBuf
            if not (kIsNull local) && bufHeldBy local (bufMe ()) &&
               bufRegionFits ((bufEnt local).Len * 1<bytes>) localOff n then
                let remote = bufE r.Backing
                let remoteOff = r.Offset + off
                // Overlap is not supported by kCopy; do not partially copy.
                if remote <> local || remoteOff >= localOff + n || localOff >= remoteOff + n then
                    while copied < n do
                        let ro = int (remoteOff + copied)
                        let lo = int (localOff + copied)
                        let count = min (int (n - copied)) (min (bufRegionSpan remote ro) (bufRegionSpan local lo))
                        let ra = bufRegionAddr remote ro count
                        let la = bufRegionAddr local lo count
                        if write then kCopy ra la (count * 1<bytes>)
                        else kCopy la ra (count * 1<bytes>)
                        copied <- copied + count * 1<bytes>
                    bufCopiedBytes <- bufCopiedBytes + int n
                    bufCopies <- bufCopies + 1
    ipcUnlock bufLock
    copied

let bufRegionCopyOut h off localBuf localOff n = bufRegionCopy h off localBuf localOff n false
let bufRegionCopyIn h off localBuf localOff n = bufRegionCopy h off localBuf localOff n true

// --- GC'd owners -------------------------------------------------------------
// A BufRef is a tiny heap object owning one reference, through an rt cleaner
// (kind bufKind, token = the handle): when the BufRef dies or its proc exits,
// rt runs bufRelease at the proc's next safe point. Spawn's graph copy adopts
// a copied BufRef: bufKind's adopt gives the child its own reference.

[<NoEquality; NoComparison>]
type BufRef = { BufH: int }

let bufRefMake (h: int) : BufRef = { BufH = h }

// The native cleaner table needs pages. Register after pageInit, before the first spawn.
let bufRegisterKind () =
    cleanerKindWithAdopt
        (fun t ->
            gcPressureAdd (-(int64 (bufCap (int t))) * 1L<bytes>)
            bufRelease (int t))
        (fun t child ->
            bufAdoptFor (int t) (ipcSerialOfPid (int child))
            // Spawn adopts before the child's heap block is installed.
            let b = procBlockOf child
            kWr64 b 96<bytes> (kRd64 b 96<bytes> + int64 (bufCap (int t))))
let mutable bufKind = { Kind = -1 }
let ipcInit () =
    ringTabInit ()
    msgTabInit ()
    bufInit ()
    if kIsNull ringTab || kIsNull msgTab || kIsNull bufTable then kernelPanic "IPC tables"
    msgAllocLock <- kAdd msgMeta 2048<bytes>
    if bufKind.Kind < 0 then bufKind <- bufRegisterKind ()

let mutable bufHoldFails = 0

// Take ownership of one reference of h. If the proc's cleaner table is full
// the reference cannot be tracked: count it (bufHoldFails) so leaks show.
let bufHold (h: int) : BufRef =
    let r = bufRefMake h
    if not (cleanerAdd r bufKind (int64 h)) then
        bufHoldFails <- bufHoldFails + 1
    else
        gcPressureAdd (int64 (bufCap h) * 1L<bytes>)
    r

let bufOwn (bytes: int) : BufRef =
    let h = bufAlloc bytes
    bufHold h

// Return every pooled run to the page allocator (leak checks, low memory).
let bufPoolDrain () =
    ipcLock bufLock
    bufPoolDrainLocked () |> ignore
    ipcUnlock bufLock

let bufStatsPrint () =
    putS "[BUF] live="
    putd bufLive
    putS " pages="
    putd bufPagesLive
    putS " peak="
    putd bufPeak
    putS " allocs="
    putd bufAllocs
    putS " pool-hits="
    putd bufPoolHits
    putS " page-allocs="
    putd bufPageAllocs
    putS " cells="
    putd (gcCleanersLiveAll ())
    putS " copied="
    putd bufCopiedBytes
    putS " bad="
    putd bufBadHandle
    putS " oob="
    putd bufOob
    putS " holdfail="
    putd bufHoldFails
    nl ()
    putS "[BUFCAP] mode="
    putS (if bufCapMode = 2 then "enforce" else "audit")
    putS " implicit="
    putd bufCapImplicit
    putS " denied="
    putd bufCapDenied
    putS " strict="
    putd bufCapStrictEv
    putS " bearer="
    putd bufCapBearer
    putS " sg-bufs="
    putd bufSgAllocs
    putS " sg-cross="
    putd bufSgCross
    putS " swept="
    putd bufCapSwept
    putS " holders="
    putd bufHLive
    putS " holder-fails="
    putd bufHFails
    nl ()

// --- ring-3 mapping ------------------------------------------------------------
// Map a buf's pages into a user PML4 at va (4 KiB aligned) with U/S=1 and
// R/W per `writable`; intermediate tables are allocated (P|RW|US). The page
// count is the buf's capacity. Returns pages mapped (0 = bad handle).
// The buf must stay referenced while mapped (hold one ref for the mapping;
// bufUnmapUser clears the PTEs, then release).

// A user page-table entry: present | writable | user, table memory zeroed.
let bufPtUser = 7L

let bufPtEnsure (entry: KPtr) : KPtr =
    let e = kRd64 entry 0<bytes>
    if e &&& 1L = 1L then kvaOfPaddr ((((e &&& ((1L <<< 52) - 1L)) >>> 12) <<< 12) * 1L<paddr>)
    else
        let p = pageAllocK ()
        if not (kIsNull p) then
            kZero p pageBytes
            kWr64 entry 0<bytes> (int64 (paddrOfKva p) ||| bufPtUser)
        p

let bufPtSlot (table: KPtr) (va: int64) (shift: int) : KPtr =
    kAdd table (int ((va >>> shift) &&& 0x1FFL) * 8<bytes>)

let bufPtePtr (pml4: KPtr) (va: int64) : KPtr =
    let pdpt = bufPtEnsure (bufPtSlot pml4 va 39)
    if kIsNull pdpt then kptrNull
    else
        let pd = bufPtEnsure (bufPtSlot pdpt va 30)
        if kIsNull pd then kptrNull
        else
            let pt = bufPtEnsure (bufPtSlot pd va 21)
            if kIsNull pt then kptrNull else bufPtSlot pt va 12

let bufMapUser (root: KPtr) (h: int) (va: int64) (writable: int) : int =
    let a = bufPagePtr h 0
    if kIsNull a || kIsNull root then 0
    else
        let pages = bufCap h / 4096
        let flags = if writable = 1 then 7L else 5L
        let mutable i = 0
        while i < pages do
            let pte = bufPtePtr root (va + int64 (i * 4096))
            if not (kIsNull pte) then kWr64 pte 0<bytes> (int64 (paddrOfKva (bufPagePtr h (i * 4096))) ||| flags)
            i <- i + 1
        pages

let bufUnmapUser (root: KPtr) (va: int64) (pages: int) =
    let mutable i = 0
    while i < pages do
        let pte = bufPtePtr root (va + int64 (i * 4096))
        if not (kIsNull pte) then kWr64 pte 0<bytes> 0L
        i <- i + 1
    pageTlbFlushAll ()

// (The per-process GC heap policy and the spawn-time closure-graph copy
// moved verbatim to os/rt_heap.fs: runtime-aware code, owned by RB3/RB7.)

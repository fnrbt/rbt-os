/// Ring, endpoint and buffer-ownership state transitions shared by every architecture. Needs only
/// units.fs and addr.fs, and stays within the no-runtime subset: scalar locals and direct calls,
/// no heap, closures, tuples, overlays or module state. The caller owns the rest: serializing
/// operations, barriers, waking the peer after a commit, accounting and freeing storage.
module IpcScalar

// ---- layout -------------------------------------------------------------------
// Ring: head, tail, cap (a power of two), reader's waiter word; cap 32-bit slots; an
// architecture-sized tail that starts with the writer's waiter word; endpoint metadata.
[<Literal>]
let ringHeadOff = 0<bytes>
[<Literal>]
let ringTailOff = 4<bytes>
[<Literal>]
let ringCapOff = 8<bytes>
[<Literal>]
let ringWaiterOff = 12<bytes>
[<Literal>]
let ringHdrBytes = 16<bytes>
[<Literal>]
let ringSlotBytes = 4<bytes>

// Table entry: tagged ring pointer, generation, free/live link.
[<Literal>]
let ringTabEntry = 16<bytes>
[<Literal>]
let ringEntGen = 8<bytes>

// Endpoint metadata. A right holds the ticket of its current incarnation, 0 = closed.
[<Literal>]
let epCtl = 0<bytes>
[<Literal>]
let epSend = 4<bytes>
[<Literal>]
let epRecv = 8<bytes>
[<Literal>]
let epSender = 12<bytes>
[<Literal>]
let epReceiver = 16<bytes>
[<Literal>]
let epMoveRights = 20<bytes>
[<Literal>]
let epPrev = 24<bytes>
[<Literal>]
let epResources = 28<bytes>
[<Literal>]
let epCarrier = 32<bytes>
[<Literal>]
let epMate = 36<bytes>
// One attachment on an otherwise empty lane. Positive = held buffer,
// negative = introduced request ring. Complement the end until the length
// is consumed, so a stray length cannot claim a subsequent record's grant.
[<Literal>]
let epRecordGrant = 40<bytes>
[<Literal>]
let epRecordEnd = 44<bytes>
[<Literal>]
let ringEndpointBytes = 48<bytes>

// ---- handles and lookup ---------------------------------------------------------
// Handle: generation <<< 16 ||| index, plus 0x8000 for a bound ring. The table's pointer
// carries the kind in its low bits: 0 raw, 1 endpoint, 2 bound.
let ringHIdx (rb: int) : int = rb &&& 0x7FFF
let ringHGen (rb: int) : int = (rb >>> 16) &&& 0x7FFF
let ringBoundId (rb: int) : bool = (rb &&& 0x8000) <> 0

let ringTag (p: KPtr) : int = int (int64 p &&& 3L)
let ringIsEndpoint (p: KPtr) : bool = ringTag p = 1
let ringIsBound (p: KPtr) : bool = ringTag p = 2
let ringBase (p: KPtr) : KPtr = kAdd p (-(ringTag p) * 1<bytes>)

let ringEntryAt (table: KPtr) (idx: int) : KPtr = kAdd table (idx * ringTabEntry)

/// The tagged pointer for a live handle, else null. `count` = entries ever used.
let ringLookup (table: KPtr) (count: int) (rb: int) : KPtr =
    let idx = ringHIdx rb
    if rb <= 0 || kIsNull table || idx >= count then kptrNull
    else
        let e = ringEntryAt table idx
        if kRd32 e ringEntGen <> ringHGen rb then kptrNull
        else
            let p = kRdPtr e 0<bytes>
            if ringIsBound p = ringBoundId rb then p else kptrNull

// ---- ring words -------------------------------------------------------------------
let ringCapOf (m: KPtr) : int = kRd32 m ringCapOff
let ringSlotsEnd (cap: int) : int<bytes> = ringHdrBytes + cap * ringSlotBytes
let ringSpareOff (cap: int) : int<bytes> = ringSlotsEnd cap
let ringSlotWrite (m: KPtr) (i: int) (v: int) : unit = kWr32 m (ringHdrBytes + i * ringSlotBytes) v
let ringSlotRead (m: KPtr) (i: int) : int = kRd32 m (ringHdrBytes + i * ringSlotBytes)

let ringUsedMem (m: KPtr) : int =
    (kRd32 m ringHeadOff - kRd32 m ringTailOff) &&& (ringCapOf m - 1)

/// Free slots; one slot always stays empty.
let ringRoom (m: KPtr) : int = ringCapOf m - 1 - ringUsedMem m

/// Commit any 32-bit word. 1 = written, 0 = full.
let ringWriteWord (m: KPtr) (value: int) : int =
    let head = kRd32 m ringHeadOff
    let nextHead = (head + 1) &&& (ringCapOf m - 1)
    if nextHead = kRd32 m ringTailOff then 0
    else
        ringSlotWrite m head value
        kWr32 m ringHeadOff nextHead
        1

/// Consume a word, zero-extended so that a stored -1 differs from empty (-1L).
let ringReadWord (m: KPtr) : int64 =
    let tail = kRd32 m ringTailOff
    if kRd32 m ringHeadOff = tail then -1L
    else
        let value = ringSlotRead m tail
        kWr32 m ringTailOff ((tail + 1) &&& (ringCapOf m - 1))
        u32ToI64 value

// ---- endpoint rights ----------------------------------------------------------------
let epIdentity (rb: int) (ticket: int) : int64 = (int64 ticket <<< 32) ||| int64 rb

/// The ring named by a token, else null. Does not check the ticket.
let epLocate (table: KPtr) (count: int) (token: int64) : KPtr =
    let p = ringLookup table count (int token)
    if ringIsEndpoint p then ringBase p else kptrNull

/// Endpoint metadata; `tailBytes` is everything between the slots and it.
let meta (m: KPtr) (tailBytes: int<bytes>) : KPtr =
    kAdd m (ringSlotsEnd (ringCapOf m) + tailBytes)

/// The ring, if the token is the current incarnation of `right` and `serial` holds it.
let authorize (table: KPtr) (count: int) (tailBytes: int<bytes>) (token: int64)
              (right: int<bytes>) (holder: int<bytes>) (serial: int) : KPtr =
    let m = epLocate table count token
    let ticket = int (token >>> 32)
    if kIsNull m || ticket <= 0 then kptrNull
    else
        let data = meta m tailBytes
        if kRd32 data right = ticket && kRd32 data holder = serial then m else kptrNull

/// `authorize` for sending. A positive `expectedSerial` must also be the current receiver.
let sendTarget (table: KPtr) (count: int) (tailBytes: int<bytes>) (token: int64)
               (serial: int) (expectedSerial: int) : KPtr =
    let m = authorize table count tailBytes token epSend epSender serial
    if kIsNull m || expectedSerial <= 0 then m
    elif kRd32 (meta m tailBytes) epReceiver = expectedSerial then m
    else kptrNull

/// Rights of a new endpoint: tickets ctl, ctl + 1 (send) and ctl + 2 (receive), each movable.
let initRights (meta: KPtr) (ctl: int) (sender: int) (receiver: int) : unit =
    kWr32 meta epCtl ctl
    kWr32 meta epSend (ctl + 1)
    kWr32 meta epRecv (ctl + 2)
    kWr32 meta epSender sender
    kWr32 meta epReceiver receiver
    kWr32 meta epMoveRights 3
    kWr32 meta epResources 0
    kWr32 meta epRecordGrant 0

// ---- endpoint operations on an authorized ring ------------------------------------------
/// -2 no ring or a negative word, 0 full, 1 committed: only then wake the reader.
let trySend (m: KPtr) (value: int) : int =
    if kIsNull m || value < 0 then -2 else ringWriteWord m value

/// A word, zero-extended (>= 0): wake the writer. -1 empty; -2 no ring, or a record body that
/// must be read as a record; -3 empty and the sender has closed: discard the ring.
let tryReceive (m: KPtr) (tailBytes: int<bytes>) : int64 =
    if kIsNull m then -2L
    else
        let data = meta m tailBytes
        let grant = kRd32 data epRecordGrant
        let marker = if grant = 0 then -1 else kRd32 data epRecordEnd
        if marker >= 0 then -2L
        elif ringUsedMem m = 0 then
            if grant = 0 && kRd32 data epSend = 0 then -3L else -1L
        else
            // This word is the attached record's length; its body is now claimable.
            if grant <> 0 then kWr32 data epRecordEnd (~~~marker)
            ringReadWord m

/// Close the send right and forget the writer's waiter. The sender's serial stays readable
/// until EOF. Then wake the reader.
let stopSend (m: KPtr) (tailBytes: int<bytes>) : unit =
    kWr32 (meta m tailBytes) epSend 0
    kWr32 m (ringSpareOff (ringCapOf m)) 0

// ---- buffer ownership ---------------------------------------------------------------------
// Holder record, 32 bytes: one bucket of references with the same serial and grantor. The
// BufHolder overlay in ipc.fs has the same layout; change both together. The words not named
// here (+0 next, +4 buffer index, +28 unused) belong to the caller and are never written.
[<Literal>]
let holderSerialOff = 8<bytes>      // int64
[<Literal>]
let holderHeldOff = 16<bytes>
[<Literal>]
let holderPendOff = 20<bytes>       // grants not yet taken
[<Literal>]
let holderGrantorOff = 24<bytes>

// Grantor of a held bucket. Keys below it are pending grants bound to one endpoint;
// any other key is the serial of a pending grant's sender.
[<Literal>]
let bufHeldKey = -2

// Generation bit outside the wire handle, set by sealing.
[<Literal>]
let bufFrozenBit = 0x80000

/// The bucket of `ser` under `key`.
let holderMatches (a: KPtr) (ser: int) (key: int) : bool =
    not (kIsNull a) && int (kRd64 a holderSerialOff) = ser && kRd32 a holderGrantorOff = key

/// `ser` holds a reference here; a pending grant is not enough.
let holderIsHeld (a: KPtr) (ser: int) : bool =
    holderMatches a ser bufHeldKey && kRd32 a holderHeldOff > 0

/// `ser` has an untaken grant here from exactly `key`: a sender's serial or an endpoint key.
let holderIsPending (a: KPtr) (ser: int) (key: int) : bool =
    holderMatches a ser key && kRd32 a holderPendOff > 0

/// Make this the bucket of `ser` under `key`, with one reference.
let holderSetOne (a: KPtr) (ser: int) (key: int) : unit =
    let held = if key = bufHeldKey then 1 else 0
    kWr64 a holderSerialOff (int64 ser)
    kWr32 a holderGrantorOff key
    kWr32 a holderHeldOff held
    kWr32 a holderPendOff (1 - held)

/// Rekey a bucket in place. False, with no effect, unless it has exactly one reference.
let holderMoveOne (a: KPtr) (ser: int) (key: int) : bool =
    if kRd32 a holderHeldOff + kRd32 a holderPendOff <> 1 then false
    else
        holderSetOne a ser key
        true

/// Drop one reference of a nonempty bucket, a held one first. The caller frees an empty bucket.
let holderDropOne (a: KPtr) : unit =
    let held = kRd32 a holderHeldOff
    if held > 0 then kWr32 a holderHeldOff (held - 1)
    else kWr32 a holderPendOff (kRd32 a holderPendOff - 1)

/// The sealed generation of a buffer whose only reference `ser` holds, else 0. `flags` = the caller's
/// own generation bits, added unchanged.
let holderSeal (a: KPtr) (ser: int) (refs: int) (generation: int) (flags: int) : int =
    if refs = 1 && holderIsHeld a ser then generation ||| bufFrozenBit ||| flags else 0

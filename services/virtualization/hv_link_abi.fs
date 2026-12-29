/// Shared-page layout and admission rules of the VM link. Pure functions over
/// ints, used as is by the kernel engine and loadable in FSI after Wire.fs.
///
/// Slot n uses lane n - 1. Each lane is 32 pages: a guest-written half, then a
/// host-written half. Page 0 of a half holds its control words and 16 records;
/// pages 1..15 hold the bytes of at most one snapshot in flight.
///
/// The optional bulk aperture starts 2 MiB above lane 0: 8 MiB written by the
/// guest, then 8 MiB written by the host. Each half holds the bytes of at most
/// one larger snapshot in flight, whichever lane carries its record.
module HvLinkAbi

let pageSize = 4096
let lanePages = 32
let halfPages = 16
let maxLanes = 16

// Control words, each written only by the owner of the half.
let headOffset = 0
let tailOffset = 64
let waitingOffset = 128 // events the parked owner waits for: 1 readable, 2 writable
let closedOffset = 192  // 0, or the negative errno that ended the lane
let bulkOffset = 224    // host half of lane 0 only: bulkMagic if the aperture is mapped

// Record: kind, length, ticket, snapshot length, then the wire payload.
let slotCount = 16
let slotsOffset = 256
let slotStride = 80
let lengthOffset = 4
let ticketOffset = 8
let snapshotOffset = 12
let payloadOffset = 16

let plain = 0
let sharedBuffer = 1
let movedChannel = 2
let maxSnapshot = (halfPages - 1) * pageSize

let bulkMagic = 0x314B4C42 // "BLK1"
let bulkStart = 0x200000   // bytes above the link base
let bulkFrames = 4096
let bulkHalf = 2048
let maxBulkSnapshot = bulkHalf * pageSize
let bulkCopies = 2         // imported bulk snapshots that may be alive at once

let bootstrapSlot = 1
let generation = 1 // a slot is never reused before teardown

let errNoMemory = -12
let errFault = -14
let errInvalid = -22
let errNoSlot = -28
let errClosed = -32
let errNested = -38
let errProtocol = -71
let errOverflow = -75
let errMessageSize = -90
let errTimedOut = -110

// ---- layout -------------------------------------------------------------------

let validLaneCount count = count >= 1 && count <= maxLanes

/// Link pages, two nested tables, and per lane 15 pages of copy-in plus the two
/// proxy rings of an accepted channel.
let pages laneCount = lanePages * laneCount + 2 + 17 * laneCount

/// pages plus the aperture, its eight nested tables, and the retained copies.
/// A copy is charged as a scatter buffer: 2048 pages and its list page.
let bulkPages laneCount = pages laneCount + bulkFrames + 8 + bulkCopies * (bulkHalf + 1)

/// Whether the guest may write this page of the aperture.
let writable page = page >= 0 && page < lanePages * maxLanes && page % lanePages < halfPages

/// First page of the half that the host (or the guest) writes.
let halfPage host lane = lane * lanePages + (if host then halfPages else 0)

/// First bulk page that the host (or the guest) writes.
let bulkPage host = if host then bulkHalf else 0

let slotOffset cursor = slotsOffset + (cursor &&& (slotCount - 1)) * slotStride

// ---- cursors --------------------------------------------------------------------
// Free running and compared by signed distance, so they may wrap. A peer cursor
// may only advance from the last accepted one, and never past our own state.

let acceptHead ownTail lastHead head =
    let unread = head - ownTail
    unread >= lastHead - ownTail && unread <= slotCount

let acceptTail ownHead lastTail tail =
    let queued = ownHead - tail
    queued >= 0 && queued <= ownHead - lastTail

let hasRoom ownHead peerTail = ownHead - peerTail < slotCount

/// The peer has consumed every record before marker.
let consumed marker peerTail = peerTail - marker >= 0

// ---- records --------------------------------------------------------------------

let recordLength words kind = 12 + words * 4 + (if kind = movedChannel then 8 else 0)
let recordWords length kind = length / 4 - 3 - (if kind = movedChannel then 2 else 0)

let validLength kind length =
    length >= recordLength 0 kind && length <= 64 && length % 4 = 0

let validSnapshot bytes = bytes >= 1 && bytes <= maxSnapshot

/// Whether a valid snapshot travels in the bulk aperture.
let isBulk bytes = bytes > maxSnapshot

let validSnapshotIn bulk bytes = validSnapshot bytes || (bulk && isBulk bytes && bytes <= maxBulkSnapshot)

let validRecordIn bulk kind length ticket snapshot =
    kind >= plain && kind <= movedChannel && validLength kind length &&
    (ticket = 0) = (kind = plain) &&
    (if kind = sharedBuffer then validSnapshotIn bulk snapshot else snapshot = 0)

let validRecord kind length ticket snapshot = validRecordIn false kind length ticket snapshot

// Positive IDs are operations; replies use the negated operation ID.
let validId id = id <> 0 && id <> -2147483648

/// Tickets are uint32 values, increasing per lane and direction. 0 = exhausted.
let nextTicket last = if last = -1 then 0 else last + 1
let ticketAfter (last: int) (ticket: int) = uint32 ticket > uint32 last

// ---- channel slots ----------------------------------------------------------------

/// The host delegates channels on even slots, the guest on odd ones above 1.
let publishes host slot = slot > bootstrapSlot && (slot % 2 = 0) = host

let grantWord slot = slot ||| (generation <<< 16)

/// The slot named by a grant that this side received, or 0 if it is invalid.
let grantedSlot host laneCount word =
    let slot = word &&& 0xFFFF
    if word = grantWord slot && slot <= laneCount && publishes (not host) slot then slot else 0

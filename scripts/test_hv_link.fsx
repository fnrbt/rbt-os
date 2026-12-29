// Admission rules of the VM link, exercised on the production ABI helpers.
#load "../services/virtualization/hv_link_abi.fs"

open System
open HvLinkAbi

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

// ---- cursors, including across the int32 wrap -----------------------------------

for own in [ 0; 1000; Int32.MaxValue - 3; Int32.MaxValue; Int32.MinValue; -1 ] do
    let at name = sprintf "%s (cursor %d)" name own
    // The peer produces: own is our tail, and head own + 2 was accepted before.
    let accept head = acceptHead own (own + 2) head
    check (at "head may stand still") (accept (own + 2))
    check (at "head may fill the ring") (accept (own + slotCount))
    check (at "head may not overfill the ring") (not (accept (own + slotCount + 1)))
    check (at "head may not regress") (not (accept (own + 1)))
    check (at "head may not fall behind our tail") (not (accept (own - 1)))
    check (at "head may not jump half the range") (not (accept (own + Int32.MinValue)))

    // The peer consumes: own is the last accepted tail, and we produced 6 more.
    let head = own + 6
    let accept tail = acceptTail head own tail
    check (at "tail may stand still") (accept own)
    check (at "tail may catch up") (accept head)
    check (at "tail may not pass our head") (not (accept (head + 1)))
    check (at "tail may not regress") (not (accept (own - 1)))

    check (at "room for the last record") (hasRoom (own + slotCount - 1) own)
    check (at "no room when full") (not (hasRoom (own + slotCount) own))
    check (at "marker reached") (consumed own own && consumed own (own + 1))
    check (at "marker not reached") (not (consumed own (own - 1)))

check "record slots continue across the wrap"
    (slotOffset Int32.MaxValue = slotsOffset + (slotCount - 1) * slotStride
     && slotOffset Int32.MinValue = slotsOffset)
check "records fit the control page" (slotOffset (slotCount - 1) + slotStride <= pageSize)

// ---- sizes ------------------------------------------------------------------------

check "snapshot limits" (validSnapshot 1 && validSnapshot 61440)
for bytes in [ 0; -1; 61441; 65536; Int32.MaxValue; Int32.MinValue ] do
    check (sprintf "snapshot of %d bytes refused" bytes) (not (validSnapshot bytes))
    check (sprintf "record with %d snapshot bytes refused" bytes)
        (not (validRecord sharedBuffer 12 1 bytes))

for kind in [ plain; sharedBuffer; movedChannel ] do
    let least = recordLength 0 kind
    check (sprintf "kind %d length limits" kind) (validLength kind least && validLength kind 64)
    for length in [ least - 4; least + 1; 68; -4; Int32.MaxValue ] do
        check (sprintf "kind %d length %d refused" kind length) (not (validLength kind length))
    check (sprintf "kind %d words round trip" kind)
        (recordWords (recordLength 5 kind) kind = 5)

// ---- tickets ----------------------------------------------------------------------

check "valid records"
    (validRecord plain 12 0 0
     && validRecord sharedBuffer 12 1 61440
     && validRecord sharedBuffer 12 -1 1
     && validRecord movedChannel 20 1 0)
check "plain record with a ticket refused" (not (validRecord plain 12 1 0))
check "plain record with a snapshot refused" (not (validRecord plain 12 0 1))
check "snapshot without a ticket refused" (not (validRecord sharedBuffer 12 0 4096))
check "channel without a ticket refused" (not (validRecord movedChannel 20 0 0))
check "channel with a snapshot refused" (not (validRecord movedChannel 20 1 4096))
check "unknown kinds refused" (not (validRecord 3 20 1 0) && not (validRecord -1 20 1 0))

for last in [ 0; 7; Int32.MaxValue; Int32.MinValue; -2 ] do
    let next = nextTicket last
    check (sprintf "ticket after %d accepted" last) (next <> 0 && ticketAfter last next)
    check (sprintf "ticket after %d not replayed" last) (not (ticketAfter next next))
    check (sprintf "ticket %d is stale after its successor" last) (not (ticketAfter next last))
check "tickets do not wrap" (nextTicket -1 = 0 && not (ticketAfter -1 0) && not (ticketAfter -1 1))

// ---- bulk snapshots ---------------------------------------------------------------

let bulkLimit = 8 * 1024 * 1024 // one direction of the aperture
let sharedIn bulk ticket bytes = validRecordIn bulk sharedBuffer (recordLength 0 sharedBuffer) ticket bytes

for bytes in [ 1; maxSnapshot ] do
    check (sprintf "snapshot of %d bytes needs no aperture" bytes)
        (Seq.forall (fun bulk -> validSnapshotIn bulk bytes && sharedIn bulk 1 bytes) [ false; true ])

for bytes in [ maxSnapshot + 1; bulkLimit - 1; bulkLimit ] do
    check (sprintf "bulk snapshot of %d bytes accepted" bytes) (validSnapshotIn true bytes)
    check (sprintf "bulk record with %d snapshot bytes accepted" bytes) (sharedIn true 1 bytes)
    check (sprintf "snapshot of %d bytes refused without the aperture" bytes) (not (validSnapshotIn false bytes))
    check (sprintf "record with %d snapshot bytes refused without the aperture" bytes) (not (sharedIn false 1 bytes))

for bytes in [ bulkLimit + 1; Int32.MaxValue; Int32.MinValue; -1; 0 ] do
    check (sprintf "bulk snapshot of %d bytes refused" bytes) (not (validSnapshotIn true bytes))
    check (sprintf "bulk record with %d snapshot bytes refused" bytes) (not (sharedIn true 1 bytes))

// The aperture only raises the snapshot limit; every other record rule still holds.
let plainLength = recordLength 0 plain
let channelLength = recordLength 0 movedChannel
check "bulk mode keeps plain and channel records"
    (validRecordIn true plain plainLength 0 0 && validRecordIn true movedChannel channelLength 1 0)
check "bulk snapshot without a ticket refused" (not (sharedIn true 0 bulkLimit))
check "bulk mode refuses a plain record with a ticket" (not (validRecordIn true plain plainLength 1 0))
check "bulk mode refuses a channel without a ticket" (not (validRecordIn true movedChannel channelLength 0 0))
check "plain record with a bulk snapshot refused" (not (validRecordIn true plain plainLength 0 bulkLimit))
check "channel with a bulk snapshot refused" (not (validRecordIn true movedChannel channelLength 1 bulkLimit))
for kind in [ plain - 1; movedChannel + 1 ] do
    for bytes in [ 0; bulkLimit ] do
        check (sprintf "bulk mode refuses kind %d with %d snapshot bytes" kind bytes)
            (not (validRecordIn true kind channelLength 1 bytes))

// ---- endpoint grants --------------------------------------------------------------

for slot in 2 .. maxLanes do
    let fromHost = slot % 2 = 0
    let word = grantWord slot
    let name = sprintf "slot %d" slot
    check (name + " has one publisher") (publishes fromHost slot && not (publishes (not fromHost) slot))
    check (name + " accepted by the other side") (grantedSlot (not fromHost) maxLanes word = slot)
    check (name + " refused by its publisher") (grantedSlot fromHost maxLanes word = 0)
    check (name + " refused beyond the lane count") (grantedSlot (not fromHost) (slot - 1) word = 0)
    for forged in [ slot; slot ||| ((generation + 1) <<< 16); word ||| Int32.MinValue ] do
        check (sprintf "%s forged as %x refused" name forged)
            (grantedSlot (not fromHost) maxLanes forged = 0)

for host in [ true; false ] do
    for word in [ 0; -1; grantWord 0; grantWord bootstrapSlot; grantWord (maxLanes + 1); grantWord (maxLanes + 2) ] do
        check (sprintf "grant %x refused (host %b)" word host) (grantedSlot host maxLanes word = 0)

// ---- lanes and budget -------------------------------------------------------------

check "lane count limits" (validLaneCount 1 && validLaneCount maxLanes)
check "lane count out of range" (not (validLaneCount 0) && not (validLaneCount -1) && not (validLaneCount (maxLanes + 1)))

for lane in 0 .. maxLanes - 1 do
    let guest = halfPage false lane
    let host = halfPage true lane
    check (sprintf "lane %d is two adjacent halves" lane)
        (guest = lane * 32 && host = guest + 16 && host + halfPages = halfPage false (lane + 1))
    check (sprintf "lane %d guest half is writable" lane)
        (Seq.forall writable (seq { guest .. guest + halfPages - 1 }))
    check (sprintf "lane %d host half is read-only" lane)
        (not (Seq.exists writable (seq { host .. host + halfPages - 1 })))
check "pages outside the aperture are read-only" (not (writable -1) && not (writable (32 * maxLanes)))

// Only a lower bound: the budget also holds reserves whose size may change.
let nestedTables = 2
for lanes in 1 .. maxLanes do
    check (sprintf "budget covers %d lanes and nested tables" lanes) (pages lanes >= 32 * lanes + nestedTables)
    check (sprintf "lane %d adds at least its own pages" lanes) (pages lanes - pages (lanes - 1) >= 32)

// Both directions of the aperture, plus at least two private copies kept by importers.
let bulkSnapshotPages = bulkLimit / pageSize
let leastCopies = 2
for lanes in 1 .. maxLanes do
    check (sprintf "bulk budget of %d lanes covers the aperture and retained copies" lanes)
        (bulkPages lanes - pages lanes >= (2 + leastCopies) * bulkSnapshotPages)

printfn "hv_link tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1

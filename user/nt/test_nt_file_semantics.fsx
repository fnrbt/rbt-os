// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_file_semantics.fsx
//
// Byte range locks, change notification, oplocks, reparse points, sparse files
// and section pins, through NtFileService.dispatch over CowFs on a RAM disk.
// Expected buffers and ranges are built here from the NT layouts, not by the
// service. Where NT or the ABI leaves a status open, any error will do.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"
#load "NtFileNames.fs" "NtFileService.fs"

open System
open System.Text

type Client = NtFileService.Client
type Request = NtFileService.Request
type Reply = NtFileService.Reply

let equal what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let sameBytes what (expected: byte[]) (actual: byte[]) =
    equal (what + " length") expected.Length actual.Length
    match Seq.tryFindIndex id (Seq.map2 (<>) expected actual) with
    | Some i -> failwithf "%s: byte %d is %d, expected %d" what i actual.[i] expected.[i]
    | None -> ()

let ascii (s: string) = Encoding.ASCII.GetBytes s
let u16 (s: string) = Encoding.Unicode.GetBytes s
let text (b: byte[]) = Encoding.Unicode.GetString b
/// Never zero, so stale data cannot pass for a hole.
let pattern seed n = Array.init n (fun i -> byte (1 + (i * 31 + i / 256 * 7 + seed) % 255))

// ---- NT constants ----

let success = 0u
let statusPending = 0x103u
let notifyEnumDir = 0x10Cu
let oplockBreakInProgress = 0x108u
let bufferOverflow = 0x80000005u
let invalidHandle = 0xC0000008u
let invalidParameter = 0xC000000Du
let endOfFile = 0xC0000011u
let accessDenied = 0xC0000022u
let bufferTooSmall = 0xC0000023u
let objectNameNotFound = 0xC0000034u
let fileLockConflict = 0xC0000054u
let lockNotGranted = 0xC0000055u
let rangeNotLocked = 0xC000007Eu
let oplockNotGranted = 0xC00000E2u
let invalidOplockProtocol = 0xC00000E3u
let cancelled = 0xC0000120u
let notFound = 0xC0000225u
let userMappedFile = 0xC0000243u
let notAReparsePoint = 0xC0000275u

let readData, writeData, execute = 0x1u, 0x2u, 0x20u
let readAttributes, writeAttributes = 0x80u, 0x100u
let delete, synchronize, all = 0x10000u, 0x100000u, 0x001F01FFu
let maximumAllowed, genericExecute = 0x02000000u, 0x20000000u
let shareAll = 7u
let supersede, openExisting, createNew, overwrite = 0u, 1u, 2u, 4u
let directoryFile, openReparsePoint = 0x1u, 0x200000u
let attrHidden, attrSparse, attrReparse = 0x2u, 0x200u, 0x400u

let opOpen, opQuery, opRead, opWrite, opFlush, opSetEof, opSetBasic, opDisposition = 1, 2, 3, 4, 5, 6, 7, 8
let opRename, opLink, opEnumerate, opCleanup, opClose, opDuplicate = 9, 10, 11, 12, 13, 14
let opLock, opUnlock, opNotify, opOplock, opAck, opPoll, opCancel = 19, 20, 21, 22, 23, 24, 25
let opSetReparse, opGetReparse, opDeleteReparse, opSparse, opZero, opRanges = 26, 27, 28, 29, 30, 31
let opAllocation = 32
let opPin, opUnpin, opPageIn, opPageOut = 40, 41, 42, 43

// ---- Device and volumes ----

let page = 4096

/// A volatile cache in front of durable blocks; only a flush moves them across.
type Disk(image: Map<int64, byte[]>) =
    let mutable durable = image
    let mutable cache = image
    let capacity = 4096L
    let check index (data: byte[]) : Result<unit, BlockClient.BlockError> =
        if data.Length <> page then Error BlockClient.InvalidArg
        elif index < 0L || index >= capacity then Error BlockClient.OutOfBounds
        else Ok ()
    member _.Durable = durable
    member _.Device : BlockClient.Device =
        { Capacity = capacity
          BlockSize = page
          Writable = true
          IsLive = fun () -> true
          Read = fun index data ->
            check index data
            |> Result.map (fun () ->
                match Map.tryFind index cache with
                | Some block -> Array.blit block 0 data 0 page
                | None -> Array.fill data 0 page 0uy)
          Write = fun index data ->
            check index data |> Result.map (fun () -> cache <- Map.add index (Array.copy data) cache)
          Flush = fun () ->
            durable <- cache
            Ok () }

let mutable clock = 133000000000000000UL
let now () =
    clock <- clock + 10000UL
    clock

let scoped what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: %A" what e

let granted what (result: Result<'a, uint32>) : 'a =
    match result with
    | Ok value -> value
    | Error status -> failwithf "%s: status %08X" what status

let fresh () =
    let disk = Disk(Map.empty)
    disk, NtFileService.mount (CowFs.format disk.Device |> scoped "format") now |> granted "mount"

let cold (disk: Disk) =
    let next = Disk(disk.Durable)
    NtFileService.mount (CowFs.openVolume next.Device |> scoped "cold open") now |> granted "cold mount"

let grant volume holder root : Client =
    NtFileService.grant volume holder 1UL (fun () -> true) (u16 root) all |> granted ("grant " + root)
let full volume holder = grant volume holder "\\"

// ---- Requests ----

let req op : Request = NtFileService.request op
let send (client: Client) (request: Request) : Reply = NtFileService.dispatch client request

let status what expected (reply: Reply) =
    if reply.Status <> expected then failwithf "%s: expected status %08X, got %08X" what expected reply.Status
let good what (reply: Reply) : Reply =
    status what success reply
    reply
let ok what reply = good what reply |> ignore
/// An error whose exact status is open. Pending and break in progress are not errors.
let refused what (reply: Reply) =
    if reply.Status < 0xC0000000u then failwithf "%s: expected an error, got %08X" what reply.Status

/// Every open can query and wait; neither right shares, breaks or conflicts.
let openReq path access share disposition : Request =
    { req opOpen with
        Name = u16 path
        Access = access ||| readAttributes ||| synchronize
        Share = share
        Disposition = disposition }
let tryOpen client path access : Reply = send client (openReq path access shareAll openExisting)
let hold client path access : uint64 = (tryOpen client path access |> good ("open " + path)).Handle
let cleanup client h = send client { req opCleanup with Handle = h } |> ok "cleanup"
let close client h = send client { req opClose with Handle = h } |> ok "close"
let drop client h =
    cleanup client h
    close client h
let using client path access (body: uint64 -> 'a) : 'a =
    let h = hold client path access
    let result = body h
    drop client h
    result

let query client h : Reply = send client { req opQuery with Handle = h } |> good "query"
let info client path : Reply = using client path 0u (query client)
/// The key is the one under which the caller took its locks.
let readKey client h key offset count : Reply =
    send client { req opRead with Handle = h; Access = key; Offset = offset; Length = count }
let writeKey client h key offset data : Reply =
    send client { req opWrite with Handle = h; Access = key; Offset = offset; Data = data }
let readAt client h offset count : byte[] = (readKey client h 0u offset count |> good "read").Data
let writeAt client h offset data = writeKey client h 0u offset data |> ok "write"
let setEof client h size : Reply = send client { req opSetEof with Handle = h; Offset = size }
let flush client h = send client { req opFlush with Handle = h } |> ok "flush"
let dispose client h : Reply = send client { req opDisposition with Handle = h; Flag = true }

let put client path (data: byte[]) =
    let h = (send client (openReq path all shareAll createNew) |> good ("create " + path)).Handle
    if data.Length > 0 then writeAt client h 0UL data
    drop client h
let mkdir client path =
    let request : Request = { openReq path all shareAll createNew with Options = directoryFile }
    drop client (send client request |> good ("mkdir " + path)).Handle
let load client path : byte[] =
    using client path readData (fun h -> readAt client h 0UL (int (query client h).Size))
let moveReply client path target replace : Reply =
    using client path all (fun h ->
        send client { req opRename with Handle = h; Name = u16 target; Flag = replace })
let rename client path target = moveReply client path target false |> ok ("rename " + path)
let unlink client path = using client path delete (fun h -> dispose client h |> ok ("delete " + path))

let entries client path : (string * Reply) list =
    using client path readData (fun h ->
        let rec next index : (string * Reply) list =
            let reply = send client { req opEnumerate with Handle = h; Offset = index }
            if reply.Status <> success then [] else (text reply.Name, reply) :: next (index + 1UL)
        next 0UL |> List.sortBy fst)
let names client path = entries client path |> List.map fst

/// A client which revoke then cleans up after, as when its process dies.
let whileAlive volume holder (body: Client -> 'a) : 'a =
    let client = full volume holder
    let result = body client
    NtFileService.revoke client
    result

// ---- Tickets ----

let ticket what (reply: Reply) : uint64 =
    status what statusPending reply
    equal (what + " has a ticket") true (reply.Id <> 0UL)
    reply.Id
let poll client h id : Reply = send client { req opPoll with Handle = h; Related = id }
let waiting what client h id = status (what + " still waits") statusPending (poll client h id)

/// Take a completion, which must be there, and can be taken only once.
let completed what client h id : Reply =
    let reply = poll client h id
    if reply.Status = statusPending then failwithf "%s: still pending" what
    refused (what + " completes once") (poll client h id)
    reply

let tryCancel client h id : Reply = send client { req opCancel with Handle = h; Related = id }
/// The cancel itself succeeds, and the poll after it gives STATUS_CANCELLED.
let cancel what client h id =
    tryCancel client h id |> ok what
    status (what + " cancels once") notFound (tryCancel client h id)
    status what cancelled (completed what client h id)

// ---- Byte range locks ----

let shared, exclusive = 0u, 2u
let failNow = 1u
let lock client h key options start length : Reply =
    send client { req opLock with Handle = h; Access = key; Options = options; Offset = start; Creation = length }
let tryLock client h key kind start length = lock client h key (kind ||| failNow) start length
let unlock client h key start length : Reply =
    send client { req opUnlock with Handle = h; Access = key; Offset = start; Creation = length }

let rangeLocks () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    let original = pattern 1 100
    put a "f" original
    let ha, second, hb = hold a "f" (readData ||| writeData), hold a "f" (readData ||| writeData), hold b "f" (readData ||| writeData)

    // Exclusive [10, 20) under key 7 stops everyone but that key of that open.
    tryLock a ha 7u exclusive 10UL 10UL |> ok "exclusive lock"
    let copy = (send a { req opDuplicate with Handle = ha } |> good "duplicate").Handle
    for what, client, h, key in [ "other client", b, hb, 7u; "other open", a, second, 7u; "other key", a, ha, 8u ] do
        for start, count in [ 10UL, 1; 19UL, 1; 0UL, 100 ] do
            status (what + " reads") fileLockConflict (readKey client h key start count)
            status (what + " writes") fileLockConflict (writeKey client h key start (Array.zeroCreate count))
        for kind in [ shared; exclusive ] do
            status (what + " locks") lockNotGranted (tryLock client h key kind 19UL 5UL)
        sameBytes (what + " reads below") (Array.take 10 original) (readKey client h key 0UL 10 |> good "below").Data
        sameBytes (what + " reads above") (Array.skip 20 original) (readKey client h key 20UL 80 |> good "above").Data
    for what, h in [ "owner", ha; "duplicate", copy ] do
        sameBytes (what + " reads all") original (readKey a h 7u 0UL 100 |> good what).Data
        writeKey a h 7u 10UL [| original.[10] |] |> ok (what + " writes")
    drop a copy
    status "a duplicate's close keeps the lock" fileLockConflict (readKey b hb 0u 10UL 1)
    tryLock b hb 0u exclusive 20UL 5UL |> ok "adjacent lock"
    unlock b hb 0u 20UL 5UL |> ok "adjacent unlock"

    // Only the exact lock can be released.
    for what, client, h, key, start, length in
        [ "wrong key", a, ha, 8u, 10UL, 10UL; "part", a, ha, 7u, 10UL, 5UL
          "wrong open", a, second, 7u, 10UL, 10UL; "wrong client", b, hb, 7u, 10UL, 10UL ] do
        status ("unlock: " + what) rangeNotLocked (unlock client h key start length)
    unlock a ha 7u 10UL 10UL |> ok "unlock"
    status "unlock twice" rangeNotLocked (unlock a ha 7u 10UL 10UL)

    // Shared locks coexist and stop every write, even the owner's.
    tryLock a ha 0u shared 0UL 10UL |> ok "first shared"
    tryLock b hb 0u shared 5UL 10UL |> ok "second shared"
    status "exclusive over shared" lockNotGranted (tryLock b hb 0u exclusive 0UL 5UL)
    for client, h in [ a, ha; b, hb ] do
        sameBytes "shared read" original (readAt client h 0UL 100)
        status "write under a shared lock" fileLockConflict (writeKey client h 0u 0UL [| 0uy |])
    unlock a ha 0u 0UL 10UL |> ok "unlock first shared"
    unlock b hb 0u 5UL 10UL |> ok "unlock second shared"
    sameBytes "refused writes changed nothing" original (load a "f")

    // Ranges are 64 bits wide, and may lie beyond the end of the file.
    let far = 5UL <<< 32
    tryLock a ha 0u exclusive far 10UL |> ok "far lock"
    status "far conflict" lockNotGranted (tryLock b hb 0u shared (far + 9UL) 1UL)
    sameBytes "no conflict at the low half" (Array.take 10 original) (readAt b hb 0UL 10)
    unlock a ha 0u far 10UL |> ok "far unlock"
    refused "range wraps" (tryLock a ha 0u exclusive (UInt64.MaxValue - 4UL) 10UL)
    tryLock a ha 0u exclusive 0UL UInt64.MaxValue |> ok "whole range"
    status "whole range conflict" fileLockConflict (readKey b hb 0u 99UL 1)
    // Cleanup is enough.
    cleanup a ha
    sameBytes "cleanup unlocks" original (readAt b hb 0UL 100)
    close a ha

let waitingLocks () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    put a "f" (ascii "data")
    let hb = hold b "f" (readData ||| writeData)
    let access = readData ||| writeData
    let blocked what =
        let id = lock b hb 0u exclusive 0UL 4UL |> ticket what
        waiting what b hb id
        id
    /// The waiter must now own the range, so that others are refused.
    let handedOver what id =
        // Too late to cancel, which must not consume the result either.
        status (what + " and a late cancel") notFound (tryCancel b hb id)
        completed what b hb id |> ok what
        using a "f" access (fun h -> status (what + " owns it") lockNotGranted (tryLock a h 0u shared 0UL 1UL))
        unlock b hb 0u 0UL 4UL |> ok (what + " unlocks")

    let h = hold a "f" access
    tryLock a h 0u exclusive 0UL 4UL |> ok "lock"
    let id = blocked "unlock"
    refused "another client polls" (poll a h id)
    refused "another client cancels" (tryCancel a h id)
    unlock a h 0u 0UL 4UL |> ok "release"
    handedOver "unlock" id

    tryLock a h 0u shared 2UL 1UL |> ok "lock again"
    let id = blocked "close"
    drop a h
    handedOver "close" id

    let id =
        whileAlive volume 3UL (fun dying ->
            tryLock dying (hold dying "f" access) 0u exclusive 0UL 4UL |> ok "dying client locks"
            blocked "revocation")
    handedOver "revocation" id

    // A waiter which has given up or gone must not be handed the range later.
    let h = hold a "f" access
    tryLock a h 0u exclusive 0UL 4UL |> ok "lock"
    let id = blocked "cancel"
    cancel "cancelled lock" b hb id
    let other = hold b "f" access
    lock b other 0u exclusive 0UL 4UL |> ticket "closing waiter" |> ignore
    drop b other
    unlock a h 0u 0UL 4UL |> ok "release"
    tryLock a h 0u exclusive 0UL 4UL |> ok "nobody else took it"
    drop a h

/// Two processes with one file object, as after DuplicateHandle or inheritance. A
/// process is named in Related, whichever handle it uses.
let processLocks () =
    let _, volume = fresh ()
    let a = full volume 1UL
    let original = pattern 3 100
    put a "f" original
    let access = readData ||| writeData
    let h = hold a "f" access
    let copy = (send a { req opDuplicate with Handle = h } |> good "duplicate").Handle
    let owner, other = 0x1234UL, 0x5678UL
    let by user (r: Request) : Reply = send a { r with Related = user }
    let range op handle key options start length : Request =
        { req op with Handle = handle; Access = key; Options = options; Offset = start; Creation = length }
    let take user handle key kind start length = by user (range opLock handle key (kind ||| failNow) start length)
    let wait user handle key kind start length = by user (range opLock handle key kind start length)
    let release user handle key start length = by user (range opUnlock handle key 0u start length)
    let read user handle key start count =
        by user { req opRead with Handle = handle; Access = key; Offset = start; Length = count }
    let write user handle key start data =
        by user { req opWrite with Handle = handle; Access = key; Offset = start; Data = data }
    let zeroBy user handle start length = by user (range opZero handle 0u 0u start length)

    // The process counts, and not the handle. An unnamed one is no exception.
    take owner h 0u exclusive 10UL 10UL |> ok "exclusive"
    for what, user in [ "other process", other; "unnamed process", 0UL ] do
        for handle in [ h; copy ] do
            for start, count in [ 10UL, 1; 19UL, 1; 0UL, 100 ] do
                status (what + " reads") fileLockConflict (read user handle 0u start count)
                status (what + " writes") fileLockConflict (write user handle 0u start (Array.zeroCreate count))
                status (what + " zeroes") fileLockConflict (zeroBy user handle start (uint64 count))
            for kind in [ shared; exclusive ] do
                status (what + " locks") lockNotGranted (take user handle 0u kind 19UL 5UL)
            status (what + " unlocks") rangeNotLocked (release user handle 0u 10UL 10UL)
            sameBytes (what + " reads beside") (Array.take 10 original) (read user handle 0u 0UL 10 |> good what).Data
    for handle in [ h; copy ] do
        status "the owner's other key" fileLockConflict (read owner handle 1u 10UL 1)
        sameBytes "refusals changed nothing" original (read owner handle 0u 0UL 100 |> good "owner reads").Data
        write owner handle 0u 10UL (Array.sub original 10 10) |> ok "owner writes"
    zeroBy owner copy 10UL 2UL |> ok "owner zeroes"
    write owner h 0u 10UL (Array.sub original 10 2) |> ok "owner restores"

    // Only the owner may lay a shared lock over its exclusive one. The exclusive one
    // goes first, and what is left admits every reader and no writer.
    take owner copy 0u shared 10UL 10UL |> ok "layered"
    status "layered by the other process" lockNotGranted (take other h 0u shared 10UL 10UL)
    release owner h 0u 10UL 10UL |> ok "unlock the exclusive one"
    sameBytes "read under the shared one" original (read other h 0u 0UL 100 |> good "shared").Data
    for user in [ owner; other ] do
        status "write under the shared one" fileLockConflict (write user h 0u 10UL [| 0uy |])
        status "zero under the shared one" fileLockConflict (zeroBy user h 10UL 1UL)

    // Equal locks of two processes are told apart when released.
    take other h 0u shared 10UL 10UL |> ok "both share"
    release owner h 0u 10UL 10UL |> ok "owner unlocks"
    status "owner unlocks twice" rangeNotLocked (release owner h 0u 10UL 10UL)
    status "the other lock stays" fileLockConflict (write owner h 0u 10UL [| 0uy |])
    release other copy 0u 10UL 10UL |> ok "other unlocks"

    // A lock which had to wait belongs to the process that asked, whoever polls.
    take owner h 0u exclusive 0UL 4UL |> ok "lock"
    let id = wait other h 0u exclusive 0UL 4UL |> ticket "other waits"
    waiting "other" a h id
    status "waiting is not owning" rangeNotLocked (release other h 0u 0UL 4UL)
    release owner h 0u 0UL 4UL |> ok "hand over"
    completed "handed over" a copy id |> ok "handed over"
    status "the old owner reads" fileLockConflict (read owner h 0u 0UL 1)
    status "the old owner unlocks" rangeNotLocked (release owner h 0u 0UL 4UL)
    read other h 0u 0UL 1 |> ok "the new owner reads"
    release other h 0u 0UL 4UL |> ok "the new owner unlocks"

    // A holder goes ahead of a waiter, or it could wait for itself. A process which
    // only shares its file object takes its turn.
    let hb = hold a "f" access
    take owner h 0u shared 0UL 4UL |> ok "holder"
    let first = by other (range opLock hb 0u exclusive 0UL 4UL) |> ticket "exclusive waiter"
    let second = wait other h 0u shared 0UL 4UL |> ticket "shared waiter"
    wait owner h 0u shared 0UL 4UL |> ok "the holder does not queue"
    cancel "cancelled waiter" a h second
    for _ in 1 .. 2 do release owner h 0u 0UL 4UL |> ok "holder unlocks"
    completed "exclusive waiter" a hb first |> ok "exclusive waiter"
    release other hb 0u 0UL 4UL |> ok "waiter unlocks"
    take owner h 0u exclusive 0UL 4UL |> ok "the cancelled waiter got nothing"

    // Paging heeds no lock, whoever asks. The last cleanup drops every process's.
    take other h 0u exclusive 50UL 4UL |> ok "second owner"
    send a { req opPin with Handle = h; Access = 1u } |> ok "pin"
    let out : Request = { req opPageOut with Handle = h; Access = 1u; Data = original }
    let back : Request = { req opPageIn with Handle = h; Access = 1u; Length = 100 }
    for user in [ 0UL; owner; other ] do
        by user out |> ok "page out"
        sameBytes "page in" original (by user back |> good "page in").Data
    drop a copy
    status "a lock outlives a duplicate" fileLockConflict (read owner hb 0u 50UL 1)
    cleanup a h
    sameBytes "cleanup drops all" original (read 0UL hb 0u 0UL 100 |> good "after cleanup").Data
    close a h
    drop a hb

// ---- Change notification ----

let added, removed, modified, renamedOld, renamedNew = 1u, 2u, 3u, 4u, 5u
let nameFilter, dataFilter = 0x3u, 0x18u // file and directory names; size and last write

/// FILE_NOTIFY_INFORMATION: next offset, action, name bytes, name.
let changes what (reply: Reply) : (uint32 * string) list =
    status what success reply
    equal (what + " length") (uint32 reply.Data.Length) reply.Information
    let word at = BitConverter.ToUInt32(reply.Data, at)
    let rec next at =
        equal (what + " alignment") 0 (at % 4)
        let change = word (at + 4), Encoding.Unicode.GetString(reply.Data, at + 12, int (word (at + 8)))
        if word at = 0u then [ change ] else change :: next (at + int (word at))
    next 0

let watchFor capacity client h filter subtree : Reply =
    send client { req opNotify with Handle = h; Access = filter; Flag = subtree; Length = capacity }
let watch client h filter subtree = watchFor 4096 client h filter subtree

/// Exactly these changes, in order, however they are divided among completions.
/// Changes made between two requests count towards the second.
let expectChanges what client h filter subtree (first: Reply) (expected: (uint32 * string) list) =
    let rec gather (reply: Reply) found =
        let reply = if reply.Status = statusPending then completed what client h (ticket what reply) else reply
        let found = found @ changes what reply
        if found.Length < expected.Length then gather (watch client h filter subtree) found else found
    equal what expected (gather first [])

let notification () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    mkdir a "dir"
    mkdir a "dir\\sub"
    put a "dir\\old" [||]
    let h = hold a "dir" readData
    let after what (change: unit -> unit) expected =
        let first = watch a h nameFilter false
        waiting what a h (ticket what first)
        change ()
        expectChanges what a h nameFilter false first expected

    // Neither a failed change, nor one deeper down, nor one of data is reported.
    let first = watch a h nameFilter false
    let id = ticket "names" first
    refused "collision" (send b (openReq "dir\\OLD" all shareAll createNew))
    put b "dir\\sub\\deep" [||]
    using b "dir\\old" writeData (fun f -> writeAt b f 0UL (ascii "x"))
    waiting "irrelevant changes" a h id
    put b "dir\\one" (ascii "x")
    expectChanges "create" a h nameFilter false first [ added, "one" ]

    after "rename" (fun () -> rename b "dir\\one" "dir\\two") [ renamedOld, "one"; renamedNew, "two" ]
    after "move out" (fun () -> rename b "dir\\two" "\\out") [ removed, "two" ]
    after "move in" (fun () -> rename b "out" "dir\\back") [ added, "back" ]
    after "delete" (fun () -> unlink b "dir\\back") [ removed, "back" ]
    after "directory" (fun () -> mkdir b "dir\\new") [ added, "new" ]
    // Nothing is lost while no request is outstanding.
    put b "dir\\gap" [||]
    expectChanges "between requests" a h nameFilter false (watch a h nameFilter false) [ added, "gap" ]
    let id = watch a h nameFilter false |> ticket "cancelled watch"
    cancel "cancelled watch" a h id
    drop a h

    // Each handle has its own filter and depth.
    let data, tree = hold a "dir" readData, hold a "\\" readData
    let written = watch a data dataFilter false |> ticket "data"
    let named = watch a tree nameFilter true
    using b "dir\\old" (readData ||| writeData) (fun f ->
        readAt b f 0UL 1 |> ignore
        waiting "read" a data written
        writeAt b f 0UL (ascii "longer"))
    equal "write" [ modified, "old" ] (completed "write" a data written |> changes "write" |> List.distinct)
    waiting "names" a tree (ticket "names" named)
    put b "dir\\sub\\x" [||]
    expectChanges "subtree" a tree nameFilter true named [ added, "dir\\sub\\x" ]
    drop a data
    drop a tree

    // A watcher learns only of its own scope, by names from there.
    let narrow = grant volume 3UL "\\dir"
    let h = hold narrow "\\" readData
    let first = watch narrow h nameFilter true
    put b "outside" [||]
    waiting "outside the scope" narrow h (ticket "scope" first)
    put b "dir\\sub\\y" [||]
    expectChanges "scope" narrow h nameFilter true first [ added, "sub\\y" ]

    using a "dir" 0u (fun h -> status "watch without list access" accessDenied (watch a h nameFilter false))
    using a "outside" readData (fun h -> refused "watch a file" (watch a h nameFilter false))

/// Changes which do not fit are not reported in part: the caller must look again.
let notifyOverflow () =
    let _, volume = fresh ()
    let a = full volume 1UL
    mkdir a "dir"
    let h = hold a "dir" readData
    let request () = watchFor 32 a h nameFilter false
    let id = request () |> ticket "small buffer"
    put a ("dir\\" + String('n', 40)) [||]
    let reply = completed "overflow" a h id
    status "overflow" notifyEnumDir reply
    equal "overflow gives no records" (0u, 0) (reply.Information, reply.Data.Length)
    let id = request () |> ticket "after overflow"
    put a "dir\\x" [||]
    equal "works after overflow" [ added, "x" ] (completed "small" a h id |> changes "small")

// ---- Oplocks ----

let level1, level2, batch, filter = 1u, 2u, 3u, 4u
let toLevel2, toNone = 7u, 8u
let oplock client h level : Reply = send client { req opOplock with Handle = h; Access = level }
/// Accept a break: keep level 2 if it was offered, keep nothing, or promise to close.
let keepLevel2, keepNothing, closePending = 0u, 1u, 2u
let acknowledge client h options : Reply = send client { req opAck with Handle = h; Options = options }
let broken what client h id : uint32 = (completed what client h id |> good what).Information

let oplocks () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    let access = readData ||| writeData
    put a "f" (ascii "data")
    let blocked what = status what oplockBreakInProgress (tryOpen b "f" readData)

    for level in [ level1; batch ] do
        let what = sprintf "oplock %d" level
        let h = hold a "f" access
        status (what + ": nothing to acknowledge") invalidOplockProtocol (acknowledge a h keepLevel2)
        let id = oplock a h level |> ticket what
        status (what + ": not broken yet") invalidOplockProtocol (acknowledge a h keepLevel2)
        drop b (hold b "f" 0u)
        waiting (what + " and a metadata open") a h id
        blocked (what + " blocks an open")
        equal (what + " breaks") toLevel2 (broken what a h id)
        blocked (what + " blocks until acknowledged")
        // This is what the break is for: the holder writes back what it cached.
        writeAt a h 0UL (ascii (sprintf "new%d" level))
        for options in [ 3u; 4u; UInt32.MaxValue ] do
            status (what + ": unknown acknowledgment") invalidParameter (acknowledge a h options)
        blocked (what + " is still unacknowledged")
        // Only Options counts, whatever else the request says.
        let kept =
            send a { req opAck with Handle = h; Options = keepLevel2; Access = 99u; Related = 0xDEADUL }
            |> ticket (what + " keeps level 2")
        equal (what + " has a new ticket") false (kept = id)
        status (what + ": acknowledged twice") invalidOplockProtocol (acknowledge a h keepLevel2)
        using b "f" readData (fun reader ->
            sameBytes (what + " written back") (ascii (sprintf "new%d" level)) (readAt b reader 0UL 10))
        waiting (what + " at level 2 and a reader") a h kept
        using b "f" writeData (fun writer -> writeAt b writer 0UL (ascii "N"))
        equal (what + " loses level 2 too") toNone (broken what a h kept)
        drop a h
        // The blocked attempts left no open behind.
        drop a (send a (openReq "f" all 0u openExisting) |> good (what + " leaves nothing")).Handle

        // Keeping nothing ends the wait at once, and leaves no ticket.
        let h = hold a "f" access
        let id = oplock a h level |> ticket what
        blocked (what + " to be released")
        equal (what + " offers level 2") toLevel2 (broken what a h id)
        let released = acknowledge a h keepNothing |> good (what + " released")
        equal (what + " released has no ticket") (0UL, false) (released.Id, released.Pending)
        status (what + ": released twice") invalidOplockProtocol (acknowledge a h keepNothing)
        drop b (hold b "f" readData)

        // A promise to close ends it only when the holder has done so.
        let id = oplock a h level |> ticket what
        blocked (what + " to be closed")
        equal (what + " offers level 2 again") toLevel2 (broken what a h id)
        acknowledge a h closePending |> ok (what + " will close")
        blocked (what + " has not closed yet")
        for options in [ keepLevel2; keepNothing; closePending ] do
            status (what + ": already closing") invalidOplockProtocol (acknowledge a h options)
        cleanup a h
        drop b (hold b "f" readData)
        close a h

    // Without an acknowledgment, the holder's going away also ends the wait.
    let h = hold a "f" access
    oplock a h batch |> ticket "closing holder" |> ignore
    blocked "before close"
    drop a h
    drop b (hold b "f" readData)
    whileAlive volume 3UL (fun dying ->
        oplock dying (hold dying "f" access) batch |> ticket "dying holder" |> ignore
        blocked "before revocation")
    drop b (hold b "f" readData)
    let h = hold a "f" access
    let id = oplock a h level1 |> ticket "cancelled oplock"
    cancel "cancelled oplock" a h id
    let other = hold b "f" access

    // An exclusive oplock needs the only open; level 2 does not.
    for level in [ level1; batch ] do
        status "exclusive oplock on a shared file" oplockNotGranted (oplock a h level)
    let first, second = oplock a h level2 |> ticket "level 2", oplock b other level2 |> ticket "level 2 again"
    readAt b other 0UL 4 |> ignore
    waiting "level 2 and a read" a h first
    // Nobody caches writes at level 2, so there is nothing to wait for.
    let writer = full volume 5UL
    using writer "f" writeData (fun w -> writeAt writer w 0UL (ascii "W"))
    equal "level 2 breaks" (toNone, toNone) (broken "first" a h first, broken "second" b other second)
    drop b other
    drop a h

// Liveness checks can retire a different client, including one already checked
// in the same sweep. Its opens must be gone before deciding this request.
let ownerExit () =
    let _, volume = fresh ()
    let owner, peer = full volume 1UL, full volume 1UL
    let mutable retiring : Client option = None
    let check () =
        match retiring with
        | None -> ()
        | Some client ->
            retiring <- None
            NtFileService.revoke client
        true
    let observer = NtFileService.grant volume 2UL 1UL check (u16 "\\") all |> granted "observer"
    put owner "file" (ascii "data")
    using owner "file" all (fun h ->
        send owner { req opLink with Handle = h; Name = u16 "alias" } |> ok "hard link")
    let access = readData ||| writeData
    let h = hold owner "file" access
    let copy = (send owner { req opDuplicate with Handle = h } |> good "duplicate").Handle
    let other = hold peer "alias" access
    let take client handle user first =
        send client { req opLock with Handle = handle; Related = user; Access = 9u
                                      Options = exclusive; Offset = first; Creation = 2UL }
    take owner h 11UL 0UL |> ok "first process"
    take owner copy 12UL 2UL |> ok "second process"
    close owner h
    let id = take peer other 11UL 0UL |> ticket "same process number, different file object"
    waiting "duplicate keeps the open alive" peer other id
    retiring <- Some owner
    completed "owner exit hands off on first poll" peer other id |> ok "handoff"
    sameBytes "other process released too" (ascii "ta") (readAt peer other 2UL 2)
    status "handoff is exclusive" fileLockConflict (readKey peer other 9u 0UL 2)
    status "retired duplicate" 0xC000026Eu (send owner { req opQuery with Handle = copy })
    drop peer other

    let holder = hold peer "file" access
    let dup = (send peer { req opDuplicate with Handle = holder } |> good "oplock duplicate").Handle
    let loan = oplock peer holder batch |> ticket "batch"
    close peer holder
    status "alias breaks batch" oplockBreakInProgress (tryOpen observer "alias" readData)
    equal "duplicate sees break" toLevel2 (broken "batch" peer dup loan)
    acknowledge peer dup closePending |> ok "promised close"
    // Have a third client ask, so the observer runs inside the sweep.
    let reader = full volume 3UL
    retiring <- Some peer
    sameBytes "open after exit without an oplock retry" (ascii "data") (load reader "alias")
    NtFileService.revoke observer
    NtFileService.revoke reader
    equal "exit released every reference" true (NtFileService.quiescent volume)

let requesterExit () =
    let _, volume = fresh ()
    let owner, requester = full volume 1UL, full volume 2UL
    put owner "file" (ascii "data")
    let h = hold owner "file" readData
    let id = oplock owner h batch |> ticket "batch"
    let mutable retire = false
    let check () =
        if retire then NtFileService.revoke requester
        true
    let observer = NtFileService.grant volume 3UL 1UL check (u16 "\\") all |> granted "observer"
    retire <- true
    status "requester revoked during sweep" 0xC000026Eu (tryOpen requester "file" readData)
    retire <- false
    waiting "dead requester must not break an oplock" owner h id
    status "live requester breaks it" oplockBreakInProgress (tryOpen observer "file" readData)
    equal "live break" toLevel2 (broken "break" owner h id)
    drop owner h
    NtFileService.revoke owner
    NtFileService.revoke observer
    equal "no stale handles" true (NtFileService.quiescent volume)

/// A filter oplock lets readers in, but no writer before its holder is out.
let filterOplock () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    put a "f" (ascii "data")
    let h = hold a "f" readData
    let id = oplock a h filter |> ticket "filter"
    using b "f" readData (fun reader -> sameBytes "reader" (ascii "data") (readAt b reader 0UL 4))
    waiting "filter and a reader" a h id
    // The writer may be stopped at its open or at its first write.
    let attempt () =
        let opened = tryOpen b "f" writeData
        if opened.Status = oplockBreakInProgress then opened
        else
            let h = (good "open writer" opened).Handle
            let reply = writeKey b h 0u 0UL (ascii "D")
            drop b h
            reply
    status "writer" oplockBreakInProgress (attempt ())
    sameBytes "nothing written yet" (ascii "data") (readAt a h 0UL 4)
    equal "filter break level" toNone (broken "filter" a h id)
    drop a h
    attempt () |> ok "writer after the holder has gone"
    sameBytes "written" (ascii "Data") (load b "f")

    // Level 2 was not offered, so the same acknowledgment keeps nothing.
    let h = hold a "f" readData
    let id = oplock a h filter |> ticket "filter again"
    status "writer again" oplockBreakInProgress (attempt ())
    equal "filter break level again" toNone (broken "filter again" a h id)
    acknowledge a h keepLevel2 |> ok "nothing to keep"
    attempt () |> ok "writer after the acknowledgment"
    drop a h

// ---- Reparse points ----

let mountPointTag, symlinkTag = 0xA0000003u, 0xA000000Cu

/// REPARSE_DATA_BUFFER with the same substitute and print name.
let reparseBuffer (tag: uint32) (extra: byte[]) (target: string) : byte[] =
    let name = u16 target
    let length = uint16 name.Length
    let body =
        Array.concat
            [ BitConverter.GetBytes 0us; BitConverter.GetBytes length
              BitConverter.GetBytes (length + 2us); BitConverter.GetBytes length
              extra; name; [| 0uy; 0uy |]; name; [| 0uy; 0uy |] ]
    Array.concat [ BitConverter.GetBytes tag; BitConverter.GetBytes (uint16 body.Length); [| 0uy; 0uy |]; body ]
let junction target = reparseBuffer mountPointTag [||] target
/// SYMLINK_FLAG_RELATIVE is 1.
let symlink relative target = reparseBuffer symlinkTag (BitConverter.GetBytes (if relative then 1u else 0u)) target

/// Open the link itself, not what it leads to.
let usingLink client path access (body: uint64 -> 'a) : 'a =
    let request : Request = { openReq path access shareAll openExisting with Options = openReparsePoint }
    let h = (send client request |> good ("open link " + path)).Handle
    let result = body h
    drop client h
    result
let setReparse client path data : Reply =
    usingLink client path (writeData ||| writeAttributes) (fun h ->
        send client { req opSetReparse with Handle = h; Data = data })
let getReparse client path capacity : Reply =
    usingLink client path 0u (fun h -> send client { req opGetReparse with Handle = h; Length = capacity })
let deleteReparse client path (tag: uint32) : Reply =
    usingLink client path (writeData ||| writeAttributes) (fun h ->
        send client { req opDeleteReparse with Handle = h; Data = Array.append (BitConverter.GetBytes tag) (Array.zeroCreate 4) })
let makeLink client path data =
    mkdir client path
    setReparse client path data |> ok ("set link " + path)
let isLink client path = (usingLink client path 0u (query client)).Attributes &&& attrReparse <> 0u

let traversal () =
    let disk, volume = fresh ()
    let a = full volume 1UL
    for path in [ "real"; "real\\sub"; "links" ] do mkdir a path
    put a "real\\sub\\f" (ascii "data")
    let links =
        [ "junction", junction "\\real"
          "links\\absolute", symlink false "\\real"
          "links\\relative", symlink true "..\\real"
          "links\\chain", symlink true "relative" ]
    for path, data in links do makeLink a path data

    let check client =
        let real, sub, file = info client "real", info client "real\\sub", info client "real\\sub\\f"
        for path, data in links do
            sameBytes (path + " stored") data (getReparse client path 16384 |> good "get reparse").Data
            equal (path + " as last component") real.Id (info client path).Id
            equal (path + " in the middle") file.Id (info client (path + "\\SUB\\f")).Id
            sameBytes (path + " data") (ascii "data") (load client (path + "\\sub\\f"))
            equal (path + " lists its target") [ "sub" ] (names client path)
            // The option concerns only the last component.
            equal (path + " itself") (true, false) (isLink client path, isLink client (path + "\\sub"))
            equal (path + " has its own identity") false (real.Id = (usingLink client path 0u (query client)).Id)
            equal (path + " with the option in the middle") sub.Id
                (usingLink client (path + "\\sub") 0u (query client)).Id
        for name, entry in entries client "links" do
            equal (name + " is listed as a link") attrReparse (entry.Attributes &&& attrReparse)
    check a
    using a "real\\sub\\f" writeData (flush a)
    check (full (cold disk) 1UL)

    // Changes go through a link too.
    put a "junction\\new" (ascii "n")
    sameBytes "created through a link" (ascii "n") (load a "real\\new")
    rename a "links\\relative\\new" "\\links\\absolute\\sub\\moved"
    equal "renamed through links" [ "f"; "moved" ] (names a "real\\sub")
    unlink a "junction\\sub\\moved"
    equal "deleted through a link" [ "f" ] (names a "real\\sub")

    let short = getReparse a "junction" 12
    equal "small buffer" true (short.Status <> success && short.Data.Length <= 12)
    status "plain directory has none" notAReparsePoint (getReparse a "real" 16384)

    // Deleting the link, or only its reparse data, leaves the target alone.
    usingLink a "links\\absolute" delete (fun h -> dispose a h |> ok "delete link")
    equal "link deleted" [ "chain"; "relative" ] (names a "links")
    refused "delete with another tag" (deleteReparse a "junction" symlinkTag)
    equal "still a link" true (isLink a "junction")
    deleteReparse a "junction" mountPointTag |> ok "delete reparse data"
    equal "a plain directory again" (false, []) (isLink a "junction", names a "junction")
    sameBytes "target survives" (ascii "data") (load a "real\\sub\\f")

let badReparse () =
    let _, volume = fresh ()
    let a = full volume 1UL
    mkdir a "real"
    mkdir a "dir"
    put a "file" (ascii "data")
    let valid = junction "\\real"
    let patched at (value: uint16) =
        let data = Array.copy valid
        Array.blit (BitConverter.GetBytes value) 0 data at 2
        data
    for what, data in
        [ "empty", [||]
          "short header", Array.take 7 valid
          "header alone", Array.take 8 valid
          "truncated", Array.take (valid.Length - 4) valid
          "length beyond the data", patched 4 0xFFF0us
          "name offset beyond the data", patched 8 0xFFF0us
          "name length beyond the data", patched 10 0x4000us
          "odd name length", patched 10 3us
          "zero tag", Array.append (Array.zeroCreate 4) (Array.skip 4 valid) ] do
        refused ("malformed: " + what) (setReparse a "dir" data)
        equal (what + " set nothing") false (isLink a "dir")
    refused "junction on a file" (setReparse a "file" valid)
    sameBytes "file is unharmed" (ascii "data") (load a "file")
    using a "dir" readData (fun h ->
        status "set without write access" accessDenied (send a { req opSetReparse with Handle = h; Data = valid }))
    put a "dir\\child" [||]
    refused "directory with entries" (setReparse a "dir" valid)
    equal "entries remain" [ "child" ] (names a "dir")

/// A link may be refused when it is set or when it is followed, but never leads
/// out of the scope or around for ever.
let linkEscapes () =
    let _, volume = fresh ()
    let root = full volume 1UL
    for path in [ "A"; "A\\in"; "B" ] do mkdir root path
    put root "B\\f" (ascii "secret")
    let a = grant volume 2UL "\\A"
    let barred what path data =
        let reply = setReparse a path data
        if reply.Status <> success then refused (what + " set") reply
        else
            for probe in [ path; path + "\\f" ] do refused (what + " followed") (tryOpen a probe readData)
            refused (what + " created through") (send a (openReq (path + "\\new") all shareAll createNew))
    for path, data in
        [ "up", symlink true "..\\B"
          "in\\up", symlink true "..\\..\\B"
          "in\\down", symlink true "..\\in\\..\\..\\B"
          "dots", symlink false "\\..\\B"
          "whole", symlink false "\\B"
          "mount", junction "\\B" ] do
        mkdir a path
        barred path path data
    // Even a link made by someone who may go there.
    makeLink root "A\\planted" (junction "\\B")
    refused "planted link" (tryOpen a "planted\\f" readData)
    equal "nothing got out" [ "f" ] (names root "B")

    for path in [ "self"; "one"; "two" ] do mkdir a path
    setReparse a "one" (symlink true "two") |> ok "half a cycle"
    barred "cycle" "two" (junction "\\one")
    barred "self" "self" (junction "\\self")
    // A bad link can still be removed.
    for path in [ "self"; "one"; "two" ] do
        usingLink a path delete (fun h -> dispose a h |> ok ("delete " + path))

// ---- Sparse files ----

let setSparse client h flag = send client { req opSparse with Handle = h; Flag = flag } |> ok "set sparse"
let zero client h start length : Reply =
    send client { req opZero with Handle = h; Offset = start; Creation = length }
let rangesReply client h start length capacity : Reply =
    send client { req opRanges with Handle = h; Offset = start; Creation = length; Length = capacity }

/// FILE_ALLOCATED_RANGE_BUFFER: offset and length, as (start, end).
let unpackRanges (reply: Reply) : (uint64 * uint64) list =
    equal "range bytes" (uint32 reply.Data.Length) reply.Information
    equal "whole ranges" 0 (reply.Data.Length % 16)
    [ for at in 0 .. 16 .. reply.Data.Length - 16 ->
        let start = BitConverter.ToUInt64(reply.Data, at)
        start, start + BitConverter.ToUInt64(reply.Data, at + 8) ]
let ranges client h start length = rangesReply client h start length 4096 |> good "allocated ranges" |> unpackRanges

/// Bytes of a stream in one CowFs extent, which takes one page. Extents are the
/// unit of allocation: one is freed only when all of it is zeroed.
let extent = 4056UL
let extentDown at = at / extent * extent
let extentUp at = extentDown (at + extent - 1UL)

let sparseFiles () =
    let disk, volume = fresh ()
    let a = full volume 1UL
    // The edges of the punch, deliberately not those of an extent.
    let unit = 65536UL
    let gib = 1UL <<< 30
    let far = 5UL * gib
    let body = pattern 1 (4 * int unit)
    put a "s" body
    let h = hold a "s" (readData ||| writeData ||| writeAttributes)
    let isSparse client = (info client "s").Attributes &&& attrSparse <> 0u
    equal "not sparse at first" false (isSparse a)
    setSparse a h true
    writeAt a h far (ascii "tail")
    let before = (query a h).Allocation

    // Punch out the middle half, then ten bytes, then the end of the tail. The
    // extents at both edges of the first hole keep their other bytes, and so stay.
    let holeStart, holeEnd = extentUp unit, extentDown (3UL * unit)
    zero a h unit (2UL * unit) |> ok "zero the middle"
    let after = (query a h).Allocation
    equal "whole extents are given back" ((holeEnd - holeStart) / extent * uint64 page) (before - after)
    zero a h 10UL 10UL |> ok "zero a few bytes"
    zero a h (far + 2UL) 100UL |> ok "zero past the end"
    let expected = Array.copy body
    Array.fill expected (int unit) (2 * int unit) 0uy
    Array.fill expected 10 10 0uy
    let tail = extentDown far, far + 4UL
    let stored = [ 0UL, holeStart; holeEnd, extentUp (4UL * unit); tail ]
    let check client h =
        equal "size" (far + 4UL) (query client h).Size
        sameBytes "body" expected (readAt client h 0UL body.Length)
        sameBytes "hole across 4 GiB" (Array.zeroCreate 20) (readAt client h (4UL * gib - 10UL) 20)
        sameBytes "tail" [| 0uy; byte 't'; byte 'a'; 0uy; 0uy |] (readAt client h (far - 1UL) 10)
        let found = ranges client h 0UL (far + 4UL)
        equal "whole file" stored found
        equal "freed extents" [] (ranges client h holeStart (holeEnd - holeStart))
        equal "retained edges of the hole" [ unit, holeStart; holeEnd, 3UL * unit ] (ranges client h unit (2UL * unit))
        for start, finish in [ unit, holeStart; holeEnd, 3UL * unit ] do
            let count = int (finish - start)
            sameBytes "retained edge reads as zero" (Array.zeroCreate count) (readAt client h start count)
        equal "hole across 4 GiB" [] (ranges client h (4UL * gib - unit) (2UL * unit))
        equal "query from the middle" [ tail ] (ranges client h (2UL * gib) (4UL * gib))
        equal "attribute" true (isSparse client)
        equal "enumerated attribute" [ attrSparse ]
            (entries client "\\" |> List.map (fun (_, entry) -> entry.Attributes &&& attrSparse))
        found
    let found = check a h

    // As many whole ranges as fit, and word that there are more.
    let part = rangesReply a h 0UL (far + 4UL) 16
    status "room for one range" bufferOverflow part
    equal "the first range" [ found.Head ] (unpackRanges part)
    let none = rangesReply a h 0UL (far + 4UL) 15
    equal "room for none" (bufferTooSmall, 0) (none.Status, none.Data.Length)
    equal "no room needed in a hole" [] (rangesReply a h holeStart extent 0 |> good "hole" |> unpackRanges)

    let huge = uint64 Int64.MaxValue
    for start, length in [ huge, 2UL; 1UL, huge; UInt64.MaxValue, 1UL; 0UL, UInt64.MaxValue ] do
        refused "zero wraps" (zero a h start length)
        refused "ranges wrap" (rangesReply a h start length 4096)
    using a "s" readData (fun reader -> status "zero without write access" accessDenied (zero a reader 0UL 1UL))
    // Setting other attributes does not make the file dense.
    send a { req opSetBasic with Handle = h; Attributes = attrHidden } |> ok "hide"
    let both = attrHidden ||| attrSparse
    equal "hidden and sparse" both ((query a h).Attributes &&& both)
    check a h |> ignore
    flush a h
    let again = full (cold disk) 1UL
    using again "s" readData (fun h -> equal "durable ranges" found (check again h))

    // Without holes, the attribute can go again.
    put a "dense" (ascii "dense")
    using a "dense" (readData ||| writeData) (fun h ->
        setSparse a h true
        setSparse a h false
        zero a h 1UL 2UL |> ok "zero a dense file")
    equal "no longer sparse" 0u ((info a "dense").Attributes &&& attrSparse)
    sameBytes "dense zeros" [| byte 'd'; 0uy; 0uy; byte 's'; byte 'e' |] (load a "dense")

/// Without the attribute a stream counts as allocated up to its end, even where
/// nothing is stored. Each stream has its own.
let denseRanges () =
    let _, volume = fresh ()
    let a = full volume 1UL
    put a "f" [||]
    put a "f:s" [||]
    let size = 5UL <<< 30
    let last = extentDown (size - 1UL), size
    let access = readData ||| writeData ||| writeAttributes
    let h, s = hold a "f" access, hold a "f:s" access
    equal "empty file" [] (ranges a h 0UL 100UL)
    for handle in [ h; s ] do
        setEof a handle (size - 1UL) |> ok "grow"
        writeAt a handle (size - 1UL) [| 1uy |]
    let isDense what handle =
        for start, length, expected in
            [ 0UL, size, [ 0UL, size ]
              0UL, uint64 Int64.MaxValue, [ 0UL, size ]
              3UL, 10UL, [ 3UL, 13UL ]
              size - 2UL, 100UL, [ size - 2UL, size ]
              size, 100UL, []
              size + 5UL, 100UL, []
              3UL, 0UL, [] ] do
            equal (sprintf "%s from %d for %d" what start length) expected (ranges a handle start length)
        for capacity in [ 0; 15 ] do
            let reply = rangesReply a handle 0UL size capacity
            equal (what + " without room") (bufferTooSmall, 0, 0u) (reply.Status, reply.Data.Length, reply.Information)
        equal (what + " with room for one") [ 0UL, size ] (rangesReply a handle 0UL size 16 |> good what |> unpackRanges)
        rangesReply a handle size 1UL 0 |> ok (what + " has nothing to tell")
    isDense "file" h
    isDense "stream" s
    setSparse a h true
    equal "sparse file" [ last ] (ranges a h 0UL size)
    isDense "stream of a sparse file" s
    setSparse a h false
    setSparse a s true
    equal "sparse stream" [ last ] (ranges a s 0UL size)
    isDense "file with a sparse stream" h
    drop a h
    drop a s

// ---- Section pins ----

let readOnlyPin, writablePin, imagePin = 0u, 1u, 2u
let pin client h kind size : Reply = send client { req opPin with Handle = h; Access = kind; Offset = size }
let unpin client h kind : Reply = send client { req opUnpin with Handle = h; Access = kind }
let pageIn client h kind offset count : Reply =
    send client { req opPageIn with Handle = h; Access = kind; Offset = offset; Length = count }
let pageOut client h kind offset data : Reply =
    send client { req opPageOut with Handle = h; Access = kind; Offset = offset; Data = data }

let dataPins () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    let size = uint64 (2 * page)
    put a "f" (pattern 1 (2 * page))
    let truncate () = using b "f" writeData (fun h -> setEof b h 100UL)
    let guarded what =
        refused (what + ": truncate") (truncate ())
        for disposition in [ overwrite; supersede ] do
            refused (what + ": overwrite") (send b (openReq "f" all shareAll disposition))
        equal (what + ": size") size (info b "f").Size

    // Mapped and ordinary I/O see each other's data.
    let h = hold a "f" (readData ||| writeData)
    refused "paging without a pin" (pageIn a h writablePin 0UL page)
    pin a h writablePin size |> ok "pin"
    pageOut a h writablePin (uint64 page) (pattern 2 page) |> ok "page out"
    using b "f" (readData ||| writeData) (fun other ->
        sameBytes "paged out" (pattern 2 page) (readAt b other (uint64 page) page)
        writeAt b other 0UL (pattern 3 page))
    sameBytes "page in" (pattern 3 page) (pageIn a h writablePin 0UL page |> good "page in").Data
    guarded "pinned"

    // Pins of each kind are counted.
    pin a h writablePin size |> ok "pin again"
    pin a h readOnlyPin size |> ok "pin read-only"
    unpin a h writablePin |> ok "unpin"
    pageOut a h writablePin 0UL (pattern 4 page) |> ok "one writable pin is left"
    unpin a h writablePin |> ok "unpin again"
    refused "no writable pin is left" (unpin a h writablePin)
    refused "page out through a read-only pin" (pageOut a h readOnlyPin 0UL (pattern 5 page))
    refused "page out without a writable pin" (pageOut a h writablePin 0UL (pattern 5 page))
    sameBytes "read-only pin pages in" (pattern 4 page) (pageIn a h readOnlyPin 0UL page |> good "page in").Data
    guarded "pinned read-only"
    unpin a h readOnlyPin |> ok "unpin read-only"
    truncate () |> ok "truncate after the last unpin"
    drop a h

    // A section outlives its handle, up to the close of the file object.
    using b "f" writeData (fun h -> setEof b h size |> ok "grow")
    let h = hold a "f" (readData ||| writeData)
    pin a h writablePin size |> ok "pin"
    cleanup a h
    refused "ordinary read after cleanup" (readKey a h 0u 0UL 1)
    pageOut a h writablePin 0UL (pattern 6 page) |> ok "page out after cleanup"
    sameBytes "page in after cleanup" (pattern 6 page) (pageIn a h writablePin 0UL page |> good "page in").Data
    guarded "cleaned up"
    close a h
    status "paging after close" invalidHandle (pageIn a h writablePin 0UL page)
    sameBytes "paged data stays" (pattern 6 page) (Array.take page (load b "f"))
    truncate () |> ok "truncate after close"

    whileAlive volume 3UL (fun dying ->
        pin dying (hold dying "f" readData) readOnlyPin 100UL |> ok "dying client pins"
        refused "pinned by a dying client" (using b "f" writeData (fun h -> setEof b h 1UL)))
    using b "f" writeData (fun h -> setEof b h 1UL |> ok "truncate after revocation")
    using a "f" readData (fun h -> status "writable pin without write access" accessDenied (pin a h writablePin 1UL))

/// The end of the file, the rights of each handle, and zeroing of mapped data.
let pagingEdges () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    let body = pattern 1 (page + 10)
    let size = uint64 body.Length
    put a "f" body
    let h = hold a "f" (readData ||| writeData)
    pin a h writablePin 0UL |> ok "pin"
    let other = hold b "f" (readData ||| writeData)

    /// A short last page, then none, and always the current end of the file.
    let check what finish =
        let last = pageIn a h writablePin (uint64 page) page |> good what
        equal (what + " size") finish last.Size
        sameBytes what (Array.append (Array.skip page body) (Array.zeroCreate (int (finish - size)))) last.Data
        let beyond = pageIn a h writablePin (uint64 (2 * page)) page
        status (what + " beyond the end") endOfFile beyond
        equal (what + " beyond the end") (finish, 0) (beyond.Size, beyond.Data.Length)
    /// The refusal must come before any byte changes.
    let unzeroed what client handle =
        status (what + " zeroes mapped data") userMappedFile (zero client handle 0UL size)
        sameBytes (what + " zeroed nothing") body (Array.take body.Length (readAt b other 0UL (2 * page)))
    check "short page" size
    unzeroed "the mapper" a h
    unzeroed "another client" b other

    // Paging out never extends the file.
    let update = pattern 2 page
    let paged = pageOut a h writablePin (uint64 page) update |> good "page out over the end"
    equal "only what fits" (10u, size) (paged.Information, paged.Size)
    Array.blit update 0 body page 10
    check "clipped page" size

    // A handle pages with its own rights and pins, not those of others.
    using a "f" readData (fun reader ->
        pin a reader readOnlyPin 0UL |> ok "pin read-only"
        pageIn a reader readOnlyPin 0UL page |> ok "read-only page in"
        status "page in as writable" accessDenied (pageIn a reader writablePin 0UL page)
        for kind in [ readOnlyPin; writablePin; imagePin ] do
            status "page out without write access" accessDenied (pageOut a reader kind 0UL [| 0uy |]))
    using a "f" writeData (fun writer ->
        status "page in without read access" accessDenied (pageIn a writer readOnlyPin 0UL page))
    using a "f" readData (fun reader ->
        status "page in as an image" accessDenied (pageIn a reader imagePin 0UL page))
    let copy = (send a { req opDuplicate with Handle = h; Access = readData } |> good "duplicate").Handle
    status "a lesser duplicate pages out" accessDenied (pageOut a copy writablePin 0UL [| 0uy |])
    refused "a duplicate has no pins" (pageIn a copy readOnlyPin 0UL page)
    drop a copy

    cleanup a h
    check "after cleanup" size
    unzeroed "after cleanup, another client" b other
    setEof b other (size + 5UL) |> ok "grow while mapped"
    check "after growth" (size + 5UL)
    close a h
    zero b other 0UL size |> ok "zero after close"
    sameBytes "zeroed" (Array.zeroCreate (body.Length + 5)) (load b "f")
    drop b other

let imagePins () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    let code = pattern 1 page
    put a "app" code
    put a "update" (ascii "new")
    using a "app" (readData ||| writeData) (fun h ->
        status "image without execute access" accessDenied (pin a h imagePin (uint64 page)))
    // Execute alone must not reach file data through a section of any kind.
    using a "app" execute (fun h ->
        for kind in [ readOnlyPin; writablePin; imagePin ] do
            status "execute-only pin" accessDenied (pin a h kind (uint64 page))
            let paged = pageIn a h kind 0UL page
            status "execute-only page in" accessDenied paged
            equal "execute-only page in data" 0 paged.Data.Length)
    // Reading alone maps data, but no image.
    using a "app" readData (fun h ->
        status "read-only token pins an image" accessDenied (pin a h imagePin (uint64 page))
        pin a h readOnlyPin (uint64 page) |> ok "read-only token pins data"
        sameBytes "read-only token pages data in" code (pageIn a h readOnlyPin 0UL page |> good "page in").Data
        status "read-only token pages an image in" accessDenied (pageIn a h imagePin 0UL page)
        unpin a h readOnlyPin |> ok "read-only token unpins data")
    // There is no writable image, whatever the rights.
    using a "app" (readData ||| writeData ||| execute) (fun h ->
        refused "writable image" (pin a h (writablePin ||| imagePin) (uint64 page))
        refused "writable image page in" (pageIn a h (writablePin ||| imagePin) 0UL page)
        refused "writable image page out" (pageOut a h (writablePin ||| imagePin) 0UL (ascii "x")))
    let h = hold a "app" (readData ||| execute)
    pin a h imagePin (uint64 page) |> ok "pin image"
    // A lesser duplicate of a handle with an image pin gains nothing from it.
    for access in [ execute; readData ] do
        let copy = (send a { req opDuplicate with Handle = h; Access = access } |> good "duplicate").Handle
        status "lesser duplicate pins an image" accessDenied (pin a copy imagePin (uint64 page))
        status "lesser duplicate pages an image in" accessDenied (pageIn a copy imagePin 0UL page)
        drop a copy
    // Either the open or what follows it may be refused.
    let attempt access (change: uint64 -> Reply) : Reply =
        let opened = tryOpen b "app" access
        if opened.Status <> success then opened
        else
            let reply = change opened.Handle
            drop b opened.Handle
            reply
    refused "delete image" (attempt delete (dispose b))
    refused "truncate image" (attempt writeData (fun h -> setEof b h 1UL))
    refused "overwrite image" (send b (openReq "app" all shareAll overwrite))
    refused "replace image" (moveReply b "update" "app" true)
    equal "both files remain" [ "app"; "update" ] (names b "\\")
    sameBytes "image pages in" code (pageIn a h imagePin 0UL page |> good "page in").Data
    refused "page out to an image" (pageOut a h imagePin 0UL (ascii "x"))
    unpin a h imagePin |> ok "unpin image"
    drop a h
    moveReply b "update" "app" true |> ok "replace after unpin"
    sameBytes "replaced" (ascii "new") (load a "app")
    unlink b "app"

/// What sections and oplocks have to say about FileAllocationInformation.
let allocationGuards () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    let size = uint64 (2 * page)
    put a "f" (pattern 1 (2 * page))
    let h, other = hold a "f" (readData ||| execute), hold b "f" (readData ||| writeData)
    let allocate bytes : Reply = send b { req opAllocation with Handle = other; Offset = bytes }
    let expect what allocation =
        let found = query b other
        equal what (size, allocation) (found.Size, found.Allocation)

    // Data sections stop truncation only.
    pin a h readOnlyPin size |> ok "pin data"
    status "truncate mapped data" userMappedFile (allocate 4096UL)
    expect "still whole" size
    allocate 65536UL |> ok "grow under a data section"
    expect "grown" 65536UL
    allocate size |> ok "give back what no data uses"
    expect "as before" size
    unpin a h readOnlyPin |> ok "unpin data"

    // Images stop every change.
    pin a h imagePin size |> ok "pin image"
    for bytes in [ 0UL; 4096UL; 65536UL ] do status "change an image" userMappedFile (allocate bytes)
    allocate size |> ok "the allocation it has"
    expect "image untouched" size
    unpin a h imagePin |> ok "unpin image"

    // Nobody may go on caching a stream whose allocation changes.
    let id = send a { req opOplock with Handle = h; Access = 2u } |> ticket "level 2"
    allocate 65536UL |> ok "grow over an oplock"
    equal "broken to none" 8u (completed "level 2" a h id |> good "break").Information
    sameBytes "data" (pattern 1 (2 * page)) (readAt a h 0UL (2 * page))
    drop b other
    drop a h

// ---- Traversal ----

/// FILE_TRAVERSE is the same bit as FILE_EXECUTE. A traversable grant adds it for
/// directories, and must never let a file or stream be executed.
let traversableGrants () =
    let _, volume = fresh ()
    let a = full volume 1UL
    mkdir a "dir"
    for path in [ "dir\\app"; "dir\\app:s"; "dir:s" ] do put a path (pattern 1 page)
    makeLink a "link" (junction "\\dir")
    // Read, write and delete, but not execute.
    let edit = 0x0013019Fu
    let give traversable holder rights : Client =
        let make = if traversable then NtFileService.grantTraversable else NtFileService.grant
        make volume holder 1UL (fun () -> true) (u16 "\\") rights |> granted "edit grant"
    let walker, plain = give true 2UL edit, give false 3UL edit
    let attempt client path access : uint32 =
        let reply = tryOpen client path access
        if reply.Status = success then drop client reply.Handle
        reply.Status
    /// Whether a handle holds execute, which no lesser duplicate can gain.
    let executes client h =
        let reply = send client { req opDuplicate with Handle = h; Access = execute }
        if reply.Status = success then drop client reply.Handle
        else status "duplicate for execute" accessDenied reply
        reply.Status = success

    let asked = [ execute; genericExecute; readData ||| execute; maximumAllowed ||| execute ]
    let files = [ "dir\\app"; "dir\\app::$DATA"; "dir\\app:s"; "dir:s"; "link\\app"; "link:s" ]
    for access in asked do
        for path in [ "\\"; "dir"; "link" ] do
            equal (sprintf "traverse %s by %X" path access) success (attempt walker path access)
            equal (sprintf "plain grant, %s by %X" path access) accessDenied (attempt plain path access)
        for path in files do
            equal (sprintf "execute %s by %X" path access) accessDenied (attempt walker path access)
        for client in [ walker; plain ] do
            for path in [ "new"; "new:s"; "dir:new" ] do
                status ("create executable " + path) accessDenied (send client (openReq path access shareAll createNew))
                status (path + " was not created") objectNameNotFound (tryOpen a path 0u)

    // Maximum rights include execute on a directory only.
    using walker "dir" maximumAllowed (fun h ->
        equal "maximum on a directory" true (executes walker h)
        refused "image of a directory" (pin walker h imagePin 0UL)
        // Nor does the directory pass it on to what is opened relative to it.
        let inner access = send walker { openReq "app" access shareAll openExisting with Related = h }
        status "execute relative to it" accessDenied (inner execute)
        let app = (inner maximumAllowed |> good "relative maximum").Handle
        equal "relative maximum on a file" false (executes walker app)
        drop walker app)
    using plain "dir" maximumAllowed (fun h -> equal "plain maximum on a directory" false (executes plain h))
    using walker "dir" readData (fun h -> equal "only what was asked for" false (executes walker h))
    for path in files do
        using walker path maximumAllowed (fun h ->
            equal ("maximum on " + path) false (executes walker h)
            status ("image of " + path) accessDenied (pin walker h imagePin 0UL)
            status ("image page of " + path) accessDenied (pageIn walker h imagePin 0UL page))

    // New objects follow the same rule.
    let made path access options : uint64 =
        let request : Request = { openReq path access shareAll createNew with Options = options }
        (send walker request |> good ("create " + path)).Handle
    for path, access in [ "sub1", execute; "sub2", maximumAllowed ] do
        let h = made path access directoryFile
        equal ("created directory " + path) true (executes walker h)
        drop walker h
    for path in [ "file"; "file:s"; "sub1:s" ] do
        let h = made path maximumAllowed 0u
        equal ("created " + path) false (executes walker h)
        drop walker h
    // SL_OPEN_TARGET_DIRECTORY opens the parent, which is a directory.
    let parent client : Reply = send client { openReq "dir\\app" execute shareAll openExisting with Flag = true }
    drop walker (parent walker |> good "target directory").Handle
    status "target directory, plain grant" accessDenied (parent plain)

    // Without the right to list there is nothing to add to. With execute granted,
    // both kinds of grant are the same.
    let blind = give true 4UL (edit &&& ~~~readData)
    equal "traverse without list" accessDenied (attempt blind "dir" execute)
    using blind "dir" maximumAllowed (fun h -> equal "maximum without list" false (executes blind h))
    for traversable in [ true; false ] do
        let whole = give traversable 5UL all
        for path in [ "dir"; "dir\\app" ] do equal ("execute granted, " + path) success (attempt whole path execute)

    // Grants to one holder stay apart, and so do their handles.
    let again = give false 2UL edit
    equal "the same holder, plain" accessDenied (attempt again "dir" execute)
    equal "the first grant is unchanged" success (attempt walker "dir" execute)
    let h = hold walker "dir" execute
    status "a handle of another grant" invalidHandle (send again { req opDuplicate with Handle = h })
    NtFileService.revoke walker
    equal "revoking one adds nothing to the other" accessDenied (attempt again "dir" execute)

// ---- Handles ----

let foreignHandles () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    put a "f" (ascii "data")
    let h = hold a "f" all
    for op in [ opLock .. opAllocation ] @ [ opPin .. opPageOut ] do
        for what, handle in [ "no", 0xDEAD0000UL; "another client's", h ] do
            status (sprintf "op %d on %s handle" op what) invalidHandle (send b { req op with Handle = handle })
    sameBytes "owner's handle is unharmed" (ascii "data") (readAt a h 0UL 10)

// ---- Quiescence ----

let quiescence () =
    let disk = Disk(Map.empty)
    let working, live = ref true, ref true
    let device : BlockClient.Device = { disk.Device with IsLive = fun () -> working.Value }
    let volume = NtFileService.mount (CowFs.format device |> scoped "format") now |> granted "mount"
    let check what expected = equal what expected (NtFileService.quiescent volume)
    check "a new volume" true

    // From a callback it must refuse, whether the outer call is itself or a request.
    let nested = ResizeArray<bool>()
    let probe () =
        nested.Add (NtFileService.quiescent volume)
        live.Value
    let mortal holder = NtFileService.grant volume holder 1UL probe (u16 "\\") all |> granted "mortal client"
    let temporary client path : uint64 =
        let request : Request = { openReq path all shareAll createNew with Options = 0x1000u } // FILE_DELETE_ON_CLOSE
        (send client request |> good ("create " + path)).Handle

    let keeper = full volume 1UL
    put keeper "kept" (ascii "data")
    let a = mortal 2UL
    let h = temporary a "temp"
    check "live clients" false
    query a h |> ignore
    equal "live clients are left alone" [ "kept"; "temp" ] (names keeper "\\")
    live.Value <- false
    check "one client still lives" false
    equal "the dead client's file is deleted" [ "kept" ] (names keeper "\\")
    status "the dead client stays out" 0xC000026Eu (send a { req opQuery with Handle = h })
    NtFileService.revoke keeper
    check "all clients gone" true

    // A failed cleanup keeps the handle, and is tried again.
    live.Value <- true
    temporary (mortal 3UL) "last" |> ignore
    live.Value <- false
    working.Value <- false
    check "the store fails" false
    working.Value <- true
    check "the store is back" true
    working.Value <- false
    check "idle, but the store fails" false
    equal "the callback was asked" true (nested.Count > 0)
    equal "never quiescent within a callback" false (nested.Contains true)
    equal "deletions are durable" [ "kept" ] (names (full (cold disk) 1UL) "\\")

for name, test in
    [ "range locks", rangeLocks
      "waiting locks", waitingLocks
      "locks of processes sharing a file object", processLocks
      "notification", notification
      "notification overflow", notifyOverflow
      "oplocks", oplocks
      "owner exit during lock and oplock contention", ownerExit
      "requester exit before oplock break", requesterExit
      "filter oplock", filterOplock
      "reparse traversal", traversal
      "malformed reparse data", badReparse
      "link escapes and cycles", linkEscapes
      "sparse files", sparseFiles
      "dense ranges", denseRanges
      "data pins", dataPins
      "paging edges", pagingEdges
      "image pins", imagePins
      "allocation guards", allocationGuards
      "traversable grants", traversableGrants
      "foreign handles", foreignHandles
      "quiescence", quiescence ] do
    test ()
    printfn "ok %s" name
printfn "NtFileService semantics: PASS"

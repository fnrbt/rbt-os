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
let accessDenied = 0xC0000022u
let fileLockConflict = 0xC0000054u
let lockNotGranted = 0xC0000055u
let rangeNotLocked = 0xC000007Eu
let oplockNotGranted = 0xC00000E2u
let cancelled = 0xC0000120u
let notAReparsePoint = 0xC0000275u

let readData, writeData, execute = 0x1u, 0x2u, 0x20u
let readAttributes, writeAttributes = 0x80u, 0x100u
let delete, synchronize, all = 0x10000u, 0x100000u, 0x001F01FFu
let shareAll = 7u
let supersede, openExisting, createNew, overwrite = 0u, 1u, 2u, 4u
let directoryFile, openReparsePoint = 0x1u, 0x200000u
let attrHidden, attrSparse, attrReparse = 0x2u, 0x200u, 0x400u

let opOpen, opQuery, opRead, opWrite, opFlush, opSetEof, opSetBasic, opDisposition = 1, 2, 3, 4, 5, 6, 7, 8
let opRename, opEnumerate, opCleanup, opClose, opDuplicate = 9, 11, 12, 13, 14
let opLock, opUnlock, opNotify, opOplock, opAck, opPoll, opCancel = 19, 20, 21, 22, 23, 24, 25
let opSetReparse, opGetReparse, opDeleteReparse, opSparse, opZero, opRanges = 26, 27, 28, 29, 30, 31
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

/// STATUS_CANCELLED may answer the cancel itself or a poll after it.
let cancel what client h id =
    let reply = send client { req opCancel with Handle = h; Related = id }
    if reply.Status = success then status what cancelled (completed what client h id)
    else status what cancelled reply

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
        completed what b hb id |> ok what
        using a "f" access (fun h -> status (what + " owns it") lockNotGranted (tryLock a h 0u shared 0UL 1UL))
        unlock b hb 0u 0UL 4UL |> ok (what + " unlocks")

    let h = hold a "f" access
    tryLock a h 0u exclusive 0UL 4UL |> ok "lock"
    let id = blocked "unlock"
    refused "another client polls" (poll a h id)
    refused "another client cancels" (send a { req opCancel with Handle = h; Related = id })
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
/// Accept a break down to level 2, or to nothing.
let acknowledge what client h id level =
    let reply = send client { req opAck with Handle = h; Related = id; Access = level }
    // Pending means that a level 2 oplock is now held.
    if reply.Status <> statusPending then status what success reply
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
        refused (what + ": nothing to acknowledge") (send a { req opAck with Handle = h; Access = level2 })
        let id = oplock a h level |> ticket what
        drop b (hold b "f" 0u)
        waiting (what + " and a metadata open") a h id
        blocked (what + " blocks an open")
        equal (what + " breaks") toLevel2 (broken what a h id)
        blocked (what + " blocks until acknowledged")
        // This is what the break is for: the holder writes back what it cached.
        writeAt a h 0UL (ascii (sprintf "new%d" level))
        acknowledge what a h id level2
        using b "f" readData (fun reader ->
            sameBytes (what + " written back") (ascii (sprintf "new%d" level)) (readAt b reader 0UL 10))
        drop a h
        // The blocked attempts left no open behind.
        drop a (send a (openReq "f" all 0u openExisting) |> good (what + " leaves nothing")).Handle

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
    let level = broken "filter" a h id
    equal "filter break level" true (level = toLevel2 || level = toNone)
    drop a h
    attempt () |> ok "writer after the holder has gone"
    sameBytes "written" (ascii "Data") (load b "f")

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

/// Any allocation unit up to 64 KiB will do: data must be covered, in order.
let covers what (data: (uint64 * uint64) list) (found: (uint64 * uint64) list) =
    for first, last in found do equal (what + " range is not empty") true (first < last)
    for (_, last), (next, _) in List.pairwise found do equal (what + " ranges ascend") true (last <= next)
    for start, finish in data do
        let reached =
            found |> List.fold (fun at (first, last) -> if first <= at && last > at then last else at) start
        equal (sprintf "%s covers %d to %d" what start finish) true (reached >= finish)

let sparseFiles () =
    let disk, volume = fresh ()
    let a = full volume 1UL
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

    // Punch out the middle half, then ten bytes, then the end of the tail.
    zero a h unit (2UL * unit) |> ok "zero whole units"
    let after = (query a h).Allocation
    equal "zeroing gives space back" true (after + unit <= before)
    zero a h 10UL 10UL |> ok "zero a few bytes"
    zero a h (far + 2UL) 100UL |> ok "zero past the end"
    let expected = Array.copy body
    Array.fill expected (int unit) (2 * int unit) 0uy
    Array.fill expected 10 10 0uy
    let stored = [ 0UL, unit; 3UL * unit, 4UL * unit; far, far + 2UL ]
    let check client h =
        equal "size" (far + 4UL) (query client h).Size
        sameBytes "body" expected (readAt client h 0UL body.Length)
        sameBytes "hole across 4 GiB" (Array.zeroCreate 20) (readAt client h (4UL * gib - 10UL) 20)
        sameBytes "tail" [| 0uy; byte 't'; byte 'a'; 0uy; 0uy |] (readAt client h (far - 1UL) 10)
        let found = ranges client h 0UL (far + 4UL)
        covers "whole file" stored found
        equal "holes are not listed" true (List.sumBy (fun (first, last) -> last - first) found <= 4UL * unit)
        equal "punched hole" [] (ranges client h unit (2UL * unit))
        equal "hole across 4 GiB" [] (ranges client h (4UL * gib - unit) (2UL * unit))
        covers "query from the middle" [ far, far + 2UL ] (ranges client h (2UL * gib) (4UL * gib))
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
    equal "room for none" (true, 0) (none.Status <> success, none.Data.Length)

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

let imagePins () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    let code = pattern 1 page
    put a "app" code
    put a "update" (ascii "new")
    using a "app" (readData ||| writeData) (fun h ->
        status "image without execute access" accessDenied (pin a h imagePin (uint64 page)))
    let h = hold a "app" (readData ||| execute)
    pin a h imagePin (uint64 page) |> ok "pin image"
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

// ---- Handles ----

let foreignHandles () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    put a "f" (ascii "data")
    let h = hold a "f" all
    for op in [ opLock .. opRanges ] @ [ opPin .. opPageOut ] do
        for what, handle in [ "no", 0xDEAD0000UL; "another client's", h ] do
            status (sprintf "op %d on %s handle" op what) invalidHandle (send b { req op with Handle = handle })
    sameBytes "owner's handle is unharmed" (ascii "data") (readAt a h 0UL 10)

for name, test in
    [ "range locks", rangeLocks
      "waiting locks", waitingLocks
      "notification", notification
      "notification overflow", notifyOverflow
      "oplocks", oplocks
      "filter oplock", filterOplock
      "reparse traversal", traversal
      "malformed reparse data", badReparse
      "link escapes and cycles", linkEscapes
      "sparse files", sparseFiles
      "data pins", dataPins
      "image pins", imagePins
      "foreign handles", foreignHandles ] do
    test ()
    printfn "ok %s" name
printfn "NtFileService semantics: PASS"
